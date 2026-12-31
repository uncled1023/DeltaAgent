using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Delta.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent.Picture;

/// <summary>What one person at home sees of someone in the user's own contacts.</summary>
[Logged("personShare", "People shared at home", nameof(Name))]
public sealed class StoredPersonShare
{
    [Key]
    public long Id { get; set; }

    /// <summary>Who it's for, by id; "" for whoever runs the install.</summary>
    public string Person { get; set; } = "";

    /// <summary>What they see (<see cref="PersonLevels"/>).</summary>
    public string Level { get; set; } = "";

    /// <summary>The global id of one of the records of whoever is shared: the people index says who that is now.</summary>
    public string Gid { get; set; } = "";

    /// <summary>What they were called when they were picked.</summary>
    public string Name { get; set; } = "";

    /// <summary>What Delta keeps about them that's told too, word for word: changed or forgotten, it isn't told any more.</summary>
    public List<string> Facts { get; set; } = [];
}

/// <summary>What someone sees from now on, and what's told besides.</summary>
public sealed record PersonShareChoice(string? Level, List<string>? Facts = null);

/// <summary>Who sees one of the user's people from now on, by id: whoever isn't in it, or has no level, sees nothing.</summary>
public sealed record PersonShareRequest(Dictionary<string, PersonShareChoice?>? People);

/// <summary>Several of the user's people at once, for one person at home: those they see from now on, and those they don't any more.</summary>
public sealed record PeopleShareRequest(string? Person, List<string>? Add, List<string>? Remove = null, string? Level = null);

/// <summary>
/// People in the user's own contacts shared at home, one by one and person by person (docs/architecture/household.md, "Sharing
/// people"). This is their Delta's side: it keeps what they picked and sends the house a copy that follows the contacts, with no
/// more in it than somebody there may see.
/// </summary>
/// <remarks>
/// Only who an Open workspace of the user's own knows. What Delta only noticed, what's going on with someone, the card's notes,
/// and how the two are in touch are never sent.
/// </remarks>
public sealed class PersonShares(DeltaOptions options, WorkspaceHub hub, EngineForward forward, SharingView sharing, PeopleIndex index, ILogger<PersonShares> log) : Job
{
    private readonly HouseCopy _copy = new(options, hub, forward, log, MemberAccess.SharedPeoplePage);
    private readonly Lock _choose = new();

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/person-shares", (PersonShares shares) => Results.Ok(shares.State()));
        api.MapPut("/person-shares", async (PeopleShareRequest request, PersonShares shares, CancellationToken ct) => Answer(await shares.ChooseAsync(request, ct)));
        api.MapGet("/person-shares/{gid}", (string gid, PersonShares shares) => shares.State(Uri.UnescapeDataString(gid)) is { } state ? Results.Ok(state) : Results.NotFound());
        api.MapPut("/person-shares/{gid}", async (string gid, PersonShareRequest request, PersonShares shares, CancellationToken ct) =>
            Answer(await shares.ChooseAsync(Uri.UnescapeDataString(gid), request, ct)));

        static IResult Answer((string? Error, bool Moving) done) => done.Error is null ? Results.Ok(new { ok = true, moving = done.Moving }) : Results.BadRequest(new { error = done.Error });
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PassAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning(ex, "Keeping shared people the same failed; trying again shortly.");
            }
            await Task.Delay(HouseCopy.Listen, stoppingToken);
        }
    }

    // ---- who there is ----------------------------------------------------------------------------------------------------

    /// <summary>One of the user's own people, from the workspaces that may be shared from.</summary>
    /// <param name="Records">Theirs there, contact cards first.</param>
    private sealed record Own(List<PictureRecord> Records)
    {
        public string Gid => Records[0].Id.ToString();

        public string Name => First("name")!;

        public string? First(string field) => Records.Select(r => (string?)r.Content![field]).FirstOrDefault(v => v is { Length: > 0 });

        public List<string> Texts(string field) => [.. Records.SelectMany(r => (r.Content![field] as JsonArray ?? []).Select(n => (string?)n)).OfType<string>()
            .Where(v => v.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];

        /// <summary>What Delta keeps about them (what it only noticed waits for the user, and isn't here).</summary>
        public List<(string Topic, string Text)> Facts => [.. Records.SelectMany(r => (r.Content!["facts"] as JsonArray ?? []).OfType<JsonObject>())
            .Select(f => (Topic: (string?)f["topic"] ?? "", Text: (string?)f["text"] ?? "")).Where(f => f.Text.Length > 0).DistinctBy(f => f.Text)];

        public bool Is(string gid) => Records.Any(r => r.Id.ToString() == gid);
    }

    /// <summary>Who else at home may see calendars, and birthdays with them.</summary>
    public List<HousePerson> With => options.HasHouse ? [.. sharing.Among(options.House, Areas.Calendars)] : [];

    private string? WhyNot() => !options.HasHouse ? "The house needs a workspace of its own first."
        : With.Count == 0 ? "Nobody else at home may see calendars and birthdays yet. Whoever runs the server turns calendars on in Settings, under People." : null;

    private HashSet<string> Sources() => [.. hub.Linked().Where(w => w.Open && w.Name != options.House).Select(w => w.Name)];

    private static Own? Of(IndexedPerson person, HashSet<string> sources) =>
        !person.Me && person.Named.Where(r => sources.Contains(r.Owner)).ToList() is { Count: > 0 } records ? new Own(records) : null;

    private List<Own> Mine()
    {
        var sources = Sources();
        return [.. index.Everyone().Select(p => Of(p, sources)).OfType<Own>().OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)];
    }

    private List<StoredPersonShare> Rows()
    {
        using var db = DeltaDb.Open(options);
        return [.. db.PersonShares.AsNoTracking().OrderBy(s => s.Id)];
    }

    private static StoredPersonShare? Seen(List<StoredPersonShare> rows, Own of, string person) => rows.LastOrDefault(r => r.Person == person && of.Is(r.Gid));

    /// <summary>
    /// Who <paramref name="said"/> could mean among the user's own: a global id, a whole name or nickname, what they are to the
    /// user, or else words of the name.
    /// </summary>
    public List<(string Gid, string Name, List<string> Facts)> Find(string said)
    {
        var name = said.Trim();
        var plain = name.StartsWith("my ", StringComparison.OrdinalIgnoreCase) ? name[3..].Trim() : name;
        if (plain.Length == 0)
        {
            return [];
        }
        var mine = Mine();
        bool Same(string? a) => a?.Replace('_', ' ').Equals(plain, StringComparison.OrdinalIgnoreCase) == true;
        var found = mine.Where(p => p.Is(name)).ToList();
        if (found.Count == 0)
        {
            found = [.. mine.Where(p => Same(p.Name) || p.Texts("nicknames").Any(Same) || Same(p.First("relation")))];
        }
        if (found.Count == 0)
        {
            var words = plain.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            found = [.. mine.Where(p => words.All(w => p.Name.Split(' ').Contains(w, StringComparer.OrdinalIgnoreCase)))];
        }
        return [.. found.Select(p => (p.Gid, p.Name, p.Facts.Select(f => f.Text).ToList()))];
    }

    // ---- what the user picks ---------------------------------------------------------------------------------------------

    /// <summary>The user's people and who sees each, and who could, for the page that asks.</summary>
    public JsonObject State()
    {
        var (with, rows) = (With, Rows());
        JsonObject Row(Own p) => new()
        {
            ["gid"] = p.Gid, ["name"] = p.Name, ["relation"] = p.First("relation"), ["birthday"] = p.First("birthday"),
            ["to"] = new JsonObject(with.Select(w => (w.Id, Seen(rows, p, w.Id)?.Level)).Where(x => x.Level is not null).Select(x => KeyValuePair.Create(x.Id, (JsonNode?)x.Level))),
        };
        return new JsonObject
        {
            ["why"] = WhyNot(), ["problem"] = _copy.Problem,
            ["with"] = new JsonArray([.. with.Select(p => (JsonNode)new JsonObject { ["id"] = p.Id, ["name"] = p.Said })]),
            ["people"] = with.Count == 0 ? new JsonArray() : new JsonArray([.. Mine().Select(p => (JsonNode)Row(p))]),
        };
    }

    /// <summary>One of them, with what each at home sees and what could be told besides; null when they aren't the user's to share.</summary>
    public JsonObject? State(string gid)
    {
        if (Mine().FirstOrDefault(p => p.Is(gid)) is not { } x)
        {
            return null;
        }
        var rows = Rows();
        JsonObject Row(HousePerson p)
        {
            var row = Seen(rows, x, p.Id);
            return new JsonObject
            {
                ["id"] = p.Id, ["name"] = p.Said, ["level"] = row?.Level ?? "",
                ["facts"] = new JsonArray([.. x.Facts.Where(f => row?.Facts.Contains(f.Text) == true).Select(f => (JsonNode)f.Text)]),
            };
        }
        return new JsonObject
        {
            ["name"] = x.Name, ["relation"] = x.First("relation"), ["birthday"] = x.First("birthday"), ["why"] = WhyNot(), ["problem"] = _copy.Problem,
            ["facts"] = new JsonArray([.. x.Facts.Select(f => (JsonNode)new JsonObject { ["topic"] = f.Topic, ["text"] = f.Text })]),
            ["with"] = new JsonArray([.. With.Select(p => (JsonNode)Row(p))]),
        };
    }

    private string? Problem(IEnumerable<string> people, IEnumerable<string?> levels) =>
        levels.Any(l => l is { Length: > 0 } && !PersonLevels.All.Contains(l)) ? "Say for each person what they see: birthday or contact."
            : people.Any(p => With.All(w => w.Id != p)) ? WhyNot() ?? "That isn't someone at home who may see birthdays." : null;

    /// <param name="facts">Null: what's told besides stays as it is.</param>
    private static void Set(DeltaDb db, Own of, string person, string level, List<string>? facts)
    {
        var had = db.PersonShares.Where(s => s.Person == person).OrderBy(s => s.Id).AsEnumerable().Where(s => of.Is(s.Gid)).ToList();
        if (level.Length == 0)
        {
            db.PersonShares.RemoveRange(had);
            return;
        }
        if (had.Count == 0)
        {
            had.Add(new StoredPersonShare { Person = person });
            db.PersonShares.Add(had[0]);
        }
        var row = had[^1];
        db.PersonShares.RemoveRange(had[..^1]);
        (row.Level, row.Gid, row.Name, row.Facts) = (level, of.Gid, of.Name, facts ?? row.Facts);
    }

    /// <summary>The user picked who sees one of their people. <c>Moving</c>: it's on its way.</summary>
    public async Task<(string? Error, bool Moving)> ChooseAsync(string gid, PersonShareRequest request, CancellationToken ct)
    {
        if (Mine().FirstOrDefault(p => p.Is(gid)) is not { } x)
        {
            return ("That isn't someone in your own contacts, or they aren't there any more.", false);
        }
        var people = request.People ?? [];
        if (Problem(people.Keys, people.Values.Select(p => p?.Level)) is { } problem)
        {
            return (problem, false);
        }
        var texts = x.Facts.Select(f => f.Text).ToHashSet(StringComparer.Ordinal);
        if (people.Values.SelectMany(p => p?.Facts ?? []).Any(f => !texts.Contains(f)))
        {
            return ("Something Delta keeps about them changed in the meantime. Look again.", false);
        }
        lock (_choose)
        {
            using var db = DeltaDb.Open(options);
            foreach (var p in With)
            {
                var choice = people.GetValueOrDefault(p.Id);
                Set(db, x, p.Id, choice?.Level ?? "", [.. (choice?.Facts ?? []).Distinct()]);
            }
            db.SaveChanges();
        }
        return (null, !await NowAsync(ct));
    }

    /// <summary>The user picked several at once for one person at home. What that one sees of the rest stays.</summary>
    public async Task<(string? Error, bool Moving)> ChooseAsync(PeopleShareRequest request, CancellationToken ct)
    {
        var level = request.Level is { Length: > 0 } l ? l : PersonLevels.Birthday;
        if (request.Person is not { } person)
        {
            return ("Say who at home it's for.", false);
        }
        if (Problem([person], [level]) is { } problem)
        {
            return (problem, false);
        }
        var mine = Mine();
        Own? Named(string gid) => mine.FirstOrDefault(p => p.Is(gid));
        if ((request.Add ?? []).Any(g => Named(g) is null))
        {
            return ("One of them isn't in your own contacts any more. Look again.", false);
        }
        lock (_choose)
        {
            using var db = DeltaDb.Open(options);
            foreach (var x in (request.Remove ?? []).Select(Named).OfType<Own>().DistinctBy(o => o.Gid))
            {
                Set(db, x, person, "", null);
            }
            foreach (var x in (request.Add ?? []).Select(Named).OfType<Own>().DistinctBy(o => o.Gid))
            {
                Set(db, x, person, level, null);
            }
            db.SaveChanges();
        }
        return (null, !await NowAsync(ct));
    }

    // ---- the copy at home ------------------------------------------------------------------------------------------------

    /// <summary>One round: what's at home is what's picked, and as it is now. Whether the house has it so.</summary>
    public Task<bool> PassAsync(CancellationToken ct, bool force = false) => _copy.PassAsync(ToHouse, force, ct);

    public Task<bool> NowAsync(CancellationToken ct) => _copy.NowAsync(ToHouse, ct);

    /// <summary>Everyone who's shared, as the house gets them: nothing of someone that nobody there may see. Null: nobody is.</summary>
    private JsonNode? ToHouse()
    {
        var (with, rows) = (With, Rows());
        if (with.Count == 0 || rows.Count == 0)
        {
            return null;
        }
        var list = new List<HandedPerson>();
        foreach (var p in Mine())
        {
            var facts = p.Facts.Select(f => f.Text).ToList();
            var to = with.Select(w => (w.Id, Row: Seen(rows, p, w.Id))).Where(x => x.Row is not null)
                .ToDictionary(x => x.Id, x => new HandedTo(x.Row!.Level, [.. facts.Where(x.Row.Facts.Contains)]));
            if (to.Count > 0)
            {
                list.Add(new HandedPerson(HouseCopy.NameOf(p.Gid), p.Name, to, p.First("relation"), p.First("birthday"), p.Texts("nicknames"), p.Texts("emails"), p.Texts("phones"),
                    p.First("city"), p.First("organization")).Told(to.Values.Any(t => t.Level == PersonLevels.Contact) ? PersonLevels.Contact : PersonLevels.Birthday));
            }
        }
        return list.Count == 0 ? null : JsonSerializer.SerializeToNode(new SharedPeopleRequest([.. list.OrderBy(p => p.Key, StringComparer.Ordinal)]), JsonSerializerOptions.Web);
    }

    // ---- what the pages say of it ----------------------------------------------------------------------------------------

    /// <summary>For each person: their id when they're the user's to share, and who sees them ("Shared with Jordan"); null when nobody else does.</summary>
    public Func<IndexedPerson, (string? Gid, string? Seen)> Sayer()
    {
        var with = With;
        if (with.Count == 0)
        {
            return _ => (null, null);
        }
        var (sources, rows) = (Sources(), Rows());
        return person => Of(person, sources) is not { } x ? (null, null)
            : (x.Gid, with.Where(w => Seen(rows, x, w.Id) is not null).Select(w => w.Said).ToList() is { Count: > 0 } see ? $"Shared with {Doing.And(see)}" : null);
    }
}

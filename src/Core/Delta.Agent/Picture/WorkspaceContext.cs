using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Delta.Workspaces;

namespace Delta.Agent.Picture;

/// <summary>
/// What Delta sends a workspace about the others (docs/orchestrator.md, the "context" message), as far as its settings let
/// it receive (<see cref="WorkspaceSettings.Receives"/>). So far: the <b>directory</b>, who's who from the other
/// workspaces' people (the phone's contacts, and whoever an Open workspace knows), so HGC's mail triage knows Hazel E. is
/// Hazel Ellis and not bulk mail. Each context has a version: the workspace asks with the one it has, and gets the
/// whole context only when it changed.
/// </summary>
public sealed class WorkspaceContext(PeopleIndex people, Suggestions? suggestions = null, ThreadStore? thread = null,
    CalendarReader? calendar = null, Others? others = null, DeltaOptions? options = null, PictureStore? picture = null, ShareStore? shares = null)
{
    /// <summary>How far ahead (and back) busy times go.</summary>
    public const int BusyDays = 30;

    /// <summary>
    /// The context for <paramref name="workspace"/>: each part its settings let in, and nothing else. Busy times are every
    /// other workspace's and Delta's own calendar, with titles only when it may receive them. Throws when the calendar can't be
    /// read (the workspace keeps what it has rather than take a context without them).
    /// </summary>
    public async Task<JsonObject> ForAsync(string workspace, WorkspaceSettings settings, CancellationToken ct)
    {
        var context = new JsonObject();
        if (settings.Receives("directory"))
        {
            context["directory"] = Directory(workspace);
        }
        if (settings.Receives("howIWork") && suggestions is not null)
        {
            context["howIWork"] = new JsonArray([.. suggestions.Lessons().Select(l => (JsonNode)l.Text)]);
        }
        if (settings.Receives("aboutYou") && thread is not null)
        {
            context["aboutYou"] = new JsonArray([.. thread.ProfileFacts().Select(f => (JsonNode)f.Text)]);
        }
        if (settings.Receives("busy") && calendar is not null && options is not null)
        {
            context["busy"] = await BusyAsync(workspace, settings.Receives("titles"), ct);
        }
        // Your open loops, for a Sealed workspace to link its own to (an Open one's are grouped here, by Delta).
        if (settings.Receives("loops") && !settings.Open && picture is not null)
        {
            var copies = shares?.Copies() ?? [];
            context["loops"] = new JsonArray([.. picture.Records(RecordKinds.Loop)
                .Where(r => r.Owner != workspace && !copies.ContainsKey(r.Id.ToString()) && !r.Deleted && r.Content is not null && r.IsOpen())
                .OrderBy(r => r.Id.ToString(), StringComparer.Ordinal)
                .Select(r => (JsonNode)new JsonObject
                {
                    ["gid"] = r.Id.ToString(), ["what"] = (string?)r.Content!["what"], ["person"] = (string?)r.Content["person"],
                    ["direction"] = r.Direction().Name(),
                })]);
        }
        // What's the same on every workspace, whatever it receives: the embedding model, so search scores compare across them.
        // And who you are (what Delta knows, YouStore): your name, which every workspace's model may see, the names and email
        // addresses that are yours, your post office, box and where packages go, so no workspace's app has to carry them.
        if (options is not null)
        {
            context["machine"] = new JsonObject { ["embeddingModel"] = options.EmbeddingModel };
            context["you"] = You(options);
        }
        // How to read, tuned on the Open workspaces' corrections with Delta's: an Open one uses them, a Sealed one starts from them.
        if (settings.Receives("rules") && options is not null)
        {
            context["rules"] = new JsonObject
            {
                ["guidance"] = options.ExtractionGuidance,
                ["reviewMinScore"] = Math.Round(options.ReviewMinScore, 2),
            };
        }
        context["version"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(context.ToJsonString())))[..16];
        return context;
    }

    /// <summary>Who the user is, as Delta knows it (<see cref="YouStore"/>): their names, time zone, addresses and post office.</summary>
    public static JsonObject You(DeltaOptions options) => options.You.ToJson();

    /// <summary>The directory alone (no calendar): what <see cref="OwnDirectory"/> and the tests take.</summary>
    public JsonObject For(string workspace, WorkspaceSettings settings)
    {
        var context = new JsonObject();
        if (settings.Receives("directory"))
        {
            context["directory"] = Directory(workspace);
        }
        context["version"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(context.ToJsonString())))[..16];
        return context;
    }

    /// <summary>
    /// Busy times from today for <see cref="BusyDays"/> days: Delta's own calendar (not the calendars that are this
    /// workspace's) and the other workspaces' events, as start and end with their offset; a title only with <paramref name="titles"/>.
    /// </summary>
    private async Task<JsonArray> BusyAsync(string workspace, bool titles, CancellationToken ct)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(options!.You.TimeZone);
        var today = TimeZoneInfo.ConvertTime(DateTimeOffset.Now, zone).Date;
        var owners = Compartments.Owners.For(options);
        var all = CalendarEvent.Join(await calendar!.EventsAsync(today, today.AddDays(BusyDays), ct), others?.Events(today, today.AddDays(BusyDays)) ?? []);
        // Not what's on this workspace's own calendars (it has those), whether Delta reads them or it does.
        var busy = all.Where(e => !e.OnWorkspace(workspace) && !e.Calendar.Split(',').Any(c => !c.StartsWith("workspace:", StringComparison.Ordinal) && owners.OfCalendar(c) == workspace));
        return new JsonArray([.. busy.OrderBy(e => e.Start).Select(e => (JsonNode)new JsonObject
        {
            ["start"] = new DateTimeOffset(e.Start, zone.GetUtcOffset(e.Start)).ToString("o"),
            ["end"] = new DateTimeOffset(e.End, zone.GetUtcOffset(e.End)).ToString("o"),
            ["allDay"] = e.AllDay,
            ["title"] = titles ? e.Title : null,
        })]);
    }

    /// <summary>
    /// Every person the other workspaces know by name, one card per person (the people index joined their records): its id the
    /// person id, its addresses and numbers from every other workspace that knows them. What the workspace knows itself isn't
    /// sent back to it; a Sealed workspace's people have no names here, so they're never in it.
    /// </summary>
    public JsonArray Directory(string workspace)
    {
        static JsonArray Merged(IEnumerable<PictureRecord> records, string field) => new([.. records
            .SelectMany(r => (r.Content![field] as JsonArray ?? []).Select(n => (string?)n)).OfType<string>().Where(v => v.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(v => (JsonNode)v)]);
        var list = new JsonArray();
        foreach (var person in people.Everyone())
        {
            var theirs = person.Named.Where(r => r.Owner != workspace).ToList();
            if (theirs.Count == 0)
            {
                continue;
            }
            list.Add(new JsonObject
            {
                ["id"] = person.Id,
                ["name"] = (string?)theirs[0].Content!["name"],
                ["nicknames"] = Merged(theirs, "nicknames"),
                ["emails"] = Merged(theirs, "emails"),
                ["phones"] = Merged(theirs, "phones"),
                ["birthday"] = theirs.Select(r => (string?)r.Content!["birthday"]).FirstOrDefault(b => b is { Length: > 0 }),
                ["me"] = person.Me,
            });
        }
        return list;
    }

    /// <summary>The directory as contact cards (in the workspace that received it).</summary>
    public static List<PersonCard> Cards(JsonNode? directory)
    {
        static List<string> Strings(JsonNode? node) => [.. (node as JsonArray ?? []).Select(n => (string?)n).OfType<string>().Where(s => s.Length > 0)];
        var cards = new List<PersonCard>();
        foreach (var d in (directory as JsonArray ?? []).OfType<JsonObject>())
        {
            if ((string?)d["id"] is not { Length: > 0 } id || (string?)d["name"] is not { Length: > 0 } name)
            {
                continue;
            }
            int? month = null, day = null;
            if ((string?)d["birthday"] is { Length: 5 } b && int.TryParse(b[..2], out var m) && int.TryParse(b[3..], out var dd))
            {
                (month, day) = (m, dd);
            }
            cards.Add(new PersonCard($"directory:{id}", name, Strings(d["nicknames"]), month, day, null, [], Strings(d["emails"]),
                Strings(d["phones"]), null, null, null, (bool?)d["me"] == true));
        }
        return cards;
    }
}

/// <summary>
/// Delta takes the other workspaces' people as its own contacts' directory, so its birthdays, gift errands, name lookups and
/// chat know the people the Open workspaces have in their contacts, with what each is to the user, where they work and live,
/// and their card's notes (<see cref="PeopleCards"/>): "my wife" and "Mom" resolve as they did before the move. Looked up
/// after the user's own contacts (when Delta still has an engine), never published back.
/// </summary>
public sealed class OwnDirectory(PeopleIndex people, Contacts contacts, Compartments.Owners owners, ILogger<OwnDirectory> log,
    DeltaOptions? options = null) : Job
{
    private string? _have;

    /// <summary>Takes the directory when it changed since the last time; true when it did.</summary>
    public bool Refresh()
    {
        var cards = PeopleCards.For(people.Everyone(), owners.Self, options?.You.Name ?? "");
        var version = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(
            cards.Select(c => new { c.ResourceName, c.Name, c.Nicknames, c.BirthMonth, c.BirthDay, Relations = c.Relations.Select(r => $"{r.Person}:{r.Type}"),
                c.Emails, c.Phones, c.City, c.Organization, c.Notes, c.IsMe })))))[..16];
        if (version == _have)
        {
            return false;
        }
        contacts.SetDirectory(cards);
        _have = version;
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(30), ct);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                Refresh();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Couldn't take the directory from the picture.");
            }
            await Task.Delay(TimeSpan.FromMinutes(5), ct);
        }
    }
}

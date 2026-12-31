using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Compartments;
using Delta.Agent.Data;
using Delta.Agent.Picture;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>What someone at home sees of a person in another's contacts.</summary>
public static class PersonLevels
{
    /// <summary>Their name, what they are to whoever shares them, and their birthday.</summary>
    public const string Birthday = "birthday";

    /// <summary>The same, with their numbers, email addresses, city and work.</summary>
    public const string Contact = "contact";

    /// <summary>From least to most.</summary>
    public static readonly string[] All = [Birthday, Contact];
}

/// <summary>
/// A person in the contacts of someone at home that they shared with others there (docs/architecture/household.md, "Sharing
/// people"): a copy that follows theirs, kept by who shares it.
/// </summary>
[PrimaryKey(nameof(Person), nameof(Key))]
public sealed class SharedContact
{
    /// <summary>Who shared it, by id; "" for whoever runs the workspace.</summary>
    public string Person { get; set; } = "";

    /// <summary>What their Delta calls it: nothing of where it is.</summary>
    public string Key { get; set; } = "";

    /// <summary>Who it is (<see cref="HandedPerson"/>), as JSON.</summary>
    public string Given { get; set; } = "{}";

    public HandedPerson? Now() => JsonSerializer.Deserialize<HandedPerson>(Given, JsonSerializerOptions.Web);
}

/// <summary>What one of the others sees of a person.</summary>
/// <param name="Facts">What's told of them besides, in the words it was kept in: only what was picked for this one.</param>
public sealed record HandedTo(string Level, List<string>? Facts = null);

/// <param name="To">What each of the others sees, by id. Whoever isn't in it sees nothing.</param>
/// <param name="Relation">What they are to whoever shares them ("sister"), never to the one who sees it.</param>
/// <param name="Birthday">MM-dd.</param>
/// <param name="Nicknames">Null when nobody it's shared with sees how to reach them; so is the rest.</param>
public sealed record HandedPerson(string Key, string Name, Dictionary<string, HandedTo> To, string? Relation = null, string? Birthday = null,
    List<string>? Nicknames = null, List<string>? Emails = null, List<string>? Phones = null, string? City = null, string? Organization = null)
{
    public HandedPerson Told(string level) => level == PersonLevels.Contact ? this
        : this with { Nicknames = null, Emails = null, Phones = null, City = null, Organization = null };
}

/// <summary>Everyone someone shares, as their Delta sends it to the house: who isn't in it goes.</summary>
public sealed record SharedPeopleRequest(List<HandedPerson>? People);

/// <summary>The people that those at home shared with each other from their own contacts, on the house's side: what each of them sees of the others'.</summary>
/// <param name="nameOf">What the others call someone.</param>
/// <param name="poke">Something changed that the others' Deltas should hear of.</param>
public sealed class HousePeople(DeltaOptions options, Func<string, string?>? nameOf = null, Action? poke = null)
{
    /// <summary>The most people of one person that are kept.</summary>
    public const int Most = 1000;

    /// <summary>What <paramref name="viewer"/> sees of the others' people, with whose each is.</summary>
    public List<(string Person, string Name, HandedPerson Of, HandedTo To)> For(string viewer)
    {
        if (!options.Engine)
        {
            return [];
        }
        using var db = EngineDb.Open(options);
        var list = new List<(string, string, HandedPerson, HandedTo)>();
        foreach (var row in db.SharedContacts.AsNoTracking().Where(p => p.Person != viewer).OrderBy(p => p.Person).ThenBy(p => p.Key).AsEnumerable())
        {
            if (nameOf?.Invoke(row.Person) is { Length: > 0 } name  // still here
                && row.Now() is { } p && p.To.GetValueOrDefault(viewer) is { } to && PersonLevels.All.Contains(to.Level))
            {
                list.Add((row.Person, name, p.Told(to.Level), to));
            }
        }
        return list;
    }

    /// <summary>Takes who <paramref name="person"/> shares now, in place of who they shared before. Why not, when it makes no sense.</summary>
    public string? Take(string person, SharedPeopleRequest request)
    {
        var given = request.People ?? [];
        if (given.Any(p => p is not { Key.Length: > 0, Name.Length: > 0, To: not null } || p.To.Values.Any(t => t is null)) || given.Select(p => p.Key).Distinct().Count() != given.Count)
        {
            return "Those aren't people.";
        }
        static string? Clip(string? text, int most) => text is null ? null : Quarantine.Clip(text, most);
        static List<string>? Few(List<string>? texts, int most) => texts is null ? null : [.. texts.OfType<string>().Take(20).Select(t => Quarantine.Clip(t, most))];
        using (var db = EngineDb.Open(options))
        {
            using var tx = db.Database.BeginTransaction();
            db.SharedContacts.Where(p => p.Person == person).ExecuteDelete();
            db.SharedContacts.AddRange(given.Take(Most).Select(p => new SharedContact
            {
                Person = person, Key = p.Key,
                Given = JsonSerializer.Serialize(p with
                {
                    To = p.To.Where(t => t.Key != person && PersonLevels.All.Contains(t.Value.Level)).ToDictionary(t => t.Key, t => t.Value with { Facts = Few(t.Value.Facts, 300) }),
                    Name = Quarantine.Clip(p.Name, 100), Relation = Clip(p.Relation, 40), Birthday = PeopleOfOthers.Day(p.Birthday) is null ? null : p.Birthday,
                    Nicknames = Few(p.Nicknames, 60), Emails = Few(p.Emails, 200), Phones = Few(p.Phones, 40), City = Clip(p.City, 100), Organization = Clip(p.Organization, 100),
                }, JsonSerializerOptions.Web),
            }));
            db.SaveChanges();
            tx.Commit();
        }
        poke?.Invoke();
        return null;
    }

    /// <summary>Everyone someone shared goes: they stopped, or they aren't a member any more.</summary>
    public void Forget(string person)
    {
        using (var db = EngineDb.Open(options))
        {
            db.SharedContacts.Where(p => p.Person == person).ExecuteDelete();
        }
        poke?.Invoke();
    }

    /// <summary>The same for everyone who isn't among <paramref name="here"/> (or whoever runs it).</summary>
    public void Keep(IReadOnlyCollection<string> here)
    {
        List<string> gone;
        using (var db = EngineDb.Open(options))
        {
            gone = [.. db.SharedContacts.Select(p => p.Person).Distinct().AsEnumerable().Where(p => p.Length > 0 && !here.Contains(p))];
        }
        gone.ForEach(Forget);
    }

    public static void Map(RouteGroupBuilder api)
    {
        // Whoever sends it, it's theirs: only they replace it or take it back.
        api.MapPut("/shared-people", (SharedPeopleRequest request, HousePeople house) =>
            house.Take(Viewer.Current ?? "", request) is { } problem ? Results.BadRequest(new { error = problem }) : Results.Ok(new { ok = true }));
        api.MapDelete("/shared-people", (HousePeople house) =>
        {
            house.Forget(Viewer.Current ?? "");
            return Results.Ok(new { ok = true });
        });
    }
}

/// <summary>
/// The others' people as each person's Delta gets them, never someone's own. A kind of their own, not <see cref="RecordKinds.Person"/>:
/// they aren't joined to the user's own people, and never go on to the user's other workspaces as who the user knows.
/// </summary>
public sealed class HousePersonProjector(HousePeople house, Owners owners, RecordShape shape) : IProjector
{
    public string Kind => RecordKinds.SharedPerson;

    public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct) => ProjectForAsync("", ct);

    public Task<IReadOnlyList<PictureRecord>?> ProjectForAsync(string person, CancellationToken ct)
    {
        static JsonArray Texts(List<string>? texts) => new([.. (texts ?? []).Select(t => (JsonNode)t)]);
        return Task.FromResult<IReadOnlyList<PictureRecord>?>([.. house.For(person).Select(x => shape.Make(
            ItemId.Of(owners.Self, Kind, HouseDeliveryProjector.LocalOf(x.Person, x.Of.Key)), new JsonObject { ["level"] = x.To.Level }, new JsonObject
            {
                ["whose"] = x.Name, ["name"] = x.Of.Name, ["relation"] = x.Of.Relation, ["birthday"] = x.Of.Birthday, ["nicknames"] = Texts(x.Of.Nicknames),
                ["emails"] = Texts(x.Of.Emails), ["phones"] = Texts(x.Of.Phones), ["city"] = x.Of.City, ["organization"] = x.Of.Organization, ["facts"] = Texts(x.To.Facts),
            }))]);
    }
}

/// <summary>Someone in the contacts of another at home, as they share them with the user.</summary>
/// <param name="Whose">Who shares them.</param>
/// <param name="Relation">What they are to that one.</param>
public sealed record TheirPerson(string Gid, string Whose, string Name, string? Relation, string? Birthday, List<string> Nicknames, List<string> Emails, List<string> Phones,
    string? City, string? Organization, List<string> Facts)
{
    /// <summary>"Robin's sister", or "from Robin's contacts".</summary>
    public string Who => Relation is { Length: > 0 } r ? $"{Whose}'s {r.Replace('_', ' ')}" : $"from {Whose}'s contacts";

    /// <summary>All that's shared of them, for the model.</summary>
    public string Describe(DateTime today)
    {
        var parts = new List<string>();
        if (PeopleOfOthers.Next(Birthday, today) is { } next)
        {
            parts.Add($"birthday {next.ToString("MMMM d", CultureInfo.InvariantCulture)}{DeltaTools.DaysOff(next, today)}");
        }
        void Say(string what, IEnumerable<string?> texts)
        {
            if (string.Join(", ", texts.Where(t => t is { Length: > 0 })) is { Length: > 0 } said)
            {
                parts.Add($"{what} {said}");
            }
        }
        Say("goes by", Nicknames);
        Say("works at", [Organization]);
        Say("lives in", [City]);
        Say("email", Emails);
        Say("phone", Phones);
        parts.AddRange(Facts);
        return $"{Name} ({Who}){(parts.Count > 0 ? ": " + string.Join("; ", parts) : "")}";
    }
}

/// <summary>Looking up the people others share with the user.</summary>
public static class PeopleOfOthers
{
    public static (int Month, int Day)? Day(string? birthday) => birthday is { Length: 5 } b && b[2] == '-' && int.TryParse(b[..2], NumberStyles.None, CultureInfo.InvariantCulture, out var m)
        && int.TryParse(b[3..], NumberStyles.None, CultureInfo.InvariantCulture, out var d) && m is >= 1 and <= 12 && d >= 1 && d <= DateTime.DaysInMonth(2024, m) ? (m, d) : null;

    /// <summary>The next time it's that day, today included (Feb 29 falls on Feb 28 in other years).</summary>
    public static DateTime? Next(string? birthday, DateTime today)
    {
        if (Day(birthday) is not { } on)
        {
            return null;
        }
        DateTime In(int year) => new(year, on.Month, Math.Min(on.Day, DateTime.DaysInMonth(year, on.Month)));
        return In(today.Year) is var next && next < today.Date ? In(today.Year + 1) : next;
    }

    /// <summary>
    /// Their birthdays in the next <paramref name="days"/> days, but not one the user knows already: the same name on the same
    /// day. Someone two of them share is said once.
    /// </summary>
    public static List<(TheirPerson Person, DateTime Next)> Birthdays(IEnumerable<TheirPerson> theirs, DateTime today, int days, IEnumerable<(string Name, DateTime Next)> known)
    {
        static bool Alike(string a, string b) => a.Contains(b, StringComparison.OrdinalIgnoreCase) || b.Contains(a, StringComparison.OrdinalIgnoreCase);
        var said = known.ToList();
        var list = new List<(TheirPerson, DateTime)>();
        foreach (var p in theirs)
        {
            if (Next(p.Birthday, today) is { } next && (next - today.Date).TotalDays <= days && !said.Any(k => k.Next.Date == next && Alike(k.Name, p.Name)))
            {
                said.Add((p.Name, next));
                list.Add((p, next));
            }
        }
        return [.. list.OrderBy(x => x.Item2)];
    }

    /// <summary>
    /// Those <paramref name="said"/> could mean: a name or nickname in it, or what they are to the one who shares them, with
    /// that one's name ("Robin's sister"; "my sister" is never someone else's).
    /// </summary>
    public static List<TheirPerson> Find(IEnumerable<TheirPerson> theirs, string said)
    {
        static HashSet<string> Words(string text) => [.. text.ToLowerInvariant().Replace("'s", "", StringComparison.Ordinal).Replace("’s", "", StringComparison.Ordinal)
            .Split([' ', ',', '.', '?', '!', '"', '\'', '_', '-'], StringSplitOptions.RemoveEmptyEntries)];
        var words = Words(said);
        return [.. theirs.Where(p => Words($"{p.Name} {string.Join(' ', p.Nicknames)}").Any(w => w.Length > 1 && words.Contains(w))
            || p.Relation is { Length: > 0 } r && Words(p.Whose).Overlaps(words) && Words(r).Overlaps(words))];
    }
}

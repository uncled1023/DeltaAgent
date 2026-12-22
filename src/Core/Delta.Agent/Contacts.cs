using System.Globalization;
using System.Text;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

public sealed record PersonCard(
    string ResourceName,
    string Name,
    IReadOnlyList<string> Nicknames,
    int? BirthMonth, int? BirthDay, int? BirthYear,
    IReadOnlyList<(string Person, string Type)> Relations,
    IReadOnlyList<string> Emails,
    IReadOnlyList<string> Phones,
    string? City,
    string? Organization,
    string? Notes,
    bool IsMe);

/// <summary>A contact as uploaded by the phone app (read from Android's contacts, which Google syncs).</summary>
public sealed record UploadedContact(string Id, string Name, List<string>? Nicknames, string? Birthday,
    List<UploadedRelation>? Relations, List<string>? Emails, List<string>? Phones, string? City,
    string? Organization, string? Notes, bool IsMe);

public sealed record UploadedRelation(string Name, string Type);

/// <summary>
/// The user's contacts, uploaded by the phone app (Android's contacts, synced from Google), and the directory Delta sends
/// (<see cref="StoredContact"/>). Lookups by name/nickname or by relationship ("my wife", "nephew").
/// Relationships come from the user's own profile card, from contacts that name the user in a
/// symmetric relation (spouse, sibling, friend...), and from contact notes.
/// </summary>
public sealed class Contacts(DeltaOptions options, ILogger<Contacts> log)
{
    private static readonly HashSet<string> RelationWords =
    [
        "wife", "husband", "spouse", "partner", "girlfriend", "boyfriend", "fiance", "fiancee",
        "mom", "mother", "dad", "father", "parent", "son", "daughter", "child", "kid",
        "brother", "sister", "sibling", "nephew", "niece", "aunt", "uncle", "cousin",
        "grandma", "grandmother", "grandpa", "grandfather", "grandson", "granddaughter",
        "stepson", "stepdaughter", "stepmom", "stepdad", "in-law", "boss", "manager", "assistant", "friend",
    ];

    /// <summary>
    /// The words a relation is also written as: a card's "spouse" is "my wife" or "my husband", its "mother" is "Mom". The
    /// phone's contacts and the workspaces' person records use the card's words; people say the others.
    /// </summary>
    private static readonly Dictionary<string, string[]> SaidAs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["wife"] = ["spouse", "partner", "domestic partner"], ["husband"] = ["spouse", "partner", "domestic partner"],
        ["spouse"] = ["wife", "husband", "partner"], ["partner"] = ["spouse", "wife", "husband", "girlfriend", "boyfriend"],
        ["mom"] = ["mother", "mum", "mama"], ["mother"] = ["mom", "mum"], ["dad"] = ["father", "papa"], ["father"] = ["dad"],
        ["parent"] = ["mother", "father", "mom", "dad"], ["kid"] = ["child", "son", "daughter"], ["child"] = ["son", "daughter", "kid"],
        ["grandma"] = ["grandmother"], ["grandmother"] = ["grandma"], ["grandpa"] = ["grandfather"], ["grandfather"] = ["grandpa"],
        ["sibling"] = ["brother", "sister"], ["fiance"] = ["fiancee"], ["fiancee"] = ["fiance"],
    };

    /// <summary>
    /// Whether a relation's type is what <paramref name="word"/> says: it has the word in it, or it's another word for it
    /// (only the whole type: "Mom" is the mother, not the grandmother).
    /// </summary>
    private static bool Says(string type, string word) =>
        type.Contains(word, StringComparison.OrdinalIgnoreCase)
        || SaidAs.TryGetValue(word, out var also) && also.Any(a => type.Trim().Equals(a, StringComparison.OrdinalIgnoreCase));

    /// <summary>Relations that read the same in both directions (if Robin's card says "spouse: Jordan", Robin is Jordan's spouse).</summary>
    private static readonly HashSet<string> Symmetric = ["spouse", "wife", "husband", "partner", "domestic partner", "friend", "sibling", "brother", "sister", "cousin"];

    private readonly Lock _gate = new();
    private List<PersonCard>? _cache;
    private List<PersonCard>? _own;

    public DateTimeOffset? LastSync { get; private set; }

    public int Count => OwnCards().Count(p => !p.IsMe);

    /// <summary>Replaces the stored contacts with the phone's current list.</summary>
    public int Upload(IReadOnlyList<UploadedContact> uploaded)
    {
        var people = uploaded
            .Where(c => !string.IsNullOrWhiteSpace(c.Name))
            .Select(c =>
            {
                var (month, day, year) = ParseBirthday(c.Birthday);
                return new PersonCard(c.Id, c.Name.Trim(), c.Nicknames ?? [], month, day, year,
                    (c.Relations ?? []).Where(r => !string.IsNullOrWhiteSpace(r.Name))
                        .Select(r => (r.Name.Trim(), (r.Type ?? "").Trim().ToLowerInvariant())).ToList(),
                    c.Emails ?? [], c.Phones ?? [], c.City, c.Organization, c.Notes, c.IsMe);
            })
            .ToList();
        Save(people);
        LastSync = DateTimeOffset.Now;
        log.LogInformation("Stored {Count} contacts from the phone.", people.Count(p => !p.IsMe));
        return people.Count(p => !p.IsMe);
    }

    /// <summary>Android birthdays: "1990-05-02", "--05-02" (no year) or "05-02".</summary>
    private static (int?, int?, int?) ParseBirthday(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return (null, null, null);
        }
        var parts = text.Trim().TrimStart('-').Split('-');
        try
        {
            return parts.Length switch
            {
                3 => (int.Parse(parts[1], CultureInfo.InvariantCulture), int.Parse(parts[2][..2], CultureInfo.InvariantCulture),
                      int.Parse(parts[0], CultureInfo.InvariantCulture) is var y and > 1800 ? y : null),
                2 => (int.Parse(parts[0], CultureInfo.InvariantCulture), int.Parse(parts[1][..2], CultureInfo.InvariantCulture), null),
                _ => (null, null, null),
            };
        }
        catch (FormatException)
        {
            return (null, null, null);
        }
    }

    // ---- lookups ------------------------------------------------------------

    /// <summary>Contacts matching a name, nickname or relationship word ("Milo", "my wife", "nephew").</summary>
    public List<(PersonCard Person, string? Relation)> Find(string query, int max = 5)
    {
        var people = All();
        if (people.Count == 0)
        {
            return [];
        }
        var words = Words(query);
        var results = new List<(PersonCard, string?)>();

        // Relationship words: resolve through the user's own relations, then contacts that list the user.
        foreach (var word in words.Where(RelationWords.Contains))
        {
            foreach (var (name, type) in Me()?.Relations ?? [])
            {
                if (Says(type, word) && ByName(name) is { } person)
                {
                    results.Add((person, type));
                }
                else if (Says(type, word))
                {
                    results.Add((new PersonCard("", name, [], null, null, null, [], [], [], null, null, null, false), type));
                }
            }
            // A contact whose card names the user in a symmetric relation ("spouse: Jordan" on Robin's card).
            foreach (var person in people.Where(p => !p.IsMe))
            {
                if (InverseRelation(person) is { } type && (type.Contains(word, StringComparison.OrdinalIgnoreCase)
                    || (word is "wife" or "husband" && type is "spouse" or "partner" or "domestic partner")))
                {
                    results.Add((person, type));
                }
            }
            foreach (var person in people.Where(p => !p.IsMe && p.Notes?.Contains(word, StringComparison.OrdinalIgnoreCase) == true))
            {
                results.Add((person, null));
            }
        }

        // Names and nicknames (whole words).
        foreach (var person in people.Where(p => !p.IsMe))
        {
            var tokens = Words(person.Name).Concat(person.Nicknames.SelectMany(Words)).ToHashSet();
            if (words.Any(w => w.Length >= 3 && tokens.Contains(w)))
            {
                results.Add((person, RelationTo(person)));
            }
        }
        return results.DistinctBy(r => r.Item1.Name).Take(max).ToList();
    }

    /// <summary>Contacts mentioned in a message by name/nickname or relationship, for context.</summary>
    public List<(PersonCard Person, string? Relation)> Mentioned(string text, int max = 3)
    {
        if (All().Count == 0)
        {
            return [];
        }
        // Only capitalized words count as names here (avoids "will", "mark", "may"...), plus relation words.
        var capitalized = text.Split([' ', ',', '.', '?', '!', '\'', '"', ':', ';'], StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length >= 3 && char.IsUpper(w[0]));
        var relations = Words(text).Where(RelationWords.Contains);
        var query = string.Join(' ', capitalized.Concat(relations));
        return query.Length == 0 ? [] : Find(query, max);
    }

    /// <param name="ownOnly">
    /// Only the user's own cards, not the directory's people: for a check that raises something (the workspace that has the
    /// person in its contacts raises their birthday; the others would only say it again).
    /// </param>
    public List<(PersonCard Person, DateTime Next, int Days)> UpcomingBirthdays(DateTime today, int days, bool ownOnly = false)
    {
        var list = new List<(PersonCard, DateTime, int)>();
        foreach (var p in (ownOnly ? OwnCards() : All()).Where(p => p.BirthMonth is not null && p.BirthDay is not null))
        {
            var next = SafeDate(today.Year, p.BirthMonth!.Value, p.BirthDay!.Value);
            if (next < today.Date)
            {
                next = SafeDate(today.Year + 1, p.BirthMonth.Value, p.BirthDay.Value);
            }
            var diff = (next - today.Date).Days;
            if (diff <= days)
            {
                list.Add((p, next, diff));
            }
        }
        return list.OrderBy(x => x.Item3).ToList();
    }

    public string Describe(PersonCard p, string? relation, DateTime today)
    {
        var sb = new StringBuilder(p.Name);
        if (relation is { Length: > 0 })
        {
            sb.Append(CultureInfo.InvariantCulture, $" ({options.You.Name}'s {relation})");
        }
        if (p.Nicknames.Count > 0)
        {
            sb.Append(", goes by ").Append(string.Join("/", p.Nicknames));
        }
        if (p.BirthMonth is { } m && p.BirthDay is { } d)
        {
            var next = SafeDate(today.Year, m, d);
            if (next < today.Date)
            {
                next = SafeDate(today.Year + 1, m, d);
            }
            var days = (next - today.Date).Days;
            sb.Append(CultureInfo.InvariantCulture, $"; birthday {new DateTime(2000, m, d):MMMM d}");
            if (p.BirthYear is { } y)
            {
                sb.Append(CultureInfo.InvariantCulture, $" (turns {next.Year - y})");
            }
            sb.Append(days == 0 ? ", today" : days == 1 ? ", tomorrow" : $", in {days} days");
        }
        if (p.Organization is { Length: > 0 })
        {
            sb.Append("; works at ").Append(p.Organization);
        }
        if (p.City is { Length: > 0 })
        {
            sb.Append("; lives in ").Append(p.City);
        }
        if (p.Emails.Count > 0)
        {
            sb.Append("; email ").Append(p.Emails[0]);
        }
        if (p.Phones.Count > 0)
        {
            sb.Append("; phone ").Append(p.Phones[0]);
        }
        if (p.Notes is { Length: > 0 })
        {
            sb.Append("; notes: ").Append(p.Notes.Length > 200 ? p.Notes[..200] + "…" : p.Notes);
        }
        return sb.ToString();
    }

    /// <summary>A contact whose email matches (for email triage: is this sender someone the user knows?).</summary>
    /// <summary>The contact with this phone number (compared on the last 10 digits, so formatting and +1 don't matter).</summary>
    public PersonCard? ByPhone(string number)
    {
        var digits = PhoneDigits(number);
        return digits.Length < 7 ? null : All().FirstOrDefault(p => !p.IsMe && p.Phones.Any(ph => PhoneDigits(ph) == digits));
    }

    /// <summary>A phone number's last 10 digits ("" if it has fewer than 7, e.g. a name).</summary>
    public static string PhoneDigits(string? number)
    {
        var digits = new string((number ?? "").Where(char.IsDigit).ToArray());
        return digits.Length < 7 ? "" : digits.Length > 10 ? digits[^10..] : digits;
    }

    public PersonCard? ByEmail(string email) =>
        All().FirstOrDefault(p => !p.IsMe && p.Emails.Any(e => e.Equals(email, StringComparison.OrdinalIgnoreCase)));

    private PersonCard? Me() => All().FirstOrDefault(p => p.IsMe);

    /// <summary>
    /// The contact a name read somewhere (a meeting, an email, a text) plainly is, or null when it isn't plainly one (then the
    /// name stays as written). Unlike <see cref="Find"/>, which searches and takes anyone sharing a word, a shared last name or
    /// first name alone is never enough:
    /// <list type="bullet">
    /// <item>the whole name, or a nickname, the same;</item>
    /// <item>a first name alone: the one contact with that first name or nickname;</item>
    /// <item>first and last: the last names the same and the first names the same, a nickname, or one the start of the other
    /// ("Wes" and "Wesley"), and only one contact like that;</item>
    /// <item>a relationship ("my wife"): as <see cref="Find"/> resolves it.</item>
    /// </list>
    /// </summary>
    public PersonCard? Resolve(string? name)
    {
        var words = Words(name ?? "");
        if (words.Count == 0)
        {
            return null;
        }
        if (words.Any(RelationWords.Contains))
        {
            return Find(name!, 1) is [var related] && related.Person.ResourceName.Length > 0 ? related.Person : null;
        }
        var people = All().Where(p => !p.IsMe).ToList();
        var joined = string.Join(' ', words);
        var exact = people.Where(p => string.Join(' ', Words(p.Name)) == joined || p.Nicknames.Any(n => string.Join(' ', Words(n)) == joined)).ToList();
        if (exact.Count > 0)
        {
            return exact.Count == 1 ? exact[0] : null;
        }
        var first = words[0];
        bool FirstMatches(PersonCard p, bool prefix)
        {
            var theirs = Words(p.Name).FirstOrDefault() ?? "";
            return theirs == first || p.Nicknames.Any(n => Words(n).FirstOrDefault() == first)
                || (prefix && Math.Min(theirs.Length, first.Length) >= 3 && (theirs.StartsWith(first, StringComparison.Ordinal) || first.StartsWith(theirs, StringComparison.Ordinal)));
        }
        List<PersonCard> candidates = words.Count == 1
            ? [.. people.Where(p => FirstMatches(p, prefix: false))]
            : [.. people.Where(p => Words(p.Name) is { Count: >= 2 } theirs && theirs[^1] == words[^1] && FirstMatches(p, prefix: true))];
        return candidates.Count == 1 ? candidates[0] : null;
    }

    /// <summary>The contact's name for a name read somewhere, or the name as written when it isn't plainly a contact (<see cref="Resolve"/>).</summary>
    public string NameFor(string name) => Resolve(name)?.Name ?? name.Trim();

    /// <summary>
    /// The name in what someone else said of their own people: "my sister Robin" is "Robin". Only relation words: "". (To
    /// <see cref="Resolve"/>, "sister" would mean the user's.)
    /// </summary>
    public static string WithoutRelation(string text)
    {
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', words.SkipWhile(w => w.Trim(',', '.').ToLowerInvariant() is var word
            && (RelationWords.Contains(word) || word is "my" or "his" or "her" or "their" or "our" or "the" or "ex" or "step" or "best"))).Trim(',', '.', ' ');
    }

    /// <summary>
    /// Every name the user goes by: their name and full name, the nicknames on their own contact card, and
    /// <see cref="DeltaOptions.UserAliases"/> ("Jay").
    /// </summary>
    public List<string> MyNames()
    {
        var me = Me();
        return [.. new[] { options.You.Name, options.You.FullName, me?.Name }.Concat(me?.Nicknames ?? []).Concat(options.You.Nicknames)
            .Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private PersonCard? ByName(string name) =>
        All().FirstOrDefault(p => !p.IsMe && (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
            || p.Name.StartsWith(name + " ", StringComparison.OrdinalIgnoreCase)
            || p.Nicknames.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase))));

    /// <summary>How a contact relates to the user, from the user's own profile relations.</summary>
    /// <summary>How this contact relates to the user ("spouse", "nephew"...), if known.</summary>
    public string? RelationOf(PersonCard person) => RelationTo(person);

    /// <summary>Every stored card, the owner's included (for the phone's offline snapshot).</summary>
    public IReadOnlyList<PersonCard> AllCards() => All();

    /// <summary>This engine's own contacts (the phone's), without the directory Delta sent: what it publishes as its people.</summary>
    public IReadOnlyList<PersonCard> OwnCards()
    {
        lock (_gate)
        {
            return _own ??= Load(ContactSource.Phone);
        }
    }

    /// <summary>
    /// The directory Delta sent this workspace (who's who, from the other workspaces, as far as this one may receive it):
    /// looked up like the user's own contacts, never published back. Replaces the last one; empty takes it away.
    /// </summary>
    public void SetDirectory(IReadOnlyList<PersonCard> directory)
    {
        Replace(ContactSource.Directory, directory);
        lock (_gate)
        {
            _cache = null;
        }
        log.LogInformation("Took a directory of {Count} people from Delta.", directory.Count);
    }

    private string? RelationTo(PersonCard person) =>
        Me()?.Relations.FirstOrDefault(r => person.Name.Equals(r.Person, StringComparison.OrdinalIgnoreCase)
            || person.Name.StartsWith(r.Person + " ", StringComparison.OrdinalIgnoreCase)
            || person.Nicknames.Any(n => n.Equals(r.Person, StringComparison.OrdinalIgnoreCase))).Type
        ?? InverseRelation(person);

    /// <summary>A symmetric relation on the contact's own card that names the user (by first name or full name).</summary>
    private string? InverseRelation(PersonCard person)
    {
        var me = Me();
        var userNames = new[] { options.You.Name, me?.Name }.Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
        return person.Relations.FirstOrDefault(r => Symmetric.Contains(r.Type)
            && userNames.Any(u => r.Person.Equals(u, StringComparison.OrdinalIgnoreCase)
                || r.Person.StartsWith(u + " ", StringComparison.OrdinalIgnoreCase)
                || (u!.StartsWith(r.Person + " ", StringComparison.OrdinalIgnoreCase)))).Type;
    }

    private static DateTime SafeDate(int year, int month, int day) =>
        new(year, month, Math.Min(day, DateTime.DaysInMonth(year, month)));

    private static List<string> Words(string text) =>
        text.ToLowerInvariant().Split([' ', ',', '.', '?', '!', '\'', '"', ':', ';', '-', '(', ')'], StringSplitOptions.RemoveEmptyEntries).ToList();

    // ---- storage ------------------------------------------------------------

    /// <summary>
    /// The user's own contacts and, after them, the directory's people who aren't among them (no shared address, number or
    /// name). The directory's "me" card is used only when there's no own one.
    /// </summary>
    private List<PersonCard> All()
    {
        lock (_gate)
        {
            if (_cache is { } cached)
            {
                return cached;
            }
            var own = _own ??= Load(ContactSource.Phone);
            var known = own.SelectMany(c => c.Emails.Select(e => e.Trim().ToLowerInvariant()).Concat(c.Phones.Select(Digits)))
                .Where(k => k.Length > 0).ToHashSet();
            var names = own.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var directory = Load(ContactSource.Directory);
            // What the people in the workspaces are to the user (on the directory's card for them) adds to their own card's.
            if (own.FirstOrDefault(c => c.IsMe) is { } me && directory.FirstOrDefault(d => d.IsMe) is { } theirs)
            {
                own = [.. own.Select(c => c != me ? c : me with { Relations = [.. me.Relations,
                    .. theirs.Relations.Where(r => !me.Relations.Any(m => m.Person.Equals(r.Person, StringComparison.OrdinalIgnoreCase)))] })];
            }
            var more = directory.Where(d => !(d.IsMe ? own.Any(c => c.IsMe)
                : names.Contains(d.Name) || d.Emails.Any(e => known.Contains(e.Trim().ToLowerInvariant())) || d.Phones.Any(p => known.Contains(Digits(p)))));
            return _cache = [.. own, .. more];
        }
    }

    /// <summary>A number's last ten digits (as match tokens take it).</summary>
    private static string Digits(string number)
    {
        var digits = new string(number.Where(char.IsDigit).ToArray());
        return digits.Length >= 7 ? digits.Length > 10 ? digits[^10..] : digits : "";
    }

    private void Save(List<PersonCard> people)
    {
        Replace(ContactSource.Phone, people);
        lock (_gate)
        {
            _own = people;
            _cache = null;
        }
    }

    /// <summary>What one source sent replaces what it sent before.</summary>
    private void Replace(ContactSource source, IReadOnlyList<PersonCard> cards)
    {
        var now = DateTimeOffset.Now;
        using var db = LocalDb.Open(options);
        using var tx = db.Database.BeginTransaction();
        db.Contacts.Where(c => c.Source == source).ExecuteDelete();
        // One card per id, the last sent winning (as the phone's list has them).
        db.Contacts.AddRange(cards.GroupBy(p => p.ResourceName).Select(g => StoredContact.From(g.Last(), source, now)));
        db.SaveChanges();
        tx.Commit();
    }

    private List<PersonCard> Load(ContactSource source)
    {
        using var db = LocalDb.Open(options);
        var stored = db.Contacts.AsNoTracking().Where(c => c.Source == source).ToList();
        if (source == ContactSource.Phone && stored.Count > 0)
        {
            LastSync ??= stored.Max(c => c.Synced);
        }
        return [.. stored.Select(c => c.ToCard())];
    }
}

using System.Text;
using System.Text.Json;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>How two people are related, as one person's page shows it.</summary>
/// <param name="Text">In words from this person's side: "parent of Milo Ellis".</param>
/// <param name="Other">The other person.</param>
/// <param name="Why">For one Delta proposed: what was said, briefly.</param>
public sealed record PersonRelationView(long Id, string PersonA, string Relation, string PersonB, string Text, string Other,
    PersonRelationStatus Status, PersonNoteSource Source, string Why, DateTimeOffset Created);

/// <summary>How someone communicates, with which fields the user wrote (<paramref name="UserEdited"/>, by their JSON names).</summary>
public sealed record PersonStyleView(string Warmth, string TypicalResponseNorm, string PreferredChannel, string SensitiveTopics,
    string WorkingHabits, IReadOnlyList<string> UserEdited, DateTimeOffset? Updated)
{
    public static readonly PersonStyleView Empty = new("", "", "", "", "", [], null);
}

/// <summary>
/// Who's related to whom, and how each person communicates. The user says so on a person's page, or Delta notes it while reading
/// their messages (<see cref="ReadAsync"/>): a relation then waits for the user's OK, and a style fills only what the user hasn't
/// written themselves.
/// </summary>
public sealed partial class People
{
    /// <summary>
    /// The relations Delta knows, each with how it reads from the other person's side: "Milo childOf Paige" and "Paige parentOf
    /// Milo" say the same, so one is never added (or proposed) beside the other. The user may use any other words too.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> Relations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["spouseOf"] = "spouseOf",
        ["partnerOf"] = "partnerOf",
        ["parentOf"] = "childOf",
        ["childOf"] = "parentOf",
        ["siblingOf"] = "siblingOf",
        ["grandparentOf"] = "grandchildOf",
        ["grandchildOf"] = "grandparentOf",
        ["relativeOf"] = "relativeOf",
        ["friendOf"] = "friendOf",
        ["neighborOf"] = "neighborOf",
        ["managerOf"] = "reportsTo",
        ["reportsTo"] = "managerOf",
        ["worksWith"] = "worksWith",
        ["boardMemberWith"] = "boardMemberWith",
    };

    /// <summary>The style's fields, by their JSON names.</summary>
    public static readonly IReadOnlyList<string> StyleFields = ["warmth", "typicalResponseNorm", "preferredChannel", "sensitiveTopics", "workingHabits"];

    /// <summary>A relation's words ("child of") as it's kept ("childOf").</summary>
    /// <remarks>One word for what they are ("coach") gets its "of".</remarks>
    public static string RelationLabel(string? words)
    {
        var label = EnumText.Camel(new string([.. Quarantine.Clip(words, 40).Select(c => char.IsLetterOrDigit(c) ? c : ' ')]));
        return label.Length == 0 || new[] { "Of", "To", "With", "For", "At", "By" }.Any(w => label.EndsWith(w, StringComparison.Ordinal)) ? label : label + "Of";
    }

    /// <summary>A kept relation in words: <c>childOf</c> is "child of".</summary>
    public static string RelationWords(string label)
    {
        var words = new StringBuilder(label.Length + 4);
        foreach (var c in label)
        {
            if (char.IsUpper(c) && words.Length > 0)
            {
                words.Append(' ');
            }
            words.Append(char.ToLowerInvariant(c));
        }
        return words.ToString();
    }

    /// <summary>
    /// Says how two people are related (Milo → childOf → Paige). From the user it's kept at once, also one that was turned down
    /// or removed before; from their messages it waits for the user's OK, and isn't proposed again once it was answered. The same
    /// relation said from the other side is the same one. Null when it isn't one (no relation, or one person).
    /// </summary>
    public PersonRelation? AddRelation(string personA, string relation, string personB, PersonNoteSource source = PersonNoteSource.User, string why = "")
    {
        var (a, rel, b) = (contacts.NameFor(personA), RelationLabel(relation), contacts.NameFor(personB));
        if (a.Length == 0 || b.Length == 0 || rel.Length == 0 || Is(a, b))
        {
            return null;
        }
        var user = source == PersonNoteSource.User;
        using var db = Db();
        var between = db.PersonRelations.Where(r => (r.PersonA == a && r.PersonB == b) || (r.PersonA == b && r.PersonB == a)).ToList();
        if (between.FirstOrDefault(r => Is(r.PersonA, a) ? Is(r.Relation, rel) : Relations.TryGetValue(rel, out var mirror) && Is(r.Relation, mirror)) is { } same)
        {
            if (user && same.Status != PersonRelationStatus.Kept)
            {
                same.Status = PersonRelationStatus.Kept;
                db.SaveChanges();
            }
            return same;
        }
        var row = db.PersonRelations.Add(new PersonRelation
        {
            PersonA = a, Relation = rel, PersonB = b, Source = source, Status = user ? PersonRelationStatus.Kept : PersonRelationStatus.Pending,
            Why = Quarantine.Clip(why, 200), Created = DateTimeOffset.Now,
        }).Entity;
        db.SaveChanges();
        return row;
    }

    /// <summary>Keeps a relation Delta proposed, or turns it down. False if there's none waiting by that id.</summary>
    public bool DecideRelation(long id, bool keep) =>
        ChangeRelation(id, r => r == PersonRelationStatus.Pending, keep ? PersonRelationStatus.Kept : PersonRelationStatus.TurnedDown);

    /// <summary>Takes a relation away (Delta doesn't propose it again).</summary>
    public bool RemoveRelation(long id) =>
        ChangeRelation(id, r => r is PersonRelationStatus.Kept or PersonRelationStatus.Pending, PersonRelationStatus.Removed);

    private bool ChangeRelation(long id, Func<PersonRelationStatus, bool> from, PersonRelationStatus to)
    {
        if (!options.Engine)
        {
            return false;
        }
        using var db = Db();
        if (db.PersonRelations.Find(id) is not { } row || !from(row.Status))
        {
            return false;
        }
        row.Status = to;
        db.SaveChanges();
        return true;
    }

    /// <summary>All kept (or optionally pending) relationship edges involving <paramref name="person"/>.</summary>
    public List<PersonRelation> RelationsOf(string person, bool includePending = false) =>
        Read(db => db.PersonRelations.AsNoTracking()
            .Where(r => (r.PersonA == person || r.PersonB == person)
                && (r.Status == PersonRelationStatus.Kept || (includePending && r.Status == PersonRelationStatus.Pending)))
            .OrderByDescending(r => r.Id)
            .ToList(), []);

    /// <summary>The relations of <paramref name="person"/> as their page shows them, the ones waiting for an answer first.</summary>
    public List<PersonRelationView> RelationViews(string person)
    {
        var name = contacts.NameFor(person);
        return [.. RelationsOf(name, includePending: true).OrderBy(r => r.Status == PersonRelationStatus.Pending ? 0 : 1).Select(r => View(r, name))];
    }

    /// <summary>One relation, from <paramref name="person"/>'s side.</summary>
    public static PersonRelationView View(PersonRelation r, string person)
    {
        var first = Is(r.PersonA, person);
        var other = first ? r.PersonB : r.PersonA;
        var text = first ? $"{RelationWords(r.Relation)} {other}"
            : Relations.TryGetValue(r.Relation, out var mirror) ? $"{RelationWords(mirror)} {other}"
            : $"{other} is {RelationWords(r.Relation)} {r.PersonB}";
        return new PersonRelationView(r.Id, r.PersonA, r.Relation, r.PersonB, text, other, r.Status, r.Source, r.Why, r.Created);
    }

    /// <summary>
    /// Changes how someone communicates; a null field is left as it is. By the user, a field set is marked theirs, so what Delta
    /// notices leaves it alone, and a field cleared or named in <paramref name="release"/> is given back to Delta (its text
    /// stays). By Delta (<paramref name="byUser"/> false), fields the user made theirs are skipped, and so is one it saw nothing
    /// for. Nothing is written when nothing differs.
    /// </summary>
    public PersonStyle SetStyle(string person, string? warmth = null, string? responseNorm = null, string? preferredChannel = null,
        string? sensitiveTopics = null, string? workingHabits = null, bool byUser = true, IEnumerable<string>? release = null)
    {
        var name = contacts.NameFor(person);
        using var db = Db();
        var found = db.PersonStyles.Find(name);
        var row = found ?? new PersonStyle { Person = name };
        var edited = Edited(row);
        var changed = false;

        void Apply(string field, string? incoming, int max, string now, Action<string> set)
        {
            if (incoming is null || (!byUser && edited.Contains(field)))
            {
                return;
            }
            var text = Quarantine.Clip(incoming.ReplaceLineEndings(" "), max).Trim();
            if (!byUser && text.Length == 0)
            {
                return;
            }
            if (text != now)
            {
                set(text);
                changed = true;
            }
            if (byUser)
            {
                _ = text.Length == 0 ? edited.Remove(field) : edited.Add(field);
            }
        }

        Apply("warmth", warmth, 200, row.Warmth, v => row.Warmth = v);
        Apply("typicalResponseNorm", responseNorm, 200, row.TypicalResponseNorm, v => row.TypicalResponseNorm = v);
        Apply("preferredChannel", preferredChannel, 60, row.PreferredChannel, v => row.PreferredChannel = v);
        Apply("sensitiveTopics", sensitiveTopics, 250, row.SensitiveTopics, v => row.SensitiveTopics = v);
        Apply("workingHabits", workingHabits, 250, row.WorkingHabits, v => row.WorkingHabits = v);
        if (byUser && release is not null)
        {
            edited.ExceptWith(release);
        }
        var marks = string.Join(',', edited.Order(StringComparer.Ordinal));
        if (!changed && marks == row.UserEditedFields)
        {
            return row;
        }
        row.UserEditedFields = marks;
        row.Updated = DateTimeOffset.Now;
        if (found is null)
        {
            db.PersonStyles.Add(row);
        }
        db.SaveChanges();
        return row;
    }

    public PersonStyle? StyleOf(string person) =>
        Read(db => db.PersonStyles.AsNoTracking().FirstOrDefault(s => s.Person == person.Trim()), null);

    /// <summary>How someone communicates, as their page shows it (every field empty when nothing's known).</summary>
    public PersonStyleView StyleView(string person) => StyleOf(contacts.NameFor(person)) is { } s ? View(s) : PersonStyleView.Empty;

    public static PersonStyleView View(PersonStyle s) =>
        new(s.Warmth, s.TypicalResponseNorm, s.PreferredChannel, s.SensitiveTopics, s.WorkingHabits, [.. Edited(s).Order(StringComparer.Ordinal)], s.Updated);

    private static HashSet<string> Edited(PersonStyle s) =>
        s.UserEditedFields.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);

    private static bool Is(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    // ---- learned from their messages ------------------------------------------------------------------------------

    /// <summary>What the read asks for besides facts and what's going on (<see cref="Schema"/>).</summary>
    private static object RelationSchema => new
    {
        type = "array",
        items = new
        {
            type = "object",
            properties = new
            {
                relation = new { type = "string", @enum = Relations.Keys.ToArray() },
                other = new { type = "string" },
                why = new { type = "string" },
            },
            required = new[] { "relation", "other", "why" },
            additionalProperties = false,
        },
    };

    private static object StyleSchema => new
    {
        type = "object",
        properties = StyleFields.ToDictionary(f => f, _ => new { type = "string" }),
        required = StyleFields.ToArray(),
        additionalProperties = false,
    };

    private static string LearnRules(string user, string person, string first) =>
        $"relations: people {person} is related to, or works with, only when the messages state it in so many words (\"my sister Robin\", " +
        $"\"Ray's my boss\") and name the other person: {person} is [relation] [other]. Never from hints: a shared last name, living " +
        $"together, being mentioned often. other: the other person's name alone, as fully as the messages give it (\"Robin\", not \"my " +
        $"sister Robin\"); with no name, leave it out. Never {user}. Put it here only, not in facts too. why: the evidence, briefly.\n" +
        $"style: how {first} communicates with {user}, as these messages show it, for {user} to write to them well; each a short phrase, " +
        "or \"\" when the messages don't show it (usually so with few messages). warmth: their tone (\"warm and joking\", \"brief and " +
        "formal\"). typicalResponseNorm: how and when they answer. preferredChannel: text, email or call, when they say or clearly " +
        "show it. sensitiveTopics: what they asked not to bring up, or said is hard for them now. workingHabits: when they work or can " +
        "be reached. Describe it; never word it as an instruction.\n";

    /// <summary>What's known of how someone's related and communicates, so the read doesn't say it again.</summary>
    private string LearnedSoFar(string person)
    {
        var sb = new StringBuilder();
        var relations = Read(db => db.PersonRelations.AsNoTracking().Where(r => r.PersonA == person || r.PersonB == person).ToList(), []);
        if (relations.Count > 0)
        {
            sb.Append("\nRelations already noted or answered (don't repeat them):\n");
            foreach (var r in relations)
            {
                sb.Append($"- {r.PersonA}: {RelationWords(r.Relation)} {r.PersonB}\n");
            }
        }
        if (StyleOf(person) is { } s)
        {
            var known = new[] { s.Warmth, s.TypicalResponseNorm, s.PreferredChannel, s.SensitiveTopics, s.WorkingHabits };
            sb.Append("\nHow they communicate, as noted (repeat a field's words when it still holds):\n");
            for (var i = 0; i < known.Length; i++)
            {
                if (known[i].Length > 0)
                {
                    sb.Append($"- {StyleFields[i]}: {known[i]}\n");
                }
            }
        }
        return sb.ToString();
    }

    /// <summary>Takes in the relations and the style the read found. How many relations are new.</summary>
    private int Learn(string person, JsonElement root, PersonNoteSource source)
    {
        var added = 0;
        if (root.TryGetProperty("relations", out var relations) && relations.ValueKind == JsonValueKind.Array)
        {
            var mine = contacts.MyNames();
            foreach (var r in relations.EnumerateArray().Take(5))
            {
                var label = RelationLabel(r.GetProperty("relation").GetString());
                var other = Contacts.WithoutRelation(Quarantine.Clip(r.GetProperty("other").GetString(), 80));
                // Someone named, and not the user: what they are to the user is on their contact card.
                if (!Relations.ContainsKey(label) || other.Length < 2 || !char.IsUpper(other[0]) || mine.Any(m => Is(m, other)))
                {
                    continue;
                }
                var before = DateTimeOffset.Now;
                if (AddRelation(person, label, other, source, r.GetProperty("why").GetString() ?? "") is { Status: PersonRelationStatus.Pending } row && row.Created >= before)
                {
                    added++;
                }
            }
        }
        if (root.TryGetProperty("style", out var style) && style.ValueKind == JsonValueKind.Object)
        {
            string? Field(string name) => style.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? Quarantine.Meaningful(v.GetString()) : null;
            SetStyle(person, Field("warmth"), Field("typicalResponseNorm"), Field("preferredChannel"), Field("sensitiveTopics"), Field("workingHabits"), byUser: false);
        }
        return added;
    }
}

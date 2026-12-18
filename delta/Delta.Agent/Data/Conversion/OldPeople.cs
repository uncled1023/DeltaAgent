using Microsoft.Data.Sqlite;

namespace Delta.Agent.Data.Conversion;

/// <summary>
/// The people area's old tables (an engine's): what Delta noted about people and what they usually need, how far each one's
/// messages were read, and the texts themselves with how to open their threads. Kinds, topics, statuses and sources were
/// snake_case words ("turned_down"); they're read as values.
/// </summary>
internal static class OldPeople
{
    public static StoredPersonNeed Need(OldRow r) => new()
    {
        Id = r.Long("id"), Person = r.Text("person"), Need = r.Text("need"), Times = r.Int("times"), Last = r.Instant("last"),
        Before = r.TextOrNull("before"), LeadDays = r.LongOrNull("lead_days") is { } lead ? checked((int)lead) : null,
        EveryDays = r.LongOrNull("every_days") is { } every ? checked((int)every) : null,
        LoopIds = System.Text.Json.JsonSerializer.Deserialize<List<long>>(r.Text("loop_ids"))
            ?? throw new ConversionException("people_needs", "loop_ids", "not a list"),
        Status = r.Enum<PersonNeedStatus>("status"), Updated = r.Instant("updated"),
    };

    /// <summary>
    /// <c>people_state</c>'s keys: the day the nightly read last ran ("run"), when the weekly look for needs last ran ("needs"), and
    /// how far each person's messages were read ("read:name"). Which questions went out in a notification ("ask-notified:id") is
    /// carried on the notes themselves (<see cref="OldPeopleNotes"/>).
    /// </summary>
    public static IEnumerable<object> State(IReadOnlyList<OldRow> rows)
    {
        var values = rows.ToDictionary(r => r.Text("key"), r => r);
        foreach (var key in values.Keys.Where(k => k is not ("run" or "needs") && !k.StartsWith("read:", StringComparison.Ordinal)
            && !k.StartsWith("ask-notified:", StringComparison.Ordinal)))
        {
            throw new ConversionException("people_state", "key", $"not one Delta kept: {key}");
        }
        if (values.ContainsKey("run") || values.ContainsKey("needs"))
        {
            yield return new PeopleState
            {
                LastRun = values.GetValueOrDefault("run")?.DateOrNull("value"),
                NeedsLooked = values.GetValueOrDefault("needs")?.InstantOrNull("value"),
            };
        }
        foreach (var (key, row) in values.Where(v => v.Key.StartsWith("read:", StringComparison.Ordinal) && v.Key.Length > "read:".Length))
        {
            yield return new PersonRead { Person = key["read:".Length..], Through = row.Instant("value") };
        }
    }

    /// <summary>
    /// A text. One stored before threads were reconciled (no thread key yet) gets the key it would have had with no contact to go
    /// by: the number (<c>n:</c>) or the name (<c>p:</c>) for one-to-one, the group's name (<c>gn:</c>) for a group; a
    /// voicemail's kept apart (<c>v:</c>).
    /// </summary>
    public static StoredText Text(OldRow r) => new()
    {
        Id = r.Long("id"), App = r.Text("app"), Conversation = r.Text("conversation"), IsGroup = r.Bool("is_group"),
        Sender = r.Text("sender"), FromMe = r.Bool("from_me"), Body = r.Text("body"), Time = r.Instant("time"),
        Kind = r.Enum<TextKind>("kind"), Hash = r.Text("hash"), Processed = r.Bool("processed"), Received = r.Instant("received"),
        ThreadKey = r.Has("thread_key") && r.TextOrNull("thread_key") is { Length: > 0 } key ? key : ThreadOf(r),
        Address = r.Has("address") ? r.TextOrNull("address") : null,
    };

    private static string ThreadOf(OldRow r)
    {
        var conversation = r.Text("conversation");
        var digits = Contacts.PhoneDigits(conversation);
        var key = r.Bool("is_group") ? $"gn:{conversation.ToLowerInvariant()}"
            : digits.Length > 0 ? $"n:{digits}" : $"p:{conversation.ToLowerInvariant()}";
        return r.Enum<TextKind>("kind") == TextKind.Voicemail ? $"v:{key}" : key;
    }

    public static TextRef Ref(OldRow r) => new()
    {
        ThreadKey = r.Text("thread_key"), App = r.Text("app"), Ref = r.Text("ref"), Updated = r.Instant("updated"),
    };

    /// <summary><c>text_state</c>'s only key: the rules open text loops were last checked under.</summary>
    public static IEnumerable<TextRules> Rules(IReadOnlyList<OldRow> rows)
    {
        var values = rows.ToDictionary(r => r.Text("key"), r => r);
        foreach (var key in values.Keys.Where(k => k != "rules"))
        {
            throw new ConversionException("text_state", "key", $"not one Delta kept: {key}");
        }
        if (values.TryGetValue("rules", out var rules))
        {
            yield return new TextRules { Version = rules.Int("value") };
        }
    }
}

/// <summary>
/// The notes about people. Two things kept elsewhere before come onto them: which question already went out in a notification
/// (<c>people_state</c>'s "ask-notified:id"), and, for one from before each note kept which capture made it (source "notes"),
/// the capture read just after it (none: a capture, which isn't known).
/// </summary>
internal sealed class OldPeopleNotes() : OldTable("people_notes")
{
    public override Type? Entity => typeof(StoredPersonNote);

    public override (int Read, int Added) CopyInto(SqliteConnection old, DataContext db)
    {
        var rows = OldRow.All(old, Name);
        var notified = Has(old, "people_state") ? OldRow.All(old, "people_state")
            .Where(r => r.Text("key").StartsWith("ask-notified:", StringComparison.Ordinal))
            .ToDictionary(r => long.Parse(r.Text("key")["ask-notified:".Length..], System.Globalization.CultureInfo.InvariantCulture), r => r.Instant("value"))
            : [];
        var captures = Has(old, "captures") ? OldRow.All(old, "captures").Where(c => c.InstantOrNull("read_at") is not null)
            .Select(c => (Id: c.Long("id"), Read: c.Instant("read_at"))).OrderBy(c => c.Read).ToList() : [];
        var notes = rows.Select(r =>
        {
            var created = r.Instant("created");
            var (source, sourceRef) = Source(r.Text("source"), created, captures);
            return new StoredPersonNote
            {
                Id = r.Long("id"), Person = r.Text("person"), Kind = r.Enum<PersonNoteKind>("kind"), Topic = r.Enum<PersonTopic>("topic"),
                Text = r.Text("text"), Why = r.TextOrNull("why") ?? "", Ask = r.TextOrNull("ask"), Until = r.DateOrNull("until"),
                Status = r.Enum<PersonNoteStatus>("status"), Source = source, SourceRef = sourceRef, Created = created,
                Happens = r.Has("happens") ? r.DateOrNull("happens") : null, Version = r.Has("version") ? r.Int("version") : 1,
                AskNotified = notified.TryGetValue(r.Long("id"), out var at) ? at : null,
            };
        }).ToList();
        db.AddRange(notes);
        return (rows.Count, notes.Count);
    }

    private static (PersonNoteSource Source, string? Ref) Source(string word, DateTimeOffset created, List<(long Id, DateTimeOffset Read)> captures) =>
        word switch
        {
            "notes" => (PersonNoteSource.Capture, captures.FirstOrDefault(c => c.Read >= created) is { Id: > 0 } c ? Captures.SourceRef(c.Id) : null),
            _ when word.StartsWith("capture:", StringComparison.Ordinal) => (PersonNoteSource.Capture, word),
            _ => (EnumText.Parse<PersonNoteSource>(word) ?? throw new ConversionException("people_notes", "source", $"not one Delta kept: {word}"), null),
        };
}

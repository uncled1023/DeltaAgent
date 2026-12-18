using Microsoft.Data.Sqlite;

namespace Delta.Agent.Data.Conversion;

/// <summary>
/// What the user told each specialist (every process's own). A note saved before the user's own words were kept has them worked
/// out here, once, from the chat in the same file: the first message from the user at or after the note, within ten minutes,
/// whose reply used <c>correct_specialist</c>. "" (looked for, none found) becomes nothing.
/// </summary>
internal sealed class OldSpecialistNotes() : OldTable("specialist_notes")
{
    public override Type? Entity => typeof(StoredSpecialistNote);

    public override (int Read, int Added) CopyInto(SqliteConnection old, DataContext db)
    {
        var rows = OldRow.All(old, Name);
        var chat = rows.Any(r => !r.Has("said") || r.TextOrNull("said") is null) && Has(old, "messages") ? Corrections(old) : [];
        foreach (var r in rows)
        {
            var created = r.Instant("created");
            var said = r.Has("said") ? r.TextOrNull("said") : null;
            if (said is null && chat.FirstOrDefault(m => m.At >= created) is { Text: { } text } next && next.At - created < TimeSpan.FromMinutes(10))
            {
                said = Quarantine.Clip(text.Trim(), 1000);
            }
            db.Add(new StoredSpecialistNote
            {
                Id = r.Long("id"), Specialist = r.Text("specialist"), Note = r.Text("note"), AboutKey = r.TextOrNull("about_key"),
                AboutTitle = r.TextOrNull("about_title"), Created = created, Said = said is { Length: > 0 } ? said : null,
            });
        }
        return (rows.Count, rows.Count);
    }

    /// <summary>The user's messages answered with <c>correct_specialist</c>, oldest first.</summary>
    private static List<(DateTimeOffset At, string Text)> Corrections(SqliteConnection old)
    {
        using var cmd = old.CreateCommand();
        cmd.CommandText = """
            SELECT u.ts, u.text FROM messages u JOIN messages a ON a.id = u.id + 1
            WHERE u.role = 'user' AND a.role = 'assistant' AND a.tools LIKE '%correct_specialist%' ORDER BY u.id
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<(DateTimeOffset, string)>();
        while (r.Read())
        {
            list.Add((DateTimeOffset.Parse(r.GetString(0), System.Globalization.CultureInfo.InvariantCulture), r.GetString(1)));
        }
        return list;
    }
}

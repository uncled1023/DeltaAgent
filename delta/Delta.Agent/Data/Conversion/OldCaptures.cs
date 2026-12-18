using System.Text.Json;

namespace Delta.Agent.Data.Conversion;

/// <summary>
/// What the user saved (an engine's): the captures, with their kind, status and source as values and their lists (decisions,
/// questions, people, speakers) as lists, and their passages for search, which go with them.
/// </summary>
internal static class OldCaptures
{
    public static StoredCapture Capture(OldRow r) => new()
    {
        Id = r.Long("id"), Kind = r.Enum<CaptureKind>("kind"), KindChosen = r.Bool("kind_set"), Title = r.Text("title"), TitleChosen = r.Bool("title_set"),
        Source = r.EnumOrNull<CaptureSource>("source"), Created = r.Instant("created"), At = r.Instant("at"), Status = r.Enum<CaptureStatus>("status"),
        Progress = r.TextOrNull("progress"), Error = r.TextOrNull("error"), Text = r.Text("text"), Transcript = r.Bool("transcript"),
        Summary = r.Text("summary"), Decisions = Strings(r, "decisions"), Questions = Strings(r, "questions"), People = Strings(r, "people"),
        Speakers = Strings(r, "speakers"), Me = r.TextOrNull("me"), EventTitle = r.TextOrNull("event_title"), EventStart = r.InstantOrNull("event_start"),
        EventChosen = r.Bool("event_set"), File = r.TextOrNull("file"), FileName = r.TextOrNull("file_name"), MediaType = r.TextOrNull("media_type"),
        FileSize = r.Long("file_size"), Note = r.TextOrNull("note"), Hash = r.TextOrNull("hash"), Duration = r.DoubleOrNull("duration"),
        ReadAt = r.InstantOrNull("read_at"),
    };

    public static CapturePassage Passage(OldRow r) => new()
    {
        CaptureId = r.Long("capture_id"), Index = r.Int("idx"), Speakers = r.Text("speakers"), Start = r.DoubleOrNull("start"), Text = r.Text("text"),
        Embedding = r.BytesOrNull("embedding"),
    };

    private static List<string> Strings(OldRow r, string column)
    {
        try
        {
            return JsonSerializer.Deserialize<List<string>>(r.Text(column)) ?? throw new ConversionException("captures", column, "not a list");
        }
        catch (JsonException)
        {
            throw new ConversionException("captures", column, "not a list");
        }
    }
}

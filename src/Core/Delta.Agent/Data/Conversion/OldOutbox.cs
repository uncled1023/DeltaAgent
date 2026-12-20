using System.Text.Json;

namespace Delta.Agent.Data.Conversion;

/// <summary>
/// The notifications and the outcome log (every process's own): a notification's kind as a value, its items, buttons and what
/// it's about as lists, and each reaction's kind and signal as values, in one spelling (<c>wont_do</c> is <see cref="FeedbackSignal.WontDo"/>).
/// </summary>
internal static class OldOutbox
{
    public static StoredNotification Notification(OldRow r) => new()
    {
        Id = r.Long("id"), Created = r.Instant("created"), Kind = r.Enum<NotificationKind>("kind"), Title = r.TextOrNull("title") ?? "",
        Message = r.TextOrNull("message") ?? "", Tag = r.TextOrNull("tag") ?? "", Lead = r.Has("lead") ? r.TextOrNull("lead") ?? "" : "",
        Items = Json<NoticeItem>(r, "items"),
        Subjects = [.. (r.Has("subject") ? r.TextOrNull("subject") : null)?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? []],
        // A button by its action now ("not_a_thing" is notAThing).
        Actions = [.. Json<NoticeAction>(r, "actions").Select(a => a with { Id = EnumText.Camel(a.Id) })],
    };

    /// <summary>A loop's feedback names its reason as Delta writes it now ("someone_else" is someoneElse); other details as they were.</summary>
    private static string? LoopReasonNow(FeedbackKind kind, string? detail) =>
        kind == FeedbackKind.Loop && detail is { } d && d.Contains('_') && !d.Contains(' ') && EnumText.Parse<LoopReason>(d) is { } reason ? reason.Name() : detail;

    public static FeedbackEntry Reaction(OldRow r) => new()
    {
        Id = r.Long("id"), Time = r.Instant("ts"), Kind = r.Enum<FeedbackKind>("kind"),
        Subject = r.Enum<FeedbackKind>("kind") == FeedbackKind.Tool ? OldToolNames.Name(r.TextOrNull("subject") ?? "") : r.TextOrNull("subject") ?? "",
        Signal = r.Enum<FeedbackSignal>("signal"), Detail = LoopReasonNow(r.Enum<FeedbackKind>("kind"), r.TextOrNull("detail")), Via = r.TextOrNull("via"),
    };

    /// <summary>A list kept as JSON (written with .NET's defaults), or none where there was nothing.</summary>
    private static List<T> Json<T>(OldRow r, string column)
    {
        if ((r.Has(column) ? r.TextOrNull(column) : null) is not { Length: > 0 } json)
        {
            return [];
        }
        try
        {
            return JsonSerializer.Deserialize<List<T>>(json, JsonSerializerOptions.Web) ?? throw new ConversionException("outbox", column, "not a list");
        }
        catch (JsonException)
        {
            throw new ConversionException("outbox", column, "not a list");
        }
    }
}

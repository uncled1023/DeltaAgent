namespace Delta.Agent.Data.Conversion;

/// <summary>
/// What Delta proposed to learn and what became of it, the lessons kept, and the reflection's runs (every process's own):
/// a suggestion's kind, source, confidence and status as values (<c>turned_down</c> as <see cref="SuggestionStatus.TurnedDown"/>),
/// and where a lesson came from as the suggestion's id or the workspace suggestion's global id.
/// </summary>
internal static class OldSuggestions
{
    public static StoredSuggestion Suggestion(OldRow r) => new()
    {
        Id = r.Long("id"), Kind = r.Enum<SuggestionKind>("kind"), Text = r.Text("text"), Why = r.TextOrNull("why") ?? "",
        Source = r.Enum<SuggestionSource>("source"), Confidence = r.Enum<SuggestionConfidence>("confidence"), Created = r.Instant("created"),
        Status = r.Enum<SuggestionStatus>("status"), Decided = r.InstantOrNull("decided"), ResultId = r.LongOrNull("result_id"),
        Embedding = r.BytesOrNull("embedding"),
        Setting = r.Has("setting") ? r.TextOrNull("setting") : null, Value = r.Has("value") ? r.TextOrNull("value") : null,
    };

    /// <summary>A lesson; its source was <c>user</c>, <c>suggested:</c> and the suggestion's id, or <c>shared:</c> and a workspace suggestion's.</summary>
    public static StoredLesson Lesson(OldRow r)
    {
        var lesson = new StoredLesson { Id = r.Long("id"), Text = r.Text("text"), Created = r.Instant("created") };
        var source = r.TextOrNull("source") ?? "user";
        if (source.StartsWith("suggested:", StringComparison.Ordinal) && long.TryParse(source[10..], out var id))
        {
            lesson.SuggestionId = id;
        }
        else if (source.StartsWith("shared:", StringComparison.Ordinal) && source.Length > 7)
        {
            lesson.SharedFrom = source[7..];
        }
        else if (source != "user")
        {
            throw new ConversionException("lessons", "source", $"not the user's, a suggestion's or a workspace's: {source}");
        }
        return lesson;
    }

    public static ReflectionRun Run(OldRow r) => new()
    {
        Id = r.Long("id"), Time = r.Instant("time"), Since = r.Instant("since"), Proposed = r.Int("proposed"), Duplicates = r.Int("duplicates"),
        Note = r.TextOrNull("note") ?? "",
    };
}

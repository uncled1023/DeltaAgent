using System.Text.Json;

namespace Delta.Agent.Data.Conversion;

/// <summary>
/// The loops area's old tables (an engine's): the loops, the text of sources Delta keeps for their quotes, the user's
/// judgements and what each was compared by, the re-checks asked for, the merge judgements, and the links to other
/// workspaces' loops. Statuses, sources and reasons were snake_case words ("not_mine", "email-sent"); they're read as values.
/// </summary>
internal static class OldLoops
{
    public static StoredLoop Loop(OldRow r) => new()
    {
        Id = r.Long("id"), Direction = r.Enum<LoopDirection>("direction"), Source = r.Enum<LoopSource>("source"),
        Account = r.TextOrNull("account") ?? "", Person = r.Text("person"), Address = r.TextOrNull("address"), What = r.Text("what"),
        Due = r.DateOrNull("due"), Deadline = r.Has("deadline") ? r.DateOrNull("deadline") : null, Created = r.Instant("created"),
        SourceRef = r.TextOrNull("source_ref") is { Length: > 0 } sourceRef ? sourceRef : null,  // none was null or "" before
        ThreadId = r.TextOrNull("thread_id") ?? "", SubjectNorm = r.TextOrNull("subject_norm") ?? "", Context = r.TextOrNull("context") ?? "",
        Status = r.Enum<LoopStatus>("status"), ResolvedAt = r.InstantOrNull("resolved_at"),
        SentUid = r.LongOrNull("sent_uid"), SentValidity = r.LongOrNull("sent_validity"), Labeled = r.Bool("labeled"),
        Quote = r.Has("quote") ? r.TextOrNull("quote") : null, QuoteChecked = r.Has("quote_checked") && r.Bool("quote_checked"),
        QuoteVersion = r.Has("quote_version") ? r.Int("quote_version") : 1,
        SnoozedUntil = r.Has("snoozed_until") ? Snooze(r) : null,
        ClosedBy = r.Has("closed_by") ? r.EnumOrNull<LoopCloser>("closed_by") : null,
        CloseReason = r.Has("close_reason") ? r.EnumOrNull<LoopReason>("close_reason") : null,
        CloseNote = r.Has("close_note") ? r.TextOrNull("close_note") : null,
        Reviewed = r.Has("reviewed") && r.Bool("reviewed"), MergedInto = r.Has("merged_into") ? r.LongOrNull("merged_into") : null,
        Edited = r.Has("edited") && r.Bool("edited"), DatesSet = r.Has("dates_set") && r.Bool("dates_set"),
    };

    /// <summary>A day ("2026-12-20") or a day and time ("2026-12-20T18:00"), as Later… wrote it.</summary>
    private static WallTime? Snooze(OldRow r) => r.TextOrNull("snoozed_until") is not { } text ? null
        : WallTime.Parse(text) ?? throw new ConversionException("loops", "snoozed_until", $"not a day or a day and time: {text}");

    public static LoopSourceText SourceText(OldRow r) => new() { SourceRef = r.Text("source_ref"), Text = r.Text("text"), Created = r.Instant("created") };

    public static StoredLoopLabel Label(OldRow r) => new()
    {
        LoopId = r.Long("loop_id"), Verdict = r.Enum<LabelVerdict>("verdict"), Reason = r.Enum<LoopReason>("reason"),
        Created = r.Instant("created"), Applied = r.Bool("applied"),
    };

    public static LoopEvidence Evidence(OldRow r) => new()
    {
        LoopId = r.Long("loop_id"), Evidence = r.Text("evidence"), Item = r.Text("item"), QuoteDone = r.Bool("quote_done"),
        Embedding = r.BytesOrNull("embedding") is { } bytes ? MemoryIndex.FromBytes(bytes) : null, Updated = r.Instant("updated"),
    };

    /// <summary>A re-check, with the judgement that prompted it: JSON of the label as it was then (its words snake_case).</summary>
    public static LoopRecheck Recheck(OldRow r)
    {
        var text = r.Text("example");
        JsonElement e;
        try
        {
            e = JsonDocument.Parse(text).RootElement;
        }
        catch (JsonException ex)
        {
            throw new ConversionException("loop_rechecks", "example", ex.Message);
        }
        string? S(string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        T Word<T>(string name) where T : struct, Enum =>
            EnumText.Parse<T>(S(name)) ?? throw new ConversionException("loop_rechecks", "example", $"{name} names nothing: {S(name)}");
        var example = new LoopLabel(e.TryGetProperty("LoopId", out var id) ? id.GetInt64() : 0, Word<LabelVerdict>("Verdict"), Word<LoopReason>("Reason"),
            EnumText.Parse<LoopSource>(S("Source")) ?? LoopSource.Unknown, Word<LoopDirection>("Direction"), S("Person") ?? "", S("Evidence") ?? "",
            S("Item") ?? "", e.TryGetProperty("Created", out var created) ? created.GetDateTimeOffset() : r.Instant("asked"), S("SourceRef"));
        return new LoopRecheck { LoopId = r.Long("loop_id"), Example = example, Asked = r.Instant("asked") };
    }

    public static LoopMergeJudgement Merge(OldRow r) => new()
    {
        A = r.Long("a"), B = r.Long("b"), Same = r.Bool("same"), Decided = r.Instant("decided"),
        Version = r.Has("version") ? r.Int("version") : 1, By = r.Has("by") ? r.Enum<JudgedBy>("by") : JudgedBy.Model,
    };

    public static LoopMergeCheck MergeCheck(OldRow r) => new() { LoopId = r.Long("id"), Version = r.Has("version") ? r.Int("version") : 1 };

    public static LoopLink Link(OldRow r) => new()
    {
        LoopId = r.Long("loop_id"), Gid = r.Text("gid"), Same = r.Bool("same"), Decided = r.Instant("decided"), Version = r.Int("version"),
    };
}

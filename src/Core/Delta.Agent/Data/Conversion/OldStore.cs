namespace Delta.Agent.Data.Conversion;

/// <summary>
/// The log of every exchange and the day's token usage (every process's own): the tools an exchange used as a list, days as
/// dates, and the budget a call counted toward as a value.
/// </summary>
internal static class OldStore
{
    public static Episode Episode(OldRow r) => new()
    {
        Id = r.Long("id"), At = r.Instant("ts"), Source = r.TextOrNull("source"), Conversation = r.TextOrNull("conversation"),
        Question = r.TextOrNull("question") ?? "", Answer = r.TextOrNull("answer"),
        Tools = OldToolNames.Names(r.TextOrNull("tools")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? []),
        InputTokens = r.LongOrNull("input_tokens"), OutputTokens = r.LongOrNull("output_tokens"), CacheReadTokens = r.LongOrNull("cache_read_tokens"),
        ElapsedMs = r.LongOrNull("elapsed_ms"),
    };

    public static UsageDay Day(OldRow r) => Counted(r, new UsageDay());

    public static UsageByKind Kind(OldRow r) => Counted(r, new UsageByKind { Kind = r.Enum<UsageKind>("kind") });

    public static UsageByJob Job(OldRow r) => Counted(r, new UsageByJob
    {
        Job = r.Text("job"), Model = r.Text("model"), ElapsedMs = r.Long("elapsed_ms"),
        Engine = Claude(r) ? ModelEngine.Claude : ModelEngine.Ollama, Effort = Claude(r) ? CallEffort.Unknown : CallEffort.None,
    });

    /// <summary>The engine wasn't kept: it's told from the model's name (the phone only ever asked Claude).</summary>
    private static bool Claude(OldRow r) => r.Text("model").StartsWith("claude", StringComparison.OrdinalIgnoreCase) || r.Text("job") == Store.Jobs.Phone;

    private static T Counted<T>(OldRow r, T row) where T : UsageCount
    {
        row.Day = r.Date("day");
        row.Requests = r.Long("requests");
        row.InputTokens = r.Long("input_tokens");
        row.OutputTokens = r.Long("output_tokens");
        row.CacheReadTokens = r.Long("cache_read_tokens");
        row.CacheWriteTokens = r.Long("cache_write_tokens");
        return row;
    }
}

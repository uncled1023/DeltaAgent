namespace Delta.Agent.Data.Conversion;

/// <summary>Every change to a tunable setting and every measurement (every process's own): who, what and what came of it as values.</summary>
internal static class OldTuning
{
    public static StoredTuningChange Change(OldRow r) => new()
    {
        Id = r.Long("id"), Key = r.Text("key"), Value = r.TextOrNull("value") ?? "", Previous = r.TextOrNull("previous") ?? "", At = r.Instant("at"),
        By = r.Enum<TuningBy>("by"), Action = r.Enum<TuningAction>("action"), Why = r.TextOrNull("why") ?? "", SuggestionId = r.LongOrNull("suggestion_id"),
    };

    public static TuningTrial Trial(OldRow r) => new()
    {
        Id = r.Long("id"), At = r.Instant("at"), Key = r.Text("key"), Candidate = r.TextOrNull("candidate") ?? "", Outcome = r.Enum<TrialOutcome>("outcome"),
        Detail = r.TextOrNull("detail") ?? "", Labels = r.Int("labels"),
    };
}

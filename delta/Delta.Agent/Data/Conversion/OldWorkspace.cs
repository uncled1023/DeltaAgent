using System.Text.Json;
using Delta.Workspaces;
using Delta.Workspaces.Spoke;

namespace Delta.Agent.Data.Conversion;

/// <summary>
/// A workspace's link database (<c>workspace.db</c>): its audit log, its sealed days, the notes it took and the answers on
/// their way. The audit keeps its ids (and its counter); an outcome is the value its words named.
/// </summary>
internal static class OldWorkspace
{
    public static IReadOnlyList<OldTable> Tables { get; } =
    [
        new OldTable<AuditEntry>("audit", Audit),
        new OldTable<SealedAuditDay>("audit_sealed", r => new SealedAuditDay { Day = r.Date("day"), Hash = r.Text("hash") }),
        new OldTable<ReceivedNote>("received", r => new ReceivedNote { Ref = r.Text("ref"), At = r.Instant("at"), NoteId = r.LongOrNull("note") }),
        new OldTable<OutboxAnswer>("outbox", r => new OutboxAnswer
        {
            AskId = r.Text("ask_id"),
            Answer = JsonSerializer.Deserialize<SpokeAnswer>(r.Text("answer"), JsonSerializerOptions.Web)
                ?? throw new ConversionException("outbox", "answer", "not an answer"),
            Created = r.Instant("created"), Attempts = r.Int("attempts"), LastError = r.TextOrNull("last_error"),
        }),
    ];

    private static AuditEntry Audit(OldRow r)
    {
        var outcome = r.Text("outcome");
        return new AuditEntry
        {
            Id = r.Long("id"), At = r.Instant("at"), AskId = r.Text("ask_id") is { Length: > 0 } ask ? ask : null,
            Question = r.Text("question"), ForDelta = r.Text("for_delta"),
            Outcome = AuditOutcomes.Parse(outcome) ?? throw new ConversionException("audit", "outcome", $"not an outcome: {outcome}"),
            // Written joined by "; ", and only ever shown joined so: the same words either way.
            Reasons = r.TextOrNull("reasons") is { Length: > 0 } reasons ? [.. reasons.Split("; ")] : [],
            Ref = r.TextOrNull("ref"),
        };
    }
}

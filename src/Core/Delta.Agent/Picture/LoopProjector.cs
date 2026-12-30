using System.Text.Json.Nodes;
using Delta.Agent.Compartments;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent.Picture;

/// <summary>
/// How much of a record's content leaves this process (docs/orchestrator.md): all of it from an Open workspace (and from
/// Delta's own engine); from a Sealed one, none for Delta, and a card for the user's devices, sealed as it's sent
/// (<see cref="SealedCards"/>).
/// </summary>
public sealed class RecordShape(DeltaOptions options)
{
    public bool Full => options.PictureOut == "full";

    public PictureRecord Make(ItemId id, JsonObject structure, JsonObject content) =>
        Full ? new PictureRecord(id, structure, content, Label.Of(id.Owner), null)
            : new PictureRecord(id, structure, null, Label.None, SealedCards.Plain(id, content, options.SealedKeepDays is { } days ? Math.Max(1, days / 2) : null));
}

/// <summary>
/// Loops as records: open ones of any age, and the rest from the last 180 days. Structure: which way it goes, its dates and
/// state, the match token of the address it came from, and the loop it was merged into. Content: what, who, and where it
/// came from.
/// </summary>
public sealed class LoopProjector(DeltaOptions options, Owners owners, MatchTokens tokens, RecordShape shape, IHouseDoers? doers = null) : IProjector
{
    public const int Days = 180;

    public string Kind => RecordKinds.Loop;

    public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct)
    {
        if (!options.Engine)
        {
            return Task.FromResult<IReadOnlyList<PictureRecord>?>([]);  // loops are an engine's
        }
        using var db = EngineDb.Open(options);
        var since = DateTimeOffset.Now.AddDays(-Days);
        var loops = db.Loops.AsNoTracking()
            .Where(l => l.Status != LoopStatus.Deleted && (l.Status == LoopStatus.Open || l.Created >= since || l.ResolvedAt >= since)).ToList();
        // Its loops' links to yours (a Sealed workspace's, LoopLinks): to Delta only where its settings let them cross.
        var links = options.LinksOut?.Invoke() == true ? LoopLinks.Links(db) : [];
        var list = new List<PictureRecord>();
        var each = doers?.Each();
        foreach (var l in loops)
        {
            var owner = owners.OfSource(l.Source, l.Account);
            var people = each?.Invoke(l.Id) ?? [];
            var id = ItemId.Of(owner, RecordKinds.Loop, l.Id);
            var structure = new JsonObject
            {
                ["direction"] = l.Direction.Name(),
                ["status"] = l.Status.Name(),
                ["since"] = l.Created.ToString("o"),
                ["due"] = l.Due.Iso(),
                ["deadline"] = l.Deadline.Iso(),
                ["resolved"] = l.ResolvedAt?.ToString("o"),
                ["snoozed"] = l.SnoozedUntil?.ToString(),
                ["closedBy"] = l.ClosedBy?.Name(),
                // A closure Delta made (closedBy delta) waits for the user's review until this is true.
                ["reviewed"] = l.Reviewed,
                ["closeReason"] = l.CloseReason?.Name(),
                ["source"] = l.Source.Name(),
                ["person"] = tokens.Address(l.Address) is { } person ? new JsonArray(person) : new JsonArray(),
                ["message"] = l.Source is LoopSource.Email or LoopSource.EmailSent ? tokens.MessageId(l.SourceRef) : null,
                ["mergedInto"] = l.MergedInto is { } into ? ItemId.Of(owner, RecordKinds.Loop, into).ToString() : null,
                ["related"] = links.TryGetValue(l.Id, out var related) ? new JsonArray([.. related.Select(g => (JsonNode)g)]) : null,
            };
            var content = new JsonObject
            {
                ["what"] = l.What,
                ["person"] = l.Person,
                ["address"] = l.Address,
                ["account"] = l.Account,
                ["sourceRef"] = l.SourceRef,
                ["thread"] = l.ThreadId,
                ["context"] = l.Context,
                ["quote"] = l.Quote,
                ["closeNote"] = l.CloseNote,
            };
            if (people.Shared() && (Doing.Now(l.Doing, l.Doer, people), l.Did) is var (doing, did) && (doing != LoopDoing.Either || did.Count > 0))
            {
                content["doing"] = doing.Name();
                content["doer"] = doing == LoopDoing.One ? l.Doer ?? "" : null;
                content["did"] = new JsonArray([.. did.Select(d => (JsonNode)d)]);
            }
            list.Add(shape.Make(id, structure, content));
        }
        return Task.FromResult<IReadOnlyList<PictureRecord>?>(list);
    }
}

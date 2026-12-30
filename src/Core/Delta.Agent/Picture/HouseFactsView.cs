using System.Globalization;
using System.Text.Json.Nodes;
using Delta.Agent.Compartments;
using Delta.Workspaces;

namespace Delta.Agent.Picture;

/// <summary>The facts about the house (<see cref="HouseFacts"/>). Structure: when it was kept, and whether it's pinned. Content: its text.</summary>
public sealed class HouseFactProjector(DeltaOptions options, Owners owners, HouseFacts facts, RecordShape shape) : IProjector
{
    public string Kind => RecordKinds.HouseFact;

    public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<PictureRecord>?>(
        !options.Engine ? []  // an engine's
        : [.. facts.All().Select(f => shape.Make(ItemId.Of(owners.Self, Kind, f.Id),
            new JsonObject { ["created"] = f.Created.ToString("o"), ["pinned"] = f.Pinned }, new JsonObject { ["text"] = f.Text }))]);
}

/// <summary>
/// What Delta knows about the house: the facts the house's workspace sent it, so they're there while that can't be reached.
/// Only the house's own count; a workspace that isn't the house doesn't get to say what the house is like.
/// </summary>
public sealed class HouseFactsView(DeltaOptions options, PictureStore picture, ModelGate gate)
{
    /// <summary>The facts, pinned ones first; none without a house of its own.</summary>
    public List<HouseFact> All() => !options.HasHouse ? [] :
        [.. picture.Records(RecordKinds.HouseFact, options.House)
            .Where(r => !r.Deleted && gate.Model.Allows(r.ContentLabel) && (string?)r.Content?["text"] is { Length: > 0 })
            .Select(r => new HouseFact(long.TryParse(r.Id.Local, CultureInfo.InvariantCulture, out var id) ? id : 0, (string)r.Content!["text"]!,
                (bool?)r.Structure["pinned"] ?? false,
                DateTimeOffset.TryParse((string?)r.Structure["created"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : default))
            .OrderByDescending(f => f.Pinned).ThenBy(f => f.Id)];

    /// <summary>What became of facts about the user that were to be the house's.</summary>
    /// <param name="Moved">The ones that are the house's now.</param>
    /// <param name="Error">Why the rest weren't moved; null when all were.</param>
    public sealed record MoveResult(IReadOnlyList<long> Moved, string? Error);

    /// <summary>
    /// Makes facts about the user the house's, because the user picked them. Each is let go of only once the house has it, and
    /// only if it still says what was sent: stopped halfway, it's in both, and moving it again doubles nothing.
    /// </summary>
    public async Task<MoveResult> MoveAsync(IReadOnlyCollection<long> ids, ThreadStore thread, EngineForward forward, CancellationToken ct)
    {
        if (!options.HasHouse)
        {
            return new MoveResult([], "The house has no workspace of its own yet.");
        }
        var moved = new List<long>();
        foreach (var fact in thread.ProfileFacts().Where(f => ids.Contains(f.Id)).ToList())
        {
            var (status, body, problem) = await forward.SendAsync(options.House, "POST", "/api/house-facts",
                new JsonObject { ["text"] = fact.Text, ["pinned"] = fact.Pinned }, ct);
            if (problem is not null || status is < 200 or >= 300)
            {
                return new MoveResult(moved, problem ?? (string?)(body as JsonObject)?["error"] ?? $"The house's workspace answered {status}.");
            }
            if (thread.ProfileFacts().FirstOrDefault(f => f.Id == fact.Id) is { } now && now.Text != fact.Text)
            {
                return new MoveResult(moved, "One changed while it was being moved, so it's in both. Move it again.");
            }
            thread.DeleteProfileFact(fact.Id);
            moved.Add(fact.Id);
        }
        return new MoveResult(moved, null);
    }
}

/// <summary>The facts about the user to make the house's.</summary>
public sealed record HouseFactsPicked(long[]? Ids);

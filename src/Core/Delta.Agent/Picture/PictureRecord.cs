using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Delta.Agent.Compartments;

namespace Delta.Agent.Picture;

/// <summary>
/// An item's global id (docs/orchestrator.md, "Global ids"): <c>{owner}:{kind}:{id}</c>, such as <c>hgc:loop:450</c>. The
/// owner is the workspace that holds it; the id is that workspace's own. Two workspaces can both have a loop 450.
/// </summary>
public readonly record struct ItemId(string Owner, string Kind, string Local)
{
    public override string ToString() => $"{Owner}:{Kind}:{Local}";

    public static ItemId Of(string owner, string kind, object local) =>
        new(owner.Trim().ToLowerInvariant(), kind, Convert.ToString(local, System.Globalization.CultureInfo.InvariantCulture) ?? "");

    public static bool TryParse(string? text, out ItemId id)
    {
        id = default;
        var parts = (text ?? "").Split(':', 3);
        if (parts.Length != 3 || parts.Any(p => p.Length == 0) || !(RecordKinds.All.Contains(parts[1]) || parts[1] is RecordKinds.Shopping or RecordKinds.Transaction))
        {
            return false;
        }
        id = new ItemId(parts[0], parts[1], parts[2]);
        return true;
    }
}

/// <summary>The kinds of record every workspace shares (docs/orchestrator.md, "The picture").</summary>
public static class RecordKinds
{
    public const string Event = "event";
    public const string Booking = "booking";
    public const string Loop = "loop";

    /// <summary>Something on a shopping list. It's named this way when it's moved, but it's no record: the list is read from its workspace.</summary>
    public const string Shopping = "shopping";

    /// <summary>A bank transaction of an account shared at home. Named this way to hide it, but no record either: it's asked for there.</summary>
    public const string Transaction = "transaction";

    public const string Person = "person";
    public const string Message = "message";
    public const string Notice = "notice";
    public const string Package = "package";
    public const string Note = "note";
    public const string Activity = "activity";
    public const string Insight = "insight";

    /// <summary>What a workspace's own reflection proposes to keep (a fact, a lesson), waiting for the user.</summary>
    public const string Suggestion = "suggestion";

    /// <summary>How a workspace is doing (its message bridge, its reading budget): structure only, one record.</summary>
    public const string Health = "health";

    /// <summary>A day's model calls by hour, model and effort, and what they cost: structure only (<see cref="UsageProjector"/>).</summary>
    public const string Usage = "usage";

    /// <summary>A habit learned from a workspace's activity ("pays CPL around the 1st"), for Delta's daily review.</summary>
    public const string Pattern = "pattern";

    /// <summary>
    /// What's on a calendar that isn't the user's own (<see cref="SharedEventProjector"/>): one someone shares with them
    /// (Robin's, the council's: their plans), and the birthdays calendar. Kept apart from events: none of it is the user's plans.
    /// </summary>
    public const string Shared = "shared";

    /// <summary>A proactive move staged or queued by Delta or a workspace (<see cref="Actions"/>).</summary>
    public const string Action = "action";

    /// <summary>Daily personal health &amp; recovery summary projected from the Personal engine (<see cref="HealthStore"/>).</summary>
    public const string Wellness = "wellness";

    /// <summary>A lasting fact about the house, for everyone it's shared with (<see cref="HouseFactProjector"/>).</summary>
    public const string HouseFact = "house-fact";

    /// <summary>Someone in the contacts of another at home, shared with the user (<see cref="HousePersonProjector"/>): not one of the user's own people.</summary>
    public const string SharedPerson = "shared-person";

    /// <summary>A goal of someone else at home, shared with the user (<see cref="HouseGoalProjector"/>).</summary>
    public const string SharedGoal = "shared-goal";

    /// <summary>Who an area of a shared workspace is shared with (<see cref="SharingProjector"/>).</summary>
    public const string Sharing = "sharing";

    public static readonly IReadOnlySet<string> All =
        new HashSet<string>([Event, Booking, Loop, Person, Message, Notice, Package, Note, Activity, Insight, Suggestion, Health, Usage, Pattern, Shared, Action, Wellness, HouseFact, SharedPerson, SharedGoal, Sharing],
            StringComparer.Ordinal);
}

/// <summary>
/// One item a workspace knows, in the shape every workspace shares. <see cref="Structure"/> is what crosses from every
/// workspace (times, kinds, counts, match tokens). <see cref="Content"/> is the rest, as plain as the owner lets it out: in
/// full from an Open workspace, cleaned or not at all from a Sealed one; its label says which. <see cref="Card"/> is the full
/// item sealed for the user's devices, which Delta can't open.
/// </summary>
public sealed record PictureRecord(ItemId Id, JsonObject Structure, JsonObject? Content, Label ContentLabel, string? Card, bool Deleted = false)
{
    public string Kind => Id.Kind;

    public string Owner => Id.Owner;

    /// <summary>A removed item: only its id crosses.</summary>
    public static PictureRecord Removed(ItemId id) => new(id, [], null, Label.None, null, Deleted: true);

    /// <summary>Changes whenever anything in the record does: how a publisher knows what to send again.</summary>
    public string Hash
    {
        get
        {
            var text = $"{Id}\n{Structure.ToJsonString()}\n{Content?.ToJsonString()}\n{ContentLabel}\n{Card}\n{Deleted}";
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
        }
    }
}

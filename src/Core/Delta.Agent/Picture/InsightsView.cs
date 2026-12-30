using System.Globalization;
using System.Text.Json.Nodes;
using Delta.Agent.Compartments;

namespace Delta.Agent.Picture;

/// <summary>
/// What Delta noticed, as the user sees it (the loops and money pages' "Delta noticed", Today): Delta's own engine's insights
/// and the Open workspaces' (a Sealed one's raise their own notification candidates instead), ranked together by severity
/// and how useful the user finds each kind. Each row has its global id; a reaction to another workspace's goes to it
/// (<c>POST /api/items/{gid}/react</c>) and shows as pending until that workspace has it.
/// </summary>
public sealed class InsightsView(DeltaOptions options, Insights insights, Others others, Owners owners, IPendingCommands commands)
{
    private readonly TimeZoneInfo _zone = TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone);

    /// <summary>Every active insight, best first; another workspace's has Id 0.</summary>
    public List<(StoredInsight Insight, ItemId Gid)> Active()
    {
        var scores = Scores();
        return [.. insights.Active().Select(i => (Insight: i, Gid: ItemId.Of(owners.Self, RecordKinds.Insight, i.Id)))
            .Concat(others.Insights())
            .DistinctBy(x => x.Insight.Insight.Key)  // the same thing found in two workspaces (one person's birthday in both): once, Delta's own first
            .OrderByDescending(x => Insights.Rank(x.Insight, scores))];
    }

    /// <summary>How useful the user finds each kind, from their reactions in every workspace.</summary>
    public Dictionary<InsightKind, (double Score, int Rated)> Scores()
    {
        var counts = insights.KindCounts();
        foreach (var (kind, (useful, rated)) in others.KindCounts())
        {
            var (u, r) = counts.GetValueOrDefault(kind);
            counts[kind] = (u + useful, r + rated);
        }
        return Insights.Scores(counts);
    }

    /// <summary>One by its global id: Delta's own engine's or another workspace's (null if it isn't active).</summary>
    public (StoredInsight Insight, ItemId Gid)? Get(ItemId gid) =>
        gid.Owner == owners.Self && long.TryParse(gid.Local, out var id)
            ? insights.Get(id) is { } own ? (own, gid) : null
            : others.Insights().FirstOrDefault(x => x.Gid == gid) is { Insight: not null } found ? found : null;

    /// <summary>
    /// One row as the pages take it: the insight, <c>gid</c>, <c>workspace</c> (null for Delta's own) and <c>pending</c>.
    /// Another workspace's has no id: it's talked about by its gid (the chat is Delta's; a note goes to its desk there), and corrected there.
    /// </summary>
    public JsonObject Row((StoredInsight Insight, ItemId Gid) x, Func<InsightKind, bool> correctable, HashSet<string>? pending = null)
    {
        var (i, gid) = x;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.Now, _zone).Date);
        var own = i.Id != 0;
        var scores = Scores();
        return new JsonObject
        {
            ["id"] = own ? i.Id : null, ["gid"] = gid.ToString(), ["workspace"] = own ? null : gid.Owner,
            ["kind"] = i.Kind.Name(), ["severity"] = i.Severity.Name(), ["title"] = i.Insight.Title, ["detail"] = i.Insight.Detail,
            ["when"] = InsightDays.Show(i.Insight.When, today),
            ["whenDate"] = InsightDays.Date(i.Insight.When)?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["person"] = i.Insight.Person, ["link"] = i.Insight.Link, ["created"] = i.Created.ToString("o"),
            ["area"] = Delta.Workspaces.MemberAccess.AreaOf(i.Kind),  // which part of a shared workspace it's in: who else sees it
            ["card"] = i.Insight.Card,  // a Sealed workspace's side of it, opened on the device
            ["notified"] = i.NotifiedAt?.ToString("o"), ["reaction"] = i.Reaction?.Name(),
            ["quiet"] = scores.TryGetValue(i.Insight.Kind, out var s) && Insights.Demoted(s),
            ["correctable"] = own && correctable(i.Insight.Kind),
            ["pending"] = (pending ?? commands.Pending()).Contains(gid.ToString()),
        };
    }
}

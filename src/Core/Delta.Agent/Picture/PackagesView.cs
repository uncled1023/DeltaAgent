using System.Text.Json.Nodes;
using Delta.Agent.Compartments;

namespace Delta.Agent.Picture;

/// <summary>
/// The packages the user sees (website, phone, Today): Delta's own engine's and every other workspace's, each with its
/// global id. What's done to one goes to the workspace that holds it (<c>POST /api/items/{gid}/picked-up</c>); a change on
/// its way shows as pending until that workspace has it. Another workspace's history stays there: its page has the card only.
/// </summary>
public sealed class PackagesView(DeltaOptions options, Packages packages, Owners owners, Others others, IPendingCommands commands, DeliveryShares? shares = null)
{
    /// <summary>Every workspace's packages worth showing now (as <see cref="Packages.Current"/>), most pressing first.</summary>
    public List<(Package Package, ItemId Gid, bool Sealed)> Current(DateTimeOffset now, int recentDays = 3)
    {
        var theirs = others.Packages();
        var shown = Packages.Shown(theirs.Select(x => x.Package), now, recentDays).ToHashSet();
        return [.. packages.Current(now, recentDays).Select(p => (Package: p, Gid: Gid(p), Sealed: false))
            .Concat(theirs.Where(x => shown.Contains(x.Package)))
            .OrderBy(x => Packages.Order(x.Package, now)).ThenBy(x => x.Package.Expected ?? DateOnly.MaxValue)];
    }

    /// <summary>One of another workspace's packages (null if it's not in the picture).</summary>
    public (Package Package, ItemId Gid, bool Sealed)? Other(ItemId gid) =>
        others.Packages().FirstOrDefault(x => x.Gid == gid) is { Package: not null } found ? found : null;

    public ItemId Gid(Package p) => ItemId.Of(owners.Self, RecordKinds.Package, p.Id);

    /// <summary>
    /// The card (<see cref="Packages.Json"/>) with where it lives: <c>gid</c>, <c>key</c> (what pages link by: the number
    /// for Delta's own, else the global id), <c>workspace</c>, <c>sealed</c> and <c>pending</c>. Another workspace's has no
    /// number (id null).
    /// </summary>
    public JsonObject Card((Package Package, ItemId Gid, bool Sealed) x, DateOnly today, HashSet<string>? pending = null,
        Func<Package, ItemId, (bool Shareable, string? Seen)>? seen = null)
    {
        var card = Plain(x.Package, x.Gid, x.Sealed, today, options.You.PostOfficeName, (pending ?? commands.Pending()).Contains(x.Gid.ToString()));
        card["hidden"] = others.HiddenFrom(x.Gid);
        card["whose"] = x.Package.Theirs?.Name;
        (card["shareable"], card["seen"]) = (seen ?? Seen())(x.Package, x.Gid);
        return card;
    }

    /// <summary>Whether there's anyone at home to share the user's own packages with.</summary>
    public bool Shares => shares?.With.Count > 0;

    /// <summary>What each card says of who else sees it, for several at once.</summary>
    public Func<Package, ItemId, (bool Shareable, string? Seen)> Seen() => shares?.Sayer() ?? ((_, _) => (false, null));

    /// <summary>The card from the package alone (an engine's page: its own package, by its number).</summary>
    public static JsonObject Plain(Package package, ItemId gid, bool @sealed, DateOnly today, string? postOffice, bool pending = false)
    {
        var card = Packages.Json(Packages.View(package, today, postOffice));
        var own = package.Id != 0;
        card["id"] = own ? package.Id : null;
        card["gid"] = gid.ToString();
        card["key"] = own ? package.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) : gid.ToString();
        card["workspace"] = gid.Owner;
        card["sealed"] = @sealed;
        card["pending"] = pending;
        return card;
    }
}

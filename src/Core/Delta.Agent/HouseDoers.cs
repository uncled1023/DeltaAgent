using Delta.Workspaces;
using Delta.Workspaces.Spoke;

namespace Delta.Agent;

/// <summary>Someone who may do a shared workspace's to-dos.</summary>
/// <param name="Id">"" for whoever runs it, as everywhere (<see cref="ChangeScope.Person"/>).</param>
public sealed record HousePerson(string Id, string Name)
{
    /// <summary>Their name as it's said; someone Delta has no name for is still someone.</summary>
    public string Said => Name.Length > 0 ? Name : "Someone";
}

/// <summary>Who may do the to-dos here. Without one (a workspace of one person's own, Delta itself), only the user.</summary>
public interface IHouseDoers
{
    /// <summary>Whoever runs it, and each member who may change its lists.</summary>
    IReadOnlyList<HousePerson> Doers();

    /// <summary>The same for each to-do, by its number, as things are now: whoever it's hidden from can't do it.</summary>
    Func<long, IReadOnlyList<HousePerson>> Each()
    {
        var all = Doers();
        return _ => all;
    }
}

/// <summary>A shared workspace's, from its members and its signed settings, read each time.</summary>
public sealed class HouseDoers(WorkspaceInstance instance, Loops loops, DeltaOptions options) : IHouseDoers
{
    public IReadOnlyList<HousePerson> Doers()
    {
        var settings = instance.Settings;
        var name = instance.Config.You?.Name is { } n && n != You.Unnamed ? n : "";
        return [new("", name), .. (settings.Open ? instance.Config.Members : [])
            .Where(m => settings.AccessOf(m.Id).May(Areas.Lists, change: true)).Select(m => new HousePerson(m.Id, m.Name))];
    }

    public Func<long, IReadOnlyList<HousePerson>> Each()
    {
        var all = Doers();
        var hidden = all.Shared() ? all.Select(d => (Person: d, From: HiddenSet.Of(options, d.Id))).ToList() : [];
        return hidden.Any(d => d.From.Any) ? loop => [.. hidden.Where(d => d.From.Sees(loop)).Select(d => d.Person)] : _ => all;
    }

    /// <summary>Who there is, or who sees what, may have changed: nothing waits for the part of someone who's gone.</summary>
    public void Settle()
    {
        var each = Each();
        loops.SettleParts(loop => [.. each(loop).Select(d => d.Id)]);
    }
}

/// <summary>Who does what, read and said the same everywhere.</summary>
public static class Doing
{
    /// <summary>Whether there's anyone to share a to-do between.</summary>
    public static bool Shared(this IReadOnlyList<HousePerson> doers) => doers.Count > 1;

    /// <summary>Who may do one to-do.</summary>
    public static IReadOnlyList<HousePerson> For(this IHouseDoers? doers, long loop) => doers?.Each()(loop) ?? [];

    /// <summary>The person whose change this is.</summary>
    public static string Me => ChangeScope.Current?.Person ?? "";

    /// <summary>
    /// Who does it, as asked: <paramref name="doing"/> is "either", "both" or "one" with <paramref name="person"/> (an id or a
    /// name; none is whoever asks). Null with why not.
    /// </summary>
    public static ((LoopDoing Doing, string? Doer)? Is, string? Problem) Read(IReadOnlyList<HousePerson> doers, string? doing, string? person)
    {
        if (!doers.Shared())
        {
            return (null, "Nobody else may do the to-dos here.");
        }
        if (EnumText.Parse<LoopDoing>(doing) is not { } which)
        {
            return (null, "doing must be either, both, or one with a person");
        }
        if (which != LoopDoing.One)
        {
            return ((which, null), null);
        }
        var id = person ?? Me;
        var found = doers.FirstOrDefault(d => d.Id == id) ?? doers.FirstOrDefault(d => d.Name.Length > 0 && d.Name.Equals(id.Trim(), StringComparison.OrdinalIgnoreCase));
        return found is null ? (null, $"They may not do the to-dos here. Who may: {string.Join(", ", doers.Select(d => d.Said))}.") : ((which, found.Id), null);
    }

    /// <summary>The same in the words of a chat: "both", "either", "me", or a name.</summary>
    public static ((LoopDoing Doing, string? Doer)? Is, string? Problem) Said(IReadOnlyList<HousePerson> doers, string who) => who.Trim().ToLowerInvariant() switch
    {
        "both" or "everyone" or "all" or "us" => Read(doers, "both", null),
        "either" or "anyone" or "whoever" => Read(doers, "either", null),
        "me" or "i" or "myself" or "the user" => Read(doers, "one", null),
        _ => Read(doers, "one", who.Trim()),
    };

    /// <summary>
    /// What a loop counts as with who there is now: one given to someone who's gone is anyone's again, and with nobody to share
    /// it, it's simply the user's.
    /// </summary>
    public static LoopDoing Now(LoopDoing doing, string? doer, IReadOnlyList<HousePerson> doers) =>
        !doers.Shared() || doing == LoopDoing.One && doers.All(d => d.Id != (doer ?? "")) ? LoopDoing.Either : doing;

    /// <summary>Who's still to do an open one; null: whoever gets to it.</summary>
    public static IReadOnlyList<string>? Left(LoopDoing doing, string? doer, IReadOnlyList<string> did, IReadOnlyList<HousePerson> doers) => Now(doing, doer, doers) switch
    {
        LoopDoing.One => [doer ?? ""],
        LoopDoing.Both => [.. doers.Select(d => d.Id).Where(id => !did.Contains(id))],
        _ => null,
    };

    /// <summary>
    /// "For Robin", "For both of you · Robin's part is done", "You and Robin did it"; null when there's nothing to say.
    /// </summary>
    /// <param name="me">Who reads it; null: told by name, for the model.</param>
    public static string? Text(Loop l, IReadOnlyList<HousePerson> doers, string? me)
    {
        string Name(string id) => id == me ? "you" : doers.FirstOrDefault(d => d.Id == id)?.Said ?? "Someone";
        if (l.Status != LoopStatus.Open)
        {
            var names = l.Did.OrderBy(id => id != me).Select(Name).ToList();
            return l.Status != LoopStatus.Done || names.Count == 0 || !doers.Shared() ? null : $"{Capital(And(names))} did it";
        }
        var doing = Now(l.Doing, l.Doer, doers);
        if (doing == LoopDoing.Either)
        {
            return null;
        }
        if (doing == LoopDoing.One)
        {
            return $"For {Name(l.Doer ?? "")}";
        }
        var all = me is null ? $"For {And([.. doers.Select(d => d.Said)])}" : doers.Count == 2 ? "For both of you" : "For everyone";
        return string.Join(" \u00b7 ", [all, .. l.Did.Where(id => doers.Any(d => d.Id == id)).Select(id => id == me ? "Your part is done" : $"{Name(id)}'s part is done")]);
    }

    /// <summary>"Robin", "Robin and Sam", "Robin, Sam and Pat"; nothing for nobody.</summary>
    public static string And(IReadOnlyList<string> names) =>
        names.Count < 2 ? string.Concat(names) : $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]}";

    private static string Capital(string s) => char.ToUpperInvariant(s[0]) + s[1..];
}

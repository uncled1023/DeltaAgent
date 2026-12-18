using System.Globalization;
using System.Text.Json.Nodes;
using Delta.Agent.Picture;
using Microsoft.EntityFrameworkCore;

namespace Delta.Workspaces;

/// <summary>
/// What went wrong between Delta and a workspace that the user has to know about (docs/orchestrator.md, "When something
/// goes wrong"): the link itself (another version of the protocol, so its WebSocket was turned away), and the user's own
/// commands that won't be done. Each is said in Delta's own words (a verb, a kind, the workspace's name), never in a
/// workspace's: a reason a workspace gives may name what's in its items.
/// </summary>
public sealed partial class WorkspaceHub
{
    /// <summary>How long a command that won't be done shows on Today.</summary>
    public static readonly TimeSpan FailureShownFor = TimeSpan.FromDays(1);

    /// <summary>
    /// Something wrong with a workspace's link, until it's <see cref="Clear"/>ed (the same kind again replaces it). True when
    /// it's new (not already shown).
    /// </summary>
    public bool Problem(string workspace, string kind, string title, string? note)
    {
        using var db = Db();
        var problem = db.LinkProblems.Find(workspace, kind);
        var known = problem is not null;
        problem ??= db.LinkProblems.Add(new LinkProblem { Workspace = workspace, Kind = kind, Since = DateTimeOffset.UtcNow }).Entity;
        (problem.Title, problem.Note) = (title, note);
        db.SaveChanges();
        return !known;
    }

    /// <summary>It's fine again.</summary>
    public void Clear(string workspace, string kind)
    {
        using var db = Db();
        db.LinkProblems.Where(p => p.Workspace == workspace && p.Kind == kind).ExecuteDelete();
    }

    /// <summary>What's wrong with the workspaces' links now, as alerts (the settings check shows each).</summary>
    public List<JsonObject> LinkAlerts()
    {
        var linked = Links().Select(l => l.Name).ToHashSet(StringComparer.Ordinal);
        using var db = Db();
        return [.. db.LinkProblems.AsNoTracking().OrderBy(p => p.Workspace).ThenBy(p => p.Kind).AsEnumerable()
            .Where(p => linked.Contains(p.Workspace)).Select(p => Alert(p.Workspace, p.Title, p.Note))];
    }

    /// <summary>
    /// A command the user gave won't be done: kept for Today for a day. Commands Delta's own rules sent (their ids say which
    /// rule, so they're never a bare id) aren't the user's to hear about; they're only logged.
    /// </summary>
    void ICommandQueue.Failed(string workspace, ItemCommand command, CommandResult result, DateTimeOffset at)
    {
        if (command.Id.Contains(':'))
        {
            return;
        }
        var name = Others.Name(workspace);
        var kind = ItemId.TryParse(command.Target, out var target) ? target.Kind : "item";
        var (title, note) = result switch
        {
            { Missing: true } => ($"Couldn't {command.Verb} a {kind} in {name}", $"{name} has no such {kind} any more (it may have been removed there)."),
            { Retry: true } => ($"Couldn't {command.Verb} a {kind} in {name}", $"{name} didn't take it in {WorkspaceCommands.GiveUpAfter.TotalDays:0} days. Do it again once it's back."),
            _ => ($"Couldn't {command.Verb} a {kind} in {name}", $"{name} couldn't do that to it. Its own page may say more."),
        };
        using var db = Db();
        var failed = db.FailedCommands.Find(command.Id) ?? db.FailedCommands.Add(new FailedCommand { Id = command.Id }).Entity;
        (failed.Workspace, failed.Title, failed.Note, failed.At) = (workspace, title, note, at);
        var old = at - TimeSpan.FromDays(7);
        db.FailedCommands.RemoveRange(db.FailedCommands.AsEnumerable().Where(f => f.At < old));
        db.SaveChanges();
    }

    /// <summary>The user's commands that won't be done, from the last day, as alerts for Today.</summary>
    public List<JsonObject> CommandAlerts(DateTimeOffset now)
    {
        var since = now - FailureShownFor;
        using var db = Db();
        return [.. db.FailedCommands.AsNoTracking().AsEnumerable().Where(f => f.At >= since).OrderBy(f => f.At)
            .Select(f => Alert(f.Workspace, f.Title, f.Note))];
    }

    /// <summary>Records of a workspace's Delta couldn't take (<see cref="PictureStore.Skipped"/>), as alerts.</summary>
    public static IEnumerable<JsonObject> SkippedAlerts(IEnumerable<SkippedRecords> skipped) => skipped.Select(s => Alert(s.Feed,
        $"Delta couldn't take {s.Count} of {Others.Name(s.Feed)}'s records",
        $"It sent {string.Join("; ", s.Why.Take(3))}. The rest of what it knows is on Delta. Usually one of the two is older than the other: "
        + "update them (Settings → Overview → Delta Host → Update them)."));

    private static JsonObject Alert(string workspace, string title, string? note) =>
        new() { ["title"] = title, ["note"] = note, ["target"] = "workspace", ["workspace"] = workspace };

    /// <summary>What a workspace on another version of the protocol is told, and the user shown.</summary>
    public static (string Title, string Note) VersionProblem(string workspace, int? version)
    {
        var name = Others.Name(workspace);
        var newer = version > SpokeApi.Version;
        return ($"{name} and Delta speak different versions of the workspace protocol",
            $"{name} speaks version {version?.ToString(CultureInfo.InvariantCulture) ?? "(none)"}, Delta speaks version {SpokeApi.Version}. "
            + (newer ? "Update Delta." : "Update the workspace: Settings → Overview → Delta Host → Update them.")
            + " Meanwhile it talks to Delta the older way, over plain HTTP.");
    }
}

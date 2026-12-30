using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant;

/// <summary>Where the engine's pages can be read: the workspace a page without a choice is for, and each one that serves them.</summary>
/// <param name="House">The one shopping is in, when Delta says.</param>
public sealed record PagePlaces(string Default, IReadOnlyList<(string Name, bool Online)> List, string? House = null);

/// <summary>
/// Which workspace a page is for. The engine's pages (notes, money, habits, routines, a person, the message bridges) are a
/// workspace's: Delta passes each to the one named by <c>?in=</c>, else its default (Personal). The choice is this phone's, the
/// same on every such page; an item from another workspace goes to the one that has it.
/// </summary>
public sealed partial class DeltaClient
{
    private const string ChosenKey = "deltaWorkspace";
    private const string SharedKey = "deltaShared";
    private const string DoersKey = "deltaDoers";
    private const string PeopleKey = "deltaPeople";
    private PagePlaces? _places;

    /// <summary>Who things are shared with, as Delta last said: there from the start, also offline.</summary>
    static DeltaClient()
    {
        try
        {
            Workspaces.TakeSharing(JsonNode.Parse(Preferences.Get(SharedKey, "{}")));
            Workspaces.TakePeople(JsonNode.Parse(Preferences.Get(PeopleKey, "{}")));
            Workspaces.TakeDoers(JsonNode.Parse(Preferences.Get(DoersKey, "{}")));
        }
        catch (System.Text.Json.JsonException)
        {
            // asked again when Delta is reached
        }
    }

    /// <summary>Where pages can be read, as Delta last said (null until it has).</summary>
    public PagePlaces? Places => _places;

    /// <summary>The choice changed: pages showing a workspace's data load again.</summary>
    public static event Action? WorkspaceChanged;

    /// <summary>Where pages can be read (asked once, then as asked; the last answer when Delta can't be reached).</summary>
    public async Task<PagePlaces?> GetPagePlacesAsync(bool fresh = false, CancellationToken ct = default)
    {
        if (_places is not null && !fresh)
        {
            return _places;
        }
        try
        {
            if (await SendAsync(HttpMethod.Get, "/api/pages/workspaces", null, ct) is JsonObject o)
            {
                _places = new PagePlaces((string?)o["default"] ?? "personal",
                    [.. (o["list"] as JsonArray ?? []).Select(p => ((string?)p?["name"] ?? "", (bool?)p?["online"] ?? false)).Where(p => p.Item1.Length > 0)], (string?)o["house"]);
                Workspaces.TakeSharing(o["shared"]);
                Preferences.Set(SharedKey, o["shared"]?.ToJsonString() ?? "{}");
                Workspaces.TakePeople(o["people"]);
                Preferences.Set(PeopleKey, o["people"]?.ToJsonString() ?? "{}");
                Workspaces.TakeDoers(o["doers"]);
                Preferences.Set(DoersKey, o["doers"]?.ToJsonString() ?? "{}");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Delta's default, until it answers
        }
        return _places;
    }

    /// <summary>The workspace this phone's pages are for: its choice while that's still there, else Delta's default.</summary>
    public string? ChosenWorkspace =>
        Preferences.Get(ChosenKey, "") is { Length: > 0 } chosen && _places?.List.Any(p => p.Name == chosen) == true ? chosen : _places?.Default;

    /// <summary>
    /// Where something saved from outside the notes page goes (shared from another app): the chosen one, but never the house's
    /// for having been looked at last. Others see what's there, and nothing here says so. Null: Delta's default.
    /// </summary>
    public string? OwnWorkspace => ChosenWorkspace is { } chosen && chosen != _places?.House ? chosen : _places?.Default;

    public void ChooseWorkspace(string name)
    {
        Preferences.Set(ChosenKey, name);
        WorkspaceChanged?.Invoke();
    }

    /// <summary>A path with the workspace it's for; none leaves it to Delta's default.</summary>
    public static string In(string path, string? workspace) =>
        workspace is not { Length: > 0 } ? path : $"{path}{(path.Contains('?') ? '&' : '?')}in={Uri.EscapeDataString(workspace)}";

    /// <summary>The workspace a global id ("hgc:loop:12") belongs to, and its id there.</summary>
    public static (string Owner, string Local)? Parts(string? gid) =>
        gid is { } g && g.IndexOf(':') is var first and > 0 && g.LastIndexOf(':') is var last and > 0
            ? (g[..first], g[(last + 1)..]) : null;

    /// <summary>An engine page's path for the chosen workspace (once Delta has said where pages can be read).</summary>
    private async Task<string> EngineAsync(string path, CancellationToken ct)
    {
        await GetPagePlacesAsync(false, ct);
        return In(path, ChosenWorkspace);
    }
}

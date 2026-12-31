using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant;

/// <summary>A workspace as Delta lists it on the Settings pages: whether it's in touch, approved, and its signed settings.</summary>
public sealed record WorkspaceInfo(string Name, string SignPub, bool Online, DateTimeOffset? LastSeen, bool Approved, JsonObject Settings,
    bool SettingsSigned, int SealedItems);

/// <summary>Delta Host as the phone sees it: whether it runs on the server, and the workspaces it runs there.</summary>
public sealed record HostInfo(bool Running, string? Version, IReadOnlyList<(string Name, string State)> Workspaces, bool Server = true)
{
    public string? StateOf(string name) => Workspaces.FirstOrDefault(w => w.Name == name).State is { Length: > 0 } s ? s : null;
}

/// <summary>The Settings pages' calls (docs/orchestrator.md, "Settings, as pages"): the workspaces, and Delta's own settings.</summary>
public sealed partial class DeltaClient
{
    public async Task<IReadOnlyList<WorkspaceInfo>> GetWorkspacesAsync(CancellationToken ct = default) =>
        [.. (await SendLiveAsync(HttpMethod.Get, "/api/workspaces", null, ct) as JsonArray ?? []).OfType<JsonObject>().Select(w => new WorkspaceInfo(
            (string?)w["name"] ?? "", (string?)w["signPub"] ?? "", (bool?)w["online"] ?? false,
            DateTimeOffset.TryParse((string?)w["lastSeen"], out var seen) ? seen : null, (bool?)w["approved"] ?? false,
            (string?)w["settings"] is { Length: > 0 } json && JsonNode.Parse(json) is JsonObject s ? s : [],
            (bool?)w["settingsSigned"] ?? false, (int?)w["sealedItems"] ?? 0))];

    /// <summary>A workspace's settings, signed by this phone (a loosening needs an approved device's signature).</summary>
    public Task SaveWorkspaceSettingsAsync(string name, string json, JsonObject signature, CancellationToken ct = default) =>
        SendLiveAsync(HttpMethod.Put, $"/api/workspaces/{Uri.EscapeDataString(name)}/settings", new JsonObject { ["json"] = json, ["signature"] = signature }, ct);

    /// <summary>Delta Host on the server: whether it runs, and each workspace it runs with its service's state.</summary>
    public async Task<HostInfo> GetHostAsync(CancellationToken ct = default)
    {
        var o = await SendLiveAsync(HttpMethod.Get, "/api/host", null, ct) as JsonObject ?? [];
        return new HostInfo((bool?)o["running"] ?? false, (string?)o["version"],
            [.. (o["workspaces"] as JsonArray ?? []).OfType<JsonObject>().Select(w => ((string?)w["name"] ?? "", (string?)w["state"] ?? ""))], (bool?)o["server"] ?? true);
    }

    /// <summary>A request for Delta Host, signed by this phone.</summary>
    public Task AskHostAsync(string json, JsonObject signature, CancellationToken ct = default) =>
        SendLiveAsync(HttpMethod.Post, "/api/host", new JsonObject { ["json"] = json, ["signature"] = signature }, ct);

    public async Task<JsonObject> GetHostResultAsync(string id, CancellationToken ct = default) =>
        await SendLiveAsync(HttpMethod.Get, $"/api/host/requests/{Uri.EscapeDataString(id)}", null, ct) as JsonObject ?? [];

    /// <summary>Delta's own settings: budgets, the caps, the embedding model, the checks across workspaces, each workspace's attention.</summary>
    public async Task<JsonObject> GetDeltaSettingsAsync(CancellationToken ct = default) =>
        await SendLiveAsync(HttpMethod.Get, "/api/delta/settings", null, ct) as JsonObject ?? throw new InvalidOperationException("Delta sent no settings.");

    /// <summary>Changes the ones named; Delta answers with them all as they now stand.</summary>
    public async Task<JsonObject> SaveDeltaSettingsAsync(JsonObject change, CancellationToken ct = default) =>
        await SendLiveAsync(HttpMethod.Put, "/api/delta/settings", change, ct) as JsonObject ?? throw new InvalidOperationException("Delta sent no settings.");

    /// <summary>Today's model use: Delta's jobs, and each workspace's (on its own key).</summary>
    public async Task<JsonObject> GetUsageAsync(CancellationToken ct = default) =>
        await SendLiveAsync(HttpMethod.Get, "/api/usage?days=1", null, ct) as JsonObject ?? [];
}

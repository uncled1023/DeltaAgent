using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant;

/// <summary>End-to-end encryption's calls to Delta (docs/sealing.md): the key directory and sealed items (ciphertext only).</summary>
public sealed partial class DeltaClient
{
    /// <summary>The owner's identity, every device key with its approval, the workspaces, and which key is this phone's.</summary>
    public async Task<JsonObject> GetKeysAsync(CancellationToken ct = default) =>
        (await SendLiveAsync(HttpMethod.Get, "/api/keys", null, ct)) as JsonObject ?? throw new InvalidOperationException("Delta sent no key directory.");

    /// <summary>Every paired device and website sign-in ("current" is this phone), each to show with its key.</summary>
    public async Task<JsonArray> GetDevicesAsync(CancellationToken ct = default) =>
        (await SendLiveAsync(HttpMethod.Get, "/api/devices", null, ct)) as JsonArray ?? [];

    public Task RenameDeviceAsync(long id, string name, CancellationToken ct = default) =>
        SendLiveAsync(HttpMethod.Post, $"/api/devices/{id}/name", new JsonObject { ["name"] = name }, ct);

    public Task RemoveDeviceAsync(long id, CancellationToken ct = default) => SendLiveAsync(HttpMethod.Delete, $"/api/devices/{id}", null, ct);

    public long DeviceId => _settings.DeviceId ?? throw new NotPairedException("Pair with Delta first.");

    public Task RegisterKeyAsync(string name, string agreePub, string signPub, string at, string proof, CancellationToken ct = default) =>
        SendLiveAsync(HttpMethod.Post, "/api/keys/register",
            new JsonObject { ["name"] = name, ["agreePub"] = agreePub, ["signPub"] = signPub, ["at"] = at, ["proof"] = proof }, ct);

    /// <summary>A new password for this person's account on Delta's website; the username it's for.</summary>
    /// <param name="signature">By this phone's approved key, once encryption is set up (null before).</param>
    public async Task<string> ResetPasswordAsync(string password, JsonObject? signature, CancellationToken ct = default) =>
        (string?)(await SendLiveAsync(HttpMethod.Post, "/api/account/reset", new JsonObject { ["new"] = password, ["signature"] = signature }, ct))?["username"] ?? "";

    public Task SetUpKeysAsync(string ownerPub, string keyId, JsonObject approval, CancellationToken ct = default) =>
        SendLiveAsync(HttpMethod.Post, "/api/keys/setup", new JsonObject { ["ownerPub"] = ownerPub, ["keyId"] = keyId, ["approval"] = approval }, ct);

    public Task ApproveKeyAsync(string keyId, JsonObject approval, CancellationToken ct = default) =>
        SendLiveAsync(HttpMethod.Post, $"/api/keys/{Uri.EscapeDataString(keyId)}/approve", approval, ct);

    public Task ApproveWorkspaceAsync(string name, JsonObject approval, CancellationToken ct = default) =>
        SendLiveAsync(HttpMethod.Post, $"/api/workspaces/{Uri.EscapeDataString(name)}/approve", approval, ct);

    public Task RevokeKeyAsync(string keyId, JsonObject revocation, CancellationToken ct = default) =>
        SendLiveAsync(HttpMethod.Post, $"/api/keys/{Uri.EscapeDataString(keyId)}/revoke", revocation, ct);

    /// <summary>A workspace's audit log: one sealed item a day (refs, newest first), which only an approved device opens.</summary>
    public async Task<List<string>> GetWorkspaceAuditAsync(string workspace, CancellationToken ct = default) =>
        (await SendAsync(HttpMethod.Get, $"/api/workspaces/{Uri.EscapeDataString(workspace)}/audit", null, ct) as JsonArray ?? [])
            .Select(d => (string?)d?["ref"]).OfType<string>().ToList();

    /// <summary>Delta's address as a browser anywhere reaches it (the remote one when set): where Monarch sends the browser back.</summary>
    public string PublicBase => (string.IsNullOrWhiteSpace(_settings.DeltaRemoteUrl) ? _settings.DeltaUrl : _settings.DeltaRemoteUrl).TrimEnd('/');

    /// <summary>A Monarch sign-in this phone started for a workspace: Delta keeps the code Monarch sends back for that state.</summary>
    public Task ExpectMonarchAsync(string workspace, string state, CancellationToken ct = default) =>
        SendLiveAsync(HttpMethod.Post, $"/api/workspaces/{Uri.EscapeDataString(workspace)}/monarch/expect", new JsonObject { ["state"] = state }, ct);

    /// <summary>The code Monarch sent back for that sign-in (once), or null while it hasn't yet.</summary>
    public async Task<string?> MonarchCodeAsync(string workspace, string state, CancellationToken ct = default) =>
        (string?)(await SendLiveAsync(HttpMethod.Get, $"/api/workspaces/{Uri.EscapeDataString(workspace)}/monarch/code?state={Uri.EscapeDataString(state)}", null, ct))?["code"];

    /// <summary>A sign-in this phone started for a workspace that comes back to Delta (Google with a Web client).</summary>
    public Task ExpectSignInAsync(string workspace, string state, CancellationToken ct = default) =>
        SendLiveAsync(HttpMethod.Post, $"/api/workspaces/{Uri.EscapeDataString(workspace)}/signin/expect", new JsonObject { ["state"] = state }, ct);

    /// <summary>The code sent back for that sign-in (once), or what the service said instead; both null while it hasn't come back.</summary>
    public async Task<(string? Code, string? Refused)> SignInCodeAsync(string workspace, string state, CancellationToken ct = default)
    {
        var got = await SendLiveAsync(HttpMethod.Get, $"/api/workspaces/{Uri.EscapeDataString(workspace)}/signin/code?state={Uri.EscapeDataString(state)}", null, ct);
        return ((string?)got?["code"], (string?)got?["refused"]);
    }

    /// <summary>The match key as Delta keeps it (sealed by a device for every approved device), or null.</summary>
    public async Task<JsonObject?> GetMatchKeyAsync(CancellationToken ct = default) =>
        (await SendLiveAsync(HttpMethod.Get, "/api/match-key", null, ct))?["share"] as JsonObject;

    public Task PutMatchKeyAsync(JsonObject share, CancellationToken ct = default) => SendLiveAsync(HttpMethod.Put, "/api/match-key", share, ct);

    /// <summary>A sealed item fetched now (not from what's saved for offline): a setup answer, waited for.</summary>
    public Task<JsonNode?> GetSealedLiveAsync(string @ref, CancellationToken ct = default) =>
        SendLiveAsync(HttpMethod.Get, $"/api/sealed/{Uri.EscapeDataString(@ref)}", null, ct);

    /// <summary>A sealed item for this phone (ciphertext, saved for offline like any read: only this phone can open it).</summary>
    public Task<JsonNode?> GetSealedAsync(string @ref, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Get, $"/api/sealed/{Uri.EscapeDataString(@ref)}", null, ct);
}

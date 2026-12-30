using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Phone.Assistant;
using Delta.Sealing;

namespace Delta.Phone.Sealing;

/// <summary>A decrypted workspace item, or why it can't be shown here.</summary>
/// <param name="Error">Why it can't be shown, in a few words; <paramref name="Help"/> says what to do about it (or that there's nothing to do).</param>
public sealed record SealedItem(string? Title, string? Body, IReadOnlyList<(string Label, string Value)> Fields, string? Error, string? Help = null);

/// <summary>One device key as the phone shows it.</summary>
public sealed record SealKey(DirectoryKey Key, string Fingerprint, bool Valid, bool Mine, string? DeviceName, string? DeviceKind, long? DeviceId = null);

/// <summary>Where this phone stands with end-to-end encryption.</summary>
public sealed record SealStatus(bool SetUp, string? OwnerPub, string? OwnerFingerprint, bool OwnerChanged, SealKey? Me, bool Approved,
    IReadOnlyList<SealKey> Keys, IReadOnlyList<DirectoryKey> Valid,
    IReadOnlyList<(string Name, string SignPub, KeySignature? Approval, bool Speak, string? AgreePub, string? AgreeSig)> Workspaces);

/// <summary>
/// Workspace content on the phone (docs/sealing.md). Delta passes on only refs ([[work:T12]]) and ciphertext; the phone opens
/// items with its Keystore key to show them. Decrypted text stays in memory, is shown on screen only, and is remembered by
/// the <see cref="Tripwire"/> so it can't go to Claude when the phone asks it directly. Speech and the watch get a
/// placeholder ("a work item").
/// </summary>
public static class Sealed
{
    private const string OwnerPin = "sealOwnerPub";

    /// <summary>Fingerprints of everything decrypted on this phone: a model request containing any of it isn't sent.</summary>
    public static readonly SealedTripwire Tripwire = new();

    private static readonly ConcurrentDictionary<string, SealedItem> Items = new();
    private static readonly ConcurrentDictionary<string, Task<SealedItem>> Opening = new();
    private static (DateTime At, Task<SealStatus> Task)? _recent;
    private static bool _registered;

    private static DeltaClient Client => IPlatformApplication.Current?.Services.GetService<DeltaClient>()
        ?? throw new InvalidOperationException("Delta's client isn't ready.");

    // ---- the directory -------------------------------------------------------------------------------------------------

    private static async Task<PhoneDeviceKey> RegisterAsync(DeltaClient delta)
    {
        var key = PhoneDeviceKey.Get();
        if (!_registered)
        {
            var at = SealFormat.Now();
            var proof = SealFormat.B64u(key.Sign(SealFormat.RegisterStatement(key.KeyId, delta.DeviceId, at)));
            await delta.RegisterKeyAsync(DeviceInfo.Current.Name is { Length: > 0 } n ? n : "Phone", key.AgreePub, key.SignPub, at, proof);
            _registered = true;
        }
        return key;
    }

    public static async Task<SealStatus> StatusAsync()
    {
        var delta = Client;
        var key = await RegisterAsync(delta);
        var dir = await delta.GetKeysAsync();
        var ownerPub = (string?)dir["ownerPub"];
        var pinned = Preferences.Get(OwnerPin, "");
        var changed = pinned.Length > 0 && ownerPub is not null && pinned != ownerPub;
        var owner = changed ? pinned : ownerPub;
        var entries = new List<(DirectoryKey Key, string Fingerprint, string? Name, string? Kind, long? Device)>();
        foreach (var k in (dir["keys"] as JsonArray ?? []).OfType<JsonObject>())
        {
            entries.Add((new DirectoryKey((string)k["keyId"]!, (string)k["name"]!, (string)k["agreePub"]!, (string)k["signPub"]!,
                k["approval"].Deserialize<KeySignature>(Json), k["revocation"].Deserialize<KeySignature>(Json)),
                (string?)k["fingerprint"] ?? "", (string?)k["device"]?["name"], (string?)k["device"]?["kind"], (long?)k["device"]?["id"]));
        }
        var valid = owner is null ? [] : SealFormat.ValidKeys(entries.Select(e => e.Key).ToList(), owner);
        var validIds = valid.Select(k => k.KeyId).ToHashSet();
        var keys = entries.Select(e => new SealKey(e.Key, e.Fingerprint, validIds.Contains(e.Key.KeyId), e.Key.KeyId == key.KeyId, e.Name, e.Kind, e.Device)).ToList();
        var me = keys.FirstOrDefault(k => k.Mine);
        var approved = me?.Valid == true && !changed;
        if (approved && pinned.Length == 0)
        {
            Preferences.Set(OwnerPin, ownerPub);  // trusted from now on: another owner later means something is wrong
        }
        var workspaces = (dir["workspaces"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(w => ((string)w["name"]!, (string)w["signPub"]!, w["approval"].Deserialize<KeySignature>(Json), (bool?)w["speak"] ?? false,
                (string?)w["agreePub"], (string?)w["agreeSig"])).ToList();
        return new SealStatus(ownerPub is not null, owner, (string?)dir["ownerFingerprint"], changed, me, approved, keys, valid, workspaces);
    }

    /// <summary>Every paired device and website sign-in (Settings → Devices and encryption).</summary>
    public static Task<JsonArray> DevicesAsync() => Client.GetDevicesAsync();

    public static Task RenameDeviceAsync(long id, string name) => Client.RenameDeviceAsync(id, name);

    public static Task RemoveDeviceAsync(long id) => Client.RemoveDeviceAsync(id);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static JsonObject ToJson(KeySignature s) => new() { ["by"] = s.By, ["at"] = s.At, ["sig"] = s.Sig };

    /// <summary>Sets encryption up with this phone as the first device. Returns the recovery key, to be written down.</summary>
    public static async Task<string> SetUpAsync()
    {
        Forget();
        var delta = Client;
        var key = await RegisterAsync(delta);
        var me = (await StatusAsync()).Me?.Key ?? throw new InvalidOperationException("This phone's key didn't register.");
        var (ownerPub, recovery, owner) = SealFormat.NewOwner();
        using (owner)
        {
            var at = SealFormat.Now();
            var sig = SealFormat.SignWith(owner, SealFormat.EnrollStatement(me.KeyId, me.AgreePub, me.SignPub, me.Name, at, SealFormat.Owner));
            await delta.SetUpKeysAsync(ownerPub, key.KeyId, ToJson(new KeySignature(SealFormat.Owner, at, sig)));
        }
        Preferences.Set(OwnerPin, ownerPub);
        return recovery;
    }

    /// <summary>
    /// Sets a new password for the person's account on Delta's website; returns its username. Once encryption is set up this
    /// phone signs it, and has to be approved.
    /// </summary>
    public static async Task<string> ResetPasswordAsync(string password)
    {
        if (!PhoneDeviceKey.Supported || await StatusAsync() is not { SetUp: true } status)
        {
            return await Client.ResetPasswordAsync(password, null);
        }
        if (!status.Approved)
        {
            throw new InvalidOperationException("This phone isn't approved yet. Approve it under Settings → Devices and encryption (your recovery key works there), then try again.");
        }
        var key = PhoneDeviceKey.Get();
        var at = SealFormat.Now();
        var sig = SealFormat.B64u(key.Sign(SealFormat.PasswordStatement(password, Client.DeviceId, at, key.KeyId)));
        return await Client.ResetPasswordAsync(password, ToJson(new KeySignature(key.KeyId, at, sig)));
    }

    /// <summary>Approves another device's key (after the person compared the fingerprints).</summary>
    public static async Task ApproveAsync(DirectoryKey k)
    {
        Forget();
        var key = PhoneDeviceKey.Get();
        var at = SealFormat.Now();
        var sig = SealFormat.B64u(key.Sign(SealFormat.EnrollStatement(k.KeyId, k.AgreePub, k.SignPub, k.Name, at, key.KeyId)));
        await Client.ApproveKeyAsync(k.KeyId, ToJson(new KeySignature(key.KeyId, at, sig)));
    }

    /// <summary>Approves a workspace (after the person compared its fingerprint): it may seal content for the user.</summary>
    public static async Task ApproveWorkspaceAsync(string name, string signPub)
    {
        Forget();
        var key = PhoneDeviceKey.Get();
        var at = SealFormat.Now();
        var sig = SealFormat.B64u(key.Sign(SealFormat.WorkspaceStatement(name, signPub, at, key.KeyId)));
        await Client.ApproveWorkspaceAsync(name, ToJson(new KeySignature(key.KeyId, at, sig)));
    }

    /// <summary>A workspace's settings, signed here: it takes a change that lets more out or in only with an approved device's signature.</summary>
    public static async Task SaveWorkspaceSettingsAsync(string name, JsonObject settings)
    {
        var key = PhoneDeviceKey.Get();
        // Newer than the settings changed (their version), so the workspace takes them and never an older signed copy instead.
        var current = settings["version"] is JsonValue v && v.TryGetValue<long>(out var held) ? held : 0;
        settings["version"] = SealFormat.NextSettingsVersion(current, DateTimeOffset.UtcNow);
        var json = settings.ToJsonString();
        var at = SealFormat.Now();
        var sig = SealFormat.B64u(key.Sign(SealFormat.SettingsStatement(name, json, at, key.KeyId)));
        await Client.SaveWorkspaceSettingsAsync(name, json, ToJson(new KeySignature(key.KeyId, at, sig)));
    }

    /// <summary>
    /// Has Delta Host create, start, stop, update or remove a workspace on the server, signed here (Host does only what an
    /// approved device signed). Waits for Host's answer; throws with its reason when it didn't.
    /// </summary>
    public static async Task AskHostAsync(string op, string? name, CancellationToken ct = default)
    {
        var key = PhoneDeviceKey.Get();
        var id = SealFormat.B64u(System.Security.Cryptography.RandomNumberGenerator.GetBytes(12));
        var request = new JsonObject { ["id"] = id, ["op"] = op };
        if (name is not null)
        {
            request["name"] = name;
        }
        var json = request.ToJsonString();
        var at = SealFormat.Now();
        var sig = SealFormat.B64u(key.Sign(SealFormat.HostStatement(json, at, key.KeyId)));
        await Client.AskHostAsync(json, ToJson(new KeySignature(key.KeyId, at, sig)), ct);
        for (var i = 0; i < 100; i++)
        {
            await Task.Delay(i < 10 ? 1000 : 3000, ct);
            var result = await Client.GetHostResultAsync(id, ct);
            if ((bool?)result["done"] == true)
            {
                if ((bool?)result["ok"] != true)
                {
                    throw new InvalidOperationException((string?)result["error"] ?? "Delta Host couldn't do it.");
                }
                return;
            }
        }
        throw new TimeoutException("Delta Host hasn't answered: is its service running?");
    }

    // ---- notes sent to a workspace -------------------------------------------------------------------------------------

    /// <summary>
    /// The workspaces this phone can send notes to: approved (checked here, through the owner key this phone pinned) and with a
    /// receiving key their own identity key signed. Empty while this phone isn't approved, or when Delta can't be reached.
    /// </summary>
    public static async Task<IReadOnlyList<string>> NoteTargetsAsync()
    {
        try
        {
            var status = await StatusAsync();
            return status.Approved
                ? status.Workspaces.Where(w => Receiving(status, w.Name) is not null).Select(w => w.Name).ToList()
                : [];
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException or NotPairedException)
        {
            return [];
        }
    }

    private static string? Receiving(SealStatus status, string name) =>
        status.Workspaces.FirstOrDefault(w => w.Name == name) is { Name: not null } ws && status.OwnerPub is { } owner
        && SealFormat.WorkspaceApproved(ws.Name, ws.SignPub, ws.Approval, status.Valid, owner)
            ? SealFormat.WorkspaceAgreeKey(ws.Name, ws.SignPub, ws.AgreePub, ws.AgreeSig) : null;

    /// <summary>
    /// Seals a note for a workspace here and sends it (docs/sealing.md, "Sealed for a workspace"): only the workspace opens it,
    /// Delta relays ciphertext, and it's signed with this phone's key. <paramref name="note"/>: kind, title, text, fileName,
    /// mediaType, at, note, source. A file is encrypted here too and sent in pieces.
    /// </summary>
    public static async Task SendNoteAsync(string workspace, JsonObject note, byte[]? file = null, IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        var delta = Client;
        var status = await StatusAsync();
        if (!status.Approved || Receiving(status, workspace) is not { } agreePub)
        {
            throw new InvalidOperationException($"The {workspace} workspace can't take notes from this phone (Settings → Devices and encryption).");
        }
        var key = PhoneDeviceKey.Get();
        var @ref = SealFormat.InboundRef(workspace);
        var content = (JsonObject)note.DeepClone();
        string? upload = null;
        if (file is not null)
        {
            var (fileKey, nonce, encrypted) = SealFormat.EncryptInboundFile(@ref, file);
            content["fileKey"] = SealFormat.B64u(fileKey);
            content["fileNonce"] = SealFormat.B64u(nonce);
            CryptographicOperations.ZeroMemory(fileKey);
            using var stream = new MemoryStream(encrypted, writable: false);
            upload = await delta.UploadAsync($"/api/workspaces/{Uri.EscapeDataString(workspace)}/inbound/uploads", stream, encrypted.Length, progress, ct);
        }
        var envelope = SealFormat.SealInbound(@ref, workspace, agreePub, key.KeyId, DateTimeOffset.UtcNow,
            Encoding.UTF8.GetBytes(content.ToJsonString()), key.Sign);
        await delta.SendToWorkspaceAsync(workspace, JsonSerializer.SerializeToNode(envelope)!, upload, ct);
    }

    /// <summary>
    /// A setup request for a workspace (its model key, its connectors): sealed here for that workspace and signed with this
    /// phone's key, so the passwords and tokens in it pass through Delta unreadable. The workspace tries it first and answers
    /// sealed for the user's devices: this waits for that answer and opens it (<c>{ ok, error, … }</c>).
    /// </summary>
    public static async Task<JsonObject> SetupAsync(string workspace, JsonObject request, CancellationToken ct = default)
    {
        var (reply, signPub, key) = await SendSetupAsync(workspace, request, ct);
        var delta = Client;
        var until = DateTime.UtcNow + TimeSpan.FromMinutes(2);
        while (DateTime.UtcNow < until)
        {
            await Task.Delay(TimeSpan.FromSeconds(1.5), ct);
            JsonNode? node;
            try
            {
                node = await delta.GetSealedLiveAsync(reply, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
            {
                continue;  // not there yet
            }
            if (node?.Deserialize<SealedEnvelope>() is not { } answer)
            {
                continue;
            }
            var bytes = SealFormat.Open(answer, signPub, key) ?? throw new InvalidOperationException("The workspace's answer didn't check out.");
            return JsonNode.Parse(bytes) as JsonObject ?? throw new InvalidOperationException("The workspace's answer was empty.");
        }
        throw new TimeoutException($"The {workspace} workspace didn't answer in two minutes. Is it running?");
    }

    /// <summary>Seals a setup request for the workspace and sends it; where its answer will be, and how to open it.</summary>
    private static async Task<(string Reply, string SignPub, PhoneDeviceKey Key)> SendSetupAsync(string workspace, JsonObject request, CancellationToken ct)
    {
        var delta = Client;
        var status = await StatusAsync();
        var ws = status.Workspaces.FirstOrDefault(w => w.Name == workspace);
        if (!status.Approved || ws.Name is null || !SealFormat.WorkspaceApproved(ws.Name, ws.SignPub, ws.Approval, status.Valid, status.OwnerPub!)
            || Receiving(status, workspace) is not { } agreePub)
        {
            throw new InvalidOperationException($"The {workspace} workspace isn't approved on this phone (Settings → Devices and encryption).");
        }
        var key = PhoneDeviceKey.Get();
        var reply = SealFormat.ReplyRef(workspace);
        var content = (JsonObject)request.DeepClone();
        content["reply"] = reply;
        var envelope = SealFormat.SealInbound(SealFormat.InboundRef(workspace), workspace, agreePub, key.KeyId, DateTimeOffset.UtcNow,
            Encoding.UTF8.GetBytes(content.ToJsonString()), key.Sign);
        await delta.SendToWorkspaceAsync(workspace, JsonSerializer.SerializeToNode(envelope)!, null, ct);
        return (reply, ws.SignPub, key);
    }

    // ---- the match key (docs/orchestrator.md, "Structure crosses") -----------------------------------------------------

    /// <summary>
    /// Makes sure every workspace has the one match key, so their tokens for the same address, number or message match. The
    /// first approved device makes it; it's kept on Delta sealed for every approved device (Delta never opens it), sealed again
    /// when the devices change, and sent to each workspace whose key id differs (once an hour at most while it hasn't taken
    /// it). Quiet: nothing here needs the person. The same as the website's seal.shareMatchKey.
    /// </summary>
    public static async Task ShareMatchKeyAsync(CancellationToken ct = default)
    {
        if (Preferences.Get(OwnerPin, "").Length == 0)
        {
            return;  // never approved here
        }
        var status = await StatusAsync();
        if (!status.Approved || status.Valid.Count == 0)
        {
            return;
        }
        var delta = Client;
        var me = PhoneDeviceKey.Get();
        var share = await delta.GetMatchKeyAsync(ct);
        var envelope = share?["envelope"].Deserialize<SealedEnvelope>(Json);
        byte[]? key = null;
        if (envelope is not null && status.Valid.FirstOrDefault(k => k.KeyId == (string?)share!["by"]) is { } sealer)
        {
            if (envelope.Wraps.All(w => w.Key != me.KeyId))
            {
                return;  // another device seals it for this one
            }
            if (SealFormat.Open(envelope, sealer.SignPub, me) is { Length: 32 } opened && SealFormat.MatchKeyId(opened) == (string?)share!["id"])
            {
                key = opened;
            }
        }
        // None yet, or its sealer is no longer approved (or it didn't check out): a new key, and every token changes.
        key ??= System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var id = SealFormat.MatchKeyId(key);
        var sealedFor = envelope?.Wraps.Select(w => w.Key).ToHashSet() ?? [];
        if (envelope is null || (string?)share!["id"] != id || !sealedFor.SetEquals(status.Valid.Select(k => k.KeyId)))
        {
            var now = DateTimeOffset.UtcNow;
            var sealedKey = SealFormat.Seal(SealFormat.MatchKeyRef, "devices", now, now.AddYears(10), key,
                status.Valid.Select(k => (k.KeyId, k.AgreePub)), me.Sign);
            await delta.PutMatchKeyAsync(new JsonObject { ["by"] = me.KeyId, ["id"] = id, ["envelope"] = JsonSerializer.SerializeToNode(sealedKey) }, ct);
        }
        var text = SealFormat.B64u(key);
        var dir = await delta.GetKeysAsync(ct);
        foreach (var ws in (dir["workspaces"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var name = (string?)ws["name"];
            if (name is null || (string?)ws["matchKeyId"] == id)
            {
                continue;
            }
            var sent = Preferences.Get($"matchKeySent:{name}", "");
            if (sent == $"{id}|{DateTime.UtcNow:yyyyMMddHH}")
            {
                continue;  // sent this hour
            }
            try
            {
                await SendSetupAsync(name, new JsonObject { ["op"] = "match-key", ["key"] = text }, ct);
                Preferences.Set($"matchKeySent:{name}", $"{id}|{DateTime.UtcNow:yyyyMMddHH}");
            }
            catch (InvalidOperationException)
            {
                // not approved here, or it can't take requests yet
            }
        }
    }

    public static async Task RevokeAsync(DirectoryKey k)
    {
        Forget();
        var key = PhoneDeviceKey.Get();
        var at = SealFormat.Now();
        var sig = SealFormat.B64u(key.Sign(SealFormat.RevokeStatement(k.KeyId, at, key.KeyId)));
        await Client.RevokeKeyAsync(k.KeyId, ToJson(new KeySignature(key.KeyId, at, sig)));
    }

    /// <summary>Approves this phone with the recovery key, which is used once and forgotten.</summary>
    public static async Task UseRecoveryAsync(string recovery)
    {
        Forget();
        var status = await StatusAsync();
        if (status.OwnerPub is not { } ownerPub || status.Me is not { } me)
        {
            throw new InvalidOperationException("Encryption isn't set up yet.");
        }
        using var owner = SealFormat.FromRecovery(recovery, ownerPub) ?? throw new InvalidOperationException("That recovery key isn't right. Check it for typos.");
        var at = SealFormat.Now();
        var sig = SealFormat.SignWith(owner, SealFormat.EnrollStatement(me.Key.KeyId, me.Key.AgreePub, me.Key.SignPub, me.Key.Name, at, SealFormat.Owner));
        await Client.ApproveKeyAsync(me.Key.KeyId, ToJson(new KeySignature(SealFormat.Owner, at, sig)));
        Preferences.Set(OwnerPin, ownerPub);
    }

    /// <summary>After a change to the keys: everything is opened afresh.</summary>
    public static void Forget()
    {
        _recent = null;
        Items.Clear();
    }

    // ---- opening ----------------------------------------------------------------------------------------------------

    /// <summary>A sealed item, decrypted, or why it can't be shown on this phone.</summary>
    public static Task<SealedItem> OpenAsync(string @ref)
    {
        if (Items.TryGetValue(@ref, out var known))
        {
            return Task.FromResult(known);
        }
        return Opening.GetOrAdd(@ref, r => Task.Run(async () =>
        {
            SealedItem item;
            try
            {
                item = await OpenNowAsync(r);
            }
            catch (Exception ex)
            {
                item = new SealedItem(null, null, [], ex.Message);
            }
            // Kept when it opened, or when it never will (changed on the way): what can change (an approval, the workspace
            // sending it again for this phone) is tried again the next time it's shown.
            if (item.Error is null || item.Error == DidntCheckOut)
            {
                Items[r] = item;
            }
            Opening.TryRemove(r, out _);
            return item;
        }));
    }

    private const string DidntCheckOut = "It didn't check out";

    private static async Task<SealedItem> OpenNowAsync(string @ref)
    {
        if (!PhoneDeviceKey.Supported)
        {
            return new SealedItem(null, null, [], "Workspace content needs Android 12 or later.");
        }
        if (_recent is not { } recent || DateTime.UtcNow - recent.At > TimeSpan.FromSeconds(30))
        {
            _recent = recent = (DateTime.UtcNow, StatusAsync());
        }
        var status = await recent.Task;
        var workspace = @ref.Split(':')[0];
        if (!status.Approved)
        {
            return status.OwnerChanged
                ? new SealedItem(null, null, [], "Delta shows a different encryption ID than before",
                    "Nothing is trusted until you check it (Settings → Devices and encryption): if you didn't set encryption up again yourself, something is wrong.")
                : new SealedItem(null, null, [], "This phone isn't approved yet",
                    $"Only your approved devices can open what {workspace} sends. On one that is (Delta's website or a computer: Settings → Devices and encryption), approve this phone if it shows {status.Me?.Fingerprint ?? "the fingerprint in Settings → Devices and encryption here"}. Then this opens here.");
        }
        var ws = status.Workspaces.FirstOrDefault(w => w.Name == workspace);
        if (ws.Name is null || !SealFormat.WorkspaceApproved(ws.Name, ws.SignPub, ws.Approval, status.Valid, status.OwnerPub!))
        {
            return new SealedItem(null, null, [], $"{workspace} isn't approved yet",
                $"Your devices only open what {workspace} sends once you've approved {workspace} itself: Settings → Workspaces → {workspace} shows its fingerprint to compare with its own window.");
        }
        var node = await Client.GetSealedAsync(@ref);
        if ((string?)node?["locked"] == "gone")
        {
            return new SealedItem(null, null, [], "No longer kept", $"Delta keeps what {workspace} sends only for a while (its setting), and this one has expired.");
        }
        var key = PhoneDeviceKey.Get();
        var envelope = node?["locked"] is null ? node.Deserialize<SealedEnvelope>() : null;
        if (envelope is null || !envelope.Wraps.Any(w => w.Key == key.KeyId))
        {
            // Sealed for the devices approved then: only they can ever open it. Nothing to turn on.
            return new SealedItem(null, null, [], "Locked before this phone was approved",
                $"{workspace} encrypted this for the devices you had approved then, so only they can open it. Nothing needs turning on: everything {workspace} sends from now on opens here.");
        }
        var bytes = SealFormat.Open(envelope, ws.SignPub, key);
        if (bytes is null)
        {
            return new SealedItem(null, null, [], DidntCheckOut, $"It was changed on the way, or it isn't from {workspace}: it isn't shown.");
        }
        using var doc = JsonDocument.Parse(bytes);
        Tripwire.RememberJson(doc.RootElement);
        var root = doc.RootElement;
        string? Text(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var fields = root.TryGetProperty("fields", out var f) && f.ValueKind == JsonValueKind.Array
            ? f.EnumerateArray().Select(x => (x.TryGetProperty("label", out var l) ? l.GetString() ?? "" : "", x.TryGetProperty("value", out var v) ? v.GetString() ?? "" : "")).ToList()
            : [];
        return new SealedItem(Text("title"), Text("body"), fields, null);
    }

    // ---- refs in text --------------------------------------------------------------------------------------------------

    /// <summary>For the screen: each ref as its decrypted title once opened, else a placeholder.</summary>
    public static string Show(string text) => SealedRefs.Replace(text,
        (r, ws) => Items.TryGetValue(r, out var item) && item.Error is null && item.Title is { Length: > 0 } title ? title : SealedRefs.Placeholder(ws));

    /// <summary>
    /// For speech and the watch: "a work item", unless the workspace's settings say its content may be spoken (and this phone
    /// has opened it), then its title.
    /// </summary>
    public static string ForSpeech(string text) => SealedRefs.Replace(text, (r, ws) =>
        Speaks(ws) && Items.TryGetValue(r, out var item) && item.Error is null && item.Title is { Length: > 0 } title ? title : SealedRefs.Placeholder(ws));

    private static bool Speaks(string workspace) =>
        _recent is { Task.IsCompletedSuccessfully: true } recent && recent.Task.Result.Workspaces.Any(w => w.Name == workspace && w.Speak);

    /// <summary>
    /// A notification with sealed refs (a Sealed workspace's, its card's ref as the title), opened: on the screen its title
    /// and its fields; bridged to the watch (<paramref name="forWatch"/>), only what may be spoken there.
    /// </summary>
    public static async Task<DeltaEvent> ExpandAsync(DeltaEvent item, bool forWatch)
    {
        var refs = SealedRefs.In(item.Title + "\n" + item.Message).ToList();
        if (refs.Count == 0)
        {
            return item;
        }
        await Task.WhenAll(refs.Select(OpenAsync));
        Func<string, string> show = forWatch ? ForSpeech : Show;
        var message = show(item.Message);
        // A card as the title: its fields under it (what it's about, who), where its title shows.
        if (SealedRefs.In(item.Title).ToList() is [var only] && Items.TryGetValue(only, out var card) && card.Error is null
            && show(item.Title) == card.Title && card.Fields.Count > 0)
        {
            message = string.Join("\n", card.Fields.Select(f => $"{f.Label}: {f.Value}")) + (message.Length > 0 ? "\n" + message : "");
        }
        return item with { Title = show(item.Title), Message = message, Lead = show(item.Lead) };
    }

    /// <summary>
    /// A Sealed workspace's rows in Delta's answer (a loop, an event, a booking: any object with a <c>card</c>, a sealed ref)
    /// say only "Something in Work" until opened: each takes its card's title (in place of <c>cardFor</c>, its part of the
    /// title, where there's one), who and where. For a glance (the widget, the watch: <paramref name="glance"/>), only those
    /// whose workspace's content may be spoken. Changes <paramref name="root"/>; true when anything opened.
    /// </summary>
    public static async Task<bool> OpenCardsAsync(JsonNode? root, bool glance = false)
    {
        var rows = new List<JsonObject>();
        void Walk(JsonNode? x)
        {
            if (x is JsonArray a)
            {
                foreach (var e in a)
                {
                    Walk(e);
                }
            }
            else if (x is JsonObject o)
            {
                if (o["card"] is JsonValue v && v.TryGetValue<string>(out _) && o["cardOpened"] is null)
                {
                    rows.Add(o);
                }
                foreach (var (_, child) in o.ToList())
                {
                    Walk(child);
                }
            }
        }
        Walk(root);
        var changed = false;
        foreach (var row in rows)
        {
            var @ref = (string)row["card"]!;
            var card = await OpenAsync(@ref);
            if (card.Error is not null || card.Title is not { Length: > 0 } title || glance && !Speaks(@ref.Split(':')[0]))
            {
                continue;
            }
            string? Field(string label) => card.Fields.FirstOrDefault(f => f.Label == label).Value is { Length: > 0 } value ? value : null;
            if (row.ContainsKey("what"))
            {
                row["what"] = title;
            }
            else
            {
                var current = (string?)row["title"] ?? "";
                row["title"] = (string?)row["cardFor"] is { Length: > 0 } part && current.Contains(part) ? current.Replace(part, title) : title;
            }
            if (Field("Who") is { } who)
            {
                row["person"] = who;
            }
            if (Field("From") is { } from && row.ContainsKey("context"))
            {
                row["context"] = from;
            }
            if (Field("Where") is { } where && string.IsNullOrEmpty((string?)row["location"]))
            {
                row["location"] = where;
            }
            row["cardOpened"] = true;
            changed = true;
        }
        return changed;
    }

    public static IReadOnlyList<string> Unopened(string text) => SealedRefs.In(text).Where(r => !Items.ContainsKey(r)).ToList();

    /// <summary>Opens every ref in the text, then calls back (on the main thread) to draw it again.</summary>
    public static void OpenAll(string text, Action then)
    {
        var refs = Unopened(text);
        if (refs.Count == 0)
        {
            return;
        }
        _ = Task.WhenAll(refs.Select(OpenAsync)).ContinueWith(_ => MainThread.BeginInvokeOnMainThread(then), TaskScheduler.Default);
    }
}

/// <summary>
/// Refuses to send a model request that contains workspace content this phone decrypted (ClaudeDirect's HTTP client). The
/// content was never meant for the personal Claude account; see <see cref="Sealed.Tripwire"/>.
/// </summary>
public sealed class SealedTripwireHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Content is not null && Sealed.Tripwire.Count > 0)
        {
            var body = await request.Content.ReadAsStringAsync(cancellationToken);
            if (Sealed.Tripwire.Trips(body))
            {
                throw new SealedContentException();
            }
        }
        return await base.SendAsync(request, cancellationToken);
    }
}

public sealed class SealedContentException() : InvalidOperationException(
    "Not sent: it included workspace content, which never goes to Claude from this phone. Ask again without it.");

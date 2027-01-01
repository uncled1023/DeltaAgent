using System.Net;
using System.Text.Json.Nodes;
using Delta.Phone.Assistant.Offline;

namespace Delta.Phone.Assistant;

/// <summary>Answers questions on the phone when Delta can't be reached (see LocalAssistant).</summary>
public interface ILocalAssistant
{
    Task<AssistantReply> AskAsync(string text, string source, Action<string, string>? onEvent, IReadOnlyList<AskAttachment>? attachments,
        CancellationToken ct);
}

/// <summary>
/// Working without Delta: reads fall back to the last saved answer, changes go through a journal
/// that syncs (and merges) as soon as Delta answers, and questions go to <see cref="LocalAssistant"/>.
/// </summary>
public sealed partial class DeltaClient : Local.IDeltaChanges
{
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private bool? _reachable;
    private DateTime _unreachableAt;

    public OfflineStore Offline { get; }

    /// <summary>Testing: act as if Delta can't be reached (Settings → Offline).</summary>
    public static bool ForceOffline
    {
        get => Preferences.Get("forceOffline", false);
        set => Preferences.Set("forceOffline", value);
    }

    /// <summary>Testing: also act as if there's no internet, so only the on-device models answer.</summary>
    public static bool ForceNoInternet
    {
        get => Preferences.Get("forceNoInternet", false);
        set => Preferences.Set("forceNoInternet", value);
    }

    /// <summary>Set at startup (it needs this client, so it can't be a constructor dependency).</summary>
    public ILocalAssistant? LocalAssistant { get; set; }

    /// <summary>Whether the last request reached Delta (null: nothing tried yet).</summary>
    public bool? Reachable => _reachable;

    /// <summary>Raised (on any thread) when Delta becomes reachable or unreachable.</summary>
    public event Action<bool>? ReachabilityChanged;

    /// <summary>When the response the last read returned was saved, if it came from the phone's copy (Delta unreachable).</summary>
    public DateTimeOffset? LastSavedAt { get; private set; }

    private void MarkReachable(bool reachable)
    {
        if (!reachable)
        {
            _unreachableAt = DateTime.UtcNow;
        }
        if (_reachable == reachable)
        {
            return;
        }
        _reachable = reachable;
        ReachabilityChanged?.Invoke(reachable);
        if (reachable && Offline.PendingCount > 0)
        {
            _ = SyncAsync();
        }
    }

    /// <summary>
    /// Delta can't be reached: no connection, a timeout, or the reverse proxy saying the service
    /// is down (502/503/504). Not: Delta answering with an error, or the caller cancelling.
    /// </summary>
    public static bool IsUnreachable(Exception ex, CancellationToken ct) => ex switch
    {
        _ when ct.IsCancellationRequested => false,
        HttpRequestException { StatusCode: null } => true,
        HttpRequestException { StatusCode: HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout } => true,
        TaskCanceledException or TimeoutException or System.Net.Sockets.SocketException or IOException => true,
        _ => false,
    };

    /// <summary>
    /// Delta just failed to answer, and the network hasn't changed since: don't wait on it again
    /// for a while (each try can take seconds to time out). A network change clears this.
    /// </summary>
    public bool RecentlyUnreachable => _reachable == false && DateTime.UtcNow - _unreachableAt < TimeSpan.FromSeconds(45);

    /// <summary>A quick check whether Delta answers (its health endpoint), updating <see cref="Reachable"/>.</summary>
    public async Task<bool> CheckReachableAsync(CancellationToken ct = default)
    {
        using var quick = CancellationTokenSource.CreateLinkedTokenSource(ct);
        quick.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await SendLiveAsync(HttpMethod.Get, "/api/health", null, quick.Token);
            return true;
        }
        catch (Exception ex) when (IsUnreachable(ex, ct) || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            MarkReachable(false);
            return false;
        }
    }

    /// <summary>The network changed (connectivity event): try Delta again right away.</summary>
    public void NetworkChanged()
    {
        _unreachableAt = DateTime.MinValue;
        _turns.Wake();  // answers being followed pick up at once
        if (Offline.PendingCount > 0)
        {
            _ = SyncAsync();
        }
    }

    /// <summary>
    /// Where a response is saved: the path, except that the phone's location in a query (Today,
    /// store geofences, leave-by times) is left out, so moving around doesn't keep adding copies.
    /// </summary>
    private static string SavedKey(string path) =>
        path.StartsWith("/api/today", StringComparison.Ordinal) || path.StartsWith("/api/places/fences", StringComparison.Ordinal)
            || path.StartsWith("/api/leave", StringComparison.Ordinal)
            ? path.Split('?')[0]
            : path;

    private JsonNode WithPending(string path, JsonNode body) =>
        Overlay.Apply(path, body, Offline.Pending(), Offline.LocalIdOf);

    // ---- changes ----------------------------------------------------------------------------

    /// <summary>
    /// Every change goes through the journal, online or not, so there's one path: it's written
    /// down first, then sent. If Delta can't be reached it stays queued (and shown on the screens)
    /// until it can.
    /// </summary>
    private async Task ChangeAsync(string kind, JsonObject data, CancellationToken ct)
    {
        Offline.Enqueue(kind, data);
        if (!RecentlyUnreachable)
        {
            await SyncAsync(ct);
        }
    }

    /// <summary>A journal entry with no screen of its own (list items, reminders, exchanges, usage); sent in the background.</summary>
    public Task RecordAsync(string kind, JsonObject data, CancellationToken ct = default)
    {
        Offline.Enqueue(kind, data);
        if (!RecentlyUnreachable)
        {
            _ = SyncAsync(CancellationToken.None);
        }
        return Task.CompletedTask;
    }

    /// <summary>The last messages of the conversation as the phone has it (for follow-ups when answering offline).</summary>
    public IReadOnlyList<(string Role, string Text)> RecentExchanges(int count)
    {
        const string path = "/api/thread?limit=100";
        var body = Offline.LoadResponse(path)?.Body ?? new JsonObject { ["messages"] = new JsonArray() };
        return (WithPending(path, body)["messages"] as JsonArray ?? [])
            .Select(m => ((string?)m?["role"] ?? "", (string?)m?["text"] ?? ""))
            .Where(m => m.Item1 is "user" or "assistant" && m.Item2.Length > 0)
            .TakeLast(count).ToList();
    }

    /// <param name="extra">More fields for the change (a status's reason).</param>
    private Task LoopChangeAsync(string kind, LoopRef id, string key, string shownKey, string? value, CancellationToken ct, JsonObject? extra = null)
    {
        var shown = ShownLoop(id);
        var data = new JsonObject
        {
            // By its global id when it has one: Delta sends it on to the workspace that owns it.
            ["id"] = id.Gid is { } gid ? gid : Offline.IdForSync(id.Id), [key] = value,
            ["base"] = shown is null ? null : new JsonObject { [key] = shown[shownKey]?.DeepClone() },
        };
        foreach (var (name, node) in extra ?? [])
        {
            data[name] = node?.DeepClone();
        }
        return ChangeAsync(kind, data, ct);
    }

    /// <summary>The fact as the Notebook shows it now (saved copy plus pending changes): the merge's "base".</summary>
    private JsonObject? ShownFact(long id) => Shown("/api/notebook", "profile", id);

    private JsonObject? ShownMemory(long id) => Shown("/api/notebook", "topics", id);

    private JsonObject? ShownLoop(LoopRef id) => id.Gid is null ? Shown("/api/loops", null, id.Id)
        : Offline.LoadResponse("/api/loops") is { } saved ? (WithPending("/api/loops", saved.Body) as JsonArray)?.OfType<JsonObject>().FirstOrDefault(id.Is) : null;

    private JsonObject? Shown(string path, string? list, long id)
    {
        if (Offline.LoadResponse(path) is not { } saved)
        {
            return null;
        }
        var view = WithPending(path, saved.Body);
        var items = list is null ? view as JsonArray : view[list] as JsonArray;
        return items?.OfType<JsonObject>().FirstOrDefault(i => Overlay.Id(i["id"]) == id);
    }

    // ---- sync -------------------------------------------------------------------------------

    /// <summary>
    /// Sends the journal to Delta, which applies and merges it. Synced changes are written into
    /// the saved responses (so they stay visible if the connection drops before the next refresh),
    /// and the offline snapshot is refreshed. Returns false if Delta couldn't be reached.
    /// </summary>
    public async Task<bool> SyncAsync(CancellationToken ct = default)
    {
        var pending = Offline.Pending();
        if (pending.Count == 0)
        {
            return true;
        }
        await _syncGate.WaitAsync(ct);
        try
        {
            pending = Offline.Pending();
            if (pending.Count == 0)
            {
                return true;
            }
            var ops = new JsonArray(pending.Select(o => (JsonNode)o.ToJson()).ToArray());
            JsonNode? response;
            try
            {
                response = await SendLiveAsync(HttpMethod.Post, "/api/sync",
                    new JsonObject { ["device"] = "phone", ["sentAt"] = DateTimeOffset.UtcNow.ToString("o"), ["ops"] = ops }, ct);
            }
            catch (Exception ex) when (IsUnreachable(ex, ct))
            {
                return false;
            }
            var refs = new Dictionary<string, long>();
            foreach (var (key, value) in response?["refs"] as JsonObject ?? [])
            {
                if ((long?)value is { } id)
                {
                    refs[key] = id;
                }
            }
            Offline.MapRefs(refs);
            var done = (response?["results"] as JsonArray ?? [])
                .Where(r => (string?)r?["status"] is { } status && status != "failed")
                .Select(r => (string?)r?["id"]).OfType<string>().ToHashSet();
            var synced = pending.Where(o => done.Contains(o.Id)).ToList();
            BakeIn(synced);
            Offline.Remove(done);
            OfflineLog.Write($"Synced {done.Count} change(s) to Delta" + (done.Count < pending.Count ? $"; {pending.Count - done.Count} kept for later." : "."));
            _ = RefreshOfflineDataAsync();
            return true;
        }
        finally
        {
            _syncGate.Release();
        }
    }

    /// <summary>Synced changes become part of the saved copies (until the next refresh replaces them).</summary>
    private void BakeIn(IReadOnlyList<PendingOp> synced)
    {
        if (synced.Count == 0)
        {
            return;
        }
        foreach (var path in new[] { "/api/notebook", "/api/loops", ShoppingPath })
        {
            if (Offline.LoadResponse(path) is { } saved)
            {
                Offline.SaveResponse(path, Overlay.Apply(path, saved.Body, synced, Offline.LocalIdOf));
            }
        }
        if (Offline.LoadSnapshot() is { } snapshot)
        {
            Offline.SaveSnapshot(Overlay.Snapshot(snapshot, synced, Offline.LocalIdOf));
        }
    }

    /// <summary>Exchanges answered offline go into the conversation before the next question does.</summary>
    private async Task FlushBeforeAskAsync(CancellationToken ct)
    {
        if (Offline.PendingCount > 0 && _reachable != false)
        {
            using var quick = CancellationTokenSource.CreateLinkedTokenSource(ct);
            quick.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                await SyncAsync(quick.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
        }
    }

    // ---- what the phone needs offline -------------------------------------------------------

    private static readonly SemaphoreSlim RefreshGate = new(1, 1);

    /// <summary>
    /// Refreshes the offline snapshot and the Claude settings for answering without Delta.
    /// Called after a sync, at startup and every so often from the background service.
    /// </summary>
    public async Task RefreshOfflineDataAsync(CancellationToken ct = default)
    {
        if (!await RefreshGate.WaitAsync(0, ct))
        {
            return;
        }
        try
        {
            if (await SendLiveAsync(HttpMethod.Get, "/api/offline/snapshot", null, ct) is JsonObject snapshot)
            {
                Offline.SaveSnapshot(snapshot);
                OfflineLog.Write($"Offline copy saved: {(snapshot["facts"] as JsonArray)?.Count ?? 0} facts, "
                    + $"{(snapshot["memories"] as JsonArray)?.Count ?? 0} memories, {(snapshot["loops"] as JsonArray)?.Count ?? 0} to-dos, "
                    + $"{(snapshot["schedule"]?["days"] as JsonArray)?.Count ?? 0} days of schedule.");
            }
            if (await SendLiveAsync(HttpMethod.Get, "/api/offline/claude", null, ct) is JsonObject claude)
            {
                await Local.ClaudeDirectSettings.SaveAsync(claude);
            }
        }
        catch (Exception ex) when (IsUnreachable(ex, ct) || ex is HttpRequestException)
        {
            OfflineLog.Write($"Offline data not refreshed: {ex.Message}");
        }
        finally
        {
            RefreshGate.Release();
        }
    }

    /// <summary>The snapshot with changes not yet synced, for answering offline.</summary>
    public JsonObject? OfflineSnapshot() =>
        Offline.LoadSnapshot() is { } s ? Overlay.Snapshot(s, Offline.Pending(), Offline.LocalIdOf) : null;
}

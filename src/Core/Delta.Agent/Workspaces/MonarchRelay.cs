using System.Collections.Concurrent;

namespace Delta.Agent;

/// <summary>
/// A workspace's sign-in that comes back to Delta: Monarch's, and Google's with a Web client (the same way).
/// Monarch's sign-in for a workspace (docs/orchestrator.md, "Connectors"): the workspace registers with Monarch and holds the
/// PKCE verifier, and Monarch sends the browser back to Delta's own callback (the return address Monarch has approved). A device
/// says which sign-in it started (<see cref="Expect"/>); the code Monarch sends back for it waits here until that device
/// collects it (<see cref="Collect"/>) and seals it for the workspace. Delta can't use the code: only the verifier can.
/// </summary>
public sealed class MonarchRelay
{
    private static readonly TimeSpan Lasts = TimeSpan.FromMinutes(15);
    private const int Most = 20;

    private sealed record Waiting(string Workspace, DateTimeOffset Until)
    {
        public string? Code { get; set; }

        /// <summary>What the service said instead of a code (access_denied: cancelled, or not allowed).</summary>
        public string? Refused { get; set; }
    }

    private readonly ConcurrentDictionary<string, Waiting> _waiting = new(StringComparer.Ordinal);

    /// <summary>A device started a sign-in for <paramref name="workspace"/>: the state Monarch will send back with its code.</summary>
    public bool Expect(string workspace, string state)
    {
        Clear();
        if (state.Length is < 16 or > 128 || _waiting.Count >= Most)
        {
            return false;
        }
        _waiting[state] = new Waiting(workspace, DateTimeOffset.UtcNow + Lasts);
        return true;
    }

    /// <summary>Monarch's callback: true when the state is one a device is waiting for (the code is kept for it).</summary>
    public bool Arrived(string state, string code)
    {
        Clear();
        if (!_waiting.TryGetValue(state, out var waiting) || waiting.Code is not null)
        {
            return false;
        }
        waiting.Code = code;
        return true;
    }

    /// <summary>The service sent the browser back without a code: the device is told why.</summary>
    public bool Declined(string state, string error)
    {
        Clear();
        if (!_waiting.TryGetValue(state, out var waiting) || waiting.Code is not null)
        {
            return false;
        }
        waiting.Refused = error.Length > 80 ? error[..80] : error;
        return true;
    }

    /// <summary>Why it was turned down, once (null: it wasn't).</summary>
    public string? RefusedFor(string workspace, string state)
    {
        if (!_waiting.TryGetValue(state, out var waiting) || waiting.Workspace != workspace || waiting.Refused is not { } why)
        {
            return null;
        }
        _waiting.TryRemove(state, out _);
        return why;
    }

    /// <summary>The code for that sign-in, once (null while Monarch hasn't sent the browser back).</summary>
    public string? Collect(string workspace, string state)
    {
        Clear();
        if (!_waiting.TryGetValue(state, out var waiting) || waiting.Workspace != workspace || waiting.Code is not { } code)
        {
            return null;
        }
        _waiting.TryRemove(state, out _);
        return code;
    }

    /// <summary>Whether a sign-in is still waiting (false once it expired or was collected).</summary>
    public bool Waits(string workspace, string state) => _waiting.TryGetValue(state, out var w) && w.Workspace == workspace && w.Until > DateTimeOffset.UtcNow;

    private void Clear()
    {
        foreach (var old in _waiting.Where(w => w.Value.Until < DateTimeOffset.UtcNow).Select(w => w.Key))
        {
            _waiting.TryRemove(old, out _);
        }
    }
}

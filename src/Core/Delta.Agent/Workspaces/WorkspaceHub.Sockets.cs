using System.Collections.Concurrent;

namespace Delta.Workspaces;

/// <summary>
/// The WebSockets workspaces keep open (<see cref="SpokeSocket"/>): when Delta knows a workspace's link closed, it doesn't
/// wait out the poll window to call it offline, and a question it was working on doesn't wait out the whole answer time.
/// A link that drops and comes back from the same run of the workspace (its boot) keeps working on what it was asked; one
/// that doesn't come back within <see cref="ReconnectGrace"/>, or comes back from a new run (it restarted, and lost what it
/// was asked), fails those questions at once, saying the workspace went away.
/// </summary>
public sealed partial class WorkspaceHub
{
    private readonly Lock _socketGate = new();
    private readonly Dictionary<string, (int Open, string? Boot, long Generation)> _sockets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string?> _handedBoot = new(StringComparer.Ordinal);

    /// <summary>How long a workspace whose link closed has to open it again before what it was asked is given up.</summary>
    public TimeSpan ReconnectGrace { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>A workspace opened its WebSocket; <paramref name="boot"/>: its run (an older workspace doesn't say).</summary>
    public void Connected(string name, string? boot)
    {
        lock (_socketGate)
        {
            var (open, before, generation) = _sockets.TryGetValue(name, out var s) ? s : (0, null, 0L);
            if (boot is not null && before is not null && boot != before)
            {
                // It restarted: what the last run was working on is lost.
                Fail(name, id => _handedBoot.TryGetValue(id, out var b) && b == before, $"The {name} workspace restarted before it answered.");
            }
            _sockets[name] = (open + 1, boot ?? before, generation + 1);
        }
        Seen(name);
    }

    /// <summary>
    /// A workspace's WebSocket closed: offline now (unless another is open). If it isn't back within
    /// <see cref="ReconnectGrace"/>, what it was asked fails.
    /// </summary>
    public void Disconnected(string name)
    {
        long generation;
        lock (_socketGate)
        {
            if (!_sockets.TryGetValue(name, out var s))
            {
                return;
            }
            generation = s.Generation + 1;
            _sockets[name] = (Math.Max(0, s.Open - 1), s.Boot, generation);
            if (s.Open > 1)
            {
                return;
            }
            _polled.TryRemove(name, out _);
        }
        _ = Task.Delay(ReconnectGrace).ContinueWith(_ =>
        {
            lock (_socketGate)
            {
                if (_sockets.TryGetValue(name, out var now) && now.Open == 0 && now.Generation == generation)
                {
                    Fail(name, _ => true, $"The {name} workspace went away before it answered.");
                }
            }
        }, TaskScheduler.Default);
    }

    /// <summary>A question went out to the workspace (its poll took it), from its run as Delta knows it now.</summary>
    private void Handed(string name, string askId)
    {
        lock (_socketGate)
        {
            _handedBoot[askId] = _sockets.TryGetValue(name, out var s) ? s.Boot : null;
        }
    }

    /// <summary>Answers the workspace's waiting questions that <paramref name="which"/> picks with why there's no answer.</summary>
    private void Fail(string name, Func<string, bool> which, string why)
    {
        foreach (var (id, waiting) in _waiting.Where(w => w.Value.Workspace == name && which(w.Key)).ToList())
        {
            if (_waiting.TryRemove(id, out _))
            {
                _handedBoot.TryRemove(id, out _);
                waiting.Answer.TrySetResult(new WorkspaceAnswer("", null, why));
            }
        }
    }
}

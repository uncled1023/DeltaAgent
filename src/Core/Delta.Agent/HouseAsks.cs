namespace Delta.Agent;

/// <summary>
/// Changes that one person at home asks for to something another shares: they wait in the house for its owner's Delta, which
/// makes each once, or not at all. The house never reaches the original itself.
/// </summary>
/// <param name="poke">What waits changed: the owner's Delta should hear of it.</param>
public sealed class HouseAsks<T>(Action? poke) where T : class
{
    private sealed class Waiting(string owner, T ask)
    {
        public string Owner => owner;

        public T Ask => ask;

        public TaskCompletionSource Taken { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<string?> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Only while someone waits for the answer: a change nobody waits for any more is never made.</summary>
    private readonly Dictionary<string, Waiting> _waiting = [];

    /// <summary>Asks the owner's Delta, and waits until it's made. Why it wasn't, for whoever asked; null when it was.</summary>
    /// <param name="name">What the owner is called.</param>
    /// <param name="look">Where to look when it isn't known whether it was made ("the calendar").</param>
    /// <param name="reach">How long it waits for their Delta to start on it, and then (<paramref name="finish"/>) to be done.</param>
    public async Task<string?> AskAsync(string owner, string name, string look, string id, T ask, TimeSpan reach, TimeSpan finish, CancellationToken ct)
    {
        var waiting = new Waiting(owner, ask);
        lock (_waiting)
        {
            _waiting[id] = waiting;
        }
        poke?.Invoke();
        try
        {
            if (await Task.WhenAny(waiting.Taken.Task, Task.Delay(reach, ct)) != waiting.Taken.Task)
            {
                lock (_waiting)
                {
                    if (!waiting.Taken.Task.IsCompleted)
                    {
                        _waiting.Remove(id);  // from now on their Delta doesn't start on it either
                        return $"{name}'s Delta can't be reached now, so nothing was changed. Try again later.";
                    }
                }
            }
            return await Task.WhenAny(waiting.Done.Task, Task.Delay(finish, ct)) == waiting.Done.Task ? await waiting.Done.Task
                : $"{name}'s Delta started on it but didn't say whether it's done. Look at {look} before asking again.";
        }
        finally
        {
            lock (_waiting)
            {
                _waiting.Remove(id);
            }
            poke?.Invoke();
        }
    }

    /// <summary>The changes waiting for someone's Delta, by id.</summary>
    public List<string> Asked(string owner)
    {
        lock (_waiting)
        {
            return [.. _waiting.Where(w => w.Value.Owner == owner && !w.Value.Taken.Task.IsCompleted).Select(w => w.Key).Order(StringComparer.Ordinal)];
        }
    }

    /// <summary>Their Delta starts on one: from now on it's made once, or not at all. Null: nobody waits for it any more.</summary>
    public T? Start(string owner, string id)
    {
        lock (_waiting)
        {
            return _waiting.GetValueOrDefault(id) is { } w && w.Owner == owner && w.Taken.TrySetResult() ? w.Ask : null;
        }
    }

    public bool Answer(string owner, string id, string? error)
    {
        lock (_waiting)
        {
            return _waiting.GetValueOrDefault(id) is { } w && w.Owner == owner && w.Taken.Task.IsCompleted && w.Done.TrySetResult(error);
        }
    }
}

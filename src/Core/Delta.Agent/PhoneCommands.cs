using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Delta.Agent;

/// <summary>What the phone app answered: done, with what it did ("alarm at 6:30 AM"), or why not.</summary>
public sealed record PhoneResult(bool Ok, string Text);

/// <summary>
/// Things that happen on the phone (alarms, timers, reminders, do not disturb, ringer, flashlight) are done by the Delta
/// app itself. Delta sends a command through the same channel as its notifications (the outbox the app long-polls,
/// kind "command"); the app runs it and answers at <c>POST /api/commands/{id}</c>. If no app is listening, or none answers
/// in <see cref="AnswerWait"/>, the caller falls back to Home Assistant's phone scripts.
/// </summary>
public sealed class PhoneCommands(Outbox outbox, ILogger<PhoneCommands> log)
{
    public const NotificationKind Kind = NotificationKind.Command;

    /// <summary>How long to wait for the app's answer. The app hears a command within a second when it's connected.</summary>
    public static readonly TimeSpan AnswerWait = TimeSpan.FromSeconds(8);

    /// <summary>Commands older than this are ignored by the app (it was offline): an alarm set an hour late is worse than none.</summary>
    public static readonly TimeSpan Stale = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<long, TaskCompletionSource<PhoneResult>> _waiting = new();
    private readonly ConcurrentDictionary<long, PhoneResult> _early = new();
    private long _lastSent;
    private DateTimeOffset _lastPoll = DateTimeOffset.MinValue;

    /// <summary>
    /// Takes a notification off the phone, whenever the app next hears of it. Nothing waits for an answer, and an app from
    /// before this ignores it.
    /// </summary>
    public static void Clear(Outbox outbox, string tag) =>
        outbox.Add(Kind, "clear", new JsonObject { ["tag"] = tag }.ToJsonString(), $"cmd-{Guid.NewGuid():N}");

    /// <summary>The app asked for events just now (it long-polls every 50 seconds while connected).</summary>
    public void Polled() => _lastPoll = DateTimeOffset.Now;

    /// <summary>An app has been listening in the last 70 seconds, so a command reaches it now.</summary>
    public bool Connected => DateTimeOffset.Now - _lastPoll < TimeSpan.FromSeconds(70);

    /// <summary>
    /// Sends <paramref name="action"/> (alarm, timer, reminder, dnd, ringer, flashlight) with its arguments to the app and
    /// waits for its answer. Null when no app is connected or none answered in time: use the fallback.
    /// </summary>
    public async Task<PhoneResult?> RunAsync(string action, JsonObject args, CancellationToken ct)
    {
        if (!Connected)
        {
            return null;
        }
        var answer = new TaskCompletionSource<PhoneResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = outbox.Add(Kind, action, args.ToJsonString(), $"cmd-{Guid.NewGuid():N}");
        _lastSent = id;
        _waiting[id] = answer;
        if (_early.TryRemove(id, out var already))
        {
            answer.TrySetResult(already);  // the app answered before this line registered
        }
        try
        {
            var done = await Task.WhenAny(answer.Task, Task.Delay(AnswerWait, ct));
            if (done == answer.Task)
            {
                return answer.Task.Result;
            }
            log.LogInformation("The phone didn't answer command {Id} ({Action}) in time; falling back.", id, action);
            return null;
        }
        finally
        {
            _waiting.TryRemove(id, out _);
        }
    }

    /// <summary>The app's answer to command <paramref name="id"/>. False if nobody's waiting for it any more.</summary>
    public bool Answer(long id, bool ok, string? text)
    {
        var result = new PhoneResult(ok, Quarantine.Clip(text, 200));
        if (_waiting.TryGetValue(id, out var waiting))
        {
            waiting.TrySetResult(result);
            return true;
        }
        if (id > _lastSent - 10)
        {
            if (_early.Count > 50)
            {
                _early.Clear();
            }
            _early[id] = result;  // possibly faster than the sender: kept for it
        }
        return false;
    }

    public static JsonObject Args(params (string Name, object? Value)[] values)
    {
        var args = new JsonObject();
        foreach (var (name, value) in values)
        {
            args[name] = value is null ? null : JsonSerializer.SerializeToNode(value);
        }
        return args;
    }
}

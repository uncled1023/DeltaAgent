using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Delta.Agent;

/// <summary>A question for Delta, as a client asked it.</summary>
/// <param name="Side">The side thread it's asked in (a notice's own chat), else the conversation's own.</param>
/// <param name="Key">The client's own id for it: the same one again is the same question, not a second one.</param>
/// <param name="Who">Who's asking. It has to be said that it's you: left out, it's a guest's.</param>
/// <param name="Body">The shared body it was asked at (<see cref="SharedBody.Key"/>), if it was one.</param>
/// <param name="Aloud">The answer is read aloud where others may hear it (a shared body you claimed).</param>
public sealed record TurnRequest(string Text, string Source, IReadOnlyList<AskAttachment>? Attachments = null, string? Area = null,
    SideThread? Side = null, string Conversation = ThreadStore.Main, string? Key = null, Who Who = Who.Guest, string? Body = null,
    bool Aloud = false);

/// <summary>Something that happened while answering. Seq counts up from 1 in each turn; Data is JSON.</summary>
/// <param name="Kind">text (a piece of the reply), tool, reset (what was written so far is dropped), and last: done or error.</param>
public sealed record TurnEvent(long Seq, string Kind, string Data)
{
    public bool Last => Kind is "done" or "error";
}

/// <summary>A question without an answer (yet), as kept. Status: running, failed or interrupted.</summary>
public sealed record OpenTurn(long Id, DateTimeOffset Created, string Text, TurnStatus Status, string? Error);

/// <summary>What answers a question: <see cref="Answers"/>, from <see cref="DeltaAgent"/> or <see cref="GuestAgent"/> (tests have their own).</summary>
public interface IAnswers
{
    Task<AskResult> AnswerAsync(TurnRequest request, Func<string, string, Task> onEvent, CancellationToken ct);
}

/// <summary>
/// Questions being answered (docs/presence.md). A turn belongs to Delta, not to the screen that asked: it's saved as it
/// arrives and answered whether or not anyone is still listening, and any client can follow it, from the start or from
/// where its connection dropped. Only <see cref="Stop"/> ends one early. One that Delta's restart cut off is kept as
/// interrupted and not run again by itself: a tool may already have done something.
/// </summary>
public sealed class Turns(ThreadStore thread, IAnswers agent, ILogger<Turns> log, IHostApplicationLifetime? lifetime = null) : IHostedService
{

    /// <summary>An answer that takes longer than this has hung: it's ended, so the conversation isn't held up for good.</summary>
    public TimeSpan Longest { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How long a finished turn's events stay for a client that's catching up; afterwards it gets the answer whole.</summary>
    private static readonly TimeSpan KeptLive = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<long, LiveTurn> _live = new();
    private readonly Lock _starting = new();
    private volatile bool _stopping;

    public Task StartAsync(CancellationToken ct)
    {
        if (thread.InterruptTurns() is var cut and > 0)
        {
            log.LogWarning("{Count} question(s) were being answered when Delta stopped.", cut);
        }
        // Before the web server waits for its connections to finish: the ones following a turn finish with it.
        lifetime?.ApplicationStopping.Register(EndAll);
        return Task.CompletedTask;
    }

    /// <summary>Delta is stopping: what's being answered is ended and kept as interrupted.</summary>
    public async Task StopAsync(CancellationToken ct)
    {
        EndAll();
        await Task.WhenAny(Task.WhenAll(_live.Values.Select(t => t.Run)), Task.Delay(TimeSpan.FromSeconds(5), ct));
    }

    private void EndAll()
    {
        _stopping = true;
        foreach (var turn in _live.Values.Where(t => !t.Ended))
        {
            turn.Cancel.Cancel();
        }
    }

    /// <summary>Saves the question and starts answering it. One already sent under the same key isn't asked again: its turn is returned.</summary>
    public long Start(TurnRequest request)
    {
        LiveTurn turn;
        lock (_starting)
        {
            if (request.Key is { } key && thread.TurnByKey(key) is { } known)
            {
                return known;
            }
            foreach (var old in _live.Where(t => t.Value.EndedAt is { } at && DateTimeOffset.UtcNow - at > KeptLive))
            {
                _live.TryRemove(old.Key, out _);
            }
            turn = new LiveTurn(thread.AddTurn(request.Side?.Key ?? request.Conversation, request.Source, request.Text, request.Key, request.Side is not null, request.Who));
            _live[turn.Id] = turn;
        }
        // On its own, not as part of the request that asked: nothing of that request may end it or be held by it.
        using (ExecutionContext.SuppressFlow())
        {
            turn.Run = Task.Run(() => RunAsync(turn, request));
        }
        return turn.Id;
    }

    /// <summary>Stops answering. False when it wasn't being answered (any more).</summary>
    public bool Stop(long id)
    {
        if (!_live.TryGetValue(id, out var turn) || turn.Ended)
        {
            return false;
        }
        turn.StopAsked = true;
        turn.Cancel.Cancel();
        return true;
    }

    public bool Exists(long id) => _live.ContainsKey(id) || thread.Turn(id) is not null;

    /// <summary>
    /// What has happened since <paramref name="after"/> and what happens next, up to and including the end (done or error).
    /// Leaving early changes nothing: the turn goes on.
    /// </summary>
    public async IAsyncEnumerable<TurnEvent> FollowAsync(long id, long after = 0, [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (!_live.TryGetValue(id, out var turn))
        {
            yield return Kept(id);
            yield break;
        }
        while (true)
        {
            var (events, more) = turn.After(after);
            foreach (var e in events)
            {
                yield return e;
                after = e.Seq;
            }
            if (more is null)
            {
                yield break;
            }
            await more.WaitAsync(ct);
        }
    }

    private async Task RunAsync(LiveTurn turn, TurnRequest request)
    {
        turn.Cancel.CancelAfter(Longest);
        // What it changes on the way, here and in the workspaces, is one group in the change log.
        using var changing = ChangeScope.Begin(request.Who == Who.Owner ? ChangeBy.Asked : ChangeBy.Guest, "chat", request.Body ?? request.Source);
        TurnStatus status;
        string data;
        string? error = null;
        AskResult? result = null;
        try
        {
            result = await agent.AnswerAsync(request, (kind, value) =>
            {
                turn.Add(kind, JsonSerializer.Serialize(new { value }));
                return Task.CompletedTask;
            }, turn.Cancel.Token);
            status = TurnStatus.Done;
        }
        catch (Exception) when (turn.StopAsked)
        {
            (status, error) = (TurnStatus.Stopped, "Stopped.");
        }
        catch (Exception) when (_stopping)
        {
            (status, error) = (TurnStatus.Interrupted, InterruptedWords);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Turn {Turn} failed", turn.Id);
            (status, error) = (TurnStatus.Failed, turn.Cancel.IsCancellationRequested ? "That took too long, so I gave up on it." : "Delta couldn't answer that.");
        }
        data = result is not null ? DoneData(result.Reply, result.MessageId, result.TopicId, result.ToolsUsed,
                new JsonArray([.. (result.Cards ?? []).Select(c => (JsonNode?)c.DeepClone())]), result.ElapsedMs)
            : ErrorData(error!, status);
        try
        {
            thread.EndTurn(turn.Id, status, result is { MessageId: > 0 } ? result.MessageId : null,
                result is { TopicId: > 0 } ? result.TopicId : null, error);
            if (result is { MessageId: > 0 } && request.Side is null)
            {
                thread.Because(changing.Group, result.MessageId);
            }
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Couldn't save how turn {Turn} ended", turn.Id);  // whoever is listening still hears it
        }
        turn.Add(result is not null ? "done" : "error", data);
    }

    private const string InterruptedWords = "Delta was restarted before it finished this. Ask again if you still need it.";

    /// <summary>The end of a turn that isn't live any more: the saved answer, or why there is none.</summary>
    private TurnEvent Kept(long id)
    {
        var kept = thread.Turn(id);
        if (kept is { Status: TurnStatus.Done, MessageId: { } messageId } && thread.Message(messageId, kept.Side) is { } m)
        {
            return new TurnEvent(long.MaxValue, "done", DoneData(m.Text, m.Id, kept.TopicId ?? m.TopicId,
                m.Tools, m.Cards.Length > 0 ? JsonNode.Parse(m.Cards) : new JsonArray(), 0));
        }
        return new TurnEvent(long.MaxValue, "error", kept?.Status is TurnStatus.Running or TurnStatus.Interrupted or null
            ? ErrorData(InterruptedWords, TurnStatus.Interrupted)
            : ErrorData(kept.Error ?? "That conversation isn't kept any more.", kept.Status));
    }

    private static string DoneData(string reply, long messageId, long topicId, IReadOnlyList<string> tools, JsonNode? cards, long elapsedMs) =>
        JsonSerializer.Serialize(new { reply, messageId, topicId, tools, cards, elapsedMs });

    private static string ErrorData(string error, TurnStatus status) => JsonSerializer.Serialize(new { error, status = status.Name() });

    /// <summary>A turn since Delta started: its events, for whoever follows it.</summary>
    private sealed class LiveTurn(long id)
    {
        private readonly Lock _gate = new();
        private readonly List<TurnEvent> _events = [];
        private int _from;  // the last reset: what was written before it was dropped, so nobody needs it
        private TaskCompletionSource _more = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public long Id => id;
        public CancellationTokenSource Cancel { get; } = new();
        public volatile bool StopAsked;
        public Task Run { get; set; } = Task.CompletedTask;
        public DateTimeOffset? EndedAt { get; private set; }
        public bool Ended => EndedAt is not null;

        public void Add(string kind, string data)
        {
            TaskCompletionSource heard;
            lock (_gate)
            {
                var e = new TurnEvent(_events.Count + 1, kind, data);
                _events.Add(e);
                if (kind == "reset")
                {
                    _from = _events.Count - 1;
                }
                if (e.Last)
                {
                    EndedAt = DateTimeOffset.UtcNow;
                }
                (heard, _more) = (_more, new(TaskCreationOptions.RunContinuationsAsynchronously));
            }
            heard.TrySetResult();
        }

        /// <summary>
        /// The events after <paramref name="seq"/>, and what to wait for until there are more (null: that's all). Once ended,
        /// the end is always among them: nobody is left without one.
        /// </summary>
        public (List<TurnEvent> Events, Task? More) After(long seq)
        {
            lock (_gate)
            {
                var start = (int)Math.Clamp(Math.Max(seq, _from), 0, Ended ? _events.Count - 1 : _events.Count);
                return (_events.GetRange(start, _events.Count - start), Ended ? null : _more.Task);
            }
        }
    }
}

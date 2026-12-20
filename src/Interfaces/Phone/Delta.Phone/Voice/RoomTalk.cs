using Delta.Phone.WatchLink;

namespace Delta.Phone.Voice;

public enum RoomState
{
    Idle,
    Listening,
    Thinking,
    Speaking,
}

/// <summary>An answer at a room device. Yours: it was given as the owner's (they claimed the device), not a guest's.</summary>
public sealed record RoomAnswer(string Text, bool Yours = false);

/// <summary>
/// A conversation at a room device (docs/presence.md, "Room mode"): listen, answer aloud, and listen again while the answer
/// ends with a question. Timers are the device's own (<see cref="RoomTimers"/>); everything else is Delta's. The microphone,
/// Delta and the voice are passed in, so this runs without a phone.
/// </summary>
/// <param name="listen">What was said, or null when nothing was (or it was stopped).</param>
/// <param name="cancelListening">Ends <paramref name="listen"/> with nothing.</param>
/// <param name="stopSpeaking">Ends <paramref name="speak"/>.</param>
public sealed class RoomTalk(Func<Task<string?>> listen, Action cancelListening, Func<string, CancellationToken, Task<RoomAnswer>> ask,
    Func<string, Task> speak, Action stopSpeaking, RoomTimers timers, TimeProvider? time = null)
{
    /// <summary>A question back is listened to at most this many times in a row: two devices, or a TV, can't keep it talking.</summary>
    public const int MostFollowUps = 4;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private int _busy;
    private volatile bool _stopped;

    public RoomState State { get; private set; }

    /// <summary>What was asked and the answer, of the conversation on the screen.</summary>
    public string Asked { get; private set; } = "";
    public string Answer { get; private set; } = "";

    /// <summary>The last answer was the owner's.</summary>
    public bool Yours { get; private set; }

    /// <summary>Something above changed.</summary>
    public event Action? Changed;

    /// <summary>The screen was tapped: talk; or, while it listens or speaks, stop. An answer being worked out isn't cut off.</summary>
    public Task TapAsync()
    {
        switch (State)
        {
            case RoomState.Listening:
                _stopped = true;
                cancelListening();
                return Task.CompletedTask;
            case RoomState.Speaking:
                _stopped = true;
                stopSpeaking();
                return Task.CompletedTask;
            case RoomState.Idle:
                return StartAsync();
            default:
                return Task.CompletedTask;
        }
    }

    /// <summary>"Hey Delta", or a tap. Does nothing while a conversation is going on.</summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1)
        {
            return;
        }
        _stopped = false;
        (Asked, Answer) = ("", "");
        try
        {
            for (var turn = 0; turn <= MostFollowUps && !_stopped; turn++)
            {
                Show(RoomState.Listening);
                string? said;
                try
                {
                    said = await listen();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await SayAsync(ex is SpeechProblem ? ex.Message : "I couldn't listen just now.");
                    return;
                }
                if (string.IsNullOrWhiteSpace(said) || _stopped)
                {
                    return;
                }
                (Asked, Answer) = (said.Trim(), "");
                if (timers.Handle(said, _time.GetLocalNow()) is { } about)
                {
                    await SayAsync(about);
                    return;
                }
                Show(RoomState.Thinking);
                RoomAnswer answer;
                try
                {
                    answer = await ask(Asked, ct);
                }
                catch (Exception ex)
                {
                    await SayAsync(ex is SpeechProblem ? ex.Message : "I can't reach Delta right now.");
                    return;
                }
                Yours = answer.Yours;
                var text = answer.Text.Trim() is { Length: > 0 } t ? t : "Done.";
                await SayAsync(text);
                if (!ReplyChunker.EndsWithQuestion(text))
                {
                    return;
                }
            }
        }
        finally
        {
            Show(RoomState.Idle);
            Volatile.Write(ref _busy, 0);
        }
    }

    /// <summary>What was said isn't kept: the screen has gone quiet.</summary>
    public void Forget()
    {
        if (State == RoomState.Idle)
        {
            (Asked, Answer, Yours) = ("", "", false);
        }
    }

    private async Task SayAsync(string text)
    {
        Answer = text;
        Show(RoomState.Speaking);
        await speak(text);
    }

    private void Show(RoomState state)
    {
        State = state;
        Changed?.Invoke();
    }
}

/// <summary>Something went wrong that's worth saying in these words.</summary>
public class SpeechProblem(string message) : Exception(message);

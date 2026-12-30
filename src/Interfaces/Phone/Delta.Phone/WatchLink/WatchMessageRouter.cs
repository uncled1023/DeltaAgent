using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Delta.Phone.Assistant;
using Delta.Phone.Voice;

namespace Delta.Phone.WatchLink;

/// <summary>
/// Handles messages from the watch app (see docs/protocol.md):
/// ping → pong; listen (mode ask/note/remind) → record → speech-to-text → handle;
/// ask → Delta → reply part 1 (+ spoken reply); more → next part;
/// save → reply to the Notes list; stop/cancel → end recording.
/// Only paired watches are listened to, and every message both ways is signed (<see cref="WatchPairing"/>);
/// pair is the one message an unpaired watch may send.
/// </summary>
public sealed partial class WatchMessageRouter
{
    private const int KeepReplies = 10;

    /// <summary>How long after the watch shows "speak now" silence may still end the recording.</summary>
    private static readonly TimeSpan CueGrace = TimeSpan.FromSeconds(4);

    private readonly ConnectIQBridge _bridge;
    private readonly WatchPairing _pairing;
    private readonly DeltaClient _delta;
    private readonly AssistantSettings _settings;
    private readonly SpeechListener _speech;
    private readonly ReplySpeaker _speaker;
    private readonly Assistant.Local.LocalAssistant _local;
    private readonly Dictionary<string, StoredReply> _replies = new();
    private readonly Queue<string> _replyOrder = new();
    private int _nextReplyId;
    private long? _lastDeviceId;

    public event Action<string>? Log;

    public WatchMessageRouter(ConnectIQBridge bridge, WatchPairing pairing, DeltaClient delta, AssistantSettings settings,
        SpeechListener speech, ReplySpeaker speaker, Assistant.Local.LocalAssistant local)
    {
        _local = local;
        _bridge = bridge;
        _pairing = pairing;
        _delta = delta;
        _settings = settings;
        _speech = speech;
        _speaker = speaker;
        _bridge.MessageReceived += OnMessage;
        _speech.Log += line => Log?.Invoke(line);
        _speaker.Log += line => Log?.Invoke(line);
        _speech.Warm(_settings.PreferOnDeviceSpeech);
    }

    /// <summary>The watch that last spoke to the phone, else the first connected one that's paired.</summary>
    private async Task<long?> TargetDeviceAsync()
    {
        if (_lastDeviceId is { } last)
        {
            return last;
        }
        foreach (var id in _bridge.DeviceIds)
        {
            if (await _pairing.IsPairedAsync(id))
            {
                return id;
            }
        }
        return null;
    }

    /// <summary>Ask from the phone UI; the reply also goes to the watch if one is known.</summary>
    public async Task AskFromPhoneAsync(string text) => await HandleUtteranceAsync(text, "ask", await TargetDeviceAsync());

    /// <summary>"Talk" from the phone UI (same flow as START on the watch).</summary>
    /// <param name="aloud">Read the reply (or the error) aloud whatever the speak setting: the turn was
    /// started by voice, hands-free ("hey delta" with the screen off).</param>
    public async Task TalkFromPhoneAsync(bool aloud = false) => await ListenAndAnswerAsync(await TargetDeviceAsync(), "ask", aloud);

    private sealed record StoredReply(string Question, string Text, IReadOnlyList<string> Parts);

    // ---- pairing ---------------------------------------------------------

    /// <summary>The user confirmed the codes match: make the watch's key and hand it over.</summary>
    public async Task CompletePairingAsync(WatchPairRequest request)
    {
        var key = await _pairing.PairAsync(request.DeviceId, request.DeviceName);
        // Unsigned: the watch has no key yet. It only takes this while it's showing that same code.
        await SendUnsignedAsync(request.DeviceId, new() { ["type"] = "paired", ["code"] = request.Code, ["key"] = key });
        _lastDeviceId = request.DeviceId;
        Log?.Invoke($"Paired with {request.DeviceName}.");
    }

    /// <summary>The codes didn't match, or the user said no.</summary>
    public Task DeclinePairingAsync(WatchPairRequest request) =>
        SendUnsignedAsync(request.DeviceId, new() { ["type"] = "pairError", ["text"] = "Not paired: it was turned down on the phone." });

    /// <summary>Forget a watch: the phone stops listening to it (it can pair again).</summary>
    public async Task ForgetWatchAsync(long deviceId)
    {
        await _pairing.ForgetAsync(deviceId);
        if (_lastDeviceId == deviceId)
        {
            _lastDeviceId = null;
        }
    }

    // ---- incoming --------------------------------------------------------

    private async void OnMessage(WatchMessage msg)
    {
        try
        {
            var type = Get(msg.Data, "type");
            Log?.Invoke($"← {msg.DeviceName}: {Describe(msg.Data)}");

            if (type == "pair")
            {
                var code = Get(msg.Data, "code") ?? "";
                if (!_pairing.OfferPairing(new WatchPairRequest(msg.DeviceId, msg.DeviceName, code)))
                {
                    await SendUnsignedAsync(msg.DeviceId, new()
                    {
                        ["type"] = "pairError", ["text"] = "On the phone, open Settings > Watch > Pair a watch, then try again.",
                    });
                }
                return;
            }
            switch (await _pairing.CheckAsync(msg.DeviceId, msg.Data))
            {
                case WatchCheck.NotPaired:
                case WatchCheck.BadSignature:
                    Log?.Invoke($"Ignored {msg.DeviceName}: it isn't paired with this phone.");
                    await SendUnsignedAsync(msg.DeviceId, new() { ["type"] = "unpaired" });
                    return;
                case WatchCheck.Replayed:
                    Log?.Invoke($"Ignored a repeated message from {msg.DeviceName}.");
                    return;
            }
            _lastDeviceId = msg.DeviceId;

            switch (type)
            {
                case "ping":
                    msg.Data.TryGetValue("id", out var pingId);
                    await SendAsync(msg.DeviceId, new()
                    {
                        ["type"] = "pong",
                        ["id"] = pingId,
                        ["text"] = $"pong from phone {DateTime.Now:HH:mm:ss}",
                    });
                    break;

                case "ask":
                    await HandleUtteranceAsync(Get(msg.Data, "text") ?? string.Empty, "ask", msg.DeviceId, announceThinking: true);
                    break;

                case "more":
                    await SendMoreAsync(msg.DeviceId, Get(msg.Data, "id"), msg.Data.TryGetValue("part", out var p) ? Convert.ToInt32(p) : 2);
                    break;

                case "listen":
                    await ListenAndAnswerAsync(msg.DeviceId, Get(msg.Data, "mode") ?? "ask");
                    break;

                case "save":
                    await SaveReplyAsNoteAsync(msg.DeviceId, Get(msg.Data, "id"));
                    break;

                case "stop":
                    _speech.Stop();
                    break;

                case "cancel":
                    _speech.Cancel();
                    _speaker.Stop();
                    break;

                default:
                    Log?.Invoke($"(ignored message type '{type}')");
                    break;
            }
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Router error: {ex.Message}");
            await SendAsync(msg.DeviceId, new() { ["type"] = "error", ["text"] = ex.Message });
        }
    }

    // ---- voice -----------------------------------------------------------

    private async Task ListenAndAnswerAsync(long? deviceId, string mode, bool aloud = false)
    {
        if (_speech.IsListening)
        {
            _speech.Stop();
            return;
        }
        _speaker.Stop();
        var started = DateTime.UtcNow;

        var headsetMic = _settings.UseHeadsetMic ? AudioRouting.TryUseHeadsetMic(line => Log?.Invoke(line)) : null;
        if (headsetMic is not null)
        {
            await Task.Delay(400);  // give the Bluetooth voice link a moment to come up
        }

        // The mic opens right away, but the user may wait for the watch's
        // "speak now" buzz, which arrives ~1–2 s later over Bluetooth. Until the
        // watch has acknowledged that cue, plus a grace period, silence doesn't
        // end the session: the recognizer is restarted instead.
        var cueSent = false;
        DateTime? cueShownAt = null;

        async Task SendCueAsync(long id)
        {
            try
            {
                await SendAsync(id, new() { ["type"] = "state", ["state"] = "listening", ["text"] = "Listening..." });
            }
            finally
            {
                cueShownAt = DateTime.UtcNow;
                Log?.Invoke($"Watch showed the cue {(DateTime.UtcNow - started).TotalMilliseconds:F0} ms after the request.");
            }
        }

        void OnReady()
        {
            if (cueSent)
            {
                return;  // a silent restart; the cue was already sent
            }
            cueSent = true;
            Log?.Invoke($"Mic ready {(DateTime.UtcNow - started).TotalMilliseconds:F0} ms after the request.");
            // A beep in the earbuds is instant (the watch buzz lags behind).
            if (AudioRouting.HeadphonesConnected())
            {
                Earcon.Ready();
            }
            if (deviceId is { } id)
            {
                _ = SendCueAsync(id);  // don't block listening on the acknowledgement
            }
            else
            {
                cueShownAt = DateTime.UtcNow;  // phone-initiated: the phone screen is the cue
            }
        }

        bool KeepListeningOnSilence() => cueShownAt is not { } shown || DateTime.UtcNow - shown < CueGrace;

        string? text;
        _speech.ReadyForSpeech += OnReady;
        try
        {
            text = await _speech.ListenAsync(_settings.PreferOnDeviceSpeech, KeepListeningOnSilence);
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Speech failed: {ex.Message}");
            await SendErrorAsync(deviceId, ex.Message, aloud);
            return;
        }
        finally
        {
            _speech.ReadyForSpeech -= OnReady;
            headsetMic?.Dispose();
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            if (_speech.LastWasCancelled)
            {
                Log?.Invoke("Cancelled from the watch.");
                return;
            }
            await SendErrorAsync(deviceId, aloud ? "I didn't catch that." : "I didn't catch that. Press START to try again.", aloud);
            return;
        }

        Log?.Invoke($"Heard: {text} ({(DateTime.UtcNow - started).TotalSeconds:F1} s after the request)");
        if (deviceId is { } heardId)
        {
            // Fire and forget: the watch shows "Thinking" for this state, and
            // waiting for its acknowledgement (~1.5 s) would delay the question.
            _ = SendAsync(heardId, new() { ["type"] = "state", ["state"] = "heard", ["text"] = Truncate(text, 200) });
        }
        await HandleUtteranceAsync(text, mode, deviceId, aloud: aloud);
    }

    /// <summary>
    /// Routes a request: notes and reminders are parsed on the phone
    /// (deterministic, fast) and saved through Delta; everything else
    /// (including "set an alarm/timer", "do not disturb") goes to Delta,
    /// which controls the phone through Home Assistant's phone_* scripts. Plain
    /// "Talk" also recognises "remind me ..." and "take a note ...".
    /// </summary>
    private async Task HandleUtteranceAsync(string text, string mode, long? deviceId, bool announceThinking = false,
        bool aloud = false)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }
        if (mode == "ask")
        {
            if (RemindLeadIn().IsMatch(text))
            {
                mode = "remind";
            }
            else if (NoteLeadIn().Match(text) is { Success: true } m)
            {
                mode = "note";
                text = text[m.Length..];
            }
        }

        switch (mode)
        {
            case "note":
                await SaveNoteAsync(text, deviceId, aloud);
                break;
            case "remind":
                await SetReminderAsync(text, deviceId, aloud);
                break;
            default:
                await AnswerAsync(text, deviceId, announceThinking, aloud);
                break;
        }
    }

    // ---- answering ---------------------------------------------------------

    private async Task AnswerAsync(string question, long? deviceId, bool announceThinking, bool aloud)
    {
        if (announceThinking && deviceId is { } id)
        {
            _ = SendAsync(id, new() { ["type"] = "state", ["state"] = "thinking", ["text"] = "Thinking..." });
        }

        AssistantReply reply;
        try
        {
            reply = await AskBestAsync(question);
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Assistant failed: {ex.Message}");
            await SendErrorAsync(deviceId, ShortError(ex), aloud);
            return;
        }

        Log?.Invoke($"{reply.AgentId} ({reply.Elapsed.TotalSeconds:F1}s, {reply.ResponseType}): {reply.Text}");
        await SendReplyAsync(deviceId, question, reply.Text, aloud: aloud);
    }

    /// <summary>
    /// Delta answers (it tries Home Assistant's instant built-in commands first for the watch, on its own).
    /// When Delta can't be reached, the phone answers itself (DeltaClient's offline assistant).
    /// </summary>
    private Task<AssistantReply> AskBestAsync(string question) => _delta.AskAsync(question, "watch");

    // ---- notes and reminders ---------------------------------------------

    private async Task SaveNoteAsync(string text, long? deviceId, bool aloud)
    {
        text = text.Trim().Trim(':', ',', '.').Trim();
        if (text.Length == 0)
        {
            await SendErrorAsync(deviceId, "The note was empty. Try again and say it after the buzz.", aloud);
            return;
        }
        var note = char.ToUpper(text[0], CultureInfo.CurrentCulture) + text[1..];
        // Through the journal, like every change: Delta puts it on the Notes list now, or when it can be reached.
        await _delta.RecordAsync("todo.add", new JsonObject
        {
            ["list"] = "notes", ["item"] = Truncate(note, 250), ["description"] = note.Length > 250 ? note : null,
        });
        Log?.Invoke($"Note saved: {note}");
        await SendReplyAsync(deviceId, "Note saved", note, spoken: "Note saved.", confirm: true, aloud: aloud);
    }

    private async Task SetReminderAsync(string text, long? deviceId, bool aloud)
    {
        var parsed = ReminderParser.Parse(text, DateTime.Now);
        if (parsed is null)
        {
            await SendErrorAsync(deviceId, "I didn't get a time. Try \"call mom at 5 PM\" or \"in 20 minutes take the bread out\".", aloud);
            return;
        }

        // The phone does it itself, Delta or not: a labelled Clock alarm within a day, else a notification at the time. It
        // joins the Reminders list through the journal (reminder.add), now or when Delta can be reached.
        var done = await _local.Tools.RunAsync("setReminder", new JsonObject
        {
            ["task"] = parsed.Task, ["when"] = parsed.When.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
        });
        if (!done.StartsWith("Reminder set", StringComparison.Ordinal))
        {
            Log?.Invoke($"Setting the reminder failed: {done}");
            await SendErrorAsync(deviceId, done, aloud);
            return;
        }
        Log?.Invoke($"Reminder: {parsed.Task} at {parsed.When:yyyy-MM-dd HH:mm} ({done})");
        await SendReplyAsync(deviceId, $"Reminder {FormatWhen(parsed.When)}", parsed.Task, spoken: done, confirm: true, aloud: aloud);
    }

    private async Task SaveReplyAsNoteAsync(long deviceId, string? replyId)
    {
        if (replyId is null || !_replies.TryGetValue(replyId, out var reply))
        {
            await SendAsync(deviceId, new() { ["type"] = "toast", ["text"] = "That reply has expired" });
            return;
        }
        await _delta.RecordAsync("todo.add", new JsonObject
        {
            ["list"] = "notes", ["item"] = Truncate(reply.Question, 120), ["description"] = reply.Text,
        });
        Log?.Invoke($"Saved reply {replyId} to Notes.");
        await SendAsync(deviceId, new() { ["type"] = "toast", ["text"] = "Saved to Notes" });
    }

    private static string FormatWhen(DateTime when)
    {
        var today = DateTime.Today;
        var time = when.ToString("h:mm tt", CultureInfo.CurrentCulture);
        if (when.Date == today) return $"today {time}";
        if (when.Date == today.AddDays(1)) return $"tomorrow {time}";
        if (when.Date < today.AddDays(7)) return $"{when:dddd} {time}";
        return $"{when:MMM d} {time}";
    }

    [GeneratedRegex(@"^\s*(please\s+)?(remind me|set a reminder)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RemindLeadIn();

    [GeneratedRegex(@"^\s*(please\s+)?((take|make|add|write)(\s+down)?(\s+a)?\s+note(\s+that|\s+to self)?|note to self|note that|new note)\s*[:,]?\s*", RegexOptions.IgnoreCase)]
    private static partial Regex NoteLeadIn();

    // ---- replies to the watch ------------------------------------------

    /// <summary>
    /// Sends part 1 of a reply (the watch shows it and keeps it in its history)
    /// and reads it aloud if wanted. <paramref name="spoken"/> overrides the
    /// spoken text (e.g. a short confirmation).
    /// </summary>
    private async Task SendReplyAsync(long? deviceId, string question, string text, string? spoken = null,
        bool confirm = false, bool aloud = false)
    {
        text = Sealing.Sealed.ForSpeech(text);  // the watch gets "a work item", never workspace content (docs/sealing.md)
        spoken = spoken is null ? null : Sealing.Sealed.ForSpeech(spoken);
        var parts = ReplyChunker.Split(text);
        var replyId = Remember(new StoredReply(question, text, parts));
        if (deviceId is { } target)
        {
            if (confirm)
            {
                // A confirmation: the watch shows a toast and returns home.
                await SendAsync(target, new()
                {
                    ["type"] = "reply",
                    ["id"] = replyId,
                    ["part"] = 1,
                    ["parts"] = 1,
                    ["confirm"] = 1,
                    ["title"] = Truncate(question, 60),
                    ["text"] = Truncate(ReplyChunker.ToPlainText(text), 200),
                });
            }
            else
            {
                await SendPartAsync(target, replyId, parts, 1, question);
            }
        }
        // The watch gets the short version in parts; the earbuds (or the speaker, hands-free) get all of it.
        _ = aloud ? _speaker.SpeakAsync(spoken ?? text) : _speaker.SpeakIfWantedAsync(spoken ?? text);
    }

    private async Task SendMoreAsync(long deviceId, string? replyId, int part)
    {
        if (replyId is null || !_replies.TryGetValue(replyId, out var reply))
        {
            await SendAsync(deviceId, new() { ["type"] = "error", ["text"] = "That reply has expired. Ask again." });
            return;
        }
        await SendPartAsync(deviceId, replyId, reply.Parts, Math.Clamp(part, 1, reply.Parts.Count), reply.Question);
    }

    private Task SendPartAsync(long deviceId, string replyId, IReadOnlyList<string> parts, int part, string question) =>
        SendAsync(deviceId, new()
        {
            ["type"] = "reply",
            ["id"] = replyId,
            ["part"] = part,
            ["parts"] = parts.Count,
            ["title"] = Truncate(question, 60),
            ["text"] = parts[part - 1],
        });

    private async Task SendErrorAsync(long? deviceId, string text, bool aloud = false)
    {
        Log?.Invoke(text);
        if (aloud)
        {
            _ = _speaker.SpeakAsync(text);
        }
        if (deviceId is { } id)
        {
            await SendAsync(id, new() { ["type"] = "error", ["text"] = text });
        }
    }

    private string Remember(StoredReply reply)
    {
        var id = $"r{++_nextReplyId}";
        _replies[id] = reply;
        _replyOrder.Enqueue(id);
        while (_replyOrder.Count > KeepReplies)
        {
            _replies.Remove(_replyOrder.Dequeue());
        }
        return id;
    }

    /// <summary>Signed with the watch's key; a watch that isn't paired gets nothing.</summary>
    private async Task SendAsync(long deviceId, Dictionary<string, object?> message)
    {
        var sent = DateTime.UtcNow;
        if (await _pairing.SignAndSendAsync(deviceId, message, signed => _bridge.SendAsync(deviceId, signed)) is not { } sending)
        {
            Log?.Invoke($"→ watch skipped (not paired): {Get(message, "type")}");
            return;
        }
        var ok = await sending;
        var ms = (DateTime.UtcNow - sent).TotalMilliseconds;
        Log?.Invoke(ok ? $"→ watch ({ms:F0} ms): {Describe(message)}" : $"→ watch FAILED ({ms:F0} ms): {Get(message, "type")}");
    }

    /// <summary>The pairing messages (paired, pairError, unpaired): the watch takes these without a signature.</summary>
    private async Task SendUnsignedAsync(long deviceId, Dictionary<string, object?> message)
    {
        var ok = await _bridge.SendAsync(deviceId, message);
        Log?.Invoke(ok ? $"→ watch: {Get(message, "type")}" : $"→ watch FAILED: {Get(message, "type")}");
    }

    private static string ShortError(Exception ex) => ex switch
    {
        TaskCanceledException => "Delta took too long to answer.",
        NotPairedException => "The phone isn't paired with Delta. Pair it in the app's Settings.",
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests } => TurnFollower.TooManyTries,
        HttpRequestException => "Couldn't reach Delta. " + ex.Message,
        _ => ex.Message,
    };

    private static string? Get(IReadOnlyDictionary<string, object?> data, string key) =>
        data.TryGetValue(key, out var v) ? v?.ToString() : null;

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    private static string Describe(IReadOnlyDictionary<string, object?> data)
    {
        var text = "{" + string.Join(", ", data.Select(kv => $"{kv.Key}={kv.Value}")) + "}";
        return text.Length > 160 ? text[..160] + "…}" : text;
    }
}

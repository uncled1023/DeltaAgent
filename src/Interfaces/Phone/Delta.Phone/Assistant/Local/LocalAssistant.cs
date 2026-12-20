using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant.Local;

/// <summary>
/// Answers when Delta can't be reached, best way first:
/// <list type="number">
/// <item>Internet but no Delta: Claude itself, with web search and the local tools.</item>
/// <item>The rule-based layer for common requests (reminders, notes, lists, alarms, timers, the
/// schedule): instant, exact, and works in the background.</item>
/// <item>Gemini Nano (AICore, the Tensor TPU) while the app is on screen; Gemma (LiteRT-LM, a
/// downloaded model) otherwise, e.g. from the watch with the phone locked.</item>
/// </list>
/// Answered exchanges join the conversation when the phone syncs; a question nothing could answer
/// is dropped (not kept, not retried). Changes made along the way sync and merge like any other.
/// </summary>
public sealed class LocalAssistant : ILocalAssistant
{
    private readonly DeltaClient _delta;
    private readonly Func<bool> _hasInternet;
    private readonly IReadOnlyList<OnDeviceAgent> _models;
    private readonly ClaudeDirect _claude;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public LocalAssistant(DeltaClient delta, IPhoneActions phone, IReadOnlyList<IOnDeviceModel> models, Func<bool> hasInternet)
    {
        _delta = delta;
        _hasInternet = hasInternet;
        Tools = new LocalTools(delta.OfflineSnapshot, delta, phone);
        _models = models.Select(m => new OnDeviceAgent(m, Tools, delta.OfflineSnapshot)).ToList();
        _claude = new ClaudeDirect(Tools, delta, delta.OfflineSnapshot);
    }

    public LocalTools Tools { get; }

    public async Task<AssistantReply> AskAsync(string text, string source, Action<string, string>? onEvent,
        IReadOnlyList<AskAttachment>? attachments, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var now = DateTime.Now;
        await _gate.WaitAsync(ct);  // one at a time: the on-device models aren't re-entrant
        try
        {
            var history = _delta.RecentExchanges(4);
            LocalAnswer? answer = null;
            var engine = "";

            var skip = !_hasInternet() ? "no internet"
                : ClaudeDirectSettings.OverBudget ? "today's budget is used up"
                : !await ClaudeDirect.IsConfiguredAsync() ? "no Claude key on the phone yet"
                : null;
            if (skip is not null)
            {
                Offline.OfflineLog.Write($"Claude directly skipped: {skip}.");
            }
            else
            {
                try
                {
                    answer = await _claude.AnswerAsync(text, now, history, attachments, onEvent, ct);
                    engine = ClaudeDirectSettings.Model;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    // The whole exception (type, message, stack): Release builds give no line numbers, so the
                    // frames are what tells where it broke.
                    var trace = string.Join(" | ", ex.ToString().Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Take(14));
                    Offline.OfflineLog.Write($"Claude directly failed; answering on the phone. {trace}");
                    onEvent?.Invoke("reset", "");
                }
            }
            if (answer is null && await RuleAssistant.TryAnswerAsync(text, Tools, UserName(), now, ct) is { } ruled)
            {
                answer = ruled;
                engine = "rules";
            }
            if (answer is null && attachments is not { Count: > 0 })
            {
                foreach (var model in _models)
                {
                    try
                    {
                        if (!await model.CanAnswerAsync(ct))
                        {
                            continue;
                        }
                        onEvent?.Invoke("tool", "onDevice");
                        answer = await model.AnswerAsync(text, now, history, onEvent, ct);
                        engine = model.Name;
                        if (answer is not null)
                        {
                            break;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        Offline.OfflineLog.Write($"{model.Name} failed: {ex.Message}");
                    }
                }
            }

            var elapsed = DateTime.UtcNow - started;
            if (answer is null)
            {
                Offline.OfflineLog.Write($"Offline, couldn't answer: {text}");
                var why = attachments is { Count: > 0 }
                    ? "I can't look at attachments without a connection."
                    : "I can't answer that without a connection to Delta. I can still set reminders, alarms and timers, take notes, add to your lists, and tell you what's on your schedule.";
                return new AssistantReply(why, "offline", "unanswered", null, false, "phone", elapsed);
            }

            Offline.OfflineLog.Write($"Answered on the phone ({engine}, {elapsed.TotalSeconds:F1}s): {text} -> {answer.Text}");
            await _delta.RecordAsync("exchange", new JsonObject
            {
                ["question"] = text, ["answer"] = answer.Text, ["source"] = $"{source}.offline", ["engine"] = engine,
                ["tools"] = new JsonArray(answer.Tools.Select(t => (JsonNode)t).ToArray()),
            }, ct);
            return new AssistantReply(answer.Text, "offline", null, null, false, "phone:" + engine, elapsed) { Tools = answer.Tools };
        }
        finally
        {
            _gate.Release();
        }
    }

    private string UserName() => (string?)_delta.OfflineSnapshot()?["userName"] ?? "";
}

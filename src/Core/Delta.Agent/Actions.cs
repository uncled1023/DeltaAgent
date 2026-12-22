using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>Graduated autonomy tier for a proactive action pattern. Never silently promoted—always proposed after 4/4 approvals.</summary>
[JsonConverter(typeof(CamelCaseEnum<AutonomyTier>))]
public enum AutonomyTier
{
    /// <summary>Tier 0: inform only (nothing is staged; a playbook says what it would have done).</summary>
    Inform = 0,

    /// <summary>Tier 1: pre-stage the move and offer a 1-tap button.</summary>
    Stage = 1,

    /// <summary>Tier 2: execute safe reversible actions automatically and notify with a 1-tap Undo button.</summary>
    ActAndNotify = 2,

    /// <summary>Tier 3: execute silently / autonomously (outbound messages still require Open workspace + explicit allowlist + 60s Cancel window).</summary>
    Autonomous = 3,
}

/// <summary>Lifecycle status of a <see cref="ProposedAction"/>.</summary>
[JsonConverter(typeof(CamelCaseEnum<ActionStatus>))]
public enum ActionStatus
{
    Staged,
    PendingSend,
    Executed,
    Undone,
    Dismissed,
    Expired,

    /// <summary>
    /// A message that may or may not have gone: whoever sends it didn't answer, or Delta stopped meanwhile. Never sent again
    /// by itself.
    /// </summary>
    Unsure,
}

/// <summary>Typed action kind that Delta can stage or execute.</summary>
[JsonConverter(typeof(CamelCaseEnum<ActionKind>))]
public enum ActionKind
{
    HomeControl,
    PhoneAlarm,
    PhoneSetting,
    CalendarBlock,
    ShoppingAdd,
    TodoAdd,
    GmailDraft,
    SendEmail,
    SendText,
    Notify,
}

/// <summary>A proactive move staged or queued by Delta (<see cref="LocalDb.ProposedActions"/>, in both Delta and Workspace engines).</summary>
[Microsoft.EntityFrameworkCore.Index(nameof(Key))]
[Microsoft.EntityFrameworkCore.Index(nameof(Status), nameof(ExecuteAt))]
[Logged("action", "Action", nameof(Title), Quiet = [nameof(ExecuteAt), nameof(DecidedAt), nameof(UndoPayloadJson)],
    Fixed = "What an action did is undone on the Actions page, while it still can be.")]
public sealed class ProposedAction
{
    public long Id { get; set; }

    /// <summary>Deduplication key (e.g. <c>insight:42:lightsOff</c> or <c>send:Robin:flight:UA123</c>).</summary>
    public required string Key { get; set; }

    /// <summary>Pattern family tracked by <see cref="AutonomyPolicy"/> (e.g. <c>ha:lightsOffWhenEmpty</c>, <c>cal:travelBuffer</c>).</summary>
    public required string PatternKey { get; set; }

    public required string Title { get; set; }

    public string Summary { get; set; } = "";

    public ActionKind ActionKind { get; set; }

    public string PayloadJson { get; set; } = "{}";

    public ActionStatus Status { get; set; } = ActionStatus.Staged;

    public long? InsightId { get; set; }

    /// <summary>When a <see cref="ActionStatus.PendingSend"/> action will dispatch unless cancelled (60-second Cancel window).</summary>
    public DateTimeOffset? ExecuteAt { get; set; }

    public string? UndoPayloadJson { get; set; }

    public DateTimeOffset Created { get; set; }

    public DateTimeOffset? DecidedAt { get; set; }

    public string ResultNote { get; set; } = "";
}

/// <summary>Learned trust policy for one action pattern (<see cref="LocalDb.AutonomyPolicies"/>).</summary>
[PrimaryKey(nameof(PatternKey))]
[Logged("autonomy", "What Delta may do by itself", nameof(PatternKey),
    Quiet = [nameof(ConsecutiveApprovals), nameof(TotalUndos), nameof(UpgradeOfferedAt), nameof(Updated)])]
public sealed class AutonomyPolicy
{
    public required string PatternKey { get; set; }

    public AutonomyTier Tier { get; set; } = AutonomyTier.Stage;

    public int ConsecutiveApprovals { get; set; }

    public int TotalUndos { get; set; }

    public DateTimeOffset? UpgradeOfferedAt { get; set; }

    public DateTimeOffset Updated { get; set; }
}

/// <summary>Payload stored in <see cref="StoredSuggestion.Value"/> when Delta proposes upgrading an action pattern's autonomy tier.</summary>
public sealed record AutonomyUpgradeProposal(string PatternKey, AutonomyTier FromTier, AutonomyTier ToTier, string Title)
{
    public static string Encode(string patternKey, AutonomyTier fromTier, AutonomyTier toTier, string title) =>
        JsonSerializer.Serialize(new AutonomyUpgradeProposal(patternKey, fromTier, toTier, title));

    public static AutonomyUpgradeProposal? Decode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<AutonomyUpgradeProposal>(value);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Outcome of executing or undoing a <see cref="ProposedAction"/>.</summary>
/// <param name="Unsure">Not <paramref name="Ok"/>, but it may have been done all the same (a message whose sender didn't answer).</param>
public sealed record ActionExecutionResult(bool Ok, string Message, string? UndoPayloadJson = null, bool Unsure = false);

/// <summary>Executes typed <see cref="ProposedAction"/> payloads against Delta's local tools and connectors.</summary>
public interface IActionExecutor
{
    Task<ActionExecutionResult> ExecuteAsync(ProposedAction action, CancellationToken ct);
    Task<ActionExecutionResult> UndoAsync(ProposedAction action, CancellationToken ct);
}

/// <summary>
/// Unified proactive action engine &amp; 4-tier autonomy ladder. Runs in both Delta and every Workspace engine (including Sealed
/// workspaces, where 1-tap actions execute locally via <c>ItemCommand</c> without leaking content to Delta).
/// <para>
/// Trust graduation is strictly opt-in: after 4 consecutive approvals with 0 undos, Delta proposes an autonomy upgrade via
/// <see cref="Suggestions"/>—it never silently promotes a pattern. Any rejection or undo resets consecutive approvals to 0
/// and immediately downgrades Tier 2/3 back to Tier 1 (<see cref="AutonomyTier.Stage"/>).
/// </para>
/// </summary>
public sealed class Actions(DeltaOptions options, Feedback feedback, Suggestions? suggestions = null, Outbox? outbox = null,
    IActionExecutor? executor = null, ILogger<Actions>? log = null)
{
    public const int ApprovalsForUpgrade = 4;
    public const int UpgradeCooldownDays = 30;
    public const int StaleActionHours = 48;

    /// <summary>
    /// The actions being done right now: one is done once, though "Send now" is tapped as its window runs out, or a button is
    /// tapped twice.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, bool> _doing = [];

    /// <summary>What a playbook's steps count toward: the playbook, whose own tier decides (<see cref="Playbook.Tier"/>).</summary>
    public static string PlaybookPattern(long playbookId) => $"playbook:{playbookId}";

    /// <summary>The playbook a pattern is for, if it's one's.</summary>
    public static long? PlaybookOf(string patternKey) =>
        patternKey.Split(':') is ["playbook", var id, ..] && long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    /// <summary>
    /// Whether the user sets how far Delta may go for a pattern on its own: not a playbook's (its own tier), nor a message's
    /// (who Delta may message, <see cref="SendAllowlist"/>).
    /// </summary>
    public static bool HasOwnTier(string patternKey) => PlaybookOf(patternKey) is null && !patternKey.StartsWith("send:", StringComparison.Ordinal);

    /// <summary>Action kinds that can safely graduate to Tier 2 (Act &amp; Notify w/ Undo) or Tier 3 (Autonomous) without send allowlists.</summary>
    public static bool IsSafeNonMessaging(ActionKind kind) => kind is not (ActionKind.SendEmail or ActionKind.SendText);

    /// <summary>Gets or returns default (Stage) policy for <paramref name="patternKey"/>.</summary>
    public AutonomyPolicy Policy(string patternKey)
    {
        using var db = LocalDb.Open(options);
        return db.AutonomyPolicies.AsNoTracking().FirstOrDefault(p => p.PatternKey == patternKey)
            ?? new AutonomyPolicy { PatternKey = patternKey, Tier = AutonomyTier.Stage, Updated = DateTimeOffset.Now };
    }

    public List<AutonomyPolicy> AllPolicies()
    {
        using var db = LocalDb.Open(options);
        return [.. db.AutonomyPolicies.AsNoTracking().OrderBy(p => p.PatternKey)];
    }

    /// <summary>Sets a pattern's autonomy tier by hand. An upgrade still on offer for it is answered by that.</summary>
    public AutonomyPolicy SetTier(string patternKey, AutonomyTier tier)
    {
        var row = ApplyUpgradeInDb(options, patternKey, tier);
        suggestions?.WithdrawAutonomyUpgrade(patternKey);
        return row;
    }

    /// <summary>Forgets what's been learned about a pattern: it's back to asking first, counting from nothing.</summary>
    public bool Forget(string patternKey)
    {
        suggestions?.WithdrawAutonomyUpgrade(patternKey);
        using var db = LocalDb.Open(options);
        return db.AutonomyPolicies.Where(p => p.PatternKey == patternKey).ExecuteDelete() == 1;
    }

    /// <summary>Applies an approved autonomy tier upgrade directly in <see cref="LocalDb"/> (used by <see cref="Suggestions.Decide"/>).</summary>
    public static AutonomyPolicy ApplyUpgradeInDb(DeltaOptions options, string patternKey, AutonomyTier tier)
    {
        var now = DateTimeOffset.Now;
        using var db = LocalDb.Open(options);
        var row = db.AutonomyPolicies.Find(patternKey);
        if (row is null)
        {
            row = new AutonomyPolicy { PatternKey = patternKey };
            db.AutonomyPolicies.Add(row);
        }
        row.Tier = tier;
        row.ConsecutiveApprovals = 0;
        row.Updated = now;
        if (PlaybookOf(patternKey) is { } playbook && db.Playbooks.Find(playbook) is { } pb)
        {
            pb.Tier = tier;
        }
        db.SaveChanges();
        return row;
    }

    /// <summary>
    /// Stages a proactive move (deduplicating active staged/pending rows by <paramref name="key"/>). If
    /// <paramref name="executeAt"/> is set, queues as <see cref="ActionStatus.PendingSend"/> for delayed dispatch.
    /// </summary>
    public ProposedAction Stage(string key, string patternKey, string title, string summary, ActionKind kind, string payloadJson,
        long? insightId = null, string? undoPayloadJson = null, DateTimeOffset? executeAt = null, DateTimeOffset? at = null)
    {
        var now = at ?? DateTimeOffset.Now;
        using var db = LocalDb.Open(options);
        var existing = db.ProposedActions
            .Where(a => a.Key == key && (a.Status == ActionStatus.Staged || a.Status == ActionStatus.PendingSend))
            .OrderByDescending(a => a.Id)
            .FirstOrDefault();
        if (existing is not null)
        {
            existing.Title = title;
            existing.Summary = summary;
            existing.PayloadJson = payloadJson;
            existing.UndoPayloadJson = undoPayloadJson ?? existing.UndoPayloadJson;
            existing.ExecuteAt = executeAt ?? existing.ExecuteAt;
            db.SaveChanges();
            return existing;
        }

        var row = new ProposedAction
        {
            Key = key,
            PatternKey = patternKey,
            Title = title,
            Summary = summary,
            ActionKind = kind,
            PayloadJson = payloadJson,
            Status = executeAt is not null ? ActionStatus.PendingSend : ActionStatus.Staged,
            InsightId = insightId,
            ExecuteAt = executeAt,
            UndoPayloadJson = undoPayloadJson,
            Created = now,
        };
        db.ProposedActions.Add(row);
        db.SaveChanges();
        return row;
    }

    public ProposedAction? Get(long id)
    {
        using var db = LocalDb.Open(options);
        return db.ProposedActions.AsNoTracking().FirstOrDefault(a => a.Id == id);
    }

    /// <summary>Active staged &amp; pending-send actions (expiring stale staged actions older than 48h).</summary>
    public List<ProposedAction> Active(DateTimeOffset? now = null)
    {
        ExpireStale(now ?? DateTimeOffset.Now);
        using var db = LocalDb.Open(options);
        return [.. db.ProposedActions.AsNoTracking()
            .Where(a => a.Status == ActionStatus.Staged || a.Status == ActionStatus.PendingSend)
            .OrderByDescending(a => a.Id)];
    }

    /// <summary>Recent actions of any status, newest first (for UI history and Undo).</summary>
    public List<ProposedAction> Recent(int max = 50)
    {
        using var db = LocalDb.Open(options);
        return [.. db.ProposedActions.AsNoTracking().OrderByDescending(a => a.Id).Take(max)];
    }

    /// <summary>Staged actions linked to a specific insight.</summary>
    public List<ProposedAction> ForInsight(long insightId)
    {
        using var db = LocalDb.Open(options);
        return [.. db.ProposedActions.AsNoTracking()
            .Where(a => a.InsightId == insightId && (a.Status == ActionStatus.Staged || a.Status == ActionStatus.PendingSend))
            .OrderBy(a => a.Id)];
    }

    /// <summary>
    /// Approves and executes a staged or pending-send action, increments consecutive approvals for its pattern, and proposes
    /// an autonomy upgrade via <see cref="Suggestions"/> once 4 consecutive approvals (0 undos) are reached.
    /// </summary>
    public Task<ActionExecutionResult> ApproveAsync(long id, string via, CancellationToken ct, IActionExecutor? overrideExecutor = null) =>
        OnceAsync(id, () => ApproveOnceAsync(id, via, ct, overrideExecutor));

    /// <summary>Runs <paramref name="work"/> on an action, unless something else is already at it.</summary>
    private async Task<ActionExecutionResult> OnceAsync(long id, Func<Task<ActionExecutionResult>> work)
    {
        if (!_doing.TryAdd(id, true))
        {
            return new ActionExecutionResult(false, "It's being done right now.");
        }
        try
        {
            return await work();
        }
        finally
        {
            _doing.TryRemove(id, out _);
        }
    }

    /// <summary>What a step came to; one that breaks (a bad address, Home Assistant out of touch) failed, and says why.</summary>
    private async Task<ActionExecutionResult> TryAsync(ProposedAction action, Func<Task<ActionExecutionResult>> work, CancellationToken ct)
    {
        try
        {
            return await work();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // (A request that ran out of time is cancelled too, though nobody stopped it.)
            log?.LogWarning(ex, "Action {Id} ({Kind}) broke.", action.Id, action.ActionKind);
            var late = ex is OperationCanceledException;
            return new ActionExecutionResult(false, late ? "It didn't work: no answer in time." : $"It didn't work: {ex.Message}",
                Unsure: late && !IsSafeNonMessaging(action.ActionKind));
        }
    }

    /// <summary>
    /// Does it. A message is sent at most once: it's marked as unsure before it goes, so one cut off halfway (Delta stops, the
    /// sender never answers) isn't sent again, and nobody closing a page stops it halfway.
    /// </summary>
    private async Task<ActionExecutionResult> DoAsync(ProposedAction action, IActionExecutor exec, CancellationToken ct)
    {
        if (IsSafeNonMessaging(action.ActionKind))
        {
            return await TryAsync(action, () => exec.ExecuteAsync(action, ct), ct);
        }
        UpdateAction(action.Id, a =>
        {
            a.Status = ActionStatus.Unsure;
            a.DecidedAt = DateTimeOffset.Now;
            a.ResultNote = "Delta stopped while this was being sent. Check whether it went before sending it again.";
        });
        var result = await TryAsync(action, () => exec.ExecuteAsync(action, CancellationToken.None), CancellationToken.None);
        if (!result.Ok)
        {
            UpdateAction(action.Id, a =>
            {
                (a.Status, a.DecidedAt) = result.Unsure ? (ActionStatus.Unsure, a.DecidedAt) : (action.Status, null);
                a.ResultNote = result.Message;
            });
        }
        return result;
    }

    private async Task<ActionExecutionResult> ApproveOnceAsync(long id, string via, CancellationToken ct, IActionExecutor? overrideExecutor)
    {
        var action = Get(id);
        if (action is null || action.Status is not (ActionStatus.Staged or ActionStatus.PendingSend))
        {
            return new ActionExecutionResult(false, "Action not found or already decided.");
        }

        using var pass = ChangeScope.Pass(nameof(ActionDispatcher), $"Action “{action.Title}”");
        var exec = overrideExecutor ?? executor;
        var result = exec is not null
            ? await DoAsync(action, exec, ct)
            : new ActionExecutionResult(true, $"Approved {action.Title}.", action.UndoPayloadJson);

        if (!result.Ok)
        {
            UpdateAction(id, a => a.ResultNote = result.Message);
            feedback.Record(FeedbackKind.Action, id.ToString(CultureInfo.InvariantCulture), FeedbackSignal.SoftError, result.Message, via);
            return result;
        }

        var now = DateTimeOffset.Now;
        UpdateAction(id, a =>
        {
            a.Status = ActionStatus.Executed;
            a.DecidedAt = now;
            a.ResultNote = result.Message;
            if (result.UndoPayloadJson is { Length: > 0 })
            {
                a.UndoPayloadJson = result.UndoPayloadJson;
            }
        });
        feedback.Record(FeedbackKind.Action, id.ToString(CultureInfo.InvariantCulture), FeedbackSignal.Acted, $"{action.PatternKey}: {action.Title}", via);

        RecordApprovalAndMaybeProposeUpgrade(action, now);
        return result;
    }

    /// <summary>
    /// Executes an action directly under Tier 2 (Act &amp; Notify w/ Undo) or Tier 3 (Autonomous), without incrementing manual
    /// approval counts. Pushes a notification with an Undo button when Tier 2.
    /// </summary>
    public Task<ActionExecutionResult> ExecuteAutonomousAsync(ProposedAction action, AutonomyTier tier, CancellationToken ct,
        IActionExecutor? overrideExecutor = null) => OnceAsync(action.Id, () => ExecuteOnceAsync(action, tier, ct, overrideExecutor));

    private async Task<ActionExecutionResult> ExecuteOnceAsync(ProposedAction given, AutonomyTier tier, CancellationToken ct, IActionExecutor? overrideExecutor)
    {
        if (Get(given.Id) is not { Status: ActionStatus.Staged or ActionStatus.PendingSend } action)
        {
            return new ActionExecutionResult(false, "It's been decided already.");
        }
        using var pass = ChangeScope.Pass(nameof(ActionDispatcher), $"Action “{action.Title}”");
        var exec = overrideExecutor ?? executor;
        var result = exec is not null
            ? await DoAsync(action, exec, ct)
            : new ActionExecutionResult(true, $"Executed {action.Title}.", action.UndoPayloadJson);

        var now = DateTimeOffset.Now;
        if (!result.Ok)
        {
            UpdateAction(action.Id, a => a.ResultNote = result.Message);
            return result;
        }

        UpdateAction(action.Id, a =>
        {
            a.Status = ActionStatus.Executed;
            a.DecidedAt = now;
            a.ResultNote = result.Message;
            if (result.UndoPayloadJson is { Length: > 0 })
            {
                a.UndoPayloadJson = result.UndoPayloadJson;
            }
        });

        if (tier == AutonomyTier.ActAndNotify && outbox is not null)
        {
            var subject = $"action:{action.Id}";
            var buttons = !string.IsNullOrWhiteSpace(result.UndoPayloadJson ?? action.UndoPayloadJson)
                ? new List<NoticeAction> { new(Triage.UndoAction, "Undo", subject) }
                : null;
            outbox.Add(NotificationKind.Nudge, action.Title, result.Message, $"delta-action-{action.Id}", subject: subject, actions: buttons);
        }
        return result;
    }

    /// <summary>
    /// Undoes a previously executed action, resets consecutive approvals, and immediately downgrades Tier 2/3 to Stage. One
    /// that couldn't be undone stays done, saying why (and still counts against doing it by itself: the user didn't want it).
    /// </summary>
    public Task<ActionExecutionResult> UndoAsync(long id, string via, CancellationToken ct, IActionExecutor? overrideExecutor = null) =>
        OnceAsync(id, () => UndoOnceAsync(id, via, ct, overrideExecutor));

    private async Task<ActionExecutionResult> UndoOnceAsync(long id, string via, CancellationToken ct, IActionExecutor? overrideExecutor)
    {
        var action = Get(id);
        if (action is null || action.Status != ActionStatus.Executed)
        {
            return new ActionExecutionResult(false, "Nothing to undo for this action.");
        }

        var exec = overrideExecutor ?? executor;
        var result = exec is not null
            ? await TryAsync(action, () => exec.UndoAsync(action, ct), ct)
            : new ActionExecutionResult(true, $"Undid {action.Title}.");

        var now = DateTimeOffset.Now;
        UpdateAction(id, a =>
        {
            if (result.Ok)
            {
                a.Status = ActionStatus.Undone;
                a.DecidedAt = now;
            }
            a.ResultNote = result.Message;
        });

        DowngradeOnNegativeSignal(action.PatternKey, isUndo: true, now);
        feedback.Record(FeedbackKind.Action, id.ToString(CultureInfo.InvariantCulture), FeedbackSignal.Undo, $"{action.PatternKey}: {action.Title}", via);
        return result;
    }

    /// <summary>Dismisses a staged action or cancels a queued 60-second send, resetting consecutive approvals and downgrading Tier 2/3.</summary>
    public bool DismissOrCancel(long id, string via)
    {
        // Claimed like doing it is: one that's being sent can't be called stopped.
        if (!_doing.TryAdd(id, true))
        {
            return false;
        }
        try
        {
            return DismissOnce(id, via);
        }
        finally
        {
            _doing.TryRemove(id, out _);
        }
    }

    private bool DismissOnce(long id, string via)
    {
        var action = Get(id);
        if (action is null || action.Status is not (ActionStatus.Staged or ActionStatus.PendingSend))
        {
            return false;
        }
        var wasPendingSend = action.Status == ActionStatus.PendingSend;
        var now = DateTimeOffset.Now;
        UpdateAction(id, a =>
        {
            a.Status = ActionStatus.Dismissed;
            a.DecidedAt = now;
            a.ResultNote = wasPendingSend ? "Cancelled during 60s window." : "Dismissed.";
        });
        if (wasPendingSend)
        {
            MailOutbox.LogCancelled(options, action);
        }
        DowngradeOnNegativeSignal(action.PatternKey, isUndo: wasPendingSend, now);
        feedback.Record(FeedbackKind.Action, id.ToString(CultureInfo.InvariantCulture),
            wasPendingSend ? FeedbackSignal.Undo : FeedbackSignal.Dismiss, $"{action.PatternKey}: {action.Title}", via);
        return true;
    }

    /// <summary>A message this late (Delta wasn't running) isn't sent by itself any more: what it says may be over.</summary>
    private static readonly TimeSpan TooLate = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Sends the messages whose minute has passed. One the user no longer allows, or whose time was long ago, waits for a tap
    /// instead; that, and one that didn't go, is said where "Sending in 60s" was.
    /// </summary>
    public async Task<int> DispatchDuePendingSendsAsync(DateTimeOffset now, CancellationToken ct, IActionExecutor? overrideExecutor = null)
    {
        List<ProposedAction> due;
        using (var db = LocalDb.Open(options))
        {
            due = [.. db.ProposedActions.AsNoTracking()
                .Where(a => a.Status == ActionStatus.PendingSend && a.ExecuteAt != null && a.ExecuteAt <= now)
                .OrderBy(a => a.ExecuteAt)];
        }
        var dispatched = 0;
        foreach (var action in due)
        {
            if ((now - action.ExecuteAt > TooLate ? "It was due while Delta wasn't running." : MailOutbox.WhyNotAllowed(options, action)) is { } held)
            {
                if (HoldBack(action.Id, held, now))
                {
                    Tell(action, "Not sent: it waits for your tap", held);
                }
                continue;
            }
            var result = await ExecuteAutonomousAsync(action, AutonomyTier.Autonomous, ct, overrideExecutor);
            if (result.Ok)
            {
                dispatched++;
            }
            else if (Get(action.Id)?.Status == ActionStatus.PendingSend && !_doing.ContainsKey(action.Id))
            {
                // Avoid infinite retry loops on failed sends: mark Dismissed with failure note.
                UpdateAction(action.Id, a => { a.Status = ActionStatus.Dismissed; a.DecidedAt = now; a.ResultNote = $"Failed: {result.Message}"; });
                log?.LogWarning("Delayed send action {Id} failed: {Message}", action.Id, result.Message);
                Tell(action, "Not sent", result.Message);
            }
            else if (result.Unsure)
            {
                Tell(action, "It may not have been sent", result.Message);
            }
        }
        return dispatched;

        // The same tag as "Sending in 60s": it takes that one's place.
        void Tell(ProposedAction action, string title, string why) =>
            outbox?.Add(NotificationKind.Nudge, title, $"{action.Title}: {why}", $"delta-send-{action.Id}", subject: $"action:{action.Id}");
    }

    /// <summary>A message about to go by itself waits for a tap after all. False when it's being sent, or was decided.</summary>
    private bool HoldBack(long id, string why, DateTimeOffset now)
    {
        if (!_doing.TryAdd(id, true))
        {
            return false;
        }
        try
        {
            if (Get(id)?.Status != ActionStatus.PendingSend)
            {
                return false;
            }
            UpdateAction(id, a => (a.Status, a.ExecuteAt, a.Created, a.ResultNote) = (ActionStatus.Staged, null, now, why));
            return true;
        }
        finally
        {
            _doing.TryRemove(id, out _);
        }
    }

    /// <summary>
    /// What Delta does about fresh findings, as far as the user lets it (<see cref="AutonomyPolicy"/>): stages the move and
    /// waits for a tap, or does it, saying so (<see cref="AutonomyTier.ActAndNotify"/>) or not
    /// (<see cref="AutonomyTier.Autonomous"/>). One that fails stays staged, with why. Messages always wait.
    /// </summary>
    public async Task<List<ProposedAction>> ForInsightsAsync(IReadOnlyList<StoredInsight> fresh, CancellationToken ct, IActionExecutor? overrideExecutor = null)
    {
        var staged = StageForInsights(fresh);
        foreach (var action in staged.Where(a => IsSafeNonMessaging(a.ActionKind)))
        {
            if (Policy(action.PatternKey).Tier is var tier and (AutonomyTier.ActAndNotify or AutonomyTier.Autonomous))
            {
                await ExecuteAutonomousAsync(action, tier, ct, overrideExecutor);
            }
        }
        return staged;
    }

    /// <summary>
    /// Stages concrete 1-tap actions for fresh actionable Watchtower / Specialist insights (lights left on, unlocked door,
    /// unanswered message drafts, travel time, and bill/pickup reminders), except those the user only wants to hear about.
    /// </summary>
    public List<ProposedAction> StageForInsights(IReadOnlyList<StoredInsight> fresh)
    {
        var staged = new List<ProposedAction>();
        foreach (var insight in fresh)
        {
            if (BuildInsightAction(insight, TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone)) is not { } spec || Policy(spec.PatternKey).Tier == AutonomyTier.Inform)
            {
                continue;
            }
            var action = Stage(spec.Key, spec.PatternKey, spec.Title, spec.Summary, spec.Kind, spec.PayloadJson,
                insightId: insight.Id, undoPayloadJson: spec.UndoPayloadJson);
            staged.Add(action);
        }
        return staged;
    }

    /// <summary>Maps an actionable insight to its default 1-tap <see cref="ProposedAction"/> spec, or null if inform-only.</summary>
    /// <param name="zone">The user's time zone (a calendar block's times are in it).</param>
    public static (string Key, string PatternKey, string Title, string Summary, ActionKind Kind, string PayloadJson, string? UndoPayloadJson)? BuildInsightAction(
        StoredInsight insight, TimeZoneInfo? zone = null)
    {
        var kind = insight.Kind;
        return kind switch
        {
            InsightKind.HomeAwayLights => (
                $"insight:{insight.Id}:lightsOff",
                "ha:lightsOffWhenEmpty",
                "Turn off lights",
                insight.Title,
                ActionKind.HomeControl,
                new JsonObject { ["command"] = "turn off the lights" }.ToJsonString(),
                // Only what was on goes back on. With several, there's no saying so in one command the house is sure to follow.
                OnlyLight(insight.Detail) is { } light ? new JsonObject { ["command"] = $"turn on {light}" }.ToJsonString() : null),

            // "Front door is unlocked", "Garage is open": what to do about it, by the thing's own name. No undo: a button in a
            // notification never unlocks or opens the house.
            InsightKind.HomeOpen when Named(insight.Title, " is unlocked") is { } door => (
                $"insight:{insight.Id}:lockDoor",
                "ha:lockDoor",
                $"Lock {door}",
                insight.Title,
                ActionKind.HomeControl,
                new JsonObject { ["command"] = $"lock {door}" }.ToJsonString(),
                null),

            InsightKind.HomeOpen when Named(insight.Title, " is open") is { } gate => (
                $"insight:{insight.Id}:close",
                "ha:closeWhenOpen",
                $"Close {gate}",
                insight.Title,
                ActionKind.HomeControl,
                new JsonObject { ["command"] = $"close {gate}" }.ToJsonString(),
                null),

            InsightKind.UnansweredText or InsightKind.ColdThread or InsightKind.TheirNeed when !string.IsNullOrWhiteSpace(insight.Person) => (
                $"insight:{insight.Id}:draft",
                $"draft:reply:{insight.Person!.Trim().ToLowerInvariant()}",
                kind == InsightKind.ColdThread ? "Stage Gmail draft" : "Stage reply draft",
                $"Draft a reply to {insight.Person}: {insight.Title}",
                ActionKind.GmailDraft,
                new JsonObject
                {
                    ["person"] = insight.Person,
                    ["channel"] = kind == InsightKind.UnansweredText ? "text" : "email",
                    ["say"] = "",
                    ["context"] = insight.Title,
                }.ToJsonString(),
                null),

            // The drive between two plans, right after the first. (A clash has no time to block.)
            InsightKind.TravelTime when Watchtower.DriveOf(insight) is { } drive => (
                $"insight:{insight.Id}:calBlock",
                "cal:travelBuffer",
                "Add calendar block",
                insight.Title,
                ActionKind.CalendarBlock,
                new JsonObject
                {
                    ["sourceKey"] = $"insight:{insight.Id}",
                    ["title"] = Quarantine.Clip(drive.Title, 80),
                    ["start"] = TimeZoneInfo.ConvertTime(drive.Start, zone ?? TimeZoneInfo.Local).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                    ["durationMinutes"] = drive.Minutes,
                }.ToJsonString(),
                new JsonObject { ["sourceKey"] = $"insight:{insight.Id}" }.ToJsonString()),

            InsightKind.PackagePickup or InsightKind.Money => (
                $"insight:{insight.Id}:todo",
                $"todo:insight:{kind.Name()}",
                kind == InsightKind.Money ? "Add pay reminder" : "Add pickup to list",
                insight.Title,
                ActionKind.TodoAdd,
                new JsonObject
                {
                    ["list"] = "Tasks",
                    ["item"] = Quarantine.Clip(insight.Title, 140),
                }.ToJsonString(),
                null),

            _ => null,
        };

        static string? OnlyLight(string detail) =>
            detail.IndexOf(Watchtower.LightsAsk, StringComparison.Ordinal) is > 0 and var end && !detail[..end].Contains(", ", StringComparison.Ordinal) ? detail[..end] : null;

        static string? Named(string title, string state) =>
            title.EndsWith(state, StringComparison.Ordinal) && title.Length > state.Length ? title[..^state.Length] : null;
    }

    private void RecordApprovalAndMaybeProposeUpgrade(ProposedAction action, DateTimeOffset now)
    {
        AutonomyPolicy policy;
        using (var db = LocalDb.Open(options))
        {
            var row = db.AutonomyPolicies.Find(action.PatternKey);
            if (row is null)
            {
                row = new AutonomyPolicy { PatternKey = action.PatternKey, Tier = AutonomyTier.Stage };
                db.AutonomyPolicies.Add(row);
            }
            if (PlaybookOf(action.PatternKey) is { } playbook)
            {
                // The playbook's own tier is the one there is, and a run counts once: its first step.
                row.Tier = db.Playbooks.Find(playbook)?.Tier ?? row.Tier;
                row.ConsecutiveApprovals += action.Key.StartsWith($"playbook:{playbook}:0:", StringComparison.Ordinal) ? 1 : 0;
            }
            else
            {
                row.ConsecutiveApprovals++;
            }
            row.Updated = now;
            db.SaveChanges();
            policy = row;
        }

        if (!IsSafeNonMessaging(action.ActionKind))
        {
            return;  // Outbound messaging requires explicit allowlist opt-in, never auto-proposed via approval streak.
        }
        if (policy.ConsecutiveApprovals < ApprovalsForUpgrade || policy.TotalUndos > 0)
        {
            return;
        }
        if (policy.UpgradeOfferedAt is { } offered && (now - offered).TotalDays < UpgradeCooldownDays)
        {
            return;
        }
        var nextTier = policy.Tier switch
        {
            AutonomyTier.Stage => AutonomyTier.ActAndNotify,
            AutonomyTier.ActAndNotify => AutonomyTier.Autonomous,
            _ => (AutonomyTier?)null,
        };
        if (nextTier is null || suggestions is null)
        {
            return;
        }

        var desc = nextTier == AutonomyTier.ActAndNotify
            ? $"You've approved \"{action.Title}\" {policy.ConsecutiveApprovals} times in a row. Want me to do this automatically and notify you{(string.IsNullOrWhiteSpace(action.UndoPayloadJson) ? "" : " with an Undo button")}?"
            : $"You've approved \"{action.Title}\" {policy.ConsecutiveApprovals} times without undoing. Want me to handle this automatically?";
        var why = $"Pattern {action.PatternKey}: {policy.ConsecutiveApprovals} consecutive approvals, 0 undos.";
        if (suggestions.AddAutonomyUpgrade(action.PatternKey, policy.Tier, nextTier.Value, action.Title, desc, why) is not null)
        {
            using var db = LocalDb.Open(options);
            if (db.AutonomyPolicies.Find(action.PatternKey) is { } row)
            {
                row.UpgradeOfferedAt = now;
                db.SaveChanges();
            }
        }
    }

    private void DowngradeOnNegativeSignal(string patternKey, bool isUndo, DateTimeOffset now)
    {
        using var db = LocalDb.Open(options);
        var row = db.AutonomyPolicies.Find(patternKey);
        if (row is null)
        {
            row = new AutonomyPolicy { PatternKey = patternKey, Tier = AutonomyTier.Stage };
            db.AutonomyPolicies.Add(row);
        }
        row.ConsecutiveApprovals = 0;
        if (isUndo)
        {
            row.TotalUndos++;
        }
        if (row.Tier > AutonomyTier.Stage)
        {
            row.Tier = AutonomyTier.Stage;
        }
        if (PlaybookOf(patternKey) is { } playbook && db.Playbooks.Find(playbook) is { Tier: > AutonomyTier.Stage } pb)
        {
            pb.Tier = AutonomyTier.Stage;
        }
        row.Updated = now;
        db.SaveChanges();
    }

    private void ExpireStale(DateTimeOffset now)
    {
        var cutoff = now.AddHours(-StaleActionHours);
        using var upkeep = ChangeScope.Upkeep("It waited too long for an answer");
        using var db = LocalDb.Open(options);
        db.ProposedActions
            .Where(a => a.Status == ActionStatus.Staged && a.Created < cutoff)
            .ExecuteUpdate(s => s.SetProperty(x => x.Status, ActionStatus.Expired).SetProperty(x => x.DecidedAt, now));
    }

    private void UpdateAction(long id, Action<ProposedAction> mutate)
    {
        using var db = LocalDb.Open(options);
        if (db.ProposedActions.Find(id) is { } row)
        {
            mutate(row);
            db.SaveChanges();
        }
    }
}

/// <summary>Default <see cref="IActionExecutor"/> executing typed actions against local tools, Gmail drafts, calendar blocks, and outbox.</summary>
public sealed class LocalActionExecutor(Func<DeltaTools> tools, Func<MailOutbox?>? mailOutbox = null, GoogleCalendar? googleCalendar = null,
    ReplyDrafts? replyDrafts = null, Outbox? outbox = null) : IActionExecutor
{
    public async Task<ActionExecutionResult> ExecuteAsync(ProposedAction action, CancellationToken ct)
    {
        var deltaTools = tools();
        var outboxMail = mailOutbox?.Invoke();
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(action.PayloadJson) ? "{}" : action.PayloadJson);
        var p = doc.RootElement;
        string Str(string name) => p.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : "";
        int Int(string name, int fallback) => p.TryGetProperty(name, out var el) && int.TryParse(el.ToString(), CultureInfo.InvariantCulture, out var v) ? v : fallback;

        switch (action.ActionKind)
        {
            case ActionKind.HomeControl:
                var haOut = await deltaTools.RunAsync("homeControl", Dict(("command", Str("command"))), ct);
                return new(!DeltaTools.IsSoftError(haOut), haOut, action.UndoPayloadJson);

            case ActionKind.PhoneAlarm:
                var alarmOut = await deltaTools.RunAsync("setAlarm", Dict(("time", Str("time")), ("label", Str("label"))), ct);
                return new(!DeltaTools.IsSoftError(alarmOut), alarmOut);

            case ActionKind.PhoneSetting:
                var setOut = await deltaTools.RunAsync("phoneSetting", Dict(("setting", Str("setting")), ("value", Str("value"))), ct);
                return new(!DeltaTools.IsSoftError(setOut), setOut);

            case ActionKind.ShoppingAdd:
                var shopInput = new Dictionary<string, JsonElement>
                {
                    ["items"] = JsonSerializer.SerializeToElement(new[] { new { name = Str("name"), quantity = Str("quantity"), store = Str("store") } }),
                };
                var shopOut = await deltaTools.RunAsync("addShopping", shopInput, ct);
                return new(!DeltaTools.IsSoftError(shopOut), shopOut);

            case ActionKind.TodoAdd:
                var todoOut = await deltaTools.RunAsync("addTodo", Dict(("list", Str("list") is { Length: > 0 } l ? l : "Tasks"), ("item", Str("item"))), ct);
                return new(!DeltaTools.IsSoftError(todoOut), todoOut);

            case ActionKind.CalendarBlock:
            {
                var title = Str("title") is { Length: > 0 } t ? t : action.Title;
                var start = DateTime.TryParse(Str("start"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var s) ? s : DateTime.Now.AddHours(1);
                var mins = Math.Clamp(Int("durationMinutes", 30), 5, 480);
                var end = DateTime.TryParse(Str("end"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var e) ? e : start.AddMinutes(mins);
                var sourceKey = Str("sourceKey") is { Length: > 0 } sk ? sk : $"action:{action.Id}";
                if (googleCalendar is { Connected: true })
                {
                    var block = await googleCalendar.UpsertManagedBlockAsync(sourceKey, title, start, end, Str("location"), Str("description"), ct);
                    var undo = new JsonObject { ["sourceKey"] = sourceKey }.ToJsonString();
                    return new(block is not null, block is not null ? $"Added calendar block \"{title}\" ({start:ddd h:mm tt})." : "Failed to create calendar block.", undo);
                }
                var calOut = await deltaTools.RunAsync("createCalendarEvent", Dict(
                    ("summary", title),
                    ("start", start.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)),
                    ("end", end.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))), ct);
                return new(!DeltaTools.IsSoftError(calOut), calOut);
            }

            case ActionKind.GmailDraft:
            {
                var person = Str("person");
                var to = Str("to");
                var subject = Str("subject");
                var body = Str("body");
                var account = Str("account");
                var inReplyTo = Str("inReplyTo");
                if (body.Length == 0 && replyDrafts is not null && person.Length > 0)
                {
                    var drafted = await replyDrafts.DraftAsync(person, Str("say"), Str("channel") is { Length: > 0 } ch ? ch : "email", ct);
                    to = to.Length > 0 ? to : drafted.To;
                    subject = subject.Length > 0 ? subject : drafted.Subject;
                    body = drafted.Text;
                }
                if (outboxMail is not null && to.Length > 0 && body.Length > 0)
                {
                    var saved = await outboxMail.SaveGmailDraftAsync(account, to, subject, body, inReplyTo, ct);
                    return new(saved.Ok, saved.Message);
                }
                return new(body.Length > 0, body.Length > 0 ? $"Drafted reply to {person}: {Quarantine.Clip(body, 140)}" : "Couldn't draft reply (missing recipient or body).");
            }

            case ActionKind.SendEmail:
                if (outboxMail is null)
                {
                    return new(false, "Mail outbox isn't available in this process.");
                }
                var emailRes = await outboxMail.SendEmailAsync(Str("account"), Str("to"), Str("subject"), Str("body"), Str("inReplyTo"),
                    Str("contactName"), Str("ruleKey"), action.Id, ct);
                return new(emailRes.Ok, emailRes.Message, Unsure: emailRes.Unsure);

            case ActionKind.SendText:
                if (outboxMail is null)
                {
                    return new(false, "Message outbox isn't available in this process.");
                }
                var textRes = await outboxMail.SendTextAsync(Str("channel"), Str("to"), Str("body"), Str("contactName"), Str("ruleKey"), action.Id, ct);
                return new(textRes.Ok, textRes.Message, Unsure: textRes.Unsure);

            case ActionKind.Notify:
                outbox?.Add(NotificationKind.Nudge, Str("title") is { Length: > 0 } nt ? nt : action.Title, Str("message") is { Length: > 0 } nm ? nm : action.Summary,
                    $"delta-playbook-{action.Id}");
                return new(true, "Notification sent.");

            default:
                return new(false, $"Unsupported action kind: {action.ActionKind}");
        }
    }

    public async Task<ActionExecutionResult> UndoAsync(ProposedAction action, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(action.UndoPayloadJson))
        {
            return new(false, "This action has no undo step.");
        }
        using var doc = JsonDocument.Parse(action.UndoPayloadJson);
        var p = doc.RootElement;
        string Str(string name) => p.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : "";

        return action.ActionKind switch
        {
            ActionKind.HomeControl => await tools().RunAsync("homeControl", Dict(("command", Str("command"))), ct) is var r
                ? new(!DeltaTools.IsSoftError(r), r) : new(false, "Undo failed."),
            ActionKind.CalendarBlock when googleCalendar is { Connected: true } && Str("sourceKey") is { Length: > 0 } sk =>
                await googleCalendar.RemoveManagedBlockAsync(sk, ct)
                    ? new(true, "Removed Delta calendar block.")
                    : new(false, "Calendar block was already removed or not found."),
            _ => new(false, $"Undo is not supported for {action.ActionKind}."),
        };
    }

    private static Dictionary<string, JsonElement> Dict(params (string Key, string Value)[] pairs) =>
        pairs.Where(x => x.Value.Length > 0).ToDictionary(x => x.Key, x => JsonSerializer.SerializeToElement(x.Value));
}

/// <summary>Background dispatcher that fires due 60-second delayed sends once their Cancel window elapses.</summary>
public sealed class ActionDispatcher(Actions actions, ILogger<ActionDispatcher> log) : Job
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await actions.DispatchDuePendingSendsAsync(DateTimeOffset.Now, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                log.LogWarning(ex, "Action dispatcher tick failed.");
            }
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
        }
    }
}

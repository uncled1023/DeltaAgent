using System.Globalization;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>
/// The outcome log (<see cref="FeedbackEntry"/>, every process's own): what the user did with what Delta produced. Closing or
/// correcting a loop, opening or swiping away a notification, correcting Delta in chat, a tool that
/// failed. Append-only; the learning jobs read it. Nothing here is ever put in a prompt as an
/// instruction.
/// </summary>
public sealed class Feedback(DeltaOptions options, ILogger<Feedback> log)
{
    private const int MaxDetail = 300;

    /// <summary>What a client may report itself (the phone's sync, the website): a notification or an answer's reaction.</summary>
    public static readonly IReadOnlySet<FeedbackKind> ClientKinds = new HashSet<FeedbackKind> { FeedbackKind.Notification, FeedbackKind.Chat };

    /// <summary>The reactions a client may report.</summary>
    public static readonly IReadOnlySet<FeedbackSignal> ClientSignals = new HashSet<FeedbackSignal>
    {
        FeedbackSignal.Opened, FeedbackSignal.Dismissed, FeedbackSignal.Replied, FeedbackSignal.ThumbsUp, FeedbackSignal.ThumbsDown,
    };

    /// <summary>A loop's status as the user set it, and why: undone, reopened, confirmed not theirs, or the status itself.</summary>
    public static FeedbackSignal Signal(LoopStatus status, LoopReason? reason) => (status, reason) switch
    {
        (LoopStatus.Open, LoopReason.Reopened) => FeedbackSignal.Reopened,
        (LoopStatus.Open, _) => FeedbackSignal.Undo,
        (LoopStatus.NotMine, LoopReason.Confirm) => FeedbackSignal.Confirmed,
        (LoopStatus.Done, _) => FeedbackSignal.Done,
        (LoopStatus.WontDo, _) => FeedbackSignal.WontDo,
        (LoopStatus.NotMine, _) => FeedbackSignal.NotMine,
        (LoopStatus.Resolved, _) => FeedbackSignal.Resolved,
        (LoopStatus.Handled, _) => FeedbackSignal.Handled,
        (LoopStatus.Merged, _) => FeedbackSignal.Merged,
        (LoopStatus.Deleted, _) => FeedbackSignal.Deleted,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "a to-do status with no feedback signal"),
    };

    /// <summary>What the user did with something the watchtower noticed.</summary>
    public static FeedbackSignal Signal(InsightAction action) => action switch
    {
        InsightAction.Useful => FeedbackSignal.Useful,
        InsightAction.NotUseful => FeedbackSignal.NotUseful,
        InsightAction.Dismiss => FeedbackSignal.Dismiss,
        InsightAction.Done => FeedbackSignal.Done,
        InsightAction.Mute => FeedbackSignal.Mute,
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, "an insight action with no feedback signal"),
    };

    /// <summary>The notifications that count as shown to the user: what the phone's reactions are about.</summary>
    private static readonly NotificationKind[] Shown = [NotificationKind.Brief, NotificationKind.Nudge, NotificationKind.Review];

    public void Record(FeedbackKind kind, string subject, FeedbackSignal signal, string? detail = null, string? via = null, DateTimeOffset? at = null)
    {
        try
        {
            using var db = LocalDb.Open(options);
            db.Feedback.Add(new FeedbackEntry
            {
                Time = at ?? DateTimeOffset.Now, Kind = kind, Subject = subject, Signal = signal,
                Detail = detail is null ? null : Quarantine.Clip(detail, MaxDetail), Via = via,
            });
            db.SaveChanges();
        }
        catch (DbUpdateException ex)
        {
            // Never let bookkeeping break what the user was doing.
            log.LogWarning("Couldn't record feedback {Kind}/{Signal}: {Message}", kind, signal, ex.Message);
        }
    }

    /// <summary>Newest first.</summary>
    public List<FeedbackEntry> List(int days, FeedbackKind? kind = null, int max = 500)
    {
        var since = DateTimeOffset.Now.AddDays(-days);
        using var db = LocalDb.Open(options);
        return [.. db.Feedback.AsNoTracking().Where(f => f.Time >= since && (kind == null || f.Kind == kind)).OrderByDescending(f => f.Id).Take(max)];
    }

    /// <summary>Counts per kind and signal over the last <paramref name="days"/>.</summary>
    public List<(FeedbackKind Kind, FeedbackSignal Signal, int Count)> Counts(int days)
    {
        var since = DateTimeOffset.Now.AddDays(-days);
        using var db = LocalDb.Open(options);
        return [.. db.Feedback.Where(f => f.Time >= since).GroupBy(f => new { f.Kind, f.Signal }).Select(g => new { g.Key.Kind, g.Key.Signal, Count = g.Count() })
            .AsEnumerable().OrderBy(c => c.Kind.Name(), StringComparer.Ordinal).ThenByDescending(c => c.Count).Select(c => (c.Kind, c.Signal, c.Count))];
    }

    /// <summary>
    /// Delta's notifications from the last <paramref name="days"/> and what the user did with each: acted on, replied,
    /// opened, dismissed, or nothing yet. Only notifications sent since the phone started reporting count as nothing
    /// (older ones simply weren't tracked).
    /// </summary>
    public List<(long Id, DateTimeOffset Created, NotificationKind Kind, string Title, NotificationReaction Reaction)> NotificationReactions(int days)
    {
        var (notices, reactions, reporting) = Notified(days, n => n.Kind != NotificationKind.Command);
        return [.. notices.OrderByDescending(n => n.Id).Select(n => (n.Id, n.Created, n.Kind, n.Title,
            Strongest(reactions[n.Id]) ?? (n.Created >= reporting ? NotificationReaction.None : NotificationReaction.Untracked)))];
    }

    /// <summary>
    /// Every brief, nudge and review since the phone started reporting (and within <paramref name="days"/>), with its tag, how
    /// the user reacted and when they first opened, replied to or acted on it, for tuning delivery.
    /// </summary>
    public List<(long Id, DateTimeOffset Created, string Tag, string Title, NotificationReaction Reaction, DateTimeOffset? OpenedAt)> NotificationEngagement(int days)
    {
        var (notices, reactions, reporting) = Notified(days, n => Shown.Contains(n.Kind));
        return [.. notices.Where(n => n.Created >= reporting).OrderBy(n => n.Id).Select(n => (n.Id, n.Created, n.Tag, n.Title,
            Strongest(reactions[n.Id]) ?? NotificationReaction.None,
            reactions[n.Id].Where(f => f.Signal is FeedbackSignal.Opened or FeedbackSignal.Replied or FeedbackSignal.Acted).Select(f => (DateTimeOffset?)f.Time).Min()))];
    }

    /// <summary>
    /// The notifications since then that <paramref name="which"/> takes, the phone's reactions to each (by its id), and when the
    /// phone started reporting reactions (never: the end of time).
    /// </summary>
    private (List<StoredNotification> Notices, ILookup<long, FeedbackEntry> Reactions, DateTimeOffset Reporting) Notified(int days,
        System.Linq.Expressions.Expression<Func<StoredNotification, bool>> which)
    {
        var since = DateTimeOffset.Now.AddDays(-days);
        using var db = LocalDb.Open(options);
        var notices = db.Notifications.AsNoTracking().Where(n => n.Created >= since).Where(which).ToList();
        var ids = notices.Select(n => n.Id.ToString(CultureInfo.InvariantCulture)).ToList();
        var reactions = db.Feedback.AsNoTracking().Where(f => f.Kind == FeedbackKind.Notification && ids.Contains(f.Subject)).AsEnumerable()
            .ToLookup(f => long.Parse(f.Subject, CultureInfo.InvariantCulture));
        var reporting = db.Feedback.Where(f => f.Kind == FeedbackKind.Notification).Min(f => (DateTimeOffset?)f.Time) ?? DateTimeOffset.MaxValue;
        return (notices, reactions, reporting);
    }

    /// <summary>The strongest of these reactions: acting on it or replying, then opening it, then anything else (swiped away).</summary>
    private static NotificationReaction? Strongest(IEnumerable<FeedbackEntry> reactions) => reactions
        .OrderBy(f => f.Signal is FeedbackSignal.Acted or FeedbackSignal.Replied ? 0 : f.Signal is FeedbackSignal.Opened ? 1 : 2)
        .Select(f => f.Signal switch
        {
            FeedbackSignal.Acted => NotificationReaction.Acted,
            FeedbackSignal.Replied => NotificationReaction.Replied,
            FeedbackSignal.Opened => NotificationReaction.Opened,
            _ => (NotificationReaction?)NotificationReaction.Dismissed,
        }).FirstOrDefault();
}

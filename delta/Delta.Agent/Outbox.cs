using System.Globalization;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>
/// A notification. Message is the plain text (the watch shows only that); Lead and Items are the same
/// content with its structure kept, for the phone to lay out: an opening line, then one entry per thing.
/// Subject is what it's about ("loop:450", several joined by commas, see <see cref="Triage"/>), Actions its buttons.
/// </summary>
public sealed record OutboxItem(long Id, DateTimeOffset Created, NotificationKind Kind, string Title, string Message, string Tag,
    string Lead, IReadOnlyList<NoticeItem> Items, string Subject = "", IReadOnlyList<NoticeAction>? Actions = null);

/// <summary>One thing in a notification: a short title, the specifics, when, and its kind (a brief category: "owe", "schedule"...).</summary>
public sealed record NoticeItem(string Title, string Detail = "", string When = "", string Category = "note");

/// <summary>
/// Notifications Delta wants to show (briefs, nudges). The Delta phone app's background service
/// long-polls GET /api/events and shows them as its own notifications (and the watch mirrors
/// them). Delta owns delivery end to end; no third-party push service involved.
/// </summary>
public sealed class Outbox(DeltaOptions options)
{
    private readonly Lock _gate = new();
    private TaskCompletionSource _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <param name="message">The plain text, for the watch and anything that can't show more.</param>
    /// <param name="lead">With <paramref name="items"/>: the opening line, before them.</param>
    /// <param name="items">The things the message lists, kept apart so the phone can lay them out.</param>
    /// <param name="subject">What it's about (several joined by commas), for its buttons and for counting how often it was swiped away.</param>
    /// <param name="actions">Its buttons (<see cref="Triage"/>).</param>
    public long Add(NotificationKind kind, string title, string message, string tag, string lead = "", IReadOnlyList<NoticeItem>? items = null,
        string subject = "", IReadOnlyList<NoticeAction>? actions = null)
    {
        long id;
        using (var db = LocalDb.Open(options))
        {
            var notice = db.Notifications.Add(new StoredNotification
            {
                Created = DateTimeOffset.Now, Kind = kind, Title = title, Message = message, Tag = tag, Lead = lead, Items = [.. items ?? []],
                Subjects = [.. subject.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)], Actions = [.. actions ?? []],
            }).Entity;
            db.SaveChanges();
            id = notice.Id;
        }
        TaskCompletionSource old;
        lock (_gate)
        {
            old = _signal;
            _signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        old.TrySetResult();  // wake every waiting long-poll
        return id;
    }

    /// <summary>
    /// Items after <paramref name="afterId"/>; if there are none, waits up to <paramref name="wait"/>
    /// for one (long poll). A first call with afterId &lt; 0 just returns the current last id, so a
    /// newly installed app doesn't replay old notifications.
    /// </summary>
    public async Task<(List<OutboxItem> Items, long LastId)> WaitAsync(long afterId, TimeSpan wait, CancellationToken ct)
    {
        if (afterId < 0)
        {
            return ([], LastId());
        }
        var items = After(afterId);
        if (items.Count > 0)
        {
            return (items, items[^1].Id);
        }
        Task signal;
        lock (_gate)
        {
            signal = _signal.Task;
        }
        await Task.WhenAny(signal, Task.Delay(wait, ct));
        items = After(afterId);
        return (items, items.Count > 0 ? items[^1].Id : afterId);
    }

    /// <summary>Everything written since <paramref name="from"/> (at most 200): what a workspace hands to Delta to deliver.</summary>
    public List<OutboxItem> Since(DateTimeOffset from) => Read(q => q.Where(n => n.Created >= from).OrderBy(n => n.Id).Take(200));

    private List<OutboxItem> After(long afterId) => Read(q => q.Where(n => n.Id > afterId).OrderBy(n => n.Id).Take(20));

    private List<OutboxItem> Read(Func<IQueryable<StoredNotification>, IQueryable<StoredNotification>> which)
    {
        using var db = LocalDb.Open(options);
        return [.. which(db.Notifications.AsNoTracking()).AsEnumerable().Select(n => n.ToItem())];
    }

    /// <summary>
    /// How many notifications about this subject the user swiped away (the phone reports it as feedback), counting ones
    /// that were about it among others ("loop:4,loop:7").
    /// </summary>
    public int Dismissed(string subject)
    {
        if (subject.Length == 0)
        {
            return 0;
        }
        using var db = LocalDb.Open(options);
        var about = db.Notifications.Where(n => n.Subjects.Contains(subject)).Select(n => n.Id).AsEnumerable().Select(id => id.ToString(CultureInfo.InvariantCulture)).ToList();
        return db.Feedback.Count(f => f.Kind == FeedbackKind.Notification && f.Signal == FeedbackSignal.Dismissed && about.Contains(f.Subject));
    }

    private long LastId()
    {
        using var db = LocalDb.Open(options);
        return db.Notifications.Max(n => (long?)n.Id) ?? 0;
    }
}

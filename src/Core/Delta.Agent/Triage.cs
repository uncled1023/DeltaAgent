using System.Globalization;
using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>
/// A button on a notification or a review row. <paramref name="Subject"/> is what it acts on ("loop:450", "insight:12",
/// several joined with commas); <paramref name="Opens"/>: the phone opens Delta to finish it (Later: pick a day and time).
/// </summary>
public sealed record NoticeAction(string Id, string Label, string Subject, bool Opens = false);

/// <summary>One row of the evening review: something open, with what can be done about it.</summary>
public sealed record ReviewItem(string Subject, string Title, string Detail, string When, string Category, string Person, string? Link,
    IReadOnlyList<NoticeAction> Actions)
{
    /// <summary>A Sealed workspace's: its sealed card's ref, which the user's devices open to show what it is (stage E).</summary>
    public string? Card { get; init; }
}

/// <summary>
/// What the user can do with something Delta shows them, from a notification's buttons or the evening review: Done, Later
/// (Delta brings it back at the day and time they pick), Not a thing (and Asked it / Drop it for a "next time I talk to"
/// reminder). Also builds the evening review: what's open that's worth a look, each with those choices.
/// </summary>
/// <remarks>
/// On Delta, the review also has the other workspaces' loops and what Open workspaces noticed, each by its global id
/// ("hgc:loop:3") as its subject; acting on one sends the command to the workspace that holds it.
/// </remarks>
public sealed class Triage(Loops loops, Insights insights, Corrections corrections, Feedback feedback, SourceLinks links, Later later,
    Delta.Agent.Compartments.Owners? owners = null, Delta.Agent.Picture.LoopsView? view = null, Delta.Agent.Picture.Others? others = null,
    Delta.Agent.Picture.IItemCommands? commands = null, Actions? actions = null)
{
    public const string Done = "done";
    public const string LaterAction = "later";
    public const string NotAThing = "notAThing";
    public const string Drop = "drop";
    public const string ApproveAction = "approveAction";
    public const string UndoAction = "undoAction";
    public const string CancelSend = "cancelSend";
    public const string DismissAction = "dismissAction";

    /// <summary>The buttons for one loop.</summary>
    public static List<NoticeAction> For(Loop l) => For(l, $"loop:{l.Id}");

    /// <summary>The buttons for a loop named by <paramref name="subject"/> (another workspace's: its global id).</summary>
    public static List<NoticeAction> For(Loop l, string subject)
    {
        if (l.Source == PersonReminders.Source)
        {
            return [new(Done, "Asked it", subject), new(Drop, "Drop it", subject)];
        }
        return [new(Done, l.Direction == Loops.Mine ? "Done" : "Got it", subject), new(LaterAction, "Later…", subject, Opens: true),
            new(NotAThing, "Not a thing", subject)];
    }

    /// <summary>The buttons for something Delta noticed.</summary>
    public static List<NoticeAction> For(StoredInsight i) => ForInsight($"insight:{i.Id}");

    /// <summary>The buttons for something noticed, named by <paramref name="subject"/> (another workspace's: its global id).</summary>
    public static List<NoticeAction> ForInsight(string subject)
    {
        return [new(Done, "Handled", subject), new(LaterAction, "Later…", subject, Opens: true), new(NotAThing, "Not a thing", subject)];
    }

    /// <summary>
    /// Does <paramref name="action"/> to each subject. Later needs <paramref name="until"/> (local "YYYY-MM-DD HH:MM" or ISO). With
    /// the notification's outbox id, the tap is also recorded as the notification's engagement. False if nothing matched.
    /// </summary>
    public bool Act(string subjects, string action, string? until, long? eventId, string via)
    {
        DateTime? when = null;
        if (action == LaterAction)
        {
            if (!DateTime.TryParse(until, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            {
                return false;
            }
            when = parsed;
        }
        var any = false;
        foreach (var subject in subjects.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            any |= ActOn(subject, action, when, via);
        }
        if (any && eventId is > 0)
        {
            feedback.Record(FeedbackKind.Notification, eventId.Value.ToString(CultureInfo.InvariantCulture), FeedbackSignal.Acted, action, via);
        }
        return any;
    }

    private bool ActOn(string subject, string action, DateTime? when, string via)
    {
        // A global id: Delta's own engine's is its local subject; another workspace's goes to it.
        if (Delta.Agent.Picture.ItemId.TryParse(subject, out var gid))
        {
            if (owners?.Held.Contains(gid.Owner) != true)
            {
                return Send(gid, subject, action, when, via);
            }
            subject = $"{gid.Kind}:{gid.Local}";
        }
        var (kind, id) = Parse(subject);
        switch (kind)
        {
            case "loop" when loops.Source(id)?.Loop is { } loop:
                switch (action)
                {
                    case Done:
                        later.Clear(subject);
                        return corrections.ApplyUserStatus(id, LoopStatus.Done, null, via);
                    case Drop:
                        later.Clear(subject);
                        return corrections.ApplyUserStatus(id, LoopStatus.WontDo, null, via);
                    case NotAThing:
                        later.Clear(subject);
                        return corrections.ApplyUserStatus(id, LoopStatus.NotMine, LoopReason.Other, via);
                    case LaterAction when when is { } at:
                        later.Set(subject, at, loop.What);
                        return loops.Snooze(id, WallTime.Of(at));
                }
                return false;
            case "insight" when insights.Get(id) is { } insight:
                switch (action)
                {
                    case Done:
                        later.Clear(subject);
                        return insights.React(id, InsightAction.Done, via);
                    case NotAThing:
                        later.Clear(subject);
                        return insights.React(id, InsightAction.NotUseful, via) && insights.React(id, InsightAction.Dismiss, via);
                    case LaterAction when when is { } at:
                        later.Set(subject, at, insight.Insight.Title);
                        return insights.Snooze(id, at);
                }
                return false;
            case "action" when actions is not null:
                return action switch
                {
                    ApproveAction => actions.ApproveAsync(id, via, CancellationToken.None).GetAwaiter().GetResult().Ok,
                    UndoAction => actions.UndoAsync(id, via, CancellationToken.None).GetAwaiter().GetResult().Ok,
                    CancelSend or DismissAction => actions.DismissOrCancel(id, via),
                    _ => false,
                };
        }
        return false;
    }

    /// <summary>The action on another workspace's item, as a command to it (Later is also kept here, to bring it back).</summary>
    private bool Send(Delta.Agent.Picture.ItemId gid, string subject, string action, DateTime? when, string via)
    {
        if (commands is null)
        {
            return false;
        }
        bool Command(string verb, JsonObject args) => commands.Send(Delta.Agent.Picture.ItemCommand.New(gid, verb, args)).Result.Ok;
        if (action == LaterAction)
        {
            if (when is not { } at || Title(gid) is not { } title || !Command("later", new() { ["until"] = Later.Format(at) }))
            {
                return false;
            }
            later.Set(subject, at, title);
            return true;
        }
        later.Clear(subject);
        return (gid.Kind, action) switch
        {
            (Delta.Agent.Picture.RecordKinds.Loop, Done) => Command("status", new() { ["status"] = LoopStatus.Done.Name(), ["via"] = via }),
            (Delta.Agent.Picture.RecordKinds.Loop, Drop) => Command("status", new() { ["status"] = LoopStatus.WontDo.Name(), ["via"] = via }),
            (Delta.Agent.Picture.RecordKinds.Loop, NotAThing) => Command("status", new() { ["status"] = LoopStatus.NotMine.Name(), ["reason"] = LoopReason.Other.Name(), ["via"] = via }),
            (Delta.Agent.Picture.RecordKinds.Insight, Done) => Command("react", new() { ["action"] = "done", ["via"] = via }),
            (Delta.Agent.Picture.RecordKinds.Insight, NotAThing) => Command("react", new() { ["action"] = InsightAction.NotUseful.Name(), ["via"] = via })
                && Command("react", new() { ["action"] = "dismiss", ["via"] = via }),
            (Delta.Agent.Picture.RecordKinds.Action, ApproveAction) => Command(ApproveAction, new() { ["via"] = via }),
            (Delta.Agent.Picture.RecordKinds.Action, UndoAction) => Command(UndoAction, new() { ["via"] = via }),
            (Delta.Agent.Picture.RecordKinds.Action, CancelSend) => Command(CancelSend, new() { ["via"] = via }),
            (Delta.Agent.Picture.RecordKinds.Action, DismissAction) => Command(DismissAction, new() { ["via"] = via }),
            _ => false,
        };
    }

    /// <summary>Another workspace's open loop or Open workspace's active insight: what to call it (null when it's gone or settled).</summary>
    private string? Title(Delta.Agent.Picture.ItemId gid) => gid.Kind switch
    {
        Delta.Agent.Picture.RecordKinds.Loop => OtherLoop(gid)?.What,
        Delta.Agent.Picture.RecordKinds.Insight => others?.Insights().FirstOrDefault(i => i.Gid == gid) is { Insight: not null } i ? i.Insight.Insight.Title : null,
        _ => null,
    };

    private Loop? OtherLoop(Delta.Agent.Picture.ItemId gid) => view?.Others(null).FirstOrDefault(x => x.Gid == gid) is { Loop: not null } x ? x.Loop : null;

    /// <summary>The subject's buttons, if it's still open (a loop done meanwhile has none).</summary>
    public List<NoticeAction>? ActionsFor(string subject)
    {
        if (Delta.Agent.Picture.ItemId.TryParse(subject, out var gid))
        {
            if (owners?.Held.Contains(gid.Owner) != true)
            {
                return gid.Kind == Delta.Agent.Picture.RecordKinds.Loop && OtherLoop(gid) is { } l ? For(l, subject)
                    : gid.Kind == Delta.Agent.Picture.RecordKinds.Insight && Title(gid) is not null ? ForInsight(subject) : null;
            }
            subject = $"{gid.Kind}:{gid.Local}";
        }
        var (kind, id) = Parse(subject);
        return kind switch
        {
            "loop" when loops.Source(id)?.Loop is { Status: LoopStatus.Open } l => For(l),
            "insight" when insights.Get(id) is { Status: InsightStatus.Active } i => For(i),
            _ => null,
        };
    }

    private static (string Kind, long Id) Parse(string subject)
    {
        var colon = subject.IndexOf(':');
        return colon > 0 && long.TryParse(subject[(colon + 1)..], CultureInfo.InvariantCulture, out var id) ? (subject[..colon], id) : ("", 0);
    }

    /// <summary>The most rows the evening review lists.</summary>
    public const int MaxReview = 15;

    /// <summary>
    /// The evening review: things you owe that are overdue, due today or tomorrow, or new since yesterday; people who missed
    /// a day they promised (up to two weeks ago); and what Delta noticed that's still open. Snoozed ones wait for their time.
    /// </summary>
    public List<ReviewItem> Review(DateTime today)
    {
        var day = DateOnly.FromDateTime(today);
        var since = DateTimeOffset.Now.AddDays(-1);
        var rows = new List<(int Rank, ReviewItem Item)>();
        // Delta's own engine's loops by their local subject; the other workspaces' by global id (no link: their source stays there).
        var all = loops.List().Select(l => (Loop: l, Subject: $"loop:{l.Id}", Link: links.For(l)))
            .Concat((view?.Others(null) ?? []).Select(x => (x.Loop, Subject: x.Gid.ToString(), Link: (string?)null)));
        var cards = view?.Cards() ?? [];
        var before = rows.Count;
        foreach (var (l, subject, link) in all)
        {
            if (l.Source == PersonReminders.Source)
            {
                continue;  // they come up when you're in touch with the person
            }
            var (next, isDeadline) = l.Next(day);
            DateTime? due = next?.ToDateTime(TimeOnly.MinValue);
            var word = isDeadline ? "deadline" : "due";
            if (l.Direction == Loops.Mine)
            {
                var (rank, when) = due switch
                {
                    { } x when x < today => (0, $"overdue since {x:MMM d}"),
                    { } x when x == today => (1, $"{word} today"),
                    { } x when x == today.AddDays(1) => (2, $"{word} tomorrow"),
                    _ when l.Since >= since => (3, "new today"),
                    _ => (-1, ""),
                };
                if (rank >= 0)
                {
                    rows.Add((rank, new ReviewItem(subject, l.What, l.Person.Length > 0 ? $"For {l.Person}" : "", when, "owe", l.Person, link, For(l, subject))));
                }
            }
            else if (due is { } x && x < today && (today - x).Days <= 14)
            {
                rows.Add((4, new ReviewItem(subject, l.What, $"{(l.Person.Length > 0 ? l.Person : "They")} said by {x:ddd MMM d}", "follow up?", "waiting", l.Person,
                    link, For(l, subject))));
            }
        }
        // A Sealed workspace's: "Something in Work" here, what it is on the device.
        for (var k = before; k < rows.Count; k++)
        {
            if (cards.GetValueOrDefault(rows[k].Item.Subject) is { } card)
            {
                rows[k] = (rows[k].Rank, rows[k].Item with { Card = card });
            }
        }
        foreach (var i in insights.Active().Where(i => i.Insight.Severity is InsightSeverity.Urgent or InsightSeverity.Soon).Take(6))
        {
            rows.Add((5, new ReviewItem($"insight:{i.Id}", i.Insight.Title, i.Insight.Detail, i.Insight.When ?? "", "note", i.Insight.Person ?? "",
                i.Insight.Link, For(i))));
        }
        foreach (var (i, gid) in (others?.Insights() ?? []).Where(i => i.Insight.Insight.Severity is InsightSeverity.Urgent or InsightSeverity.Soon).Take(6))
        {
            rows.Add((5, new ReviewItem(gid.ToString(), i.Insight.Title, i.Insight.Detail, i.Insight.When ?? "", "note", i.Insight.Person ?? "",
                i.Insight.Link, ForInsight(gid.ToString()))));
        }
        return [.. rows.OrderBy(r => r.Rank).Take(MaxReview).Select(r => r.Item)];
    }
}

/// <summary>
/// "Later…": things the user put off to a day and time they picked. Hidden until then (the loop or insight is snoozed), then
/// Delta brings each back as a reminder (<see cref="Proactive"/>), once. One per subject.
/// </summary>
public sealed class Later(DeltaOptions options)
{
    /// <summary>Local time as snoozes compare: "YYYY-MM-DDTHH:MM" (a bare day sorts before its times).</summary>
    public static string Format(DateTime local) => local.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture);

    public void Set(string subject, DateTime until, string title)
    {
        using var db = LocalDb.Open(options);
        var item = db.LaterItems.Find(subject) ?? db.LaterItems.Add(new LaterItem { Subject = subject }).Entity;
        (item.Until, item.Title, item.Created) = (WallTime.Of(until), title, DateTimeOffset.Now);
        db.SaveChanges();
    }

    public void Clear(string subject)
    {
        using var db = LocalDb.Open(options);
        db.LaterItems.Where(i => i.Subject == subject).ExecuteDelete();
    }

    /// <summary>The ones whose time has come (local <paramref name="now"/>).</summary>
    public List<(string Subject, DateTime Until, string Title)> Due(DateTime now)
    {
        using var db = LocalDb.Open(options);
        return [.. db.LaterItems.AsNoTracking().AsEnumerable().Where(i => i.Until.At <= now).OrderBy(i => i.Until.At)
            .Select(i => (i.Subject, i.Until.At, i.Title))];
    }
}

using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>How a notification is shown, and whether it is one.</summary>
[JsonConverter(typeof(CamelCaseEnum<NotificationKind>))]
public enum NotificationKind
{
    /// <summary>The morning or evening brief.</summary>
    Brief,

    /// <summary>An interruption, within the caps: the phone's alerting channel, mirrored to the watch.</summary>
    Nudge,

    /// <summary>What can't wait, handed by a workspace to Delta to show at once.</summary>
    Interrupt,

    /// <summary>The evening review.</summary>
    Review,

    /// <summary>An answer to something the user did: the phone's quiet channel.</summary>
    Note,

    /// <summary>A system note (a bridge down, a voice that isn't the user's): quiet.</summary>
    Alert,

    /// <summary>How retraining "Hey Delta" went: quiet, and the phone fetches the new model.</summary>
    Wakeword,

    /// <summary>Not shown: Delta asks the phone to do something (<see cref="PhoneCommands"/>).</summary>
    Command,
}

/// <summary>A notification as kept (<see cref="Outbox"/>, every process's own); <see cref="OutboxItem"/> is what's sent.</summary>
[Index(nameof(Created))]
public sealed class StoredNotification
{
    public long Id { get; set; }

    public DateTimeOffset Created { get; set; }

    public NotificationKind Kind { get; set; }

    public required string Title { get; set; }

    /// <summary>The plain text, for the watch and anything that can't show more.</summary>
    public required string Message { get; set; }

    /// <summary>What the phone replaces a notification by: a later one with the same tag takes its place.</summary>
    public string Tag { get; set; } = "";

    /// <summary>With <see cref="Items"/>: the opening line, before them.</summary>
    public string Lead { get; set; } = "";

    /// <summary>The things the message lists, kept apart so the phone can lay them out.</summary>
    public List<NoticeItem> Items { get; set; } = [];

    /// <summary>What it's about ("loop:4"), for its buttons and for counting how often it was swiped away.</summary>
    public List<string> Subjects { get; set; } = [];

    /// <summary>Its buttons (<see cref="Triage"/>).</summary>
    public List<NoticeAction> Actions { get; set; } = [];

    public OutboxItem ToItem() => new(Id, Created, Kind, Title, Message, Tag, Lead, Items, string.Join(",", Subjects), Actions);
}

/// <summary>What a reaction is about.</summary>
[JsonConverter(typeof(CamelCaseEnum<FeedbackKind>))]
public enum FeedbackKind
{
    Loop,
    Notification,
    Chat,
    Tool,

    /// <summary>Something the watchtower noticed.</summary>
    Insight,

    /// <summary>Something Delta proposed to learn.</summary>
    Suggestion,

    /// <summary>A proactive action staged, executed, undone, or cancelled (<see cref="Actions"/>).</summary>
    Action,

    /// <summary>Something Delta changed that the user put back from History (<see cref="ChangeLog"/>).</summary>
    Change,
}

/// <summary>What the user did, or what happened: one word for every kind of reaction.</summary>
[JsonConverter(typeof(CamelCaseEnum<FeedbackSignal>))]
public enum FeedbackSignal
{
    // A loop's status as the user set it (LoopStatus by name), and what else they did with it.
    Open,
    Done,
    WontDo,
    NotMine,
    Resolved,
    Handled,
    Merged,
    Reopened,

    /// <summary>Back open: what they did undone.</summary>
    Undo,

    /// <summary>Not theirs, and confirmed so.</summary>
    Confirmed,
    Deleted,
    Edited,

    // What they did with something the watchtower noticed (InsightAction by name).
    Useful,
    NotUseful,
    Dismiss,
    Mute,

    // What they did with something Delta proposed to learn.
    Kept,
    AutoKept,
    TurnedDown,
    Removed,

    // What they did with a notification.
    Opened,
    Dismissed,
    Replied,

    /// <summary>One of its buttons.</summary>
    Acted,

    // What they said in chat.
    Correction,
    ThumbsUp,
    ThumbsDown,

    /// <summary>A reply hit its token or tool-round limit.</summary>
    Cutoff,

    /// <summary>A tool that failed with an exception.</summary>
    Error,

    /// <summary>A tool returned an operational error, unconfigured, or unavailable message.</summary>
    SoftError,
}

/// <summary>What became of a notification: the strongest reaction to it, none, or sent before the phone reported reactions.</summary>
[JsonConverter(typeof(CamelCaseEnum<NotificationReaction>))]
public enum NotificationReaction
{
    Acted,
    Replied,
    Opened,
    Dismissed,
    None,
    Untracked,
}

/// <summary>One reaction or outcome Delta can learn from (<see cref="Feedback"/>, every process's own).</summary>
[Index(nameof(Kind), nameof(Subject))]
[Index(nameof(Time))]
public sealed class FeedbackEntry
{
    public long Id { get; set; }

    public DateTimeOffset Time { get; set; }

    public FeedbackKind Kind { get; set; }

    /// <summary>Which one: a loop or outbox id, a message id, a tool name, an insight's key.</summary>
    public required string Subject { get; set; }

    public FeedbackSignal Signal { get; set; }

    /// <summary>A reason or a short note (clipped).</summary>
    public string? Detail { get; set; }

    /// <summary>Where it came from: app, sync, phone, chat, web, review…</summary>
    public string? Via { get; set; }
}

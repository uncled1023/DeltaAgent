namespace Delta.Agent;

/// <summary>
/// Links back to where something came from, for the app to open in the right app: Gmail
/// (mail.google.com links the Gmail app takes), the conversation in Messages or Messenger,
/// the app that took a voicemail ("app:&lt;package&gt;"), the calendar at an event's time
/// (content://com.android.calendar/time/&lt;ms&gt;), or a Delta screen ("delta://trips").
/// </summary>
public sealed class SourceLinks(DeltaOptions options, Texts texts, Delta.Agent.Picture.Others? others = null)
{
    /// <summary>Gmail: the thread (X-GM-THRID in hex, what Gmail's own URLs use) when known, else a search by Message-ID.</summary>
    public string? Gmail(string account, string? threadId, string? messageId)
    {
        // Delta's own account, else a workspace's Gmail mailbox (as its emails in the picture say).
        var address = options.MailAccounts.FirstOrDefault(a => a.Name == account) is { } mailAccount
            ? mailAccount.IsGmail ? mailAccount.Address : null
            : others?.Mailbox(account);
        if (address is null)
        {
            return null;
        }
        // The thread (X-GM-THRID in hex, what Gmail's own URLs use). The phone opens it in the Gmail
        // app through Gmail's conversation deep link, which needs the thread id: without one there's
        // no link (a search or the inbox isn't "open the email").
        var user = Uri.EscapeDataString(address);
        _ = messageId;
        return ulong.TryParse(threadId, out var thread) ? $"https://mail.google.com/mail/u/{user}/#all/{thread:x}" : null;
    }

    /// <summary>
    /// A link from another workspace's item, as Delta's devices open it: one of its notes (<c>delta://notes/12</c>) is that
    /// workspace's (<c>delta://notes/12/hgc</c>), opened there; anything else is as it is.
    /// </summary>
    public static string? InWorkspace(string? link, string owner) =>
        link is { } l && l.StartsWith("delta://notes/", StringComparison.Ordinal) && !l["delta://notes/".Length..].Contains('/')
            ? $"{l}/{Uri.EscapeDataString(owner)}" : link;

    /// <summary>The Gmail inbox (the first Gmail account).</summary>
    public string? GmailInbox() => options.MailAccounts.FirstOrDefault(a => a.IsGmail) is { } a
        ? $"https://mail.google.com/mail/u/{Uri.EscapeDataString(a.Address)}/#inbox" : null;

    /// <summary>Your conversation with this person (or a new text to them).</summary>
    public string? Person(string name)
    {
        try
        {
            return texts.LinkForPerson(name);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Where a booking came from: its email, the calendar on its day, the conversation or voicemail.</summary>
    public string? For(Booking b)
    {
        if (b.Theirs is not null)
        {
            return null;  // where it came from is its owner's
        }
        try
        {
            return b.Source switch
            {
                BookingSource.Calendar => b.StartsAt is { } at ? Calendar(at, b.Title) : null,
                BookingSource.Workspace => null,  // a Sealed workspace's: nothing to open here
                BookingSource.Text or BookingSource.Voicemail => texts.LinkFor(b.MessageId, b.Source == BookingSource.Text ? b.ThreadId : b.Provider),
                _ => Gmail(b.Account, b.ThreadId, b.MessageId),
            };
        }
        catch (Exception)
        {
            return null;  // a link is a nicety
        }
    }

    public string? For(TriagedEmail e) => Gmail(e.Account, e.ThreadId, e.MessageId);

    /// <summary>The source of an open loop: its email, conversation or voicemail; a person reminder opens your texts with them.</summary>
    public string? For(Loop l)
    {
        try
        {
            if (Captures.IdOf(l.SourceRef) is { } capture)
            {
                return $"delta://notes/{capture}";  // something the user saved: its page in Delta
            }
            return l.Source switch
            {
                LoopSource.Email or LoopSource.EmailSent or LoopSource.Meeting => Gmail(l.Account, l.ThreadId, l.SourceRef),
                LoopSource.Text or LoopSource.Voicemail => texts.LinkFor(l.SourceRef, l.Source == LoopSource.Text ? l.Context : l.Person),
                PersonReminders.Source => texts.LinkForPerson(l.Person),
                _ => null,
            };
        }
        catch (Exception)
        {
            return null;  // a link is a nicety; never fail a list over one
        }
    }

    /// <summary>The calendar app at that moment (the event shows there; HA doesn't give Google's event id).</summary>
    /// <summary>The calendar at this time; with the event's title the phone opens that event itself.</summary>
    public static string Calendar(DateTimeOffset when, string? title = null) =>
        $"content://com.android.calendar/time/{when.ToUnixTimeMilliseconds()}" + (title is { Length: > 0 } t ? $"?title={Uri.EscapeDataString(t)}" : "");
}

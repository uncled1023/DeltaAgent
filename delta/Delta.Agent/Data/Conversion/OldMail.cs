using System.Globalization;

namespace Delta.Agent.Data.Conversion;

/// <summary>
/// The mail area's old tables (an engine's): the triaged emails, how far each folder was read, what the user sent, the mail
/// rules' bookkeeping, and the money and delivery notices read from mail.
/// </summary>
internal static class OldMail
{
    /// <summary>
    /// An email as triage kept it. Columns added over time are worked out as their additions did for rows from before them:
    /// the person from the sender's name, the meeting flag from the sender and subject, the label from "needs a reply" in the
    /// last month.
    /// </summary>
    public static StoredEmail Email(OldRow r)
    {
        var fromName = r.TextOrNull("from_name") ?? "";
        var fromAddress = r.TextOrNull("from_address") ?? "";
        var subject = r.TextOrNull("subject") ?? "";
        var date = r.Instant("date");
        var needsReply = r.Bool("needs_reply");
        return new StoredEmail
        {
            Account = r.Text("account"), UidValidity = r.Long("uid_validity"), Uid = r.Long("uid"), ThreadId = r.TextOrNull("thread_id") ?? "",
            Date = date, FromName = fromName, FromAddress = fromAddress, Known = r.Bool("known"), Subject = subject, Bulk = r.Bool("bulk"),
            NeedsReply = needsReply, Urgency = r.EnumOrNull<EmailUrgency>("urgency") ?? EmailUrgency.Normal, Summary = r.TextOrNull("summary") ?? "",
            Commitment = r.TextOrNull("commitment"), Due = r.DateOrNull("due"), Deadline = r.Has("deadline") ? r.DateOrNull("deadline") : null,
            Itinerary = r.Bool("itinerary"), Replied = r.Bool("replied"),
            MessageId = (r.Has("message_id") ? r.TextOrNull("message_id") : null) ?? "",
            SubjectNorm = (r.Has("subject_norm") ? r.TextOrNull("subject_norm") : null) ?? MailTriage.NormalizeSubject(subject),
            Labeled = r.Has("labeled") ? r.Bool("labeled") : needsReply && date >= DateTimeOffset.Now.AddDays(-31),
            Person = (r.Has("person") ? r.TextOrNull("person") : null) ?? MailTriage.PersonName(fromName, fromAddress, null),
            Refs = (r.Has("refs") ? r.TextOrNull("refs") : null) ?? "",
            Meeting = (r.Has("meeting") ? r.LongOrNull("meeting") : null) is { } meeting ? meeting != 0 : MailTriage.IsMeetingNotes(fromAddress, fromName, subject),
            MeetingDone = r.Has("meeting_done") && r.Bool("meeting_done"),
            Addressed = r.Has("addressed") ? r.EnumOrNull<Addressee>("addressed") : null,
        };
    }

    public static MailFolderState Folder(OldRow r) => new()
    {
        Account = r.Text("account"), Folder = r.Enum<MailFolder>("folder"), UidValidity = r.Long("uid_validity"), LastUid = r.Long("last_uid"),
    };

    /// <summary>The rules' key-value bookkeeping, as one row: "rules" (the version checked) and "tried" (the day, as 20261202).</summary>
    public static IEnumerable<MailState> State(IReadOnlyList<OldRow> rows)
    {
        var values = rows.ToDictionary(r => r.Text("key"), r => r.Long("value"));
        foreach (var key in values.Keys.Where(k => k is not ("rules" or "tried")))
        {
            throw new ConversionException("mail_rules", "key", $"not one Delta kept: {key}");
        }
        if (values.Count == 0)
        {
            yield break;
        }
        DateOnly? tried = null;
        if (values.TryGetValue("tried", out var day))
        {
            tried = DateOnly.TryParseExact(day.ToString(CultureInfo.InvariantCulture), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                ? d : throw new ConversionException("mail_rules", "value", $"not a day: {day}");
        }
        yield return new MailState { RulesChecked = checked((int)values.GetValueOrDefault("rules")), RecheckTried = tried };
    }

    public static SentMessage Sent(OldRow r) => new()
    {
        Id = r.Long("id"), Account = r.Text("account"), MessageId = r.Text("message_id"), Date = r.Instant("date"),
        Refs = r.TextOrNull("refs") ?? "", Recipients = r.TextOrNull("recipients") ?? "", SubjectNorm = r.TextOrNull("subject_norm") ?? "",
    };

    public static MailNotice Notice(OldRow r) => new(r.Text("message_id"), r.Text("account"), r.Instant("received"), r.Text("sender"), r.Text("domain"),
        r.Text("subject"), r.Enum<NoticeKind>("kind"), r.Text("service"), r.Text("amount"), r.DateOrNull("date"), r.Bool("action_needed"),
        r.Text("summary"), r.Text("thread_id"), r.Has("payee") ? r.Text("payee") : "")
    {
        ReadAt = r.Instant("read_at"),
        Version = r.Has("version") ? r.Int("version") : 1,
    };
}

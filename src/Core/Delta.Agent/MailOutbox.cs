using System.Net;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Data;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;
using MimeKit;

namespace Delta.Agent;

/// <summary>Explicit opt-in allowlist entry for autonomous outbound messaging (<see cref="EngineDb.SendAllowlist"/>, Open workspaces only).</summary>
[Microsoft.EntityFrameworkCore.Index(nameof(ContactName), nameof(Channel), nameof(RuleKey))]
[Logged("sendRule", "Who Delta may message", nameof(ContactName))]
public sealed class SendAllowlist
{
    public long Id { get; set; }

    public required string ContactName { get; set; }

    /// <summary>"email" or "text".</summary>
    public required string Channel { get; set; }

    /// <summary>Destination email address, phone number, or bridge conversation id.</summary>
    public string Recipient { get; set; } = "";

    /// <summary>Specific rule/context key (e.g. "flightDelay", "quickAck"). Autonomous send is ONLY permitted for matching rules.</summary>
    public required string RuleKey { get; set; }

    public int MaxPerDay { get; set; } = 3;

    public bool Enabled { get; set; } = true;

    public DateTimeOffset Created { get; set; }
}

/// <summary>Audit log of drafts saved and outbound messages sent/cancelled (<see cref="EngineDb.OutboundMessages"/>).</summary>
[Microsoft.EntityFrameworkCore.Index(nameof(SentAt))]
[Logged("sentMessage", "Message sent", nameof(ContactName), Fixed = "A message that's been sent can't be taken back.")]
public sealed class OutboundMessageLog
{
    public long Id { get; set; }

    public DateTimeOffset SentAt { get; set; }

    public required string Channel { get; set; }

    public required string Recipient { get; set; }

    public string ContactName { get; set; } = "";

    public string RuleKey { get; set; } = "";

    public string Subject { get; set; } = "";

    public string BodyPreview { get; set; } = "";

    /// <summary>"draft", "sent", "cancelled", "failed", or "unsure" (it may have gone: whoever sends it didn't answer).</summary>
    public required string Status { get; set; }

    public long? ActionId { get; set; }
}

/// <summary>Result of a draft/send/queue operation.</summary>
/// <param name="Unsure">Not <paramref name="Ok"/>, but it may have gone all the same.</param>
public sealed record OutboxResult(bool Ok, string Message, long? ActionId = null, bool Unsure = false);

/// <summary>
/// Safe outbound messaging &amp; real Gmail Drafts:
/// <list type="bullet">
/// <item><b>Stage A (IMAP Drafts):</b> <see cref="SaveGmailDraftAsync"/> appends RFC-5322 MIME drafts directly to
/// <c>[Gmail]/Drafts</c> preserving <c>In-Reply-To</c>/<c>References</c> threading (reusing existing app passwords).</item>
/// <item><b>Stage B (1-Tap Send):</b> SMTP email send and <c>MessageBridge</c> <c>POST /send</c> text send—strictly
/// disabled in Sealed workspaces (<see cref="DeltaOptions.IsOpenWorkspace"/>).</item>
/// <item><b>Stage C (Guardrailed Autonomous Send):</b> Requires Open workspace + explicit <see cref="SendAllowlist"/> entry
/// for <c>(contact, channel, ruleKey)</c> + daily cap + mandatory <b>60-second Cancel notification window</b>.</item>
/// </list>
/// </summary>
public sealed class MailOutbox(DeltaOptions options, Actions actions, Outbox outbox, IHttpClientFactory? httpFactory = null,
    PhoneCommands? phoneCommands = null, ILogger<MailOutbox>? log = null)
{
    public static readonly TimeSpan CancelWindow = TimeSpan.FromSeconds(60);

    // ---- allowlist management -------------------------------------------------------------------------------

    public SendAllowlist Allow(string contactName, string channel, string recipient, string ruleKey, int maxPerDay = 3)
    {
        EnsureOpenWorkspace("configuring autonomous send allowlists");
        var normalizedChannel = channel.Trim().ToLowerInvariant();
        if (normalizedChannel is not ("email" or "text"))
        {
            throw new ArgumentException("channel must be 'email' or 'text'");
        }
        using var db = EngineDb.Open(options);
        var existing = db.SendAllowlist.FirstOrDefault(a =>
            a.ContactName == contactName.Trim() && a.Channel == normalizedChannel && a.RuleKey == ruleKey.Trim());
        if (existing is not null)
        {
            existing.Recipient = recipient.Trim();
            existing.MaxPerDay = Math.Clamp(maxPerDay, 1, 20);
            existing.Enabled = true;
            db.SaveChanges();
            return existing;
        }
        var row = new SendAllowlist
        {
            ContactName = contactName.Trim(),
            Channel = normalizedChannel,
            Recipient = recipient.Trim(),
            RuleKey = ruleKey.Trim(),
            MaxPerDay = Math.Clamp(maxPerDay, 1, 20),
            Enabled = true,
            Created = DateTimeOffset.Now,
        };
        db.SendAllowlist.Add(row);
        db.SaveChanges();
        return row;
    }

    public List<SendAllowlist> Allowlist()
    {
        if (!options.Engine)
        {
            return [];
        }
        using var db = EngineDb.Open(options);
        return [.. db.SendAllowlist.AsNoTracking().OrderBy(a => a.ContactName).ThenBy(a => a.RuleKey)];
    }

    /// <summary>Changes one that's allowed: off for now, how many a day, or where it goes.</summary>
    public bool ChangeAllowed(long id, bool? enabled, int? maxPerDay, string? recipient)
    {
        if (!options.Engine)
        {
            return false;
        }
        using var db = EngineDb.Open(options);
        if (db.SendAllowlist.Find(id) is not { } row)
        {
            return false;
        }
        row.Enabled = enabled ?? row.Enabled;
        row.MaxPerDay = maxPerDay is { } max ? Math.Clamp(max, 1, 20) : row.MaxPerDay;
        row.Recipient = recipient?.Trim() is { Length: > 0 } to ? to : row.Recipient;
        db.SaveChanges();
        return true;
    }

    public bool RemoveAllowed(long id)
    {
        if (!options.Engine)
        {
            return false;
        }
        using var db = EngineDb.Open(options);
        return db.SendAllowlist.Where(a => a.Id == id).ExecuteDelete() == 1;
    }

    public List<OutboundMessageLog> RecentLog(int max = 50)
    {
        if (!options.Engine)
        {
            return [];
        }
        using var db = EngineDb.Open(options);
        return [.. db.OutboundMessages.AsNoTracking().OrderByDescending(m => m.Id).Take(max)];
    }

    // ---- Stage A: RFC-5322 MIME + IMAP APPEND to [Gmail]/Drafts ---------------------------------------------

    /// <summary>Builds a properly threaded RFC-5322 MIME message preserving <c>In-Reply-To</c>, <c>References</c>, and <c>Re:</c> subject.</summary>
    public static MimeMessage BuildMimeMessage(string fromName, string fromAddress, string toAddress, string subject, string body,
        string? inReplyTo = null, string? references = null)
    {
        var msg = new MimeMessage();
        msg.From.Add(new MailboxAddress(fromName, fromAddress));
        msg.To.Add(MailboxAddress.Parse(toAddress));
        msg.Date = DateTimeOffset.Now;
        var cleanSubject = subject.Trim();
        if (!string.IsNullOrWhiteSpace(inReplyTo) && cleanSubject.Length > 0 && !cleanSubject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase))
        {
            cleanSubject = "Re: " + cleanSubject;
        }
        msg.Subject = cleanSubject;
        if (!string.IsNullOrWhiteSpace(inReplyTo))
        {
            var id = inReplyTo.Trim().Trim('<', '>');
            msg.InReplyTo = id;
            if (!string.IsNullOrWhiteSpace(references))
            {
                foreach (var r in references.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    msg.References.Add(r.Trim('<', '>'));
                }
            }
            if (!msg.References.Contains(id))
            {
                msg.References.Add(id);
            }
        }
        msg.Body = new TextPart("plain") { Text = body };
        return msg;
    }

    /// <summary>Appends a MIME draft directly to Gmail's <c>[Gmail]/Drafts</c> folder via IMAP using existing app passwords.</summary>
    public async Task<OutboxResult> SaveGmailDraftAsync(string accountName, string toAddress, string subject, string body,
        string? inReplyTo = null, CancellationToken ct = default, string? references = null)
    {
        if (options.DryRunTools)
        {
            return new(true, $"[dry-run] Would save Gmail draft to {toAddress}: {subject}");
        }
        var account = ResolveAccount(accountName);
        if (account is null)
        {
            return new(false, "No mail account configured to save a draft.");
        }
        var password = options.ReadSecret(account.PasswordFile);
        if (password is null)
        {
            return new(false, $"Missing mail app password ({account.PasswordFile}).");
        }

        var mime = BuildMimeMessage(options.You.Name, account.Address, toAddress, subject, body, inReplyTo, references);
        try
        {
            using var client = new ImapClient();
            await client.ConnectAsync(account.ImapHost, account.ImapPort, SecureSocketOptions.SslOnConnect, ct);
            await client.AuthenticateAsync(account.Address, password, ct);
            var drafts = client.GetFolder(SpecialFolder.Drafts)
                ?? (account.IsGmail ? await client.GetFolderAsync("[Gmail]/Drafts", ct) : null)
                ?? throw new InvalidOperationException("Couldn't locate Drafts folder on IMAP server.");
            await drafts.OpenAsync(FolderAccess.ReadWrite, ct);
            await drafts.AppendAsync(mime, MessageFlags.Draft, ct);
            await client.DisconnectAsync(true, ct);
            LogOutbound("email", toAddress, "", "draft", mime.Subject ?? "", body, "draft", null);
            log?.LogInformation("Saved IMAP draft to {To} ({Subject}) on {Account}.", toAddress, mime.Subject, account.Name);
            return new(true, $"Saved draft to {toAddress} in Gmail Drafts.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.LogWarning(ex, "Saving IMAP draft to {To} failed.", toAddress);
            return new(false, $"Failed to save Gmail draft: {ex.Message}");
        }
    }

    // ---- Stage B: 1-Tap Outbound Send (Open workspaces only) ------------------------------------------------

    /// <summary>Sends an email via SMTP STARTTLS reusing the existing mail app password. Strictly Open-only.</summary>
    public async Task<OutboxResult> SendEmailAsync(string accountName, string toAddress, string subject, string body,
        string? inReplyTo = null, string contactName = "", string ruleKey = "", long? actionId = null, CancellationToken ct = default)
    {
        EnsureOpenWorkspace("sending email");
        if (options.DryRunTools)
        {
            LogOutbound("email", toAddress, contactName, ruleKey, subject, body, "sent", actionId);
            return new(true, $"[dry-run] Sent email to {toAddress}: {subject}", actionId);
        }
        var account = ResolveAccount(accountName);
        if (account is null)
        {
            return new(false, "No mail account configured.");
        }
        var password = options.ReadSecret(account.PasswordFile);
        if (password is null)
        {
            return new(false, $"Missing mail app password ({account.PasswordFile}).");
        }

        var mime = BuildMimeMessage(options.You.Name, account.Address, toAddress, subject, body, inReplyTo);
        var (smtpHost, smtpPort) = SmtpEndpoint(account);
        var sending = false;
        try
        {
            using var smtp = new SmtpClient();
            await smtp.ConnectAsync(smtpHost, smtpPort, SecureSocketOptions.StartTls, ct);
            await smtp.AuthenticateAsync(account.Address, password, ct);
            sending = true;
            await smtp.SendAsync(mime, ct);
            try
            {
                await smtp.DisconnectAsync(true, ct);
            }
            catch (Exception ex)
            {
                log?.LogDebug(ex, "Saying goodbye to {Host} failed; the email was taken.", smtpHost);
            }
            LogOutbound("email", toAddress, contactName, ruleKey, mime.Subject ?? "", body, "sent", actionId);
            log?.LogInformation("Sent email to {To} ({Subject}).", toAddress, mime.Subject);
            return new(true, $"Sent email to {toAddress}.", actionId);
        }
        catch (Exception ex) when (sending || ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Refused (SmtpCommandException) is sure. Anything else once it was being handed over isn't.
            var unsure = sending && ex is not SmtpCommandException;
            log?.LogWarning(ex, "SMTP send to {To} failed.", toAddress);
            LogOutbound("email", toAddress, contactName, ruleKey, mime.Subject ?? "", body, unsure ? "unsure" : "failed", actionId);
            if (unsure)
            {
                return new(false, $"{MayHaveGone} The mail server didn't confirm it.", actionId, true);
            }
            return new(false, $"Failed to send email: {ex.Message}", actionId);
        }
    }

    /// <summary>Sends a text via MessageBridge (<c>POST /send</c>), with Android <see cref="PhoneCommands"/> fallback. Strictly Open-only.</summary>
    public async Task<OutboxResult> SendTextAsync(string bridgeChannel, string to, string body,
        string contactName = "", string ruleKey = "", long? actionId = null, CancellationToken ct = default)
    {
        EnsureOpenWorkspace("sending text messages");
        if (string.IsNullOrWhiteSpace(to) || string.IsNullOrWhiteSpace(body))
        {
            return new(false, "Recipient and message body are required.");
        }
        if (options.DryRunTools)
        {
            LogOutbound("text", to, contactName, ruleKey, "", body, "sent", actionId);
            return new(true, $"[dry-run] Sent text to {to}.", actionId);
        }

        var channel = string.IsNullOrWhiteSpace(bridgeChannel) ? "gmessages" : bridgeChannel.Trim().ToLowerInvariant();
        if (httpFactory is not null && ReadBridgeKey() is { } key)
        {
            try
            {
                var client = httpFactory.CreateClient("bridge");
                using var req = new HttpRequestMessage(HttpMethod.Post, "send")
                {
                    Content = JsonContent.Create(new { channel, to, text = body }),
                };
                req.Headers.Add("X-Bridge-Key", key);
                using var resp = await client.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode)
                {
                    LogOutbound("text", to, contactName, ruleKey, "", body, "sent", actionId);
                    return new(true, $"Sent message to {(contactName.Length > 0 ? contactName : to)}.", actionId);
                }
                var err = await resp.Content.ReadAsStringAsync(ct);
                log?.LogWarning("MessageBridge /send returned {Status}: {Body}", resp.StatusCode, err);
                if (resp.StatusCode == HttpStatusCode.GatewayTimeout)
                {
                    LogOutbound("text", to, contactName, ruleKey, "", body, "unsure", actionId);
                    return new(false, $"{MayHaveGone} The message bridge ran out of time.", actionId, true);
                }
            }
            // Handed over with no answer: it may have gone, so the phone isn't asked to send it as well.
            catch (Exception ex) when (ex is not HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError })
            {
                log?.LogWarning(ex, "MessageBridge /send didn't answer.");
                LogOutbound("text", to, contactName, ruleKey, "", body, "unsure", actionId);
                return new(false, $"{MayHaveGone} The message bridge didn't answer.", actionId, true);
            }
            catch (HttpRequestException ex)
            {
                log?.LogWarning(ex, "MessageBridge /send failed; checking phone fallback.");
            }
        }

        if (phoneCommands is { Connected: true })
        {
            var res = await phoneCommands.RunAsync("sendSms", new JsonObject { ["to"] = to, ["body"] = body }, ct);
            if (res is null)
            {
                LogOutbound("text", to, contactName, ruleKey, "", body, "unsure", actionId);
                return new(false, $"{MayHaveGone} The phone didn't answer.", actionId, true);
            }
            if (res.Ok)
            {
                LogOutbound("text", to, contactName, ruleKey, "", body, "sent", actionId);
                return new(true, $"Sent SMS via phone to {(contactName.Length > 0 ? contactName : to)}.", actionId);
            }
        }

        LogOutbound("text", to, contactName, ruleKey, "", body, "failed", actionId);
        return new(false, "Message bridge isn't connected and phone SMS fallback isn't available.", actionId);
    }

    private const string MayHaveGone = "It may have been sent: check before sending it again.";

    /// <summary>
    /// Why a queued message may no longer go by itself (null: it may): who it's to was turned off or removed since, or its
    /// playbook was turned off, deleted, or asks first now.
    /// </summary>
    internal static string? WhyNotAllowed(DeltaOptions options, ProposedAction action)
    {
        if (Actions.IsSafeNonMessaging(action.ActionKind) || !options.Engine)
        {
            return null;
        }
        var p = PlaybookForm.Parse(action.PayloadJson);
        var (to, rule) = (PlaybookForm.Text(p, "to"), PlaybookForm.Text(p, "ruleKey"));
        var channel = action.ActionKind == ActionKind.SendEmail ? "email" : "text";
        using var db = EngineDb.Open(options);
        if (!db.SendAllowlist.AsNoTracking().AsEnumerable().Any(a => a.Enabled && a.Channel.Equals(channel, StringComparison.OrdinalIgnoreCase)
            && a.RuleKey.Equals(rule, StringComparison.OrdinalIgnoreCase) && (a.Recipient.Length == 0 || a.Recipient.Equals(to, StringComparison.OrdinalIgnoreCase))))
        {
            return "You turned that off under Sending.";
        }
        return Actions.PlaybookOf(rule) is { } id && db.Playbooks.Find(id) is not { Enabled: true, Removed: false, Tier: AutonomyTier.Autonomous }
            ? "Its playbook is off, or asks first now." : null;
    }

    // ---- Stage C: Guardrailed Autonomous Send with 60-Second Cancel Window ----------------------------------

    /// <summary>
    /// Queues an autonomous outbound message ONLY if:
    /// 1) This is an Open workspace (never Sealed),
    /// 2) An enabled <see cref="SendAllowlist"/> entry explicitly matches <c>(contactName/recipient, channel, ruleKey)</c>,
    /// 3) That person's messages for that rule today, with those about to go, are under <see cref="SendAllowlist.MaxPerDay"/>.
    /// Queues into <see cref="ProposedAction"/> with <see cref="ActionStatus.PendingSend"/> and <c>ExecuteAt = now + 60s</c>,
    /// pushing an immediate high-priority notification with <c>[Send now]</c> and <c>[Cancel]</c> buttons.
    /// </summary>
    /// <param name="part">Which of a run's messages it is: two to one person are two.</param>
    public OutboxResult QueueAutonomousSend(string contactName, string channel, string recipient, string ruleKey,
        string subject, string body, string account = "", DateTimeOffset? now = null, int part = 0)
    {
        if (!options.IsOpenWorkspace)
        {
            return new(false, "Autonomous outbound messaging is disabled in Sealed workspaces.");
        }
        if (!options.Engine)
        {
            return new(false, "Autonomous outbound messaging requires a workspace engine.");
        }

        var currentTime = now ?? DateTimeOffset.Now;
        var normChannel = channel.Trim().ToLowerInvariant();
        if (normChannel is not ("email" or "text"))
        {
            return new(false, "Channel must be 'email' or 'text'.");
        }

        SendAllowlist? allowed;
        int sentToday;
        using (var db = EngineDb.Open(options))
        {
            allowed = db.SendAllowlist.AsNoTracking().AsEnumerable().FirstOrDefault(a =>
                a.Enabled
                && a.Channel.Equals(normChannel, StringComparison.OrdinalIgnoreCase)
                && a.RuleKey.Equals(ruleKey, StringComparison.OrdinalIgnoreCase)
                && (a.ContactName.Equals(contactName, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(recipient) && a.Recipient.Equals(recipient, StringComparison.OrdinalIgnoreCase))));

            var dayStart = new DateTimeOffset(currentTime.Date, currentTime.Offset);
            var pattern = allowed is null ? "" : Pattern(allowed);
            sentToday = allowed is null ? 0 : db.OutboundMessages.AsNoTracking()
                .Where(m => m.SentAt >= dayStart && m.Status == "sent" && m.Channel == normChannel && m.RuleKey == ruleKey).AsEnumerable()
                .Count(m => m.ContactName.Equals(allowed.ContactName, StringComparison.OrdinalIgnoreCase) || m.Recipient.Equals(allowed.Recipient, StringComparison.OrdinalIgnoreCase))
                // and what's in its minute, being sent, or may have gone
                + db.ProposedActions.Count(a => a.PatternKey == pattern
                    && (a.Status == ActionStatus.PendingSend || (a.Status == ActionStatus.Unsure && a.Created >= dayStart)));
        }

        if (allowed is null)
        {
            return new(false, $"Not allowlisted: {contactName} ({normChannel}, rule '{ruleKey}').");
        }
        if (sentToday >= allowed.MaxPerDay)
        {
            return new(false, $"Daily send limit ({allowed.MaxPerDay}) reached for {allowed.ContactName} ({ruleKey}).");
        }

        // Only where the user allowed: a name that matches never sends to another address.
        if (!string.IsNullOrWhiteSpace(recipient) && allowed.Recipient.Length > 0 && !allowed.Recipient.Equals(recipient.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return new(false, $"{allowed.ContactName} is allowed at {allowed.Recipient}, not {recipient.Trim()}.");
        }
        var dest = string.IsNullOrWhiteSpace(recipient) ? allowed.Recipient : recipient.Trim();
        var executeAt = currentTime.Add(CancelWindow);
        var kind = normChannel == "email" ? ActionKind.SendEmail : ActionKind.SendText;
        var payload = new JsonObject
        {
            ["account"] = account,
            ["channel"] = normChannel == "text" ? "gmessages" : "email",
            ["to"] = dest,
            ["subject"] = subject,
            ["body"] = body,
            ["contactName"] = allowed.ContactName,
            ["ruleKey"] = ruleKey,
        }.ToJsonString();

        var action = actions.Stage(
            key: $"send:{normChannel}:{allowed.ContactName.ToLowerInvariant()}:{ruleKey}:{currentTime:yyyyMMddHHmmss}:{part}",
            patternKey: Pattern(allowed),
            title: $"Send to {allowed.ContactName}",
            summary: Quarantine.Clip(body, 140),
            kind: kind,
            payloadJson: payload,
            executeAt: executeAt,
            at: currentTime);

        var subjectTag = $"action:{action.Id}";
        outbox.Add(NotificationKind.Interrupt,
            $"Sending to {allowed.ContactName} in {(int)CancelWindow.TotalSeconds}s",
            $"\"{Quarantine.Clip(body, 160)}\"",
            $"delta-send-{action.Id}",
            subject: subjectTag,
            actions:
            [
                new NoticeAction(Triage.ApproveAction, "Send now", subjectTag),
                new NoticeAction(Triage.CancelSend, "Cancel", subjectTag),
            ]);

        return new(true, $"Queued to send to {allowed.ContactName} in {(int)CancelWindow.TotalSeconds}s (action #{action.Id}; tap Cancel to abort).", action.Id);

        string Pattern(SendAllowlist a) => $"send:{normChannel}:{a.ContactName.ToLowerInvariant()}:{ruleKey}";
    }

    public static (string Host, int Port) SmtpEndpoint(MailAccountOptions account)
    {
        if (account.IsGmail)
        {
            return ("smtp.gmail.com", 587);
        }
        var host = account.ImapHost.StartsWith("imap.", StringComparison.OrdinalIgnoreCase)
            ? "smtp." + account.ImapHost[5..]
            : account.ImapHost;
        return (host, 587);
    }

    private void EnsureOpenWorkspace(string operation)
    {
        if (!options.IsOpenWorkspace)
        {
            throw new InvalidOperationException($"Refused {operation}: outbound messaging is strictly disabled in Sealed workspaces.");
        }
    }

    private MailAccountOptions? ResolveAccount(string name) =>
        string.IsNullOrWhiteSpace(name)
            ? options.MailAccounts.FirstOrDefault()
            : options.MailAccounts.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
                || a.Address.Equals(name, StringComparison.OrdinalIgnoreCase))
              ?? options.MailAccounts.FirstOrDefault();

    private string? ReadBridgeKey()
    {
        var dir = options.BridgeDirectory is { Length: > 0 } b ? b : options.DataPath("bridge");
        var path = Path.Combine(dir, "bridge-key.txt");
        return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
    }

    /// <summary>A message stopped in its minute: the log says it was about to go, and didn't.</summary>
    internal static void LogCancelled(DeltaOptions options, ProposedAction action)
    {
        var p = PlaybookForm.Parse(action.PayloadJson);
        LogOutbound(options, action.ActionKind == ActionKind.SendEmail ? "email" : "text", PlaybookForm.Text(p, "to"), PlaybookForm.Text(p, "contactName"),
            PlaybookForm.Text(p, "ruleKey"), PlaybookForm.Text(p, "subject"), PlaybookForm.Text(p, "body"), "cancelled", action.Id);
    }

    private void LogOutbound(string channel, string recipient, string contactName, string ruleKey, string subject, string body,
        string status, long? actionId) => LogOutbound(options, channel, recipient, contactName, ruleKey, subject, body, status, actionId);

    private static void LogOutbound(DeltaOptions options, string channel, string recipient, string contactName, string ruleKey, string subject,
        string body, string status, long? actionId)
    {
        if (!options.Engine)
        {
            return;
        }
        using var db = EngineDb.Open(options);
        db.OutboundMessages.Add(new OutboundMessageLog
        {
            SentAt = DateTimeOffset.Now,
            Channel = channel,
            Recipient = recipient,
            ContactName = contactName,
            RuleKey = ruleKey,
            Subject = Quarantine.Clip(subject, 200),
            BodyPreview = Quarantine.Clip(body, 200),
            Status = status,
            ActionId = actionId,
        });
        db.SaveChanges();
    }
}

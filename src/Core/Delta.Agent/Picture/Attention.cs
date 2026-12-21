using System.Text.Json.Nodes;
using Delta.Agent.Compartments;
using Delta.Agent.Data;

namespace Delta.Agent.Picture;

/// <summary>
/// A workspace's notifications, as candidates (docs/orchestrator.md, "Attention"): what its engine would have shown, as
/// insight records with kind "notify". It never shows them itself; Delta decides. Registered only in a workspace's process.
/// </summary>
public sealed class OutboxProjector(Owners owners, Outbox outbox, RecordShape shape) : IProjector
{
    public static readonly TimeSpan Keep = TimeSpan.FromDays(2);

    public string Kind => RecordKinds.Insight;

    public string Name => "notify";

    public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct)
    {
        var list = new List<PictureRecord>();
        foreach (var item in outbox.Since(DateTimeOffset.Now - Keep))
        {
            var about = About(item.Subject);
            var structure = new JsonObject
            {
                ["key"] = $"notify:{item.Id}",
                ["kind"] = "notify",
                ["channel"] = item.Kind.Name(),
                ["created"] = item.Created.ToString("o"),
                // What it's about (its findings' or loops' global ids), for the push's buttons.
                ["about"] = about,
            };
            var content = new JsonObject
            {
                ["title"] = item.Title,
                ["detail"] = item.Message,
                ["tag"] = item.Tag,
                ["lead"] = item.Lead,
            };
            // Its buttons (Asked it, Drop it): which ones as structure, their words as content (a Sealed one's go without them,
            // and Delta uses its own words for them).
            var actions = about is null ? [] : (item.Actions ?? []).Where(a => Attention.Actions.Contains(a.Id)).DistinctBy(a => a.Id).ToList();
            if (actions.Count > 0)
            {
                structure["actions"] = new JsonArray([.. actions.Select(a => (JsonNode)a.Id)]);
                content["actions"] = new JsonObject(actions.Select(a => KeyValuePair.Create(a.Id, (JsonNode?)a.Label)));
            }
            list.Add(shape.Make(ItemId.Of(owners.Self, RecordKinds.Insight, $"notify-{item.Id}"), structure, content));
        }
        return Task.FromResult<IReadOnlyList<PictureRecord>?>(list);
    }

    /// <summary>
    /// What a notification is about, as global ids: its own findings and loops, named by global id or as this engine names them
    /// ("loop:12,loop:13"). Null unless every part is one of its own.
    /// </summary>
    public string? About(string subject)
    {
        var parts = subject.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var ids = new List<string>();
        foreach (var part in parts)
        {
            if (ItemId.TryParse(part, out var gid))
            {
                if (gid.Owner != owners.Self || gid.Kind is not (RecordKinds.Loop or RecordKinds.Insight or RecordKinds.Action))
                {
                    return null;
                }
                ids.Add(gid.ToString());
            }
            else if (part.Split(':') is [var kind and (RecordKinds.Loop or RecordKinds.Insight or RecordKinds.Action), var local] && long.TryParse(local, out _))
            {
                ids.Add(ItemId.Of(owners.Self, kind, local).ToString());
            }
            else
            {
                return null;
            }
        }
        return ids.Count == 0 ? null : string.Join(",", ids);
    }
}

/// <summary>Interrupting the user: Delta's caps, quiet hours and mutes decide (<see cref="Proactive"/>). False: not now.</summary>
public interface IInterrupter
{
    Task<bool> TryNudgeAsync(string title, string message, string tag, CancellationToken ct, string? kind = null, string subject = "",
        IReadOnlyList<NoticeAction>? actions = null);

    /// <summary>What can't wait (a flight leaving soon changed): no daily budget, no quiet hours; mutes and swipes still count.</summary>
    void InterruptNow(string title, string message, string tag, string subject = "", IReadOnlyList<NoticeAction>? actions = null);
}

/// <summary>
/// Delta's side of attention for what workspaces hand it (docs/orchestrator.md): only Delta notifies. A workspace's
/// notification candidate is shown once, as the kind it asked for; one that would interrupt goes through the same caps,
/// quiet hours and mutes as Delta's own, and waits (up to 12 hours) when they say not now. A Sealed workspace's candidate
/// has no plain text: its title is its sealed card's ref (<c>[[work:card-…]]</c>), which the phone opens and shows (on the
/// watch only where that workspace's content may be spoken); otherwise it says only that the workspace has something.
/// </summary>
public sealed class Attention : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromHours(12);

    private readonly DeltaOptions _options;
    private readonly PictureStore _picture;
    private readonly Outbox _outbox;
    private readonly IInterrupter _proactive;
    private readonly Owners _owners;
    private readonly ILogger<Attention> _log;

    public Attention(DeltaOptions options, PictureStore picture, Outbox outbox, IInterrupter proactive, Owners owners, ILogger<Attention> log)
    {
        _options = options;
        _picture = picture;
        _outbox = outbox;
        _proactive = proactive;
        _owners = owners;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PassAsync(DateTimeOffset.Now, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _log.LogWarning(ex, "Delivering workspaces' notifications failed; trying again shortly.");
            }
            await Task.Delay(Every, stoppingToken);
        }
    }

    /// <summary>One round over the candidates not yet handled. Returns how many were shown.</summary>
    public async Task<int> PassAsync(DateTimeOffset now, CancellationToken ct)
    {
        var shown = 0;
        // What Delta's own engine found it shows itself; these are what workspaces hand it.
        foreach (var r in _picture.RecordsFromOthers(RecordKinds.Insight, _owners.Self))
        {
            if ((string?)r.Structure["kind"] != "notify" || Done(r.Id.ToString()))
            {
                continue;
            }
            var created = DateTimeOffset.TryParse((string?)r.Structure["created"], out var c) ? c : now;
            if (now - created > GiveUpAfter)
            {
                Mark(r.Id.ToString(), now, AttentionHow.TooOld);
                continue;
            }
            // As much as the user lets this workspace interrupt (Settings → Workspaces → Attention).
            var channel = Cap((string?)r.Structure["channel"] ?? "note", _options.WorkspaceAttention.GetValueOrDefault(r.Owner));
            var title = (string?)r.Content?["title"] ?? (r.Card is { } card ? $"[[{card}]]" : $"{Name(r.Owner)} has something for you");
            var detail = (string?)r.Content?["detail"] ?? (r.Card is not null ? $"In {Name(r.Owner)}." : "Open it in the app.");
            var tag = $"ws-{r.Owner}-{(string?)r.Content?["tag"] ?? r.Id.Local}";
            var id = r.Id.ToString();
            // What it's about, when it names that workspace's findings or loops: the push carries its buttons (those it asked
            // for, "Asked it" and "Drop it" for a reminder about someone; else Handled, Later, Not a thing), which act there.
            var about = About(r);
            var subject = about ?? id;
            var actions = about is null ? null : ActionsFor(r, about);
            if (channel == "interrupt")
            {
                // Soon (a flight leaving within hours changed, a leak): it can't wait for the morning or tomorrow's budget.
                _proactive.InterruptNow(title, detail, tag, subject, actions);
                Mark(id, now, AttentionHow.Interrupted);
            }
            else if (channel == "nudge")
            {
                // Delta's caps decide; false means "not now" (quiet hours, today's budget): try again next round.
                if (!await _proactive.TryNudgeAsync(title, detail, tag, ct, kind: $"workspace:{r.Owner}", subject: subject, actions: actions))
                {
                    continue;
                }
                Mark(id, now, AttentionHow.Nudged);
            }
            else
            {
                var kind = EnumText.Parse<NotificationKind>(channel) ?? NotificationKind.Note;
                _outbox.Add(kind, title, detail, tag, subject: subject, actions: actions);
                Mark(id, now, AttentionHow.Posted, kind);
            }
            shown++;
        }
        return shown;
    }

    /// <summary>The buttons a workspace's notification may ask for: each acts on its items there (<see cref="Triage.Act"/>).</summary>
    public static readonly IReadOnlySet<string> Actions =
        new HashSet<string>([Triage.Done, Triage.LaterAction, Triage.NotAThing, Triage.Drop,
            Triage.ApproveAction, Triage.UndoAction, Triage.CancelSend, Triage.DismissAction], StringComparer.Ordinal);

    /// <summary>What a candidate is about: global ids of its own workspace's findings, loops, and actions, each; null unless all are.</summary>
    private static string? About(PictureRecord r)
    {
        if ((string?)r.Structure["about"] is not { Length: > 0 } named)
        {
            return null;
        }
        var ids = new List<string>();
        foreach (var part in named.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!ItemId.TryParse(part, out var gid) || gid.Owner != r.Owner || gid.Kind is not (RecordKinds.Loop or RecordKinds.Insight or RecordKinds.Action))
            {
                return null;
            }
            ids.Add(gid.ToString());
        }
        return ids.Count == 0 ? null : string.Join(",", ids);
    }

    /// <summary>
    /// The buttons for a candidate about <paramref name="about"/>: those it asked for (in its words when it's Open, short), else
    /// a finding's (Handled, Later, Not a thing) or a loop's (Done, Later, Not a thing).
    /// </summary>
    private static List<NoticeAction> ActionsFor(PictureRecord r, string about)
    {
        var asked = (r.Structure["actions"] as JsonArray ?? []).Select(n => (string?)n).OfType<string>().Where(Actions.Contains).Distinct().ToList();
        if (asked.Count == 0)
        {
            return about.Contains($":{RecordKinds.Insight}:", StringComparison.Ordinal) && !about.Contains($":{RecordKinds.Loop}:", StringComparison.Ordinal)
                ? Triage.ForInsight(about)
                : [new(Triage.Done, "Done", about), new(Triage.LaterAction, "Later…", about, Opens: true), new(Triage.NotAThing, "Not a thing", about)];
        }
        return [.. asked.Select(a => new NoticeAction(a, (string?)r.Content?["actions"]?[a] is { Length: > 0 and <= 24 } words ? words : a switch
        {
            Triage.Done => "Done",
            Triage.LaterAction => "Later…",
            Triage.NotAThing => "Not a thing",
            Triage.ApproveAction => "Run",
            Triage.UndoAction => "Undo",
            Triage.CancelSend => "Cancel",
            Triage.DismissAction => "Dismiss",
            _ => "Drop it",
        }, about, Opens: a == Triage.LaterAction))];
    }

    /// <summary>A channel no louder than the workspace may be: "nudge" makes an interrupt a nudge, "quiet" makes both a note.</summary>
    public static string Cap(string channel, string? level) => (channel, level) switch
    {
        ("interrupt", "nudge") => "nudge",
        ("interrupt" or "nudge", "quiet") => "note",
        _ => channel,
    };

    private static string Name(string owner) => owner.Length == 0 ? "A workspace" : char.ToUpperInvariant(owner[0]) + owner[1..];

    private bool Done(string id)
    {
        using var db = PictureDb.Open(_options);
        return db.AttentionDone.Any(a => a.Id == id);
    }

    private void Mark(string id, DateTimeOffset at, AttentionHow how, NotificationKind? postedAs = null)
    {
        using var db = PictureDb.Open(_options);
        if (db.AttentionDone.Find(id) is null)
        {
            db.AttentionDone.Add(new AttentionDone { Id = id, At = at, How = how, PostedAs = postedAs });
            db.SaveChanges();
        }
    }

}

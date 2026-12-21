using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>What fires a <see cref="Playbook"/>.</summary>
[JsonConverter(typeof(CamelCaseEnum<PlaybookTriggerKind>))]
public enum PlaybookTriggerKind
{
    /// <summary>Time of day + days of week (upgrading <see cref="Routine"/>).</summary>
    Schedule,

    /// <summary>Home presence transitions (<c>nobodyHomeFor</c>, <c>arrivedHome</c>, <c>leftHome</c>).</summary>
    Presence,

    /// <summary>Home Assistant entity state + duration (e.g., door unlocked for 15m).</summary>
    HomeState,

    /// <summary>Flight delay or cancellation threshold.</summary>
    FlightChange,

    /// <summary>Before a matching calendar event (title contains + lead minutes).</summary>
    BeforeEvent,

    /// <summary>When a specific Watchtower or Specialist <see cref="InsightKind"/> fires.</summary>
    InsightKind,
}

/// <summary>One typed action step inside a <see cref="Playbook"/>.</summary>
public sealed record PlaybookStep(ActionKind Kind, string Title, JsonObject Payload, JsonObject? UndoPayload = null);

/// <summary>Optional guard conditions for when a <see cref="Playbook"/> may run.</summary>
public sealed record PlaybookConditions(bool RespectQuietHours = true, string[]? Days = null, bool AtHomeOnly = false);

/// <summary>An event-driven or scheduled playbook (<see cref="LocalDb.Playbooks"/>). Works in both Open and Sealed workspaces.</summary>
[Logged("playbook", "Playbook", nameof(Name), Quiet = [nameof(LastTriggered)])]
public sealed class Playbook
{
    public long Id { get; set; }

    public required string Name { get; set; }

    public string Description { get; set; } = "";

    public bool Enabled { get; set; } = true;

    public PlaybookTriggerKind TriggerKind { get; set; }

    public string TriggerConfigJson { get; set; } = "{}";

    public string ConditionsJson { get; set; } = "{}";

    public string StepsJson { get; set; } = "[]";

    public AutonomyTier Tier { get; set; } = AutonomyTier.Stage;

    public int CooldownMinutes { get; set; } = 60;

    public DateTimeOffset Created { get; set; }

    public DateTimeOffset? LastTriggered { get; set; }

    public bool Removed { get; set; }

    public List<PlaybookStep> Steps()
    {
        try
        {
            return JsonSerializer.Deserialize<List<PlaybookStep>>(StepsJson, JsonSerializerOptions.Web) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public PlaybookConditions Conditions()
    {
        try
        {
            return JsonSerializer.Deserialize<PlaybookConditions>(ConditionsJson, JsonSerializerOptions.Web) ?? new PlaybookConditions();
        }
        catch (JsonException)
        {
            return new PlaybookConditions();
        }
    }
}

/// <summary>Audit log of a <see cref="Playbook"/> execution (<see cref="LocalDb.PlaybookRuns"/>).</summary>
[Microsoft.EntityFrameworkCore.Index(nameof(PlaybookId), nameof(TriggeredAt))]
public sealed class PlaybookRun
{
    public long Id { get; set; }

    public long PlaybookId { get; set; }

    public DateTimeOffset TriggeredAt { get; set; }

    public string TriggerDetail { get; set; } = "";

    public string Status { get; set; } = "done";

    public string Result { get; set; } = "";
}

/// <summary>
/// Event-driven Playbook store &amp; evaluator. Upgrades scheduled <see cref="Routines"/> with presence, home-state, flight,
/// calendar-before, and insight triggers, multi-step typed actions, cooldowns, and per-playbook autonomy tiers.
/// Works identically in both Open and Sealed workspaces; outbound messaging steps (<see cref="ActionKind.SendEmail"/> /
/// <see cref="ActionKind.SendText"/>) are strictly refused in Sealed workspaces.
/// </summary>
public sealed class Playbooks(DeltaOptions options, Actions actions, MailOutbox? mailOutbox = null, ILogger<Playbooks>? log = null)
{
    public Playbook Create(string name, string description, PlaybookTriggerKind triggerKind, string triggerConfigJson,
        IReadOnlyList<PlaybookStep> steps, AutonomyTier tier = AutonomyTier.Stage, PlaybookConditions? conditions = null, int cooldownMinutes = 60)
    {
        var row = new Playbook
        {
            Name = name.Trim(),
            Description = description.Trim(),
            Enabled = true,
            TriggerKind = triggerKind,
            TriggerConfigJson = string.IsNullOrWhiteSpace(triggerConfigJson) ? "{}" : triggerConfigJson,
            ConditionsJson = JsonSerializer.Serialize(conditions ?? new PlaybookConditions(), JsonSerializerOptions.Web),
            StepsJson = JsonSerializer.Serialize(steps, JsonSerializerOptions.Web),
            Tier = tier,
            CooldownMinutes = Math.Clamp(cooldownMinutes, 1, 10080),
            Created = DateTimeOffset.Now,
        };
        using var db = LocalDb.Open(options);
        db.Playbooks.Add(row);
        db.SaveChanges();
        return row;
    }

    public List<Playbook> All(bool includeDisabled = false)
    {
        using var db = LocalDb.Open(options);
        return [.. db.Playbooks.AsNoTracking()
            .Where(p => !p.Removed && (includeDisabled || p.Enabled))
            .OrderBy(p => p.Name)];
    }

    public Playbook? Get(long id)
    {
        using var db = LocalDb.Open(options);
        return db.Playbooks.AsNoTracking().FirstOrDefault(p => p.Id == id && !p.Removed);
    }

    public bool Update(long id, string? name = null, string? description = null, bool? enabled = null, AutonomyTier? tier = null,
        string? triggerConfigJson = null, IReadOnlyList<PlaybookStep>? steps = null, int? cooldownMinutes = null)
    {
        using var db = LocalDb.Open(options);
        if (db.Playbooks.FirstOrDefault(p => p.Id == id && !p.Removed) is not { } row)
        {
            return false;
        }
        if (name is { Length: > 0 })
        {
            row.Name = name.Trim();
        }
        if (description is not null)
        {
            row.Description = description.Trim();
        }
        if (enabled is { } e)
        {
            row.Enabled = e;
        }
        if (tier is { } t)
        {
            row.Tier = t;
        }
        if (triggerConfigJson is { Length: > 0 })
        {
            row.TriggerConfigJson = triggerConfigJson;
        }
        if (steps is not null)
        {
            row.StepsJson = JsonSerializer.Serialize(steps, JsonSerializerOptions.Web);
        }
        if (cooldownMinutes is { } cd)
        {
            row.CooldownMinutes = Math.Clamp(cd, 1, 10080);
        }
        db.SaveChanges();
        return true;
    }

    public bool Delete(long id)
    {
        using var db = LocalDb.Open(options);
        return db.Playbooks.Where(p => p.Id == id && !p.Removed).ExecuteUpdate(s => s.SetProperty(p => p.Removed, true)) == 1;
    }

    public List<PlaybookRun> RecentRuns(long? playbookId = null, int max = 30)
    {
        using var db = LocalDb.Open(options);
        return [.. db.PlaybookRuns.AsNoTracking()
            .Where(r => playbookId == null || r.PlaybookId == playbookId)
            .OrderByDescending(r => r.Id)
            .Take(max)];
    }

    /// <summary>Checks cooldown, quiet hours, and day-of-week conditions for <paramref name="playbook"/>.</summary>
    public bool CanFire(Playbook playbook, DateTimeOffset now, bool atHome = true)
    {
        if (!playbook.Enabled || playbook.Removed)
        {
            return false;
        }
        if (playbook.LastTriggered is { } last && (now - last).TotalMinutes < Math.Max(1, playbook.CooldownMinutes))
        {
            return false;
        }
        var cond = playbook.Conditions();
        if (cond.AtHomeOnly && !atHome)
        {
            return false;
        }
        if (cond.Days is { Length: > 0 } days)
        {
            var today = now.DayOfWeek.ToString();
            var isWeekday = now.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
            var ok = days.Any(d =>
                d.Equals(today, StringComparison.OrdinalIgnoreCase)
                || (d.Equals("weekdays", StringComparison.OrdinalIgnoreCase) && isWeekday)
                || (d.Equals("weekends", StringComparison.OrdinalIgnoreCase) && !isWeekday)
                || d.Equals("daily", StringComparison.OrdinalIgnoreCase));
            if (!ok)
            {
                return false;
            }
        }
        if (cond.RespectQuietHours && InQuietHours(now.TimeOfDay))
        {
            return false;
        }
        return true;
    }

    /// <summary>Matches a scheduled playbook against <paramref name="localNow"/> (within a 10-minute firing window).</summary>
    public static bool MatchesSchedule(Playbook playbook, DateTime localNow)
    {
        if (playbook.TriggerKind != PlaybookTriggerKind.Schedule)
        {
            return false;
        }
        try
        {
            using var doc = JsonDocument.Parse(playbook.TriggerConfigJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("time", out var timeEl) || !TimeSpan.TryParse(timeEl.GetString(), CultureInfo.InvariantCulture, out var at))
            {
                return false;
            }
            var days = root.TryGetProperty("days", out var dEl) ? EnumText.Parse<RoutineDays>(dEl.GetString()) ?? RoutineDays.Daily : RoutineDays.Daily;
            var onDay = days switch
            {
                RoutineDays.Daily => true,
                RoutineDays.Weekdays => localNow.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday),
                RoutineDays.Weekends => localNow.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday,
                var only => only - RoutineDays.Sunday == (int)localNow.DayOfWeek,
            };
            if (!onDay)
            {
                return false;
            }
            var due = localNow.Date.Add(at);
            return localNow >= due && localNow - due < TimeSpan.FromMinutes(10);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Matches an event trigger (presence, homeState, flightChange, beforeEvent, insightKind) against trigger config.</summary>
    public static bool MatchesEvent(Playbook playbook, PlaybookTriggerKind kind, IReadOnlyDictionary<string, string> signal)
    {
        if (playbook.TriggerKind != kind)
        {
            return false;
        }
        try
        {
            using var doc = JsonDocument.Parse(playbook.TriggerConfigJson);
            var cfg = doc.RootElement;
            string Cfg(string name) => cfg.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : "";
            int CfgInt(string name, int fallback) => cfg.TryGetProperty(name, out var el) && el.TryGetInt32(out var v) ? v : fallback;
            string Sig(string name) => signal.TryGetValue(name, out var v) ? v : "";

            return kind switch
            {
                PlaybookTriggerKind.Presence => Cfg("event").Equals(Sig("event"), StringComparison.OrdinalIgnoreCase)
                    && (!int.TryParse(Sig("minutes"), out var mins) || mins >= CfgInt("minutes", 0)),

                PlaybookTriggerKind.HomeState => (Cfg("entity").Length == 0 || Sig("entity").Contains(Cfg("entity"), StringComparison.OrdinalIgnoreCase))
                    && (Cfg("state").Length == 0 || Cfg("state").Equals(Sig("state"), StringComparison.OrdinalIgnoreCase))
                    && (!int.TryParse(Sig("minutes"), out var mins) || mins >= CfgInt("minutes", 0)),

                PlaybookTriggerKind.FlightChange => int.TryParse(Sig("delayMinutes"), out var delay)
                    && delay >= CfgInt("minDelayMinutes", 30)
                    || (Cfg("cancelled").Equals("true", StringComparison.OrdinalIgnoreCase) && Sig("cancelled").Equals("true", StringComparison.OrdinalIgnoreCase)),

                PlaybookTriggerKind.BeforeEvent => (Cfg("titleContains").Length == 0 || Sig("title").Contains(Cfg("titleContains"), StringComparison.OrdinalIgnoreCase))
                    && int.TryParse(Sig("minutesUntil"), out var until)
                    && until >= 0 && until <= CfgInt("leadMinutes", 30),

                PlaybookTriggerKind.InsightKind => Cfg("kind").Equals(Sig("kind"), StringComparison.OrdinalIgnoreCase),

                _ => false,
            };
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Evaluates all matching playbooks for an incoming event signal and executes or stages their steps.</summary>
    public async Task<List<PlaybookRun>> FireEventAsync(PlaybookTriggerKind kind, IReadOnlyDictionary<string, string> signal,
        DateTimeOffset now, CancellationToken ct, bool atHome = true, IActionExecutor? overrideExecutor = null)
    {
        var runs = new List<PlaybookRun>();
        foreach (var pb in All())
        {
            if (MatchesEvent(pb, kind, signal) && CanFire(pb, now, atHome))
            {
                runs.Add(await ExecutePlaybookAsync(pb, $"{kind.Name()}: {string.Join(", ", signal.Select(kv => $"{kv.Key}={kv.Value}"))}", now, ct, overrideExecutor));
            }
        }
        return runs;
    }

    /// <summary>Executes or stages all steps of one <see cref="Playbook"/> according to its autonomy tier and workspace boundaries.</summary>
    public async Task<PlaybookRun> ExecutePlaybookAsync(Playbook playbook, string triggerDetail, DateTimeOffset now, CancellationToken ct,
        IActionExecutor? overrideExecutor = null)
    {
        using var pass = ChangeScope.Pass(nameof(PlaybookRunner), $"Playbook “{playbook.Name}”");
        var steps = playbook.Steps();
        var results = new List<string>();
        var anyFailed = false;

        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var isOutbound = step.Kind is ActionKind.SendEmail or ActionKind.SendText;

            // Strict workspace boundary: Sealed workspaces NEVER send outbound messages.
            if (isOutbound && !options.IsOpenWorkspace)
            {
                results.Add($"Step {i + 1} ({step.Title}): refused (outbound messaging disabled in Sealed workspaces)");
                anyFailed = true;
                continue;
            }

            var key = $"playbook:{playbook.Id}:{i}:{now:yyyyMMddHHmm}";
            var patternKey = $"playbook:{playbook.Id}:{step.Kind.Name()}";

            if (isOutbound && playbook.Tier == AutonomyTier.Autonomous)
            {
                if (mailOutbox is null)
                {
                    results.Add($"Step {i + 1} ({step.Title}): failed (outbox unavailable)");
                    anyFailed = true;
                    continue;
                }
                var channel = step.Kind == ActionKind.SendEmail ? "email" : "text";
                var queued = mailOutbox.QueueAutonomousSend(
                    contactName: (string?)step.Payload["contactName"] ?? "",
                    channel: channel,
                    recipient: (string?)step.Payload["to"] ?? "",
                    ruleKey: (string?)step.Payload["ruleKey"] ?? $"playbook:{playbook.Id}",
                    subject: (string?)step.Payload["subject"] ?? "",
                    body: (string?)step.Payload["body"] ?? "",
                    account: (string?)step.Payload["account"] ?? "",
                    now: now);
                results.Add($"Step {i + 1} ({step.Title}): {queued.Message}");
                anyFailed |= !queued.Ok;
                continue;
            }

            var staged = actions.Stage(key, patternKey, step.Title, $"{playbook.Name}: {triggerDetail}", step.Kind,
                step.Payload.ToJsonString(), undoPayloadJson: step.UndoPayload?.ToJsonString(), at: now);

            if (playbook.Tier == AutonomyTier.Stage || isOutbound)
            {
                results.Add($"Step {i + 1} ({step.Title}): staged (#{staged.Id})");
            }
            else
            {
                var res = await actions.ExecuteAutonomousAsync(staged, playbook.Tier, ct, overrideExecutor);
                results.Add($"Step {i + 1} ({step.Title}): {res.Message}");
                anyFailed |= !res.Ok;
            }
        }

        var run = new PlaybookRun
        {
            PlaybookId = playbook.Id,
            TriggeredAt = now,
            TriggerDetail = Quarantine.Clip(triggerDetail, 300),
            Status = anyFailed ? "partial" : "done",
            Result = string.Join(" | ", results),
        };
        using (var db = LocalDb.Open(options))
        {
            db.PlaybookRuns.Add(run);
            db.Playbooks.Where(p => p.Id == playbook.Id).ExecuteUpdate(s => s.SetProperty(p => p.LastTriggered, now));
            db.SaveChanges();
        }
        log?.LogInformation("Playbook {Name} ({Trigger}): {Result}", playbook.Name, triggerDetail, run.Result);
        return run;
    }

    private bool InQuietHours(TimeSpan time)
    {
        if (!TimeSpan.TryParse(options.QuietStart, CultureInfo.InvariantCulture, out var start)
            || !TimeSpan.TryParse(options.QuietEnd, CultureInfo.InvariantCulture, out var end))
        {
            return false;
        }
        return start <= end ? time >= start && time < end : time >= start || time < end;
    }
}

/// <summary>Background runner that evaluates scheduled playbooks every 2 minutes.</summary>
public sealed class PlaybookRunner(Playbooks playbooks, DeltaOptions options, ILogger<PlaybookRunner> log) : Job
{
    private readonly TimeZoneInfo _zone = TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = TimeZoneInfo.ConvertTime(DateTimeOffset.Now, _zone);
                foreach (var pb in playbooks.All().Where(p => p.TriggerKind == PlaybookTriggerKind.Schedule))
                {
                    if (Playbooks.MatchesSchedule(pb, now.DateTime) && playbooks.CanFire(pb, now))
                    {
                        await playbooks.ExecutePlaybookAsync(pb, $"schedule {now:HH:mm}", now, stoppingToken);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Playbook schedule pass failed.");
            }
            await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);
        }
    }
}

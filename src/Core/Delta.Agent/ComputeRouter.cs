using System.Globalization;
using System.Text.Json.Serialization;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>Model tier selected by <see cref="ComputeRouter"/> for a chat turn.</summary>
[JsonConverter(typeof(CamelCaseEnum<ComputeModelTier>))]
public enum ComputeModelTier
{
    /// <summary>Use the user's currently selected chat model (e.g. Haiku, Sonnet, Opus, or local Ollama).</summary>
    Default,

    /// <summary>Escalate a fast Claude model (Haiku) to the stronger planning model (<see cref="DeltaOptions.ReflectionModel"/>).</summary>
    Strong,
}

/// <summary>Learned compute &amp; effort policy for one chat domain (<see cref="LocalDb.ComputeRouteRules"/>).</summary>
[PrimaryKey(nameof(Domain))]
[Logged("modelRoute", "Which model answers", nameof(Domain), Quiet = [nameof(SuccessCount), nameof(FrictionCount), nameof(Updated)])]
public sealed class ComputeRouteRule
{
    public required string Domain { get; set; }

    public ComputeModelTier ModelTier { get; set; } = ComputeModelTier.Default;

    /// <summary>Empty means the configured default (<see cref="DeltaOptions.Effort"/>); otherwise "low", "medium", or "high".</summary>
    public string Effort { get; set; } = "";

    public int SuccessCount { get; set; }

    public int FrictionCount { get; set; }

    public DateTimeOffset Updated { get; set; }
}

/// <summary>Outcome telemetry for a chat turn, used by <see cref="ComputeRouter"/> to adapt effort and model escalation.</summary>
[Microsoft.EntityFrameworkCore.Index(nameof(At))]
[Microsoft.EntityFrameworkCore.Index(nameof(Domain), nameof(At))]
public sealed class ComputeTurnOutcome
{
    public long Id { get; set; }

    public DateTimeOffset At { get; set; }

    public required string Domain { get; set; }

    public string Model { get; set; } = "";

    public string Effort { get; set; } = "";

    /// <summary>True when the turn hit its token cap and had to retry with <see cref="DeltaOptions.RetryMaxTokens"/>.</summary>
    public bool Stretched { get; set; }

    /// <summary>True when the turn ended incomplete (token cap or round limit).</summary>
    public bool CutOff { get; set; }

    /// <summary>Number of tool errors (hard or soft) encountered during the turn.</summary>
    public int ToolErrors { get; set; }

    public long ElapsedMs { get; set; }

    public long Tokens { get; set; }

    public long? MessageId { get; set; }
}

/// <summary>The routing decision for a single chat turn.</summary>
public sealed record ComputeRouteDecision(string Domain, string Model, string Effort, int MaxTokens, bool Working, bool Escalated);

/// <summary>
/// Adaptive compute &amp; effort router: replaces the static <see cref="DeltaTools.WorkingOut"/> check with learned per-domain
/// routing rules backed by real turn outcomes (token retries, cutoffs, tool errors, and chat thumbs-down/corrections).
/// Escalates high-friction domains (<c>&gt;= 20%</c> friction over <c>&gt;= 6</c> turns) and steps back down once a domain
/// sustains <c>&gt;= 95%</c> clean turns to save latency and tokens.
/// </summary>
public sealed class ComputeRouter(DeltaOptions options, Feedback? feedback = null)
{
    public const string GeneralDomain = "general";
    public const int MinTurnsForEscalation = 6;
    public const int MinTurnsForDeescalation = 10;
    public const double EscalateFrictionRate = 0.20;
    public const double DeescalateCleanRate = 0.95;

    private readonly Lock _cacheLock = new();
    private Dictionary<string, ComputeRouteRule>? _cache;

    /// <summary>Chooses the domain, model, effort, and token budget for a chat turn.</summary>
    public ComputeRouteDecision Choose(string asked, IEnumerable<string> topicTools, ModelChoice currentModel,
        IEnumerable<string>? workspaces = null, IReadOnlySet<string>? extraTools = null)
    {
        var groups = ToolCatalog.MatchedGroups(asked, topicTools, workspaces, extraTools);
        var wanted = ToolCatalog.Wanted(asked, topicTools, workspaces, extraTools);
        var baselineWorking = DeltaTools.WorkingOut.Any(wanted);
        var domain = PickPrimaryDomain(groups, baselineWorking);

        var rules = LoadRules();
        var activeDomains = groups.Count > 0 ? groups : [GeneralDomain];
        var matched = activeDomains.Select(d => rules.GetValueOrDefault(d)).Where(r => r is not null).Cast<ComputeRouteRule>().ToList();

        var effort = baselineWorking ? options.WorkingEffort : options.Effort;
        var working = baselineWorking;
        var tier = ComputeModelTier.Default;
        var escalated = false;

        foreach (var rule in matched)
        {
            if (EffortRank(rule.Effort) > EffortRank(effort))
            {
                effort = rule.Effort;
                working |= EffortRank(effort) >= EffortRank("high");
                escalated = true;
            }
            if (rule.ModelTier > tier)
            {
                tier = rule.ModelTier;
                working = true;
                escalated = true;
            }
        }

        var model = ResolveModel(currentModel, tier);
        var maxTokens = working ? Math.Max(options.MaxTokensPerReply, options.WorkingMaxTokens) : options.MaxTokensPerReply;
        return new ComputeRouteDecision(domain, model, effort, maxTokens, working, escalated);
    }

    /// <summary>Mid-turn escalation when a tool called in a later round belongs to a high-effort or escalated domain.</summary>
    public ComputeRouteDecision EscalateForTool(ComputeRouteDecision current, string toolName, ModelChoice currentModel)
    {
        var toolWorking = DeltaTools.WorkingOut.Contains(toolName);
        var toolGroups = ToolCatalog.GroupOf(toolName);
        var rules = LoadRules();

        var effort = current.Effort;
        var working = current.Working || toolWorking;
        var escalated = current.Escalated;
        var tier = current.Model != currentModel.Model ? ComputeModelTier.Strong : ComputeModelTier.Default;

        if (toolWorking && EffortRank(options.WorkingEffort) > EffortRank(effort))
        {
            effort = options.WorkingEffort;
        }
        foreach (var g in toolGroups)
        {
            if (rules.TryGetValue(g, out var rule))
            {
                if (EffortRank(rule.Effort) > EffortRank(effort))
                {
                    effort = rule.Effort;
                    working |= EffortRank(effort) >= EffortRank("high");
                    escalated = true;
                }
                if (rule.ModelTier > tier)
                {
                    tier = rule.ModelTier;
                    working = true;
                    escalated = true;
                }
            }
        }

        var domain = current.Domain == GeneralDomain && toolGroups.Length > 0 ? toolGroups[0] : current.Domain;
        var model = ResolveModel(currentModel, tier);
        var maxTokens = working ? Math.Max(options.MaxTokensPerReply, options.WorkingMaxTokens) : options.MaxTokensPerReply;
        return new ComputeRouteDecision(domain, model, effort, maxTokens, working, escalated);
    }

    /// <summary>Records one completed chat turn for nightly routing evaluation.</summary>
    public void RecordOutcome(string domain, string model, string effort, bool stretched, bool cutOff, int toolErrors,
        long elapsedMs, long tokens, long? messageId = null, DateTimeOffset? at = null)
    {
        var key = string.IsNullOrWhiteSpace(domain) ? GeneralDomain : domain.Trim().ToLowerInvariant();
        using var db = LocalDb.Open(options);
        db.ComputeTurnOutcomes.Add(new ComputeTurnOutcome
        {
            At = at ?? DateTimeOffset.Now,
            Domain = key,
            Model = model,
            Effort = effort,
            Stretched = stretched,
            CutOff = cutOff,
            ToolErrors = Math.Max(0, toolErrors),
            ElapsedMs = Math.Max(0, elapsedMs),
            Tokens = Math.Max(0, tokens),
            MessageId = messageId,
        });
        db.SaveChanges();
    }

    /// <summary>All learned routing rules, ordered by domain.</summary>
    public List<ComputeRouteRule> Rules()
    {
        using var db = LocalDb.Open(options);
        return [.. db.ComputeRouteRules.AsNoTracking().OrderBy(r => r.Domain)];
    }

    /// <summary>Recent chat turn outcomes, newest first.</summary>
    public List<ComputeTurnOutcome> RecentOutcomes(int max = 50)
    {
        using var db = LocalDb.Open(options);
        return [.. db.ComputeTurnOutcomes.AsNoTracking().OrderByDescending(o => o.Id).Take(max)];
    }

    /// <summary>
    /// Evaluates the last 30 days of turn outcomes (plus chat thumbs-down/correction feedback) and updates per-domain
    /// routing rules. Escalates high-friction domains and de-escalates consistently clean ones.
    /// </summary>
    public List<string> RecomputePolicies(DateTimeOffset? now = null)
    {
        var currentTime = now ?? DateTimeOffset.Now;
        var since = currentTime.AddDays(-30);

        List<ComputeTurnOutcome> outcomes;
        Dictionary<string, ComputeRouteRule> existing;
        using (var db = LocalDb.Open(options))
        {
            outcomes = [.. db.ComputeTurnOutcomes.AsNoTracking().Where(o => o.At >= since).OrderBy(o => o.At)];
            existing = db.ComputeRouteRules.AsNoTracking().ToDictionary(r => r.Domain, StringComparer.OrdinalIgnoreCase);
        }

        var badMessages = new HashSet<long>();
        if (feedback is not null)
        {
            foreach (var f in feedback.List(30, FeedbackKind.Chat))
            {
                if (f.Signal is FeedbackSignal.ThumbsDown or FeedbackSignal.Correction && long.TryParse(f.Subject, out var msgId))
                {
                    badMessages.Add(msgId);
                }
            }
        }

        var report = new List<string>();
        var changed = false;

        using (var db = LocalDb.Open(options))
        {
            foreach (var group in outcomes.GroupBy(o => o.Domain, StringComparer.OrdinalIgnoreCase))
            {
                var domain = group.Key;
                existing.TryGetValue(domain, out var rule);
                // Only evaluate turns after the last policy change so an escalation gets fresh turns before moving again.
                var window = rule is not null ? group.Where(o => o.At > rule.Updated).ToList() : group.ToList();
                if (window.Count == 0)
                {
                    continue;
                }

                var friction = window.Count(o => o.Stretched || o.CutOff || o.ToolErrors > 0 || (o.MessageId is { } mid && badMessages.Contains(mid)));
                var clean = window.Count - friction;
                var baselineHigh = domain.Equals("money", StringComparison.OrdinalIgnoreCase);
                var next = PlanPolicyUpdate(rule, clean, friction, baselineHigh);

                var row = db.ComputeRouteRules.Find(domain);
                if (next.Changed)
                {
                    if (row is null)
                    {
                        row = new ComputeRouteRule { Domain = domain };
                        db.ComputeRouteRules.Add(row);
                    }
                    row.ModelTier = next.ModelTier;
                    row.Effort = next.Effort;
                    row.SuccessCount = clean;
                    row.FrictionCount = friction;
                    row.Updated = currentTime;
                    changed = true;
                    report.Add($"Routing ({domain}): {next.Note} ({clean} clean, {friction} friction)");
                }
                else if (row is not null)
                {
                    row.SuccessCount = clean;
                    row.FrictionCount = friction;
                }
            }
            db.SaveChanges();
        }

        if (changed)
        {
            InvalidateCache();
        }
        return report;
    }

    /// <summary>Pure policy transition step: escalate at >=20% friction (>=6 turns), de-escalate at >=95% clean (>=10 turns).</summary>
    public static (bool Changed, ComputeModelTier ModelTier, string Effort, string Note) PlanPolicyUpdate(
        ComputeRouteRule? existing, int clean, int friction, bool baselineHigh)
    {
        var total = clean + friction;
        var currentTier = existing?.ModelTier ?? ComputeModelTier.Default;
        var currentEffort = existing?.Effort is { Length: > 0 } e ? e : (baselineHigh ? "high" : "");

        if (total >= MinTurnsForEscalation && (double)friction / total >= EscalateFrictionRate)
        {
            if (EffortRank(currentEffort) < EffortRank("high"))
            {
                return (true, currentTier, "high", "escalated effort to high");
            }
            if (currentTier == ComputeModelTier.Default)
            {
                return (true, ComputeModelTier.Strong, "high", "escalated model tier to strong");
            }
            return (false, currentTier, currentEffort, "already at highest tier");
        }

        if (total >= MinTurnsForDeescalation && (double)clean / total >= DeescalateCleanRate)
        {
            if (currentTier == ComputeModelTier.Strong)
            {
                return (true, ComputeModelTier.Default, "high", "de-escalated model tier back to default");
            }
            if (!baselineHigh && EffortRank(currentEffort) > EffortRank("low"))
            {
                return (true, ComputeModelTier.Default, "", "de-escalated effort back to default");
            }
        }

        return (false, currentTier, existing?.Effort ?? "", "kept");
    }

    private string ResolveModel(ModelChoice currentModel, ComputeModelTier tier)
    {
        // Only escalate fast Claude models (Haiku) to the configured stronger Claude model (e.g. Sonnet);
        // never override local Ollama or an already-strong model (Sonnet/Opus).
        if (tier == ComputeModelTier.Strong
            && currentModel.Provider != "ollama"
            && currentModel.Model.Contains("haiku", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(options.ReflectionModel))
        {
            return options.ReflectionModel;
        }
        return currentModel.Model;
    }

    private static string PickPrimaryDomain(IReadOnlyList<string> groups, bool baselineWorking) =>
        baselineWorking ? "money" : groups.Count > 0 ? groups[0] : GeneralDomain;

    private static int EffortRank(string? effort) => (effort ?? "").Trim().ToLowerInvariant() switch
    {
        "high" => 3,
        "medium" => 2,
        "low" => 1,
        _ => 1,
    };

    private Dictionary<string, ComputeRouteRule> LoadRules()
    {
        lock (_cacheLock)
        {
            if (_cache is not null)
            {
                return _cache;
            }
            using var db = LocalDb.Open(options);
            _cache = db.ComputeRouteRules.AsNoTracking().ToDictionary(r => r.Domain, StringComparer.OrdinalIgnoreCase);
            return _cache;
        }
    }

    public void InvalidateCache()
    {
        lock (_cacheLock)
        {
            _cache = null;
        }
    }
}

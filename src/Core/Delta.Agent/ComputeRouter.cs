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

    /// <summary>The user's own choice (<see cref="ComputeRouter.Pin"/>): Delta goes by it exactly, and doesn't change it.</summary>
    public bool Pinned { get; set; }
}

/// <summary>A kind of question as the Learning page shows it: how it's answered, by whose choice, and how its answers went lately.</summary>
/// <param name="Kind">The tool group its questions are about (<see cref="ToolCatalog.Groups"/>), or <see cref="ComputeRouter.GeneralDomain"/>.</param>
/// <param name="Learned">Delta changed it from how it started.</param>
/// <param name="Turns">Answers in the last 30 days.</param>
/// <param name="Trouble">Those that ran out of room, had a tool fail, or that the user said were wrong.</param>
public sealed record RoutedKind(string Kind, string Covers, ComputeModelTier Tier, string Effort, bool Pinned, bool Learned, DateTimeOffset? Updated, int Turns, int Trouble);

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
/// sustains <c>&gt;= 95%</c> clean turns to save latency and tokens. A domain the user pinned is answered as they said, also
/// with less than Delta would start with; a request about several gets what the most demanding of them does.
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

        // Working something out starts higher, unless the user said how for that domain; and so does everything else.
        bool Pinned(string d) => rules.TryGetValue(d, out var r) && r.Pinned;
        var effort = DeltaTools.WorkingOut.Any(t => wanted(t) && !ToolCatalog.GroupOf(t).Any(Pinned)) ? options.WorkingEffort
            : activeDomains.All(Pinned) ? "low" : options.Effort;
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

        if (toolWorking && !toolGroups.Any(g => rules.TryGetValue(g, out var r) && r.Pinned) && EffortRank(options.WorkingEffort) > EffortRank(effort))
        {
            effort = options.WorkingEffort;
        }
        // A turn that started as a kind the user made quick, now on one that's Delta's: from where that starts.
        if (toolGroups.Length > 0 && !toolGroups.Any(g => rules.TryGetValue(g, out var r) && r.Pinned) && EffortRank(options.Effort) > EffortRank(effort))
        {
            effort = options.Effort;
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

    // ---- the user's own choices ---------------------------------------------------------------------------------

    public static bool IsKind(string domain) => domain == GeneralDomain || ToolCatalog.Groups.Any(g => g.Name == domain);

    /// <summary>Whether the stronger model is one up from <paramref name="current"/>: only Claude's fast one has one.</summary>
    public static bool CanStepUp(ModelChoice current, DeltaOptions options) => current.Provider != "ollama"
        && current.Model.Contains("haiku", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(options.ReflectionModel);

    /// <summary>Every kind of question, the most asked first.</summary>
    public List<RoutedKind> Kinds()
    {
        var bad = BadMessages();
        Dictionary<string, List<ComputeTurnOutcome>> turns;
        Dictionary<string, ComputeRouteRule> rules;
        using (var db = LocalDb.Open(options))
        {
            var since = DateTimeOffset.Now.AddDays(-30);
            turns = db.ComputeTurnOutcomes.AsNoTracking().Where(o => o.At >= since).AsEnumerable().GroupBy(o => o.Domain).ToDictionary(g => g.Key, g => g.ToList());
            rules = db.ComputeRouteRules.AsNoTracking().ToDictionary(r => r.Domain);
        }
        return [.. ToolCatalog.Groups.Select(g => (g.Name, g.Covers, Working: g.Tools.Any(DeltaTools.WorkingOut.Contains)))
            .Append((GeneralDomain, "everything else: questions and talk that need none of Delta's tools", false))
            .Select(g =>
            {
                var (rule, mine) = (rules.GetValueOrDefault(g.Item1), turns.GetValueOrDefault(g.Item1) ?? []);
                var start = g.Item3 ? options.WorkingEffort : options.Effort;
                var effort = rule is { Effort.Length: > 0 } && (rule.Pinned || EffortRank(rule.Effort) > EffortRank(start)) ? rule.Effort : start;
                var tier = rule?.ModelTier ?? ComputeModelTier.Default;
                return new RoutedKind(g.Item1, g.Item2, tier, effort, rule?.Pinned == true, rule?.Pinned == false && (tier != ComputeModelTier.Default || effort != start),
                    rule?.Updated, mine.Count, mine.Count(o => Trouble(o, bad)));
            })
            .OrderByDescending(k => k.Turns)];
    }

    /// <summary>The user says how a kind of question is answered; Delta goes by it until they give it back. False: it's that already.</summary>
    /// <param name="chosenTier">Null: as it is now, also when Delta chose that.</param>
    /// <param name="chosenEffort">Null: as it is now.</param>
    public bool Pin(string domain, ComputeModelTier? chosenTier, string? chosenEffort)
    {
        var now = Kinds().First(k => k.Kind == domain);
        var (tier, effort) = (chosenTier ?? now.Tier, chosenEffort ?? now.Effort);
        using (var db = LocalDb.Open(options))
        {
            var row = db.ComputeRouteRules.Find(domain);
            if (row is { Pinned: true } && row.ModelTier == tier && row.Effort == effort)
            {
                return false;
            }
            if (row is null)
            {
                db.ComputeRouteRules.Add(row = new ComputeRouteRule { Domain = domain });
            }
            (row.ModelTier, row.Effort, row.Pinned, row.Updated, row.SuccessCount, row.FrictionCount) = (tier, effort, true, DateTimeOffset.Now, 0, 0);
            db.SaveChanges();
        }
        InvalidateCache();
        return true;
    }

    /// <summary>Gives a kind of question back to Delta, which works it out at once from how its answers went. False: it's Delta's already.</summary>
    public bool Release(string domain)
    {
        using (var db = LocalDb.Open(options))
        {
            if (db.ComputeRouteRules.Find(domain) is not { Pinned: true } row)
            {
                return false;
            }
            // As if it had never been changed: every answer lately counts for what Delta makes of it. (The row stays, so undoing
            // this from History finds it.)
            (row.ModelTier, row.Effort, row.Pinned, row.Updated) = (ComputeModelTier.Default, "", false, DateTimeOffset.UnixEpoch);
            db.SaveChanges();
        }
        InvalidateCache();
        RecomputePolicies(only: domain);
        return true;
    }

    /// <summary>The messages the user said were wrong, lately.</summary>
    private HashSet<long> BadMessages() => [.. (feedback?.List(30, FeedbackKind.Chat, int.MaxValue) ?? [])
        .Where(f => f.Signal is FeedbackSignal.ThumbsDown or FeedbackSignal.Correction)
        .Select(f => long.TryParse(f.Subject, CultureInfo.InvariantCulture, out var id) ? id : 0).Where(id => id > 0)];

    /// <summary>An answer that ran out of room, had a tool fail, or that the user said was wrong.</summary>
    private static bool Trouble(ComputeTurnOutcome o, HashSet<long> bad) =>
        o.Stretched || o.CutOff || o.ToolErrors > 0 || (o.MessageId is { } id && bad.Contains(id));

    /// <summary>
    /// Evaluates the last 30 days of turn outcomes (plus chat thumbs-down/correction feedback) and updates per-domain
    /// routing rules. Escalates high-friction domains and de-escalates consistently clean ones; the user's own it only counts for.
    /// </summary>
    /// <param name="only">Just this domain; null: every one.</param>
    public List<string> RecomputePolicies(DateTimeOffset? now = null, string? only = null)
    {
        var currentTime = now ?? DateTimeOffset.Now;
        var since = currentTime.AddDays(-30);

        List<ComputeTurnOutcome> outcomes;
        Dictionary<string, ComputeRouteRule> existing;
        using (var db = LocalDb.Open(options))
        {
            outcomes = [.. db.ComputeTurnOutcomes.AsNoTracking().Where(o => o.At >= since && (only == null || o.Domain == only)).OrderBy(o => o.At)];
            existing = db.ComputeRouteRules.AsNoTracking().ToDictionary(r => r.Domain, StringComparer.OrdinalIgnoreCase);
        }

        var badMessages = BadMessages();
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

                var friction = window.Count(o => Trouble(o, badMessages));
                var clean = window.Count - friction;
                var baselineHigh = domain.Equals("money", StringComparison.OrdinalIgnoreCase);
                var next = PlanPolicyUpdate(rule, clean, friction, baselineHigh);

                var row = db.ComputeRouteRules.Find(domain);
                if (next.Changed && row?.Pinned != true)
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
        if (tier == ComputeModelTier.Strong && CanStepUp(currentModel, options))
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

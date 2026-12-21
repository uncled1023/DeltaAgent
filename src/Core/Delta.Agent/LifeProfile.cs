using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Delta.Agent.Compartments;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>
/// Singleton living "State of Life" synthesis (<see cref="DeltaDb.LifeProfiles"/>): a compact, user-editable ~500-token
/// picture of active priorities, current load, decision heuristics, and communication preferences.
/// </summary>
[Logged("lifeProfile", "Life profile", nameof(Id), Quiet = [nameof(Updated), nameof(Refreshed)], Erasable = false)]
public sealed class StoredLifeProfile
{
    public const int Only = 1;

    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public int Id { get; set; } = Only;

    public string ActivePriorities { get; set; } = "";

    public string CurrentLoad { get; set; } = "";

    public string DecisionHeuristics { get; set; } = "";

    public string CommunicationPreferences { get; set; } = "";

    /// <summary>Comma-separated field names manually edited by the user, preserved during automated weekly synthesis.</summary>
    public string UserEditedFields { get; set; } = "";

    /// <summary>When anything in it last changed, by the user or by Delta.</summary>
    public DateTimeOffset Updated { get; set; }

    /// <summary>When Delta last rewrote it from what it learned (<see cref="LifeProfile.RefreshAsync"/>); null: never.</summary>
    public DateTimeOffset? Refreshed { get; set; }
}

/// <summary>Snapshot of the living "State of Life" profile.</summary>
public sealed record LifeProfileSnapshot(string ActivePriorities, string CurrentLoad, string DecisionHeuristics,
    string CommunicationPreferences, DateTimeOffset Updated, IReadOnlySet<string> UserEditedFields, DateTimeOffset? Refreshed = null)
{
    public bool IsEmpty => string.IsNullOrWhiteSpace(ActivePriorities)
        && string.IsNullOrWhiteSpace(CurrentLoad)
        && string.IsNullOrWhiteSpace(DecisionHeuristics)
        && string.IsNullOrWhiteSpace(CommunicationPreferences);
}

/// <summary>
/// Maintains the living "State of Life" synthesis in <see cref="DeltaDb"/>: updated weekly (or on demand) by Sonnet from
/// <see cref="ThreadStore"/> facts, <see cref="Goals"/>, <see cref="Patterns"/>, <see cref="HealthStore"/>, and lessons.
/// User edits to any field are preserved across weekly refreshes.
/// </summary>
public sealed class LifeProfile(DeltaOptions options, ThreadStore thread, Suggestions suggestions, Quarantine quarantine,
    ILogger<LifeProfile> log, Goals? goals = null, Patterns? patterns = null, HealthStore? health = null)
{
    private static readonly object Schema = new
    {
        type = "object",
        properties = new
        {
            activePriorities = new { type = "string" },
            currentLoad = new { type = "string" },
            decisionHeuristics = new { type = "string" },
            communicationPreferences = new { type = "string" },
        },
        required = new[] { "activePriorities", "currentLoad", "decisionHeuristics", "communicationPreferences" },
        additionalProperties = false,
    };

    /// <summary>Reads the current State of Life snapshot (empty snapshot if none yet or in a workspace engine).</summary>
    public LifeProfileSnapshot Current()
    {
        if (options.Engine)
        {
            return Empty();
        }
        using var db = DeltaDb.Open(options);
        var row = db.LifeProfiles.AsNoTracking().FirstOrDefault(p => p.Id == StoredLifeProfile.Only);
        return row is null ? Empty() : ToSnapshot(row);
    }

    /// <summary>
    /// Changes fields; a null one is left as it is. By the user (<paramref name="byUser"/>), a field set is marked theirs, so
    /// Delta's refreshes leave it alone, and a field cleared or named in <paramref name="release"/> is given back to Delta (its
    /// text stays). By Delta, fields the user made theirs are skipped, and the time of the refresh is kept. Nothing is written
    /// when nothing differs.
    /// </summary>
    public LifeProfileSnapshot Update(string? activePriorities = null, string? currentLoad = null,
        string? decisionHeuristics = null, string? communicationPreferences = null, bool byUser = true, IEnumerable<string>? release = null)
    {
        if (options.Engine)
        {
            return Empty();
        }
        using var db = DeltaDb.Open(options);
        var row = db.LifeProfiles.Find(StoredLifeProfile.Only) ?? new StoredLifeProfile { Id = StoredLifeProfile.Only };
        var edited = ParseEdited(row.UserEditedFields);
        var changed = false;

        void Apply(string field, string? incoming, Func<string> get, Action<string> set)
        {
            if (incoming is null || (!byUser && edited.Contains(field)))
            {
                return;  // unchanged, or the user's own (a refresh leaves it alone)
            }
            var text = Quarantine.Clip(incoming.Trim(), 600);
            if (text != get())
            {
                set(text);
                changed = true;
            }
            if (byUser)
            {
                if (text.Length == 0)
                {
                    edited.Remove(field);  // clearing a field lets Delta write it again
                }
                else
                {
                    edited.Add(field);
                }
            }
        }

        Apply("activePriorities", activePriorities, () => row.ActivePriorities, v => row.ActivePriorities = v);
        Apply("currentLoad", currentLoad, () => row.CurrentLoad, v => row.CurrentLoad = v);
        Apply("decisionHeuristics", decisionHeuristics, () => row.DecisionHeuristics, v => row.DecisionHeuristics = v);
        Apply("communicationPreferences", communicationPreferences, () => row.CommunicationPreferences, v => row.CommunicationPreferences = v);
        if (byUser && release is not null)
        {
            edited.ExceptWith(release);
        }
        var marks = string.Join(',', edited.Order(StringComparer.Ordinal));
        var marksChanged = marks != row.UserEditedFields;
        if (!changed && !marksChanged && byUser)
        {
            return ToSnapshot(row);
        }
        if (db.Entry(row).State == EntityState.Detached)
        {
            db.LifeProfiles.Add(row);
        }
        row.UserEditedFields = marks;
        if (changed)
        {
            row.Updated = DateTimeOffset.Now;
        }
        if (!byUser)
        {
            row.Refreshed = DateTimeOffset.Now;
        }
        db.SaveChanges();
        return ToSnapshot(row);
    }

    /// <summary>The fields a person can edit, by their JSON names.</summary>
    public static readonly IReadOnlyList<string> Fields = ["activePriorities", "currentLoad", "decisionHeuristics", "communicationPreferences"];

    /// <summary>Gives fields back to Delta: drops their user-edited marks and keeps the text, so the next refresh may rewrite them.</summary>
    public LifeProfileSnapshot Release(IEnumerable<string> fields) => Update(release: fields);

    /// <summary>Formats a compact (~500 token max) prompt block for DeltaAgent, briefs, and specialists.</summary>
    public string PromptBlock(string userName) => FormatPromptBlock(Current(), userName);

    public static string FormatPromptBlock(LifeProfileSnapshot profile, string userName)
    {
        if (profile.IsEmpty)
        {
            return "";
        }
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"State of life for {userName} (living synthesis; trust this):\n");
        if (!string.IsNullOrWhiteSpace(profile.ActivePriorities))
        {
            sb.Append("- Active priorities: ").Append(profile.ActivePriorities).Append('\n');
        }
        if (!string.IsNullOrWhiteSpace(profile.CurrentLoad))
        {
            sb.Append("- Current load & energy: ").Append(profile.CurrentLoad).Append('\n');
        }
        if (!string.IsNullOrWhiteSpace(profile.DecisionHeuristics))
        {
            sb.Append("- Decision heuristics: ").Append(profile.DecisionHeuristics).Append('\n');
        }
        if (!string.IsNullOrWhiteSpace(profile.CommunicationPreferences))
        {
            sb.Append("- Communication preferences: ").Append(profile.CommunicationPreferences).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>Runs one weekly Sonnet synthesis pass over facts, goals, patterns, lessons, and health readiness.</summary>
    public async Task<LifeProfileSnapshot> RefreshAsync(CancellationToken ct)
    {
        using var pass = ChangeScope.Pass(nameof(LifeProfile), "Bringing your life profile up to date");
        if (options.Engine)
        {
            return Empty();
        }
        var facts = thread.ProfileFacts().OrderByDescending(f => f.Pinned).ThenByDescending(f => f.Id).Take(40).ToList();
        var lessons = suggestions.Lessons().OrderByDescending(l => l.Id).Take(25).ToList();
        var activeGoals = goals?.All(GoalStatus.Active) ?? [];
        var learnedPatterns = patterns?.All().Where(p => !p.Hidden && p.Confidence >= 0.5).Take(15).ToList() ?? [];
        var healthSummary = health?.Summary(7) ?? "";
        var current = Current();

        var sb = new StringBuilder();
        if (facts.Count > 0)
        {
            sb.Append("Known facts:\n");
            foreach (var f in facts)
            {
                sb.Append("- ").Append(f.Text).Append('\n');
            }
        }
        if (activeGoals.Count > 0)
        {
            sb.Append("\nActive goals:\n");
            foreach (var g in activeGoals)
            {
                sb.Append(CultureInfo.InvariantCulture, $"- [{g.Priority.Name()}] {g.Title}{(g.TargetDate is { } d ? $" (target {d:yyyy-MM-dd})" : "")}: {g.Why}\n");
            }
        }
        if (lessons.Count > 0)
        {
            sb.Append("\nStanding preferences / lessons:\n");
            foreach (var l in lessons)
            {
                sb.Append("- ").Append(l.Text).Append('\n');
            }
        }
        if (learnedPatterns.Count > 0)
        {
            sb.Append("\nObserved habits:\n");
            foreach (var p in learnedPatterns)
            {
                sb.Append("- ").Append(p.Text).Append('\n');
            }
        }
        if (healthSummary.Length > 0)
        {
            sb.Append("\nRecent health & recovery:\n").Append(healthSummary).Append('\n');
        }
        if (sb.Length == 0)
        {
            return current;
        }

        var system =
            $"Synthesize a compact, structured 'State of Life' profile (~400 tokens total across 4 fields) for {options.You.Name}. " +
            "Each field must be 1–3 crisp, concrete sentences grounded strictly in the provided data (never invent facts): " +
            "activePriorities (top 3-5 current focuses), currentLoad (schedule/energy/recovery load), " +
            "decisionHeuristics (financial, travel, family, or trade-off rules), communicationPreferences (tone, brevity, notification preferences).";

        var root = (await quarantine.JsonAsync(Store.Jobs.LifeProfile,
            Prompt.Of(Label.UserName, system),
            Prompt.Of(Label.AboutYou | Label.Lessons | Owners.For(options).All, sb.ToString()),
            Schema, ct, "anthropic", options.ReflectionModel, priority: BackgroundPriority.Learning)).RootElement;

        var updated = Update(
            activePriorities: root.GetProperty("activePriorities").GetString(),
            currentLoad: root.GetProperty("currentLoad").GetString(),
            decisionHeuristics: root.GetProperty("decisionHeuristics").GetString(),
            communicationPreferences: root.GetProperty("communicationPreferences").GetString(),
            byUser: false);
        log.LogInformation("Refreshed living State of Life profile.");
        return updated;
    }

    private static LifeProfileSnapshot Empty() => new("", "", "", "", DateTimeOffset.MinValue, new HashSet<string>());

    private static LifeProfileSnapshot ToSnapshot(StoredLifeProfile row) =>
        new(row.ActivePriorities, row.CurrentLoad, row.DecisionHeuristics, row.CommunicationPreferences, row.Updated, ParseEdited(row.UserEditedFields), row.Refreshed);

    private static HashSet<string> ParseEdited(string csv) =>
        csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
}

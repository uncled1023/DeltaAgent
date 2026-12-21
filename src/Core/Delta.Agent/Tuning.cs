using System.Globalization;
using System.Text.RegularExpressions;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>A setting Delta may change about itself, with what values are allowed.</summary>
/// <param name="Name">For the user ("Rules for spotting your items").</param>
/// <param name="Auto">
/// Whether Delta may change it by itself (within its limits, announced, undoable). The rest are only proposed: they
/// change what Delta treats as the user's items, so the user decides.
/// </param>
public sealed record Tunable(string Key, string Name, bool Auto, Func<string, bool> Valid, Func<string, string> Describe);

/// <summary>One change to a tunable setting (<see cref="StoredTuningChange"/> as kept).</summary>
public sealed record TuningChange(long Id, string Key, string Value, string Previous, DateTimeOffset At, TuningBy By, TuningAction Action, string Why,
    long? SuggestionId);

/// <summary>A tunable setting as it is now, for the Notebook's How I work.</summary>
public sealed record TunedSetting(string Key, string Name, string Value, string Shown, bool Changed, TuningChange? Last);

/// <summary>
/// The settings Delta is allowed to tune (and nothing else), their current values, and every change
/// (<see cref="StoredTuningChange"/>, every process's own). Values live in <see cref="DeltaOptions"/> (applied again at startup) or, for brief times, in
/// Proactive's own settings. Every change keeps the value before it, so any can be undone; an undone value isn't tried
/// again for a while (<see cref="WasUndone"/>).
/// </summary>
public sealed partial class Tuning
{
    public const string Guidance = "ExtractionGuidance";
    public const string ReviewScore = "ReviewMinScore";
    public const string Muted = "MutedNudges";
    public const string MemoryScore = "MemoryMinScore";
    public const string Limited = "NudgeLimits";
    public const string MorningBrief = "BriefTime:morning";
    public const string EveningBrief = "BriefTime:evening";

    /// <summary>A nightly pass, as a trial's key.</summary>
    public const string Run = "run";

    /// <summary>Nudge kinds that may be muted: never home alarms, what the user asked to watch for, or reminders they set.</summary>
    public static bool Mutable(string kind) => kind is "due" or "place"
        || (kind.StartsWith("insight:", StringComparison.Ordinal) && EnumText.Parse<InsightKind>(kind[8..]) is { } k
            && !k.AnyHour() && !k.Asked() && k != InsightKind.PackagePickup);  // a missed pickup goes back

    /// <summary>
    /// Glance-value alerts whose utility happens on the lock screen or watch without requiring a tap (e.g. flight check-in,
    /// travel time, schedule conflict, delivery while away, at-store errands). Swiping these away after reading isn't failure,
    /// so <see cref="SelfTuning.PlanDelivery"/> doesn't auto-mute them purely on low open rates (explicit Not Useful ratings
    /// still demote them via <see cref="Insights.Demoted"/>).
    /// </summary>
    public static bool Glanceable(string kind) => kind == "place"
        || (kind.StartsWith("insight:", StringComparison.Ordinal) && EnumText.Parse<InsightKind>(kind[8..]) is { } k
            && k is InsightKind.CheckIn or InsightKind.DeliveryAway or InsightKind.TravelTime or InsightKind.ScheduleConflict or InsightKind.PackagePickup);

    private readonly DeltaOptions _options;
    private readonly IServiceProvider? _services;
    private readonly Dictionary<string, Tunable> _tunables;

    public Tuning(DeltaOptions options, IServiceProvider? services = null)
    {
        _options = options;
        _services = services;
        _tunables = new Tunable[]
        {
            new(Guidance, "Rules for spotting your items", false, v => v.Length <= 1500, v => v.Length == 0 ? "none" : v),
            new(ReviewScore, "How alike an item must be to one you corrected to be re-checked", false,
                v => double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d is >= 0.55 and <= 0.90, v => v),
            new(Muted, "Nudges Delta doesn't send (they stay in the brief and on Today)", true,
                v => v.Length == 0 || v.Split(',').All(Mutable), v => v.Length == 0 ? "none" : string.Join(", ", v.Split(',').Select(NudgeName))),
            new(Limited, "Nudges sent at most once a day", true,
                v => v.Length == 0 || v.Split(',').All(Mutable), v => v.Length == 0 ? "none" : string.Join(", ", v.Split(',').Select(NudgeName))),
            new(MemoryScore, "How close a memory must be to come up in a conversation", false,
                v => double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d is >= 0.10 and <= 0.40, v => v),
            new(MorningBrief, "Morning brief", true, v => Time(v) is { } t && t >= new TimeSpan(5, 0, 0) && t <= new TimeSpan(10, 30, 0), Clock),
            new(EveningBrief, "Evening wrap-up", true, v => Time(v) is { } t && t >= new TimeSpan(17, 0, 0) && t <= new TimeSpan(22, 30, 0), Clock),
        }.ToDictionary(t => t.Key);
        // Changes to settings in DeltaOptions don't survive a restart by themselves.
        foreach (var key in new[] { Guidance, ReviewScore, Muted, Limited, MemoryScore })
        {
            if (Last(key) is { } last)
            {
                Apply(key, last.Value);
            }
        }
    }

    public Tunable? Get(string key) => _tunables.GetValueOrDefault(key);

    /// <summary>The setting's value now, as text.</summary>
    public string Value(string key) => key switch
    {
        Guidance => _options.ExtractionGuidance,
        ReviewScore => _options.ReviewMinScore.ToString("0.00", CultureInfo.InvariantCulture),
        Muted => string.Join(',', _options.MutedNudges),
        Limited => string.Join(',', _options.NudgeLimits),
        MemoryScore => _options.MemoryMinScore.ToString("0.00", CultureInfo.InvariantCulture),
        MorningBrief => Proactive().BriefTimes().Morning.ToString("HH:mm", CultureInfo.InvariantCulture),
        EveningBrief => Proactive().BriefTimes().Evening.ToString("HH:mm", CultureInfo.InvariantCulture),
        _ => throw new ArgumentException($"Not a tunable setting: {key}"),
    };

    /// <summary>Changes a setting (if the value is allowed) and records it. False if it isn't allowed or is already so.</summary>
    public bool Set(string key, string value, TuningBy by, string why, long? suggestionId = null)
    {
        if (Get(key) is not { } t || !t.Valid(value))
        {
            return false;
        }
        var previous = Value(key);
        if (previous == value)
        {
            return false;
        }
        Apply(key, value);
        Record(key, value, previous, by, TuningAction.Set, why, suggestionId);
        return true;
    }

    /// <summary>Puts a setting back to what it was before its last change. False if there's nothing to undo.</summary>
    public bool Undo(string key, string why = "")
    {
        if (Last(key) is not { Action: TuningAction.Set } last || Get(key) is not { } t || !t.Valid(last.Previous))
        {
            return false;
        }
        var now = Value(key);
        Apply(key, last.Previous);
        Record(key, last.Previous, now, TuningBy.User, TuningAction.Undo, why, null);
        return true;
    }

    /// <summary>Whether the user undid a change to this value in the last <paramref name="days"/> (so it isn't made again).</summary>
    public bool WasUndone(string key, string value, int days = 90) =>
        Changes(key).Any(c => c.Action == TuningAction.Undo && c.Previous == value && c.At >= DateTimeOffset.Now.AddDays(-days));

    /// <summary>The most recent change to a setting, if any.</summary>
    public TuningChange? Last(string key) => Changes(key).FirstOrDefault();

    /// <summary>Changes, newest first (all settings if <paramref name="key"/> is null).</summary>
    public List<TuningChange> Changes(string? key = null, int max = 200)
    {
        using var db = LocalDb.Open(_options);
        return [.. db.TuningChanges.AsNoTracking().Where(c => key == null || c.Key == key).OrderByDescending(c => c.Id).Take(max).AsEnumerable()
            .Select(c => c.ToChange())];
    }

    /// <summary>Every tunable setting, its value now, and its last change.</summary>
    public List<TunedSetting> Settings() => [.. _tunables.Values.Select(t =>
    {
        var value = Value(t.Key);
        var last = Last(t.Key);
        return new TunedSetting(t.Key, t.Name, value, t.Describe(value), last is not null, last);
    })];

    // ---- trials: every measurement, whether or not it led to a change -----------------------------------------

    public void RecordTrial(string key, string candidate, TrialOutcome outcome, string detail, int labels = 0)
    {
        using var db = LocalDb.Open(_options);
        db.TuningTrials.Add(new TuningTrial { At = DateTimeOffset.Now, Key = key, Candidate = candidate, Outcome = outcome, Detail = detail, Labels = labels });
        db.SaveChanges();
    }

    /// <summary>Recent trials, newest first (one setting's if <paramref name="key"/> is given).</summary>
    public List<TuningTrial> Trials(string? key = null, int max = 30)
    {
        using var db = LocalDb.Open(_options);
        return [.. db.TuningTrials.AsNoTracking().Where(t => key == null || t.Key == key).OrderByDescending(t => t.Id).Take(max)];
    }

    // ---- names --------------------------------------------------------------------------------------------

    /// <summary>A nudge kind as the user knows it.</summary>
    public static string NudgeName(string kind) => kind switch
    {
        "due" => "things due today",
        "place" => "things to get where you are",
        _ when kind.StartsWith("insight:", StringComparison.Ordinal) => EnumText.Parse<InsightKind>(kind[8..]) switch
        {
            InsightKind.ScheduleConflict => "schedule clashes",
            InsightKind.AwayConflict => "plans while you're away",
            InsightKind.TripLodging => "trips with no place to stay",
            InsightKind.Birthday => "birthdays",
            InsightKind.UnansweredText => "unanswered texts",
            InsightKind.Money => "bills and renewals",
            InsightKind.DeliveryAway => "deliveries while you're away",
            InsightKind.HomeBattery => "low batteries",
            InsightKind.HomeAwayLights => "lights left on",
            InsightKind.Review => "the daily review",
            InsightKind.Pattern => "habits and late payments",
            InsightKind.PackagePickup => "pickups at the post office",
            InsightKind.PackageProblem => "package problems",
            InsightKind.PackageAddress => "packages sent to the wrong address",
            InsightKind.MailPiece => "important mail",
            InsightKind.ColdThread => "emails left waiting",
            InsightKind.Promise => "promises past their date",
            InsightKind.TravelTime => "plans too close together",
            InsightKind.CheckIn => "flight check-in",
            InsightKind.TheirClash => "plans that clash with someone's calendar",
            InsightKind.TheirNeed => "what people usually need from you",
            InsightKind.Budget => "budget categories going over",
            InsightKind.Finance => "money moves from the finance desk",
            InsightKind.Travel => "trip help from the travel desk",
            InsightKind.People => "people to check in with, from the people desk",
            InsightKind.CashPlan => "what's free for the cards on payday",
            { } k => k.Words(),
            null => kind[8..],
        },
        _ => kind,
    };

    private static TimeSpan? Time(string v) =>
        TimeSpan.TryParseExact(v, @"hh\:mm", CultureInfo.InvariantCulture, out var t) && t < TimeSpan.FromDays(1) ? t : null;

    private static string Clock(string v) => Time(v) is { } t ? DateTime.Today.Add(t).ToString("h:mm tt", CultureInfo.InvariantCulture) : v;

    // ---- plumbing -----------------------------------------------------------------------------------------

    private void Apply(string key, string value)
    {
        switch (key)
        {
            case Guidance:
                _options.ExtractionGuidance = value;
                break;
            case ReviewScore:
                _options.ReviewMinScore = double.Parse(value, CultureInfo.InvariantCulture);
                break;
            case Muted:
                _options.MutedNudges = [.. value.Split(',', StringSplitOptions.RemoveEmptyEntries)];
                break;
            case Limited:
                _options.NudgeLimits = [.. value.Split(',', StringSplitOptions.RemoveEmptyEntries)];
                break;
            case MemoryScore:
                _options.MemoryMinScore = double.Parse(value, CultureInfo.InvariantCulture);
                break;
            case MorningBrief or EveningBrief:
                Proactive().SetBriefTime(key == MorningBrief ? BriefKind.Morning : BriefKind.Evening, value);
                break;
        }
    }

    private Proactive Proactive() => _services?.GetService(typeof(Proactive)) as Proactive
        ?? throw new InvalidOperationException("Brief times need Delta's Proactive service.");

    private void Record(string key, string value, string previous, TuningBy by, TuningAction action, string why, long? suggestionId)
    {
        using var db = LocalDb.Open(_options);
        db.TuningChanges.Add(new StoredTuningChange
        {
            Key = key, Value = value, Previous = previous, At = DateTimeOffset.Now, By = by, Action = action, Why = why, SuggestionId = suggestionId,
        });
        db.SaveChanges();
    }
}

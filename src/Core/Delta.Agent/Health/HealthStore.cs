using System.Globalization;
using System.Text;
using System.Text.Json;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>Partial daily health metrics submitted by a single connector (null fields are left untouched during merge).</summary>
public sealed record HealthDailyPatch(
    int? SleepMinutes = null,
    int? DeepMinutes = null,
    int? RemMinutes = null,
    int? SleepScore = null,
    int? BodyBatteryHigh = null,
    int? BodyBatteryLow = null,
    int? BodyBatteryNow = null,
    int? RestingHr = null,
    string? HrvStatus = null,
    double? HrvMs = null,
    int? AvgStress = null,
    int? Steps = null,
    int? ActiveMinutes = null);

/// <summary>Pluggable health data connector (Garmin Connect, Android Health Connect, etc.).</summary>
public interface IHealthConnector
{
    string Name { get; }
    HealthSource Source { get; }
    bool Configured { get; }
    Task<int> SyncAsync(int lookbackDays, CancellationToken ct);
}

/// <summary>
/// Unified multi-source Internal Health System (<see cref="EngineDb"/>). Merges daily metrics field-by-field by source
/// priority (Garmin Connect wins for sleep/Body Battery/HRV/stress/running; Android Health Connect fills gaps or serves as
/// backup; Manual samples enrich weight/BP/etc.), deduplicates overlapping workouts, and generates readiness guidance.
/// </summary>
public sealed class HealthStore(DeltaOptions options)
{
    /// <summary>Priority weight per source for daily/workout merge (higher wins).</summary>
    public static int Priority(HealthSource source) => source switch
    {
        HealthSource.Garmin => 10,
        HealthSource.Manual => 8,
        HealthSource.HealthConnect => 5,
        _ => 1,
    };

    /// <summary>
    /// Merges <paramref name="patch"/> into <see cref="HealthDaily"/> for <paramref name="day"/> using per-field source
    /// priority. Higher-priority sources win; equal-priority updates refresh in place; lower-priority fills only missing fields.
    /// </summary>
    public HealthDaily UpsertDaily(DateOnly day, HealthSource source, HealthDailyPatch patch, DateTimeOffset? now = null)
    {
        using var db = EngineDb.Open(options);
        var row = db.HealthDays.Find(day);
        if (row is null)
        {
            row = new HealthDaily { Day = day };
            db.HealthDays.Add(row);
        }

        var winners = ParseSources(row.SourceSummaryJson);
        var incomingPrio = Priority(source);
        var srcName = source.Name();

        bool CanWrite(string field, bool hasExistingValue)
        {
            if (!hasExistingValue)
            {
                return true;
            }
            if (!winners.TryGetValue(field, out var prevName) || EnumText.Parse<HealthSource>(prevName) is not { } prevSrc)
            {
                return true;
            }
            return incomingPrio >= Priority(prevSrc);
        }

        void Merge<T>(string field, T? incoming, T? current, Action<T?> set) where T : struct
        {
            if (incoming is null)
            {
                return;
            }
            if (CanWrite(field, current.HasValue))
            {
                set(incoming);
                winners[field] = srcName;
            }
        }

        void MergeStr(string field, string? incoming, string? current, Action<string?> set)
        {
            if (string.IsNullOrWhiteSpace(incoming))
            {
                return;
            }
            if (CanWrite(field, !string.IsNullOrWhiteSpace(current)))
            {
                set(incoming.Trim());
                winners[field] = srcName;
            }
        }

        Merge("sleepMinutes", patch.SleepMinutes, row.SleepMinutes, v => row.SleepMinutes = v);
        Merge("deepMinutes", patch.DeepMinutes, row.DeepMinutes, v => row.DeepMinutes = v);
        Merge("remMinutes", patch.RemMinutes, row.RemMinutes, v => row.RemMinutes = v);
        Merge("sleepScore", patch.SleepScore, row.SleepScore, v => row.SleepScore = v);
        Merge("bodyBatteryHigh", patch.BodyBatteryHigh, row.BodyBatteryHigh, v => row.BodyBatteryHigh = v);
        Merge("bodyBatteryLow", patch.BodyBatteryLow, row.BodyBatteryLow, v => row.BodyBatteryLow = v);
        Merge("bodyBatteryNow", patch.BodyBatteryNow, row.BodyBatteryNow, v => row.BodyBatteryNow = v);
        Merge("restingHr", patch.RestingHr, row.RestingHr, v => row.RestingHr = v);
        MergeStr("hrvStatus", patch.HrvStatus, row.HrvStatus, v => row.HrvStatus = v);
        Merge("hrvMs", patch.HrvMs, row.HrvMs, v => row.HrvMs = v);
        Merge("avgStress", patch.AvgStress, row.AvgStress, v => row.AvgStress = v);
        Merge("steps", patch.Steps, row.Steps, v => row.Steps = v);
        Merge("activeMinutes", patch.ActiveMinutes, row.ActiveMinutes, v => row.ActiveMinutes = v);

        row.ReadinessNote = ComputeReadinessNote(row);
        row.SourceSummaryJson = JsonSerializer.Serialize(winners);
        row.Updated = now ?? DateTimeOffset.Now;
        db.SaveChanges();
        return row;
    }

    /// <summary>
    /// Upserts a workout, deduplicating overlapping sessions across different sources (within ±10 min start and ±20%
    /// duration) so Garmin + Health Connect never double-count the same run or ride.
    /// </summary>
    public HealthWorkout UpsertWorkout(string externalId, HealthSource source, DateTimeOffset start, double durationMinutes,
        string activityType, double? distanceMeters = null, int? avgHr = null, int? calories = null, double? trainingLoad = null)
    {
        using var db = EngineDb.Open(options);
        var exact = db.HealthWorkouts.FirstOrDefault(w => w.Source == source && w.ExternalId == externalId);
        if (exact is not null)
        {
            exact.Start = start;
            exact.DurationMinutes = durationMinutes;
            exact.ActivityType = activityType;
            exact.DistanceMeters = distanceMeters ?? exact.DistanceMeters;
            exact.AvgHr = avgHr ?? exact.AvgHr;
            exact.Calories = calories ?? exact.Calories;
            exact.TrainingLoad = trainingLoad ?? exact.TrainingLoad;
            db.SaveChanges();
            return exact;
        }

        // Cross-source overlap deduplication: same window (±10 min start, ±20% duration).
        var from = start.AddMinutes(-10);
        var to = start.AddMinutes(10);
        var overlap = db.HealthWorkouts.Where(w => w.Start >= from && w.Start <= to).AsEnumerable()
            .FirstOrDefault(w => Math.Abs(w.DurationMinutes - durationMinutes) <= Math.Max(3, Math.Max(w.DurationMinutes, durationMinutes) * 0.20));

        if (overlap is not null)
        {
            if (Priority(source) > Priority(overlap.Source))
            {
                overlap.Source = source;
                overlap.ExternalId = externalId;
                overlap.Start = start;
                overlap.DurationMinutes = durationMinutes;
                overlap.ActivityType = activityType;
                overlap.DistanceMeters = distanceMeters ?? overlap.DistanceMeters;
                overlap.AvgHr = avgHr ?? overlap.AvgHr;
                overlap.Calories = calories ?? overlap.Calories;
                overlap.TrainingLoad = trainingLoad ?? overlap.TrainingLoad;
            }
            else
            {
                // Lower-priority source only backfills missing metrics on the existing higher-priority workout.
                overlap.DistanceMeters ??= distanceMeters;
                overlap.AvgHr ??= avgHr;
                overlap.Calories ??= calories;
                overlap.TrainingLoad ??= trainingLoad;
            }
            db.SaveChanges();
            return overlap;
        }

        var row = new HealthWorkout
        {
            ExternalId = externalId,
            Source = source,
            Start = start,
            DurationMinutes = durationMinutes,
            ActivityType = activityType,
            DistanceMeters = distanceMeters,
            AvgHr = avgHr,
            Calories = calories,
            TrainingLoad = trainingLoad,
        };
        db.HealthWorkouts.Add(row);
        db.SaveChanges();
        return row;
    }

    /// <summary>Records an extensible key-value time-series sample (weight, BP, SpO2, caffeine, etc.).</summary>
    public HealthSample AddSample(string metric, double value, string unit, DateTimeOffset recordedAt, HealthSource source)
    {
        using var db = EngineDb.Open(options);
        var row = new HealthSample
        {
            Metric = metric.Trim(),
            Value = value,
            Unit = unit.Trim(),
            RecordedAt = recordedAt,
            Source = source,
        };
        db.HealthSamples.Add(row);
        db.SaveChanges();
        return row;
    }

    public void UpdateConnectorState(string connector, DateTimeOffset? lastSync = null, string? cursor = null, string? error = null)
    {
        using var db = EngineDb.Open(options);
        var row = db.HealthConnectors.Find(connector);
        if (row is null)
        {
            row = new HealthConnectorState { Connector = connector };
            db.HealthConnectors.Add(row);
        }
        if (lastSync is { } ls)
        {
            row.LastSync = ls;
        }
        if (cursor is not null)
        {
            row.Cursor = cursor;
        }
        row.LastError = error ?? "";
        db.SaveChanges();
    }

    public List<HealthConnectorState> Connectors()
    {
        if (!options.Engine)
        {
            return [];
        }
        using var db = EngineDb.Open(options);
        return [.. db.HealthConnectors.AsNoTracking().OrderBy(c => c.Connector)];
    }

    public HealthDaily? Day(DateOnly day)
    {
        if (!options.Engine)
        {
            return null;
        }
        using var db = EngineDb.Open(options);
        return db.HealthDays.AsNoTracking().FirstOrDefault(d => d.Day == day);
    }

    public List<HealthDaily> RecentDays(int days = 7)
    {
        if (!options.Engine)
        {
            return [];
        }
        var since = DateOnly.FromDateTime(DateTime.Today.AddDays(-Math.Max(1, days) + 1));
        using var db = EngineDb.Open(options);
        return [.. db.HealthDays.AsNoTracking().Where(d => d.Day >= since).OrderByDescending(d => d.Day)];
    }

    public List<HealthWorkout> RecentWorkouts(int days = 14)
    {
        if (!options.Engine)
        {
            return [];
        }
        var since = DateTimeOffset.Now.AddDays(-Math.Max(1, days));
        using var db = EngineDb.Open(options);
        return [.. db.HealthWorkouts.AsNoTracking().Where(w => w.Start >= since).OrderByDescending(w => w.Start)];
    }

    public List<HealthSample> RecentSamples(string? metric = null, int days = 30)
    {
        if (!options.Engine)
        {
            return [];
        }
        var since = DateTimeOffset.Now.AddDays(-Math.Max(1, days));
        using var db = EngineDb.Open(options);
        return [.. db.HealthSamples.AsNoTracking()
            .Where(s => s.RecordedAt >= since && (metric == null || s.Metric == metric))
            .OrderByDescending(s => s.RecordedAt)
            .Take(100)];
    }

    /// <summary>True when today's metrics indicate low recovery (sleep &lt; 6h, sleep score &lt; 60, or Body Battery &lt; 35).</summary>
    public static bool IsLowReadiness(HealthDaily? today) =>
        today is not null && (
            (today.SleepMinutes is > 0 and < 360)
            || (today.SleepScore is > 0 and < 60)
            || (today.BodyBatteryNow is > 0 and < 35)
            || (today.HrvStatus is { Length: > 0 } hrv && hrv.Contains("low", StringComparison.OrdinalIgnoreCase)));

    public static string ComputeReadinessNote(HealthDaily d)
    {
        var parts = new List<string>();
        if (d.SleepMinutes is > 0 and var sm)
        {
            parts.Add($"{sm / 60}h {sm % 60:00}m sleep" + (d.SleepScore is { } sc ? $" (score {sc})" : ""));
        }
        if (d.BodyBatteryNow is { } bb)
        {
            parts.Add($"Body Battery {bb}" + (d.BodyBatteryHigh is { } bh ? $"/{bh}" : ""));
        }
        else if (d.BodyBatteryHigh is { } bh)
        {
            parts.Add($"Body Battery peak {bh}");
        }
        if (d.HrvStatus is { Length: > 0 } hrv)
        {
            parts.Add($"HRV {hrv}" + (d.HrvMs is { } ms ? $" ({ms:0}ms)" : ""));
        }
        if (d.RestingHr is { } rhr)
        {
            parts.Add($"RHR {rhr}");
        }
        if (d.Steps is > 0 and var st)
        {
            parts.Add($"{st:N0} steps");
        }
        if (parts.Count == 0)
        {
            return "";
        }
        var prefix = IsLowReadiness(d) ? "Low recovery — " : "";
        return prefix + string.Join(", ", parts);
    }

    /// <summary>Compact human-readable health summary for briefs, specialists, and the <c>healthSummary</c> chat tool.</summary>
    public string Summary(int days = 7)
    {
        var recent = RecentDays(days);
        var workouts = RecentWorkouts(days);
        if (recent.Count == 0 && workouts.Count == 0)
        {
            return "";
        }
        var sb = new StringBuilder();
        if (recent.Count > 0)
        {
            var latest = recent[0];
            sb.Append(CultureInfo.InvariantCulture, $"Latest ({latest.Day:ddd MMM d}): {(latest.ReadinessNote.Length > 0 ? latest.ReadinessNote : "metrics recorded")}.\n");
            var sleepDays = recent.Where(d => d.SleepMinutes is > 0).Select(d => d.SleepMinutes!.Value).ToList();
            var stepDays = recent.Where(d => d.Steps is > 0).Select(d => d.Steps!.Value).ToList();
            if (sleepDays.Count > 1)
            {
                var avg = (int)Math.Round(sleepDays.Average());
                sb.Append(CultureInfo.InvariantCulture, $"{sleepDays.Count}-day avg sleep: {avg / 60}h {avg % 60:00}m");
                if (stepDays.Count > 1)
                {
                    sb.Append(CultureInfo.InvariantCulture, $"; avg steps: {(int)Math.Round(stepDays.Average()):N0}");
                }
                sb.Append(".\n");
            }
        }
        if (workouts.Count > 0)
        {
            sb.Append(CultureInfo.InvariantCulture, $"Recent workouts ({workouts.Count} in {days}d):\n");
            foreach (var w in workouts.Take(6))
            {
                var dist = w.DistanceMeters is > 100 and var dm ? $", {dm / 1609.344:0.1} mi" : "";
                var hr = w.AvgHr is > 0 and var h ? $", avg HR {h}" : "";
                sb.Append(CultureInfo.InvariantCulture, $"- {w.Start:ddd MMM d}: {w.ActivityType} ({w.DurationMinutes:0}m{dist}{hr})\n");
            }
        }
        return sb.ToString().TrimEnd();
    }

    private static Dictionary<string, string> ParseSources(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new(StringComparer.Ordinal);
        }
    }
}

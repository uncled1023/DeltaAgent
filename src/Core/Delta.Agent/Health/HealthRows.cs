using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>Data source for a health metric or workout, used by the source-priority merge engine.</summary>
[JsonConverter(typeof(CamelCaseEnum<HealthSource>))]
public enum HealthSource
{
    Garmin,
    HealthConnect,
    Manual,
}

/// <summary>
/// Canonical merged daily health &amp; recovery snapshot (<see cref="Data.EngineDb.HealthDays"/>). The change log has what the
/// user types in, not what a source sends (<see cref="HealthStore"/> writes that unlogged).
/// </summary>
[Logged("healthDay", "Health for a day", nameof(Day), Quiet = [nameof(ReadinessNote), nameof(SourceSummaryJson), nameof(Updated)])]
public sealed class HealthDaily
{
    [Key]
    public DateOnly Day { get; set; }

    public int? SleepMinutes { get; set; }

    public int? DeepMinutes { get; set; }

    public int? RemMinutes { get; set; }

    public int? SleepScore { get; set; }

    public int? BodyBatteryHigh { get; set; }

    public int? BodyBatteryLow { get; set; }

    public int? BodyBatteryNow { get; set; }

    public int? RestingHr { get; set; }

    public string? HrvStatus { get; set; }

    public double? HrvMs { get; set; }

    public int? AvgStress { get; set; }

    public int? Steps { get; set; }

    public int? ActiveMinutes { get; set; }

    public string ReadinessNote { get; set; } = "";

    /// <summary>JSON map of field name -> winning <see cref="HealthSource"/> name, for deterministic priority merging.</summary>
    public string SourceSummaryJson { get; set; } = "{}";

    public DateTimeOffset Updated { get; set; }
}

/// <summary>A deduplicated workout or activity session (<see cref="Data.EngineDb.HealthWorkouts"/>).</summary>
[Logged("workout", "Workout", nameof(ActivityType), Quiet = [nameof(ExternalId)])]
[Microsoft.EntityFrameworkCore.Index(nameof(Source), nameof(ExternalId), IsUnique = true)]
[Microsoft.EntityFrameworkCore.Index(nameof(Start))]
public sealed class HealthWorkout
{
    public long Id { get; set; }

    public required string ExternalId { get; set; }

    public HealthSource Source { get; set; }

    public DateTimeOffset Start { get; set; }

    public double DurationMinutes { get; set; }

    public required string ActivityType { get; set; }

    public double? DistanceMeters { get; set; }

    public int? AvgHr { get; set; }

    public int? Calories { get; set; }

    public double? TrainingLoad { get; set; }
}

/// <summary>Extensible key-value time-series health sample (<see cref="Data.EngineDb.HealthSamples"/>: weight, BP, SpO2, caffeine...).</summary>
[Microsoft.EntityFrameworkCore.Index(nameof(Metric), nameof(RecordedAt))]
public sealed class HealthSample
{
    public long Id { get; set; }

    public required string Metric { get; set; }

    public double Value { get; set; }

    public string Unit { get; set; } = "";

    public DateTimeOffset RecordedAt { get; set; }

    public HealthSource Source { get; set; }
}

/// <summary>Sync state and last error for one health connector (<see cref="Data.EngineDb.HealthConnectors"/>).</summary>
[PrimaryKey(nameof(Connector))]
[Logged("healthSource", "Where health comes from", nameof(Connector), Quiet = [nameof(LastSync), nameof(Cursor), nameof(LastError)])]
public sealed class HealthConnectorState
{
    public required string Connector { get; set; }

    public DateTimeOffset? LastSync { get; set; }

    public string Cursor { get; set; } = "";

    public string LastError { get; set; } = "";

    public bool Enabled { get; set; } = true;
}

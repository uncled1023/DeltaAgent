using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>The two briefs of a day: the morning brief and the evening wrap-up.</summary>
[JsonConverter(typeof(CamelCaseEnum<BriefKind>))]
public enum BriefKind
{
    Morning,
    Evening,
}

/// <summary>A day's brief of one kind, as written (Today shows the latest; a rewrite replaces it).</summary>
[PrimaryKey(nameof(Day), nameof(Kind))]
public sealed class StoredBrief
{
    /// <summary>The user's day it was written for.</summary>
    public DateOnly Day { get; set; }

    public BriefKind Kind { get; set; }

    public DateTimeOffset Time { get; set; }

    public string Blurb { get; set; } = "";

    public List<BriefItem> Items { get; set; } = [];

    /// <summary>The Sealed workspaces' own parts, shown under it (null: none were asked).</summary>
    public List<BriefPart>? Parts { get; set; }

    /// <summary>The notices it was written from, by global id (null: written before briefs kept them).</summary>
    public List<string>? NoticedIds { get; set; }

    /// <summary>The compartments its writer saw in full (null: written before briefs kept them).</summary>
    public List<string>? SeenInFull { get; set; }

    public Brief ToBrief() => new(Kind, Time, Blurb, Items, Parts, NoticedIds, SeenInFull);

    public static StoredBrief Of(DateOnly day, Brief brief) => new()
    {
        Day = day, Kind = brief.Kind, Time = brief.Time, Blurb = brief.Blurb, Items = brief.Items, Parts = brief.Parts,
        NoticedIds = brief.NoticedIds, SeenInFull = brief.SeenInFull,
    };
}

/// <summary>A day's brief of one kind going out at its hour: once a day, even if sending it fails part way.</summary>
[PrimaryKey(nameof(Day), nameof(Kind))]
public sealed class BriefSend
{
    public DateOnly Day { get; set; }

    public BriefKind Kind { get; set; }

    /// <summary>It went out (false: it was being sent when Delta stopped).</summary>
    public bool Sent { get; set; }
}

/// <summary>When the user wants a brief to go out, on their clock (unset: appsettings' time).</summary>
public sealed class BriefTime
{
    [Key]
    public BriefKind Kind { get; set; }

    public TimeOnly At { get; set; }
}

/// <summary>A day Delta wished the user a happy birthday: never twice that day, a restart or not.</summary>
public sealed class BirthdayWish
{
    [Key]
    public DateOnly Day { get; set; }
}

/// <summary>How many times Delta interrupted the user on a day (everything: what can't wait counts too).</summary>
public sealed class InterruptionCount
{
    [Key]
    public DateOnly Day { get; set; }

    public int Count { get; set; }
}

/// <summary>How many nudges of a kind went out on a day (a kind limited to one a day: its first only).</summary>
[PrimaryKey(nameof(Day), nameof(Kind))]
public sealed class NudgeKindCount
{
    public DateOnly Day { get; set; }

    /// <summary>What it was about (<see cref="Proactive.NudgeKind"/>).</summary>
    public string Kind { get; set; } = "";

    public int Count { get; set; }
}

/// <summary>When Delta last nudged the user at a store: not again there for a while.</summary>
public sealed class PlaceNudge
{
    [Key]
    public long PlaceId { get; set; }

    public DateTimeOffset At { get; set; }
}

/// <summary>"Check-in is open" sent for a flight, by its booking's key (stable across re-reads of the email).</summary>
public sealed class FlightCheckIn
{
    [Key]
    public string BookingKey { get; set; } = "";

    public DateTimeOffset At { get; set; }
}

/// <summary>A flight's status as Delta last told the user of it, so only a change is told.</summary>
public sealed class FlightStatusSeen
{
    [Key]
    public long BookingId { get; set; }

    public required FlightState State { get; set; }
}

/// <summary>
/// "Time to leave" for a booking, as worked out so far: when it was checked, when to leave, and when the user was told. By
/// what the booking is (its kind, when it starts and its title, lowercase): stable across re-reads of the email, unlike its id.
/// </summary>
[PrimaryKey(nameof(Kind), nameof(Starts), nameof(Title))]
public sealed class LeaveCheck
{
    public BookingKind Kind { get; set; }

    public DateTimeOffset Starts { get; set; }

    public string Title { get; set; } = "";

    public DateTimeOffset Checked { get; set; }

    public DateTimeOffset? LeaveBy { get; set; }

    /// <summary>When the user was told to leave (null: not yet).</summary>
    public DateTimeOffset? Alerted { get; set; }

    /// <summary>The time to leave they were last told.</summary>
    public DateTimeOffset? AlertedLeaveBy { get; set; }
}

/// <summary>Something the user put off with Later…, hidden until their time, then brought back once (every process's own).</summary>
[Logged("later", "Put off", nameof(Title))]
public sealed class LaterItem
{
    /// <summary>What it is ("loop:12", "insight:4").</summary>
    [Key]
    public string Subject { get; set; } = "";

    /// <summary>When it comes back, on the user's clock.</summary>
    public WallTime Until { get; set; }

    public string Title { get; set; } = "";

    public DateTimeOffset Created { get; set; }
}

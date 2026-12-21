using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>Something Delta does on a schedule because the user kept it (from a habit it noticed, or asked for).</summary>
[Logged("routine", "Routine", nameof(What))]
public sealed class Routine
{
    public long Id { get; set; }

    public RoutineKind Kind { get; set; }

    /// <summary>The alarm's label, or the home command ("turn off the porch lights").</summary>
    public required string What { get; set; }

    /// <summary>The time of day.</summary>
    public TimeOnly At { get; set; }

    public RoutineDays Days { get; set; }

    public DateTimeOffset Created { get; set; }

    /// <summary>The suggestion it was kept from.</summary>
    public long? SuggestionId { get; set; }

    /// <summary>Stopped by the user (kept, so the habit isn't offered again).</summary>
    public bool Removed { get; set; }

    /// <summary>The days it has been done.</summary>
    public List<RoutineRun> Runs { get; set; } = [];

    public bool On(DayOfWeek day) => Days switch
    {
        RoutineDays.Daily => true,
        RoutineDays.Weekdays => day is not (DayOfWeek.Saturday or DayOfWeek.Sunday),
        RoutineDays.Weekends => day is DayOfWeek.Saturday or DayOfWeek.Sunday,
        var only => only - RoutineDays.Sunday == (int)day,
    };

    /// <summary>"Every weekday at 6:30 AM: alarm (Gym)".</summary>
    public string Describe() =>
        $"{(Days switch { RoutineDays.Daily => "Every day", RoutineDays.Weekdays => "Every weekday", RoutineDays.Weekends => "Weekends", _ => $"Every {Days}" })} at " +
        $"{At.ToString("h:mm tt", CultureInfo.InvariantCulture)}: " +
        (Kind == RoutineKind.Alarm ? $"alarm{(What.Length > 0 ? $" ({What})" : "")}" : $"\"{What}\"");

    /// <summary>
    /// The value a "routine" suggestion carries (<c>{"kind": "alarm", "what": "", "minutes": 390, "days": "weekdays"}</c>), and
    /// back: the time in minutes after midnight, the kind and days by name.
    /// </summary>
    public static string Encode(RoutineKind kind, string what, TimeOnly at, RoutineDays days) =>
        JsonSerializer.Serialize(new { kind, what, minutes = (int)at.ToTimeSpan().TotalMinutes, days });

    public static (RoutineKind Kind, string What, TimeOnly At, RoutineDays Days)? Decode(string? value)
    {
        try
        {
            using var doc = JsonDocument.Parse(value ?? "");
            var r = doc.RootElement;
            return EnumText.Parse<RoutineKind>(r.GetProperty("kind").GetString()) is { } kind
                && EnumText.Parse<RoutineDays>(r.GetProperty("days").GetString() ?? "daily") is { } days
                && r.GetProperty("minutes").GetInt32() is >= 0 and < 1440 and var minutes
                ? (kind, r.GetProperty("what").GetString() ?? "", TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(minutes)), days)
                : null;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }
}

/// <summary>What a routine does.</summary>
[JsonConverter(typeof(CamelCaseEnum<RoutineKind>))]
public enum RoutineKind
{
    /// <summary>Sets the phone's alarm (kept by Delta, which reaches the user's devices).</summary>
    Alarm,

    /// <summary>A Home Assistant command, as if the user said it (kept by the workspace that runs the house).</summary>
    Home,
}

/// <summary>Which days a routine is on: every day, weekdays, weekends, or one day of the week.</summary>
[JsonConverter(typeof(CamelCaseEnum<RoutineDays>))]
public enum RoutineDays
{
    Daily,
    Weekdays,
    Weekends,
    Sunday,
    Monday,
    Tuesday,
    Wednesday,
    Thursday,
    Friday,
    Saturday,
}

/// <summary>A day a routine was done, and what came of it.</summary>
[PrimaryKey(nameof(RoutineId), nameof(Day))]
public sealed class RoutineRun
{
    public long RoutineId { get; set; }

    public DateOnly Day { get; set; }

    public DateTimeOffset At { get; set; }

    public required string Result { get; set; }
}

/// <summary>
/// Routines the user kept (<see cref="LocalDb.Routines"/>), and which days each has been done. A habit Delta notices ("you
/// set a 6:30 alarm every weekday") is offered as a suggestion; keeping it lands here, and <see cref="RoutineRunner"/> carries
/// it out.
/// </summary>
public sealed class Routines(DeltaOptions options)
{
    public Routine Add(RoutineKind kind, string what, TimeOnly at, RoutineDays days, long? suggestionId = null)
    {
        var routine = new Routine { Kind = kind, What = what, At = at, Days = days, Created = DateTimeOffset.Now, SuggestionId = suggestionId };
        using var db = LocalDb.Open(options);
        db.Routines.Add(routine);
        db.SaveChanges();
        return routine;
    }

    /// <summary>The routines running, earliest in the day first.</summary>
    public List<Routine> All()
    {
        using var db = LocalDb.Open(options);
        return [.. db.Routines.AsNoTracking().Where(r => !r.Removed).OrderBy(r => r.At)];
    }

    public bool Remove(long id)
    {
        using var db = LocalDb.Open(options);
        return db.Routines.Where(r => r.Id == id && !r.Removed).ExecuteUpdate(set => set.SetProperty(r => r.Removed, true)) == 1;
    }

    /// <summary>Whether it was already done for that day.</summary>
    public bool Done(long id, DateOnly day)
    {
        using var db = LocalDb.Open(options);
        return db.RoutineRuns.Any(r => r.RoutineId == id && r.Day == day);
    }

    /// <summary>Notes it done for that day (again: what came of it the last time).</summary>
    public void MarkDone(long id, DateOnly day, string result)
    {
        using var db = LocalDb.Open(options);
        var run = db.RoutineRuns.Find(id, day) ?? db.RoutineRuns.Add(new RoutineRun { RoutineId = id, Day = day, Result = result }).Entity;
        run.At = DateTimeOffset.Now;
        run.Result = result;
        db.SaveChanges();
    }
}

/// <summary>
/// Carries out the routines: an alarm is put on the phone in the 12 hours before it goes off (through the Delta app, else
/// Home Assistant, like asking for one in chat), so a repeating habit needs no Clock-app setup; a home command runs at its
/// time (within 10 minutes; skipped if Delta was down then, rather than run late).
/// </summary>
public sealed class RoutineRunner(Routines routines, DeltaTools tools, DeltaOptions options, ILogger<RoutineRunner> log) : Job
{
    private readonly TimeZoneInfo _zone = TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PassAsync(TimeZoneInfo.ConvertTime(DateTimeOffset.Now, _zone), stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Routines failed.");
            }
            await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);
        }
    }

    /// <summary>The routine's next occurrence at or after <paramref name="now"/> (today or a later day it's on).</summary>
    public static DateTime Next(Routine r, DateTime now)
    {
        for (var d = 0; d < 8; d++)
        {
            var at = now.Date.AddDays(d).Add(r.At.ToTimeSpan());
            if (at > now && r.On(at.DayOfWeek))
            {
                return at;
            }
        }
        return DateTime.MaxValue;
    }

    public async Task PassAsync(DateTimeOffset now, CancellationToken ct)
    {
        var local = now.DateTime;
        foreach (var r in routines.All())
        {
            if (r.Kind == RoutineKind.Alarm)
            {
                var next = Next(r, local);
                var day = DateOnly.FromDateTime(next.Date);
                if (next - local <= TimeSpan.FromHours(12) && !routines.Done(r.Id, day))
                {
                    var result = await tools.RunAsync("setAlarm", Input(("time", next.ToString("HH:mm", CultureInfo.InvariantCulture)), ("label", r.What)), ct);
                    if (!result.Contains("fail", StringComparison.OrdinalIgnoreCase) && !result.Contains("couldn't", StringComparison.OrdinalIgnoreCase))
                    {
                        routines.MarkDone(r.Id, day, result);
                        log.LogInformation("Routine {Id}: {Result}", r.Id, result);
                    }
                }
            }
            else if (r.Kind == RoutineKind.Home && r.On(local.DayOfWeek))
            {
                var at = local.Date.Add(r.At.ToTimeSpan());
                var day = DateOnly.FromDateTime(local.Date);
                if (local >= at && local - at < TimeSpan.FromMinutes(10) && !routines.Done(r.Id, day))
                {
                    var result = await tools.RunAsync("homeControl", Input(("command", r.What)), ct);
                    routines.MarkDone(r.Id, day, result);
                    log.LogInformation("Routine {Id} ({What}): {Result}", r.Id, r.What, result);
                }
            }
        }
    }

    private static Dictionary<string, JsonElement> Input(params (string Name, string Value)[] values) =>
        values.ToDictionary(v => v.Name, v => JsonSerializer.SerializeToElement(v.Value));
}

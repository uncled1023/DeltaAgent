using System.Collections.Concurrent;
using Delta.Agent.Data;
using Delta.Door;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>
/// How many tokens a day another person's Delta may use on the install's Claude key (docs/architecture/household.md). Whoever
/// runs the install sets it. It's in the front door's plan, which every Delta reads and only Delta Host can change, so it
/// isn't one of the person's own budgets (<see cref="DeltaSettings"/>), which they may set as they like below it. It covers
/// everything together: chat, background reading and guests. The local model is free.
/// </summary>
public static class DailyLimit
{
    private static readonly ConcurrentDictionary<string, long?> LastRead = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The limit as it is now; null when there's none (always, for whoever runs the install).</summary>
    public static long? Of(DeltaOptions options)
    {
        if (options.RunsInstall)
        {
            return null;
        }
        var key = $"{options.InstallDirectory}|{options.Person}";
        try
        {
            // Not in the plan: they were just removed, and this Delta is about to stop.
            return LastRead[key] = DoorPlan.Load(options.InstallDirectory)?.Find(options.Person) is { } person ? person.DailyTokens : 0;
        }
        catch (IOException) when (LastRead.TryGetValue(key, out var last))
        {
            return last;  // Host is writing it just now
        }
    }

    /// <summary>Everything asked of Claude today, counted as the budgets count it.</summary>
    public static long UsedToday(DeltaOptions options)
    {
        using var db = LocalDb.Open(options);
        var today = DateOnly.FromDateTime(DateTime.Now);
        return db.UsageDays.AsNoTracking().FirstOrDefault(u => u.Day == today)?.Counted ?? 0;
    }

    public static bool Reached(DeltaOptions options) => Of(options) is { } limit && UsedToday(options) >= limit;
}

/// <summary>Today's limit on the install's key is used up. Background work waits as it does for its own budget.</summary>
public sealed class DailyLimitException() : BackgroundPausedException("Today's limit on this server is used up, so Claude is paused until midnight.");

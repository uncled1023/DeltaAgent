using System.Collections.Concurrent;
using System.Text.Json;
using Delta.Agent.Data;
using Delta.Door;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>
/// How many tokens a day another person's Delta may use on the install's Claude key (docs/architecture/household.md). Whoever
/// runs the install sets it. It's in the front door's plan, which every Delta reads and only Delta Host can change, so it
/// isn't one of the person's own budgets (<see cref="DeltaSettings"/>), which they may set as they like below it. It covers
/// everything together: chat, background reading and guests, and their workspaces here that use the same key. The local model is free.
/// </summary>
public static class DailyLimit
{
    private static readonly ConcurrentDictionary<string, long?> LastRead = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The limit as it is now; null when there's none (always, for whoever runs the install).</summary>
    public static long? Of(DeltaOptions options)
    {
        if (options.Metered is not { } metered)
        {
            return null;
        }
        var key = $"{metered.Install}|{metered.Person}";
        try
        {
            // Not in the plan: they were just removed, and this Delta is about to stop.
            return LastRead[key] = DoorPlan.Load(metered.Install)?.Find(metered.Person) is { } person ? person.DailyTokens : 0;
        }
        catch (IOException) when (LastRead.TryGetValue(key, out var last))
        {
            return last;  // Host is writing it just now
        }
    }

    /// <summary>Everything asked of Claude today, counted as the budgets count it: here, and by the rest of what's theirs on this server.</summary>
    public static long UsedToday(DeltaOptions options)
    {
        using var db = LocalDb.Open(options);
        var today = DateOnly.FromDateTime(DateTime.Now);
        var here = db.UsageDays.AsNoTracking().FirstOrDefault(u => u.Day == today)?.Counted ?? 0;
        return here + (options.Metered is { } metered ? Others(metered, today) : 0);
    }

    /// <summary>
    /// Where each of someone's processes says what it used today. In their own folder: their Delta's account may write there,
    /// and Delta Host lets their workspaces' in (nothing else in the folder).
    /// </summary>
    public static string Folder(string install, string person) => Path.Combine(DoorPlan.PersonFolder(install, person), "usage");

    private static string FileOf(Metered m) => Path.Combine(Folder(m.Install, m.Person), $"{(m.Workspace.Length > 0 ? $"workspace-{m.Workspace}" : "delta")}.json");

    private sealed record Said(DateOnly Day, long Counted);

    private static readonly ConcurrentDictionary<string, Said> LastSaid = new(StringComparer.OrdinalIgnoreCase);

    private static long Others(Metered metered, DateOnly today)
    {
        var folder = Folder(metered.Install, metered.Person);
        if (!Directory.Exists(folder))
        {
            return 0;
        }
        var own = FileOf(metered);
        var total = 0L;
        foreach (var file in Directory.EnumerateFiles(folder, "*.json").Where(f => !string.Equals(f, own, StringComparison.OrdinalIgnoreCase)))
        {
            Said? said;
            try
            {
                LastSaid[file] = said = JsonSerializer.Deserialize<Said>(File.ReadAllText(file)) ?? new Said(today, 0);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                LastSaid.TryGetValue(file, out said);  // it's being written just now
            }
            total += said is not null && said.Day == today ? Math.Max(0, said.Counted) : 0;
        }
        return total;
    }

    /// <summary>Tells the rest of what's theirs how much this one has used of the day.</summary>
    public static void Say(DeltaOptions options, DateOnly day, long counted)
    {
        if (options.Metered is not { } metered || day != DateOnly.FromDateTime(DateTime.Now))
        {
            return;
        }
        var path = FileOf(metered);
        try
        {
            if (!Directory.Exists(Path.GetDirectoryName(path)))
            {
                return;  // Host makes it, so that it's Host who says who may write there
            }
            var temp = $"{path}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new Said(day, counted)));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Being read just now: the next call says it, with this one in it.
        }
    }

    public static bool Reached(DeltaOptions options) => Of(options) is { } limit && UsedToday(options) >= limit;
}

/// <summary>Today's limit on the install's key is used up. Background work waits as it does for its own budget.</summary>
public sealed class DailyLimitException() : BackgroundPausedException("Today's limit on this server is used up, so Claude is paused until midnight.");

using System.Globalization;
using Delta.Agent.Compartments;

namespace Delta.Agent;

/// <summary>Model calls counted together: whose, when, on what, and what they came to.</summary>
/// <param name="Place">Delta, or the workspace that made them.</param>
/// <param name="Hour">The hour of the day, or <see cref="UsageByJob.NoHour"/> when only the day is known.</param>
/// <param name="Job">What they were for (<see cref="Store.Jobs"/>), or null in the rows by hour.</param>
/// <param name="CostNanos">In billionths of a dollar; null when the model has no known price.</param>
public sealed record UsageRow(string Place, DateOnly Day, int Hour, string? Job, ModelEngine Engine, string Model, CallEffort Effort,
    long Requests, long Input, long Output, long CacheRead, long CacheWrite, long Searches, long? CostNanos)
{
    public long Tokens => Input + Output + CacheRead + CacheWrite;

    public static UsageRow Of(string place, UsageByJob u) => new(place, u.Day, u.Hour, u.Job, u.Engine, u.Model, u.Effort,
        u.Requests, u.InputTokens, u.OutputTokens, u.CacheReadTokens, u.CacheWriteTokens, u.Searches, u.Cost);

    /// <summary>Rows added up under the first one's names. What isn't priced adds nothing; null only when none of it is.</summary>
    public static UsageRow Sum(IEnumerable<UsageRow> rows)
    {
        var all = rows.ToList();
        return all[0] with
        {
            Requests = all.Sum(r => r.Requests), Input = all.Sum(r => r.Input), Output = all.Sum(r => r.Output), CacheRead = all.Sum(r => r.CacheRead),
            CacheWrite = all.Sum(r => r.CacheWrite), Searches = all.Sum(r => r.Searches),
            CostNanos = all.All(r => r.CostNanos is null) ? null : all.Sum(r => r.CostNanos ?? 0),
        };
    }
}

/// <summary>How the usage page's bars are cut.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(CamelCaseEnum<UsageStep>))]
public enum UsageStep
{
    Hour,
    Day,
    Month,
}

/// <summary>
/// The usage page's numbers (docs/architecture/delta.md, "Usage"): every model call Delta and each workspace made from one day
/// through another, by hour, day or month and by engine, model and effort, and the same days by what the calls were for. The
/// page adds them up however it's asked to split them.
/// </summary>
public static class UsageReport
{
    /// <summary>The most days one report covers (a workspace sends as many), and the most by the hour.</summary>
    public const int MaxDays = 400, MaxHourDays = 31;

    public sealed record Request(DateOnly From, DateOnly To, UsageStep By);

    /// <param name="Cost">In dollars; null when none of it is priced.</param>
    /// <param name="Unpriced">The tokens the cost leaves out: their model has no known price.</param>
    public sealed record Figures(long Requests, long Input, long Output, long CacheRead, long CacheWrite, long Searches, decimal? Cost, long Unpriced)
    {
        public static Figures Of(IReadOnlyCollection<UsageRow> rows)
        {
            var sum = UsageRow.Sum(rows);
            return new(sum.Requests, sum.Input, sum.Output, sum.CacheRead, sum.CacheWrite, sum.Searches,
                sum.CostNanos / 1_000_000_000m, rows.Where(r => r.CostNanos is null).Sum(r => r.Tokens));
        }
    }

    /// <param name="At">Its hour (2026-12-22T14), day or month; null for what's only known by its day in a report by the hour.</param>
    public sealed record Bucket(string Place, string? At, ModelEngine Engine, string Model, CallEffort Effort, Figures Figures);

    public sealed record JobRow(string Place, string Job, ModelEngine Engine, string Model, CallEffort Effort, Figures Figures);

    /// <param name="Reported">Whether any usage has come from it: one on an older version sends none.</param>
    public sealed record Place(string Id, bool Reported);

    public sealed record Report(DateOnly From, DateOnly To, UsageStep By, DateOnly Today, IReadOnlyList<Place> Places,
        IReadOnlyList<Bucket> Buckets, IReadOnlyList<JobRow> Jobs);

    /// <summary>What was asked for, or null and why not. With nothing said: the last 30 days, by day.</summary>
    public static Request? Ask(string? from, string? to, string? by, DateOnly today, out string? problem)
    {
        problem = null;
        if (!Day(to, today, out var end) || !Day(from, end.AddDays(-29), out var start))
        {
            problem = "from and to are days, like 2026-12-22.";
            return null;
        }
        UsageStep? step = by switch { null or "" or "day" => UsageStep.Day, "hour" => UsageStep.Hour, "month" => UsageStep.Month, _ => null };
        var days = end.DayNumber - start.DayNumber + 1;
        problem = step is null ? "by is hour, day or month."
            : days < 1 ? "from is after to."
            : days > MaxDays ? $"That's more than {MaxDays} days."
            : step == UsageStep.Hour && days > MaxHourDays ? $"By the hour, it's at most {MaxHourDays} days."
            : null;
        return problem is null ? new Request(start, end, step!.Value) : null;
    }

    private static bool Day(string? text, DateOnly otherwise, out DateOnly day)
    {
        day = otherwise;
        return string.IsNullOrEmpty(text) || DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
    }

    /// <param name="own">Delta's own rows.</param>
    /// <param name="others">The workspaces' (<see cref="Picture.UsageProjector"/>).</param>
    /// <param name="workspaces">Every workspace Delta hears from.</param>
    /// <param name="reported">Those whose usage has come.</param>
    public static Report Make(Request asked, DateOnly today, IEnumerable<UsageByJob> own, IReadOnlyCollection<UsageRow> others,
        IEnumerable<string> workspaces, IReadOnlyCollection<string> reported)
    {
        var mine = own.Select(u => UsageRow.Of(Owners.Delta, u)).ToList();
        // A workspace sends its models as code words; one Delta runs too is shown by the name it has here.
        var names = mine.Select(r => r.Model).Distinct().GroupBy(Picture.UsageProjector.Word).ToDictionary(g => g.Key, g => g.First());
        var theirs = others.Select(r => r with { Model = names.GetValueOrDefault(r.Model, r.Model) }).ToList();
        var buckets = mine.Concat(theirs.Where(r => r.Job is null))
            .GroupBy(r => (r.Place, At: At(r, asked.By), r.Engine, r.Model, r.Effort))
            .Select(g => new Bucket(g.Key.Place, g.Key.At, g.Key.Engine, g.Key.Model, g.Key.Effort, Figures.Of([.. g])))
            .OrderBy(b => b.At, StringComparer.Ordinal).ThenBy(b => b.Place, StringComparer.Ordinal).ThenBy(b => b.Model, StringComparer.Ordinal);
        var jobs = mine.Concat(theirs.Where(r => r.Job is not null))
            .GroupBy(r => (r.Place, Job: Picture.UsageProjector.JobName(r.Job!), r.Engine, r.Model, r.Effort))
            .Select(g => new JobRow(g.Key.Place, g.Key.Job, g.Key.Engine, g.Key.Model, g.Key.Effort, Figures.Of([.. g])))
            .OrderBy(j => j.Place, StringComparer.Ordinal).ThenBy(j => j.Job, StringComparer.Ordinal).ThenBy(j => j.Model, StringComparer.Ordinal);
        var places = workspaces.Concat(reported).Distinct().Where(w => w != Owners.Delta).Order(StringComparer.Ordinal)
            .Select(w => new Place(w, reported.Contains(w))).Prepend(new Place(Owners.Delta, true));
        return new(asked.From, asked.To, asked.By, today, [.. places], [.. buckets], [.. jobs]);
    }

    private static string? At(UsageRow r, UsageStep by) => by switch
    {
        UsageStep.Month => r.Day.ToString("yyyy-MM", CultureInfo.InvariantCulture),
        UsageStep.Day => r.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        _ => r.Hour == UsageByJob.NoHour ? null : string.Create(CultureInfo.InvariantCulture, $"{r.Day:yyyy-MM-dd}T{r.Hour:00}"),
    };
}

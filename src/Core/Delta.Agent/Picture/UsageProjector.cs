using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Delta.Agent.Compartments;

namespace Delta.Agent.Picture;

/// <summary>
/// This workspace's model calls, a record a day, for Delta's usage page (<see cref="UsageReport"/>): by hour, engine, model and
/// effort, and by what they were for, with what they cost. Structure only and in <see cref="SealedShape"/>'s terms (numbers and
/// code words), so a Sealed workspace's goes too: a job goes without the part after its colon (which desk it was), and a model
/// as a code word.
/// </summary>
public sealed partial class UsageProjector(Owners owners, Store store) : IProjector
{
    /// <summary>Days that can't change any more, as they were sent: only today and yesterday are read again each round.</summary>
    private readonly Dictionary<DateOnly, PictureRecord> _past = [];

    private DateOnly? _read;

    public string Kind => RecordKinds.Usage;

    public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var oldest = today.AddDays(1 - UsageReport.MaxDays);
        lock (_past)
        {
            // From the day before the last read: a call that began before midnight is counted after it.
            var from = _read is { } last && last.AddDays(-1) > oldest ? last.AddDays(-1) : oldest;
            foreach (var day in store.Usage(from, DateOnly.MaxValue).GroupBy(u => u.Day))
            {
                _past[day.Key] = Record(day.Key, [.. day]);
            }
            foreach (var old in _past.Keys.Where(d => d < oldest).ToList())
            {
                _past.Remove(old);
            }
            _read = today;
            return Task.FromResult<IReadOnlyList<PictureRecord>?>([.. _past.OrderBy(d => d.Key).Select(d => d.Value)]);
        }
    }

    private PictureRecord Record(DateOnly day, IReadOnlyList<UsageByJob> calls)
    {
        var rows = calls.Select(u => UsageRow.Of(owners.Self, u)).Select(r => r with { Model = Word(r.Model), Job = Word(JobName(r.Job!)) }).ToList();
        var structure = new JsonObject
        {
            ["kind"] = "usage",
            ["day"] = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["hours"] = new JsonArray([.. rows.GroupBy(r => (r.Hour, r.Engine, r.Model, r.Effort)).OrderBy(g => g.Key).Select(g =>
            {
                var row = Row(UsageRow.Sum(g));
                row["hour"] = g.Key.Hour;
                return (JsonNode)row;
            })]),
            ["jobs"] = new JsonArray([.. rows.GroupBy(r => (r.Job, r.Engine, r.Model, r.Effort)).OrderBy(g => g.Key).Select(g =>
            {
                var row = Row(UsageRow.Sum(g));
                row["job"] = g.Key.Job;
                return (JsonNode)row;
            })]),
        };
        return new PictureRecord(ItemId.Of(owners.Self, Kind, day.ToString("yyyyMMdd", CultureInfo.InvariantCulture)), structure, null, Label.None, null);
    }

    private static JsonObject Row(UsageRow r) => new()
    {
        ["engine"] = r.Engine.Name(), ["model"] = r.Model, ["effort"] = r.Effort.Name(), ["requests"] = r.Requests, ["input"] = r.Input,
        ["output"] = r.Output, ["cacheRead"] = r.CacheRead, ["cacheWrite"] = r.CacheWrite, ["searches"] = r.Searches, ["costNanos"] = r.CostNanos,
    };

    /// <summary>A record's rows, by hour (no job) and by job (no hour), when its day is in the range.</summary>
    public static IEnumerable<UsageRow> Read(PictureRecord r, DateOnly from, DateOnly to)
    {
        if (!DateOnly.TryParseExact((string?)r.Structure["day"], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) || day < from || day > to)
        {
            return [];
        }
        IEnumerable<UsageRow> Rows(string list) => (r.Structure[list] as JsonArray ?? []).OfType<JsonObject>().Select(o => new UsageRow(
            r.Owner, day, (int?)o["hour"] ?? UsageByJob.NoHour, (string?)o["job"],
            EnumText.Parse<ModelEngine>((string?)o["engine"]) ?? ModelEngine.Ollama, (string?)o["model"] ?? "", EnumText.Parse<CallEffort>((string?)o["effort"]) ?? CallEffort.Unknown,
            Count(o, "requests"), Count(o, "input"), Count(o, "output"), Count(o, "cacheRead"), Count(o, "cacheWrite"), Count(o, "searches"), (long?)o["costNanos"]));
        return Rows("hours").Concat(Rows("jobs"));
    }

    private static long Count(JsonObject o, string name) => (long?)o[name] ?? 0;

    /// <summary>A job without which desk or schedule it was for ("specialist:finance" is "specialist").</summary>
    public static string JobName(string job) => job.Split(':', 2)[0];

    /// <summary>A name as a code word (<see cref="SealedShape.Word"/>): "ministral-3:3b" is "ministral-3-3b".</summary>
    public static string Word(string name)
    {
        var word = NotWord().Replace(name, "-").Trim('-');
        word = word.Length > 0 && char.IsAsciiLetter(word[0]) ? char.ToLowerInvariant(word[0]) + word[1..] : "m-" + word;
        word = (word.Length > 32 ? word[..32] : word).TrimEnd('-');
        return word == "m" ? "model" : word;
    }

    [GeneratedRegex("[^a-zA-Z0-9]+")]
    private static partial Regex NotWord();
}

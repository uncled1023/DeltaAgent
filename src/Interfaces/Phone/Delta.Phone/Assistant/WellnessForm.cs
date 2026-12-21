using System.Globalization;
using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant;

/// <summary>One thing worth following over weeks, on a chart of its own: they share no scale.</summary>
/// <param name="Bars">Bars from zero for an amount; a line for a level.</param>
/// <param name="Steps">What its scale may count in (sleep: whole hours); null for round numbers.</param>
public sealed record Trend(string Key, string Label, bool Bars, Func<double, string> Say, Func<double, string> Axis, (double Low, double High)? Domain = null, double[]? Steps = null);

public sealed record DayValue(DateOnly Day, double? Value);

/// <summary>
/// What the Wellness screen works out before it draws: every day of a range with gaps where nothing's known, a chart's scale,
/// and what the forms send. The same rules as the website's wellness.js and chart.js.
/// </summary>
public static class WellnessForm
{
    public const double Mile = 1609.344;

    public static readonly int[] Ranges = [7, 30, 90];

    public static readonly IReadOnlyList<Trend> Trends =
    [
        new("sleepMinutes", "Sleep", true, Duration, m => $"{m / 60:0.#}h", Steps: [60, 120, 180, 240, 300, 480]),
        new("restingHr", "Resting heart rate", false, n => $"{Whole(n)} bpm", Whole),
        new("hrvMs", "HRV", false, n => $"{Whole(n)} ms", Whole),
        new("bodyBatteryHigh", "Body Battery, at its fullest", false, Whole, Whole, (0, 100)),
        new("steps", "Steps", true, n => $"{Whole(n)} steps", n => n >= 1000 ? $"{n / 1000:0.#}K" : Whole(n)),
    ];

    public static string Whole(double n) => Math.Round(n).ToString("N0", CultureInfo.CurrentCulture);

    public static string Duration(double minutes)
    {
        var m = (int)Math.Round(minutes);
        return m >= 60 ? $"{m / 60}h {m % 60:00}m" : $"{m}m";
    }

    public static string SourceName(string? source) => source switch { "garmin" => "Garmin", "healthConnect" => "Health Connect", "manual" => "you", _ => source ?? "" };

    public static double? Number(JsonNode? node) => node is JsonValue v && v.TryGetValue<double>(out var n) ? n : null;

    /// <summary>Whether a workspace has anything to show: days, workouts, or a source that's connected.</summary>
    public static bool HasAny(JsonObject d) => GoalForm.Items(d["days"]).Count > 0 || GoalForm.Items(d["workouts"]).Count > 0
        || GoalForm.Items(d["sources"]).Any(s => ((string?)s["unavailable"] ?? "") == "" || s["lastSync"] is not null);

    public static bool Syncing(JsonObject d) => GoalForm.Items(d["sources"]).Any(s => (bool?)s["syncing"] == true);

    /// <summary>One measure for every day of the range, oldest first: null where there's none, never zero.</summary>
    public static List<DayValue> Span(JsonObject d, string key, int range)
    {
        var today = GoalForm.Day(d["today"]) ?? DateOnly.FromDateTime(DateTime.Today);
        var known = GoalForm.Items(d["days"]).Where(x => GoalForm.Day(x["day"]) is not null).ToDictionary(x => GoalForm.Day(x["day"])!.Value, x => Number(x[key]));
        return [.. Enumerable.Range(0, range).Select(i => today.AddDays(i - range + 1)).Select(day => new DayValue(day, known.GetValueOrDefault(day)))];
    }

    /// <summary>The chart's scale: bars start at zero, a line has room above and below.</summary>
    public static (double Low, double High) Scale(Trend trend, IReadOnlyList<DayValue> points)
    {
        if (trend.Domain is { } fixedTo)
        {
            return fixedTo;
        }
        var known = points.Where(p => p.Value is not null).Select(p => p.Value!.Value).ToList();
        if (known.Count == 0)
        {
            return (0, 1);
        }
        var (low, high) = (trend.Bars ? 0 : known.Min(), known.Max());
        var pad = trend.Bars ? 0 : Math.Max((high - low) * 0.15, 2);
        (low, high) = (low - pad, high + pad);
        return (low, high > low ? high : low + 1);
    }

    /// <summary>Round marks that cover the scale in at most three steps.</summary>
    public static List<double> Marks(Trend trend, double low, double high)
    {
        const int Most = 3;
        var span = high - low;
        var power = Math.Pow(10, Math.Floor(Math.Log10(span / Most)));
        var step = (trend.Steps ?? [power, 2 * power, 5 * power, 10 * power, 20 * power]).FirstOrDefault(s => span / s <= Most);
        step = step > 0 ? step : span / Most;
        var marks = new List<double>();
        for (var v = Math.Ceiling(low / step) * step; v <= high + step * 1e-6; v += step)
        {
            marks.Add(Math.Round(v, 6));
        }
        return marks;
    }

    /// <summary>"7:30", or "7.5" hours, in minutes; null when it's neither.</summary>
    public static int? Minutes(string text)
    {
        var parts = text.Trim().Split(':');
        if (parts is [var h, { Length: 2 } m] && int.TryParse(h, NumberStyles.None, CultureInfo.InvariantCulture, out var hours) && hours < 100
            && int.TryParse(m, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) && minutes < 60)
        {
            return hours * 60 + minutes;
        }
        return parts is [var only] && double.TryParse(only, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n) && n < 100 ? (int)Math.Round(n * 60) : null;
    }

    /// <summary>A field's value as it's typed; empty when there's none.</summary>
    public static string Typed(JsonObject field, JsonObject? day) => Number(day?[(string?)field["name"] ?? ""]) is not { } n ? ""
        : (string?)field["type"] == "duration" ? $"{(int)n / 60}:{(int)n % 60:00}" : n.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>The device a day's value is from, when it's a device's: it can't be typed over. Null when it can.</summary>
    public static string? Device(JsonObject field, JsonObject? day) =>
        (string?)(day?["sources"] as JsonObject)?[(string?)field["name"] ?? ""] is { } from && from != "manual" ? SourceName(from) : null;

    /// <summary>What to send for a day: only what was changed, null for what was emptied.</summary>
    /// <returns>The values, or what's wrong with one.</returns>
    public static (JsonObject Values, string? Problem) Changes(IEnumerable<(JsonObject Field, string Was, string Now)> typed)
    {
        var values = new JsonObject();
        foreach (var (field, was, now) in typed)
        {
            var text = now.Trim();
            if (text == was)
            {
                continue;
            }
            var label = (string?)field["label"] ?? "";
            var timed = (string?)field["type"] == "duration";
            double? value = text.Length == 0 ? null : timed ? Minutes(text) : double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : null;
            if (text.Length > 0 && value is null)
            {
                return ([], timed ? $"Write {label.ToLowerInvariant()} as hours and minutes, like 7:30." : $"{label} isn't a number.");
            }
            values[(string?)field["name"] ?? ""] = value is { } v ? JsonValue.Create(v) : null;
        }
        return (values, null);
    }

    public static string KindOf(JsonObject workout)
    {
        var s = ((string?)workout["activityType"] ?? "workout").Replace('_', ' ').ToLowerInvariant();
        return s.Length == 0 ? "Workout" : char.ToUpperInvariant(s[0]) + s[1..];
    }

    /// <summary>"52m · 5.4 mi · 151 bpm on average · 640 calories · load 118".</summary>
    public static string Facts(JsonObject workout) => string.Join(" · ", new[]
    {
        Duration(Number(workout["durationMinutes"]) ?? 0),
        Number(workout["distanceMeters"]) is >= 100 and var meters ? $"{(meters / Mile).ToString("0.0", CultureInfo.CurrentCulture)} mi" : "",
        Number(workout["avgHr"]) is > 0 and var heart ? $"{heart:0} bpm on average" : "",
        Number(workout["calories"]) is > 0 and var calories ? $"{Whole(calories)} calories" : "",
        Number(workout["trainingLoad"]) is > 0 and var load ? $"load {Whole(load)}" : "",
    }.Where(f => f.Length > 0));
}

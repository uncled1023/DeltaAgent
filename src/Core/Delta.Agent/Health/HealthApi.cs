using System.Globalization;
using System.Text.Json.Nodes;

namespace Delta.Agent;

/// <summary>A value the user can type in for a day, as the website's and the phone's forms show it.</summary>
/// <param name="Type">"duration" (minutes, typed as 7:30) or "number".</param>
public sealed record HealthField(string Name, string Label, string Type, string Unit, double Min, double Max);

public sealed record HealthDayRequest(JsonObject? Values);

public sealed record HealthWorkoutRequest(string? ActivityType, DateTimeOffset? Start, double? DurationMinutes, double? DistanceMeters, int? AvgHr, int? Calories);

public sealed record HealthConnectorRequest(bool? Enabled);

/// <summary>
/// The Wellness pages' routes, for one workspace: its days, workouts and where they come from; what the user types in; and
/// what the phone sends. What a source like Garmin says about a day stands: typing fills in what it doesn't know.
/// </summary>
public static class HealthApi
{
    public static readonly IReadOnlyList<HealthField> Fields =
    [
        new("sleepMinutes", "Sleep", "duration", "", 1, 1440), new("deepMinutes", "Deep sleep", "duration", "", 0, 1440),
        new("remMinutes", "REM sleep", "duration", "", 0, 1440), new("sleepScore", "Sleep score", "number", "of 100", 1, 100),
        new("restingHr", "Resting heart rate", "number", "bpm", 25, 200), new("hrvMs", "HRV", "number", "ms", 1, 300),
        new("steps", "Steps", "number", "", 0, 200_000), new("activeMinutes", "Active minutes", "number", "min", 0, 1440),
    ];

    public static void MapEngine(IEndpointRouteBuilder api)
    {
        api.MapGet("/wellness", (int? days, HealthStore health, HealthSync sync) =>
        {
            var span = Math.Clamp(days ?? 7, 1, 90);
            return Results.Ok(new
            {
                today = DateOnly.FromDateTime(DateTime.Today),
                summary = health.Summary(span),
                days = health.RecentDays(span).Select(View),
                workouts = health.RecentWorkouts(span),
                samples = health.RecentSamples(days: span),
                sources = Sources(health, sync),
                fields = Fields,
            });
        });

        api.MapPost("/health/connectors/{name}/sync", (string name, HealthStore health, HealthSync sync) =>
        {
            if (sync.Connectors.FirstOrDefault(c => c.Name == name) is not { } connector)
            {
                return Results.NotFound();
            }
            if (connector.Unavailable.Length > 0 || !health.Enabled(name))
            {
                return Results.Conflict(new { error = connector.Unavailable.Length > 0 ? connector.Unavailable : $"{connector.Title} is off. Turn it on first." });
            }
            _ = sync.Start(connector);  // it can take minutes: the page looks again until it's done
            return Results.Ok(Sources(health, sync).First(s => s.Name == name));
        });

        api.MapPut("/health/connectors/{name}", (string name, HealthConnectorRequest req, HealthStore health, HealthSync sync) =>
        {
            if (Sources(health, sync).All(s => s.Name != name))
            {
                return Results.NotFound();
            }
            if (req.Enabled is { } on)
            {
                health.SetEnabled(name, on);
            }
            return Results.Ok(Sources(health, sync).First(s => s.Name == name));
        });

        // What the user types in for a day: a number sets it, null takes away what they typed before.
        api.MapPut("/health/days/{day}", (string day, HealthDayRequest req, HealthStore health) =>
        {
            if (!DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var on) || on > DateOnly.FromDateTime(DateTime.Today) || on.Year < 2000)
            {
                return Results.BadRequest(new { error = "Choose today or a day before it." });
            }
            var (values, clear) = (new Dictionary<string, double>(), new List<string>());
            foreach (var (name, node) in req.Values ?? [])
            {
                if (Fields.FirstOrDefault(f => f.Name == name) is not { } field)
                {
                    return Results.BadRequest(new { error = $"There's no \"{name}\" to fill in." });
                }
                if (node is null)
                {
                    clear.Add(name);
                }
                else if (node is JsonValue v && v.TryGetValue<double>(out var number) && number >= field.Min && number <= field.Max)
                {
                    values[name] = number;
                }
                else
                {
                    return Results.BadRequest(new { error = $"{field.Label} doesn't look right." });
                }
            }
            // As the day will be: what's typed, over what's there, under what a device says.
            var was = health.Day(on);
            var from = HealthStore.ParseSources(was?.SourceSummaryJson ?? "{}");
            double? Then(string name, int? there) => HealthStore.Held(from, name) ? there : clear.Contains(name) ? null : values.TryGetValue(name, out var n) ? n : there;
            if (new[] { "sleepMinutes", "deepMinutes", "remMinutes" }.Any(values.ContainsKey) && Then("sleepMinutes", was?.SleepMinutes) is { } sleep
                && (Then("deepMinutes", was?.DeepMinutes) ?? 0) + (Then("remMinutes", was?.RemMinutes) ?? 0) > sleep)
            {
                return Results.BadRequest(new { error = "Deep and REM sleep are part of the sleep, so they can't add up to more." });
            }
            int? Whole(string name) => values.TryGetValue(name, out var n) ? (int)Math.Round(n) : null;
            var (row, kept) = health.SetByHand(on, new HealthDailyPatch(SleepMinutes: Whole("sleepMinutes"), DeepMinutes: Whole("deepMinutes"), RemMinutes: Whole("remMinutes"),
                SleepScore: Whole("sleepScore"), RestingHr: Whole("restingHr"), HrvMs: values.TryGetValue("hrvMs", out var ms) ? ms : null,
                Steps: Whole("steps"), ActiveMinutes: Whole("activeMinutes")), clear);
            // Which of those a source already has: they stay as it says.
            return Results.Ok(new { day = row is null ? null : View(row), kept = kept.Select(k => Fields.First(f => f.Name == k).Label) });
        });

        api.MapPost("/health/workouts", (HealthWorkoutRequest req, HealthStore health) =>
        {
            var type = (req.ActivityType ?? "").Trim();
            var error = type.Length is 0 or > 60 ? "What kind of workout was it?"
                : req.Start is not { } at || at > DateTimeOffset.Now.AddMinutes(5) || at.Year < 2000 ? "When did it start?"
                : req.DurationMinutes is not (> 0 and <= 1440) ? "How long was it?"
                : req.DistanceMeters is < 0 or > 1_000_000 ? "That distance doesn't look right."
                : req.AvgHr is < 25 or > 250 ? "That heart rate doesn't look right."
                : req.Calories is < 0 or > 20_000 ? "Those calories don't look right." : null;
            if (error is not null)
            {
                return Results.BadRequest(new { error });
            }
            var row = health.UpsertWorkout($"manual-{Guid.NewGuid():N}", HealthSource.Manual, req.Start!.Value, req.DurationMinutes!.Value, type,
                req.DistanceMeters, req.AvgHr, req.Calories);
            // Another source's, when it had that one already: what it didn't know was filled in.
            return Results.Ok(row);
        });

        api.MapDelete("/health/workouts/{id:long}", (long id, HealthStore health) => health.DeleteWorkout(id) switch
        {
            null => Results.NotFound(),
            false => Results.Conflict(new { error = "That one is from your watch or phone, and would only come back. Delete it there." }),
            true => Results.Ok(new { ok = true }),
        });

        // What the phone (Android Health Connect) or another bridge sends.
        api.MapPost("/health/ingest", (HealthIngestRequest req, HealthStore health) =>
        {
            var src = EnumText.Parse<HealthSource>(req.Source) ?? HealthSource.HealthConnect;
            if (!health.Enabled(src.Name()))
            {
                return Results.Ok(new { ok = true, ingested = 0, off = true });  // turned off here: the sender needn't try again
            }
            var count = 0;
            foreach (var d in req.Days ?? [])
            {
                if (DateOnly.TryParse(d.Day, CultureInfo.InvariantCulture, out var day))
                {
                    health.UpsertDaily(day, src, new HealthDailyPatch(d.SleepMinutes, d.DeepMinutes, d.RemMinutes, d.SleepScore,
                        d.BodyBatteryHigh, d.BodyBatteryLow, d.BodyBatteryNow, d.RestingHr, d.HrvStatus, d.HrvMs, d.AvgStress, d.Steps, d.ActiveMinutes));
                    count++;
                }
            }
            foreach (var w in req.Workouts ?? [])
            {
                if (!string.IsNullOrWhiteSpace(w.ExternalId) && DateTimeOffset.TryParse(w.Start, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var st))
                {
                    health.UpsertWorkout(w.ExternalId, src, st, w.DurationMinutes, w.ActivityType, w.DistanceMeters, w.AvgHr, w.Calories, w.TrainingLoad);
                    count++;
                }
            }
            foreach (var s in req.Samples ?? [])
            {
                if (!string.IsNullOrWhiteSpace(s.Metric) && DateTimeOffset.TryParse(s.RecordedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at))
                {
                    health.AddSample(s.Metric, s.Value, s.Unit ?? "", at, src);
                    count++;
                }
            }
            if (src != HealthSource.Manual)
            {
                health.UpdateConnectorState(src.Name(), lastSync: DateTimeOffset.Now);
            }
            return Results.Ok(new { ok = true, ingested = count });
        });
    }

    public sealed record SourceView(string Name, string Title, string Unavailable, bool Enabled, DateTimeOffset? LastSync, string LastError, bool CanSync, bool Syncing);

    /// <summary>Those Delta fetches from, connected or not, and Health Connect once a phone has sent something.</summary>
    private static List<SourceView> Sources(HealthStore health, HealthSync sync)
    {
        var states = health.Connectors().ToDictionary(c => c.Connector);
        var list = sync.Connectors.Select(c => View(c.Name, c.Title, c.Unavailable, true)).ToList();
        var phone = HealthSource.HealthConnect.Name();
        if (states.ContainsKey(phone))
        {
            list.Add(View(phone, "Health Connect", "", false));
        }
        return list;

        SourceView View(string name, string title, string unavailable, bool canSync)
        {
            var s = states.GetValueOrDefault(name);
            return new(name, title, unavailable, s?.Enabled ?? true, s?.LastSync, s?.LastError ?? "", canSync, sync.Syncing(name));
        }
    }

    private static object View(HealthDaily d) => new
    {
        d.Day, d.SleepMinutes, d.DeepMinutes, d.RemMinutes, d.SleepScore, d.BodyBatteryHigh, d.BodyBatteryLow, d.BodyBatteryNow, d.RestingHr,
        hrvStatus = HealthStore.Hrv(d), d.HrvMs, d.AvgStress, d.Steps, d.ActiveMinutes, d.Updated,
        note = HealthStore.WithoutLow(HealthStore.ComputeReadinessNote(d)), low = HealthStore.IsLowReadiness(d), sources = HealthStore.ParseSources(d.SourceSummaryJson),
    };
}

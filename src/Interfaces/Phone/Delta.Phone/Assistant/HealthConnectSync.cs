using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace Delta.Phone.Assistant;

/// <summary>One day's health metrics read from Android Health Connect for upload to Delta's unified HealthStore.</summary>
public sealed record HealthConnectDay(
    string Day,
    int? SleepMinutes = null,
    int? DeepMinutes = null,
    int? RemMinutes = null,
    int? SleepScore = null,
    int? RestingHr = null,
    int? Steps = null,
    int? ActiveMinutes = null);

/// <summary>One workout session read from Android Health Connect.</summary>
public sealed record HealthConnectWorkout(
    string ExternalId,
    string Start,
    double DurationMinutes,
    string ActivityType,
    double? DistanceMeters = null,
    int? AvgHr = null,
    int? Calories = null);

/// <summary>One extensible time-series sample read from Android Health Connect (weight, blood pressure, SpO2...).</summary>
public sealed record HealthConnectSample(string Metric, double Value, string Unit, string RecordedAt);

/// <summary>Upload payload posted to <c>POST /api/health/ingest</c> over the authenticated device link.</summary>
public sealed record HealthConnectPayload(
    string Source,
    IReadOnlyList<HealthConnectDay> Days,
    IReadOnlyList<HealthConnectWorkout> Workouts,
    IReadOnlyList<HealthConnectSample> Samples);

/// <summary>
/// Cross-platform Android Health Connect sync helper: packages daily metrics, workouts, and body samples and posts them to
/// Delta's <c>POST /api/health/ingest</c> endpoint (opt-in from Settings → Health).
/// </summary>
public static class HealthConnectSync
{
    public static HealthConnectPayload BuildPayload(
        IReadOnlyList<HealthConnectDay>? days = null,
        IReadOnlyList<HealthConnectWorkout>? workouts = null,
        IReadOnlyList<HealthConnectSample>? samples = null) =>
        new("healthConnect", days ?? [], workouts ?? [], samples ?? []);

    public static async Task<bool> UploadAsync(HttpClient http, string baseUrl, string deviceToken, HealthConnectPayload payload, CancellationToken ct)
    {
        if (payload.Days.Count == 0 && payload.Workouts.Count == 0 && payload.Samples.Count == 0)
        {
            return true;
        }
        using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + "/api/health/ingest")
        {
            Content = JsonContent.Create(payload),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", deviceToken);
        using var resp = await http.SendAsync(req, ct);
        return resp.IsSuccessStatusCode;
    }
}

using Android;
using Android.Content;
using Android.Content.PM;
using Android.Gms.Location;
using Android.Locations;
using Android.OS;
using AndroidX.Core.Content;
using Delta.Phone.Assistant;
using Location = Android.Locations.Location;

namespace Delta.Phone;

/// <summary>
/// Keeps Delta told where the phone is, precisely: high-accuracy fused location (GPS) from the
/// background service, every 2 minutes or after moving 20 m, sent to POST /api/location with the
/// accuracy, altitude and the town name (Android's geocoder, looked up again only after moving a
/// few hundred metres). Delta uses it for weather where you are, the briefs, and more. Runs while
/// "Share my location with Delta" is on and location permission is granted ("all the time" for
/// updates while the app is in the background).
/// </summary>
public static class LocationReporter
{
    private static IFusedLocationProviderClient? s_client;
    private static Callback? s_callback;
    private static Location? s_lastSent;
    private static DateTime s_lastSentAt;
    private static (Location At, string? Name)? s_place;

    /// <summary>The latest fix and town name (for the Today screen).</summary>
    public static (double Lat, double Lon, string? Place)? Latest { get; private set; }

    public static bool HasPermission(Context context) =>
        ContextCompat.CheckSelfPermission(context, Manifest.Permission.AccessFineLocation) == Permission.Granted;

    public static void Start(Context context)
    {
        var settings = IPlatformApplication.Current?.Services.GetService<AssistantSettings>();
        if (s_client is not null || settings is not { ShareLocation: true, IsPaired: true } || !HasPermission(context))
        {
            return;
        }
        var app = context.ApplicationContext!;
        s_client = LocationServices.GetFusedLocationProviderClient(app);
        s_callback = new Callback(app);
        var request = new Android.Gms.Location.LocationRequest.Builder(Priority.PriorityHighAccuracy, 120_000)
            .SetMinUpdateIntervalMillis(30_000)
            .SetMinUpdateDistanceMeters(20)
            .Build();
        s_client.RequestLocationUpdates(request, s_callback, Looper.MainLooper!);
        Android.Util.Log.Info("Delta", "Location: reporting to Delta (high accuracy).");
    }

    public static void Stop()
    {
        if (s_client is not null && s_callback is not null)
        {
            s_client.RemoveLocationUpdates(s_callback);
        }
        s_client = null;
        s_callback = null;
    }

    private sealed class Callback(Context context) : LocationCallback
    {
        public override void OnLocationResult(LocationResult result)
        {
            if (result.LastLocation is { } location)
            {
                _ = Task.Run(() => ReportAsync(context, location));
            }
        }
    }

    private static async Task ReportAsync(Context context, Location location)
    {
        try
        {
            // Every fix that moved 20 m, else at least every 5 minutes (so Delta knows it's current).
            if (s_lastSent is { } last && location.DistanceTo(last) < 20 && DateTime.UtcNow - s_lastSentAt < TimeSpan.FromMinutes(5))
            {
                return;
            }
            var place = PlaceName(context, location);
            Latest = (location.Latitude, location.Longitude, place);
            var delta = IPlatformApplication.Current?.Services.GetService<DeltaClient>();
            if (delta is null)
            {
                return;
            }
            await delta.ReportLocationAsync(location.Latitude, location.Longitude, place,
                location.HasAccuracy ? location.Accuracy : null, location.HasAltitude ? location.Altitude : null);
            s_lastSent = location;
            s_lastSentAt = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            Android.Util.Log.Info("Delta", $"Location report failed: {ex.Message}");  // next fix tries again
        }
    }

    /// <summary>The town (locality) from Android's geocoder; reused until the phone moves 500 m.</summary>
    private static string? PlaceName(Context context, Location location)
    {
        if (s_place is { } cached && location.DistanceTo(cached.At) < 500)
        {
            return cached.Name;
        }
        string? name = null;
        try
        {
            if (Geocoder.IsPresent)
            {
#pragma warning disable CA1422 // the synchronous lookup is fine on this background thread
                var address = new Geocoder(context).GetFromLocation(location.Latitude, location.Longitude, 1)?.FirstOrDefault();
#pragma warning restore CA1422
                name = address?.Locality ?? address?.SubAdminArea ?? address?.AdminArea;
            }
        }
        catch (Exception)
        {
            // no network for the geocoder: keep the coordinates only
        }
        s_place = (location, name);
        return name;
    }
}

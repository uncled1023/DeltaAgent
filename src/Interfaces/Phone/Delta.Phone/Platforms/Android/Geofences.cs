using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Gms.Extensions;
using Android.Gms.Location;
using AndroidX.Core.Content;
using Delta.Phone.Assistant;
using Location = Android.Locations.Location;

namespace Delta.Phone;

/// <summary>
/// Location reminders. Delta picks the stores nearest the phone; this registers a geofence for each
/// (Google Play services, battery-friendly) plus one "refresh" fence around the phone. Lingering
/// two minutes at a store tells Delta (<see cref="GeofenceReceiver"/>), which decides whether
/// there's anything to get there. Leaving the refresh fence fetches the next set. Re-registered
/// every 6 hours too, since Android drops geofences on reboot or when location is switched off.
/// The phone's position goes only to Delta.
/// </summary>
public static class Geofences
{
    public const string RefreshId = "refresh";
    private static readonly SemaphoreSlim s_gate = new(1, 1);
    private static CancellationTokenSource? s_cts;

    public static bool HasPermission(Context context) =>
        ContextCompat.CheckSelfPermission(context, Manifest.Permission.AccessFineLocation) == Permission.Granted
        && (!OperatingSystem.IsAndroidVersionAtLeast(29)
            || ContextCompat.CheckSelfPermission(context, Manifest.Permission.AccessBackgroundLocation) == Permission.Granted);

    /// <summary>Starts the periodic re-registration (from the foreground service). No-op when off.</summary>
    public static void Start(Context context)
    {
        if (s_cts is not null)
        {
            return;
        }
        var cts = s_cts = new CancellationTokenSource();
        var app = context.ApplicationContext!;
        _ = Task.Run(() => LoopAsync(app, cts.Token));
    }

    public static void Stop()
    {
        s_cts?.Cancel();
        s_cts = null;
    }

    private static async Task LoopAsync(Context context, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var next = TimeSpan.FromHours(6);
            try
            {
                var settings = IPlatformApplication.Current?.Services.GetService<AssistantSettings>();
                if (settings is { LocationReminders: true, IsPaired: true } && HasPermission(context))
                {
                    if (await RegisterAsync(context, null, ct))
                    {
                        next = TimeSpan.FromMinutes(5);  // Delta is still loading this area's stores
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Android.Util.Log.Info("Delta", $"Geofence registration failed: {ex.Message}");
                next = TimeSpan.FromMinutes(15);
            }
            try
            {
                await Task.Delay(next, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Replaces the registered fences with the stores nearest <paramref name="at"/> (or the current
    /// location). Returns true when Delta is still loading the area (ask again soon).
    /// </summary>
    public static async Task<bool> RegisterAsync(Context context, Location? at, CancellationToken ct)
    {
        await s_gate.WaitAsync(ct);
        try
        {
            at ??= await CurrentLocationAsync(context);
            if (at is null)
            {
                Android.Util.Log.Info("Delta", "Geofences: no location yet.");
                return true;
            }
            var delta = IPlatformApplication.Current!.Services.GetRequiredService<DeltaClient>();
            var (fences, refreshMeters, loading) = await delta.GetFencesAsync(at.Latitude, at.Longitude, ct);

            var client = LocationServices.GetGeofencingClient(context);
            var intent = PendingIntentFor(context);
            await client.RemoveGeofences(intent).AsAsync();

            var list = fences.Select(f => new GeofenceBuilder()
                .SetRequestId($"p:{f.Id}")
                .SetCircularRegion(f.Lat, f.Lon, f.Radius)
                .SetExpirationDuration(Geofence.NeverExpire)
                .SetTransitionTypes(Geofence.GeofenceTransitionDwell)
                .SetLoiteringDelay(120_000)  // two minutes: not just driving past
                .Build()).ToList();
            list.Add(new GeofenceBuilder()
                .SetRequestId(RefreshId)
                .SetCircularRegion(at.Latitude, at.Longitude, refreshMeters)
                .SetExpirationDuration(Geofence.NeverExpire)
                .SetTransitionTypes(Geofence.GeofenceTransitionExit)
                .Build());
            var request = new GeofencingRequest.Builder()
                .SetInitialTrigger(GeofencingRequest.InitialTriggerDwell)  // already standing in a store counts
                .AddGeofences(list)
                .Build();
            await client.AddGeofences(request, intent).AsAsync();
            Android.Util.Log.Info("Delta", $"Geofences: watching {fences.Count} stores, refresh after {refreshMeters} m{(loading ? " (area still loading)" : "")}.");
            return loading;
        }
        finally
        {
            s_gate.Release();
        }
    }

    public static async Task RemoveAllAsync(Context context)
    {
        Stop();
        await LocationServices.GetGeofencingClient(context).RemoveGeofences(PendingIntentFor(context)).AsAsync();
    }

    private static async Task<Location?> CurrentLocationAsync(Context context)
    {
        var fused = LocationServices.GetFusedLocationProviderClient(context);
        var current = await fused.GetCurrentLocation(Priority.PriorityBalancedPowerAccuracy, null!).AsAsync<Location>();
        return current ?? await fused.LastLocation.AsAsync<Location>();
    }

    // Geofencing fills in the event extras, so the intent must be mutable.
    private static PendingIntent PendingIntentFor(Context context) =>
        PendingIntent.GetBroadcast(context, 0, new Intent(context, typeof(GeofenceReceiver)),
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Mutable)!;
}

/// <summary>A geofence fired: tell Delta about a store visit, or re-center the fences after moving.</summary>
[BroadcastReceiver(Exported = false)]
public sealed class GeofenceReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent is null || GeofencingEvent.FromIntent(intent) is not { HasError: false } ev)
        {
            return;
        }
        var app = context.ApplicationContext!;
        var pending = GoAsync();
        _ = Task.Run(async () =>
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            try
            {
                foreach (var fence in ev.TriggeringGeofences ?? [])
                {
                    if (fence.RequestId == Geofences.RefreshId)
                    {
                        await Geofences.RegisterAsync(app, ev.TriggeringLocation, cts.Token);
                    }
                    else if (fence.RequestId.StartsWith("p:", StringComparison.Ordinal) && long.TryParse(fence.RequestId[2..], out var id))
                    {
                        await IPlatformApplication.Current!.Services.GetRequiredService<DeltaClient>().ArriveAsync(id, cts.Token);
                    }
                }
            }
            catch (Exception ex)
            {
                Android.Util.Log.Info("Delta", $"Geofence event failed: {ex.Message}");
            }
            finally
            {
                pending?.Finish();
            }
        });
    }
}

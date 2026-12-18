using Android.Content;
using Android.Content.PM;

namespace Delta.Phone;

/// <summary>
/// Opens the user's weather app from the Today screen. Android has no "default weather app", so
/// it's the one picked in Settings, else the first installed of the known ones (Pixel Weather
/// first), else a Google weather search in the browser.
/// </summary>
public static class WeatherApps
{
    public static readonly (string Package, string Name)[] Known =
    [
        ("com.google.android.apps.weather", "Pixel Weather"),
        ("mobi.lockdown.weather", "Today Weather"),
        ("co.windyapp.android", "Windy"),
        ("com.accuweather.android", "AccuWeather"),
        ("com.weather.Weather", "The Weather Channel"),
        ("com.wunderground.android.weather", "Weather Underground"),
        ("com.yahoo.mobile.client.android.weather", "Yahoo Weather"),
        ("com.samruston.weather", "Weather Timeline"),
    ];

    public static List<(string Package, string Name)> Installed()
    {
        var pm = Platform.AppContext.PackageManager!;
        return [.. Known.Where(k => pm.GetLaunchIntentForPackage(k.Package) is not null)];
    }

    public static async Task OpenAsync(string preferred)
    {
        var context = Platform.AppContext;
        var pm = context.PackageManager!;
        var package = preferred.Length > 0 && pm.GetLaunchIntentForPackage(preferred) is not null
            ? preferred
            : Installed().Select(k => k.Package).FirstOrDefault();
        if (package is not null && pm.GetLaunchIntentForPackage(package) is { } launch)
        {
            launch.AddFlags(ActivityFlags.NewTask);
            context.StartActivity(launch);
            return;
        }
        await Launcher.Default.OpenAsync(new Uri("https://www.google.com/search?q=weather"));
    }
}

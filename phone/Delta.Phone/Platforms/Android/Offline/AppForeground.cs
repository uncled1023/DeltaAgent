using Android.App;
using Android.OS;

namespace Delta.Phone.OnDevice;

/// <summary>
/// Whether one of the app's screens is showing (the main window or the assistant overlay).
/// Gemini Nano only answers then: AICore refuses apps that aren't on top, even with a
/// foreground service (BACKGROUND_USE_BLOCKED).
/// </summary>
public sealed class AppForeground : Java.Lang.Object, Android.App.Application.IActivityLifecycleCallbacks
{
    private static int s_resumed;

    public static bool IsForeground => s_resumed > 0;

    public static void Register(Android.App.Application app) => app.RegisterActivityLifecycleCallbacks(new AppForeground());

    public void OnActivityResumed(Activity activity) => Interlocked.Increment(ref s_resumed);

    public void OnActivityPaused(Activity activity) => Interlocked.Exchange(ref s_resumed, Math.Max(0, s_resumed - 1));

    public void OnActivityCreated(Activity activity, Bundle? savedInstanceState) { }

    public void OnActivityDestroyed(Activity activity) { }

    public void OnActivitySaveInstanceState(Activity activity, Bundle outState) { }

    public void OnActivityStarted(Activity activity) { }

    public void OnActivityStopped(Activity activity) { }
}

using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.OS;

namespace Delta.Phone.Widget;

/// <summary>
/// Delta's Today widget, for the home screen (Niagara or any launcher) and the lock screen. In .NET terms this is the
/// widget's "controller": Android sends it broadcasts (add, resize, the periodic update, the orb's tap) and it hands
/// back <see cref="Android.Widget.RemoteViews"/>, a description of the layout the launcher draws in its own process.
/// <see cref="DeltaWidgetUpdater"/> does the fetching and drawing.
/// </summary>
[BroadcastReceiver(Label = "Delta", Exported = true)]
[IntentFilter([AppWidgetManager.ActionAppwidgetUpdate])]
[MetaData(AppWidgetManager.MetaDataAppwidgetProvider, Resource = "@xml/delta_widget_info")]
public sealed class DeltaWidget : AppWidgetProvider
{
    public const string ActionTalk = "com.deltaagent.phone.WIDGET_TALK";

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is not null && intent?.Action == ActionTalk)
        {
            DeltaWidgetUpdater.Talk(context);
            return;
        }
        base.OnReceive(context, intent);
    }

    /// <summary>Added, or Android's 30-minute update: draw from the saved copy now, then fetch.</summary>
    public override void OnUpdate(Context? context, AppWidgetManager? appWidgetManager, int[]? appWidgetIds)
    {
        if (context is null)
        {
            return;
        }
        DeltaWidgetUpdater.Render(context, appWidgetIds);
        Fetch(context);
    }

    /// <summary>Resized, or moved between the home and lock screens: more or fewer rows.</summary>
    public override void OnAppWidgetOptionsChanged(Context? context, AppWidgetManager? appWidgetManager, int appWidgetId, Bundle? newOptions)
    {
        if (context is not null)
        {
            DeltaWidgetUpdater.Render(context, [appWidgetId]);
        }
    }

    /// <summary>
    /// The fetch outlives OnUpdate (a receiver normally gets ~10 seconds, and is done when it returns): GoAsync keeps
    /// the broadcast open until the fetch finishes.
    /// </summary>
    private void Fetch(Context context)
    {
        var pending = GoAsync();
        var app = context.ApplicationContext ?? context;
        _ = Task.Run(async () =>
        {
            try
            {
                await DeltaWidgetUpdater.RefreshAsync(app);
            }
            finally
            {
                pending?.Finish();
            }
        });
    }
}

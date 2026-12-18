using Android.App;
using Android.Content;
using Android.OS;

namespace Delta.Phone.Widget;

/// <summary>
/// A tap on the Today widget. An invisible activity in its own task: links to other apps (the event in Calendar, the
/// weather app, Gmail) open there straight from the home screen, so Back returns to the launcher, not to Delta. Delta's
/// own links (delta://today, delta://packages...) go to <see cref="MainActivity"/>.
/// </summary>
[Activity(
    Theme = "@android:style/Theme.Translucent.NoTitleBar",
    Exported = false,
    NoHistory = true,
    ExcludeFromRecents = true,
    TaskAffinity = "")]
public sealed class WidgetLinkActivity : Activity
{
    public const string Action = "com.deltaagent.phone.WIDGET_LINK";
    public const string ExtraLink = "link";

    protected override async void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        var link = Intent?.GetStringExtra(ExtraLink);
        try
        {
            if (link is null || link.StartsWith("delta://", StringComparison.Ordinal))
            {
                StartActivity(new Intent(this, typeof(MainActivity))
                    .SetAction(MainActivity.OpenLinkAction)
                    .PutExtra(MainActivity.ExtraLink, link ?? "delta://today")
                    .AddFlags(ActivityFlags.NewTask));
            }
            else
            {
                await SourceLinks.OpenAsync(link);
            }
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn("DeltaWidget", $"Couldn't open {link}: {ex.Message}");
        }
        finally
        {
            Finish();
        }
    }
}

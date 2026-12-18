using Android.App;
using Android.Content;
using Android.OS;
using Delta.Phone.Assistant;

namespace Delta.Phone.Assist;

/// <summary>
/// What the overlay was doing when it stepped aside for the camera or a picker, so it can come
/// back as it was: the words typed, what's attached, and the screen it was opened over.
/// </summary>
public static class AssistCarry
{
    public static string Text = "";
    public static readonly List<AskAttachment> Attachments = [];
    public static AskAttachment? ScreenText;
    public static AskAttachment? Screenshot;
    public static string? ScreenApp;
    public static bool Restoring;

    public static void Clear()
    {
        Text = "";
        Attachments.Clear();
        ScreenText = null;
        Screenshot = null;
        ScreenApp = null;
        Restoring = false;
    }
}

/// <summary>
/// A see-through activity the overlay opens to take a photo, pick photos or pick a file (those need
/// an activity). It adds the result to <see cref="AssistCarry"/> and brings the overlay back.
/// </summary>
[Activity(Theme = "@android:style/Theme.Translucent.NoTitleBar", Exported = false, NoHistory = true,
    ExcludeFromRecents = true, TaskAffinity = "com.deltaagent.phone.attach")]
public sealed class AttachActivity : Activity
{
    public const string ExtraMode = "mode";

    protected override async void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Microsoft.Maui.ApplicationModel.Platform.Init(this, savedInstanceState);
        try
        {
            switch (Intent?.GetStringExtra(ExtraMode))
            {
                case "camera":
                    if (await Attachments.TakePhotoAsync() is { } photo)
                    {
                        AssistCarry.Attachments.Add(photo);
                    }
                    break;
                case "photos":
                    AssistCarry.Attachments.AddRange(await Attachments.PickPhotosAsync());
                    break;
                case "file":
                    if (await Attachments.PickFileAsync() is { } file)
                    {
                        AssistCarry.Attachments.Add(file);
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn("Delta", $"Attach failed: {ex.Message}");
        }
        finally
        {
            AssistCarry.Restoring = true;
            Finish();
            DeltaVoiceService.Current?.Reopen();
        }
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Android.Content.PM.Permission[] grantResults)
    {
        Microsoft.Maui.ApplicationModel.Platform.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
    }

    public static Intent For(Context context, string mode) =>
        new Intent(context, typeof(AttachActivity)).PutExtra(ExtraMode, mode).AddFlags(ActivityFlags.NewTask);
}

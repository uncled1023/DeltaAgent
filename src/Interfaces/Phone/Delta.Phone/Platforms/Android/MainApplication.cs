using Android.App;
using Android.Runtime;

namespace Delta.Phone;

[Application]
public class MainApplication : MauiApplication
{
    public MainApplication(IntPtr handle, JniHandleOwnership ownership)
        : base(handle, ownership)
    {
    }

    protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();

    public override void OnCreate()
    {
        base.OnCreate();
        OnDevice.AppForeground.Register(this);  // Gemini Nano only answers while the app is on screen
        // Settings named in snake case before, under their names now, before anything reads one (and the ones it no longer
        // keeps removed); notification channels from before, gone (Android keeps each until the app removes it).
        Delta.Phone.Assistant.OldSettings.Move(Microsoft.Maui.Storage.Preferences.Default, Microsoft.Maui.Storage.SecureStorage.Default,
            MessageReader.Apps.Select(a => a.Package), DateTime.Today);
        OldChannels.Remove(this);
    }
}

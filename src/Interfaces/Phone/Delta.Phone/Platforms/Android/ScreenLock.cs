using Android.App;
using Android.Content;

namespace Delta.Phone;

/// <summary>
/// The phone's own screen lock (fingerprint, face, PIN), asked for before something that only its person should do. Android
/// shows it and answers through MainActivity.
/// </summary>
public static class ScreenLock
{
    private const int Request = 4107;
    private static TaskCompletionSource<bool>? _asked;

    /// <summary>True when it was unlocked, false when they backed out. Throws when the phone has no screen lock.</summary>
    public static Task<bool> ConfirmAsync(string title, string why)
    {
        var activity = Platform.CurrentActivity ?? throw new InvalidOperationException("Delta isn't open.");
        var keyguard = (KeyguardManager)activity.GetSystemService(Context.KeyguardService)!;
#pragma warning disable CA1422, CS0618  // deprecated for the biometric prompt, which needs Android 11 to take the PIN too; this does both on every version
        var ask = keyguard.IsDeviceSecure ? keyguard.CreateConfirmDeviceCredentialIntent(title, why) : null;
#pragma warning restore CA1422, CS0618
        if (ask is null)
        {
            throw new InvalidOperationException("Set a screen lock on this phone first (Android's Settings → Security). Without one, anyone holding it could do this.");
        }
        _asked?.TrySetResult(false);
        _asked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        activity.StartActivityForResult(ask, Request);
        return _asked.Task;
    }

    internal static void Answered(int request, Result result)
    {
        if (request == Request)
        {
            _asked?.TrySetResult(result == Result.Ok);
            _asked = null;
        }
    }
}

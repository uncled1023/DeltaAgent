using Android.Content;
using Android.Media;
using Android.OS;

namespace Delta.Phone.Voice;

/// <summary>
/// A short buzz ("Delta heard you", "speak now"). Sent as a notification vibration: without a
/// usage Android files it as touch feedback, which is skipped when touch haptics are off.
/// </summary>
public static class Haptics
{
    public static void Buzz(int milliseconds = 120)
    {
        try
        {
            var context = Android.App.Application.Context;
            var vibrator = OperatingSystem.IsAndroidVersionAtLeast(31)
                ? ((VibratorManager)context.GetSystemService(Context.VibratorManagerService)!).DefaultVibrator
                : (Vibrator)context.GetSystemService(Context.VibratorService)!;
            var effect = VibrationEffect.CreateOneShot(milliseconds, VibrationEffect.DefaultAmplitude);
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
            {
                vibrator.Vibrate(effect, VibrationAttributes.CreateForUsage((int)VibrationAttributesUsageType.Notification));
            }
            else
            {
                vibrator.Vibrate(effect, new AudioAttributes.Builder().SetUsage(AudioUsageKind.Notification)!.Build());
            }
        }
        catch (Exception)
        {
            // A missing buzz is not worth failing for.
        }
    }
}

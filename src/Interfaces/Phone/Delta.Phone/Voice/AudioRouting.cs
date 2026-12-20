using Android.Content;
using Android.Media;

namespace Delta.Phone.Voice;

/// <summary>Headphone detection and (best effort) earbud-microphone routing.</summary>
public static class AudioRouting
{
    private static AudioManager Audio =>
        (AudioManager)Android.App.Application.Context.GetSystemService(Context.AudioService)!;

    public static bool HeadphonesConnected() =>
        Audio.GetDevices(GetDevicesTargets.Outputs)?.Any(d => d.Type is
            AudioDeviceType.BluetoothA2dp or AudioDeviceType.BluetoothSco or AudioDeviceType.BleHeadset or
            AudioDeviceType.WiredHeadset or AudioDeviceType.WiredHeadphones or AudioDeviceType.UsbHeadset) == true;

    /// <summary>
    /// Routes voice capture to a connected Bluetooth headset's microphone
    /// (Android 12+). Dispose the result to switch back. Returns null when no
    /// headset mic is available. Some speech recognizers record in their own
    /// process and may ignore this route; the phone mic is the fallback.
    /// </summary>
    public static IDisposable? TryUseHeadsetMic(Action<string> log)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            return null;
        }

        var device = Audio.AvailableCommunicationDevices
            .FirstOrDefault(d => d.Type is AudioDeviceType.BleHeadset or AudioDeviceType.BluetoothSco);
        if (device is null)
        {
            return null;
        }
        if (!Audio.SetCommunicationDevice(device))
        {
            log("Couldn't switch to the headset microphone; using the phone's.");
            return null;
        }
        log($"Using headset microphone: {device.ProductName}");
        return new Restore();
    }

    private sealed class Restore : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done || !OperatingSystem.IsAndroidVersionAtLeast(31))
            {
                return;
            }
            _done = true;
            Audio.ClearCommunicationDevice();
        }
    }
}

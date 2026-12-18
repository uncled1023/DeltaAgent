using Garmin.CIQ;
using ConnectIQSdk = Garmin.CIQ.ConnectIQ;

namespace Delta.Phone.WatchLink;

public enum BridgeMode
{
    /// <summary>Real watch over Bluetooth, via the Garmin Connect app.</summary>
    Wireless,
    /// <summary>Connect IQ simulator on the PC, via `adb forward tcp:7381 tcp:7381`.</summary>
    Simulator,
}

public sealed record WatchMessage(string DeviceName, long DeviceId, IReadOnlyDictionary<string, object?> Data);

/// <summary>
/// Thin wrapper over the Garmin Connect IQ Mobile SDK (Android). Owns the SDK
/// instance, finds the watch + our watch app, and exposes plain .NET events.
/// </summary>
public sealed class ConnectIQBridge
{
    private ConnectIQSdk? _sdk;
    private IQApp? _app;
    private readonly Dictionary<long, IQDevice> _devices = new();
    private readonly HashSet<long> _appInstalledOn = new();

    public event Action<string>? Log;
    public event Action<WatchMessage>? MessageReceived;

    public bool IsReady { get; private set; }
    public IReadOnlyCollection<long> DeviceIds => _devices.Keys;
    public BridgeMode Mode { get; private set; }

    private static readonly TimeSpan InitTimeout = TimeSpan.FromSeconds(20);

    public async Task InitializeAsync(BridgeMode mode)
    {
        // Already up in this mode: just refresh. The SDK is a process-wide
        // singleton, and shutting it down and initializing it again in the
        // same process left it stuck (onSdkReady never came).
        if (IsReady && _sdk is not null && Mode == mode)
        {
            Log?.Invoke("Already connected; refreshing devices.");
            RefreshDevices();
            return;
        }

        Shutdown();
        Mode = mode;

        var context = Android.App.Application.Context;
        var type = mode == BridgeMode.Simulator
            ? ConnectIQSdk.IQConnectType.Tethered
            : ConnectIQSdk.IQConnectType.Wireless;

        _sdk = ConnectIQSdk.GetInstance(context, type);
        _app = new IQApp(WatchApp.AppId);

        var tcs = new TaskCompletionSource();
        var listener = new SdkListener(
            onReady: () =>
            {
                IsReady = true;
                Log?.Invoke($"SDK ready ({mode}).");
                RefreshDevices();
                tcs.TrySetResult();
            },
            onError: status =>
            {
                IsReady = false;
                Log?.Invoke($"SDK init failed: {status}");
                tcs.TrySetException(new InvalidOperationException($"Connect IQ init failed: {status}"));
            },
            onShutdown: () =>
            {
                IsReady = false;
                Log?.Invoke("SDK shut down.");
            });

        // Activity context is needed for autoUI (install/upgrade Garmin Connect prompts).
        var uiContext = Platform.CurrentActivity ?? (Android.Content.Context)context;
        _sdk.Initialize(uiContext, autoUI: mode == BridgeMode.Wireless, listener);
        Log?.Invoke($"Initializing Connect IQ SDK ({mode})...");

        if (await Task.WhenAny(tcs.Task, Task.Delay(InitTimeout)) != tcs.Task)
        {
            Log?.Invoke("Connect IQ SDK didn't become ready in time.");
            throw new TimeoutException(
                "Garmin Connect didn't respond. Make sure it's running, or force-stop and reopen this app.");
        }
        await tcs.Task;
    }

    public void RefreshDevices()
    {
        if (_sdk is null || !IsReady || _app is null)
        {
            return;
        }

        try
        {
            var devices = _sdk.KnownDevices ?? new List<IQDevice>();
            Log?.Invoke($"Known devices: {devices.Count}");
            foreach (var device in devices)
            {
                _devices[device.DeviceIdentifier] = device;
                Log?.Invoke($"  {device.FriendlyName} ({device.DeviceIdentifier}): {_sdk.GetDeviceStatus(device)}");

                _sdk.RegisterForDeviceEvents(device, new DeviceListener(OnDeviceStatus));

                _sdk.GetApplicationInfo(WatchApp.AppId, device, new AppInfoListener(
                    onInfo: app =>
                    {
                        _appInstalledOn.Add(device.DeviceIdentifier);
                        Log?.Invoke($"  Watch app found on {device.FriendlyName} (v{app.Version()}).");
                    },
                    onNotInstalled: _ => Log?.Invoke($"  Watch app NOT installed on {device.FriendlyName}.")));

                _sdk.RegisterForAppEvents(device, _app, new AppEventListener(OnAppMessage));
            }
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Device refresh failed: {ex.Message}");
        }
    }

    public Task<bool> SendAsync(long deviceId, IDictionary<string, object?> message)
    {
        if (_sdk is null || _app is null || !_devices.TryGetValue(deviceId, out var device))
        {
            Log?.Invoke("Send skipped: no SDK or unknown device.");
            return Task.FromResult(false);
        }

        var tcs = new TaskCompletionSource<bool>();
        try
        {
            _sdk.SendMessage(device, _app, JavaConvert.ToJava(message), new SendListener((_, _, status) =>
            {
                var ok = status == ConnectIQSdk.IQMessageStatus.Success;
                if (!ok)
                {
                    Log?.Invoke($"Send to {device.FriendlyName} failed: {status}");
                }
                tcs.TrySetResult(ok);
            }));
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Send threw: {ex.Message}");
            tcs.TrySetResult(false);
        }
        return tcs.Task;
    }

    public void Shutdown()
    {
        if (_sdk is null)
        {
            return;
        }
        // Each step separately: one failing (e.g. "Receiver not registered")
        // must not skip the others.
        try
        {
            _sdk.UnregisterAllForEvents();
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Unregister: {ex.Message}");
        }
        try
        {
            _sdk.Shutdown(Android.App.Application.Context);
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Shutdown: {ex.Message}");
        }
        _sdk = null;
        IsReady = false;
        _devices.Clear();
        _appInstalledOn.Clear();
    }

    private void OnDeviceStatus(IQDevice device, IQDevice.IQDeviceStatus status)
    {
        Log?.Invoke($"{device.FriendlyName}: {status}");
        if (status == IQDevice.IQDeviceStatus.Connected && _sdk is not null && _app is not null)
        {
            // Re-register after the watch reconnects, so its messages keep arriving.
            try
            {
                _devices[device.DeviceIdentifier] = device;
                _sdk.RegisterForAppEvents(device, _app, new AppEventListener(OnAppMessage));
            }
            catch (Exception ex)
            {
                Log?.Invoke($"Re-register failed: {ex.Message}");
            }
        }
    }

    private void OnAppMessage(IQDevice device, IList<Java.Lang.Object> messages, ConnectIQSdk.IQMessageStatus status)
    {
        if (status != ConnectIQSdk.IQMessageStatus.Success)
        {
            Log?.Invoke($"Receive from {device.FriendlyName} failed: {status}");
            return;
        }

        foreach (var raw in messages)
        {
            var value = JavaConvert.FromJava(raw);
            var data = value as IReadOnlyDictionary<string, object?>
                ?? new Dictionary<string, object?> { ["text"] = value?.ToString() };
            MessageReceived?.Invoke(new WatchMessage(device.FriendlyName ?? "watch", device.DeviceIdentifier, data));
        }
    }

    // ---- Java listener adapters -------------------------------------------

    private sealed class SdkListener(Action onReady, Action<ConnectIQSdk.IQSdkErrorStatus> onError, Action onShutdown)
        : Java.Lang.Object, ConnectIQSdk.IConnectIQListener
    {
        public void OnSdkReady() => onReady();
        public void OnInitializeError(ConnectIQSdk.IQSdkErrorStatus? status) => onError(status!);
        public void OnSdkShutDown() => onShutdown();
    }

    private sealed class DeviceListener(Action<IQDevice, IQDevice.IQDeviceStatus> onChange)
        : Java.Lang.Object, ConnectIQSdk.IQDeviceEventListener
    {
        public void OnDeviceStatusChanged(IQDevice? device, IQDevice.IQDeviceStatus? status) => onChange(device!, status!);
    }

    private sealed class AppInfoListener(Action<IQApp> onInfo, Action<string> onNotInstalled)
        : Java.Lang.Object, ConnectIQSdk.IQApplicationInfoListener
    {
        public void OnApplicationInfoReceived(IQApp? app) => onInfo(app!);
        public void OnApplicationNotInstalled(string? applicationId) => onNotInstalled(applicationId ?? string.Empty);
    }

    private sealed class AppEventListener(Action<IQDevice, IList<Java.Lang.Object>, ConnectIQSdk.IQMessageStatus> onMessage)
        : Java.Lang.Object, ConnectIQSdk.IQApplicationEventListener
    {
        public void OnMessageReceived(IQDevice? device, IQApp? app, IList<Java.Lang.Object>? message, ConnectIQSdk.IQMessageStatus? status)
            => onMessage(device!, message ?? new List<Java.Lang.Object>(), status!);
    }

    private sealed class SendListener(Action<IQDevice, IQApp, ConnectIQSdk.IQMessageStatus> onStatus)
        : Java.Lang.Object, ConnectIQSdk.IQSendMessageListener
    {
        public void OnMessageStatus(IQDevice? device, IQApp? app, ConnectIQSdk.IQMessageStatus? status)
            => onStatus(device!, app!, status!);
    }
}

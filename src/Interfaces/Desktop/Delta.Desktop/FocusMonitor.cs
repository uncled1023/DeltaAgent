using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Delta.Desktop;

/// <summary>
/// Lightweight, privacy-strict Windows ambient focus monitor. Classifies coarse state (<c>available</c>, <c>inMeeting</c>,
/// <c>presenting</c>, <c>deepFocus</c>, <c>away</c>) strictly from mic/camera active status, OS presentation/fullscreen
/// notification state, and input idle time—NEVER reading window titles or screen contents.
/// </summary>
internal sealed class FocusMonitor : IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan AwayThreshold = TimeSpan.FromMinutes(5);

    private readonly SettingsStore _settings;
    private readonly DeltaLink _link;
    private readonly CancellationTokenSource _stop = new();
    private string _lastSent = "";

    public FocusMonitor(SettingsStore settings, DeltaLink link)
    {
        _settings = settings;
        _link = link;
    }

    /// <summary>Pure coarse classifier suitable for unit testing without Win32 calls.</summary>
    public static string Classify(bool micOrCamInUse, bool presentingOrFullscreen, TimeSpan idleTime)
    {
        if (presentingOrFullscreen)
        {
            return "presenting";
        }
        if (micOrCamInUse)
        {
            return "inMeeting";
        }
        if (idleTime >= AwayThreshold)
        {
            return "away";
        }
        return "available";
    }

    public void Start() => _ = RunAsync(_stop.Token);

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_link.State == LinkState.Online && _settings.Token is { } token)
                {
                    var state = Classify(IsMicOrCameraActive(), IsPresentingOrFullscreen(), GetIdleTime());
                    await PostStateAsync(token, state, ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Transient network / registry hiccup: retry on next heartbeat.
            }
            try
            {
                await Task.Delay(PollInterval, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    internal async Task<bool> PostStateAsync(string token, string state, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, _settings.Current.Address + "/api/presence/desktop")
        {
            Content = JsonContent.Create(new { device = Environment.MachineName, state }),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var resp = await _link.Http.SendAsync(req, ct);
        if (resp.IsSuccessStatusCode)
        {
            _lastSent = state;
            return true;
        }
        return false;
    }

    public string LastSent => _lastSent;

    public void Dispose() => _stop.Cancel();

    private static bool IsPresentingOrFullscreen()
    {
        if (SHQueryUserNotificationState(out var state) != 0)
        {
            return false;
        }
        // QUNS_BUSY (2), QUNS_RUNNING_D3D_FULL_SCREEN (3), QUNS_PRESENTATION_MODE (4)
        return state is 2 or 3 or 4;
    }

    private static TimeSpan GetIdleTime()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info))
        {
            return TimeSpan.Zero;
        }
        var elapsedMs = unchecked((uint)Environment.TickCount - info.dwTime);
        return TimeSpan.FromMilliseconds(elapsedMs);
    }

    private static bool IsMicOrCameraActive() =>
        AnyConsentActive(@"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone")
        || AnyConsentActive(@"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\webcam");

    private static bool AnyConsentActive(string keyPath)
    {
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(keyPath);
            if (root is null)
            {
                return false;
            }
            foreach (var name in root.GetSubKeyNames())
            {
                using var sub = root.OpenSubKey(name);
                if (sub is null)
                {
                    continue;
                }
                if (IsActiveLeaf(sub))
                {
                    return true;
                }
                if (name.Equals("NonPackaged", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var np in sub.GetSubKeyNames())
                    {
                        using var leaf = sub.OpenSubKey(np);
                        if (leaf is not null && IsActiveLeaf(leaf))
                        {
                            return true;
                        }
                    }
                }
            }
        }
        catch
        {
            // Registry unavailable or restricted.
        }
        return false;
    }

    private static bool IsActiveLeaf(RegistryKey key) =>
        key.GetValue("LastUsedTimeStop") is long stop && stop == 0
        && key.GetValue("LastUsedTimeStart") is long start && start > 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);
}

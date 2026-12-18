using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Delta.Desktop;

/// <summary>What this computer remembers. The token is kept encrypted for this Windows user (<see cref="SettingsStore"/>).</summary>
internal sealed record Settings
{
    /// <summary>Delta's address, as typed when pairing. Empty until then: the app carries none.</summary>
    public string Address { get; init; } = "";
    public string ProtectedToken { get; init; } = "";
    public long DeviceId { get; init; }
    public string DeviceName { get; init; } = "";

    public string Shortcut { get; init; } = "Ctrl+Alt+Space";

    /// <summary>Delta stays in the corner. Off: it's only there while you're talking to it.</summary>
    public bool StayInCorner { get; init; } = true;

    /// <summary>A dark disc behind Delta (docs/design/README.md: off by default).</summary>
    public bool Background { get; init; }

    public bool HideFromSharing { get; init; } = true;

    /// <summary>Moves even when Windows' animations are turned off.</summary>
    public bool AlwaysMove { get; init; }

    /// <summary>Where you dragged Delta to: its middle, in screen pixels. Null: the corner.</summary>
    public int? X { get; init; }
    public int? Y { get; init; }

    /// <summary>Updates from Delta: "auto" (while Delta isn't in use), "ask" (when you say), or "off".</summary>
    public string Updates { get; init; } = "auto";

    /// <summary>Delta's update key, remembered from the Delta this computer is paired with (base64). Empty: not yet.</summary>
    public string UpdateKey { get; init; } = "";

    /// <summary>A version that was put back (it didn't reach Delta): not tried again.</summary>
    public string FailedUpdate { get; init; } = "";

    /// <summary>Delta's window: where it was and its size (screen pixels; width 0: never opened), and whether maximized.</summary>
    public int WindowX { get; init; }
    public int WindowY { get; init; }
    public int WindowWidth { get; init; }
    public int WindowHeight { get; init; }
    public bool WindowMaximized { get; init; }

    /// <summary>The panel's size, at 100% scaling.</summary>
    public int PanelWidth { get; init; } = 420;
    public int PanelHeight { get; init; } = 620;
}

/// <summary>Reads and writes settings.json. The token is encrypted with the Windows user's own key (DPAPI): useless in a copied file.</summary>
internal sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly byte[] Purpose = "Delta.Desktop token"u8.ToArray();

    private readonly string _file;

    public SettingsStore(string folder)
    {
        _file = Path.Combine(folder, "settings.json");
        Current = Load();
    }

    public Settings Current { get; private set; }

    public string? Token
    {
        get
        {
            if (Current.ProtectedToken.Length == 0)
            {
                return null;
            }
            try
            {
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(Current.ProtectedToken), Purpose, DataProtectionScope.CurrentUser));
            }
            catch (Exception e) when (e is CryptographicException or FormatException)
            {
                return null;  // another Windows user's file, or a new password set by force: pair again
            }
        }
    }

    public static string Protect(string token) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(token), Purpose, DataProtectionScope.CurrentUser));

    public void Change(Func<Settings, Settings> change)
    {
        Current = change(Current);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var next = _file + ".new";
            File.WriteAllText(next, JsonSerializer.Serialize(Current, Json));
            File.Move(next, _file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write(e);
        }
    }

    private Settings Load()
    {
        try
        {
            return File.Exists(_file) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(_file)) ?? new() : new();
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Write(e);
            return new();
        }
    }
}

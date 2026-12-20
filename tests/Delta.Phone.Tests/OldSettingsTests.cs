using Delta.Phone.Assistant;
using Microsoft.Maui.Storage;
using Xunit;

namespace Delta.Phone.Tests;

/// <summary>Settings named in snake case before move to their names now, each with its value as it was.</summary>
public class OldSettingsTests
{
    [Fact]
    public void EverySettingMovesWithItsValueOnce()
    {
        var preferences = new FakePreferences();
        var secrets = new FakeSecrets();
        preferences.Values["delta_url"] = "http://192.0.2.10:5180";
        preferences.Values["delta_device_id"] = 42L;
        preferences.Values["wake_word_sensitivity"] = 2;
        preferences.Values["share_location"] = false;
        preferences.Values["read_app_com.whatsapp"] = false;
        preferences.Values["claude_direct_local_2026-12-18"] = 900L;
        preferences.Values["ha_url"] = "http://ha.example:8123";
        preferences.Values["weather_app"] = "old";
        preferences.Values["weatherApp"] = "new";  // set under its new name already: kept
        secrets.Values["delta_token"] = "dlt_test";
        secrets.Values["ha_token"] = "ha";

        OldSettings.Move(preferences, secrets, ["com.whatsapp", "org.thoughtcrime.securesms"], new DateTime(2026, 12, 18));

        Assert.Equal(new Dictionary<string, object>
        {
            ["deltaUrl"] = "http://192.0.2.10:5180", ["deltaDeviceId"] = 42L, ["wakeWordSensitivity"] = 2, ["shareLocation"] = false,
            ["readApp:com.whatsapp"] = false, ["claudeDirectLocal:2026-12-18"] = 900L, ["weatherApp"] = "new",
        }, preferences.Values);
        Assert.Equal(new Dictionary<string, string> { ["deltaToken"] = "dlt_test" }, secrets.Values);

        OldSettings.Move(preferences, secrets, [], new DateTime(2026, 12, 18));  // again: nothing to move
        Assert.Equal(7, preferences.Values.Count);
    }

    [Fact]
    public void EveryNameNowIsCamelCase()
    {
        Assert.All(OldSettings.Renamed.Select(r => r.New).Concat(OldSettings.RenamedSecrets.Select(r => r.New)),
            name => Assert.Matches("^[a-z][A-Za-z0-9]*$", name));
        Assert.Equal(OldSettings.Renamed.Count, OldSettings.Renamed.Select(r => r.New).Distinct().Count());
    }

    private sealed class FakePreferences : IPreferences
    {
        public Dictionary<string, object> Values { get; } = [];

        public bool ContainsKey(string key, string? sharedName = null) => Values.ContainsKey(key);
        public void Remove(string key, string? sharedName = null) => Values.Remove(key);
        public void Clear(string? sharedName = null) => Values.Clear();
        public void Set<T>(string key, T value, string? sharedName = null) => Values[key] = value!;
        public T Get<T>(string key, T defaultValue, string? sharedName = null) => Values.TryGetValue(key, out var v) ? (T)v : defaultValue;
    }

    private sealed class FakeSecrets : ISecureStorage
    {
        public Dictionary<string, string> Values { get; } = [];

        public Task<string?> GetAsync(string key) => Task.FromResult(Values.TryGetValue(key, out var v) ? v : null);
        public Task SetAsync(string key, string value)
        {
            Values[key] = value;
            return Task.CompletedTask;
        }
        public bool Remove(string key) => Values.Remove(key);
        public void RemoveAll() => Values.Clear();
    }
}

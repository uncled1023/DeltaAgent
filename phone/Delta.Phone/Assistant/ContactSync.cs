namespace Delta.Phone.Assistant;

/// <summary>
/// Sends the phone's contacts to Delta: once a day when the app opens, or on demand from Settings.
/// Asks for the contacts permission the first time.
/// </summary>
public static class ContactSync
{
    private const string LastSyncKey = "contactsSyncedAt";

    public static DateTimeOffset? LastSync =>
        Preferences.ContainsKey(LastSyncKey) ? DateTimeOffset.FromUnixTimeSeconds(Preferences.Get(LastSyncKey, 0L)) : null;

    /// <summary>Returns the number of contacts Delta stored, or null if skipped (recent sync / no permission).</summary>
    public static async Task<int?> SyncAsync(DeltaClient delta, bool force, CancellationToken ct = default)
    {
        if (!force && LastSync is { } last && DateTimeOffset.UtcNow - last < TimeSpan.FromHours(24))
        {
            return null;
        }
        var status = await MainThread.InvokeOnMainThreadAsync(() => Permissions.RequestAsync<Permissions.ContactsRead>());
        if (status != PermissionStatus.Granted)
        {
            return null;
        }
        var contacts = await Task.Run(PhoneContacts.ReadAll, ct);
        var stored = await delta.UploadContactsAsync(contacts, ct);
        Preferences.Set(LastSyncKey, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        return stored;
    }
}

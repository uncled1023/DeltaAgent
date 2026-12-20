using System.Collections.Concurrent;
using System.Security.Cryptography;
using Delta.Sealing;
using Delta.Workspaces;
using Delta.Workspaces.Spoke;

namespace Delta.Agent.Tests;

/// <summary>
/// Settings put on a workspace in a test as the workspace takes them from Delta: signed by the owner key it pinned, with the
/// next version. A workspace checks what its file holds every time it reads it, so settings written there unsigned would be
/// taken only when tighter than the defaults.
/// </summary>
internal static class TestSettings
{
    private static readonly ConcurrentDictionary<string, (string Pub, ECDsa Key)> Owners = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Signs <paramref name="settings"/> for <paramref name="instance"/> and keeps them as taken. The owner key is
    /// <paramref name="owner"/> when given (the test's own, pinned here), else one made for this workspace's folder.
    /// </summary>
    public static void Put(WorkspaceInstance instance, WorkspaceSettings settings, (string Pub, ECDsa Key)? owner = null)
    {
        var (pub, key) = owner ?? Owners.GetOrAdd(instance.DataDirectory, _ =>
        {
            if (instance.Config.OwnerPub is not null)
            {
                throw new InvalidOperationException("This workspace trusts an owner key the test made: give it to TestSettings.Put.");
            }
            var (made, _, k) = SealFormat.NewOwner();
            return (made, k);
        });
        var config = instance.Config;
        var json = (settings with { Version = SealFormat.NextSettingsVersion(config.SettingsVersion ?? 0, DateTimeOffset.UtcNow) }).ToJson();
        var at = SealFormat.Now();
        var signature = new KeySignature(SealFormat.Owner, at, SealFormat.SignWith(key, SealFormat.SettingsStatement(instance.Name, json, at, SealFormat.Owner)));
        instance.Update(c => c with
        {
            OwnerPub = pub, Settings = json, SettingsBy = SealFormat.Owner, SignedSettings = json, SettingsSignature = signature,
            SettingsChain = [], SettingsVersion = WorkspaceSettings.Parse(json)!.Version,
        });
    }
}

using System.Text.Json;

using Delta.Sealing;

namespace Delta.Agent;

/// <summary>The match key, sealed by a device for every approved device (Delta keeps only this), and who sealed it.</summary>
public sealed record SharedMatchKey(string By, string Id, SealedEnvelope Envelope);

/// <summary>
/// The match key (docs/orchestrator.md, "Structure crosses"): made on a device, sealed for every approved device and kept on
/// Delta only as ciphertext, sent to each workspace through its sealed setup channel. Delta never opens it. Devices tell
/// who has an older one by its id (<see cref="Delta.Agent.Picture.MatchTokens.IdOf"/>), which says nothing of the key.
/// </summary>
public sealed class MatchKeyShare(DeltaOptions options, KeyDirectory keys)
{
    public const string Ref = SealFormat.MatchKeyRef;
    public const string Sealer = "devices";

    private string Path => options.DataPath("match-key.json");
    private readonly Lock _gate = new();

    public SharedMatchKey? Get()
    {
        lock (_gate)
        {
            try
            {
                return File.Exists(Path) ? JsonSerializer.Deserialize<SharedMatchKey>(File.ReadAllText(Path)) : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Keeps a device's sealing of the key: signed by an approved device, for approved devices only. A device that opens it
    /// checks the id against the key itself.
    /// </summary>
    public string? Put(SharedMatchKey share)
    {
        var valid = keys.ValidKeys();
        var e = share.Envelope;
        if (valid.FirstOrDefault(k => k.KeyId == share.By) is not { } by)
        {
            return "Only an approved device can share the match key.";
        }
        if (e.Ref != Ref || e.Workspace != Sealer || share.Id.Length is < 8 or > 40)
        {
            return "That isn't the match key.";
        }
        if (!SealFormat.Verify(by.SignPub, SealFormat.SealedStatement(e.Ref, e.Workspace, e.Created, e.Expires, e.Nonce, e.Ciphertext, e.Commit), e.Signature))
        {
            return "It isn't signed by that device.";
        }
        if (e.Wraps.Count == 0 || e.Wraps.Any(w => valid.All(k => k.KeyId != w.Key)))
        {
            return "It's sealed for a key that isn't approved.";
        }
        lock (_gate)
        {
            File.WriteAllText(Path, JsonSerializer.Serialize(share));
        }
        return null;
    }
}

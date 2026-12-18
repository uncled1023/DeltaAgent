namespace Delta.Agent.Data.Conversion;

/// <summary>
/// Files and folders Delta named in snake case before, moved once to their names now (<c>anthropic_key.txt</c> is
/// <c>anthropic-key.txt</c>), when its databases are made ready. One already under its new name is left where it is.
/// </summary>
public static class OldFileNames
{
    /// <summary>Each old name and its new one, in Delta's folder, a workspace's, or the wake-word training's.</summary>
    public static readonly IReadOnlyList<(string Old, string New)> Renamed =
    [
        ("anthropic_key.txt", "anthropic-key.txt"),
        ("ha_token.txt", "ha-token.txt"),
        ("google_maps_key.txt", "google-maps-key.txt"),
        ("phone_location.json", "phone-location.json"),
        ("id_key", "id-key"),
        ("usps_api.json", "usps-api.json"),
        ("ups_api.json", "ups-api.json"),
        ("fedex_api.json", "fedex-api.json"),
        ("hf_cache", "hf-cache"),
    ];

    /// <summary>The bridge's key, named by the bridge (which moves it itself when it starts): read here until it has.</summary>
    public const string BridgeKey = "bridge_key.txt";

    /// <summary>Moves each old name in <paramref name="directory"/> to its new one; what was moved, for saying so.</summary>
    public static IReadOnlyList<string> Move(string directory)
    {
        var moved = new List<string>();
        if (!Directory.Exists(directory))
        {
            return moved;
        }
        foreach (var (old, now) in Renamed)
        {
            var from = Path.Combine(directory, old);
            var to = Path.Combine(directory, now);
            if (File.Exists(to) || Directory.Exists(to))
            {
                continue;
            }
            if (File.Exists(from))
            {
                File.Move(from, to);
            }
            else if (Directory.Exists(from))
            {
                Directory.Move(from, to);
            }
            else
            {
                continue;
            }
            moved.Add($"{Path.Combine(directory, old)} is now {now}");
        }
        return moved;
    }
}

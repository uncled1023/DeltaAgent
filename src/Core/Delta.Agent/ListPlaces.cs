using System.Text.Json;
using System.Text.RegularExpressions;

namespace Delta.Agent;

/// <summary>Lists that are in the workspace <paramref name="To"/> now.</summary>
public sealed record ListsMoved(string? To, List<string>? Lists);

/// <summary>
/// Whose each list in the phone's offline snapshot is (<see cref="OfflineData"/>): the snapshot names the default workspace's
/// lists as they are ("shopping") and another's by its own name when that's free ("errands"), else with its workspace's
/// ("notes (hgc)"). A change the phone makes to one offline (<see cref="Sync"/>) goes to the workspace that has it, under its
/// own name there. Kept in the data folder, so it holds across restarts for a phone that still has an older snapshot.
/// </summary>
public sealed partial class ListPlaces(DeltaOptions options)
{
    private readonly string _path = options.DataPath("list-places.json");
    private readonly Lock _gate = new();
    private Dictionary<string, Place>? _places;

    /// <summary>A list as the snapshot names it: its workspace (null: this engine's own) and its name there.</summary>
    public sealed record Place(string? Workspace, string List);

    /// <summary>Takes whose the snapshot's lists are; a name the snapshot now gives another list is that one's from now on.</summary>
    public void Remember(IReadOnlyDictionary<string, (string? Workspace, string List)> lists)
    {
        lock (_gate)
        {
            var places = Load();
            var changed = false;
            foreach (var (key, (workspace, list)) in lists)
            {
                var place = new Place(workspace, list);
                if (!places.TryGetValue(key, out var was) || was != place)
                {
                    places[key] = place;
                    changed = true;
                }
            }
            if (changed)
            {
                File.WriteAllText(_path, JsonSerializer.Serialize(places));
            }
        }
    }

    /// <summary>
    /// Whose the list <paramref name="key"/> is: as the snapshot named it, else from its name ("notes (hgc)": HGC's notes, if
    /// <paramref name="isWorkspace"/> says there's such a workspace). Null when it's not known: the default's.
    /// </summary>
    public Place? Of(string key, Func<string, bool> isWorkspace)
    {
        key = key.Trim();
        lock (_gate)
        {
            if (Load().TryGetValue(key, out var known))
            {
                return known;
            }
        }
        return Suffixed().Match(key) is { Success: true } m && m.Groups[2].Value.ToLowerInvariant() is var w && isWorkspace(w)
            ? new Place(w, m.Groups[1].Value.Trim()) : null;
    }

    private Dictionary<string, Place> Load()
    {
        if (_places is not null)
        {
            return _places;
        }
        try
        {
            _places = File.Exists(_path) ? JsonSerializer.Deserialize<Dictionary<string, Place>>(File.ReadAllText(_path)) : null;
        }
        catch (JsonException)
        {
            _places = null;
        }
        return _places = new Dictionary<string, Place>(_places ?? [], StringComparer.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"^(.+) \(([a-z0-9_-]+)\)$", RegexOptions.IgnoreCase)]
    private static partial Regex Suffixed();
}

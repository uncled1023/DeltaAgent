using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant;

/// <summary>
/// Which loop: Delta's own engine's by its number, any workspace's by its global id (owner:kind:id, which every loop from
/// Delta now has). What's done to it is sent by the global id when there is one, so it reaches the workspace that owns it.
/// </summary>
/// <summary>The workspaces as the user named them, for labels on items from another workspace.</summary>
public static class Workspaces
{
    /// <summary>Short names (HGC) in capitals, others capitalized (Work).</summary>
    public static string Name(string w) => w.Length <= 4 ? w.ToUpperInvariant() : char.ToUpperInvariant(w[0]) + w[1..];

    /// <summary>An item's workspace's name ("HGC", "Work"); null for Delta's own (Personal) or when it doesn't say.</summary>
    public static string? Of(JsonObject item) => (string?)item["workspace"] is { Length: > 0 } w && w != "personal" ? Name(w) : null;
}

public readonly record struct LoopRef(long Id, string? Gid = null)
{
    public static implicit operator LoopRef(long id) => new(id);

    /// <summary>The same loop (by global id when it has one).</summary>
    public bool Is(JsonNode? item) => Gid is { } gid ? (string?)item?["gid"] == gid : Id != 0 && Offline.Overlay.Id(item?["id"]) == Id;
}

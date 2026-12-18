using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant;

/// <summary>
/// The shopping list (Delta's own). Reads are saved like every screen's; changes go through the journal, so the list works in a
/// store with no signal: checked off, added or edited there, it syncs once Delta answers (see Offline/Overlay for how it looks
/// meanwhile).
/// </summary>
public sealed partial class DeltaClient
{
    public const string ShoppingPath = "/api/shopping";

    /// <summary>The list in groups (by store, or the kind of store), buy-again ideas, bought lately, stores used before.</summary>
    public async Task<JsonObject?> GetShoppingAsync(CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Get, ShoppingPath, null, ct) as JsonObject;

    /// <summary>Puts something on the list ("2 lbs ground beef": Delta reads the amount unless quantity is given). Returns its id.</summary>
    public async Task<long> AddShoppingAsync(string name, string? quantity = null, string? note = null, string? store = null, CancellationToken ct = default)
    {
        var (id, reference) = Offline.NewLocalId();
        await ChangeAsync("shopping.add", new JsonObject
        {
            ["ref"] = reference, ["name"] = name.Trim(), ["quantity"] = quantity, ["note"] = note, ["store"] = store,
        }, ct);
        return Offline.ServerIdOf(id) ?? id;
    }

    /// <summary>bought, removed (taken off without buying) or open (back on: undo).</summary>
    public Task SetShoppingStatusAsync(long id, string status, CancellationToken ct = default) =>
        ChangeAsync("shopping.status", new JsonObject { ["id"] = Offline.IdForSync(id), ["status"] = status }, ct);

    /// <summary>A new name, amount, note or store ("" clears the amount, note or store).</summary>
    public Task EditShoppingAsync(long id, string name, string quantity, string note, string store, CancellationToken ct = default) =>
        ChangeAsync("shopping.edit", new JsonObject
        {
            ["id"] = Offline.IdForSync(id), ["name"] = name.Trim(), ["quantity"] = quantity.Trim(), ["note"] = note.Trim(), ["store"] = store.Trim(),
        }, ct);

    /// <summary>A buy-again idea: not now (it stays away for about another of its intervals).</summary>
    public Task DismissShoppingAsync(string key, int days, CancellationToken ct = default) =>
        ChangeAsync("shopping.dismiss", new JsonObject { ["key"] = key, ["days"] = days }, ct);
}

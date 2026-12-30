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
    public async Task<JsonObject?> GetShoppingAsync(CancellationToken ct = default)
    {
        var list = await SendAsync(HttpMethod.Get, ShoppingPath, null, ct) as JsonObject;
        _shoppingIn = (string?)list?["in"];
        return list;
    }

    /// <summary>With the house's list shown to others: what's on the user's own, which only they see. Null: there's none apart.</summary>
    public async Task<JsonObject?> GetOwnShoppingAsync(CancellationToken ct = default)
    {
        if (_shoppingIn is null || Places is not { } places || places.Default == _shoppingIn || Workspaces.SharedWith(_shoppingIn, "shopping") is null)
        {
            return null;
        }
        try
        {
            return await SendAsync(HttpMethod.Get, In(ShoppingPath, places.Default), null, ct) as JsonObject;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;  // out of touch, and none saved: the shared list is still shown
        }
    }

    /// <summary>
    /// Whose list is shown. An item's number is that workspace's, so a change to it says so: made offline, it still reaches the
    /// right item when the house is in another workspace by the time it's sent. One added here has no number yet, and goes
    /// where the shopping list is then.
    /// </summary>
    private string? _shoppingIn;

    private JsonObject OnShown(long id, JsonObject change, string? of)
    {
        if (id > 0 && (of ?? _shoppingIn) is { Length: > 0 } workspace)
        {
            change["in"] = workspace;
        }
        return change;
    }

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
    public Task SetShoppingStatusAsync(long id, string status, string? of = null, CancellationToken ct = default) =>
        ChangeAsync("shopping.status", OnShown(id, new JsonObject { ["id"] = Offline.IdForSync(id), ["status"] = status }, of), ct);

    /// <summary>A new name, amount, note or store ("" clears the amount, note or store).</summary>
    public Task EditShoppingAsync(long id, string name, string quantity, string note, string store, string? of = null, CancellationToken ct = default) =>
        ChangeAsync("shopping.edit", OnShown(id, new JsonObject
        {
            ["id"] = Offline.IdForSync(id), ["name"] = name.Trim(), ["quantity"] = quantity.Trim(), ["note"] = note.Trim(), ["store"] = store.Trim(),
        }, of), ct);

    /// <summary>A buy-again idea: not now (it stays away for about another of its intervals).</summary>
    public Task DismissShoppingAsync(string key, int days, CancellationToken ct = default) =>
        ChangeAsync("shopping.dismiss", new JsonObject { ["key"] = key, ["days"] = days }, ct);
}

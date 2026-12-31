using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Workspaces;

namespace Delta.Agent.Picture;

/// <param name="From">Who shouldn't see it, by id; none: everyone else it's shared with.</param>
/// <param name="Until">The day they see it again (YYYY-MM-DD); none: until the user shows it.</param>
/// <param name="Show">Show it to them again.</param>
public sealed record HideAsk(IReadOnlyList<string>? From = null, string? Until = null, bool Show = false);

/// <param name="Mine">The user hid it, so they can show it again.</param>
/// <param name="Text">"Hidden from Robin until Jan 5"; null when it's hidden from nobody.</param>
/// <param name="Others">Who it could be hidden from.</param>
/// <param name="Leaves">Hidden from all of them, it's only the user's.</param>
/// <param name="From">Who of them it's hidden from now, by id.</param>
/// <param name="Until">The day they see it again (YYYY-MM-DD).</param>
public sealed record HideState(bool Mine, string? Text, IReadOnlyList<HousePerson> Others, bool Leaves = false, IReadOnlyList<string>? From = null, string? Until = null);

/// <param name="Now">Where it is now, by global id.</param>
/// <param name="Moving">It's still on its way (a long recording): it goes on by itself.</param>
public sealed record HideDone(string? Error, string? Now = null, bool Moving = false);

/// <summary>
/// Hiding something at home from someone else there (docs/architecture/household.md, "Surprises"): one of them, several or all.
/// The house's workspace does it (<see cref="Hiding"/>), before anything goes to their Delta; a to-do, a note or something to
/// buy that's hidden from all of them leaves the house instead (<see cref="Shares.HideAsync"/>). This is the user's side:
/// what can be hidden, from whom, and asking for it.
/// </summary>
public sealed class Hides(DeltaOptions options, PictureStore picture, SharingView sharing, EngineForward forward, Shares shares, ShareStore store, CalendarShares calendars, TripShares trips, DeliveryShares deliveries)
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/hidden/{gid}", async (string gid, Hides hides, CancellationToken ct) => await hides.OfAsync(Uri.UnescapeDataString(gid), ct) is { } state ? Results.Ok(state) : Results.NotFound());
        api.MapPost("/hidden/{gid}", async (string gid, HideAsk ask, Hides hides, CancellationToken ct) =>
        {
            var done = await hides.AskAsync(Uri.UnescapeDataString(gid), ask, ct);
            return done.Error is { } problem ? Results.BadRequest(new { error = problem }) : Results.Ok(new { ok = true, now = done.Now, moving = done.Moving });
        });
        // What's the user's alone until a day, by where it is now.
        api.MapGet("/hidden", (Hides hides, ShareStore store) => Results.Ok(store.Hidden().Select(h => new { gid = h.Key, text = hides.Until(h.Key, h.Value) })));
    }

    /// <summary>What someone added there leaves the house when it's hidden from everyone else in it.</summary>
    private static bool Leaves(string kind) => kind is RecordKinds.Loop or RecordKinds.Note or RecordKinds.Shopping;

    private static string? AreaOf(string kind) => Leaves(kind) ? Shares.AreaOf(kind) : kind is RecordKinds.Package or RecordKinds.Event or RecordKinds.Booking or RecordKinds.Transaction ? MemberAccess.AreaOf(kind) : null;

    /// <summary>One of the user's own, on a calendar or a trip they share, or a package; null when it isn't.</summary>
    private HideState? Own(ItemId id) => id.Kind == RecordKinds.Package ? deliveries.StateOf(id) : calendars.StateOf(id) ?? trips.StateOf(id);

    /// <summary>The same surprise may be on both: whichever it's hidden on, it goes from the other too.</summary>
    private async Task<string?> OwnAsync(ItemId id, HideAsk ask, CancellationToken ct)
    {
        if (id.Kind == RecordKinds.Package)
        {
            return await deliveries.HideAsync(id, ask, ct);
        }
        if (calendars.StateOf(id) is null)
        {
            var problem = await trips.HideAsync(id, ask, ct);
            await calendars.NowAsync(ct);
            return problem;
        }
        var why = await calendars.HideAsync(id, ask, ct);
        await trips.NowAsync(ct);
        return why;
    }

    /// <summary>Who else sees something of the house's, by its kind; none when it can't be hidden, or the user may only look at it.</summary>
    private List<HousePerson> Others(ItemId id) => id.Owner == options.House && options.HasHouse && !id.Local.StartsWith(HouseTripProjector.Prefix, StringComparison.Ordinal) && AreaOf(id.Kind) is { } area && sharing.MayChange(id.Owner, area)
        ? sharing.Among(id.Owner, area) : [];

    /// <summary>Whether anything at home could be hidden from someone now.</summary>
    public bool Possible => options.HasHouse && (sharing.Among(options.House, Areas.Shopping).Count > 0 || sharing.Among(options.House, Areas.Calendars).Count > 0
        || sharing.Among(options.House, Areas.Lists).Count > 0 || sharing.Among(options.House, Areas.Money).Count > 0);

    /// <summary>Whether it's hidden, and from whom it could be; null when that's nobody.</summary>
    public HideState? Of(string gid) => !ItemId.TryParse(gid, out var id) ? null
        : store.Hidden().GetValueOrDefault(id.ToString()) is { } share && id.Owner != options.House && sharing.Among(options.House, Shares.AreaOf(id.Kind)) is var all
            ? new HideState(true, Until(gid, share), all, true, [.. all.Select(p => p.Id)], share.Until.Iso())
        : Own(id) is { } own ? own
        : Others(id) is { Count: > 0 } others && picture.Get(id) is { Deleted: false } r ? State(id, r.Structure["hidden"] as JsonObject, others) : null;

    /// <summary>The same, for something to buy or a transaction too: there's no record of it, so the house is asked.</summary>
    public async Task<HideState?> OfAsync(string gid, CancellationToken ct)
    {
        if (ItemId.TryParse(gid, out var charge) && charge.Kind == RecordKinds.Transaction)
        {
            if (Others(charge) is not { Count: > 0 } all || await forward.SendAsync(charge.Owner, "GET", $"/api/transactions/{Uri.EscapeDataString(charge.Local)}", null, ct) is not (200, JsonObject t, null))
            {
                return null;
            }
            // Whoever shared that account too has it anyway.
            var holders = (t["holders"] as JsonArray ?? []).Select(p => (string?)p).ToHashSet();
            all.RemoveAll(p => holders.Contains(p.Id));
            return all.Count > 0 ? State(charge, t["item"]?["hidden"] as JsonObject, all) : null;
        }
        if (!ItemId.TryParse(gid, out var id) || id.Kind != RecordKinds.Shopping || id.Owner != options.House)
        {
            return Of(gid);
        }
        return Others(id) is { Count: > 0 } others && await forward.SendAsync(id.Owner, "GET", $"/api/shopping/{id.Local}/whole", null, ct) is (200, JsonObject whole, null)
            ? State(id, whole["hidden"] as JsonObject, others) : null;
    }

    private HideState State(ItemId id, JsonObject? hidden, List<HousePerson> others) => hidden is null ? new HideState(false, null, others, Leaves(id.Kind))
        : From(hidden, others) is var from ? new HideState((string?)hidden["by"] == options.Person, Say(from.Select(p => p.Name), Days.Parse((string?)hidden["until"])), others,
            Leaves(id.Kind), [.. from.Select(p => p.Id)], (string?)hidden["until"]) : null!;

    /// <summary>Who of the others it's hidden from, as the house says it (<see cref="Hiding.Mark"/>).</summary>
    private static List<HousePerson> From(JsonObject hidden, List<HousePerson> others) => (hidden["from"] as JsonArray)?.Select(p => (string?)p).ToHashSet() is { } from
        ? [.. others.Where(p => from.Contains(p.Id))] : [.. others.Where(p => p.Id != (string?)hidden["by"])];

    private string Until(string gid, StoredShare share) => Say(sharing.Among(options.House, Shares.AreaOf(ItemId.TryParse(gid, out var id) ? id.Kind : "")).Select(p => p.Name), share.Until);

    internal static string Say(IEnumerable<string> names, DateOnly? until) => string.Create(CultureInfo.InvariantCulture,
        $"Hidden from {(Doing.And([.. names]) is { Length: > 0 } who ? who : "the others")}{(until is { } day ? $" until {day:MMM d}" : "")}");

    /// <summary>
    /// Hides it from those it's asked for, whoever it was hidden from before, or shows it to everyone again. Something someone
    /// added there moves out of the house when that's all of them, and back when it isn't any more; else it's hidden where it is.
    /// </summary>
    public async Task<HideDone> AskAsync(string gid, HideAsk ask, CancellationToken ct)
    {
        if (ItemId.TryParse(gid, out var id) && Leaves(id.Kind))
        {
            id = store.Now(id);
            gid = id.ToString();
            if (ask.Show && id.Owner != options.House)
            {
                var shown = store.Hidden().GetValueOrDefault(gid) is { } share ? await shares.ShowAsync(id, share, ct) : await shares.ShareAsync(new ShareRequest(gid), ct);
                return new HideDone(shown.Error, shown.Now, shown.Moving);
            }
            var all = sharing.Among(options.House, Shares.AreaOf(id.Kind));
            var until = Days.Parse(ask.Until);
            if (!ask.Show && ask.Until is { Length: > 0 } && (until is null || until <= Days.Today))
            {
                return new HideDone("Give a day after today (YYYY-MM-DD).");
            }
            var everyone = ask.From is not { Count: > 0 } some || all.All(p => some.Contains(p.Id));
            if (!ask.Show && id.Owner != options.House)
            {
                if (store.Hidden().GetValueOrDefault(gid) is not { } away)
                {
                    return new HideDone("It's only yours already: nobody else sees it.");
                }
                if (everyone && until is not null)
                {
                    away.Until = until;
                    store.Save(away);
                    return new HideDone(null, gid);
                }
                if (everyone)
                {
                    away.Until = null;  // nothing brings it back but the user
                    store.Save(away);
                    return new HideDone(null, gid);
                }
                var shown = await shares.ShowAsync(id, away, ct, without: new HiddenFrom(ask.From, ask.Until));
                return new HideDone(shown.Error, shown.Now, shown.Moving);
            }
            if (!ask.Show && everyone)
            {
                var (result, found) = await shares.HideAsync(id, until, ct);
                if (!found)
                {
                    return new HideDone(result.Error, result.Now, result.Moving);
                }
                ask = ask with { From = null };
            }
        }
        return new HideDone(ItemId.TryParse(gid, out var mine) && Own(mine) is not null ? await OwnAsync(mine, ask, ct) : await InPlaceAsync(gid, ask, ct), gid);
    }

    /// <summary>Asks the house to hide it, or to show it again. Why not, for the user; null when it's done.</summary>
    private async Task<string?> InPlaceAsync(string gid, HideAsk ask, CancellationToken ct)
    {
        if (!ItemId.TryParse(gid, out var id) || Others(id).Count == 0)
        {
            return "Only something that's shared at home, and that you may change, can be hidden from someone there.";
        }
        var r = picture.Get(id);
        var asked = id.Kind is RecordKinds.Shopping or RecordKinds.Transaction;  // no record of it here
        if (id.Kind == RecordKinds.Transaction && !ask.Show && ask.From is not { Count: > 0 })
        {
            // Everyone it can be hidden from: not who has the account themselves.
            if (await OfAsync(gid, ct) is not { } state)
            {
                return "It can't be hidden: everyone else who sees it has that account themselves, or it isn't there any more.";
            }
            ask = ask with { From = [.. state.Others.Select(p => p.Id)] };
        }
        if (!asked && r is not { Deleted: false })
        {
            return "It isn't there any more.";
        }
        var start = r?.Structure["startUtc"] is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds((long)ms).ToString("O", CultureInfo.InvariantCulture) : null;
        var (status, answer, problem) = await forward.SendAsync(id.Owner, "POST",
            id.Kind switch { RecordKinds.Package or RecordKinds.Shopping => Hiding.PackagesPage, RecordKinds.Loop or RecordKinds.Note => Hiding.ListsPage, RecordKinds.Transaction => Hiding.MoneyPage, _ => Hiding.PlansPage },
            JsonSerializer.SerializeToNode(new HideRequest(id.Kind, id.Local, (string?)r?.Content?[id.Kind == RecordKinds.Loop ? "what" : "title"], start, ask.From, ask.Until, ask.Show), JsonSerializerOptions.Web), ct);
        if (problem is not null || status != 200)
        {
            return problem ?? (string?)(answer as JsonObject)?["error"] ?? (status == 404 ? "The workspace doesn't know how to do this yet: update it first." : $"It couldn't be done (HTTP {status}).");
        }
        // The pages say so as it is now, not a moment later.
        bool Shown() => picture.Get(id)?.Structure["hidden"] is not JsonObject h ? ask.Show
            : !ask.Show && Days.Parse((string?)h["until"]) == Days.Parse(ask.Until)
                && From(h, Others(id)).Select(p => p.Id).ToHashSet().SetEquals(ask.From is { Count: > 0 } from ? from : Others(id).Select(p => p.Id));
        for (var until = DateTimeOffset.UtcNow.AddSeconds(8); !asked && !Shown() && DateTimeOffset.UtcNow < until;)
        {
            await Task.Delay(150, ct);
        }
        return null;
    }

    /// <summary>
    /// What <paramref name="said"/> could mean, by global id or by words in it: at home, deliveries, plans from today on, open
    /// to-dos, notes and what's on the shopping list; with <paramref name="show"/>, what the user hid.
    /// </summary>
    public async Task<List<(ItemId Id, string What)>> FindAsync(string said, bool show, CancellationToken ct)
    {
        var hidden = store.Hidden();
        var found = Find(said).Where(f => !show || Of(f.Id.ToString()) is { Mine: true }).ToList();
        var words = said.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool Fits(ItemId id, string what) => id.ToString() == said.Trim() || words.Length > 0 && words.All(w => what.Contains(w, StringComparison.OrdinalIgnoreCase));
        found.AddRange(picture.Records(RecordKinds.Loop).Concat(picture.Records(RecordKinds.Note))
            .Where(r => !r.Deleted && r.Content is not null && (r.Id.Kind == RecordKinds.Note || r.IsOpen()))
            .Where(r => show ? hidden.ContainsKey(r.Id.ToString()) || Of(r.Id.ToString()) is { Mine: true } : Others(r.Id).Count > 0)
            .Select(r => (r.Id, What: (string?)r.Content![r.Id.Kind == RecordKinds.Loop ? "what" : "title"] ?? "")).Where(r => Fits(r.Id, r.What)));
        string[] house = shares.MayHide(RecordKinds.Shopping) ? [options.House] : [];
        foreach (var place in show ? hidden.Keys.Select(k => ItemId.TryParse(k, out var id) && id.Kind == RecordKinds.Shopping ? id.Owner : null).OfType<string>().Concat(house).Distinct() : house)
        {
            var (_, list, _) = await forward.SendAsync(place, "GET", "/api/shopping", null, ct);
            found.AddRange((list?["groups"] as JsonArray ?? []).SelectMany(g => g?["items"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(i => (Id: ItemId.Of(place, RecordKinds.Shopping, (long?)i["id"] ?? 0), What: (string?)i["text"] ?? "", Mine: i["hidden"] is JsonObject h && (string?)h["by"] == options.Person))
                .Where(i => Fits(i.Id, i.What) && (!show || i.Mine || hidden.ContainsKey(i.Id.ToString()))).Select(i => (i.Id, i.What)));
        }
        if (options.HasHouse && sharing.MayChange(options.House, Areas.Money) && sharing.Among(options.House, Areas.Money).Count > 0)
        {
            var (_, list, _) = await forward.SendAsync(options.House, "GET", "/api/transactions", null, ct);
            found.AddRange((list?["items"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(t => (Id: ItemId.Of(options.House, RecordKinds.Transaction, (string?)t["id"] ?? ""), Mine: t["hidden"] is JsonObject h && (string?)h["by"] == options.Person,
                    What: $"{(string?)t["merchant"]} {MonarchData.Dollars((double?)t["amount"] ?? 0)} on {(string?)t["date"]} ({(string?)t["account"]})"))
                .Where(t => Fits(t.Id, t.What) && (!show || t.Mine)).Select(t => (t.Id, t.What)));
        }
        return found;
    }

    private List<(ItemId Id, string What)> Find(string said)
    {
        var words = said.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var now = DateTimeOffset.UtcNow.AddDays(-1);
        return [.. new[] { RecordKinds.Package, RecordKinds.Booking, RecordKinds.Event }.SelectMany(kind => picture.Records(kind))
            .Where(r => !r.Deleted && r.Content is not null && (r.Owner == options.House ? Others(r.Id).Count > 0 : Own(r.Id) is not null))
            .Where(r => r.Kind != RecordKinds.Event || r.Structure["endUtc"] is not { } ms || DateTimeOffset.FromUnixTimeMilliseconds((long)ms) >= now)
            .Select(r => (r.Id, What: r.Kind == RecordKinds.Package ? $"{(string?)r.Content!["items"]} from {(string?)r.Content["store"]}"
                : $"{(string?)r.Content!["title"]} ({(string?)r.Structure["start"]})"))
            .Where(r => r.Id.ToString() == said.Trim() || words.Length > 0 && words.All(w => r.What.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .DistinctBy(r => r.What)];
    }
}

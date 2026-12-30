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
public sealed record HideState(bool Mine, string? Text, IReadOnlyList<HousePerson> Others);

/// <summary>
/// Hiding a package or a plan the house reads itself from someone else at home (docs/architecture/household.md, "Surprises").
/// The house's workspace does it (<see cref="Hiding"/>), before anything goes to their Delta; this is the user's side: what
/// can be hidden, from whom, and asking for it.
/// </summary>
public sealed class Hides(DeltaOptions options, PictureStore picture, SharingView sharing, EngineForward forward)
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/hidden/{gid}", (string gid, Hides hides) => hides.Of(Uri.UnescapeDataString(gid)) is { } state ? Results.Ok(state) : Results.NotFound());
        api.MapPost("/hidden/{gid}", async (string gid, HideAsk ask, Hides hides, CancellationToken ct) =>
            await hides.AskAsync(Uri.UnescapeDataString(gid), ask, ct) is { } problem ? Results.BadRequest(new { error = problem }) : Results.Ok(new { ok = true }));
    }

    private static string? AreaOf(string kind) => kind is RecordKinds.Package or RecordKinds.Event or RecordKinds.Booking ? MemberAccess.AreaOf(kind) : null;

    /// <summary>Who else sees something of the house's, by its kind; none when it can't be hidden, or the user may only look at it.</summary>
    private List<HousePerson> Others(ItemId id) => id.Owner == options.House && options.HasHouse && AreaOf(id.Kind) is { } area && sharing.MayChange(id.Owner, area)
        ? sharing.Among(id.Owner, area) : [];

    /// <summary>Whether anything at home could be hidden from someone now.</summary>
    public bool Possible => options.HasHouse && (sharing.Among(options.House, Areas.Shopping).Count > 0 || sharing.Among(options.House, Areas.Calendars).Count > 0);

    /// <summary>Whether it's hidden, and from whom it could be; null when that's nobody.</summary>
    public HideState? Of(string gid) => ItemId.TryParse(gid, out var id) && Others(id) is { Count: > 0 } others && picture.Get(id) is { Deleted: false } r
        ? new HideState(r.Structure["hidden"] is JsonObject h && (string?)h["by"] == options.Person, Text(r, others), others) : null;

    private string? Text(PictureRecord r, List<HousePerson> others)
    {
        if (r.Structure["hidden"] is not JsonObject h)
        {
            return null;
        }
        var from = (h["from"] as JsonArray)?.Select(p => (string?)p).ToHashSet();
        var names = others.Where(p => from is null ? p.Id != (string?)h["by"] : from.Contains(p.Id)).Select(p => p.Name).ToList();
        var until = DateOnly.TryParseExact((string?)h["until"], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? string.Create(CultureInfo.InvariantCulture, $" until {day:MMM d}") : "";
        return $"Hidden from {(names.Count == 0 ? "the others" : string.Join(" and ", names))}{until}";
    }

    /// <summary>Asks the house to hide it, or to show it again. Why not, for the user; null when it's done.</summary>
    public async Task<string?> AskAsync(string gid, HideAsk ask, CancellationToken ct)
    {
        if (!ItemId.TryParse(gid, out var id) || Others(id).Count == 0)
        {
            return "Only a delivery or a plan that's shared at home can be hidden from someone there.";
        }
        if (picture.Get(id) is not { Deleted: false } r)
        {
            return "It isn't there any more.";
        }
        var start = r.Structure["startUtc"] is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds((long)ms).ToString("O", CultureInfo.InvariantCulture) : null;
        var (status, answer, problem) = await forward.SendAsync(id.Owner, "POST", id.Kind == RecordKinds.Package ? Hiding.PackagesPage : Hiding.PlansPage,
            JsonSerializer.SerializeToNode(new HideRequest(id.Kind, id.Local, (string?)r.Content?["title"], start, ask.From, ask.Until, ask.Show), JsonSerializerOptions.Web), ct);
        if (problem is not null || status != 200)
        {
            return problem ?? (string?)(answer as JsonObject)?["error"] ?? (status == 404 ? "The workspace doesn't know how to do this yet: update it first." : $"It couldn't be done (HTTP {status}).");
        }
        // The pages say so as it is now, not a moment later.
        for (var until = DateTimeOffset.UtcNow.AddSeconds(8); picture.Get(id)?.Structure["hidden"] is null != ask.Show && DateTimeOffset.UtcNow < until;)
        {
            await Task.Delay(150, ct);
        }
        return null;
    }

    /// <summary>What <paramref name="said"/> could mean, by global id or by words in it: deliveries and plans at home from today on.</summary>
    public List<(ItemId Id, string What)> Find(string said)
    {
        var words = said.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var now = DateTimeOffset.UtcNow.AddDays(-1);
        return [.. new[] { RecordKinds.Package, RecordKinds.Booking, RecordKinds.Event }.SelectMany(kind => picture.Records(kind))
            .Where(r => r.Owner == options.House && !r.Deleted && r.Content is not null && Others(r.Id).Count > 0)
            .Where(r => r.Kind != RecordKinds.Event || r.Structure["endUtc"] is not { } ms || DateTimeOffset.FromUnixTimeMilliseconds((long)ms) >= now)
            .Select(r => (r.Id, What: r.Kind == RecordKinds.Package ? $"{(string?)r.Content!["items"]} from {(string?)r.Content["store"]}"
                : $"{(string?)r.Content!["title"]} ({(string?)r.Structure["start"]})"))
            .Where(r => r.Id.ToString() == said.Trim() || words.Length > 0 && words.All(w => r.What.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .DistinctBy(r => r.What)];
    }
}

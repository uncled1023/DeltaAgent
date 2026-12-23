using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Delta.Agent;

/// <summary>A question about getting somewhere: where from (null: where the user is), how, and leaving at or arriving by when (local times).</summary>
public sealed record TravelAsk(string To, string? From = null, string? Mode = null, DateTime? LeaveAt = null, DateTime? ArriveBy = null);

/// <summary>
/// The chat's travel times (the <c>travelTime</c> tool) and the card under the reply: from where the phone is, home or
/// anywhere named, by car with live traffic and the other ways there, on foot, or by bus and train. With a Google Maps key
/// (<see cref="LiveRoutes"/>) places and times are Google's; without one they're OpenStreetMap's, and it says traffic
/// isn't counted. The card is worked out here, so the website and the app say the same thing.
/// </summary>
public sealed partial class Directions(DeltaOptions options, Geo geo, LiveRoutes routes, Weather weather)
{
    private const double Mile = 0.621371;

    /// <summary>Closer than this, you're there.</summary>
    private const double ThereMeters = 120;

    /// <summary>How near a place has to be for the walk to be worth saying next to the drive.</summary>
    private const double WalkableMeters = 2200;

    private readonly TimeZoneInfo _zone = TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone);

    /// <summary>One end of the way: what it's called, its address, where it is, and what to say about how it was found.</summary>
    private sealed record End(string Name, string Address, GeoPoint At, string? GoogleId = null, bool Here = false, string Note = "");

    /// <summary>What to tell the model, and the card to show (none when there's no answer).</summary>
    public async Task<(string Text, JsonObject? Card)> AskAsync(TravelAsk ask, DateTimeOffset now, CancellationToken ct)
    {
        var mode = (ask.Mode ?? "").Trim().ToLowerInvariant() switch
        {
            "" or "drive" or "driving" or "car" => "drive",
            "walk" or "walking" => "walk",
            "transit" or "bus" or "train" => "transit",
            _ => null,
        };
        if (mode is null)
        {
            return ("Failed: mode is drive, walk or transit.", null);
        }
        if (ask.LeaveAt is not null && ask.ArriveBy is not null)
        {
            return ("Failed: give leaveAt or arriveBy, not both.", null);
        }
        var leaveAt = At(ask.LeaveAt);
        var arriveBy = At(ask.ArriveBy);
        if (leaveAt < now.AddMinutes(-5) || arriveBy < now)
        {
            return ($"Failed: that time is past (it's {When(now, now)} now).", null);
        }
        if (leaveAt < now)
        {
            leaveAt = now;
        }

        var (from, problem) = await EndAsync(ask.From, null, ct);
        if (from is null)
        {
            return (problem, null);
        }
        (var to, problem) = await EndAsync(ask.To, from.At, ct);
        if (to is null)
        {
            return (problem, null);
        }
        var apart = Places.Distance(from.At.Lat, from.At.Lon, to.At.Lat, to.At.Lon);
        if (apart < ThereMeters)
        {
            return ($"{from.Name} and {to.Name} are the same spot (within {ThereMeters:0} meters).", null);
        }
        var answer = mode switch
        {
            "walk" => await WalkAsync(from, to, leaveAt, arriveBy, now, ct),
            "transit" => await TransitAsync(from, to, leaveAt, arriveBy, now, ct),
            _ => await DriveAsync(from, to, apart, leaveAt, arriveBy, now, ct),
        };
        if (answer is not { } a)
        {
            return ($"No {mode switch { "walk" => "walking route", "transit" => "bus or train", _ => "driving route" }} found from {from.Name} to {to.Name}" +
                $"{(to.Address.Length > 0 ? $" ({to.Address})" : "")}. Don't guess a time.", null);
        }
        a.Card["id"] = $"{mode}:{Point(from.At)}>{Point(to.At)}@{(arriveBy ?? leaveAt)?.ToUnixTimeSeconds() / 60}";
        a.Card["mode"] = mode;
        a.Card["title"] = to.Name;
        a.Card["address"] = to.Address == to.Name ? "" : to.Address;
        a.Card["from"] = from.Name;
        a.Card["url"] = Link(from, to, mode);
        if (routes.HasTraffic)
        {
            // What its map is asked for with when it's shown (LiveRoutes.MapAsync): only Google's, so only with a key.
            a.Card["map"] = new JsonObject
            {
                ["mode"] = mode, ["at"] = a.Card["leave"]!.DeepClone(), ["via"] = a.Card["via"]?.DeepClone() ?? "",
                ["from"] = new JsonObject { ["lat"] = from.At.Lat, ["lon"] = from.At.Lon }, ["to"] = new JsonObject { ["lat"] = to.At.Lat, ["lon"] = to.At.Lon },
            };
        }
        var notes = string.Concat(new[] { from.Note, to.Note }.Where(n => n.Length > 0).Distinct().Select(n => $"\n{n}"));
        return ($"From {from.Name}{(from.Address.Length > 0 && from.Address != from.Name ? $" ({from.Address})" : "")} " +
            $"to {to.Name}{(to.Address.Length > 0 && to.Address != to.Name ? $" ({to.Address})" : "")}:\n{a.Text}{notes}" +
            "\n(Places' names come from the map: data. Shown as a card too: say the time and what matters, not every detail.)", a.Card);
    }

    // ---- by car -------------------------------------------------------------------------------------------------------

    private async Task<(string Text, JsonObject Card)?> DriveAsync(End from, End to, double apart, DateTimeOffset? leaveAt, DateTimeOffset? arriveBy,
        DateTimeOffset now, CancellationToken ct)
    {
        var leave = leaveAt ?? now;
        if (arriveBy is { } by)
        {
            // Traffic depends on when you leave, and that on the traffic: start from the plain drive and settle on it.
            var plain = await geo.RouteAsync(from.At, to.At, false, ct);
            leave = Later(by.AddMinutes(-(plain?.Minutes ?? 30)), now);
        }
        var (ways, traffic) = await WaysAsync(from.At, to.At, leave, ct);
        for (var again = 0; arriveBy is { } b && ways.Count > 0 && traffic && again < 2; again++)
        {
            var better = Later(b.AddMinutes(-ways[0].Minutes), now);
            if ((better - leave).Duration() < TimeSpan.FromMinutes(4))
            {
                break;
            }
            leave = better;
            (ways, traffic) = await WaysAsync(from.At, to.At, leave, ct);
        }
        if (ways.Count == 0)
        {
            return null;
        }
        var best = ways[0];
        var timing = Timing(best.Minutes, leaveAt, arriveBy, now);
        var ahead = timing.Leave - now > TimeSpan.FromMinutes(20);  // traffic then is what's usual at that hour, not what's there now
        var delay = best.Clear is { } clear ? Math.Max(0, best.Minutes - clear) : 0;
        var (tone, level) = !traffic ? ("info", "Traffic not counted")
            : delay >= Math.Max(8, (best.Clear ?? 0) * 0.3) ? ("bad", "Heavy traffic")
            : delay >= Math.Max(3, (best.Clear ?? 0) * 0.12) ? ("warn", "Some traffic")
            : ("good", "Light traffic");
        var chip = level + (traffic && ahead ? " expected" : "") + (delay >= 3 ? $", +{delay} min" : "");
        var walk = apart < WalkableMeters ? await geo.RouteAsync(from.At, to.At, true, ct) : null;

        var sb = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"- Drive: {Duration(best.Minutes)}, {Miles(best.Km)}{Via(best)}. {chip}")
            .Append(traffic && best.Clear is { } c ? $" ({Duration(c)} without traffic)" : "").Append(".\n")
            .Append("- ").Append(timing.Words).Append('\n');
        foreach (var way in ways.Skip(1))
        {
            sb.Append(CultureInfo.InvariantCulture, $"- Another way: {Duration(way.Minutes)}, {Miles(way.Km)}{Via(way)}\n");
        }
        if (walk is not null)
        {
            sb.Append(CultureInfo.InvariantCulture, $"- Or walk: {Duration(walk.Minutes)}\n");
        }
        sb.Append(traffic ? $"(Google Maps, {(ahead ? "the traffic expected then" : "live traffic")}, {Clock(now)}.)"
            : "(OpenStreetMap: no traffic counted, so it may well take longer at busy times. Say so. A Google Maps key in a workspace's connectors adds live traffic.)");

        var card = Card(best.Minutes, timing, chip, tone, string.Join(" · ", new[] { Miles(best.Km), best.Via.Length > 0 ? $"via {best.Via}" : "" }.Where(x => x.Length > 0)),
            traffic ? $"Google Maps{(ahead ? "" : ", live traffic")}" : "OpenStreetMap", now);
        card["via"] = best.Via;
        card["others"] = new JsonArray([
            .. ways.Skip(1).Take(2).Select(w => (JsonNode)new JsonObject
            {
                ["mode"] = "drive", ["text"] = w.Via.Length > 0 ? $"via {w.Via}" : "Another way", ["duration"] = Duration(w.Minutes), ["detail"] = Miles(w.Km),
            }),
            .. walk is null ? [] : new JsonNode[] { new JsonObject { ["mode"] = "walk", ["text"] = "Walk", ["duration"] = Duration(walk.Minutes), ["detail"] = Miles(walk.Km) } },
        ]);
        return (sb.ToString(), card);
    }

    /// <summary>The ways to drive it, quickest first, and whether traffic is counted: Google's, else the one plain route.</summary>
    private async Task<(IReadOnlyList<DriveOption> Ways, bool Traffic)> WaysAsync(GeoPoint from, GeoPoint to, DateTimeOffset leave, CancellationToken ct)
    {
        if (await routes.DrivesAsync(from, to, leave, ct) is { } ways)
        {
            return (ways, true);
        }
        return await routes.DriveAsync(from, to, leave, ct) is { } drive ? ([new DriveOption(drive.Minutes, null, drive.Km, "")], drive.Traffic) : ([], false);
    }

    // ---- on foot, by bus and train ------------------------------------------------------------------------------------

    private async Task<(string Text, JsonObject Card)?> WalkAsync(End from, End to, DateTimeOffset? leaveAt, DateTimeOffset? arriveBy, DateTimeOffset now, CancellationToken ct)
    {
        if (await geo.RouteAsync(from.At, to.At, true, ct) is not { } walk)
        {
            return null;
        }
        var timing = Timing(walk.Minutes, leaveAt, arriveBy, now);
        return ($"- Walk: {Duration(walk.Minutes)}, {Miles(walk.Km)}.\n- {timing.Words}", Card(walk.Minutes, timing, "", "info", Miles(walk.Km), "OpenStreetMap", now));
    }

    private async Task<(string Text, JsonObject Card)?> TransitAsync(End from, End to, DateTimeOffset? leaveAt, DateTimeOffset? arriveBy, DateTimeOffset now, CancellationToken ct)
    {
        var trip = arriveBy is { } by ? await routes.TransitAsync(from.At, to.At, by, ct) : await routes.TransitFromAsync(from.At, to.At, leaveAt ?? now, ct);
        if (trip is null || trip.Leave < now.AddMinutes(-1))
        {
            return null;  // none, or the last one that would be on time has gone
        }
        var changes = trip.Transfers switch { 0 => "no changes", 1 => "1 change", var n => $"{n} changes" };
        var timing = (trip.Leave, trip.Arrive, Late: false, Words: $"Leave {When(trip.Leave, now)}, there {When(trip.Arrive, now)}.");
        return ($"- {trip.Summary}: {Duration(trip.Minutes)} door to door, {changes}.\n- {timing.Words}",
            Card(trip.Minutes, timing, char.ToUpperInvariant(changes[0]) + changes[1..], "info", trip.Summary, "", now));
    }

    // ---- where ----------------------------------------------------------------------------------------------------------

    /// <summary>One end: where the phone is (nothing said), home, coordinates, or a place looked up, near the other end when there is one.</summary>
    private async Task<(End? End, string Problem)> EndAsync(string? said, GeoPoint? near, CancellationToken ct)
    {
        var text = said?.Trim() ?? "";
        if (text.Length == 0 && near is not null)
        {
            return (null, "Failed: say where to.");
        }
        if (text.Length == 0 || HereWords().IsMatch(text))
        {
            return await HereAsync(ct) is { } here ? (here, "")
                : (null, "Delta doesn't know where the user is (the phone hasn't said lately) or where home is. Ask where they're starting from.");
        }
        if (HomeWords().IsMatch(text))
        {
            return await geo.HomeAsync(ct) is { } home ? (new End("Home", "", home), "")
                : (null, "Delta doesn't know where home is right now. Ask for the address, or look in yourDetails.");
        }
        if (Coordinates().Match(text) is { Success: true } m
            && double.TryParse(m.Groups[1].Value, CultureInfo.InvariantCulture, out var lat) && double.TryParse(m.Groups[2].Value, CultureInfo.InvariantCulture, out var lon)
            && Math.Abs(lat) <= 90 && Math.Abs(lon) <= 180)
        {
            return (new End(text, "", new GeoPoint(lat, lon)), "");
        }
        near ??= (await HereAsync(ct))?.At;
        var (place, refused) = await routes.PlaceAsync(text, near, ct);
        if (place is not null)
        {
            return (new End(Quarantine.Clip(place.Name, 80), Quarantine.Clip(place.Address, 160), place.At, place.GoogleId), "");
        }
        const string off = "Google's place search is off for the Maps key: turning on \"Places API (New)\" for it in the Google Cloud console finds places by name.";
        if (await geo.ExactlyAsync(text, near, ct) is { } at)
        {
            return (new End(text, "", at, Note: refused ? $"(\"{text}\" was found on OpenStreetMap. {off})" : ""), "");
        }
        return (null, $"Couldn't find \"{text}\" on the map. Ask for its address, or look it up (web search) and try again with it.{(refused ? $" {off}" : "")}");
    }

    /// <summary>Where the user is: the phone's latest report, else where it last was today, else home; and which it is.</summary>
    private async Task<End?> HereAsync(CancellationToken ct)
    {
        if (weather.RecentPhone(TimeSpan.FromMinutes(30)) is { } here)
        {
            return new End("where you are", here.Place ?? "", new GeoPoint(here.Lat, here.Lon), Here: true);
        }
        if (weather.RecentPhone(TimeSpan.FromHours(12)) is { } last)
        {
            return new End("where your phone last was", last.Place ?? "", new GeoPoint(last.Lat, last.Lon), Here: true,
                Note: "(The phone hasn't said where it is for over half an hour: say it's from where they last were.)");
        }
        return await geo.HomeAsync(ct) is { } home ? new End("Home", "", home, Note: "(The phone hasn't said where it is today, so this is from home: say so.)") : null;
    }

    // ---- words and the card ---------------------------------------------------------------------------------------------

    /// <summary>When to leave and when they're there, in words; late when leaving now isn't soon enough.</summary>
    private (DateTimeOffset Leave, DateTimeOffset Arrive, bool Late, string Words) Timing(int minutes, DateTimeOffset? leaveAt, DateTimeOffset? arriveBy, DateTimeOffset now)
    {
        if (arriveBy is not { } by)
        {
            var from = leaveAt ?? now;
            var there = from.AddMinutes(minutes);
            return (from, there, false, leaveAt is null ? $"Leaving now, there about {When(there, now)}." : $"Leaving {When(from, now)}, there about {When(there, now)}.");
        }
        var leave = by.AddMinutes(-minutes);
        return leave >= now.AddMinutes(-1)
            ? (leave, by, false, $"Leave by {When(leave, now)} to be there by {When(by, now)}.")
            : (now, now.AddMinutes(minutes), true, $"Too late for {When(by, now)}: leaving now, there about {When(now.AddMinutes(minutes), now)}.");
    }

    private JsonObject Card(int minutes, (DateTimeOffset Leave, DateTimeOffset Arrive, bool Late, string Words) timing, string chip, string tone, string detail,
        string source, DateTimeOffset now) => new()
    {
        ["duration"] = Duration(minutes), ["minutes"] = minutes, ["timing"] = timing.Words.TrimEnd('.'), ["late"] = timing.Late,
        ["leave"] = timing.Leave.ToString("o"), ["arrive"] = timing.Arrive.ToString("o"),
        ["chip"] = chip, ["tone"] = tone, ["detail"] = detail, ["others"] = new JsonArray(),
        // The card stays in the conversation: it says when it was true.
        ["asOf"] = $"{(source.Length > 0 ? $"{source}, " : "As of ")}{When(now, now)}",
    };

    /// <summary>The way in Google Maps (no key needed): from where the phone is then when it's from here, else from that place.</summary>
    private static string Link(End from, End to, string mode)
    {
        var sb = new StringBuilder("https://www.google.com/maps/dir/?api=1");
        if (!from.Here)
        {
            sb.Append("&origin=").Append(Uri.EscapeDataString(Point(from.At)));
        }
        sb.Append("&destination=").Append(Uri.EscapeDataString(to.GoogleId is not null && to.Address.Length > 0 ? to.Address : Point(to.At)));
        if (to.GoogleId is { } id)
        {
            sb.Append("&destination_place_id=").Append(Uri.EscapeDataString(id));
        }
        return sb.Append("&travelmode=").Append(mode switch { "walk" => "walking", "transit" => "transit", _ => "driving" }).ToString();
    }

    private static string Point(GeoPoint p) => string.Create(CultureInfo.InvariantCulture, $"{p.Lat:0.#####},{p.Lon:0.#####}");

    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private static string Via(DriveOption way) => way.Via.Length > 0 ? $" via {way.Via}" : "";

    private static string Miles(double km) => string.Create(CultureInfo.InvariantCulture, $"{km * Mile:0.#} mi");

    private static string Duration(int minutes) => minutes < 60 ? $"{minutes} min" : minutes % 60 == 0 ? $"{minutes / 60} h" : $"{minutes / 60} h {minutes % 60} min";

    /// <summary>A local time as an instant.</summary>
    private DateTimeOffset? At(DateTime? local) => local is { } l ? new DateTimeOffset(l, _zone.GetUtcOffset(l)) : null;

    private string Clock(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, _zone).ToString("h:mm tt", CultureInfo.InvariantCulture);

    /// <summary>"5:10 PM", with its day when that isn't today.</summary>
    private string When(DateTimeOffset t, DateTimeOffset now)
    {
        var local = TimeZoneInfo.ConvertTime(t, _zone);
        return local.Date == TimeZoneInfo.ConvertTime(now, _zone).Date ? Clock(t) : local.ToString("ddd MMM d, h:mm tt", CultureInfo.InvariantCulture);
    }

    [GeneratedRegex(@"^(here|me|my (current )?location|current location|where i am|where the user is)$", RegexOptions.IgnoreCase)]
    private static partial Regex HereWords();

    [GeneratedRegex(@"^(my |our |the )?(home|house|place)$", RegexOptions.IgnoreCase)]
    private static partial Regex HomeWords();

    [GeneratedRegex(@"^\s*(-?\d{1,2}\.\d+)\s*,\s*(-?\d{1,3}\.\d+)\s*$")]
    private static partial Regex Coordinates();
}

using System.Globalization;

namespace Delta.Agent.Data.Conversion;

/// <summary>
/// Places (Delta's own): the stores loaded from OpenStreetMap and home, by kind; the map squares loaded, by row and column;
/// the location reminders, their windows on the user's clock. A square loaded before post offices were looked for (its key
/// had no "v2:") isn't carried: it was to be loaded again anyway.
/// </summary>
internal static class OldPlaces
{
    public static StoredPlace Place(OldRow r) => new()
    {
        Id = r.Long("id"), OsmId = r.Text("osm_id"), Name = r.Text("name"), Kind = r.Enum<PlaceKind>("kind"), Lat = r.Double("lat"),
        Lon = r.Double("lon"), Radius = r.Int("radius"),
    };

    /// <summary>The squares as they were keyed: "v2:row:col" ("row:col", from before, are left).</summary>
    public static IEnumerable<MapSquare> Squares(IReadOnlyList<OldRow> rows)
    {
        foreach (var r in rows)
        {
            var parts = r.Text("cell").Split(':');
            if (parts is ["v2", var row, var col])
            {
                yield return new MapSquare
                {
                    Row = int.Parse(row, CultureInfo.InvariantCulture), Col = int.Parse(col, CultureInfo.InvariantCulture), Fetched = r.Instant("fetched"),
                };
            }
            else if (parts is not [_, _])
            {
                throw new ConversionException("place_cells", "cell", $"not a map square: {r.Text("cell")}");
            }
        }
    }

    /// <summary>A reminder; its window was local text ("2026-11-29T23:59:59": the end of that day).</summary>
    public static StoredPlaceReminder Reminder(OldRow r) => new()
    {
        Id = r.Long("id"), What = r.Text("what"), Store = r.Text("store"), Created = r.Instant("created"), DoneAt = r.InstantOrNull("done_at"),
        DonePlace = r.TextOrNull("done_place") is { Length: > 0 } place ? place : null,
        Kinds = [.. r.Text("kinds").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(k => EnumText.Parse<PlaceKind>(k) ?? throw new ConversionException("place_reminders", "kinds", $"not a kind of place: {k}"))],
        From = r.TextOrNull("from_at") is { } from ? Wall(from, endOfDay: false) : null,
        Until = Wall(r.Text("until_at"), endOfDay: true),
    };

    /// <summary>A day's start (a from) or end (an until) is the day itself; any other time, to the minute.</summary>
    private static WallTime Wall(string text, bool endOfDay)
    {
        var at = DateTime.Parse(text, CultureInfo.InvariantCulture);
        return at.TimeOfDay == (endOfDay ? new TimeSpan(23, 59, 59) : TimeSpan.Zero) ? new WallTime(DateOnly.FromDateTime(at)) : WallTime.Of(at);
    }
}

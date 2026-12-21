using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>A kind of place a nudge or a reminder can be for: a kind of store, the post office, or home.</summary>
[JsonConverter(typeof(CamelCaseEnum<PlaceKind>))]
public enum PlaceKind
{
    Grocery,

    /// <summary>A big-box store (Target, Walmart, Costco…): sells nearly everything.</summary>
    General,

    Hardware,
    Pharmacy,
    Pet,
    Electronics,
    Sports,
    Toys,
    Books,
    Garden,
    Craft,
    Office,

    /// <summary>Where packages and signature mail wait (<see cref="Packages"/>), not errands.</summary>
    PostOffice,

    /// <summary>The user's home (Home Assistant's home zone): one place, fenced like a store.</summary>
    Home,
}

/// <summary>A place as Delta keeps it (<see cref="Places"/>, Delta's own): a store from OpenStreetMap, or home.</summary>
[Index(nameof(OsmId), IsUnique = true)]
[Index(nameof(Lat))]
public sealed class StoredPlace
{
    public long Id { get; set; }

    /// <summary>OpenStreetMap's id ("node/123"), or <see cref="Places.HomeId"/>.</summary>
    public string OsmId { get; set; } = "";

    public string Name { get; set; } = "";

    public PlaceKind Kind { get; set; }

    public double Lat { get; set; }

    public double Lon { get; set; }

    /// <summary>The geofence's radius, in meters.</summary>
    public int Radius { get; set; }

    public Place ToPlace() => new(Id, Name, Kind, Lat, Lon, Radius);
}

/// <summary>A map square whose stores were loaded from OpenStreetMap, and when (they're loaded again after 30 days).</summary>
[PrimaryKey(nameof(Row), nameof(Col))]
public sealed class MapSquare
{
    public int Row { get; set; }

    public int Col { get; set; }

    public DateTimeOffset Fetched { get; set; }
}

/// <summary>A reminder for a place as kept (<see cref="PlaceReminders"/>).</summary>
[Logged("placeReminder", "Place reminder", nameof(What))]
public sealed class StoredPlaceReminder
{
    public long Id { get; set; }

    public string What { get; set; } = "";

    public List<PlaceKind> Kinds { get; set; } = [];

    /// <summary>A particular store's name, or "" for any of its kinds.</summary>
    public string Store { get; set; } = "";

    /// <summary>Not before, on the user's clock; none: right away.</summary>
    public WallTime? From { get; set; }

    /// <summary>Not after, on the user's clock; a day with no time: until it ends.</summary>
    public WallTime Until { get; set; }

    public DateTimeOffset Created { get; set; }

    public DateTimeOffset? DoneAt { get; set; }

    /// <summary>The store it fired at.</summary>
    public string? DonePlace { get; set; }

    /// <summary>As the code reads it: a day with no time is from its start, and until its end.</summary>
    public PlaceReminder ToReminder() =>
        new(Id, What, Kinds, Store, From?.At, Until.Time is null ? Until.Day.ToDateTime(new TimeOnly(23, 59, 59)) : Until.At, Created, DoneAt, DonePlace ?? "");
}

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Delta.Agent;

/// <summary>
/// A time as booked, on the venue's clock: a day, with a time of day when there is one ("2026-12-01T10:00", or "2026-12-01"
/// for a stay or an all-day pass). No offset: the instant it is goes with it (<see cref="Booking.StartsAt"/>), and the gap
/// between them is the venue's offset. Stored and sent as that text.
/// </summary>
[JsonConverter(typeof(WallTimeJson))]
public readonly partial record struct WallTime(DateOnly Day, TimeOnly? Time = null) : IComparable<WallTime>
{
    /// <summary>The day at its time (midnight for a day alone), unspecified kind: a clock reading, not an instant.</summary>
    public DateTime At => Day.ToDateTime(Time ?? TimeOnly.MinValue, DateTimeKind.Unspecified);

    public bool HasTime => Time is not null;

    public static WallTime Of(DateTime at) => new(DateOnly.FromDateTime(at), TimeOnly.FromDateTime(at));

    /// <summary>
    /// "2026-12-01", "2026-12-01T10:00" (seconds ignored), or either with an offset or a Z after it, which is dropped (the
    /// instant carries it). Null for empty or anything else.
    /// </summary>
    public static WallTime? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        var bare = Offset().Replace(text.Trim(), "");
        if (bare.Length <= 10)
        {
            return DateOnly.TryParseExact(bare, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? new WallTime(day) : null;
        }
        return DateTime.TryParse(bare, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
            ? new WallTime(DateOnly.FromDateTime(at), new TimeOnly(at.Hour, at.Minute))
            : null;
    }

    /// <summary>The offset a stored text ends with ("-07:00", "Z"), if any.</summary>
    public static TimeSpan? OffsetOf(string? text)
    {
        if (text is null || Offset().Match(text.Trim()) is not { Success: true } m)
        {
            return null;
        }
        return m.Value == "Z" ? TimeSpan.Zero
            : DateTimeOffset.TryParse($"2000-01-01T00:00{m.Value}", CultureInfo.InvariantCulture, DateTimeStyles.None, out var o) ? o.Offset : null;
    }

    public override string ToString() => Time is { } t
        ? $"{Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}T{t.ToString("HH:mm", CultureInfo.InvariantCulture)}"
        : Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public int CompareTo(WallTime other) => At.CompareTo(other.At);

    [GeneratedRegex(@"(Z|[+-]\d\d:?\d\d)$")]
    private static partial Regex Offset();
}

/// <summary>A <see cref="WallTime"/> in JSON: its text.</summary>
public sealed class WallTimeJson : JsonConverter<WallTime>
{
    public override WallTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        WallTime.Parse(reader.GetString()) ?? throw new JsonException("not a time as booked");

    public override void Write(Utf8JsonWriter writer, WallTime value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
}

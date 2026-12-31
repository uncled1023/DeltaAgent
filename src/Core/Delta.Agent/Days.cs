using System.Globalization;

namespace Delta.Agent;

/// <summary>A day as text: "2026-12-14" (ISO 8601), how a day is stored, sent and read everywhere.</summary>
public static class Days
{
    public static string Iso(this DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static string? Iso(this DateOnly? day) => day?.Iso();

    /// <summary>The day "2026-12-14" names; null for empty or anything else.</summary>
    public static DateOnly? Parse(string? text) =>
        DateOnly.TryParseExact(text?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

    /// <summary>The first day of the month "2026-12" names.</summary>
    public static bool TryMonth(string? text, out DateOnly first) => DateOnly.TryParseExact($"{text}-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out first);

    /// <summary>Today on this machine's clock.</summary>
    public static DateOnly Today => DateOnly.FromDateTime(DateTime.Now);
}

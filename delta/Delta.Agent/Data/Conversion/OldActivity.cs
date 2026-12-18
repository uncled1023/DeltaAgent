using System.Text.Json;

namespace Delta.Agent.Data.Conversion;

/// <summary>
/// The activity log and the patterns found in it (every process's own): streams and pattern types as values, due dates as
/// dates, the user's "is this right?" as yes or no, and every kind in the one spelling Delta writes now (a mail notice's kind
/// by its name, <c>payment_received</c> becoming <c>paymentReceived</c>), in the patterns' keys too, so a pattern found
/// again is the one the user already answered for.
/// </summary>
internal static class OldActivity
{
    public static StoredActivity Activity(OldRow r)
    {
        var stream = r.Enum<ActivityStream>("stream");
        return new StoredActivity
        {
            Id = r.Long("id"), Stream = stream, Entity = r.Text("entity"), Kind = Kind(stream, r.Text("kind"), "activity"), Time = r.Instant("time"),
            Value = r.DoubleOrNull("value"), Due = r.DateOrNull("due"), Ref = stream == ActivityStream.Action ? OldToolNames.Ref(r.Text("ref")) : r.Text("ref"),
            Label = r.TextOrNull("label") ?? "",
        };
    }

    /// <summary>
    /// Every pattern, its kinds respelled. Two kept under both spellings of a kind (found before and after the spelling
    /// changed) are one: the one found last, with what the user said of either.
    /// </summary>
    public static IEnumerable<StoredPattern> Patterns(IReadOnlyList<OldRow> rows) => rows.Select(Pattern).GroupBy(p => p.Key).Select(g =>
    {
        var latest = g.MaxBy(p => p.Updated)!;
        latest.Right = g.OrderByDescending(p => p.Updated).Select(p => p.Right).FirstOrDefault(r => r is not null);
        latest.Hidden = g.Any(p => p.Hidden);
        return latest;
    });

    private static StoredPattern Pattern(OldRow r)
    {
        var stream = r.Enum<ActivityStream>("stream");
        var p = JsonSerializer.Deserialize<PatternParams>(r.Text("params"), JsonSerializerOptions.Web)
            ?? throw new ConversionException("patterns", "params", "empty");
        return new StoredPattern
        {
            Key = Key(r.Text("key")), Stream = stream, Entity = r.Text("entity"), Kind = Kind(stream, r.Text("kind"), "patterns"),
            Type = r.Enum<PatternType>("type"), Text = r.Text("text"), Confidence = r.Double("confidence"), Support = r.Int("support"),
            Last = r.Instant("last"), Next = r.InstantOrNull("next"), Params = p.After is { } after ? p with { After = Series(after) } : p,
            Updated = r.Instant("updated"), Active = r.Bool("active"), Hidden = r.Bool("hidden"),
            Right = r.TextOrNull("verdict") switch
            {
                null => null,
                "yes" => true,
                "no" => false,
                var other => throw new ConversionException("patterns", "verdict", $"not yes or no: {other}"),
            },
        };
    }

    /// <summary>
    /// A kind as Delta writes it now: a mail notice's kind (money, delivery) by its name; a tool's name (action) as the tool
    /// is called now (<see cref="OldToolNames"/>); every other stream's in camel case (<c>all_day</c> becoming <c>allDay</c>).
    /// </summary>
    private static string Kind(ActivityStream stream, string kind, string table) => stream switch
    {
        ActivityStream.Money or ActivityStream.Delivery => EnumText.Parse<NoticeKind>(kind)?.Name()
            ?? throw new ConversionException(table, "kind", $"not a known NoticeKind: {kind}"),
        ActivityStream.Action => OldToolNames.Name(kind),
        _ => string.Concat(kind.Split('_').Select((w, i) => i == 0 || w.Length == 0 ? w : char.ToUpperInvariant(w[0]) + w[1..])),
    };

    /// <summary>A pattern's key with its series' kinds respelled: <c>stream|entity|kind|type</c>, or a "follows" one's two series.</summary>
    private static string Key(string key)
    {
        var parts = key.Split('|');
        return parts switch
        {
            [_, _, _, _] => $"{Series(string.Join('|', parts[..3]))}|{Type(parts[3])}",
            ["follows", _, _, _, _, _, _] => $"follows|{Series(string.Join('|', parts[1..4]))}|{Series(string.Join('|', parts[4..]))}",
            _ => throw new ConversionException("patterns", "key", $"not a pattern's key: {key}"),
        };

        static string Type(string type) => (EnumText.Parse<PatternType>(type) ?? throw new ConversionException("patterns", "key", $"not a known PatternType: {type}")).Name();
    }

    /// <summary>One series, <c>stream|entity|kind</c>, its kind respelled.</summary>
    private static string Series(string series)
    {
        var parts = series.Split('|');
        if (parts.Length != 3 || EnumText.Parse<ActivityStream>(parts[0]) is not { } stream)
        {
            throw new ConversionException("patterns", "key", $"not a series: {series}");
        }
        return $"{stream.Name()}|{parts[1]}|{Kind(stream, parts[2], "patterns")}";
    }
}

using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Delta.Agent.Data.Conversion;

/// <summary>
/// A row of a table as Delta stored it before EF Core (docs/data.md, "Converting each existing database, once"), read by its
/// old column names into the new types. Anything that doesn't convert throws <see cref="ConversionException"/>, which stops
/// the whole conversion: the old file stays in use.
/// </summary>
public sealed class OldRow
{
    private readonly string _table;
    private readonly IReadOnlyDictionary<string, int> _columns;
    private readonly object?[] _values;

    private OldRow(string table, IReadOnlyDictionary<string, int> columns, object?[] values)
    {
        _table = table;
        _columns = columns;
        _values = values;
    }

    /// <summary>Every row of an old table, each with its values copied out.</summary>
    public static List<OldRow> All(SqliteConnection old, string table)
    {
        using var cmd = old.CreateCommand();
        cmd.CommandText = $"SELECT * FROM \"{table}\"";
        using var reader = cmd.ExecuteReader();
        var columns = Enumerable.Range(0, reader.FieldCount).ToDictionary(reader.GetName, i => i, StringComparer.OrdinalIgnoreCase);
        var rows = new List<OldRow>();
        while (reader.Read())
        {
            var values = new object?[reader.FieldCount];
            for (var i = 0; i < values.Length; i++)
            {
                values[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }
            rows.Add(new OldRow(table, columns, values));
        }
        return rows;
    }

    /// <summary>Whether the old table has this column (added later by an ALTER: an older install's may not).</summary>
    public bool Has(string column) => _columns.ContainsKey(column);

    private object? Value(string column) =>
        _columns.TryGetValue(column, out var i) ? _values[i] : throw new ConversionException(_table, column, "no such column");

    public string? TextOrNull(string column) => Value(column) switch
    {
        null => null,
        string s => s,
        var v => Convert.ToString(v, CultureInfo.InvariantCulture),
    };

    public string Text(string column) => TextOrNull(column) ?? throw new ConversionException(_table, column, "empty");

    /// <summary>A BLOB column's bytes; null when it's null.</summary>
    public byte[]? BytesOrNull(string column) => Value(column) switch
    {
        null => null,
        byte[] b => b,
        var v => throw new ConversionException(_table, column, $"not bytes: {v.GetType().Name}"),
    };

    public long? LongOrNull(string column) => Value(column) switch
    {
        null => null,
        long l => l,
        string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) => l,
        var v => throw new ConversionException(_table, column, $"not a whole number: {v}"),
    };

    public long Long(string column) => LongOrNull(column) ?? throw new ConversionException(_table, column, "empty");

    public int Int(string column) => checked((int)Long(column));

    public bool Bool(string column) => Long(column) != 0;

    public double? DoubleOrNull(string column) => Value(column) switch
    {
        null => null,
        double d => d,
        long l => l,
        string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
        var v => throw new ConversionException(_table, column, $"not a number: {v}"),
    };

    public double Double(string column) => DoubleOrNull(column) ?? throw new ConversionException(_table, column, "empty");

    /// <summary>An instant as any writer stored it: ISO 8601 with an offset or a Z, or Unix milliseconds.</summary>
    public DateTimeOffset? InstantOrNull(string column) => Value(column) switch
    {
        null or "" => null,
        long ms => DateTimeOffset.FromUnixTimeMilliseconds(ms),
        string s when DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) => t,
        var v => throw new ConversionException(_table, column, $"not a time: {v}"),
    };

    public DateTimeOffset Instant(string column) => InstantOrNull(column) ?? throw new ConversionException(_table, column, "empty");

    /// <summary>A wall-clock time with no offset (<c>2026-12-14T18:00</c>), as the user's local time.</summary>
    public DateTime? LocalTimeOrNull(string column) => TextOrNull(column) switch
    {
        null or "" => null,
        var s when DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) => DateTime.SpecifyKind(t, DateTimeKind.Unspecified),
        var s => throw new ConversionException(_table, column, $"not a time: {s}"),
    };

    /// <summary>A date (<c>2026-12-14</c>), or the date part of a time stored where a date was meant.</summary>
    public DateOnly? DateOrNull(string column) => TextOrNull(column) switch
    {
        null or "" => null,
        var s when DateOnly.TryParseExact(s.Length >= 10 ? s[..10] : s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) => d,
        var s => throw new ConversionException(_table, column, $"not a date: {s}"),
    };

    public DateOnly Date(string column) => DateOrNull(column) ?? throw new ConversionException(_table, column, "empty");

    /// <summary>
    /// A kind or status stored as text (<c>bill_due</c>, <c>out_for_delivery</c>, <c>active</c>) as its enum: the words
    /// joined in Pascal case. An unknown one stops the conversion.
    /// </summary>
    public T Enum<T>(string column) where T : struct, Enum => EnumOrNull<T>(column) ?? throw new ConversionException(_table, column, "empty");

    public T? EnumOrNull<T>(string column) where T : struct, Enum
    {
        var text = TextOrNull(column);
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }
        return EnumText.Parse<T>(text) ?? throw new ConversionException(_table, column, $"not a known {typeof(T).Name}: {text}");
    }
}

/// <summary>A value in an old database that has no place in the new one: the conversion stops and says which.</summary>
public sealed class ConversionException(string table, string column, string problem)
    : Exception($"{table}.{column}: {problem}")
{
    public string Table { get; } = table;
}

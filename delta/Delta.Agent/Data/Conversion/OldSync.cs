using System.Globalization;

namespace Delta.Agent.Data.Conversion;

/// <summary>
/// What phone sync keeps: when each field the phone can change last changed (by the field's name now, its property's), the
/// changes already applied, and the ids items made offline got. The record of deletes is not carried: nothing ever read it.
/// </summary>
internal static class OldSync
{
    public static FieldChange Change(OldRow r)
    {
        var entity = r.Enum<SyncEntity>("entity");
        var field = Pascal(r.Text("field"));
        return SyncsAttribute.All.TryGetValue(entity, out var fields) && fields.Contains(field)
            ? new FieldChange { Entity = entity, ItemId = r.Long("id"), Field = field, Modified = r.Instant("modified") }
            : throw new ConversionException("sync_clock", "field", $"not a field the phone changes on a {entity}: {r.Text("field")}");
    }

    public static SyncedOp Op(OldRow r) => new()
    {
        OpId = r.Text("op_id"), Device = r.Text("device"), Kind = r.Text("kind"), At = r.Instant("at"), Applied = r.Instant("applied"),
        Status = r.Enum<SyncStatus>("status"), Note = r.TextOrNull("note"), ServerId = r.LongOrNull("server_id"),
    };

    public static SyncRef Ref(OldRow r) => new() { Ref = r.Text("ref"), Entity = r.Enum<SyncEntity>("entity"), ServerId = r.Long("server_id") };

    /// <summary>"snoozed_until" → "SnoozedUntil".</summary>
    private static string Pascal(string field) =>
        string.Concat(field.Split('_', StringSplitOptions.RemoveEmptyEntries).Select(w => char.ToUpper(w[0], CultureInfo.InvariantCulture) + w[1..]));
}

using System.Globalization;

namespace Delta.Agent.Data.Conversion;

/// <summary>
/// The packages area's old tables (an engine's): the packages and their histories, which emails were read, the build they
/// were put together by, what the user did to them, the scanned mail and when each carrier was asked. Statuses, carriers and
/// kinds were snake_case words ("out_for_delivery", "catalog_or_ad"); they're read as values. A carrier of "" was one not
/// known yet: <see cref="PackageCarrier.Other"/>.
/// </summary>
internal static class OldPackages
{
    public static StoredPackage Package(OldRow r) => new()
    {
        Id = r.Long("id"), Key = r.Text("key"), Carrier = Carrier(r), Tracking = r.TextOrNull("tracking") ?? "", Store = r.TextOrNull("store") ?? "",
        Items = r.TextOrNull("items") ?? "", OrderRef = r.TextOrNull("order_ref") ?? "", Status = r.Enum<PackageStatus>("status"),
        Expected = r.DateOrNull("expected"), Location = r.TextOrNull("location") ?? "", Signature = r.Bool("signature"),
        HeldSince = r.DateOrNull("held_since"), PickupBy = r.DateOrNull("pickup_by"), DeliveredAt = r.InstantOrNull("delivered_at"),
        ToPoBox = r.Bool("to_po_box"), State = r.Enum<PackageState>("state"), Created = r.Instant("created"), Updated = r.Instant("updated"),
        StatusAt = r.Instant("status_at"), Detail = r.TextOrNull("detail") ?? "", ShipTo = r.Has("ship_to") ? r.TextOrNull("ship_to") ?? "" : "",
    };

    private static PackageCarrier Carrier(OldRow r) =>
        r.TextOrNull("carrier") is { Length: > 0 } ? r.Enum<PackageCarrier>("carrier") : PackageCarrier.Other;

    public static StoredPackageEvent Event(OldRow r) => new()
    {
        Id = r.Long("id"), PackageId = r.Long("package_id"), At = r.Instant("at"), Status = r.Enum<PackageStatus>("status"),
        Detail = r.TextOrNull("detail") ?? "", Source = r.Enum<PackageSource>("source"), MessageId = r.TextOrNull("message_id"),
    };

    public static PackageRead Read(OldRow r) => new()
    {
        MessageId = r.Text("message_id"), Version = r.Int("version"), Kind = r.Enum<PackageReadKind>("kind"), ReadAt = r.Instant("read_at"),
    };

    /// <summary>The only thing kept in <c>package_state</c>: the build the packages were put together by.</summary>
    public static IEnumerable<PackageBuild> Build(IReadOnlyList<OldRow> rows)
    {
        var values = rows.ToDictionary(r => r.Text("key"), r => r.Text("value"));
        foreach (var key in values.Keys.Where(k => k != "built"))
        {
            throw new ConversionException("package_state", "key", $"not one Delta kept: {key}");
        }
        if (values.TryGetValue("built", out var built))
        {
            yield return new PackageBuild
            {
                Version = int.TryParse(built, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v
                    : throw new ConversionException("package_state", "value", $"not a build: {built}"),
            };
        }
    }

    public static PackageDecision Decision(OldRow r) => new()
    {
        Id = r.Long("id"), Tracking = r.TextOrNull("tracking") ?? "", OrderRef = r.TextOrNull("order_ref") ?? "", Store = r.TextOrNull("store") ?? "",
        Items = r.TextOrNull("items") ?? "", State = r.Enum<PackageState>("state"), At = r.Instant("at"), Applied = r.Bool("applied"),
    };

    public static StoredMailPiece MailPiece(OldRow r) => new()
    {
        Id = r.Long("id"), MessageId = r.Text("message_id"), Day = r.Date("day"), Index = r.Int("idx"), From = r.TextOrNull("sender") ?? "",
        Kind = r.Enum<MailPieceKind>("kind"), Important = r.Bool("important"), Summary = r.TextOrNull("summary") ?? "",
    };

    public static CarrierCheck Check(OldRow r) => new() { PackageId = r.Long("package_id"), At = r.Instant("at"), Hash = r.TextOrNull("hash") };
}

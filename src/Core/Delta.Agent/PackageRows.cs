using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Delta.Agent;

/// <summary>Where a package is (<see cref="Packages.Statuses"/> are the ones a package can be at).</summary>
[JsonConverter(typeof(CamelCaseEnum<PackageStatus>))]
public enum PackageStatus
{
    /// <summary>Bought, not shipped.</summary>
    Ordered,

    /// <summary>The sender made a label; the carrier doesn't have it yet.</summary>
    LabelCreated,

    InTransit,

    OutForDelivery,

    Delivered,

    /// <summary>Waiting at the post office or a carrier location to be picked up.</summary>
    Held,

    /// <summary>A delivery attempt failed.</summary>
    Attempted,

    /// <summary>Delayed, damaged, an address problem.</summary>
    Exception,

    /// <summary>On its way back to the sender.</summary>
    Returned,

    /// <summary>The order was cancelled before it shipped.</summary>
    Cancelled,

    /// <summary>Only in a package's history: the user picked it up (the package's own <see cref="PackageState"/> says so).</summary>
    PickedUp,
}

/// <summary>Who delivers a package. <see cref="Other"/>: someone else, or not known yet.</summary>
[JsonConverter(typeof(CamelCaseEnum<PackageCarrier>))]
public enum PackageCarrier
{
    Other,
    Usps,
    Ups,
    Fedex,
    Amazon,
    Dhl,
    Ontrac,
}

/// <summary>What the user did with a package.</summary>
[JsonConverter(typeof(CamelCaseEnum<PackageState>))]
public enum PackageState
{
    Active,

    /// <summary>The user got it from the post office.</summary>
    PickedUp,

    /// <summary>The user dismissed it.</summary>
    Hidden,
}

/// <summary>Where a step in a package's history came from.</summary>
[JsonConverter(typeof(CamelCaseEnum<PackageSource>))]
public enum PackageSource
{
    /// <summary>A shipping email.</summary>
    Email,

    /// <summary>An Informed Delivery digest.</summary>
    Digest,

    /// <summary>A photo of a notice left in the box.</summary>
    Slip,

    /// <summary>The user said so.</summary>
    User,

    /// <summary>The carrier's own tracking.</summary>
    Carrier,
}

/// <summary>How an email was read for packages.</summary>
[JsonConverter(typeof(CamelCaseEnum<PackageReadKind>))]
public enum PackageReadKind
{
    Shipping,
    Digest,

    /// <summary>Gone from the mailbox: never tried again.</summary>
    Gone,
}

/// <summary>What a scanned piece of mail is.</summary>
[JsonConverter(typeof(CamelCaseEnum<MailPieceKind>))]
public enum MailPieceKind
{
    Personal,
    Bill,
    Statement,
    Government,
    Legal,
    Medical,
    Insurance,
    Check,
    Card,
    CatalogOrAd,
    Other,
}

/// <summary>A package as an engine keeps it (<see cref="Packages"/>).</summary>
[EntityTypeConfiguration(typeof(StoredPackageConfiguration))]
[Logged("package", "Package", nameof(Items),
    Quiet = [nameof(Status), nameof(StatusAt), nameof(Expected), nameof(Location), nameof(Detail), nameof(DeliveredAt), nameof(HeldSince), nameof(PickupBy), nameof(Signature), nameof(Updated), nameof(ShipTo), nameof(PickupAt)])]
public sealed class StoredPackage
{
    public long Id { get; set; }

    /// <summary>How updates find it: the tracking number, else the store and order number.</summary>
    public required string Key { get; set; }

    public PackageCarrier Carrier { get; set; }

    public string Tracking { get; set; } = "";

    public string Store { get; set; } = "";

    public string Items { get; set; } = "";

    public string OrderRef { get; set; } = "";

    public PackageStatus Status { get; set; }

    public DateOnly? Expected { get; set; }

    public string Location { get; set; } = "";

    public bool Signature { get; set; }

    public DateOnly? HeldSince { get; set; }

    public DateOnly? PickupBy { get; set; }

    public DateTimeOffset? DeliveredAt { get; set; }

    public bool ToPoBox { get; set; }

    public PackageState State { get; set; }

    public DateTimeOffset Created { get; set; }

    public DateTimeOffset Updated { get; set; }

    /// <summary>When the news its status is from was sent.</summary>
    public DateTimeOffset StatusAt { get; set; }

    public string Detail { get; set; } = "";

    public string ShipTo { get; set; } = "";

    /// <summary>Where it waits to be picked up, its name and address on one line, else "".</summary>
    public string PickupAt { get; set; } = "";

    public Package ToPackage() => new(Id, Key, Carrier, Tracking, Store, Items, OrderRef, Status, Expected, Location, Signature, HeldSince, PickupBy,
        DeliveredAt, ToPoBox, State, Created, Updated, StatusAt, Detail, ShipTo, PickupAt);
}

internal sealed class StoredPackageConfiguration : IEntityTypeConfiguration<StoredPackage>
{
    public void Configure(EntityTypeBuilder<StoredPackage> package)
    {
        package.HasIndex(p => p.Key).IsUnique();
        package.HasIndex(p => p.Tracking);
    }
}

/// <summary>A step in a package's history; one per package, status, time and source.</summary>
[EntityTypeConfiguration(typeof(StoredPackageEventConfiguration))]
public sealed class StoredPackageEvent
{
    public long Id { get; set; }

    public long PackageId { get; set; }

    public DateTimeOffset At { get; set; }

    public PackageStatus Status { get; set; }

    public string Detail { get; set; } = "";

    public PackageSource Source { get; set; }

    /// <summary>The email it was read from; null for a slip or the user.</summary>
    public string? MessageId { get; set; }
}

internal sealed class StoredPackageEventConfiguration : IEntityTypeConfiguration<StoredPackageEvent>
{
    public void Configure(EntityTypeBuilder<StoredPackageEvent> e)
    {
        e.HasOne<StoredPackage>().WithMany().HasForeignKey(x => x.PackageId).OnDelete(DeleteBehavior.Cascade);
        e.HasIndex(x => new { x.PackageId, x.Status, x.At, x.Source }).IsUnique();
    }
}

/// <summary>An email read for packages, and by which reader's version (so a new reader reads it again).</summary>
public sealed class PackageRead
{
    [Key]
    public required string MessageId { get; set; }

    public int Version { get; set; }

    public PackageReadKind Kind { get; set; }

    public DateTimeOffset ReadAt { get; set; }
}

/// <summary>Which way of putting packages together they were built by (<see cref="Packages.BuildVersion"/>). One row.</summary>
public sealed class PackageBuild
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public int Id { get; set; } = 1;

    public int Version { get; set; }
}

/// <summary>What the user did to a package, kept apart from it so it survives a rebuild (<see cref="Packages.ApplyDecisions"/>).</summary>
[Logged("packageDecision", "What you said about a package", nameof(Items), Quiet = [nameof(Applied)])]
public sealed class PackageDecision
{
    public long Id { get; set; }

    public string Tracking { get; set; } = "";

    public string OrderRef { get; set; } = "";

    public string Store { get; set; } = "";

    public string Items { get; set; } = "";

    public PackageState State { get; set; }

    public DateTimeOffset At { get; set; }

    /// <summary>Put back on its package.</summary>
    public bool Applied { get; set; }
}

/// <summary>A piece of mail from an Informed Delivery digest's scans (<see cref="MailPiece"/>).</summary>
[EntityTypeConfiguration(typeof(StoredMailPieceConfiguration))]
public sealed class StoredMailPiece
{
    public long Id { get; set; }

    /// <summary>The digest it was scanned in.</summary>
    public required string MessageId { get; set; }

    public DateOnly Day { get; set; }

    /// <summary>Its place among the digest's scans.</summary>
    public int Index { get; set; }

    public string From { get; set; } = "";

    public MailPieceKind Kind { get; set; }

    public bool Important { get; set; }

    public string Summary { get; set; } = "";

    public MailPiece ToMailPiece() => new(Id, MessageId, Day, Index, From, Kind, Important, Summary);
}

internal sealed class StoredMailPieceConfiguration : IEntityTypeConfiguration<StoredMailPiece>
{
    public void Configure(EntityTypeBuilder<StoredMailPiece> piece) => piece.HasIndex(p => new { p.MessageId, p.Index }).IsUnique();
}

/// <summary>When a package's carrier was last asked about it, and what it answered (a hash, to skip an unchanged answer).</summary>
[EntityTypeConfiguration(typeof(CarrierCheckConfiguration))]
public sealed class CarrierCheck
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public long PackageId { get; set; }

    public DateTimeOffset At { get; set; }

    /// <summary>The last good answer's hash; kept through a failure.</summary>
    public string? Hash { get; set; }
}

internal sealed class CarrierCheckConfiguration : IEntityTypeConfiguration<CarrierCheck>
{
    public void Configure(EntityTypeBuilder<CarrierCheck> check) =>
        check.HasOne<StoredPackage>().WithOne().HasForeignKey<CarrierCheck>(c => c.PackageId).OnDelete(DeleteBehavior.Cascade);
}

using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Delta.Agent.Picture;

/// <summary>A record this process sent and Delta took: which projector made it, and its hash (sent again only when it changes).</summary>
public sealed class PublishedRecord
{
    /// <summary>Its global id, as Delta knows it (opaque, from a Sealed workspace).</summary>
    [Key]
    public string Id { get; set; } = "";

    /// <summary>The projector that made it (<see cref="IProjector.Name"/>).</summary>
    public string Projector { get; set; } = "";

    public string Hash { get; set; } = "";
}

/// <summary>How this process's items are named on Delta.</summary>
[JsonConverter(typeof(CamelCaseEnum<IdScheme>))]
public enum IdScheme
{
    /// <summary>As they are.</summary>
    Open,

    /// <summary>Opaque (<see cref="OpaqueIds"/>), with structure only.</summary>
    Sealed,
}

/// <summary>Where this process's publishing is (one row).</summary>
public sealed class PublishProgress
{
    /// <summary>Always <see cref="Only"/>.</summary>
    public int Id { get; set; } = Only;

    public const int Only = 1;

    /// <summary>The last batch Delta took from here.</summary>
    public long Seq { get; set; }

    /// <summary>How its ids were made when they were last sent (none: nothing sent yet). A change sends everything again.</summary>
    public IdScheme? Scheme { get; set; }

    /// <summary>Everything goes again in the next batch, marked so (Delta replaces what it had).</summary>
    public bool ResetPending { get; set; }
}

/// <summary>The batch sent and not confirmed yet (one row, or none): sent again, as it was numbered, if Delta's answer doesn't come.</summary>
public sealed class PendingBatch
{
    /// <summary>Always <see cref="Only"/>.</summary>
    public int Id { get; set; } = Only;

    public const int Only = 1;

    public long Seq { get; set; }

    /// <summary>Whether it's the first of everything sent again.</summary>
    public bool Reset { get; set; }
}

/// <summary>A record in the <see cref="PendingBatch"/>, in its place.</summary>
public sealed class PendingRecord
{
    [Key]
    public int Ord { get; set; }

    /// <summary>The projector that made it (none: a removal).</summary>
    public string? Projector { get; set; }

    /// <summary>The record as it went (<see cref="PictureWire"/>).</summary>
    public JsonObject Record { get; set; } = [];
}

/// <summary>What a Sealed workspace's opaque id stands for (<see cref="OpaqueIds"/>).</summary>
public sealed class OpaqueId
{
    [Key]
    public string Opaque { get; set; } = "";

    public string Id { get; set; } = "";
}

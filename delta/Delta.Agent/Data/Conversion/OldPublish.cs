using Delta.Agent.Picture;

namespace Delta.Agent.Data.Conversion;

/// <summary>
/// What a process published (<c>publish.db</c>, Delta's and each workspace's): what was sent, the batch on its way, and a
/// Sealed workspace's opaque ids. What was kept as numbers by key is one row of progress; the batch on its way, marked by
/// a placeholder row when it was empty, is a batch and its records.
/// </summary>
internal static class OldPublish
{
    public static IReadOnlyList<OldTable> Tables { get; } =
    [
        new OldTable<PublishedRecord>("published", r => new PublishedRecord
        {
            Id = r.Text("id"), Projector = r.Text("projector"), Hash = r.Text("hash"),
        }),
        new OldTableAsAWhole<PublishProgress>("publish_state", Progress, (read, added) => added == (read == 0 ? 0 : 1)),
        new OldTableAsAWhole<object>("publish_pending", Pending, (read, added) => read == 0 ? added == 0 : added <= read + 1),
        // A person's id is respelled (OldPicture.PersonNow) but keeps its opaque id, so Delta still knows who it is.
        new OldTable<OpaqueId>("opaque_ids", r => new OpaqueId { Opaque = r.Text("opaque"), Id = OldPicture.PersonNow(r.Text("id")) }),
    ];

    private static IEnumerable<PublishProgress> Progress(IReadOnlyList<OldRow> rows)
    {
        if (rows.Count == 0)
        {
            yield break;
        }
        var progress = new PublishProgress();
        foreach (var r in rows)
        {
            var value = r.Long("value");
            switch (r.Text("key"))
            {
                case "seq":
                    progress.Seq = value;
                    break;
                case "reset":
                    progress.ResetPending = value switch { 0 => false, 1 => true, _ => throw new ConversionException("publish_state", "value", $"reset is {value}") };
                    break;
                case "scheme":
                    progress.Scheme = value switch
                    {
                        0 => null, 1 => IdScheme.Open, 2 => IdScheme.Sealed,
                        _ => throw new ConversionException("publish_state", "value", $"not a scheme: {value}"),
                    };
                    break;
                case var key:
                    throw new ConversionException("publish_state", "key", $"not one it kept: {key}");
            }
        }
        yield return progress;
    }

    /// <summary>The batch on its way: every row has its number and reset; an empty batch was one row with no record.</summary>
    private static IEnumerable<object> Pending(IReadOnlyList<OldRow> rows)
    {
        if (rows.Count == 0)
        {
            yield break;
        }
        var batches = rows.Select(r => (Seq: r.Long("seq"), Reset: r.Bool("reset"))).Distinct().ToList();
        if (batches.Count != 1)
        {
            throw new ConversionException("publish_pending", "seq", $"rows of {batches.Count} batches");
        }
        yield return new PendingBatch { Seq = batches[0].Seq, Reset = batches[0].Reset };
        foreach (var r in rows.Where(r => r.Text("record").Length > 0))
        {
            var record = System.Text.Json.Nodes.JsonNode.Parse(r.Text("record")) as System.Text.Json.Nodes.JsonObject
                ?? throw new ConversionException("publish_pending", "record", "not a record");
            yield return new PendingRecord { Ord = r.Int("ord"), Projector = r.TextOrNull("projector"), Record = record };
        }
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Compartments;
using Delta.Agent.Picture;

namespace Delta.Agent.Data.Conversion;

/// <summary>
/// The shared picture (<c>picture.db</c>, Delta's own): each workspace's records as it last sent them, the commands waiting
/// for the workspaces, and what Delta worked out across them. Records keep their global ids and the JSON the workspaces sent.
/// </summary>
internal static class OldPicture
{
    /// <summary>
    /// A person's id as a workspace makes it now: its own part in kebab case (<c>work:person:named_hazel_ellis</c> is
    /// <c>work:person:named-hazel-ellis</c>, a card's <c>phone_12</c> is <c>phone-12</c>), so a join the user made still
    /// names the same people. An opaque id (a Sealed workspace's) stays: it's a token, and the workspace keeps it for the
    /// respelled id (<see cref="OldPublish"/>). Any other id as it was.
    /// </summary>
    internal static string PersonNow(string id) =>
        ItemId.TryParse(id, out var i) && i.Kind == RecordKinds.Person && !i.Local.StartsWith(SealedShape.OpaquePrefix, StringComparison.Ordinal)
            ? new ItemId(i.Owner, i.Kind, i.Local.Replace('_', '-')).ToString()
            : id;

    public static IReadOnlyList<OldTable> Tables { get; } =
    [
        new OldTable<StoredRecord>("records", Record),
        new OldTable<StoredFeed>("feeds", r => new StoredFeed
        {
            Feed = r.Text("feed"), LastSeq = r.Long("last_seq"), Heard = r.InstantOrNull("heard"),
            BatchHash = r.Has("batch_hash") ? r.TextOrNull("batch_hash") : null,
        }),
        new OldTable<SkippedRecord>("skipped", Skipped),
        new OldTableAsAWhole<PictureKey>("picture_meta", Key, (read, added) => read == added),
        new OldTable<QueuedCommand>("commands", Command),
        new OldTable<AttentionDone>("attention_done", Attention),
        new OldTable<CrossRecheck>("cross_rechecks", r => new CrossRecheck { Gid = r.Text("gid"), Done = r.Instant("done") }),
        new OldTable<LoopPair>("loop_groups", LoopPair),
        new OldTable<PersonIdentity>("person_ids", r => new PersonIdentity
        {
            Gid = PersonNow(r.Text("gid")), Person = PersonNow(r.Text("person")), Since = r.Instant("since"),
        }),
        new OldTable<PersonDecision>("person_matches", r => new PersonDecision
        {
            A = PersonNow(r.Text("a")), B = PersonNow(r.Text("b")), Same = r.Bool("same"), At = r.Instant("at"),
        }),
        new OldTable<JobAnswer>("workspace_jobs", r => new JobAnswer
        {
            Key = r.Text("key"), Workspace = r.Text("workspace"), Kind = r.Text("kind"), Line = r.Text("line"),
            Card = r.TextOrNull("card"), Problem = r.TextOrNull("problem"), At = r.Instant("at"),
        }),
    ];

    /// <summary>A command this process applied (every process's own <c>delta.db</c>).</summary>
    public static AppliedCommand Applied(OldRow r) => new()
    {
        Id = r.Text("id"), Target = r.Text("target"), Verb = r.Text("verb"), Ok = r.Bool("ok"), Error = r.TextOrNull("error"),
        At = r.Instant("at"),
    };

    private static StoredRecord Record(OldRow r)
    {
        var content = r.TextOrNull("content") is { } text ? Json("records", "content", text) : null;
        // Content is kept only labeled as whose it is.
        var label = Label.Of((r.Has("content_label") ? r.TextOrNull("content_label") ?? "" : "").Split(','));
        if (content is not null && label.IsNone)
        {
            throw new ConversionException("records", "content_label", "content with no label");
        }
        return new StoredRecord
        {
            Id = r.Text("id"), Owner = r.Text("owner"), Kind = r.Text("kind"), Hash = r.Text("hash"),
            Structure = Json("records", "structure", r.Text("structure")), Content = content, ContentLabel = label,
            Card = r.Has("card") ? r.TextOrNull("card") : null, Feed = r.Text("feed"), Seq = r.Long("seq"), Updated = r.Instant("updated"),
        };
    }

    /// <summary>A kind Delta didn't know then was marked with a "?" before it.</summary>
    private static SkippedRecord Skipped(OldRow r)
    {
        var kind = r.Text("kind");
        return new SkippedRecord
        {
            Feed = r.Text("feed"), Ref = r.Text("ref"), Kind = kind.TrimStart('?'), KnownKind = !kind.StartsWith('?'),
            Why = r.Text("why"), Open = r.Bool("open"), At = r.Instant("at"),
        };
    }

    private static IEnumerable<PictureKey> Key(IReadOnlyList<OldRow> rows)
    {
        foreach (var r in rows)
        {
            if (r.Text("key") != "ref_key")
            {
                throw new ConversionException("picture_meta", "key", $"not one Delta kept: {r.Text("key")}");
            }
            byte[] key;
            try
            {
                key = Convert.FromBase64String(r.Text("value"));
            }
            catch (FormatException)
            {
                throw new ConversionException("picture_meta", "value", "the key isn't base64");
            }
            yield return new PictureKey { RefKey = key };
        }
    }

    private static QueuedCommand Command(OldRow r)
    {
        var id = r.Text("id");
        var command = ItemCommand.FromJson(Json("commands", "body", r.Text("body")))
            ?? throw new ConversionException("commands", "body", "not a command");
        if (command.Id != id)
        {
            throw new ConversionException("commands", "body", $"a command whose id isn't its row's ({id})");
        }
        return new QueuedCommand
        {
            Id = id, Workspace = r.Text("workspace"), Target = r.Text("target"), Command = command, Created = r.Instant("created"),
            Done = r.InstantOrNull("done"), Ok = r.LongOrNull("ok") is { } ok ? ok != 0 : null, Error = r.TextOrNull("error"),
            RetryAt = r.Has("retry_at") ? r.InstantOrNull("retry_at") : null, Tries = r.Has("tries") ? r.Int("tries") : 0,
            DoneSeq = r.Has("done_seq") ? r.LongOrNull("done_seq") : null,
        };
    }

    /// <summary>How it was handled: interrupted, nudged, too old, or posted as the kind of notification it names.</summary>
    private static AttentionDone Attention(OldRow r)
    {
        var how = r.Text("how");
        var (kind, posted) = how switch
        {
            "interrupt" => (AttentionHow.Interrupted, (NotificationKind?)null),
            "nudge" => (AttentionHow.Nudged, null),
            "too old" => (AttentionHow.TooOld, null),
            _ => (AttentionHow.Posted, EnumText.Parse<NotificationKind>(how)
                ?? throw new ConversionException("attention_done", "how", $"not a way it was handled: {how}")),
        };
        return new AttentionDone { Id = r.Text("id"), At = r.Instant("at"), How = kind, PostedAs = posted };
    }

    /// <summary>"model", "user", or the workspace that linked the two itself.</summary>
    private static LoopPair LoopPair(OldRow r)
    {
        var by = r.Text("by");
        return new LoopPair
        {
            A = r.Text("a"), B = r.Text("b"), Same = r.Bool("same"), Decided = r.Instant("decided"), Version = r.Int("version"),
            By = by switch { "model" => JudgedBy.Model, "user" => JudgedBy.User, _ => JudgedBy.Workspace },
            Workspace = by is "model" or "user" ? null : by,
        };
    }

    private static JsonObject Json(string table, string column, string text)
    {
        try
        {
            return JsonNode.Parse(text) as JsonObject ?? throw new ConversionException(table, column, "not a JSON object");
        }
        catch (JsonException)
        {
            throw new ConversionException(table, column, "not JSON");
        }
    }
}

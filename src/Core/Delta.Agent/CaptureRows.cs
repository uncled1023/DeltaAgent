using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Delta.Agent;

/// <summary>What a capture is.</summary>
[JsonConverter(typeof(CamelCaseEnum<CaptureKind>))]
public enum CaptureKind
{
    /// <summary>Several people, a meeting or call.</summary>
    Meeting,

    /// <summary>A talk between a few people, in person or by phone.</summary>
    Conversation,

    /// <summary>The user's own note or voice memo.</summary>
    Note,

    /// <summary>A file: a letter, minutes, an agenda, a form.</summary>
    Document,

    Photo,
}

/// <summary>Where a capture is in being read.</summary>
[JsonConverter(typeof(CamelCaseEnum<CaptureStatus>))]
public enum CaptureStatus
{
    /// <summary>Waiting to be read.</summary>
    Pending,

    Transcribing,

    Reading,

    Done,

    Failed,
}

/// <summary>Where a capture came in.</summary>
[JsonConverter(typeof(CamelCaseEnum<CaptureSource>))]
public enum CaptureSource
{
    Web,
    Phone,
    Watch,
    Chat,
    Zoom,

    /// <summary>Through the API, by a client that didn't say which.</summary>
    Api,
}

/// <summary>A capture as kept (<see cref="Captures"/>); <see cref="Capture"/> is what's shown of it.</summary>
[Index(nameof(At))]
[Index(nameof(Status))]
[Index(nameof(Hash))]
[Index(nameof(ShareKey), IsUnique = true)]
[Logged("capture", "Capture", nameof(Title), Quiet = [nameof(Status), nameof(Progress), nameof(Error), nameof(File), nameof(ReadAt), nameof(Duration), nameof(ShareKey), nameof(AddedBy)], Omit = [nameof(Text)],
    DeletedForGood = "Its recording or file was deleted with it.")]
public sealed class StoredCapture
{
    public long Id { get; set; }

    public CaptureKind Kind { get; set; }

    /// <summary>The user chose the kind: a read keeps it.</summary>
    public bool KindChosen { get; set; }

    public string Title { get; set; } = "";

    /// <summary>The user named it: a read keeps the title.</summary>
    public bool TitleChosen { get; set; }

    /// <summary>Where it came in; none when the client didn't say.</summary>
    public CaptureSource? Source { get; set; }

    public DateTimeOffset Created { get; set; }

    /// <summary>When it happened (a meeting's time; for a note, when it was saved).</summary>
    public DateTimeOffset At { get; set; }

    public CaptureStatus Status { get; set; }

    /// <summary>What it's doing now, for the app ("Transcribing: 12 of 48 min").</summary>
    public string? Progress { get; set; }

    public string? Error { get; set; }

    /// <summary>The whole text (a transcript as "[0:01:23] Name: text" lines).</summary>
    public string Text { get; set; } = "";

    /// <summary>Its text is a transcript (speakers and times).</summary>
    public bool Transcript { get; set; }

    public string Summary { get; set; } = "";

    public List<string> Decisions { get; set; } = [];

    public List<string> Questions { get; set; } = [];

    public List<string> People { get; set; } = [];

    /// <summary>Who spoke, most first.</summary>
    public List<string> Speakers { get; set; } = [];

    /// <summary>Which speaker is the user.</summary>
    public string? Me { get; set; }

    public string? EventTitle { get; set; }

    public DateTimeOffset? EventStart { get; set; }

    /// <summary>The user chose its calendar event (or that it has none): a read doesn't look for one.</summary>
    public bool EventChosen { get; set; }

    /// <summary>The stored file's name in the captures folder.</summary>
    public string? File { get; set; }

    /// <summary>The file's name as it came.</summary>
    public string? FileName { get; set; }

    public string? MediaType { get; set; }

    public long FileSize { get; set; }

    /// <summary>What the user said about it when saving it.</summary>
    public string? Note { get; set; }

    /// <summary>Its text's or file's hash: the same sent again isn't saved twice.</summary>
    public string? Hash { get; set; }

    /// <summary>A recording's length, in seconds.</summary>
    public double? Duration { get; set; }

    /// <summary>When it was last read.</summary>
    public DateTimeOffset? ReadAt { get; set; }

    /// <summary>What it's known by to the Delta that brought it here from another workspace (<see cref="Handover"/>); null: it wasn't.</summary>
    public string? ShareKey { get; set; }

    /// <summary>Who added it: a member's id, "" for whoever runs the workspace; null: not known.</summary>
    public string? AddedBy { get; set; }
}

/// <summary>A passage of a capture, for search: its words and, once embedded, its meaning. It goes with its capture.</summary>
[PrimaryKey(nameof(CaptureId), nameof(Index))]
[EntityTypeConfiguration(typeof(CapturePassageConfiguration))]
public sealed class CapturePassage
{
    public long CaptureId { get; set; }

    /// <summary>Its place in the capture.</summary>
    public int Index { get; set; }

    /// <summary>Who speaks in it.</summary>
    public string Speakers { get; set; } = "";

    /// <summary>Where it starts in a recording, in seconds.</summary>
    public double? Start { get; set; }

    public string Text { get; set; } = "";

    /// <summary>Its embedding (<see cref="MemoryIndex.ToBytes"/>); none until embedded.</summary>
    public byte[]? Embedding { get; set; }
}

internal sealed class CapturePassageConfiguration : IEntityTypeConfiguration<CapturePassage>
{
    public void Configure(EntityTypeBuilder<CapturePassage> e) =>
        e.HasOne<StoredCapture>().WithMany().HasForeignKey(x => x.CaptureId).OnDelete(DeleteBehavior.Cascade);
}

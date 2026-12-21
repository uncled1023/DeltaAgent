using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Delta.Agent;

/// <summary>Who said a message in a conversation.</summary>
[JsonConverter(typeof(CamelCaseEnum<MessageRole>))]
public enum MessageRole
{
    User,
    Assistant,
}

/// <summary>Where a question is (<see cref="Turns"/>).</summary>
[JsonConverter(typeof(CamelCaseEnum<TurnStatus>))]
public enum TurnStatus
{
    /// <summary>Being answered now.</summary>
    Running,

    /// <summary>Answered: its words are in the conversation.</summary>
    Done,

    /// <summary>Delta couldn't answer it (or gave up: it took too long).</summary>
    Failed,

    /// <summary>The user stopped it.</summary>
    Stopped,

    /// <summary>Cut off: Delta was restarted before it finished.</summary>
    Interrupted,
}

/// <summary>What a memory (a packaged topic) is about: the Notebook shows an icon for each.</summary>
[JsonConverter(typeof(CamelCaseEnum<TopicCategory>))]
public enum TopicCategory
{
    Schedule,
    Weather,
    Travel,
    Email,
    Messages,
    People,
    Home,
    Shopping,
    Food,
    Health,
    Work,
    Money,
    Media,
    Tech,
    Places,
    Reminders,
    Photos,
    General,
}

/// <summary>What a memory retrieval found: an "About you" fact or a packaged topic.</summary>
[JsonConverter(typeof(CamelCaseEnum<MemoryKind>))]
public enum MemoryKind
{
    Fact,
    Topic,
}

/// <summary>When memories were looked for (<see cref="MemoryIndex.Log"/>).</summary>
[JsonConverter(typeof(CamelCaseEnum<RetrievalPhase>))]
public enum RetrievalPhase
{
    /// <summary>Each reply's automatic retrieval (near misses included).</summary>
    Context,

    /// <summary>What searchMemory found when the model had to look.</summary>
    Search,
}

/// <summary>A topic of a conversation, as kept. Closed and packaged, it's a memory (<see cref="Topic"/>).</summary>
[EntityTypeConfiguration(typeof(StoredTopicConfiguration))]
[Syncs(SyncEntity.Memory, nameof(Title), nameof(Summary), nameof(Facts), nameof(OpenItems))]
[Logged("memory", "Memory", nameof(Title), Label = nameof(Label), Quiet = [nameof(Started), nameof(Ended), nameof(Packaged), nameof(Label)],
    NotRestored = "The memory comes back, but not the messages it was made from.")]
public sealed class StoredTopic
{
    public long Id { get; set; }

    /// <summary>Which conversation it's part of: <see cref="ThreadStore.Main"/>, or another's name.</summary>
    public string Conversation { get; set; } = ThreadStore.Main;

    public DateTimeOffset Started { get; set; }

    /// <summary>When it was closed; null while it's the conversation's open topic.</summary>
    public DateTimeOffset? Ended { get; set; }

    public string? Title { get; set; }

    public string? Summary { get; set; }

    public List<string> Facts { get; set; } = [];

    public List<string> OpenItems { get; set; } = [];

    /// <summary>Its title, summary, facts and open items are written (and it's in the topic search).</summary>
    public bool Packaged { get; set; }

    /// <summary>Its vector for semantic retrieval (<see cref="MemoryIndex"/>); null until embedded, or after an edit.</summary>
    public byte[]? Embedding { get; set; }

    public TopicCategory? Category { get; set; }

    /// <summary>What it was made from (its messages, <see cref="Compartments.Withholding"/>), as kept; null before it's packaged.</summary>
    public string? Label { get; set; }

    public Topic ToTopic() => new(Id, Started, Ended, Title, Summary, Facts, OpenItems, Category, Label);
}

internal sealed class StoredTopicConfiguration : IEntityTypeConfiguration<StoredTopic>
{
    public void Configure(EntityTypeBuilder<StoredTopic> topic)
    {
        topic.HasIndex(t => new { t.Conversation, t.Ended });
        topic.HasIndex(t => t.Label);
    }
}

/// <summary>A message of a conversation, in a topic.</summary>
[EntityTypeConfiguration(typeof(StoredMessageConfiguration))]
public sealed class StoredMessage
{
    public long Id { get; set; }

    public DateTimeOffset Time { get; set; }

    public long TopicId { get; set; }

    public MessageRole Role { get; set; }

    public string Text { get; set; } = "";

    /// <summary>The tools used for a reply (or what made it: "brief", "nudge"); empty for the user's.</summary>
    public List<string> Tools { get; set; } = [];

    /// <summary>Where it was said: app, web, watch, pc, guest...; ".offline" when the phone answered it without Delta.</summary>
    public string Source { get; set; } = "";

    /// <summary>The cards shown under a reply (a JSON array of {kind, data}: packages, drafts); null if none.</summary>
    public string? Cards { get; set; }

    /// <summary>What it was made from (<see cref="Compartments.Withholding"/>), as kept; null for one kept before labels were.</summary>
    public string? Label { get; set; }

    public ThreadMessage ToMessage() => new(Id, Time, TopicId, Role, Text, Tools, Source, Cards ?? "", Label);
}

internal sealed class StoredMessageConfiguration : IEntityTypeConfiguration<StoredMessage>
{
    public void Configure(EntityTypeBuilder<StoredMessage> message)
    {
        message.HasOne<StoredTopic>().WithMany().HasForeignKey(m => m.TopicId).OnDelete(DeleteBehavior.Cascade);
        message.HasIndex(m => new { m.TopicId, m.Id });
        message.HasIndex(m => m.Label);
    }
}

/// <summary>A message in a side thread: a conversation about one thing (a notice), kept apart from the main thread.</summary>
[EntityTypeConfiguration(typeof(StoredSideMessageConfiguration))]
public sealed class StoredSideMessage
{
    public long Id { get; set; }

    public DateTimeOffset Time { get; set; }

    /// <summary>Which side thread: "notice:&lt;id&gt;" (<see cref="NoticeTalk.Key"/>).</summary>
    public string Thread { get; set; } = "";

    public MessageRole Role { get; set; }

    public string Text { get; set; } = "";

    public List<string> Tools { get; set; } = [];

    public string? Cards { get; set; }

    public string? Label { get; set; }

    public ThreadMessage ToMessage() => new(Id, Time, 0, Role, Text, Tools, "", Cards ?? "", Label);
}

internal sealed class StoredSideMessageConfiguration : IEntityTypeConfiguration<StoredSideMessage>
{
    public void Configure(EntityTypeBuilder<StoredSideMessage> message)
    {
        message.HasIndex(m => new { m.Thread, m.Id });
        message.HasIndex(m => m.Label);
    }
}

/// <summary>
/// An "About you" fact. Where it came from is one of: the topic it was kept from, the suggestion the user kept, or the
/// workspace that shared it; none of them, the user added it.
/// </summary>
[Index(nameof(Label))]
[Syncs(SyncEntity.Fact, nameof(Text), nameof(Pinned))]
[EntityTypeConfiguration(typeof(StoredProfileFactConfiguration))]
[Logged("fact", "Fact about you", nameof(Text), Label = nameof(Label), Quiet = [nameof(Label)])]
public sealed class StoredProfileFact
{
    public long Id { get; set; }

    public string Text { get; set; } = "";

    public DateTimeOffset Created { get; set; }

    /// <summary>Always in Delta's (cached) context; the rest are retrieved when relevant.</summary>
    public bool Pinned { get; set; }

    public byte[]? Embedding { get; set; }

    /// <summary>The memory it was kept from.</summary>
    public long? TopicId { get; set; }

    /// <summary>The suggestion the user kept (deleting the fact turns that down from then on).</summary>
    public long? SuggestionId { get; set; }

    /// <summary>The workspace that shared it, by its global id.</summary>
    public string? SharedFrom { get; set; }

    public string? Label { get; set; }

    /// <summary>False once superseded by a newer contradicting fact (reversible via <see cref="ThreadStore.RestoreProfileFact"/>).</summary>
    public bool Active { get; set; } = true;

    public DateTimeOffset? ValidFrom { get; set; }

    public DateTimeOffset? ValidUntil { get; set; }

    /// <summary>The newer fact that replaced this one, if superseded.</summary>
    public long? SupersededById { get; set; }

    public ProfileFact ToFact() => new(Id, Text, Created, Pinned, TopicId, SuggestionId, SharedFrom, Active, ValidFrom, ValidUntil, SupersededById);
}

internal sealed class StoredProfileFactConfiguration : IEntityTypeConfiguration<StoredProfileFact>
{
    public void Configure(EntityTypeBuilder<StoredProfileFact> fact) =>
        fact.Property(f => f.Active).HasDefaultValue(true);
}

/// <summary>
/// A question, saved as it arrives (so one isn't lost with the connection that asked it) and how it ended. Its words are
/// kept only while there's no answer; then they're in the conversation.
/// </summary>
[EntityTypeConfiguration(typeof(StoredTurnConfiguration))]
public sealed class StoredTurn
{
    public long Id { get; set; }

    public DateTimeOffset Created { get; set; }

    /// <summary>"main", another conversation's name, or a side thread's ("notice:&lt;id&gt;").</summary>
    public string Conversation { get; set; } = "";

    public string Source { get; set; } = "";

    public string Text { get; set; } = "";

    public TurnStatus Status { get; set; }

    /// <summary>The client's own id for it: sent again, it's the same question.</summary>
    public string? ClientKey { get; set; }

    public bool Side { get; set; }

    public long? MessageId { get; set; }

    public long? TopicId { get; set; }

    public string? Error { get; set; }

    public DateTimeOffset? Ended { get; set; }

    /// <summary>Who asked. A guest's words aren't kept, even while they're being answered.</summary>
    public Who Person { get; set; } = Who.Owner;

    public string? Label { get; set; }
}

internal sealed class StoredTurnConfiguration : IEntityTypeConfiguration<StoredTurn>
{
    public void Configure(EntityTypeBuilder<StoredTurn> turn)
    {
        turn.HasIndex(t => t.ClientKey).IsUnique();
        turn.HasIndex(t => new { t.Conversation, t.Id });
        turn.HasIndex(t => t.Label);
    }
}

/// <summary>One memory considered for a reply: pulled into the context, or just under the threshold (kept 90 days).</summary>
[Index(nameof(At))]
public sealed class MemoryRetrieval
{
    public long Id { get; set; }

    public DateTimeOffset At { get; set; }

    public RetrievalPhase Phase { get; set; }

    public MemoryKind Kind { get; set; }

    public long ItemId { get; set; }

    public double Score { get; set; }

    public bool Included { get; set; }

    /// <summary>What was asked (for judging whether what came up was relevant).</summary>
    public string Question { get; set; } = "";
}

/// <summary>Whether a memory that came up for a question was relevant to it (judged later, <see cref="SelfTuning"/>).</summary>
[PrimaryKey(nameof(At), nameof(Kind), nameof(ItemId))]
public sealed class MemoryJudgement
{
    public DateTimeOffset At { get; set; }

    public MemoryKind Kind { get; set; }

    public long ItemId { get; set; }

    public bool Relevant { get; set; }
}

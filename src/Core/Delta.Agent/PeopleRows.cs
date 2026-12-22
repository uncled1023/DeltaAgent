using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Delta.Agent;

/// <summary>What a note about someone is.</summary>
[JsonConverter(typeof(CamelCaseEnum<PersonNoteKind>))]
public enum PersonNoteKind
{
    /// <summary>Something lasting: family, likes, health, work, dates, wants.</summary>
    Fact,

    /// <summary>What's going on with them lately.</summary>
    Now,
}

/// <summary>What a fact about someone is about.</summary>
[JsonConverter(typeof(CamelCaseEnum<PersonTopic>))]
public enum PersonTopic
{
    Family,
    Likes,
    Dislikes,
    Food,
    Health,
    Work,
    Home,
    Dates,

    /// <summary>Things they said they want or need: gift ideas.</summary>
    Wants,

    Other,
}

/// <summary>Where a note about someone stands.</summary>
[JsonConverter(typeof(CamelCaseEnum<PersonNoteStatus>))]
public enum PersonNoteStatus
{
    /// <summary>A fact waiting for the user's OK.</summary>
    Pending,

    Kept,

    /// <summary>The user said no: not noted again.</summary>
    TurnedDown,

    /// <summary>The user took it away: not noted again.</summary>
    Removed,

    /// <summary>Replaced by a newer contradicting fact during curation (reversible).</summary>
    Superseded,
}

/// <summary>Where a note about someone came from.</summary>
[JsonConverter(typeof(CamelCaseEnum<PersonNoteSource>))]
public enum PersonNoteSource
{
    /// <summary>Their texts with the user.</summary>
    Texts,

    /// <summary>Their email.</summary>
    Email,

    /// <summary>The user said it.</summary>
    User,

    /// <summary>Something the user saved (a meeting, a note: <see cref="Captures"/>), named by its source ref.</summary>
    Capture,
}

/// <summary>Where something a person usually needs stands.</summary>
[JsonConverter(typeof(CamelCaseEnum<PersonNeedStatus>))]
public enum PersonNeedStatus
{
    Kept,

    /// <summary>The user said it's wrong: not found again.</summary>
    Removed,
}

/// <summary>A note about someone, as an engine keeps it (<see cref="PersonNote"/>).</summary>
[EntityTypeConfiguration(typeof(StoredPersonNoteConfiguration))]
[Logged("personNote", "Note about someone", nameof(Text), Quiet = [nameof(Version), nameof(AskNotified)])]
public sealed class StoredPersonNote
{
    public long Id { get; set; }

    /// <summary>Who it's about, as named (compared without case).</summary>
    public required string Person { get; set; }

    public PersonNoteKind Kind { get; set; }

    public PersonTopic Topic { get; set; }

    public string Text { get; set; } = "";

    /// <summary>The evidence, briefly.</summary>
    public string Why { get; set; } = "";

    /// <summary>For something going on now: a question to ask next time; null once asked (or answered without asking).</summary>
    public string? Ask { get; set; }

    /// <summary>For something going on now: the day it stops mattering.</summary>
    public DateOnly? Until { get; set; }

    public PersonNoteStatus Status { get; set; }

    public PersonNoteSource Source { get; set; }

    /// <summary>For one from something saved: which (<c>capture:12</c>); null when it's not known (from before that was kept).</summary>
    public string? SourceRef { get; set; }

    public DateTimeOffset Created { get; set; }

    /// <summary>For something going on that was still ahead: the day it happens.</summary>
    public DateOnly? Happens { get; set; }

    /// <summary>The <see cref="People.NoteVersion"/> it was noted under.</summary>
    public int Version { get; set; }

    /// <summary>When its question went out in a "Talking with" notification (it goes out once).</summary>
    public DateTimeOffset? AskNotified { get; set; }

    /// <summary>When this fact stopped being true (if superseded).</summary>
    public DateTimeOffset? ValidUntil { get; set; }

    /// <summary>The newer note that replaced this one, if superseded.</summary>
    public long? SupersededById { get; set; }

    public PersonNote ToNote() => new(Id, Person, Kind, Topic, Text, Why, Ask, Until, Status, Source, Created, Happens, Version, SourceRef);
}

internal sealed class StoredPersonNoteConfiguration : IEntityTypeConfiguration<StoredPersonNote>
{
    public void Configure(EntityTypeBuilder<StoredPersonNote> note)
    {
        note.Property(n => n.Person).UseCollation("NOCASE");
        note.HasIndex(n => n.Person);
    }
}

/// <summary>Something a person asks the user for again and again, as an engine keeps it (<see cref="PersonNeed"/>).</summary>
[EntityTypeConfiguration(typeof(StoredPersonNeedConfiguration))]
[Logged("personNeed", "What someone needs", nameof(Need), Quiet = [nameof(Times), nameof(Last), nameof(LoopIds), nameof(Updated)])]
public sealed class StoredPersonNeed
{
    public long Id { get; set; }

    /// <summary>Who asks (compared without case).</summary>
    public required string Person { get; set; }

    public string Need { get; set; } = "";

    public int Times { get; set; }

    public DateTimeOffset Last { get; set; }

    public string? Before { get; set; }

    public int? LeadDays { get; set; }

    public int? EveryDays { get; set; }

    /// <summary>The loops it was found in.</summary>
    public List<long> LoopIds { get; set; } = [];

    public PersonNeedStatus Status { get; set; }

    public DateTimeOffset Updated { get; set; }

    public PersonNeed ToNeed() => new(Id, Person, Need, Times, Last, Before, LeadDays, EveryDays, LoopIds, Status, Updated);
}

internal sealed class StoredPersonNeedConfiguration : IEntityTypeConfiguration<StoredPersonNeed>
{
    public void Configure(EntityTypeBuilder<StoredPersonNeed> need)
    {
        need.Property(n => n.Person).UseCollation("NOCASE");
        need.HasIndex(n => n.Person);
    }
}

/// <summary>How far one person's messages have been read for what to note about them.</summary>
[EntityTypeConfiguration(typeof(PersonReadConfiguration))]
public sealed class PersonRead
{
    /// <summary>Who (compared without case).</summary>
    [Key]
    public required string Person { get; set; }

    /// <summary>The time of the latest message read.</summary>
    public DateTimeOffset Through { get; set; }

    /// <summary>The <see cref="People.ReadVersion"/> they were read under; read again when that's grown since.</summary>
    public int Version { get; set; }
}

internal sealed class PersonReadConfiguration : IEntityTypeConfiguration<PersonRead>
{
    public void Configure(EntityTypeBuilder<PersonRead> read) => read.Property(r => r.Person).UseCollation("NOCASE");
}

/// <summary>When learning about people last ran. One row.</summary>
public sealed class PeopleState
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public int Id { get; set; } = 1;

    /// <summary>The day the nightly read last ran.</summary>
    public DateOnly? LastRun { get; set; }

    /// <summary>When the weekly look for what people usually need last ran.</summary>
    public DateTimeOffset? NeedsLooked { get; set; }
}

/// <summary>Approval status of a directed edge in the person-to-person relationship graph.</summary>
[JsonConverter(typeof(CamelCaseEnum<PersonRelationStatus>))]
public enum PersonRelationStatus
{
    Pending,
    Kept,
    TurnedDown,
    Removed,
}

/// <summary>Directed relationship edge between two people (<see cref="Data.EngineDb.PersonRelations"/>: e.g. Milo -> childOf -> Paige).</summary>
[EntityTypeConfiguration(typeof(PersonRelationConfiguration))]
[Logged("personRelation", "How people are related", nameof(PersonA))]
public sealed class PersonRelation
{
    public long Id { get; set; }

    public required string PersonA { get; set; }

    /// <summary>Relationship label (e.g. childOf, spouseOf, siblingOf, boardMemberWith, managerOf, friendOf).</summary>
    public required string Relation { get; set; }

    public required string PersonB { get; set; }

    public PersonNoteSource Source { get; set; }

    public PersonRelationStatus Status { get; set; } = PersonRelationStatus.Pending;

    /// <summary>For one from their messages: what was said, briefly.</summary>
    public string Why { get; set; } = "";

    public DateTimeOffset Created { get; set; }
}

internal sealed class PersonRelationConfiguration : IEntityTypeConfiguration<PersonRelation>
{
    public void Configure(EntityTypeBuilder<PersonRelation> rel)
    {
        rel.Property(r => r.PersonA).UseCollation("NOCASE");
        rel.Property(r => r.PersonB).UseCollation("NOCASE");
        rel.HasIndex(r => r.PersonA);
        rel.HasIndex(r => r.PersonB);
    }
}

/// <summary>Per-person communication style and working dynamics (<see cref="Data.EngineDb.PersonStyles"/>), fed into <see cref="ReplyDrafts"/> and <see cref="People"/>.</summary>
[EntityTypeConfiguration(typeof(PersonStyleConfiguration))]
[Logged("personStyle", "How someone communicates", nameof(Person), Quiet = [nameof(Updated)])]
public sealed class PersonStyle
{
    [Key]
    public required string Person { get; set; }

    /// <summary>Tone/warmth (e.g. "warm and casual", "concise and formal").</summary>
    public string Warmth { get; set; } = "";

    /// <summary>Typical response cadence/expectations (e.g. "replies quickly by text", "prefers batch emails").</summary>
    public string TypicalResponseNorm { get; set; } = "";

    /// <summary>Preferred channel ("text", "email", "messenger", "call").</summary>
    public string PreferredChannel { get; set; } = "";

    /// <summary>Topics to handle carefully or avoid.</summary>
    public string SensitiveTopics { get; set; } = "";

    /// <summary>Working habits or scheduling quirks.</summary>
    public string WorkingHabits { get; set; } = "";

    /// <summary>The fields the user wrote (<see cref="People.StyleFields"/>, comma-separated): what Delta notices leaves them alone.</summary>
    public string UserEditedFields { get; set; } = "";

    public DateTimeOffset Updated { get; set; }
}

internal sealed class PersonStyleConfiguration : IEntityTypeConfiguration<PersonStyle>
{
    public void Configure(EntityTypeBuilder<PersonStyle> style) => style.Property(s => s.Person).UseCollation("NOCASE");
}

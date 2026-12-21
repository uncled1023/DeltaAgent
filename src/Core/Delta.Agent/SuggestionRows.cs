using System.Text.Json.Serialization;

namespace Delta.Agent;

/// <summary>What a suggestion would keep.</summary>
[JsonConverter(typeof(CamelCaseEnum<SuggestionKind>))]
public enum SuggestionKind
{
    /// <summary>Someone in the user's life and who they are (About you).</summary>
    Person,

    /// <summary>Something the user likes or doesn't (About you).</summary>
    Preference,

    /// <summary>How a request should usually go (About you).</summary>
    Default,

    /// <summary>Anything else about the user (About you).</summary>
    Fact,

    /// <summary>A standing instruction for Delta itself (How I work).</summary>
    Lesson,

    /// <summary>A change to one of Delta's own settings that measured better (<see cref="SelfTuning"/>).</summary>
    Tuning,

    /// <summary>A habit offered as a routine Delta can run.</summary>
    Routine,

    /// <summary>One of the user's details Delta isn't sure of, typed (<see cref="DetailProposal"/>): kept by <see cref="YouStore"/>.</summary>
    Detail,

    /// <summary>A proposed refinement to a specialist desk's brief (<see cref="SpecialistTuner"/>), written on approval.</summary>
    SpecialistBrief,

    /// <summary>A proposed autonomy tier upgrade for an action pattern after 4 consecutive approvals (<see cref="Actions"/>).</summary>
    AutonomyUpgrade,
}

/// <summary>Where in what Delta saw a suggestion came from.</summary>
[JsonConverter(typeof(CamelCaseEnum<SuggestionSource>))]
public enum SuggestionSource
{
    Chat,
    Corrections,
    Actions,
    People,
    Bills,
    Calendar,
    Patterns,

    /// <summary>A note (a recording, a document, meeting notes).</summary>
    Notes,

    /// <summary>Measured: a setting change or a routine, from what Delta counted.</summary>
    Measured,

    /// <summary>Email: what was sent from or to the user's addresses, how people address them.</summary>
    Mail,

    /// <summary>Orders and packages: where they ship, where they wait, who delivers them.</summary>
    Packages,

    /// <summary>The user's own contact card.</summary>
    Contacts,

    /// <summary>What a workspace learned and handed Delta to ask.</summary>
    Workspace,
}

/// <summary>How sure Delta is of a suggestion.</summary>
[JsonConverter(typeof(CamelCaseEnum<SuggestionConfidence>))]
public enum SuggestionConfidence
{
    /// <summary>The user said it, or it's plain from many things.</summary>
    High,

    /// <summary>Inferred: a guess.</summary>
    Medium,
}

/// <summary>What the user made of a suggestion.</summary>
[JsonConverter(typeof(CamelCaseEnum<SuggestionStatus>))]
public enum SuggestionStatus
{
    Pending,
    Kept,

    /// <summary>Auto-kept from direct user chat or actions (reversible with Undo).</summary>
    AutoKept,

    /// <summary>Kept, in the user's own words.</summary>
    Edited,

    TurnedDown,

    /// <summary>Kept, then deleted from the Notebook.</summary>
    Removed,

    /// <summary>Left waiting too long (<see cref="DeltaOptions.SuggestionDays"/>).</summary>
    Expired,

    /// <summary>A newer measurement of the same setting took its place.</summary>
    Replaced,
}

/// <summary>A suggestion as kept (<see cref="Suggestions"/>, every process's own): everything ever proposed, with its embedding.</summary>
[Logged("suggestion", "Suggestion", nameof(Text), Quiet = [nameof(Decided), nameof(ResultId)])]
public sealed class StoredSuggestion
{
    public long Id { get; set; }

    public SuggestionKind Kind { get; set; }

    public required string Text { get; set; }

    public string Why { get; set; } = "";

    public SuggestionSource Source { get; set; }

    public SuggestionConfidence Confidence { get; set; } = SuggestionConfidence.Medium;

    public DateTimeOffset Created { get; set; }

    public SuggestionStatus Status { get; set; }

    public DateTimeOffset? Decided { get; set; }

    /// <summary>The About you fact, lesson or routine it became.</summary>
    public long? ResultId { get; set; }

    /// <summary>Its embedding (<see cref="MemoryIndex.ToBytes"/>), for spotting the same thing proposed again; none if never embedded.</summary>
    public byte[]? Embedding { get; set; }

    /// <summary>For tuning: the <see cref="Tuning"/> key it changes; for a routine, <c>routine:</c> and the habit's pattern key.</summary>
    public string? Setting { get; set; }

    /// <summary>For tuning: the value it sets; for a routine, the routine (<see cref="Routine.Encode"/>).</summary>
    public string? Value { get; set; }

    /// <summary>For a detail: what it is, typed (kept as answered: in the user's words when they changed it).</summary>
    public DetailProposal? Detail { get; set; }

    public Suggestion ToSuggestion() => new(Id, Kind, Text, Why, Source, Confidence, Created, Status, Decided, ResultId, Setting, Value, Detail);
}

/// <summary>A standing instruction as kept (How I work).</summary>
[Logged("lesson", "Lesson", nameof(Text))]
public sealed class StoredLesson
{
    public long Id { get; set; }

    public required string Text { get; set; }

    public DateTimeOffset Created { get; set; }

    /// <summary>The suggestion of Delta's own the user kept, if it came from one.</summary>
    public long? SuggestionId { get; set; }

    /// <summary>The workspace's suggestion it was kept from (its global id), if it came from one.</summary>
    public string? SharedFrom { get; set; }

    public Lesson ToLesson() => new(Id, Text, Created, SuggestionId, SharedFrom);
}

/// <summary>One night's reflection: when, over what, and what came of it.</summary>
public sealed class ReflectionRun
{
    public long Id { get; set; }

    public DateTimeOffset Time { get; set; }

    /// <summary>What it read back to.</summary>
    public DateTimeOffset Since { get; set; }

    public int Proposed { get; set; }

    /// <summary>Candidates left out as already known, waiting or turned down.</summary>
    public int Duplicates { get; set; }

    public string Note { get; set; } = "";
}

/// <summary>One weekly memory/lesson/note curation pass: when, what changed, and audit details.</summary>
public sealed class CurationRun
{
    public long Id { get; set; }

    public DateTimeOffset Time { get; set; }

    public int FactsSuperseded { get; set; }

    public int LessonsProposed { get; set; }

    public int NotesRetired { get; set; }

    public int PersonNotesSuperseded { get; set; }

    public string Summary { get; set; } = "";

    public string DetailJson { get; set; } = "";
}

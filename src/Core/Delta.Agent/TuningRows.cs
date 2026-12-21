using System.Text.Json.Serialization;

namespace Delta.Agent;

/// <summary>Who changed a tunable setting.</summary>
[JsonConverter(typeof(CamelCaseEnum<TuningBy>))]
public enum TuningBy
{
    /// <summary>Delta, by itself within its limits; in a workspace, Delta's rules sent down to it.</summary>
    Delta,

    /// <summary>The user: kept a proposal, or undid a change.</summary>
    User,

    /// <summary>A Sealed workspace's own tuning, from its own corrections.</summary>
    Self,
}

/// <summary>What a change did.</summary>
[JsonConverter(typeof(CamelCaseEnum<TuningAction>))]
public enum TuningAction
{
    Set,

    /// <summary>Put back to what it was before the change before it.</summary>
    Undo,
}

/// <summary>What came of measuring a candidate value.</summary>
[JsonConverter(typeof(CamelCaseEnum<TrialOutcome>))]
public enum TrialOutcome
{
    /// <summary>Better: offered to the user.</summary>
    Offered,

    /// <summary>Better, but not offered: the same change is waiting, or was turned down lately.</summary>
    NotOffered,

    /// <summary>Better, and changed (a setting Delta may change itself, or a Sealed workspace's own).</summary>
    Applied,

    NotBetter,

    /// <summary>A nightly pass (key <see cref="Tuning.Run"/>), with what each check found.</summary>
    Done,
}

/// <summary>One change to a tunable setting (<see cref="Tuning"/>, every process's own).</summary>
[Logged("tuning", "Self-tuning", nameof(Key), Erasable = false)]
public sealed class StoredTuningChange
{
    public long Id { get; set; }

    /// <summary>The setting (<see cref="Tuning"/>'s keys).</summary>
    public required string Key { get; set; }

    public required string Value { get; set; }

    /// <summary>What it was before, so the change can be undone.</summary>
    public required string Previous { get; set; }

    public DateTimeOffset At { get; set; }

    public TuningBy By { get; set; }

    public TuningAction Action { get; set; }

    public string Why { get; set; } = "";

    /// <summary>The suggestion the user kept, when the change is one.</summary>
    public long? SuggestionId { get; set; }

    public TuningChange ToChange() => new(Id, Key, Value, Previous, At, By, Action, Why, SuggestionId);
}

/// <summary>One measurement of a candidate value, whether or not it led to a change (every process's own).</summary>
public sealed class TuningTrial
{
    public long Id { get; set; }

    public DateTimeOffset At { get; set; }

    /// <summary>The setting, or <see cref="Tuning.Run"/> for a nightly pass.</summary>
    public required string Key { get; set; }

    public string Candidate { get; set; } = "";

    public TrialOutcome Outcome { get; set; }

    public string Detail { get; set; } = "";

    /// <summary>How many of the user's corrections there were (so a trial isn't repeated until there are more).</summary>
    public int Labels { get; set; }
}

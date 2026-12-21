namespace Delta.Agent;

/// <summary>
/// A table whose every change goes in the change log (<see cref="StoredChange"/>): what the user or Delta decides, says or
/// edits, never bulk copies of other services' data (synced mail, bank transactions). The triggers that record it are made
/// from this and the model (<see cref="Data.ChangeTriggers"/>; docs/data.md, "The change log").
/// </summary>
/// <param name="kind">What it's called in the log and its pages: one camelCase word, as an item's kind.</param>
/// <param name="title">What the user reads ("Goal").</param>
/// <param name="name">The property that names one ("Title"): kept with each change, so a deleted item still has a name.</param>
[AttributeUsage(AttributeTargets.Class)]
public sealed class LoggedAttribute(string kind, string title, string name) : Attribute
{
    public string Kind { get; } = kind;

    public string Title { get; } = title;

    public string Name { get; } = name;

    /// <summary>The kind it's part of (a milestone's goal), whose history shows it too; with <see cref="ParentId"/>, the property that says which.</summary>
    public string? Parent { get; init; }

    public string? ParentId { get; init; }

    /// <summary>
    /// Properties that change on their own (counters, "last seen"): a change to only these isn't one the log keeps. They're
    /// still in what's kept of a change to the others, so putting it back puts these back too.
    /// </summary>
    public string[] Quiet { get; init; } = [];

    /// <summary>Properties the log never holds (a token's hash; a whole transcript).</summary>
    public string[] Omit { get; init; } = [];

    /// <summary>The property that says whose it is (<see cref="Compartments.Label"/>): what's withheld there is withheld from the log.</summary>
    public string? Label { get; init; }

    /// <summary>Why a change to one can't be put back from the log; null when it can.</summary>
    public string? Fixed { get; init; }

    /// <summary>Why a deleted one can't be brought back (its file went with it); null when it can.</summary>
    public string? DeletedForGood { get; init; }

    /// <summary>What isn't brought back with a deleted one, for the page to say.</summary>
    public string? NotRestored { get; init; }

    /// <summary>Whether the user may erase one with its history. Not a record of who had access, nor the one row that says who they are.</summary>
    public bool Erasable { get; init; } = true;
}

namespace Delta.Agent;

/// <summary>A correction from another workspace, as <see cref="SelfTuning"/> tunes on it: whose it is, and its own id there.</summary>
public sealed record SharedLabel(string Owner, LoopLabel Label, float[]? Vector);

/// <summary>
/// The corrections of the Open workspaces, for Delta to tune on with its own (docs/orchestrator.md, "Learning": Open
/// workspaces learn together). A correction's source stays in its workspace, so a draft of the rules is judged there.
/// </summary>
public interface ISharedLearning
{
    /// <summary>Every Open workspace's corrections that it could send now.</summary>
    Task<IReadOnlyList<SharedLabel>> LabelsAsync(CancellationToken ct);

    /// <summary>
    /// Each of <paramref name="loopIds"/> (<paramref name="owner"/>'s own) judged as that workspace meets it, once with each
    /// of <paramref name="guidance"/>: whether it's the user's item; null where it couldn't be judged. Missing when the
    /// workspace couldn't be asked.
    /// </summary>
    Task<IReadOnlyDictionary<long, bool?[]>> JudgeAsync(string owner, IReadOnlyList<long> loopIds, IReadOnlyList<string> guidance, CancellationToken ct);
}

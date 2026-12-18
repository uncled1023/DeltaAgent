namespace Delta.Agent.Compartments;

/// <summary>
/// Which compartment owns each source this process reads: a mail account, a calendar, texts, notes, Monarch, the home
/// (docs/orchestrator.md). In a workspace's process everything is that workspace's. In Delta, until every source has moved
/// into a workspace, a mail account or calendar can name the workspace it belongs to (<see cref="MailAccountOptions.Workspace"/>,
/// <see cref="DeltaOptions.CalendarWorkspaces"/>); the rest is <see cref="DeltaOptions.Compartment"/>.
/// </summary>
public sealed class Owners(DeltaOptions options)
{
    public const string Personal = "personal";

    /// <summary>Delta's own compartment once it runs no engine: what it finds by joining the workspaces is its own.</summary>
    public const string Delta = "delta";

    /// <summary>Owners reads only the options, so any class with them can ask.</summary>
    public static Owners For(DeltaOptions options) => new(options);

    /// <summary>
    /// This process's own compartment. Delta without an engine holds no workspace's data: its own is <see cref="Delta"/>, and
    /// Personal is a workspace like the others.
    /// </summary>
    public string Self => options.Engine ? Normal(options.Compartment) : Delta;

    public string OfAccount(string? account) =>
        options.MailAccounts.FirstOrDefault(a => string.Equals(a.Name, account, StringComparison.OrdinalIgnoreCase))?.Workspace is { Length: > 0 } w
            ? Normal(w) : Self;

    public string OfCalendar(string? entity) =>
        entity is not null && options.CalendarWorkspaces.TryGetValue(entity, out var w) && !string.IsNullOrWhiteSpace(w) ? Normal(w) : Self;

    /// <summary>An item's owner from where it came from: mail by its account, everything else is this process's own.</summary>
    public string OfSource(LoopSource source, string? account) =>
        source is LoopSource.Email or LoopSource.EmailSent or LoopSource.Meeting && !string.IsNullOrEmpty(account) ? OfAccount(account) : Self;

    /// <summary>A booking's owner: one read from mail (an email, a meeting's notes) is its account's.</summary>
    public string OfSource(BookingSource source, string? account) =>
        OfSource(source switch { BookingSource.Email => LoopSource.Email, BookingSource.Meeting => LoopSource.Meeting, _ => LoopSource.Manual }, account);

    public Label Account(string? account) => Label.Of(OfAccount(account));

    public Label Calendar(string? entity) => Label.Of(OfCalendar(entity));

    public Label Source(LoopSource source, string? account) => Label.Of(OfSource(source, account));

    /// <summary>
    /// Everything this process reads itself: the label for material gathered across its sources (a digest, the day's facts).
    /// It may claim more than a given digest holds, never less. In Delta's process it includes what the picture holds from
    /// the other workspaces (their structure, and content they may send), since checks and insights are made from it.
    /// </summary>
    public Label All => Label.Of(Held) | (options.PictureLabel?.Invoke() ?? Label.None);

    /// <summary>This process's own compartment, as a label.</summary>
    public Label Own => Label.Of(Self);

    /// <summary>Every compartment whose sources this process reads itself, in plain: its own, and any a mailbox or calendar names.</summary>
    public IReadOnlySet<string> Held =>
        new[] { Self }
            .Concat(options.MailAccounts.Select(a => a.Workspace).Where(w => !string.IsNullOrWhiteSpace(w)).Select(w => Normal(w!)))
            .Concat(options.CalendarWorkspaces.Values.Where(w => !string.IsNullOrWhiteSpace(w)).Select(Normal))
            .ToHashSet(StringComparer.Ordinal);

    private static string Normal(string name) => string.IsNullOrWhiteSpace(name) ? Personal : name.Trim().ToLowerInvariant();
}

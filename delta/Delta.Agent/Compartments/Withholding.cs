namespace Delta.Agent.Compartments;

/// <summary>
/// What Delta keeps of its conversations and findings, kept to what its model may see now (docs/orchestrator.md,
/// "Enforcement"). Every stored item carries the label of what it was made from: a chat turn the label its prompt was
/// checked with and of what it was given from earlier, a packaged topic its messages', a finding everything Delta's model
/// could see when it was made. When a workspace that was Open turns Sealed, what was made while its content reached Delta's
/// model no longer may: before anything is read back for a prompt, it's redacted where it's kept (a message or topic keeps
/// its place, with fixed words instead of its text), or deleted when it's nothing but that (a fact taken from such a topic).
/// So nothing made in the Open time reaches a prompt again, and it isn't left in the clear on Delta's disk either.
/// </summary>
/// <param name="clearance">What Delta's model may see now (<see cref="ModelGate.Model"/>).</param>
/// <param name="everything">
/// The label of everything Delta's model may see now (its own data, what it holds, the picture's content from the Open
/// workspaces): what an item that came without a label is given, rows from before labels were kept included.
/// </param>
public sealed class Withholding(Func<Clearance> clearance, Func<Label> everything)
{
    /// <summary>The fixed words a withheld message, topic or finding keeps instead of its text.</summary>
    public const string Words = "(Withheld: made while a workspace that's Sealed now was Open.)";

    /// <summary>The label of everything Delta's model may see now.</summary>
    public Label Everything() => everything();

    /// <summary>What Delta's model may see now.</summary>
    public Clearance Clearance() => clearance();

    /// <summary>The key of <see cref="Clearance"/>: when it's the same as at the last sweep, there's nothing new to withhold.</summary>
    public static string Key(Clearance c) => string.Join(",", c.Allowed.Order(StringComparer.Ordinal));

    /// <summary>A label as it's kept (its parts, comma-separated).</summary>
    public static string Store(Label label) => string.Join(",", label.Parts);

    /// <summary>A label as it was kept; null (kept before labels were) is null.</summary>
    public static Label? Parse(string? kept) => kept is null ? null : Label.Of(kept.Split(',', StringSplitOptions.RemoveEmptyEntries));
}

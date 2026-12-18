using System.Collections.Immutable;

namespace Delta.Agent.Compartments;

/// <summary>
/// Where a value came from: the set of compartments whose information it carries (docs/orchestrator.md, "Labels").
/// A part is a compartment ("personal", "hgc", "work", "delta" for Delta's own data such as About you), or a
/// compartment's released form ("work:cleaned", "work:structure"): what a Sealed workspace let out. Text written by
/// the code itself (instructions, schemas) carries no parts.
/// </summary>
public sealed class Label : IEquatable<Label>
{
    private readonly ImmutableSortedSet<string> _parts;

    private Label(ImmutableSortedSet<string> parts) => _parts = parts;

    /// <summary>No compartment's information: the code's own words.</summary>
    public static readonly Label None = new(ImmutableSortedSet<string>.Empty.WithComparer(StringComparer.Ordinal));

    /// <summary>Delta's own compartment: the conversation, About you, How I work, the user's name.</summary>
    public const string DeltaPart = "delta";

    public static readonly Label Delta = Of(DeltaPart);

    /// <summary>Parts of Delta's own compartment that a workspace may be let in on, one by one.</summary>
    public static readonly Label UserName = Of("delta:name");
    public static readonly Label Lessons = Of("delta:lessons");
    public static readonly Label AboutYou = Of("delta:about");
    public static readonly Label Directory = Of("delta:directory");

    /// <summary>The house as a guest may know it (<see cref="GuestHouse"/>: its lights, its weather), and what a guest said.</summary>
    public static readonly Label House = Of("delta:house");
    public static readonly Label GuestWords = Of("delta:guest");

    /// <summary>Released forms a Sealed compartment can let out.</summary>
    public const string Cleaned = "cleaned";
    public const string Structure = "structure";

    public static Label Of(params string[] parts) => Of((IEnumerable<string>)parts);

    public static Label Of(IEnumerable<string> parts)
    {
        var set = ImmutableSortedSet.CreateBuilder<string>(StringComparer.Ordinal);
        foreach (var p in parts)
        {
            if (!string.IsNullOrWhiteSpace(p))
            {
                set.Add(Normal(p));
            }
        }
        return set.Count == 0 ? None : new Label(set.ToImmutable());
    }

    /// <summary>What a compartment released in the given form ("work" + "cleaned" = "work:cleaned").</summary>
    public static Label Released(string compartment, string form) => Of($"{Normal(compartment)}:{form}");

    public IReadOnlySet<string> Parts => _parts;

    public bool IsNone => _parts.Count == 0;

    /// <summary>The compartments behind this label, whether in full or released ("work:cleaned" is from "work").</summary>
    public IEnumerable<string> Compartments => _parts.Select(p => p.Split(':')[0]).Distinct(StringComparer.Ordinal);

    /// <summary>A value worked out from both carries both labels.</summary>
    public Label Union(Label other) =>
        other.IsNone ? this : IsNone ? other : new Label(_parts.Union(other._parts));

    public static Label operator |(Label a, Label b) => a.Union(b);

    public static Label Union(IEnumerable<Label> labels) => labels.Aggregate(None, (a, b) => a | b);

    public bool Equals(Label? other) => other is not null && _parts.SetEquals(other._parts);

    public override bool Equals(object? obj) => obj is Label l && Equals(l);

    public override int GetHashCode() => _parts.Aggregate(17, (h, p) => h * 31 + StringComparer.Ordinal.GetHashCode(p));

    public override string ToString() => IsNone ? "{}" : "{" + string.Join(", ", _parts) + "}";

    private static string Normal(string part) => part.Trim().ToLowerInvariant();
}

/// <summary>A value and where it came from.</summary>
public readonly record struct Labelled<T>(T Value, Label Label)
{
    public Labelled<TOut> Map<TOut>(Func<T, TOut> map) => new(map(Value), Label);

    public override string ToString() => $"{Value} {Label}";
}

public static class Labelled
{
    public static Labelled<T> From<T>(Label label, T value) => new(value, label);

    /// <summary>The code's own text (instructions, formats): no compartment's information.</summary>
    public static Labelled<string> Code(string text) => new(text, Label.None);
}

/// <summary>
/// What a place may see: a model on a given account, a workspace, the watch. A label is cleared when every part is
/// allowed. A compartment allowed in full also clears its released forms ("work" clears "work:cleaned").
/// </summary>
public sealed class Clearance
{
    private readonly HashSet<string> _allowed;

    public Clearance(string name, IEnumerable<string> allowed)
    {
        Name = name;
        _allowed = new HashSet<string>(allowed.Select(a => a.Trim().ToLowerInvariant()), StringComparer.Ordinal);
    }

    /// <summary>Who this is, for messages and the log ("Delta's model", "hgc's model").</summary>
    public string Name { get; }

    public IReadOnlySet<string> Allowed => _allowed;

    public bool Allows(Label label) => label.Parts.All(Allows);

    public bool Allows(string part) =>
        _allowed.Contains(part) || (part.IndexOf(':') is > 0 and var i && _allowed.Contains(part[..i]));

    /// <summary>The parts of a label this place may not see.</summary>
    public IEnumerable<string> Refused(Label label) => label.Parts.Where(p => !Allows(p));

    public override string ToString() => $"{Name} [{string.Join(", ", _allowed.Order(StringComparer.Ordinal))}]";
}

/// <summary>A prompt part reached a model not cleared to see it. Nothing is sent, and nothing is trimmed to make it fit.</summary>
public sealed class NotClearedException(Clearance clearance, Label label, string job)
    : InvalidOperationException($"{job}: {clearance.Name} may not see {string.Join(", ", clearance.Refused(label))} (prompt is {label}).")
{
    public Clearance Clearance { get; } = clearance;
    public Label PromptLabel { get; } = label;
    public string Job { get; } = job;
}

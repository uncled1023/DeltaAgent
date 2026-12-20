namespace Delta.Agent.Compartments;

/// <summary>
/// Text for a model, built from labelled parts. Its label is the union of its parts', and it's what the gate checks
/// (<see cref="ModelGate"/>). There is no way to add text without saying where it came from: the code's own words go in
/// with <see cref="Code"/>, anything else with its label.
/// </summary>
public sealed class Prompt
{
    private readonly List<Labelled<string>> _parts = [];

    public static Prompt Code(string text) => new Prompt().Add(Label.None, text);

    public static Prompt Of(Label label, string text) => new Prompt().Add(label, text);

    public static Prompt Of(Labelled<string> text) => new Prompt().Add(text);

    public Prompt Add(Label label, string? text)
    {
        if (!string.IsNullOrEmpty(text))
        {
            _parts.Add(new Labelled<string>(text, label));
        }
        return this;
    }

    public Prompt Add(Labelled<string> text) => Add(text.Label, text.Value);

    public Prompt Add(Prompt other)
    {
        _parts.AddRange(other._parts);
        return this;
    }

    /// <summary>The code's own words.</summary>
    public Prompt AddCode(string text) => Add(Label.None, text);

    public Prompt Line(Label label, string? text) => Add(label, (text ?? "") + "\n");

    public IReadOnlyList<Labelled<string>> Parts => _parts;

    public Label Label => Label.Union(_parts.Select(p => p.Label));

    public string Text => string.Concat(_parts.Select(p => p.Value));

    public bool IsEmpty => _parts.Count == 0;

    public override string ToString() => Text;
}

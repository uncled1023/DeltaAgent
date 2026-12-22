using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Delta.Phone.Assistant;

/// <summary>A stretch of a change to a text.</summary>
public enum Kept
{
    Same,
    Gone,
    Added,
}

/// <summary>
/// What the Notebook's desks and people screens work out for themselves, apart from drawing: which desks are shown and what each
/// says, a brief's change word by word, and how someone's style is edited. The same rules as the website's desks.js, diff.js and
/// person.js.
/// </summary>
public static partial class NotebookForm
{
    /// <summary>Words kept on each side of a change; and the most compared (past that, the new text is shown whole).</summary>
    private const int Around = 12;
    private const int Most = 3000;

    /// <summary>How they're related, offered while adding; anything else can be typed.</summary>
    public static readonly string[] Relations =
    [
        "spouse of", "partner of", "parent of", "child of", "sibling of", "grandparent of", "grandchild of", "relative of", "friend of", "neighbor of",
        "manager of", "reports to", "works with", "board member with",
    ];

    /// <summary>How someone communicates: the field, what it's called, an example, the longest it is.</summary>
    public static readonly (string Key, string Title, string Hint, int Max)[] Style =
    [
        ("warmth", "Tone", "Warm and joking, brief and formal…", 200),
        ("typicalResponseNorm", "How they answer", "Quick by text, a day or two by email…", 200),
        ("preferredChannel", "Best way to reach them", "Text, email, call", 60),
        ("sensitiveTopics", "Careful with", "What not to bring up", 250),
        ("workingHabits", "When they work", "Off on Fridays, early riser…", 250),
    ];

    // ---- desks ------------------------------------------------------------------------------------------------------

    /// <summary>The desks that run, by name and then place.</summary>
    public static List<Placed> On(IEnumerable<Placed> places) =>
        [.. ActionForm.All(places, "desks").Where(d => (bool?)d.Item["on"] == true).OrderBy(d => (string?)d.Item["title"], StringComparer.CurrentCulture)
            .ThenBy(d => ActionForm.PlaceName(d.Place), StringComparer.CurrentCulture)];

    /// <summary>The desks that don't run somewhere: "Finance desk: off in HGC".</summary>
    public static List<string> Off(IEnumerable<Placed> places) =>
        [.. ActionForm.All(places, "desks").Where(d => (bool?)d.Item["on"] != true).GroupBy(d => (string?)d.Item["title"] ?? "")
            .Select(g => $"{g.Key}: off in {string.Join(", ", g.Select(d => ActionForm.PlaceName(d.Place)))}")];

    /// <summary>How many changes to a brief wait for an answer.</summary>
    public static int Waiting(IEnumerable<Placed> places) => ActionForm.All(places, "desks").Count(d => d.Item["proposal"] is JsonObject);

    /// <summary>"Personal · every day at 7:20 AM · last looked Dec 21, 7:20 AM".</summary>
    public static string Says(Placed desk) => string.Join(" · ", new[]
    {
        ActionForm.PlaceName(desk.Place),
        TimeOnly.TryParseExact((string?)desk.Item["time"], "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
            ? $"every day at {at.ToString("h:mm tt", CultureInfo.CurrentCulture)}" : null,
        ActionForm.Time(desk.Item["lastRun"]) is { } last ? $"last looked {last.LocalDateTime.ToString("MMM d, h:mm tt", CultureInfo.CurrentCulture)}" : "hasn't looked yet",
    }.OfType<string>());

    /// <summary>What a look for a better brief came to, without the desk's name in front ("Nothing to go on yet…").</summary>
    public static string Report(JsonNode? report)
    {
        var lines = (report as JsonArray ?? []).Select(l => DeskPrefix().Replace((string?)l ?? "", "")).Where(l => l.Length > 0).Select(ActionForm.Capital);
        return string.Join("\n", lines.Select(l => l.EndsWith('.') ? l : $"{l}."));
    }

    // ---- a text's change ----------------------------------------------------------------------------------------------

    /// <summary>Text whose lines were wrapped by hand, as it reads: a line's end stays only before a new paragraph or a point in a list.</summary>
    public static string Flowing(string? text) => Wrapped().Replace((text ?? "").ReplaceLineEndings("\n").Trim(), "$1 ");

    /// <summary>What changed between two texts, word by word.</summary>
    public static List<(Kept How, List<string> Words)> Compare(string? before, string? after)
    {
        var (a, b) = (Split(before), Split(after));
        if (a.Count > Most || b.Count > Most)
        {
            return [(Kept.Added, b)];
        }
        var longest = new ushort[a.Count + 1, b.Count + 1];
        for (var i = a.Count - 1; i >= 0; i--)
        {
            for (var j = b.Count - 1; j >= 0; j--)
            {
                longest[i, j] = a[i] == b[j] ? (ushort)(longest[i + 1, j + 1] + 1) : Math.Max(longest[i + 1, j], longest[i, j + 1]);
            }
        }
        var runs = new List<(Kept How, List<string> Words)>();
        void Put(Kept how, string word)
        {
            if (runs.Count == 0 || runs[^1].How != how)
            {
                runs.Add((how, []));
            }
            runs[^1].Words.Add(word);
        }
        for (int i = 0, j = 0; i < a.Count || j < b.Count;)
        {
            if (i < a.Count && j < b.Count && a[i] == b[j])
            {
                Put(Kept.Same, a[i]);
                (i, j) = (i + 1, j + 1);
            }
            else if (j >= b.Count || (i < a.Count && longest[i + 1, j] >= longest[i, j + 1]))
            {
                Put(Kept.Gone, a[i++]);
            }
            else
            {
                Put(Kept.Added, b[j++]);
            }
        }
        return runs;
    }

    /// <summary>The change as it's read: long stretches that stay the same are left out ("…"), unless <paramref name="whole"/>.</summary>
    public static List<(Kept How, string Text)> Changes(string? before, string? after, bool whole = false)
    {
        var runs = Compare(before, after);
        var shown = new List<(Kept, string)>();
        for (var n = 0; n < runs.Count; n++)
        {
            var (how, words) = runs[n];
            var (first, last) = (n == 0 ? 0 : Around, n == runs.Count - 1 ? 0 : Around);
            if (how != Kept.Same || whole || words.Count <= first + last + 6)
            {
                shown.Add((how, Join(words) + " "));
                continue;
            }
            shown.Add((how, (first > 0 ? Join(words.Take(first)) + " " : "") + "… " + (last > 0 ? Join(words.TakeLast(last)) + " " : "")));
        }
        return shown;
    }

    private static List<string> Split(string? text) =>
        [.. Words().Matches(Flowing(text)).Select(m => m.Value[0] != '\n' ? m.Value : m.Length > 1 ? "\n\n" : "\n")];

    private static string Join(IEnumerable<string> words)
    {
        var text = new StringBuilder();
        foreach (var word in words)
        {
            if (text.Length > 0 && word[0] != '\n' && text[^1] != '\n')
            {
                text.Append(' ');
            }
            text.Append(word);
        }
        return text.ToString();
    }

    // ---- people -------------------------------------------------------------------------------------------------------

    /// <summary>Their relations that wait for an answer, and the ones kept.</summary>
    public static (List<JsonObject> Asked, List<JsonObject> Kept) RelationsOf(JsonObject person)
    {
        var all = GoalForm.Items(person["relations"]);
        return ([.. all.Where(r => (string?)r["status"] == "pending")], [.. all.Where(r => (string?)r["status"] == "kept")]);
    }

    /// <summary>What an edit to one field of a style sends: null when nothing changed.</summary>
    public static JsonObject? StyleEdit(string key, string was, string? typed) => (typed?.Trim() ?? "") is var now && now != was ? new JsonObject { [key] = now } : null;

    /// <summary>Gives a field back to Delta: its text stays until Delta notices something.</summary>
    public static JsonObject Release(string key) => new() { ["release"] = new JsonArray(key) };

    [GeneratedRegex(@"([^\n])\n(?!\s*(?:\n|[-*•]\s|\d+[.)]\s))[ \t]*")]
    private static partial Regex Wrapped();

    [GeneratedRegex(@"\n+|\S+")]
    private static partial Regex Words();

    [GeneratedRegex(@"^Specialist brief \([^)]*\): ")]
    private static partial Regex DeskPrefix();
}

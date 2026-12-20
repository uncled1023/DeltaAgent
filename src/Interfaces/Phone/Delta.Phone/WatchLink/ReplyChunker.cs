using System.Text;
using System.Text.RegularExpressions;

namespace Delta.Phone.WatchLink;

/// <summary>
/// Splits a reply into watch-sized parts, preferring sentence boundaries, so
/// each Connect IQ message stays small. The watch shows one part at a time and
/// asks for the next with "Tell me more".
/// </summary>
public static partial class ReplyChunker
{
    public const int DefaultMaxChars = 280;

    public static IReadOnlyList<string> Split(string text, int maxChars = DefaultMaxChars)
    {
        text = Clean(text);
        if (text.Length == 0)
        {
            return ["(no answer)"];
        }
        if (text.Length <= maxChars)
        {
            return [text];
        }

        var parts = new List<string>();
        var current = new StringBuilder();
        foreach (var sentence in SentenceRegex().Split(text).Where(s => s.Length > 0))
        {
            foreach (var piece in SplitLong(sentence, maxChars))
            {
                if (current.Length > 0 && current.Length + 1 + piece.Length > maxChars)
                {
                    parts.Add(current.ToString());
                    current.Clear();
                }
                if (current.Length > 0)
                {
                    current.Append(' ');
                }
                current.Append(piece);
            }
        }
        if (current.Length > 0)
        {
            parts.Add(current.ToString());
        }
        return parts;
    }

    /// <summary>The reply without markdown, bullets or emoji (for the watch and for speech).</summary>
    public static string ToPlainText(string text) => Clean(text);

    /// <summary>
    /// Whether the reply ends by asking you something ("Which one do you mean?"), so a spoken turn
    /// should listen for the answer. Only the last sentence counts: a question earlier in the reply
    /// that it went on to answer doesn't.
    /// </summary>
    public static bool EndsWithQuestion(string text) =>
        Clean(text).TrimEnd().TrimEnd('"', '”', '’', '\'', ')', ']', '*', '_', ' ').EndsWith('?');

    // Markdown and emoji don't render on the watch fonts; keep plain text.
    private static string Clean(string text)
    {
        text = MarkdownRegex().Replace(text, string.Empty);
        text = BulletRegex().Replace(text, string.Empty);
        text = new string(text.Where(c => !char.IsSurrogate(c)).ToArray());
        // Turn line breaks (list items, paragraphs) into sentence breaks.
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        text = string.Join(" ", lines.Select(l => l.Length > 0 && ".!?:;,".Contains(l[^1]) ? l : l + "."));
        return WhitespaceRegex().Replace(text, " ").Trim();
    }

    private static IEnumerable<string> SplitLong(string sentence, int maxChars)
    {
        if (sentence.Length <= maxChars)
        {
            yield return sentence;
            yield break;
        }
        var line = new StringBuilder();
        var words = sentence.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(w => w.Chunk(maxChars).Select(c => new string(c)));
        foreach (var word in words)
        {
            if (line.Length > 0 && line.Length + 1 + word.Length > maxChars)
            {
                yield return line.ToString();
                line.Clear();
            }
            if (line.Length > 0)
            {
                line.Append(' ');
            }
            line.Append(word);
        }
        if (line.Length > 0)
        {
            yield return line.ToString();
        }
    }

    [GeneratedRegex(@"(?<=[.!?])\s+")]
    private static partial Regex SentenceRegex();

    [GeneratedRegex(@"[*_`#>]+")]
    private static partial Regex MarkdownRegex();

    [GeneratedRegex(@"(?m)^\s*([-•]|\d+\.)\s+")]
    private static partial Regex BulletRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}

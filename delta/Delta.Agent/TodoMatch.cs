using System.Text;

namespace Delta.Agent;

/// <summary>
/// Finds the list item the user means by what they said ("the cheese and crackers" → "Cheese & crackers"), for checking
/// items off. The same text, ignoring case, punctuation, "&amp;"/"and" and a leading "the"/"a"/"some", wins; otherwise the
/// one item that contains what was said or is contained in it, whole words only ("milk" finds "Oat milk", never "Milkshake
/// mix"). Two candidates and it's not a match: the user is asked rather than the wrong thing checked off.
/// </summary>
public static class TodoMatch
{
    public static int? Find(string said, IReadOnlyList<string> items)
    {
        var want = Normalize(said);
        if (want.Length == 0)
        {
            return null;
        }
        var normalized = items.Select(Normalize).ToList();
        var exact = normalized.IndexOf(want);
        if (exact >= 0)
        {
            return exact;
        }
        var partial = normalized.Select((n, index) => (n, index))
            .Where(x => x.n.Length > 0 && (ContainsWords(x.n, want) || ContainsWords(want, x.n)))
            .Select(x => x.index)
            .ToList();
        return partial.Count == 1 ? partial[0] : null;
    }

    private static bool ContainsWords(string text, string part) => $" {text} ".Contains($" {part} ", StringComparison.Ordinal);

    /// <summary>Lower case, "&amp;" as "and", letters and digits only (one space between words), no leading article.</summary>
    public static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text.Replace("&", " and ").ToLowerInvariant())
        {
            sb.Append(char.IsLetterOrDigit(c) ? c : ' ');
        }
        var words = sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (words.Count > 1 && words[0] is "the" or "a" or "an" or "some")
        {
            words.RemoveAt(0);
        }
        return string.Join(' ', words);
    }
}

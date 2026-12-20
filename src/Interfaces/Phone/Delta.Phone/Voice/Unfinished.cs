namespace Delta.Phone.Voice;

/// <summary>
/// Whether a transcript stops mid-sentence: the speaker paused to think ("If we drive past a pharmacy this weekend after
/// the…") and the recognizer took the pause for the end. Only words a request can't end on count ("the", "and", "um"), not
/// ones it often does ("on" in "turn it on", "up", "out", "about"). A preposition ends many questions ("what's it set
/// to?"), so it counts only outside a question. Punctuation the recognizer added is believed: a comma means more is
/// coming, a full stop or question mark that it's done.
/// </summary>
public static class Unfinished
{
    // Articles and possessives (a thing is coming), joining words (more is coming), thinking out loud.
    private static readonly HashSet<string> Dangling = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "a", "an", "my", "your", "our", "their", "his", "her", "its", "some", "every",
        "and", "or", "but", "because", "if", "when", "while", "until", "unless", "whether", "plus",
        "um", "uh", "uhm", "umm", "er", "erm", "hmm",
    };

    // Prepositions a request seldom ends on, though a question may ("who's it from").
    private static readonly HashSet<string> Prepositions = new(StringComparer.OrdinalIgnoreCase)
    {
        "to", "of", "for", "with", "at", "from", "near", "into", "than",
    };

    private static readonly HashSet<string> QuestionWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "what", "what's", "whats", "who", "who's", "whos", "whom", "where", "where's", "wheres", "which", "how", "how's", "hows",
    };

    public static bool Sounds(string? text)
    {
        var words = (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            return false;
        }
        var raw = words[^1];
        if (raw.EndsWith(',') || raw.EndsWith(';') || raw.EndsWith(':'))
        {
            return true;
        }
        if (raw.EndsWith('.') || raw.EndsWith('?') || raw.EndsWith('!'))
        {
            return false;
        }
        var last = raw.Trim('"', '\'');
        if (last.Equals("then", StringComparison.OrdinalIgnoreCase))
        {
            return words.Length >= 2 && words[^2].Equals("and", StringComparison.OrdinalIgnoreCase);  // "and then", not "what happens then"
        }
        return Dangling.Contains(last) || (Prepositions.Contains(last) && !QuestionWords.Contains(words[0].Trim('"', '\'', ',')));
    }

    /// <summary>What was said before the pause and what came after, as one request.</summary>
    public static string Join(string before, string after) =>
        before.Length == 0 ? after : after.Length == 0 ? before : $"{before} {after}";
}

using System.Text.RegularExpressions;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>A user phrase learned from <c>tool_search_tool_bm25</c> discoveries (<see cref="LocalDb.LearnedToolPhrases"/>).</summary>
[PrimaryKey(nameof(Phrase), nameof(ToolName))]
[Logged("toolPhrase", "Learned phrase", nameof(Phrase), Quiet = [nameof(Hits), nameof(LastSeen)])]
public sealed class LearnedToolPhrase
{
    public required string Phrase { get; set; }

    public required string ToolName { get; set; }

    public int Hits { get; set; }

    public DateTimeOffset LastSeen { get; set; }
}

/// <summary>
/// Learned <see cref="ToolCatalog"/> preload vocabulary: whenever Claude has to search for a deferred tool via
/// <c>tool_search_tool_bm25</c> and then calls it, Delta extracts normalized keywords and bigrams from the user's request.
/// Once a phrase maps to a tool <see cref="MinHitsToPreload"/> or more times, <see cref="ToolCatalog.Wanted"/> preloads
/// that tool up front—saving an extra search round-trip and preventing fast models from guessing from stale memory.
/// </summary>
public sealed partial class ToolVocabulary(DeltaOptions options)
{
    public const int MinHitsToPreload = 2;
    private const int MaxPhrasesPerTurn = 6;

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "are", "as", "at", "be", "been", "being", "but", "by", "can", "could", "delta", "did", "do", "does",
        "doing", "done", "for", "from", "get", "got", "had", "has", "have", "hey", "hi", "hello", "how", "i", "if", "in", "into",
        "is", "it", "its", "just", "let", "like", "me", "more", "my", "need", "no", "not", "now", "of", "off", "on", "one", "or",
        "our", "out", "please", "put", "see", "check", "show", "so", "some", "tell", "than", "that", "the", "their", "them",
        "then", "there", "these", "they", "this", "to", "today", "tomorrow", "too", "up", "us", "was", "we", "were", "what",
        "whats", "when", "where", "which", "who", "why", "will", "with", "would", "you", "your", "about", "anything", "something",
    };

    private readonly Lock _cacheLock = new();
    private List<LearnedToolPhrase>? _cache;

    /// <summary>Extracts normalized content keywords (len &gt;= 4) and adjacent content bigrams from a user utterance.</summary>
    public static List<string> ExtractPhrases(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }
        var tokens = TokenPattern().Matches(text.ToLowerInvariant())
            .Select(m => m.Value)
            .Where(t => t.Length >= 3 && !StopWords.Contains(t) && !t.All(char.IsDigit))
            .ToList();
        if (tokens.Count == 0)
        {
            return [];
        }

        var phrases = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string phrase)
        {
            if (phrases.Count < MaxPhrasesPerTurn && seen.Add(phrase))
            {
                phrases.Add(phrase);
            }
        }

        // Prefer specific adjacent bigrams first, then distinctive unigrams (length >= 4).
        for (var i = 0; i < tokens.Count - 1; i++)
        {
            if (tokens[i] != tokens[i + 1])
            {
                Add($"{tokens[i]} {tokens[i + 1]}");
            }
        }
        foreach (var token in tokens.Where(t => t.Length >= 4))
        {
            Add(token);
        }
        return phrases;
    }

    /// <summary>Records phrases from <paramref name="userText"/> that led to discovering deferred <paramref name="toolName"/>.</summary>
    public int RecordDiscovery(string userText, string toolName, DateTimeOffset? at = null)
    {
        if (string.IsNullOrWhiteSpace(toolName) || ToolCatalog.UpFront(toolName))
        {
            return 0;
        }
        var phrases = ExtractPhrases(userText);
        if (phrases.Count == 0)
        {
            return 0;
        }
        var now = at ?? DateTimeOffset.Now;
        using var db = LocalDb.Open(options);
        foreach (var phrase in phrases)
        {
            var row = db.LearnedToolPhrases.Find(phrase, toolName);
            if (row is null)
            {
                db.LearnedToolPhrases.Add(new LearnedToolPhrase
                {
                    Phrase = phrase,
                    ToolName = toolName,
                    Hits = 1,
                    LastSeen = now,
                });
            }
            else
            {
                row.Hits++;
                row.LastSeen = now;
            }
        }
        db.SaveChanges();
        InvalidateCache();
        return phrases.Count;
    }

    /// <summary>Returns tools whose learned phrases (with at least <paramref name="minHits"/>) appear in <paramref name="text"/>.</summary>
    public HashSet<string> Match(string text, int minHits = MinHitsToPreload)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }
        var lower = text.ToLowerInvariant();
        foreach (var row in LoadCache())
        {
            if (row.Hits >= minHits && ContainsPhrase(lower, row.Phrase))
            {
                result.Add(row.ToolName);
            }
        }
        return result;
    }

    /// <summary>All learned phrases meeting <paramref name="minHits"/>, strongest first.</summary>
    public List<LearnedToolPhrase> All(int minHits = 1, int max = 200)
    {
        using var db = LocalDb.Open(options);
        return [.. db.LearnedToolPhrases.AsNoTracking()
            .Where(p => p.Hits >= minHits)
            .OrderByDescending(p => p.Hits)
            .ThenByDescending(p => p.LastSeen)
            .Take(max)];
    }

    /// <summary>Removes one learned phrase mapping.</summary>
    public bool Forget(string phrase, string toolName)
    {
        using var db = LocalDb.Open(options);
        var deleted = db.LearnedToolPhrases.Where(p => p.Phrase == phrase && p.ToolName == toolName).ExecuteDelete() > 0;
        if (deleted)
        {
            InvalidateCache();
        }
        return deleted;
    }

    private static bool ContainsPhrase(string lowerText, string phrase)
    {
        var idx = lowerText.IndexOf(phrase, StringComparison.Ordinal);
        while (idx >= 0)
        {
            var startOk = idx == 0 || !char.IsLetterOrDigit(lowerText[idx - 1]);
            var end = idx + phrase.Length;
            var endOk = end == lowerText.Length || !char.IsLetterOrDigit(lowerText[end]);
            if (startOk && endOk)
            {
                return true;
            }
            idx = lowerText.IndexOf(phrase, idx + 1, StringComparison.Ordinal);
        }
        return false;
    }

    private List<LearnedToolPhrase> LoadCache()
    {
        lock (_cacheLock)
        {
            if (_cache is not null)
            {
                return _cache;
            }
            using var db = LocalDb.Open(options);
            _cache = [.. db.LearnedToolPhrases.AsNoTracking().Where(p => p.Hits >= MinHitsToPreload)];
            return _cache;
        }
    }

    public void InvalidateCache()
    {
        lock (_cacheLock)
        {
            _cache = null;
        }
    }

    [GeneratedRegex(@"[a-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();
}

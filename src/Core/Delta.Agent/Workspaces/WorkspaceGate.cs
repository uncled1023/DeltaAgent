using System.Text.RegularExpressions;

namespace Delta.Workspaces;

/// <summary>
/// The last step of strict cleaning (docs/workspaces.md): code that lets through only what is known to be safe, whatever the
/// agent and the cleaner did before it. No addresses, links, phone numbers, ids, long numbers, amounts or quotes; every name
/// must be on the allowlist (coworkers, internal projects and tools) or a plain word; the length is capped. Anything else holds
/// the answer. Delta runs the structural part again on what it receives.
/// </summary>
public static partial class WorkspaceGate
{
    /// <summary>The most a label may be (crossing "labels").</summary>
    public const int LabelChars = 140;

    /// <summary>The most an answer may be (crossing "answers").</summary>
    public const int AnswerChars = 700;

    public static int MaxChars(string crossing) => crossing == "answers" ? AnswerChars : LabelChars;

    /// <summary>
    /// Why the text can't go to Delta's model as it is (empty: it may). <paramref name="known"/>: the words of the names this
    /// workspace's own data holds (<see cref="KnownWords"/>), held however they're written: a capital is what gives most names
    /// away, and the cleaner writes in lowercase ("acme corp").
    /// </summary>
    public static IReadOnlyList<string> Check(string text, WorkspaceSettings settings, string workspace, IReadOnlySet<string>? known = null)
    {
        var reasons = new List<string>(Structural(text));
        var max = MaxChars(settings.Crossing);
        if (text.Length > max)
        {
            reasons.Add($"longer than {max} characters");
        }
        var allowed = AllowedWords(settings.Names, workspace);
        var flagged = Names(text).Where(n => !allowed.Contains(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var name in flagged.Take(5))
        {
            reasons.Add($"\"{name}\" isn't on the list of names that may cross");
        }
        if (known is { Count: > 0 })
        {
            foreach (var name in KnownIn(text, known).Where(n => !allowed.Contains(n) && !flagged.Contains(n, StringComparer.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(5))
            {
                reasons.Add($"\"{name}\" is a name this workspace knows (in any case), and isn't on the list of names that may cross");
            }
        }
        return reasons;
    }

    /// <summary>
    /// The words of <paramref name="names"/> (people, organizations, mail domains) to hold in any case: each word of each name,
    /// but not the plain words a name can share with any sentence (the common words below, and the everyday words that are
    /// also first names: "will", "mark"), which only count capitalized, as any name does.
    /// </summary>
    public static IReadOnlySet<string> KnownWords(IEnumerable<string> names)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            foreach (Match word in Word().Matches(name ?? ""))
            {
                var w = word.Value.Trim('\'', '’', '-', '&');
                if (w.Length >= 2 && !Plain(w))
                {
                    set.Add(w);
                }
            }
        }
        return set;
    }

    /// <summary>The words of <paramref name="text"/> that are among <paramref name="known"/>, whatever their case.</summary>
    public static IEnumerable<string> KnownIn(string text, IReadOnlySet<string> known) =>
        Word().Matches(SealedRef().Replace(text, " ")).Select(m => m.Value.Trim('\'', '’', '-', '&'))
            .Where(w => w.Length >= 2 && known.Contains(w) && !Plain(w));

    /// <summary>A word any sentence may have, name or not.</summary>
    private static bool Plain(string word) =>
        Common.Contains(word.ToLowerInvariant()) || Always.Contains(word) || NotNames.Contains(word);

    /// <summary>What may never cross, names aside: addresses, links, phone numbers, ids, long numbers, amounts, quotes.</summary>
    public static IReadOnlyList<string> Structural(string text)
    {
        var reasons = new List<string>();
        if (Email().IsMatch(text))
        {
            reasons.Add("an email address");
        }
        if (Url().IsMatch(text))
        {
            reasons.Add("a link or web address");
        }
        if (Phone().IsMatch(text))
        {
            reasons.Add("a phone number");
        }
        if (LongNumber().IsMatch(text))
        {
            reasons.Add("a long number");
        }
        if (Id().IsMatch(text))
        {
            reasons.Add("an id or code");
        }
        if (Amount().IsMatch(text))
        {
            reasons.Add("an amount of money");
        }
        if (Quote().IsMatch(text))
        {
            reasons.Add("a quotation");
        }
        if (SealedRef().Matches(text).Count > 3)
        {
            reasons.Add("too many refs");
        }
        return reasons;
    }

    /// <summary>
    /// The words that need the allowlist: anything capitalized mid-sentence, and anything capitalized at a sentence's start
    /// that isn't a common word. Refs ([[work:T1]]) and times (2pm) aren't names.
    /// </summary>
    public static IEnumerable<string> Names(string text)
    {
        var clean = SealedRef().Replace(text, " ");
        foreach (Match sentence in Sentence().Matches(clean))
        {
            var first = true;
            foreach (Match word in Word().Matches(sentence.Value))
            {
                var w = word.Value.Trim('\'', '’');
                var startsSentence = first;
                first = false;
                if (w.Length == 0 || !w.Any(char.IsUpper))
                {
                    continue;
                }
                if (Always.Contains(w))
                {
                    continue;
                }
                if (startsSentence && w.Skip(1).All(c => !char.IsUpper(c)) && Common.Contains(w.ToLowerInvariant()))
                {
                    continue;
                }
                yield return w;
            }
        }
    }

    private static HashSet<string> AllowedWords(IEnumerable<string> names, string workspace)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { workspace, "Delta" };
        foreach (var name in names)
        {
            foreach (Match word in Word().Matches(name))
            {
                set.Add(word.Value.Trim('\'', '’'));
            }
        }
        return set;
    }

    /// <summary>Capitalized words that are never names: days, months, I, and the usual time and work abbreviations.</summary>
    private static readonly HashSet<string> Always = new(StringComparer.Ordinal)
    {
        "I", "I'm", "I've", "I'll", "I'd", "OK", "AM", "PM", "ETA", "EOD", "EOW", "FYI", "ASAP", "TBD", "PR", "PRs", "QA", "UI", "API", "UTC",
        "PT", "PST", "PDT", "MT", "CT", "ET", "Q1", "Q2", "Q3", "Q4", "H1", "H2", "OOO", "1:1", "1:1s",
        "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun",
        "January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December",
        "Jan", "Feb", "Mar", "Apr", "Jun", "Jul", "Aug", "Sep", "Sept", "Oct", "Nov", "Dec",
    };

    /// <summary>
    /// Words in names that say nothing on their own (company suffixes, everyday words that are also first names): held only
    /// when capitalized, like any name, never in lowercase.
    /// </summary>
    private static readonly HashSet<string> NotNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "inc", "corp", "corporation", "co", "company", "llc", "llp", "ltd", "limited", "plc", "gmbh", "ag", "sa", "group", "holdings",
        "partners", "associates", "international", "global", "services", "solutions", "systems", "technologies", "tech", "labs",
        "foundation", "association", "society", "club", "church", "school", "university", "college", "hospital", "clinic", "bank",
        "of", "the", "and", "for", "de", "la", "le", "van", "von", "der", "da", "di", "del", "dr", "mr", "mrs", "ms", "jr", "sr", "ii", "iii",
        "team", "office", "dept", "department", "hr", "it", "us", "me", "no", "reply", "noreply", "info", "support", "admin", "mail",
        // Everyday words that are also names: in lowercase they're the word far more often than the name.
        "will", "mark", "may", "bill", "grant", "chase", "frank", "rich", "rose", "max", "hope", "joy", "faith", "art", "guy", "ray",
        "long", "young", "little", "more", "love", "page", "park", "field", "cross", "gold", "stone", "wood", "lake", "hill", "hall",
        "king", "price", "small", "short", "strong", "swift", "summer", "dawn", "sky", "river", "miles", "white", "black", "brown",
        "green", "gray", "grey", "north", "south", "west", "east", "street", "new", "city", "state", "county", "home", "house",
    };

    /// <summary>Plain words a sentence may start with (capitalized only because they start it).</summary>
    private static readonly HashSet<string> Common = new(StringComparer.Ordinal)
    {
        "a", "about", "after", "again", "all", "almost", "already", "also", "an", "and", "another", "any", "anything", "are", "around", "as", "at",
        "back", "be", "because", "been", "before", "being", "best", "better", "both", "but", "by", "can", "could", "did", "do", "does", "done",
        "due", "during", "each", "early", "either", "else", "even", "every", "everything", "few", "first", "five", "for", "four", "from", "full",
        "go", "going", "good", "had", "half", "has", "have", "he", "her", "here", "his", "how", "however", "if", "in", "is", "it", "its", "just",
        "last", "late", "later", "least", "less", "let", "like", "likely", "little", "lots", "many", "may", "maybe", "meanwhile", "might", "more",
        "most", "much", "must", "my", "need", "needs", "neither", "never", "new", "next", "nine", "no", "none", "nor", "not", "nothing", "now",
        "of", "off", "on", "once", "one", "only", "or", "other", "others", "otherwise", "our", "out", "over", "overall", "past", "perhaps", "please",
        "plus", "probably", "rather", "recently", "right", "same", "second", "seven", "several", "she", "should", "since", "six", "so", "some",
        "someone", "something", "sometimes", "soon", "still", "such", "ten", "than", "thanks", "that", "the", "their", "them", "then", "there",
        "these", "they", "third", "this", "those", "three", "through", "to", "today", "together", "tomorrow", "tonight", "too", "two", "under",
        "until", "up", "upcoming", "usually", "very", "was", "we", "were", "what", "when", "where", "whether", "which", "while", "who", "why",
        "will", "with", "within", "without", "would", "yes", "yesterday", "yet", "you", "your", "yours",
        // Work words a cleaned answer starts with.
        "action", "actions", "agenda", "answer", "approval", "attached", "available", "blocked", "board", "budget", "busy", "call", "calls",
        "card", "check", "deadline", "deadlines", "decision", "decisions", "details", "draft", "email", "emails", "follow", "free", "item", "items",
        "meeting", "meetings", "message", "messages", "notes", "open", "overdue", "pending", "plan", "priority", "review", "reviews", "see",
        "summary", "task", "tasks", "thread", "threads", "ticket", "tickets", "time", "todo", "todos", "update", "updates", "waiting", "week", "work",
    };

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")]
    private static partial Regex Email();

    [GeneratedRegex(@"(https?://|www\.)|\b[a-z0-9-]+\.(com|net|org|io|ai|co|app|dev|gov|edu|us|uk|ca|de|me|ly|so|xyz)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Url();

    [GeneratedRegex(@"\+?\(?\d{3}\)?[\s.-]?\d{3}[\s.-]?\d{4}\b")]
    private static partial Regex Phone();

    [GeneratedRegex(@"\d{5,}")]
    private static partial Regex LongNumber();

    /// <summary>Ticket numbers and codes: ENG-123, #4521, AB12CD (letters and digits together, 4 or more characters).</summary>
    [GeneratedRegex(@"\b[A-Za-z]{1,10}-\d+\b|#\d{2,}|\b(?=[A-Za-z0-9]*[A-Za-z])(?=[A-Za-z0-9]*\d)(?![QH][1-4]\b)(?!\d{1,2}(am|pm|AM|PM)\b)(?!\d+(st|nd|rd|th|s|h|m|min|hr|hrs|k|d|w)\b)[A-Za-z0-9]{4,}\b")]
    private static partial Regex Id();

    [GeneratedRegex(@"[$€£¥]\s?\d|\d\s?(USD|EUR|GBP|dollars|k\b|K\b|M\b|million|billion)")]
    private static partial Regex Amount();

    /// <summary>Quoted words (three or more), in any quotation marks.</summary>
    [GeneratedRegex("[\"“”„«»][^\"“”„«»]*\\s[^\"“”„«»]*\\s[^\"“”„«»]*[\"“”„«»]")]
    private static partial Regex Quote();

    [GeneratedRegex(@"\[\[[a-z0-9][a-z0-9-]{0,31}:[A-Za-z0-9_-]{1,64}\]\]")]
    private static partial Regex SealedRef();

    [GeneratedRegex(@"[^.!?\n]+[.!?]*")]
    private static partial Regex Sentence();

    [GeneratedRegex(@"[\p{L}][\p{L}\p{N}'’&-]*|\d+[\p{L}][\p{L}\p{N}]*")]
    private static partial Regex Word();
}

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Delta.Phone.Voice;

/// <summary>A timer a room device is counting down. Ends is when it rings.</summary>
public sealed record RoomTimer(DateTimeOffset Ends, int Seconds)
{
    /// <summary>As in "the 10 minute timer".</summary>
    public string Name => RoomTimers.Length(TimeSpan.FromSeconds(Seconds), naming: true);
}

/// <summary>
/// The timers of a room device (docs/presence.md, "Room mode"): kept by the device itself, so they ring where they were set
/// whoever set them, and with Delta out of reach. Anything that isn't plainly about a timer is left for Delta
/// (<see cref="Handle"/> returns null).
/// </summary>
public sealed partial class RoomTimers
{
    private const int Most = 10;
    private static readonly TimeSpan Longest = TimeSpan.FromHours(24);

    private readonly List<RoomTimer> _running = [];
    private readonly Lock _gate = new();
    private readonly Action<string>? _save;

    /// <param name="saved">What <paramref name="save"/> was last given: the timers running when the app closed.</param>
    public RoomTimers(string? saved = null, Action<string>? save = null)
    {
        _save = save;
        if (!string.IsNullOrEmpty(saved))
        {
            try
            {
                _running.AddRange(JsonSerializer.Deserialize<List<RoomTimer>>(saved) ?? []);
            }
            catch (JsonException)
            {
                // unreadable: none
            }
        }
    }

    /// <summary>The ones running, the next to ring first.</summary>
    public IReadOnlyList<RoomTimer> Running
    {
        get
        {
            lock (_gate)
            {
                return [.. _running.OrderBy(t => t.Ends)];
            }
        }
    }

    /// <summary>The ones that should be ringing now; each is returned once.</summary>
    public IReadOnlyList<RoomTimer> TakeDue(DateTimeOffset now)
    {
        lock (_gate)
        {
            var due = _running.Where(t => t.Ends <= now).OrderBy(t => t.Ends).ToList();
            if (due.Count > 0)
            {
                _running.RemoveAll(due.Contains);
                Save();
            }
            return due;
        }
    }

    /// <summary>What to say when it was about a timer, and done; null when it's Delta's to answer.</summary>
    public string? Handle(string said, DateTimeOffset now)
    {
        var s = PoliteRegex().Replace(said.Trim().TrimEnd('.', '!', '?').ToLowerInvariant(), "").Trim();
        lock (_gate)
        {
            if (SetRegex().Match(s) is { Success: true } set)
            {
                if (Parse(set.Groups["length"].Value) is not { } length || length <= TimeSpan.Zero)
                {
                    return null;
                }
                if (length > Longest)
                {
                    return "I can time up to a day.";
                }
                if (_running.Count >= Most)
                {
                    return "There are already ten timers running.";
                }
                _running.Add(new RoomTimer(now + length, (int)length.TotalSeconds));
                Save();
                return $"Timer set for {Length(length)}.";
            }
            if (CancelRegex().Match(s) is { Success: true } cancel)
            {
                if (_running.Count == 0)
                {
                    return "No timer is running.";
                }
                var which = cancel.Groups["length"].Success ? Parse(cancel.Groups["length"].Value) : null;
                if (which is null && _running.Count > 1 && !cancel.Groups["all"].Success)
                {
                    return $"There are {_running.Count} running: {Names()}. Say which one, or cancel all timers.";
                }
                var gone = which is { } w ? _running.Where(t => t.Seconds == (int)w.TotalSeconds).ToList() : [.. _running];
                if (gone.Count == 0)
                {
                    return $"There's no timer for {Length(which!.Value)}. Running: {Names()}.";
                }
                _running.RemoveAll(gone.Contains);
                Save();
                return gone.Count == 1 ? $"The {gone[0].Name} timer is cancelled." : $"{gone.Count} timers are cancelled.";
            }
            if (LeftRegex().IsMatch(s))
            {
                return _running.Count switch
                {
                    0 => "No timer is running.",
                    1 => $"{Capital(Length(Left(_running[0], now)))} left.",
                    _ => string.Join(" ", _running.OrderBy(t => t.Ends).Select(t => $"{Capital(Length(Left(t, now)))} left on the {t.Name} timer.")),
                };
            }
            return null;
        }
    }

    private string Names() => string.Join(", ", _running.OrderBy(t => t.Ends).Select(t => t.Name));

    private void Save() => _save?.Invoke(JsonSerializer.Serialize(_running));

    private static TimeSpan Left(RoomTimer t, DateTimeOffset now) => t.Ends > now ? TimeSpan.FromSeconds(Math.Ceiling((t.Ends - now).TotalSeconds)) : TimeSpan.Zero;

    private static string Capital(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>"1 hour and 30 minutes"; naming a timer, "1 hour 30 minute".</summary>
    public static string Length(TimeSpan t, bool naming = false)
    {
        var parts = new List<string>();
        void Add(int n, string unit)
        {
            if (n > 0)
            {
                parts.Add($"{n} {unit}{(n == 1 || naming ? "" : "s")}");
            }
        }
        Add((int)t.TotalHours, "hour");
        Add(t.Minutes, "minute");
        Add(t.Seconds, "second");
        return parts.Count switch
        {
            0 => "0 seconds",
            1 => parts[0],
            _ when naming => string.Join(" ", parts),
            _ => string.Join(", ", parts[..^1]) + " and " + parts[^1],
        };
    }

    /// <summary>"an hour and a half", "90 seconds", "1 hour 15 minutes", "half an hour", "twenty-five minutes". Null when it isn't a length.</summary>
    public static TimeSpan? Parse(string text)
    {
        var s = text.Trim().ToLowerInvariant().Replace('-', ' ');
        if (s is "half an hour" or "a half hour" or "half hour")
        {
            return TimeSpan.FromMinutes(30);
        }
        var total = TimeSpan.Zero;
        var last = TimeSpan.Zero;
        var at = 0;
        while (at < s.Length)
        {
            if (HalfRegex().Match(s, at) is { Success: true } half && last > TimeSpan.Zero)
            {
                total += last / 2;
                at += half.Length;
                continue;
            }
            if (PartRegex().Match(s, at) is not { Success: true } part || Number(part.Groups["n"].Value) is not { } n)
            {
                return null;
            }
            last = part.Groups["unit"].Value[0] switch
            {
                'h' => TimeSpan.FromHours(1),
                'm' => TimeSpan.FromMinutes(1),
                _ => TimeSpan.FromSeconds(1),
            };
            if (part.Groups["and"].Success)
            {
                n += 0.5;  // "two and a half minutes"
            }
            total += last * n;
            at += part.Length;
        }
        return total > TimeSpan.Zero ? TimeSpan.FromSeconds(Math.Round(total.TotalSeconds)) : null;
    }

    private static readonly string[] Ones =
    [
        "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve", "thirteen", "fourteen",
        "fifteen", "sixteen", "seventeen", "eighteen", "nineteen",
    ];

    private static readonly string[] Tens = ["twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety"];

    private static double? Number(string s)
    {
        s = s.Trim();
        if (s is "a" or "an")
        {
            return 1;
        }
        if (double.TryParse(s, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var d))
        {
            return d;
        }
        var total = 0;
        foreach (var word in s.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (Array.IndexOf(Tens, word) is var ten and >= 0)
            {
                total += (ten + 2) * 10;
            }
            else if (Array.IndexOf(Ones, word) is var one and >= 0)
            {
                total += one;
            }
            else
            {
                return null;
            }
        }
        return total;
    }

    [GeneratedRegex(@"^(?:(?:hey |ok |okay )?delta[,\s]+)?(?:(?:can|could|would|will) you\s+)?(?:please\s+)?|\s+please$")]
    private static partial Regex PoliteRegex();

    [GeneratedRegex(@"^(?:(?:(?:set|start|make|give me)\s+)?(?:(?:a|an|another|the)\s+)?(?:new\s+)?timer\s+(?:for|of)?\s*(?<length>.+)|(?:set|start|make|give me)\s+(?:a\s+|an\s+|another\s+)?(?<length>.+?)\s+timer)$")]
    private static partial Regex SetRegex();

    [GeneratedRegex(@"^(?:cancel|stop|delete|clear|remove|turn off)\s+(?:(?<all>all(?:\s+(?:the|my|of the))?|every|both)\s+)?(?:the\s+|my\s+|that\s+)?(?:(?<length>(?:\d|[a-z]).*?)\s+)?timers?$")]
    private static partial Regex CancelRegex();

    [GeneratedRegex(@"^(?:how (?:much time|long|much longer|many minutes)(?:\s+is|\s+are|'s)?(?:\s+there)?\s+(?:left|remaining|to go)?.*\btimers?|how (?:much time|long|much longer|many minutes)(?:\s+is|'s)?\s+(?:left|remaining|to go)|(?:what's|what is|whats)\s+(?:left\s+)?on\s+(?:the|my)\s+timers?|check\s+(?:the|my)\s+timers?)")]
    private static partial Regex LeftRegex();

    [GeneratedRegex(@"\G\s*and\s+a\s+half\s*")]
    private static partial Regex HalfRegex();

    [GeneratedRegex(@"\G\s*(?:,\s*)?(?:and\s+)?(?:(?<n>\d+(?:\.\d+)?)(?<and>\s+and\s+a\s+half)?\s*|(?<n>[a-z]+(?:\s+[a-z]+)?)(?<and>\s+and\s+a\s+half)?\s+)(?<unit>hours?|hrs?|h|minutes?|mins?|m|seconds?|secs?|s)\b\s*")]
    private static partial Regex PartRegex();
}

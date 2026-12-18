using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace Delta.Agent;

/// <summary>
/// A calendar read from its secret iCal address (RFC 5545), the way a workspace reads a calendar without Google sign-in or
/// Home Assistant (docs/workspaces.md, "The work sources"): its events, repeating ones expanded in their own time zone (so a
/// weekly 9:00 stays 9:00 across a clock change), with their changed and cancelled occurrences, and without the meetings the
/// calendar's owner declined.
/// </summary>
public sealed class IcalCalendar
{
    private readonly List<Component> _events;

    /// <summary>The calendar's name in the feed (Google: its owner's address for their main calendar), or "".</summary>
    public string Name { get; }

    /// <summary>How many events it has (each repeating one once).</summary>
    public int Count => _events.Count(e => e.Get("RECURRENCE-ID") is null);

    private IcalCalendar(string name, List<Component> events)
    {
        Name = name;
        _events = events;
    }

    /// <summary>Reads a feed. Throws <see cref="FormatException"/> when it isn't one (a sign-in page, an error).</summary>
    public static IcalCalendar Parse(string text)
    {
        var lines = Unfold(text);
        if (!lines.Any(l => l.Equals("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase)))
        {
            throw new FormatException("That address didn't give a calendar (iCal format).");
        }
        var events = new List<Component>();
        var name = "";
        Component? current = null;
        var depth = 0;  // inside a VEVENT, its VALARMs are skipped
        foreach (var line in lines)
        {
            var p = Property.Parse(line);
            if (p is null)
            {
                continue;
            }
            if (p.Name == "BEGIN")
            {
                if (current is not null)
                {
                    depth++;
                }
                else if (p.Value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase))
                {
                    current = new Component();
                }
                continue;
            }
            if (p.Name == "END")
            {
                if (current is not null && depth > 0)
                {
                    depth--;
                }
                else if (current is not null && p.Value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase))
                {
                    events.Add(current);
                    current = null;
                }
                continue;
            }
            if (current is not null && depth == 0)
            {
                current.Properties.Add(p);
            }
            else if (current is null && p.Name == "X-WR-CALNAME")
            {
                name = Text(p.Value);
            }
        }
        return new IcalCalendar(name, events);
    }

    /// <summary>
    /// Its events overlapping [<paramref name="from"/>, <paramref name="to"/>) (in <paramref name="zone"/>'s local time), in
    /// start order, each on <paramref name="calendar"/>. <paramref name="me"/>: the owner's addresses, whose declined meetings
    /// are left out (the calendar's own name is one when it's an address).
    /// </summary>
    public List<CalendarEvent> Events(DateTime from, DateTime to, TimeZoneInfo zone, string calendar, IEnumerable<string>? me = null)
    {
        var mine = (me ?? []).Append(Name).Where(a => a.Contains('@')).Select(a => a.Trim().ToLowerInvariant()).ToHashSet();
        var list = new List<CalendarEvent>();
        // Changed or cancelled occurrences of a repeating event, by its UID and the start they replace.
        var changed = _events.Where(e => e.Get("RECURRENCE-ID") is not null && e.Get("UID") is not null)
            .GroupBy(e => e.Get("UID")!.Value)
            .ToDictionary(g => g.Key, g => g.Select(e => (Original: Time.Of(e.Get("RECURRENCE-ID")!, zone), Event: e)).Where(x => x.Original is not null).ToList());
        foreach (var e in _events)
        {
            if (e.Get("DTSTART") is not { } startProp || Time.Of(startProp, zone) is not { } start)
            {
                continue;
            }
            var length = Length(e, start, zone);
            if (e.Get("RECURRENCE-ID") is not null)
            {
                Add(e, start, length);
                continue;
            }
            var overrides = e.Get("UID") is { } uid && changed.TryGetValue(uid.Value, out var o) ? o : [];
            if (e.Get("RRULE") is not { } rule)
            {
                Add(e, start, length);
                continue;
            }
            // Wider by the event's length, so one that began before the window and runs into it is found.
            var excluded = e.All("EXDATE").SelectMany(x => Time.Many(x, zone)).Select(t => t.Instant).ToHashSet();
            var starts = Rule.Parse(rule.Value).Expand(start, zone, from.AddTicks(-length.Ticks), to)
                .Concat(e.All("RDATE").SelectMany(x => Time.Many(x, zone)))
                .DistinctBy(t => t.Instant);
            foreach (var s in starts)
            {
                if (excluded.Contains(s.Instant) || overrides.Any(x => x.Original!.Value.Instant == s.Instant))
                {
                    continue;  // left out, or its changed copy is listed on its own
                }
                Add(e, s, length);
            }
        }
        return [.. list.OrderBy(e => e.Start).ThenBy(e => e.Title, StringComparer.Ordinal)];

        void Add(Component e, Time start, TimeSpan length)
        {
            if (string.Equals(e.Get("STATUS")?.Value, "CANCELLED", StringComparison.OrdinalIgnoreCase) || Declined(e))
            {
                return;
            }
            var begins = start.Local(zone);
            var ends = start.AllDay ? begins.Add(length) : TimeZoneInfo.ConvertTime(start.Instant.Add(length), zone).DateTime;
            if (!(begins < to && (ends > from || ends == begins && begins >= from)))
            {
                return;
            }
            list.Add(new CalendarEvent(Text(e.Get("SUMMARY")?.Value ?? ""), begins, ends, start.AllDay,
                Text(e.Get("LOCATION")?.Value ?? "").Trim(), Text(e.Get("DESCRIPTION")?.Value ?? "").Trim(), calendar));
        }

        bool Declined(Component e) => mine.Count > 0 && e.All("ATTENDEE").Any(a =>
            mine.Contains(a.Value.Replace("mailto:", "", StringComparison.OrdinalIgnoreCase).Trim().ToLowerInvariant())
            && string.Equals(a.Param("PARTSTAT"), "DECLINED", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>How long an event lasts: to its DTEND, or its DURATION; an all-day one without either is one day.</summary>
    private static TimeSpan Length(Component e, Time start, TimeZoneInfo zone)
    {
        if (e.Get("DTEND") is { } endProp && Time.Of(endProp, zone) is { } end)
        {
            var span = start.AllDay && end.AllDay ? end.Date.ToDateTime(TimeOnly.MinValue) - start.Date.ToDateTime(TimeOnly.MinValue) : end.Instant - start.Instant;
            return span > TimeSpan.Zero ? span : TimeSpan.Zero;
        }
        if (e.Get("DURATION") is { } duration && Duration(duration.Value) is { } d)
        {
            return d;
        }
        return start.AllDay ? TimeSpan.FromDays(1) : TimeSpan.Zero;
    }

    /// <summary>An iCal duration ("PT1H30M", "P1D", "P2W").</summary>
    public static TimeSpan? Duration(string value)
    {
        var m = System.Text.RegularExpressions.Regex.Match(value.Trim(), @"^([+-])?P(?:(\d+)W)?(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?)?$");
        if (!m.Success)
        {
            return null;
        }
        int N(int g) => m.Groups[g].Success ? int.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture) : 0;
        var span = new TimeSpan(N(2) * 7 + N(3), N(4), N(5), N(6));
        return m.Groups[1].Value == "-" ? -span : span;
    }

    /// <summary>Text with iCal's escapes undone (\n, \, \; \\).</summary>
    private static string Text(string value)
    {
        var sb = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length)
            {
                var next = value[++i];
                sb.Append(next is 'n' or 'N' ? '\n' : next);
            }
            else
            {
                sb.Append(value[i]);
            }
        }
        return sb.ToString();
    }

    /// <summary>Lines with their folds joined (a line that starts with a space or tab goes on the one before).</summary>
    private static List<string> Unfold(string text)
    {
        var lines = new List<string>();
        foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            if (raw.Length > 0 && raw[0] is ' ' or '\t' && lines.Count > 0)
            {
                lines[^1] += raw[1..];
            }
            else if (raw.Length > 0)
            {
                lines.Add(raw);
            }
        }
        return lines;
    }

    private sealed class Component
    {
        public List<Property> Properties { get; } = [];

        public Property? Get(string name) => Properties.FirstOrDefault(p => p.Name == name);

        public IEnumerable<Property> All(string name) => Properties.Where(p => p.Name == name);
    }

    private sealed record Property(string Name, Dictionary<string, string> Params, string Value)
    {
        public string? Param(string name) => Params.TryGetValue(name, out var v) ? v : null;

        /// <summary>NAME;PARAM=value;PARAM="quoted:value":VALUE</summary>
        public static Property? Parse(string line)
        {
            var quoted = false;
            var colon = -1;
            for (var i = 0; i < line.Length; i++)
            {
                if (line[i] == '"')
                {
                    quoted = !quoted;
                }
                else if (line[i] == ':' && !quoted)
                {
                    colon = i;
                    break;
                }
            }
            if (colon <= 0)
            {
                return null;
            }
            var head = line[..colon].Split(';');
            var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in head.Skip(1))
            {
                var eq = part.IndexOf('=');
                if (eq > 0)
                {
                    parameters[part[..eq]] = part[(eq + 1)..].Trim('"');
                }
            }
            return new Property(head[0].ToUpperInvariant(), parameters, line[(colon + 1)..]);
        }
    }

    /// <summary>
    /// A start as the feed gives it: a date (all day), a time in UTC ("Z"), a time in a named zone (TZID), or a floating
    /// time (the user's zone). <see cref="Wall"/> is the time on that zone's clock, which a repeating event keeps.
    /// </summary>
    private readonly record struct Time(DateTime Wall, TimeZoneInfo Zone, bool AllDay)
    {
        public DateOnly Date => DateOnly.FromDateTime(Wall);

        /// <summary>The instant (an all-day one's: midnight in the user's zone, so EXDATEs and overrides match it).</summary>
        public DateTimeOffset Instant => new(DateTime.SpecifyKind(Wall, DateTimeKind.Unspecified), Zone.GetUtcOffset(Clock(Wall, Zone)));

        /// <summary>In the user's zone (an all-day one keeps its date).</summary>
        public DateTime Local(TimeZoneInfo zone) => AllDay ? Wall : TimeZoneInfo.ConvertTime(Instant, zone).DateTime;

        public Time At(DateTime wall) => this with { Wall = wall };

        public static Time? Of(Property p, TimeZoneInfo user) => Many(p, user).Cast<Time?>().FirstOrDefault();

        /// <summary>Each value of a property (EXDATE and RDATE may hold several, comma-separated).</summary>
        public static IEnumerable<Time> Many(Property p, TimeZoneInfo user)
        {
            var zone = p.Param("TZID") is { } id ? ZoneNamed(id) ?? user : user;
            foreach (var value in p.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (value.Length == 8 && DateTime.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                {
                    yield return new Time(day, user, true);
                }
                else if (value.EndsWith('Z') && DateTime.TryParseExact(value, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.None, out var utc))
                {
                    yield return new Time(utc, TimeZoneInfo.Utc, false);
                }
                else if (DateTime.TryParseExact(value, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var wall))
                {
                    yield return new Time(wall, zone, false);
                }
            }
        }

        /// <summary>A zone by its iCal name: IANA ("America/Denver", Google's) or Windows ("Mountain Standard Time", Outlook's).</summary>
        private static TimeZoneInfo? ZoneNamed(string id)
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id.Trim('/'));
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                return null;
            }
        }

        /// <summary>A wall time that a clock change skips (2:30 on the spring-forward night) moves on by the gap.</summary>
        private static DateTime Clock(DateTime wall, TimeZoneInfo zone) => zone.IsInvalidTime(wall) ? wall.AddHours(1) : wall;
    }

    /// <summary>An RRULE: FREQ, INTERVAL, COUNT, UNTIL, BYDAY, BYMONTHDAY, BYMONTH, BYSETPOS, WKST (what calendars write).</summary>
    private sealed class Rule
    {
        private string _freq = "DAILY";
        private int _interval = 1;
        private int? _count;
        private string? _until;
        private readonly List<(int Ordinal, DayOfWeek Day)> _byDay = [];
        private readonly List<int> _byMonthDay = [];
        private readonly List<int> _byMonth = [];
        private readonly List<int> _bySetPos = [];
        private DayOfWeek _weekStart = DayOfWeek.Monday;

        private static readonly Dictionary<string, DayOfWeek> Days = new(StringComparer.OrdinalIgnoreCase)
        {
            ["SU"] = DayOfWeek.Sunday, ["MO"] = DayOfWeek.Monday, ["TU"] = DayOfWeek.Tuesday, ["WE"] = DayOfWeek.Wednesday,
            ["TH"] = DayOfWeek.Thursday, ["FR"] = DayOfWeek.Friday, ["SA"] = DayOfWeek.Saturday,
        };

        public static Rule Parse(string value)
        {
            var rule = new Rule();
            foreach (var part in value.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }
                var (key, v) = (part[..eq].ToUpperInvariant(), part[(eq + 1)..]);
                switch (key)
                {
                    case "FREQ": rule._freq = v.ToUpperInvariant(); break;
                    case "INTERVAL": rule._interval = Math.Max(1, Int(v) ?? 1); break;
                    case "COUNT": rule._count = Int(v); break;
                    case "UNTIL": rule._until = v; break;
                    case "WKST": rule._weekStart = Days.GetValueOrDefault(v, DayOfWeek.Monday); break;
                    case "BYMONTHDAY": rule._byMonthDay.AddRange(Ints(v)); break;
                    case "BYMONTH": rule._byMonth.AddRange(Ints(v)); break;
                    case "BYSETPOS": rule._bySetPos.AddRange(Ints(v)); break;
                    case "BYDAY":
                        foreach (var d in v.Split(','))
                        {
                            var day = d.Trim();
                            if (day.Length >= 2 && Days.TryGetValue(day[^2..], out var dow))
                            {
                                rule._byDay.Add((Int(day[..^2]) ?? 0, dow));
                            }
                        }
                        break;
                }
            }
            return rule;

            static int? Int(string s) => int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : null;
            static IEnumerable<int> Ints(string s) => s.Split(',').Select(Int).OfType<int>();
        }

        /// <summary>
        /// The starts from <paramref name="start"/> (the first, counted by COUNT) that begin before <paramref name="to"/> and
        /// at or after <paramref name="from"/> (user's local time), on the start's own clock.
        /// </summary>
        public IEnumerable<Time> Expand(Time start, TimeZoneInfo zone, DateTime from, DateTime to)
        {
            var until = _until is null ? (DateTimeOffset?)null : UntilInstant(start, zone);
            var time = start.Wall.TimeOfDay;
            var made = 0;
            var first = DateOnly.FromDateTime(start.Wall);
            for (var period = 0; period < 50_000; period++)
            {
                var days = Period(first, period);
                if (days is null)
                {
                    yield break;
                }
                foreach (var day in days)
                {
                    if (day < first)
                    {
                        continue;
                    }
                    var t = start.At(day.ToDateTime(TimeOnly.FromTimeSpan(time)));
                    if (until is { } u && t.Instant > u)
                    {
                        yield break;
                    }
                    if (_count is { } c && made >= c)
                    {
                        yield break;
                    }
                    made++;
                    var local = t.Local(zone);
                    if (local >= to)
                    {
                        yield break;
                    }
                    if (local >= from)
                    {
                        yield return t;
                    }
                }
            }
        }

        private DateTimeOffset UntilInstant(Time start, TimeZoneInfo zone)
        {
            var v = _until!;
            if (v.Length == 8 && DateTime.TryParseExact(v, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            {
                return start.At(day.AddDays(1).AddTicks(-1)).Instant;  // the whole of that day
            }
            if (v.EndsWith('Z') && DateTime.TryParseExact(v, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.None, out var utc))
            {
                return new DateTimeOffset(utc, TimeSpan.Zero);
            }
            return DateTime.TryParseExact(v, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var wall)
                ? start.At(wall).Instant : DateTimeOffset.MaxValue;
        }

        /// <summary>The days of the <paramref name="n"/>th period (day, week, month or year) from the first, in order.</summary>
        private List<DateOnly>? Period(DateOnly first, int n)
        {
            List<DateOnly> days;
            switch (_freq)
            {
                case "DAILY":
                {
                    var day = first.AddDays(n * _interval);
                    days = [day];
                    if (_byDay.Count > 0 && !_byDay.Any(d => d.Day == day.DayOfWeek) || _byMonthDay.Count > 0 && !MonthDayMatches(day))
                    {
                        days = [];
                    }
                    break;
                }
                case "WEEKLY":
                {
                    var weekStart = first.AddDays(-(((int)first.DayOfWeek - (int)_weekStart + 7) % 7)).AddDays(7 * n * _interval);
                    var wanted = _byDay.Count > 0 ? _byDay.Select(d => d.Day).ToHashSet() : [first.DayOfWeek];
                    days = [.. Enumerable.Range(0, 7).Select(weekStart.AddDays).Where(d => wanted.Contains(d.DayOfWeek))];
                    break;
                }
                case "MONTHLY":
                {
                    var month = new DateOnly(first.Year, first.Month, 1).AddMonths(n * _interval);
                    days = InMonth(month, first);
                    break;
                }
                case "YEARLY":
                {
                    var year = first.Year + n * _interval;
                    if (year > 9998)
                    {
                        return null;
                    }
                    if (_byMonth.Count == 0 && _byDay.Count > 0 && _byMonthDay.Count == 0)
                    {
                        // "The 20th Monday of the year": the weekdays of the whole year.
                        var all = Enumerable.Range(0, DateTime.IsLeapYear(year) ? 366 : 365).Select(i => new DateOnly(year, 1, 1).AddDays(i)).ToList();
                        days = Pick(all);
                    }
                    else
                    {
                        var months = _byMonth.Count > 0 ? _byMonth.Where(m => m is >= 1 and <= 12).Order() : (IEnumerable<int>)[first.Month];
                        days = [.. months.SelectMany(m => InMonth(new DateOnly(year, m, 1), first, applySetPos: false))];
                    }
                    days = SetPos(days);
                    break;
                }
                default:
                    return null;  // HOURLY and finer: no calendar writes them for events
            }
            if (_byMonth.Count > 0 && _freq != "YEARLY")
            {
                days = [.. days.Where(d => _byMonth.Contains(d.Month))];
            }
            return _freq == "WEEKLY" ? SetPos(days) : days;
        }

        private List<DateOnly> InMonth(DateOnly month, DateOnly first, bool applySetPos = true)
        {
            var count = DateTime.DaysInMonth(month.Year, month.Month);
            var all = Enumerable.Range(0, count).Select(month.AddDays).ToList();
            List<DateOnly> days;
            if (_byMonthDay.Count == 0 && _byDay.Count == 0)
            {
                days = first.Day <= count ? [month.AddDays(first.Day - 1)] : [];  // the 31st: only months that have one
            }
            else
            {
                days = all;
                if (_byMonthDay.Count > 0)
                {
                    days = [.. days.Where(MonthDayMatches)];
                }
                if (_byDay.Count > 0)
                {
                    var picked = Pick(all).ToHashSet();
                    days = [.. days.Where(picked.Contains)];
                }
            }
            return applySetPos && _freq == "MONTHLY" ? SetPos(days) : days;
        }

        /// <summary>The BYDAY days among <paramref name="span"/>: every Monday, or the 2nd one, or the last (-1).</summary>
        private List<DateOnly> Pick(List<DateOnly> span)
        {
            var picked = new List<DateOnly>();
            foreach (var (ordinal, day) in _byDay)
            {
                var matching = span.Where(d => d.DayOfWeek == day).ToList();
                if (ordinal == 0)
                {
                    picked.AddRange(matching);
                }
                else if (ordinal > 0 && ordinal <= matching.Count)
                {
                    picked.Add(matching[ordinal - 1]);
                }
                else if (ordinal < 0 && -ordinal <= matching.Count)
                {
                    picked.Add(matching[^-ordinal]);
                }
            }
            return [.. picked.Distinct().Order()];
        }

        private bool MonthDayMatches(DateOnly d)
        {
            var count = DateTime.DaysInMonth(d.Year, d.Month);
            return _byMonthDay.Any(m => m > 0 ? d.Day == m : d.Day == count + m + 1);
        }

        private List<DateOnly> SetPos(List<DateOnly> days)
        {
            if (_bySetPos.Count == 0)
            {
                return days;
            }
            var sorted = days.Order().ToList();
            return [.. _bySetPos.Select(p => p > 0 && p <= sorted.Count ? sorted[p - 1] : p < 0 && -p <= sorted.Count ? sorted[^-p] : (DateOnly?)null)
                .OfType<DateOnly>().Distinct().Order()];
        }
    }
}

/// <summary>
/// The secret iCal addresses a process reads (<see cref="DeltaOptions.IcalCalendars"/>), fetched at most every few minutes
/// each: what was read last is used meanwhile, and for a day if the address can't be reached. The address works like a
/// password, so it never appears in an error or a log.
/// </summary>
public static class IcalFeeds
{
    /// <summary>How long what was read is used before reading the address again.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan Stale = TimeSpan.FromDays(1);
    private const int MaxBytes = 32 * 1024 * 1024;
    private static readonly ConcurrentDictionary<string, (DateTimeOffset At, IcalCalendar Calendar)> Read = new();
    private static readonly HttpClient Shared = new() { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>The calendar at <paramref name="address"/> (webcal:// is https://).</summary>
    public static async Task<IcalCalendar> GetAsync(string address, CancellationToken ct, HttpClient? http = null, bool fresh = false)
    {
        var key = address.Trim();
        if (!fresh && Read.TryGetValue(key, out var kept) && DateTimeOffset.UtcNow - kept.At < Fresh)
        {
            return kept.Calendar;
        }
        try
        {
            var calendar = await FetchAsync(key, http ?? Shared, ct);
            Read[key] = (DateTimeOffset.UtcNow, calendar);
            return calendar;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or FormatException && !ct.IsCancellationRequested)
        {
            if (!fresh && Read.TryGetValue(key, out var old) && DateTimeOffset.UtcNow - old.At < Stale)
            {
                return old.Calendar;
            }
            throw;
        }
    }

    private static async Task<IcalCalendar> FetchAsync(string address, HttpClient http, CancellationToken ct)
    {
        if (Address(address) is not { } uri)
        {
            throw new FormatException("A calendar's secret address in iCal format (https://… ending in .ics).");
        }
        HttpResponseMessage response;
        try
        {
            response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new HttpRequestException($"Couldn't reach {uri.Host} for the calendar ({ex.HttpRequestError}).");  // not the address: it's a secret
        }
        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(response.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Forbidden
                    or System.Net.HttpStatusCode.Unauthorized
                    ? $"{uri.Host} didn't give the calendar ({(int)response.StatusCode}): the address was reset or isn't allowed. Copy it again."
                    : $"{uri.Host} answered {(int)response.StatusCode} for the calendar.");
            }
            if (response.Content.Headers.ContentLength > MaxBytes)
            {
                throw new FormatException("That calendar is too big to read.");
            }
            var text = await response.Content.ReadAsStringAsync(ct);
            return IcalCalendar.Parse(text);
        }
    }

    /// <summary>The address to fetch, if it's one: https (or webcal, which is https), never plain http (it's a secret).</summary>
    public static Uri? Address(string text)
    {
        text = text.Trim();
        if (text.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase))
        {
            text = "https://" + text["webcal://".Length..];
        }
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri : null;
    }

    /// <summary>Forgets what was read (tests).</summary>
    public static void Clear() => Read.Clear();
}

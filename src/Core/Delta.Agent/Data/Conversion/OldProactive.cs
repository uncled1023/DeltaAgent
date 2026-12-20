using System.Globalization;
using System.Text.Json;
using Delta.Workspaces;

namespace Delta.Agent.Data.Conversion;

/// <summary>
/// Delta speaking first (Delta's own): what was one table of text by key ("brief:2026-12-18:morning", "nudges:2026-12-18")
/// becomes a table for each thing it kept. Keys no code has written or read for a while (the due checks') are left.
/// </summary>
internal static class OldProactive
{
    /// <summary>The old key's first word, for keys whose state nothing reads any more.</summary>
    private static readonly string[] Unread = ["due-loop", "due-list", "duecheck"];

    public static IEnumerable<object> State(IReadOnlyList<OldRow> rows)
    {
        foreach (var r in rows)
        {
            var key = r.Text("key");
            var value = r.Text("value");
            var parts = key.Split(':');
            object? made = parts switch
            {
                ["morning" or "evening", var day] => new BriefSend
                {
                    Day = Day(day), Kind = Kind(parts[0]),
                    Sent = value switch { "sent" => true, "sending" => false, _ => throw Problem(key, $"not a brief's state: {value}") },
                },
                ["brief", var day, var kind] => Brief(Day(day), Kind(kind), value),
                ["setting", "brief-time", var kind] => new BriefTime
                {
                    Kind = Kind(kind), At = TimeOnly.ParseExact(value, "HH:mm", CultureInfo.InvariantCulture),
                },
                ["birthday-wished"] => new BirthdayWish { Day = Day(value) },
                ["nudges", var day] => new InterruptionCount { Day = Day(day), Count = int.Parse(value, CultureInfo.InvariantCulture) },
                ["nudges", var day, ..] => new NudgeKindCount
                {
                    Day = Day(day), Kind = string.Join(':', parts[2..]), Count = int.Parse(value, CultureInfo.InvariantCulture),
                },
                ["place", var id] => new PlaceNudge { PlaceId = long.Parse(id, CultureInfo.InvariantCulture), At = Instant(value) },
                ["checkin", ..] => new FlightCheckIn { BookingKey = string.Join(':', parts[1..]), At = Instant(value) },
                ["flight-status", var id] => new FlightStatusSeen
                {
                    BookingId = long.Parse(id, CultureInfo.InvariantCulture),
                    State = JsonSerializer.Deserialize<FlightState>(value) ?? throw Problem(key, "no flight state"),
                },
                ["leave", var kind, var ms, ..] => Leave(kind, ms, string.Join(':', parts[3..]), value),
                [var first, ..] when Unread.Contains(first) => null,
                _ => throw Problem(key, "not a kind of state Delta kept"),
            };
            if (made is not null)
            {
                yield return made;
            }
        }
    }

    /// <summary>Every row became one, but for the due checks' (left).</summary>
    public static bool Accounts(int read, int added) => added <= read;

    private static StoredBrief Brief(DateOnly day, BriefKind kind, string json)
    {
        var old = JsonSerializer.Deserialize<OldBrief>(json) ?? throw Problem($"brief:{day:yyyy-MM-dd}", "no brief");
        return new StoredBrief
        {
            Day = day, Kind = kind, Time = old.Time, Items = old.Items,
            Blurb = old.Blurb ?? old.Headline ?? throw Problem($"brief:{day:yyyy-MM-dd}", "no blurb"), Parts = old.Parts, NoticedIds = old.NoticedIds,
            SeenInFull = old.SeenInFull,
        };
    }

    /// <summary>
    /// A brief as it was kept: its blurb was first its "Headline"; its local ids, "Noticed", went unread once global ids were
    /// kept, and are left.
    /// </summary>
    private sealed record OldBrief(DateTimeOffset Time, string? Blurb, string? Headline, List<BriefItem> Items, List<BriefPart>? Parts,
        List<string>? NoticedIds, List<string>? SeenInFull);

    private static LeaveCheck Leave(string kind, string ms, string title, string json)
    {
        var old = JsonSerializer.Deserialize<OldLeave>(json) ?? throw Problem($"leave:{kind}", "no state");
        return new LeaveCheck
        {
            Kind = EnumText.Parse<BookingKind>(kind) ?? throw Problem($"leave:{kind}", "not a kind of booking"),
            Starts = DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(ms, CultureInfo.InvariantCulture)).ToLocalTime(),
            Title = title, Checked = old.Checked, LeaveBy = old.LeaveBy, Alerted = old.Alerted, AlertedLeaveBy = old.AlertedLeaveBy,
        };
    }

    private sealed record OldLeave(DateTimeOffset Checked, DateTimeOffset? LeaveBy, DateTimeOffset? Alerted, DateTimeOffset? AlertedLeaveBy);

    private static BriefKind Kind(string text) => EnumText.Parse<BriefKind>(text) ?? throw Problem(text, "not a kind of brief");

    private static DateOnly Day(string text) => DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateTimeOffset Instant(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    /// <summary>A key that can't be read: named by its first word only (the rest may be a booking's title).</summary>
    private static ConversionException Problem(string key, string problem) => new("proactive", "key", $"{key.Split(':')[0]}: {problem}");

    // ---- Later, and the workspaces' links (WorkspaceHub) ----

    public static LaterItem Later(OldRow r) => new()
    {
        Subject = r.Text("subject"), Title = r.Text("title"), Created = r.Instant("created"),
        Until = WallTime.Parse(r.Text("until")) ?? throw new ConversionException("later", "until", "not a time"),
    };

    public static StoredWorkspaceLink Link(OldRow r) => new()
    {
        Name = r.Text("name"), DeviceId = r.Long("device_id"), Registered = r.Instant("registered"), LastSeen = r.InstantOrNull("last_seen"),
        Settings = r.TextOrNull("settings"), SettingsSignature = OldDevices.Signature(r, "settings"), AgreePub = r.TextOrNull("agree_pub"),
        AgreeSig = r.TextOrNull("agree_sig"), MatchKeyId = r.TextOrNull("match_key_id"),
    };

    public static InboundNote Inbound(OldRow r) => new()
    {
        Id = r.Text("id"), Workspace = r.Text("workspace"), Envelope = r.Text("envelope"), Size = r.Long("size"), Created = r.Instant("created"),
    };

    public static LinkProblem Problem(OldRow r) => new()
    {
        Workspace = r.Text("workspace"), Kind = r.Text("kind"), Title = r.Text("title"), Note = r.TextOrNull("note"), Since = r.Instant("since"),
    };

    public static FailedCommand Failure(OldRow r) => new()
    {
        Id = r.Text("id"), Workspace = r.Text("workspace"), Title = r.Text("title"), Note = r.TextOrNull("note"), At = r.Instant("at"),
    };
}

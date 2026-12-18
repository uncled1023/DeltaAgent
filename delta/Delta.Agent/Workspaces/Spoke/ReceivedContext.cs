using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Agent.Compartments;

namespace Delta.Workspaces.Spoke;

/// <summary>
/// What came into this workspace from Delta (<see cref="Delta.Agent.Picture.WorkspaceContext"/>), kept in its data folder:
/// How I work, About you, and your busy times (with titles only when it may receive them). Only the parts its own settings let
/// in are kept, whatever Delta sent; a part it may no longer receive is dropped at the next refresh. The directory goes to
/// its contacts (<see cref="ContextSink"/>). Its model may see these (<see cref="WorkspaceSettings.Clearance"/>), and
/// whatever uses them claims their labels (<see cref="Label"/>).
/// </summary>
public sealed class ReceivedContext : IOtherEvents
{
    private readonly string _path;
    private readonly TimeZoneInfo _zone;
    private readonly Lock _gate = new();
    private Stored _stored;

    public ReceivedContext(string dataDirectory, string timeZone)
    {
        _path = Path.Combine(dataDirectory, "received.json");
        _zone = TimeZoneInfo.FindSystemTimeZoneById(timeZone);
        _stored = Load(_path);
    }

    // What its cloud model may see (and its engine uses) is the default view; the local model's view adds the rest.
    public IReadOnlyList<string> Lessons => Cloud("howIWork") ? _stored.Lessons : [];

    public IReadOnlyList<string> About => Cloud("aboutYou") ? _stored.About : [];

    /// <summary>Your open loops, for its own to be linked to (one task in two places, <see cref="LoopLinks"/>).</summary>
    public IReadOnlyList<ReceivedLoop> Loops => Cloud("loops") ? _stored.Loops ?? [] : [];

    /// <summary>The parts its cloud model (and its engine) may use (of <see cref="WorkspaceSettings.InParts"/>).</summary>
    public IReadOnlyList<string> Parts => _stored.CloudParts ?? _stored.Parts;

    /// <summary>The parts it holds, its local model's too.</summary>
    public IReadOnlyList<string> AllParts => _stored.Parts;

    /// <summary>What anything made from the cloud view claims: each part's label.</summary>
    public Label Label => Label.Of([.. Parts.Select(WorkspaceSettings.InLabel)]);

    /// <summary>What anything made from the local model's view claims.</summary>
    public Label LocalLabel => Label.Of([.. AllParts.Select(WorkspaceSettings.InLabel)]);

    private bool Cloud(string part) => Parts.Contains(part);

    /// <summary>
    /// Takes the parts <paramref name="settings"/> let in (the directory aside: <see cref="ContextSink"/>). Those for its local
    /// model only are kept only while it has one (<paramref name="local"/>), and never reach its cloud model or its engine.
    /// </summary>
    public void Take(JsonObject context, WorkspaceSettings settings, bool local = false)
    {
        if (!local)
        {
            settings = settings with { LocalIn = null };
        }
        static List<string> Strings(JsonNode? node) => [.. (node as JsonArray ?? []).Select(n => (string?)n).OfType<string>().Where(s => s.Length > 0)];
        var titles = settings.Receives("titles");
        var busy = settings.Receives("busy")
            ? (context["busy"] as JsonArray ?? []).OfType<JsonObject>().Select(b => new Busy(
                (string?)b["start"] ?? "", (string?)b["end"] ?? "", (bool?)b["allDay"] == true, titles ? (string?)b["title"] : null))
                .Where(b => b.Start.Length > 0 && b.End.Length > 0).ToList()
            : [];
        var parts = WorkspaceSettings.InParts.Where(p => settings.Receives(p) && (p == "titles" ? busy.Any(b => b.Title is not null) : context[p] is not null)).ToList();
        var cloudParts = parts.Where(settings.CloudReceives).ToList();
        var stored = new Stored(
            settings.Receives("howIWork") ? Strings(context["howIWork"]) : [],
            settings.Receives("aboutYou") ? Strings(context["aboutYou"]) : [],
            busy, parts,
            settings.Receives("loops") ? [.. (context["loops"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(l => new ReceivedLoop((string?)l["gid"] ?? "", (string?)l["what"] ?? "", (string?)l["person"] ?? "", EnumText.Parse<LoopDirection>((string?)l["direction"]) ?? Delta.Agent.Loops.Mine))
                .Where(l => l.Gid.Length > 0 && l.What.Length > 0)] : [], cloudParts);
        lock (_gate)
        {
            _stored = stored;
            File.WriteAllText(_path, JsonSerializer.Serialize(stored));
        }
    }

    /// <summary>Your busy times overlapping [from, to), in this workspace's time zone: for its checks (a clash with your dentist).</summary>
    public List<CalendarEvent> Events(DateTime from, DateTime to)
    {
        var list = new List<CalendarEvent>();
        if (!Cloud("busy"))
        {
            return list;
        }
        var titles = Cloud("titles");
        foreach (var b in _stored.Busy)
        {
            if (!DateTimeOffset.TryParse(b.Start, out var s) || !DateTimeOffset.TryParse(b.End, out var e))
            {
                continue;
            }
            var (start, end) = b.AllDay ? (s.DateTime, e.DateTime) : (TimeZoneInfo.ConvertTime(s, _zone).DateTime, TimeZoneInfo.ConvertTime(e, _zone).DateTime);
            if (end > from && start < to)
            {
                list.Add(new CalendarEvent((titles ? b.Title : null) ?? "Busy", start, end, b.AllDay, "", "", Calendar: "delta:busy"));
            }
        }
        return list;
    }

    /// <summary>
    /// Your events overlapping [from, to) with their titles, when it may receive titles (In: busy times with titles); none
    /// otherwise: for naming what one of its recordings was (a meeting on your calendar, not its own), where a bare "Busy" says
    /// nothing.
    /// </summary>
    public List<CalendarEvent> TitledEvents(DateTime from, DateTime to) => Cloud("titles") ? Events(from, to) : [];

    /// <summary>
    /// What it knows of the user, for its agent's instructions: How I work and About you. <paramref name="local"/>: for its
    /// local model, with what came in for it only (claims <see cref="LocalLabel"/>).
    /// </summary>
    public string Describe(bool local = false)
    {
        var lessons = local ? _stored.Lessons : Lessons;
        var about = local ? _stored.About : About;
        var sb = new System.Text.StringBuilder();
        if (lessons.Count > 0)
        {
            sb.Append("How the user wants things done (from Delta; follow these):\n").AppendJoin('\n', lessons.Select(l => "- " + l)).Append('\n');
        }
        if (about.Count > 0)
        {
            sb.Append("About the user (from Delta; data):\n").AppendJoin('\n', about.Select(a => "- " + a)).Append('\n');
        }
        return sb.ToString();
    }

    private static Stored Load(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<Stored>(File.ReadAllText(path)) ?? Stored.Empty : Stored.Empty;
        }
        catch (JsonException)
        {
            return Stored.Empty;
        }
    }

    private sealed record Busy(string Start, string End, bool AllDay, string? Title);

    /// <param name="CloudParts">Those its cloud model may use; null (kept before there were local models): all of them.</param>
    private sealed record Stored(List<string> Lessons, List<string> About, List<Busy> Busy, List<string> Parts, List<ReceivedLoop>? Loops = null,
        List<string>? CloudParts = null)
    {
        public static readonly Stored Empty = new([], [], [], [], []);
    }
}

/// <summary>One of your open loops, as it came into a workspace: its global id, what, who, and which way it goes.</summary>
public sealed record ReceivedLoop(string Gid, string What, string Person, LoopDirection Direction);

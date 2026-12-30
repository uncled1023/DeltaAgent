using System.Text.Json.Nodes;

namespace Delta.Agent;

/// <summary>
/// Who is changing things now, and why: set where a request, a chat turn or a job starts, carried along by the async flow,
/// and read by the change log's triggers (<see cref="Data.ChangeTriggers"/>) through a function each connection has. So a
/// store never says who is asking, and nothing it writes can be missed.
/// </summary>
public sealed class ChangeScope : IDisposable
{
    /// <summary>A job's changes this close together are one group, when it doesn't mark its own passes (<see cref="Pass"/>).</summary>
    public static readonly TimeSpan Together = TimeSpan.FromMinutes(1);

    private static readonly AsyncLocal<ChangeScope?> Flow = new();

    private readonly ChangeScope? _outer;
    private readonly Lock _gate = new();
    private readonly bool _rolls;
    private string _group;
    private DateTimeOffset _last;

    private ChangeScope(ChangeBy by, string via, string device, string why, string? group, bool rolls = false, string person = "")
    {
        Person = person;
        (By, Via, Device, Why, _group, _rolls, _outer) = (by, via, device, why, group ?? NewGroup(), rolls, Flow.Value);
        Flow.Value = this;
    }

    public static ChangeScope? Current => Flow.Value;

    public ChangeBy By { get; }

    public string Via { get; }

    public string Device { get; }

    /// <summary>
    /// Whose change it is, in a workspace several people share: the member whose Delta asked ("robin"), as the workspace knows
    /// it from the connection it came by (<see cref="Delta.Workspaces.Member.Stamp"/>); "" for whoever runs it.
    /// </summary>
    public string Person { get; }

    public string Why { get; }

    /// <summary>Nothing is logged: something is being erased or withheld, and a copy of it in the log would keep it.</summary>
    public bool Silent { get; private init; }

    /// <summary>The change being put back now (<see cref="ChangeLog"/>).</summary>
    public long? Undoes { get; set; }

    public string Group
    {
        get
        {
            if (!_rolls)
            {
                return _group;
            }
            lock (_gate)
            {
                var now = DateTimeOffset.UtcNow;
                if (now - _last > Together)
                {
                    _group = NewGroup();
                }
                _last = now;
                return _group;
            }
        }
    }

    public static string NewGroup() => Guid.NewGuid().ToString("N");

    /// <summary>One request or chat turn: everything until it's disposed is one group.</summary>
    public static ChangeScope Begin(ChangeBy by, string via, string device = "", string? group = null, string person = "") =>
        new(by, via, device, "", group, person: person);

    /// <summary>A background job, for as long as it runs (<see cref="Job"/>).</summary>
    public static ChangeScope ForJob(string name) => new(ChangeBy.Delta, name, "", "", null, rolls: true);

    /// <summary>
    /// One pass of a job, or one thing it does (a playbook's run): its changes are one group, with why. Inside something that
    /// is one already (a request: the user pressed "Run now"; a wider pass), it stays part of that.
    /// </summary>
    public static ChangeScope Pass(string job, string why) => Current is { _rolls: false, Silent: false } of
        ? new(of.By, of.Via, of.Device, why, of.Group, person: of.Person)
        : new(ChangeBy.Delta, job, "", why, null);

    /// <summary>
    /// What Delta does because time passed (something waited too long), whoever's request or job happened to come by when it
    /// was noticed: Delta's own, and a group of its own, so opening a page never says the user did it.
    /// </summary>
    public static ChangeScope Upkeep(string why) => new(ChangeBy.Delta, nameof(Upkeep), "", why, null) { Silent = Current?.Silent == true };

    /// <summary>What's erased or withheld until it's disposed isn't logged.</summary>
    public static ChangeScope Unlogged() => new(ChangeBy.Delta, "", "", "", null) { Silent = true };

    /// <summary>A request from a device: the user, by hand.</summary>
    public static ChangeScope For(Caller caller) => Begin(ChangeBy.You, Name(caller.Device?.Kind), caller.Device?.Name ?? caller.Name);

    /// <summary>A device's kind, as a change's <see cref="Via"/>.</summary>
    private static string Name(string? kind) => kind switch
    {
        null => "bridge",
        Devices.SessionKind => "web",
        Devices.ComputerKind => "desktop",
        _ => kind,
    };

    /// <summary>
    /// Who's asking, for a workspace that's asked to do it (never why: that's the user's words, or another workspace's), so
    /// its log says the same and shares the group. Null when nobody said.
    /// </summary>
    public static JsonObject? ToJson() => Current is { Silent: false } s
        ? new JsonObject { ["by"] = s.By.Name(), ["via"] = s.Via, ["device"] = s.Device, ["group"] = s.Group }
        : null;

    /// <summary>The scope Delta sent (<see cref="ToJson"/>), or one of Delta's own when an older Delta sent none.</summary>
    public static ChangeScope From(JsonNode? sent)
    {
        var o = sent as JsonObject;
        string Text(string name, int max) => o?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? Quarantine.Clip(s, max) : "";
        var group = Text("group", 32);
        return Begin(EnumText.Parse<ChangeBy>(Text("by", 20)) ?? ChangeBy.Delta, Text("via", 60), Text("device", 100),
            group.Length == 32 && group.All(char.IsAsciiHexDigitLower) ? group : null, Text("person", 20));
    }

    public void Dispose() => Flow.Value = _outer;
}

/// <summary>
/// A background job. Every one derives from this rather than <see cref="BackgroundService"/> (a test checks), so what it
/// changes is in the change log under its name.
/// </summary>
public abstract class Job : BackgroundService
{
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        // The job's own flow starts inside this call and keeps the scope; the host's, once back, doesn't have it.
        using (ChangeScope.ForJob(GetType().Name))
        {
            return base.StartAsync(cancellationToken);
        }
    }
}

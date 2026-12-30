using System.Text.Json;
using System.Text.Json.Serialization;

namespace Delta.Workspaces;

/// <summary>
/// A workspace's settings (docs/workspaces.md, "Settings per workspace"), as the user sets them on the website. The
/// workspace enforces what crosses to Delta's model (<see cref="Crossing"/>, <see cref="Names"/>, <see cref="Actions"/>);
/// Delta enforces where things show and for how long (<see cref="Speak"/>, <see cref="KeepDays"/>). A change that lets more
/// reach Delta's model is taken only when an approved device signed it.
/// </summary>
public sealed record WorkspaceSettings
{
    /// <summary>
    /// What reaches Delta: structure (times, kinds, counts, tokens), cleaned (structure and cleaned answers), full (Open:
    /// everything, as plain as Delta's own data).
    /// </summary>
    [JsonPropertyName("out")] public string Out { get; init; } = "cleaned";

    /// <summary>busy (nothing but that it answered), labels (a short label), answers (a cleaned answer).</summary>
    [JsonPropertyName("crossing")] public string Crossing { get; init; } = "labels";

    /// <summary>Names (coworkers, internal projects and tools) that may appear in what Delta's model reads.</summary>
    [JsonPropertyName("names")] public IReadOnlyList<string> Names { get; init; } = [];

    /// <summary>read (only answers), draft (may draft, the user sends), act (may act after asking).</summary>
    [JsonPropertyName("actions")] public string Actions { get; init; } = "read";

    /// <summary>Whether the phone and watch may speak this workspace's content aloud (else "a work item").</summary>
    [JsonPropertyName("speak")] public bool Speak { get; init; }

    /// <summary>How long Delta keeps this workspace's sealed items, in days; null (the default): no limit.</summary>
    [JsonPropertyName("keepDays")] public int? KeepDays { get; init; }

    /// <summary>
    /// Which settings these are, counting up (<see cref="Delta.Sealing.SealFormat.NextSettingsVersion"/>): signed with the rest,
    /// so the workspace can refuse signed settings that aren't newer than the ones it took last (an old JSON the user once
    /// signed, sent again to undo a later change). Settings signed before versions existed have none: version 0.
    /// </summary>
    [JsonPropertyName("version")] public long Version { get; init; }

    /// <summary>
    /// The members of a shared workspace and what each may see and do there, by area (<see cref="Areas"/>:
    /// <c>{ "robin": { "lists": "change", "calendars": "see" } }</c>). Here, so it's signed with the rest: only a device of
    /// whoever runs the workspace can let a member into more. An area that isn't named is off.
    /// </summary>
    [JsonPropertyName("members")] public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? Members { get; init; }

    /// <summary>What <paramref name="member"/> may see and do. Nothing in a workspace that isn't Open: its content is for its owner's devices.</summary>
    public MemberAccess AccessOf(string member) =>
        Open && Members is not null && Members.TryGetValue(member, out var levels) ? new MemberAccess(levels) : MemberAccess.None;

    /// <summary>When something sealed at <paramref name="now"/> expires: null, never (<see cref="KeepDays"/> unset).</summary>
    public DateTimeOffset? ExpiresFrom(DateTimeOffset now) => KeepDays is { } days ? now.AddDays(days) : null;

    /// <summary>
    /// What may come in from the other workspaces (<see cref="InParts"/>): your busy times, How I work, event titles, About
    /// you, the directory (who's who), your open loops (for a Sealed workspace to link its own to: one task in two places),
    /// the rules for spotting your items and the re-check threshold tuned on the Open workspaces' corrections (how to read,
    /// not what was read; a Sealed one starts from them and then tunes its own). Unset: by openness (<see cref="Incoming"/>).
    /// </summary>
    [JsonPropertyName("in")] public IReadOnlyList<string>? In { get; init; }

    public static readonly string[] InParts = ["busy", "howIWork", "titles", "aboutYou", "directory", "loops", "rules"];

    /// <summary>
    /// What comes in: <see cref="In"/>, or by default everything into an Open workspace and only busy times, How I work and
    /// the rules otherwise.
    /// </summary>
    [JsonIgnore] public IReadOnlyList<string> Incoming => In ?? (Open ? InParts : ["busy", "howIWork", "rules"]);

    /// <summary>
    /// What may also come in for its local model only (docs/orchestrator.md, "A workspace's local model"): parts its cloud
    /// model may not see (your event titles, About you), which never reach the account its cloud model runs on. A job that
    /// carries one runs on the local model; its answer still leaves only cleaned and sealed. Used only when it has a local model.
    /// </summary>
    [JsonPropertyName("localIn")] public IReadOnlyList<string>? LocalIn { get; init; }

    /// <summary>Everything that may come into the workspace: what its cloud model may see, and what only its local model may.</summary>
    [JsonIgnore] public IReadOnlyList<string> Arriving => [.. Incoming.Union(LocalIn ?? [])];

    /// <summary>Whether <paramref name="part"/> (one of <see cref="InParts"/>) may come into this workspace (for either model).</summary>
    public bool Receives(string part) => Arriving.Contains(part);

    /// <summary>Whether its cloud model may see <paramref name="part"/>.</summary>
    public bool CloudReceives(string part) => Incoming.Contains(part);

    /// <summary>Whether only its local model may see <paramref name="part"/>.</summary>
    public bool OnlyLocal(string part) => !Incoming.Contains(part) && (LocalIn ?? []).Contains(part);

    /// <summary>The label what came in as <paramref name="part"/> carries in the workspace's prompts.</summary>
    public static string InLabel(string part) => part switch
    {
        "howIWork" => "delta:lessons",
        "aboutYou" => "delta:about",
        _ => $"delta:{part}",  // delta:busy, delta:titles, delta:directory, delta:loops
    };

    /// <summary>What the workspace's model may see from Delta: your name, the questions Delta asks, and what comes in.</summary>
    [JsonIgnore] public string[] Clearance => ["delta:name", "delta:asked", .. Incoming.Select(InLabel)];

    /// <summary>What its local model may see from Delta: the same, and what may come in for it only (<see cref="LocalIn"/>).</summary>
    [JsonIgnore] public string[] LocalClearance => ["delta:name", "delta:asked", .. Arriving.Select(InLabel)];

    public static readonly string[] OutLevels = ["structure", "cleaned", "full"];
    public static readonly string[] CrossingLevels = ["busy", "labels", "answers"];

    /// <summary>Open: everything reaches Delta in full.</summary>
    [JsonIgnore] public bool Open => Out == "full";

    /// <summary>
    /// Whether a link between one of its loops and one of yours (one task in two places) may tell Delta "related to your
    /// loop 88": unless nothing but busy may cross. Otherwise only the device shows it.
    /// </summary>
    [JsonIgnore] public bool LinksCross => Crossing != "busy";
    public static readonly string[] ActionLevels = ["read", "draft", "act"];

    public static readonly WorkspaceSettings Default = new();

    /// <summary>
    /// The least that can cross: what a workspace falls back to when the settings it kept don't check out (changed on its disk
    /// since it took them), until the user signs settings again. Nothing reaches Delta's model but structure and that it
    /// answered, and nothing comes in.
    /// </summary>
    public static readonly WorkspaceSettings Tightest = new() { Out = "structure", Crossing = "busy", Actions = "read", In = [] };

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public static WorkspaceSettings? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<WorkspaceSettings>(json, Json)?.Normalized();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>Unknown levels become the tightest, names are trimmed and de-duplicated, keeping is 1 to 365 days or no limit.</summary>
    public WorkspaceSettings Normalized() => this with
    {
        Out = OutLevels.Contains(Out) ? Out : "structure",
        Crossing = CrossingLevels.Contains(Crossing) ? Crossing : "busy",
        Actions = ActionLevels.Contains(Actions) ? Actions : "read",
        Names = (Names ?? []).Select(n => n.Trim()).Where(n => n.Length is > 0 and <= 60).Distinct(StringComparer.OrdinalIgnoreCase).Take(500).ToList(),
        KeepDays = KeepDays is { } days ? Math.Clamp(days, 1, 365) : null,
        In = In?.Where(InParts.Contains).Distinct().ToList(),
        LocalIn = LocalIn?.Where(InParts.Contains).Distinct().ToList() is { Count: > 0 } local ? local : null,
        Version = Math.Max(0, Version),
        Members = Members?.Where(m => WorkspaceHub.NamePattern().IsMatch(m.Key)).ToDictionary(m => m.Key,
            m => (IReadOnlyDictionary<string, string>)(m.Value ?? new Dictionary<string, string>())
                .Where(a => Areas.All.Contains(a.Key) && Areas.Rank(a.Value) > 0).ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal),
            StringComparer.Ordinal),
    };

    /// <summary>
    /// True when these settings let more cross than <paramref name="current"/>: more reaching Delta's model (more out, more
    /// crossing, a name that wasn't allowed, more actions), more of the others' coming in, or a member let into more. Where things show and how long
    /// they're kept don't count (Delta enforces those itself).
    /// </summary>
    public bool LooserThan(WorkspaceSettings current) =>
        Array.IndexOf(OutLevels, Out) > Array.IndexOf(OutLevels, current.Out)
        || Array.IndexOf(CrossingLevels, Crossing) > Array.IndexOf(CrossingLevels, current.Crossing)
        || Array.IndexOf(ActionLevels, Actions) > Array.IndexOf(ActionLevels, current.Actions)
        || Names.Any(n => !current.Names.Contains(n, StringComparer.OrdinalIgnoreCase))
        || Incoming.Any(p => !current.Incoming.Contains(p))
        || Arriving.Any(p => !current.Arriving.Contains(p))
        || (Members ?? new Dictionary<string, IReadOnlyDictionary<string, string>>()).Any(m => m.Value.Any(a =>
            Areas.Rank(a.Value) > Areas.Rank(current.Members?.GetValueOrDefault(m.Key)?.GetValueOrDefault(a.Key))));
}

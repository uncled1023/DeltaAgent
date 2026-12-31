using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant;

/// <summary>
/// Which loop: Delta's own engine's by its number, any workspace's by its global id (owner:kind:id, which every loop from
/// Delta now has). What's done to it is sent by the global id when there is one, so it reaches the workspace that owns it.
/// </summary>
/// <summary>Someone who may do a shared workspace's to-dos; <paramref name="Id"/> is as Delta names them ("" for whoever runs it).</summary>
public sealed record LoopDoer(string Id, string Name, bool Me);

/// <summary>Someone else at home; <paramref name="Id"/> is as Delta names them ("" for whoever runs it).</summary>
public sealed record HomePerson(string Id, string Name);

/// <summary>Who does a to-do, to pick: as it's shown, and as Delta takes it.</summary>
public sealed record DoingChoice(string Text, string Doing, string? Person);

/// <summary>The workspaces as the user named them, for labels on items from another workspace.</summary>
public static class Workspaces
{
    /// <summary>Short names (HGC) in capitals, others capitalized (Work).</summary>
    public static string Name(string w) => w.Length <= 4 ? w.ToUpperInvariant() : char.ToUpperInvariant(w[0]) + w[1..];

    private static volatile IReadOnlyDictionary<string, IReadOnlyList<string>> s_shared = new Dictionary<string, IReadOnlyList<string>>();

    /// <summary>Who else sees what's in each part of the shared workspaces, as Delta said (<c>{ "household": { "lists": ["Robin"] } }</c>).</summary>
    public static void TakeSharing(JsonNode? shared) => s_shared = (shared as JsonObject ?? [])
        .SelectMany(w => (w.Value as JsonObject ?? []).Select(a => (Key: $"{w.Key}:{a.Key}",
            Names: (IReadOnlyList<string>)[.. (a.Value as JsonArray ?? []).Select(n => (string?)n).OfType<string>()])))
        .Where(a => a.Names.Count > 0).ToDictionary(a => a.Key, a => a.Names);

    private static volatile IReadOnlyDictionary<string, IReadOnlyList<HomePerson>> s_people = new Dictionary<string, IReadOnlyList<HomePerson>>();

    /// <summary>The same by id and name: an item hidden from some of them names those by id. None from an older Delta.</summary>
    public static void TakePeople(JsonNode? people) => s_people = (people as JsonObject ?? [])
        .SelectMany(w => (w.Value as JsonObject ?? []).Select(a => (Key: $"{w.Key}:{a.Key}",
            People: (IReadOnlyList<HomePerson>)[.. (a.Value as JsonArray ?? []).Select(p => new HomePerson((string?)p?["id"] ?? "", (string?)p?["name"] ?? ""))])))
        .ToDictionary(a => a.Key, a => a.People);

    /// <summary>Who else sees one part of a shared workspace.</summary>
    public static IReadOnlyList<HomePerson> People(string? workspace, string? area) => s_people.GetValueOrDefault($"{workspace}:{area}") ?? [];

    /// <summary>"Robin", "Robin and Sam", "Robin, Sam and Pat".</summary>
    public static string And(IReadOnlyList<string> names) => names.Count < 2 ? string.Concat(names) : $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]}";

    private static volatile IReadOnlyDictionary<string, IReadOnlyList<LoopDoer>> s_doers = new Dictionary<string, IReadOnlyList<LoopDoer>>();

    /// <summary>Who may do each shared workspace's to-dos, as Delta said (<c>{ "household": [{ "id": "robin", "name": "Robin", "me": false }] }</c>).</summary>
    public static void TakeDoers(JsonNode? doers) => s_doers = (doers as JsonObject ?? []).ToDictionary(w => w.Key,
        w => (IReadOnlyList<LoopDoer>)[.. (w.Value as JsonArray ?? []).Select(d => new LoopDoer((string?)d?["id"] ?? "", (string?)d?["name"] ?? "Someone", (bool?)d?["me"] ?? false))]);

    /// <summary>The shared workspace the user can give to-dos in; null when there's none.</summary>
    public static string? DoersPlace => s_doers.FirstOrDefault(w => w.Value.Count > 1).Key;

    /// <summary>Whether an item is the user's alone and there's someone at home to share it with.</summary>
    public static bool CanShare(string? gid) => DoersPlace is { } home && gid?.Split(':') is { Length: 3 } id && id[0] != home;

    /// <summary>Who may do one there, as choices: either (or anyone), each person with the user first, both (or everyone).</summary>
    /// <param name="without">Who won't see it, by id: they can't do it.</param>
    public static IReadOnlyList<DoingChoice> DoingChoices(string? workspace, IReadOnlyCollection<string>? without = null)
    {
        var doers = (s_doers.GetValueOrDefault(workspace ?? "") ?? []).Where(d => without?.Contains(d.Id) != true).ToList();
        if (doers.Count < 2)
        {
            return [];
        }
        var two = doers.Count == 2;
        return [new(two ? "Either of you" : "Anyone", "either", null),
            .. doers.OrderByDescending(d => d.Me).Select(d => new DoingChoice(d.Me ? "You" : d.Name, "one", d.Id)),
            new(two ? "Both of you" : "Everyone", "both", null)];
    }

    /// <summary>"Shared with Robin", for one part (lists, shopping, calendars, money, home) of a workspace; null when it isn't shared.</summary>
    /// <param name="hidden">From whom of them it's hidden (<c>by</c>, <c>from</c>; no from is everyone else): "Shared with Robin, not Sam".</param>
    public static string? SharedWith(string? workspace, string? area, JsonNode? hidden = null)
    {
        if (s_shared.GetValueOrDefault($"{workspace}:{area}") is not { } all)
        {
            return null;
        }
        List<string> not = hidden is JsonObject h ? [.. People(workspace, area)
            .Where(p => h["from"] is JsonArray from ? from.Any(f => (string?)f == p.Id) : p.Id != (string?)h["by"]).Select(p => p.Name)] : [];
        List<string> names = [.. all.Where(n => !not.Contains(n))];
        return names.Count == 0 ? $"Hidden from {And(not)}" : $"Shared with {And(names)}{(not.Count > 0 ? $", not {And(not)}" : "")}";
    }

    /// <summary>Where an item is, as it's said on the item: who it's shared with (Delta says it of the user's own events, on a calendar they share), else its workspace's name; null as with <see cref="Of(JsonObject)"/>.</summary>
    public static string? Of(JsonObject item, string? area) => (string?)item["seen"] is { Length: > 0 } seen ? seen : Of(item) is { } name ? SharedWith((string?)item["workspace"], area, item["hidden"]) ?? name : null;

    /// <summary>An item's workspace's name ("HGC", "Work"); null for Delta's own (Personal) or when it doesn't say.</summary>
    public static string? Of(JsonObject item) => (string?)item["workspace"] is { Length: > 0 } w && w != "personal" ? Name(w) : null;
}

public readonly record struct LoopRef(long Id, string? Gid = null)
{
    public static implicit operator LoopRef(long id) => new(id);

    /// <summary>The same loop (by global id when it has one).</summary>
    public bool Is(JsonNode? item) => Gid is { } gid ? (string?)item?["gid"] == gid : Id != 0 && Offline.Overlay.Id(item?["id"]) == Id;
}

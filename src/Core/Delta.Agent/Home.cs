using System.Text.Json.Nodes;
using Delta.Workspaces;

namespace Delta.Agent;

/// <summary>Home Assistant's home zone: where home is, and how far it reaches (metres, when it says).</summary>
public sealed record HomeZone(double Lat, double Lon, double? Radius);

/// <summary>What Home Assistant's own assistant made of a sentence: its answer, whether it understood, and what it touched.</summary>
public sealed record HomeConversation(string Speech, bool Ok, IReadOnlyList<string> Entities);

/// <summary>
/// The house, as Delta reads it. An engine reads its own Home Assistant (a workspace's connector). Delta without one has no
/// Home Assistant of its own (docs/orchestrator.md: connectors are per workspace): it asks the house's workspace (<see cref="DeltaOptions.House"/>; the
/// <c>home</c> and <c>errands</c> calls, <see cref="Delta.Workspaces.Spoke.WorkspaceCalls"/>), which answers from its own.
/// </summary>
public sealed class Home(DeltaOptions options, HomeAssistant ha, IServiceProvider services, ILogger<Home> log)
{
    /// <summary>How long a call to the house's workspace may take.</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    /// <summary>Where home is. Null when it isn't known (or can't be asked just now).</summary>
    public async Task<HomeZone?> ZoneAsync(CancellationToken ct)
    {
        var ask = new JsonObject { ["what"] = "zone" };
        var zone = options.Engine ? (await AnswerAsync(ha, ask, mayAct: false, ct)).Result : await AskAsync("home", ask, ct);
        return (double?)zone?["lat"] is { } lat && (double?)zone?["lon"] is { } lon ? new HomeZone(lat, lon, (double?)zone?["radius"]) : null;
    }

    /// <summary>Everyone Home Assistant tracks, and whether they're home. Null when it can't be asked.</summary>
    public async Task<IReadOnlyList<HomePerson>?> PeopleAsync(CancellationToken ct)
    {
        var ask = new JsonObject { ["what"] = "people" };
        var answer = options.Engine ? (await AnswerAsync(ha, ask, mayAct: false, ct)).Result : await AskAsync("home", ask, ct);
        return answer?["people"] is JsonArray people
            ? [.. people.OfType<JsonObject>().Select(p => new HomePerson((string?)p["name"] ?? "", (bool?)p["home"]))] : null;
    }

    /// <summary>Home Assistant's own assistant on <paramref name="text"/>. Null when it can't be asked.</summary>
    public async Task<HomeConversation?> ConverseAsync(string text, CancellationToken ct)
    {
        if (options.Engine)
        {
            var (speech, ok, entities) = await ha.ConverseAsync(text, ct);
            return new HomeConversation(speech, ok, entities);
        }
        return await AskAsync("home", new JsonObject { ["what"] = "converse", ["text"] = text }, ct) is { } r
            ? new HomeConversation((string?)r["speech"] ?? "", (bool?)r["ok"] == true,
                [.. (r["entities"] as JsonArray ?? []).Select(e => (string?)e).OfType<string>()])
            : null;
    }

    /// <summary>The house's workspace's answer to <paramref name="op"/>, for Delta without an engine. Null: none.</summary>
    public async Task<JsonNode?> AskAsync(string op, JsonObject input, CancellationToken ct)
    {
        if (options.Engine || services.GetService(typeof(WorkspaceHub)) is not WorkspaceHub hub)
        {
            return null;
        }
        var answer = await hub.CallAsync(options.House, op, input, ct, Wait);
        if (answer.Result is null)
        {
            log.LogDebug("The {Workspace} workspace didn't answer {Op}: {Problem}", options.House, op, answer.Problem ?? answer.ForDelta);
        }
        return answer.Result;
    }

    /// <summary>
    /// Every Open, connected workspace's answer to <paramref name="op"/> (the user's own first, then the house's), asked at once, for what's the
    /// user's in each of them (their lists and errands); one that doesn't answer is left out. None for an engine.
    /// </summary>
    public async Task<IReadOnlyList<(string Workspace, JsonNode Result)>> AskEveryAsync(string op, JsonObject input, CancellationToken ct)
    {
        if (options.Engine || services.GetService(typeof(WorkspaceHub)) is not WorkspaceHub hub)
        {
            return [];
        }
        var names = hub.Linked().Where(l => l.Open && hub.Online(l.Name)).Select(l => l.Name)
            .OrderBy(n => WhereThingsGo.Order(options, n)).ThenBy(n => n, StringComparer.Ordinal).ToList();
        var answers = await Task.WhenAll(names.Select(n => hub.CallAsync(n, op, (JsonObject)input.DeepClone(), ct, Wait)));
        var list = new List<(string, JsonNode)>();
        foreach (var (name, answer) in names.Zip(answers))
        {
            if (answer.Result is { } result)
            {
                list.Add((name, result));
            }
            else
            {
                log.LogDebug("The {Workspace} workspace didn't answer {Op}: {Problem}", name, op, answer.Problem ?? answer.ForDelta);
            }
        }
        return list;
    }

    /// <summary>The <c>home</c> call, answered by an engine from its Home Assistant (zone, or converse when it may act).</summary>
    public static async Task<(JsonNode? Result, string Problem)> AnswerAsync(HomeAssistant ha, JsonObject input, bool mayAct, CancellationToken ct)
    {
        switch ((string?)input["what"])
        {
            case "zone":
                var a = (await ha.GetStateAsync("zone.home", ct))?["attributes"];
                return a is null ? (null, "Its Home Assistant has no home zone.")
                    : (new JsonObject { ["lat"] = a["latitude"]?.DeepClone(), ["lon"] = a["longitude"]?.DeepClone(), ["radius"] = a["radius"]?.DeepClone() }, "");
            case "people":
                return (new JsonObject { ["people"] = AtHome.FromStates(await ha.GetStatesAsync(ct)) }, "");
            case "converse" when !mayAct:
                return (null, "It may only read for Delta, and a home command may change the house.");
            case "converse":
                var (speech, ok, entities) = await ha.ConverseAsync((string?)input["text"] ?? "", ct);
                return (new JsonObject { ["speech"] = speech, ["ok"] = ok, ["entities"] = new JsonArray([.. entities.Select(e => (JsonNode)e)]) }, "");
            default:
                return (null, $"It doesn't know home \"{(string?)input["what"]}\".");
        }
    }
}

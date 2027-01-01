using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic.Models.Messages;
using Delta.Agent.Compartments;
using Delta.Workspaces;

namespace Delta.Agent;

/// <summary>
/// Without an engine of its own (docs/orchestrator.md: Delta is only the orchestrator), chat's tools on the user's data run in
/// the workspaces that hold it, across every one of them as before the move:
/// <list type="bullet">
/// <item>The tools offered are every Open, connected workspace's together (each asked for its list in the background), so
/// HGC's mail is searched as Personal's is.</item>
/// <item>A tool that only reads (<see cref="ToolAccess"/>) runs in every Open, connected workspace that has it, and their
/// answers are joined, one heading per workspace, each carrying its own workspace's label.</item>
/// <item>A tool that acts, or drafts, runs in one workspace: the one the model names in its <c>workspace</c> input (offered
/// when more than one may do it), else where such things go: the house's for its devices and the shopping list, the default
/// for everything else (<see cref="WhereThingsGo"/>).</item>
/// <item>What the turn carries goes with it: the user's words, the files attached to their message for a tool that keeps
/// them, and the cards a tool makes there (a draft, packages) come back to show under the reply.</item>
/// <item>A workspace that isn't connected isn't offered, and the model is told it isn't (<see cref="WorkspacesNow"/>).</item>
/// </list>
/// </summary>
public sealed partial class DeltaTools
{
    /// <summary>
    /// Delta's own tools, whatever runs the engine: the phone, its memory (About you, How I work, suggestions), the habits it
    /// sees across workspaces, reminders at places (where you are is Delta's), what it noticed, and asking the workspaces.
    /// Without an engine of its own, every other tool runs in the workspaces the data is in.
    /// </summary>
    public static readonly HashSet<string> DeltaOwn =
    [
        "setAlarm", "setTimer", "setReminder", "phoneSetting", "remember", "rememberRule", "searchMemory", "mySuggestions",
        "yourDetails", "proposeDetail",
        "answerSuggestions", "myPatterns", "remindAtPlace", "placeReminders", "noticed", "guestsOver",
        "askWorkspace", "workspaceTools", "workspaceTool", "searchWorkspaces", "workspaceItem", ShareTool, HideTool, TheirCalendarTool, ShareTripTool, ShareDeliveryTool, SharePersonTool, ShareGoalTool, TheirGoalTool,
        // The user's goals are Delta's (GoalsApi): in a workspace they'd be kept where no page shows them.
        "myGoals", "createGoal", "updateGoal", "linkToGoal",
        // Your calendar and plans from every workspace at once (each one's from the picture), and calendars shared with you.
        "getCalendarEvents", "freeEvenings", "theirCalendar", "trips",
        // Birthdays of everyone every workspace knows (the directory) and every workspace's birthdays calendar.
        "upcomingBirthdays",
        // From where you are, or home: Delta's. The traffic comes through a workspace's Maps key (LiveRoutes).
        "travelTime",
    ];

    /// <summary>Remembers something about the house (<see cref="HouseFacts"/>): done only in the house's workspace, and offered only when it has one.</summary>
    public const string HouseMemory = "rememberForHouse";

    /// <summary>Tools that read what came with the user's message (pictures, PDFs, files): they're sent with the tool call.</summary>
    public static readonly IReadOnlySet<string> TakesAttachments = new HashSet<string>(StringComparer.Ordinal) { "saveNote" };

    /// <summary>How long a workspace's list of tools is kept before it's asked again (in the background).</summary>
    public static readonly TimeSpan RemoteToolsFor = TimeSpan.FromMinutes(10);

    /// <summary>How soon a workspace is asked again after its list couldn't be had, or it said it has none for Delta yet.</summary>
    public static readonly TimeSpan RemoteRetry = TimeSpan.FromMinutes(1);

    /// <summary>The input forwarded tools that act take to say which workspace to do it in.</summary>
    public const string WorkspaceInput = "workspace";

    /// <summary>The input a tool takes to put something new in the house's workspace: the user's own words that make it for everyone.</summary>
    public const string EveryoneInput = "forEveryone";

    /// <summary>A workspace's list of tools, until when it's good, and for which of its settings (what it may do) it was made.</summary>
    private sealed record Listed(DateTimeOffset Until, string Settings, IReadOnlyList<Tool> Tools);

    private readonly ConcurrentDictionary<string, Listed> _listed = new();
    private readonly Dictionary<string, Task> _refreshing = [];
    private readonly ConcurrentDictionary<string, DateTimeOffset> _restUntil = new();
    private readonly Lock _refreshGate = new();

    /// <summary>Whether <paramref name="name"/> runs in the workspaces rather than here.</summary>
    private bool Forwarded(string name) => !_options.Engine && _hub is not null && !DeltaOwn.Contains(name);

    /// <summary>The Open workspaces linked to Delta, with their settings: the default first, the house's, then by name.</summary>
    private List<(string Name, WorkspaceSettings Settings)> OpenWorkspaces() => _hub is null ? [] : [.. _hub.Links()
        .Select(l => (l.Name, Settings: _hub.SettingsOf(l.Name))).Where(w => w.Settings.Open)
        .OrderBy(w => WhereThingsGo.Order(_options, w.Name)).ThenBy(w => w.Name, StringComparer.Ordinal)];

    /// <summary>What a workspace's list of tools depends on: whether it's Open and what it may do.</summary>
    private static string ListKey(WorkspaceSettings settings) => $"{settings.Open}:{settings.Actions}";

    /// <summary>
    /// The tools a workspace offers Delta: its own list, while it's for its current settings; until it has sent one, this
    /// program's (every engine is the same program) that its settings let Delta run there.
    /// </summary>
    private IReadOnlyList<Tool> ToolsOf(string workspace, WorkspaceSettings settings)
    {
        var tools = _listed.TryGetValue(workspace, out var listed) && listed.Settings == ListKey(settings) ? listed.Tools
            : [.. EngineTools.Where(t => ToolAccess.Allowed(settings.Actions, t.Name))];
        return _options.HasHouse && workspace == _options.House ? tools : [.. tools.Where(t => t.Name != HouseMemory)];
    }

    /// <summary>This program's tools that run where the data is (an engine's), without Delta's own or the house's.</summary>
    public IReadOnlyList<Tool> EngineTools =>
        [.. _own.Select(t => t.TryPickTool(out var tool) ? tool : null).OfType<Tool>().Where(t => !DeltaOwn.Contains(t.Name))];

    /// <summary>
    /// Asks each Open, connected workspace whose list is old (<see cref="RemoteToolsFor"/>) or made for other settings for its
    /// tools, in the background: chat goes on with the lists it has and never waits for one. The task ends when the asking
    /// started now (or already under way) is done, for a caller that wants the new lists.
    /// </summary>
    public Task RefreshRemoteAsync()
    {
        if (_options.Engine || _hub is null)
        {
            return Task.CompletedTask;
        }
        var now = DateTimeOffset.UtcNow;
        var running = new List<Task>();
        lock (_refreshGate)
        {
            foreach (var (name, settings) in OpenWorkspaces())
            {
                if (_refreshing.TryGetValue(name, out var already))
                {
                    running.Add(already);
                    continue;
                }
                var key = ListKey(settings);
                var fresh = _listed.TryGetValue(name, out var listed) && listed.Settings == key && now < listed.Until;
                if (fresh || !_hub.Online(name) || _restUntil.TryGetValue(name, out var rest) && now < rest)
                {
                    continue;
                }
                var task = Task.Run(() => ListToolsAsync(name, key));
                _refreshing[name] = task;
                running.Add(task);
            }
        }
        return Task.WhenAll(running);
    }

    /// <summary>One workspace's list of tools, kept for the settings it was asked under.</summary>
    private async Task ListToolsAsync(string name, string key)
    {
        try
        {
            using var limit = new CancellationTokenSource(WorkspaceHub.GatherWait + TimeSpan.FromSeconds(5));
            var answer = await _hub!.CallAsync(name, "tools", [], limit.Token, WorkspaceHub.GatherWait);
            if (answer.Result?["tools"] is JsonArray listed)
            {
                var tools = new List<Tool>();
                foreach (var t in listed.OfType<JsonObject>())
                {
                    if ((string?)t["name"] is not { Length: > 0 } tool || DeltaOwn.Contains(tool) || t["input_schema"] is not JsonObject schema)
                    {
                        continue;
                    }
                    tools.Add(new Tool
                    {
                        Name = tool,
                        Description = (string?)t["description"] ?? "",
                        InputSchema = JsonSerializer.Deserialize<InputSchema>(schema.ToJsonString())!,
                    });
                }
                _listed[name] = new Listed(DateTimeOffset.UtcNow + RemoteToolsFor, key, tools);
                _restUntil.TryRemove(name, out _);
            }
            else if (answer.Problem is null)
            {
                // It answered, with none for Delta (its engine isn't running yet): nothing is offered that would only fail,
                // and it's asked again soon.
                _listed[name] = new Listed(DateTimeOffset.UtcNow + RemoteRetry, key, []);
            }
            else
            {
                _restUntil[name] = DateTimeOffset.UtcNow + RemoteRetry;  // not reached: what it had stays, and it's asked again soon
            }
        }
        catch (Exception)
        {
            // In the background, nobody waits on it: what it had stays, and it's asked again soon.
            _restUntil[name] = DateTimeOffset.UtcNow + RemoteRetry;
        }
        finally
        {
            lock (_refreshGate)
            {
                _refreshing.Remove(name);
            }
        }
    }

    /// <summary>
    /// The tools the chat model sees: Delta's own, and the house through Home Assistant's tools (<see cref="HomeTools"/>)
    /// once they're loaded. Then <c>homeControl</c> (one sentence to HA's built-in agent) is left out: it stays for the
    /// watch's instant commands, routines and the weather, and the model uses HA's typed tools. Without an engine here, Delta's
    /// own and every Open, connected workspace's together (<see cref="Forwardable"/>). Whose calendars are shared is filled in
    /// (<see cref="WithShared"/>).
    /// </summary>
    public IReadOnlyList<ToolUnion> Definitions => WithShared(
        !_options.Engine && _hub is not null
            ? [.. _own.Where(t => t.TryPickTool(out var tool) && DeltaOwn.Contains(tool.Name) && (tool.Name != HideTool || _hides?.Invoke()?.Possible == true) && (tool.Name != TheirCalendarTool || _calendarShares?.Invoke()?.MayChangeTheirs == true) && (tool.Name != ShareTripTool || _tripShares?.Invoke()?.With.Count > 0) && (tool.Name != ShareDeliveryTool || _deliveryShares?.Invoke()?.With.Count > 0) && (tool.Name != SharePersonTool || _personShares?.Invoke()?.With.Count > 0) && (tool.Name != ShareGoalTool || _goalShares?.Invoke()?.With.Count > 0) && (tool.Name != TheirGoalTool || _others?.GoalsOfOthers().Any(g => g.Together) == true) && (tool.Name != ShareTool || _shares?.Invoke()?.Possible == true)), .. Forwardable()]
        : _homeTools is { Loaded: true } home
            ? [.. _own.Where(t => !(t.TryPickTool(out var tool) && tool.Name == "homeControl")), .. home.Definitions]
            : _own);

    /// <summary>
    /// Every Open, connected workspace's tools, once each (the default workspace's first). Where workspaces describe one
    /// differently (their own lists, their own desks), each one's description is added. A tool that acts or drafts that
    /// another workspace than the default may run takes a <see cref="WorkspaceInput"/> naming the ones that may.
    /// </summary>
    private List<ToolUnion> Forwardable()
    {
        var order = new List<string>();
        var offered = new Dictionary<string, (Tool Tool, List<string> In, StringBuilder Also)>(StringComparer.Ordinal);
        foreach (var (name, settings) in OpenWorkspaces().Where(w => _hub!.Online(w.Name)))
        {
            foreach (var tool in ToolsOf(name, settings).Where(t => !DeltaOwn.Contains(t.Name)))
            {
                if (offered.TryGetValue(tool.Name, out var known))
                {
                    known.In.Add(name);
                    if (tool.Description != known.Tool.Description)
                    {
                        known.Also.Append(CultureInfo.InvariantCulture, $" In {name}: {tool.Description}");
                    }
                    continue;
                }
                order.Add(tool.Name);
                offered[tool.Name] = (tool, [name], new StringBuilder());
            }
        }
        var list = new List<ToolUnion>(order.Count);
        foreach (var name in order)
        {
            var (tool, workspaces, also) = offered[name];
            var described = also.Length > 0 ? tool with { Description = tool.Description + also } : tool;
            var usual = WhereThingsGo.ForTool(_options, name);
            if (!ToolAccess.OnlyReads(name) && (workspaces.Count > 1 || workspaces[0] != usual))
            {
                var properties = (described.InputSchema.Properties ?? new Dictionary<string, JsonElement>()).ToDictionary(p => p.Key, p => p.Value);
                var fallback = workspaces.Contains(usual) ? usual : Instead(name, workspaces) is [var only] ? only : null;
                properties[WorkspaceInput] = JsonSerializer.SerializeToElement(new
                {
                    type = "string",
                    description = $"Which workspace to do it in: {string.Join(" or ", workspaces)}"
                        + (fallback is null ? " (say which)" : $" (default {fallback}"
                            + (_options.HasHouse && name is "addTodo" or "completeTodo" ? $", or the one whose list it names" : "") + ")"),
                    @enum = workspaces,
                });
                if (workspaces.Contains(_options.House) && WhereThingsGo.NeedsWords(_options, name, _options.House))
                {
                    properties[EveryoneInput] = JsonSerializer.SerializeToElement(new
                    {
                        type = "string",
                        description = $"To do it in {_options.House}: the user's own words, exactly as they said them, that make it for everyone at home "
                            + "(\"our list\", \"both of us\", or their yes to your offer). Without such words, leave it out: it's kept private.",
                    });
                }
                described = described with { InputSchema = new InputSchema { Properties = properties, Required = described.InputSchema.Required } };
            }
            list.Add(described);
        }
        return list;
    }

    /// <summary>What a workspace said when Delta ran one of its tools: its output and the cards it made, or why there's none.</summary>
    private sealed record Ran(string Workspace, string? Output, string? Problem, JsonArray Cards);

    /// <summary>The call Delta makes to run <paramref name="name"/>: its input, the user's words and, for a tool that keeps them, the attached files.</summary>
    private JsonObject ToolCall(string name, IReadOnlyDictionary<string, JsonElement> input)
    {
        var given = JsonNode.Parse(JsonSerializer.Serialize(input.Where(kv => kv.Key is not (WorkspaceInput or EveryoneInput)).ToDictionary(kv => kv.Key, kv => kv.Value))) as JsonObject ?? [];
        var call = new JsonObject { ["tool"] = name, ["input"] = given, ["said"] = Heard.Value };
        if (TakesAttachments.Contains(name) && Attachments.Value is { Count: > 0 } attached)
        {
            call["attachments"] = AttachmentsJson(attached);
        }
        return call;
    }

    /// <summary>Runs a tool in one workspace (its <c>tool</c> call). Nothing is noted here: the caller takes the answer in order.</summary>
    private async Task<Ran> CallToolAsync(string workspace, JsonObject call, CancellationToken ct)
    {
        var answer = await _hub!.CallAsync(workspace, "tool", (JsonObject)call.DeepClone(), ct);
        if (answer.Result is not JsonObject result || result["output"] is not { } output)
        {
            return new Ran(workspace, null, answer.Problem ?? (answer.ForDelta.Length > 0 ? answer.ForDelta : $"the {workspace} workspace didn't answer."), []);
        }
        var text = output is JsonValue value && value.TryGetValue<string>(out var said) ? said : output.ToJsonString();
        return new Ran(workspace, text, null, result["cards"] as JsonArray ?? []);
    }

    /// <summary>What a workspace's tool said carries that workspace's label, and its cards go under the reply, marked as its.</summary>
    private void Took(Ran ran)
    {
        Carried(Label.Of(ran.Workspace));
        foreach (var card in ran.Cards.OfType<JsonObject>())
        {
            if ((string?)card["kind"] is { Length: > 0 } kind && card["data"] is JsonObject data)
            {
                AddCard(kind, (JsonObject)data.DeepClone(), ran.Workspace);
            }
        }
    }

    /// <summary>
    /// A tool that only reads, in every Open, connected workspace that has it. With more than one Open workspace, each one's
    /// answer goes under its name (so a follow-up that acts can say which); one that isn't connected is said to be missing.
    /// </summary>
    private async Task<string> ReadEverywhereAsync(string name, IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
    {
        var open = OpenWorkspaces();
        var targets = open.Where(w => _hub!.Online(w.Name) && ToolsOf(w.Name, w.Settings).Any(t => t.Name == name)).Select(w => w.Name).ToList();
        var away = open.Where(w => !_hub!.Online(w.Name) && ToolsOf(w.Name, w.Settings).Any(t => t.Name == name)).Select(w => w.Name).ToList();
        if (targets.Count == 0)
        {
            return away.Count > 0
                ? $"Failed: {Listing(away)} {(away.Count == 1 ? "isn't" : "aren't")} connected right now, so this can't be read until {(away.Count == 1 ? "it's" : "they're")} back."
                : $"Failed: no workspace has {name} for Delta.";
        }
        var call = ToolCall(name, input);
        var ran = await Task.WhenAll(targets.Select(w => CallToolAsync(w, call, ct)));
        var parts = new List<string>();
        foreach (var r in ran)
        {
            if (r.Output is not null)
            {
                Took(r);
            }
            var text = r.Output ?? $"Failed: {r.Problem}";
            parts.Add(open.Count > 1 ? $"From the {r.Workspace} workspace:\n{text}" : text);
        }
        if (ran.Any(r => r.Output is not null && !r.Output.StartsWith("Failed", StringComparison.Ordinal)))
        {
            RecordAction(name, input);
        }
        var joined = string.Join("\n\n", parts);
        return away.Count == 0 ? joined
            : $"{joined}\n\n({Listing(away)} {(away.Count == 1 ? "isn't" : "aren't")} connected right now, so what's there isn't included.)";
    }

    /// <summary>
    /// The workspaces a tool may work in without being told, when the usual one can't. With a house of its own, the user's
    /// own things never end up there for want of a better place (others see it), nor its shopping in a list only they see;
    /// a device is wherever it can be reached.
    /// </summary>
    private List<string> Instead(string tool, IReadOnlyList<string> able) =>
        !_options.HasHouse || WhereThingsGo.IsHomeTool(tool) ? [.. able]
        : WhereThingsGo.ForTool(_options, tool) == _options.House ? []
        : [.. able.Where(w => w != _options.House)];

    /// <summary>
    /// The workspace a tool works in when none is named (<see cref="WhereThingsGo"/>): for an item on a list only one other
    /// workspace has ("chores" is Household's), that one. Reminders are always the user's own.
    /// </summary>
    private string Usual(string tool, IReadOnlyDictionary<string, JsonElement> input, IReadOnlyList<string> able)
    {
        var list = tool is "addTodo" or "completeTodo" ? Str(input, "list") : null;
        return _options.HasHouse && list is { Length: > 0 } && !WhereThingsGo.IsShopping(list) && !list.Trim().Equals("reminders", StringComparison.OrdinalIgnoreCase)
            && _listPlaces?.Of(list, w => able.Contains(w)) is { Workspace: { } its } && able.Contains(its)
            ? its : WhereThingsGo.ForTool(_options, tool, list);
    }

    /// <summary>
    /// A tool that acts (or drafts), in one workspace: the one named in its <see cref="WorkspaceInput"/>, else the usual one
    /// for it (or, when that can't, the only other it may go to). What it says carries that workspace's label.
    /// </summary>
    private async Task<string> RunInWorkspaceAsync(string name, IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct, bool record = true)
    {
        var open = OpenWorkspaces();
        var able = open.Where(w => ToolsOf(w.Name, w.Settings).Any(t => t.Name == name)).Select(w => w.Name).ToList();
        // A package someone else at home shares: whoever sees it may say they have it, whatever else they may do there.
        if (name == "pickedUp" && Str(input, "match") is { } match
            && (match.Trim(' ', '[').StartsWith(HouseTripProjector.Prefix, StringComparison.Ordinal) || !able.Contains(_options.DefaultWorkspace) && Str(input, WorkspaceInput) is not { Length: > 0 })
            && await TheirsArrivedAsync(match, ct) is { } said)
        {
            return said;
        }
        var usual = Usual(name, input, able);
        var instead = Instead(name, able);
        string workspace;
        if (Str(input, WorkspaceInput)?.Trim().ToLowerInvariant() is { Length: > 0 } named)
        {
            if (open.All(w => w.Name != named))
            {
                return _hub!.Link(named) is not null
                    ? $"Failed: the {named} workspace is Sealed: its tools are its own. Ask it with askWorkspace instead."
                    : $"Failed: there's no Open workspace \"{named}\"{(open.Count > 0 ? $" (there's {Listing([.. open.Select(w => w.Name)])})" : "")}.";
            }
            if (!able.Contains(named))
            {
                var actions = open.First(w => w.Name == named).Settings.Actions;
                return $"Failed: the {named} workspace may not do that for Delta (it may only {(actions == ToolAccess.Draft ? "read and draft" : "read")})"
                    + (able.Count > 0 ? $"; {Listing(able)} may." : ".");
            }
            workspace = named;
        }
        else if (able.Contains(usual) || able.Count == 0)
        {
            workspace = usual;
        }
        else if (instead.Count == 1)
        {
            workspace = instead[0];
        }
        else if (instead.Count == 0)
        {
            return usual == _options.House
                ? $"Failed: this goes in the {usual} workspace, where you may not do it. {Listing(able)} may, but the others at home wouldn't see it there: "
                    + $"ask {_options.You.Name} before doing it there with the {WorkspaceInput} input."
                : $"Failed: {_options.You.Name} has no workspace of their own that can do this, only {_options.House}, which others at home may see. "
                    + $"Ask before putting it there with the {WorkspaceInput} input.";
        }
        else
        {
            return $"Failed: say which workspace to do it in ({Listing(able)}), with the {WorkspaceInput} input.";
        }
        // Others at home see what's in the house's: something new goes there only on the user's own word. Else it's kept private.
        var unclear = false;
        if (Heard.Value is not null && WhereThingsGo.NeedsWords(_options, name, workspace, Str(input, "list")) && !SaidForEveryone(input)
            && !(usual == workspace && UserSaid(Str(input, "list"))))  // they named a list only the house has
        {
            var own = _options.DefaultWorkspace;
            if (!able.Contains(own) || name == "addTodo" && Str(input, "list") is { Length: > 0 } list && _listPlaces?.Of(list, w => able.Contains(w)) is { Workspace: { } its } && its != own)
            {
                return $"Failed: not done. Others at home see what's in {workspace}, and nothing {_options.You.Name} said makes this for everyone. Ask whether it is; "
                    + $"on their yes, do it again with their words in {EveryoneInput}.";
            }
            (workspace, unclear) = (own, true);
            input = input.Where(kv => kv.Key != "doing").ToDictionary(kv => kv.Key, kv => kv.Value);  // who at home does it
        }
        if (_options.DryRunTools && (OutsideEffects.Contains(name) || HomeTools.IsHaName(name) && !HomeTools.ReadsOnly(name)))
        {
            return $"(Dry run: nothing was done.) {name} in {workspace} {JsonSerializer.Serialize(input)}. Answer as if it worked.";
        }
        var ran = await CallToolAsync(workspace, ToolCall(name, input), ct);
        if (ran.Output is not { } text)
        {
            return $"Failed: {ran.Problem}";
        }
        Took(ran);
        // What's hidden from the others at home is on the user's own list, not the house's.
        if (name is "gotShopping" or "removeShopping" && _options.HasHouse && workspace == _options.House && Str(input, WorkspaceInput) is not { Length: > 0 }
            && text.Contains(NotOnTheList, StringComparison.Ordinal) && able.Contains(_options.DefaultWorkspace)
            && await CallToolAsync(_options.DefaultWorkspace, ToolCall(name, input), ct) is { Output: { } mine } theirs && !mine.StartsWith("Failed", StringComparison.Ordinal))
        {
            Took(theirs);
            text = $"On the shared list: {(text.StartsWith("Failed: ", StringComparison.Ordinal) ? text["Failed: ".Length..] : text)} On the list only {_options.You.Name} sees: {mine}";
        }
        // None of the user's own: one the others at home share with them, or the house's.
        if (name == "pickedUp" && _options.HasHouse && workspace != _options.House && Str(input, WorkspaceInput) is not { Length: > 0 } && text.StartsWith(NoPackage, StringComparison.Ordinal))
        {
            if (await TheirsArrivedAsync(Str(input, "match") ?? "", ct) is { } arrived)
            {
                return arrived;
            }
            if (able.Contains(_options.House) && await CallToolAsync(_options.House, ToolCall(name, input), ct) is { Output: { } there } house)
            {
                Took(house);
                text = there;
            }
        }
        if (record && !text.StartsWith("Failed", StringComparison.Ordinal))
        {
            RecordAction(name, input);
            text += WhoSeesIt(name, workspace, unclear);
        }
        return text;
    }

    /// <summary>What <c>pickedUp</c> says when nothing it knows of was meant.</summary>
    private const string NoPackage = "No waiting package matched.";

    /// <summary>Marks a package someone else at home shares, by its id or words in it. Null: none of theirs is meant.</summary>
    private async Task<string?> TheirsArrivedAsync(string said, CancellationToken ct)
    {
        if (_deliveryShares?.Invoke() is not { } shares || shares.FindTheirs(said) is not { Count: > 0 } found)
        {
            return null;
        }
        Carried(Label.Of(_options.House));
        if (found.Count > 1)
        {
            return "Which one? Ask the user, then give its id:\n" + string.Join("\n", found.Select(f => $"- {f.Gid.Local}: {f.Package.What}"));
        }
        var (package, gid) = found[0];
        return await shares.GotTheirsAsync(gid, ct) is { Length: > 0 } problem ? $"Failed: {problem}" : $"Marked picked up: {package.What}. {package.Theirs!.Name}'s Delta knows.";
    }

    /// <summary>
    /// Whether the user's own words make it for everyone: the ones the model quotes, which must be theirs and more than the
    /// thing's own name ("dinner with Robin" doesn't share the dinner).
    /// </summary>
    private static bool SaidForEveryone(IReadOnlyDictionary<string, JsonElement> input) =>
        Str(input, EveryoneInput) is { Length: > 0 } quote && UserSaid(quote)
            && !WhereThingsGo.Said(quote, [Str(input, "what"), Str(input, "item"), Str(input, "summary"), Str(input, "title")]);

    /// <summary>
    /// For something new kept in the user's own workspace while there's someone to share it with: who sees it, and when to offer
    /// to share it. <paramref name="unclear"/>: it was to go in the house's, without the user's word for it.
    /// </summary>
    private string WhoSeesIt(string tool, string workspace, bool unclear)
    {
        var user = _options.You.Name;
        var offer = tool is "trackLoop" or "saveNote" && _shares?.Invoke() is { Possible: true } shares
            ? string.Join(" or ", shares.With.Where(p => p.Id != _options.Person).Select(p => p.Name)) : "";
        if (unclear)
        {
            return $"\n(Kept in {workspace}, where only {user} sees it: nothing they said makes it for everyone at home. Say so, and "
                + (offer.Length > 0 ? $"offer to share it with {offer} ({ShareTool})." : $"ask before adding it in {_options.House} too.") + ")";
        }
        return offer.Length > 0 && workspace == _options.DefaultWorkspace
            ? $"\n(Only {user} sees it. If it may well concern {offer} too and {user} didn't say whose it is, say it's only theirs and offer to share it. If it's plainly their own, don't.)" : "";
    }

    /// <summary>"personal", "personal and hgc", "a, b and c".</summary>
    private static string Listing(IReadOnlyList<string> names) =>
        names.Count <= 1 ? string.Join("", names) : $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]}";

    // ---- what the model is told about the workspaces -----------------------------------------------------------------

    /// <summary>The linked workspaces' names (for the words that call for the workspace tools, <see cref="ToolCatalog"/>).</summary>
    public IReadOnlyList<string> WorkspaceNames => _hub?.Links().Select(l => l.Name).ToList() ?? [];

    /// <summary>The linked workspaces whose content isn't to be read aloud ("Speak aloud" off).</summary>
    public IReadOnlyList<string> Unspoken => _hub?.Links().Select(l => l.Name).Where(n => !_hub.SettingsOf(n).Speak).ToList() ?? [];

    /// <summary>
    /// For the system prompt's fixed part: which workspaces there are, Open or Sealed, what Delta may do in each, and which is
    /// the default, from the hub's links and each one's signed settings. Changes only when those do (the prompt's cache holds).
    /// Empty without workspaces.
    /// </summary>
    public string WorkspacesPrompt()
    {
        if (_hub is null || _hub.Links() is not { Count: > 0 } links)
        {
            return "";
        }
        var user = _options.You.Name;
        var sb = new StringBuilder($"{user}'s data is kept in workspaces, separate programs linked to you: ");
        sb.Append(string.Join("; ", links.Select(l =>
        {
            var s = _hub.SettingsOf(l.Name);
            var what = !s.Open ? "Sealed: you never see its data"
                : s.Actions switch
                {
                    ToolAccess.Act => "Open: you see its data in full, and may act in it",
                    ToolAccess.Draft => "Open: you see its data in full, and may draft in it but not act",
                    _ => "Open: you see its data in full, and may only read it",
                };
            return $"{l.Name} ({what}{(l.Name == _options.DefaultWorkspace ? "; the default" : l.Name == _options.House ? "; the house" : "")})";
        }))).Append(".\n");
        if (!_options.Engine)
        {
            sb.Append("Your tools on mail, texts, to-dos, notes, people, trips, packages, money and the house read every Open workspace at once, ")
              .Append("each workspace's part under its name. A tool that changes something (or drafts) works in the default workspace unless ")
              .Append($"you name another in its {WorkspaceInput} input: use the workspace the item came from.\n");
        }
        if (!_options.Engine && _options.HasHouse && links.Any(l => l.Name == _options.House))
        {
            var (house, own) = (_options.House, _options.DefaultWorkspace);
            var with = _sharing?.All().GetValueOrDefault(house) is { Count: > 0 } areas
                ? $"shared with {string.Join("; ", areas.SelectMany(a => a.Value.Select(name => (name, a.Key))).GroupBy(p => p.name).Select(g => $"{g.Key} ({string.Join(", ", g.Select(p => p.Key).Order(StringComparer.Ordinal))})"))}"
                : "others at home may see what's in it";
            sb.Append($"{house} is the house's: {with}. The shopping list and the home's devices work there without ")
              .Append($"naming it. {user}'s own things stay out of it: ")
              .Append(links.Any(l => l.Name == own) ? $"to-dos, notes, reminders and events go in {own}" : $"{user} has no {own} workspace yet, so ask before putting a to-do, note or event anywhere")
              .Append($". Name {house} for one only when {user} says it's for everyone (\"our list\", \"remind both of us\"), and give those words in {EveryoneInput}. ")
              .Append($"A to-do in {house} is for one person, either (the default), or both: say which when {user} does. ")
              .Append($"What {user} asks you to remember about the house itself goes there with {HouseMemory}; about {user} or anyone else, with remember. ")
              .Append($"To share one of {user}'s own to-dos or notes that's already there, {ShareTool}: one that came from an email or the like is then in both places, and is one to-do. ")
              .Append($"When you can't tell whose something is, keep it private, say so, and offer to put it in {house}; the same for a fact that may be about a person rather than the house. ")
              .Append($"\"Just for me\" or a surprise for someone at home goes in {own}, shopping too: name it. Say who sees it whenever you put something in {house}.\n");
        }
        if (links.Any(l => !_hub.SettingsOf(l.Name).Open))
        {
            sb.Append("For a Sealed workspace, askWorkspace asks its own agent: you get a cleaned answer and the details go to the user as a sealed ")
              .Append("card; searchWorkspaces counts what matched there. Never guess what a Sealed workspace holds. Its name says what it ")
              .Append("covers (work: the user's job, its meetings, colleagues, mail and tasks): a question in that area, or the part of one ")
              .Append("that is, goes to it with askWorkspace, even when you think it may have nothing.\n");
        }
        return sb.ToString();
    }

    /// <summary>
    /// For the prompt's part that changes: the Open workspaces that aren't connected right now (their data can't be read or
    /// changed until they're back), so the model says so instead of answering without them. Empty when all are.
    /// </summary>
    public string WorkspacesNow()
    {
        if (_hub is null)
        {
            return "";
        }
        var away = _hub.Links().Where(l => !_hub.Online(l.Name)).ToList();
        if (away.Count == 0)
        {
            return "";
        }
        return "Not connected right now: " + string.Join("; ", away.Select(l => l.Name
            + (l.LastSeen is { } seen
                ? $" (last there {TimeZoneInfo.ConvertTime(seen, _zone):ddd MMM d, h:mm tt})" : "")))
            + ". What's in them can't be read or changed until they're back (your tools leave them out): say so when it matters, "
            + "rather than answering as if there were nothing there.";
    }

    // ---- what came with the user's message ---------------------------------------------------------------------------

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Attached files as they go with a tool call to a workspace.</summary>
    public static JsonArray AttachmentsJson(IReadOnlyList<AskAttachment> attachments) =>
        JsonSerializer.SerializeToNode(attachments.Take(6).ToList(), Web) as JsonArray ?? [];

    /// <summary>Attached files from a tool call (none when there are none, or they aren't readable).</summary>
    public static IReadOnlyList<AskAttachment> AttachmentsFrom(JsonNode? node)
    {
        if (node is not JsonArray array)
        {
            return [];
        }
        try
        {
            return [.. (array.Deserialize<List<AskAttachment>>(Web) ?? []).Where(a => a is { Kind.Length: > 0 }).Take(6)];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

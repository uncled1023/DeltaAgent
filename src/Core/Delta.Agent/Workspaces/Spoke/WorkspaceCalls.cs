using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Agent.Picture;
using Delta.Sealing;

namespace Delta.Workspaces.Spoke;

/// <summary>
/// The calls Delta makes on a workspace (docs/orchestrator.md, the protocol: <c>tool</c>, <c>tools</c>, <c>gather</c>,
/// <c>fetch</c>, and for Delta's own features <c>home</c>, <c>errands</c> and <c>route</c>), answered from its engine with a result rather than a model. An Open workspace answers in plain; a Sealed one
/// runs none of its tools for Delta and fetches nothing, and its gather answers with structure (kinds, times, scores) while the
/// passages go sealed for the user's devices. For learning together (docs/orchestrator.md, "Learning"), an Open one also
/// sends its corrections (<c>labels</c>) and judges a draft of the rules on them (<c>judge</c>), and serves its engine's pages
/// to the user's devices through Delta (<c>page</c>). Each is written to its audit log. For a member of a shared workspace
/// (<paramref name="member"/>), each call is checked against what they may see and do (<see cref="MemberAccess"/>) first, and
/// what's in its answer that isn't theirs is left out.
/// </summary>
public sealed class WorkspaceCalls(WorkspaceInstance instance, WorkspaceIdentity identity, WorkspaceStore store, DeltaTools tools, Captures? captures,
    MailTriage? mail, ILogger log, Corrections? corrections = null, SelfTuning? tuner = null, EnginePages? pages = null,
    HomeAssistant? ha = null, Errands? errands = null, LiveRoutes? routes = null, HomeTools? homeTools = null,
    Member? member = null, WorkspaceSecrets? secrets = null, DeltaOptions? options = null, Shopping? shopping = null)
{
    /// <summary>With what the engine has; null when it isn't running.</summary>
    public static WorkspaceCalls? From(IServiceProvider engine, WorkspaceInstance instance, WorkspaceIdentity identity, WorkspaceStore store, ILogger log,
        Member? member = null, WorkspaceSecrets? secrets = null) => engine.GetService<DeltaTools>() is { } tools
        ? new WorkspaceCalls(instance, identity, store, tools, engine.GetService<Captures>(), engine.GetService<MailTriage>(), log,
            engine.GetService<Corrections>(), engine.GetService<SelfTuning>(), engine.GetService<EnginePages>(), engine.GetService<HomeAssistant>(),
            engine.GetService<Errands>(), engine.GetService<LiveRoutes>(), engine.GetService<HomeTools>(), member, secrets,
            engine.GetService<DeltaOptions>(), engine.GetService<Shopping>())
        : null;

    /// <summary>The most corrections judged in one call, and the most guidance texts each is judged with.</summary>
    public const int MaxJudged = 60;
    public const int MaxGuidance = 3;

    /// <summary>The most passages a gather gives (per workspace).</summary>
    public const int MaxPassages = 12;

    public async Task<SpokeAnswer> AnswerAsync(PendingAsk ask, SealTrust trust, CancellationToken ct)
    {
        var call = ask.Call ?? throw new ArgumentException("Not a call.", nameof(ask));
        var settings = instance.Settings;
        JsonNode? result = null;
        SealedEnvelope? envelope = null;
        string problem = "";
        // What others hid from whoever asks isn't in any answer (HiddenSet).
        using var viewing = Viewer.As(member?.Id ?? "");
        // Read once: one call is answered by one set of permissions.
        var access = member?.Access();
        try
        {
            switch (call.Op)
            {
                case var _ when access is not null && Refusal(call, access) is { } refusal:
                    problem = refusal;
                    break;
                case "tools" when settings.Open:
                    result = new JsonObject { ["tools"] = new JsonArray([.. Allowed(settings).Where(t => access?.MayUse(t.Name) != false).Select(t => (JsonNode)new JsonObject
                    {
                        ["name"] = t.Name, ["description"] = t.Description, ["input_schema"] = JsonSerializer.SerializeToNode(t.InputSchema),
                    })]) };
                    break;
                case "tool" when settings.Open:
                    var name = (string?)call.Input["tool"] ?? "";
                    if (Allowed(settings).All(t => t.Name != name))
                    {
                        problem = settings.Actions == ToolAccess.Act ? $"It has no tool {name}."
                            : $"It has no tool {name} it may use for Delta (it may only read{(settings.Actions == ToolAccess.Draft ? " and draft" : "")}).";
                        break;
                    }
                    IReadOnlyDictionary<string, JsonElement> input = (call.Input["input"] as JsonObject ?? []).Deserialize<Dictionary<string, JsonElement>>() ?? [];
                    Func<string, string>? shown = null;
                    if (access is not null)
                    {
                        (input, shown, var no) = access.Tool(name, input);
                        if (no is not null)
                        {
                            problem = no;
                            break;
                        }
                    }
                    // The turn the tool runs in, as Delta has it: the user's own words (a correction to a desk keeps them) and
                    // what came with their message ("save this" keeps the photo). The cards the tool makes (a draft, packages) go
                    // back with what it says, for Delta to show under its reply.
                    // A member's words to their own Delta aren't the workspace's to learn from.
                    tools.Hear(member is null ? (string?)call.Input["said"] : null);
                    tools.Attached(DeltaTools.AttachmentsFrom(call.Input["attachments"]));
                    var cards = tools.CollectCards();
                    using (Delta.Agent.ChangeScope.From(By(call)))
                    {
                        var output = await tools.RunAsync(name, input, ct);
                        output = shown?.Invoke(output) ?? output;
                        // Home Assistant reads its calendars itself, whoever asks.
                        if (HomeTools.IsHaName(name) && options is not null && HiddenSet.Of(options).Tells(output))
                        {
                            output = "That can't be shown here.";
                        }
                        result = new JsonObject { ["output"] = output, ["cards"] = new JsonArray([.. cards.Select(c => (JsonNode)c.DeepClone())]) };
                    }
                    break;
                case "gather":
                    (result, envelope) = await GatherAsync((string?)call.Input["query"] ?? "", (int?)call.Input["max"] ?? 8, settings, trust, ct);
                    break;
                case "fetch" when settings.Open:
                    result = await FetchAsync((string?)call.Input["gid"] ?? "", ct);
                    if (result is null)
                    {
                        problem = "It has no such item, or none it can fetch.";
                    }
                    break;
                case "labels" when settings.Open && corrections is not null:
                    result = new JsonObject { ["labels"] = new JsonArray([.. corrections.Labels().Select(p => (JsonNode)new JsonObject
                    {
                        ["id"] = p.Label.LoopId, ["verdict"] = p.Label.Verdict.Name(), ["reason"] = p.Label.Reason.Name(), ["source"] = p.Label.Source.Name(),
                        ["direction"] = p.Label.Direction.Name(), ["person"] = p.Label.Person, ["evidence"] = p.Label.Evidence, ["item"] = p.Label.Item,
                        ["created"] = p.Label.Created.ToString("o"), ["sourceRef"] = p.Label.SourceRef,
                        ["vector"] = p.Vector is { } v ? Convert.ToBase64String(MemoryIndex.ToBytes(v)) : null,
                    })]) };
                    break;
                case "judge" when settings.Open && tuner is not null:
                    var ids = (call.Input["ids"] as JsonArray ?? []).Select(n => (long?)n).OfType<long>().Take(MaxJudged).ToList();
                    var guidance = (call.Input["guidance"] as JsonArray ?? []).Select(n => (string?)n ?? "").Take(MaxGuidance).ToList();
                    var verdicts = new JsonObject();
                    foreach (var id in ids)
                    {
                        var each = new JsonArray();
                        foreach (var g in guidance)
                        {
                            each.Add(await tuner.JudgeAsync(id, g, ct));
                        }
                        verdicts[id.ToString(CultureInfo.InvariantCulture)] = each;
                    }
                    result = new JsonObject { ["verdicts"] = verdicts };
                    break;
                case "page" when settings.Open && pages is not null:
                    try
                    {
                        result = access is null ? await pages.SendAsync(call.Input, ct) : await PageAsync(pages, call, access, ct);
                    }
                    catch (PageRefusedException ex)
                    {
                        problem = ex.Message;
                    }
                    catch (HttpRequestException)
                    {
                        problem = "Its pages didn't answer.";
                    }
                    break;
                case "page" when !settings.Open:
                    problem = $"The {instance.Name} workspace is Sealed: its pages show only on its own machine.";
                    break;
                case "page":
                    problem = "Its engine isn't running, so it has no pages.";
                    break;
                case "labels" or "judge" when !settings.Open:
                    problem = $"The {instance.Name} workspace is Sealed: it learns from its own corrections, which stay with it.";
                    break;
                case "labels" or "judge":
                    problem = "Its engine has no corrections to learn from.";
                    break;
                case "tool" or "tools" or "fetch":
                    problem = $"The {instance.Name} workspace is Sealed: its tools and items are its own. Ask it instead.";
                    break;
                // Delta has no house of its own (docs/orchestrator.md): where home is, Home Assistant's own assistant, and
                // what could be done at a store, from this engine's Home Assistant, lists and shopping.
                case "home" when settings.Open && ha is not null:
                    (result, problem) = await Home.AnswerAsync(ha, call.Input, settings.Actions == "act", ct);
                    break;
                // Someone Delta doesn't know, at a voice device: what of the house a guest may see and change, nothing else here.
                case "guest" when settings.Open && homeTools is not null:
                    var acts = settings.Actions == ToolAccess.Act;
                    using (Delta.Agent.ChangeScope.From(By(call)))
                    {
                        (result, problem) = await GuestHouse.AnswerAsync(homeTools, acts && access?.May(Areas.Shopping, change: true) != false ? shopping : null,
                            call.Input, acts && access?.May(Areas.Home, change: true) != false, ct);
                    }
                    break;
                case "errands" when settings.Open && errands is not null:
                    var today = DateTime.TryParse((string?)call.Input["today"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : DateTime.Today;
                    var could = await errands.HouseholdAsync(today.Date, ct);
                    result = Errands.ToJson(access?.Errands(could) ?? could);
                    break;
                case "home" or "errands" or "guest" when !settings.Open:
                    problem = $"The {instance.Name} workspace is Sealed: its house and lists are its own.";
                    break;
                case "home" or "errands" or "guest":
                    problem = "Its engine isn't running, so it has no house to read.";
                    break;
                // Delta holds no Maps key: a drive with live traffic, or a transit trip, with this engine's (LiveRoutes).
                case "route" when settings.Open && routes is not null:
                    (result, problem) = await routes.AnswerAsync(call.Input, ct);
                    break;
                // The chat's travel times: a place by name, every way to drive with traffic, transit from a time.
                case "directions" when settings.Open && routes is not null:
                    (result, problem) = await routes.AnswerDirectionsAsync(call.Input, ct);
                    break;
                case "route" or "directions" when !settings.Open:
                    problem = $"The {instance.Name} workspace is Sealed: its connectors are its own.";
                    break;
                case "route" or "directions":
                    problem = "Its engine isn't running, so it has no Maps key to use.";
                    break;
                // Whoever runs the install shares it with someone else there (HouseholdShare). Only their own Delta asks (a member's
                // is refused above), and only for someone the signed settings let in.
                case "member-pair" when member is null && secrets is not null:
                    problem = await PairMemberAsync(call.Input, settings, secrets, ct) ?? "";
                    result = problem.Length == 0 ? new JsonObject { ["ok"] = true } : null;
                    break;
                case "member-keep" when member is null && secrets is not null && call.Input["ids"] is JsonArray here:
                    KeepMembers([.. here.Select(i => (string?)i ?? "")], secrets);
                    result = new JsonObject { ["ok"] = true };
                    break;
                default:
                    problem = $"It doesn't know \"{call.Op}\".";
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Couldn't do {Op} for {Ask}.", call.Op, ask.Id);
            problem = "It couldn't do that (an error on its side).";
            result = null;
        }
        var text = result?.ToJsonString();
        // A page call is written as what was asked and how it went (a note's audio isn't kept twice in the log).
        var asked = call.Op == "member-pair" ? $"member-pair: {(string?)call.Input["id"]}"  // not the code
            : call.Op == "page" ? $"page: {(string?)call.Input["method"]} {(string?)call.Input["path"]}{(string?)call.Input["query"]}" : $"{call.Op}: {Asked(call.Input)}";
        var answered = call.Op == "page" && result is JsonObject page
            ? $"{(int?)page["status"]}{(page["data"] is { } d ? $", {((string?)d)?.Length * 3 / 4} bytes of a file" : "")}"
            : call.Op == "directions" && result?["image"] is not null ? "a map"  // Google's pictures aren't kept
            : text;
        store.Audit(ask.Id, asked, answered is null ? problem : Clip(answered, 4000),
            text is null ? AuditOutcome.Refused : settings.Open ? AuditOutcome.PlainOpen : AuditOutcome.StructureSealed, [], envelope?.Ref);
        var at = SealFormat.Now();
        return new SpokeAnswer(ask.Id, at, problem, envelope,
            identity.Sign(SealFormat.SpokeStatement(instance.Name, "answer", ask.Id, at, SpokeAnswer.Body(problem, envelope?.Ref, text))), text);
    }

    /// <summary>Connects the Delta of someone on the same server, with the code their browser made. Null when it worked, else why not.</summary>
    private async Task<string?> PairMemberAsync(JsonObject input, WorkspaceSettings settings, WorkspaceSecrets with, CancellationToken ct)
    {
        var (id, name) = ((string?)input["id"] ?? "", (string?)input["name"] ?? "");
        if (!WorkspaceHub.NamePattern().IsMatch(id) || !settings.AccessOf(id).Any)
        {
            return $"{instance.Name}'s settings don't let {id} in yet.";
        }
        if ((string?)input["hub"] is not { } hub || !OnThisServer(hub))
        {
            return "Their Delta has to be on this server.";
        }
        return await WorkspaceHost.PairAsync(instance, with, hub, (string?)input["code"] ?? "", ct, id, name.Length > 0 ? name : SettingsCheck.Title(id));
    }

    /// <summary>Lets go of those on this server who aren't there any more. One paired by hand with a Delta elsewhere stays.</summary>
    private void KeepMembers(HashSet<string> ids, WorkspaceSecrets with)
    {
        var gone = instance.Config.Members.Where(m => OnThisServer(m.Hub) && !ids.Contains(m.Id)).Select(m => m.Id).ToHashSet();
        if (gone.Count == 0)
        {
            return;
        }
        instance.Update(c => c with { Members = [.. c.Members.Where(m => !gone.Contains(m.Id))] });
        foreach (var id in gone)
        {
            with.Remove(WorkspaceSecrets.HubTokenOf(id));
        }
    }

    private static bool OnThisServer(string hub) => Uri.TryCreate(hub, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback;

    private JsonNode? By(WorkspaceCall call) => member is null ? call.Input["by"] : member.Stamp(call.Input["by"]);

    /// <summary>
    /// Why a member may not make this call; null when they may, or when it's checked as it's done (a tool, a page). A call
    /// that isn't here is nobody's but the workspace's own Delta's.
    /// </summary>
    private static string? Refusal(WorkspaceCall call, MemberAccess access)
    {
        var (area, change) = call.Op switch
        {
            "gather" => (Areas.Lists, false),
            "fetch" when ItemId.TryParse((string?)call.Input["gid"], out var id) && id.Kind == RecordKinds.Note => (Areas.Lists, false),
            "home" when (string?)call.Input["what"] is "zone" or "people" => (Areas.Home, false),
            // A sentence to Home Assistant's own assistant can reach anything in the house.
            "home" => (Areas.Locks, true),
            "guest" => (Areas.Home, false),
            _ => ((string?)null, false),
        };
        var may = call.Op switch
        {
            "tools" or "tool" or "page" or "route" or "directions" => access.Any,
            "errands" => access.May(Areas.Shopping) || access.May(Areas.Lists),
            _ => access.May(area, change),
        };
        return may ? null : access.NotYours(area, change);
    }

    /// <summary>
    /// A page for a member: only one they may open, or the parts of it they may see. A refusal is the page's own answer, so
    /// their device says why.
    /// </summary>
    private async Task<JsonObject> PageAsync(EnginePages from, WorkspaceCall call, MemberAccess access, CancellationToken ct)
    {
        var (method, path) = ((string?)call.Input["method"] ?? "GET", (string?)call.Input["path"] ?? "");
        if (access.RefusesPage(method, path) is { } why)
        {
            return new JsonObject { ["status"] = StatusCodes.Status403Forbidden, ["body"] = new JsonObject { ["error"] = why } };
        }
        var input = (JsonObject)call.Input.DeepClone();
        input["by"] = By(call)?.DeepClone();
        switch (MemberAccess.Plain(path))
        {
            case MemberAccess.SyncPage:
                return await SyncAsync(from, input, access, ct);
            case MemberAccess.ListsPage:
                var page = await from.SendAsync(input, ct);
                page["body"] = page["body"] is JsonObject lists ? access.Lists(lists) : null;
                return page;
            default:
                return await from.SendAsync(input, ct);
        }
    }

    /// <summary>A device's offline changes: the ones they may make are made, each other one is answered with why not.</summary>
    private static async Task<JsonObject> SyncAsync(EnginePages from, JsonObject input, MemberAccess access, CancellationToken ct)
    {
        // Read as the page reads it and written again, so what's checked is what's applied.
        var batch = input["body"].Deserialize<SyncBatch>(JsonSerializerOptions.Web) ?? new SyncBatch(null, null, []);
        var ops = (batch.Ops ?? []).OfType<SyncOp>().ToList();
        var may = ops.ConvertAll(o => access.MaySync(o.Kind, o.Data));
        input["body"] = JsonSerializer.SerializeToNode(batch with { Ops = [.. ops.Where((_, i) => may[i])] }, JsonSerializerOptions.Web);
        var page = await from.SendAsync(input, ct);
        if (page["body"] is JsonObject body && body["results"] is JsonArray done)
        {
            // In the order they were sent, as the page answers.
            var made = new Queue<JsonNode?>(done.Select(d => d?.DeepClone()));
            body["results"] = new JsonArray([.. ops.Select((o, i) => !may[i]
                ? JsonSerializer.SerializeToNode(new SyncResult(o.Id, SyncStatus.Invalid, access.NotYours(null, change: true)), JsonSerializerOptions.Web)
                : made.TryDequeue(out var result) ? result : null)]);
        }
        return page;
    }

    /// <summary>
    /// The tools Delta may run here, by what it may do (<see cref="ToolAccess.Allowed"/>): read is every tool that only reads,
    /// draft adds the drafting tools, act is every tool.
    /// </summary>
    private IEnumerable<Anthropic.Models.Messages.Tool> Allowed(WorkspaceSettings settings) => tools.Definitions
        .Select(d => d.TryPickTool(out var tool) ? tool : null).OfType<Anthropic.Models.Messages.Tool>()
        .Where(t => ToolAccess.Allowed(settings.Actions, t.Name));

    /// <summary>A call's input for the audit log: an attached file is named, not copied into the log.</summary>
    private static string Asked(JsonObject input)
    {
        if (input["attachments"] is not JsonArray attached || attached.Count == 0)
        {
            return input.ToJsonString();
        }
        var shown = (JsonObject)input.DeepClone();
        shown["attachments"] = new JsonArray([.. attached.OfType<JsonObject>().Select(a => (JsonNode)new JsonObject
        {
            ["kind"] = (string?)a["kind"], ["name"] = (string?)a["name"], ["mediaType"] = (string?)a["mediaType"],
        })]);
        return shown.ToJsonString();
    }

    private sealed record Passage(string Gid, string Kind, DateTimeOffset At, double Score, string Title, string Text);

    /// <summary>Its own text that matches: what it saved (by meaning) and its mail (by words).</summary>
    private async Task<(JsonNode Result, SealedEnvelope? Sealed)> GatherAsync(string query, int max, WorkspaceSettings settings, SealTrust trust,
        CancellationToken ct)
    {
        max = Math.Clamp(max, 1, MaxPassages);
        var passages = new List<Passage>();
        if (query.Trim().Length > 0)
        {
            if (captures is not null)
            {
                passages.AddRange((await captures.SearchAsync(query, max, null, null, ct)).Select(h =>
                    new Passage(ItemId.Of(instance.Name, RecordKinds.Note, h.CaptureId).ToString(), h.Kind.Name(), h.At, Math.Round(h.Score, 3), h.Title, Clip(h.Text, 900))));
            }
            if (mail is not null && member is null)
            {
                // Matched by words, not meaning: ranked below a close match by meaning.
                passages.AddRange(mail.Search(query, null).Take(max).Select((e, i) => new Passage(
                    mail.LocalOf(e.Account, e.MessageId) is { } local ? ItemId.Of(instance.Name, RecordKinds.Message, local).ToString() : "",
                    "email", e.Date, Math.Round(0.5 - (i * 0.02), 3), e.Subject, Clip($"From {e.FromName} <{e.FromAddress}>: {e.Summary}", 900))));
            }
        }
        passages = [.. passages.OrderByDescending(p => p.Score).Take(max)];
        if (settings.Open)
        {
            return (new JsonObject { ["passages"] = new JsonArray([.. passages.Select(p => (JsonNode)new JsonObject
            {
                ["gid"] = p.Gid, ["kind"] = p.Kind, ["at"] = p.At.ToString("o"), ["score"] = p.Score, ["title"] = p.Title, ["text"] = p.Text,
            })]) }, null);
        }
        // Sealed: Delta gets the shape (to rank and count); the devices get the passages.
        var structure = new JsonObject
        {
            ["passages"] = new JsonArray([.. passages.Select(p => (JsonNode)new JsonObject { ["kind"] = Kind(p.Kind), ["at"] = p.At.ToString("o"), ["score"] = p.Score })]),
        };
        SealedEnvelope? envelope = null;
        if (passages.Count > 0 && trust.Problem is null && trust.Recipients.Count > 0)
        {
            var body = new StringBuilder();
            foreach (var p in passages)
            {
                body.Append(CultureInfo.InvariantCulture, $"**{p.Title}** ({p.Kind}, {p.At.ToLocalTime():MMM d, yyyy})\n\n{p.Text}\n\n");
            }
            var card = new ForYou($"{instance.Name}: {passages.Count} {(passages.Count == 1 ? "passage" : "passages")} about \"{Clip(query, 60)}\"", body.ToString().Trim(), []);
            var now = DateTimeOffset.UtcNow;
            envelope = SealFormat.Seal($"{instance.Name}:{SealFormat.B64u(RandomNumberGenerator.GetBytes(8))}", instance.Name, now,
                settings.ExpiresFrom(now), card.ToBytes(), trust.Recipients.Select(k => (k.KeyId, k.AgreePub)).ToList(), identity.SignBytes);
        }
        return (structure, envelope);
    }

    /// <summary>A passage's kind as structure: the note kinds and email, anything else "note".</summary>
    private static string Kind(string kind) => WorkspaceHub.StructureWords.Contains(kind) ? kind : "note";

    /// <summary>One item's raw content (Open only): a note's full text, an email's body.</summary>
    private async Task<JsonNode?> FetchAsync(string gid, CancellationToken ct)
    {
        if (!ItemId.TryParse(gid, out var id) || id.Owner != instance.Name)
        {
            return null;
        }
        if (id.Kind == RecordKinds.Note && long.TryParse(id.Local, out var note))
        {
            var text = await tools.RunAsync("readNote", new Dictionary<string, JsonElement> { ["id"] = JsonSerializer.SerializeToElement(note) }, ct);
            return new JsonObject { ["gid"] = gid, ["kind"] = "note", ["text"] = text };
        }
        if (id.Kind == RecordKinds.Message && mail is not null)
        {
            var parts = id.Local.Split('-');
            if (parts.Length >= 3 && long.TryParse(parts[^2], out var validity) && long.TryParse(parts[^1], out var uid))
            {
                var account = string.Join('-', parts[..^2]);
                if (mail.MessageIdAt(account, validity, uid) is { } messageId && await mail.FetchBodyAsync(account, messageId, null, ct) is { } body)
                {
                    return new JsonObject { ["gid"] = gid, ["kind"] = "email", ["text"] = body };
                }
            }
        }
        return null;
    }

    private static string Clip(string s, int max) => s.Length > max ? s[..max] + "…" : s;
}

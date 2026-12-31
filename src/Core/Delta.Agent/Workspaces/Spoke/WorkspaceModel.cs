using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic;
using Anthropic.Models.Messages;
using Delta.Agent;
using Delta.Agent.Compartments;

namespace Delta.Workspaces.Spoke;

/// <summary>The full answer, for the user only (sealed): a title, a body in markdown, and labelled fields.</summary>
public sealed record ForYou(string Title, string? Body, IReadOnlyList<(string Label, string Value)> Fields)
{
    public byte[] ToBytes() => JsonSerializer.SerializeToUtf8Bytes(new JsonObject
    {
        ["title"] = Title,
        ["body"] = Body,
        ["fields"] = new JsonArray(Fields.Select(f => (JsonNode)new JsonObject { ["label"] = f.Label, ["value"] = f.Value }).ToArray()),
    });
}

/// <summary>The agent's draft: what it would tell Delta (before cleaning) and the full answer for the user.</summary>
public sealed record AgentDraft(string ForDelta, ForYou? ForYou);

/// <summary>
/// A source's tools for the workspace's agent (Gmail, the calendar, Slack, Linear… in later steps). Their output is the
/// workspace's own data: it stays in the workspace, except what the agent puts in its answer.
/// </summary>
public interface IWorkspaceSource
{
    string Name { get; }
    IReadOnlyList<Tool> Tools { get; }
    Task<string> RunAsync(string tool, IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct);

    /// <summary>Gets its tools ready before the agent drafts (a remote source lists them); most have nothing to do.</summary>
    Task PrepareAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>The workspace's model calls: its agent (with the sources' tools) and the cleaner (no tools, no context).</summary>
public interface IWorkspaceModel
{
    Task<AgentDraft> AnswerAsync(Prompt system, Prompt question, IReadOnlyList<IWorkspaceSource> sources, CancellationToken ct);

    /// <summary>The cleaner: rewrites only <paramref name="text"/>, seeing nothing else the workspace has.</summary>
    Task<string> CleanAsync(Prompt system, Prompt text, CancellationToken ct);
}

/// <summary>
/// The workspace's model on its own account (the company's for "work", the personal key for "hgc"; <see cref="Cloud"/>); or its local
/// model, through Ollama's Messages API (<paramref name="localUrl"/>), whose cleaner uses Ollama's own chat with a JSON schema.
/// </summary>
/// <param name="clearanceNow">What this workspace's model may see: its own, and what may come in from Delta (by its settings at each call).</param>
/// <param name="usage">Where its calls are counted: the workspace's engine's. Null when it has no engine, which keeps none.</param>
public sealed class ClaudeWorkspaceModel(AnthropicClient client, string model, string cleanerModel, Func<Clearance> clearanceNow, ILogger log,
    string? localUrl = null, Store? usage = null) : IWorkspaceModel
{
    private const int MaxRounds = 8;

    /// <summary>Its cloud model on its own account, or null while it has none: its Anthropic key, or its company's Foundry.</summary>
    public static ClaudeWorkspaceModel? Cloud(WorkspaceInstance instance, WorkspaceSecrets secrets, Func<Clearance> clearanceNow, ILogger log,
        Store? usage = null)
    {
        if (!secrets.HasModel)
        {
            return null;
        }
        var config = instance.Config;
        AnthropicClient client;
        try
        {
            client = config.Foundry is { } foundry
                ? Delta.Agent.ClaudeAccess.Foundry(foundry, foundry.Account || foundry.ClaudeCode ? null : secrets.Get(Delta.Agent.FoundryAccess.KeySecret))
                : new AnthropicClient { ApiKey = secrets.Get(WorkspaceSecrets.Anthropic) };
        }
        catch (InvalidOperationException ex)  // Claude Code's settings it was set up from can't be used now
        {
            log.LogWarning("No Claude account: {Problem}", ex.Message);
            return null;
        }
        return new(client, config.Model, config.CleanerModel, clearanceNow, log, usage: usage);
    }

    /// <summary>Its local model (<see cref="LocalModel"/>): what only it may see is checked against <paramref name="clearanceNow"/>.</summary>
    public static ClaudeWorkspaceModel Local(LocalModel local, Func<Clearance> clearanceNow, ILogger log, Store? usage = null) =>
        new(new AnthropicClient { ApiKey = "ollama", BaseUrl = local.Url.TrimEnd('/') }, local.Model, local.Model, clearanceNow, log, local.Url, usage);

    /// <summary>The agent ends by calling this with both parts of its answer.</summary>
    public static readonly Tool AnswerTool = new()
    {
        Name = "answer",
        Description = "Give your answer. Call it exactly once, last, with both parts.",
        InputSchema = new()
        {
            Properties = new Dictionary<string, JsonElement>
            {
                ["forDelta"] = Schema(new { type = "string", description = "What Delta's model may read: cleaned as the instructions say. May be empty." }),
                ["title"] = Schema(new { type = "string", description = "A short title for the user's card (up to 80 characters)." }),
                ["body"] = Schema(new { type = "string", description = "The full answer for the user, in markdown." }),
                ["fields"] = Schema(new
                {
                    type = "array",
                    description = "Labelled details for the user (when, where, who, due).",
                    items = new { type = "object", properties = new { label = new { type = "string" }, value = new { type = "string" } }, required = new[] { "label", "value" } },
                }),
            },
            Required = ["forDelta", "title", "body"],
        },
    };

    private static JsonElement Schema(object o) => JsonSerializer.SerializeToElement(o);

    /// <summary>On the server's key, not past that person's daily limit. Its local model is free.</summary>
    private void WithinLimit()
    {
        if (localUrl is null)
        {
            usage?.WithinLimit();
        }
    }

    public async Task<AgentDraft> AnswerAsync(Prompt systemPrompt, Prompt questionPrompt, IReadOnlyList<IWorkspaceSource> sources, CancellationToken ct)
    {
        ModelGate.Require(clearanceNow(), "workspace-agent", systemPrompt.Label | questionPrompt.Label, log);
        WithinLimit();
        var system = systemPrompt.Text;
        var question = questionPrompt.Text;
        var tools = sources.SelectMany(s => s.Tools.Select(t => (Source: s, Tool: t))).ToList();
        var definitions = tools.Select(t => (ToolUnion)t.Tool).Append(AnswerTool).ToList();
        var messages = new List<MessageParam> { new UserMessageParam { Content = question } };
        for (var round = 0; round < MaxRounds; round++)
        {
            var started = Stopwatch.StartNew();
            var response = await client.Messages.Create(new MessageCreateParams
            {
                Model = model,
                MaxTokens = 8000,
                System = system,
                Tools = definitions,
                Messages = messages,
            }, ct);
            Count(Store.Jobs.WorkspaceAnswer, model, response.Usage, started);
            log.LogInformation("Agent round {Round}: {In} in, {Out} out, stop {Stop}.", round + 1, response.Usage.InputTokens, response.Usage.OutputTokens, response.StopReason);
            var assistant = new List<ContentBlockParam>();
            var results = new List<ContentBlockParam>();
            var texts = new List<string>();
            foreach (var block in response.Content)
            {
                if (block.TryPickText(out var t))
                {
                    assistant.Add(new TextBlockParam { Text = t.Text });
                    texts.Add(t.Text);
                }
                else if (block.TryPickThinking(out var thinking))
                {
                    assistant.Add(new ThinkingBlockParam { Thinking = thinking.Thinking, Signature = thinking.Signature });
                }
                else if (block.TryPickRedactedThinking(out var redacted))
                {
                    assistant.Add(new RedactedThinkingBlockParam { Data = redacted.Data });
                }
                else if (block.TryPickToolUse(out var use))
                {
                    if (use.Name == "answer")
                    {
                        return Draft(use.Input);
                    }
                    assistant.Add(new ToolUseBlockParam { ID = use.ID, Name = use.Name, Input = use.Input });
                    string output;
                    try
                    {
                        output = tools.FirstOrDefault(x => x.Tool.Name == use.Name).Source is { } source
                            ? await source.RunAsync(use.Name, use.Input, ct)
                            : $"There's no tool called {use.Name}.";
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        output = $"That didn't work: {ex.Message}";
                    }
                    results.Add(new ToolResultBlockParam { ToolUseID = use.ID, Content = output });
                }
            }
            messages.Add(new AssistantMessageParam { Content = assistant });
            if (results.Count == 0)
            {
                // Answered in plain text instead of the tool: it all goes to the user; Delta's model gets nothing.
                var text = string.Join("\n\n", texts).Trim();
                return new AgentDraft("", text.Length > 0 ? new ForYou(Clip(question, 80), text, []) : null);
            }
            if (round == MaxRounds - 2)
            {
                // Asked for, not forced: current Claude models refuse a forced tool.
                results.Add(new TextBlockParam { Text = "That was your last look. Call answer now, with what you have." });
            }
            messages.Add(new UserMessageParam { Content = results });
        }
        return new AgentDraft("", null);
    }

    private static AgentDraft Draft(IReadOnlyDictionary<string, JsonElement> input)
    {
        string Text(string name) => input.TryGetValue(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        var fields = input.TryGetValue("fields", out var f) && f.ValueKind == JsonValueKind.Array
            ? f.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object)
                .Select(x => (Label: x.TryGetProperty("label", out var l) ? l.GetString() ?? "" : "", Value: x.TryGetProperty("value", out var v) ? v.GetString() ?? "" : ""))
                .Where(x => x.Label.Length > 0 || x.Value.Length > 0).Take(30).ToList()
            : [];
        var title = Clip(Text("title"), 80);
        var body = Clip(Text("body"), 20000);
        return new AgentDraft(Text("forDelta").Trim(), title.Length > 0 || body.Length > 0 ? new ForYou(title.Length > 0 ? title : "Answer", body, fields) : null);
    }

    public async Task<string> CleanAsync(Prompt systemPrompt, Prompt textPrompt, CancellationToken ct)
    {
        ModelGate.Require(clearanceNow(), "workspace-cleaner", systemPrompt.Label | textPrompt.Label, log);
        var system = systemPrompt.Text;
        var text = textPrompt.Text;
        if (localUrl is not null)
        {
            return await LocalCleanAsync(system, text, ct);
        }
        var started = Stopwatch.StartNew();
        var response = await client.Messages.Create(new MessageCreateParams
        {
            Model = cleanerModel,
            MaxTokens = 2000,
            System = system,
            Messages = [new UserMessageParam { Content = text }],
            OutputConfig = new OutputConfig
            {
                Format = new JsonOutputFormat
                {
                    Schema = new Dictionary<string, JsonElement>
                    {
                        ["type"] = Schema("object"),
                        ["properties"] = Schema(new { text = new { type = "string" } }),
                        ["required"] = Schema(new[] { "text" }),
                        ["additionalProperties"] = Schema(false),
                    },
                },
            },
        }, ct);
        Count(Store.Jobs.WorkspaceCleaner, cleanerModel, response.Usage, started);
        var json = string.Concat(response.Content.Select(b => b.Value).OfType<TextBlock>().Select(t => t.Text));
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
    }

    /// <summary>Counts a call for the usage page. No budget covers these: they answer what was asked.</summary>
    private void Count(string job, string called, Usage used, Stopwatch started) => usage?.AddUsage(DateTime.Now, localUrl is null
        ? ModelCall.Claude(job, called, CallEffort.Default, used, started.ElapsedMilliseconds)
        : ModelCall.Local(job, called, used.InputTokens, used.OutputTokens, started.ElapsedMilliseconds));

    private static string Clip(string s, int max) => s.Length > max ? s[..max] : s;

    private static readonly HttpClient LocalHttp = new() { Timeout = TimeSpan.FromMinutes(3) };

    private async Task<string> LocalCleanAsync(string system, string text, CancellationToken ct)
    {
        var started = Stopwatch.StartNew();
        using var response = await LocalHttp.PostAsync(new Uri(new Uri(localUrl!.TrimEnd('/') + "/"), "api/chat"), new StringContent(new JsonObject
        {
            ["model"] = cleanerModel,
            ["stream"] = false,
            ["format"] = new JsonObject
            {
                ["type"] = "object", ["properties"] = new JsonObject { ["text"] = new JsonObject { ["type"] = "string" } }, ["required"] = new JsonArray("text"),
            },
            ["options"] = new JsonObject { ["temperature"] = 0 },
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = system }, new JsonObject { ["role"] = "user", ["content"] = text }),
        }.ToJsonString(), System.Text.Encoding.UTF8, "application/json"), ct);
        response.EnsureSuccessStatusCode();
        using var answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        usage?.AddUsage(DateTime.Now, ModelCall.Ollama(Store.Jobs.WorkspaceCleaner, cleanerModel, answer.RootElement, started.ElapsedMilliseconds));
        var content = answer.RootElement.TryGetProperty("message", out var said) && said.TryGetProperty("content", out var c) ? c.GetString() ?? "{}" : "{}";
        return (string?)JsonNode.Parse(content)?["text"] ?? "";
    }
}

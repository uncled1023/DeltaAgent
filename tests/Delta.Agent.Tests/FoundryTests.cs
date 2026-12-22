using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Anthropic.Models.Messages;
using Azure.Core;
using Azure.Identity;
using Delta.Agent;
using Delta.Agent.Compartments;
using Delta.Workspaces.Spoke;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>A workspace whose Claude is a company's Microsoft Foundry: what's asked where, with which credential, and what's kept.</summary>
public sealed class FoundryTests : IDisposable
{
    private const string Key = "azure-key-Quillfeather";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-foundry-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    private static FoundryAccess Access => new() { Resource = "contoso-ai", Haiku = "team-haiku", Sonnet = "team-sonnet" };

    [Theory]
    [InlineData("contoso-ai", "contoso-ai")]
    [InlineData(" https://Contoso-AI.services.ai.azure.com/api/projects/main ", "contoso-ai")]
    [InlineData("contoso-ai.cognitiveservices.azure.com", "contoso-ai")]
    [InlineData("https://contoso-ai.openai.azure.com/", "contoso-ai")]
    [InlineData("https://contoso-ai.services.ai.azure.com.evil.test/", null)]
    [InlineData("https://evil.test/contoso.services.ai.azure.com", null)]
    [InlineData("evil.test/x", null)]
    [InlineData("contoso/x", null)]
    [InlineData("", null)]
    public void TheResourceIsReadFromItsNameOrAddress(string typed, string? resource) => Assert.Equal(resource, FoundryAccess.ResourceFrom(typed));

    [Fact]
    public async Task EachModelIsAskedForByWhatItsDeployedAs()
    {
        var azure = new Azure();
        var client = ClaudeAccess.Foundry(Access, Key, azure);
        foreach (var model in new[] { "claude-haiku-5-5", "claude-sonnet-5-5", "claude-opus-5-5", "team-haiku" })
        {
            await client.Messages.Create(new MessageCreateParams { Model = model, MaxTokens = 16, Messages = [new UserMessageParam { Content = "Say ok." }] });
        }
        Assert.Equal(["team-haiku", "team-sonnet", "team-sonnet", "team-haiku"], azure.Models);  // Opus isn't deployed: the next one down
        Assert.All(azure.Urls, u => Assert.Equal("https://contoso-ai.services.ai.azure.com/anthropic/v1/messages", u));
        Assert.All(azure.Credentials, c => Assert.Equal(Key, c));
    }

    [Fact]
    public async Task AnAzureSignInIsKeptUntilItRunsOut()
    {
        var azure = new Azure { Accepts = "Bearer token-2" };
        var account = new Account();
        var client = ClaudeAccess.Foundry(Access with { Account = true }, null, azure, account);
        var ask = new MessageCreateParams { Model = "claude-haiku-5-5", MaxTokens = 16, Messages = [new UserMessageParam { Content = "Say ok." }] };
        account.Lasts = TimeSpan.FromMinutes(1);  // about to run out: the next request asks again
        await Assert.ThrowsAnyAsync<Exception>(() => client.Messages.Create(ask));
        account.Lasts = TimeSpan.FromHours(1);
        await client.Messages.Create(ask);
        await client.Messages.Create(ask);
        Assert.Equal(2, account.Asked);

        account.SignedIn = false;
        Assert.Contains("az login", await ClaudeAccess.ProblemAsync(Access with { Account = true }, null, azure, CancellationToken.None, account));
    }

    [Fact]
    public async Task ItsSetUpFromADeviceAndTriedBeforeItsKept()
    {
        var instance = new WorkspaceInstance("work", _dir, machineScope: false);
        var secrets = new WorkspaceSecrets(instance);
        secrets.Set(WorkspaceSecrets.Anthropic, "sk-ant-before");
        var azure = new Azure();
        var setup = new WorkspaceSetup(instance, secrets, () => "running", azure);
        JsonObject Request(string? key = Key, string resource = "https://contoso-ai.services.ai.azure.com", string sonnet = "team-sonnet") =>
            new() { ["op"] = "foundry-save", ["resource"] = resource, ["account"] = false, ["key"] = key, ["haiku"] = "team-haiku", ["sonnet"] = sonnet, ["opus"] = "" };
        async Task<string?> Refused(JsonObject request)
        {
            var result = await setup.RunAsync(request, CancellationToken.None);
            Assert.False((bool?)result.Reply["ok"]);
            Assert.False(result.Restart);
            return (string?)result.Reply["error"];
        }

        Assert.Contains("didn't accept that key", await Refused(Request(key: "wrong")));
        Assert.Contains("no deployment called team-sonet", await Refused(Request(sonnet: "team-sonet")));
        Assert.Contains("resource", await Refused(Request(resource: "https://evil.test")));
        Assert.Null(instance.Config.Foundry);
        Assert.Equal("sk-ant-before", secrets.Get(WorkspaceSecrets.Anthropic));

        var saved = await setup.RunAsync(Request(), CancellationToken.None);
        Assert.True((bool?)saved.Reply["ok"]);
        Assert.True(saved.Restart);
        Assert.Equal("contoso-ai", (string?)saved.Reply["foundry"]?["resource"]);
        Assert.True((bool?)saved.Reply["key"]);
        Assert.DoesNotContain(Key, saved.Reply.ToJsonString());
        Assert.DoesNotContain(Key, File.ReadAllText(instance.PathOf("workspace.json")));
        Assert.Equal(Access, instance.Config.Foundry);
        Assert.False(secrets.Has(WorkspaceSecrets.Anthropic));  // one account at a time
        Assert.Equal(Access, WorkspaceEngine.Options(instance, secrets).Foundry);

        // No key typed keeps the one it has, for the same resource only.
        Assert.True((bool?)(await setup.RunAsync(Request(key: ""), CancellationToken.None)).Reply["ok"]);
        Assert.Contains("API key", await Refused(Request(key: "", resource: "other-ai")));
        Assert.Equal(Key, secrets.Get(FoundryAccess.KeySecret));
    }

    [Fact]
    public async Task AServiceHasNoAzureAccountToSignInWith()
    {
        var instance = new WorkspaceInstance("hgc", _dir, machineScope: true);
        var reply = (await new WorkspaceSetup(instance, new WorkspaceSecrets(instance), () => "no-key", new Azure()).RunAsync(
            new JsonObject { ["op"] = "foundry-save", ["resource"] = "contoso-ai", ["account"] = true, ["haiku"] = "team-haiku" }, CancellationToken.None)).Reply;
        Assert.Contains("use an API key", (string?)reply["error"]);
    }

    [Fact]
    public async Task ItsLastLookAsksForTheAnswerAndForcesNothing()
    {
        // Current Claude models refuse a forced tool: an agent that looked things up to the last round got an error instead of an answer.
        var azure = new Azure { LooksUp = true };
        var source = new Lookup();
        var usage = new Store(new DeltaOptions { DataDirectory = _dir, Engine = true });
        var model = new ClaudeWorkspaceModel(ClaudeAccess.Foundry(Access, Key, azure), "claude-sonnet-5-5", "claude-haiku-5-5",
            () => new Clearance("work's model", ModelGate.WorkspaceIn.Append("work")), NullLogger.Instance, usage: usage);
        var draft = await model.AnswerAsync(Prompt.Of(Label.Of("work"), "system"), Prompt.Of(Label.Of("work"), "question"), [source], CancellationToken.None);
        Assert.Equal("Done", draft.ForYou?.Title);
        Assert.Equal(7, source.Ran);
        Assert.All(azure.Bodies, b => Assert.Null(b["tool_choice"]));
        Assert.Single(azure.Bodies.Select(b => b["tools"]!.ToJsonString()).Distinct());
        // Every one of its calls is counted, and none against the background budget.
        var counted = Assert.Single(usage.JobUsageSince(2));
        Assert.Equal((Store.Jobs.WorkspaceAnswer, ModelEngine.Claude, "claude-sonnet-5-5", (long)azure.Bodies.Count),
            (counted.Job, counted.Engine, counted.Model, counted.Requests));
        Assert.Equal(0, usage.TokensUsed(DateOnly.FromDateTime(DateTime.Now), UsageKind.Background));
    }

    /// <summary>Claude Code's settings in a folder of this test: Windows' environment, its own settings.json, and a company's.</summary>
    private ClaudeCodeSources ClaudeCode(Dictionary<string, string>? windows = null, string? user = null, string? managed = null, string? dropIn = null)
    {
        var home = Directory.CreateDirectory(Path.Combine(_dir, "claude")).FullName;
        var company = Directory.CreateDirectory(Path.Combine(_dir, "company", "managed-settings.d")).Parent!.FullName;
        void Put(string path, string? json)
        {
            if (json is null) File.Delete(path); else File.WriteAllText(path, json);
        }
        Put(Path.Combine(home, "settings.json"), user);
        Put(Path.Combine(company, "managed-settings.json"), managed);
        Put(Path.Combine(company, "managed-settings.d", "50-ai.json"), dropIn);
        return new(n => windows?.GetValueOrDefault(n), home, company, []);
    }

    [Fact]
    public void ClaudeCodesSettingsAreReadAsClaudeCodeReadsThem()
    {
        // Its own file over Windows, the company's over both; an empty value there unsets one from below.
        var (found, problem) = ClaudeCodeFoundry.Read(ClaudeCode(
            windows: new() { ["ANTHROPIC_FOUNDRY_RESOURCE"] = "old-ai", ["ANTHROPIC_DEFAULT_OPUS_MODEL"] = "team-opus" },
            user: """{ "model": "opus", "env": { "CLAUDE_CODE_USE_FOUNDRY": "1", "ANTHROPIC_FOUNDRY_RESOURCE": "contoso-ai", "ANTHROPIC_FOUNDRY_API_KEY": "k1", }, }""",
            dropIn: """{ "env": { "ANTHROPIC_FOUNDRY_API_KEY": "" } }"""));
        Assert.Null(problem);
        Assert.Equal(new ClaudeCodeFoundry("contoso-ai", null, false, null, null, "team-opus"), found);
        Assert.Contains("Azure account", found!.SignIn);

        found = ClaudeCodeFoundry.Read(ClaudeCode(user: """{ "env": { "ANTHROPIC_FOUNDRY_BASE_URL": "https://contoso-ai.services.ai.azure.com/anthropic/", "ANTHROPIC_FOUNDRY_API_KEY": "k1", "ANTHROPIC_FOUNDRY_AUTH_TOKEN": "t1" } }""")).Found;
        Assert.Equal(new ClaudeCodeFoundry("contoso-ai", null, true, null, null, null), found);  // a token comes first

        Assert.Contains("gateway", ClaudeCodeFoundry.Read(ClaudeCode(user: """{ "env": { "ANTHROPIC_FOUNDRY_BASE_URL": "https://ai-gateway.contoso.com/anthropic" } }""")).Problem);
        Assert.Contains("gateway", ClaudeCodeFoundry.Read(ClaudeCode(windows: new() { ["ANTHROPIC_FOUNDRY_RESOURCE"] = "contoso-ai", ["CLAUDE_CODE_SKIP_FOUNDRY_AUTH"] = "1" })).Problem);
        Assert.Contains("isn't set up for Microsoft Foundry", ClaudeCodeFoundry.Read(ClaudeCode(user: "not json")).Problem);
        Assert.Contains("which resource", ClaudeCodeFoundry.Read(ClaudeCode(managed: """{ "env": { "CLAUDE_CODE_USE_FOUNDRY": "1" } }""")).Problem);
    }

    [Fact]
    public async Task ItsSetUpAsClaudeCodeIsAndFollowsItsSettings()
    {
        var instance = new WorkspaceInstance("work", _dir, machineScope: false);
        var secrets = new WorkspaceSecrets(instance);
        secrets.Set(WorkspaceSecrets.Anthropic, "sk-ant-before");
        var azure = new Azure();
        var settings = $$"""{ "env": { "ANTHROPIC_FOUNDRY_RESOURCE": "contoso-ai", "ANTHROPIC_FOUNDRY_API_KEY": "{{Key}}", "ANTHROPIC_DEFAULT_SONNET_MODEL": "team-sonnet" } }""";
        var sources = ClaudeCode(user: settings);
        var setup = new WorkspaceSetup(instance, secrets, () => "running", azure, claudeCode: sources);

        var saved = await setup.RunAsync(new JsonObject { ["op"] = "foundry-save", ["claudeCode"] = true }, CancellationToken.None);
        Assert.True((bool?)saved.Reply["ok"], saved.Reply.ToJsonString());
        Assert.True(saved.Restart);
        Assert.True((bool?)saved.Reply["foundry"]?["claudeCode"]);
        Assert.Equal("team-sonnet", (string?)saved.Reply["foundry"]?["sonnet"]);
        Assert.Contains("API key in Claude Code's settings", (string?)saved.Reply["foundry"]?["signIn"]);
        Assert.DoesNotContain(Key, saved.Reply.ToJsonString());
        Assert.DoesNotContain(Key, File.ReadAllText(instance.PathOf("workspace.json")));
        Assert.False(secrets.Has(FoundryAccess.KeySecret));  // nothing copied
        Assert.False(secrets.Has(WorkspaceSecrets.Anthropic));
        // Haiku and Opus were tried under their own names and aren't deployed so: Sonnet does their work.
        Assert.Equal(new FoundryAccess { Resource = "contoso-ai", ClaudeCode = true }, instance.Config.Foundry);

        azure.Models.Clear();
        var client = ClaudeAccess.Foundry(instance.Config.Foundry!, null, azure, sources: sources);
        await client.Messages.Create(new MessageCreateParams { Model = "claude-opus-5-5", MaxTokens = 16, Messages = [new UserMessageParam { Content = "Say ok." }] });
        Assert.Equal(["team-sonnet"], azure.Models);
        Assert.Equal(Key, azure.Credentials[^1]);

        // Claude Code's settings changed: a client made now follows them, and one that can't be used says why.
        File.WriteAllText(Path.Combine(sources.UserFolder, "settings.json"), settings.Replace("team-sonnet", "team-haiku", StringComparison.Ordinal));
        await ClaudeAccess.Foundry(instance.Config.Foundry!, null, azure, sources: sources)
            .Messages.Create(new MessageCreateParams { Model = "claude-opus-5-5", MaxTokens = 16, Messages = [new UserMessageParam { Content = "Say ok." }] });
        Assert.Equal("team-haiku", azure.Models[^1]);
        File.Delete(Path.Combine(sources.UserFolder, "settings.json"));
        Assert.Contains("isn't set up", Assert.Throws<InvalidOperationException>(() => ClaudeAccess.Foundry(instance.Config.Foundry!, null, azure, sources: sources)).Message);
        Assert.Contains("isn't set up", (string?)(await setup.RunAsync(new JsonObject { ["op"] = "connectors" }, CancellationToken.None)).Reply["foundry"]?["problem"]);
    }

    [Fact]
    public async Task NothingDeployedUnderClaudeCodesNamesIsRefused()
    {
        var instance = new WorkspaceInstance("work", _dir, machineScope: false);
        var sources = ClaudeCode(user: $$"""{ "env": { "ANTHROPIC_FOUNDRY_RESOURCE": "contoso-ai", "ANTHROPIC_FOUNDRY_API_KEY": "{{Key}}" } }""");
        var reply = (await new WorkspaceSetup(instance, new WorkspaceSecrets(instance), () => "no-key", new Azure(), claudeCode: sources)
            .RunAsync(new JsonObject { ["op"] = "foundry-save", ["claudeCode"] = true }, CancellationToken.None)).Reply;
        Assert.Contains("ANTHROPIC_DEFAULT_SONNET_MODEL", (string?)reply["error"]);
        Assert.Null(instance.Config.Foundry);

        var service = new WorkspaceInstance("hgc", Path.Combine(_dir, "hgc"), machineScope: true);
        reply = (await new WorkspaceSetup(service, new WorkspaceSecrets(service), () => "no-key", new Azure(), claudeCode: sources)
            .RunAsync(new JsonObject { ["op"] = "foundry-save", ["claudeCode"] = true }, CancellationToken.None)).Reply;
        Assert.Contains("runs as a service", (string?)reply["error"]);
    }

    [Fact]
    public async Task ClaudeCodesTokenIsReadAgainEachTime()
    {
        var path = "";
        var sources = ClaudeCode(user: """{ "env": { "ANTHROPIC_FOUNDRY_RESOURCE": "contoso-ai", "ANTHROPIC_FOUNDRY_AUTH_TOKEN": "tok-a" } }""");
        path = Path.Combine(sources.UserFolder, "settings.json");
        var azure = new Azure { Accepts = "Bearer tok-b" };
        var client = ClaudeAccess.Foundry(new FoundryAccess { Resource = "contoso-ai", ClaudeCode = true, Sonnet = "team-sonnet" }, null, azure, sources: sources);
        var ask = new MessageCreateParams { Model = "claude-sonnet-5-5", MaxTokens = 16, Messages = [new UserMessageParam { Content = "Say ok." }] };
        await Assert.ThrowsAnyAsync<Exception>(() => client.Messages.Create(ask));
        File.WriteAllText(path, File.ReadAllText(path).Replace("tok-a", "tok-b", StringComparison.Ordinal));  // its program renewed it
        await client.Messages.Create(ask);
        Assert.Equal("Bearer tok-b", azure.Credentials[^1]);
    }

    private sealed class Lookup : IWorkspaceSource
    {
        public int Ran { get; private set; }
        public string Name => "lookup";
        public IReadOnlyList<Tool> Tools { get; } = [new() { Name = "look", Description = "Looks.", InputSchema = new() { Properties = new Dictionary<string, System.Text.Json.JsonElement>() } }];
        public Task<string> RunAsync(string tool, IReadOnlyDictionary<string, System.Text.Json.JsonElement> input, CancellationToken ct)
        {
            Ran++;
            return Task.FromResult("nothing yet");
        }
    }

    private sealed class Account : TokenCredential
    {
        public bool SignedIn { get; set; } = true;
        public TimeSpan Lasts { get; set; }
        public int Asked { get; private set; }
        public override AccessToken GetToken(TokenRequestContext context, CancellationToken ct) => !SignedIn
            ? throw new CredentialUnavailableException("Please run 'az login'.")
            : new($"token-{++Asked}", DateTimeOffset.UtcNow + Lasts);
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext context, CancellationToken ct) => new(GetToken(context, ct));
    }

    /// <summary>The company's Foundry: two deployments, one key (or token).</summary>
    private sealed class Azure : HttpMessageHandler
    {
        public string Accepts { get; init; } = Key;
        public bool LooksUp { get; init; }
        public List<string> Urls { get; } = [];
        public List<string> Models { get; } = [];
        public List<string> Credentials { get; } = [];
        public List<JsonObject> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
            var model = (string?)body["model"] ?? "";
            var credential = request.Headers.TryGetValues("x-api-key", out var keys) ? keys.Single()
                : request.Headers.Authorization is { } a ? $"Bearer {a.Parameter}" : "";
            Urls.Add(request.RequestUri!.ToString());
            Models.Add(model);
            Credentials.Add(credential);
            Bodies.Add(body);
            if (credential != Accepts)
            {
                return Error(HttpStatusCode.Unauthorized, "authentication_error");
            }
            if (model is not ("team-haiku" or "team-sonnet"))
            {
                return Error(HttpStatusCode.NotFound, "not_found_error");
            }
            var asked = body["messages"]!.ToJsonString().Contains("Call answer now", StringComparison.Ordinal);
            JsonObject content = !LooksUp ? new() { ["type"] = "text", ["text"] = "ok" }
                : asked ? new() { ["type"] = "tool_use", ["id"] = "toolu_last", ["name"] = "answer", ["input"] = new JsonObject { ["forDelta"] = "", ["title"] = "Done", ["body"] = "All of it" } }
                : new() { ["type"] = "tool_use", ["id"] = $"toolu_{Bodies.Count}", ["name"] = "look", ["input"] = new JsonObject() };
            return Json(HttpStatusCode.OK, new JsonObject
            {
                ["id"] = "msg_1", ["type"] = "message", ["role"] = "assistant", ["model"] = model, ["content"] = new JsonArray(content),
                ["stop_reason"] = LooksUp ? "tool_use" : "end_turn", ["stop_sequence"] = null, ["usage"] = new JsonObject { ["input_tokens"] = 1, ["output_tokens"] = 1 },
            });
        }

        private static HttpResponseMessage Error(HttpStatusCode status, string type) =>
            Json(status, new JsonObject { ["type"] = "error", ["error"] = new JsonObject { ["type"] = type, ["message"] = type } });

        private static HttpResponseMessage Json(HttpStatusCode status, JsonObject body) =>
            new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
    }
}

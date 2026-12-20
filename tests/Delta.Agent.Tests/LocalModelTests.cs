using System.Net;
using System.Text.Json.Nodes;
using Delta.Agent.Compartments;
using Delta.Sealing;
using Delta.Workspaces;
using Delta.Workspaces.Spoke;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>A workspace's local model (docs/orchestrator.md, "A workspace's local model"): its own "in", and the jobs that run there.</summary>
public sealed class LocalModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-local-" + Guid.NewGuid().ToString("N"));

    public LocalModelTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Work: Sealed, its cloud model gets your busy times and How I work; its local model your titles and About you too.</summary>
    private static readonly WorkspaceSettings Work = new()
    {
        Out = "cleaned", Crossing = "answers", In = ["busy", "howIWork"], LocalIn = ["titles", "aboutYou", "nonsense"],
    };

    /// <summary>A model behind the same gate as the real one, keeping what it was shown.</summary>
    private sealed class GatedModel(Func<Clearance> clearance) : IWorkspaceModel
    {
        public List<string> Saw { get; } = [];
        public List<string> Cleaned { get; } = [];

        public Task<AgentDraft> AnswerAsync(Prompt system, Prompt question, IReadOnlyList<IWorkspaceSource> sources, CancellationToken ct)
        {
            ModelGate.Require(clearance(), "workspace-agent", system.Label | question.Label, NullLogger.Instance);
            Saw.Add(system.Text + "\n---\n" + question.Text);
            return Task.FromResult(new AgentDraft("a work trip overlaps your Thursday evening", new ForYou("Trip", "The Denver trip overlaps dinner.", [])));
        }

        public Task<string> CleanAsync(Prompt system, Prompt text, CancellationToken ct)
        {
            ModelGate.Require(clearance(), "workspace-cleaner", system.Label | text.Label, NullLogger.Instance);
            Cleaned.Add(text.Text);
            return Task.FromResult(text.Text);
        }
    }

    [Fact]
    public void TheLocalModelsInIsItsOwnAndWider()
    {
        var work = Work.Normalized();
        Assert.Equal(["titles", "aboutYou"], work.LocalIn);
        Assert.True(work.Receives("titles"));        // it comes into the workspace
        Assert.False(work.CloudReceives("titles"));  // but not to its cloud model
        Assert.True(work.OnlyLocal("aboutYou"));
        Assert.False(work.OnlyLocal("busy"));
        Assert.DoesNotContain("delta:titles", work.Clearance);
        Assert.Contains("delta:titles", work.LocalClearance);
        Assert.Contains("delta:about", work.LocalClearance);
        // Letting more in for the local model is a loosening: it needs a device's signature.
        Assert.True(work.LooserThan(work with { LocalIn = null }));
        Assert.False((work with { LocalIn = null }).LooserThan(work));
        Assert.Null((work with { LocalIn = [] }).Normalized().LocalIn);
        Assert.Equal(work.ToJson(), WorkspaceSettings.Parse(work.ToJson())!.ToJson());
    }

    [Fact]
    public async Task AJobCarryingWhatOnlyTheLocalModelMaySeeRunsThere()
    {
        var instance = new WorkspaceInstance("work", Path.Combine(_dir, "work"), machineScope: false);
        var work = Work.Normalized();
        TestSettings.Put(instance, work);
        using var identity = WorkspaceIdentity.Load(new WorkspaceSecrets(instance));
        var store = new WorkspaceStore(instance);
        var received = new ReceivedContext(instance.DataDirectory, "America/Denver");
        var start = DateTimeOffset.Now.AddDays(1);
        var busy = new JsonArray(new JsonObject { ["start"] = start.ToString("o"), ["end"] = start.AddHours(2).ToString("o"), ["allDay"] = false, ["title"] = "Dinner with Sam" });
        var everything = new JsonObject
        {
            ["howIWork"] = new JsonArray("Keep replies short."),
            ["aboutYou"] = new JsonArray("Jordan is a night owl."),
            ["busy"] = busy,
        };

        // Without a local model, what's for it only isn't kept at all.
        received.Take(everything, work, local: false);
        Assert.DoesNotContain("night owl", received.Describe(local: true));
        Assert.DoesNotContain("titles", received.AllParts);

        // With one: kept, but its cloud model and its engine see only their own view.
        received.Take(everything, work, local: true);
        Assert.Empty(received.About);
        Assert.Equal("Busy", Assert.Single(received.Events(DateTime.Now, DateTime.Now.AddDays(3))).Title);
        Assert.DoesNotContain("night owl", received.Describe());
        Assert.Contains("night owl", received.Describe(local: true));
        Assert.Equal(Label.Of("delta:busy", "delta:lessons"), received.Label);
        Assert.True(received.LocalLabel.Parts.Contains("delta:about") && received.LocalLabel.Parts.Contains("delta:titles"));
        Assert.Equal(received.AllParts, new ReceivedContext(instance.DataDirectory, "America/Denver").AllParts);  // kept across a restart

        var cloud = new GatedModel(() => new Clearance("work's model", instance.Settings.Clearance.Append("work")));
        var local = new GatedModel(() => new Clearance("work's local model", instance.Settings.LocalClearance.Append("work")));
        var trust = SealTrust.None("no device is approved");
        var clash = new PendingAsk("j1", "Does your trip clash with my evening?", SealFormat.Now(),
            new WorkspaceJob("clash", new JsonObject { ["busy"] = busy.DeepClone(), ["titles"] = new JsonArray("Dinner with Sam") }));

        // It carries titles, which only the local model may see: drafted and cleaned there, with what came in for it.
        Assert.True(WorkspaceAgent.RunsLocally(clash, work, hasCloud: true, hasLocal: true));
        var answer = await new WorkspaceAgent(instance, identity, store, cloud, [], NullLogger.Instance, received, local).AnswerAsync(clash, trust, CancellationToken.None);
        Assert.Empty(cloud.Saw);
        Assert.Empty(cloud.Cleaned);
        var saw = Assert.Single(local.Saw);
        Assert.Contains("Dinner with Sam", saw);
        Assert.Contains("night owl", saw);
        Assert.Single(local.Cleaned);
        Assert.StartsWith("a work trip overlaps your Thursday evening", answer.ForDelta);

        // Only busy times: its cloud model, which never sees the titles or About you.
        var plain = new PendingAsk("j2", "Anything this week?", SealFormat.Now(), new WorkspaceJob("brief", new JsonObject { ["busy"] = busy.DeepClone() }));
        Assert.False(WorkspaceAgent.RunsLocally(plain, work, hasCloud: true, hasLocal: true));
        await new WorkspaceAgent(instance, identity, store, cloud, [], NullLogger.Instance, received, local).AnswerAsync(plain, trust, CancellationToken.None);
        var cloudSaw = Assert.Single(cloud.Saw);
        Assert.DoesNotContain("night owl", cloudSaw);
        Assert.DoesNotContain("Dinner with Sam", cloudSaw);
        Assert.Single(local.Saw);

        // No local model: the same job runs on the cloud model without what's for the local one only.
        await new WorkspaceAgent(instance, identity, store, cloud, [], NullLogger.Instance, received).AnswerAsync(clash, trust, CancellationToken.None);
        Assert.Equal(2, cloud.Saw.Count);
        Assert.DoesNotContain("Dinner with Sam", cloud.Saw[1]);

        // And the cloud model's gate refuses it outright, should anything try.
        await Assert.ThrowsAsync<NotClearedException>(() => cloud.AnswerAsync(Prompt.Of(Label.Of("work"), "x"),
            WorkspaceAgent.Question(clash, work, local: true), [], CancellationToken.None));

        // Only a local model (no cloud key): everything runs there.
        await new WorkspaceAgent(instance, identity, store, null, [], NullLogger.Instance, received, local).AnswerAsync(plain, trust, CancellationToken.None);
        Assert.Equal(2, local.Saw.Count);
    }

    [Fact]
    public async Task ASealedWorkspacesLocalModelRunsOnItsOwnMachine()
    {
        var instance = new WorkspaceInstance("work", Path.Combine(_dir, "setup"), machineScope: false);
        var secrets = new WorkspaceSecrets(instance);
        var setup = new WorkspaceSetup(instance, secrets, () => "running", new Ollama());
        async Task<JsonObject> Run(JsonObject request) => (await setup.RunAsync(request, CancellationToken.None)).Reply;

        // Sealed (the default): an Ollama elsewhere is refused.
        Assert.Contains("Sealed", (string?)(await Run(new JsonObject { ["op"] = "local-probe", ["url"] = "http://192.168.1.50:11434" }))["error"]);
        var looked = await Run(new JsonObject { ["op"] = "local-probe" });
        Assert.Equal("http://127.0.0.1:11434", (string?)looked["url"]);
        Assert.Equal(["qwen3:8b"], ((JsonArray)looked["models"]!).Select(m => (string?)m));  // not the embedding model
        Assert.Contains("no model", (string?)(await Run(new JsonObject { ["op"] = "local-save", ["model"] = "llama9" }))["error"]);

        var saved = await setup.RunAsync(new JsonObject { ["op"] = "local-save", ["url"] = "http://localhost:11434", ["model"] = "qwen3:8b" }, CancellationToken.None);
        Assert.False(saved.Restart);  // used from its next answer
        Assert.Equal("qwen3:8b", (string?)saved.Reply["localModel"]!["model"]);
        Assert.True((bool)saved.Reply["sealed"]!);
        Assert.Equal(new LocalModel("http://localhost:11434", "qwen3:8b"), instance.Config.LocalModel);

        // Open: it may run elsewhere (the home server's GPU).
        TestSettings.Put(instance, new WorkspaceSettings { Out = "full" });
        Assert.True((bool)(await Run(new JsonObject { ["op"] = "local-probe", ["url"] = "http://192.168.1.50:11434" }))["ok"]!);

        await Run(new JsonObject { ["op"] = "local-remove" });
        Assert.Null(instance.Config.LocalModel);
    }

    /// <summary>Ollama's model list, wherever it's asked.</summary>
    private sealed class Ollama : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(request.RequestUri!.AbsolutePath == "/api/tags"
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"models":[{"name":"qwen3:8b"},{"name":"nomic-embed-text:latest"}]}""", System.Text.Encoding.UTF8, "application/json"),
                }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}

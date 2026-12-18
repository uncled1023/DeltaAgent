using System.Net;
using System.Text.RegularExpressions;
using Delta.Agent;
using Delta.Agent.Compartments;
using Delta.Workspaces.Spoke;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Tests;

/// <summary>Labels, clearances and the one gate every model call goes through (docs/orchestrator.md, "Enforcement").</summary>
public sealed class CompartmentTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-compartments-" + Guid.NewGuid().ToString("N"));

    public CompartmentTests() => System.IO.Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private DeltaOptions Options(Action<DeltaOptions>? change = null)
    {
        File.WriteAllText(Path.Combine(_dir, "anthropic-key.txt"), "test");
        var options = new DeltaOptions { DataDirectory = _dir, MailTriageProvider = "ollama", You = new You { TimeZone = "America/Denver" } };
        change?.Invoke(options);
        return options;
    }

    private sealed class Directory(params LinkedCompartment[] linked) : ICompartmentDirectory
    {
        public IEnumerable<LinkedCompartment> Linked() => linked;
    }

    private static ModelGate Gate(DeltaOptions options, params LinkedCompartment[] linked) =>
        new(options, new Owners(options), [new Directory(linked)], NullLogger<ModelGate>.Instance);

    [Fact]
    public void ALabelIsTheUnionOfWhereItsPartsCameFrom()
    {
        var prompt = Prompt.Code("Read this. ").Add(Label.UserName, "For Jordan. ").Add(Label.Of("personal"), "Dinner at 7. ").Add(Label.Of("hgc"), "Board at 6.");
        Assert.Equal(Label.Of("delta:name", "hgc", "personal"), prompt.Label);
        Assert.Equal("Read this. For Jordan. Dinner at 7. Board at 6.", prompt.Text);
        Assert.True(Prompt.Code("only instructions").Label.IsNone);
        Assert.Equal(["work"], Label.Released("Work", Label.Cleaned).Compartments);
    }

    [Fact]
    public void AClearanceForACompartmentAlsoClearsWhatItReleases()
    {
        var delta = new Clearance("Delta's model", ["delta", "personal", "work:cleaned"]);
        Assert.True(delta.Allows(Label.UserName | Label.Of("personal")));
        Assert.True(delta.Allows(Label.Released("work", Label.Cleaned)));
        Assert.False(delta.Allows(Label.Of("work")));
        Assert.False(delta.Allows(Label.Released("work", Label.Structure)));
        Assert.Equal(["work"], delta.Refused(Label.Of("personal", "work")));
    }

    [Fact]
    public void DeltasModelSeesOpenWorkspacesInFullAndSealedOnesOnlyAsReleased()
    {
        var options = Options(o =>
            o.MailAccounts = [new MailAccountOptions { Name = "personal" }, new MailAccountOptions { Name = "board", Workspace = "HGC-mail" }]);
        var gate = Gate(options, new LinkedCompartment("hgc", Open: true), new LinkedCompartment("work", Open: false));

        gate.Check("ok", Prompt.Of(Label.Delta | Label.Of("personal", "hgc", "hgc-mail"), "x"),
            Prompt.Of(Label.Released("work", Label.Cleaned) | Label.Released("work", Label.Structure), "y"));
        var refused = Assert.Throws<NotClearedException>(() => gate.Check("mixed", Prompt.Of(Label.Of("personal"), "x"), Prompt.Of(Label.Of("work"), "y")));
        Assert.Equal(Label.Of("personal", "work"), refused.PromptLabel);
        Assert.Contains("work", refused.Message);
    }

    [Fact]
    public void AWorkspacesModelSeesItsOwnAndOnlyWhatMayComeIn()
    {
        var options = Options(o => { o.Compartment = "work"; o.ModelClearance = ModelGate.WorkspaceIn; });
        var gate = Gate(options);
        gate.Check("ok", Prompt.Of(Label.Of("work"), "a"), Prompt.Of(Label.UserName | Label.Lessons | ModelGate.Asked, "b"));
        Assert.Throws<NotClearedException>(() => gate.Check("personal", Prompt.Of(Label.Of("personal"), "dentist at 3")));
        Assert.Throws<NotClearedException>(() => gate.Check("about", Prompt.Of(Label.AboutYou, "lives in Ridgeview")));
        Assert.Throws<NotClearedException>(() => gate.Check("chat", Prompt.Of(Label.Delta, "the whole conversation")));
    }

    [Fact]
    public void OwnersComeFromTheMailboxCalendarOrThisProcess()
    {
        var options = Options(o =>
        {
            o.MailAccounts = [new MailAccountOptions { Name = "personal" }, new MailAccountOptions { Name = "hgc", Workspace = "hgc" }];
            o.CalendarWorkspaces = new() { ["calendar.hgc"] = "HGC" };
        });
        var owners = new Owners(options);
        Assert.Equal("personal", owners.OfAccount("personal"));
        Assert.Equal("hgc", owners.OfAccount("HGC"));
        Assert.Equal("personal", owners.OfAccount("unknown"));
        Assert.Equal("hgc", owners.OfCalendar("calendar.hgc"));
        Assert.Equal("personal", owners.OfCalendar("calendar.mine"));
        Assert.Equal("hgc", owners.OfSource(LoopSource.Email, "hgc"));
        Assert.Equal("personal", owners.OfSource(LoopSource.Text, "hgc"));
        Assert.Equal(Label.Of("personal", "hgc"), owners.All);

        var workspace = new Owners(Options(o => o.Compartment = "Work"));
        Assert.Equal("work", workspace.Self);
        Assert.Equal("work", workspace.OfAccount("anything"));
    }

    [Fact]
    public async Task TheGateStopsABackgroundReadBeforeAnythingIsSent()
    {
        var options = Options();
        var http = new CountingHttp();
        var models = new ModelSelection(options, new Secrets(options), http, NullLogger<ModelSelection>.Instance);
        var quarantine = new Quarantine(options, http, models, new Store(options), Gate(options, new LinkedCompartment("work", Open: false)),
            NullLogger<Quarantine>.Instance);
        var schema = new { type = "object" };

        await Assert.ThrowsAsync<NotClearedException>(() =>
            quarantine.JsonAsync("test", Prompt.Code("Read it."), Prompt.Of(Label.Of("work"), "the vendor review"), schema, CancellationToken.None));
        Assert.Equal(0, http.Sent);

        // Cleared material gets as far as the model (which, in tests, isn't there).
        await Assert.ThrowsAnyAsync<HttpRequestException>(() =>
            quarantine.JsonAsync("test", Prompt.Code("Read it."), Prompt.Of(Label.Of("personal"), "dinner"), schema, CancellationToken.None));
        Assert.Equal(1, http.Sent);
    }

    [Fact]
    public async Task AWorkspacesAgentRefusesPersonalContentBeforeCallingItsModel()
    {
        var model = new ClaudeWorkspaceModel(new Anthropic.AnthropicClient { ApiKey = "no-key" }, "m", "c", () => new Clearance("work's model", ModelGate.WorkspaceIn.Append("work")),
            NullLogger.Instance);
        await Assert.ThrowsAsync<NotClearedException>(() =>
            model.AnswerAsync(Prompt.Of(Label.Of("work"), "You answer for work."), Prompt.Of(Label.Of("personal"), "is the dentist on Thursday?"), [], CancellationToken.None));
        await Assert.ThrowsAsync<NotClearedException>(() =>
            model.CleanAsync(Prompt.Of(Label.Of("work"), "Clean this."), Prompt.Of(Label.AboutYou, "lives in Ridgeview"), CancellationToken.None));
    }

    /// <summary>
    /// Every place that calls a model goes through the gate: a call to the Messages API or Ollama's chat anywhere else fails
    /// this test, so a new job can't skip it by accident.
    /// </summary>
    [Fact]
    public void EveryModelCallGoesThroughTheGate()
    {
        var source = Path.Combine(RepoDelta(), "Delta.Agent");
        var calls = new Regex(@"Messages\.Create(Streaming)?\(|""api/chat""");
        var gated = new Regex(@"gate\.Check\(|ModelGate\.Require\(");
        var found = System.IO.Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Select(f => (File: Path.GetRelativePath(source, f), Text: File.ReadAllText(f)))
            .Where(f => calls.IsMatch(f.Text))
            .ToList();
        Assert.NotEmpty(found);
        Assert.All(found, f => Assert.True(gated.IsMatch(f.Text), $"{f.File} calls a model without the gate"));
        Assert.Equal(
            ["ClaudeAccess.cs", "DeltaAgent.cs", "GuestAgent.cs", "Proactive.cs", "Quarantine.cs", "TopicManager.cs", Path.Combine("Workspaces", "Spoke", "WorkspaceModel.cs")],
            found.Select(f => f.File).Order(StringComparer.Ordinal));
    }

    private static string RepoDelta()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (System.IO.Directory.Exists(Path.Combine(dir.FullName, "Delta.Agent")) && System.IO.Directory.Exists(Path.Combine(dir.FullName, "Delta.Tests")))
            {
                return dir.FullName;
            }
        }
        throw new DirectoryNotFoundException("The delta folder (Delta.Agent and Delta.Tests) wasn't found above the test binaries.");
    }

    private sealed class CountingHttp : IHttpClientFactory
    {
        public int Sent { get; private set; }

        public HttpClient CreateClient(string name) => new(new Handler(this)) { BaseAddress = new Uri("http://localhost:1/") };

        private sealed class Handler(CountingHttp owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                owner.Sent++;
                throw new HttpRequestException("no network in tests", null, HttpStatusCode.ServiceUnavailable);
            }
        }
    }
}

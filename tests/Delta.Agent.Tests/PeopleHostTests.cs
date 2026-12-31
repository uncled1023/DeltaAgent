using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using Delta.Agent;
using Delta.Door;
using Delta.Host;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// Delta Host adding and removing people: the steps, what a failure leaves (nothing), who may open what, and once with real
/// Deltas run as processes in place of services.
/// </summary>
public sealed class PeopleHostTests : IDisposable
{
    private const string Public = "http://0.0.0.0:5180";
    private const string Token = "robin.an-invitation-the-device-made";
    private readonly string _dir = Directory.CreateTempSubdirectory("delta-people-").FullName;
    private readonly FakeServices _services = new();
    private Func<string, bool> _answers = _ => true;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private PeopleHost Host() => new(_dir, Public, Path.Combine(_dir, "anthropic-key.txt"), _services, url => Task.FromResult(_answers(url)), NullLogger.Instance);

    private Task Add(string id) => Host().AddAsync(id, id.ToUpperInvariant(), Invitation.Hash($"{id}.secret"), CancellationToken.None);

    private string Robins => DoorPlan.PersonFolder(_dir, "robin");

    [Fact]
    public async Task TheFirstPersonOpensTheDoorAndTheLastClosesIt()
    {
        await Host().AddAsync("robin", "Robin", Invitation.Hash(Token), CancellationToken.None);
        // Delta gives up the public address before the door takes it.
        Assert.Equal(["install DeltaPerson-robin", "start DeltaPerson-robin", "stop Delta", "start Delta", "install DeltaDoor", "start DeltaDoor"], _services.Did);
        var plan = DoorPlan.Load(_dir)!;
        Assert.Equal(Public, plan.Public);
        Assert.Equal(new HostedPerson("robin", "Robin", "running"), Assert.Single(Host().List()));
        Assert.True(new Invitation(Robins).Opens(Token, DateTimeOffset.UtcNow));

        _services.Did.Clear();
        await Add("sam");  // the door is open: only theirs
        Assert.Equal(["install DeltaPerson-sam", "start DeltaPerson-sam"], _services.Did);
        Assert.Equal(plan.Primary, DoorPlan.Load(_dir)!.Primary);

        _services.Did.Clear();
        await Host().RemoveAsync("sam");
        Assert.Equal(["delete DeltaPerson-sam"], _services.Did);
        _services.Did.Clear();
        await Host().RemoveAsync("robin");
        Assert.Equal(["delete DeltaPerson-robin", "delete DeltaDoor", "stop Delta", "start Delta"], _services.Did);
        Assert.Null(DoorPlan.Load(_dir));
        Assert.Empty(Host().List());

        // Their data is kept, and somebody can have the same id again without getting it.
        Assert.False(Directory.Exists(Robins));
        Assert.Single(Directory.GetDirectories(Path.Combine(_dir, "people", "_removed"), "robin-*"));
        await Add("robin");
        Assert.Equal(["host", "invitation.json", "usage"], Directory.GetFileSystemEntries(Robins).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("install DeltaPerson-robin")]
    [InlineData("start DeltaPerson-robin")]
    [InlineData("start Delta")]
    [InlineData("install DeltaDoor")]
    [InlineData("start DeltaDoor")]
    public async Task AFailedStepIsUndone(string step)
    {
        _services.FailOnce = step;
        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => Add("robin"));
        Assert.EndsWith("Nothing was changed.", failed.Message);
        Assert.Null(DoorPlan.Load(_dir));
        Assert.False(Directory.Exists(Robins));
        Assert.Equal(new Dictionary<string, string> { ["Delta"] = "running" }, _services.All);
        await Add("robin");  // and it can be tried again
    }

    [Fact]
    public async Task OneThatDoesntAnswerIsUndoneAndNobodyElseIsTouched()
    {
        await Add("robin");
        var before = File.ReadAllText(DoorPlan.PathIn(_dir));
        _answers = _ => false;
        _services.Did.Clear();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Add("sam"));
        Assert.Equal(before, File.ReadAllText(DoorPlan.PathIn(_dir)));
        Assert.Equal(["install DeltaPerson-sam", "start DeltaPerson-sam", "delete DeltaPerson-sam"], _services.Did);
    }

    [Fact]
    public async Task ItSaysWhatCouldntBeUndone()
    {
        _answers = _ => false;
        _services.FailOnce = "delete DeltaPerson-robin";
        Assert.Contains("couldn't be undone: their Delta", (await Assert.ThrowsAsync<InvalidOperationException>(() => Add("robin"))).Message);
    }

    [Fact]
    public async Task NobodyIsAddedTwiceOrOverSomeonesFolder()
    {
        await Add("robin");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Add("robin"));
        Directory.CreateDirectory(DoorPlan.PersonFolder(_dir, "sam"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Add("sam"));
        Assert.True(Directory.Exists(DoorPlan.PersonFolder(_dir, "sam")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Host().RemoveAsync("nobody"));
    }

    [Fact]
    public async Task ANewInvitationReplacesTheOldOne()
    {
        await Host().AddAsync("robin", "Robin", Invitation.Hash(Token), CancellationToken.None);
        Host().Invite("robin", Invitation.Hash("robin.another"));
        Assert.False(new Invitation(Robins).Opens(Token, DateTimeOffset.UtcNow));
        Assert.True(new Invitation(Robins).Opens("robin.another", DateTimeOffset.UtcNow));
        Assert.Throws<InvalidOperationException>(() => Host().Invite("nobody", Invitation.Hash("x")));
    }

    [Fact]
    public async Task HostFinishesWhatStoppingInTheMiddleLeft()
    {
        await Add("robin");
        // Stopped before the door was there, and with somebody's service nobody has any more.
        _services.All.Remove("DeltaDoor");
        _services.All["DeltaPerson-old"] = "running";
        _services.Did.Clear();
        await Host().RepairAsync();
        Assert.Equal(["delete DeltaPerson-old", "stop Delta", "start Delta", "install DeltaDoor", "start DeltaDoor"], _services.Did);
        _services.Did.Clear();
        await Host().RepairAsync();
        Assert.Empty(_services.Did);

        // Stopped in the middle of closing it.
        File.Delete(DoorPlan.PathIn(_dir));
        await Host().RepairAsync();
        Assert.Equal(new Dictionary<string, string> { ["Delta"] = "running" }, _services.All);
    }

    [Fact]
    public async Task EachFolderIsOnlyItsOwnDeltas()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        // The install's folder, as it is on a server: Delta may change everything in it that doesn't say otherwise.
        var data = new DirectoryInfo(_dir);
        var acl = data.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(FolderAccess.ServiceSid("Delta"), FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        data.SetAccessControl(acl);
        File.WriteAllText(Path.Combine(_dir, "anthropic-key.txt"), "sk-ant-test");
        await Add("robin");
        await Add("sam");
        File.WriteAllText(Path.Combine(Robins, "delta.db"), "");

        Assert.Equal(["DeltaPerson-robin Modify"], Services(Robins));
        Assert.Equal(["DeltaPerson-robin Modify"], Services(Path.Combine(Robins, "delta.db")));
        Assert.Equal(["DeltaPerson-robin Modify"], Services(Path.Combine(Robins, "invitation.json")));
        Assert.Empty(Services(Path.Combine(_dir, "people")));
        // The plan and its key are read by all, and changed by none.
        string[] all = ["Delta ReadAndExecute", "DeltaDoor ReadAndExecute", "DeltaPerson-robin ReadAndExecute", "DeltaPerson-sam ReadAndExecute"];
        Assert.Equal(all, Services(DoorPlan.PathIn(_dir)));
        Assert.Equal(all, Services(Path.Combine(_dir, "door", "door.key")));
        Assert.Equal(["Delta Modify", "DeltaPerson-robin ReadAndExecute", "DeltaPerson-sam ReadAndExecute"], Services(Path.Combine(_dir, "anthropic-key.txt")));

        await Host().RemoveAsync("robin");
        var kept = Directory.GetDirectories(Path.Combine(_dir, "people", "_removed")).Single();
        Assert.Empty(Services(kept));
        Assert.Empty(Services(Path.Combine(kept, "delta.db")));
    }

    /// <summary>The services with access, and that nobody else but Host, Administrators and this test's user has any.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static List<string> Services(string path)
    {
        var known = new[] { "Delta", "DeltaDoor", "DeltaPerson-robin", "DeltaPerson-sam" }.ToDictionary(s => FolderAccess.ServiceSid(s).Value);
        FileSystemSecurity acl = Directory.Exists(path) ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
        return [.. acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Where(r => known.ContainsKey(r.IdentityReference.Value))
            .Select(r => $"{known[r.IdentityReference.Value]} {(r.FileSystemRights & ~FileSystemRights.Synchronize)}").Distinct().Order(StringComparer.Ordinal)];
    }

    [Fact]
    public void AServicesAccountIsWhatWindowsSaysItIs()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        foreach (var name in new[] { "DeltaPerson-robin", "DeltaDoor" })
        {
            using var sc = Process.Start(new ProcessStartInfo("sc.exe", $"showsid {name}") { RedirectStandardOutput = true, UseShellExecute = false })!;
            Assert.Contains(FolderAccess.ServiceSid(name).Value, sc.StandardOutput.ReadToEnd());
        }
    }

    [Theory]
    [InlineData("""{"id":"abcdefgh","op":"add-person","name":"robin","title":"Robin","invitation":"HASH"}""", true)]
    [InlineData("""{"id":"abcdefgh","op":"invite-person","name":"robin","invitation":"HASH"}""", true)]
    [InlineData("""{"id":"abcdefgh","op":"remove-person","name":"robin"}""", true)]
    [InlineData("""{"id":"abcdefgh","op":"add-person","name":"robin","title":"Robin"}""", false)]
    [InlineData("""{"id":"abcdefgh","op":"add-person","name":"robin","title":"Robin","invitation":"the link itself"}""", false)]
    [InlineData("""{"id":"abcdefgh","op":"add-person","name":"robin","invitation":"HASH"}""", false)]
    [InlineData("""{"id":"abcdefgh","op":"add-person","name":"..\\x","title":"Robin","invitation":"HASH"}""", false)]
    [InlineData("""{"id":"abcdefgh","op":"remove-person","name":"_removed"}""", false)]
    [InlineData("""{"id":"abcdefgh","op":"remove-person","name":5}""", false)]
    [InlineData("""{"id":"abcdefgh","op":"add-person","name":"robin","title":"Robin","invitation":"HASH","dailyTokens":500000}""", true)]
    [InlineData("""{"id":"abcdefgh","op":"limit-person","name":"robin","dailyTokens":0}""", true)]
    [InlineData("""{"id":"abcdefgh","op":"limit-person","name":"robin"}""", true)]
    [InlineData("""{"id":"abcdefgh","op":"limit-person","name":"robin","dailyTokens":-1}""", false)]
    [InlineData("""{"id":"abcdefgh","op":"limit-person","name":"robin","dailyTokens":"lots"}""", false)]
    [InlineData("""{"id":"abcdefgh","op":"limit-person","name":"robin","dailyTokens":1.5}""", false)]
    public void OnlyRealRequestsParse(string json, bool ok)
    {
        var request = HostRequest.Parse(json.Replace("HASH", Invitation.Hash(Token)));
        Assert.Equal(ok, request is not null);
        if (request is not null)
        {
            Assert.Equal(request, HostRequest.Parse(request.ToJson()));
        }
    }

    [Fact]
    public async Task SomeoneAddedCanSignInAndSomeoneRemovedCannot()
    {
        int port;
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        var url = $"http://127.0.0.1:{port}";
        using var processes = new ProcessServices(_dir, url);
        using var http = new HttpClient(new SocketsHttpHandler { UseCookies = false, UseProxy = false });
        var host = new PeopleHost(_dir, url, Path.Combine(_dir, "anthropic-key.txt"), processes,
            u => ReleaseUpdater.WaitForHealthyAsync(u, TimeSpan.FromSeconds(60)), NullLogger.Instance);
        async Task<HttpResponseMessage> Send(HttpMethod method, string path, string? token = null, object? body = null, string? invitation = null)
        {
            var request = new HttpRequestMessage(method, url + path) { Content = body is null ? null : JsonContent.Create(body) };
            request.Headers.Add(DeviceAuth.WebHeader, "1");
            if (token is not null) request.Headers.Add("Cookie", $"{DeviceAuth.SessionCookie}={token}");
            if (invitation is not null) request.Headers.Add(FrontDoor.InvitationHeader, invitation);
            return await http.SendAsync(request);
        }
        async Task<string> Me(string token) => await (await Send(HttpMethod.Get, "/api/me", token)).Content.ReadAsStringAsync();

        processes.Start("Delta");
        Assert.True(await ReleaseUpdater.WaitForHealthyAsync(url + "/api/health", TimeSpan.FromSeconds(60)));
        var jordan = Household.Session(await Send(HttpMethod.Post, "/api/setup", body: new { username = "jordan", password = "jordans password" }));

        await host.AddAsync("robin", "Robin", Invitation.Hash(Token), CancellationToken.None);
        var robin = Household.Session(await Send(HttpMethod.Post, "/api/setup", body: new { username = "robin", password = "robins password" }, invitation: Token));
        Assert.Contains("\"robin\"", await Me(robin));
        Assert.Contains("\"jordan\"", await Me(jordan));  // signed in before there was a door, and still

        await host.RemoveAsync("robin");
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/api/me", robin)).StatusCode);
        Assert.Contains("\"jordan\"", await Me(jordan));
        Assert.Equal(["Delta"], processes.Named(""));
    }

    [Fact]
    public async Task ALimitIsSetWhenAddedAndChangedAfter()
    {
        await Host().AddAsync("robin", "Robin", Invitation.Hash(Token), CancellationToken.None, 500_000);
        await Add("sam");
        Assert.Equal(500_000, DoorPlan.Load(_dir)!.Find("robin")!.DailyTokens);
        Assert.Null(DoorPlan.Load(_dir)!.Find("sam")!.DailyTokens);

        _services.Did.Clear();
        Host().Limit("robin", 0);
        Assert.Equal(0, DoorPlan.Load(_dir)!.Find("robin")!.DailyTokens);
        Host().Limit("robin", null);
        Assert.Null(DoorPlan.Load(_dir)!.Find("robin")!.DailyTokens);
        Assert.Empty(_services.Did);  // nobody's Delta restarts for it
        Assert.Throws<InvalidOperationException>(() => Host().Limit("alex", 5));
    }

    [Fact]
    public async Task APlanBeingReadCanStillBeReplaced()
    {
        await Add("robin");
        using var stop = new CancellationTokenSource();
        var reading = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested) Assert.NotNull(DoorPlan.Load(_dir));
        })).ToList();
        for (var i = 1; i <= 50; i++) Host().Limit("robin", i);
        await stop.CancelAsync();
        await Task.WhenAll(reading);
        Assert.Equal(50, DoorPlan.Load(_dir)!.Find("robin")!.DailyTokens);
    }

    private sealed class FakeServices : IServices
    {
        public Dictionary<string, string> All { get; } = new() { ["Delta"] = "running" };
        public List<string> Did { get; } = [];
        public string? FailOnce { get; set; }

        public IReadOnlyList<string> Named(string prefix) => [.. All.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))];
        public string? State(string service) => All.GetValueOrDefault(service);
        public void Install(string service, string arguments, string title, string description) => Do($"install {service}", () => All.Add(service, "stopped"));
        public void Start(string service) => Do($"start {service}", () => All[service] = "running");
        public void Stop(string service) => Do($"stop {service}", () => All[service] = "stopped");

        public void Delete(string service)
        {
            if (All.ContainsKey(service))
            {
                Do($"delete {service}", () => All.Remove(service));
            }
        }

        private void Do(string what, Action change)
        {
            if (FailOnce == what)
            {
                FailOnce = null;
                throw new InvalidOperationException($"Couldn't {what}.");
            }
            change();
            Did.Add(what);
        }
    }

}

/// <summary>Services as plain processes of Delta's app (this build's, or <paramref name="app"/>), with nothing real to reach.</summary>
internal sealed class ProcessServices(string data, string urls, string? app = null) : IServices, IDisposable
{
    private readonly Dictionary<string, (string Arguments, Process? Process)> _all = new() { ["Delta"] = ("", null) };

    public IReadOnlyList<string> Named(string prefix) => [.. _all.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))];
    public string? State(string service) => _all.TryGetValue(service, out var s) ? s.Process is { HasExited: false } ? "running" : "stopped" : null;
    public void Install(string service, string arguments, string title, string description) => _all.Add(service, (arguments, null));

    public void Start(string service)
    {
        var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { app ?? typeof(DeltaOptions).Assembly.Location }.Concat(_all[service].Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Concat([$"--Delta:DataDirectory={data}", $"--Delta:Urls={urls}", $"--Delta:OllamaUrl={TestIsolation.Nowhere}",
                $"--Delta:HomeAssistantUrl={TestIsolation.Nowhere}", $"--Delta:BridgeUrl={TestIsolation.Nowhere}/"]))
        {
            info.ArgumentList.Add(arg);
        }
        var process = Process.Start(info)!;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _all[service] = (_all[service].Arguments, process);
    }

    public void Stop(string service)
    {
        if (_all.TryGetValue(service, out var s) && s.Process is { } process)
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            process.Dispose();
            _all[service] = (s.Arguments, null);
        }
    }

    public void Delete(string service)
    {
        Stop(service);
        _all.Remove(service);
    }

    public void Dispose()
    {
        foreach (var service in _all.Keys.ToList())
        {
            Stop(service);
        }
    }
}

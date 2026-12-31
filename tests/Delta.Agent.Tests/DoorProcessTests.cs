using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Door;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// Two people on one install, as it runs: Jordan's Delta, Robin's and the front door, each its own process, with nothing
/// real to reach (no model key, no Home Assistant). One set of processes for all the tests here.
/// </summary>
public sealed class Household : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-household-" + Guid.NewGuid().ToString("N"));
    private readonly List<(string Name, Process Process, StringBuilder Said)> _running = [];

    public string Door { get; private set; } = "";
    public string Jordans { get; private set; } = "";
    public string Robins { get; private set; } = "";
    public string DoorKey => DoorPlan.Key(_dir);

    /// <summary>The sign-ins each made, through the door.</summary>
    public string JordansToken { get; private set; } = "";
    public string RobinsToken { get; set; } = "";
    public string RobinsInvitation { get; private set; } = "";

    public HttpClient Http { get; } = new(new SocketsHttpHandler { UseCookies = false, UseProxy = false }) { Timeout = TimeSpan.FromSeconds(60) };

    public async Task InitializeAsync()
    {
        (Door, Jordans, Robins) = (Free(), Free(), Free());
        new DoorPlan(Door, Jordans, [new("robin", "Robin", Robins)]).Save(_dir);
        RobinsInvitation = new Invitation(DoorPlan.PersonFolder(_dir, "robin")).Make("robin", DateTimeOffset.UtcNow);
        Start("Jordan's Delta");
        Start("Robin's Delta", "--Delta:Person=robin");
        Start("the door", "door");
        foreach (var url in new[] { Jordans, Robins, Door })
        {
            await AnswersAsync(url);
        }
        JordansToken = Session(await SendAsync(Door, HttpMethod.Post, "/api/setup", body: new { username = "jordan", password = "jordans password" }));
        RobinsToken = Session(await SendAsync(Door, HttpMethod.Post, "/api/setup", body: new { username = "robin", password = "robins password" },
            invitation: RobinsInvitation));
    }

    public async Task DisposeAsync()
    {
        foreach (var (_, process, _) in _running)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            process.Dispose();
        }
        Http.Dispose();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <param name="token">In a session cookie, as a browser sends it.</param>
    public async Task<HttpResponseMessage> SendAsync(string to, HttpMethod method, string path, string? token = null, object? body = null,
        string? invitation = null, string? bearer = null, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(method, to + path);
        request.Headers.Add(DeviceAuth.WebHeader, "1");
        if (token is not null) request.Headers.Add("Cookie", $"{DeviceAuth.SessionCookie}={token}");
        if (bearer is not null) request.Headers.Add("Authorization", "Bearer " + bearer);
        if (invitation is not null) request.Headers.Add(FrontDoor.InvitationHeader, invitation);
        foreach (var (name, value) in headers) request.Headers.Add(name, value);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await Http.SendAsync(request);
    }

    public static string Session(HttpResponseMessage answer)
    {
        Assert.True(answer.IsSuccessStatusCode, $"{(int)answer.StatusCode}: {answer.Content.ReadAsStringAsync().Result}");
        var cookie = answer.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(DeviceAuth.SessionCookie + "=", StringComparison.Ordinal));
        return cookie[(DeviceAuth.SessionCookie.Length + 1)..cookie.IndexOf(';')];
    }

    /// <summary>As Delta Host does when Jordan changes it.</summary>
    public void Limit(long? tokens)
    {
        var plan = DoorPlan.Load(_dir)!;
        (plan with { People = [.. plan.People.Select(p => p with { DailyTokens = tokens })] }).Save(_dir);
    }

    private void Start(string name, params string[] args)
    {
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        info.ArgumentList.Add(typeof(DeltaOptions).Assembly.Location);
        foreach (var arg in args.Concat([$"--Delta:DataDirectory={_dir}", $"--Delta:Urls={Door}", $"--Delta:OllamaUrl={TestIsolation.Nowhere}",
            $"--Delta:HomeAssistantUrl={TestIsolation.Nowhere}", $"--Delta:BridgeUrl={TestIsolation.Nowhere}/"]))
        {
            info.ArgumentList.Add(arg);
        }
        var said = new StringBuilder();
        var process = new Process { StartInfo = info };
        void Hear(object _, DataReceivedEventArgs e) { lock (said) { said.AppendLine(e.Data); } }
        process.OutputDataReceived += Hear;
        process.ErrorDataReceived += Hear;
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _running.Add((name, process, said));
    }

    private async Task AnswersAsync(string url)
    {
        var until = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < until && _running.All(r => !r.Process.HasExited))
        {
            try
            {
                if ((await Http.GetAsync(url + "/api/health")).IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
            }
            await Task.Delay(200);
        }
        throw new InvalidOperationException($"{url} didn't answer.\n" + string.Join("\n", _running.Select(r => { lock (r.Said) { return $"== {r.Name}\n{r.Said}"; } })));
    }

    private static string Free()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
    }
}

public sealed class DoorProcessTests(Household home) : IClassFixture<Household>
{
    private static async Task<JsonNode> Json(HttpResponseMessage answer)
    {
        Assert.True(answer.IsSuccessStatusCode, $"{(int)answer.StatusCode}: {await answer.Content.ReadAsStringAsync()}");
        return JsonNode.Parse(await answer.Content.ReadAsStringAsync())!;
    }

    [Fact]
    public async Task EachPersonGetsTheirOwnDelta()
    {
        var jordan = await Json(await home.SendAsync(home.Door, HttpMethod.Get, "/api/me", home.JordansToken));
        var robin = await Json(await home.SendAsync(home.Door, HttpMethod.Get, "/api/me", home.RobinsToken));
        Assert.Equal(("jordan", true), ((string?)jordan["username"], (bool)jordan["runsInstall"]!));
        Assert.Equal(("robin", false), ((string?)robin["username"], (bool)robin["runsInstall"]!));

        // By password too, in the other's browser: the username says whose, not the cookie that's there.
        var signedIn = await home.SendAsync(home.Door, HttpMethod.Post, "/api/login", home.JordansToken, new { username = "Robin", password = "robins password" });
        Assert.StartsWith("dlt_robin.", Household.Session(signedIn));
        var wrong = await home.SendAsync(home.Door, HttpMethod.Post, "/api/login", body: new { username = "robin", password = "jordans password" });
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
    }

    [Fact]
    public async Task WhatOneSavesTheOtherNeverSees()
    {
        await Json(await home.SendAsync(home.Door, HttpMethod.Post, "/api/profile", home.RobinsToken, new { text = "Allergic to walnuts" }));
        await Json(await home.SendAsync(home.Door, HttpMethod.Post, "/api/profile", home.JordansToken, new { text = "Planning a surprise" }));
        // A question goes in its asker's thread (with no model key the answer is an error, streamed).
        var asked = await home.SendAsync(home.Door, HttpMethod.Post, "/api/ask/stream", home.RobinsToken, new { text = "What should I get Jordan?" });
        Assert.Equal("text/event-stream", asked.Content.Headers.ContentType?.MediaType);
        Assert.NotEmpty(await asked.Content.ReadAsStringAsync());

        foreach (var (token, own, others) in new[] { (home.RobinsToken, "walnuts", "surprise"), (home.JordansToken, "surprise", "walnuts") })
        {
            var notebook = (await Json(await home.SendAsync(home.Door, HttpMethod.Get, "/api/notebook", token))).ToJsonString();
            Assert.Contains(own, notebook);
            Assert.DoesNotContain(others, notebook);
        }
        Assert.Contains("What should I get", (await Json(await home.SendAsync(home.Door, HttpMethod.Get, "/api/thread", home.RobinsToken))).ToJsonString());
        Assert.DoesNotContain("What should I get", (await Json(await home.SendAsync(home.Door, HttpMethod.Get, "/api/thread", home.JordansToken))).ToJsonString());
    }

    [Fact]
    public async Task TheHouseIsOfferedOnlyByWhoeverRunsTheInstall()
    {
        // Nothing is shared, so there's nothing to take; and Jordan's own Delta has nobody to take it from.
        var robins = await Json(await home.SendAsync(home.Door, HttpMethod.Get, "/api/household", home.RobinsToken));
        Assert.Null(robins["workspace"]);
        var none = await home.SendAsync(home.Door, HttpMethod.Post, "/api/household/join", home.RobinsToken, new { check = "ABCDE-FGHJK" });
        Assert.Equal(HttpStatusCode.BadRequest, none.StatusCode);
        Assert.Contains("Nothing is shared", await none.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await home.SendAsync(home.Door, HttpMethod.Post, "/api/household/join", home.JordansToken, new { check = "ABCDE-FGHJK" })).StatusCode);

        // A made-up offer, or a code asked for, gets nowhere through the door, and nowhere without its key.
        var offer = new { workspace = "household", ready = true };
        Assert.Equal(HttpStatusCode.NotFound, (await home.SendAsync(home.Door, HttpMethod.Post, "/door/household", home.JordansToken, offer)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await home.SendAsync(home.Robins, HttpMethod.Post, "/door/household", body: offer)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await home.SendAsync(home.Robins, HttpMethod.Post, "/door/household", body: offer,
            headers: [(FromDoor.KeyHeader, "a guess"), (FromDoor.PeerHeader, "127.0.0.1")])).StatusCode);
    }

    [Fact]
    public async Task ATokenIsRefusedByTheOthersDelta()
    {
        // Straight to each Delta, as if the door had sent it to the wrong one.
        Assert.Equal(HttpStatusCode.Unauthorized, (await home.SendAsync(home.Jordans, HttpMethod.Get, "/api/me", home.RobinsToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await home.SendAsync(home.Robins, HttpMethod.Get, "/api/me", home.JordansToken)).StatusCode);
        // One made to look like the other's gets nowhere through the door either.
        var secret = home.JordansToken["dlt_".Length..];
        Assert.Equal(HttpStatusCode.Unauthorized, (await home.SendAsync(home.Door, HttpMethod.Get, "/api/me", $"dlt_robin.{secret}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await home.SendAsync(home.Door, HttpMethod.Get, "/api/me", $"dlt_nobody.{secret}")).StatusCode);
    }

    [Fact]
    public async Task ADevicePairsWithWhoeverMadeTheCode()
    {
        foreach (var (token, person) in new[] { (home.RobinsToken, "robin"), (home.JordansToken, "") })
        {
            var code = (string)(await Json(await home.SendAsync(home.Door, HttpMethod.Post, "/api/pairing/code", token, new { })))["code"]!;
            var paired = await Json(await home.SendAsync(home.Door, HttpMethod.Post, "/api/pair", body: new { code, name = "Pixel", kind = "phone" }));
            var phone = (string)paired["token"]!;
            Assert.Equal(person, PersonId.Of(phone));
            Assert.Equal("Pixel", (string?)(await Json(await home.SendAsync(home.Door, HttpMethod.Get, "/api/me", bearer: phone)))["device"]!["name"]);
            Assert.False((await home.SendAsync(home.Door, HttpMethod.Post, "/api/pair", body: new { code, name = "Again", kind = "phone" })).IsSuccessStatusCode);
        }
    }

    [Fact]
    public async Task ASharedDeviceIsThePersonsWhoRunsItAndItsQuestionsComeThroughTheDoor()
    {
        async Task<HttpResponseMessage> Pair(string token)
        {
            var code = (string)(await Json(await home.SendAsync(home.Door, HttpMethod.Post, "/api/pairing/code", token, new { })))["code"]!;
            return await home.SendAsync(home.Door, HttpMethod.Post, "/api/pair", body: new { code, name = "Home Assistant", kind = "homeassistant" });
        }
        Assert.Contains("whoever runs Delta", await (await Pair(home.RobinsToken)).Content.ReadAsStringAsync());
        var house = (string)(await Json(await Pair(home.JordansToken)))["token"]!;
        // With no model key the answer is an error, which still says whom it was for.
        var asked = await home.SendAsync(home.Door, HttpMethod.Post, "/api/ask", bearer: house, body: new { text = "Hello", body = "assist_satellite.kitchen", area = "Kitchen" });
        Assert.Equal("guest", (string?)JsonNode.Parse(await asked.Content.ReadAsStringAsync())!["who"]);
        var jordans = await Json(await home.SendAsync(home.Door, HttpMethod.Get, "/api/bodies", home.JordansToken));
        Assert.Equal((true, false, "Kitchen"), ((bool)jordans["shown"]!, (bool)jordans["together"]!, (string?)jordans["bodies"]![0]!["name"]));
        // Nothing is shared with Robin, so the house's devices aren't theirs to see.
        var robins = await Json(await home.SendAsync(home.Door, HttpMethod.Get, "/api/bodies", home.RobinsToken));
        Assert.Equal((false, 0), ((bool)robins["shown"]!, robins["bodies"]!.AsArray().Count));
    }

    [Fact]
    public async Task AForgottenPasswordIsResetFromThePersonsOwnPhone()
    {
        async Task<string> Pair(string kind)
        {
            var code = (string)(await Json(await home.SendAsync(home.Door, HttpMethod.Post, "/api/pairing/code", home.RobinsToken, new { })))["code"]!;
            return (string)(await Json(await home.SendAsync(home.Door, HttpMethod.Post, "/api/pair", body: new { code, name = "Robin's " + kind, kind })))["token"]!;
        }
        Task<HttpResponseMessage> SignIn(string password) =>
            home.SendAsync(home.Door, HttpMethod.Post, "/api/login", body: new { username = "robin", password });
        var (phone, computer, browser) = (await Pair("phone"), await Pair("pc"), home.RobinsToken);

        // Not a browser, a computer or nobody; and never the other person's Delta.
        foreach (var refused in new[]
        {
            await home.SendAsync(home.Door, HttpMethod.Post, "/api/account/reset", browser, new { @new = "robins new password" }),
            await home.SendAsync(home.Door, HttpMethod.Post, "/api/account/reset", bearer: computer, body: new { @new = "robins new password" }),
        })
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await home.SendAsync(home.Door, HttpMethod.Post, "/api/account/reset", body: new { @new = "robins new password" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await home.SendAsync(home.Jordans, HttpMethod.Post, "/api/account/reset", bearer: phone, body: new { @new = "robins new password" })).StatusCode);

        try
        {
            var reset = await Json(await home.SendAsync(home.Door, HttpMethod.Post, "/api/account/reset", bearer: phone, body: new { @new = "robins new password" }));
            Assert.Equal("robin", (string?)reset["username"]);
            Assert.Equal(HttpStatusCode.Unauthorized, (await home.SendAsync(home.Door, HttpMethod.Get, "/api/me", browser)).StatusCode);
            Assert.True((await home.SendAsync(home.Door, HttpMethod.Get, "/api/me", bearer: phone)).IsSuccessStatusCode);
            Assert.True((await home.SendAsync(home.Door, HttpMethod.Get, "/api/me", home.JordansToken)).IsSuccessStatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await SignIn("robins password")).StatusCode);
            Household.Session(await SignIn("robins new password"));
            Assert.Contains("password was changed", (await Json(await home.SendAsync(home.Door, HttpMethod.Get, "/api/events?after=0", bearer: phone))).ToJsonString());
        }
        finally
        {
            // As the other tests know it.
            await home.SendAsync(home.Door, HttpMethod.Post, "/api/account/reset", bearer: phone, body: new { @new = "robins password" });
            home.RobinsToken = Household.Session(await SignIn("robins password"));
        }
    }

    [Fact]
    public async Task APasskeySignsInWhoeverItBelongsTo()
    {
        async Task<PasskeyTests.Authenticator> Add(string token, string password)
        {
            var key = new PasskeyTests.Authenticator();
            var make = await home.SendAsync(home.Door, HttpMethod.Post, "/api/account/passkeys/options", token, new { current = password });
            Assert.True(make.IsSuccessStatusCode);
            await Json(await home.SendAsync(home.Door, HttpMethod.Post, "/api/account/passkeys", token, key.Make((await make.Content.ReadFromJsonAsync<PasskeyToMake>())!)));
            return key;
        }
        async Task<string> Challenge() => (string)(await Json(await home.SendAsync(home.Door, HttpMethod.Post, "/api/login/passkey/options")))["challenge"]!;
        Task<HttpResponseMessage> SignIn(string to, PasskeyAnswer answer, string? cookie = null) => home.SendAsync(to, HttpMethod.Post, "/api/login/passkey", cookie, answer);

        using var jordans = await Add(home.JordansToken, "jordans password");
        using var robins = await Add(home.RobinsToken, "robins password");
        // In the other's browser too: the passkey says whose, not the cookie that's there.
        Assert.StartsWith("dlt_robin.", Household.Session(await SignIn(home.Door, robins.Answer(await Challenge()), home.JordansToken)));
        var jordan = Household.Session(await SignIn(home.Door, jordans.Answer(await Challenge()), home.RobinsToken));
        Assert.Equal("jordan", (string?)(await Json(await home.SendAsync(home.Door, HttpMethod.Get, "/api/me", jordan)))["username"]);

        // Once each; never at the other's Delta; and nobody's is refused.
        var used = robins.Answer(await Challenge());
        Household.Session(await SignIn(home.Door, used));
        Assert.Equal(HttpStatusCode.BadRequest, (await SignIn(home.Door, used)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SignIn(home.Jordans, robins.Answer(await Challenge()))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SignIn(home.Robins, jordans.Answer(await Challenge()))).StatusCode);
        using var nobodys = new PasskeyTests.Authenticator();
        Assert.Equal(HttpStatusCode.BadRequest, (await SignIn(home.Door, nobodys.Answer(await Challenge()))).StatusCode);

        // Each sees their own, and only a browser that's signed in makes one.
        foreach (var token in new[] { home.JordansToken, home.RobinsToken })
        {
            Assert.Single((await Json(await home.SendAsync(home.Door, HttpMethod.Get, "/api/account/passkeys", token)))["passkeys"]!.AsArray());
        }
        var code = (string)(await Json(await home.SendAsync(home.Door, HttpMethod.Post, "/api/pairing/code", home.JordansToken, new { })))["code"]!;
        var phone = (string)(await Json(await home.SendAsync(home.Door, HttpMethod.Post, "/api/pair", body: new { code, name = "Pixel", kind = "phone" })))["token"]!;
        Assert.Equal(HttpStatusCode.Forbidden, (await home.SendAsync(home.Door, HttpMethod.Post, "/api/account/passkeys/options", bearer: phone,
            body: new { current = "jordans password" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await home.SendAsync(home.Door, HttpMethod.Post, "/door/passkey", body: new { id = used.Id })).StatusCode);
    }

    [Fact]
    public async Task ALockedOutAddressIsToldToWaitNotThatItsPhoneIsntPaired()
    {
        var code = (string)(await Json(await home.SendAsync(home.Door, HttpMethod.Post, "/api/pairing/code", home.JordansToken, new { })))["code"]!;
        var phone = (string)(await Json(await home.SendAsync(home.Door, HttpMethod.Post, "/api/pair", body: new { code, name = "Pixel", kind = "phone" })))["token"]!;
        // As IIS passes on a call from the internet; "203.0.113.9" is the phone's address and someone's who guesses passwords.
        Task<HttpResponseMessage> From(string address, HttpMethod method, string path, string? bearer, object? body = null) =>
            home.SendAsync(home.Door, method, path, bearer: bearer, body: body, headers: ("X-Forwarded-For", address));
        const string Shared = "203.0.113.9";
        Assert.True((await From(Shared, HttpMethod.Get, "/api/me", phone)).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await From(Shared, HttpMethod.Get, "/api/me", "dlt_nobodys")).StatusCode);
        for (var i = 0; i < 9; i++)
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await From(Shared, HttpMethod.Post, "/api/login", null, new { username = "jordan", password = "a guess" })).StatusCode);
        }

        foreach (var path in new[] { "/api/me", "/api/captures" })  // Delta's own, and one passed to a workspace's engine
        {
            var locked = await From(Shared, HttpMethod.Get, path, phone);
            Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
            Assert.Contains("Wait 15 minutes", await locked.Content.ReadAsStringAsync());
        }
        var signIn = await From(Shared, HttpMethod.Post, "/api/login", null, new { username = "jordan", password = "jordans password" });
        Assert.Contains("Wait 15 minutes", await signIn.Content.ReadAsStringAsync());
        Assert.True((await From("203.0.113.10", HttpMethod.Get, "/api/me", phone)).IsSuccessStatusCode);  // still paired
    }

    [Fact]
    public async Task ASignInElsewhereComesBackToWhoStartedIt()
    {
        const string State = "a-state-only-robin-started";
        await Json(await home.SendAsync(home.Door, HttpMethod.Post, "/api/workspaces/personal/signin/expect", home.RobinsToken, new { state = State }));
        // The browser comes back from Google with no cookie, only the state.
        Assert.Contains("Signed in", await (await home.SendAsync(home.Door, HttpMethod.Get, $"/api/google/callback?state={State}&code=the-code")).Content.ReadAsStringAsync());
        var mine = await Json(await home.SendAsync(home.Door, HttpMethod.Get, $"/api/workspaces/personal/signin/code?state={State}", home.RobinsToken));
        Assert.Equal("the-code", (string?)mine["code"]);
    }

    [Fact]
    public async Task AnInvitationWorksOnceAndNamesAreNobodyElses()
    {
        Assert.False((bool)(await Json(await home.SendAsync(home.Door, HttpMethod.Get, "/api/setup", invitation: home.RobinsInvitation)))["needsSetup"]!);
        var again = await home.SendAsync(home.Door, HttpMethod.Post, "/api/setup", body: new { username = "robin2", password = "another password" },
            invitation: home.RobinsInvitation);
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        var taken = await home.SendAsync(home.Door, HttpMethod.Post, "/api/setup", body: new { username = "JORDAN", password = "another password" },
            invitation: home.RobinsInvitation);
        Assert.Contains("has that username", await taken.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task OnlyWhoeverRunsTheInstallManagesIt()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await home.SendAsync(home.Door, HttpMethod.Put, "/api/delta/key", home.RobinsToken,
            new { key = "sk-ant-somebody-elses-key-0000" })).StatusCode);
        async Task<HttpResponseMessage> AskHost(string op, string? name) => await home.SendAsync(home.Door, HttpMethod.Post, "/api/host", home.RobinsToken, new
        {
            json = new Delta.Host.HostRequest(Guid.NewGuid().ToString("N"), op, name).ToJson(),
            signature = new Delta.Sealing.KeySignature("nobody", DateTimeOffset.UtcNow.ToString("o"), "made-up"),
        });
        foreach (var (op, name) in new[] { ("update", null), ("update-server", null), ("check-updates", null), ("configure-releases", null), ("remove-person", "robin"), ("limit-person", "robin") })
        {
            Assert.Equal((op, HttpStatusCode.Forbidden), (op, (await AskHost(op, name)).StatusCode));
        }
        // A workspace of their own they may ask for, and Host isn't there to do it.
        var own = await AskHost("create", "personal");
        Assert.Equal(HttpStatusCode.BadRequest, own.StatusCode);
        Assert.Contains("Ask whoever runs it", await own.Content.ReadAsStringAsync());
        Assert.Null((await Json(await home.SendAsync(home.Door, HttpMethod.Get, "/api/offline/claude", home.RobinsToken)))["apiKey"]);
    }

    [Fact]
    public async Task WhoeverRunsTheInstallSeesHowMuchAPersonUsedAndLimitsIt()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await home.SendAsync(home.Door, HttpMethod.Get, "/api/install/people", home.RobinsToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await home.SendAsync(home.Door, HttpMethod.Post, "/door/today")).StatusCode);
        home.Limit(0);
        try
        {
            var robin = (await Json(await home.SendAsync(home.Door, HttpMethod.Get, "/api/install/people", home.JordansToken)))["people"]!.AsArray().Single()!;
            Assert.Equal(("robin", "Robin", 0, true, true, 0), ((string?)robin["id"], (string?)robin["name"], (long)robin["dailyTokens"]!,
                (bool)robin["answers"]!, (bool)robin["joined"]!, (long)robin["usedToday"]!));

            var asked = await home.SendAsync(home.Door, HttpMethod.Post, "/api/ask/stream", home.RobinsToken, new { text = "Good morning" });
            Assert.Contains("your limit for today on this server", await asked.Content.ReadAsStringAsync());
            Assert.Equal(0, (long)(await Json(await home.SendAsync(home.Door, HttpMethod.Get, "/api/delta/settings", home.RobinsToken)))["dailyLimit"]!);
            Assert.Null((await Json(await home.SendAsync(home.Door, HttpMethod.Get, "/api/delta/settings", home.JordansToken)))["dailyLimit"]);
        }
        finally
        {
            home.Limit(null);
        }
    }

    [Fact]
    public async Task OnlyTheDoorSaysWhereACallCameFrom()
    {
        // What only the door may ask: not through it, and not without its key.
        Assert.Equal(HttpStatusCode.NotFound, (await home.SendAsync(home.Door, HttpMethod.Post, "/door/username", body: new { username = "jordan" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await home.SendAsync(home.Jordans, HttpMethod.Post, "/door/username", body: new { username = "jordan" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await home.SendAsync(home.Jordans, HttpMethod.Get, "/api/health",
            headers: [(FromDoor.KeyHeader, "a guess"), (FromDoor.PeerHeader, "10.0.0.9")])).StatusCode);
        // A caller's own claims don't get through.
        Assert.Equal(HttpStatusCode.OK, (await home.SendAsync(home.Door, HttpMethod.Get, "/api/health",
            headers: [(FromDoor.KeyHeader, "a guess"), (FromDoor.PeerHeader, "10.0.0.9")])).StatusCode);

        // Failures from one address lock out that address, not everyone behind the door.
        (string, string)[] From(string address) => [(FromDoor.KeyHeader, home.DoorKey), (FromDoor.PeerHeader, address)];
        for (var i = 0; i < 10; i++)
        {
            await home.SendAsync(home.Robins, HttpMethod.Post, "/api/login", body: new { username = "robin", password = "wrong password" }, headers: From("203.0.113.7"));
        }
        var right = new { username = "robin", password = "robins password" };
        Assert.Equal(HttpStatusCode.TooManyRequests, (await home.SendAsync(home.Robins, HttpMethod.Post, "/api/login", body: right, headers: From("203.0.113.7"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await home.SendAsync(home.Robins, HttpMethod.Post, "/api/login", body: right, headers: From("203.0.113.8"))).StatusCode);
    }

    [Fact]
    public async Task AWorkspacesSocketGoesThroughToItsOwnDelta()
    {
        var code = (string)(await Json(await home.SendAsync(home.Door, HttpMethod.Post, "/api/workspaces/pairing-code", home.RobinsToken, new { name = "personal" })))["code"]!;
        var token = (string)(await Json(await home.SendAsync(home.Door, HttpMethod.Post, "/api/pair", body: new { code, name = "personal", kind = "workspace" })))["token"]!;
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
        await socket.ConnectAsync(new Uri(home.Door.Replace("http://", "ws://") + "/api/spoke/socket"), CancellationToken.None);
        Assert.Equal(WebSocketState.Open, socket.State);

        using var refused = new ClientWebSocket();
        refused.Options.SetRequestHeader("Authorization", "Bearer " + token);
        await Assert.ThrowsAsync<WebSocketException>(() => refused.ConnectAsync(new Uri(home.Jordans.Replace("http://", "ws://") + "/api/spoke/socket"), CancellationToken.None));
    }

    [Fact]
    public async Task TheWebsiteComesThroughAsItIs()
    {
        var page = await home.SendAsync(home.Door, HttpMethod.Get, "/");
        Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
        Assert.Equal("DENY", page.Headers.GetValues("X-Frame-Options").Single());
        Assert.Contains("login-form", await page.Content.ReadAsStringAsync());
    }
}

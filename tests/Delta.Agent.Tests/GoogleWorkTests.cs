using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Workspaces.Spoke;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>A workspace's Google account, signed in from a device and read live through Google's MCP servers (stand-ins here).</summary>
public sealed class GoogleWorkTests : IDisposable
{
    private const string ClientId = "1234-abc.apps.googleusercontent.com";
    private const string Secret = "GOCSPX-stand-in-secret";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-google-" + Guid.NewGuid().ToString("N"));

    public GoogleWorkTests() => Directory.CreateDirectory(_dir);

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

    [Fact]
    public async Task ItSignsInFromADeviceAndItsAgentReadsThroughGooglesReadOnlyTools()
    {
        var google = new Google();
        var instance = new WorkspaceInstance("work", Path.Combine(_dir, "work"), machineScope: false);
        var secrets = new WorkspaceSecrets(instance);
        string? opened = null;
        var setup = new WorkspaceSetup(instance, secrets, () => "running", google)
        {
            OpenBrowser = url => { opened = url; return true; },
        };
        async Task<JsonObject> Run(JsonObject request) => (await setup.RunAsync(request, CancellationToken.None)).Reply;

        Assert.Contains("apps.googleusercontent.com", (string?)(await Run(new JsonObject { ["op"] = "google-start", ["clientId"] = "nope", ["clientSecret"] = Secret }))["error"]);
        Assert.Equal("none", (string?)(await Run(new JsonObject { ["op"] = "google-status" }))["state"]);

        var started = await Run(new JsonObject { ["op"] = "google-start", ["clientId"] = ClientId, ["clientSecret"] = Secret });
        Assert.True((bool)started["opened"]!);
        Assert.Equal(opened, (string?)started["url"]);
        var query = System.Web.HttpUtility.ParseQueryString(new Uri(opened!).Query);
        Assert.Equal((ClientId, "offline", "S256", "code"), (query["client_id"], query["access_type"], query["code_challenge_method"], query["response_type"]));
        Assert.Contains("https://www.googleapis.com/auth/gmail.readonly", query["scope"]!.Split(' '));
        Assert.DoesNotContain(query["scope"]!.Split(' '), s => s.EndsWith("/gmail.modify") || s.EndsWith("/calendar.events"));
        Assert.StartsWith("http://127.0.0.1:", query["redirect_uri"]);
        Assert.Equal(GoogleWork.Client.From(secrets.Get(GoogleWork.ClientSecret)), new GoogleWork.Client(ClientId, Secret));
        Assert.Equal("waiting", (string?)(await Run(new JsonObject { ["op"] = "google-status" }))["state"]);

        // The browser comes back: a stray request first (wrong state), then Google's.
        using (var browser = new HttpClient())
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await browser.GetAsync($"{query["redirect_uri"]}?code=x&state=guess")).StatusCode);
            var back = await browser.GetStringAsync($"{query["redirect_uri"]}?code=the-code&state={Uri.EscapeDataString(query["state"]!)}");
            Assert.Contains("Signed in as jordan@work.test", back);
        }
        Assert.Equal(query["code_challenge"], Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(google.Verifier!)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_'));
        Assert.Equal("the-refresh", secrets.Get(GoogleWork.RefreshSecret));

        // Asked how it went: connected, each server tried, and the workspace restarts once to use it.
        var status = await setup.RunAsync(new JsonObject { ["op"] = "google-status" }, CancellationToken.None);
        Assert.True(status.Restart);
        Assert.Equal(("connected", "jordan@work.test"), ((string?)status.Reply["state"], (string?)status.Reply["google"]!["account"]));
        Assert.Equal(1, (int)status.Reply["servers"]![0]!["reads"]!);
        Assert.False((await setup.RunAsync(new JsonObject { ["op"] = "google-status" }, CancellationToken.None)).Restart);
        Assert.DoesNotContain(Secret, status.Reply.ToJsonString());

        // Its agent gets only the tools Google marks read only, and calls them with a token from the lasting sign-in.
        var source = new GoogleSource(() => instance.Config.Connectors.GoogleAccount is not null && secrets.Has(GoogleWork.RefreshSecret),
            new GoogleTokens(() => GoogleWork.Client.From(secrets.Get(GoogleWork.ClientSecret)), () => secrets.Get(GoogleWork.RefreshSecret), google),
            NullLogger.Instance, google);
        Assert.Empty(source.Tools);
        var before = google.Refreshed;
        await source.PrepareAsync(CancellationToken.None);
        Assert.Equal(["gmail_search_threads", "calendar_search_threads", "drive_search_threads", "docs_search_threads"], source.Tools.Select(t => t.Name));
        Assert.StartsWith("Gmail (the work account, read only): ", source.Tools[0].Description);
        var said = await source.RunAsync("gmail_search_threads", Input("""{ "query": "from:pat newer_than:7d" }"""), CancellationToken.None);
        Assert.Equal("2 threads for from:pat newer_than:7d", said);
        Assert.Equal("Unknown tool gmail_send_message.", await source.RunAsync("gmail_send_message", Input("{}"), CancellationToken.None));
        Assert.All(google.Calls, c => Assert.Equal("Bearer the-access", c));
        Assert.Equal(before + 1, google.Refreshed);  // one access token for every call

        // Signing out revokes it at Google and forgets it here.
        await Run(new JsonObject { ["op"] = "google-remove" });
        Assert.Equal("the-refresh", google.Revoked);
        Assert.Null(secrets.Get(GoogleWork.RefreshSecret));
        Assert.Null(instance.Config.Connectors.GoogleAccount);
        Assert.Empty(source.Tools);
    }

    [Fact]
    public async Task AWebClientSignsInFromAnyDeviceThroughDelta()
    {
        var google = new Google { Redirect = "https://delta.example/api/google/callback" };
        var instance = new WorkspaceInstance("work", Path.Combine(_dir, "work"), machineScope: false);
        var secrets = new WorkspaceSecrets(instance);
        var setup = new WorkspaceSetup(instance, secrets, () => "running", google) { OpenBrowser = _ => throw new InvalidOperationException("Not on this machine.") };
        async Task<JsonObject> Run(JsonObject request) => (await setup.RunAsync(request, CancellationToken.None)).Reply;
        JsonObject Start(string? redirect) => new() { ["op"] = "google-start", ["kind"] = "web", ["clientId"] = ClientId, ["clientSecret"] = Secret, ["redirect"] = redirect };

        Assert.Contains("https", (string?)(await Run(Start("http://192.168.1.110:5180/api/google/callback")))["error"]);
        Assert.Contains("/api/google/callback", (string?)(await Run(Start("https://delta.example/api/monarch/callback")))["error"]);
        var started = await Run(Start(google.Redirect));
        Assert.True((bool)started["web"]!);
        var query = System.Web.HttpUtility.ParseQueryString(new Uri((string)started["url"]!).Query);
        Assert.Equal((google.Redirect, (string?)started["state"]), (query["redirect_uri"], query["state"]));
        Assert.Equal("web", GoogleWork.Client.From(secrets.Get(GoogleWork.ClientSecret))!.Kind);

        // The device brings the code back (from Delta); only the state this workspace made is taken, once.
        Assert.Contains("too old", (string?)(await Run(new JsonObject { ["op"] = "google-complete", ["state"] = "made-up", ["code"] = "the-code" }))["error"]);
        var done = await setup.RunAsync(new JsonObject { ["op"] = "google-complete", ["state"] = query["state"], ["code"] = "the-code" }, CancellationToken.None);
        Assert.True(done.Restart);
        Assert.Equal(("connected", "jordan@work.test", "web"), ((string?)done.Reply["state"], (string?)done.Reply["google"]!["account"], (string?)done.Reply["google"]!["kind"]));
        Assert.Equal(query["code_challenge"], Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(google.Verifier!)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_'));
        Assert.Contains("too old", (string?)(await Run(new JsonObject { ["op"] = "google-complete", ["state"] = query["state"], ["code"] = "the-code" }))["error"]);

        // Signing in again keeps the client and its kind.
        var again = await Run(new JsonObject { ["op"] = "google-start", ["redirect"] = google.Redirect });
        Assert.True((bool)again["web"]!);
    }

    [Fact]
    public async Task ASignInGoogleTurnsDownIsSaidOnceAndAWorkingOneClearsIt()
    {
        var google = new Google { RefuseRefresh = true };
        var said = new List<string?>();
        var tokens = new GoogleTokens(() => new GoogleWork.Client(ClientId, Secret), () => "the-refresh", google) { Refused = s => { said.Add(s); return Task.CompletedTask; } };
        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => tokens.GetAsync(CancellationToken.None));
        Assert.Contains("sign in again", failed.Message);
        Assert.Equal(["invalid_grant: Token has been expired or revoked."], said);
        google.RefuseRefresh = false;
        await tokens.GetAsync(CancellationToken.None);
        Assert.Equal([null], said.Skip(1));

        var sent = new List<string>();
        var needs = new SignInNeeds();
        await needs.NeedsAsync("google", "WORK: sign in to Google again", "note");  // not linked yet: kept
        Assert.Equal("WORK: sign in to Google again", needs.Of("google"));
        needs.Send = (m, _) => { sent.Add(m.ToJsonString()); return Task.CompletedTask; };
        await needs.FlushAsync(CancellationToken.None);
        await needs.NeedsAsync("google", "WORK: sign in to Google again", "note");
        await needs.FineAsync("google");
        await needs.FineAsync("google");
        Assert.Equal(2, sent.Count);
        Assert.Contains("\"ok\":true", sent[1]);
    }

    [Fact]
    public void ServerSentEventsGiveTheAnswerToTheRequest()
    {
        var body = "event: message\ndata: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\"}\n\nevent: message\ndata: {\"jsonrpc\":\"2.0\",\"id\":7,\"result\":{\"tools\":[]}}\n\n";
        Assert.NotNull(McpHttpClient.FromEvents(body, 7)?["result"]);
        Assert.Null(McpHttpClient.FromEvents(body, 8));
        Assert.Equal("jordan@work.test", GoogleWork.EmailOf(IdToken("jordan@work.test")));
    }

    private static Dictionary<string, JsonElement> Input(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    private static string IdToken(string email) =>
        "e30." + Convert.ToBase64String(Encoding.UTF8.GetBytes($$"""{"email":"{{email}}"}""")).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".sig";

    /// <summary>Google's token endpoint and MCP servers, as they answer.</summary>
    private sealed class Google : HttpMessageHandler
    {
        public string? Verifier;
        public string? Revoked;
        public string? Redirect;
        public bool RefuseRefresh;
        public int Refreshed;
        public List<string> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "oauth2.googleapis.com")
            {
                var form = System.Web.HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
                if (uri.AbsolutePath == "/revoke")
                {
                    Revoked = form["token"];
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }
                if (form["grant_type"] == "authorization_code")
                {
                    Assert.Equal(("the-code", ClientId, Secret), (form["code"], form["client_id"], form["client_secret"]));
                    if (Redirect is not null)
                    {
                        Assert.Equal(Redirect, form["redirect_uri"]);
                    }
                    Verifier = form["code_verifier"];
                    return Json(new JsonObject
                    {
                        ["access_token"] = "first", ["refresh_token"] = "the-refresh", ["id_token"] = IdToken("jordan@work.test"),
                        ["scope"] = string.Join(' ', GoogleWork.Scopes.Skip(2)), ["expires_in"] = 3599,
                    });
                }
                Assert.Equal("the-refresh", form["refresh_token"]);
                if (RefuseRefresh)
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("""{"error":"invalid_grant","error_description":"Token has been expired or revoked."}""", Encoding.UTF8, "application/json"),
                    };
                }
                Refreshed++;
                return Json(new JsonObject { ["access_token"] = "the-access", ["expires_in"] = 3599 });
            }
            Assert.EndsWith("mcp.googleapis.com", uri.Host);
            Calls.Add(request.Headers.Authorization!.ToString());
            var message = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            var id = (int?)message["id"];
            switch ((string?)message["method"])
            {
                case "initialize":
                    var init = Json(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["protocolVersion"] = McpHttpClient.ProtocolVersion } });
                    init.Headers.Add("Mcp-Session-Id", "s-1");
                    return init;
                case "notifications/initialized":
                    return new HttpResponseMessage(HttpStatusCode.Accepted);
                case "tools/list":
                    Assert.Equal("s-1", request.Headers.GetValues("Mcp-Session-Id").Single());
                    var tools = new JsonArray(Tool("search_threads", true), Tool("send_message", false), Tool("no_hint", null));
                    var events = $"event: message\ndata: {new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["tools"] = tools } }.ToJsonString()}\n\n";
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(events, Encoding.UTF8, "text/event-stream") };
                case "tools/call":
                    var query = (string?)message["params"]!["arguments"]!["query"];
                    return Json(new JsonObject
                    {
                        ["jsonrpc"] = "2.0", ["id"] = id,
                        ["result"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = $"2 threads for {query}" }) },
                    });
                default:
                    return new HttpResponseMessage(HttpStatusCode.BadRequest);
            }
        }

        private static JsonObject Tool(string name, bool? readOnly) => new()
        {
            ["name"] = name,
            ["description"] = $"The {name} tool.",
            ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["query"] = new JsonObject { ["type"] = "string" } } },
            ["annotations"] = readOnly is { } r ? new JsonObject { ["readOnlyHint"] = r } : new JsonObject(),
        };

        private static HttpResponseMessage Json(JsonObject o) =>
            new(HttpStatusCode.OK) { Content = new StringContent(o.ToJsonString(), Encoding.UTF8, "application/json") };
    }
}

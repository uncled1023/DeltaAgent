using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Delta.Phone.Assistant;
using Xunit;

namespace Delta.Phone.Tests;

/// <summary>The phone stays with Delta's answer when the connection drops, and never leaves room for a second one.</summary>
public sealed class TurnFollowerTests
{
    /// <summary>A Delta on a real socket: each connection is handled by the next step, so it can be cut anywhere.</summary>
    private sealed class Server : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        public List<string> Requests { get; } = [];
        public List<string?> Keys { get; } = [];
        public string Address { get; }

        public Server(params Func<StreamWriter, Task>[] steps)
        {
            _listener.Start();
            Address = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
            _ = Task.Run(async () =>
            {
                foreach (var step in steps)
                {
                    using var client = await _listener.AcceptTcpClientAsync();
                    client.LingerState = new LingerOption(true, 0);  // closing cuts it off
                    var stream = client.GetStream();
                    var (request, body) = await ReadAsync(stream);
                    lock (Requests)
                    {
                        Requests.Add(request);
                        Keys.Add(body.Length > 0 ? (string?)JsonNode.Parse(body)!["key"] : null);
                    }
                    await using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                    try
                    {
                        await step(writer);
                    }
                    catch (IOException)
                    {
                    }
                }
                _listener.Stop();
            });
        }

        private static async Task<(string Request, string Body)> ReadAsync(Stream stream)
        {
            var text = new StringBuilder();
            var one = new byte[1];
            while (!text.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await stream.ReadAsync(one) == 1)
            {
                text.Append((char)one[0]);
            }
            var lines = text.ToString().Split("\r\n");
            var length = lines.FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) is { } l ? int.Parse(l[15..]) : 0;
            var body = new byte[length];
            await stream.ReadExactlyAsync(body);
            return (lines[0].Replace(" HTTP/1.1", "", StringComparison.Ordinal), Encoding.UTF8.GetString(body));
        }

        public void Dispose() => _listener.Stop();
    }

    private static async Task Head(StreamWriter w, string status = "200 OK") =>
        await w.WriteAsync($"HTTP/1.1 {status}\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n");

    private static Func<StreamWriter, Task> Says(params string[] events) => async w =>
    {
        await Head(w);
        foreach (var e in events)
        {
            await w.WriteAsync(e);
        }
        await Task.Delay(50);  // read before it's cut
    };

    private static Func<StreamWriter, Task> Status(string status) => w => Head(w, status);

    private const string Turn = "event: turn\ndata: {\"id\":7}\n\n";
    private const string Done = "id: 4\nevent: done\ndata: {\"reply\":\"You're free.\",\"topicId\":3,\"tools\":[]}\n\n";
    private static string Event(int seq, string kind, string value) => $"id: {seq}\nevent: {kind}\ndata: {{\"value\":\"{value}\"}}\n\n";

    private static readonly HttpClient Http = new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(1), PooledConnectionLifetime = TimeSpan.Zero });

    private readonly List<string> _seen = [];
    private int _unreachable;

    private TurnFollower Follower(params string[] addresses) => new(Http, () => addresses, () => Task.FromResult("t"), unreachable: () => _unreachable++)
    {
        FirstWait = TimeSpan.FromMilliseconds(10), GiveUp = TimeSpan.FromMilliseconds(400), GiveUpUnsure = TimeSpan.FromMilliseconds(400),
        Silent = TimeSpan.FromMilliseconds(700),
    };

    private Task<JsonObject> Ask(TurnFollower follower) =>
        follower.AskAsync(new JsonObject { ["text"] = "Am I free?" }, (k, v) => _seen.Add(v.Length > 0 ? $"{k}:{v}" : k)).WaitAsync(TimeSpan.FromSeconds(20));

    /// <summary>An address where nothing listens.</summary>
    private static string Nowhere()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return $"http://127.0.0.1:{port}";
    }

    [Fact]
    public async Task ADroppedConnectionPicksUpWhereItWas()
    {
        using var delta = new Server(Says(Turn, Event(1, "tool", "calendar"), Event(2, "reset", ""), Event(3, "text", "You're ")), Says(Turn, Done));
        Assert.Equal("You're free.", (string?)(await Ask(Follower(delta.Address)))["reply"]);
        Assert.Equal(["POST /api/ask/stream", "GET /api/turns/7/events?after=3"], delta.Requests);
        Assert.Equal(["turn:7", "tool:calendar", "reset", "text:You're ", "lost", "back", "turn:7"], _seen);
    }

    [Fact]
    public async Task OneThatNeverLeftThePhoneMayBeAnsweredThere()
    {
        // What DeltaClient.IsUnreachable takes for "Delta can't be reached": refused or timed out, or the proxy's word for it.
        Assert.True(await Assert.ThrowsAnyAsync<Exception>(() => Ask(Follower(Nowhere())))
            is HttpRequestException { StatusCode: null } or TaskCanceledException);
        Assert.Equal(1, _unreachable);
        using var proxy = new Server(Status("502 Bad Gateway"));
        Assert.Equal(HttpStatusCode.BadGateway, (await Assert.ThrowsAsync<HttpRequestException>(() => Ask(Follower(proxy.Address)))).StatusCode);
        Assert.Empty(_seen);
    }

    [Fact]
    public async Task ALockedOutAddressIsToldToWaitAndThePhoneDoesntAnswerInstead()
    {
        using var delta = new Server(Status("429 Too Many Requests"));
        var refused = await Assert.ThrowsAsync<HttpRequestException>(() => Ask(Follower(delta.Address)));
        Assert.Equal((HttpStatusCode.TooManyRequests, TurnFollower.TooManyTries), (refused.StatusCode, refused.Message));
        Assert.Equal(0, _unreachable);
    }

    [Fact]
    public async Task TheOtherAddressIsTried()
    {
        using var delta = new Server(Says(Turn, Done));
        await Ask(Follower(Nowhere(), delta.Address));
        Assert.Single(delta.Requests);
    }

    [Fact]
    public async Task OneThatMayHaveArrivedIsSentAgainAsTheSameQuestion()
    {
        using var delta = new Server(_ => Task.CompletedTask, Says(Turn, Done));  // took it, and the connection died
        await Ask(Follower(delta.Address));
        Assert.Equal(["POST /api/ask/stream", "POST /api/ask/stream"], delta.Requests);
        Assert.NotNull(delta.Keys[0]);
        Assert.Equal(delta.Keys[0], delta.Keys[1]);
    }

    [Fact]
    public async Task OneThatMayHaveArrivedIsNeverAnsweredOnThePhone()
    {
        using var delta = new Server(_ => Task.CompletedTask);  // then gone for good
        await Assert.ThrowsAsync<AnswerPendingException>(() => Ask(Follower(delta.Address)));
    }

    [Fact]
    public async Task OnceDeltaHasItThePhoneSaysWhereTheAnswerWillBe()
    {
        using var delta = new Server(Says(Turn));
        var ex = await Assert.ThrowsAsync<AnswerPendingException>(() => Ask(Follower(delta.Address)));
        Assert.Contains("still on it", ex.Message);
        Assert.Equal(["turn:7", "lost"], _seen);
    }

    [Fact]
    public async Task ASilentConnectionIsADeadOne()
    {
        using var delta = new Server(async w => { await Head(w); await w.WriteAsync(Turn); await Task.Delay(1000); }, Says(Turn, Done));
        Assert.Equal("You're free.", (string?)(await Ask(Follower(delta.Address)))["reply"]);
    }

    [Fact]
    public async Task TheBeatKeepsItAlive()
    {
        using var delta = new Server(async w =>
        {
            await Head(w);
            await w.WriteAsync(Turn);
            for (var i = 0; i < 5; i++)
            {
                await Task.Delay(250);  // longer than Silent altogether
                await w.WriteAsync(": still here\n\n");
            }
            await w.WriteAsync(Done);
            await Task.Delay(50);
        });
        await Ask(Follower(delta.Address));
        Assert.Equal(["turn:7"], _seen);
    }

    [Fact]
    public async Task DeltasOwnEndingsArentTriedAgain()
    {
        using var delta = new Server(Says(Turn, "id: 1\nevent: error\ndata: {\"error\":\"Stopped.\",\"status\":\"stopped\"}\n\n"));
        Assert.Equal("stopped", (await Assert.ThrowsAsync<TurnEndedException>(() => Ask(Follower(delta.Address)))).Status);
        using var refused = new Server(Status("401 Unauthorized"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Assert.ThrowsAsync<HttpRequestException>(() => Ask(Follower(refused.Address)))).StatusCode);
        using var forgot = new Server(Status("404 Not Found"));
        await Assert.ThrowsAsync<TurnEndedException>(() => Follower(forgot.Address).FollowAsync(9, (_, _) => { }));
    }

    [Fact]
    public async Task BackOnTheNetworkItTriesAtOnce()
    {
        using var delta = new Server(Says(Turn), Says(Turn, Done));
        var follower = new TurnFollower(Http, () => [delta.Address], () => Task.FromResult("t")) { FirstWait = TimeSpan.FromMinutes(1) };
        var lost = new TaskCompletionSource();
        var answer = follower.AskAsync(new JsonObject { ["text"] = "Am I free?" }, (k, _) => { if (k == "lost") { lost.TrySetResult(); } });
        await lost.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);
        follower.Wake();
        Assert.Equal("You're free.", (string?)(await answer.WaitAsync(TimeSpan.FromSeconds(5)))["reply"]);
    }

    [Fact]
    public async Task LeavingStopsListeningOnly()
    {
        using var delta = new Server(async w => { await Head(w); await w.WriteAsync(Turn); await Task.Delay(500); });
        using var leave = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Follower(delta.Address).FollowAsync(7, (_, _) => { }, leave.Token));
    }
}

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant;

/// <summary>Delta ended the question without an answer. Status: failed, stopped (the Stop button) or interrupted (it was restarted).</summary>
public sealed class TurnEndedException(string message, string status) : InvalidOperationException(message)
{
    public string Status => status;
}

/// <summary>
/// Delta has the question (or may have), but can't be reached to hear the answer. It's written all the same and will be in the
/// conversation, so nothing else may answer it: that would be a second answer, or do the same thing twice.
/// </summary>
public sealed class AnswerPendingException(string message) : InvalidOperationException(message);

/// <summary>
/// The phone's side of a turn (Delta's Turns.cs): asks, and stays with the answer when the connection drops. Three cases:
/// <list type="bullet">
/// <item>The question never left the phone: an unreachable error, so the phone may answer by itself.</item>
/// <item>It left, but nothing came back: it's sent again with the same key, which Delta takes for the same question.</item>
/// <item>Delta said which turn it is: from then on it's only ever picked up again, from where it was.</item>
/// </list>
/// No Android in here, so it's tested on its own (Delta.Phone.Tests).
/// </summary>
/// <param name="http">Doesn't reuse connections: one that died unnoticed would leave it unknown whether the question arrived.</param>
/// <param name="bases">Delta's addresses, the last good one first.</param>
/// <param name="answered">Called with the address that answered.</param>
/// <param name="unreachable">Called when none did.</param>
public sealed class TurnFollower(HttpClient http, Func<IReadOnlyList<string>> bases, Func<Task<string>> token,
    Action<string>? answered = null, Action? unreachable = null)
{
    /// <summary>Delta writes something at least every 10 seconds: this long without, the connection is dead.</summary>
    public TimeSpan Silent { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long to keep trying to get back to an answer before saying it'll be in the chat.</summary>
    public TimeSpan GiveUp { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>The same while it isn't known whether the question arrived.</summary>
    public TimeSpan GiveUpUnsure { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Delta takes nothing from this address for a while: too many failed sign-ins from it, by whatever device.</summary>
    public const string TooManyTries = "Too many tries from here. Wait 15 minutes, then try again.";

    public TimeSpan FirstWait { get; init; } = TimeSpan.FromMilliseconds(500);

    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The network changed: whatever is waiting to try again does so now.</summary>
    public void Wake() => Interlocked.Exchange(ref _wake, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    /// <summary>
    /// Asks, and returns the finished answer ({reply, topicId, tools, cards}). <paramref name="on"/> gets ("turn", id) once Delta
    /// has it, then text, tool and reset as it's written, and ("lost", "") and ("back", "") for the connection.
    /// </summary>
    public Task<JsonObject> AskAsync(JsonObject question, Action<string, string> on, CancellationToken ct = default)
    {
        var body = (JsonObject)question.DeepClone();
        body["key"] = Guid.NewGuid().ToString("N");
        return RunAsync(Encoding.UTF8.GetBytes(body.ToJsonString()), null, on, ct);
    }

    /// <summary>An answer that's already being written (asked before the app was closed, or on another device), from its start.</summary>
    public Task<JsonObject> FollowAsync(long turn, Action<string, string> on, CancellationToken ct = default) => RunAsync(null, turn, on, ct);

    private async Task<JsonObject> RunAsync(byte[]? question, long? turn, Action<string, string> on, CancellationToken ct)
    {
        var listening = new Listening { Turn = turn, On = on };
        var wait = FirstWait;
        System.Diagnostics.Stopwatch? lost = null;
        while (true)
        {
            Exception problem;
            var wake = _wake.Task;  // taken before trying, so a change of network during the try counts
            try
            {
                using var response = await OpenAsync(question, listening, ct);
                if (lost is not null && listening.Turn is not null)
                {
                    on("back", "");
                }
                (lost, wait) = (null, FirstWait);
                if (await ReadAsync(response, listening, ct) is { } done)
                {
                    return done;
                }
                problem = new IOException("The connection to Delta ended before the answer did.");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsConnection(ex))
            {
                problem = ex;
            }
            if (listening.Turn is null && !listening.Sent)
            {
                throw problem;  // Delta never saw it
            }
            if (lost is null)
            {
                lost = System.Diagnostics.Stopwatch.StartNew();
                if (listening.Turn is not null)
                {
                    on("lost", "");
                }
            }
            if (lost.Elapsed >= (listening.Turn is null ? GiveUpUnsure : GiveUp))
            {
                throw new AnswerPendingException(listening.Turn is null
                    ? "I lost the connection just as you asked. If Delta got it, the answer will be in the chat; if it isn't there, ask again."
                    : "I lost the connection, but Delta is still on it. The answer will be in the chat.");
            }
            await Task.WhenAny(Task.Delay(wait, ct), wake);
            ct.ThrowIfCancellationRequested();
            wait = TimeSpan.FromTicks(Math.Min(wait.Ticks * 2, TimeSpan.FromSeconds(10).Ticks));
        }
    }

    /// <summary>The stream, from whichever address answers: the question, or the turn from where it was.</summary>
    private async Task<HttpResponseMessage> OpenAsync(byte[]? question, Listening listening, CancellationToken ct)
    {
        var bearer = await token();
        Exception? problem = null;
        foreach (var address in bases())
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Silent);
            var sending = listening.Turn is null ? new Question(question!) : null;
            using var request = sending is null
                ? new HttpRequestMessage(HttpMethod.Get, $"{address.TrimEnd('/')}/api/turns/{listening.Turn}/events?after={listening.After}")
                : new HttpRequestMessage(HttpMethod.Post, address.TrimEnd('/') + "/api/ask/stream") { Content = sending };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsConnection(ex))
            {
                listening.Sent |= sending?.Left == true;
                problem = ex;  // try the other address: the same question, by its key
                continue;
            }
            if (response.IsSuccessStatusCode)
            {
                listening.Sent = true;
                answered?.Invoke(address);
                return response;
            }
            var status = response.StatusCode;
            response.Dispose();
            problem = new HttpRequestException(status == HttpStatusCode.TooManyRequests ? TooManyTries : $"Delta: HTTP {(int)status}", null, status);
            if (IsConnection(problem))
            {
                continue;  // the proxy: Delta itself isn't running there, so it didn't get it
            }
            throw status == HttpStatusCode.NotFound && listening.Turn is not null
                ? new TurnEndedException("Delta doesn't have that question any more.", "failed")
                : problem;
        }
        unreachable?.Invoke();
        throw problem ?? new HttpRequestException("Delta has no address yet.");
    }

    /// <summary>Reads until the end; null when the connection ended first.</summary>
    private async Task<JsonObject?> ReadAsync(HttpResponseMessage response, Listening listening, CancellationToken ct)
    {
        using var silence = CancellationTokenSource.CreateLinkedTokenSource(ct);
        silence.CancelAfter(Silent);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(silence.Token));
        string? kind = null;
        var seq = 0L;
        while (await reader.ReadLineAsync(silence.Token) is { } line)
        {
            silence.CancelAfter(Silent);
            if (line.StartsWith("id: ", StringComparison.Ordinal))
            {
                _ = long.TryParse(line.AsSpan(4), out seq);
            }
            else if (line.StartsWith("event: ", StringComparison.Ordinal))
            {
                kind = line[7..];
            }
            else if (line.StartsWith("data: ", StringComparison.Ordinal) && kind is not null)
            {
                var data = JsonNode.Parse(line[6..]) as JsonObject ?? [];
                switch (kind)
                {
                    case "turn":
                        listening.Turn = (long?)data["id"];
                        listening.On("turn", listening.Turn?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "");
                        break;
                    case "done":
                        return data;
                    case "error":
                        throw new TurnEndedException((string?)data["error"] ?? "Delta couldn't answer that.", (string?)data["status"] ?? "failed");
                    default:
                        listening.After = Math.Max(listening.After, seq);
                        listening.On(kind, (string?)data["value"] ?? "");
                        break;
                }
                kind = null;
            }
        }
        return null;
    }

    /// <summary>The connection, not Delta: gone, silent, refused, or the proxy saying Delta is down.</summary>
    private static bool IsConnection(Exception ex) => ex is IOException or TimeoutException or OperationCanceledException
        or System.Net.Sockets.SocketException or HttpRequestException
        {
            StatusCode: null or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout,
        };

    private sealed class Listening
    {
        public long? Turn { get; set; }
        public long After { get; set; }
        public bool Sent { get; set; }
        public required Action<string, string> On { get; init; }
    }

    /// <summary>The question's bytes, and whether any of them may have left the phone.</summary>
    private sealed class Question : ByteArrayContent
    {
        public Question(byte[] json) : base(json) => Headers.ContentType = new MediaTypeHeaderValue("application/json");

        public bool Left { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            Left = true;
            return base.SerializeToStreamAsync(stream, context);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            Left = true;
            return base.SerializeToStreamAsync(stream, context, ct);
        }
    }
}

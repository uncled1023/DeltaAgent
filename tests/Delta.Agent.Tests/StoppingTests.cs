using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using Delta.Agent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>Delta stops without waiting for what's meant to stay open (<see cref="Stopping"/>).</summary>
public sealed class StoppingTests : IDisposable
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);  // well under the host's 30

    private readonly DeltaOptions _options = new() { DataDirectory = Path.Combine(Path.GetTempPath(), "delta-stop-" + Guid.NewGuid().ToString("N")), Engine = false };

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_options.DataDirectory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task AWorkspacesOpenLinkDoesntHoldUpTheStop()
    {
        var server = await SpokeServer.StartAsync(_options);
        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", "Bearer " + server.Pair("personal"));
        await ws.ConnectAsync(new Uri(server.Url.Replace("http://", "ws://") + "/api/spoke/socket"), CancellationToken.None);
        var hello = Encoding.UTF8.GetBytes($$"""{"type":"hello","version":{{Delta.Workspaces.SpokeApi.Version}},"boot":"x"}""");
        await ws.SendAsync(hello, WebSocketMessageType.Text, true, CancellationToken.None);
        var welcome = await ws.ReceiveAsync(new byte[4096], CancellationToken.None);
        Assert.Equal(WebSocketMessageType.Text, welcome.MessageType);  // linked, and it stays open

        var clock = Stopwatch.StartNew();
        await server.DisposeAsync();
        Assert.True(clock.Elapsed < Soon, $"took {clock.Elapsed}");
        Assert.Empty(server.Errors);
    }

    [Fact]
    public async Task AWaitingPollIsLetGoAndAShortRequestFinishes()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        Stopping.LetRequestsGo(app);
        var arrived = new CountdownEvent(2);
        app.MapGet("/poll", async (CancellationToken ct) =>
        {
            arrived.Signal();
            await Task.Delay(TimeSpan.FromSeconds(50), ct);
            return "late";
        });
        app.MapGet("/save", async (CancellationToken ct) =>
        {
            arrived.Signal();
            await Task.Delay(500, ct);
            return "saved";
        });
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        var poll = http.GetAsync("/poll");
        var save = http.GetStringAsync("/save");
        Assert.True(await Task.Run(() => arrived.Wait(Soon)));

        var clock = Stopwatch.StartNew();
        await app.StopAsync();
        Assert.True(clock.Elapsed < Soon, $"took {clock.Elapsed}");
        Assert.Equal("saved", await save);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await poll).StatusCode);
    }
}

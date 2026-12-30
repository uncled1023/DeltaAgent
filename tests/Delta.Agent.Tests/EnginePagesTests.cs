using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Sealing;
using Delta.Workspaces;
using Delta.Workspaces.Spoke;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// The engine's pages from Delta (stage H1): a device asks Delta for a page, Delta forwards it to the workspace it's for, and
/// the workspace serves it for its own data from its loopback-only pages. A file comes in parts and an upload goes in parts.
/// Only an Open workspace serves them.
/// </summary>
public sealed class EnginePagesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-pages-" + Guid.NewGuid().ToString("N"));

    public EnginePagesTests() => Directory.CreateDirectory(_dir);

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

    [Theory]
    [MemberData(nameof(SpokeServer.Transports), MemberType = typeof(SpokeServer))]
    public async Task ADevicesPageIsServedByTheWorkspaceItsFor(string transport)
    {
        // The board's engine, serving its pages on this machine only (as WorkspaceHost does), with no background work.
        var instance = new WorkspaceInstance("board", Path.Combine(_dir, "board"), machineScope: false);
        instance.Update(c => c with
        {
            Connectors = new WorkspaceConnectors { HomeAssistantUrl = "http://ha.local:8123", Calendars = ["calendar.board"] },
            Settings = new WorkspaceSettings { Out = "full" }.ToJson(),
        });
        var secrets = new WorkspaceSecrets(instance);
        secrets.Set(WorkspaceSecrets.Anthropic, "sk-test");
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton<EnginePages>();
        var hosted = builder.Services.Where(d => d.ServiceType == typeof(IHostedService)).ToList();
        Assert.True(WorkspaceEngine.Add(builder.Services, instance, secrets));
        foreach (var engineWork in builder.Services.Where(d => d.ServiceType == typeof(IHostedService) && !hosted.Contains(d)).ToList())
        {
            builder.Services.Remove(engineWork);
        }
        await using var board = builder.Build();
        var group = board.MapGroup("/api");
        EnginePages.Guard(group);
        EngineApi.Map(group, board.Services.GetRequiredService<DeltaOptions>());
        await board.StartAsync();

        // A note with a recording longer than a page call carries.
        var captures = board.Services.GetRequiredService<Captures>();
        var audio = new byte[EnginePages.MaxChunk * 2 + 12345];
        new Random(7).NextBytes(audio);
        var upload = captures.StartUpload();
        using (var stream = new MemoryStream(audio))
        {
            await captures.AppendUploadAsync(upload, 0, stream, CancellationToken.None);
        }
        var note = await captures.AddAsync(new CaptureInput(Kind: "conversation", Title: "Hall booking call", Upload: upload, FileName: "call.m4a",
            MediaType: "audio/mp4"), CancellationToken.None);

        // Only the workspace itself reaches its pages: no token, no page.
        var pages = board.Services.GetRequiredService<EnginePages>();
        using (var direct = new HttpClient())
        {
            var address = board.Urls.First();
            Assert.Equal(HttpStatusCode.Unauthorized, (await direct.GetAsync($"{address}/api/captures")).StatusCode);
        }
        await Assert.ThrowsAsync<PageRefusedException>(() => pages.SendAsync(new JsonObject { ["method"] = "GET", ["path"] = "/../secrets" }, CancellationToken.None));

        // Delta, with no engine of its own (the board is the default), the user's phone approved, and the board signed Open.
        var options = new DeltaOptions { DataDirectory = Path.Combine(_dir, "delta"), Engine = false, DefaultWorkspace = "board" };
        await using var server = await SpokeServer.StartAsync(options, engineApi: true);
        // Every page finds what it needs in a workspace's engine: no service only Delta has (a page asking for one would fail there).
        var inBoard = board.Services.GetRequiredService<IServiceProviderIsService>();
        var inDelta = server.Get<IServiceProviderIsService>();
        var missing = ((IEndpointRouteBuilder)board).DataSources.SelectMany(d => d.Endpoints)
            .Where(e => e.Metadata.GetMetadata<EngineRoute>() is not null)
            .SelectMany(e => e.Metadata.OfType<System.Reflection.MethodInfo>().Take(1).SelectMany(m => m.GetParameters())
                .Where(p => inDelta.IsService(p.ParameterType) && !inBoard.IsService(p.ParameterType))
                .Select(p => $"{e.DisplayName}: {p.ParameterType.Name}"))
            .ToList();
        Assert.Empty(missing);
        Assert.NotEmpty(((IEndpointRouteBuilder)board).DataSources.SelectMany(d => d.Endpoints).Where(e => e.Metadata.GetMetadata<EngineRoute>() is not null));
        using var phone = new SealingTests.TestDevice("Pixel");
        var keys = server.Get<KeyDirectory>();
        var at = SealFormat.Now();
        Assert.Null(keys.Register(1, phone.Name, phone.AgreePub, phone.SignPub, at, SealFormat.B64u(phone.Sign(SealFormat.RegisterStatement(phone.KeyId, 1, at)))).Error);
        var (ownerPub, _, owner) = SealFormat.NewOwner();
        instance.Update(c => c with { OwnerCheck = SealFormat.OwnerCheck(ownerPub, "board") });  // as the code made on the phone carries it
        using (owner)
        {
            Assert.Null(keys.Setup(ownerPub, phone.KeyId, new KeySignature(SealFormat.Owner, at, SealFormat.SignWith(owner,
                SealFormat.EnrollStatement(phone.KeyId, phone.AgreePub, phone.SignPub, phone.Name, at, SealFormat.Owner)))));
        }
        using var identity = WorkspaceIdentity.Load(secrets);
        var store = new WorkspaceStore(instance);
        HubLink Link(HubConnection connection) => new(instance, secrets, identity, store, () => null, [], NullLogger<HubLink>.Instance, connection)
        {
            Calls = new WorkspaceCalls(instance, identity, store, board.Services.GetRequiredService<DeltaTools>(), captures, null,
                NullLogger<HubLink>.Instance, pages: pages),
        };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var hub = server.Get<WorkspaceHub>();
        void Sign(WorkspaceSettings settings)
        {
            // As a device does: newer than the settings it changed (the ones in force here and on Delta).
            var json = (settings with { Version = SealFormat.NextSettingsVersion(Math.Max(hub.SettingsOf("board").Version,
                instance.Config.SettingsVersion ?? 0), DateTimeOffset.UtcNow) }).ToJson();
            var when = SealFormat.Now();
            Assert.Null(hub.SaveSettings("board", json, new KeySignature(phone.KeyId, when,
                SealFormat.B64u(phone.Sign(SealFormat.SettingsStatement("board", json, when, phone.KeyId))))));
        }
        using (var firstConnection = server.Connect(instance, secrets, transport))
        using (var first = Link(firstConnection))
        {
            await first.StartAsync(cts.Token);
            while (!hub.Online("board"))
            {
                await Task.Delay(50, cts.Token);
            }
            await first.StopAsync(CancellationToken.None);
        }
        Sign(new WorkspaceSettings { Out = "full" });
        using var connection = server.Connect(instance, secrets, transport);
        using var link = Link(connection);
        await link.StartAsync(cts.Token);
        while (!instance.Settings.Open)
        {
            await Task.Delay(50, cts.Token);
        }

        // The phone, paired with Delta.
        var devices = server.Get<Devices>();
        var token = devices.Pair(devices.NewCode("test").Code, "Pixel", "phone").Token!;
        using var http = new HttpClient { BaseAddress = new Uri(server.Url) };
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/captures", cts.Token)).StatusCode);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // Where the phone's pages can be read (GET /api/pages/workspaces): the board (Open, in touch), the default. Delta's own
        // habits and routines are apart (/api/delta).
        var forward = server.Get<EngineForward>();
        Assert.Equal(new PagePlaces("board", [new PagePlace("board", Online: true)], "board"), forward.Places() with { List = [.. forward.Places().List] },
            new PlacesComparer());
        // A person, as the board knows them.
        board.Services.GetRequiredService<People>().AddFact("Jordan", "Chairs the garden committee");
        var jordan = await http.GetFromJsonAsync<JsonObject>("/api/people/Jordan?in=board", cts.Token);
        Assert.Contains(jordan!["facts"]!.AsArray(), f => (string?)f?["text"] == "Chairs the garden committee");

        // Its notes, from the board: by name, and as the default.
        foreach (var path in new[] { "/api/captures?in=board", "/api/captures" })
        {
            var list = await http.GetFromJsonAsync<JsonArray>(path, cts.Token);
            Assert.Contains(list!, n => (long?)n?["id"] == note.Id && (string?)n?["title"] == "Hall booking call");
        }
        // The recording, whole (in parts on the way) and a range of it.
        var file = await http.GetAsync($"/api/captures/{note.Id}/file?in=board", cts.Token);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Equal("audio/mp4", file.Content.Headers.ContentType?.MediaType);
        Assert.Equal(audio, await file.Content.ReadAsByteArrayAsync(cts.Token));
        using (var ranged = new HttpRequestMessage(HttpMethod.Get, $"/api/captures/{note.Id}/file?in=board"))
        {
            ranged.Headers.Range = new RangeHeaderValue(EnginePages.MaxChunk - 50, EnginePages.MaxChunk + 49);
            var part = await http.SendAsync(ranged, cts.Token);
            Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
            Assert.Equal(audio[(EnginePages.MaxChunk - 50)..(EnginePages.MaxChunk + 50)], await part.Content.ReadAsByteArrayAsync(cts.Token));
        }
        // An upload's piece larger than a call carries goes in parts at their offsets.
        var started = await (await http.PostAsync("/api/captures/uploads?in=board", null, cts.Token)).Content.ReadFromJsonAsync<JsonObject>(cts.Token);
        var piece = new ByteArrayContent(audio[..(EnginePages.MaxChunk + 1000)]);
        piece.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var put = await http.PutAsync($"/api/captures/uploads/{(string?)started!["id"]}?offset=0&in=board", piece, cts.Token);
        Assert.Equal(EnginePages.MaxChunk + 1000, (long?)(await put.Content.ReadFromJsonAsync<JsonObject>(cts.Token))!["length"]);
        // JSON in: a note changed through Delta.
        Assert.True((await http.PutAsJsonAsync($"/api/captures/{note.Id}?in=board", new { title = "Hall call" }, cts.Token)).IsSuccessStatusCode);
        Assert.Equal("Hall call", captures.Get(note.Id)!.Title);
        // The board's own change log says who asked: the user, on this phone.
        var renamed = (await http.GetFromJsonAsync<JsonObject>($"/api/changes?kind=capture&item={note.Id}&in=board", cts.Token))!["groups"]!.AsArray()[0]!;
        Assert.Equal(("you", "phone", "Pixel"), ((string?)renamed["by"], (string?)renamed["via"], (string?)renamed["device"]));
        Assert.Equal("Hall call", (string?)renamed["changes"]![0]!["fields"]!.AsArray().Single(f => (string?)f!["field"] == "Title")!["after"]);
        // Each was written to the board's audit log, without the recording's bytes.
        var audit = store.RecentAudit(100);
        Assert.Contains(audit, e => e.Question == "page: GET /api/captures");
        Assert.Contains(audit, e => e.Question.StartsWith($"page: GET /api/captures/{note.Id}/file", StringComparison.Ordinal) && e.ForDelta.Contains("bytes of a file"));

        // The phone's offline changes, synced with Delta: those on the engine's items go to the board, merged there as Delta did;
        // the user's facts stay Delta's. A ref made offline names the new loop in a later op, and comes back mapped.
        static SyncOp Op(string kind, JsonObject data) => new(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, kind, data);
        var sync = server.Get<Sync>();
        var batch = new SyncBatch("Pixel", DateTimeOffset.UtcNow,
        [
            Op("loop.add", new JsonObject { ["direction"] = "mine", ["what"] = "Book the hall for March", ["ref"] = "r-hall" }),
            Op("loop.status", new JsonObject { ["id"] = "r-hall", ["status"] = "done" }),
            Op("shopping.add", new JsonObject { ["name"] = "Coffee filters", ["ref"] = "r-filters" }),
            Op("fact.add", new JsonObject { ["text"] = "Jordan chairs the garden committee" }),
        ]);
        var synced = await sync.ApplyAsync(batch, cts.Token);
        Assert.All(synced, r => Assert.Equal(SyncStatus.Applied, r.Status));
        var boardLoops = board.Services.GetRequiredService<Loops>().Everywhere(null, includeClosed: true);
        var hall = Assert.Single(boardLoops, l => l.What == "Book the hall for March");
        Assert.Equal(LoopStatus.Done, hall.Status);
        Assert.Equal(hall.Id, synced[0].ServerId);
        Assert.Contains(board.Services.GetRequiredService<Shopping>().OpenItems(), i => i.Name == "Coffee filters");
        Assert.Empty(server.Get<Shopping>().OpenItems());
        Assert.Contains(server.Get<ThreadStore>().ProfileFacts(), f => f.Text == "Jordan chairs the garden committee");
        Assert.Equal(hall.Id, sync.RefMap(Sync.Refs(batch))["r-hall"]);
        // Sent again (the phone didn't hear back): the first results, nothing twice.
        Assert.Equal(synced.Select(r => r.Status), (await sync.ApplyAsync(batch, cts.Token)).Select(r => r.Status));
        Assert.Single(board.Services.GetRequiredService<Loops>().Everywhere(null, includeClosed: true), l => l.What == "Book the hall for March");
        // What the phone answers from offline: the board's shopping list, though Delta has none of its own.
        var snapshot = await server.Get<OfflineData>().SnapshotAsync(cts.Token);
        Assert.Contains(snapshot["lists"]!["shopping"]!.AsArray(), i => (string?)i!["summary"] == "Coffee filters");

        // A workspace Delta doesn't have, and a Sealed one: no page.
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/captures?in=nope", cts.Token)).StatusCode);
        // Sealed (both sides say so, as the calls test has it).
        instance.Update(c => c with { Settings = WorkspaceSettings.Default.ToJson() });
        Sign(WorkspaceSettings.Default);
        var refused = await http.GetAsync("/api/captures?in=board", cts.Token);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("Sealed", (string?)(await refused.Content.ReadFromJsonAsync<JsonObject>(cts.Token))!["error"]);
        // ... and it's no longer a place to read pages.
        Assert.Empty(forward.Places().List);
        await link.StopAsync(CancellationToken.None);
        await board.StopAsync();
    }

    /// <summary>Places by what they say (the list compared item by item).</summary>
    private sealed class PlacesComparer : IEqualityComparer<PagePlaces>
    {
        public bool Equals(PagePlaces? a, PagePlaces? b) =>
            a is not null && b is not null && a.Default == b.Default && a.List.SequenceEqual(b.List);

        public int GetHashCode(PagePlaces p) => p.Default.GetHashCode(StringComparison.Ordinal);
    }
}

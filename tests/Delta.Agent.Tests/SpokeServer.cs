using System.Net;
using Delta.Agent;
using Delta.Workspaces;
using Delta.Workspaces.Spoke;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// Delta's spoke endpoints as Delta maps them (<see cref="SpokeEndpoints"/>, behind DeviceAuth), served on a local port,
/// so a workspace's link is tested over the wire: the WebSocket and HTTP alike (docs/orchestrator-build.md, F2).
/// </summary>
internal sealed class SpokeServer : IAsyncDisposable
{
    /// <summary>The two ways a workspace's messages go: every link test runs over both.</summary>
    public static readonly TheoryData<string> Transports = new("socket", "http");

    private readonly WebApplication _app;

    private SpokeServer(WebApplication app, string url, Problems problems)
    {
        _app = app;
        Url = url;
        _problems = problems;
    }

    private readonly Problems _problems;

    /// <summary>Errors the server logged (a test that expects none can say so).</summary>
    public IReadOnlyList<string> Errors => _problems.All;

    /// <summary>Delta's address.</summary>
    public string Url { get; }

    public IServiceProvider Services => _app.Services;

    public T Get<T>() where T : notnull => _app.Services.GetRequiredService<T>();

    /// <param name="add">The test's own instances (registered last, so they're the ones the endpoints use).</param>
    /// <param name="webSockets">False: a Delta (or a proxy in front of it) that doesn't take WebSockets.</param>
    /// <param name="engineApi">Also the engine's pages, forwarded to the workspace they're for (as Delta: EngineForward).</param>
    public static async Task<SpokeServer> StartAsync(DeltaOptions options, Action<IServiceCollection>? add = null, bool webSockets = true,
        bool engineApi = false, Action<WebApplication, Microsoft.AspNetCore.Routing.RouteGroupBuilder>? map = null)
    {
        Directory.CreateDirectory(options.DataDirectory);
        if (!File.Exists(options.DataPath("anthropic-key.txt")))
        {
            File.WriteAllText(options.DataPath("anthropic-key.txt"), "sk-test");  // Delta's services want one; nothing here calls a model
        }
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        var problems = new Problems();
        builder.Logging.AddProvider(problems);
        builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        DeltaServices.Add(builder.Services, options);
        DeltaServices.AddHub(builder.Services);  // as Delta registers it, its background services left off
        add?.Invoke(builder.Services);
        var app = builder.Build();
        Stopping.LetRequestsGo(app);
        if (webSockets)
        {
            app.UseWebSockets();
        }
        if (engineApi)
        {
            app.UseRouting();
            app.Use(EngineForward.Middleware);
        }
        // As Delta's /api group: the caller is who its token says, and a workspace's token reaches only these.
        var api = app.MapGroup("/api").AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            if (http.RequestServices.GetRequiredService<DeviceAuth>().Authorize(http) is not { } caller)
            {
                return Results.Unauthorized();
            }
            http.Items[DeviceAuth.CallerKey] = caller;
            return await next(context);
        });
        api.MapSpoke();
        map?.Invoke(app, api);
        Delta.Updates.UpdateEndpoints.MapUpdates(api);
        if (engineApi)
        {
            EngineApi.Map(api, options);
        }
        await app.StartAsync();
        var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new SpokeServer(app, url, problems);
    }

    /// <summary>Pairs the workspace with a code made for it (as Settings → Workspaces does); its token.</summary>
    public string Pair(string workspace)
    {
        var devices = Get<Devices>();
        var (code, _) = devices.NewCode("test", workspace);
        return devices.Pair(code, workspace, Devices.WorkspaceKind).Token!;
    }

    /// <summary>The workspace paired with Delta here (as its pair command leaves it: Delta's address and its token).</summary>
    public void PairWith(WorkspaceInstance instance, WorkspaceSecrets secrets)
    {
        if (secrets.Get(WorkspaceSecrets.HubToken) is null)
        {
            secrets.Set(WorkspaceSecrets.HubToken, Pair(instance.Name));
        }
        instance.Update(c => c with { Hub = Url });
    }

    /// <summary>The workspace paired with Delta here, and its link over <paramref name="transport"/>.</summary>
    public HubConnection Connect(WorkspaceInstance instance, WorkspaceSecrets secrets, string transport)
    {
        PairWith(instance, secrets);
        return new HubConnection(instance, secrets, Open(transport));
    }

    /// <summary>The messages really went the way the test says (a WebSocket that fell back to HTTP would hide a broken one).</summary>
    public static void AssertWent(HubConnection connection, string transport)
    {
        var link = connection.Get();
        if (transport == "socket")
        {
            Assert.False(Assert.IsType<HubSocket>(link).OverHttp);
        }
        else
        {
            Assert.IsType<HubClient>(link);
        }
    }

    public static Func<string, string, PublishedFeed, IWorkspaceLink> Open(string transport) => transport switch
    {
        "socket" => (url, token, feed) => new HubSocket(url, token, feed),
        "http" => (url, token, feed) => new HubClient(url, token) { Feed = feed },
        _ => throw new ArgumentException(transport),
    };

    /// <summary>What the server logged as an error, with the exception.</summary>
    private sealed class Problems : ILoggerProvider, ILogger
    {
        private readonly List<string> _all = [];

        public IReadOnlyList<string> All
        {
            get
            {
                lock (_all)
                {
                    return [.. _all];
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                lock (_all)
                {
                    _all.Add($"{formatter(state, exception)} {exception}");
                }
            }
        }

        public void Dispose()
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

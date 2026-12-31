using Delta.Agent;
using Delta.Sealing;
using Delta.Workspaces;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Delta.Host;

/// <summary>What a device sends to have Host do something: the request and its signature.</summary>
public sealed record HostCall(string? Json, KeySignature? Signature);

/// <summary>
/// Delta's side of Delta Host: a signed request from a device goes into the folder Host reads, and Host's answer and state
/// come back. Delta checks the signature too, to say at once when it's wrong, but Host is the one that trusts it.
/// </summary>
public static class HostEndpoints
{
    public static void MapHost(this RouteGroupBuilder api)
    {
        // Is Host running on this server, and which workspaces does it run?
        api.MapGet("/host", (DeltaOptions options, HttpContext http) =>
        {
            if (!FromADevice(http))
            {
                return Refused;
            }
            var status = Queue(options).Status(DateTimeOffset.UtcNow);
            return Results.Ok(new
            {
                running = status is not null,
                server = options.RunsInstall,  // whether they may update it, or only have workspaces of their own on it
                version = status?.Version,
                workspaces = status?.Workspaces ?? [],
                release = status?.Release,
                people = status?.People ?? [],
            });
        });

        api.MapPost("/host", (HostCall call, DeltaOptions options, KeyDirectory keys, Devices devices, HttpContext http) =>
        {
            if (!FromADevice(http))
            {
                return Refused;
            }
            if (HostRequest.Parse(call.Json) is not { } request || call.Signature is not { } signature)
            {
                return Results.BadRequest(new { error = "A request for Host and a device's signature are required." });
            }
            // On somebody else's server: workspaces of their own only. Host holds to it too.
            if (!options.RunsInstall && !DeltaHost.IsTheirs(request.Op))
            {
                return Results.Json(new { error = "Only whoever runs this server can do that." }, statusCode: 403);
            }
            var queue = Queue(options);
            if (queue.Status(DateTimeOffset.UtcNow) is null)
            {
                return Results.BadRequest(new { error = options.RunsInstall ? "Delta Host isn't running on this server (install-service.ps1 installs it)."
                    : "Delta Host isn't running on this server. Ask whoever runs it." });
            }
            var view = keys.View();
            if (view.OwnerPub is not { } owner || HostRequest.Signer(call.Json!, signature, view.Keys, owner) is null)
            {
                return Results.BadRequest(new { error = "It isn't signed by one of your approved devices." });
            }
            string? code = null, hub = null;
            if (request.Op == "create")
            {
                // Made for that name, as Settings → Workspaces → Add a workspace makes one: the new workspace pairs with it.
                var by = ((Caller)http.Items[DeviceAuth.CallerKey]!).Device!.PairedBy;
                code = devices.NewCode(by, request.Name).Code;
                hub = LocalHub(options.Urls);
            }
            queue.Submit(new HostEnvelope(call.Json!, signature, view, code, hub));
            return Results.Ok(new { id = request.Id });
        });

        // How a request went: { done: false } while Host hasn't got to it.
        api.MapGet("/host/requests/{id}", (string id, DeltaOptions options, HttpContext http) =>
        {
            if (!FromADevice(http))
            {
                return Refused;
            }
            return Queue(options).Result(id) is { } result
                ? Results.Ok(new { done = true, ok = result.Ok, error = result.Error })
                : Results.Ok(new { done = false });
        });
    }

    public static HostQueue Queue(DeltaOptions options) => new(options.DataPath("host"));

    /// <summary>Delta's address from this machine: its first URL, with a wildcard host made the loopback.</summary>
    public static string LocalHub(string urls)
    {
        var first = urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "http://127.0.0.1:5180";
        var uri = new UriBuilder(first.Replace("://*", "://127.0.0.1").Replace("://+", "://127.0.0.1"));
        if (uri.Host is "0.0.0.0" or "[::]" or "::")
        {
            uri.Host = "127.0.0.1";
        }
        return uri.Uri.GetLeftPart(UriPartial.Authority);
    }

    private static IResult Refused => Results.Json(new { error = "Only your own devices and the website can ask Delta Host." }, statusCode: 403);

    private static bool FromADevice(HttpContext http) =>
        http.Items[DeviceAuth.CallerKey] is Caller { Device: { } d } && d.Kind != Devices.WorkspaceKind;
}

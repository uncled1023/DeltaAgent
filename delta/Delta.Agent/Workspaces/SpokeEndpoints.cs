using Delta.Agent;

namespace Delta.Workspaces;

/// <summary>
/// A workspace's own endpoints (under /api, where DeviceAuth lets a workspace's pairing reach only these, and only a
/// workspace reach them). Every message goes through <see cref="SpokeApi"/>: over the WebSocket a workspace keeps open
/// (protocol v2), or the same messages over HTTP, for one that can't (an older one, or a proxy without WebSockets).
/// </summary>
public static class SpokeEndpoints
{
    private static readonly IResult SpokesOnly =
        Results.Json(new { error = "Only a registered workspace can do that." }, statusCode: StatusCodes.Status403Forbidden);

    public static void MapSpoke(this RouteGroupBuilder api)
    {
        api.Map("/spoke/socket", async (HttpContext http, SpokeApi spoke, WorkspaceHub hub, ILogger<SpokeApi> log, CancellationToken ct) =>
        {
            if (((Caller)http.Items[DeviceAuth.CallerKey]!).Device is not { Kind: Devices.WorkspaceKind })
            {
                return SpokesOnly;
            }
            if (!http.WebSockets.IsWebSocketRequest)
            {
                return Results.BadRequest(new { error = "Open this as a WebSocket." });
            }
            var header = http.Request.Headers.Authorization.ToString();
            var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header["Bearer ".Length..].Trim() : "";
            using var ws = await http.WebSockets.AcceptWebSocketAsync();
            await SpokeSocket.RunAsync(ws, token, spoke, hub, log, ct);
            return Results.Empty;
        });

        api.MapPost("/spoke/register", (System.Text.Json.Nodes.JsonObject body, SpokeApi spoke, HttpContext http, CancellationToken ct) =>
            CallAsync(http, spoke, "register", body, ct));

        // What's waiting for the workspace (a long poll: it waits up to 25 seconds for something). seq: the last batch of records
        // Delta took from it, so Delta can ask for everything again when it has less.
        api.MapGet("/spoke/next", (long? seq, SpokeApi spoke, HttpContext http, CancellationToken ct) =>
            CallAsync(http, spoke, "next", new System.Text.Json.Nodes.JsonObject { ["seq"] = seq }, ct));

        api.MapPost("/spoke/commands/{id}/done", (string id, System.Text.Json.Nodes.JsonObject body, SpokeApi spoke, HttpContext http, CancellationToken ct) =>
        {
            body["id"] = id;
            return CallAsync(http, spoke, "commandDone", body, ct);
        });

        api.MapPost("/spoke/sealed", (System.Text.Json.Nodes.JsonObject body, SpokeApi spoke, HttpContext http, CancellationToken ct) =>
            CallAsync(http, spoke, "sealed", body, ct));

        api.MapPost("/spoke/records", (System.Text.Json.Nodes.JsonObject body, SpokeApi spoke, HttpContext http, CancellationToken ct) =>
            CallAsync(http, spoke, "records", body, ct));

        api.MapGet("/spoke/inbound/{id}/file", (string id, SpokeApi spoke, HttpContext http, CancellationToken ct) =>
            CallAsync(http, spoke, "inboundFile", new System.Text.Json.Nodes.JsonObject { ["id"] = id }, ct));

        api.MapPost("/spoke/inbound/{id}/done", (string id, SpokeApi spoke, HttpContext http, CancellationToken ct) =>
            CallAsync(http, spoke, "inboundDone", new System.Text.Json.Nodes.JsonObject { ["id"] = id }, ct));

        api.MapPost("/spoke/answer", (System.Text.Json.Nodes.JsonObject body, SpokeApi spoke, HttpContext http, CancellationToken ct) =>
            CallAsync(http, spoke, "answer", body, ct));

        api.MapPost("/spoke/needs", (System.Text.Json.Nodes.JsonObject body, SpokeApi spoke, HttpContext http, CancellationToken ct) =>
            CallAsync(http, spoke, "needs", body, ct));

        api.MapGet("/spoke/directory", (SpokeApi spoke, HttpContext http, CancellationToken ct) =>
            CallAsync(http, spoke, "directory", [], ct));

        api.MapGet("/spoke/context", (string? have, SpokeApi spoke, HttpContext http, CancellationToken ct) =>
            CallAsync(http, spoke, "context", new System.Text.Json.Nodes.JsonObject { ["have"] = have }, ct));

        api.MapGet("/spoke/settings", (SpokeApi spoke, HttpContext http, CancellationToken ct) =>
            CallAsync(http, spoke, "settings", [], ct));
    }

    // One of a workspace's messages over HTTP: the same as over its WebSocket.
    private static async Task<IResult> CallAsync(HttpContext http, SpokeApi spoke, string op, System.Text.Json.Nodes.JsonObject args, CancellationToken ct)
    {
        if (((Caller)http.Items[DeviceAuth.CallerKey]!).Device is not { } device)
        {
            return SpokesOnly;
        }
        var reply = await spoke.CallAsync(device, op, args, ct);
        return reply.File is { } path ? Results.File(path, "application/octet-stream")
            : Results.Json(reply.Body, SpokeApi.Json, statusCode: reply.Status);
    }
}

using Delta.Agent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Delta.Updates;

/// <summary>
/// What devices get updates from (docs/updates.md): the update key's public half (a device remembers it when it pairs), the
/// newest signed build of each, and its file. Any paired device, and a workspace (under spoke/, the only place its token
/// opens); the website's sign-in has nothing to update.
/// </summary>
public static class UpdateEndpoints
{
    public static void MapUpdates(this RouteGroupBuilder api)
    {
        // Signed-in browsers and paired devices can see what installers are published and download them directly.
        api.MapGet("/updates/available", (DeltaOptions o, HttpContext http) =>
            !IsCaller(http) ? DevicesOnly()
            : Results.Ok(new UpdateStore(o.InstallDirectory).Available().Select(m => new
            {
                component = m.Component,
                version = m.Version,
                file = m.File,
                size = m.Size,
                published = m.Published,
                url = $"/api/updates/{m.Component}/file",
            })));

        foreach (var prefix in new[] { "/updates", "/spoke/updates" })
        {
            api.MapGet(prefix + "/key", (DeltaOptions o, HttpContext http) =>
                !IsDevice(http) ? DevicesOnly()
                : new UpdateStore(o.InstallDirectory).PublicKey is { } key ? Results.Ok(new { key })
                : Results.NotFound(new { error = "Delta has no update key: run install-service.ps1 again." }));

            api.MapGet(prefix + "/{component}", (string component, DeltaOptions o, HttpContext http) =>
                !IsDevice(http) ? DevicesOnly()
                : new UpdateStore(o.InstallDirectory).Latest(component) is { } latest ? Results.Ok(new { manifest = latest.Manifest, signature = latest.Signature })
                : Results.NotFound(new { error = "Nothing published." }));

            api.MapGet(prefix + "/{component}/file", (string component, DeltaOptions o, HttpContext http) =>
                !(prefix == "/updates" ? IsCaller(http) : IsDevice(http)) ? DevicesOnly()
                : new UpdateStore(o.InstallDirectory).Latest(component) is { } latest
                    ? Results.File(latest.File, "application/octet-stream", Path.GetFileName(latest.File), enableRangeProcessing: true)
                : Results.NotFound(new { error = "Nothing published." }));
        }
    }

    private static bool IsCaller(HttpContext http) =>
        http.Items[DeviceAuth.CallerKey] is Caller { Device: not null };

    private static bool IsDevice(HttpContext http) =>
        http.Items[DeviceAuth.CallerKey] is Caller { Device: { Kind: not Devices.SessionKind } };

    private static IResult DevicesOnly() =>
        Results.Json(new { error = "Only a paired device can get updates." }, statusCode: StatusCodes.Status403Forbidden);
}

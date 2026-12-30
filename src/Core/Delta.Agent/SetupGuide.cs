using Delta.Host;
using Delta.Sealing;
using Delta.Workspaces;

namespace Delta.Agent;

/// <summary>
/// The setup guide's steps (docs/orchestrator.md, "First-time setup"), each read from what's really there, so the guide
/// shows what's left whether the user follows it in order or not, and comes back to it later.
/// </summary>
public static class SetupGuide
{
    public static void MapSetupGuide(this RouteGroupBuilder api)
    {
        api.MapGet("/setup/progress", (DeltaOptions options, Devices devices, KeyDirectory keys, Secrets secrets, WorkspaceHub hub,
            SealedStore sealedStore, Delta.Agent.Picture.Others others, HttpContext http) =>
        {
            if (!FromADevice(http))
            {
                return Refused;
            }
            var owner = keys.OwnerPub;
            var valid = keys.ValidKeys();
            var name = options.DefaultWorkspace;
            var personal = sealedStore.Workspaces().FirstOrDefault(w => w.Name == name);
            var host = HostEndpoints.Queue(options).Status(DateTimeOffset.UtcNow);
            var phones = devices.List().Where(d => d.Kind is not (Devices.SessionKind or Devices.WorkspaceKind)).ToList();
            return Results.Ok(new
            {
                runsInstall = options.RunsInstall,
                nameKnown = options.You.Name != You.Unnamed,
                phone = phones.Count > 0,
                encryption = owner is not null,
                // A phone that's approved, so it can approve workspaces and open what they seal.
                phoneApproved = owner is not null && phones.Any(p => keys.KeyOf(p.Id) is { } k && valid.Any(v => v.KeyId == k.KeyId)),
                deltaKey = secrets.HasAnthropicKey,
                host = host is not null,
                personal = new
                {
                    name,
                    exists = personal is not null,
                    onServer = host?.Workspaces.Any(w => w.Name == name) ?? false,
                    approved = personal is not null && owner is not null && SealFormat.WorkspaceApproved(personal.Name, personal.SignPub, personal.Approval, valid, owner),
                    online = hub.Online(name),
                    // Its engine reports its health only while it runs: with a model key and something connected.
                    running = others.Health().Any(h => h.Workspace == name),
                    // Open: Delta sees it in full (docs/orchestrator.md), as it saw its own engine's. A new workspace starts
                    // tighter, and only an approved device can open it up (its settings are signed).
                    open = personal is not null && hub.SettingsOf(name).Open,
                },
                workspaces = sealedStore.Workspaces().Count(),
            });
        });

        api.MapGet("/delta/key", (Secrets secrets, DeltaOptions options, HttpContext http) =>
            FromADevice(http) ? Results.Ok(new { hasKey = secrets.HasAnthropicKey, shared = !options.RunsInstall }) : Refused);

        // Delta's own model key, typed by the user: what Delta thinks with (each workspace has its own, on its page).
        api.MapPut("/delta/key", (DeltaKeyRequest request, Secrets secrets, DeltaOptions options, HttpContext http) =>
        {
            if (!FromADevice(http))
            {
                return Refused;
            }
            if (!options.RunsInstall)
            {
                return Results.Json(new { error = "Delta's model key is set by whoever runs this server." }, statusCode: 403);
            }
            if (Problem(request.Key) is { } problem)
            {
                return Results.BadRequest(new { error = problem });
            }
            secrets.SetAnthropicKey(request.Key!);
            return Results.Ok(new { hasKey = true });
        });
    }

    /// <summary>Why it isn't a key, or null.</summary>
    public static string? Problem(string? key) =>
        key?.Trim() is not { Length: >= 20 and <= 400 } k || k.Any(char.IsWhiteSpace) || !k.StartsWith("sk-", StringComparison.Ordinal)
            ? "That doesn't look like an Anthropic API key (it starts sk-ant-)."
            : null;

    private static IResult Refused => Results.Json(new { error = "Only your own devices and the website can do this." }, statusCode: 403);

    private static bool FromADevice(HttpContext http) =>
        http.Items[DeviceAuth.CallerKey] is Caller { Device: { } d } && d.Kind != Devices.WorkspaceKind;
}

public sealed record DeltaKeyRequest(string? Key);

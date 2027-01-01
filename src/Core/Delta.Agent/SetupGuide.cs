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
            SealedStore sealedStore, Delta.Agent.Picture.Others others, DeltaSettings settings, HttpContext http) =>
        {
            if (!FromADevice(http))
            {
                return Refused;
            }
            var owner = keys.OwnerPub;
            var valid = keys.ValidKeys();
            var kept = sealedStore.Workspaces().ToList();
            var host = HostEndpoints.Queue(options).Status(DateTimeOffset.UtcNow);
            var phones = devices.List().Where(d => d.Kind is not (Devices.SessionKind or Devices.WorkspaceKind)).ToList();
            // One of the workspaces the guide makes: its own things' and, for a household, the house's.
            object Place(string name)
            {
                var w = kept.FirstOrDefault(x => x.Name == name);
                return new
                {
                    name,
                    exists = w is not null,
                    onServer = host?.Workspaces.Any(x => x.Name == name) ?? false,
                    approved = w is not null && owner is not null && SealFormat.WorkspaceApproved(w.Name, w.SignPub, w.Approval, valid, owner),
                    online = hub.Online(name),
                    // Its engine reports its health only while it runs, which takes a model key.
                    running = others.Health().Any(h => h.Workspace == name),
                    // Open: Delta sees it in full (docs/orchestrator.md), as it saw its own engine's. A new workspace starts
                    // tighter, and only an approved device can open it up (its settings are signed).
                    open = w is not null && hub.SettingsOf(name).Open,
                };
            }
            return Results.Ok(new
            {
                // Just for whoever runs it, or for a household; null until they say.
                usedBy = settings.UsedBy,
                runsInstall = options.RunsInstall,
                nameKnown = options.You.Name != You.Unnamed,
                phone = phones.Count > 0,
                encryption = owner is not null,
                // A phone that's approved, so it can approve workspaces and open what they seal.
                phoneApproved = owner is not null && phones.Any(p => keys.KeyOf(p.Id) is { } k && valid.Any(v => v.KeyId == k.KeyId)),
                deltaKey = secrets.HasAnthropicKey,
                host = host is not null,
                personal = Place(options.DefaultWorkspace),
                // Where what the house shares is, or what it will be called; hasHouse: it's in use.
                house = Place(options.HasHouse ? options.House : DeltaSettings.Household),
                hasHouse = options.HasHouse,
                people = Delta.Door.DoorPlan.Load(options.InstallDirectory)?.People.Count ?? 0,
                workspaces = kept.Count,
                // What another device at home can type to reach Delta, for a browser that's on the server itself.
                address = HomeAddress(Delta.Door.DoorPlan.Load(options.InstallDirectory)?.Public ?? options.Urls, NetworkAddresses()),
            });
        });

        api.MapGet("/delta/key", (Secrets secrets, DeltaOptions options, HttpContext http) =>
            FromADevice(http) ? Results.Ok(new { hasKey = secrets.HasAnthropicKey, shared = !options.RunsInstall }) : Refused);

        // Delta's own model key, typed by the user: what Delta thinks with (each workspace has its own, on its page).
        api.MapPut("/delta/key", async (DeltaKeyRequest request, Secrets secrets, DeltaOptions options, IHttpClientFactory clients, HttpContext http, CancellationToken ct) =>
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
            // The guide asks for it to be tried: a mistyped one is said there and then, not by Delta failing to answer later.
            if (request.Try && await RefusedAsync(clients.CreateClient(), request.Key!.Trim(), ct) is { } refused)
            {
                return Results.BadRequest(new { error = refused });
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

    /// <summary>Asks Anthropic whether it takes the key (listing a model costs nothing); why not, or null.</summary>
    public static async Task<string?> RefusedAsync(HttpClient http, string key, CancellationToken ct)
    {
        using var ask = new HttpRequestMessage(HttpMethod.Get, "https://api.anthropic.com/v1/models?limit=1");
        ask.Headers.TryAddWithoutValidation("x-api-key", key);
        ask.Headers.Add("anthropic-version", "2023-06-01");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var answer = await http.SendAsync(ask, limit.Token);
            return answer.IsSuccessStatusCode ? null
                : answer.StatusCode == System.Net.HttpStatusCode.Unauthorized ? "Anthropic didn't accept that key. Copy it again, all of it, or make a new one."
                : $"Anthropic couldn't check the key just now (it answered {(int)answer.StatusCode}). Try again in a minute.";
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return "Delta couldn't reach Anthropic to check the key. Is this computer online?";
        }
    }

    /// <summary>Delta's address on the home network; null when it listens on this computer only, or the computer has no network.</summary>
    /// <param name="urls">Where it listens (<see cref="DeltaOptions.Urls"/>).</param>
    /// <param name="network">This computer's addresses on its networks, the likeliest first.</param>
    public static string? HomeAddress(string urls, IReadOnlyList<string> network)
    {
        foreach (var url in urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var everywhere = url.Contains("://*") || url.Contains("://+") || url.Contains("://0.0.0.0") || url.Contains("://[::]");
            if (!Uri.TryCreate(url.Replace("://*", "://0.0.0.0").Replace("://+", "://0.0.0.0"), UriKind.Absolute, out var uri))
            {
                continue;
            }
            if (everywhere && network.Count > 0)
            {
                return $"{uri.Scheme}://{network[0]}:{uri.Port}";
            }
            if (!everywhere && !uri.IsLoopback)
            {
                return uri.GetLeftPart(UriPartial.Authority);
            }
        }
        return null;
    }

    /// <summary>Only networks with a way out: a virtual machine's or a VPN's own would reach nobody at home.</summary>
    private static IReadOnlyList<string> NetworkAddresses()
    {
        try
        {
            return [.. System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up
                    && n.NetworkInterfaceType is not System.Net.NetworkInformation.NetworkInterfaceType.Loopback and not System.Net.NetworkInformation.NetworkInterfaceType.Tunnel)
                .Select(n => n.GetIPProperties())
                .Where(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !g.Address.Equals(System.Net.IPAddress.Any)))
                .SelectMany(p => p.UnicastAddresses)
                .Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString())];
        }
        catch (System.Net.NetworkInformation.NetworkInformationException)
        {
            return [];
        }
    }

    private static IResult Refused => Results.Json(new { error = "Only your own devices and the website can do this." }, statusCode: 403);

    private static bool FromADevice(HttpContext http) =>
        http.Items[DeviceAuth.CallerKey] is Caller { Device: { } d } && d.Kind != Devices.WorkspaceKind;
}

/// <param name="Try">Ask Anthropic whether it takes the key before keeping it.</param>
public sealed record DeltaKeyRequest(string? Key, bool Try = false);

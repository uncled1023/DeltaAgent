using System.Text;
using Delta.Agent;
using Delta.Sealing;

namespace Delta.Workspaces.Spoke;

/// <summary>
/// <c>Delta.Agent.exe workspace --name &lt;name&gt; [command]</c>: a workspace instance (docs/workspaces.md). With no command it
/// runs (as the Windows service DeltaWorkspace-&lt;name&gt; when the service manager starts it). The commands set it up on its
/// own machine:
/// <list type="bullet">
/// <item><c>pair --hub https://delta.example.com</c>: asks for the pairing code made for it on Delta's website (Settings → Workspaces) and connects.</item>
/// <item><c>set-key [--from &lt;file&gt;]</c>: the Anthropic API key this workspace's model runs on.</item>
/// <item><c>connect-mail &lt;name&gt; &lt;address&gt; [--imap host[:port]] [--password-from &lt;file&gt;]</c>: a mailbox it reads
/// (IMAP with an app password, checked by signing in).</item>
/// <item><c>connect-ha &lt;url&gt; &lt;calendar&gt;…</c>: its own Home Assistant connection (a token made for it) and the
/// calendars it reads there.</item>
/// <item><c>set-model &lt;model&gt; [cleaner model]</c>: which models answer and clean.</item>
/// <item><c>owner-check [letters]</c>: the owner check from a new pairing code, for a workspace paired before codes carried one.</item>
/// <item><c>status</c>: paired or not, its fingerprint, the encryption ID it trusts, approved or not, its settings.</item>
/// <item><c>audit [count]</c>: what crossed to Delta's model, with the questions that asked for it.</item>
/// </list>
/// <c>--data &lt;folder&gt;</c> picks the folder; otherwise the server's (install-workspace.ps1) or the signed-in user's.
/// </summary>
public static class WorkspaceHost
{
    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;  // the arrows and the like in what it prints
        }
        catch (IOException)
        {
            // no console (the installed workspace: src/Core/Delta.Workspace)
        }
        string? Option(string name)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
        if (Option("--name") is not { } name)
        {
            Console.Error.WriteLine("Usage: Delta.Agent.exe workspace --name <name> [pair --hub <url> | set-key [--from <file>] | set-model <model> [cleaner]"
                + " | connect-mail <name> <address> [--imap host[:port]] [--password-from <file>] | connect-ha <url> <calendar>..."
                + " | owner-check [letters] | pair --member <id> [--member-name <name>] --hub <url> | members | remove-member <id>"
                + " | status | audit [n]]");
            return 2;
        }
        WorkspaceInstance instance;
        try
        {
            instance = WorkspaceInstance.Resolve(name, Option("--data"), Option("--of"));
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
        var rest = args.Skip(1).ToList();
        foreach (var option in new[] { "--name", "--data", "--of", "--hub", "--from", "--imap", "--password-from", "--member", "--member-name" })
        {
            var at = rest.IndexOf(option);
            if (at >= 0)
            {
                rest.RemoveRange(at, Math.Min(2, rest.Count - at));
            }
        }
        var secrets = new WorkspaceSecrets(instance);
        // Its databases, before any command opens them: one from before EF Core is converted (once; what it did is kept next to
        // the old file, in backups), then each is migrated. One that can't be converted stops it, the old file untouched.
        try
        {
            foreach (var conversion in Delta.Agent.Data.Databases.ReadyWorkspace(instance, WorkspaceEngine.Options(instance, secrets)))
            {
                Console.WriteLine(conversion);
            }
        }
        catch (Delta.Agent.Data.Conversion.ConversionException ex)
        {
            Console.Error.WriteLine($"The {name} workspace's data couldn't be converted, so it didn't start (nothing was changed): {ex.Message}");
            throw;
        }
        switch (rest.FirstOrDefault())
        {
            case null or "run":
                await RunInstanceAsync(instance, secrets, args);
                return Environment.ExitCode;  // 1 when it stopped to be restarted (RestartSoon)
            case "pair" when Option("--member") is { } member:
                return await PairMemberAsync(instance, secrets, member, Option("--member-name"), Option("--hub"));
            case "members":
                foreach (var m in instance.Config.Members)
                {
                    Console.WriteLine($"{m.Id}  {m.Name}  {m.Hub}  {Describe(instance.Settings.AccessOf(m.Id))}");
                }
                return 0;
            case "remove-member" when rest.Count > 1:
                if (instance.Config.Members.All(m => m.Id != rest[1]))
                {
                    Console.Error.WriteLine($"{rest[1]} isn't a member.");
                    return 1;
                }
                instance.Update(c => c with { Members = [.. c.Members.Where(m => m.Id != rest[1])] });
                secrets.Delete(WorkspaceSecrets.HubTokenOf(rest[1]));
                Console.WriteLine($"{rest[1]}'s Delta isn't connected any more.");
                return 0;
            case "pair":
                return await PairAsync(instance, secrets, Option("--hub") ?? instance.Config.Hub);
            case "set-key":
                var key = (Option("--from") is { } keyFile ? File.ReadAllText(keyFile) : ReadSecret($"Anthropic API key for the {name} workspace: ")).Trim();
                if (key.Length == 0)
                {
                    Console.WriteLine("Nothing changed.");
                    return 1;
                }
                secrets.Set(WorkspaceSecrets.Anthropic, key);
                secrets.Delete(FoundryAccess.KeySecret);
                instance.Update(c => c with { Foundry = null });
                Console.WriteLine($"Saved (DPAPI, in {instance.DataDirectory}). Restart the workspace to use it.");
                return 0;
            case "set-model" when rest.Count > 1:
                instance.Update(c => c with { Model = rest[1], CleanerModel = rest.Count > 2 ? rest[2] : c.CleanerModel });
                Console.WriteLine($"Model {instance.Config.Model}, cleaner {instance.Config.CleanerModel}. Restart the workspace to use them.");
                return 0;
            case "status":
                await StatusAsync(instance, secrets);
                return 0;
            case "owner-check":
                return OwnerCheck(instance, rest.Count > 1 ? string.Join("", rest.Skip(1)) : null);
            case "connect-mail" when rest.Count > 2:
                return await ConnectMailAsync(instance, secrets, rest[1], rest[2], Option("--imap"), Option("--password-from"));
            case "connect-ha" when rest.Count > 2:
                return await ConnectHomeAssistantAsync(instance, secrets, rest[1], rest[2..]);
            case "audit":
                var count = rest.Count > 1 && int.TryParse(rest[1], out var n) ? n : 20;
                foreach (var e in new WorkspaceStore(instance).RecentAudit(count).Reverse())
                {
                    Console.WriteLine($"{e.At.ToLocalTime():MMM d h:mm tt}  asked: {e.Question}");
                    Console.WriteLine($"    to Delta ({e.Outcome.Text()}): {(e.ForDelta.Length > 0 ? e.ForDelta : "(nothing)")}");
                    if (e.Reasons.Count > 0)
                    {
                        Console.WriteLine($"    held for: {string.Join("; ", e.Reasons)}");
                    }
                    if (e.Ref is { } r)
                    {
                        Console.WriteLine($"    sealed for the user: {r}");
                    }
                }
                return 0;
            default:
                Console.Error.WriteLine($"Unknown command \"{rest[0]}\".");
                return 2;
        }
    }

    /// <summary>
    /// Restarts after a setup change, so the engine starts with it: as a service, by ending its process once its work has
    /// stopped, which Windows takes as a failure and restarts it for (its recovery actions); run by hand or as a sign-in task,
    /// by starting itself again first.
    /// </summary>
    private static void RestartSoon(IHostApplicationLifetime lifetime, string[] args)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(2));  // the answer is on its way to Delta first
            if (Environment.GetEnvironmentVariable(KeptVariable) is { Length: > 0 })
            {
                Environment.ExitCode = RestartCode;  // what started it starts it again
            }
            else if (!Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService() && Environment.ProcessPath is { } exe)
            {
                var again = new System.Diagnostics.ProcessStartInfo(exe, args) { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory };
                again.Environment[AfterVariable] = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                System.Diagnostics.Process.Start(again);
                Environment.ExitCode = 0;
            }
            else
            {
                // A service: .NET reports a clean stop whatever the exit code, and Windows restarts a service only when it
                // fails. So once its work has stopped (the databases closed), the process ends before the stop is reported:
                // Windows sees it end unexpectedly, and its recovery actions start it again (install-workspace.ps1, Delta Host).
                Environment.ExitCode = 1;
                lifetime.ApplicationStopped.Register(() => Environment.Exit(1));
            }
            lifetime.StopApplication();
        });
    }

    /// <summary>Set when another process keeps this one running (the installed workspace's keeper, src/Core/Delta.Workspace).</summary>
    public const string KeptVariable = "DELTA_WORKSPACE_KEPT";

    /// <summary>What a kept workspace ends with when it wants to be started again at once (a setup change).</summary>
    public const int RestartCode = 75;

    /// <summary>Set for the copy a restart starts: the process it waits for to end first (they share the database and the log).</summary>
    private const string AfterVariable = "DELTA_WORKSPACE_AFTER";

    private static async Task RunInstanceAsync(WorkspaceInstance instance, WorkspaceSecrets secrets, string[] args)
    {
        if (int.TryParse(Environment.GetEnvironmentVariable(AfterVariable), out var before))
        {
            try
            {
                using var previous = System.Diagnostics.Process.GetProcessById(before);
                await previous.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromMinutes(1)).Token);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OperationCanceledException)
            {
                // already gone (or it takes too long: go on)
            }
        }
        // A web host only for its engine's pages, on this machine alone (EnginePages): Delta reaches them through its link.
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.WebHost.ConfigureKestrel(k => k.Listen(System.Net.IPAddress.Loopback, 0));
        builder.Services.AddSingleton<EnginePages>();
        builder.Services.AddWindowsService(o => o.ServiceName = Delta.Installing.WorkspaceServices.Prefix + Delta.Installing.WorkspaceServices.On(instance.Of, instance.Name));
        builder.Logging.AddProvider(new FileLoggerProvider(instance.PathOf("workspace.log")));
        builder.Logging.AddFilter("System.Net.Http", LogLevel.Warning);
        // A loop that fails (a request that timed out, say) is started again instead of stopping the whole workspace.
        Supervisor.Keep(builder.Services);
        var identity = WorkspaceIdentity.Load(secrets);
        var store = new WorkspaceStore(instance);
        var received = WorkspaceEngine.Received(instance, secrets);
        var cards = new CardSealer(instance, identity);
        var connection = new HubConnection(instance, secrets);  // one link to Delta for everything in the workspace
        builder.Services.AddSingleton(connection);
        var engine = WorkspaceEngine.Add(builder.Services, instance, secrets, received, cards, connection);
        builder.Services.AddSingleton(identity);
        // The members' Deltas, when it's shared: a link each.
        builder.Services.AddSingleton(sp => new MemberLinks(instance, secrets, identity, sp, sp.GetRequiredService<ILoggerFactory>()));
        builder.Services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<MemberLinks>());
        builder.Services.AddHostedService(sp =>
        {
            var log = sp.GetRequiredService<ILogger<HubLink>>();
            var usage = sp.GetService<Delta.Agent.Store>();  // the engine's, when it runs one
            IWorkspaceModel? cached = null;
            IWorkspaceModel? Model()
            {
                return cached ??= ClaudeWorkspaceModel.Cloud(instance, secrets,
                    () => new Delta.Agent.Compartments.Clearance($"{instance.Name}'s model", instance.Settings.Clearance.Append(instance.Name)), log, usage);
            }
            // Its local model, read at each answer (set up from a device: no restart needed for it to be used).
            (LocalModel Config, IWorkspaceModel Model)? localCached = null;
            IWorkspaceModel? Local()
            {
                if (instance.Config.LocalModel is not { } local)
                {
                    return null;
                }
                if (!instance.Settings.Open && !LocalModel.OnThisMachine(local.Url))
                {
                    log.LogWarning("Its local model at {Url} isn't on this machine, and it's Sealed: not used.", local.Url);
                    return null;
                }
                if (localCached?.Config != local)
                {
                    localCached = (local, ClaudeWorkspaceModel.Local(local,
                        () => new Delta.Agent.Compartments.Clearance($"{instance.Name}'s local model", instance.Settings.LocalClearance.Append(instance.Name)), log, usage));
                }
                return localCached.Value.Model;
            }
            // Its Google account, read live (no engine needed): its tools only while it's signed in. A sign-in Google turns
            // down is told to Delta, which asks the user to sign in again (on any device).
            var needs = SignInNeeds.For(instance.Name);
            needs.Send = (message, ct) => connection.Get() is { } link ? link.NeedsAsync(message, ct) : throw new InvalidOperationException("Not linked to Delta yet.");
            Func<bool> googleOn = () => instance.Config.Connectors.GoogleAccount is not null && secrets.Has(GoogleWork.RefreshSecret);
            var googleTokens = new GoogleTokens(() => GoogleWork.Client.From(secrets.Get(GoogleWork.ClientSecret)), () => secrets.Get(GoogleWork.RefreshSecret))
            {
                Refused = said => said is null ? needs.FineAsync("google") : needs.NeedsAsync("google", GoogleWork.SignInAgainTitle(instance.Name), GoogleWork.SignInAgainNote(instance.Name, said)),
            };
            var google = new GoogleSource(googleOn, googleTokens, log);
            // Where it updates itself (the workspace for another computer, kept running by its keeper): checked soon after it
            // starts (reaching Delta is what keeps a version just put in place) and every 6 hours.
            var updates = WorkspaceUpdates.InstalledBy is { } installer && Environment.GetEnvironmentVariable(KeptVariable) is { Length: > 0 }
                ? new WorkspaceUpdates(instance, secrets, installer, log) : null;
            var quitting = sp.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
            if (updates is not null)
            {
                _ = Task.Run(async () =>
                {
                    var confirmed = false;
                    for (var wait = TimeSpan.FromSeconds(30); !quitting.IsCancellationRequested; wait = confirmed ? TimeSpan.FromHours(6) : TimeSpan.FromMinutes(1))
                    {
                        try
                        {
                            await Task.Delay(wait, quitting);
                            if (await updates.CheckAsync(quitting) && !confirmed)
                            {
                                confirmed = true;
                                updates.Confirm();
                            }
                            if (updates.Ready is { } ready)
                            {
                                if (updates.Mode == "auto" && !updates.NeedsAdmin)
                                {
                                    updates.Apply();
                                    continue;
                                }
                                var name = Delta.Agent.SettingsCheck.Title(instance.Name);
                                await needs.AskAsync("update:workspace", $"{name}: version {ready.Manifest.Version} is ready",
                                    $"{name}'s computer has a new version of its program, checked and signed by your Delta. Put it in from any device: "
                                    + $"Settings → Workspaces → {name} → Connectors → Update."
                                    + (updates.NeedsAdmin ? $" Its program is in a folder only an administrator can change, so Windows asks on {name}'s computer first: say go when you're there." : ""));
                            }
                            else
                            {
                                await needs.AskAsync("update:workspace", null);
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException || !quitting.IsCancellationRequested)
                        {
                            log.LogInformation("Updates: {Why}", ex.Message);
                        }
                    }
                }, quitting);
            }
            // Checked now and then, so an expired sign-in is asked for before a question needs it (only the sign-in: nothing is read).
            var stopping = sp.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
            _ = Task.Run(async () =>
            {
                for (var wait = TimeSpan.FromMinutes(1); !stopping.IsCancellationRequested; wait = TimeSpan.FromHours(3))
                {
                    try
                    {
                        await Task.Delay(wait, stopping);
                        if (googleOn())
                        {
                            await googleTokens.GetAsync(stopping);
                        }
                        await needs.FlushAsync(stopping);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !stopping.IsCancellationRequested)
                    {
                        log.LogInformation("Checking the Google sign-in: {Why}", ex.Message);
                    }
                }
            }, stopping);
            IReadOnlyList<IWorkspaceSource> sources = sp.GetService<EngineSource>() is { } source ? [source, google] : [google];
            var names = engine && sp.GetService<DeltaOptions>() is { } namesFrom ? new WorkspaceNames(namesFrom, sp.GetService<Contacts>()) : null;
            var lifetime = sp.GetRequiredService<IHostApplicationLifetime>();
            return new HubLink(instance, secrets, identity, store, Model, sources, log, connection)
            {
                Received = received,
                Cards = cards,
                Audits = new AuditSealer(instance, store, cards),
                Notes = sp.GetService<Captures>() is { } captures ? new CaptureSink(captures) : null,
                Commands = engine ? sp.GetService<Delta.Agent.Picture.CommandApplier>() : null,
                Local = Local,
                EngineEmbedding = engine && sp.GetService<DeltaOptions>() is { } engineOptions ? () => engineOptions.EmbeddingModel : null,
                Learned = engine && sp.GetService<Suggestions>() is { } kept && sp.GetService<ThreadStore>() is { } thread
                    ? () => WorkspaceAgent.LearnedText(kept.Lessons().Select(l => l.Text), thread.ProfileFacts().Select(f => f.Text))
                    : null,
                KnownNames = names is null ? null : names.Words,
                Calls = engine ? WorkspaceCalls.From(sp, instance, identity, store, log, secrets: secrets) : null,
                Changed = sp.GetRequiredService<MemberLinks>().Poke,
                Context = new ContextSink(received, engine ? sp.GetService<Contacts>() : null, () => instance.Config.LocalModel is not null,
                    engine ? sp.GetService<Tuning>() : null),
                Setup = new WorkspaceSetup(instance, secrets, () => engine ? "running" : WorkspaceEngine.State(instance, secrets)) { Updates = updates, Identity = identity },
                Restart = () => RestartSoon(lifetime, args),
            };
        });
        var host = builder.Build();
        if (engine)
        {
            var pages = host.MapGroup("/api");
            EnginePages.Guard(pages);
            EngineApi.Map(pages, host.Services.GetRequiredService<DeltaOptions>());
        }
        var startLog = host.Services.GetRequiredService<ILogger<HubLink>>();
        startLog.LogInformation("The {Name} workspace starts ({Folder}).", instance.Name, instance.DataDirectory);
        if (!engine)
        {
            startLog.LogWarning("Its engine isn't running: it has no model key (on Delta's website: Settings → {Name} → Model and desks).",
                instance.Name);
        }
        await host.RunAsync();
    }

    private static async Task<int> PairAsync(WorkspaceInstance instance, WorkspaceSecrets secrets, string? hub)
    {
        if (hub is not { Length: > 0 } || !Uri.TryCreate(hub, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        {
            Console.Error.WriteLine("Say where Delta is: pair --hub https://delta.example.com");
            return 2;
        }
        Console.WriteLine($"On Delta's website or the phone: Settings → Add a workspace, named {instance.Name}. Type the code it shows, all of it.");
        Console.Write("Pairing code: ");
        if (await PairAsync(instance, secrets, hub, Console.ReadLine() ?? "", CancellationToken.None) is { } problem)
        {
            Console.Error.WriteLine($"Didn't pair: {problem}");
            return 1;
        }
        using var identity = WorkspaceIdentity.Load(secrets);
        Console.WriteLine($"Paired with {hub} as the \"{instance.Name}\" workspace.");
        Console.WriteLine($"Its fingerprint: {identity.Fingerprint(instance.Name)}");
        Console.WriteLine("Approve it on Delta's website (Settings → its page) after checking it shows the same fingerprint.");
        if (!secrets.HasModel)
        {
            Console.WriteLine($"Then set it up on its page: Settings → {instance.Name} (its Claude account under Model and desks, then Connectors).");
        }
        return 0;
    }

    /// <summary>
    /// <c>pair --member &lt;id&gt;</c>: connects a member's Delta, with a code made on a device of theirs. What they may see and do
    /// is set (signed) by whoever runs the workspace: until then, nothing.
    /// </summary>
    private static async Task<int> PairMemberAsync(WorkspaceInstance instance, WorkspaceSecrets secrets, string member, string? name, string? hub)
    {
        if (!WorkspaceHub.NamePattern().IsMatch(member))
        {
            Console.Error.WriteLine("A member's id is lowercase letters, digits and dashes (up to 32).");
            return 2;
        }
        if (instance.Config.Hub is null)
        {
            Console.Error.WriteLine($"Pair the {instance.Name} workspace with your own Delta first.");
            return 2;
        }
        if (hub is not { Length: > 0 } || !Uri.TryCreate(hub, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        {
            Console.Error.WriteLine("Say where their Delta is: pair --member robin --hub https://delta.example.com");
            return 2;
        }
        name = name is { Length: > 0 } ? name : Delta.Agent.SettingsCheck.Title(member);
        Console.WriteLine($"On {name}'s own website or phone: Settings → Add a workspace, named {instance.Name}. Type the code it shows, all of it.");
        Console.Write("Pairing code: ");
        if (await PairAsync(instance, secrets, hub, Console.ReadLine() ?? "", CancellationToken.None, member, name) is { } problem)
        {
            Console.Error.WriteLine($"Didn't pair: {problem}");
            return 1;
        }
        using var identity = WorkspaceIdentity.Load(secrets);
        Console.WriteLine($"Connected to {name}'s Delta. {name} approves it there (fingerprint {identity.Fingerprint(instance.Name)}) and sets it to Open.");
        Console.WriteLine($"What they may see and do is set in {instance.Name}'s settings on your Delta: until then, nothing.");
        return 0;
    }

    private static string Describe(MemberAccess access) => access.Any
        ? string.Join(", ", Areas.All.Where(a => access.May(a)).Select(a => $"{a} {(access.May(a, change: true) ? Areas.Change : Areas.See)}"))
        : "sees nothing";

    /// <summary>Pairs with Delta using the code as the user typed it. Null when it worked, else why not, for the user.</summary>
    /// <param name="member">The member whose Delta it is (and their name); null: the workspace's own.</param>
    public static async Task<string?> PairAsync(WorkspaceInstance instance, WorkspaceSecrets secrets, string hub, string typed, CancellationToken ct,
        string? member = null, string name = "")
    {
        var (code, check) = SealFormat.SplitPairingCode(typed.Trim());
        if (check is null)
        {
            // The letters after the numbers are what lets this workspace tell the user's encryption ID from one Delta made up.
            return "that code has no owner check (the letters after its numbers). Make a new one in Settings → Add a workspace.";
        }
        using var identity = WorkspaceIdentity.Load(secrets);
        try
        {
            var token = await HubClient.PairAsync(hub, code, instance.Name, ct);
            // Paired again (a new code): the encryption ID is checked afresh against this code's check.
            new HubPairing(instance, secrets, member).Paired(hub, token, check, name);
            using var client = new HubClient(hub, token);
            await client.RegisterAsync(instance.Name, identity, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or HubRefusedException or TaskCanceledException)
        {
            return ex.Message;
        }
        return null;
    }

    /// <summary>Whether the user approved this workspace on one of their devices, as Delta's directory shows it.</summary>
    public static bool Approved(HubDirectory directory, WorkspaceInstance instance, WorkspaceIdentity identity) =>
        directory.OwnerPub is { } owner && directory.Me is { } me && me.SignPub == identity.SignPub
        && SealFormat.WorkspaceApproved(instance.Name, identity.SignPub, me.Approval, SealFormat.ValidKeys(directory.Keys, owner), owner);

    /// <summary>
    /// <c>owner-check [letters]</c>: the owner check from a pairing code made for this workspace on one of the user's devices,
    /// for one paired before codes carried it (it trusts no encryption ID until it has one). Typed, the whole code works too.
    /// </summary>
    private static int OwnerCheck(WorkspaceInstance instance, string? typed)
    {
        if (typed is null)
        {
            Console.WriteLine($"On Delta's website or the phone: Settings → Add a workspace, named {instance.Name}. Type the code it shows.");
            Console.Write("Pairing code: ");
            typed = Console.ReadLine() ?? "";
        }
        if (SealFormat.SplitPairingCode(typed.Trim()).Check is not { } check)
        {
            Console.Error.WriteLine("That isn't an owner check: ten letters and numbers, like ABCDE-FGHJK (after the code's numbers).");
            return 2;
        }
        if (instance.Config.OwnerPub is { } pinned && SealFormat.OwnerCheck(pinned, instance.Name) != check)
        {
            Console.Error.WriteLine($"It trusts encryption ID {SealFormat.OwnerFingerprint(pinned)} already, and that check isn't for it: nothing changed.");
            return 1;
        }
        instance.Update(c => c with { OwnerCheck = check });
        Console.WriteLine("Saved: it trusts the encryption ID Delta shows only when it matches this check (restart the workspace).");
        return 0;
    }

    private static async Task<int> ConnectMailAsync(WorkspaceInstance instance, WorkspaceSecrets secrets, string mailbox, string address,
        string? imap, string? passwordFile)
    {
        if (!WorkspaceHub.NamePattern().IsMatch(mailbox) || !address.Contains('@'))
        {
            Console.Error.WriteLine("connect-mail <name> <address>: a short lowercase name (\"work\") and the mailbox's address.");
            return 2;
        }
        var host = imap?.Split(':')[0] ?? "imap.gmail.com";
        var port = imap?.Split(':') is [_, var p] && int.TryParse(p, out var n) ? n : 993;
        var password = (passwordFile is { } file ? File.ReadAllText(file) : ReadSecret($"App password for {address}: ")).Trim().Replace(" ", "");
        try
        {
            using var client = new MailKit.Net.Imap.ImapClient();
            await client.ConnectAsync(host, port, MailKit.Security.SecureSocketOptions.SslOnConnect);
            await client.AuthenticateAsync(address, password);
            await client.DisconnectAsync(true);
        }
        catch (Exception ex) when (ex is MailKit.Security.AuthenticationException or MailKit.ServiceNotConnectedException or IOException
            or System.Net.Sockets.SocketException)
        {
            Console.Error.WriteLine($"Couldn't sign in to {address} at {host}:{port}: {ex.Message}");
            return 1;
        }
        var connector = new MailConnector(mailbox, address, host, port);
        secrets.Set(connector.Secret, password);
        instance.Update(c => c with { Connectors = c.Connectors with { Mail = [.. c.Connectors.Mail.Where(m => m.Name != mailbox), connector] } });
        Console.WriteLine($"Signed in to {address}. The {instance.Name} workspace reads it as \"{mailbox}\" (restart it to start).");
        return 0;
    }

    private static async Task<int> ConnectHomeAssistantAsync(WorkspaceInstance instance, WorkspaceSecrets secrets, string url, List<string> calendars)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || calendars.Any(c => !c.StartsWith("calendar.", StringComparison.Ordinal)))
        {
            Console.Error.WriteLine("connect-ha <url> <calendar>...: Home Assistant's address and calendar entities (calendar.xyz).");
            return 2;
        }
        Console.WriteLine($"In Home Assistant, make a long-lived access token for the {instance.Name} workspace (your profile → Security),");
        Console.WriteLine("ideally as a separate, non-admin user: the workspace uses it only to read its calendars.");
        var token = ReadSecret("Token: ").Trim();
        using var http = new HttpClient { BaseAddress = new Uri(url.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        try
        {
            foreach (var calendar in calendars)
            {
                using var response = await http.GetAsync($"api/states/{Uri.EscapeDataString(calendar)}");
                if (!response.IsSuccessStatusCode)
                {
                    Console.Error.WriteLine($"Home Assistant said {(int)response.StatusCode} for {calendar}: check the token and the entity.");
                    return 1;
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Console.Error.WriteLine($"Couldn't reach Home Assistant at {url}: {ex.Message}");
            return 1;
        }
        secrets.Set(WorkspaceSecrets.HomeAssistant, token);
        instance.Update(c => c with { Connectors = c.Connectors with { HomeAssistantUrl = url.TrimEnd('/'), Calendars = [.. calendars] } });
        Console.WriteLine($"Connected. The {instance.Name} workspace reads {string.Join(", ", calendars)} (restart it to start).");
        return 0;
    }

    private static async Task StatusAsync(WorkspaceInstance instance, WorkspaceSecrets secrets)
    {
        using var identity = WorkspaceIdentity.Load(secrets);
        var config = instance.Config;
        var settings = instance.Settings;
        Console.WriteLine($"Workspace:   {instance.Name} ({instance.DataDirectory})");
        Console.WriteLine($"Fingerprint: {identity.Fingerprint(instance.Name)}");
        Console.WriteLine($"Delta:       {config.Hub ?? "not paired"}");
        Console.WriteLine($"Model key:   {(!secrets.HasModel ? "not set (set-key)" : config.Foundry is { } f ? $"Microsoft Foundry, {f.Resource}, {(f.ClaudeCode ? "as Claude Code here is set up" : f.Account ? "signed in with this computer's Azure account" : "with a key")}" : "set")}; models {config.Model}, cleaner {config.CleanerModel}");
        Console.WriteLine($"Encryption:  {(config.OwnerPub is { } owner ? $"trusts ID {SealFormat.OwnerFingerprint(owner)}"
            : config.OwnerCheck is null ? "no ID trusted yet, and no owner check to trust one by (owner-check)" : "no ID trusted yet")}");
        Console.WriteLine($"Settings:    out {settings.Out}, crossing {settings.Crossing}, actions {settings.Actions}, {settings.Names.Count} names, "
            + $"version {settings.Version}, signed by {config.SettingsBy ?? "nobody (defaults)"}");
        if (instance.SettingsProblem is { } problem)
        {
            Console.WriteLine($"WARNING:     the settings kept here weren't taken as they are: {problem}.");
        }
        var connectors = config.Connectors;
        Console.WriteLine($"Engine:      {WorkspaceEngine.State(instance, secrets)}");
        Console.WriteLine($"Mail:        {(connectors.Mail.Count == 0 ? "none (Settings → its page → Connectors on Delta's website)" : string.Join(", ", connectors.Mail.Select(m => $"{m.Name} {m.Address}" + (secrets.Has(m.Secret) ? "" : " (no password)"))))}");
        Console.WriteLine($"Calendars:   {(connectors.Calendars.Count == 0 ? "none (Settings → its page → Connectors on Delta's website)" : $"{string.Join(", ", connectors.Calendars)} at {connectors.HomeAssistantUrl}" + (secrets.Has(WorkspaceSecrets.HomeAssistant) ? "" : " (no token)"))}");
        if (config.Hub is { } hub && secrets.Get(WorkspaceSecrets.HubToken) is { } token)
        {
            try
            {
                using var client = new HubClient(hub, token);
                var directory = await client.DirectoryAsync(CancellationToken.None);
                var approved = Approved(directory, instance, identity);
                Console.WriteLine($"Approved:    {(approved ? "yes" : "not yet (Settings → its page on Delta's website)")}");
                if (directory.OwnerPub is { } unpinned && config.OwnerPub is null
                    && !HubLink.OwnerMatchesCheck(instance.Name, unpinned, config.OwnerCheck, out var why))
                {
                    Console.WriteLine($"WARNING:     Delta shows encryption ID {SealFormat.OwnerFingerprint(unpinned)}, not trusted: {why}.");
                }
                if (directory.OwnerPub is { } shown && config.OwnerPub is { } trusted && shown != trusted)
                {
                    Console.WriteLine("WARNING:     Delta now shows a different encryption ID than this workspace trusts. Nothing is sealed.");
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or HubRefusedException)
            {
                Console.WriteLine($"Approved:    can't tell ({ex.Message})");
            }
        }
    }

    private static string ReadSecret(string prompt)
    {
        Console.Write(prompt);
        if (Console.IsInputRedirected)
        {
            return Console.ReadLine() ?? "";
        }
        var text = new StringBuilder();
        while (Console.ReadKey(intercept: true) is var key && key.Key != ConsoleKey.Enter)
        {
            if (key.Key == ConsoleKey.Backspace)
            {
                if (text.Length > 0)
                {
                    text.Length--;
                }
            }
            else if (!char.IsControl(key.KeyChar))
            {
                text.Append(key.KeyChar);
            }
        }
        Console.WriteLine();
        return text.ToString();
    }
}

/// <summary>The workspace's log file (workspace.log in its folder; the old one is kept as workspace.log.1 past 5 MB).</summary>
public sealed class FileLoggerProvider(string path) : ILoggerProvider
{
    private const long MaxBytes = 5 * 1024 * 1024;
    private readonly object _gate = new();

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName[(categoryName.LastIndexOf('.') + 1)..]);

    internal void Write(string line)
    {
        lock (_gate)
        {
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
                {
                    File.Move(path, path + ".1", overwrite: true);
                }
                File.AppendAllText(path, line + Environment.NewLine);
            }
            catch (IOException)
            {
            }
        }
    }

    public void Dispose()
    {
    }

    private sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                provider.Write($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {logLevel.ToString()[..4]} {category}: {formatter(state, exception)}"
                    + (exception is null ? "" : $" {exception.GetType().Name}: {exception.Message}"));
            }
        }
    }
}

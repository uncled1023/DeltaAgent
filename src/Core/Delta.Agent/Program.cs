using Delta.Sealing;
using Delta.Workspaces;
using Delta.Agent;
using Delta.Door;

// Delta: the personal assistant service. Runs as a Windows Service ("Delta")
// or in a console for development. See docs/delta.md.
// `Delta.Agent.exe workspace --name <name> [command]`: a workspace instance, not Delta itself (docs/workspaces.md). It has
// its own folder, secrets, model key and service, and connects to Delta like a device.
if (args is ["workspace", ..])
{
    Environment.ExitCode = await Delta.Workspaces.Spoke.WorkspaceHost.RunAsync(args);
    return;
}
// `Delta.Agent.exe host`: Delta Host, which runs the workspaces on this server on requests signed by the user's devices.
if (args is ["host", ..])
{
    Environment.ExitCode = await Delta.Host.HostProgram.RunAsync(args);
    return;
}
// `Delta.Agent.exe door`: the front door, once more than one person has a Delta here (docs/architecture/household.md).
if (args is ["door", ..])
{
    await DoorProgram.Build(args).RunAsync();
    return;
}
// `Delta.Agent.exe server ...`: starts and checks everyone's Delta, for install-service.ps1.
if (args is ["server", ..])
{
    Environment.ExitCode = await Delta.Host.ServerProgram.RunAsync(args);
    return;
}
// `Delta.Agent.exe host-apply <plan.json>`: detached self-updater launched by DeltaHost outside <apps>\app.
if (args is ["host-apply", var planPath])
{
    Environment.ExitCode = OperatingSystem.IsWindows() ? await Delta.Host.ReleaseUpdater.RunApplyAsync(planPath) : 1;
    return;
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});
builder.Host.UseWindowsService(o => o.ServiceName = "Delta");
// This install's setup (who you are, your addresses, calendars, mail) over appsettings.json's: setup.json in Delta's folder,
// never part of a build.
// Another person's Delta (--Delta:Person=<id>) reads its own, from its own folder.
var whose = builder.Configuration["Delta:Person"] ?? "";
var installData = builder.Configuration["Delta:DataDirectory"];
DeltaOptions.AddSetup(builder.Configuration, whose.Length == 0 ? installData
    : PersonId.IsValid(whose) ? DoorPlan.PersonFolder(installData is { Length: > 0 } ? installData : DeltaOptions.DefaultDataDirectory, whose)
    : throw new InvalidOperationException($"\"{whose}\" isn't a person's id."));

var options = builder.Configuration.GetSection("Delta").Get<DeltaOptions>() ?? new DeltaOptions();
if (whose.Length > 0)
{
    options.DataDirectory = installData is { Length: > 0 } ? installData : DeltaOptions.DefaultDataDirectory;  // whatever their setup says
    options.UsePerson(whose);
}
// Delta is only the orchestrator: every engine (its sources and their data) is a workspace's, run by its own process.
options.Engine = false;
// What the user set on the Settings pages, over appsettings' values.
DeltaSettings.Apply(options);
// With a front door, the public address is the door's, and every Delta listens on this machine only.
var doorPlan = DoorPlan.Load(options.InstallDirectory);
if (whose.Length > 0)
{
    options.Urls = (doorPlan?.Find(whose) ?? throw new InvalidOperationException($"{whose} isn't in the front door's plan.")).Url;
}
builder.WebHost.UseUrls(whose.Length > 0 ? options.Urls : doorPlan?.Primary ?? options.Urls);

// A background loop that fails is started again (Supervisor) instead of stopping all of Delta.
Supervisor.Keep(builder.Services);

// `Delta.Agent.exe updates init`: the install makes Delta's update key (once). `updates publish <component> <file> <version>`:
// signs a build and hands it to the devices (publish-updates.ps1). Both as an administrator: only they can read the key.
if (args is ["updates", ..])
{
    var updates = new Delta.Updates.UpdateStore(options.DataDirectory);
    try
    {
        switch (args)
        {
            case ["updates", "init"]:
                Console.WriteLine(updates.Init() ? "Made Delta's update key." : "Delta's update key is there already.");
                break;
            case ["updates", "publish", var component, var file, var version]:
                var published = updates.Publish(component, file, version, DateTimeOffset.Now);
                Console.WriteLine($"Published {published.Component} {published.Version} ({published.Size / 1024 / 1024.0:0.0} MB).");
                break;
            default:
                Console.WriteLine("updates init | updates publish <desktop|workspace|phone> <file> <version>");
                Environment.ExitCode = 2;
                break;
        }
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
    {
        Console.WriteLine(ex is UnauthorizedAccessException ? "Only an administrator can use Delta's update key." : ex.Message);
        Environment.ExitCode = 1;
    }
    return;
}

// Delta's databases, before anything opens them: one from before EF Core is converted (once), then each is migrated. One
// that can't be converted stops Delta here, its old file untouched (the previous build still runs on it).
IReadOnlyList<string> converted;
try
{
    converted = Delta.Agent.Data.Databases.ReadyDelta(options);
    // Who the user is, from Delta's database (the first time, from what setup.json still said about them).
    options.You = YouStore.Ready(options, builder.Configuration.GetSection("Delta"));
}
catch (Delta.Agent.Data.Conversion.ConversionException ex)
{
    Console.Error.WriteLine($"Delta's data couldn't be converted, so Delta didn't start (nothing was changed): {ex.Message}");
    throw;
}

// `Delta.Agent.exe reset-password [username]`, run on the server as an administrator (only they can write the
// data directory): the last resort when the password is lost and there's no paired phone to reset it from (PasswordReset).
// Another person's account: with --Delta:Person=<id>.
if (args is ["reset-password", ..])
{
    var accounts = new Accounts(options);
    var names = accounts.Usernames();
    if (names.Count == 0)
    {
        Console.WriteLine("Delta has no account yet: open its website to create one.");
        return;
    }
    var user = args.Length > 1 && !args[1].StartsWith('-') ? args[1] : names[0];
    var password = ReadSecret($"New password for {user}: ");
    if (password != ReadSecret("Again: "))
    {
        Console.WriteLine("They don't match; nothing changed.");
        return;
    }
    using var quiet = LoggerFactory.Create(_ => { });
    var told = new Outbox(options);
    var reset = new PasswordReset(accounts, new Devices(options, quiet.CreateLogger<Devices>()), new KeyDirectory(options, quiet.CreateLogger<KeyDirectory>()),
        new Passkeys(options, accounts, told, quiet.CreateLogger<Passkeys>()), told, quiet.CreateLogger<PasswordReset>());
    Console.WriteLine(reset.OnServer(user, password)
        ?? $"Password changed for {user}. Every browser signed in to that account is signed out within a minute, and its devices are told.");
    return;
}

// `Delta.Agent.exe reset-encryption`, run on the server as an administrator: starts end-to-end encryption over when the
// recovery key and every approved device are lost. Everything sealed so far can't be read by anyone afterwards, and every
// workspace has to be approved again (docs/sealing.md).
if (args is ["reset-encryption", ..])
{
    Console.Write("This removes the recovery key's public half, every device's sealing key and everything sealed. Type RESET to go on: ");
    if (Console.ReadLine()?.Trim() != "RESET")
    {
        Console.WriteLine("Nothing changed.");
        return;
    }
    using var factory = LoggerFactory.Create(_ => { });
    new KeyDirectory(options, factory.CreateLogger<KeyDirectory>()).Reset();
    new SealedStore(options, factory.CreateLogger<SealedStore>()).Clear();
    Console.WriteLine("Encryption reset. Set it up again from the phone or the website (Settings → Encryption).");
    return;
}

DeltaServices.Add(builder.Services, options);
DeltaServices.AddBackground(builder.Services);
// Delta's hub: the workspaces' link, the shared picture and Delta's views over it (DeltaServices.AddHub, shared with the tests).
DeltaServices.AddHub(builder.Services);
builder.Services.AddSingleton<ISharedLearning, WorkspaceLearning>();  // Delta tunes with the Open workspaces' corrections
builder.Services.AddSingleton<MonarchRelay>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Delta.Agent.Picture.LoopGroups>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<Delta.Agent.Picture.CrossRechecks>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<Delta.Agent.Picture.CrossRules>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<Delta.Agent.Picture.Shares>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<Delta.Agent.Picture.MoneyShares>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<Delta.Agent.Picture.CalendarShares>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<Delta.Agent.Picture.TripShares>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<Delta.Agent.Picture.DeliveryShares>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<Delta.Agent.Picture.PersonShares>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<Delta.Agent.Picture.GoalShares>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<Delta.Agent.Picture.OwnDirectory>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<Delta.Agent.Picture.Publisher>());
// Only Delta notifies: workspaces' candidates, through the same caps.
builder.Services.AddHostedService(sp => sp.GetRequiredService<Delta.Agent.Picture.Attention>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<Turns>());  // what was being answered when Delta stops is kept as cut off
builder.Services.AddSingleton<WakeWordTrainer>();
builder.Services.AddSingleton<YouStore>();
// What the workspaces learn about you reaches Delta as questions; the answers go back to them.
builder.Services.AddSingleton<DetailIntake>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DetailIntake>());

var app = builder.Build();
Stopping.LetRequestsGo(app);
foreach (var conversion in converted)
{
    app.Logger.LogInformation("{Conversion}", conversion);
}
{
    // What Delta gathers across its data includes what the picture holds from the workspaces (labels, docs/orchestrator.md).
    var picture = app.Services.GetRequiredService<Delta.Agent.Picture.PictureStore>();
    var self = app.Services.GetRequiredService<Delta.Agent.Compartments.Owners>().Self;
    app.Services.GetRequiredService<DeltaOptions>().PictureLabel = () => picture.LabelOfOthers(self);
    // What Delta keeps of its conversations and findings is kept to what its model may see now: made while a workspace that's
    // Sealed now was Open, it's withheld before anything reads it back (Withholding).
    var modelGate = app.Services.GetRequiredService<Delta.Agent.Compartments.ModelGate>();
    var owners = app.Services.GetRequiredService<Delta.Agent.Compartments.Owners>();
    var withholding = new Delta.Agent.Compartments.Withholding(() => modelGate.Model, () => Delta.Agent.Compartments.Label.Delta | owners.All);
    app.Services.GetRequiredService<ThreadStore>().Withholding = withholding;
    app.Services.GetRequiredService<Insights>().Withholding = withholding;
}

// Settings Delta tuned (and the user kept) are put back into the options before anything reads them.
app.Services.GetRequiredService<Tuning>();

// `Delta.Agent.exe route-check`: sends everyday requests through the chat model with tools that touch the outside world in
// dry run, and checks each went to the right tool (an alarm to the phone, an appointment to the calendar, "keep an eye out"
// to a watch...). Run it against a copy of delta.db (Delta__DataDirectory): the conversation is stored there.
if (args is ["route-check", ..])
{
    options.DryRunTools = true;
    await app.Services.GetRequiredService<HomeTools>().RefreshAsync(CancellationToken.None);  // hosted services don't run here
    var agent = app.Services.GetRequiredService<DeltaAgent>();
    var router = app.Services.GetRequiredService<ComputeRouter>();
    var vocab = app.Services.GetRequiredService<ToolVocabulary>();
    var currentModel = app.Services.GetRequiredService<ModelSelection>().Current;
    var workspaces = app.Services.GetRequiredService<DeltaTools>().WorkspaceNames;
    (string Ask, string[] Tools)[] cases =
    [
        ("Wake me up at 6:15 tomorrow", ["setAlarm"]),
        ("Set a 10 minute timer for the pasta", ["setTimer"]),
        ("Remind me at 5pm today to call the vet", ["setReminder"]),
        ("Put the dentist on my calendar for Thursday at 3pm", ["createCalendarEvent"]),
        ("Keep an eye out for my Chewy order", ["watchFor", "packages"]),
        ("Let me know if Ray emails about the budget", ["watchFor"]),
        ("Add milk to the shopping list", ["addShopping"]),
        ("Put 2 lbs of ground beef on the list, from Costco", ["addShopping"]),
        ("Got the milk", ["gotShopping"]),
        ("What's on the shopping list?", ["shoppingList"]),
        ("Remind me to renew my passport, put it on my notes", ["addTodo"]),
        ("Turn off the front porch light", ["homeTurnOff", "homeControl"]),
        ("Dim the living room lights to 30 percent", ["homeLightSet", "homeControl"]),
        ("Make the dining room lights warm white", ["homeLightSet", "homeControl"]),
        ("Set the thermostat to cool at 72", ["homeThermostatSet"]),
        ("We're heading out for the weekend, set the house to away", ["homeThermostatPreset"]),
        ("Turn on do not disturb", ["phoneSetting"]),
        ("Next time I talk to Robin, remind me to ask about the new job", ["remindWhenTalking"]),
        ("When we're near a pharmacy this weekend, remind me to get batteries", ["remindAtPlace"]),
        ("Next time I'm at Home Depot remind me to get furnace filters", ["remindAtPlace"]),
        ("Remind Robin when we get home to put the lasagna in the oven", ["remindAtPlace"]),
        ("From now on, don't include the weather in my evening wrap-up", ["rememberRule"]),
        ("Remember that our anniversary is June 14", ["remember"]),
        ("Where's my Chewy order?", ["packages"]),
        ("How long would it take me to get to the Denver airport right now?", ["travelTime"]),
        ("When should I leave to be at 410 Maple Dr by 6 tonight?", ["travelTime"]),
        ("What subscriptions am I paying for?", ["spending"]),
        ("What do you know about Robin lately?", ["aboutPerson"]),
    ];
    var right = 0;
    var preloadedHits = 0;
    foreach (var (ask, expected) in cases)
    {
        await agent.NewTopicAsync(CancellationToken.None);  // each request on its own, as if asked fresh
        var extra = vocab.Match(ask);
        var wanted = ToolCatalog.Wanted(ask, [], workspaces, extra);
        var preloaded = expected.Any(wanted);
        preloadedHits += preloaded ? 1 : 0;
        var plan = router.Choose(ask, [], currentModel, workspaces, extra);
        var result = await agent.AskAsync(ask, "route-check", CancellationToken.None);
        var ok = result.ToolsUsed.Any(expected.Contains);
        right += ok ? 1 : 0;
        Console.WriteLine($"{(ok ? "ok  " : "MISS")} [{(preloaded ? "preload" : "search ")}|{plan.Domain}:{plan.Effort}] \"{ask}\" -> {(result.ToolsUsed.Count == 0 ? "(no tool)" : string.Join(", ", result.ToolsUsed))} ({result.ElapsedMs} ms)" +
            (ok ? "" : $" (expected {string.Join(" or ", expected)})") + $"\n      {result.Reply.ReplaceLineEndings(" ")}");
    }
    Console.WriteLine($"\n{right} of {cases.Length} went to the right tool; {preloadedHits} of {cases.Length} preloaded up front.");
    return;
}

// `Delta.Agent.exe track [<carrier> <number>]`: with a number, the carrier's raw answer for it (checking a key file); without,
// checks the packages that are due now and prints how many changed.
if (args is ["track", ..])
{
    var tracking = app.Services.GetRequiredService<CarrierTracking>();
    Console.WriteLine($"Carriers with keys: {(string.Join(", ", tracking.Configured()) is { Length: > 0 } c ? c : "none")}");
    if (args is [_, var carrier, var number])
    {
        Console.WriteLine(EnumText.Parse<PackageCarrier>(carrier) is { } known ? await tracking.AskAsync(known, number, CancellationToken.None)
            : $"Not a carrier: {carrier} (usps, ups or fedex).");
    }
    else
    {
        Console.WriteLine($"{await tracking.CheckAsync(50, CancellationToken.None)} package(s) changed.");
    }
    return;
}

// `Delta.Agent.exe tool <name> [json]`: runs one of chat's tools and prints what the model would see ("tool freeEvenings
// {\"name\":\"Robin\"}"). For checking a tool against real data; outside effects follow DryRunTools.
if (args is ["tool", var toolName, ..])
{
    var input = args.Length > 2 ? System.Text.Json.JsonDocument.Parse(args[2]).RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone())
        : new Dictionary<string, System.Text.Json.JsonElement>();
    await app.Services.GetRequiredService<HomeTools>().RefreshAsync(CancellationToken.None);  // HA's tools (home_...)
    Console.WriteLine(await app.Services.GetRequiredService<DeltaTools>().RunAsync(toolName, input, CancellationToken.None));
    return;
}

// `Delta.Agent.exe ask "question" ["follow-up" ...]`: a conversation with Delta as chat has it (the chosen model, the tools,
// memory and the real data), in a side thread of its own that the app never shows, with outside effects dry-run. For
// checking how Delta answers before the user has to find out; the log lines show each tool and what it returned.
if (args is ["ask", _, ..])
{
    options.DryRunTools = true;
    var agent = app.Services.GetRequiredService<DeltaAgent>();
    var side = new SideThread($"test:{DateTimeOffset.Now:yyyyMMddHHmmss}", "");
    foreach (var question in args.Skip(1))
    {
        var said = await agent.AskAsync(question, "console", CancellationToken.None, side: side);
        Console.WriteLine($"\n>>> {question}\n<<< {said.Reply}\n    [{string.Join(", ", said.ToolsUsed)}; {said.ElapsedMs} ms]\n");
    }
    return;
}

// `Delta.Agent.exe spending`: what the user pays regularly, from the money notices read so far.
if (args is ["spending", ..])
{
    var now = TimeZoneInfo.ConvertTime(DateTimeOffset.Now, TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone));
    var s = Spending.Build(app.Services.GetRequiredService<MailNotices>().Recent(MailNotices.LookbackDays), app.Services.GetRequiredService<Patterns>().All(), now);
    foreach (var i in s.Items)
    {
        Console.WriteLine($"{i.Category,-12} {i.Payee,-34} {i.Every ?? "?",-8} {(i.Amount is { } a ? Patterns.Money(a) : "?"),10} " +
            $"{(i.Monthly is { } m ? $"{Patterns.Money(m)}/mo" : ""),12} next {i.Next?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) ?? "-"}{(i.Change is { } c ? $"  was {Patterns.Money(c.From)}" : "")}");
    }
    Console.WriteLine($"Per month: subscriptions {Patterns.Money(s.MonthlySubscriptions)}, bills {Patterns.Money(s.MonthlyBills)}, payments {Patterns.Money(s.MonthlyPayments)}");
    return;
}

// `Delta.Agent.exe people [--max N]`: learns about the N people with the most new messages (default 12), then prints each
// one's profile. Run it against a copy of delta.db (Delta__DataDirectory).
// `Delta.Agent.exe people --needs`: what people usually need from the user, found now (9 months of loops against the calendar).
if (args is ["people", "--needs"])
{
    var people = app.Services.GetRequiredService<People>();
    var calendar = app.Services.GetRequiredService<CalendarReader>();
    var now = TimeZoneInfo.ConvertTime(DateTimeOffset.Now, TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone));
    foreach (var n in await people.FindNeedsAsync(await calendar.EventsAsync(now.Date.AddDays(-280), now.Date.AddDays(45), CancellationToken.None), now, CancellationToken.None))
    {
        Console.WriteLine($"{n.Person}: {n.Text}  [loops {string.Join(",", n.LoopIds)}]");
    }
    return;
}

if (args is ["people", ..])
{
    var people = app.Services.GetRequiredService<People>();
    var max = args.SkipWhile(a => a != "--max").Skip(1).FirstOrDefault() is { } n && int.TryParse(n, out var m) ? m : 12;
    Console.WriteLine($"{people.NewExchanges().Count} people with new messages.");
    foreach (var (person, _, _) in await people.RunAsync(max, CancellationToken.None))
    {
        var p = people.Profile(person);
        Console.WriteLine($"\n{p.Person}{(p.Relation is { } r ? $" ({r})" : "")}");
        foreach (var f in p.Pending)
        {
            Console.WriteLine($"  fact? [{f.Topic}] {f.Text}\n      why: {f.Why}");
        }
        foreach (var x in p.Now)
        {
            Console.WriteLine($"  now: {x.Text} (until {x.Until}){(x.Ask is { } a ? $"\n      ask: {a}" : "")}");
        }
        foreach (var h in p.HowYouWork)
        {
            Console.WriteLine($"  how: {h}");
        }
    }
    return;
}

// `Delta.Agent.exe packages [--read N]`: reads up to N shipping emails and digests (default 50), then prints the packages
// as cards and today's mail. Run it against a copy of delta.db (Delta__DataDirectory).
if (args is ["packages", ..])
{
    var packages = app.Services.GetRequiredService<Packages>();
    var max = args.SkipWhile(a => a != "--read").Skip(1).FirstOrDefault() is { } n && int.TryParse(n, out var m) ? m : 50;
    Console.WriteLine($"Reading shipping emails and digests ({packages.Pending()} waiting)...");
    Console.WriteLine($"Read {await packages.ReadNewAsync(max, CancellationToken.None)}.");
    var now = TimeZoneInfo.ConvertTime(DateTimeOffset.Now, TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone));
    foreach (var p in packages.Current(now, 14))
    {
        var card = Packages.View(p, DateOnly.FromDateTime(now.Date), options.You.PostOfficeName);
        Console.WriteLine($"[{card.Chip}] {card.Title}{(card.Subtitle.Length > 0 ? $" · {card.Subtitle}" : "")} ({Packages.CarrierName(p.Carrier)} {p.Tracking}) " +
            $"stage {card.Stage}, {packages.Events(p.Id).Count} update(s){(p.ShipTo.Length > 0 ? $", to \"{p.ShipTo}\"" : "")}{(Packages.AddressProblem(p, options.You) is { } problem ? $" [address: {problem}]" : "")}{string.Concat(card.Notes.Select(x => $"\n    {x.Text}"))}");
    }
    foreach (var mp in packages.Mail(7))
    {
        Console.WriteLine($"mail {mp.Day}: {mp.From} ({mp.Kind}{(mp.Important ? ", important" : "")}): {mp.Summary}");
    }
    return;
}

// `Delta.Agent.exe selftune [--rules] [--specialists]`: one self-tuning pass now (--rules: draft and measure item-spotting
// rules even if it isn't time yet; --specialists: draft specialist brief updates now). Run against a copy of delta.db.
if (args is ["selftune", ..])
{
    foreach (var line in await app.Services.GetRequiredService<SelfTuning>().RunAsync(args.Contains("--rules"), CancellationToken.None, args.Contains("--specialists")))
    {
        Console.WriteLine(line);
    }
    foreach (var s in app.Services.GetRequiredService<Suggestions>().Pending().Where(s => s.IsTuning || s.IsSpecialistBrief))
    {
        Console.WriteLine($"\nProposed ({s.Setting} = {s.Value}):\n{s.Text}\n    why: {s.Why}");
    }
    return;
}

// `Delta.Agent.exe learning-eval [max] [--no-provisional]`: measures what the user's loop corrections change (the same
// eval as POST /api/learning/eval) and prints it. No background service starts, so nothing is polled or labelled; mail
// is only read. Run it against a copy of delta.db (Delta__DataDirectory) to leave the live one alone.
if (args is ["learning-eval", ..])
{
    var max = args.Skip(1).Select(a => int.TryParse(a, out var n) ? n : 0).FirstOrDefault(n => n > 0);
    var result = await app.Services.GetRequiredService<LoopReview>().RunEvalAsync(!args.Contains("--no-provisional"), max > 0 ? max : 200,
        CancellationToken.None);
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(result, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    return;
}

// `Delta.Agent.exe watchtower [--review]`: runs the watchtower's checks once (and the daily review with --review) and
// prints everything it has noticed. Nothing is pushed: no background service starts. Calendar, Home Assistant and mail
// are only read. Run it against a copy of delta.db (Delta__DataDirectory).
// reflect [--digest DAYS]: what the nightly reflection would propose now (or only what it reads).
if (args is ["reflect", ..])
{
    var reflection = app.Services.GetRequiredService<Reflection>();
    if (args.SkipWhile(a => a != "--digest").Skip(1).FirstOrDefault() is { } d && int.TryParse(d, out var days))
    {
        var now = TimeZoneInfo.ConvertTime(DateTimeOffset.Now, TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone));
        var (text, fresh) = await reflection.DigestAsync(now.AddDays(-days), now, CancellationToken.None);
        Console.WriteLine(text);
        Console.WriteLine($"({fresh} new things; about {text.Length / 4} tokens)");
        return;
    }
    var result = await reflection.RunAsync(true, CancellationToken.None);
    foreach (var s in result.Proposed)
    {
        Console.WriteLine($"[{s.Kind}, {s.Confidence}, from {s.Source}] {s.Text}\n    why: {s.Why}");
    }
    foreach (var dup in result.Duplicates)
    {
        Console.WriteLine($"(already known or turned down) {dup}");
    }
    Console.WriteLine(result.Note);
    return;
}

// curate: run one weekly memory/lesson/specialist-note curation pass now and print what changed.
if (args is ["curate", ..])
{
    var curation = app.Services.GetRequiredService<Curation>();
    var result = await curation.RunAsync(true, CancellationToken.None);
    foreach (var action in result.Actions)
    {
        Console.WriteLine($"- {action}");
    }
    Console.WriteLine(result.Summary);
    return;
}

if (args is ["watchtower", ..])
{
    var watchtower = app.Services.GetRequiredService<Watchtower>();
    // --read N: read up to N waiting money and delivery emails first (the 6-month history, in one go).
    if (args.SkipWhile(a => a != "--read").Skip(1).FirstOrDefault() is { } read && int.TryParse(read, out var max))
    {
        var notices = app.Services.GetRequiredService<MailNotices>();
        Console.WriteLine($"Reading money and delivery emails ({notices.Pending()} waiting)...");
        Console.WriteLine($"Read {await notices.ReadNewAsync(max, CancellationToken.None)}.");
    }
    await watchtower.RunAsync(CancellationToken.None);
    if (args.Contains("--patterns"))
    {
        foreach (var p in app.Services.GetRequiredService<Patterns>().All())
        {
            Console.WriteLine($"({p.Confidence:0.00}, {p.Support}×) {p.Text}");
        }
    }
    if (args.Contains("--review") && app.Services.GetRequiredService<Specialists>() is var reviewDesks && reviewDesks.Find("review") is { } review)
    {
        await reviewDesks.RunAsync(review, CancellationToken.None);  // the daily review (specialists/review.md)
    }
    foreach (var i in app.Services.GetRequiredService<Insights>().Active())
    {
        Console.WriteLine($"[{i.Insight.Severity}] {i.Insight.Kind}: {i.Insight.Title}{(i.Insight.When is { } w ? $" ({w})" : "")}\n    {i.Insight.Detail}");
    }
    return;
}

// Now, not when first asked: it takes no challenge from before it was made.
app.Services.GetRequiredService<Passkeys>();

// A call through the front door gets its real address back before anything reads it.
app.UseDoor(doorPlan is null ? null : DoorPlan.Key(options.InstallDirectory));

// The web interface (wwwroot: chat, and Settings for pairing and the service) is served from Delta itself.
// Everything it shows comes from the API below, with the browser paired like any other device.
app.Use(async (http, next) =>
{
    var headers = http.Response.Headers;
    headers.XContentTypeOptions = "nosniff";
    headers.XFrameOptions = "DENY";
    headers["Referrer-Policy"] = "no-referrer";
    headers.ContentSecurityPolicy = "default-src 'self'; img-src 'self' data:; style-src 'self'; script-src 'self'; "
        + "connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    await next();
});
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    // Always check for a newer page after an update (the files are small; the server is at home).
    OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache",
});
// The engine's pages for a workspace go to it (after routing, so the page is known; before it runs here).
app.UseRouting();
app.Use(EngineForward.Middleware);

app.MapGet("/api/health", () => Results.Ok(new { name = "Delta", time = DateTimeOffset.Now }));

// ---- The website's account (no token needed for these) ----

// First run: no account yet, so the website asks for one to be made (open to the first visitor, like Home
// Assistant's onboarding). Afterwards it asks to sign in.
// Another person's Delta asks only whoever has the invitation to it.
app.MapDoor();
var invitation = new Invitation(options.DataDirectory);
bool Invited(HttpContext http) =>
    options.RunsInstall || invitation.Opens(http.Request.Headers[FrontDoor.InvitationHeader].ToString(), DateTimeOffset.UtcNow);

app.MapGet("/api/setup", (Accounts accounts, HttpContext http) => Results.Ok(new { needsSetup = accounts.NeedsSetup && Invited(http) }));

app.MapPost("/api/setup", (SignInRequest request, Accounts accounts, Devices devices, DeviceAuth auth, HttpContext http) =>
{
    if (!options.RunsInstall && auth.IsLockedOut(http))
    {
        return DeviceAuth.TooManyTries();
    }
    if (!Invited(http))
    {
        auth.Failed(http);
        return Results.BadRequest(new { error = "That invitation was used or has expired. Ask for a new one." });
    }
    if (accounts.CreateFirst(request.Username ?? "", request.Password ?? "") is { } problem)
    {
        return Results.BadRequest(new { error = problem });
    }
    if (!options.RunsInstall)
    {
        invitation.Used();
    }
    return SignedIn(http, devices, request.Browser, request.Username!.Trim());
});

// Sign in to the website: a session of its own (a "session" device), in an HttpOnly cookie.
app.MapPost("/api/login", (SignInRequest request, Accounts accounts, Devices devices, DeviceAuth auth, HttpContext http) =>
{
    if (auth.IsLockedOut(http))
    {
        return DeviceAuth.TooManyTries();
    }
    if (accounts.Verify(request.Username ?? "", request.Password ?? "") is not { } user)
    {
        auth.Failed(http);
        return Results.BadRequest(new { error = "That username and password don't match." });
    }
    return SignedIn(http, devices, request.Browser, user);
});

// The same with a passkey (Passkeys.cs): a challenge, and the challenge signed.
app.MapPost("/api/login/passkey/options", (Passkeys passkeys) =>
    Results.Ok(new { challenge = passkeys.Challenge(), timeout = (int)Passkeys.ChallengeLifetime.TotalMilliseconds }));

app.MapPost("/api/login/passkey", async (PasskeyAnswer answer, Passkeys passkeys, Devices devices, DeviceAuth auth, HttpContext http, CancellationToken ct) =>
{
    if (auth.IsLockedOut(http))
    {
        return DeviceAuth.TooManyTries();
    }
    if (await passkeys.SignInAsync(answer, ct) is not { } user)
    {
        auth.Failed(http);
        return Results.BadRequest(new { error = "That passkey didn't work. Try again, or use your password." });
    }
    return SignedIn(http, devices, answer.Browser, user);
});

// Pairing: a device (the phone app...) trades a one-time code from the website (Settings → Pair a new
// device) for its own token. Browsers sign in instead.
app.MapPost("/api/pair", (PairRequest request, Devices devices, DeviceAuth auth, HttpContext http) =>
{
    if (auth.IsLockedOut(http))
    {
        return DeviceAuth.TooManyTries();
    }
    var result = devices.Pair(request.Code ?? "", request.Name ?? "", request.Kind ?? "phone");
    if (result.Token is null || result.Device is not { } device)
    {
        auth.Failed(http);
        return Results.BadRequest(new { error = result.Error });
    }
    return Results.Ok(new { token = result.Token, device = new { device.Id, device.Name, device.Kind } });
});

// Everything else needs a paired device's token or a website session (or, for handing over messages, the
// bridge's key). Delta alone holds the Home Assistant token and every other service's credentials.
var api = app.MapGroup("/api").AddEndpointFilter(async (context, next) =>
{
    var http = context.HttpContext;
    var auth = http.RequestServices.GetRequiredService<DeviceAuth>();
    if (auth.Authorize(http) is not { } caller)
    {
        return auth.Refusal(http);
    }
    http.Items[DeviceAuth.CallerKey] = caller;
    using var changing = ChangeScope.For(caller);  // what it changes is this device's user's (the change log)
    return await next(context);
});

// The engine's own pages (its notes, people, shopping, money, connectors), served for Delta's own engine.
EngineApi.Map(api, options);
// Delta's own habits and routines (its chat's actions: the alarms it sets), apart from any workspace's.
EngineApi.MapHabits(api.MapGroup("/delta"));
ActionsApi.Map(api.MapGroup("/delta"));
// Its own desks (the daily review), apart from the workspaces'.
DesksApi.Map(api.MapGroup("/delta"));
// What its own weekly tidying set aside, its learning budget, and what the user did with what it produced.
LearningApi.Map(api.MapGroup("/delta"));
// What changed in Delta's own database, and what was asked in the chats behind any of it (Changes/ChangesApi.cs).
ChangesApi.Map(api.MapGroup("/delta"));
ChangesApi.MapAsked(api);
// Who you are: your names, time zone, email and postal addresses, post office (Facts/YouApi.cs).
YouApi.Map(api);

// Who's asking: the device (or website session) and, for a session, the account. Also reports latest published desktop
// version so connected Desktop PCs pick up updates within ~30 seconds instead of waiting up to 6 hours.
api.MapGet("/me", (DeltaOptions o, HttpContext http) =>
{
    var caller = (Caller)http.Items[DeviceAuth.CallerKey]!;
    if (caller.Device is not { } d)
    {
        return Results.NotFound();
    }
    var desktopVersion = d.Kind == "pc" ? new Delta.Updates.UpdateStore(o.InstallDirectory).LatestVersion("desktop") : null;
    return Results.Ok(new
    {
        device = new { d.Id, d.Name, d.Kind, d.Paired, owner = d.Who == Who.Owner },
        username = caller.IsAdmin ? d.PairedBy : null,
        runsInstall = o.RunsInstall,
        person = o.Person,
        desktopVersion,
    });
});

// Sign out of the website (ends this browser's session).
api.MapPost("/logout", (Devices devices, HttpContext http) =>
{
    if ((http.Items[DeviceAuth.CallerKey] as Caller)?.Device is { Kind: Devices.SessionKind } session)
    {
        devices.Revoke(session.Id);
    }
    DeviceAuth.EndSession(http);
    return Results.Ok(new { ok = true });
});

// A forgotten password, set anew from the person's own phone (Settings → Reset your password in the app).
api.MapPost("/account/reset", (PasswordResetRequest request, PasswordReset reset, HttpContext http) =>
{
    if ((http.Items[DeviceAuth.CallerKey] as Caller)?.Device is not { } device || !PasswordReset.May(device))
    {
        return Results.Json(new { error = "A password is reset in the Delta app on your own phone." }, statusCode: StatusCodes.Status403Forbidden);
    }
    var (username, problem) = reset.FromPhone(device, request.New ?? "", request.Signature);
    return problem is null ? Results.Ok(new { ok = true, username }) : Results.BadRequest(new { error = problem });
});

api.MapPost("/account/password", (PasswordRequest request, Accounts accounts, HttpContext http) =>
{
    if (http.Items[DeviceAuth.CallerKey] is not Caller { IsAdmin: true } caller)
    {
        return AdminOnly();
    }
    var user = caller.Device!.PairedBy;
    if (accounts.Verify(user, request.Current ?? "") is null)
    {
        return Results.BadRequest(new { error = "The current password isn't right." });
    }
    return accounts.SetPassword(user, request.New ?? "") is { } problem ? Results.BadRequest(new { error = problem }) : Results.Ok(new { ok = true });
});

// The account's passkeys (the website only). Making one starts with the current password: a browser left signed in isn't enough.
api.MapGet("/account/passkeys", (Passkeys passkeys, HttpContext http) =>
    http.Items[DeviceAuth.CallerKey] is not Caller { IsAdmin: true } caller ? AdminOnly() : Results.Ok(new
    {
        passkeys = passkeys.Of(caller.Device!.PairedBy).Select(p => new { p.Id, p.Name, p.Domain, p.Synced, p.Created, p.LastUsed }),
    }));

api.MapPost("/account/passkeys/options", (PasswordRequest request, Passkeys passkeys, HttpContext http) =>
{
    if (http.Items[DeviceAuth.CallerKey] is not Caller { IsAdmin: true } caller)
    {
        return AdminOnly();
    }
    var (make, problem) = passkeys.Start(caller.Device!.Id, caller.Device.PairedBy, request.Current ?? "");
    return make is null ? Results.BadRequest(new { error = problem }) : Results.Ok(make);
});

api.MapPost("/account/passkeys", async (PasskeyMade made, Passkeys passkeys, HttpContext http, CancellationToken ct) =>
{
    if (http.Items[DeviceAuth.CallerKey] is not Caller { IsAdmin: true } caller)
    {
        return AdminOnly();
    }
    return await passkeys.FinishAsync(caller.Device!.Id, made, ct) is { } problem ? Results.BadRequest(new { error = problem }) : Results.Ok(new { ok = true });
});

api.MapPost("/account/passkeys/{id:long}/name", (long id, DeviceNameRequest request, Passkeys passkeys, HttpContext http) =>
{
    if (http.Items[DeviceAuth.CallerKey] is not Caller { IsAdmin: true } caller)
    {
        return AdminOnly();
    }
    var found = passkeys.Rename(caller.Device!.PairedBy, id, request.Name, out var problem);
    return !found ? Results.NotFound() : problem is not null ? Results.BadRequest(new { error = problem }) : Results.Ok(new { ok = true });
});

api.MapDelete("/account/passkeys/{id:long}", (long id, Passkeys passkeys, HttpContext http) =>
    http.Items[DeviceAuth.CallerKey] is not Caller { IsAdmin: true } caller ? AdminOnly()
    : passkeys.Remove(caller.Device!.PairedBy, id) ? Results.Ok(new { ok = true }) : Results.NotFound());

// ---- Your devices (the website, or the user's own devices) ----

// Every paired device and website session; "current" marks the one asking. Seen and managed (renamed, removed) from the
// website or one of the user's own devices (the phone), each device with its encryption key beside it (Settings → Devices).
api.MapGet("/devices", (Devices devices, HttpContext http) =>
{
    if (http.Items[DeviceAuth.CallerKey] is not Caller { Device: { } mine } caller || !Devices.Own(mine.Kind))
    {
        return AdminOnly();
    }
    return Results.Ok(devices.List().Where(d => d.Kind != Devices.WorkspaceKind)  // workspaces are under Settings → Workspaces
        .Select(d => new { d.Id, d.Name, d.Kind, d.Paired, d.LastSeen, d.PairedBy, shared = d.Who != Who.Owner, current = d.Id == caller.Device!.Id }));
});

// The shared bodies heard from (the voice devices behind Home Assistant): whoever asks at one is a guest until you claim it,
// here or with the phone notification's button. That lasts until the conversation there goes quiet. One can also be always
// yours, and a voice device in a room is while you're the only one home (with guestsOver off).
api.MapGet("/bodies", async (Bodies bodies, AtHome home, CancellationToken ct) =>
    Results.Ok(new { bodies = bodies.Known(), options.OnlyMeHome, options.GuestsOver, home = await home.NowAsync(ct) }));

api.MapPost("/bodies/mine", (BodyRequest request, Bodies bodies) =>
    bodies.SetMine(request.Key ?? "", request.On ?? true) ? Results.Ok(new { ok = true }) : Results.NotFound());

api.MapPost("/bodies/claim", (BodyRequest request, Bodies bodies) =>
    bodies.Claim(request.Key ?? "") ? Results.Ok(new { ok = true }) : Results.NotFound());

api.MapPost("/bodies/release", (BodyRequest request, Bodies bodies) =>
    bodies.Release(request.Key ?? "") ? Results.Ok(new { ok = true }) : Results.NotFound());

// A device's name, as the user wants it (also its encryption key's, which goes by its device's).
api.MapPost("/devices/{id:long}/name", (long id, DeviceNameRequest request, Devices devices, HttpContext http) =>
{
    var caller = (Caller)http.Items[DeviceAuth.CallerKey]!;
    if (caller.Device is not { } mine || !Devices.Own(mine.Kind) && mine.Id != id)
    {
        return AdminOnly();
    }
    var problem = devices.Rename(id, request.Name, out var found);
    return !found ? Results.NotFound() : problem is not null ? Results.BadRequest(new { error = problem }) : Results.Ok(new { ok = true });
});

// Remove a device or session; its token stops working at once. A device may also unpair itself ("Unpair this phone").
api.MapDelete("/devices/{id:long}", (long id, Devices devices, KeyDirectory keys, HttpContext http) =>
{
    var caller = (Caller)http.Items[DeviceAuth.CallerKey]!;
    if (caller.Device is not { } mine || !Devices.Own(mine.Kind) && mine.Id != id)
    {
        return AdminOnly();
    }
    if (!devices.Revoke(id))
    {
        return Results.NotFound();
    }
    keys.Unbind(id);  // its sealing key gets nothing more from Delta (revoking it for workspaces is signed on a device)
    if (caller.Device?.Id == id)
    {
        DeviceAuth.EndSession(http);  // a website session removing itself
    }
    return Results.Ok(new { ok = true });
});

// The website's performance report from the browser it runs in (frame rate with and without the orb, input
// delay, request times), written to the log for tuning.
api.MapPost("/diag", (System.Text.Json.JsonElement report, HttpContext http, ILogger<DeviceAuth> log) =>
{
    var text = report.GetRawText();
    log.LogInformation("Web performance from {Caller}: {Report}", (http.Items[DeviceAuth.CallerKey] as Caller)?.Name,
        text.Length > 6000 ? text[..6000] : text);
    return Results.Ok(new { ok = true });
});

// A code for pairing a new device (the website only).
api.MapPost("/pairing/code", (Devices devices, HttpContext http) =>
{
    if (http.Items[DeviceAuth.CallerKey] is not Caller { IsAdmin: true } caller)
    {
        return AdminOnly();
    }
    var (code, expires) = devices.NewCode(caller.Device!.PairedBy);
    return Results.Ok(new { code, expires });
});

// ---- End-to-end encryption: device keys and sealed content (docs/sealing.md) ----

// The owner's identity, every device key with its approval, the workspaces, and which key is the caller's. All public.
api.MapGet("/keys", (KeyDirectory keys, SealedStore sealedStore, Devices devices, WorkspaceHub hub, HttpContext http) =>
{
    var caller = (Caller)http.Items[DeviceAuth.CallerKey]!;
    if (caller.Device is not { } me)
    {
        return DevicesOnly();
    }
    var owner = keys.OwnerPub;
    var all = keys.All();
    var valid = owner is null ? [] : SealFormat.ValidKeys(all.Select(k => k.Key).ToList(), owner).Select(k => k.KeyId).ToHashSet();
    var named = devices.List().ToDictionary(d => d.Id);
    return Results.Ok(new
    {
        ownerPub = owner,
        ownerFingerprint = owner is null ? null : SealFormat.OwnerFingerprint(owner),
        self = all.Where(k => k.DeviceId == me.Id).Select(k => k.Key.KeyId).LastOrDefault(),
        keys = all.Select(k => new
        {
            k.Key.KeyId, k.Key.Name, k.Key.AgreePub, k.Key.SignPub, k.Key.Approval, k.Key.Revocation,
            fingerprint = SealFormat.Fingerprint(k.Key.AgreePub, k.Key.SignPub),
            valid = valid.Contains(k.Key.KeyId),
            device = k.DeviceId is { } d && named.TryGetValue(d, out var dev) ? new { dev.Id, dev.Name, dev.Kind } : null,
        }),
        workspaces = sealedStore.Workspaces().Select(w => new
        {
            w.Name, w.SignPub, w.Approval, w.Added, speak = hub.SettingsOf(w.Name).Speak,
            agreePub = hub.Link(w.Name)?.AgreePub, agreeSig = hub.Link(w.Name)?.AgreeSig, matchKeyId = hub.Link(w.Name)?.MatchKeyId,
        }),
    });
});

// The match key, sealed by a device for every approved device: Delta keeps it and never opens it.
api.MapGet("/match-key", (MatchKeyShare share, HttpContext http) =>
    ((Caller)http.Items[DeviceAuth.CallerKey]!).Device is null ? DevicesOnly() : Results.Ok(new { share = share.Get() }));

api.MapPut("/match-key", (SharedMatchKey request, MatchKeyShare share, HttpContext http) =>
{
    if (((Caller)http.Items[DeviceAuth.CallerKey]!).Device is null)
    {
        return DevicesOnly();
    }
    var error = share.Put(request);
    return error is null ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error });
});

// This device's keys (its own signature over the registration proves it holds them). They wait for approval.
api.MapPost("/keys/register", (KeyRegisterRequest request, KeyDirectory keys, HttpContext http) =>
{
    if (((Caller)http.Items[DeviceAuth.CallerKey]!).Device is not { } me)
    {
        return DevicesOnly();
    }
    var (keyId, error) = keys.Register(me.Id, request.Name ?? me.Name, request.AgreePub ?? "", request.SignPub ?? "", request.At ?? "", request.Proof ?? "");
    return error is null ? Results.Ok(new { keyId }) : Results.BadRequest(new { error });
});

// The first device sets encryption up: the recovery key's public half, and its own key approved by it.
api.MapPost("/keys/setup", (KeySetupRequest request, KeyDirectory keys, HttpContext http) =>
{
    if (((Caller)http.Items[DeviceAuth.CallerKey]!).Device is null)
    {
        return DevicesOnly();
    }
    var error = keys.Setup(request.OwnerPub ?? "", request.KeyId ?? "", request.Approval ?? new KeySignature("", "", ""));
    return error is null ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error });
});

api.MapPost("/keys/{keyId}/approve", (string keyId, KeySignature approval, KeyDirectory keys, HttpContext http) =>
{
    if (((Caller)http.Items[DeviceAuth.CallerKey]!).Device is null)
    {
        return DevicesOnly();
    }
    var error = keys.Approve(keyId, approval);
    return error is null ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error });
});

api.MapPost("/keys/{keyId}/revoke", (string keyId, KeySignature revocation, KeyDirectory keys, HttpContext http) =>
{
    if (((Caller)http.Items[DeviceAuth.CallerKey]!).Device is null)
    {
        return DevicesOnly();
    }
    var error = keys.Revoke(keyId, revocation);
    return error is null ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error });
});

// A workspace approved on a device (or with the recovery key): it may now seal content for this user.
api.MapPost("/workspaces/{name}/approve", (string name, KeySignature approval, SealedStore sealedStore, KeyDirectory keys, HttpContext http) =>
{
    if (((Caller)http.Items[DeviceAuth.CallerKey]!).Device is null)
    {
        return DevicesOnly();
    }
    var error = sealedStore.ApproveWorkspace(name, approval, keys);
    return error is null ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error });
});

// One sealed item, with only the calling device's wrap: the device checks the workspace's signature and decrypts it.
api.MapGet("/sealed/{ref}", (string @ref, KeyDirectory keys, SealedStore sealedStore, HttpContext http) =>
{
    if (((Caller)http.Items[DeviceAuth.CallerKey]!).Device is not { } me)
    {
        return DevicesOnly();
    }
    if (keys.KeyOf(me.Id) is not { } key || !keys.ValidKeys().Any(k => k.KeyId == key.KeyId))
    {
        return Results.Json(new { error = "This device isn't approved to see workspace content." }, statusCode: StatusCodes.Status403Forbidden);
    }
    // Not there for this device says which: sealed before it was approved (only the devices of then can open it), or gone.
    return sealedStore.Get(@ref, key.KeyId) is { } envelope ? Results.Ok(envelope)
        : Results.Ok(new { locked = sealedStore.Has(@ref) ? "before" : "gone" });
});

// ---- Workspaces: siloed agents Delta can ask (docs/workspaces.md) ----

// Each workspace: connected or not, approved or not (checked here as the devices check it), its fingerprint, its settings.
// A workspace's audit log, one sealed item a day (what Delta asked and what crossed back, what came in): the refs, newest
// first, for an approved device to open. Delta can't read them.
api.MapGet("/workspaces/{name}/audit", (string name, SealedStore sealedStore, HttpContext http) =>
{
    if (((Caller)http.Items[DeviceAuth.CallerKey]!).Device is null)
    {
        return DevicesOnly();
    }
    return Results.Ok(sealedStore.Refs(name, "audit-").Select(x => new
    {
        @ref = x.Ref,
        day = x.Ref[(x.Ref.LastIndexOf('-') + 1)..] is { Length: 8 } d ? $"{d[..4]}-{d[4..6]}-{d[6..]}" : null,
        updated = x.Created,
    }));
});

// Monarch's sign-in for a workspace: the device says which one it started (the state, from the workspace's sealed answer),
// then collects the code Monarch sent back for it, to seal for the workspace (MonarchRelay).
api.MapPost("/workspaces/{name}/monarch/expect", (string name, MonarchExpect request, MonarchRelay relay, HttpContext http) =>
    ((Caller)http.Items[DeviceAuth.CallerKey]!).Device is null ? DevicesOnly()
    : relay.Expect(name, request.State ?? "") ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error = "Too many sign-ins waiting; try again in a few minutes." }));

IResult SignInCode(string name, string? state, MonarchRelay relay, HttpContext http) =>
    ((Caller)http.Items[DeviceAuth.CallerKey]!).Device is null ? DevicesOnly()
    : relay.Collect(name, state ?? "") is { } code ? Results.Ok(new { code })
    : relay.RefusedFor(name, state ?? "") is { } refused ? Results.Ok(new { refused })
    : relay.Waits(name, state ?? "") ? Results.Ok(new { waiting = true })
    : Results.NotFound(new { error = "That sign-in expired. Connect again." });

api.MapGet("/workspaces/{name}/monarch/code", SignInCode);

// The same for any sign-in that comes back to Delta (Google with a Web client): the device says which, then collects its code.
api.MapPost("/workspaces/{name}/signin/expect", (string name, MonarchExpect request, MonarchRelay relay, HttpContext http) =>
    ((Caller)http.Items[DeviceAuth.CallerKey]!).Device is null ? DevicesOnly()
    : relay.Expect(name, request.State ?? "") ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error = "Too many sign-ins waiting; try again in a few minutes." }));

api.MapGet("/workspaces/{name}/signin/code", SignInCode);

// Updates for its devices and workspaces (docs/updates.md).
Delta.Updates.UpdateEndpoints.MapUpdates(api);

api.MapGet("/workspaces", (WorkspaceHub hub, SealedStore sealedStore, KeyDirectory keys, HttpContext http) =>
{
    if (((Caller)http.Items[DeviceAuth.CallerKey]!).Device is null)
    {
        return DevicesOnly();
    }
    var owner = keys.OwnerPub;
    var valid = keys.ValidKeys();
    var links = hub.Links().ToDictionary(l => l.Name);
    return Results.Ok(sealedStore.Workspaces().Select(w =>
    {
        links.TryGetValue(w.Name, out var link);
        var (json, signature) = hub.Settings(w.Name);
        return new
        {
            w.Name, w.SignPub, w.Approval, w.Added,
            fingerprint = SealFormat.WorkspaceFingerprint(w.Name, w.SignPub),
            approved = owner is not null && SealFormat.WorkspaceApproved(w.Name, w.SignPub, w.Approval, valid, owner),
            online = hub.Online(w.Name),
            lastSeen = link?.LastSeen,
            settings = json,
            settingsSignature = signature,
            settingsSigned = owner is not null && SealFormat.SettingsSigned(w.Name, json, signature, valid, owner),
            sealedItems = sealedStore.Count(w.Name),
            agreePub = link?.AgreePub,
            agreeSig = link?.AgreeSig,
        };
    }));
});

// New settings for a workspace, signed by an approved device: the workspace takes a loosening only with that signature.
api.MapPut("/workspaces/{name}/settings", (string name, WorkspaceSettingsRequest request, WorkspaceHub hub, HttpContext http) =>
{
    if (((Caller)http.Items[DeviceAuth.CallerKey]!).Device is null)
    {
        return DevicesOnly();
    }
    if (request.Json is not { } json || request.Signature is not { } signature)
    {
        return Results.BadRequest(new { error = "Settings and a device's signature are required." });
    }
    var error = hub.SaveSettings(name, json, signature);
    return error is null ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error });
});

// Notes for a workspace (docs/sealing.md, "Sealed for a workspace"): the device seals each for the workspace's receiving key
// and signs it; Delta keeps only the ciphertext until the workspace collects it. An encrypted file is sent first, in pieces.
api.MapPost("/workspaces/{name}/inbound/uploads", (string name, WorkspaceHub hub, HttpContext http) =>
    ((Caller)http.Items[DeviceAuth.CallerKey]!).Device is null ? DevicesOnly() : Results.Ok(new { id = hub.StartInboundUpload() }));

api.MapPut("/workspaces/{name}/inbound/uploads/{id}", async (string name, string id, long? offset, HttpRequest request, WorkspaceHub hub,
    HttpContext http, CancellationToken ct) =>
{
    if (((Caller)http.Items[DeviceAuth.CallerKey]!).Device is null)
    {
        return DevicesOnly();
    }
    try
    {
        return await hub.AppendInboundAsync(id, offset ?? 0, request.Body, ct) is { } length
            ? Results.Ok(new { length }) : Results.NotFound(new { error = "No such upload (they expire after a day)." });
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

api.MapPost("/workspaces/{name}/inbound", (string name, InboundRequest request, WorkspaceHub hub, HttpContext http) =>
{
    if (((Caller)http.Items[DeviceAuth.CallerKey]!).Device is null)
    {
        return DevicesOnly();
    }
    if (request.Envelope is not { } envelope)
    {
        return Results.BadRequest(new { error = "Nothing sealed was sent." });
    }
    var error = hub.AddInbound(name, envelope, request.Upload);
    return error is null ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error });
});

// A code for pairing a workspace, made for it by name (the website only): only that workspace can pair with it. For a
// workspace already here, the new pairing replaces the old one when it connects (its key is approved again if it changed).
api.MapPost("/workspaces/pairing-code", (WorkspacePairingRequest request, Devices devices, HttpContext http) =>
{
    if (http.Items[DeviceAuth.CallerKey] is not Caller { IsAdmin: true } caller)
    {
        return AdminOnly();
    }
    var name = (request.Name ?? "").Trim();
    if (!WorkspaceHub.NamePattern().IsMatch(name) || name == Delta.Agent.Compartments.Owners.Delta)
    {
        return Results.BadRequest(new { error = "A workspace's name is lowercase letters, digits and dashes (up to 32), like hgc or work, and not delta." });
    }
    var (code, expires) = devices.NewCode(caller.Device!.PairedBy, name);
    return Results.Ok(new { code, expires, name });
});

// Removes a workspace: its pairing, identity, settings and everything it sealed (the website only).
api.MapDelete("/workspaces/{name}", (string name, WorkspaceHub hub, Devices devices, HttpContext http) =>
{
    if (http.Items[DeviceAuth.CallerKey] is not Caller { IsAdmin: true })
    {
        return AdminOnly();
    }
    if (hub.Remove(name) is { } deviceId)
    {
        devices.Revoke(deviceId);
    }
    return Results.Ok(new { ok = true });
});

// The setup guide's steps, and Delta's own model key.
Delta.Agent.SetupGuide.MapSetupGuide(api);
Delta.Agent.SettingsCheck.MapSettingsCheck(api);

// Delta Host: creates, starts, stops, updates and removes the workspaces on this server, on requests a device signed.
Delta.Host.HostEndpoints.MapHost(api);
// Who else has a Delta on this server, for whoever runs it (Settings → People).
Delta.Door.PeopleEndpoints.MapPeople(api);
// The house, for someone it's shared with: what they're offered, and taking it.
Delta.Door.HouseholdInvite.Map(app, api);

// ---- A workspace's own endpoints: its pairing reaches only these, and only a workspace reaches them (DeviceAuth) ----
api.MapSpoke();

// ---- Home Assistant, for the phone (which has no HA credentials of its own) ----

// A reminder from the watch ("remind me to call mom at 5 pm", parsed on the phone), from a phone app older than the one
// that sets it itself: the Delta app rings (within a day) or notifies, and it goes on the Reminders list (setReminder).
api.MapPost("/home/remind", async (HomeRemindRequest request, DeltaTools tools, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Task) || string.IsNullOrWhiteSpace(request.When)
        || !DateTime.TryParseExact(request.When.Trim(), "yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var when))
    {
        return Results.BadRequest(new { error = "task and when (YYYY-MM-DD HH:MM) are required" });
    }
    var (ok, text) = await tools.SetReminderAsync(request.Task.Trim(), when, ct);
    return Results.Ok(ok ? new { method = text.Contains("notification", StringComparison.Ordinal) ? "notification" : "alarm", error = (string?)null }
        : new { method = (string?)null, error = (string?)text });
});

// One continuous conversation: ask appends to it (conversationId from older clients is ignored).
// Same as /ask, streamed as server-sent events: "text" (a piece of the reply), "tool" (a tool is
// running), "reset" (the next round's reply starts over), then "done" (the final reply, as /ask) or "error".
// "Hey Delta" retraining (WakeWordTrainer): the phone uploads its recordings, starts a retrain,
// follows its status and downloads the model it produces.
api.MapGet("/wakeword/recordings", (WakeWordTrainer trainer) => Results.Ok(trainer.Recordings()));
api.MapPut("/wakeword/recordings/{kind}/{**name}", async (string kind, string name, HttpRequest request, WakeWordTrainer trainer,
    CancellationToken ct) =>
    await trainer.SaveRecordingAsync(kind, name, request.Body, ct) is { } error
        ? Results.BadRequest(new { error })
        : Results.Ok(new { saved = name }));
api.MapPost("/wakeword/retrain", (WakeWordTrainer trainer) =>
    trainer.Start() ? Results.Ok(trainer.Status) : Results.Conflict(new { error = "A retrain is already running." }));
api.MapGet("/wakeword/status", (WakeWordTrainer trainer) => Results.Ok(trainer.Status));
api.MapGet("/wakeword/model", (WakeWordTrainer trainer, HttpContext http) =>
{
    var model = trainer.CurrentModel();
    http.Response.Headers["X-Model-Version"] = model.Version.ToString(System.Globalization.CultureInfo.InvariantCulture);
    return Results.File(trainer.CurrentModelPath(), "application/octet-stream", "hey_delta.onnx");
});

// A notice's own chat ("Talk to Delta about it"): the notice, and what's been said about it so far. The chat is Delta's, so
// these are Delta's own pages, whichever workspace found it. Asking in it is /ask/stream with notice = its id (or noticeGid).
api.MapGet("/insights/{id:long}/talk", (long id, Insights insights, Specialists desks, ThreadStore thread, DeltaOptions o) =>
    NoticeTalk.Card(id, insights, desks, LocalToday(o)) is not { } notice ? Results.NotFound()
        : Results.Ok(new { notice, messages = NoticeMessages(thread, NoticeTalk.Key(id)) }));

api.MapGet("/notices/{gid}/talk", (string gid, Insights insights, Specialists desks, ThreadStore thread, DeltaOptions o,
    Delta.Agent.Picture.InsightsView view, Delta.Agent.Compartments.Owners owners) =>
    !Delta.Agent.Picture.ItemId.TryParse(Uri.UnescapeDataString(gid), out var id)
        || NoticeTalk.Card(id, view, insights, desks, LocalToday(o), owners.Self) is not { } notice
        ? Results.NotFound()
        : Results.Ok(new { notice, messages = NoticeMessages(thread, NoticeTalk.Key(id, owners.Self)) }));

// A question, answered as it's written (server-sent events). It's a turn of Delta's own (Turns): the connection only
// listens, so one that drops picks up at /turns/{id}/events, and the answer is written either way.
api.MapPost("/ask/stream", async (AskRequest request, Turns turns, Insights insights, Specialists desks, HttpContext http,
    Delta.Agent.Picture.InsightsView view, Delta.Agent.Compartments.Owners owners, CancellationToken ct) =>
{
    if (await AskedAsync(request, http, "app") is not { } asked)
    {
        http.Response.StatusCode = 400;
        return;
    }
    // About a notice: its own chat (a side thread), never the main one.
    SideThread? side = null;
    if (request.Notice is { } noticeId && (side = NoticeTalk.Thread(noticeId, insights, desks)) is null
        || request.NoticeGid is { } noticeGid && (!Delta.Agent.Picture.ItemId.TryParse(noticeGid, out var gid)
            || (side = NoticeTalk.Thread(gid, view, insights, desks, owners.Self)) is null))
    {
        http.Response.StatusCode = 404;
        return;
    }
    await TurnStream.WriteAsync(http, turns, turns.Start(asked with { Side = side }), 0, ct);
});

// A turn from where the client was (after=the last event it has): what it missed, then what comes. Ended long ago, the answer whole.
api.MapGet("/turns/{id:long}/events", async (long id, long? after, Turns turns, HttpContext http, CancellationToken ct) =>
{
    if (!turns.Exists(id))
    {
        http.Response.StatusCode = 404;
        return;
    }
    await TurnStream.WriteAsync(http, turns, id, Math.Max(0, after ?? 0), ct);
});

// The Stop button: the only thing that ends an answer early.
api.MapPost("/turns/{id:long}/stop", (long id, Turns turns) =>
    turns.Exists(id) ? Results.Ok(new { stopped = turns.Stop(id) }) : Results.NotFound());

api.MapPost("/ask", async (AskRequest request, Turns turns, HttpContext http, CancellationToken ct) =>
{
    if (await AskedAsync(request, http, "api") is not { } asked)
    {
        return Results.BadRequest(new { error = "text is required" });
    }
    var turn = turns.Start(asked);
    TurnEvent? last = null;
    await foreach (var e in turns.FollowAsync(turn, 0, ct))
    {
        last = e;
    }
    var data = System.Text.Json.Nodes.JsonNode.Parse(last!.Data)!.AsObject();
    data["turn"] = turn;
    data["who"] = asked.Who == Who.Owner ? "owner" : "guest";  // a shared device shows whose answers it's giving
    if (last.Kind == "error")
    {
        return Results.Json(data, statusCode: 500);
    }
    data["conversationId"] = data["topicId"]!.ToString();
    return Results.Ok(data);
});

// What you said to a device of your own (the desktop app), as words: the recording is the body. It's read and deleted, not
// kept, and it isn't a question yet: the device shows the words and asks them. "ready" loads the model while you're talking.
api.MapPost("/hear/ready", (Ears ears) =>
{
    ears.WakeUp();
    return Results.Ok(new { available = ears.Available });
});
api.MapPost("/hear", async (HttpRequest request, Ears ears, CancellationToken ct) =>
{
    if (request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
    {
        limit.MaxRequestBodySize = Ears.MaxBytes;  // also when the length isn't said beforehand
    }
    if (request.ContentLength is 0 or > Ears.MaxBytes)
    {
        return Results.BadRequest(new { error = "That recording is empty or too long." });
    }
    try
    {
        return Results.Ok(new { text = await ears.HearAsync(request.Body, ct) });
    }
    catch (InvalidOperationException ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
});

// A page of the thread (oldest first) with the topics it touches, for the app; and the questions without an answer:
// still being answered (follow them at /turns/{id}/events), or cut off in the last half hour.
api.MapGet("/thread", (long? before, int? limit, ThreadStore thread, DeltaOptions o) =>
{
    var messages = thread.Page(before, Math.Clamp(limit ?? 50, 1, 200));
    var topics = thread.TopicsByIds(messages.Select(m => m.TopicId));
    return Results.Ok(new
    {
        messages = messages.Select(m => new
        {
            id = m.Id, time = m.Time, topicId = m.TopicId, role = m.Role, text = m.Text, tools = m.Tools, source = m.Source,
            cards = m.Cards.Length > 0 ? System.Text.Json.Nodes.JsonNode.Parse(m.Cards) : new System.Text.Json.Nodes.JsonArray(),
        }),
        topics = topics.Select(t => new { id = t.Id, started = t.Started, ended = t.Ended, title = t.Title, summary = t.Summary }),
        turns = before is null
            ? thread.OpenTurns(DateTimeOffset.Now.AddMinutes(-30)).Select(t => new { id = t.Id, created = t.Created, text = t.Text, status = t.Status, error = t.Error })
            : [],
        name = o.You.Name,
        topicIdleHours = o.TopicIdleHours,
    });
});

// "New topic" button: package the open topic now.
api.MapPost("/topic/new", async (DeltaAgent agent, CancellationToken ct) =>
{
    await agent.NewTopicAsync(ct);
    return Results.Ok(new { ok = true });
});

// The model Delta thinks with: list (Claude + installed Ollama models) and switch.
api.MapGet("/models", async (ModelSelection models, CancellationToken ct) =>
    Results.Ok(new { current = models.Current, models = await models.AvailableAsync(ct) }));

api.MapPost("/model", async (ModelRequest request, ModelSelection models, ILogger<ModelSelection> log, CancellationToken ct) =>
{
    var choice = await models.SetAsync(request.Provider, request.Model, ct);
    if (choice is null)
    {
        return Results.BadRequest(new { error = $"Unknown model {request.Provider}/{request.Model}" });
    }
    log.LogInformation("Model switched to {Provider}/{Model}.", choice.Provider, choice.Model);
    return Results.Ok(new { current = choice });
});

// Token usage per job (chat, email triage, texts, briefs...) and model, per day. Local (Ollama) rows cost no
// credit and never count toward a budget; they're there to compare volume and speed.
api.MapGet("/usage", (int? days, Store store, Quarantine quarantine, Delta.Agent.Picture.Others others) =>
{
    var rows = store.JobUsageSince(Math.Clamp(days ?? 7, 1, 90));
    return Results.Ok(new
    {
        backgroundPaused = quarantine.OverBudget,
        // Each workspace's day, as its health record says (its own model account, its own budget).
        workspaces = others.Health().Select(h => new
        {
            name = h.Workspace,
            tokensToday = ((long?)h.Health["kTokensToday"] ?? 0) * 1000,
            budget = ((long?)h.Health["kBudget"] ?? 0) * 1000,
            overBudget = (bool?)h.Health["overBudget"] == true,
        }),
        days = rows.GroupBy(r => r.Day).Select(g => new
        {
            day = g.Key,
            jobs = g.Select(r => new
            {
                r.Job, r.Model, r.Requests, r.InputTokens, r.OutputTokens, r.CacheReadTokens, r.CacheWriteTokens,
                // What the budget counts (cache reads at a tenth); 0 for local models.
                budgetTokens = r.Engine == ModelEngine.Claude ? r.Counted : 0,
                avgMs = r.Requests > 0 ? r.ElapsedMs / r.Requests : 0,
            }),
        }),
    });
});

// The Usage page: every model call Delta and each workspace made from one day through another, by hour, day or month.
api.MapGet("/usage/report", (string? from, string? to, string? by, Store store, Delta.Agent.Picture.Others others, DeltaOptions options) =>
{
    var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.Now, TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone)).DateTime);
    return UsageReport.Ask(from, to, by, today, out var problem) is { } asked
        ? Results.Ok(UsageReport.Make(asked, today, store.Usage(asked.From, asked.To), others.Usage(asked.From, asked.To),
            others.Health().Select(h => h.Workspace), others.UsageFrom()))
        : Results.BadRequest(new { error = problem });
});

// ---- Settings → Delta: budgets, the caps and quiet hours, the embedding model, checks across workspaces, attention ----

api.MapGet("/delta/settings", (DeltaSettings settings) => Results.Ok(settings.Current()));
api.MapPut("/delta/settings", (System.Text.Json.Nodes.JsonObject change, DeltaSettings settings, WorkspaceHub hub, DeltaOptions options) =>
    // The house has to be somewhere Delta can read: shopping and the lights would have nowhere to go.
    change["houseWorkspace"] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var house) && house.Length > 0
        && house != options.DefaultWorkspace && !hub.Linked().Any(l => l.Name == house && l.Open)
        ? Results.BadRequest(new { error = $"{SettingsCheck.Title(house)} isn't an Open workspace of yours." })
    : settings.Change(change) is { } problem ? Results.BadRequest(new { error = problem }) : Results.Ok(settings.Current()));

// Lists that moved to another workspace (the page that moved the home says so): asking for one goes there from now on, not
// only once a phone has fetched its lists again.
api.MapPost("/delta/lists/moved", (ListsMoved moved, ListPlaces places, WorkspaceHub hub) =>
{
    if (moved.Lists is null || !hub.Linked().Any(l => l.Name == moved.To && l.Open))
    {
        return Results.BadRequest(new { error = "Which lists, and which Open workspace." });
    }
    places.Remember(moved.Lists.Where(l => WorkspaceHub.NamePattern().IsMatch(l)).Distinct().ToDictionary(l => l, l => ((string?)moved.To, l)));
    return Results.NoContent();
});

// ---- Notebook: what Delta knows ("About you" facts) and remembers (topics) ----

api.MapGet("/notebook", (string? q, ThreadStore thread, DeltaOptions own, Delta.Agent.Picture.HouseFactsView house) =>
{
    var topics = string.IsNullOrWhiteSpace(q) ? thread.RecentTopics(100) : thread.SearchTopics(q, 50);
    return Results.Ok(new
    {
        profile = thread.ProfileFacts(), topics,
        // The house's, as Delta last heard them; changed at /house-facts, which its workspace serves.
        house = own.HasHouse ? new { workspace = own.House, facts = house.All() } : null,
    });
});

// Facts about the user they picked to be the house's instead, for everyone it's shared with.
api.MapPost("/delta/house-facts/move", async (Delta.Agent.Picture.HouseFactsPicked picked, Delta.Agent.Picture.HouseFactsView house, ThreadStore thread, EngineForward forward,
    CancellationToken ct) => Results.Ok(await house.MoveAsync(picked.Ids ?? [], thread, forward, ct)));

// ---- Contacts (uploaded by the phone app from Android's contacts) ----

// ---- Email triage (IMAP) ----

// ---- Proactive: briefs pushed through the HA companion app ----

// The Delta app's background service long-polls this for notifications (after = last id it showed;
// a first call with after=-1 just returns the current last id). Waits up to 50 s for something new.
api.MapGet("/events", async (long? after, Outbox outbox, PhoneCommands commands, CancellationToken ct) =>
{
    commands.Polled();  // the app is listening: phone actions can go to it
    var (items, lastId) = await outbox.WaitAsync(after ?? -1, TimeSpan.FromSeconds(50), ct);
    commands.Polled();
    return Results.Ok(new { items, lastId });
});

// The phone app's answer to a command (an alarm set, a setting changed): what it did, or why it couldn't.
api.MapPost("/commands/{id:long}", (long id, CommandAnswer answer, PhoneCommands commands) =>
    Results.Ok(new { waiting = commands.Answer(id, answer.Ok, answer.Text) }));

// Generate a brief now (kind=morning|evening); push=true also sends the notification.
// When the morning brief and evening wrap-up go out (24-hour "HH:mm"), set from the app's settings.
api.MapGet("/briefs/times", (Proactive proactive) =>
{
    var (morning, evening) = proactive.BriefTimes();
    return Results.Ok(new { morning = morning.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture), evening = evening.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture) });
});
api.MapPost("/briefs/times", (BriefTimesRequest request, Proactive proactive) =>
{
    if ((request.Morning is { } m && !proactive.SetBriefTime(BriefKind.Morning, m)) || (request.Evening is { } e && !proactive.SetBriefTime(BriefKind.Evening, e)))
    {
        return Results.BadRequest(new { error = "Times are 24-hour HH:mm." });
    }
    var (morning, evening) = proactive.BriefTimes();
    return Results.Ok(new { morning = morning.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture), evening = evening.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture) });
});

// chat=false: written for Today only (not pushed, not added to the conversation), e.g. to try a change.
api.MapPost("/brief", async (string? kind, bool? push, bool? chat, Proactive proactive, CancellationToken ct) =>
    Results.Ok(new { text = await proactive.BriefAsync(EnumText.Parse<BriefKind>(kind) ?? BriefKind.Morning, push == true, ct, chat != false) }));

// ---- Texts and voicemail (read by the phone app from notifications) ----

// The app's Today screen in one call.
api.MapGet("/today", async (double? lat, double? lon, string? place, TodaySummary today, CancellationToken ct) =>
    Results.Ok(await today.BuildAsync(ct, lat, lon, place)));

// The phone's location (sent by the app's background service as you move): weather where you are, and more.
api.MapPost("/location", (LocationReport report, Weather weather) =>
{
    weather.PhoneAt(report.Lat, report.Lon, report.Place);
    return Results.Ok(new { ok = true });
});

// The map on a travel card (its data.map, as the card has it): Google's picture, made now and never kept, or why there's none.
api.MapPost("/route-map", async (System.Text.Json.Nodes.JsonObject map, LiveRoutes routes, HttpContext http, CancellationToken ct) =>
{
    var (image, note) = await routes.MapAsync(map, ct);
    http.Response.Headers.CacheControl = "no-store";
    return Results.Ok(new { image, note });
});

// Everything you're doing over the next days, by day: calendar, appointments and plans from any source, trip bookings.
api.MapGet("/schedule", async (int? days, int? items, ScheduleView schedule, CancellationToken ct) =>
    Results.Ok(await schedule.DaysAsync(Math.Clamp(days ?? 14, 1, 366), Math.Clamp(items ?? 15, 0, 200), ct)));

// ---- Trips (bookings from confirmation emails) ----

// The Trips tab: upcoming trips (weather there, the top heads-up, bookings) and standalone plans.
api.MapGet("/trips", async (TripPlanner planner, CancellationToken ct) => Results.Ok(await planner.ListAsync(ct)));

// A trip's page: Delta's take, weather by day, the schedule with travel between things, when to leave.
api.MapGet("/trips/{key}", async (string key, TripPlanner planner, CancellationToken ct) =>
    await planner.TripAsync(key, ct) is { } trip ? Results.Ok(trip) : Results.NotFound());

// A booking's page: details, how far it is from the rest of the trip, a flight's status and live position.
// {key}: Delta's own booking's number, or another workspace's global id (hgc:booking:3).
api.MapGet("/bookings/{key}", async (string key, TripPlanner planner, CancellationToken ct) =>
    await planner.BookingAsync(key, ct) is { } booking ? Results.Ok(booking) : Results.NotFound());

// Another workspace's booking in the editor: an Open one's fields from Delta's picture (a Sealed one's can't be edited here).
api.MapGet("/bookings/{gid}/edit", (string gid, Delta.Agent.Picture.Others others) =>
    (others.Theirs(gid) ?? others.Bookings(DateTimeOffset.Now.AddYears(-1)).FirstOrDefault(b => b.Gid == gid && b.Source != BookingSource.Workspace)) is { } b
        ? Results.Ok(new
        {
            id = (long?)null, key = b.Key, gid = b.Gid, b.Kind, b.Status, b.Provider, b.Title, b.Confirmation, b.FlightNumber, b.FromPlace, b.ToPlace, b.Address,
            b.Details, b.Source, start = b.Start?.ToString() ?? "", end = b.End?.ToString() ?? "", yours = Array.Empty<string>(),
            whose = b.Theirs?.Name, mayChange = b.Theirs is not { MayChange: false },  // someone else's at home
            kinds = BookingKinds.Names(), statuses = Itineraries.EditableStatuses.Select(s => s.Name()),
        })
        : Results.NotFound());

// Another workspace's booking changed or taken off: a command to that workspace, which applies it as Delta does its own.
// One that someone else at home shares: their Delta makes the change, if they let the user.
api.MapPut("/bookings/{gid}", async (string gid, BookingEdit edit, Delta.Agent.Picture.IItemCommands commands, Delta.Agent.Picture.TripShares trips, CancellationToken ct) =>
    EngineApi.BookingProblem(edit, adding: false) is { } problem ? Results.BadRequest(new { error = problem })
        : await trips.ChangeTheirsAsync(gid, "change", edit, ct) is { } theirs ? theirs.Length == 0 ? Results.Ok(new { ok = true, queued = true }) : Results.BadRequest(new { error = theirs })
        : BookingCommand(commands, gid, "edit", System.Text.Json.JsonSerializer.SerializeToNode(edit, System.Text.Json.JsonSerializerOptions.Web) as System.Text.Json.Nodes.JsonObject));

api.MapDelete("/bookings/{gid}", async (string gid, Delta.Agent.Picture.IItemCommands commands, Delta.Agent.Picture.TripShares trips, CancellationToken ct) =>
    await trips.ChangeTheirsAsync(gid, "remove", null, ct) is { } theirs ? theirs.Length == 0 ? Results.Ok(new { ok = true, queued = true }) : Results.BadRequest(new { error = theirs })
        : BookingCommand(commands, gid, "remove", null));

// ---- Message bridges (DeltaBridge service: Google Messages + Messenger) ----

// When you'd leave for upcoming timed bookings, from where you are now, and how (preview; no notifications).
api.MapGet("/leave", async (int? days, double? lat, double? lon, Proactive proactive, CancellationToken ct) =>
    Results.Ok(await proactive.LeavePreviewAsync(Math.Clamp(days ?? 2, 1, 90), lat is { } la && lon is { } lo ? new GeoPoint(la, lo) : null, ct)));

// ---- Acting on what Delta shows: a notification's buttons and the evening review (Triage.cs) ----

// Done, later (until: local "YYYY-MM-DD HH:MM"), notAThing, or drop (a "next time I talk to" reminder), on a subject
// ("loop:450", "insight:12", several joined with commas). event: the notification's outbox id, when it came from one.
// claim, on "body:…": it's you at that shared device (Bodies). The action however it's written (a notification shown
// before its buttons were camel case says "not_a_thing").
api.MapPost("/act", (ActRequest request, Triage triage, Bodies bodies) =>
    EnumText.Camel(request.Action ?? "") is var action && action == Bodies.ClaimAction
        ? bodies.ClaimSubject(request.Subject) ? Results.Ok(new { ok = true }) : Results.NotFound()
    : action is not (Triage.Done or Triage.LaterAction or Triage.NotAThing or Triage.Drop)
        ? Results.BadRequest(new { error = "action must be done, later (with until), notAThing or drop" })
        : triage.Act(request.Subject ?? "", action, request.Until, request.Event, request.Via ?? "app")
            ? Results.Ok(new { ok = true }) : Results.NotFound());

// The evening review: what's open that's worth a look, each with its buttons, and the evening's line.
api.MapGet("/review", (Triage triage, Proactive proactive, DeltaTools tools) =>
{
    var today = tools.LocalNow().Date;
    return Results.Ok(new { blurb = proactive.LatestBrief(today) is { Kind: BriefKind.Evening } brief ? brief.Blurb : "", items = triage.Review(today) });
});

// ---- Location: stores near the phone become geofences; arriving at one may nudge ----

// The phone sends its position; gets the nearest stores to watch and a radius to re-ask after leaving.
// loading=true: this area is still being fetched from OpenStreetMap; ask again in a few minutes.
api.MapGet("/places/fences", (double lat, double lon, Places places, Weather weather) =>
{
    weather.PhoneAt(lat, lon, null);
    var (nearest, refresh, loading) = places.Nearest(lat, lon, 95);
    return Results.Ok(new { fences = nearest, refreshMeters = (int)refresh, loading });
});

// The phone lingered at a store's geofence. dry=true returns what it would say without notifying.
api.MapPost("/places/{id:long}/arrive", async (long id, bool? dry, Places places, Proactive proactive, CancellationToken ct) =>
{
    if (places.Get(id) is not { } place)
    {
        return Results.NotFound();
    }
    var (sent, text) = await proactive.ArrivedAsync(place, dry == true, ct);
    return Results.Ok(new { place = place.Name, place.Kind, sent, text });
});

// ---- Open loops (things the user owes / is waiting on), from every source ----

// For the app's Open loops screen: items plus a link to where each came from (the email, the conversation...).
// Each loop with its origins: where it came from (one source, or several merged into one task, LoopMerge), each with its link.
// Every workspace's loops, each with its global id (gid) for the actions (POST /api/items/{gid}/{verb}).
api.MapGet("/loops", (string? direction, bool? all, Delta.Agent.Picture.LoopsView view) =>
    Results.Ok(view.List(EnumText.Parse<Delta.Agent.LoopDirection>(direction), includeClosed: all == true)));

// Something the user did to any item, by its global id ({owner}:{kind}:{id}), from the website or the phone: applied by the
// workspace that owns it (at once for Delta's own engine's items; on the workspace's next poll for the others).
// Body: the verb's arguments ({"status":"done"}, {"until":"2026-12-20"}, {"action":"dismiss"}...).
api.MapPost("/items/{gid}/{verb}", async (string gid, string verb, HttpRequest http, Delta.Agent.Picture.WorkspaceCommands commands,
    Delta.Agent.Picture.LoopGroups groups, Delta.Agent.Picture.DeliveryShares deliveries, CancellationToken ct) =>
{
    if (!Delta.Agent.Picture.ItemId.TryParse(Uri.UnescapeDataString(gid), out var target))
    {
        return Results.BadRequest(new { error = "Give an item's global id: owner:kind:id." });
    }
    // Separating a loop from a group across workspaces is Delta's own: the group lives here, each loop stays in its workspace.
    if (verb == "separate" && target.Kind == Delta.Agent.Picture.RecordKinds.Loop && groups.Separate(target.ToString()))
    {
        return Results.Ok(new { ok = true, queued = false, id = target.ToString() });
    }
    // A package someone else at home shares: their Delta marks it.
    if (verb == "picked-up" && await deliveries.GotTheirsAsync(target, ct) is { } theirs)
    {
        return theirs.Length == 0 ? Results.Ok(new { ok = true, queued = false, id = target.ToString() }) : Results.BadRequest(new { error = theirs });
    }
    var args = http.ContentLength is > 0 ? await System.Text.Json.Nodes.JsonNode.ParseAsync(http.Body, cancellationToken: ct) as System.Text.Json.Nodes.JsonObject : null;
    var (result, queued) = commands.Send(Delta.Agent.Picture.ItemCommand.New(target, verb, args));
    return result.Ok ? Results.Ok(new { ok = true, queued, id = target.ToString() })
        : result.Missing ? Results.NotFound(new { error = result.Error })
        : Results.BadRequest(new { error = result.Error });
});

// Sharing a to-do or note that's the user's own with the house, and taking it back.
Delta.Agent.Picture.Shares.Map(api);

// The user's accounts, and their budget, shared with the house.
Delta.Agent.Picture.MoneyShares.Map(api);

// The user's own calendars, shared at home one by one.
Delta.Agent.Picture.CalendarShares.Map(api);

// The user's own trips and plans, shared at home one by one.
Delta.Agent.Picture.TripShares.Map(api);

// The user's own packages, shared at home all together or one by one.
Delta.Agent.Picture.DeliveryShares.Map(api);

// People in the user's own contacts, shared at home one by one.
Delta.Agent.Picture.PersonShares.Map(api);

// The user's own goals shared at home, and the milestones they change of the others'.
Delta.Agent.Picture.GoalShares.Map(api);

// Hiding a delivery or a plan at home from someone else there.
Delta.Agent.Picture.Hides.Map(api);

// Loops Delta closed as not the user's (after a correction, or the email recheck), for the user to look over:
// keep closed (POST status notMine, reason confirm) or reopen (status open, reason reopened).
// Every workspace's (another workspace's by its gid; confirming or reopening one goes to it as a status).
api.MapGet("/loops/closed-by-delta", (Delta.Agent.Picture.LoopsView view) => Results.Ok(view.DeltaClosures()));

// ---- Learning: feedback and corrections ----

// ---- The watchtower: what Delta noticed across sources ----

// What to look at, best first (urgent, then by how useful the user finds each kind). ?kinds=money,budget for some kinds only.
// Every workspace's (an Open one's; each with its gid, another workspace's without an id).
api.MapGet("/insights", (string? kinds, Delta.Agent.Picture.InsightsView view, Delta.Agent.Picture.IPendingCommands commands, Specialists desks) =>
{
    var only = kinds?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(EnumText.Parse<InsightKind>).OfType<InsightKind>().ToHashSet();
    var deskKinds = desks.All().Select(d => d.Kind).ToHashSet();
    var pending = commands.Pending();
    return Results.Ok(view.Active().Where(x => only is null || only.Contains(x.Insight.Kind))
        .Select(x => view.Row(x, deskKinds.Contains, pending)));  // correctable: a specialist's finding takes corrections
});

// Run the checks now (instead of waiting for the next pass): what's new.
api.MapPost("/insights/run", async (Watchtower watchtower, CancellationToken ct) =>
    Results.Ok((await watchtower.RunAsync(ct)).Select(i => new { i.Id, i.Insight.Kind, i.Insight.Severity, i.Insight.Title, i.Insight.Detail })));

// The daily "what did I miss" review now (Claude credit): the review desk (specialists/review.md). ?digest=true only shows
// what it would read.
api.MapPost("/insights/review", async (bool? digest, Watchtower watchtower, Specialists desks, CancellationToken ct) =>
    digest == true
        ? Results.Text(await watchtower.DigestAsync(TimeZoneInfo.ConvertTime(DateTimeOffset.Now, TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone)), ct))
        : desks.Find("review") is { } review
            ? Results.Ok((await desks.RunAsync(review, ct)).Select(i => new { i.Key, i.Severity, i.Title, i.Detail }))
            : Results.NotFound(new { error = "No review desk (specialists/review.md)." }));

// ---- Patterns: what the user does regularly ----

// The outcome log (newest first), e.g. ?kind=notification.
api.MapGet("/feedback", (int? days, string? kind, Feedback feedback) =>
    kind is not null && EnumText.Parse<FeedbackKind>(kind) is null
        ? Results.BadRequest(new { error = $"kind is one of {string.Join(", ", Enum.GetValues<FeedbackKind>().Select(k => k.Name()))}" })
        : Results.Ok(feedback.List(Math.Clamp(days ?? 30, 1, 365), EnumText.Parse<FeedbackKind>(kind))));

// A reaction from a client without the sync journal (the website).
api.MapPost("/feedback", (FeedbackRequest request, Feedback feedback) =>
{
    if (EnumText.Parse<FeedbackKind>(request.Kind) is not { } kind || !Feedback.ClientKinds.Contains(kind) || string.IsNullOrWhiteSpace(request.Subject)
        || EnumText.Parse<FeedbackSignal>(request.Signal) is not { } signal || !Feedback.ClientSignals.Contains(signal))
    {
        return Results.BadRequest(new { error = "kind notification|chat, a subject, and signal opened|dismissed|replied|thumbsUp|thumbsDown" });
    }
    feedback.Record(kind, request.Subject.Trim(), signal, request.Detail, "web");
    return Results.Ok(new { ok = true });
});

// ---- Notes: what the user saves to keep (Captures.cs): meetings, conversations, notes, documents, photos ----------------------

// What would be pulled into context for a question (debugging retrieval).
api.MapGet("/notebook/relevant", async (string q, MemoryIndex index, DeltaOptions o, CancellationToken ct) =>
{
    var found = await index.FindAsync(q, 5, 3, [], o.MemoryMinScore, ct);
    return Results.Ok(new
    {
        facts = found.Facts.Select(f => new { f.Fact.Id, f.Fact.Text, score = Math.Round(f.Score, 3) }),
        topics = found.Topics.Select(t => new { t.Topic.Id, t.Topic.Title, score = Math.Round(t.Score, 3) }),
    });
});

api.MapPost("/profile", (FactRequest request, ThreadStore thread) =>
    string.IsNullOrWhiteSpace(request.Text)
        ? Results.BadRequest(new { error = "text is required" })
        : Results.Ok(thread.AddProfileFact(request.Text.Trim(), topicId: request.TopicId)));

api.MapPut("/profile/{id:long}", (long id, FactRequest request, ThreadStore thread) =>
    string.IsNullOrWhiteSpace(request.Text) ? Results.BadRequest(new { error = "text is required" })
    : thread.UpdateProfileFact(id, request.Text.Trim()) ? Results.Ok(new { ok = true }) : Results.NotFound());

api.MapPost("/profile/{id:long}/pin", (long id, PinRequest request, ThreadStore thread) =>
    thread.SetFactPinned(id, request.Pinned) ? Results.Ok(new { ok = true }) : Results.NotFound());

// Deleting a fact Delta suggested (and the user kept) also tells Delta not to suggest it again.
api.MapDelete("/profile/{id:long}", (long id, ThreadStore thread, Suggestions suggestions) =>
{
    var kept = thread.ProfileFacts().FirstOrDefault(f => f.Id == id)?.SuggestionId;
    if (!thread.DeleteProfileFact(id))
    {
        return Results.NotFound();
    }
    if (kept is { } suggestion)
    {
        suggestions.Removed(suggestion, "web");
    }
    return Results.Ok(new { ok = true });
});

// ---- Learning: what Delta proposes to keep (Suggested), and the lessons kept (How I work) ----

// Waiting for the user, newest first, plus recent auto-kept facts (undoable) and when Delta last reflected.
api.MapGet("/suggestions", (Suggestions suggestions, Delta.Agent.Picture.PictureStore picture, WorkspaceHub hub) => Results.Ok(new
{
    // A desk's brief waits on its desk (GET /delta/specialists).
    pending = suggestions.Pending().Where(s => !s.IsSpecialistBrief),
    autoKept = suggestions.AutoKeptSince(DateTimeOffset.Now.AddDays(-7)),
    lastRun = suggestions.LastRun() is { } r ? new { r.Time, r.Proposed, r.Note } : null,
    // What each workspace's own reflection proposes: in plain from an Open one, a sealed card from a Sealed one.
    elsewhere = Delta.Agent.Picture.WorkspaceSuggestions.Pending(picture, hub.Links().Select(l => l.Name)),
}));

// Undo a suggestion Delta auto-kept from your own chat/actions (removes the fact and remembers not to propose it again).
api.MapPost("/suggestions/{id:long}/undo", (long id, Suggestions suggestions) =>
    suggestions.UndoAutoKept(id, "web") ? Results.Ok(new { ok = true }) : Results.NotFound());

// Restore a superseded About-you fact (a desk's note: DesksApi.cs).
api.MapPost("/profile/{id:long}/restore", (long id, ThreadStore thread) =>
    thread.RestoreProfileFact(id) ? Results.Ok(new { ok = true }) : Results.NotFound());

// How hard Delta thinks about what, and the words it knows tools by (LearningApi.cs).
LearningApi.MapRouting(api);

// ---- Phase 4: Hub-scoped Living State of Life, Goals & Desktop Focus Presence ----
// (Engine-scoped Actions, Playbooks, Outbox, Calendar Blocks & Wellness/Health Ingest live in EngineApi.Map so Hub forwards them to Open workspaces.)

// Life profile and goals: GoalsApi.cs.
GoalsApi.Map(api);

// Finding any workspace's item by its words, for links (a goal's): Picture/ItemSearch.cs.
Delta.Agent.Picture.ItemSearch.Map(api);

// Whether you're free at your PC, as Delta for Windows says (never window titles or screen contents).
DesktopPresence.Map(api);

// A workspace's suggestion kept there, and in Delta's own too (How I work, or About you) so it reaches every workspace that
// may receive it. The text is the user's (a device opened a Sealed one's card): Delta never reads it from the workspace.
api.MapPost("/suggestions/share", (SharedSuggestion share, Delta.Agent.Picture.WorkspaceCommands commands, Delta.Agent.Picture.PictureStore picture,
    Suggestions suggestions, ThreadStore thread, YouStore you) =>
    Delta.Agent.Picture.WorkspaceSuggestions.Share(share.Gid, share.Text, picture, commands, suggestions, thread, you) switch
    {
        { Missing: true } r => Results.NotFound(new { error = r.Error }),
        { Error: { } error } => Results.BadRequest(new { error }),
        var r => Results.Ok(new { ok = true, queued = r.Queued, kept = r.Kept }),
    });

// Keep (optionally in the user's own words) or turn down one suggestion.
api.MapPost("/suggestions/{id:long}", (long id, SuggestionAnswer answer, Suggestions suggestions) =>
{
    if (answer.Keeps is not { } keep)
    {
        return Results.BadRequest(new { error = SuggestionAnswer.Error });
    }
    var (found, result, error) = suggestions.Decide(id, keep, answer.Text, answer.Detail, "web");
    return !found ? Results.NotFound() : error is not null ? Results.BadRequest(new { error }) : Results.Ok(new { ok = true, kept = result });
});

// Reflect now (normally nightly); force runs it even with nothing new.
api.MapPost("/suggestions/reflect", async (bool? force, Reflection reflection, CancellationToken ct) =>
{
    try
    {
        var result = await reflection.RunAsync(force ?? true, ct);
        return Results.Ok(new { proposed = result.Proposed, duplicates = result.Duplicates, result.Note });
    }
    catch (BackgroundPausedException ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
});

// What the reflection reads (debugging), since a number of days ago.
api.MapGet("/suggestions/digest", async (int? days, Reflection reflection, DeltaOptions o, CancellationToken ct) =>
{
    var now = TimeZoneInfo.ConvertTime(DateTimeOffset.Now, TimeZoneInfo.FindSystemTimeZoneById(o.You.TimeZone));
    return Results.Text((await reflection.DigestAsync(now.AddDays(-Math.Clamp(days ?? 7, 1, 365)), now, ct)).Text);
});

api.MapGet("/lessons", (Suggestions suggestions) => Results.Ok(suggestions.Lessons()));

// ---- Self-tuning: the settings Delta may change about itself, what it changed, and what it measured ----

api.MapGet("/tuning", (Tuning tuning) => Results.Ok(new
{
    settings = tuning.Settings().Select(s => new
    {
        s.Key, s.Name, s.Value, s.Shown,
        last = s.Last is { } c ? new { c.At, c.By, c.Action, c.Why, was = tuning.Get(s.Key)!.Describe(c.Previous) } : null,
        canUndo = s.Last is { Action: TuningAction.Set },
    }),
    trials = tuning.Trials(max: 20).Where(t => t.Key != Tuning.Run).Select(t => new { t.At, t.Key, name = tuning.Get(t.Key)?.Name, t.Outcome, t.Detail }),
    lastRun = tuning.Trials(Tuning.Run, 1).FirstOrDefault() is { } r ? new { r.At, r.Detail } : null,
}));

// Put a setting back to what it was before its last change (Delta won't make that change again for a while).
api.MapPost("/tuning/{key}/undo", (string key, Tuning tuning) =>
    tuning.Get(key) is null ? Results.NotFound() : tuning.Undo(key, "web") ? Results.Ok(new { ok = true, value = tuning.Value(key) })
        : Results.BadRequest(new { error = "nothing to undo" }));

// One self-tuning pass now (normally nightly); rules=true drafts and measures item-spotting rules even if it isn't time.
api.MapPost("/tuning/run", async (bool? rules, SelfTuning selfTuning, CancellationToken ct) =>
{
    try
    {
        return Results.Ok(await selfTuning.RunAsync(rules ?? false, ct));
    }
    catch (BackgroundPausedException ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
});

api.MapPost("/lessons", (LessonRequest request, Suggestions suggestions) =>
    Quarantine.Clip(request.Text, 300) is { Length: > 0 } text ? Results.Ok(suggestions.AddLesson(text))
        : Results.BadRequest(new { error = "text is required" }));

api.MapPut("/lessons/{id:long}", (long id, LessonRequest request, Suggestions suggestions) =>
    Quarantine.Clip(request.Text, 300) is not { Length: > 0 } text ? Results.BadRequest(new { error = "text is required" })
    : suggestions.UpdateLesson(id, text) ? Results.Ok(new { ok = true }) : Results.NotFound());

api.MapDelete("/lessons/{id:long}", (long id, Suggestions suggestions) =>
    suggestions.DeleteLesson(id, "web") ? Results.Ok(new { ok = true }) : Results.NotFound());

// ---- Packages and the post office ----

// Packages on the way, waiting at the post office, or delivered in the last few days (as cards), and today's mail.
api.MapGet("/packages", (int? days, Packages packages, Delta.Agent.Picture.PackagesView view, Delta.Agent.Picture.IPendingCommands commands, DeltaOptions o) =>
{
    var now = TimeZoneInfo.ConvertTime(DateTimeOffset.Now, TimeZoneInfo.FindSystemTimeZoneById(o.You.TimeZone));
    var today = DateOnly.FromDateTime(now.Date);
    var (pending, seen) = (commands.Pending(), view.Seen());
    return Results.Ok(new
    {
        // Whether there's anyone at home to share the user's own with.
        sharing = view.Shares,
        // Every workspace's (each with its gid; another workspace's has no id).
        packages = view.Current(now, Math.Clamp(days ?? 3, 0, 30)).Select(x => view.Card(x, today, pending, seen)),
        mail = packages.Mail(Math.Clamp(days ?? 3, 0, 14)).Select(m => new { m.Id, m.Day, m.From, m.Kind, m.Important, m.Summary }),
        postOffice = new { name = o.You.PostOfficeName, address = o.You.PostOffice?.Address?.ToString() ?? "" },
    });
});

// Another workspace's package, by its global id: the card (its history stays in that workspace).
api.MapGet("/packages/{gid}", (string gid, Delta.Agent.Picture.PackagesView view, DeltaOptions o) =>
{
    if (!Delta.Agent.Picture.ItemId.TryParse(gid, out var id) || view.Other(id) is not { } x)
    {
        return Results.NotFound();
    }
    var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.Now, TimeZoneInfo.FindSystemTimeZoneById(o.You.TimeZone)).Date);
    return Results.Ok(new
    {
        card = view.Card(x, today), x.Package.OrderRef, x.Package.HeldSince, x.Package.Location,
        events = Array.Empty<object>(),
        postOffice = new { name = o.You.PostOfficeName, address = o.You.PostOffice?.Address?.ToString() ?? "" },
    });
});

// ---- The shopping list (Delta's own; see Shopping) ----

// ---- People: what Delta learned about the people the user deals with ----

// Everyone Delta has something on, and the facts waiting for the user's OK.
api.MapGet("/people", (People people, Delta.Agent.Picture.PeopleIndex index, Delta.Agent.Picture.PersonShares shares, Delta.Agent.Picture.Others others) =>
{
    var (own, shared) = (people.Everyone(), shares.Sayer());
    // And the people only the other workspaces have learned something about (their profiles are put together here too).
    var elsewhere = index.Learned().Where(p => !own.Any(o => p.Of.Called(o.Person)));
    return Results.Ok(new
    {
        people = own.Select(p => new { p.Person, p.Facts, p.Pending, p.Now, Last = (DateTimeOffset?)p.Last, Workspaces = (IReadOnlyList<string>?)null, Gid = (string?)null, Seen = (string?)null })
            // Gid: the user's to share at home; Seen: who sees them there.
            .Concat(elsewhere.Select(p => (P: p, Shared: shared(p.Of))).Select(x => new { x.P.Person, x.P.Facts, x.P.Pending, x.P.Now, x.P.Last, Workspaces = (IReadOnlyList<string>?)x.P.Workspaces,
                x.Shared.Gid, x.Shared.Seen })),
        // Whether there's anyone at home to share them with, and the people others there share with the user.
        sharing = shares.With.Count > 0,
        theirs = others.PeopleOfOthers(),
        // Its own engine's, then the other workspaces' (kept or dropped by POST /api/items/{person's gid}/keep-note, {"note": id}).
        pending = people.Pending().Select(n => (object)n).Concat(index.PendingNotes()),
        // The relations waiting for an answer (on the page of the one whose messages said so).
        relations = own.Sum(o => people.RelationsOf(o.Person, includePending: true)
                .Count(r => r.Status == PersonRelationStatus.Pending && r.PersonA.Equals(o.Person, StringComparison.OrdinalIgnoreCase)))
            + index.Everyone().Where(p => !p.Me).Sum(p => p.Records.Sum(Delta.Agent.Picture.PeopleIndex.RelationsWaiting)),
        matches = index.Suggestions().Count,
    });
});

// What the other workspaces know of someone, for their profile from the workspace it's read in (?except=): the profile is that
// workspace's, these are Delta's.
api.MapGet("/people/{name}/elsewhere", (string name, string? except, Delta.Agent.Picture.PeopleIndex index) =>
    Results.Ok(index.Elsewhere(name).Where(w => w.Workspace != except?.Trim().ToLowerInvariant())));

// Where the engine's pages can be read: the website's and the phone's workspace choice (?in=).
api.MapGet("/pages/workspaces", (EngineForward forward) => Results.Ok(forward.Places()));

// People who may be one (the same name in two workspaces, nothing else to join them), for the user to decide.
api.MapGet("/people/matches", (Delta.Agent.Picture.PeopleIndex index) => Results.Ok(index.Suggestions()));

api.MapPost("/people/matches", (PersonMatchAnswer answer, Delta.Agent.Picture.PeopleIndex index) =>
    index.Decide(answer.A ?? "", answer.B ?? "", answer.Same) ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error = "Two people's ids, please." }));

api.MapPut("/memories/{id:long}", (long id, MemoryRequest request, ThreadStore thread) =>
    thread.UpdateTopic(id, request.Title.Trim(), request.Summary.Trim(), Clean(request.Facts), Clean(request.OpenItems))
        ? Results.Ok(new { ok = true })
        : Results.NotFound());

// Forget a topic entirely (memory + its messages). The open topic can't be deleted here.
api.MapDelete("/memories/{id:long}", (long id, ThreadStore thread) =>
    thread.DeleteTopic(id) ? Results.Ok(new { ok = true }) : Results.NotFound());

// Packaged topics (memories), newest first or by search; for the future Notebook screen.
api.MapGet("/memories", (string? q, int? limit, ThreadStore thread) =>
{
    var n = Math.Clamp(limit ?? 20, 1, 100);
    var topics = string.IsNullOrWhiteSpace(q) ? thread.RecentTopics(n) : thread.SearchTopics(q, n);
    return Results.Ok(topics);
});

// ---- Offline: the phone keeps working without Delta and syncs here once it can reach it ----

// The phone's changes (Notebook, loops, lists, reminders, offline exchanges, its own Claude usage), merged
// with what changed here meanwhile. Refs: each "local:..." id made offline and the server id it became.
api.MapPost("/sync", async (SyncBatch batch, Sync sync, CancellationToken ct) =>
{
    var results = await sync.ApplyAsync(batch, ct);
    return Results.Ok(new { results, refs = sync.RefMap(Sync.Refs(batch)) });
});

// What the phone answers from when it can't reach Delta (see OfflineData).
api.MapGet("/offline/snapshot", async (OfflineData data, CancellationToken ct) => Results.Ok(await data.SnapshotAsync(ct)));

// For when the phone has internet but can't reach Delta: it asks Claude itself (with web search) and
// reports the usage when it syncs. Paired devices only, like everything else.
api.MapGet("/offline/claude", (Secrets secrets, ModelSelection models, Store store, DeltaOptions o) =>
{
    var tz = TimeZoneInfo.FindSystemTimeZoneById(o.You.TimeZone);
    var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.Now, tz).DateTime);
    return Results.Ok(new
    {
        // Someone else's phone doesn't get the install's key: with it, a daily limit would mean nothing.
        apiKey = o.RunsInstall ? secrets.AnthropicApiKey : null,
        model = models.Current.Provider == "anthropic" ? models.Current.Model : o.Model,
        maxTokens = o.MaxTokensPerReply,
        effort = o.Effort,
        userName = o.You.Name,
        timeZone = o.You.TimeZone,
        dailyBudget = o.DailyTokenBudget,
        usedToday = store.TokensUsed(day, UsageKind.Chat),
    });
});

// ---- Monarch (the user's finances, read-only through Monarch's MCP connector; Monarch.cs) ----

// Outside the signed-in API: Monarch's redirect is cross-site, so the website's SameSite=Strict cookie isn't sent. The state
// (random, single-use, 15 minutes, made by a signed-in connect) is what proves it.
// Every sign-in is a workspace's: the device that started it takes the code on.
app.MapGet("/api/monarch/callback", (string? code, string? state, string? error, MonarchRelay relay) =>
{
    var result = state is { Length: > 0 } && code is { Length: > 0 } && relay.Arrived(state, code) ? "workspace"
        : error is { Length: > 0 } ? "declined" : "failed";
    return Results.Redirect($"/#settings/monarch-{result}");
});

// Google's sign-in for a workspace with a Web client (Workspaces/Spoke/GoogleWork.cs): outside the signed-in API, as Monarch's.
// Delta only keeps the code for the device that started it (the state proves which); only the workspace can use it.
app.MapGet("/api/google/callback", (string? code, string? state, string? error, MonarchRelay relay) =>
{
    var said = state is not { Length: > 0 } ? "This isn't a sign-in Delta started."
        : code is { Length: > 0 } && relay.Arrived(state, code) ? "Signed in. The device you started from finishes it; you can close this tab."
        : error is { Length: > 0 } && relay.Declined(state, error) ? "The sign-in was cancelled, or your organization doesn't allow it. The device you started from says so."
        : "That sign-in expired. Start it again from Delta.";
    var html = $"<!DOCTYPE html><html><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width\"><title>Delta</title></head><body style=\"font-family:system-ui;background:#0f1220;color:#e8e9f3;padding:40px\"><p>{System.Net.WebUtility.HtmlEncode(said)}</p></body></html>";
    return Results.Content(html, "text/html; charset=utf-8");
});

// `Delta.Agent.exe specialist` lists the specialists; `specialist dossier <name>` prints what it would read;
// `specialist run <name>` runs its daily look now (findings become insights); `specialist ask <name> <question>` asks it.
if (args is ["specialist", ..])
{
    var desks = app.Services.GetRequiredService<Specialists>();
    if (args.Length < 3)
    {
        foreach (var d in desks.All())
        {
            Console.WriteLine($"{d.Name}: {d.Title}, daily at {d.Time}, kind {d.Kind}, model {(d.Model.Length > 0 ? d.Model : options.InsightModel)}\n    reads {string.Join(", ", d.Sources)}\n    {d.Path}");
        }
        return;
    }
    if (desks.Find(args[2]) is not { } desk)
    {
        Console.WriteLine($"No specialist called {args[2]}.");
        return;
    }
    switch (args[1])
    {
        case "dossier":
            Console.WriteLine(await desks.DossierAsync(desk, CancellationToken.None));
            break;
        case "run":
            foreach (var f in await desks.RunAsync(desk, CancellationToken.None))
            {
                Console.WriteLine($"[{f.Severity}] {f.Title}{(f.When is { } w ? $" ({w})" : "")}\n    {f.Detail}\n    key {f.Key}");
            }
            break;
        case "ask":
            Console.WriteLine(await desks.AskAsync(desk, string.Join(' ', args.Skip(3)), CancellationToken.None));
            break;
        case "correct":
            // `specialist correct travel <correction>`: saved for it, then its look again, printed.
            desks.Correct(desk, string.Join(' ', args.Skip(3)), rerun: false);
            foreach (var f in await desks.RunAsync(desk, CancellationToken.None))
            {
                Console.WriteLine($"[{f.Severity}] {f.Title}\n    {f.Detail}\n    key {f.Key}");
            }
            break;
        default:
            Console.WriteLine("specialist [dossier|run|ask] <name> [question]");
            break;
    }
    return;
}

// `Delta.Agent.exe monarch tools` / `monarch call <tool> [json]`: what Monarch offers, and one call's answer (once it's been
// connected from the website's Settings).
if (args is ["monarch", "tools"])
{
    foreach (var t in await app.Services.GetRequiredService<Monarch>().ToolsAsync(CancellationToken.None))
    {
        Console.WriteLine($"{t.Name}: {t.Description}\n    {t.InputSchema?.ToJsonString()}");
    }
    return;
}
// `Delta.Agent.exe monarch sync`: copies the accounts and recurring items now, and prints what Delta makes of them.
if (args is ["monarch", "sync"])
{
    var data = app.Services.GetRequiredService<MonarchData>();
    await data.SyncIfDueAsync(CancellationToken.None, force: true);
    var now = TimeZoneInfo.ConvertTime(DateTimeOffset.Now, TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone));
    var accounts = data.Accounts();
    var streams = data.Recurring();
    Console.WriteLine($"{accounts.Count} accounts ({string.Join(", ", accounts.Select(a => a.Institution).Distinct())}), {streams.Count} recurring items.");
    foreach (var st in streams.Where(x => accounts.Any(a => a.IsCash && a.Name == x.Account)).OrderBy(x => x.Account).ThenBy(x => x.Amount))
    {
        Console.WriteLine("  " + RecurringFinder.Describe(st));
    }
    foreach (var i in CashPlanner.RunningShort(app.Services.GetRequiredService<CashPlans>().Now(), now))
    {
        Console.WriteLine($"[{i.Severity}] {i.Title}\n    {i.Detail}");
    }
    if (app.Services.GetRequiredService<CashPlans>().Now() is { } plan)
    {
        Console.WriteLine("\n" + CashPlanner.Describe(plan) + "\n");
        foreach (var f in plan.Flows)
        {
            Console.WriteLine($"  {f.Day:ddd MMM d}  {MonarchData.Dollars(f.Amount),12}  {f.What} ({f.Kind}{(f.Account.Length > 0 ? $", {f.Account}" : "")})");
        }
    }
    var transactions = data.Transactions(DateOnly.FromDateTime(now.Date).AddDays(-150));
    Console.WriteLine($"\n{transactions.Count} transactions synced.");
    foreach (var i in MonarchData.DoubleCharges(transactions, now).Concat(MonarchData.PriceIncreases(streams, transactions, now))
        .Concat(MonarchData.BudgetWarnings(data.Budget(), now)).Concat(CashPlanner.Payday(app.Services.GetRequiredService<CashPlans>().Now(), streams, now)))
    {
        Console.WriteLine($"[{i.Kind}/{i.Severity}] {i.Title}\n    {i.Detail}");
    }
    var s = Spending.FromMonarch(streams, null, accounts);
    Console.WriteLine($"Per month: subscriptions {MonarchData.Dollars(s.MonthlySubscriptions)}, bills {MonarchData.Dollars(s.MonthlyBills)}, " +
        $"payments {MonarchData.Dollars(s.MonthlyPayments)} ({s.Items.Count} items)");
    foreach (var g in s.Items.GroupBy(i => i.Category))
    {
        Console.WriteLine($"  {g.Key}: {string.Join(", ", g.Take(12).Select(i => $"{i.Payee} {MonarchData.Dollars(i.Amount ?? 0)} {i.Every}"))}");
    }
    return;
}

if (args is ["monarch", "call", var monarchTool, ..])
{
    var input = args.Length > 3 ? System.Text.Json.Nodes.JsonNode.Parse(args[3])!.AsObject() : new System.Text.Json.Nodes.JsonObject();
    Console.WriteLine(await app.Services.GetRequiredService<Monarch>().CallAsync(monarchTool, input, CancellationToken.None));
    return;
}

app.Run();

// Pairing and managing devices, and the account, are for the website signed in with the account.
static IResult DevicesOnly() => Results.Json(new { error = "Only a paired device or the website can do that." }, statusCode: StatusCodes.Status403Forbidden);

// The workspace a call comes from (null: not a workspace, or not registered yet).
static IResult AdminOnly() => Results.Json(new { error = "Only Delta's website, signed in, can do that." }, statusCode: StatusCodes.Status403Forbidden);

// A new website session for the account, in this browser's cookie.
IResult SignedIn(HttpContext http, Devices devices, string? browser, string username)
{
    var (session, token) = devices.CreateSession(browser ?? "", username);
    DeviceAuth.SetSession(http, token);
    return Results.Ok(new { username, runsInstall = options.RunsInstall, device = new { session.Id, session.Name, session.Kind } });
}

// A password typed at the server console, not echoed.
static string ReadSecret(string prompt)
{
    Console.Write(prompt);
    var text = new System.Text.StringBuilder();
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

// A picture with no words means "what's this?".
static string QuestionText(AskRequest r) => string.IsNullOrWhiteSpace(r.Text) ? "What's this?" : r.Text.Trim();

// The question as a turn, or null when there's nothing in it. The client's key is its own: another device's can't be the same question.
// Who's asking is the device's to say, never the request's: you on a device of your own; at a shared one a guest, unless it's
// yours just now (Bodies), and then the answer is read aloud there.
static async Task<TurnRequest?> AskedAsync(AskRequest r, HttpContext http, string source)
{
    if (string.IsNullOrWhiteSpace(r.Text) && r.Attachments is not { Count: > 0 }
        || (http.Items[DeviceAuth.CallerKey] as Caller)?.Device is not { } device)
    {
        return null;
    }
    if (device.Who == Who.Owner)
    {
        return new TurnRequest(QuestionText(r), r.Source ?? source, r.Attachments, r.Area, Who: Who.Owner,
            Key: r.Key is { Length: > 0 and <= 64 } key ? $"{device.Id}:{key}" : null);
    }
    var body = await http.RequestServices.GetRequiredService<Bodies>().AskedAsync(device, r.Body, r.BodyName, r.Area, http.RequestAborted,
        DeviceAuth.IsFromHome(http));
    var area = device.Kind == Devices.RoomKind ? device.Name : r.Area;
    var once = r.Key is { Length: > 0 and <= 64 } k ? $"{device.Id}:{k}" : null;
    return body.Yours is not null
        ? new TurnRequest(QuestionText(r), "assist", null, area, Key: once, Who: Who.Owner, Body: body.Key, Aloud: true)
        : new TurnRequest(QuestionText(r), "guest", null, area, Conversation: $"guest:{body.Key}", Key: once, Who: Who.Guest, Body: body.Key);
}

static List<string> Clean(List<string>? items) =>
    (items ?? []).Select(i => i.Trim()).Where(i => i.Length > 0).ToList();

// What's wrong with a booking from the editor, if anything (a kind Delta doesn't know, a time that isn't one...).
static DateOnly LocalToday(DeltaOptions o) =>
    DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.Now, TimeZoneInfo.FindSystemTimeZoneById(o.You.TimeZone)).Date);

static IEnumerable<object> NoticeMessages(ThreadStore thread, string key) => thread.SideMessages(key).Select(m => (object)new
{
    id = m.Id, time = m.Time, role = m.Role, text = m.Text, tools = m.Tools,
    cards = m.Cards.Length > 0 ? System.Text.Json.Nodes.JsonNode.Parse(m.Cards) : new System.Text.Json.Nodes.JsonArray(),
});

static IResult BookingCommand(Delta.Agent.Picture.IItemCommands commands, string gid, string verb, System.Text.Json.Nodes.JsonObject? args)
{
    if (!Delta.Agent.Picture.ItemId.TryParse(gid, out var id) || id.Kind != Delta.Agent.Picture.RecordKinds.Booking)
    {
        return Results.NotFound();
    }
    var (result, queued) = commands.Send(Delta.Agent.Picture.ItemCommand.New(id, verb, args));
    return result.Ok ? Results.Ok(new { ok = true, queued }) : result.Missing ? Results.NotFound() : Results.BadRequest(new { error = result.Error });
}

/// <param name="Attachments">Pictures, PDFs, files or screen text the question is about (the app's overlay and chat).</param>
/// <summary>
/// A question. Area: the room it was asked in, when the client knows (Home Assistant sends its voice device's area), so
/// "the lights" or "here" mean that room.
/// </summary>
/// <param name="Notice">A notice's id: the question is in that notice's own chat, not the main conversation.</param>
/// <param name="NoticeGid">The same by its global id: any workspace's notice.</param>
/// <param name="Key">The client's own id for this question: sent again after a lost connection, it isn't asked twice.</param>
/// <param name="Body">From a shared device that speaks for several (Home Assistant): which one it was asked at.</param>
/// <param name="BodyName">What that one is called.</param>
public sealed record AskRequest(string Text, string? ConversationId, string? Source, List<AskAttachment>? Attachments = null,
    string? Area = null, long? Notice = null, string? NoticeGid = null, string? Key = null, string? Body = null, string? BodyName = null);

/// <param name="Key">A shared body's key (<see cref="SharedBody"/>).</param>
/// <param name="On">For "always mine": false to stop.</param>
public sealed record BodyRequest(string? Key, bool? On = null);

public sealed record DeviceNameRequest(string? Name);

/// <summary>
/// Something attached to a question. Kind: "image" (Data = base64, MediaType image/jpeg|png|webp|gif),
/// "pdf" (Data = base64), "text" (Text = a file's text), "screen" (Text = the text on screen; Name = the app).
/// Name: a label for the chat ("screenshot", "photo", a file name).
/// </summary>
public sealed record AskAttachment(string Kind, string? MediaType, string? Data, string? Text, string? Name);

/// <summary>The phone's position; Place = the town as the phone's geocoder names it.</summary>
/// <summary>New brief times (24-hour "HH:mm"); null leaves one as it is.</summary>
/// <summary>A device's sealing keys and its signature over the registration (docs/sealing.md).</summary>
public sealed record WorkspaceSettingsRequest(string? Json, KeySignature? Signature);


public sealed record SpokeRegisterRequest(string? Name, string? SignPub, string? At, string? Sig, string? AgreePub = null, string? AgreeSig = null,
    string? MatchKeyId = null);

public sealed record InboundRequest(Delta.Sealing.InboundEnvelope? Envelope, string? Upload);

public sealed record KeyRegisterRequest(string? Name, string? AgreePub, string? SignPub, string? At, string? Proof);

/// <summary>Setting encryption up: the recovery key's public half and its approval of the first device's key.</summary>
public sealed record KeySetupRequest(string? OwnerPub, string? KeyId, KeySignature? Approval);

public sealed record BriefTimesRequest(string? Morning, string? Evening);

public sealed record LocationReport(double Lat, double Lon, string? Place, double? Accuracy, double? Altitude);

/// <summary>
/// A call the phone reports: the other party's number (or name) and the channel ("call"). <paramref name="RemindersOnly"/>:
/// Delta asking a workspace that doesn't keep the call (another one does), only for its reminders.
/// </summary>
public sealed record PresenceRequest(string? Number, string? Name, string? Channel, bool? RemindersOnly = null);

public sealed record ModelRequest(string Provider, string Model);

/// <param name="TopicId">The memory it's kept from, if it is.</param>
public sealed record FactRequest(string Text, long? TopicId = null);

public sealed record PinRequest(bool Pinned);

/// <param name="Reason">For notMine: someoneElse, noAsk, wrongDirection, inTheMoment, other, or confirm (agreeing with Delta). For open: reopened.</param>
public sealed record LoopStatusRequest(string Status, string? Reason = null);

public sealed record FeedbackRequest(string Kind, string Subject, string Signal, string? Detail);

/// <param name="Action">An <see cref="InsightAction"/> by name (older spellings read too).</param>
public sealed record InsightReactionRequest(string Action);

/// <summary>The user's answer to a <see cref="Delta.Agent.Picture.PersonMatch"/>: are A and B one person?</summary>
public sealed record PersonMatchAnswer(string? A, string? B, bool Same);

/// <summary>What the user tells a specialist about one of its findings.</summary>
public sealed record InsightCorrection(string Text);

/// <summary>A card as the user set it on the Money tab or the phone (see <see cref="CreditCard"/>); its Monarch account when known.</summary>
public sealed record CardRequest(string Card, double? Apr, double? PromoApr, DateOnly? PromoEnds, PromoKind? PromoKind, double? PromoBalance,
    bool? PaidInFull = null, string? Note = null, string? AccountId = null, int? DueDay = null);

public sealed record CommandAnswer(bool Ok, string? Text);

public sealed record PatternHideRequest(string Key, bool Hidden);
public sealed record PatternVerdict(string Key, bool Right);
/// <summary>An answer to a suggestion: keep or turn it down; kept in the user's words, or for a detail, as they changed it (typed).</summary>
public sealed record SuggestionAnswer(string Answer, string? Text, DetailProposal? Detail = null)
{
    public const string Error = "answer must be keep or turnDown";

    /// <summary>Keep (true) or turn down (false), however it's written ("turn_down" from an app from before); null for neither.</summary>
    public bool? Keeps => EnumText.Parse<SuggestionReply>(Answer) switch
    {
        SuggestionReply.Keep => true,
        SuggestionReply.TurnDown => false,
        _ => null,
    };
}

/// <summary>What the user answers a suggestion.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(CamelCaseEnum<SuggestionReply>))]
public enum SuggestionReply
{
    Keep,
    TurnDown,
}
public sealed record SharedSuggestion(string Gid, string? Text);
public sealed record LessonRequest(string Text);
public sealed record SlipRequest(string Image, string? MediaType);

public sealed record LoopSnoozeRequest(string? Until);

/// <param name="Subject">"loop:450", "insight:12", or several joined with commas.</param>
/// <param name="Action">done, later, notAThing or drop.</param>
/// <param name="Until">For later: the local day and time it comes back ("2026-12-12 09:00").</param>
/// <param name="Event">The notification's outbox id, when the button was on one.</param>
/// <param name="Via">Where it was done: notification, review, app, web.</param>
public sealed record ActRequest(string? Subject, string? Action, string? Until, long? Event, string? Via);

public sealed record FlightNotification(string? App, string? Title, string? Text, DateTimeOffset? Time);

public sealed record LoopDueRequest(string? Due);

public sealed record LoopDeadlineRequest(string? Deadline);

/// <param name="Doing">In a shared workspace, who does it (either, both, one), and <paramref name="Doer"/> when it's one person.</param>
public sealed record LoopAddRequest(string Direction, string? Person, string What, string? Due, string? Deadline = null, string? Doing = null, string? Doer = null);
public sealed record ShoppingAddRequest(string Name, string? Quantity, string? Note, string? Store);
public sealed record ShoppingEditRequest(string? Name, string? Quantity, string? Note, string? Store);
public sealed record ShoppingStatusRequest(string Status);
public sealed record ShoppingKeyRequest(string? Key, int? Days);

/// <summary>A loop rewritten by hand; null leaves a field as it is (an empty Person is "someone").</summary>
public sealed record LoopEditRequest(string? What, string? Person, string? Direction);

public sealed record ContactsUpload(List<UploadedContact>? Contacts);

public sealed record MemoryRequest(string Title, string Summary, List<string>? Facts, List<string>? OpenItems);

public sealed record PairRequest(string? Code, string? Name, string? Kind);

public sealed record WorkspacePairingRequest(string? Name);

public sealed record SpokeSealedRequest(Delta.Sealing.SealedEnvelope? Envelope);
// Retry: it couldn't be done for a passing reason (sent again later). Seq: the batch of records that carries the change (an
// older workspace sends neither).
public sealed record SpokeCommandDone(bool Ok, string? Error, bool Missing, bool Retry = false, long? Seq = null);

/// <summary>Connecting Monarch: the website's own address (location.origin), where Monarch sends the browser back.</summary>
public sealed record MonarchConnectRequest(string? Origin);

/// <summary>A Monarch sign-in a device started for a workspace: the state Monarch will send back.</summary>
public sealed record MonarchExpect(string? State);

/// <param name="Browser">A name for this sign-in in the device list ("Chrome on Windows").</param>
public sealed record SignInRequest(string? Username, string? Password, string? Browser);

public sealed record PasswordRequest(string? Current, string? New);

/// <summary>A new password from the person's own phone, signed by its key once encryption is set up.</summary>
public sealed record PasswordResetRequest(string? New, Delta.Sealing.KeySignature? Signature);

public sealed record HomeRemindRequest(string? Task, string? When);

public sealed record HealthIngestDay(string Day, int? SleepMinutes, int? DeepMinutes, int? RemMinutes, int? SleepScore,
    int? BodyBatteryHigh, int? BodyBatteryLow, int? BodyBatteryNow, int? RestingHr, string? HrvStatus, double? HrvMs,
    int? AvgStress, int? Steps, int? ActiveMinutes);

public sealed record HealthIngestWorkout(string ExternalId, string Start, double DurationMinutes, string? ActivityType,
    double? DistanceMeters, int? AvgHr, int? Calories, double? TrainingLoad);

public sealed record HealthIngestSample(string Metric, double Value, string? Unit, string RecordedAt);

public sealed record HealthIngestRequest(string? Source, List<HealthIngestDay>? Days, List<HealthIngestWorkout>? Workouts, List<HealthIngestSample>? Samples);

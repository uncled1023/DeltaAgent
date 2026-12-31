using System.Text.Json;
using Anthropic.Models.Messages;
using Delta.Agent;

namespace Delta.Workspaces.Spoke;

/// <summary>
/// Delta's own engine, run inside a workspace on the workspace's own data (docs/workspaces.md, "Delta's engine in a
/// workspace"): mail triage (what needs a reply, commitments, meeting notes), loops and notes, with the same code as Delta's,
/// on the workspace's own delta.db and its own connections. Its options start from Delta's defaults (appsettings.json next to
/// the program: the model choices, the time zone, the user's name) with every connection replaced by the workspace's own.
/// Everything Delta's engine ran runs here on its own data (<see cref="Background"/>), and its messages and its house only when
/// it has them as connectors. It notifies no one: what it would have shown goes to Delta as candidates, and only Delta
/// notifies. What it learns leaves only through the hub, as its settings allow.
/// </summary>
public static class WorkspaceEngine
{
    /// <summary>
    /// What runs in the background: reading the mail, processing notes, merging the same loop said twice, linking its loops to
    /// yours (Sealed), re-checking loops after a correction (its own, or one Delta passes on), tuning and reflecting on its
    /// own, what it knows about people, its desks, plans from its calendar, its trips, where its loops came from, its
    /// travel notices (a booking moved, a flight's status) as candidates for Delta, and the checks on its own data (its mail,
    /// texts, money, packages, house and watches), whose urgent findings are candidates for Delta too, and the routines kept
    /// from its habits (a home command on schedule, in the workspace that runs the house).
    /// </summary>
    public static readonly System.Type[] Background = [typeof(MailTriage), typeof(Captures), typeof(LoopMerge), typeof(LoopLinks), typeof(LoopReview),
        typeof(SelfTuning), typeof(Reflection), typeof(Curation), typeof(People), typeof(Specialists), typeof(CalendarPlans), typeof(TripPlanner), typeof(LoopQuotes),
        typeof(TravelNotices), typeof(Watchtower), typeof(RoutineRunner), typeof(ActionDispatcher), typeof(PlaybookRunner), typeof(HealthSync), typeof(LocalModelWatch), typeof(DetailLearner)];

    /// <summary>
    /// The workspace's options: Delta's defaults, its own folder, its own connections only (none of Delta's calendars,
    /// mailboxes, lists or shared calendars), and its secrets from its own store.
    /// </summary>
    public static DeltaOptions Options(WorkspaceInstance instance, WorkspaceSecrets secrets, IConfiguration? defaults = null)
    {
        defaults ??= new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory).AddJsonFile("appsettings.json", optional: true).Build();
        var basis = defaults.GetSection("Delta").Get<DeltaOptions>() ?? new DeltaOptions();
        var connectors = instance.Config.Connectors;
        var options = defaults.GetSection("Delta").Get<DeltaOptions>() ?? new DeltaOptions();

        options.DataDirectory = instance.DataDirectory;
        // Everything it reads is its own; its model may also see what comes in from Delta (by default your name and How I work).
        options.Compartment = instance.Name;
        options.CalendarWorkspaces = [];
        options.ModelClearance = Delta.Agent.Compartments.ModelGate.WorkspaceIn;
        options.ModelClearanceNow = () => instance.Settings.Clearance;  // what comes in follows its settings
        // What its records carry to Delta's picture: content only if it's Open.
        options.PictureOut = instance.Settings.Out;
        options.LinksOut = () => instance.Settings.LinksCross;
        // An Open one's rules are tuned by Delta with the others'; a Sealed one tunes its own (docs/orchestrator.md, "Learning").
        options.SelfTuneScope = () => instance.Settings.Open ? "none" : "rules";
        options.SealedKeepDays = instance.Settings.KeepDays;
        options.MailAccounts = connectors.Mail
            .SelectMany(m => m.Mailboxes().Select(f => new MailAccountOptions
            {
                Name = f.Name, Address = m.Address, ImapHost = m.ImapHost, ImapPort = m.ImapPort, PasswordFile = m.Secret, Folder = f.Folder, ReadsSent = f.ReadsSent,
            }))
            .ToList();
        // Its calendars: Home Assistant's and those read from their iCal address, each as whose it is.
        var ical = connectors.Ical;
        options.IcalCalendars = ical.ToDictionary(c => c.Name, c => c.Secret);
        options.Calendars = [.. connectors.Calendars, .. ical.Where(c => c.Whose == IcalConnector.Mine).Select(c => c.Id)];
        options.SharedCalendars = connectors.SharedCalendars.Select(x => (x.Key, Ids: x.Value.AsEnumerable()))
            .Concat(ical.Where(c => c.Whose is not (IcalConnector.Mine or IcalConnector.Birthdays)).Select(c => (Key: c.Whose, Ids: (IEnumerable<string>)[c.Id])))
            .GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.SelectMany(x => x.Ids).Distinct().ToArray(), StringComparer.OrdinalIgnoreCase);
        options.SharedCalendarsAgainst = [];
        options.BirthdayCalendars = [.. connectors.Birthdays, .. ical.Where(c => c.Whose == IcalConnector.Birthdays).Select(c => c.Id)];
        Give(options, instance);
        options.TodoLists = new Dictionary<string, string>(connectors.TodoLists);
        options.ShoppingInbox = connectors.HomeAssistantUrl is not null ? connectors.ShoppingInbox ?? "" : "";
        options.PresencePeople = [.. connectors.People];
        options.MonarchAccounts = connectors.MonarchAccounts?.ToArray();
        options.HomeControl = connectors.HomeAssistantUrl is not null && connectors.HomeControl;
        options.HomeAssistantUrl = connectors.HomeAssistantUrl ?? "http://127.0.0.1:1/";  // none: nothing to reach
        // The user's addresses are theirs everywhere: Delta's own mailboxes and other addresses, and any the workspace adds.
        var mine = connectors.Mail.Select(m => m.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Who the user is: as Delta knows it (sent with the context), else no one yet. Their other addresses are also the ones the
        // workspace adds, less the mailboxes it reads itself.
        var you = instance.Config.You ?? new You();
        options.You = you with
        {
            Emails = [.. you.Emails.Concat(connectors.OwnAddresses).Where(a => a.Length > 0 && !mine.Contains(a)).Distinct(StringComparer.OrdinalIgnoreCase)],
        };
        options.AnthropicKeyFile = WorkspaceSecrets.Anthropic;
        options.Foundry = instance.Config.Foundry;
        // On the server's key: what it uses is that person's, with what their Delta and their other workspaces here use.
        options.Metered = secrets.OnServersKey ? new Metered(instance.Install!, instance.Of!, instance.Name) : null;
        options.HomeAssistantTokenFile = WorkspaceSecrets.HomeAssistant;
        options.GoogleMapsKeyFile = WorkspaceSecrets.GoogleMaps;
        // The machine's message bridge is in Delta's folder on it (one per machine), whoever has it.
        options.BridgeDirectory = basis.BridgeDirectory is { Length: > 0 } bridge ? bridge : basis.DataPath("bridge");
        // So is the machine's queue for the GPU, shared with Delta and the other workspaces here.
        options.MachineDirectory = basis.MachinePath;
        // Whisper's models in its own folder, not the cache Delta's account writes (see TranscribeCache).
        options.TranscribeCache = Path.Combine(instance.DataDirectory, "hf-cache");
        // Share Delta's read-only Python venv (wakeword-training\.venv) for transcription & Garmin Connect sync.
        if (options.TranscribePython.Length == 0)
        {
            options.WakeWordWork = basis.WakeWordWork;
        }
        options.EmbeddingModel = instance.Config.EmbeddingModel ?? basis.EmbeddingModel;
        options.Desks = [.. instance.Config.Desks];
        if (instance.Config.Budget is { } budget)
        {
            options.BackgroundDailyTokenBudget = budget;
        }
        options.OllamaUrl = EmbeddingsAt(instance, basis.OllamaUrl);
        options.LocalModelsNow = () => LocalModelsOf(instance, basis.OllamaUrl);
        options.DryRunTools = false;
        options.UseSecrets(secrets.Get);
        return options;
    }

    /// <summary>
    /// The calendars given to one person: out of what each was, and theirs. Under their name for the others, when they may see it.
    /// One given to someone who isn't here any more is nobody's until it's given again: it was theirs, not everyone's.
    /// </summary>
    private static void Give(DeltaOptions options, WorkspaceInstance instance)
    {
        var given = instance.Config.Connectors.GivenNow.ToList();
        if (given.Count == 0)
        {
            return;
        }
        var taken = given.Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        string[] Left(IEnumerable<string> ids) => [.. ids.Where(id => !taken.Contains(id))];
        options.Calendars = Left(options.Calendars);
        options.BirthdayCalendars = Left(options.BirthdayCalendars);
        var shared = options.SharedCalendars.Select(s => (s.Key, Ids: Left(s.Value))).Where(s => s.Ids.Length > 0)
            .ToDictionary(s => s.Key, s => s.Ids, StringComparer.OrdinalIgnoreCase);
        var here = given.Where(g => NameOf(instance, g.Value.Person) is not null).ToList();
        foreach (var g in here.Where(g => g.Value.Seen))
        {
            var name = NameOf(instance, g.Value.Person)!;
            shared[name] = [.. shared.GetValueOrDefault(name) ?? [], g.Key];
        }
        options.SharedCalendars = shared;
        options.GivenCalendars = [.. here.Select(g => new GivenCalendar(g.Key, g.Value.Person))];
    }

    /// <summary>What the others call someone here; null: they aren't here.</summary>
    public static string? NameOf(WorkspaceInstance instance, string person)
    {
        if (person.Length > 0)
        {
            return instance.Config.Members.FirstOrDefault(m => m.Id == person)?.Name;
        }
        return instance.Config.You?.Name is { Length: > 0 } name ? name.Split(' ')[0] : "The owner";
    }

    /// <summary>
    /// Where its text is embedded. A Sealed workspace's text stays on its machine: its local model's Ollama, or the machine's
    /// own (a local address); with neither, nothing is embedded and its search goes by words. An Open one's uses the machine's.
    /// </summary>
    public static string EmbeddingsAt(WorkspaceInstance instance, string machine) =>
        instance.Settings.Open ? machine
        : instance.Config.LocalModel is { } local && LocalModel.OnThisMachine(local.Url) ? local.Url
        : LocalModel.OnThisMachine(machine) ? machine
        : "http://127.0.0.1:11434";

    /// <summary>
    /// The local model addresses it depends on (<see cref="LocalModelWatch"/>), as its settings are now: its local model, if it
    /// has one, and where its text is embedded, unless that's nowhere (a Sealed one with no Ollama on its machine searches by
    /// words, so there's nothing to miss).
    /// </summary>
    public static IReadOnlyList<string> LocalModelsOf(WorkspaceInstance instance, string machine)
    {
        var list = new List<string>();
        if (instance.Config.LocalModel is { } local)
        {
            list.Add(local.Url);
        }
        if (instance.Settings.Open || instance.Config.LocalModel is { } own && LocalModel.OnThisMachine(own.Url) || LocalModel.OnThisMachine(machine))
        {
            list.Add(EmbeddingsAt(instance, machine));
        }
        return [.. list.Where(u => u.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// Whether a change of settings changes what its engine was started with (what its records carry, where its text is
    /// embedded, who tunes its rules, how long its cards keep), so it restarts to use them.
    /// </summary>
    public static bool EngineChanges(WorkspaceSettings before, WorkspaceSettings after) =>
        before.Out != after.Out || before.Open != after.Open || before.KeepDays != after.KeepDays;

    /// <summary>Why the engine isn't running, or "running" (said to the user's devices with its connectors).</summary>
    public static string State(WorkspaceInstance instance, WorkspaceSecrets secrets) =>
        !secrets.HasModel ? "no-key" : "running";

    /// <summary>What came in from Delta, kept in the workspace's data folder (the engine and the link share one).</summary>
    public static ReceivedContext Received(WorkspaceInstance instance, WorkspaceSecrets secrets) =>
        new(instance.DataDirectory, Options(instance, secrets).You.TimeZone);

    /// <summary>
    /// Registers the engine and its background work, once it has a Claude account (nothing connected is enough: it keeps
    /// notes, remembers what it's told and answers from that and the web, and each connector adds to what it reads).
    /// </summary>
    /// <param name="cards">Seals its records' cards for the user's devices as they're sent (its HubLink keeps it told who they are).</param>
    /// <param name="connection">The workspace's link to Delta (shared with its HubLink); one of its own when not given.</param>
    public static bool Add(IServiceCollection services, WorkspaceInstance instance, WorkspaceSecrets secrets, ReceivedContext? received = null,
        CardSealer? cards = null, HubConnection? connection = null)
    {
        if (State(instance, secrets) != "running")
        {
            return false;
        }
        var options = Options(instance, secrets);
        Delta.Agent.Data.Databases.ReadyEngine(options);
        DeltaServices.Add(services, options);
        foreach (var type in Background)
        {
            services.AddSingleton(typeof(IHostedService), sp => sp.GetRequiredService(type));
        }
        if (instance.Config.Connectors.HomeControl)
        {
            // The house, when it runs it: Home Assistant's own tools for its agent.
            services.AddSingleton(typeof(IHostedService), sp => sp.GetRequiredService<HomeTools>());
        }
        if (instance.Config.Connectors.Bridge)
        {
            // Its messages: fetched from the bridge here, and read here.
            services.AddSingleton(typeof(IHostedService), sp => sp.GetRequiredService<Texts>());
            services.AddSingleton(sp => new BridgeLink(sp.GetRequiredService<DeltaOptions>()));
            services.AddHostedService<BridgePuller>();
        }
        services.AddSingleton<EngineSource>();
        // What came in from Delta: its busy times join the engine's checks, and what's made from it claims its labels.
        received ??= new ReceivedContext(instance.DataDirectory, options.You.TimeZone);
        services.AddSingleton(received);
        services.AddSingleton<IOtherEvents>(received);
        options.PictureLabel = () => received.Label;
        // What it knows goes to Delta's picture, and what it would have shown goes as candidates: only Delta notifies.
        options.NotifiesThroughDelta = true;
        services.AddSingleton<Delta.Agent.Picture.IProjector, Delta.Agent.Picture.OutboxProjector>();
        services.AddSingleton(sp => new Delta.Agent.HouseDoers(instance, sp.GetRequiredService<Delta.Agent.Loops>(), sp.GetRequiredService<Delta.Agent.DeltaOptions>()));
        services.AddSingleton(sp => new Delta.Agent.HouseCalendars(options,
            () => instance.Settings is { Open: true } now ? [.. instance.Config.Members.Select(m => m.Id).Where(id => now.AccessOf(id).May(Areas.Calendars))] : [],
            person => NameOf(instance, person), () => sp.GetService<Delta.Agent.Picture.Publisher>()?.Poke()));
        services.AddSingleton(sp => new Delta.Agent.HouseTrips(options, person => NameOf(instance, person), () => sp.GetService<Delta.Agent.Picture.Publisher>()?.Poke()));
        services.AddSingleton(sp => new Delta.Agent.HouseDeliveries(options, person => NameOf(instance, person), () => sp.GetService<Delta.Agent.Picture.Publisher>()?.Poke()));
        services.AddSingleton(sp => new Delta.Agent.HouseGoals(options, person => NameOf(instance, person), () => sp.GetService<Delta.Agent.Picture.Publisher>()?.Poke()));
        services.AddSingleton(sp => new Delta.Agent.HousePeople(options, person => NameOf(instance, person), () => sp.GetService<Delta.Agent.Picture.Publisher>()?.Poke()));
        services.AddSingleton<Delta.Agent.IHouseDoers>(sp => sp.GetRequiredService<Delta.Agent.HouseDoers>());
        services.AddSingleton<Delta.Agent.Picture.IProjector>(sp => new Delta.Agent.Picture.SharingProjector(instance,
            sp.GetRequiredService<Delta.Agent.Compartments.Owners>(), sp.GetRequiredService<Delta.Agent.Picture.RecordShape>()));
        // What its own reflection proposes goes to the user's Notebook (only Delta asks the user anything).
        services.AddSingleton<Delta.Agent.Picture.IProjector, Delta.Agent.Picture.SuggestionProjector>();
        connection ??= new HubConnection(instance, secrets);
        services.AddSingleton<Delta.Agent.Picture.IPictureSink>(sp => new HubSink(connection, sp.GetRequiredService<ILogger<HubSink>>(), cards));
        services.AddSingleton<IHostedService>(sp =>
        {
            Wire(connection, sp.GetRequiredService<Delta.Agent.Picture.Publisher>(), cards);
            return new NoWork();
        });
        services.AddHostedService(sp => sp.GetRequiredService<Delta.Agent.Picture.Publisher>());
        return true;
    }

    /// <summary>
    /// Ties the engine's publisher to the workspace's link: the link tells Delta the last batch it took, Delta asks for
    /// everything again when it has less (the publisher does it on its next round, never while the link waits on it), and
    /// commands Delta sent are published before they're reported done.
    /// </summary>
    public static void Wire(HubConnection connection, Delta.Agent.Picture.Publisher publisher, CardSealer? cards = null)
    {
        connection.Feed.Sent = () => publisher.Sent;
        connection.Feed.Publish = publisher.CaughtUpAsync;
        connection.Feed.ResendAsked += publisher.Resend;
        if (cards is not null)
        {
            // A device approved (or one taken away): every card is sealed again, for the devices there are now.
            cards.RecipientsChanged += publisher.Resend;
        }
    }
}

/// <summary>
/// The engine's tools for the workspace's agent: Delta's own chat tools on the workspace's data, only those that read
/// (<see cref="ToolAccess.OnlyReads"/>): its answer leaves only cleaned and sealed, and answering changes nothing. Any other
/// is refused here, whatever the model asks for.
/// </summary>
public sealed class EngineSource(DeltaTools tools) : IWorkspaceSource
{
    public string Name => "engine";

    public IReadOnlyList<Tool> Tools { get; } = tools.Definitions
        .Select(d => d.TryPickTool(out var tool) ? tool : null)
        .OfType<Tool>()
        .Where(t => ToolAccess.OnlyReads(t.Name))
        .ToList();

    public Task<string> RunAsync(string tool, IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct) =>
        ToolAccess.OnlyReads(tool) ? tools.RunAsync(tool, input, ct) : Task.FromResult($"Unknown tool {tool}.");
}

/// <summary>The workspace's records, sent to Delta over its link. Nothing is sent until it's paired and approved.</summary>
public sealed class HubSink(HubConnection connection, ILogger<HubSink> log, CardSealer? cards = null) : Delta.Agent.Picture.IPictureSink
{
    private string? _said;

    public async Task<Delta.Agent.Picture.SinkResult> SendAsync(string feed, long seq, IReadOnlyList<Delta.Agent.Picture.PictureRecord> records,
        bool reset, CancellationToken ct)
    {
        if (!connection.Takes || connection.Get() is not { } hub)
        {
            return Delta.Agent.Picture.SinkResult.NotNow;  // not paired yet, or not opened to a member's Delta by them
        }
        try
        {
            // Cards go sealed (each envelope first, so the record's ref names something Delta has), or not at all.
            var sending = new List<Delta.Agent.Picture.PictureRecord>(records.Count);
            foreach (var record in records)
            {
                var (sealedRecord, envelope) = cards?.Seal(record) ?? (record with { Card = null }, null);
                if (envelope is not null)
                {
                    try
                    {
                        await hub.PutSealedAsync(envelope, ct);
                    }
                    catch (HubRefusedException ex) when (ex.Status == System.Net.HttpStatusCode.BadRequest)
                    {
                        log.LogDebug("Delta didn't keep the card of {Id}: {Why}", record.Id, ex.Message);
                        sealedRecord = sealedRecord with { Card = null };
                    }
                }
                sending.Add(sealedRecord);
            }
            var reply = await hub.PutRecordsAsync(seq, sending, reset, ct);
            _said = null;
            return reply.Resend ? Delta.Agent.Picture.SinkResult.Resend : Delta.Agent.Picture.SinkResult.Taken;
        }
        catch (Exception ex) when (ex is HttpRequestException or HubRefusedException or ObjectDisposedException
            or TaskCanceledException && !ct.IsCancellationRequested)
        {
            if (_said != ex.Message)
            {
                log.LogWarning("Delta didn't take this workspace's records: {Why}", _said = ex.Message);
            }
            return Delta.Agent.Picture.SinkResult.NotNow;
        }
    }
}

/// <summary>Where a workspace takes what Delta sends it about the others (<see cref="Delta.Agent.Picture.WorkspaceContext"/>).</summary>
public interface IContextSink
{
    /// <summary>Takes the parts <paramref name="settings"/> let in; a part it may not receive is dropped, whatever Delta sent.</summary>
    void Apply(System.Text.Json.Nodes.JsonObject context, WorkspaceSettings settings);
}

/// <summary>
/// The workspace's side: How I work, About you and busy times are kept (<see cref="ReceivedContext"/>); with an engine, the
/// directory becomes the people its contacts look up (never published back).
/// </summary>
/// <param name="local">Whether it has a local model now (what comes in for it only is kept only then).</param>
public sealed class ContextSink(ReceivedContext received, Contacts? contacts = null, Func<bool>? local = null, Tuning? tuning = null) : IContextSink
{
    public void Apply(System.Text.Json.Nodes.JsonObject context, WorkspaceSettings settings)
    {
        received.Take(context, settings, local?.Invoke() == true);
        contacts?.SetDirectory(settings.CloudReceives("directory") ? Delta.Agent.Picture.WorkspaceContext.Cards(context["directory"]) : []);
        if (tuning is not null && settings.Receives("rules") && context["rules"] is System.Text.Json.Nodes.JsonObject rules)
        {
            TakeRules(tuning, rules, settings.Open);
        }
    }

    /// <summary>
    /// The rules for spotting the user's items and the re-check threshold, tuned by Delta on the Open workspaces' corrections
    /// (docs/orchestrator.md, "Learning"). An Open workspace uses them as they are; a Sealed one starts from them, and keeps
    /// each one it has since tuned itself on its own corrections.
    /// </summary>
    public static void TakeRules(Tuning tuning, System.Text.Json.Nodes.JsonObject rules, bool open)
    {
        var values = new Dictionary<string, string?>
        {
            [Tuning.Guidance] = (string?)rules["guidance"],
            [Tuning.ReviewScore] = (double?)rules["reviewMinScore"] is { } score ? score.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) : null,
        };
        foreach (var (key, value) in values)
        {
            if (value is null || (!open && tuning.Last(key)?.By == TuningBy.Self))
            {
                continue;
            }
            tuning.Set(key, value, TuningBy.Delta, open ? "Delta's, tuned with the other Open workspaces' corrections" : "the Open workspaces' rules, to start from");
        }
    }
}

/// <summary>Where a workspace keeps the notes the user sends it (its engine's notes).</summary>
public interface INoteSink
{
    /// <summary>Adds the note, with its file when it has one; returns its id.</summary>
    Task<long> AddAsync(CaptureInput input, byte[]? file, CancellationToken ct);
}

/// <summary>The engine's notes (<see cref="Captures"/>): read, summarized, turned into loops, as in Delta.</summary>
public sealed class CaptureSink(Captures captures) : INoteSink
{
    public async Task<long> AddAsync(CaptureInput input, byte[]? file, CancellationToken ct)
    {
        if (file is not null)
        {
            var upload = captures.StartUpload();
            using var stream = new MemoryStream(file, writable: false);
            await captures.AppendUploadAsync(upload, 0, stream, ct);
            input = input with { Upload = upload };
        }
        return (await captures.AddAsync(input, ct)).Id;
    }
}

/// <summary>
/// What a device seals for a workspace when the user sends it a note (docs/sealing.md, "Sealed for a workspace"): what the
/// note's form has, and the key and nonce of its encrypted file. JSON, camelCase.
/// </summary>
public sealed record InboundNote(string? Kind, string? Title, string? Text, string? FileName, string? MediaType, DateTimeOffset? At, string? Note,
    string? Me, string? EventTitle, DateTimeOffset? EventStart, string? Source, string? FileKey, string? FileNonce)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static InboundNote? Parse(byte[] content)
    {
        try
        {
            return JsonSerializer.Deserialize<InboundNote>(content, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public CaptureInput Input() => new(Kind, Title, Text, FileName: FileName, MediaType: MediaType, At: At, Me: Me, EventTitle: EventTitle,
        EventStart: EventStart, Note: Note, Source: Source ?? "sent");
}

/// <summary>Nothing to run: a hosted service that only wires something up when it's made.</summary>
internal sealed class NoWork : IHostedService
{
    public Task StartAsync(CancellationToken ct) => Task.CompletedTask;

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}

namespace Delta.Agent;

/// <summary>Settings from appsettings.json ("Delta" section). Secrets live in files under <see cref="DataDirectory"/>.</summary>
public sealed class DeltaOptions
{
    /// <summary>
    /// Where the services on the user's network are until appsettings.json says otherwise: the local model, Home Assistant
    /// and the message bridge. One place, so the tests can point every new <see cref="DeltaOptions"/> at an address where
    /// nothing listens before any test runs (Ollama needs no key, so a test left at the real address would use it).
    /// </summary>
    public static class Unconfigured
    {
        public static string OllamaUrl { get; set; } = "http://localhost:11434";
        public static string HomeAssistantUrl { get; set; } = "http://homeassistant.local:8123";
        public static string BridgeUrl { get; set; } = "http://127.0.0.1:5190/";
    }

    /// <summary>
    /// This install's setup, read over appsettings.json's (same shape, "Delta" section): who the user is, their addresses,
    /// calendars and mail. Kept in Delta's folder (<see cref="DataDirectory"/>), never beside the app: a build or a publish
    /// carries none of it, and an update leaves it as it is.
    /// </summary>
    public const string SetupFile = "setup.json";

    /// <summary>Where <see cref="SetupFile"/> is for Delta's folder <paramref name="dataDirectory"/>.</summary>
    public static string SetupPath(string dataDirectory) => Path.Combine(dataDirectory, SetupFile);

    /// <summary>
    /// Reads <see cref="SetupFile"/> from Delta's folder (<paramref name="dataDirectory"/>; unset: the default) over the
    /// settings files already in <paramref name="config"/>, and under what comes after them (the environment, the command
    /// line), which still win.
    /// </summary>
    public static void AddSetup(IConfigurationBuilder config, string? dataDirectory)
    {
        var setup = new Microsoft.Extensions.Configuration.Json.JsonConfigurationSource
        {
            Path = SetupPath(dataDirectory is { Length: > 0 } configured ? configured : DefaultDataDirectory),
            Optional = true,
            ReloadOnChange = false,
        };
        setup.ResolveFileProvider();
        var lastFile = -1;
        for (var i = 0; i < config.Sources.Count; i++)
        {
            if (config.Sources[i] is Microsoft.Extensions.Configuration.Json.JsonConfigurationSource)
            {
                lastFile = i;
            }
        }
        config.Sources.Insert(lastFile + 1, setup);
    }

    /// <summary>Where Kestrel listens. The phone reaches this over the LAN (later: Tailscale).</summary>
    public string Urls { get; set; } = "http://0.0.0.0:5180";

    /// <summary>
    /// Whose Delta this is on an install with several people (docs/architecture/household.md): their id
    /// (<see cref="Door.PersonId"/>), or empty for whoever runs the install. On the command line of that person's service.
    /// </summary>
    public string Person { get; set; } = "";

    /// <summary>Whether this is the Delta of whoever runs the install: only it manages the server and holds the model key.</summary>
    public bool RunsInstall => Person.Length == 0;

    /// <summary>The install's own data folder: this Delta's, or for another person's Delta, the one theirs is inside.</summary>
    public string InstallDirectory => _installDirectory ?? DataDirectory;

    private string? _installDirectory;

    /// <summary>Whose daily limit this process's Claude counts in (<see cref="DailyLimit"/>); null: nobody's. A workspace's is set as it starts.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Metered? Metered
    {
        get => _metered ?? (RunsInstall ? null : new Metered(InstallDirectory, Person, ""));
        set => _metered = value;
    }

    private Metered? _metered;

    /// <summary>
    /// Makes this another person's Delta: its own folder inside the install's, and from the install only what the machine
    /// shares (the model key to read, the GPU's queue, the updates). <see cref="DataDirectory"/> is the install's until then.
    /// </summary>
    public void UsePerson(string person)
    {
        if (!Door.PersonId.IsValid(person))
        {
            throw new InvalidOperationException($"\"{person}\" isn't a person's id: lowercase letters and digits, up to 20.");
        }
        var install = Path.GetFullPath(DataDirectory);
        MachineDirectory = Path.GetFullPath(MachinePath);
        AnthropicKeyFile = Path.GetFullPath(DataPath(AnthropicKeyFile));
        Person = person;
        _installDirectory = install;
        DataDirectory = Door.DoorPlan.PersonFolder(install, person);
    }

    /// <summary>
    /// Default provider at first start: "anthropic" (Claude, uses API credit) or
    /// "ollama" (local model on the home server's GPU). After that the model is
    /// chosen in the app and saved in model.json (see <see cref="ModelSelection"/>).
    /// </summary>
    public string Provider { get; set; } = "anthropic";

    public bool UseOllama => Provider.Equals("ollama", StringComparison.OrdinalIgnoreCase);

    public string OllamaUrl { get; set; } = Unconfigured.OllamaUrl;

    /// <summary>
    /// The local model addresses (Ollama) this process depends on, which <see cref="LocalModelWatch"/> checks: by default
    /// <see cref="OllamaUrl"/> (its embeddings, and its model when <see cref="Provider"/> is ollama) when one is set. A workspace
    /// sets its own (its local model and where its text is embedded, which its settings can change while it runs).
    /// </summary>
    public Func<IReadOnlyList<string>>? LocalModelsNow { get; set; }

    /// <summary>The local model addresses to check now (<see cref="LocalModelsNow"/>); none when there's no local model.</summary>
    public IReadOnlyList<string> LocalModels() =>
        [.. (LocalModelsNow?.Invoke() ?? (OllamaUrl is { Length: > 0 } url ? [url] : []))
            .Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u.TrimEnd('/')).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Local model for both the planner and background jobs (the one HA already keeps loaded).</summary>
    public string OllamaModel { get; set; } = "ministral-3:3b";

    /// <summary>The Claude planner model. Haiku is fast; Sonnet is stronger.</summary>
    public string Model { get; set; } = "claude-haiku-5-5";


    /// <summary>"low", "medium", "high" or empty for the model default. Low keeps voice replies quick.</summary>
    public string Effort { get; set; } = "low";

    public int MaxTokensPerReply { get; set; } = 1024;

    /// <summary>
    /// Effort when working something out (a conversation using the number tools, <see cref="DeltaTools.WorkingOut"/>): the
    /// arithmetic and what-ifs need the model to think, which the quick voice-reply effort skips.
    /// </summary>
    public string WorkingEffort { get; set; } = "high";

    /// <summary>The reply's token cap when working something out (the thinking counts toward it).</summary>
    public int WorkingMaxTokens { get; set; } = 16000;

    /// <summary>
    /// A reply that hits its token cap (thinking used it all, or the answer was cut off) is asked again once with this cap,
    /// streamed, rather than shown cut off or empty.
    /// </summary>
    public int RetryMaxTokens { get; set; } = 48000;

    /// <summary>Chat: stop answering with Claude for the rest of the day past this many tokens (input + output).</summary>
    public long DailyTokenBudget { get; set; } = 3_000_000;

    /// <summary>
    /// When you're the only one home (<see cref="AtHome"/>), whoever asks at a voice device in a room is you, without a tap;
    /// not while <see cref="GuestsOver"/>.
    /// </summary>
    public bool OnlyMeHome { get; set; } = true;

    /// <summary>Guests are over: being the only one Home Assistant sees at home doesn't make a voice device yours.</summary>
    public bool GuestsOver { get; set; }

    /// <summary>When that was last said. The newest counts for everyone who shares the house (<see cref="Delta.Door.HouseholdShare"/>).</summary>
    public DateTimeOffset? GuestsSaid { get; set; }

    /// <summary>The shared bodies that are always yours (<see cref="SharedBody.Key"/>), and what each is called.</summary>
    public IReadOnlyDictionary<string, string> MyBodies { get; set; } = new Dictionary<string, string>();

    /// <summary>Guests at shared devices, together: past this many tokens a day they get no more answers, and yours go on.</summary>
    public long GuestDailyTokenBudget { get; set; } = 300_000;

    /// <summary>
    /// Background reading (email, texts, bookings, meeting notes): past this many tokens a day, reading
    /// moves to the local model until midnight. Separate from chat, so a big backfill never locks you
    /// out of talking to Delta.
    /// </summary>
    public long BackgroundDailyTokenBudget { get; set; } = 3_000_000;

    public string HomeAssistantUrl { get; set; } = Unconfigured.HomeAssistantUrl;

    /// <summary>Monarch's MCP connector (the user's finances; <see cref="Monarch"/>). Connected from the website's Settings.</summary>
    public string MonarchUrl { get; set; } = "https://api.monarch.com/mcp";

    /// <summary>
    /// The Monarch accounts read, by id; null: all of them. When only some are, the budget (the whole household's) isn't read.
    /// </summary>
    public string[]? MonarchAccounts { get; set; }

    /// <summary>The cash plan (<see cref="CashPlanner"/>): what should always be left in the spending accounts.</summary>
    public double CashCushion { get; set; } = 500;

    /// <summary>The cash plan looks this many days ahead (a whole month and the start of the next).</summary>
    public int CashPlanDays { get; set; } = 35;

    /// <summary>
    /// Holds delta.db, the secret files, this install's setup (<see cref="SetupFile"/>) and the workspaces' folders on this
    /// server (workspaces\&lt;name&gt;). Locked down to SYSTEM + Administrators (install-service.ps1, which writes it into the
    /// app's appsettings.json). Best kept where Windows Defender doesn't scan every write while the machine is busy: a scan of
    /// delta.db-wal once held one commit for 24 seconds, and every other writer timed out ("database is locked").
    /// </summary>
    public string DataDirectory { get; set; } = DefaultDataDirectory;

    /// <summary>Delta's folder when nothing says otherwise: ProgramData\Delta.</summary>
    public static readonly string DefaultDataDirectory =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Delta");

    /// <summary>
    /// Delta's folder on this server as the app's own appsettings.json names it (Delta:DataDirectory), for what runs before a
    /// host's configuration is read: a workspace finding its folder, the app the workspaces' services run (a copy of Delta's).
    /// </summary>
    public static string ServerDataDirectory() => ServerDataDirectory(Path.Combine(AppContext.BaseDirectory, "appsettings.json"));

    /// <summary>
    /// Delta's options on this server, as its app's appsettings.json and its setup (<see cref="SetupFile"/> in its folder) have
    /// them: for what reads them outside Delta, like moving its data into a workspace.
    /// </summary>
    public static DeltaOptions OnThisServer()
    {
        var appsettings = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        return new ConfigurationBuilder().AddJsonFile(appsettings, optional: true)
            .AddJsonFile(SetupPath(ServerDataDirectory(appsettings)), optional: true).Build()
            .GetSection("Delta").Get<DeltaOptions>() ?? new DeltaOptions();
    }

    /// <summary>This app's own appsettings.json alone: a workspace can't read the install's setup, which is Delta's.</summary>
    public static DeltaOptions OfThisApp() =>
        new ConfigurationBuilder().AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: true).Build()
            .GetSection("Delta").Get<DeltaOptions>() ?? new DeltaOptions();

    /// <summary>Delta:DataDirectory in this settings file, else <see cref="DefaultDataDirectory"/>.</summary>
    public static string ServerDataDirectory(string settings)
    {
        try
        {
            if (File.Exists(settings)
                && System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(settings), documentOptions: new()
                    { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true })?["Delta"]?["DataDirectory"]
                    is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var configured) && configured.Length > 0)
            {
                return configured;
            }
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            // unreadable: the default
        }
        return DefaultDataDirectory;
    }

    public string AnthropicKeyFile { get; set; } = "anthropic-key.txt";

    /// <summary>A workspace whose Claude is a company's Microsoft Foundry: where, and what its models are deployed as. Null: the key above.</summary>
    public FoundryAccess? Foundry { get; set; }
    public string HomeAssistantTokenFile { get; set; } = "ha-token.txt";

    /// <summary>Optional Google Maps Platform key (Routes API): live traffic and real-time transit for "time to leave".</summary>
    public string GoogleMapsKeyFile { get; set; } = "google-maps-key.txt";

    /// <summary>The message bridge service on this machine (DeltaBridge: Google Messages and Messenger), its control API.</summary>
    public string BridgeUrl { get; set; } = Unconfigured.BridgeUrl;

    /// <summary>The bridge's folder (its key, bridge-key.txt): empty is <c>bridge</c> in the data directory.</summary>
    public string BridgeDirectory { get; set; } = "";

    /// <summary>
    /// The machine's own folder, shared by Delta and every workspace on the machine (its queue for the GPU): empty is
    /// <c>machine</c> in the data directory. A workspace gets Delta's (<see cref="Workspaces.Spoke.WorkspaceEngine.Options"/>).
    /// </summary>
    public string MachineDirectory { get; set; } = "";

    public string MachinePath => MachineDirectory is { Length: > 0 } d ? d : DataPath("machine");

    /// <summary>
    /// The key the bridge shares with whoever manages it (only that account can read it); under its old name until the bridge
    /// has started once since it was renamed.
    /// </summary>
    public string BridgeKeyPath
    {
        get
        {
            var dir = BridgeDirectory is { Length: > 0 } d ? d : DataPath("bridge");
            var path = Path.Combine(dir, "bridge-key.txt");
            var old = Path.Combine(dir, Data.Conversion.OldFileNames.BridgeKey);
            return !File.Exists(path) && File.Exists(old) ? old : path;
        }
    }

    /// <summary>
    /// Calendars Delta reads: Home Assistant's (calendar.*), or one read from its secret iCal address ("ical:work", one of
    /// <see cref="IcalCalendars"/>). The first of Home Assistant's is where it creates events (an iCal one is read only).
    /// </summary>
    public string[] Calendars { get; set; } = [];

    /// <summary>
    /// The calendars read from their secret iCal address, by name ("work" is "ical:work" in <see cref="Calendars"/>,
    /// <see cref="SharedCalendars"/> or <see cref="BirthdayCalendars"/>), each address a secret (<see cref="ReadSecret"/>).
    /// </summary>
    public Dictionary<string, string> IcalCalendars { get; set; } = [];

    /// <summary>The prefix of a calendar read from its iCal address (<see cref="IcalCalendars"/>).</summary>
    public const string IcalPrefix = "ical:";

    /// <summary>
    /// This process's own compartment (docs/orchestrator.md): "personal" for Delta, the workspace's name in a workspace.
    /// Everything it reads belongs to it, unless a mailbox or calendar names another (<see cref="MailAccountOptions.Workspace"/>,
    /// <see cref="CalendarWorkspaces"/>).
    /// </summary>
    public string Compartment { get; set; } = "personal";

    /// <summary>
    /// Which process this is: a workspace's engine, which reads its own sources into its own data (true), or Delta, only the
    /// orchestrator (false, set as Delta starts; docs/orchestrator.md). Delta reads no source itself: the engine's pages go
    /// to the workspace they're for, <see cref="DefaultWorkspace"/> unless the request names another (<c>?in=</c>).
    /// </summary>
    public bool Engine { get; set; } = true;

    /// <summary>
    /// The desks (specialists, by name) this engine runs; null runs every one there is. A workspace runs only the ones it's
    /// given (Settings → Workspaces → Desks): Personal's finance desk reads Personal's money, not another workspace's.
    /// </summary>
    public string[]? Desks { get; set; }

    /// <summary>The workspace a page or tool is for when nothing says which: Personal, the first one. The user's own things.</summary>
    public string DefaultWorkspace { get; set; } = "personal";

    /// <summary>
    /// The workspace the house is in (Home Assistant, the shopping list), when that isn't <see cref="DefaultWorkspace"/>: the
    /// shared Household one (docs/architecture/household.md; Settings → Delta). What's whose: <see cref="WhereThingsGo"/>.
    /// </summary>
    public string? HouseWorkspace { get; set; }

    /// <summary>Whether the house has a workspace of its own, apart from the user's own things.</summary>
    public bool HasHouse => HouseWorkspace is { Length: > 0 } house && house != DefaultWorkspace;

    /// <summary>The workspace the house is in: its own, else the default.</summary>
    public string House => HasHouse ? HouseWorkspace! : DefaultWorkspace;

    /// <summary>The checks across workspaces the user turned off (<see cref="Watchtower.JoiningKinds"/>; Settings → Delta).</summary>
    public InsightKind[] JoiningChecksOff { get; set; } = [];

    /// <summary>
    /// How much each workspace may interrupt, by name (<see cref="DeltaSettings.AttentionLevels"/>; Settings → Workspaces →
    /// Attention): "nudge" turns its interrupts into nudges through the caps, "quiet" shows everything quietly. Unset: as it asks.
    /// </summary>
    public Dictionary<string, string> WorkspaceAttention { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Calendars (of <see cref="Calendars"/>) that belong to another workspace, by entity: { "calendar.hgc": "hgc" }.</summary>
    public Dictionary<string, string> CalendarWorkspaces { get; set; } = [];

    /// <summary>
    /// What this process's model may see besides its own compartment, e.g. ["delta:name", "delta:lessons"] for a workspace.
    /// Null in Delta, whose clearance comes from its workspaces (Compartments.ModelGate).
    /// </summary>
    public string[]? ModelClearance { get; set; }

    /// <summary>When set, read instead of <see cref="ModelClearance"/> at each call (a workspace's follows its settings).</summary>
    public Func<string[]>? ModelClearanceNow { get; set; }

    /// <summary>
    /// How much of each record's content goes to Delta's picture: "full" (Delta's own engine, an Open workspace), "cleaned"
    /// or "structure" (a Sealed one). Structure always goes.
    /// </summary>
    public string PictureOut { get; set; } = "full";

    /// <summary>True for Delta itself and Open workspaces (<c>PictureOut == "full"</c>); false for Sealed workspaces.</summary>
    public bool IsOpenWorkspace => string.Equals(PictureOut, "full", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// In a workspace: it never notifies itself; what it would show goes to Delta as candidates (Picture.OutboxProjector), each
    /// with the channel it asks for, and Delta decides (docs/orchestrator.md, "Attention").
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool NotifiesThroughDelta { get; set; }

    /// <summary>In a Sealed workspace: how long Delta keeps its sealed items (its setting), so its cards are sealed again in time.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int? SealedKeepDays { get; set; }

    /// <summary>In a Sealed workspace: whether its loops' links to yours go to Delta (<see cref="Delta.Workspaces.WorkspaceSettings.LinksCross"/>).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<bool>? LinksOut { get; set; }

    /// <summary>
    /// In Delta's own process: the label of what its picture holds from other workspaces, which anything gathered across
    /// Delta's data may include (<see cref="Delta.Agent.Compartments.Owners.All"/>). Set at startup, never configured.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<Delta.Agent.Compartments.Label>? PictureLabel { get; set; }

    /// <summary>
    /// What its nightly self-tuning covers (docs/orchestrator.md, "Learning"): <c>all</c> (Delta: delivery, memory, and the
    /// rules and re-check threshold from its own corrections and every Open workspace's), <c>none</c> (an Open workspace:
    /// Delta tunes its rules with the others and sends them down), <c>rules</c> (a Sealed workspace: its rules and threshold
    /// from its own corrections only, kept when they measure better). Set at startup, never configured.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<string>? SelfTuneScope { get; set; }

    /// <summary>
    /// Calendars of other people or groups shared with the user, by whose they are ({ "Robin": [...], "the council": [...] }).
    /// Read for planning with them (free evenings, a plan that clashes with theirs, their day in the brief), never as the user's
    /// own plans.
    /// </summary>
    public Dictionary<string, string[]> SharedCalendars { get; set; } = [];

    /// <summary>
    /// Calendars of a shared workspace given to one person there (docs/architecture/household.md, "Giving someone a calendar"):
    /// their own plans on their Delta. One the others may see is among <see cref="SharedCalendars"/> too, under that person's
    /// name; one they may not is nowhere else, so nothing the workspace works out for itself reads it. Set at startup, never
    /// configured.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<GivenCalendar> GivenCalendars { get; set; } = [];

    /// <summary>The calendars that are <paramref name="person"/>'s own plans: everyone's here (<see cref="Calendars"/>), and those given to them.</summary>
    public string[] CalendarsOf(string? person) => person is null || GivenCalendars.Count == 0 ? Calendars
        : [.. Calendars, .. GivenCalendars.Where(g => g.Person == person).Select(g => g.Calendar)];

    /// <summary><see cref="SharedCalendars"/> as <paramref name="person"/> has them: without their own, which aren't someone else's.</summary>
    public Dictionary<string, string[]> SharedCalendarsFor(string? person)
    {
        if (person is null || GivenCalendars.Count == 0)
        {
            return SharedCalendars;
        }
        var own = GivenCalendars.Where(g => g.Person == person).Select(g => g.Calendar).ToHashSet(StringComparer.Ordinal);
        return SharedCalendars.Select(s => (s.Key, Ids: s.Value.Where(id => !own.Contains(id)).ToArray())).Where(s => s.Ids.Length > 0)
            .ToDictionary(s => s.Key, s => s.Ids, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Shared calendars to check against one of the user's own: every event on those calendars of the user's, not only ones that
    /// name them, and their all-day items count (a group's calendar is mostly all-day: { "the council":
    /// ["calendar.jordan_hillsidegardens_org"] }, so HGC's meetings are seen against the council's calendar). Delta without an engine
    /// reads no calendar itself: there a workspace's calendar is named "workspace:{its name}" ({ "the council": ["workspace:hgc"] }),
    /// and the shared calendar is the one a workspace publishes under that name.
    /// </summary>
    public Dictionary<string, string[]> SharedCalendarsAgainst { get; set; } = [];

    /// <summary>The hours "free evenings" looks at, unless asked about others.</summary>
    public string EveningHours { get; set; } = "17:00-22:00";

    /// <summary>
    /// Whether Delta runs the house through Home Assistant: its Assist tools and the house checks (batteries, doors, lights
    /// left on). Off for a workspace whose Home Assistant is only for its calendars and lists.
    /// </summary>
    public bool HomeControl { get; set; } = true;

    /// <summary>
    /// The people (Home Assistant <c>person.*</c> entities) whose coming and going is followed, and who count for "nobody
    /// home". Null: everyone Home Assistant has; empty: no one.
    /// </summary>
    public string[]? PresencePeople { get; set; }

    /// <summary>Whether <paramref name="entity"/> is a person followed (<see cref="PresencePeople"/>).</summary>
    public bool Follows(string entity) => entity.StartsWith("person.", StringComparison.Ordinal) && (PresencePeople is not { } chosen || chosen.Contains(entity));

    /// <summary>HA calendars of contacts' birthdays (Google's "Birthdays" calendar): a backup to the phone's contact sync.</summary>
    public string[] BirthdayCalendars { get; set; } = ["calendar.birthdays"];

    // ---- proactive (Proactive.cs) ----

    /// <summary>Local time of the morning brief ("" = off).</summary>
    public string BriefTime { get; set; } = "07:00";

    /// <summary>Local time of the evening wrap-up and its review ("" = off).</summary>
    public string EveningTime { get; set; } = "20:00";

    /// <summary>Weather in °F (else °C) for the phone-location weather.</summary>
    public bool Fahrenheit { get; set; } = true;

    /// <summary>Trips: be at the airport this long before a flight (the "leave by" nudge).</summary>
    public int AirportArriveMinutes { get; set; } = 90;

    /// <summary>Time to leave: be at a train or bus station this long before it departs.</summary>
    public int StationArriveMinutes { get; set; } = 20;

    /// <summary>Time to leave: be at a restaurant, show or event this long before it starts.</summary>
    public int ArriveEarlyMinutes { get; set; } = 10;

    /// <summary>Time to leave: notify this long before the leave-by time, so there's time to get ready. Quiet hours too.</summary>
    public int LeaveHeadsUpMinutes { get; set; } = 60;

    /// <summary>Trips: typical drive from home to the airport.</summary>
    public int DriveToAirportMinutes { get; set; } = 40;

    /// <summary>No nudges between these local times (scheduled briefs still go out).</summary>
    public string QuietStart { get; set; } = "21:30";
    public string QuietEnd { get; set; } = "07:00";

    /// <summary>
    /// At most this many interruptions a day that Delta decides on itself. What the user asked for and what can't wait (time
    /// to leave, at the store) goes out anyway and counts toward it.
    /// </summary>
    public int DailyNudgeBudget { get; set; } = 3;


    /// <summary>Mail accounts Delta triages (IMAP with an app password each). Empty until configured.</summary>
    public List<MailAccountOptions> MailAccounts { get; set; } = [];


    public int MailPollMinutes { get; set; } = 3;

    /// <summary>On the first sync of an account, look back this many days.</summary>
    public int MailBackfillDays { get; set; } = 7;

    /// <summary>How much of a meeting's notes/transcript the extractor sees.</summary>
    public int MeetingMaxChars { get; set; } = 12000;

    /// <summary>How much of each email body the classifier sees.</summary>
    public int MailMaxBodyChars { get; set; } = 4000;

    /// <summary>
    /// "ollama" (default: email bodies never leave the house) or "anthropic" (Haiku; better judgment).
    /// Either way the classifier has no tools and returns a fixed JSON schema.
    /// </summary>
    public string MailTriageProvider { get; set; } = "ollama";

    /// <summary>
    /// Provider for open-loop extraction from meeting notes, texts and voicemail transcripts:
    /// "anthropic" (Haiku; much better at "only what involves the user") or "ollama". Email triage
    /// and sent-mail checks use <see cref="MailTriageProvider"/>.
    /// </summary>
    public string LoopExtractionProvider { get; set; } = "anthropic";

    /// <summary>Ollama model for triage; empty = <see cref="OllamaModel"/> (avoids swapping models on the 6 GB GPU).</summary>
    public string MailTriageModel { get; set; } = "";

    /// <summary>
    /// Home Assistant to-do lists Delta can read, add to and check off, by the name the model uses. The shopping list isn't
    /// one: it's Delta's own (<see cref="Shopping"/>).
    /// </summary>
    public Dictionary<string, string> TodoLists { get; set; } = new()
    {
        ["notes"] = "todo.notes",
        ["reminders"] = "todo.reminders",
    };

    /// <summary>
    /// The list <paramref name="name"/> means, by the names set up here. No name, or just "tasks", is no particular list: the
    /// reminders, or the first there is. Null: there's no such list.
    /// </summary>
    public (string Name, string Entity)? TodoList(string? name)
    {
        var wanted = name?.Trim().ToLowerInvariant() ?? "";
        if (TodoLists.TryGetValue(wanted, out var entity))
        {
            return (wanted, entity);
        }
        if (wanted is not ("" or "tasks") || TodoLists.Count == 0)
        {
            return null;
        }
        return TodoLists.TryGetValue("reminders", out var reminders) ? ("reminders", reminders) : (TodoLists.First().Key, TodoLists.First().Value);
    }

    /// <summary>
    /// A Home Assistant to-do list whose items are moved onto Delta's shopping list (then taken off it), so things added with
    /// HA's app, by voice or by someone else still land on the list. Empty: none.
    /// </summary>
    public string ShoppingInbox { get; set; } = "todo.shopping_list";


    /// <summary>
    /// Who the user is: their names, time zone, addresses and post office. Not setup: what Delta knows, from its database
    /// (<see cref="YouStore"/>) in Delta's process, as Delta sent it in a workspace's.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public You You { get; set; } = new();

    /// <summary>This machine's time zone, by its IANA id where it has one.</summary>
    public static string MachineTimeZone() =>
        TimeZoneInfo.Local.HasIanaId ? TimeZoneInfo.Local.Id
        : TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out var iana) ? iana
        : TimeZoneInfo.Local.Id;


    /// <summary>Model for background work: topic-shift checks and packaging topics into memories.</summary>
    public string BackgroundModel { get; set; } = "claude-haiku-5-5";

    /// <summary>
    /// Questions from these sources first go to Home Assistant's built-in intent agent, which answers
    /// "turn off the kitchen lights" or "what's the weather like" in about 0.1 s without a model. Delta
    /// thinks only when HA doesn't understand. "watch" covers the watch and the phone's voice asks. Empty
    /// turns it off. (The phone used to do this itself, holding an HA token; now only Delta talks to HA.)
    /// </summary>
    public string[] HomeCommandsFirst { get; set; } = ["watch"];

    /// <summary>A new message after this long without any starts a new topic.</summary>
    public double TopicIdleHours { get; set; } = 2;

    /// <summary>A topic this long gets packaged and a fresh one started.</summary>
    public int TopicMaxMessages { get; set; } = 40;

    /// <summary>How many recent topic titles go into every request.</summary>
    public int RecentTopicsInContext { get; set; } = 3;

    /// <summary>Local Ollama embedding model for Notebook retrieval.</summary>
    public string EmbeddingModel { get; set; } = "embeddinggemma";

    /// <summary>Minimum similarity (0-1) for a fact or memory to be pulled into context (embeddinggemma: relevant ≈ 0.35-0.5, unrelated &lt; 0.2).</summary>
    public double MemoryMinScore { get; set; } = 0.22;

    /// <summary>
    /// How many of the user's past judgements (loops marked done, not mine, reopened) go with each extraction, the
    /// most similar ones; 0 turns learning from corrections off.
    /// </summary>
    public int CorrectionExamples { get; set; } = 6;

    /// <summary>
    /// Minimum similarity for a past judgement to be used as an example. Measured on real loops (2026-11-27):
    /// embeddinggemma's sentence-similarity scores average 0.62 between any two loops, 0.69 at the 90th percentile.
    /// </summary>
    public double CorrectionMinScore { get; set; } = 0.55;

    /// <summary>How often the watchtower's checks run (schedule, trips, birthdays, texts, bills, home), in minutes.</summary>
    public int WatchtowerMinutes { get; set; } = 15;

    /// <summary>
    /// The model for the specialists (the daily review, the finance, travel and people desks) unless a definition names its
    /// own: a call or a few a day each, worth a stronger model than the background one. (The review's time is in
    /// <c>specialists/review.md</c>.)
    /// </summary>
    public string InsightModel { get; set; } = "claude-sonnet-5-5";

    /// <summary>Home Assistant battery sensors at or under this percent are reported (phones and tablets aren't).</summary>
    public int LowBatteryPercent { get; set; } = 15;

    /// <summary>When the user marks something "not for me": how many of the most similar open loops are re-checked.</summary>
    public int ReviewNearest { get; set; } = 8;

    /// <summary>...and how similar they must be (above the 90th percentile of any two loops).</summary>
    public double ReviewMinScore { get; set; } = 0.70;

    /// <summary>Cap on pinned facts in the always-loaded core, in characters (~4 chars per token).</summary>
    public int PinnedCoreMaxChars { get; set; } = 6000;

    // ---- reflection: what Delta proposes to learn (Reflection.cs, Suggestions.cs) ----

    /// <summary>When the nightly reflection runs (local time; any time in the 3 hours after), before the review and the brief.</summary>
    public string ReflectionTime { get; set; } = "03:30";

    /// <summary>The model that reflects: one call a night, worth a stronger model than the background one.</summary>
    public string ReflectionModel { get; set; } = "claude-sonnet-5-5";

    /// <summary>At most this many facts (About you) per reflection...</summary>
    public int ReflectionMaxFacts { get; set; } = 6;

    /// <summary>...and this many lessons (How I work).</summary>
    public int ReflectionMaxLessons { get; set; } = 3;

    /// <summary>With this many suggestions waiting for the user, Delta doesn't propose more.</summary>
    public int SuggestionsMaxPending { get; set; } = 15;

    /// <summary>A high-confidence suggestion left this many days without an answer expires (and isn't proposed again).</summary>
    public int SuggestionDays { get; set; } = 30;

    /// <summary>A medium-confidence (inferred) suggestion expires faster so the queue stays fresh.</summary>
    public int SuggestionMediumDays { get; set; } = 14;

    /// <summary>Share of <see cref="BackgroundDailyTokenBudget"/> available to learning/curation/tuning jobs (rest reserved for live triage &amp; watches).</summary>
    public double BackgroundLearningBudgetRatio { get; set; } = 0.75;

    /// <summary>When the weekly memory/lesson/specialist-note curator runs (local time; within 3 hours after).</summary>
    public string CurationTime { get; set; } = "04:00";

    /// <summary>Which day of the week the curator runs.</summary>
    public DayOfWeek CurationDay { get; set; } = DayOfWeek.Sunday;

    /// <summary>A suggestion this similar to something known or already proposed counts as the same (sentence similarity).</summary>
    public double SuggestionDuplicateScore { get; set; } = 0.85;

    /// <summary>Cap on kept lessons in the always-loaded core, in characters.</summary>
    public int LessonsMaxChars { get; set; } = 2500;

    /// <summary>
    /// Tools that would change something outside Delta (alarms, the calendar, lists, the home) only say what they'd do. For
    /// checking which tool a request goes to (<c>Delta.Agent.exe route-check</c>); never on in normal use.
    /// </summary>
    public bool DryRunTools { get; set; }

    // ---- people (People.cs) ----

    /// <summary>When Delta reads the day's new texts and email to learn about the people in them (any time in the 3 hours after).</summary>
    public string PeopleTime { get; set; } = "03:45";

    // ---- packages and the post office (Packages.cs) ----

    /// <summary>How long the post office holds a package or signature mail before sending it back (USPS: 15 days).</summary>
    public int PickupHoldDays { get; set; } = 15;


    // ---- self-tuning: settings Delta measures and changes (SelfTuning.cs, Tuning.cs) ----

    /// <summary>
    /// Rules for spotting the user's items, added to every loop extractor's prompt (email triage, sent mail, meeting
    /// notes, texts, ingest, the review). Empty until Delta proposes rules that score better on the user's corrections
    /// and the user keeps them.
    /// </summary>
    public string ExtractionGuidance { get; set; } = "";

    /// <summary>
    /// Kinds of nudge Delta no longer pushes (they're still in the brief and on Today): "due", "place", or
    /// "insight:&lt;kind&gt;". Delta adds a kind the user keeps ignoring; the user can undo it.
    /// </summary>
    public List<string> MutedNudges { get; set; } = [];

    /// <summary>
    /// Kinds of nudge sent at most once a day (the rest of that day's go in the brief and on Today): ones the user opens only
    /// now and then. Delta adds a kind by itself; the user can undo it.
    /// </summary>
    public List<string> NudgeLimits { get; set; } = [];

    /// <summary>When the nightly self-tuning runs (local time; any time in the 3 hours after).</summary>
    public string SelfTuneTime { get; set; } = "04:30";

    /// <summary>The item-spotting rules are tried only with at least this many of the user's corrections...</summary>
    public int GuidanceMinLabels { get; set; } = 20;

    /// <summary>...and checked on at most this many of them (each costs two model calls).</summary>
    public int GuidanceMaxTest { get; set; } = 40;

    // ---- what the user saves: meetings, notes, documents, photos (Captures.cs, Transcriber.cs) ----

    /// <summary>How much of one capture's text the reader sees (about 50k tokens); a longer one loses its middle.</summary>
    public int CaptureMaxChars { get; set; } = 200_000;

    /// <summary>The model that reads captures; empty = <see cref="BackgroundModel"/>.</summary>
    public string CaptureModel { get; set; } = "";

    /// <summary>
    /// A long meeting with several speakers (at least <see cref="CaptureLongChars"/> characters and three speakers) is read by
    /// this model instead: who owes whom across an hour of ten people is where the background model slips. Empty: no exception.
    /// </summary>
    public string CaptureLongModel { get; set; } = "claude-sonnet-5-5";

    public int CaptureLongChars { get; set; } = 15_000;

    /// <summary>How close in meaning two open loops must be (sentence similarity) for the model to be asked whether they're one task (<see cref="LoopMerge"/>).</summary>
    public double LoopMergeScore { get; set; } = 0.72;

    /// <summary>The least a passage scores (by meaning, plus a little for matching words) to come up in a search.</summary>
    public double CaptureMinScore { get; set; } = 0.3;

    /// <summary>Python with faster-whisper; empty = the wake-word training's venv (<see cref="WakeWordWork"/>).</summary>
    public string TranscribePython { get; set; } = "";

    /// <summary>
    /// Where Whisper's models are kept (HF_HOME); empty = the wake-word training's (<see cref="WakeWordWork"/>\hf-cache), Delta's.
    /// A workspace keeps its own in its folder: model files another account could change aren't loaded into its process.
    /// </summary>
    public string TranscribeCache { get; set; } = "";

    public string TranscribeCachePath => TranscribeCache is { Length: > 0 } c ? c : Path.Combine(WakeWordWork, "hf-cache");

    /// <summary>The Whisper model: "turbo" (large-v3-turbo: accurate, about half real time on the GTX 1060) or "small.en" (faster).</summary>
    public string TranscribeModel { get; set; } = "turbo";

    /// <summary>The Whisper model for what you say to the desktop app (<see cref="Ears"/>): small, since you wait for it and it stays loaded.</summary>
    public string ListenModel { get; set; } = "small.en";

    /// <summary>"auto" (the GPU if it can, else the CPU), "cuda" or "cpu".</summary>
    public string TranscribeDevice { get; set; } = "auto";

    // ---- "hey Delta" retraining (WakeWordTrainer.cs) ----

    /// <summary>
    /// The training work folder: the Python venv, openWakeWord and the prepared synthetic data (wakeword/README.md). Unset:
    /// wakeword-training in Delta's folder.
    /// </summary>
    public string WakeWordWork
    {
        get => _wakeWordWork is { Length: > 0 } work ? work : Path.Combine(DataDirectory, "wakeword-training");
        set => _wakeWordWork = value;
    }

    private string _wakeWordWork = "";

    /// <summary>The wakeword/ scripts (retrain.py and its config). Unset: the copy published with Delta.</summary>
    public string WakeWordScripts
    {
        get => _wakeWordScripts is { Length: > 0 } scripts ? scripts : Path.Combine(AppContext.BaseDirectory, "wakeword");
        set => _wakeWordScripts = value;
    }

    private string _wakeWordScripts = "";

    /// <summary>The model the phone ships with, the starting "current" model before any retraining. Unset: the copy published with Delta.</summary>
    public string WakeWordBundledModel
    {
        get => _wakeWordBundledModel is { Length: > 0 } model ? model : Path.Combine(AppContext.BaseDirectory, "wakeword", "hey_delta.onnx");
        set => _wakeWordBundledModel = value;
    }

    private string _wakeWordBundledModel = "";

    public string DataPath(string file) => Path.IsPathRooted(file) ? file : Path.Combine(DataDirectory, file);

    /// <summary>Where secrets come from instead of files (a workspace's are DPAPI-protected: <see cref="UseSecrets"/>).</summary>
    private Func<string, string?>? _secrets;

    /// <summary>A workspace reads its secrets (model key, Home Assistant token, app passwords) by name from its own store.</summary>
    public void UseSecrets(Func<string, string?> source) => _secrets = source;

    /// <summary>
    /// A secret by its file name (<see cref="AnthropicKeyFile"/>, a mail account's <see cref="MailAccountOptions.PasswordFile"/>…):
    /// from the workspace's store when there is one, else the file in the data directory. Null when there isn't one. Delta
    /// without an engine holds only its own model key (<see cref="Holds"/>): every service's credentials are a workspace's, so a
    /// copy it still has (from before the move) is never read.
    /// </summary>
    public string? ReadSecret(string file)
    {
        if (string.IsNullOrWhiteSpace(file) || !Holds(file))
        {
            return null;
        }
        var value = _secrets is { } source ? source(file)
            : File.Exists(DataPath(file)) ? File.ReadAllText(DataPath(file)) : null;
        return value?.Trim() is { Length: > 0 } v ? v : null;
    }

    /// <summary>
    /// Whether this process may hold the secret <paramref name="file"/>: a workspace (its own store) or Delta with an engine any,
    /// Delta without one only its model key (docs/orchestrator.md, "Connectors").
    /// </summary>
    public bool Holds(string file) => Engine || _secrets is not null || IsModelKey(file);

    /// <summary>Whether <paramref name="file"/> is Delta's own model key (<see cref="AnthropicKeyFile"/>), the one secret it keeps.</summary>
    public bool IsModelKey(string file) =>
        string.Equals(Path.GetFileName(file), Path.GetFileName(AnthropicKeyFile), StringComparison.OrdinalIgnoreCase);

    /// <summary>Where a missing secret goes, for saying so.</summary>
    public string SecretWhere(string file) => _secrets is null ? DataPath(file) : $"the workspace's secret \"{file}\"";

    /// <summary>Every address that is the user's: the accounts read here and their others (<see cref="Delta.Agent.You.Emails"/>).</summary>
    public HashSet<string> MyAddresses() =>
        MailAccounts.Select(a => a.Address).Concat(You.Emails).Where(a => a.Length > 0)
            .Select(a => a.Trim().ToLowerInvariant()).ToHashSet();
}

/// <summary>One mailbox. The app password lives in a file in the data directory, never in appsettings.</summary>
public sealed class MailAccountOptions
{
    /// <summary>Short name the user and the model use: "personal", "hgc".</summary>
    public string Name { get; set; } = "";

    public string Address { get; set; } = "";

    public string ImapHost { get; set; } = "imap.gmail.com";

    public int ImapPort { get; set; } = 993;

    /// <summary>File (in the data directory) holding the app password, e.g. gmail-personal-app-password.txt.</summary>
    public string PasswordFile { get; set; } = "";

    /// <summary>The workspace this mailbox belongs to, when it isn't this process's own (<see cref="DeltaOptions.Compartment"/>).</summary>
    public string? Workspace { get; set; }

    /// <summary>Gmail supports labels (X-GM-LABELS) and categories; other IMAP servers get folder-less triage only.</summary>
    public bool IsGmail => ImapHost.Contains("gmail", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The folder read (a Gmail label is a folder too). Another folder of the same mailbox is its own entry with its own name,
    /// sharing the address and password (<see cref="ReadsSent"/> on one of them only).
    /// </summary>
    public string Folder { get; set; } = "INBOX";

    /// <summary>Whether this entry also reads the mailbox's Sent folder (replies, what's awaited): one entry per mailbox.</summary>
    public bool ReadsSent { get; set; } = true;

    public bool IsInbox => Folder.Equals("INBOX", StringComparison.OrdinalIgnoreCase);
}

/// <summary>One of the processes that use the server's Claude key for another person there.</summary>
/// <param name="Install">The install's data folder.</param>
/// <param name="Person">Whose limit it counts in.</param>
/// <param name="Workspace">The workspace; "" for their Delta.</param>
public sealed record Metered(string Install, string Person, string Workspace);

/// <summary>A calendar of a shared workspace given to one person there.</summary>
/// <param name="Calendar">Which: a Home Assistant calendar, or an iCal one ("ical:robin").</param>
/// <param name="Person">Whose it is: a member's id, "" for whoever runs the workspace.</param>
public sealed record GivenCalendar(string Calendar, string Person);

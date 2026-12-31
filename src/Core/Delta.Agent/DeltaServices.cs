using Delta.Workspaces;

namespace Delta.Agent;

/// <summary>
/// Delta's services, shared by Delta itself and by a workspace (<c>workspace --name</c>), which runs the same engine on its
/// own data and options. What runs in the background is separate (<see cref="AddBackground"/>): a workspace starts only
/// its own part of it.
/// </summary>
public static class DeltaServices
{
    public static void Add(IServiceCollection services, DeltaOptions options)
    {
        services.AddSingleton(options);

        services.AddSingleton<Secrets>();

        services.AddSingleton<Store>();

        services.AddSingleton<ThreadStore>();

        services.AddSingleton<ThreadLock>();

        services.AddHttpClient<HomeAssistant>();

        services.AddSingleton<MemoryIndex>();

        services.AddSingleton<Contacts>();

        services.AddSingleton<Delta.Agent.Compartments.Owners>();
        services.AddSingleton<Delta.Agent.Compartments.ModelGate>();
        // Records for Delta's picture (docs/orchestrator.md): what this process knows, by kind; the publisher sends what changed.
        services.AddSingleton(sp => Delta.Agent.Picture.MatchTokens.From(sp.GetRequiredService<DeltaOptions>()));
        services.AddSingleton<Delta.Agent.Picture.RecordShape>();
        services.AddSingleton<Delta.Agent.Picture.IProjector, Delta.Agent.Picture.LoopProjector>();
        services.AddSingleton<Delta.Agent.Picture.IProjector, Delta.Agent.Picture.EventProjector>();
        services.AddSingleton<Delta.Agent.Picture.IProjector, Delta.Agent.Picture.SharedEventProjector>();
        services.AddSingleton(new HouseCalendars(options));  // a workspace several people share says who they are (WorkspaceEngine)
        services.AddSingleton<Delta.Agent.Picture.IProjector, HouseCalendarProjector>();
        services.AddSingleton<CalendarSource>();
        services.AddSingleton(new HouseTrips(options));
        foreach (var going in new[] { true, false })
        {
            services.AddSingleton<Delta.Agent.Picture.IProjector>(sp => new HouseTripProjector(sp.GetRequiredService<HouseTrips>(),
                sp.GetRequiredService<Delta.Agent.Compartments.Owners>(), sp.GetRequiredService<Delta.Agent.Picture.RecordShape>(), going));
        }
        services.AddSingleton(new HouseDeliveries(options));
        services.AddSingleton<Delta.Agent.Picture.IProjector, HouseDeliveryProjector>();
        services.AddSingleton(new HousePeople(options));
        services.AddSingleton<Delta.Agent.Picture.IProjector, HousePersonProjector>();
        services.AddSingleton(new HouseGoals(options));
        services.AddSingleton<Delta.Agent.Picture.IProjector, HouseGoalProjector>();
        services.AddSingleton<Delta.Agent.Picture.IProjector, Delta.Agent.Picture.BookingProjector>();
        services.AddSingleton<Delta.Agent.Picture.IProjector, Delta.Agent.Picture.MessageProjector>();
        services.AddSingleton<Delta.Agent.Picture.IProjector, Delta.Agent.Picture.NoticeProjector>();
        services.AddSingleton<Delta.Agent.Picture.IProjector, Delta.Agent.Picture.PackageProjector>();
        services.AddSingleton<Delta.Agent.Picture.IProjector, Delta.Agent.Picture.NoteProjector>();
        services.AddSingleton(sp => new HouseFacts(options, () => sp.GetService<Delta.Agent.Picture.Publisher>()?.Poke()));
        services.AddSingleton<Delta.Agent.Picture.IProjector, Delta.Agent.Picture.HouseFactProjector>();
        services.AddSingleton<Delta.Agent.Picture.IProjector, Delta.Agent.Picture.ActivityProjector>();
        services.AddSingleton<Delta.Agent.Picture.IProjector, Delta.Agent.Picture.InsightProjector>();
        services.AddSingleton<Delta.Agent.Picture.IProjector, Delta.Agent.Picture.PersonProjector>();
        services.AddSingleton<Delta.Agent.Picture.IProjector, Delta.Agent.Picture.HealthProjector>();
        services.AddSingleton<Delta.Agent.Picture.IProjector, Delta.Agent.Picture.UsageProjector>();
        services.AddSingleton<Delta.Agent.Picture.IProjector, Delta.Agent.Picture.PatternProjector>();
        services.AddSingleton<Delta.Agent.Picture.IProjector, Delta.Agent.Picture.ActionProjector>();
        services.AddSingleton<Delta.Agent.Picture.IProjector, Delta.Agent.Picture.WellnessProjector>();
        services.AddSingleton<Delta.Agent.Picture.Publisher>();
        services.AddSingleton<Delta.Agent.Picture.CommandApplier>();
        services.AddSingleton<Quarantine>();

        services.AddSingleton<Loops>();

        services.AddSingleton<Feedback>();
        // Every change, who made it, and putting one back (Changes/).
        services.AddSingleton<ChangeLog>();
        services.AddSingleton<IChangeReverter, TuningReverter>();
        services.AddSingleton<IChangeReverter, ChatModelReverter>();
        if (options.Engine)
        {
            services.AddSingleton<IChangeReverter, HealthDayReverter>();
            services.AddSingleton<IChangeGuard, WorkoutGuard>();
        }
        services.AddSingleton<IChangeReverter, DeskBriefReverter>();

        services.AddSingleton<Corrections>();

        services.AddSingleton<Insights>();

        services.AddSingleton<Watches>();

        services.AddSingleton<Activity>();

        services.AddSingleton<Shopping>();

        services.AddSingleton<Patterns>();

        services.AddSingleton<Tuning>(sp => new Tuning(options, sp));

        services.AddSingleton<ComputeRouter>();

        services.AddSingleton<ToolVocabulary>();

        services.AddSingleton<SpecialistTuner>();

        services.AddSingleton<Routines>();

        services.AddSingleton<GoogleCalendar>(sp => new GoogleCalendar(options, log: sp.GetRequiredService<ILogger<GoogleCalendar>>()));

        services.AddSingleton<IActionExecutor>(sp => new LocalActionExecutor(
            () => sp.GetRequiredService<DeltaTools>(),
            () => sp.GetService<MailOutbox>(),
            sp.GetService<GoogleCalendar>(),
            sp.GetService<ReplyDrafts>(),
            sp.GetService<Outbox>()));

        services.AddSingleton<Actions>();

        services.AddSingleton<ActionDispatcher>();

        services.AddSingleton<MailOutbox>();

        services.AddSingleton<Playbooks>();

        services.AddSingleton<PlaybookRunner>();

        services.AddSingleton<Goals>();

        services.AddSingleton<HealthStore>();

        services.AddSingleton<IHealthConnector, GarminConnector>();

        services.AddSingleton<HealthSync>();

        services.AddSingleton<LifeProfile>();

        services.AddSingleton<DesktopPresence>();

        services.AddSingleton<Suggestions>();

        services.AddSingleton<RoutineRunner>();

        services.AddSingleton<SelfTuning>();

        services.AddSingleton<Reflection>();

        services.AddSingleton<Curation>();

        services.AddSingleton<PhoneCommands>();

        services.AddSingleton<MailNotices>();

        services.AddSingleton<Packages>();
        services.AddSingleton<DetailLearner>();

        services.AddSingleton<Monarch>();

        services.AddSingleton<CarrierTracking>();

        // Both refuse a request with no User-Agent (Monarch's firewall answers 403 "You shall not pass").

        services.AddHttpClient("carriers", c =>

        {

            c.Timeout = TimeSpan.FromSeconds(30);

            c.DefaultRequestHeaders.UserAgent.ParseAdd("Delta/1.0 (personal assistant)");

        });

        services.AddHttpClient("monarch", c =>

        {

            c.Timeout = TimeSpan.FromSeconds(90);

            c.DefaultRequestHeaders.UserAgent.ParseAdd("Delta/1.0 (personal assistant)");

        });

        services.AddSingleton<People>();

        services.AddSingleton<Watchtower>();

        services.AddSingleton<MailTriage>();

        services.AddSingleton<LoopIngest>();

        services.AddSingleton<Transcriber>();
        services.AddSingleton<Ears>();

        services.AddSingleton<Captures>();

        services.AddSingleton<Outbox>();

        services.AddSingleton<Places>();

        services.AddSingleton<Errands>();

        services.AddHttpClient("overpass", c =>

        {

            c.BaseAddress = new Uri("https://overpass-api.de/api/");

            c.Timeout = TimeSpan.FromMinutes(4);  // the public server queues requests when busy

            c.DefaultRequestHeaders.UserAgent.ParseAdd("Delta/1.0 (self-hosted personal assistant)");

        });

        services.AddSingleton<Later>();

        services.AddSingleton<Triage>();

        services.AddSingleton<Proactive>();
        services.AddSingleton<Delta.Agent.Picture.IInterrupter>(sp => sp.GetRequiredService<Proactive>());

        services.AddSingleton<DeltaTools>(sp => new DeltaTools(sp.GetRequiredService<HomeAssistant>(), sp.GetRequiredService<ThreadStore>(),

            sp.GetRequiredService<MemoryIndex>(), sp.GetRequiredService<Contacts>(), sp.GetRequiredService<MailTriage>(),

            sp.GetRequiredService<Loops>(), sp.GetRequiredService<Texts>(), sp.GetRequiredService<PersonReminders>(),

            sp.GetRequiredService<Itineraries>(), sp.GetRequiredService<Corrections>(), sp.GetRequiredService<Feedback>(),

            sp.GetRequiredService<PhoneCommands>(), sp.GetRequiredService<Watches>(), sp.GetRequiredService<Activity>(), sp.GetRequiredService<Patterns>(),

            sp.GetRequiredService<Suggestions>(), sp.GetRequiredService<Packages>(), sp.GetRequiredService<People>(), sp.GetRequiredService<MailNotices>(), options,

            sp.GetRequiredService<ReplyDrafts>(), sp.GetRequiredService<Monarch>(), sp.GetRequiredService<MonarchData>(), sp.GetRequiredService<CashPlans>(),

            sp.GetRequiredService<CreditCards>(), sp.GetRequiredService<Specialists>(), sp.GetRequiredService<HomeTools>(), sp.GetRequiredService<PlaceReminders>(),

            sp.GetRequiredService<Shopping>(), sp.GetRequiredService<Errands>(), sp.GetRequiredService<Insights>(), sp.GetRequiredService<Captures>(),

            sp.GetService<WorkspaceHub>(), sp.GetService<Delta.Agent.Picture.Others>(),
            () => sp.GetService<Delta.Agent.Picture.InsightsView>(), () => sp.GetService<Delta.Agent.Picture.IItemCommands>(),
            () => sp.GetService<WorkspaceIngress>(), sp.GetService<DeltaSettings>(), sp.GetService<YouStore>(),
            sp.GetService<GoogleCalendar>(), sp.GetService<MailOutbox>(), sp.GetService<Playbooks>(),
            sp.GetService<Goals>(), sp.GetService<HealthStore>(), sp.GetService<Directions>(), sp.GetService<ListPlaces>(), sp.GetRequiredService<HouseFacts>(),
            sp.GetService<Delta.Agent.Picture.SharingView>(), sp.GetService<IHouseDoers>(),  // a workspace has neither
            options.Engine ? null : () => sp.GetService<Delta.Agent.Picture.Shares>(),
            options.Engine ? null : () => sp.GetService<Delta.Agent.Picture.Hides>(),
            options.Engine ? null : () => sp.GetService<Delta.Agent.Picture.CalendarShares>(), sp.GetService<HouseCalendars>(),
            options.Engine ? null : () => sp.GetService<Delta.Agent.Picture.TripShares>(),
            options.Engine ? null : () => sp.GetService<Delta.Agent.Picture.DeliveryShares>(), sp.GetService<HouseDeliveries>(),
            options.Engine ? null : () => sp.GetService<Delta.Agent.Picture.PersonShares>(),
            options.Engine ? null : () => sp.GetService<Delta.Agent.Picture.GoalShares>()));

        services.AddSingleton<HomeTools>();

        services.AddSingleton<PlaceReminders>();

        services.AddSingleton<MonarchData>();
        services.AddSingleton<SharedMoney>();
        services.AddSingleton<MoneySource>();

        services.AddSingleton<CashPlans>();

        services.AddSingleton<CreditCards>();

        services.AddSingleton<SpecialistSources>();

        services.AddSingleton<SpecialistNotes>();

        services.AddSingleton<Specialists>();

        services.AddSingleton<ReplyDrafts>();

        services.AddSingleton<PersonReminders>();

        services.AddSingleton<Itineraries>();

        services.AddSingleton<CalendarReader>();

        services.AddSingleton<ScheduleView>();

        services.AddSingleton<CalendarPlans>();

        services.AddSingleton<TodaySummary>();

        services.AddSingleton<SourceLinks>();

        services.AddSingleton<Weather>();

        services.AddHttpClient("weather", c =>

        {

            c.BaseAddress = new Uri("https://api.open-meteo.com/");

            c.Timeout = TimeSpan.FromSeconds(20);

            c.DefaultRequestHeaders.UserAgent.ParseAdd("Delta/1.0 (self-hosted personal assistant)");

        });

        services.AddSingleton<Bridges>();

        services.AddHttpClient("bridge", c => { c.BaseAddress = new Uri(options.BridgeUrl); c.Timeout = TimeSpan.FromMinutes(3); });

        services.AddSingleton<Texts>();

        services.AddSingleton<ModelSelection>();

        // The other Deltas on this machine (Door/PeopleEndpoints.cs): one that doesn't answer shouldn't hold up the page.
        services.AddHttpClient(Delta.Door.PeopleEndpoints.Client, c => c.Timeout = TimeSpan.FromSeconds(5))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
        services.AddHttpClient("ollama", c => { c.BaseAddress = new Uri(options.OllamaUrl.TrimEnd('/') + "/"); c.Timeout = TimeSpan.FromMinutes(3); });

        services.AddSingleton<Home>();
        services.AddSingleton<Geo>();

        services.AddHttpClient("nominatim", c =>

        {

            c.BaseAddress = new Uri("https://nominatim.openstreetmap.org/");

            c.Timeout = TimeSpan.FromSeconds(20);

            c.DefaultRequestHeaders.UserAgent.ParseAdd("Delta/1.0 (self-hosted personal assistant)");

        });

        services.AddHttpClient("osrm", c =>

        {

            c.BaseAddress = new Uri("https://routing.openstreetmap.de/");

            c.Timeout = TimeSpan.FromSeconds(20);

            c.DefaultRequestHeaders.UserAgent.ParseAdd("Delta/1.0 (self-hosted personal assistant)");

        });

        services.AddHttpClient("adsb", c =>

        {

            c.BaseAddress = new Uri("https://api.adsb.lol/");

            c.Timeout = TimeSpan.FromSeconds(15);

            c.DefaultRequestHeaders.UserAgent.ParseAdd("Delta/1.0 (self-hosted personal assistant)");

        });

        services.AddHttpClient("weather-archive", c =>

        {

            c.BaseAddress = new Uri("https://archive-api.open-meteo.com/");

            c.Timeout = TimeSpan.FromSeconds(20);

            c.DefaultRequestHeaders.UserAgent.ParseAdd("Delta/1.0 (self-hosted personal assistant)");

        });

        services.AddSingleton<LiveRoutes>();
        services.AddSingleton<Directions>();
        services.AddHttpClient("google-maps-static", c =>
        {
            c.BaseAddress = new Uri("https://maps.googleapis.com/");
            c.Timeout = TimeSpan.FromSeconds(20);
        }).RemoveAllLoggers();  // its address has the key in it (this API takes it no other way), and where you're going
        services.AddHttpClient("google-places", c =>
        {
            c.BaseAddress = new Uri("https://places.googleapis.com/");
            c.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddSingleton<LocalModelWatch>();

        services.AddHttpClient("google-routes", c =>

        {

            c.BaseAddress = new Uri("https://routes.googleapis.com/");

            c.Timeout = TimeSpan.FromSeconds(20);

        });

        services.AddHttpClient("transitous", c =>

        {

            c.BaseAddress = new Uri("https://api.transitous.org/");

            c.Timeout = TimeSpan.FromSeconds(30);

            c.DefaultRequestHeaders.UserAgent.ParseAdd("Delta/1.0 (self-hosted personal assistant)");

        });

        services.AddSingleton<FlightStatus>();

        services.AddSingleton<TripPlanner>();

        services.AddSingleton<LoopQuotes>();
        services.AddSingleton<TravelNotices>();  // a workspace's (Delta's own engine has Proactive do it)

        services.AddSingleton<LoopMerge>();
        services.AddSingleton<LoopLinks>();

        services.AddSingleton<LoopReview>();

        services.AddSingleton<TopicManager>();

        services.AddSingleton<DeltaAgent>();

        services.AddSingleton<AtHome>();

        services.AddSingleton<Bodies>();
        services.AddSingleton<Delta.Door.RoomPhones>();

        services.AddSingleton<IGuestTools, GuestTools>();

        services.AddSingleton<GuestAgent>();

        services.AddSingleton<IAnswers>(sp => new Answers((r, e, ct) => sp.GetRequiredService<DeltaAgent>().AnswerAsync(r, e, ct),
            sp.GetRequiredService<GuestAgent>(), () => sp.GetRequiredService<DeltaTools>().Unspoken));

        services.AddSingleton<Turns>();

        services.AddSingleton<Sync>();

        services.AddSingleton<OfflineData>();

        services.AddSingleton<Accounts>();

        services.AddSingleton<Devices>();

        services.AddSingleton<DeviceAuth>();

        services.AddSingleton<KeyDirectory>();
        services.AddSingleton<Passkeys>();
        services.AddSingleton<PasswordReset>();

        services.AddSingleton<SealedStore>();
        services.AddSingleton<MatchKeyShare>();
    }

    /// <summary>Delta's background work (everything; a workspace picks its own).</summary>
    /// <summary>
    /// Delta's hub (not a workspace's): the workspaces' link, the shared picture, commands to the items' owners, and Delta's
    /// views over every workspace. Its background services are the caller's to start.
    /// </summary>
    public static void AddHub(IServiceCollection services)
    {
        services.AddSingleton<WorkspaceHub>();
        services.AddSingleton<EngineForward>();
        services.AddSingleton<ListPlaces>();
        services.AddSingleton<DeltaSettings>();
        services.AddSingleton<Delta.Door.HouseholdInvite>();
        services.AddSingleton<Delta.Door.HouseholdShare>();
        services.AddSingleton<IChangeReverter, SettingsReverter>();
        services.AddSingleton<SpokeApi>();
        services.AddSingleton<Delta.Agent.Compartments.ICompartmentDirectory>(sp => sp.GetRequiredService<WorkspaceHub>());
        services.AddSingleton<Delta.Agent.Picture.PictureStore>();
        services.AddSingleton<Delta.Agent.Picture.Others>();
        services.AddSingleton<Delta.Agent.Picture.HouseFactsView>();
        services.AddSingleton<Delta.Agent.Picture.SharingView>();
        services.AddSingleton<Delta.Agent.Picture.ShareStore>();
        services.AddSingleton<Delta.Agent.Picture.Shares>();
        services.AddSingleton<Delta.Agent.Picture.MoneyShares>();
        services.AddSingleton<Delta.Agent.Picture.CalendarShares>();
        services.AddSingleton<Delta.Agent.Picture.PersonShares>();
        services.AddSingleton<Delta.Agent.Picture.GoalShares>();
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<Delta.Agent.Picture.TripShares>(sp, () => sp.GetRequiredService<Delta.Agent.Picture.IItemCommands>()));
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<Delta.Agent.Picture.DeliveryShares>(sp, () => sp.GetRequiredService<Delta.Agent.Picture.IItemCommands>()));
        services.AddSingleton<Delta.Agent.Picture.Hides>();
        // Commands go to the owners: Delta's own engine's items here, a workspace's over its link.
        services.AddSingleton<Delta.Agent.Picture.ICommandQueue>(sp => sp.GetRequiredService<WorkspaceHub>());
        services.AddSingleton<Delta.Agent.Picture.WorkspaceCommands>();
        services.AddSingleton<Delta.Agent.Picture.IPendingCommands>(sp => sp.GetRequiredService<Delta.Agent.Picture.WorkspaceCommands>());
        services.AddSingleton<Delta.Agent.Picture.IItemCommands>(sp => sp.GetRequiredService<Delta.Agent.Picture.WorkspaceCommands>());
        services.AddSingleton<Delta.Agent.Picture.PackagesView>();
        services.AddSingleton<Delta.Agent.Picture.InsightsView>();
        services.AddSingleton<Delta.Agent.Picture.WorkspaceContext>();
        services.AddSingleton<Delta.Agent.Picture.PeopleIndex>();
        services.AddSingleton<Delta.Agent.Picture.OwnDirectory>();
        // A question into a workspace is held to its In first (cleaned on Delta's own model, then checked).
        services.AddSingleton<IQuestionCleaner, QuestionCleaner>();
        services.AddSingleton<WorkspaceIngress>();
        services.AddSingleton<Delta.Agent.Picture.LoopGroups>();
        services.AddSingleton<Delta.Agent.Picture.WorkspaceJobs>();
        services.AddSingleton<Delta.Agent.Picture.CrossRechecks>();
        services.AddSingleton<Delta.Agent.Picture.CrossRules>();
        services.AddSingleton<IPeopleElsewhere>(sp => sp.GetRequiredService<Delta.Agent.Picture.PeopleIndex>());
        services.AddSingleton<Delta.Agent.Picture.LoopsView>();
        services.AddSingleton<IOtherBookings>(sp => sp.GetRequiredService<Delta.Agent.Picture.Others>());
        services.AddSingleton<IOtherLoops>(sp => sp.GetRequiredService<Delta.Agent.Picture.LoopsView>());
        services.AddSingleton<IOtherNotices>(sp => sp.GetRequiredService<Delta.Agent.Picture.Others>());
        services.AddSingleton<IOtherActivity>(sp => sp.GetRequiredService<Delta.Agent.Picture.Others>());
        services.AddSingleton<IOtherEvents>(sp => sp.GetRequiredService<Delta.Agent.Picture.Others>());
        services.AddSingleton<ISharedCalendars>(sp => sp.GetRequiredService<Delta.Agent.Picture.Others>());
        services.AddSingleton<Delta.Agent.Picture.IPictureSink, Delta.Agent.Picture.InProcessSink>();
        services.AddSingleton<Delta.Agent.Picture.Attention>();
    }

    /// <summary>
    /// Delta's own background work. Not what reads an engine's data (the mail, its open items, the calendar's plans): Delta's
    /// process has no engine, and each workspace does that for itself (<see cref="Workspaces.Spoke.WorkspaceEngine.Background"/>).
    /// </summary>
    public static void AddBackground(IServiceCollection services)
    {
        services.AddHostedService(sp => sp.GetRequiredService<Delta.Door.HouseholdShare>());
        services.AddHostedService(sp => sp.GetRequiredService<RoutineRunner>());

        services.AddHostedService(sp => sp.GetRequiredService<ActionDispatcher>());

        services.AddHostedService(sp => sp.GetRequiredService<PlaybookRunner>());

        services.AddHostedService(sp => sp.GetRequiredService<SelfTuning>());

        services.AddHostedService(sp => sp.GetRequiredService<Reflection>());

        services.AddHostedService(sp => sp.GetRequiredService<Curation>());

        services.AddHostedService(sp => sp.GetRequiredService<People>());

        services.AddHostedService(sp => sp.GetRequiredService<Watchtower>());

        services.AddHostedService(sp => sp.GetRequiredService<LocalModelWatch>());

        services.AddHostedService(sp => sp.GetRequiredService<Captures>());

        services.AddHostedService(sp => sp.GetRequiredService<Proactive>());

        services.AddHostedService(sp => sp.GetRequiredService<HomeTools>());

        services.AddHostedService(sp => sp.GetRequiredService<Specialists>());

        services.AddHostedService(sp => sp.GetRequiredService<Bridges>());

        services.AddHostedService(sp => sp.GetRequiredService<Texts>());

        services.AddHostedService(sp => sp.GetRequiredService<TripPlanner>());

        services.AddHostedService(sp => sp.GetRequiredService<LoopMerge>());

        services.AddHostedService(sp => sp.GetRequiredService<TopicManager>());
    }
}

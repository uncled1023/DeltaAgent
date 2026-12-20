namespace Delta.Agent.Data.Conversion;

/// <summary>
/// Every table of the databases from before EF Core, by context, and how each becomes the new entities. Rows keep their ids,
/// so whatever points at one (a loop's source, a sync id, a picture record) still finds it. Each area's mapping is added
/// with its move (docs/data.md, build order), and tested against a database with that area's old schema.
/// </summary>
public static class OldTables
{
    /// <summary>The tables every process keeps its own rows of (<see cref="LocalDb"/>), in Delta's file and an engine's alike.</summary>
    private static readonly OldTable[] Local =
    [
        new OldTable<CachedPlace>("geocache", r => new CachedPlace
        {
            Query = r.Text("query"), Fetched = r.Instant("fetched"),
            Point = r.Bool("found") ? new GeoPoint(r.Double("lat"), r.Double("lon")) : null,
        }),
        new OldTable<CachedRoute>("routecache", r => new CachedRoute
        {
            Key = r.Text("key"), Fetched = r.Instant("fetched"),
            Route = r.Bool("found") ? new Route(r.Int("minutes"), r.Double("km")) : null,
        }),
        new OldTable<LocalModelDown>("local_models_down", r => new LocalModelDown(r.Text("url"), r.Instant("since"))),
        new OldTable<StoredContact>("people", OldContacts.Phone),
        new OldTable<StoredContact>("directory", OldContacts.Directory),
        new OldTable<ErrandKind>("errand_kinds", OldShopping.Kinds),
        new OldTable<Episode>("episodes", OldStore.Episode),
        new OldTable<UsageDay>("usage", OldStore.Day),
        new OldTable<UsageByKind>("usage_kind", OldStore.Kind),
        new OldTable<UsageByJob>("usage_job", OldStore.Job),
        new OldTable<StoredNotification>("outbox", OldOutbox.Notification),
        new OldTable<FeedbackEntry>("feedback", OldOutbox.Reaction),
        new OldTable<StoredActivity>("activity", OldActivity.Activity),
        // One pattern kept under two spellings of its kind is one: see OldActivity.Patterns.
        new OldTableAsAWhole<StoredPattern>("patterns", OldActivity.Patterns, (read, added) => read >= added),
        new OldTable<StoredSuggestion>("suggestions", OldSuggestions.Suggestion),
        new OldTable<StoredLesson>("lessons", OldSuggestions.Lesson),
        new OldTable<ReflectionRun>("reflection_runs", OldSuggestions.Run),
        new OldSpecialistNotes(),
        new OldTable<StoredTuningChange>("tuning_changes", OldTuning.Change),
        new OldTable<TuningTrial>("tuning_trials", OldTuning.Trial),
        new OldTable<StoredTopic>("topics", OldThread.Topic),
        new OldTable<StoredMessage>("messages", OldThread.Message),
        new OldTable<StoredSideMessage>("side_messages", OldThread.SideMessage),
        new OldTable<StoredProfileFact>("profile_facts", OldThread.Fact),
        new OldTable<StoredTurn>("turns", OldThread.Turn),
        new OldTable<MemoryRetrieval>("retrieval_log", OldThread.Retrieval),
        new OldTable<MemoryJudgement>("memory_judged", OldThread.Judgement),
        new OldTable<FieldChange>("sync_clock", OldSync.Change),
        new OldTableAsAWhole<object>("sync_deleted", _ => [], (_, _) => true),  // written on every delete, never read
        new OldTable<SyncedOp>("sync_ops", OldSync.Op),
        new OldTable<SyncRef>("sync_ids", OldSync.Ref),
        new OldTable<LaterItem>("later", OldProactive.Later),
        // When each item on Home Assistant's shopping list was first seen, from before the shopping list was Delta's own: not kept.
        new OldTableAsAWhole<object>("list_seen", _ => [], (_, added) => added == 0),
        new OldTable<Routine>("routines", r => new Routine
        {
            Id = r.Long("id"), Kind = r.Enum<RoutineKind>("kind"), What = r.Text("what"),
            At = TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(r.Int("minutes"))), Days = r.Enum<RoutineDays>("days"),
            Created = r.Instant("created"), SuggestionId = r.LongOrNull("suggestion_id"), Removed = r.Bool("removed"),
        }),
        new OldTable<RoutineRun>("routine_runs", r => new RoutineRun
        {
            RoutineId = r.Long("routine_id"), Day = r.Date("day"),
            At = r.Instant("at"), Result = r.Text("result"),
        }),
        new OldTable<StoredInsight>("insights", r => new StoredInsight
        {
            Id = r.Long("id"), Key = r.Text("key"), Kind = r.Enum<InsightKind>("kind"), Severity = r.Enum<InsightSeverity>("severity"),
            Title = r.Text("title"), Detail = r.TextOrNull("detail") ?? "", When = r.TextOrNull("at"), Person = r.TextOrNull("person"),
            Link = r.TextOrNull("link"), Expires = r.InstantOrNull("expires"), Card = r.Has("card") ? r.TextOrNull("card") : null,
            Status = r.Enum<InsightStatus>("status"), Created = r.Instant("created"), Updated = r.Instant("updated"), Seen = r.Instant("seen"),
            NotifiedAt = r.InstantOrNull("notified"), Reaction = r.EnumOrNull<InsightReaction>("reaction"),
            SnoozedUntil = r.Has("snoozed_until") ? r.LocalTimeOrNull("snoozed_until") : null,
            MadeFrom = r.Has("label") ? r.TextOrNull("label") : null,
        }),
        // Key-value bookkeeping, now typed: each desk's last run, and the day the calendar's history was read. "review" was the
        // daily review's day, unused since that became a desk.
        new OldTableAsAWhole<object>("insight_state", InsightState, (read, added) => read >= added),
        new OldTable<TripTake>("trip_takes", OldBookings.TripTake),
        new OldTable<Delta.Agent.Picture.AppliedCommand>("commands_applied", OldPicture.Applied),
    ];

    private static IEnumerable<object> InsightState(IReadOnlyList<OldRow> rows)
    {
        var values = rows.ToDictionary(r => r.Text("key"), r => r);
        foreach (var key in values.Keys.Where(k => k is not ("review" or "calendar-history") && !k.StartsWith("specialist:", StringComparison.Ordinal)))
        {
            throw new ConversionException("insight_state", "key", $"not one Delta kept: {key}");
        }
        if (values.TryGetValue("calendar-history", out var read))
        {
            yield return new WatchtowerState { CalendarHistoryRead = read.Date("value") };
        }
        foreach (var name in values.Keys.Where(k => k.StartsWith("specialist:", StringComparison.Ordinal)).Select(k => k.Split(':')[1]).Distinct())
        {
            yield return new SpecialistRun
            {
                Name = name,
                Day = values.GetValueOrDefault($"specialist:{name}")?.DateOrNull("value"),
                At = values.GetValueOrDefault($"specialist:{name}:at")?.InstantOrNull("value"),
                Basis = values.GetValueOrDefault($"specialist:{name}:basis")?.TextOrNull("value") ?? "",
            };
        }
    }

    /// <summary>A workspace engine's <c>delta.db</c>.</summary>
    public static IReadOnlyList<OldTable> Engine { get; } =
    [
        .. Local,
        // What the user told Delta about a card: a credit card of theirs now, with what they said as theirs (which card it is
        // is found again from Monarch when it's next saved).
        new OldTable<CreditCard>("card_terms", r => new CreditCard
        {
            Name = r.Text("card"), Apr = r.DoubleOrNull("apr"), PromoApr = r.DoubleOrNull("promo_apr"), PromoEnds = r.DateOrNull("promo_ends"),
            PromoKind = r.Enum<PromoKind>("promo_kind"), PromoBalance = r.DoubleOrNull("promo_balance"), Note = r.Text("note"),
            Source = "you", Learned = r.Instant("updated"), Confirmed = true,
            YourFields = [.. new (string Field, bool Set)[]
            {
                ("Apr", r.DoubleOrNull("apr") is not null), ("PromoApr", r.DoubleOrNull("promo_apr") is not null),
                ("PromoEnds", r.DateOrNull("promo_ends") is not null), ("PromoKind", r.DateOrNull("promo_ends") is not null),
                ("PromoBalance", r.DoubleOrNull("promo_balance") is not null), ("Note", r.Text("note").Length > 0),
            }.Where(f => f.Set).Select(f => f.Field)],
        }),
        new OldTable<Watch>("watches", r => new Watch
        {
            Id = r.Long("id"), What = r.Text("what"), Created = r.Instant("created"), Until = r.Instant("until"),
            Since = r.Instant("since"), Status = r.Enum<WatchStatus>("status"), Hits = r.Int("hits"),
        }),
        new OldTable<StoredBooking>("bookings", OldBookings.Booking),
        new OldBookingEmails(),
        new OldTable<BookingSender>("booking_senders", r => new BookingSender
        {
            Sender = r.Text("sender"), Bookings = r.Int("bookings"), Last = r.InstantOrNull("last"),
        }),
        new OldTable<BookingChange>("booking_changes", OldBookings.Change),
        new OldTable<TrackedFlight>("flight_status", OldBookings.Flight),
        new OldTravelNotices(),
        new OldTable<CalendarKind>("calendar_kinds", OldBookings.CalendarKind),
        new OldTable<StoredEmail>("emails", OldMail.Email),
        new OldTable<MailFolderState>("mail_state", OldMail.Folder),
        new OldTableAsAWhole<MailState>("mail_rules", OldMail.State, (read, added) => added == (read > 0 ? 1 : 0)),
        new OldTable<CheckedSentMessage>("sent_checked", r => new CheckedSentMessage { MessageId = r.Text("message_id") }),
        new OldTable<SentMessage>("sent_messages", OldMail.Sent),
        new OldTable<MailNotice>("mail_notices", OldMail.Notice),
        new OldTable<StoredLoop>("loops", OldLoops.Loop),
        new OldTable<LoopSourceText>("loop_sources", OldLoops.SourceText),
        new OldChildRows<StoredLoopLabel>("loop_labels", "loops", OldLoops.Label, "loop_id"),
        new OldChildRows<LoopEvidence>("loop_evidence", "loops", OldLoops.Evidence, "loop_id"),
        new OldChildRows<LoopRecheck>("loop_rechecks", "loops", OldLoops.Recheck, "loop_id"),
        new OldChildRows<LoopMergeJudgement>("loop_merges", "loops", OldLoops.Merge, "a", "b"),
        new OldChildRows<LoopMergeCheck>("loop_merge_checked", "loops", OldLoops.MergeCheck, "id"),
        new OldChildRows<LoopLink>("loop_links", "loops", OldLoops.Link, "loop_id"),
        // When Delta's engine data was moved into this workspace: a move done once, whose code is gone. Not kept.
        new OldTableAsAWhole<object>("workspace_import", _ => [], (_, added) => added == 0),
        // The waiting-on items from before loops: moved into loops when it was renamed, so there's nothing left in it to carry.
        new OldTableAsAWhole<object>("waiting_migrated", _ => [], (_, added) => added == 0),
        new OldTable<StoredPackage>("packages", OldPackages.Package),
        new OldChildRows<StoredPackageEvent>("package_events", "packages", OldPackages.Event, "package_id"),
        new OldTable<PackageRead>("package_reads", OldPackages.Read),
        new OldTableAsAWhole<PackageBuild>("package_state", OldPackages.Build, (read, added) => added == (read > 0 ? 1 : 0)),
        new OldTable<PackageDecision>("package_decisions", OldPackages.Decision),
        new OldTable<StoredMailPiece>("mail_pieces", OldPackages.MailPiece),
        new OldChildRows<CarrierCheck>("carrier_checks", "packages", OldPackages.Check, "package_id"),
        new OldTable<StoredMonarchAccount>("monarch_accounts", OldMonarch.Account),
        new OldTable<StoredMonarchTransaction>("monarch_transactions", OldMonarch.Transaction),
        new OldTable<StoredMonarchBudgetLine>("monarch_budget", OldMonarch.BudgetLine),
        new OldTableAsAWhole<MonarchState>("monarch_state", OldMonarch.State, (read, added) => added == (read > 0 ? 1 : 0)),
        // Monarch's own recurring list: no longer kept (what recurs is worked out from the transactions).
        new OldTableAsAWhole<object>("monarch_recurring", _ => [], (_, added) => added == 0),
        new OldPeopleNotes(),
        new OldTable<StoredPersonNeed>("people_needs", OldPeople.Need),
        new OldTableAsAWhole<object>("people_state", OldPeople.State, (read, added) => added <= read),
        new OldTable<StoredText>("texts", OldPeople.Text),
        new OldTable<TextRef>("text_refs", OldPeople.Ref),
        new OldTableAsAWhole<TextRules>("text_state", OldPeople.Rules, (read, added) => added == (read > 0 ? 1 : 0)),
        new OldTable<StoredCapture>("captures", OldCaptures.Capture),
        new OldChildRows<CapturePassage>("capture_passages", "captures", OldCaptures.Passage, "capture_id"),
        new OldTable<StoredShoppingItem>("shopping_items", OldShopping.Item),
        new OldTable<ShoppingDismissal>("shopping_dismissed", OldShopping.Dismissal),
        new OldShoppingMeta(),  // after the items: the history it reads skips what they carried
        // Delta's own, which the old code made in every file: in an engine's, only ever empty.
        DeltasOwn("places"),
        DeltasOwn("place_cells"),
        DeltasOwn("place_reminders"),
    ];

    /// <summary>
    /// A table of Delta's own the old code also made in an engine's file. Carried as nothing there, and only while it's empty:
    /// a row in it would be lost, so it stops the conversion.
    /// </summary>
    private static OldTable DeltasOwn(string name) => new OldTableAsAWhole<object>(name,
        rows => rows.Count == 0 ? [] : throw new ConversionException(name, "*", $"{rows.Count} rows of Delta's own in a workspace's file"),
        (_, _) => true);

    /// <summary>Delta's own <c>delta.db</c>.</summary>
    public static IReadOnlyList<OldTable> Delta { get; } =
    [
        .. Local,
        new OldTable<StoredDevice>("devices", OldDevices.Device),
        new OldTable<PairingCode>("pairing_codes", OldDevices.Code),
        new OldTable<Account>("accounts", OldDevices.Account),
        new OldTable<SealOwner>("seal_owner", OldDevices.Owner),
        new OldTable<DeviceKey>("device_keys", OldDevices.Key),
        new OldTable<SealedWorkspace>("workspaces", OldDevices.Workspace),
        new OldTable<SealedItem>("sealed_items", OldDevices.Item),
        new OldTable<StoredPlace>("places", OldPlaces.Place),
        new OldTableAsAWhole<MapSquare>("place_cells", OldPlaces.Squares, (read, added) => added <= read),
        new OldTable<StoredPlaceReminder>("place_reminders", OldPlaces.Reminder),
        new OldTableAsAWhole<object>("proactive", OldProactive.State, OldProactive.Accounts),
        new OldTable<Delta.Workspaces.StoredWorkspaceLink>("workspace_links", OldProactive.Link),
        new OldTable<Delta.Workspaces.InboundNote>("workspace_inbound", OldProactive.Inbound),
        new OldTable<Delta.Workspaces.LinkProblem>("workspace_problems", OldProactive.Problem),
        new OldTable<Delta.Workspaces.FailedCommand>("workspace_failures", OldProactive.Failure),
    ];

    /// <summary>Delta's shared picture, <c>picture.db</c>.</summary>
    public static IReadOnlyList<OldTable> Picture => OldPicture.Tables;

    /// <summary>What a process published, <c>publish.db</c> (Delta's and each workspace's).</summary>
    public static IReadOnlyList<OldTable> Publish => OldPublish.Tables;

    /// <summary>A workspace's link database, <c>workspace.db</c>.</summary>
    public static IReadOnlyList<OldTable> Workspace => OldWorkspace.Tables;

    /// <summary>
    /// The engine's tables the old code also made in Delta's own file (Delta ran the engine itself before Personal did), by
    /// name, each with why it isn't carried: Delta has no engine now, so nothing would read them.
    /// </summary>
    public static IReadOnlyDictionary<string, string> EnginesInDelta { get; } = Engine.Select(t => t.Name)
        .Except(Delta.Select(t => t.Name), StringComparer.OrdinalIgnoreCase)
        .ToDictionary(name => name, _ => "a workspace engine's: Delta has no engine", StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The engine's tables that only say how far its own work got (when it last ran, which rules it's on, a folder's place):
    /// the engine that does the work keeps its own, so Delta's copy can go whatever it holds. The others hold the user's things.
    /// </summary>
    private static readonly HashSet<string> EnginesBookkeeping = new(StringComparer.OrdinalIgnoreCase)
    {
        "mail_rules", "mail_state", "package_state", "monarch_state", "people_state", "text_state", "shopping_meta",
        "waiting_migrated", "monarch_recurring",  // not carried by the engine either
    };

    /// <summary>
    /// Whether Delta's file may leave its engine tables behind (<see cref="EnginesInDelta"/>): only if none of the user's things
    /// are in them. A row there would be lost, so it stops the conversion: it belongs in a workspace first.
    /// </summary>
    public static void MayLeaveEnginesInDelta(Microsoft.Data.Sqlite.SqliteConnection old)
    {
        foreach (var table in Converter.Tables(old).Where(t => EnginesInDelta.ContainsKey(t) && !EnginesBookkeeping.Contains(t)).Order(StringComparer.Ordinal))
        {
            using var cmd = old.CreateCommand();
            cmd.CommandText = $"SELECT COUNT(*) FROM \"{table}\"";
            if ((long)cmd.ExecuteScalar()! is var rows and > 0)
            {
                throw new ConversionException(table, "*", $"{rows} rows of a workspace engine's in Delta's file: Delta has no engine, so they'd be lost");
            }
        }
    }
}

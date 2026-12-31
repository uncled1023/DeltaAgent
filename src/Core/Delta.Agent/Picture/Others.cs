using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Compartments;

namespace Delta.Agent.Picture;

/// <summary>
/// What the other workspaces hold, read from Delta's picture (docs/orchestrator.md, "How each joined job works"), in the
/// shapes Delta's checks already take: calendar events and bookings. An Open workspace's come with their titles and places;
/// a Sealed one's are only structure, so they read "Busy (Work)" and "Work flight": enough to find a clash or a trip,
/// nothing of what it is. Anything made from these is covered by <see cref="Owners.All"/>.
/// </summary>
public sealed class Others(DeltaOptions options, PictureStore picture, Owners owners)
    : IOtherBookings, IOtherNotices, IOtherActivity, IOtherEvents, ISharedCalendars
{
    private readonly TimeZoneInfo _zone = TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone);

    /// <summary>
    /// What people usually need from the user, as the other workspaces found it (Open ones: a Sealed one's needs are its
    /// content), with the workspace each came from. Its own checks raise them before its own meetings; Delta, before the rest.
    /// </summary>
    public List<(string Workspace, PersonNeed Need)> Needs()
    {
        var list = new List<(string, PersonNeed)>();
        foreach (var r in picture.RecordsFromOthers(RecordKinds.Person, owners.Self))
        {
            if (r.Content is not { } c || (string?)c["name"] is not { Length: > 0 } name)
            {
                continue;
            }
            foreach (var n in (c["needs"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if ((long?)n["id"] is not { } id || (string?)n["need"] is not { Length: > 0 } need
                    || !DateTimeOffset.TryParse((string?)n["last"], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var last))
                {
                    continue;
                }
                list.Add((r.Owner, new PersonNeed(id, name, need, (int?)n["times"] ?? 0, last, (string?)n["before"], (int?)n["leadDays"],
                    (int?)n["everyDays"], [], PersonNeedStatus.Kept, last)));
            }
        }
        return list;
    }

    /// <summary>
    /// Other workspaces' activity since <paramref name="since"/>, for patterns. An Open workspace's with what it was about; a
    /// Sealed one's only as structure, its subject the workspace ("Work"), so a pattern says when, never what.
    /// </summary>
    public List<ActivityEvent> Activity(DateTimeOffset since)
    {
        var list = new List<ActivityEvent>();
        foreach (var r in picture.RecordsFromOthers(RecordKinds.Activity, owners.Self))
        {
            var s = r.Structure;
            if (EnumText.Parse<ActivityStream>((string?)s["stream"]) is not { } stream || (string?)s["kind"] is not { Length: > 0 } kind
                || !DateTimeOffset.TryParse((string?)s["at"], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var at)
                || at < since)
            {
                continue;
            }
            var entity = (string?)r.Content?["entity"] is { Length: > 0 } e ? e : Name(r.Owner);
            var reference = (string?)r.Content?["ref"] is { Length: > 0 } x ? $"{r.Owner}:{x}" : r.Id.ToString();
            list.Add(new ActivityEvent(stream, entity, kind, at, (double?)s["value"],
                DateOnly.TryParseExact((string?)s["due"], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var due) ? due : null, reference, (string?)r.Content?["label"] ?? ""));
        }
        return list;
    }

    /// <summary>From whom something of another workspace's is hidden there (<see cref="Hiding.Mark"/>); null: from nobody.</summary>
    public JsonObject? HiddenFrom(ItemId id) => picture.Get(id)?.Structure["hidden"]?.DeepClone() as JsonObject;

    /// <summary>Other workspaces' calendar events overlapping [from, to), in Delta's time zone.</summary>
    public List<CalendarEvent> Events(DateTime from, DateTime to)
    {
        var list = new List<CalendarEvent>();
        foreach (var r in picture.RecordsFromOthers(RecordKinds.Event, owners.Self))
        {
            if (Time(r.Structure, "startUtc") is not { } start || Time(r.Structure, "endUtc") is not { } end || end <= from || start >= to)
            {
                continue;
            }
            var allDay = (bool?)r.Structure["allDay"] == true;
            var title = (string?)r.Content?["title"] is { Length: > 0 } t ? t : $"Busy ({Name(r.Owner)})";
            list.Add(new CalendarEvent(title, start, end, allDay, (string?)r.Content?["location"] ?? "", "", Calendar: $"workspace:{r.Owner}",
                Match: (string?)r.Structure["title"]) { Card = r.Content is null ? r.Card : null, Gid = r.Id.ToString(), Sealed = r.Content is null, Hidden = r.Structure["hidden"] as JsonObject });
        }
        return list;
    }

    /// <summary>
    /// Whose calendars the workspaces say are shared with the user (<see cref="SharedEventProjector"/>). A Sealed workspace's
    /// don't say whose they are, so they're not among them.
    /// </summary>
    public IReadOnlyList<string> SharedNames() =>
        [.. picture.RecordsFromOthers(RecordKinds.Shared, owners.Self)
            .Where(r => (string?)r.Structure["kind"] == "calendar" && (string?)r.Content?["whose"] is { Length: > 0 })
            .Select(r => (string)r.Content!["whose"]!).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// The events on <paramref name="whose"/>'s shared calendars overlapping [from, to), from every workspace that has them (an
    /// event two workspaces share once), in start order and Delta's time zone.
    /// </summary>
    public List<CalendarEvent> SharedEvents(string whose, DateTime from, DateTime to) =>
        CalendarReader.Distinct(SharedOf("event", from, to).Where(x => string.Equals((string?)x.Record.Content?["whose"], whose, StringComparison.OrdinalIgnoreCase))
            .Select(x => x.Event));

    /// <summary>The people others at home share with the user from their contacts (<see cref="PersonShares"/>), by name.</summary>
    public List<TheirPerson> PeopleOfOthers()
    {
        static List<string> Texts(JsonNode? node) => [.. (node as JsonArray ?? []).Select(n => (string?)n).OfType<string>().Where(t => t.Length > 0)];
        return [.. picture.RecordsFromOthers(RecordKinds.SharedPerson, owners.Self).Where(r => r.Owner == options.House && !r.Deleted)
            .Select(r => r.Content is { } c && (string?)c["name"] is { Length: > 0 } name && (string?)c["whose"] is { Length: > 0 } whose
                ? new TheirPerson(r.Id.ToString(), whose, name, (string?)c["relation"], (string?)c["birthday"], Texts(c["nicknames"]), Texts(c["emails"]), Texts(c["phones"]),
                    (string?)c["city"], (string?)c["organization"], Texts(c["facts"])) : null)
            .OfType<TheirPerson>().OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>The goals others at home share with the user (<see cref="GoalShares"/>), those with the nearest date first.</summary>
    public List<TheirGoal> GoalsOfOthers() =>
        [.. picture.RecordsFromOthers(RecordKinds.SharedGoal, owners.Self).Where(r => r.Owner == options.House && !r.Deleted && (string?)r.Structure["kind"] == "goal")
            .Select(r => r.Content is { } c && (string?)c["title"] is { Length: > 0 } title && (string?)c["whose"] is { Length: > 0 } whose && (string?)c["key"] is { } key
                ? new TheirGoal(r.Id.ToString(), (string?)c["person"] ?? "", whose, key, title, (string?)r.Structure["level"] == GoalLevels.Together,
                    EnumText.Parse<GoalStatus>((string?)r.Structure["status"]) ?? GoalStatus.Active, Days.Parse((string?)r.Structure["target"]),
                    c["steps"].Deserialize<List<HandedStep>>(JsonSerializerOptions.Web) ?? []) : null)
            .OfType<TheirGoal>().OrderBy(g => g.TargetDate ?? DateOnly.MaxValue).ThenBy(g => g.Title, StringComparer.OrdinalIgnoreCase)];

    /// <summary>The birthdays calendars' entries overlapping [from, to) from every Open workspace (an entry on two once).</summary>
    public List<CalendarEvent> BirthdayEvents(DateTime from, DateTime to) =>
        CalendarReader.Distinct(SharedOf("birthday", from, to).Select(x => x.Event));

    /// <summary>The shared records of a kind overlapping [from, to) whose content Delta may read, as calendar events.</summary>
    private IEnumerable<(PictureRecord Record, CalendarEvent Event)> SharedOf(string kind, DateTime from, DateTime to)
    {
        foreach (var r in picture.RecordsFromOthers(RecordKinds.Shared, owners.Self))
        {
            if ((string?)r.Structure["kind"] != kind || r.Content is not { } c || (string?)c["title"] is not { } title
                || Time(r.Structure, "startUtc") is not { } start || Time(r.Structure, "endUtc") is not { } end)
            {
                continue;
            }
            var allDay = (bool?)r.Structure["allDay"] == true;
            if (allDay && DateTime.TryParse((string?)r.Structure["start"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                && DateTime.TryParse((string?)r.Structure["end"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var last))
            {
                (start, end) = (day, last);  // a day is the same day wherever Delta is
            }
            // An entry with no length (a birthday with only a day) still counts on its day.
            if ((end > start ? end : start.AddMinutes(1)) <= from || start >= to)
            {
                continue;
            }
            yield return (r, new CalendarEvent(title, start, end, allDay, (string?)c["location"] ?? "", "", Calendar: $"workspace:{r.Owner}")
                { Gid = r.Id.ToString() });
        }
    }

    /// <summary>Other workspaces' bookings ending on or after <paramref name="from"/>.</summary>
    public List<Booking> Bookings(DateTimeOffset from) => Read(picture.RecordsFromOthers(RecordKinds.Booking, owners.Self), "kind", from);

    public List<Booking> NotGoing(DateTimeOffset from) =>
        Read(picture.RecordsFromOthers(RecordKinds.Shared, owners.Self).Where(r => (string?)r.Structure["kind"] == HouseTripProjector.Theirs), "booking", from);

    /// <summary>A booking someone else at home shares with the user, by its global id; null when it isn't one.</summary>
    public Booking? Theirs(string gid) => !ItemId.TryParse(gid, out var id) || id.Owner != options.House || !id.Local.StartsWith(HouseTripProjector.Prefix, StringComparison.Ordinal)
        || picture.Get(id) is not { Deleted: false } r ? null
        : Read([r], id.Kind == RecordKinds.Booking ? "kind" : "booking", DateTimeOffset.MinValue).FirstOrDefault(b => b.Theirs is not null);

    /// <param name="kindIn">Where the record says what kind of booking it is.</param>
    private List<Booking> Read(IEnumerable<PictureRecord> records, string kindIn, DateTimeOffset from)
    {
        var list = new List<Booking>();
        static DateTimeOffset? At(JsonNode? node) =>
            DateTimeOffset.TryParse((string?)node, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null;
        foreach (var r in records)
        {
            var s = r.Structure;
            var startsAt = At(s["startsAt"]);
            var endsAt = At(s["endsAt"]);
            var status = EnumText.Parse<BookingStatus>((string?)s["status"]) ?? BookingStatus.Confirmed;
            // An open-dated ticket (no day yet: a zoo pass) stays as long as its workspace keeps it.
            if ((endsAt ?? startsAt) < from || status != BookingStatus.Confirmed)
            {
                continue;
            }
            var kind = EnumText.Parse<BookingKind>((string?)s[kindIn]) ?? BookingKind.Event;
            var c = r.Content;
            string Text(string key) => (string?)c?[key] ?? "";
            // An Open workspace's mail can be opened from here (it's the user's); a Sealed one's can't.
            var source = c is null ? BookingSource.Workspace : EnumText.Parse<BookingSource>((string?)s["source"]) ?? BookingSource.Email;
            list.Add(new Booking(0, kind, status, Text("provider"),
                c is null ? $"{Name(r.Owner)} {kind.Words()}" : Text("title"), Text("confirmation"), (string?)c?["flight"],
                WallTime.Parse((string?)s["start"]), WallTime.Parse((string?)s["end"]), startsAt, endsAt, Text("from"), Text("to"),
                Text("address"), Text("details"), Text("account"), Text("messageId"), Text("thread"))
            {
                Source = source,
                Gid = r.Id.ToString(),
                Hidden = s["hidden"] as JsonObject,
                Theirs = (string?)c?["whose"] is { Length: > 0 } whose && r.Id.Local.StartsWith(HouseTripProjector.Prefix, StringComparison.Ordinal)
                    ? new TheirBooking(Text("person"), whose, Text("key"), Text("trip"), (bool?)c["change"] == true, r.Kind == RecordKinds.Booking) : null,
                Card = c is null ? r.Card : null,
                Flight = s["flightStatus"] is JsonObject f && At(f["updated"]) is { } updated
                    ? new FlightState(EnumText.Parse<FlightStage>((string?)f["status"]) ?? FlightStage.Unknown, (string?)f["gate"] ?? "",
                        (string?)f["terminal"] ?? "", (string?)f["departs"] ?? "", (string?)f["arrives"] ?? "", (string?)c?["flightSummary"] ?? "",
                        FlightNews.Workspace, updated)
                    : null,
            });
        }
        return list;
    }

    /// <summary>
    /// Open workspaces' notices (bills, payments, deliveries) received since <paramref name="since"/>. A Sealed workspace's
    /// aren't here: they carry no payee or amount, and its own engine raises its own as candidates.
    /// </summary>
    public List<MailNotice> Notices(DateTimeOffset since)
    {
        var list = new List<MailNotice>();
        foreach (var r in picture.RecordsFromOthers(RecordKinds.Notice, owners.Self))
        {
            if (r.Content is not { } c || !DateTimeOffset.TryParse((string?)r.Structure["received"], out var received) || received < since)
            {
                continue;
            }
            string Text(string key) => (string?)c[key] ?? "";
            list.Add(new MailNotice(r.Id.Local, Text("account"), received, Text("sender"), Text("domain"), Text("subject"),
                EnumText.Parse<NoticeKind>((string?)r.Structure["kind"]) ?? NoticeKind.Other, Text("service"), Text("amount"),
                DateOnly.TryParseExact((string?)r.Structure["date"], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null,
                (bool?)r.Structure["actionNeeded"] == true, Text("summary"), Text("thread"), Text("payee")));
        }
        return list;
    }

    /// <summary>
    /// Other workspaces' packages, in Delta's shape (Id 0; Key is the global id). A Sealed workspace's has no store, items
    /// or tracking: it reads "the Work package", with its status and dates.
    /// </summary>
    public List<(Package Package, ItemId Gid, bool Sealed)> Packages()
    {
        var list = new List<(Package, ItemId, bool)>();
        foreach (var r in picture.RecordsFromOthers(RecordKinds.Package, owners.Self))
        {
            var s = r.Structure;
            if (!DateTimeOffset.TryParse((string?)s["updated"], out var updated))
            {
                continue;
            }
            var c = r.Content;
            string Text(string key) => (string?)c?[key] ?? "";
            DateTimeOffset? delivered = DateTimeOffset.TryParse((string?)s["delivered"], out var d) ? d : null;
            // Its words in either spelling (an engine from before they were camelCase sent "in_transit").
            list.Add((new Package(0, r.Id.ToString(), EnumText.Parse<PackageCarrier>(Text("carrier")) ?? PackageCarrier.Other, Text("tracking"),
                c is null ? Name(r.Owner) : Text("store"), Text("items"), Text("order"),
                EnumText.Parse<PackageStatus>((string?)s["status"]) ?? PackageStatus.InTransit, Days.Parse((string?)s["expected"]), Text("location"),
                (bool?)s["signature"] == true, Days.Parse((string?)s["heldSince"]), Days.Parse((string?)s["pickupBy"]), delivered, (bool?)s["poBox"] == true,
                EnumText.Parse<PackageState>((string?)s["state"]) ?? PackageState.Active, updated, updated, updated, Text("detail"))
            {
                Theirs = Text("whose") is { Length: > 0 } whose && r.Id.Local.StartsWith(HouseTripProjector.Prefix, StringComparison.Ordinal)
                    ? new TheirPackage(Text("person"), whose, Text("key"), (bool?)c?["details"] == true) : null,
            }, r.Id, c is null));
        }
        // One the user, or the house, has word of too is there once, as theirs.
        list.RemoveAll(x => x.Item1.Theirs is not null && list.Any(o => o.Item1.Theirs is null && DeliveryShares.Same(o.Item1, x.Item1)));
        return list;
    }

    /// <summary>
    /// Open workspaces' active insights (what their engines noticed), not the notification candidates, as Delta's own shape
    /// (Id 0), so they rank and show as Delta's do. Not expired, not snoozed. A Sealed workspace's aren't here: its own engine
    /// raises what needs the user as candidates.
    /// </summary>
    public List<(StoredInsight Insight, ItemId Gid)> Insights()
    {
        var list = new List<(StoredInsight, ItemId)>();
        var now = DateTimeOffset.Now;
        var local = Later.Format(TimeZoneInfo.ConvertTime(now, _zone).DateTime);
        foreach (var r in picture.RecordsFromOthers(RecordKinds.Insight, owners.Self))
        {
            var s = r.Structure;
            // A notification candidate shares the record kind ("notify"): not a finding.
            if (r.Content is not { } c || EnumText.Parse<InsightKind>((string?)s["kind"]) is not { } kind
                || EnumText.Parse<InsightStatus>((string?)s["status"]) != InsightStatus.Active
                || DateTimeOffset.TryParse((string?)s["expires"], out var expires) && expires <= now
                || (string?)s["snoozed"] is { } snoozed && string.CompareOrdinal(snoozed, local) > 0)
            {
                continue;
            }
            var created = DateTimeOffset.TryParse((string?)s["created"], out var at) ? at : now;
            var insight = new Insight((string?)s["key"] ?? r.Id.ToString(), kind, EnumText.Parse<InsightSeverity>((string?)s["severity"]) ?? InsightSeverity.Fyi,
                (string?)c["title"] ?? "",
                (string?)c["detail"] ?? "", (string?)s["at"], (string?)c["person"], SourceLinks.InWorkspace((string?)c["link"], r.Owner));
            list.Add((StoredInsight.Of(0, insight, InsightStatus.Active, created, created,
                DateTimeOffset.TryParse((string?)s["notified"], out var notified) ? notified : null, EnumText.Parse<InsightReaction>((string?)s["reaction"])), r.Id));
        }
        return list;
    }

    /// <summary>
    /// Open workspaces' emails still waiting on the user's reply (as <see cref="MailTriage.NeedingReply"/>: triage said so, no
    /// reply went out, and a loop from it wasn't settled), newest first. A Sealed workspace's stay there: its own engine raises
    /// what needs the user.
    /// </summary>
    /// <returns>Each email, its message's global id, and its open loop's (marking that done settles the email).</returns>
    public List<(TriagedEmail Email, ItemId Gid, ItemId? Loop)> NeedingReply(int days)
    {
        var since = DateTimeOffset.Now.AddDays(-days);
        // A loop made from the email that's done or won't-do settles it; an open one keeps it waiting (and is how it's settled).
        var loopStatus = new Dictionary<(string Owner, string Message), ItemId?>();
        foreach (var r in picture.RecordsFromOthers(RecordKinds.Loop, owners.Self))
        {
            if ((string?)r.Structure["message"] is { Length: > 0 } message && r.Direction() == Loops.Mine)
            {
                var key = (r.Owner, message);
                var open = r.Status() == LoopStatus.Open;
                loopStatus[key] = loopStatus.GetValueOrDefault(key) ?? (open ? r.Id : null);
            }
        }
        var list = new List<(TriagedEmail, ItemId, ItemId?)>();
        foreach (var r in picture.RecordsFromOthers(RecordKinds.Message, owners.Self))
        {
            var s = r.Structure;
            if (r.Content is not { } c || (string?)s["way"] != "received" || (bool?)s["needsReply"] != true || (bool?)s["replied"] == true
                || (bool?)s["bulk"] == true || !DateTimeOffset.TryParse((string?)s["at"], out var at) || at < since
                || (string?)s["message"] is { Length: > 0 } token && loopStatus.TryGetValue((r.Owner, token), out var openLoop) && openLoop is null)
            {
                continue;
            }
            var loop = (string?)s["message"] is { Length: > 0 } its ? loopStatus.GetValueOrDefault((r.Owner, its)) : null;
            string Text(string key) => (string?)c[key] ?? "";
            list.Add((new TriagedEmail(Text("account"), at, Text("fromName"), Text("from"), null, Text("subject"), false, true, EnumText.Parse<EmailUrgency>(Text("urgency")) ?? EmailUrgency.Normal,
                Text("summary"), null, null, false, false, Text("person") is { Length: > 0 } p ? p : Text("fromName"), "", false,
                Text("messageId"), Text("thread")), r.Id, loop));
        }
        return [.. list.OrderByDescending(x => x.Item1.Date).Take(25)];
    }

    private (DateTimeOffset At, Dictionary<string, string> Boxes)? _mailboxes;

    /// <summary>A workspace's Gmail mailbox for one of its mail accounts (by name), as its emails say; null if it isn't Gmail.</summary>
    public string? Mailbox(string account)
    {
        if (_mailboxes is not { } known || DateTimeOffset.UtcNow - known.At > TimeSpan.FromMinutes(5))
        {
            var boxes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var r in picture.RecordsFromOthers(RecordKinds.Message, owners.Self))
            {
                if ((string?)r.Content?["account"] is { Length: > 0 } name && (string?)r.Content?["gmail"] is { Length: > 0 } box)
                {
                    boxes[name] = box;
                }
            }
            _mailboxes = known = (DateTimeOffset.UtcNow, boxes);
        }
        return known.Boxes.GetValueOrDefault(account);
    }

    /// <summary>The habits the Open workspaces learned and trust: what each says, its kind, and when it's next expected.</summary>
    public List<(string Workspace, string Text, PatternType? Type, DateTimeOffset? Next)> Patterns() =>
        [.. picture.RecordsFromOthers(RecordKinds.Pattern, owners.Self)
            .Where(r => r.Content is { } c && (string?)c["text"] is { Length: > 0 })
            .OrderByDescending(r => (double?)r.Structure["confidence"] ?? 0)
            .Select(r => (r.Id.Owner, (string)r.Content!["text"]!, EnumText.Parse<PatternType>((string?)r.Structure["kind"]),
                DateTimeOffset.TryParse((string?)r.Structure["next"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var n) ? n : (DateTimeOffset?)null))];

    /// <summary>How each other workspace is doing (its <see cref="HealthProjector"/> record's structure).</summary>
    public List<(string Workspace, JsonObject Health)> Health() =>
        [.. picture.RecordsFromOthers(RecordKinds.Health, owners.Self).Where(r => r.Id.Local == HealthProjector.Local)
            .OrderBy(r => r.Id.Owner, StringComparer.Ordinal).Select(r => (r.Id.Owner, r.Structure))];

    /// <summary>The other workspaces' model calls from one day through another (their <see cref="UsageProjector"/> records).</summary>
    public List<UsageRow> Usage(DateOnly from, DateOnly to) =>
        [.. picture.RecordsFromOthers(RecordKinds.Usage, owners.Self).SelectMany(r => UsageProjector.Read(r, from, to))];

    /// <summary>The workspaces whose usage has reached Delta (one on an older version sends none).</summary>
    public List<string> UsageFrom() => [.. picture.RecordsFromOthers(RecordKinds.Usage, owners.Self).Select(r => r.Owner).Distinct().Order(StringComparer.Ordinal)];

    /// <summary>
    /// Projected personal wellness/readiness records from Open workspaces (<see cref="WellnessProjector"/>), formatted for
    /// briefs and chat when running on the Hub (where local <see cref="HealthStore"/> has no engine data).
    /// </summary>
    public (string Summary, bool LowReadinessToday) WellnessSummary(int days, DateOnly today)
    {
        var rows = Wellness(today.AddDays(-Math.Clamp(days, 1, 30)));
        if (rows.Count == 0)
        {
            return ("", false);
        }
        var ordered = rows.OrderByDescending(x => x.Day).Take(Math.Min(days, 7)).ToList();
        var lowToday = ordered.Any(x => x.Day == today && x.Low);
        var summary = string.Join('\n', ordered.Select(x => $"- {x.Day:ddd MMM d}: {x.Note}{(x.Low ? " [low readiness]" : "")}"));
        return (summary, lowToday);
    }

    /// <summary>Today's readiness, for the Today page; null when no workspace has any yet.</summary>
    public (string Note, bool Low)? WellnessToday(DateOnly today) =>
        Wellness(today).Where(x => x.Day == today).Select(x => ((string, bool)?)(x.Note, x.Low)).FirstOrDefault();

    private List<(DateOnly Day, string Note, bool Low)> Wellness(DateOnly cutoff)
    {
        var rows = new List<(DateOnly Day, string Note, bool Low)>();
        foreach (var r in picture.RecordsFromOthers(RecordKinds.Wellness, owners.Self))
        {
            if (DateOnly.TryParseExact((string?)r.Structure["day"], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                && day >= cutoff)
            {
                var note = (string?)r.Content?["readinessNote"] ?? "";
                var low = (bool?)r.Structure["lowReadiness"] == true;
                if (note.Length > 0)
                {
                    rows.Add((day, note, low));
                }
            }
        }
        return rows;
    }

    /// <summary>How useful the user found each kind of finding in the other workspaces (useful, rated), added up.</summary>
    public Dictionary<InsightKind, (int Useful, int Rated)> KindCounts()
    {
        var counts = new Dictionary<InsightKind, (int Useful, int Rated)>();
        foreach (var r in picture.RecordsFromOthers(RecordKinds.Insight, owners.Self))
        {
            if ((string?)r.Structure["kind"] != "scores" || r.Structure["counts"] is not JsonObject byKind)
            {
                continue;
            }
            foreach (var (name, value) in byKind)
            {
                if (EnumText.Parse<InsightKind>(name) is { } kind && value is JsonArray { Count: 2 } pair)
                {
                    var (useful, rated) = counts.GetValueOrDefault(kind);
                    counts[kind] = (useful + ((int?)pair[0] ?? 0), rated + ((int?)pair[1] ?? 0));
                }
            }
        }
        return counts;
    }

    private DateTime? Time(JsonObject structure, string key) =>
        (long?)structure[key] is { } ms ? TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(ms), _zone).DateTime : null;

    public static string Name(string owner) => owner.Length == 0 ? "Workspace" : char.ToUpperInvariant(owner[0]) + owner[1..];
}

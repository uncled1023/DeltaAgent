using System.Globalization;
using System.Text.Json.Nodes;

namespace Delta.Agent;

/// <summary>
/// The app's Today screen in one call (GET /api/today): greeting, weather, what's next on the
/// calendar, what needs the user (overdue / due loops, emails to answer), the next trip and
/// upcoming plans, "when you talk to" reminders, today's brief, and anything broken (bridges).
/// Each part is best effort: one failing source doesn't blank the screen.
/// </summary>
public sealed class TodaySummary(DeltaOptions options, Geo geo, Loops loops, MailTriage mail, Itineraries itineraries,
    PersonReminders reminders, Bridges bridges, ThreadStore thread, Weather phoneWeather, SourceLinks links, Contacts contacts,
    Quarantine quarantine, CalendarReader calendar, Proactive proactive, Insights insights, Packages packages, Specialists desks,
    DeltaTools tools, ILogger<TodaySummary> log, Delta.Agent.Picture.LoopsView? view = null, Delta.Agent.Picture.Others? others = null,
    Delta.Agent.Picture.PackagesView? packagesView = null, Delta.Agent.Picture.InsightsView? insightsView = null,
    Delta.Agent.Picture.MatchTokens? tokens = null, Delta.Workspaces.WorkspaceHub? hub = null, LocalModelWatch? models = null,
    Goals? goals = null, Delta.Agent.Picture.CalendarShares? shares = null)
{
    /// <summary>How long a workspace may be out of touch before Today says so (a restart or an update is shorter).</summary>
    public static readonly TimeSpan OutOfTouch = TimeSpan.FromMinutes(15);

    private readonly TimeZoneInfo _zone = TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone);

    /// <summary>The milestones due this week. Only the day: the page and the app say how far off it is, by their own clock.</summary>
    public static JsonArray GoalsThisWeek(IEnumerable<MilestoneDue> due, IEnumerable<(TheirGoal Goal, HandedStep Step)>? theirs = null) =>
        new([.. due.Select(m => new JsonObject
        {
            ["goalId"] = m.GoalId, ["goal"] = m.Goal, ["milestoneId"] = m.MilestoneId, ["title"] = m.Title,
            ["due"] = m.Due.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        }).Concat((theirs ?? []).Select(x => new JsonObject
        {
            // One of someone else at home that the user works on too: it has no page of its own (0 opens all the goals).
            ["goalId"] = 0, ["goal"] = $"{x.Goal.Whose}'s goal: {x.Goal.Title}", ["milestoneId"] = 0, ["title"] = x.Step.Title, ["due"] = x.Step.Due.Iso(),
        })).OrderBy(m => (string?)m["due"], StringComparer.Ordinal)]);

    /// <param name="lat">The phone's location (with <paramref name="lon"/>, <paramref name="place"/>): weather there.</param>
    public async Task<JsonObject> BuildAsync(CancellationToken ct, double? lat = null, double? lon = null, string? place = null)
    {
        if (lat is { } la && lon is { } lo)
        {
            phoneWeather.PhoneAt(la, lo, place);
        }
        var now = TimeZoneInfo.ConvertTime(DateTimeOffset.Now, _zone);
        var today = now.Date;
        var result = new JsonObject
        {
            ["greeting"] = now.Hour switch { < 5 => "Good night", < 12 => "Good morning", < 17 => "Good afternoon", _ => "Good evening" },
            ["name"] = options.You.Name,
            ["date"] = now.ToString("dddd, MMMM d", CultureInfo.InvariantCulture),
            // When this was put together: a copy the phone shows later (Delta unreachable) is re-dated from it and the
            // absolute times below (each event's start and end, each forecast hour, a loop's due date, the brief's day).
            ["at"] = now.ToString("o", CultureInfo.InvariantCulture),
        };
        // Their birthday: the header says so ("Happy birthday, Jordan") instead of the time of day.
        try
        {
            if (await tools.IsUserBirthdayAsync(today, ct))
            {
                result["greeting"] = "Happy birthday";
                result["birthday"] = true;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogDebug("Today: couldn't tell if it's the user's birthday ({Message})", ex.Message);
        }

        await Part("weather", async () =>
        {
            // Where the phone is (reported within the last 6 hours), else Home Assistant's home weather.
            if (phoneWeather.RecentPhone(TimeSpan.FromHours(6)) is { } phone)
            {
                try
                {
                    return await phoneWeather.AtAsync(phone.Lat, phone.Lon, phone.Place, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogDebug("Today: phone weather unavailable ({Message}); using home weather", ex.Message);
                }
            }
            // Else home's: the same forecast, at home (Home Assistant's home zone: Delta asks its default workspace for it).
            if (await geo.HomeAsync(ct) is not { } home)
            {
                return null;
            }
            var weather = (JsonObject)(await phoneWeather.AtAsync(home.Lat, home.Lon, "Home", ct)).DeepClone();
            weather["source"] = "home";
            return weather;
        });

        await Part("events", async () =>
        {
            var events = new List<(DateTime Start, JsonObject Item)>();
            JsonObject Item(string title, DateTime start, DateTime? endsAt, string? end, bool allDay, string location, string? link)
            {
                var until = start - now.DateTime;
                return new JsonObject
                {
                    ["title"] = title,
                    ["start"] = Instant(start),
                    ["endsAt"] = endsAt is { } e ? Instant(e) : null,
                    ["allDay"] = allDay,
                    ["day"] = start.Date <= today ? "Today" : "Tomorrow",  // one that began earlier (all day, or under way) is today's
                    ["time"] = allDay ? "All day" : start.ToString("h:mm tt", CultureInfo.InvariantCulture),
                    ["end"] = end ?? "",
                    ["relative"] = allDay ? "" : until <= TimeSpan.Zero ? "Now"
                        : until < TimeSpan.FromHours(1) ? $"in {until.Minutes} min"
                        : until < TimeSpan.FromHours(12) ? $"in {(int)until.TotalHours}h {until.Minutes}m"
                        : "",
                    ["location"] = location,
                    ["link"] = link,
                };
            }
            // Every workspace's calendar: the others' from Delta's picture ("Busy (Work)" for a Sealed one's).
            var calendarEvents = CalendarEvent.Join(await calendar.EventsAsync(now.DateTime, today.AddDays(2), ct),
                others?.Events(now.DateTime, today.AddDays(2)) ?? [], tokens is null ? null : tokens.Title);
            var seen = shares?.Seen();
            foreach (var e in calendarEvents)
            {
                var elsewhere = e.Calendar.StartsWith("workspace:", StringComparison.Ordinal);
                var item = Item(e.Title, e.Start, e.End, e.AllDay ? null : e.End.ToString("h:mm tt", CultureInfo.InvariantCulture), e.AllDay,
                    e.Location, elsewhere ? null : SourceLinks.Calendar(calendar.Instant(e.Start), e.Title));
                if (elsewhere)
                {
                    item["workspace"] = e.InWorkspace(options.House);
                    item["hidden"] = e.Hidden?.DeepClone();
                    item["seen"] = seen?.Invoke(e.Gid);  // one of the user's own, on a calendar they share: what the others see of it
                    item["card"] = e.Card;  // a Sealed workspace's: the device opens it for the title
                }
                events.Add((e.Start, item));
            }
            // Your schedule from everywhere else: an appointment a text or voicemail confirmed, one an email booked.
            foreach (var b in itineraries.Schedule(now, calendar.Instant(today.AddDays(2))).Where(b => b.Source != BookingSource.Calendar))
            {
                var start = TimeZoneInfo.ConvertTime(b.StartsAt!.Value, _zone).DateTime;
                DateTime? endsAt = b.EndsAt is { } eu ? TimeZoneInfo.ConvertTime(eu, _zone).DateTime : null;
                events.Add((start, Item(b.Title, start, endsAt, null, false, b.Address, links.For(b))));
            }
            return new JsonArray([.. events.OrderBy(e => e.Start).Take(4).Select(e => (JsonNode)e.Item)]);
        });

        await Part("needsYou", () =>
        {
            var items = new List<(int Rank, JsonObject Item)>();
            var mine = loops.List(Loops.Mine);
            var cards = view?.Cards() ?? [];
            // Every workspace's: Delta's own engine's, and the others' from the picture; each by its global id (gid).
            var all = mine.Where(l => l.Source != PersonReminders.Source).Select(l => (Loop: l, Gid: view?.Gid(l)))
                .Concat((view?.Others(Loops.Mine) ?? []).Where(o => o.Loop.Source != PersonReminders.Source)
                    .Select(o => (o.Loop, Gid: (Delta.Agent.Picture.ItemId?)o.Gid)));
            foreach (var (l, gid) in all)
            {
                // When, until it passes; then the deadline (it rolls on); overdue only past the latest day.
                var (next, isDeadline) = l.Next(DateOnly.FromDateTime(today));
                if (next?.ToDateTime(TimeOnly.MinValue) is { } due && due.Date <= today.AddDays(1))
                {
                    var overdue = due.Date < today;
                    var word = isDeadline ? "Deadline" : "Due";
                    items.Add((overdue ? 0 : 1, new JsonObject
                    {
                        ["kind"] = "loop", ["id"] = l.Id == 0 ? null : l.Id, ["gid"] = gid?.ToString(), ["workspace"] = gid?.Owner,
                        ["title"] = l.What, ["person"] = l.Person,
                        ["card"] = gid is { } g ? cards.GetValueOrDefault(g.ToString()) : null,  // a Sealed workspace's, opened on the device
                        ["note"] = overdue ? $"Overdue since {due:MMM d}" : due.Date == today ? $"{word} today" : $"{word} tomorrow",
                        ["due"] = due.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        ["deadline"] = l.Deadline.Iso(),
                        ["urgent"] = overdue,
                        ["link"] = l.Id == 0 ? null : links.For(l),
                    }));
                }
            }
            foreach (var (e, gid, theirLoop) in RepliesWaiting(3).Take(4))
            {
                var its = gid is null ? mine.FirstOrDefault(l => l.Source == LoopSource.Email && l.SourceRef == e.MessageId && l.Account == e.Account) : null;
                items.Add((2, new JsonObject
                {
                    ["kind"] = "email", ["title"] = $"Reply to {e.Person}", ["person"] = e.Person, ["note"] = e.Subject, ["urgent"] = false,
                    ["link"] = links.For(e), ["workspace"] = gid?.Owner,
                    // Its loop: done or won't do there settles the email too (MailTriage.SettledByLoops).
                    ["id"] = its?.Id,
                    ["gid"] = its is not null && view is not null ? view.Gid(its).ToString() : theirLoop?.ToString(),
                }));
            }
            return Task.FromResult<JsonNode?>(new JsonArray([.. items.OrderBy(i => i.Rank).Take(5).Select(i => (JsonNode)i.Item)]));
        });

        await Part("counts", () => Task.FromResult<JsonNode?>(new JsonObject
        {
            ["owe"] = loops.List(Loops.Mine).Count(l => l.Source != PersonReminders.Source)
                + (view?.Others(Loops.Mine).Count(o => o.Loop.Source != PersonReminders.Source) ?? 0),
            ["waiting"] = loops.List(Loops.Theirs).Count + (view?.Others(Loops.Theirs).Count ?? 0),
            ["replies"] = RepliesWaiting(7).Count,
        }));

        await Part("trip", () =>
        {
            var trip = itineraries.Trips(DateTimeOffset.Now).FirstOrDefault(t => t.Title != "Plans");
            if (trip is null)
            {
                return Task.FromResult<JsonNode?>(null);
            }
            var start = TimeZoneInfo.ConvertTime(trip.Start, _zone);
            var end = TimeZoneInfo.ConvertTime(trip.End, _zone);
            var days = (start.Date - today).Days;
            return Task.FromResult<JsonNode?>(new JsonObject
            {
                ["title"] = trip.Title,
                ["dates"] = start.Date == end.Date ? $"{start:MMM d}" : $"{start:MMM d} – {end:MMM d}",
                ["when"] = days <= 0 ? "Now" : days == 1 ? "Tomorrow" : $"In {days} days",
                ["startDate"] = start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["endDate"] = end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["link"] = "delta://trips",
                ["highlights"] = new JsonArray([.. trip.Bookings.Take(4).Select(b => (JsonNode)new JsonObject { ["kind"] = b.Kind.Name(), ["title"] = b.Title })]),
            });
        });

        await Part("plans", () =>
        {
            var plans = itineraries.Trips(DateTimeOffset.Now).FirstOrDefault(t => t.Title == "Plans");
            var soon = plans?.Bookings.Where(b => b.StartsAt is not null && b.StartsAt < DateTimeOffset.Now.AddDays(14)).Take(3) ?? [];
            return Task.FromResult<JsonNode?>(new JsonArray([.. soon.Select(b => (JsonNode)new JsonObject
            {
                ["kind"] = b.Kind.Name(), ["title"] = b.Title, ["when"] = Itineraries.Pretty(b.Start), ["link"] = links.For(b),
            })]));
        });

        // What the watchtower noticed, best first (each can be rated, dismissed or muted from the app).
        // Every workspace's (an Open one's, by its gid) when Delta has the picture.
        await Part("noticed", () => Task.FromResult<JsonNode?>(insightsView is not null
            ? new JsonArray([.. insightsView.Active().Take(5).Select(x => (JsonNode)insightsView.Row(x, kind => desks.ForKind(kind) is not null))])
            : new JsonArray([.. insights.Active().Take(5).Select(i => (JsonNode)new JsonObject
        {
            ["id"] = i.Id, ["kind"] = i.Kind.Name(), ["severity"] = i.Severity.Name(), ["title"] = i.Insight.Title,
            ["detail"] = i.Insight.Detail, ["when"] = InsightDays.Show(i.Insight.When, DateOnly.FromDateTime(today)),
            ["whenDate"] = InsightDays.Date(i.Insight.When)?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),  // the phone re-words an old copy
            ["person"] = i.Insight.Person, ["link"] = i.Insight.Link,
            ["card"] = i.Insight.Card,  // a Sealed workspace's side of it, opened on the device
            ["correctable"] = desks.ForKind(i.Insight.Kind) is not null,  // a specialist's finding: it takes corrections
        })])));

        // Packages: waiting at the post office, arriving today or tomorrow, or delivered today (the cards, short).
        await Part("packages", () =>
        {
            var now = TimeZoneInfo.ConvertTime(DateTimeOffset.Now, _zone);
            var day = DateOnly.FromDateTime(now.Date);
            // Every workspace's (another workspace's by its global id).
            var all = packagesView?.Current(now, recentDays: 0)
                ?? [.. packages.Current(now, recentDays: 0).Select(p => (Package: p, Gid: Delta.Agent.Picture.ItemId.Of(options.Compartment, Delta.Agent.Picture.RecordKinds.Package, p.Id), Sealed: false))];
            var shown = all
                .Select(x => (x.Package, x.Gid, Card: Packages.View(x.Package, day, options.You.PostOfficeName)))
                .Where(x => x.Package.Waiting
                    || x.Package.Status is PackageStatus.OutForDelivery or PackageStatus.Exception or PackageStatus.Attempted or PackageStatus.Returned
                    || (x.Package.Status == PackageStatus.Delivered && x.Package.DeliveredAt?.Date == now.Date)
                    || (x.Package.Expected is { } e && e <= day.AddDays(1)))
                .Take(5).ToList();
            return Task.FromResult<JsonNode?>(shown.Count == 0 ? null : new JsonArray([.. shown.Select(x => (JsonNode)new JsonObject
            {
                ["id"] = x.Card.Id == 0 ? null : x.Card.Id, ["gid"] = x.Gid.ToString(), ["workspace"] = x.Gid.Owner,
                ["key"] = x.Card.Id == 0 ? x.Gid.ToString() : x.Card.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["title"] = x.Card.Title, ["subtitle"] = x.Card.Subtitle, ["chip"] = x.Card.Chip, ["tone"] = x.Card.Tone,
                ["waiting"] = x.Card.Waiting,
                ["link"] = $"delta://package/{(x.Card.Id == 0 ? Uri.EscapeDataString(x.Gid.ToString()) : x.Card.Id.ToString(System.Globalization.CultureInfo.InvariantCulture))}",
            })]));
        });

        // For when you talk to someone: every workspace's (another's by its gid).
        await Part("talkTo", () => Task.FromResult<JsonNode?>(new JsonArray([.. loops.List(Loops.Mine)
            .Where(l => l.Source == PersonReminders.Source).Select(l => (Loop: l, Gid: view?.Gid(l)))
            .Concat((view?.Others(Loops.Mine) ?? []).Where(o => o.Loop.Source == PersonReminders.Source && !o.Sealed)
                .Select(o => (o.Loop, Gid: (Delta.Agent.Picture.ItemId?)o.Gid)))
            .Take(4)
            .Select(x => (JsonNode)new JsonObject
            {
                ["id"] = x.Loop.Id == 0 ? null : x.Loop.Id, ["gid"] = x.Gid?.ToString(), ["workspace"] = x.Gid?.Owner,
                ["person"] = x.Loop.Person, ["what"] = x.Loop.What,
                ["link"] = links.For(x.Loop),  // your texts with them
            })])));

        await Part("brief", () =>
        {
            if (proactive.LatestBrief(today) is not { Blurb.Length: > 0 } brief)
            {
                return Task.FromResult<JsonNode?>(null);  // none yet today (or one from before briefs had a blurb)
            }
            // Shown next time: every workspace's notices, by global id.
            var active = (insightsView?.Active().Select(x => x.Gid.ToString())
                ?? insights.Active().Select(i => $"{Delta.Agent.Compartments.Owners.For(options).Self}:insight:{i.Id}")).ToHashSet(StringComparer.Ordinal);
            _ = proactive.RewriteIfOutdated(brief, active.Contains);
            var replies = RepliesWaiting(7).Select(x => x.Email).ToList();
            var open = loops.Everywhere(view);
            return Task.FromResult<JsonNode?>(new JsonObject
            {
                ["kind"] = brief.Kind.Name(),
                ["title"] = brief.Kind == BriefKind.Evening ? "Evening wrap-up" : "Morning brief",
                ["time"] = TimeZoneInfo.ConvertTime(brief.Time, _zone).ToString("h:mm tt", CultureInfo.InvariantCulture),
                ["date"] = TimeZoneInfo.ConvertTime(brief.Time, _zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["blurb"] = brief.Blurb,
                ["text"] = brief.Text,
                // Each Sealed workspace's own part: a sealed card the device opens and shows with it.
                ["parts"] = new JsonArray([.. (brief.Parts ?? []).Where(p => p.Ref is not null).Select(p => (JsonNode)p.Ref!)]),
                // Only what no other part of Today shows: loops are in Needs you, the calendar in Up next, weather has its card.
                ["items"] = new JsonArray([.. brief.Items.Where(item => item.Category is "birthday" or "travel" or "note").Select(item => (JsonNode)new JsonObject
                {
                    ["category"] = item.Category,
                    ["title"] = item.Title,
                    ["detail"] = item.Detail,
                    ["person"] = item.Person,
                    ["when"] = item.When,
                    ["link"] = BriefLink(item, replies, open),
                })]),
            });
        });

        await Part("wellness", () => Task.FromResult<JsonNode?>(others?.WellnessToday(DateOnly.FromDateTime(today)) is { } w
            ? new JsonObject { ["day"] = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["note"] = HealthStore.WithoutLow(w.Note), ["low"] = w.Low } : null));
        await Part("goals", () => Task.FromResult<JsonNode?>(goals is null ? null : GoalsThisWeek(goals.DueWithin(DateOnly.FromDateTime(today), 7), GoalsOfOthers.DueWithin(others?.GoalsOfOthers() ?? [], DateOnly.FromDateTime(today), 7))));
        await Part("alerts", async () =>
        {
            var alerts = new JsonArray();
            // Delta's own engine's (while it runs one), then each workspace's.
            if (options.Engine)
            {
                await OwnBridgeAlertsAsync(alerts, ct);
            }
            if (options.Engine && quarantine.OverBudget)
            {
                alerts.Add(new JsonObject
                {
                    ["title"] = "Background reading is paused",
                    ["note"] = "Today's background budget is used up. New email, texts and notes wait, unread, and are read after midnight.",
                });
            }
            foreach (var alert in OwnModelAlerts(models?.Down() ?? [], _zone))
            {
                alerts.Add(alert);
            }
            // And, for a day, the user's own commands a workspace won't do (the item is gone there, or it never took them).
            foreach (var alert in WorkspaceAlerts(hub?.Links() ?? [], name => hub?.Online(name) == true, others?.Health() ?? [], _zone, DateTimeOffset.UtcNow, hub?.Listening)
                .Concat(hub?.CommandAlerts(DateTimeOffset.UtcNow) ?? []))
            {
                alerts.Add(alert);
            }
            return alerts;
        });

        return result;

        async Task Part(string name, Func<Task<JsonNode?>> build)
        {
            try
            {
                result[name] = await build();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogDebug("Today: {Part} unavailable: {Message}", name, ex.Message);
                result[name] = null;
            }
        }
    }

    /// <summary>A local wall time as an instant with its offset ("2026-11-30T16:00:00-07:00"), for the phone to re-date a saved copy.</summary>
    private string? Instant(DateTime local) =>
        local == DateTime.MinValue ? null
            : new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), _zone.GetUtcOffset(local)).ToString("o", CultureInfo.InvariantCulture);

    /// <summary>
    /// Where a brief item goes: the open loop about that person (its email, text or voicemail), the email waiting for a
    /// reply from them or the inbox, your texts with whoever has the birthday, the calendar, Trips, the weather app.
    /// </summary>
    /// <summary>Emails waiting on your reply from every workspace: this engine's, then the Open workspaces' (by their gid).</summary>
    private List<(TriagedEmail Email, Delta.Agent.Picture.ItemId? Gid, Delta.Agent.Picture.ItemId? Loop)> RepliesWaiting(int days) =>
        [.. mail.NeedingReply(null, days).Select(e => (e, (Delta.Agent.Picture.ItemId?)null, (Delta.Agent.Picture.ItemId?)null))
            .Concat((others?.NeedingReply(days) ?? []).Select(x => (x.Email, (Delta.Agent.Picture.ItemId?)x.Gid, x.Loop)))
            .OrderByDescending(x => x.Item1.Date)];

    private async Task OwnBridgeAlertsAsync(JsonArray alerts, CancellationToken ct)
    {
        if (await bridges.StatusAsync(ct) is not { } status)
        {
            alerts.Add(new JsonObject { ["title"] = "Message bridge is offline", ["target"] = "bridges" });
            return;
        }
        foreach (var (name, node) in status)
        {
            var label = name == "gmessages" ? "Google Messages" : "Messenger";
            switch (Bridges.StateOf(node))
            {
                case BridgeState.NeedsPairing:
                    alerts.Add(new JsonObject { ["title"] = $"{label} needs re-pairing", ["target"] = "bridges" });
                    break;
                case BridgeState.NeedsLogin:
                    alerts.Add(new JsonObject { ["title"] = $"{label} needs you to log in", ["target"] = "bridges" });
                    break;
            }
        }
    }

    /// <summary>
    /// What needs the user in the workspaces: one out of touch (its machine off, its service stopped), and from each one in
    /// touch, its message bridge and its reading budget. Each opens that workspace's connectors.
    /// </summary>
    /// <param name="listening">
    /// When Delta began listening (WorkspaceHub.Listening): a workspace isn't out of touch until Delta has gone
    /// <see cref="OutOfTouch"/> without hearing from it, so not just after Delta restarts, however long it was down.
    /// </param>
    public static List<JsonObject> WorkspaceAlerts(IEnumerable<Delta.Workspaces.WorkspaceLink> links, Func<string, bool> online,
        IEnumerable<(string Workspace, JsonObject Health)> healths, TimeZoneInfo zone, DateTimeOffset now, DateTimeOffset? listening = null)
    {
        var alerts = new List<JsonObject>();
        JsonObject Alert(string workspace, string title, string? note = null) =>
            new() { ["title"] = title, ["note"] = note, ["target"] = "workspace", ["workspace"] = workspace };
        var away = new HashSet<string>(StringComparer.Ordinal);
        foreach (var link in links)
        {
            var seen = link.LastSeen;
            if (online(link.Name) || seen is { } s && now - s < OutOfTouch || listening is { } l && now - l < OutOfTouch)
            {
                continue;
            }
            away.Add(link.Name);
            var since = seen is { } last ? $" since {TimeZoneInfo.ConvertTime(last, zone).ToString("ddd MMM d, h:mm tt", CultureInfo.InvariantCulture)}" : "";
            alerts.Add(Alert(link.Name, $"{Delta.Agent.Picture.Others.Name(link.Name)} is out of touch{since}",
                "Its machine may be off or its service stopped. What it has stays as it was until it's back."));
        }
        foreach (var (workspace, health) in healths)
        {
            if (away.Contains(workspace))
            {
                continue;  // what it said last may be out of date
            }
            var name = Delta.Agent.Picture.Others.Name(workspace);
            if (health["bridges"] is JsonValue offline && (string?)offline == "offline")
            {
                alerts.Add(Alert(workspace, $"{name}'s message bridge is offline"));
            }
            foreach (var (bridge, state) in health["bridges"] as JsonObject ?? [])
            {
                var label = bridge == "gmessages" ? "Google Messages" : "Messenger";
                switch (EnumText.Parse<BridgeState>((string?)state))
                {
                    case BridgeState.NeedsPairing:
                        alerts.Add(Alert(workspace, $"{label} in {name} needs re-pairing"));
                        break;
                    case BridgeState.NeedsLogin:
                        alerts.Add(Alert(workspace, $"{label} in {name} needs you to log in"));
                        break;
                }
            }
            if ((bool?)health["overBudget"] == true)
            {
                alerts.Add(Alert(workspace, $"Background reading is paused in {name}",
                    "Its background budget for today is used up. What comes in waits, unread, and is read after midnight."));
            }
            foreach (var down in (health["localModelsDown"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if ((string?)down["url"] is { Length: > 0 } url && (long?)down["since"] is { } since)
                {
                    var (title, note) = LocalModelDown(name, url, DateTimeOffset.FromUnixTimeMilliseconds(since), zone);
                    alerts.Add(Alert(workspace, title, note));
                }
            }
        }
        return alerts;
    }

    /// <summary>
    /// What to say of a local model address that isn't answering (<see cref="LocalModelWatch"/>): whose, which address, and
    /// since when, and what waits meanwhile.
    /// </summary>
    public static (string Title, string Note) LocalModelDown(string whose, string url, DateTimeOffset since, TimeZoneInfo zone) =>
        ($"{whose}'s local model at {url} isn't answering",
         $"Not since {TimeZoneInfo.ConvertTime(since, zone).ToString("ddd MMM d, h:mm tt", CultureInfo.InvariantCulture)}. " +
         "Search goes by words only and what needs the local model waits until it's back: check that Ollama is running there.");

    /// <summary>Delta's own local models that aren't answering, as alerts (they open Delta's settings).</summary>
    public static List<JsonObject> OwnModelAlerts(IEnumerable<LocalModelDown> down, TimeZoneInfo zone) =>
        [.. down.Select(d => LocalModelDown("Delta", d.Url, d.Since, zone)).Select(x => new JsonObject { ["title"] = x.Title, ["note"] = x.Note })];

    private string? BriefLink(BriefItem item, List<TriagedEmail> replies, List<Loop> open)
    {
        bool Is(string name) => item.Person.Length > 0 && name.Length > 0
            && (name.Contains(item.Person, StringComparison.OrdinalIgnoreCase) || item.Person.Contains(name, StringComparison.OrdinalIgnoreCase)
                || name.Split(' ')[0].Equals(item.Person.Split(' ')[0], StringComparison.OrdinalIgnoreCase));
        Loop? LoopFor(LoopDirection direction) => open.Where(l => l.Direction == direction && Is(l.Person)).OrderBy(l => l.Since).FirstOrDefault();
        return item.Category switch
        {
            "reply" => replies.FirstOrDefault(e => Is(e.Person) || Is(e.FromName)) is { } e ? links.For(e) : links.GmailInbox(),
            "shopping" => "delta://shopping",
            "owe" => LoopFor(Loops.Mine) is { } mine ? links.For(mine) : "delta://loops",
            "waiting" => LoopFor(Loops.Theirs) is { } theirs ? links.For(theirs) : "delta://loops",
            "birthday" => item.Person.Length > 0 ? links.Person(item.Person) : null,
            "schedule" => SourceLinks.Calendar(DateTimeOffset.Now),
            "travel" => "delta://trips",
            "weather" => "weather:",
            _ => item.Person.Length > 0 ? links.Person(item.Person) : null,
        };
    }
}

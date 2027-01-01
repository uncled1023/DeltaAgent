using System.Text.Json.Nodes;
using Delta.Agent.Picture;

namespace Delta.Agent;

/// <summary>
/// The engine's own pages: its notes, people, shopping, money, connectors and items by their local ids. Each workspace serves
/// them for its own data (docs/orchestrator.md, "Every workspace is the same program"); Delta maps them too, only to forward a
/// device's request to the workspace it's for (<see cref="Delta.Workspaces.EngineForward"/>).
/// </summary>
public static class EngineApi
{
    /// <summary>
    /// The habits a process learned (from its own activity) and the routines kept from them: every engine's, and Delta's own
    /// (from what it does in chat, such as setting alarms) under <c>/delta</c> once it has no engine.
    /// </summary>
    public static void MapHabits(RouteGroupBuilder api)
    {
        // Every pattern Delta has found, most confident first (hidden ones marked).
        api.MapGet("/patterns", (Patterns patterns) => Results.Ok(patterns.All().Select(p => new
        {
            p.Key, p.Stream, p.Entity, p.Kind, p.Type, p.Text, confidence = Math.Round(p.Confidence, 2), p.Support, p.Last, p.Next, p.Hidden,
            p.Right, p.Thin,
        })));

        // Hide a pattern from view (it still serves as a baseline) or show it again.
        api.MapPost("/patterns/hide", (PatternHideRequest request, Patterns patterns) =>
            patterns.SetHidden(request.Key, request.Hidden) ? Results.Ok(new { ok = true }) : Results.NotFound());

        // The user's answer to "is this right?" for a pattern Delta isn't sure of: yes trusts it, no hides it and stops using it.
        api.MapPost("/patterns/verdict", (PatternVerdict request, Patterns patterns) =>
            patterns.SetVerdict(request.Key, request.Right) ? Results.Ok(new { ok = true }) : Results.NotFound());

        // Routines the user kept (Delta sets the alarm, or runs the home command, on schedule).
        api.MapGet("/routines", (Routines routines) => Results.Ok(routines.All().Select(r => new { r.Id, r.Kind, r.What, r.At, r.Days, text = r.Describe(), r.Created })));

        api.MapDelete("/routines/{id:long}", (long id, Routines routines) => routines.Remove(id) ? Results.Ok(new { ok = true }) : Results.NotFound());
    }

    public static void Map(RouteGroupBuilder api, DeltaOptions options)
    {
        // Marked as the engine's: on Delta, one for a workspace is forwarded to it (EngineForward).
        api = api.MapGroup("");
        api.WithMetadata(Delta.Workspaces.EngineRoute.Instance);
        // Its mail's tables first: loops, people and notes read them, and a page can come before the mail is first read.
        api.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.RequestServices.GetService<MailTriage>()?.EnsureReady();
            return await next(context);
        });
        // A device's offline changes to the engine's own items (its loops, shopping list, to-do lists, reminders), sent on by
        // Delta (Sync): applied and merged here as Delta applied them while it ran the engine.
        api.MapPost("/sync/engine", async (SyncBatch batch, Sync sync, CancellationToken ct) =>
        {
            var results = await sync.ApplyAsync(batch, ct);
            return Results.Ok(new { results, refs = sync.RefMap(Sync.Refs(batch)) });
        });

        // Its lists for the phone's offline snapshot (OfflineData, on Delta, gathers every workspace's).
        api.MapGet("/offline/lists", async (OfflineData offline, CancellationToken ct) => Results.Ok(await offline.ListsAsync(ct)));

        // What changed in its database, by whom, and putting it back.
        ChangesApi.Map(api);

        // Its desks: their briefs, and what the user told them.
        DesksApi.Map(api);

        // What its weekly tidying set aside, its learning budget, and what the user did with what it produced.
        LearningApi.Map(api);

        api.MapPost("/contacts", (ContactsUpload upload, Contacts contacts) =>
            Results.Ok(new { contacts = contacts.Upload(upload.Contacts ?? []) }));

        api.MapGet("/contacts/status", (Contacts contacts) => Results.Ok(new { contacts = contacts.Count, synced = contacts.LastSync }));

        api.MapGet("/mail/status", (MailTriage mail, DeltaOptions o) =>
        {
            var (total, toReply) = mail.Counts();
            return Results.Ok(new
            {
                accounts = o.MailAccounts.Select(a => new
                {
                    a.Name,
                    a.Address,
                    hasPassword = File.Exists(o.DataPath(a.PasswordFile)),
                    lastSync = mail.Status.TryGetValue(a.Name, out var s) ? s.When : (DateTimeOffset?)null,
                    error = mail.Status.TryGetValue(a.Name, out var e) ? e.Error : null,
                }),
                emails = total,
                toReply,
            });
        });

        // One-off retro: triage older mail (e.g. ?days=180), in the background; GET shows progress.
        api.MapPost("/mail/backfill", (int? days, string? account, MailTriage mail) =>
            mail.StartBackfill(Math.Clamp(days ?? 180, 1, 730), account)
                ? Results.Accepted(value: new { started = true })
                : Results.Conflict(new { error = "A backfill is already running." }));

        api.MapGet("/mail/backfill", (MailTriage mail) => Results.Ok(mail.Backfill));

        // Re-classify the emails behind open "you owe" items (after classifier changes); progress under GET /mail/backfill.
        api.MapPost("/mail/recheck", (MailTriage mail) =>
            mail.StartRecheck() ? Results.Accepted(value: new { started = true }) : Results.Conflict(new { error = "A backfill is already running." }));

        api.MapPost("/mail/sync", async (MailTriage mail, CancellationToken ct) =>
        {
            await mail.SyncAllAsync(ct);
            return Results.Ok(new { ok = true });
        });

        api.MapPost("/texts", (TextBatch batch, Texts texts) => Results.Ok(new { added = texts.Add(batch) }));

        api.MapGet("/texts/status", (Texts texts) =>
        {
            var (total, unprocessed) = texts.Counts();
            return Results.Ok(new { total, unprocessed });
        });

        // The website's booking editor: the stored fields (times as booked, without offsets) and which are yours.
        api.MapGet("/bookings/{id:long}/edit", (long id, Itineraries itineraries) =>
            itineraries.Get(id) is { } b
                ? Results.Ok(new
                {
                    b.Id, b.Kind, b.Status, b.Provider, b.Title, b.Confirmation, b.FlightNumber, b.FromPlace, b.ToPlace, b.Address, b.Details,
                    b.Source, start = b.Start?.ToString() ?? "", end = b.End?.ToString() ?? "", yours = b.YourFields.Names(),
                    kinds = BookingKinds.Names(), statuses = Itineraries.EditableStatuses.Select(s => s.Name()),
                })
                : Results.NotFound());

        // Change a booking by hand: what you change stays yours when its email is read again.
        api.MapPut("/bookings/{id:long}", (long id, BookingEdit edit, Itineraries itineraries) =>
        {
            if (BookingProblem(edit, adding: false) is { } problem)
            {
                return Results.BadRequest(new { error = problem });
            }
            return itineraries.Edit(id, edit) ? Results.Ok(new { ok = true }) : Results.NotFound();
        });

        // A plan you add by hand (a dinner, a show, a stay no email told Delta about).
        api.MapPost("/bookings", (BookingEdit edit, Itineraries itineraries) =>
            BookingProblem(edit, adding: true) is { } problem
                ? Results.BadRequest(new { error = problem })
                : Results.Ok(new { id = itineraries.Add(edit) }));

        // Take a booking off your trips (kept as removed, so re-reading its email doesn't bring it back).
        api.MapDelete("/bookings/{id:long}", (long id, Itineraries itineraries) =>
            itineraries.Remove(id) ? Results.Ok(new { ok = true }) : Results.NotFound());

        // The phone forwards airline and travel app notifications (gate changes, delays, boarding) for flight status.
        api.MapPost("/flights/notification", async (FlightNotification n, FlightStatus flights, HttpContext http, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(new { matched = await flights.FromMessageAsync(FlightNews.App, n.App ?? "", $"{n.Title}\n{n.Text}", n.Time ?? DateTimeOffset.Now, ct) });
            }
            catch (BackgroundPausedException ex)
            {
                http.Response.Headers.RetryAfter = ((int)(DateTime.Today.AddDays(1).AddMinutes(1) - DateTime.Now).TotalSeconds).ToString();
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        // Look through older mail for bookings (?days=, default 180); GET shows progress.
        api.MapPost("/trips/scan", (int? days, MailTriage mail) =>
            mail.StartBookingScan(Math.Clamp(days ?? 180, 1, 730)) ? Results.Accepted() : Results.Conflict(new { error = "A scan is already running." }));

        api.MapGet("/trips/scan", (MailTriage mail) => Results.Ok(new { status = mail.BookingScan }));

        // The phone reports a call (incoming ringing / outgoing) with this number or name: returns that
        // person's "next time I talk to…" reminders for the app to show at once. Delta asks every Open workspace
        // (EngineForward.PresenceAsync), so this answers for one engine.
        api.MapPost("/presence", (PresenceRequest request, PersonReminders reminders, Contacts contacts, Activity activity) =>
            Results.Ok(Presence(request, reminders, contacts, activity)));

        // Re-read threads with open text loops and close what they show is done (no new loops).
        api.MapPost("/texts/recheck", async (Texts texts, CancellationToken ct) =>
            Results.Ok(new { settled = await texts.RecheckOpenAsync(ct) }));

        // Read every pending conversation now instead of waiting for it to go quiet.
        api.MapPost("/texts/process", async (Texts texts, CancellationToken ct) =>
            Results.Ok(new { added = await texts.ProcessPendingAsync(force: true, ct) }));

        api.MapGet("/bridges", async (Bridges bridges, CancellationToken ct) =>
            await bridges.StatusAsync(ct) is { } status ? Results.Ok(status) : Results.Problem("The message bridge service isn't running.", statusCode: 503));

        // Re-pair Google Messages; poll GET /bridges for gmessages.pairing (emoji to tap, then paired/failed).
        api.MapPost("/bridges/gmessages/pair", async (Bridges bridges, CancellationToken ct) =>
            Results.Ok(await bridges.PairGMessagesAsync(ct)));

        // Import Google Messages history (?days=, up to 60): stored as context; only the last 48 hours makes loops.
        api.MapPost("/bridges/gmessages/import", async (int? days, Bridges bridges, CancellationToken ct) =>
            Results.Ok(await bridges.ImportGMessagesAsync(days ?? 30, ct)));

        // Cookies from the app's in-app Messenger login. Passed straight to the bridge; never stored or logged here.
        api.MapPost("/bridges/messenger/cookies", async (System.Text.Json.Nodes.JsonObject cookies, Bridges bridges, CancellationToken ct) =>
        {
            var (ok, message) = await bridges.MessengerCookiesAsync(cookies, ct);
            return ok ? Results.Ok(new { account = message }) : Results.BadRequest(new { error = message });
        });

        // An origin taken back out of the loop it was merged into: two tasks after all (never merged again).
        api.MapPost("/loops/{id:long}/separate", (long id, LoopMerge merge) =>
            merge.Separate(id) ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = "That isn't merged into another to-do." }));

        // The sentence a loop came from (found on first ask, then stored); null if there's none to show.
        api.MapGet("/loops/{id:long}/quote", async (long id, LoopQuotes quotes, CancellationToken ct) =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            return Results.Ok(new { quote = await quotes.GetAsync(id, timeout.Token) });
        });

        // Snooze: hidden from every list until that day (YYYY-MM-DD) or that day and time; null brings it back now.
        api.MapPost("/loops/{id:long}/snooze", (long id, LoopSnoozeRequest request, Loops loops) =>
            request.Until is { Length: > 0 } && WallTime.Parse(request.Until) is null
                ? Results.BadRequest(new { error = "until must be YYYY-MM-DD, YYYY-MM-DDTHH:mm or null" })
                : loops.Snooze(id, WallTime.Parse(request.Until)) ? Results.Ok(new { ok = true }) : Results.NotFound());

        // Set or clear a loop's due date (YYYY-MM-DD or null).
        api.MapPost("/loops/{id:long}/due", (long id, LoopDueRequest request, Loops loops) =>
            request.Due is { Length: > 0 } && Quarantine.DateOrNull(request.Due) is null
                ? Results.BadRequest(new { error = "due must be YYYY-MM-DD or null" })
                : loops.SetDue(id, Loops.Day(request.Due)) ? Results.Ok(new { ok = true }) : Results.NotFound());

        // Set or clear a loop's deadline (YYYY-MM-DD or null): the latest it can happen.
        api.MapPost("/loops/{id:long}/deadline", (long id, LoopDeadlineRequest request, Loops loops) =>
            request.Deadline is { Length: > 0 } && Quarantine.DateOrNull(request.Deadline) is null
                ? Results.BadRequest(new { error = "deadline must be YYYY-MM-DD or null" })
                : loops.SetDeadline(id, Loops.Day(request.Deadline)) ? Results.Ok(new { ok = true }) : Results.NotFound());

        // Done / won't do / not for me (with a reason) / reopen from the app. Each is also a lesson for the extractors.
        api.MapPost("/loops/{id:long}", (long id, LoopStatusRequest request, Corrections corrections) =>
            Corrections.Parse(request.Status, request.Reason) is not { } s || !Corrections.ValidStatus(s.Status, s.Reason)
                ? Results.BadRequest(new { error = "status must be done, wontDo, open (reason: reopened) or notMine (reason: someoneElse, noAsk, wrongDirection, inTheMoment, other, confirm)" })
                : corrections.ApplyUserStatus(id, s.Status, s.Reason, "app") ? Results.Ok(new { ok = true }) : Results.NotFound());

        // What Delta has learned from so far: labels, closures waiting for review, and the feedback log's counts.
        api.MapGet("/learning", (int? days, Corrections corrections, Loops loops, Feedback feedback) =>
        {
            var window = Math.Clamp(days ?? 30, 1, 365);
            var reactions = feedback.NotificationReactions(window);
            return Results.Ok(new
            {
                labels = corrections.Counts().Select(c => new { c.Verdict, c.Reason, c.Count }),
                awaitingReview = loops.DeltaClosures().Count,
                feedback = feedback.Counts(window).Select(c => new { c.Kind, c.Signal, c.Count }),
                notifications = reactions.GroupBy(r => (r.Kind, r.Reaction)).Select(g => new { kind = g.Key.Kind, reaction = g.Key.Reaction, count = g.Count() }),
            });
        });

        // Measure what the corrections change: every labelled loop checked without and with the user's other judgements.
        // provisional=true also counts Delta's unreviewed "not mine" closures as wrong. Runs in the background (Claude credit).
        api.MapPost("/learning/eval", (bool? provisional, int? max, LoopReview review) =>
            review.StartEval(provisional != false, Math.Clamp(max ?? 200, 1, 1000))
                ? Results.Accepted(value: new { started = true })
                : Results.Conflict(new { error = "an eval is already running" }));

        api.MapGet("/learning/eval", (LoopReview review) => review.Eval is { } e ? Results.Ok(e) : Results.NotFound());

        // A correction or adjustment to a specialist's finding ("the other four have passes"): saved for that specialist, which looks
        // again now, so the finding changes or goes.
        api.MapPost("/insights/{id:long}/correct", (long id, InsightCorrection request, Insights insights, Specialists desks) =>
        {
            if (string.IsNullOrWhiteSpace(request.Text))
            {
                return Results.BadRequest(new { error = "What should it know?" });
            }
            if (insights.Get(id) is not { } found)
            {
                return Results.NotFound();
            }
            if (desks.ForKind(found.Insight.Kind) is not { } desk)
            {
                return Results.BadRequest(new { error = "Only a specialist's findings take corrections." });
            }
            var note = desks.Correct(desk, request.Text, found.Insight.Key, found.Insight.Title);
            return Results.Ok(new { ok = true, specialist = desk.Title, note = note.Id });
        });

        // The user's reaction: useful, notUseful, dismiss, done, mute (never again). Each one weights its kind.
        api.MapPost("/insights/{id:long}", (long id, InsightReactionRequest request, Insights insights) =>
            EnumText.Parse<InsightAction>(request.Action) is not { } action
                ? Results.BadRequest(new { error = "action must be useful, notUseful, dismiss, done or mute" })
                : insights.React(id, action, "app") ? Results.Ok(new { ok = true }) : Results.NotFound());

        // Its habits and the routines kept from them.
        MapHabits(api);

        // What the user pays regularly (subscriptions, bills, payments), with monthly and yearly totals: from Monarch when it's
        // connected (the accounts themselves), else from the emails.
        api.MapGet("/spending", (MailNotices notices, Patterns patterns, MonarchData monarch, DeltaOptions o) =>
        {
            var now = TimeZoneInfo.ConvertTime(DateTimeOffset.Now, TimeZoneInfo.FindSystemTimeZoneById(o.You.TimeZone));
            var s = Spending.Build(notices.Recent(MailNotices.LookbackDays), patterns.All(), now);
            var source = "emails";
            if (monarch.Ready)
            {
                s = Spending.FromMonarch(monarch.Recurring(), s.Items, monarch.Accounts());
                source = "monarch";
            }
            return Results.Ok(new
            {
                source,
                items = s.Items.Select(i => new
                {
                    i.Payee, i.Category, i.Every, amount = i.Amount is { } a ? Math.Round(a, 2) : (double?)null,
                    monthly = i.Monthly is { } m ? Math.Round(m, 2) : (double?)null, yearly = i.Monthly is { } y ? Math.Round(y * 12, 2) : (double?)null,
                    i.Next, i.Last, i.Seen, i.Service,
                    change = i.Change is { } c ? new { c.From, c.To, c.When } : null,
                }),
                monthly = new { subscriptions = s.MonthlySubscriptions, bills = s.MonthlyBills, payments = s.MonthlyPayments },
            });
        });

        // The cash plan: what has to stay in the spending accounts for what's coming, and what's free for the cards (CashPlan.cs).
        api.MapGet("/cashplan", (CashPlans plans, MonarchData monarch) => plans.Now() is { } p && monarch.Shared() is var shared ? Results.Ok(new
        {
            // With accounts people shared with the house: only those count, and each says whose it is (an id).
            shared = shared.Select(a => new { a.Row.Id, a.Name, a.Row.Institution, by = a.Row.Person }), synced = monarch.LastSync, someHidden = monarch.SomeHidden,
            from = p.From, until = p.Until, cash = p.Cash, cushion = p.Cushion, low = p.Low, lowDay = p.LowDay, reserve = p.Reserve, free = p.Free,
            cardsOwed = p.CardsOwed,
            spending = p.Spending.Select(a => new { a.Name, a.Institution, a.Balance }),
            setAside = p.SetAside.Select(a => new { a.Name, a.Institution, a.Balance }),
            flows = p.Flows.Select(f => new { f.Day, f.What, f.Amount, f.Kind, f.Account }),
            cards = p.Cards.Select(c => new
            {
                c.Name, c.Institution, c.Owed, c.Apr, c.Due, c.Pay, c.AprAfter, c.PromoEnds, c.PromoKind, c.PromoBalance, c.ToClear, c.PayInFull,
                c.LeftAtEnd, c.PaidOff, c.RateKnown, c.Terms, c.AccountId, c.DueDay, Note = CashPlanner.CardNote(c),
                Follows = shared.Any(a => a.Row.Id == c.AccountId),  // its terms are its owner's, changed in their own workspace
            }),
            unknown = p.Unknown.Select(u => new { u.Issuer, u.Due, u.Summary }),
            monthlyLeft = p.MonthlyLeft,
            leftFrom = p.LeftFrom,
            leftUntil = p.LeftUntil,
            lately = CashPlanner.Lately(p),
        }) : Results.NotFound(new { error = "Monarch isn't connected yet." }));

        // The transactions of the last two months, newest first, or those of the last year or so that match some words; each with
        // who it's hidden from. What whoever asks hid is always there, to show it again.
        api.MapGet("/transactions", (string? search, MonarchData monarch, DeltaOptions o) =>
        {
            var words = (search ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var marks = TransactionMarks(o);
            var recent = Days.Today.AddDays(-60);
            return Results.Ok(new
            {
                someHidden = monarch.SomeHidden,
                items = monarch.Transactions(DateOnly.MinValue).AsEnumerable().Reverse().Select(t => (Row: t, Hidden: marks.FirstOrDefault(h => h.Is(t))))
                    .Where(t => words.Length > 0 ? words.All(w => $"{t.Row.Merchant} {t.Row.Category} {t.Row.Account} {MonarchData.Dollars(t.Row.Amount)}".Contains(w, StringComparison.OrdinalIgnoreCase))
                        : t.Row.Date >= recent || t.Hidden is { } h && h.By == (Viewer.Current ?? ""))
                    .Take(300).Select(t => Transaction(t.Row, t.Hidden)),
            });
        });
        api.MapGet("/transactions/{id}", (string id, MonarchData monarch, DeltaOptions o) => monarch.Transactions(DateOnly.MinValue).FirstOrDefault(t => t.Id == id) is { } t
            ? Results.Ok(new { item = Transaction(t, TransactionMarks(o).FirstOrDefault(h => h.Is(t))), holders = monarch.Holders(t.Account) }) : Results.NotFound());

        static object Transaction(MonarchTransaction t, HiddenThing? hidden) => new
        {
            t.Id, t.Date, t.Merchant, t.Amount, t.Category, t.Account, t.Pending, hidden = hidden is null ? null : Hiding.Mark(hidden),
        };
        static List<HiddenThing> TransactionMarks(DeltaOptions o)
        {
            using var db = Data.EngineDb.Open(o);
            return [.. Hiding.Now(db).Where(h => h.Kind == Picture.RecordKinds.Transaction).OrderByDescending(h => h.By == (Viewer.Current ?? ""))];
        }

        // This month's budget, as of the last sync: its own, or the one someone shared with the house.
        api.MapGet("/budget", (MonarchData monarch) => Results.Ok(monarch.Budget().Where(b => b.Type == BudgetLineType.Expense && b.Category.Length > 0 && (b.Budget > 0 || b.Actual > 0))
            .Select(b => new { b.Category, b.Group, b.Budget, b.Actual })));

        // The user's cards as Delta knows them (rates and promotions Monarch doesn't have, paid in full): the Money tab's and the
        // phone's card editor, same as the cardTerms chat tool. A card is by its Monarch account when the editor has it, else by
        // name or bank ("Keystone").
        api.MapGet("/cards", (CreditCards cards) => Results.Ok(cards.All()));

        api.MapPut("/cards", (CardRequest r, CreditCards cards, MonarchData monarch, SharedMoney shared) =>
        {
            if (string.IsNullOrWhiteSpace(r.Card) || r.Card.Length > 100)
            {
                return Results.BadRequest(new { error = "Which card?" });
            }
            if (r.Apr is < 0 or > 100 || r.PromoApr is < 0 or > 100 || r.PromoBalance is < 0 || r.Note?.Length > 500)
            {
                return Results.BadRequest(new { error = "Rates are percentages from 0 to 100, and the balance can't be negative." });
            }
            if (r.DueDay is < 1 or > 31)
            {
                return Results.BadRequest(new { error = "The due day is a day of the month, 1 to 31." });
            }
            if (shared.Follows(r.AccountId) is { } follows)
            {
                return Results.BadRequest(new { error = follows });
            }
            var account = r.AccountId is { Length: > 0 } id ? monarch.Accounts().FirstOrDefault(a => a.Id == id) : null;
            if (r.AccountId is { Length: > 0 } && account is null)
            {
                return Results.BadRequest(new { error = "That card isn't in Monarch now." });
            }
            // The card's terms as given (one left out is cleared), so the editor can remove a promotion.
            return Results.Ok(cards.Replace(new CardChange(r.Card, r.Apr, r.PromoApr, r.PromoEnds, r.PromoKind, r.PromoBalance, r.PaidInFull, r.Note, r.DueDay),
                account, DateTimeOffset.UtcNow));
        });

        api.MapDelete("/cards/{card}", (string card, CreditCards cards, SharedMoney shared) =>
            shared.Follows(card) is { } follows ? Results.BadRequest(new { error = follows }) : cards.Remove(card) ? Results.NoContent() : Results.NotFound(new { error = $"Nothing saved for {card}." }));

        // Rewrite a loop (the website's editor): what, who, which way. Null leaves a field; due has its own endpoint.
        api.MapPut("/loops/{id:long}", (long id, LoopEditRequest request, Loops loops, Contacts contacts, Corrections corrections) =>
        {
            if (request.What is { } w && string.IsNullOrWhiteSpace(w))
            {
                return Results.BadRequest(new { error = "what can't be empty" });
            }
            var direction = EnumText.Parse<LoopDirection>(request.Direction);
            if (request.Direction is not null && direction is null)
            {
                return Results.BadRequest(new { error = "direction must be mine or theirs" });
            }
            var person = request.Person is null ? null
                : string.IsNullOrWhiteSpace(request.Person) ? "someone"
                : contacts.NameFor(request.Person);
            var before = loops.Source(id)?.Loop;
            if (!loops.Edit(id, request.What?.Trim(), person, direction))
            {
                return Results.NotFound();
            }
            corrections.LearnFromEdit(before!, request.What?.Trim(), person, direction, "web");
            return Results.Ok(new { ok = true, person });
        });

        // Delete a loop that was never real (kept as deleted so its source doesn't make it again). One Delta made is a
        // lesson, like "not for me".
        api.MapDelete("/loops/{id:long}", (long id, Loops loops, Corrections corrections) =>
        {
            corrections.LearnFromDelete(id, "web");
            return loops.Delete(id) ? Results.Ok(new { ok = true }) : Results.NotFound();
        });

        Handover.Map(api);
        MoneySource.Map(api);
        HouseCalendars.Map(api);
        HouseTrips.Map(api);
        HouseDeliveries.Map(api);
        HousePeople.Map(api);
        HouseGoals.Map(api);
        Hiding.Map(api);

        // Something the user adds by hand from the app.
        api.MapPost("/loops", (LoopAddRequest request, Loops loops, Contacts contacts, IServiceProvider services) =>
        {
            if (string.IsNullOrWhiteSpace(request.What) || EnumText.Parse<LoopDirection>(request.Direction) is not { } direction)
            {
                return Results.BadRequest(new { error = "direction (mine/theirs) and what are required" });
            }
            var does = request.Doing is null ? default : Doing.Read(services.GetService<IHouseDoers>()?.Doers() ?? [], request.Doing, request.Doer);
            if (does.Problem is { } problem)
            {
                return Results.BadRequest(new { error = problem });
            }
            var person = string.IsNullOrWhiteSpace(request.Person) ? "someone"
                : contacts.NameFor(request.Person);
            var id = loops.Add(direction, LoopSource.Manual, "", person, null, request.What.Trim(), Loops.Day(request.Due),
                DateTimeOffset.Now, null, deadline: Loops.Day(request.Deadline));
            if (id is { } added && does.Is is { } who)
            {
                loops.SetDoing(added, who.Doing, who.Doer);
            }
            services.GetService<Delta.Agent.Picture.Publisher>()?.Poke();
            return Results.Ok(new { id });
        });

        // Source adapters (phone: texts, voicemail transcripts; meeting transcripts; notes) push items here.
        api.MapPost("/loops/ingest", async (IngestItem item, LoopIngest ingest, HttpContext http, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(item.Text) || LoopIngest.SourceOf(item.Source) is null)
            {
                return Results.BadRequest(new { error = "text is required, and source must be text, voicemail, note or meeting" });
            }
            try
            {
                return Results.Ok(new { added = await ingest.IngestAsync(item, ct) });
            }
            catch (BackgroundPausedException ex)
            {
                // Nothing was stored: send it again after midnight.
                http.Response.Headers.RetryAfter = ((int)(DateTime.Today.AddDays(1).AddMinutes(1) - DateTime.Now).TotalSeconds).ToString();
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        // A file goes up in pieces first (the reverse proxy takes 5 MB a request): start, send each piece at its offset, then
        // POST /captures with the upload's id.
        api.MapPost("/captures/uploads", (Captures captures) => Results.Ok(new { id = captures.StartUpload() }));

        api.MapPut("/captures/uploads/{id}", async (string id, long? offset, HttpRequest request, Captures captures, CancellationToken ct) =>
        {
            try
            {
                return await captures.AppendUploadAsync(id, offset ?? 0, request.Body, ct) is { } length
                    ? Results.Ok(new { length }) : Results.NotFound(new { error = "No such upload (they expire after a day)." });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        api.MapPost("/captures", async (CaptureInput input, Captures captures, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(CaptureView(await captures.AddAsync(input with { Source = input.Source ?? "api" }, ct)));
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidDataException)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        api.MapGet("/captures", (string? kind, string? q, int? days, int? max, Captures captures) =>
            Results.Ok(captures.List(max ?? 100, kind, q, days).Select(CaptureView)));

        // By meaning: passages, best first, with where they're from.
        api.MapGet("/captures/search", async (string q, string? person, string? kind, Captures captures, CancellationToken ct) =>
            Results.Ok(await captures.SearchAsync(q, 12, person, kind, ct)));

        // The calendar around a time, to choose which event a meeting was.
        api.MapGet("/captures/events", async (DateTimeOffset? at, Captures captures, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok((await captures.EventsNearAsync(at ?? DateTimeOffset.Now, ct)).Select(e => new { e.Title, e.Start, e.End, e.Location }));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Results.Ok(Array.Empty<object>());  // no calendar: the picker is just empty
            }
        });

        api.MapGet("/captures/{id:long}", (long id, Captures captures, SourceLinks links) =>
            captures.Get(id) is { } c
                ? Results.Ok(new
                {
                    capture = CaptureView(c),
                    text = captures.TextOf(id),
                    items = captures.LoopsOf(id).Select(l => new { l.Id, l.Direction, l.Person, l.What, l.Due, l.Deadline, l.Status }),
                })
                : Results.NotFound());

        api.MapGet("/captures/{id:long}/file", (long id, Captures captures) =>
            captures.Get(id) is { HasFile: true } c && captures.FilePath(id) is { } path
                ? Results.File(path, c.MediaType ?? "application/octet-stream", c.FileName, enableRangeProcessing: true)
                : Results.NotFound());

        api.MapPut("/captures/{id:long}", (long id, CaptureEdit edit, Captures captures) =>
            captures.Edit(id, edit) is { } c ? Results.Ok(CaptureView(c)) : Results.NotFound());

        api.MapPost("/captures/{id:long}/reread", (long id, Captures captures) =>
            captures.Reread(id) ? Results.Ok(new { ok = true }) : Results.NotFound());

        api.MapDelete("/captures/{id:long}", (long id, Captures captures) =>
            captures.Delete(id) ? Results.Ok(new { ok = true }) : Results.NotFound());

        // One package with its history, each step linking back to the email it came from.
        api.MapGet("/packages/{id:long}", (long id, Packages packages, SourceLinks links, DeltaOptions o) =>
        {
            if (packages.Get(id) is not { } p)
            {
                return Results.NotFound();
            }
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.Now, TimeZoneInfo.FindSystemTimeZoneById(o.You.TimeZone)).Date);
            return Results.Ok(new
            {
                card = PackageCard(p, o, today),
                p.OrderRef, p.HeldSince, p.Location,
                events = packages.Events(id).Select(e => new
                {
                    e.At, e.Status, e.Detail, e.Source,
                    link = e.Account is { } a && e.MessageId is { } m ? links.Gmail(a, e.ThreadId, m) : null,
                }),
                postOffice = new { name = o.You.PostOfficeName, address = o.You.PostOffice?.Address?.ToString() ?? "" },
            });
        });

        // The user got it (picked it up at the post office, or it turned up).
        api.MapPost("/packages/{id:long}/picked-up", (long id, Packages packages) =>
            packages.PickedUp(id) ? Results.Ok(new { ok = true }) : Results.NotFound());

        // Not one the user cares about (or not theirs): hidden.
        api.MapPost("/packages/{id:long}/hide", (long id, Packages packages) =>
            packages.Hide(id) ? Results.Ok(new { ok = true }) : Results.NotFound());

        // A photo of a notice left in the PO box (PS Form 3849): read, and kept as something waiting at the post office.
        api.MapPost("/packages/slip", async (SlipRequest request, Packages packages, DeltaOptions o, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.Image) || request.Image.Length > 9_000_000)
            {
                return Results.BadRequest(new { error = "a photo (base64, under about 6 MB) is required" });
            }
            try
            {
                var p = await packages.AddSlipAsync(request.Image, request.MediaType ?? "image/jpeg", ct);
                var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.Now, TimeZoneInfo.FindSystemTimeZoneById(o.You.TimeZone)).Date);
                return p is null ? Results.BadRequest(new { error = "That doesn't look like a delivery notice." })
                    : Results.Ok(PackageCard(p, o, today));
            }
            catch (BackgroundPausedException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        // For the app's and the website's Shopping screen: the list in groups (a store it's pinned to, else the kind of store that
        // sells it), what's usually bought by now, what was bought lately (one tap puts it back), and stores used before.
        // Facts about the house, for everyone it's shared with. Their Deltas read their own copy (HouseFactsView).
        api.MapGet("/house-facts", (HouseFacts facts) => Results.Ok(new { facts = facts.All() }));

        api.MapPost("/house-facts", (HouseFactRequest request, HouseFacts facts) =>
        {
            if (HouseFacts.Problem(request.Text) is { } problem)
            {
                return Results.BadRequest(new { error = problem });
            }
            var (fact, already) = facts.Add(request.Text!, request.Pinned == true);
            return Results.Ok(new { fact.Id, already });
        });

        api.MapPut("/house-facts/{id:long}", (long id, HouseFactRequest request, HouseFacts facts) =>
            HouseFacts.Problem(request.Text) is { } problem ? Results.BadRequest(new { error = problem })
                : facts.Edit(id, request.Text!) ? Results.Ok(new { ok = true }) : Results.NotFound());

        api.MapPost("/house-facts/{id:long}/pin", (long id, PinRequest request, HouseFacts facts) =>
            facts.Pin(id, request.Pinned) ? Results.Ok(new { ok = true }) : Results.NotFound());

        api.MapDelete("/house-facts/{id:long}", (long id, HouseFacts facts) => facts.Remove(id) ? Results.Ok(new { ok = true }) : Results.NotFound());

        api.MapGet("/shopping", async (Shopping shopping, Errands errands, HomeAssistant ha, DeltaOptions own, ILogger<Shopping> log, CancellationToken ct) =>
        {
            try
            {
                await shopping.MoveInFromHomeAssistantAsync(ha, ct);  // anything just added by voice or HA's app shows now
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogDebug("Couldn't read Home Assistant's shopping list: {Message}", ex.Message);
            }
            var now = DateTimeOffset.Now;
            var open = shopping.OpenItems();
            var kinds = await errands.ShoppingKindsAsync(open.Select(i => i.Name), ct);
            return Results.Ok(ShoppingJson(ShoppingView.Group(open, kinds), shopping.BuyAgain(now), shopping.RecentlyBought(30, now), shopping.Stores(), own.Compartment));
        });

        // Put something on the list ("2 lbs ground beef": the amount is read from the text unless quantity is given).
        api.MapPost("/shopping", (ShoppingAddRequest request, Shopping shopping) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return Results.BadRequest(new { error = "name is required" });
            }
            var (item, merged) = shopping.Add(request.Name, request.Quantity, request.Note, request.Store, ShoppingSource.Web);
            return Results.Ok(new { item.Id, merged, item = ShoppingItemJson(item) });
        });

        // Change an item: null leaves a field; "" clears quantity, note or store.
        api.MapPut("/shopping/{id:long}", (long id, ShoppingEditRequest request, Shopping shopping) =>
            request.Name is { } n && string.IsNullOrWhiteSpace(n) ? Results.BadRequest(new { error = "name can't be empty" })
            : shopping.Edit(id, request.Name, request.Quantity, request.Note, request.Store) ? Results.Ok(new { ok = true }) : Results.NotFound());

        // Bought, taken off (removed), or back on the list (open).
        api.MapPost("/shopping/{id:long}/status", (long id, ShoppingStatusRequest request, Shopping shopping) =>
            EnumText.Parse<ShoppingStatus>(request.Status) is not { } status
                ? Results.BadRequest(new { error = "status must be open, bought or removed" })
                : shopping.SetStatus(id, status) ? Results.Ok(new { ok = true }) : Results.NotFound());

        // Back on the list as last bought (buy again, or from recently bought).
        api.MapPost("/shopping/again", (ShoppingKeyRequest request, Shopping shopping) =>
            shopping.Again(request.Key ?? "", ShoppingSource.Web) is { } added ? Results.Ok(new { added.Item.Id, added.Merged }) : Results.NotFound());

        // Not now: a buy-again idea stays away for about another of its intervals.
        api.MapPost("/shopping/dismiss", (ShoppingKeyRequest request, Shopping shopping) =>
        {
            if (string.IsNullOrWhiteSpace(request.Key))
            {
                return Results.BadRequest(new { error = "key is required" });
            }
            shopping.Dismiss(request.Key, request.Days ?? 7, DateTimeOffset.Now);
            return Results.Ok(new { ok = true });
        });

        // Read new shipping emails and digests now (normally on each watchtower pass).
        api.MapPost("/packages/scan", async (int? max, Packages packages, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(new { read = await packages.ReadNewAsync(Math.Clamp(max ?? 25, 1, 200), ct), waiting = packages.Pending() });
            }
            catch (BackgroundPausedException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        // One person's profile.
        api.MapGet("/people/{name}", (string name, People people) => Results.Ok(people.Profile(name)));

        // Something the user tells Delta about someone (kept at once).
        api.MapPost("/people/{name}/facts", (string name, LessonRequest request, People people) =>
            Quarantine.Clip(request.Text, 200) is { Length: > 0 } text ? Results.Ok(people.AddFact(name, text)) : Results.BadRequest(new { error = "text is required" }));

        // Keep (optionally reworded) or turn down a fact Delta noticed.
        api.MapPost("/people/notes/{id:long}", (long id, SuggestionAnswer answer, People people) =>
            answer.Keeps is not { } keep ? Results.BadRequest(new { error = SuggestionAnswer.Error })
            : people.Decide(id, keep, answer.Text) ? Results.Ok(new { ok = true }) : Results.NotFound());

        // Forget a fact or something going on (it isn't noted again).
        api.MapDelete("/people/notes/{id:long}", (long id, People people) => people.Remove(id) ? Results.Ok(new { ok = true }) : Results.NotFound());

        // "Not right": what Delta thought someone usually needs from the user (People.Needs.cs); not found again.
        api.MapDelete("/people/needs/{id:long}", (long id, People people) => people.RemoveNeed(id) ? Results.Ok(new { ok = true }) : Results.NotFound());

        // Who they're related to, and how they communicate.
        PeopleApi.Map(api);

        // Read new exchanges now (normally nightly).
        api.MapPost("/people/run", async (int? max, People people, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok((await people.RunAsync(Math.Clamp(max ?? 12, 1, 50), ct)).Select(r => new { r.Person, r.Facts, r.Now }));
            }
            catch (BackgroundPausedException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        api.MapGet("/monarch", (Monarch monarch) =>
        {
            var s = monarch.Status();
            return Results.Ok(new { connected = monarch.Connected, connectedAt = s.ConnectedAt, error = s.LastError });
        });

        // ---- Phase 3 & 4 Engine-scoped endpoints (forwarded by Delta Hub to Open workspaces via EngineForward) ----

        ActionsApi.MapEngine(api);

        HealthApi.MapEngine(api);
    }

    /// <summary>
    /// The user is talking with someone (a call; the number or name the phone has): who that is here, and their "next time I
    /// talk to…" reminders and what's worth asking them, now counted as shown. The call goes in this engine's activity (who
    /// the user talks to, and when) unless <see cref="PresenceRequest.RemindersOnly"/>: Delta asks every workspace, and only
    /// one of them keeps it.
    /// </summary>
    public static JsonObject Presence(PresenceRequest request, PersonReminders reminders, Contacts contacts, Activity activity)
    {
        var person = request.Number is { Length: > 0 } number && contacts.ByPhone(number) is { } card ? card.Name
            : request.Name is { Length: > 0 } name ? reminders.Canonical(name) : null;
        if (person is null)
        {
            return new JsonObject { ["person"] = null, ["reminders"] = new JsonArray() };
        }
        if ((request.Channel ?? "call") == "call" && request.RemindersOnly != true)
        {
            activity.Record(new ActivityEvent(ActivityStream.Call, person, "call", DateTimeOffset.Now));  // who the user talks to, and when
        }
        var due = reminders.Touch(person, request.Channel ?? "call", DateTimeOffset.Now, notify: false);
        var items = PersonReminders.Items(due);
        var list = new JsonArray([.. due.Select((l, i) => (JsonNode)new JsonObject
        {
            ["id"] = l.Id, ["what"] = l.What, ["when"] = items[i].When, ["category"] = items[i].Category,
        })]);
        // Then what's worth asking them, from what's going on with them lately (shown like a reminder on the call screen).
        foreach (var a in reminders.Asks(person, mark: true))
        {
            list.Add(new JsonObject { ["id"] = 0L, ["what"] = $"Ask: {a}", ["when"] = "", ["category"] = "note" });
        }
        return new JsonObject { ["person"] = person, ["reminders"] = list };
    }

    // A package card as JSON (its notes as objects, not tuples).
    /// <summary>A capture for the website and the app (its text comes separately, with GET /captures/{id}).</summary>
    internal static object CaptureView(Capture c) => new
    {
        c.Id, c.Kind, c.Title, c.Source, c.Created, c.At, c.Status, c.Progress, c.Error, c.Summary, c.Decisions, c.Questions, c.People,
        c.Speakers, c.Me, c.EventTitle, c.EventStart, c.FileName, c.MediaType, c.FileSize, c.Note, c.Chars, c.Duration, c.ReadAt, c.Hidden,
        link = $"delta://notes/{c.Id}",
    };

    internal static string? BookingProblem(BookingEdit e, bool adding)
    {
        if (adding ? string.IsNullOrWhiteSpace(e.Title) : e.Title is { } t && string.IsNullOrWhiteSpace(t))
        {
            return "A booking needs a name.";
        }
        if (e.Status is { } status && !Itineraries.EditableStatuses.Contains(status))
        {
            return $"status must be one of {string.Join(", ", Itineraries.EditableStatuses.Select(s => s.Name()))}";
        }
        foreach (var (name, value) in new[] { ("start", e.Start), ("end", e.End) })
        {
            if (value is { Length: > 0 } v && !System.Text.RegularExpressions.Regex.IsMatch(v.Trim(), @"^\d{4}-\d\d-\d\d(T\d\d:\d\d)?$"))
            {
                return $"{name} must be YYYY-MM-DD or YYYY-MM-DDTHH:MM";
            }
        }
        if (e.Start is { Length: > 0 } s && e.End is { Length: > 0 } en && string.CompareOrdinal(en.Trim(), s.Trim()) < 0)
        {
            return "It can't end before it starts.";
        }
        return null;
    }

    /// <param name="workspace">Whose list it is: the phone's changes name it, so one made offline reaches this list whichever is the house's by then.</param>
    internal static object ShoppingJson(List<ShoppingGroup> groups, List<BuyAgainIdea> again, List<ShoppingItem> recent, List<string> stores, string workspace) => new
    {
        @in = workspace,
        count = groups.Sum(g => g.Items.Count),
        groups = groups.Select(g => new { g.Key, g.Title, g.Kind, items = g.Items.Select(ShoppingItemJson) }),
        buyAgain = again.Select(a => new { a.Key, a.Name, a.Quantity, a.Store, a.EveryDays, a.DaysSince, a.Times }),
        recent = recent.Take(20).Select(ShoppingItemJson),
        stores,
    };

    internal static object ShoppingItemJson(ShoppingItem i) => new
    {
        i.Id, i.Name, i.Key, i.Quantity, i.Note, i.Store, i.Text, i.Added, i.Source, i.Status, i.DoneAt, i.Hidden,
    };

    /// <summary>One of this engine's packages as a card (by its number here; its global id names this engine's compartment).</summary>
    private static JsonObject PackageCard(Package p, DeltaOptions o, DateOnly today) =>
        PackagesView.Plain(p, ItemId.Of(Compartments.Owners.For(o).Self, RecordKinds.Package, p.Id), false, today, o.You.PostOfficeName);
}

using System.Text.Json.Nodes;

namespace Delta.Agent;

/// <summary>
/// The Actions page's routes: what waits for a tap, how far Delta may go on its own, and the playbooks; and, for a
/// workspace, whom it may message and the time it blocked. Each engine serves its own, and Delta its own under
/// <c>/delta</c>: the page shows them as one.
/// </summary>
public static class ActionsApi
{
    public sealed record TierRequest(string? Pattern, AutonomyTier? Tier);

    public sealed record OfferAnswer(bool Keep);

    /// <summary>A playbook as edited: what isn't given stays as it is.</summary>
    public sealed record PlaybookEdit(string? Name, string? Description, bool? Enabled, AutonomyTier? Tier, int? CooldownMinutes,
        PlaybookTriggerKind? TriggerKind, JsonObject? Trigger, PlaybookConditions? Conditions, List<PlaybookStep>? Steps);

    public sealed record AllowRequest(string? ContactName, string? Channel, string? Recipient, string? RuleKey, int? MaxPerDay);

    public sealed record AllowEdit(bool? Enabled, int? MaxPerDay, string? Recipient);

    /// <summary>What Delta can do by itself out of the box, so its tier can be set before it first comes up.</summary>
    private static readonly IReadOnlyDictionary<string, string> Known = new Dictionary<string, string>
    {
        ["ha:lightsOffWhenEmpty"] = "Turn off lights left on when nobody's home",
        ["ha:lockDoor"] = "Lock a door left unlocked",
        ["ha:closeWhenOpen"] = "Close a garage or gate left open",
        ["cal:travelBuffer"] = "Block the drive between two plans",
        ["todo:insight:packagePickup"] = "Put package pickups on your list",
        ["todo:insight:money"] = "Put bills on your list",
    };

    /// <summary>The routes both have: Delta's own queue and playbooks, or an engine's.</summary>
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/actions", (Actions actions, Insights insights, Suggestions suggestions) =>
        {
            var active = actions.Active();
            var recent = actions.Recent(60);
            var offers = suggestions.Pending().Where(s => s.IsAutonomyUpgrade)
                .Select(s => (s.Id, s.Text, Offer: AutonomyUpgradeProposal.Decode(s.Value))).Where(s => s.Offer is not null).ToList();
            var policies = actions.AllPolicies().Where(p => Actions.HasOwnTier(p.PatternKey)).ToDictionary(p => p.PatternKey);
            return Results.Ok(new
            {
                active = active.Select(a => View(a, insights)),
                recent = recent.Where(a => a.Status is not (ActionStatus.Staged or ActionStatus.PendingSend)).Take(40).Select(a => View(a, insights)),
                autonomy = Known.Keys.Union(policies.Keys).Select(key =>
                {
                    var p = policies.GetValueOrDefault(key);
                    return new
                    {
                        pattern = key,
                        title = Title(key, recent),
                        tier = p?.Tier ?? AutonomyTier.Stage,
                        approvals = p?.ConsecutiveApprovals ?? 0,
                        undos = p?.TotalUndos ?? 0,
                        used = p is not null,
                        p?.Updated,
                    };
                }).OrderByDescending(p => p.used).ThenBy(p => p.title, StringComparer.CurrentCulture),
                needed = Actions.ApprovalsForUpgrade,
                offers = offers.Select(o => new { o.Id, o.Text, pattern = o.Offer!.PatternKey, to = o.Offer.ToTier }),
            });
        });

        // How many wait for an answer (the sidebar's badge).
        api.MapGet("/actions/waiting", (Actions actions) => Results.Ok(new { waiting = actions.Active().Count }));

        // Closing the page that asked doesn't stop it halfway.
        api.MapPost("/actions/{id:long}/approve", async (long id, Actions actions) =>
            Answer(await actions.ApproveAsync(id, Via(), CancellationToken.None)));

        api.MapPost("/actions/{id:long}/undo", async (long id, Actions actions) =>
            Answer(await actions.UndoAsync(id, Via(), CancellationToken.None)));

        // Not this one: a staged move is dropped, a message about to go isn't sent.
        api.MapPost("/actions/{id:long}/cancel", (long id, Actions actions) =>
            actions.DismissOrCancel(id, Via()) ? Results.Ok(new { ok = true })
            : Results.Conflict(new { error = "Too late: it's been decided already." }));

        api.MapPost("/autonomy", (TierRequest request, Actions actions) =>
            request.Pattern is not { Length: > 0 } pattern || request.Tier is not { } tier || !Enum.IsDefined(tier)
                ? Results.BadRequest(new { error = "Say what, and how far Delta may go." })
            : !Actions.HasOwnTier(pattern) ? Results.BadRequest(new { error = "That's set on its playbook, or under Sending." })
            : Results.Ok(new { ok = true, tier = actions.SetTier(pattern, tier).Tier }));

        api.MapDelete("/autonomy", (string pattern, Actions actions) => actions.Forget(pattern) ? Results.Ok(new { ok = true }) : Results.NotFound());

        api.MapPost("/autonomy/offers/{id:long}", (long id, OfferAnswer answer, Suggestions suggestions) =>
            suggestions.Get(id) is not { IsAutonomyUpgrade: true } || !suggestions.Decide(id, answer.Keep, null, null, Via()).Found
                ? Results.NotFound(new { error = "That's been answered already." }) : Results.Ok(new { ok = true }));

        MapPlaybooks(api);
    }

    private static void MapPlaybooks(RouteGroupBuilder api)
    {
        api.MapGet("/playbooks", (Playbooks playbooks) =>
        {
            var last = playbooks.LastRuns();
            return Results.Ok(new { playbooks = playbooks.All(includeDisabled: true).Select(p => View(p, last.GetValueOrDefault(p.Id))) });
        });

        // What the form offers here.
        api.MapGet("/playbooks/form", (PlaybookRunner runner, DeltaOptions options) => Results.Ok(new
        {
            triggers = PlaybookForm.Triggers.Select(t => t with { Unavailable = runner.CantTrigger(EnumText.Parse<PlaybookTriggerKind>(t.Kind)!.Value) ?? "" }),
            // Messages go from an Open workspace, and a draft into a workspace's mail: Delta itself has neither.
            steps = PlaybookForm.Steps.Where(s => EnumText.Parse<ActionKind>(s.Kind)!.Value is var kind
                && (CanSend(options) || Actions.IsSafeNonMessaging(kind)) && (options.Engine || kind != ActionKind.GmailDraft)),
        }));

        api.MapGet("/playbooks/{id:long}/runs", (long id, int? take, Playbooks playbooks) =>
            Results.Ok(new { runs = playbooks.RecentRuns(id, Math.Clamp(take ?? 20, 1, 100)).Select(View) }));

        api.MapPost("/playbooks", (PlaybookEdit edit, Playbooks playbooks, PlaybookRunner runner, DeltaOptions options) =>
        {
            if (string.IsNullOrWhiteSpace(edit.Name))
            {
                return Results.BadRequest(new { error = "It needs a name." });
            }
            if (edit.TriggerKind is not { } trigger)
            {
                return Results.BadRequest(new { error = "Say what starts it." });
            }
            var config = (edit.Trigger ?? []).ToJsonString();
            if ((runner.CantTrigger(trigger) ?? PlaybookForm.Problem(trigger, config, edit.Steps ?? [], CanSend(options))) is { } problem)
            {
                return Results.BadRequest(new { error = problem });
            }
            var made = playbooks.Create(edit.Name, edit.Description ?? "", trigger, config, edit.Steps!, edit.Tier ?? AutonomyTier.Stage, edit.Conditions,
                edit.CooldownMinutes ?? 60, edit.Enabled ?? true);
            return Results.Ok(View(made, null));
        });

        api.MapPut("/playbooks/{id:long}", (long id, PlaybookEdit edit, Playbooks playbooks, PlaybookRunner runner, Suggestions suggestions, DeltaOptions options) =>
        {
            if (playbooks.Get(id) is not { } was)
            {
                return Results.NotFound();
            }
            var trigger = edit.TriggerKind ?? was.TriggerKind;
            // Another kind of trigger takes other things: what the last one took goes.
            var config = edit.Trigger?.ToJsonString() ?? (trigger == was.TriggerKind ? was.TriggerConfigJson : "{}");
            // Turning one on or off always works, whatever is wrong with it.
            var checks = edit.TriggerKind is not null || edit.Trigger is not null || edit.Steps is not null;
            if (edit.Name is not null && string.IsNullOrWhiteSpace(edit.Name))
            {
                return Results.BadRequest(new { error = "It needs a name." });
            }
            if (checks && ((trigger != was.TriggerKind ? runner.CantTrigger(trigger) : null)
                ?? PlaybookForm.Problem(trigger, config, edit.Steps ?? was.Steps(), CanSend(options))) is { } problem)
            {
                return Results.BadRequest(new { error = problem });
            }
            if (edit.Tier is { } tier && tier != was.Tier)
            {
                suggestions.WithdrawAutonomyUpgrade(Actions.PlaybookPattern(id));  // answered by this
            }
            playbooks.Update(id, edit.Name, edit.Description, edit.Enabled, edit.Tier, config, edit.Steps, edit.CooldownMinutes, trigger, edit.Conditions);
            return Results.Ok(View(playbooks.Get(id)!, playbooks.LastRuns().GetValueOrDefault(id)));
        });

        api.MapDelete("/playbooks/{id:long}", (long id, Playbooks playbooks, Suggestions suggestions) =>
        {
            suggestions.WithdrawAutonomyUpgrade(Actions.PlaybookPattern(id));
            return playbooks.Delete(id) ? Results.Ok(new { ok = true }) : Results.NotFound();
        });

        // Now, whatever it waits for: it does as much by itself as it's allowed to.
        api.MapPost("/playbooks/{id:long}/run", async (long id, Playbooks playbooks) =>
            playbooks.Get(id) is { } p ? Results.Ok(View(await playbooks.ExecutePlaybookAsync(p, "You ran it", DateTimeOffset.Now, CancellationToken.None))) : Results.NotFound());
    }

    /// <summary>A workspace's own: whom it may message, what it sent, and the time it blocked on the calendar.</summary>
    public static void MapEngine(RouteGroupBuilder api)
    {
        Map(api);

        api.MapGet("/outbox", (MailOutbox outbox, Playbooks playbooks, DeltaOptions options) => Results.Ok(new
        {
            canSend = CanSend(options),
            allowed = outbox.Allowlist().Select(a => new { a.Id, a.ContactName, a.Channel, a.Recipient, a.RuleKey, rule = Rule(a.RuleKey, playbooks), a.MaxPerDay, a.Enabled }),
            log = outbox.RecentLog(50).Select(m => new { m.Id, m.SentAt, m.Channel, m.Recipient, m.ContactName, rule = Rule(m.RuleKey, playbooks), m.Subject, m.BodyPreview, m.Status }),
            // What may be allowed: a playbook with a step that sends.
            rules = playbooks.All(includeDisabled: true).Where(p => p.Steps().Any(s => !Actions.IsSafeNonMessaging(s.Kind)))
                .Select(p => new { key = Actions.PlaybookPattern(p.Id), title = p.Name, byItself = p.Tier == AutonomyTier.Autonomous,
                    to = p.Steps().Where(s => !Actions.IsSafeNonMessaging(s.Kind)).Select(s => new
                    {
                        contactName = PlaybookForm.Text(s.Payload, "contactName"), recipient = PlaybookForm.Text(s.Payload, "to"),
                        channel = s.Kind == ActionKind.SendEmail ? "email" : "text",
                    }) }),
        }));

        api.MapPost("/outbox/allowlist", (AllowRequest request, MailOutbox outbox, DeltaOptions options) =>
        {
            if (!CanSend(options))
            {
                return Results.BadRequest(new { error = "Messages can't be sent from a Sealed workspace." });
            }
            if (string.IsNullOrWhiteSpace(request.ContactName) || string.IsNullOrWhiteSpace(request.Recipient) || string.IsNullOrWhiteSpace(request.RuleKey)
                || request.Channel?.Trim().ToLowerInvariant() is not ("email" or "text"))
            {
                return Results.BadRequest(new { error = "Say who, how (email or text), their address or number, and for which playbook." });
            }
            return Results.Ok(new { ok = true, outbox.Allow(request.ContactName, request.Channel, request.Recipient, request.RuleKey, request.MaxPerDay ?? 3).Id });
        });

        api.MapPut("/outbox/allowlist/{id:long}", (long id, AllowEdit edit, MailOutbox outbox) =>
            outbox.ChangeAllowed(id, edit.Enabled, edit.MaxPerDay, edit.Recipient) ? Results.Ok(new { ok = true }) : Results.NotFound());

        api.MapDelete("/outbox/allowlist/{id:long}", (long id, MailOutbox outbox) =>
            outbox.RemoveAllowed(id) ? Results.Ok(new { ok = true }) : Results.NotFound());

        api.MapGet("/calendar/blocks", (GoogleCalendar calendar) => Results.Ok(new
        {
            connected = calendar.Connected,
            blocks = calendar.ManagedBlocks().Where(b => b.End >= DateTime.Now.AddDays(-7)).Select(b => new { b.Id, b.Title, b.Start, b.End }),
        }));

        api.MapDelete("/calendar/blocks/{id:long}", async (long id, GoogleCalendar calendar, CancellationToken ct) =>
        {
            if (calendar.ManagedBlocks().FirstOrDefault(b => b.Id == id) is not { } block)
            {
                return Results.NotFound();
            }
            try
            {
                return await calendar.RemoveManagedBlockAsync(block.SourceKey, ct) ? Results.Ok(new { ok = true })
                    : Results.Json(new { error = "Google Calendar didn't take it off. Try again, or delete it there." }, statusCode: StatusCodes.Status502BadGateway);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
            {
                return Results.Json(new { error = $"Google Calendar can't be reached: {ex.Message}" }, statusCode: StatusCodes.Status502BadGateway);
            }
        });
    }

    /// <summary>Whether messages may be sent from here at all: an Open workspace's own engine.</summary>
    private static bool CanSend(DeltaOptions options) => options.Engine && options.IsOpenWorkspace;

    private static string Via() => ChangeScope.Current?.Via is { Length: > 0 } via ? via : "web";

    private static IResult Answer(ActionExecutionResult result) =>
        result.Ok ? Results.Ok(new { ok = true, message = result.Message }) : Results.BadRequest(new { error = result.Message });

    private static object View(ProposedAction a, Insights insights) => new
    {
        a.Id, a.Title, a.Summary, kind = a.ActionKind, a.Status, a.Created, a.DecidedAt, a.ExecuteAt, a.ResultNote,
        expires = a.Status == ActionStatus.Staged ? a.Created.AddHours(Actions.StaleActionHours) : (DateTimeOffset?)null,
        canUndo = a.Status == ActionStatus.Executed && !string.IsNullOrWhiteSpace(a.UndoPayloadJson),
        message = Actions.IsSafeNonMessaging(a.ActionKind) ? null : Message(a),
        playbook = Actions.PlaybookOf(a.PatternKey),
        because = a.InsightId is { } i ? insights.Get(i)?.Detail : null,
    };

    /// <summary>Who a message goes to and all of what it says: what's approved is seen whole.</summary>
    private static object Message(ProposedAction a)
    {
        var p = PlaybookForm.Parse(a.PayloadJson);
        return new { to = PlaybookForm.Text(p, "to"), subject = PlaybookForm.Text(p, "subject"), body = PlaybookForm.Text(p, "body") };
    }

    private static object View(Playbook p, PlaybookRun? last) => new
    {
        p.Id, p.Name, p.Description, p.Enabled, p.Tier, p.CooldownMinutes, p.TriggerKind, trigger = PlaybookForm.Parse(PlaybookForm.Tidy(p.TriggerKind, p.TriggerConfigJson)),
        when = PlaybookForm.Describe(p), conditions = p.Conditions(), steps = p.Steps(), p.Created, last = last is null ? null : View(last),
    };

    private static object View(PlaybookRun r) => new { r.Id, r.TriggeredAt, r.TriggerDetail, r.Status, r.Result };

    private static string Title(string pattern, IReadOnlyList<ProposedAction> recent) =>
        Known.TryGetValue(pattern, out var title) ? title
        : pattern.StartsWith("draft:reply:", StringComparison.Ordinal)
            ? $"Draft replies to {System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(pattern["draft:reply:".Length..])}"
        : recent.FirstOrDefault(a => a.PatternKey == pattern)?.Title ?? pattern;

    private static string Rule(string key, Playbooks playbooks) =>
        Actions.PlaybookOf(key) is { } id ? playbooks.Get(id)?.Name ?? "A deleted playbook" : key;
}

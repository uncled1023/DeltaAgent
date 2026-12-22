using System.Globalization;
using System.Text.Json.Serialization;
using Delta.Agent.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>
/// Settings › Delta › Learning: what the weekly tidying set aside (and bringing it back), what learning may spend, and the log
/// of what the user did with what Delta produced. Each process tidies its own memory, so each engine serves its own, and Delta
/// its own under <c>/delta</c>. How hard Delta thinks about what (<see cref="MapRouting"/>) is its chat's, so only Delta's.
/// </summary>
public static class LearningApi
{
    public sealed record RestoreRequest(CurationKind Kind, long Id);

    public sealed record RuleRequest(string? Tier, string? Effort);

    public sealed record PhraseRequest(string? Phrase, string? Tool);

    /// <summary>One thing the user did with what Delta produced, and what it was about, where that isn't in its detail.</summary>
    public sealed record LoggedReaction(long Id, DateTimeOffset Time, FeedbackKind Kind, FeedbackSignal Signal, string? Detail, string? Via, string? About);

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/learning/curation", (Curation curation, Quarantine quarantine) => Results.Ok(new
        {
            runs = curation.RecentRuns(30).Select(r => new { r.Id, r.Time, summary = Curation.Says(r), items = CurationItem.Read(r.DetailJson).Count }),
            running = curation.Running,
            failed = curation.Failed,
            next = curation.Next(DateTimeOffset.Now, curation.LastRun()?.Time),
            // Learning stops first, so there's always some left for what can't wait.
            budget = new { quarantine.BackgroundToday.Used, learning = quarantine.LearningBudget, all = quarantine.BackgroundToday.Budget },
        }));

        // One time it tidied: each thing, in words, and how it stands now (also when it was brought back from History).
        api.MapGet("/learning/curation/{id:long}", (long id, Curation curation) =>
            curation.Run(id) is { } run ? Results.Ok(new { run.Id, run.Time, summary = Curation.Says(run), items = curation.Items(run) }) : Results.NotFound());

        api.MapPost("/learning/curation/{id:long}/restore", (long id, RestoreRequest request, Curation curation) =>
            curation.Restore(id, request.Kind, request.Id, ChangeScope.Current?.Via ?? "web") ? Results.Ok(new { ok = true })
                : Results.NotFound(new { error = "It's back already, or gone for good." }));

        // Now rather than on its day. Leaving the page doesn't stop it halfway, and it answers before whoever asks gives up.
        api.MapPost("/learning/curation/run", async (Curation curation, ILogger<Curation> log) =>
        {
            if (curation.Running)
            {
                return Results.Ok(new { running = true, summary = (string?)null });
            }
            var tidying = curation.RunAsync(true, CancellationToken.None);
            try
            {
                if (await Task.WhenAny(tidying, Task.Delay(DesksApi.Patience)) != tidying)
                {
                    _ = tidying.ContinueWith(t => log.LogWarning(t.Exception, "Tidying what it remembers failed"), TaskContinuationOptions.OnlyOnFaulted);
                    return Results.Ok(new { running = true, summary = (string?)null });
                }
                return Results.Ok(new { running = false, summary = (string?)(await tidying).Summary });
            }
            catch (BackgroundPausedException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        // What the user did with what Delta produced, newest first; the next page is before the last one's id.
        api.MapGet("/learning/log", (string? kind, long? before, int? take, DeltaOptions options) =>
            kind is not null && EnumText.Parse<FeedbackKind>(kind) is null ? Results.BadRequest(new { error = $"There's no kind \"{kind}\"." })
                : Results.Ok(new { entries = Log(options, EnumText.Parse<FeedbackKind>(kind), before, Math.Clamp(take ?? 40, 1, 200)) }));
    }

    private static List<LoggedReaction> Log(DeltaOptions options, FeedbackKind? kind, long? before, int take)
    {
        using var db = LocalDb.Open(options);
        var entries = db.Feedback.AsNoTracking().Where(f => (kind == null || f.Kind == kind) && (before == null || f.Id < before))
            .OrderByDescending(f => f.Id).Take(take).ToList();
        List<long> Of(FeedbackKind of) => [.. entries.Where(f => f.Kind == of)
            .Select(f => long.TryParse(f.Subject, CultureInfo.InvariantCulture, out var id) ? id : 0).Where(id => id > 0).Distinct()];
        var (sent, said, proposed) = (Of(FeedbackKind.Notification), Of(FeedbackKind.Chat), Of(FeedbackKind.Suggestion));
        var about = new Dictionary<(FeedbackKind, string), string>();
        void Named(FeedbackKind of, IEnumerable<(long Id, string Text)> items)
        {
            foreach (var (id, text) in items)
            {
                about[(of, id.ToString(CultureInfo.InvariantCulture))] = Quarantine.Clip(text, 160);
            }
        }
        Named(FeedbackKind.Notification, db.Notifications.Where(n => sent.Contains(n.Id)).Select(n => new { n.Id, n.Title }).AsEnumerable().Select(n => (n.Id, n.Title)));
        Named(FeedbackKind.Chat, db.Messages.Where(m => said.Contains(m.Id)).Select(m => new { m.Id, m.Text }).AsEnumerable().Select(m => (m.Id, m.Text)));
        Named(FeedbackKind.Suggestion, db.Suggestions.Where(s => proposed.Contains(s.Id)).Select(s => new { s.Id, s.Text }).AsEnumerable().Select(s => (s.Id, s.Text)));
        return [.. entries.Select(f => new LoggedReaction(f.Id, f.Time, f.Kind, f.Signal, f.Detail, f.Via,
            about.GetValueOrDefault((f.Kind, f.Subject)) is { } text && f.Detail?.Contains(text, StringComparison.Ordinal) != true ? text
                : f.Kind == FeedbackKind.Tool ? f.Subject : null))];
    }

    /// <summary>How hard Delta thinks about each kind of question, as it learned or as the user says, and the words it knows tools by.</summary>
    public static void MapRouting(RouteGroupBuilder api)
    {
        api.MapGet("/routing", (ComputeRouter router, ToolVocabulary vocabulary, ModelSelection models, DeltaOptions options) => Results.Ok(new
        {
            model = models.Current.Label,
            stronger = ModelSelection.LabelOf(options.ReflectionModel),
            strongerApplies = ComputeRouter.CanStepUp(models.Current, options),
            effortApplies = models.Current.Provider != "ollama",  // a local model has no setting for it
            kinds = router.Kinds(),
            outcomes = router.RecentOutcomes(50),
            phrases = vocabulary.All(1, 200),
            usedFrom = ToolVocabulary.MinHitsToPreload,
        }));

        // The user's own choice for a kind of question: Delta doesn't change it. What isn't said stays as it is.
        api.MapPut("/routing/rules/{kind}", (string kind, RuleRequest request, ComputeRouter router) =>
            !ComputeRouter.IsKind(kind) ? Results.NotFound()
            : request is { Tier: null, Effort: null } || (request.Tier is not null && EnumText.Parse<ComputeModelTier>(request.Tier) is null)
                || request.Effort is not (null or "low" or "medium" or "high")
                ? Results.BadRequest(new { error = "Which model (default or strong), and how hard to think (low, medium or high), please." })
            : Results.Ok(new { ok = true, changed = router.Pin(kind, EnumText.Parse<ComputeModelTier>(request.Tier), request.Effort) }));

        // Back to what Delta works out from how those answers go.
        api.MapDelete("/routing/rules/{kind}", (string kind, ComputeRouter router) =>
            router.Release(kind) ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = "That one is Delta's already." }));

        api.MapDelete("/routing/phrases", ([FromBody] PhraseRequest request, ToolVocabulary vocabulary) =>
            vocabulary.Forget(request.Phrase ?? "", request.Tool ?? "") ? Results.Ok(new { ok = true }) : Results.NotFound());
    }
}

/// <summary>What the weekly tidying sets aside, or proposes.</summary>
[JsonConverter(typeof(CamelCaseEnum<CurationKind>))]
public enum CurationKind
{
    /// <summary>A fact about the user, replaced by a newer one.</summary>
    Fact,

    /// <summary>What the user told a desk, about something that's over.</summary>
    Note,

    /// <summary>A fact about someone else, replaced by a newer one.</summary>
    Person,

    /// <summary>Rules for how Delta works that say the same, proposed as one.</summary>
    Lesson,
}

/// <summary>How something the tidying did stands now.</summary>
[JsonConverter(typeof(CamelCaseEnum<CurationState>))]
public enum CurationState
{
    SetAside,
    Restored,

    /// <summary>Deleted since.</summary>
    Gone,

    /// <summary>A proposal the user hasn't answered.</summary>
    Waiting,
    Kept,
    TurnedDown,

    /// <summary>Kept, and deleted since: the ones it took the place of can come back.</summary>
    Removed,
    Expired,
}

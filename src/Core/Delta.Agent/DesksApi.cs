using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>
/// The Notebook's Desks: each desk's brief, what the user told it, and the change to its brief waiting for their OK. A desk
/// belongs to the process that runs it (a workspace's reads that workspace's data, by the brief in its folder), so each engine
/// serves its own, and Delta its own (the daily review) under <c>/delta</c>: the page shows them as one.
/// </summary>
public static class DesksApi
{
    public sealed record BriefEdit(string? Brief);

    public sealed record ProposalAnswer(bool Keep);

    /// <summary>How long a look asked for on the page is waited for.</summary>
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(70);

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/specialists", (Specialists specialists, SpecialistNotes notes, Suggestions suggestions, Tuning tuning, DeltaOptions options) =>
        {
            var running = specialists.All().Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var told = notes.Every().ToLookup(n => n.Specialist, StringComparer.OrdinalIgnoreCase);
            var waiting = suggestions.Pending().Where(s => s.IsSpecialistBrief)
                .Select(s => (s.Id, s.Text, s.Why, s.Created, Brief: SpecialistBriefProposal.Decode(s.Value)))
                .Where(s => s.Brief is not null).ToLookup(s => s.Brief!.Desk, StringComparer.OrdinalIgnoreCase);
            using var db = LocalDb.Open(options);
            var looked = db.SpecialistRuns.AsNoTracking().ToDictionary(r => r.Name, r => r.At, StringComparer.OrdinalIgnoreCase);
            return Results.Ok(new
            {
                desks = specialists.Known().Select(d => new
                {
                    d.Name, d.Title, d.Time, d.Sources, d.BusyWhen, d.BusyEvery,
                    on = running.Contains(d.Name),
                    lastRun = looked.GetValueOrDefault(d.Name),
                    d.Brief,
                    changed = SpecialistTuner.Changed(options, d.Name),
                    canUndo = SpecialistTuner.CanUndo(options, d.Name),
                    tuned = tuning.Trials(SpecialistTuner.SettingOf(d.Name), 1).FirstOrDefault() is { } t ? new { t.At, t.Outcome, t.Detail } : null,
                    proposal = waiting[d.Name].Select(s => new { s.Id, summary = s.Text, s.Why, s.Created, s.Brief!.Brief, absorbs = s.Brief.AbsorbedNoteIds }).FirstOrDefault(),
                    notes = told[d.Name].Select(n => new { n.Id, n.Note, n.Said, n.AboutTitle, n.Created, active = n.InUse, old = n.Old, n.ValidUntil }),
                }),
                minBrief = SpecialistTuner.MinBrief,
                maxBrief = SpecialistTuner.MaxBrief,
            });
        });

        // The brief in the user's own words, from its next look on; the one before is kept for Undo.
        api.MapPut("/specialists/{name}/brief", (string name, BriefEdit edit, Specialists specialists, DeltaOptions options) =>
        {
            var brief = edit.Brief?.ReplaceLineEndings("\n").Trim() ?? "";
            return specialists.Known().All(d => !d.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ? Results.NotFound()
                : brief.Length is < SpecialistTuner.MinBrief or > SpecialistTuner.MaxBrief
                    ? Results.BadRequest(new { error = $"A brief is {SpecialistTuner.MinBrief} to {SpecialistTuner.MaxBrief:N0} characters; this is {brief.Length:N0}." })
                : SpecialistTuner.ApplyBrief(options, null, name, brief) ? Results.Ok(new { ok = true })
                : Results.BadRequest(new { error = "It couldn't be written." });
        });

        // Back to the one before (also after a change of Delta's that was kept: the notes folded into it count again).
        api.MapPost("/specialists/{name}/undo", (string name, DeltaOptions options) =>
            SpecialistTuner.UndoBrief(options, name) ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = "There's nothing to undo." }));

        // Back to the one Delta came with (the notes folded into the one it had count again).
        api.MapDelete("/specialists/{name}/brief", (string name, DeltaOptions options) =>
            SpecialistTuner.UseBuiltIn(options, name) ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = "It has its own already." }));

        // The change to a brief Delta drafted, kept as it is or turned down (it can be changed by hand after).
        api.MapPost("/specialists/proposals/{id:long}", (long id, ProposalAnswer answer, Suggestions suggestions) =>
        {
            if (suggestions.Get(id) is not { IsSpecialistBrief: true })
            {
                return Results.NotFound(new { error = "That's been answered already." });
            }
            var (found, _, error) = suggestions.Decide(id, answer.Keep, null, null, ChangeScope.Current?.Via ?? "web");
            return !found ? Results.NotFound(new { error = "That's been answered already." })
                : error is not null ? Results.BadRequest(new { error }) : Results.Ok(new { ok = true });
        });

        // What the user told a desk: set aside (it stops counting, and can come back), or gone.
        api.MapPost("/specialists/notes/{id:long}/retire", (long id, SpecialistNotes notes) => notes.Retire(id) ? Results.Ok(new { ok = true }) : Results.NotFound());
        api.MapPost("/specialists/notes/{id:long}/restore", (long id, SpecialistNotes notes) => notes.Restore(id) ? Results.Ok(new { ok = true }) : Results.NotFound());
        api.MapDelete("/specialists/notes/{id:long}", (long id, SpecialistNotes notes) => notes.Remove(id) ? Results.Ok(new { ok = true }) : Results.NotFound());

        // Look now at whether a desk's brief should change (all of this process's, without ?desk=). Leaving the page doesn't
        // stop it halfway: what it drafts waits on the page. It answers before whoever asks gives up on it (90 seconds).
        api.MapPost("/specialists/tune", async (bool? force, string? desk, SpecialistTuner tuner, Specialists specialists, ILogger<SpecialistTuner> log) =>
        {
            if (desk is not null && specialists.Find(desk) is null)
            {
                return Results.NotFound(new { error = "That desk isn't on here." });
            }
            try
            {
                var looking = tuner.RunAsync(force ?? true, CancellationToken.None, desk);
                if (await Task.WhenAny(looking, Task.Delay(Patience)) != looking)
                {
                    _ = looking.ContinueWith(t => log.LogWarning(t.Exception, "Going over the desks' briefs failed"), TaskContinuationOptions.OnlyOnFaulted);
                    return Results.Ok(new { report = new[] { "Delta is still looking; what it drafts shows up here" } });
                }
                return Results.Ok(new { report = await looking });
            }
            catch (BackgroundPausedException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });
    }
}

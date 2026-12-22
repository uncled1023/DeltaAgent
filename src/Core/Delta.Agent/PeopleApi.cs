namespace Delta.Agent;

/// <summary>A person's page, the part the user and Delta write together: who they're related to and how they communicate.</summary>
public static class PeopleApi
{
    /// <summary>The user says how two people are related: <paramref name="Person"/> is <paramref name="Relation"/> ("child of") <paramref name="Other"/>.</summary>
    public sealed record RelationRequest(string? Person, string? Relation, string? Other);

    /// <summary>How someone communicates, as edited: what isn't given stays as it is.</summary>
    public sealed record StyleEdit(string? Warmth, string? TypicalResponseNorm, string? PreferredChannel, string? SensitiveTopics, string? WorkingHabits,
        List<string?>? Release);

    public static void Map(RouteGroupBuilder api)
    {
        // Who they're related to (also in the profile), the ones Delta noticed first; said by the user: kept at once.
        api.MapGet("/people/{name}/relations", (string name, People people) => Results.Ok(new { relations = people.RelationViews(name), known = People.Relations.Keys.Select(People.RelationWords) }));

        api.MapPost("/people/relations", (RelationRequest request, People people) =>
            people.AddRelation(Quarantine.Clip(request.Person, 80), request.Relation ?? "", Quarantine.Clip(request.Other, 80)) is { } added
                ? Results.Ok(People.View(added, added.PersonA)) : Results.BadRequest(new { error = "Two different people, and how they're related, please." }));

        api.MapPost("/people/relations/{id:long}/decide", (long id, SuggestionAnswer answer, People people) =>
            answer.Keeps is not { } keep ? Results.BadRequest(new { error = SuggestionAnswer.Error })
            : people.DecideRelation(id, keep) ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = "That's been answered already." }));

        api.MapDelete("/people/relations/{id:long}", (long id, People people) => people.RemoveRelation(id) ? Results.Ok(new { ok = true }) : Results.NotFound());

        // How they communicate: a field sent is the user's from now on; one cleared, or named in release, is Delta's to fill again.
        api.MapGet("/people/{name}/style", (string name, People people) => Results.Ok(people.StyleView(name)));

        api.MapPut("/people/{name}/style", (string name, StyleEdit edit, People people) =>
        {
            var release = edit.Release?.Select(f => f ?? "").ToList() ?? [];
            return release.FirstOrDefault(f => !People.StyleFields.Contains(f)) is { } unknown
                ? Results.BadRequest(new { error = $"There's no field called \"{unknown}\"." })
                : Results.Ok(People.View(people.SetStyle(name, edit.Warmth, edit.TypicalResponseNorm, edit.PreferredChannel, edit.SensitiveTopics, edit.WorkingHabits,
                    byUser: true, release: release)));
        });
    }
}

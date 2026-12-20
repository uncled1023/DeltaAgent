namespace Delta.Agent;

/// <summary>
/// Who the user is, for the website's and the apps' cards (docs/data.md, "In the website, the apps and the model"): read it
/// with where each part came from, and set any of it. What the user sets is theirs: confirmed, and learning leaves it alone.
/// </summary>
public static class YouApi
{
    public sealed record NamesRequest(string? Name, string? FullName, List<string>? Nicknames, string? TimeZone);

    public sealed record PostOfficeRequest(string? Name, PostalAddress? Address, bool CarriersDeliver);

    public sealed record EmailRequest(string? Address);

    public sealed record LineRequest(string? Text);

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/you", (YouStore store, Suggestions asks) => Shown(store, asks));

        api.MapPut("/you", (NamesRequest r, YouStore store, Suggestions asks) =>
            Done(store, asks, store.SetNames(r.Name ?? "", r.FullName ?? "", r.Nicknames ?? [], r.TimeZone ?? "", DateTimeOffset.UtcNow)));

        api.MapPut("/you/addresses/{role}", (string role, PostalAddress address, YouStore store, Suggestions asks) =>
            Done(store, asks, store.SetAddress(role, address, DateTimeOffset.UtcNow)));

        api.MapDelete("/you/addresses/{role}", (string role, YouStore store, Suggestions asks) => Done(store, asks, store.SetAddress(role, null, DateTimeOffset.UtcNow)));

        api.MapPut("/you/post-office", (PostOfficeRequest r, YouStore store, Suggestions asks) =>
            Done(store, asks, store.SetPostOffice(r.Name ?? "", r.Address, r.CarriersDeliver, DateTimeOffset.UtcNow)));

        api.MapPost("/you/emails", (EmailRequest r, YouStore store, Suggestions asks) => Done(store, asks, store.AddEmail(r.Address ?? "", DateTimeOffset.UtcNow)));

        api.MapDelete("/you/emails/{address}", (string address, YouStore store, Suggestions asks) =>
            store.RemoveEmail(address) ? Shown(store, asks) : Results.NotFound(new { error = "That isn't one of your addresses." }));

        // A question about one of the user's details (docs/data.md, "Asking"): yes (as asked, or as they changed it) or no.
        api.MapPost("/you/asking/{id:long}", (long id, SuggestionAnswer answer, YouStore store, Suggestions asks) =>
        {
            if (answer.Keeps is not { } keep)
            {
                return Results.BadRequest(new { error = SuggestionAnswer.Error });
            }
            if (asks.Get(id) is not { IsDetail: true })
            {
                return Results.NotFound(new { error = "That isn't a question about your details." });
            }
            var (found, _, error) = asks.Decide(id, keep, answer.Text, answer.Detail, "web");
            return !found ? Results.NotFound(new { error = "That's been answered already." }) : Done(store, asks, error);
        });

        // An address pasted on one line, in its parts, for the card to fill in (nothing is kept).
        api.MapPost("/you/addresses/parse", (LineRequest r) =>
            PostalAddress.Parse(r.Text) is { } a ? Results.Ok(a) : Results.BadRequest(new { error = "That isn't an address." }));
    }

    /// <summary>Who the user is, where each part came from, and the questions about it waiting for their yes.</summary>
    private static IResult Shown(YouStore store, Suggestions asks) => Results.Ok(new
    {
        you = store.Load().ToJson(),
        sources = store.Sources(),
        asking = asks.Pending().Where(s => s.IsDetail).Select(s => new { s.Id, s.Text, s.Why, s.Source, s.Created, detail = s.Detail, line = s.Detail!.Line() }),
    });

    private static IResult Done(YouStore store, Suggestions asks, string? error) => error is null ? Shown(store, asks) : Results.BadRequest(new { error });
}

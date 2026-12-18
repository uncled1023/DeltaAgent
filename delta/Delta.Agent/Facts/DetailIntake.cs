using System.Text.Json.Nodes;
using Delta.Agent.Compartments;
using Delta.Agent.Picture;
using Delta.Workspaces;

namespace Delta.Agent;

/// <summary>
/// What the workspaces learn about the user's details reaches Delta as questions (docs/data.md, "Learning them"). Each
/// workspace's engine proposes a detail where it read it (an order's address, a pickup notice, a sent email's From); only Delta
/// keeps who the user is, so it asks them, here, and hands each workspace the answer, so it stops proposing it.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>From an Open workspace Delta reads the proposal, checks it against its type and against what it knows (asked once,
/// never what the user set by hand or said no to), and asks it as one of its own.</item>
/// <item>A Sealed workspace's stays sealed: it's shown in the Notebook from its card, and kept everywhere only from a device
/// (<see cref="WorkspaceSuggestions.Share"/>).</item>
/// <item>A workspace is told "keep" when Delta knows it or the user said yes, "turn-down" when the user said no, set it
/// differently themselves, or it can't apply. Its command has one id per answer, so it's sent once.</item>
/// </list>
/// </remarks>
public sealed class DetailIntake(PictureStore picture, Owners owners, WorkspaceHub hub, Suggestions suggestions, YouStore you,
    IItemCommands commands, ILogger<DetailIntake> log) : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(2);

    private readonly DetailQuestions _questions = new(picture, owners, suggestions, you, commands, log);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                _questions.Pass(hub.Links().Select(l => l.Name));
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning(ex, "Taking in what the workspaces learned about you failed; trying again shortly.");
            }
            await Task.Delay(Every, stoppingToken);
        }
    }

}

/// <summary>The workspaces' questions about the user's details, taken in (<see cref="DetailIntake"/>, which runs it).</summary>
public sealed class DetailQuestions(PictureStore picture, Owners owners, Suggestions suggestions, YouStore you, IItemCommands commands, ILogger log)
{
    /// <summary>
    /// One round over the <paramref name="workspaces"/>' questions: asked, answered back, or left waiting. Returns how many
    /// were asked.
    /// </summary>
    public int Pass(IEnumerable<string> workspaces)
    {
        var linked = workspaces.ToHashSet(StringComparer.Ordinal);
        var asked = 0;
        foreach (var r in picture.RecordsFromOthers(RecordKinds.Suggestion, owners.Self))
        {
            if (r.Deleted || !linked.Contains(r.Owner) || (string?)r.Structure["kind"] != "detail" || r.Content is null
                || EnumText.Parse<DetailKind>((string?)r.Structure["detailKind"]) is not { } kind
                || DetailProposal.FromLine(kind, (string?)r.Content["value"]) is not { } proposed)
            {
                continue;  // not a question about a detail, or a Sealed workspace's (its card is the Notebook's)
            }
            var detail = proposed.Normalized(you.Load());
            var answer = suggestions.DetailAnswered(detail) switch
            {
                SuggestionStatus.Pending => null,
                SuggestionStatus.Kept or SuggestionStatus.Edited => "keep",
                { } was when Suggestions.Refused(was) => "turn-down",
                _ => you.Screen(detail) switch
                {
                    DetailScreen.Known => "keep",
                    DetailScreen.Yours or DetailScreen.NothingToApply => "turn-down",
                    _ => null,
                },
            };
            if (answer is not null)
            {
                Answer(r.Id, answer);
                continue;
            }
            if (suggestions.DetailAnswered(detail) is null)
            {
                var why = (string?)r.Content["detail"] is { Length: > 0 } w ? $"{w} ({r.Owner})" : $"Learned in {r.Owner}.";
                var guess = (bool?)r.Structure["guess"] ?? true;
                if (suggestions.AddDetail(detail, why, SuggestionSource.Workspace, guess ? SuggestionConfidence.Medium : SuggestionConfidence.High).Id is not null)
                {
                    asked++;
                }
            }
        }
        return asked;
    }

    private void Answer(ItemId id, string verb)
    {
        var commandId = $"detail-{id}-{verb}".Replace(':', '-');
        if (commands.Has(commandId))
        {
            return;  // told already: its records just haven't come yet
        }
        var command = new ItemCommand(commandId, id.ToString(), verb, new JsonObject { ["via"] = "delta" }, DateTimeOffset.UtcNow.ToString("o"));
        if (commands.Send(command).Result is { Ok: false } result)
        {
            log.LogInformation("Couldn't tell {Workspace} its question was answered: {Error}", id.Owner, result.Error);
        }
    }
}

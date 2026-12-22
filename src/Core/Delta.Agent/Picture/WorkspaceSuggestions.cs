namespace Delta.Agent.Picture;

/// <summary>A workspace's suggestion as the Notebook shows it: its text and why from an Open one, its sealed card from a Sealed one.</summary>
/// <param name="DetailKind">For a question about one of the user's details: which (its answer is in the card, as Value).</param>
public sealed record WorkspaceSuggestion(string Gid, string Workspace, SuggestionKind Kind, bool Guess, string? Created, string? Text, string? Why, string? Card,
    DetailKind? DetailKind = null);

/// <summary>What the workspaces' own reflections propose, waiting for the user (docs/orchestrator.md, "Learning").</summary>
public static class WorkspaceSuggestions
{
    /// <summary>
    /// Waiting, newest first. A question about one of the user's details that Delta can read isn't here: Delta asks it as its
    /// own (<see cref="DetailIntake"/>); a Sealed workspace's is, with its kind, for a device to open.
    /// </summary>
    public static List<WorkspaceSuggestion> Pending(PictureStore picture, IEnumerable<string> workspaces)
    {
        var linked = workspaces.ToHashSet(StringComparer.Ordinal);
        return [.. picture.Records(RecordKinds.Suggestion)
            .Where(r => !r.Deleted && linked.Contains(r.Owner) && !((string?)r.Structure["kind"] == "detail" && r.Content is not null))
            .Select(r => new WorkspaceSuggestion(r.Id.ToString(), r.Owner, EnumText.Parse<SuggestionKind>((string?)r.Structure["kind"]) ?? SuggestionKind.Fact, (bool?)r.Structure["guess"] ?? true,
                (string?)r.Structure["created"], (string?)r.Content?["title"], (string?)r.Content?["detail"], r.Card,
                EnumText.Parse<DetailKind>((string?)r.Structure["detailKind"])))
            .OrderByDescending(s => s.Created, StringComparer.Ordinal)];
    }

    public sealed record Shared(string? Error, bool Missing, bool Queued, string? Kept);

    /// <summary>
    /// A workspace's suggestion kept there, and in Delta's own too (How I work for a lesson, About you for the rest), so it
    /// reaches every workspace whose settings let it in. <paramref name="text"/> is the user's words: for a Sealed workspace's
    /// suggestion, what a device opened from its card; Delta never takes it from the workspace. A question about one of the
    /// user's details is kept in who they are: <paramref name="text"/> is its answer, on one line, read as its kind.
    /// </summary>
    public static Shared Share(string? gid, string? text, PictureStore picture, WorkspaceCommands commands, Suggestions suggestions, ThreadStore thread,
        YouStore? you = null)
    {
        if (!ItemId.TryParse(gid, out var target) || target.Kind != RecordKinds.Suggestion
            || picture.Records(RecordKinds.Suggestion).FirstOrDefault(r => r.Id == target && !r.Deleted) is not { } record)
        {
            return new Shared("There's no such suggestion waiting.", true, false, null);
        }
        var words = Quarantine.Clip(text, 400).Trim();
        if (words.Length == 0)
        {
            return new Shared("Say what to keep.", false, false, null);
        }
        if (EnumText.Parse<SuggestionKind>((string?)record.Structure["kind"]) is { } what && what != SuggestionKind.Detail && !Suggestions.Kinds.Contains(what))
        {
            return new Shared("That's only for where it's from.", false, false, null);
        }
        DetailProposal? detail = null;
        if (EnumText.Parse<SuggestionKind>((string?)record.Structure["kind"]) == SuggestionKind.Detail)
        {
            var kind = EnumText.Parse<DetailKind>((string?)record.Structure["detailKind"]);
            if (you is null || kind is null || DetailProposal.FromLine(kind.Value, words) is not { } d)
            {
                return new Shared(kind is null ? "It doesn't say what it's about." : $"That isn't a {kind.Value.Words()} Delta can keep.", false, false, null);
            }
            if (you.Apply(d.Normalized(you.Load()), target.ToString(), false, DateTimeOffset.UtcNow) is { } error)
            {
                return new Shared(error, false, false, null);
            }
            detail = d;
        }
        var (result, queued) = commands.Send(ItemCommand.New(target, "keep", new System.Text.Json.Nodes.JsonObject { ["text"] = words, ["via"] = "web" }));
        if (!result.Ok && detail is null)
        {
            return new Shared(result.Error, result.Missing, false, null);
        }
        if (detail is not null)
        {
            return new Shared(null, false, queued, "you");  // kept in who the user is, whether or not the workspace heard yet
        }
        if (EnumText.Parse<SuggestionKind>((string?)record.Structure["kind"]) == SuggestionKind.Lesson)
        {
            suggestions.AddLesson(words, sharedFrom: target.ToString());
            return new Shared(null, false, queued, "howIWork");
        }
        thread.AddProfileFact(words, sharedFrom: target.ToString());
        return new Shared(null, false, queued, "aboutYou");
    }
}

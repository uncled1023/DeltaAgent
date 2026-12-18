using System.Text.Json;

namespace Delta.Agent.Data.Conversion;

/// <summary>
/// The conversations (every process's own): topics, their messages, side threads, the "About you" facts, questions as
/// they were answered, and what memory retrieval considered and how it was judged. A message's role, a question's status,
/// a topic's category and a retrieval's phase and kind are values; the tools a reply used a list; where a fact came from the
/// topic's, the suggestion's or the workspace's id. The topic search isn't carried: it's made again from the topics.
/// </summary>
internal static class OldThread
{
    public static StoredTopic Topic(OldRow r) => new()
    {
        Id = r.Long("id"), Conversation = r.Has("conversation") ? r.Text("conversation") : ThreadStore.Main,
        Started = r.Instant("started"), Ended = r.InstantOrNull("ended"), Title = r.TextOrNull("title"), Summary = r.TextOrNull("summary"),
        Facts = List(r.TextOrNull("facts")), OpenItems = List(r.TextOrNull("open_items")), Packaged = r.Bool("packaged"),
        Embedding = r.Has("embedding") ? r.BytesOrNull("embedding") : null,
        Category = r.Has("category") ? r.EnumOrNull<TopicCategory>("category") : null, Label = Label(r),
    };

    public static StoredMessage Message(OldRow r) => new()
    {
        Id = r.Long("id"), Time = r.Instant("ts"), TopicId = r.Long("topic_id"), Role = r.Enum<MessageRole>("role"), Text = r.Text("text"),
        Tools = Tools(r), Source = r.TextOrNull("source") ?? "", Cards = Cards(r), Label = Label(r),
    };

    public static StoredSideMessage SideMessage(OldRow r) => new()
    {
        Id = r.Long("id"), Time = r.Instant("ts"), Thread = r.Text("thread"), Role = r.Enum<MessageRole>("role"), Text = r.Text("text"),
        Tools = Tools(r), Cards = Cards(r), Label = Label(r),
    };

    /// <summary>
    /// A fact; its source was <c>user</c> (or nothing), <c>topic:</c> and the memory's id, <c>suggested:</c> and the
    /// suggestion's, or <c>shared:</c> and a workspace suggestion's global id.
    /// </summary>
    public static StoredProfileFact Fact(OldRow r)
    {
        var fact = new StoredProfileFact
        {
            Id = r.Long("id"), Text = r.Text("text"), Created = r.Instant("created"), Pinned = r.Has("pinned") && r.Bool("pinned"),
            Embedding = r.Has("embedding") ? r.BytesOrNull("embedding") : null, Label = Label(r),
        };
        var source = r.TextOrNull("source") ?? "";
        if (Id(source, "topic:") is { } topic)
        {
            fact.TopicId = topic;
        }
        else if (Id(source, "suggested:") is { } suggestion)
        {
            fact.SuggestionId = suggestion;
        }
        else if (source.StartsWith("shared:", StringComparison.Ordinal) && source.Length > 7)
        {
            fact.SharedFrom = source[7..];
        }
        else if (source is not ("user" or ""))
        {
            throw new ConversionException("profile_facts", "source", $"not the user's, a memory's, a suggestion's or a workspace's: {source}");
        }
        return fact;
    }

    public static StoredTurn Turn(OldRow r) => new()
    {
        Id = r.Long("id"), Created = r.Instant("created"), Conversation = r.Text("conversation"), Source = r.Text("source"), Text = r.Text("text"),
        Status = r.Enum<TurnStatus>("status"), ClientKey = r.TextOrNull("client_key"), Side = r.Bool("side"), MessageId = r.LongOrNull("message_id"),
        TopicId = r.LongOrNull("topic_id"), Error = r.TextOrNull("error"), Ended = r.InstantOrNull("ended"),
        Person = r.Has("person") ? r.Enum<Who>("person") : Who.Owner, Label = Label(r),
    };

    public static MemoryRetrieval Retrieval(OldRow r) => new()
    {
        At = r.Instant("at"), Phase = r.Enum<RetrievalPhase>("phase"), Kind = r.Enum<MemoryKind>("kind"), ItemId = r.Long("item_id"),
        Score = r.Double("score"), Included = r.Bool("included"), Question = r.Has("question") ? r.TextOrNull("question") ?? "" : "",
    };

    public static MemoryJudgement Judgement(OldRow r) => new()
    {
        At = r.Instant("at"), Kind = r.Enum<MemoryKind>("kind"), ItemId = r.Long("item_id"), Relevant = r.Bool("relevant"),
    };

    private static List<string> List(string? json) => json is { Length: > 0 } ? JsonSerializer.Deserialize<List<string>>(json) ?? [] : [];

    /// <summary>The tools a reply used, kept comma-separated.</summary>
    private static List<string> Tools(OldRow r) =>
        OldToolNames.Names((r.TextOrNull("tools") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private static string? Cards(OldRow r) => r.Has("cards") && r.TextOrNull("cards") is { Length: > 0 } cards ? cards : null;

    private static string? Label(OldRow r) => r.Has("label") ? r.TextOrNull("label") : null;

    private static long? Id(string source, string prefix) =>
        source.StartsWith(prefix, StringComparison.Ordinal) && long.TryParse(source[prefix.Length..], out var id) ? id : null;
}

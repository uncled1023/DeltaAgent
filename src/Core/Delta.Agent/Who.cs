namespace Delta.Agent;

/// <summary>
/// Who Delta is talking to (docs/presence.md, "Who's asking"). Guest is the default on purpose: a question nobody vouched
/// for is a guest's, never yours.
/// </summary>
[System.Text.Json.Serialization.JsonConverter(typeof(CamelCaseEnum<Who>))]
public enum Who
{
    /// <summary>Nobody known: someone at a shared body (a voice device in a room) that nobody has claimed.</summary>
    Guest,

    /// <summary>You: on a device of your own, or a shared one you claimed from one.</summary>
    Owner,
}

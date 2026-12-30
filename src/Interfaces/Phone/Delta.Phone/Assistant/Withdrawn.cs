using System.Text.Json;
using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant;

/// <summary>
/// A notification Delta takes back, because someone dealt with what it's about: a command ("clear") naming its tag. Unlike
/// the others it's never too old to do, and nothing waits for its answer.
/// </summary>
public static class Withdrawn
{
    /// <summary>The tag of the notification an event takes back; null when it does something else.</summary>
    public static string? Tag(string kind, string title, string message)
    {
        if (kind != "command" || title != "clear")
        {
            return null;
        }
        try
        {
            return (JsonNode.Parse(message) as JsonObject)?["tag"] is JsonValue v && v.TryGetValue<string>(out var tag) && tag.Length > 0 ? tag : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

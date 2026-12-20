using System.Text.Json.Nodes;
using Delta.Agent.Compartments;

namespace Delta.Agent.Picture;

/// <summary>A record as it travels from a workspace to Delta: its id, structure, content and label, sealed card, or removal.</summary>
public static class PictureWire
{
    public static JsonObject ToJson(PictureRecord r) => new()
    {
        ["id"] = r.Id.ToString(),
        ["structure"] = r.Deleted ? null : r.Structure.DeepClone(),
        ["content"] = r.Content?.DeepClone(),
        ["label"] = new JsonArray(r.ContentLabel.Parts.Select(p => (JsonNode)p).ToArray()),
        ["card"] = r.Card,
        ["deleted"] = r.Deleted,
    };

    /// <summary>Null for anything malformed (an unknown kind, no id): skipped, never guessed at.</summary>
    public static PictureRecord? FromJson(JsonNode? node)
    {
        if (node is not JsonObject o || !ItemId.TryParse((string?)o["id"], out var id))
        {
            return null;
        }
        if ((bool?)o["deleted"] == true)
        {
            return PictureRecord.Removed(id);
        }
        var label = o["label"] is JsonArray parts ? Label.Of(parts.Select(p => (string?)p ?? "")) : Label.None;
        return new PictureRecord(id, o["structure"]?.DeepClone() as JsonObject ?? [], o["content"]?.DeepClone() as JsonObject, label,
            (string?)o["card"]);
    }
}

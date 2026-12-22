using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Delta.Sealing;

namespace Delta.Agent.Picture;

/// <summary>
/// Sealed cards (docs/orchestrator.md, "Composite outputs"): what the user's devices show for a Sealed workspace's item,
/// which Delta can't read. A Sealed workspace's record carries its structure plain and its card sealed to the user's
/// approved devices; Delta keeps the envelope (SealedStore) and the record names it by ref; the website and the phone open
/// it. In the workspace the record first carries the card in plain (<see cref="Plain"/>), so the publisher sees when it
/// changes; the workspace seals it as it sends (never plain: Delta refuses a plain card).
/// </summary>
public static class SealedCards
{
    public const string PlainPrefix = "plain:";

    /// <summary>The kinds a device shows (not every message or activity: those are many, and shown nowhere one by one).</summary>
    public static readonly HashSet<string> Kinds =
        [RecordKinds.Loop, RecordKinds.Event, RecordKinds.Booking, RecordKinds.Package, RecordKinds.Note, RecordKinds.Notice, RecordKinds.Insight, RecordKinds.Person, RecordKinds.Suggestion];

    private static readonly string[] TitleFields = ["what", "title", "subject", "name", "summary", "service"];
    private static readonly (string Field, string Label)[] DetailFields =
        [("person", "Who"), ("from", "From"), ("location", "Where"), ("event", "Event"), ("context", "From"), ("summary", "Summary"), ("detail", "Detail"),
         ("value", "Value")];  // a question about one of the user's details: the answer it proposes, on one line

    /// <summary>
    /// The card for a record of <paramref name="id"/>'s kind, plain, for the workspace to seal as it sends; null for a kind
    /// devices don't show. <paramref name="renewDays"/>: a card is sealed again this often (it's kept only so long); null, kept
    /// with no limit: sealed again only when it changes (or the devices do).
    /// </summary>
    public static string? Plain(ItemId id, JsonObject content, int? renewDays)
    {
        if (!Kinds.Contains(id.Kind))
        {
            return null;
        }
        string? Text(string field) => content[field] is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim().Length > 0 ? s.Trim() : null;
        var titleField = TitleFields.FirstOrDefault(f => Text(f) is not null);
        if (titleField is null)
        {
            return null;
        }
        var fields = new JsonArray();
        foreach (var (field, label) in DetailFields.Where(d => d.Field != titleField))
        {
            if (Text(field) is { } value)
            {
                fields.Add(new JsonObject { ["label"] = label, ["value"] = Quarantine.Clip(value, field == "detail" ? Curation.WhyMax : 300) });
            }
        }
        // What it keeps about it (a person's facts, what's going on with them lately), as a list.
        var notes = new[] { ("facts", ""), ("now", "Lately: ") }
            .SelectMany(n => (content[n.Item1] as JsonArray ?? []).OfType<JsonObject>()
                .Select(f => (string?)f["text"] is { Length: > 0 } t ? $"- {n.Item2}{Quarantine.Clip(t, 200)}" : null))
            .OfType<string>().Take(15).ToList();
        var card = new JsonObject
        {
            ["title"] = Quarantine.Clip(Text(titleField), 200),
            ["body"] = notes.Count > 0 ? string.Join("\n", notes) : null,
            ["fields"] = fields,
            ["kind"] = id.Kind,
            // Changes every renewDays, so the publisher sends it (sealed afresh) before Delta's copy expires.
            ["renew"] = renewDays is { } days ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 86400 / Math.Max(1, days) : null,
        };
        return PlainPrefix + card.ToJsonString();
    }

    /// <summary>The card's plaintext (what's sealed): the card without its renewal mark.</summary>
    public static byte[]? Plaintext(string? card)
    {
        if (card is null || !card.StartsWith(PlainPrefix, StringComparison.Ordinal) || JsonNode.Parse(card[PlainPrefix.Length..]) is not JsonObject json)
        {
            return null;
        }
        json.Remove("renew");
        return Encoding.UTF8.GetBytes(json.ToJsonString());
    }

    /// <summary>A record's card's ref: the same for the record each time (a new seal replaces the last), unique to it.</summary>
    public static string Ref(string workspace, ItemId id) =>
        $"{workspace}:card-{SealFormat.B64u(SHA256.HashData(Encoding.UTF8.GetBytes(id.ToString())))[..22]}";

    /// <summary>Whether <paramref name="card"/> is what a record may carry to Delta: none, or its own workspace's sealed card's ref.</summary>
    public static bool Allowed(PictureRecord r) => r.Card is null || r.Card == Ref(r.Owner, r.Id);
}

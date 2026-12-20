using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent.Picture;

/// <summary>
/// What a Sealed workspace's records may carry to Delta (docs/orchestrator.md, "The picture"): ids and structure that say
/// nothing of what's in them. An id's own part is a number, one of a few fixed names, or opaque (a keyed hash the workspace
/// makes with a key Delta never holds, <see cref="OpaqueIds"/>). Structure is numbers, true or false, times, match tokens,
/// such ids, and short lowercase code words (a status, a kind); an identifying key is opaque too. The workspace makes its
/// records fit before they leave (<see cref="Seal"/>), and Delta checks them again as it takes them (<see cref="Problem"/>),
/// so a title, a name or a message id can't ride along in an id or a field, whichever side is out of date.
/// </summary>
public static partial class SealedShape
{
    /// <summary>What an opaque id's own part starts with (the rest is 22 characters of a keyed hash).</summary>
    public const string OpaquePrefix = "o-";

    /// <summary>The structure fields that identify something (an insight's key): always opaque from a Sealed workspace.</summary>
    public static readonly IReadOnlySet<string> Identifying = new HashSet<string>(["key"], StringComparer.Ordinal);

    /// <summary>The fixed own parts the code itself gives (one record each): they say nothing of the workspace's data.</summary>
    private static readonly IReadOnlySet<string> FixedLocals =
        new HashSet<string>([HealthProjector.Local, InsightProjector.ScoresLocal], StringComparer.Ordinal);

    [GeneratedRegex(@"^(\d{1,19}|(notify|sent|text)-\d{1,19}|o-[A-Za-z0-9_-]{22})$")]
    private static partial Regex SafeLocalPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{22}$")]
    private static partial Regex TokenPattern();

    [GeneratedRegex(@"^[a-z][a-zA-Z0-9]*([_-][a-zA-Z0-9]+)*$")]
    private static partial Regex WordPattern();

    [GeneratedRegex(@"^[a-zA-Z][a-zA-Z0-9_-]{0,31}$")]
    private static partial Regex FieldPattern();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,31}$")]
    private static partial Regex OwnerPattern();

    /// <summary>Whether an id's own part may leave a Sealed workspace as it is: a number, a fixed name, or already opaque.</summary>
    public static bool SafeLocal(string local) => FixedLocals.Contains(local) || SafeLocalPattern().IsMatch(local);

    /// <summary>Whether a global id says nothing but its owner, its kind and a safe own part.</summary>
    public static bool SafeId(ItemId id) => OwnerPattern().IsMatch(id.Owner) && SafeLocal(id.Local);

    /// <summary>A kind with its article, as the reasons shown to the user say it ("an event", "a loop").</summary>
    public static string A(string kind) => (kind.Length > 0 && "aeiou".Contains(kind[0]) ? "an " : "a ") + kind;

    /// <summary>A short code word starting in lower case: a status, a kind, a source ("open", "billDue", "email-sent").</summary>
    public static bool Word(string value) => value.Length <= 32 && WordPattern().IsMatch(value);

    /// <summary>A match token's shape (<see cref="MatchTokens"/>), which an opaque key has too.</summary>
    public static bool Token(string value) => TokenPattern().IsMatch(value);

    /// <summary>
    /// Whether a structure value may leave a Sealed workspace: a time, a number, a match token, a safe global id, or a short
    /// code word starting in lower case ("open", "billDue", "email-sent"). A title, an address, a message id or a name doesn't fit.
    /// </summary>
    public static bool Fits(string value)
    {
        if (value.Length is 0 or > 64)
        {
            return value.Length == 0;
        }
        if (char.IsAsciiDigit(value[0]))
        {
            return value.All(char.IsAsciiDigit) || value.Length <= 40 && DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out _);
        }
        if (value.Contains(':'))
        {
            return ItemId.TryParse(value, out var id) && SafeId(id);
        }
        return Token(value) || Word(value);
    }

    /// <summary>
    /// Why Delta won't take a record from a Sealed workspace, or null when it fits. The reason never repeats the id or a value:
    /// it goes in the log and on the settings pages, and the point is that what didn't fit may be text.
    /// </summary>
    public static string? Problem(PictureRecord r)
    {
        if (!SafeId(r.Id))
        {
            return $"{A(r.Kind)} whose id isn't opaque";
        }
        return r.Deleted ? null : StructureProblem(r.Structure, r.Kind, "structure", 0);
    }

    /// <param name="field">The field the node is in (a code name: its own name was checked first).</param>
    private static string? StructureProblem(JsonNode? node, string kind, string field, int depth)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonObject o:
                if (depth > 4 || o.Count > 500)
                {
                    return $"{A(kind)} whose structure is too deep or too large";
                }
                foreach (var (name, value) in o)
                {
                    if (!FieldPattern().IsMatch(name))
                    {
                        return $"{A(kind)} with a field name that isn't structure";
                    }
                    if (Identifying.Contains(name) && value is JsonValue v && v.TryGetValue<string>(out var key))
                    {
                        if (!Token(key))
                        {
                            return $"{A(kind)} whose {name} isn't opaque";
                        }
                        continue;
                    }
                    if (StructureProblem(value, kind, name, depth + 1) is { } inner)
                    {
                        return inner;
                    }
                }
                return null;
            case JsonArray a:
                if (depth > 4 || a.Count > 500)
                {
                    return $"{A(kind)} whose structure is too deep or too large";
                }
                return a.Select(item => StructureProblem(item, kind, field, depth + 1)).FirstOrDefault(p => p is not null);
            case JsonValue v when v.TryGetValue<string>(out var s):
                return Fits(s) ? null : $"{A(kind)} with text in its {field}";
            default:
                return null;
        }
    }

    /// <summary>
    /// A record as a Sealed workspace sends it: its id opaque unless it's safe as it is, its identifying keys opaque, its own
    /// items named inside it by their opaque ids too, and any other structure that doesn't fit dropped (a gate's name, say:
    /// the device has it in the card). Content and the card are left as they are (a Sealed record carries no content, and
    /// its card is sealed for the devices as it's sent).
    /// </summary>
    public static PictureRecord Seal(PictureRecord r, OpaqueIds ids)
    {
        var id = ids.Of(r.Id);
        if (r.Deleted)
        {
            return r with { Id = id };
        }
        return r with { Id = id, Structure = SealObject(r.Structure, r.Owner, ids, 0) };
    }

    private static JsonObject SealObject(JsonObject structure, string owner, OpaqueIds ids, int depth)
    {
        var sealedObject = new JsonObject();
        foreach (var (field, value) in structure)
        {
            if (!FieldPattern().IsMatch(field) || depth > 4)
            {
                continue;
            }
            if (Identifying.Contains(field) && value is JsonValue v && v.TryGetValue<string>(out var key))
            {
                sealedObject[field] = ids.Token(field, key);
                continue;
            }
            if (SealNode(value, owner, ids, depth + 1, out var kept))
            {
                sealedObject[field] = kept;
            }
        }
        return sealedObject;
    }

    /// <summary>False: the value doesn't fit and is dropped.</summary>
    private static bool SealNode(JsonNode? node, string owner, OpaqueIds ids, int depth, out JsonNode? kept)
    {
        kept = null;
        switch (node)
        {
            case null:
                return true;
            case JsonObject o:
                kept = SealObject(o, owner, ids, depth);
                return true;
            case JsonArray a:
                var array = new JsonArray();
                foreach (var item in a)
                {
                    if (SealNode(item, owner, ids, depth + 1, out var one))
                    {
                        array.Add(one);
                    }
                }
                kept = array;
                return true;
            case JsonValue v when v.TryGetValue<string>(out var s):
                // One of its own items, named inside the record (what a loop was merged into): by the id Delta knows it by.
                if (s.Contains(':') && ItemId.TryParse(s, out var named) && named.Owner == owner)
                {
                    kept = ids.Of(named).ToString();
                    return true;
                }
                if (!Fits(s))
                {
                    return false;
                }
                kept = s;
                return true;
            default:
                kept = node.DeepClone();
                return true;
        }
    }
}

/// <summary>
/// A Sealed workspace's opaque ids (docs/orchestrator.md, "Global ids"): a keyed hash of an item's own id, with a key that
/// stays in the workspace's folder (Delta never holds it), so the same item always has the same opaque id and Delta can't
/// tell what it is. What each stands for is kept here, so a command Delta sends for an opaque id is applied to the item, and
/// an item keeps the opaque id it was first given: when its own id is respelled (a person's, from snake case to kebab case),
/// the conversion moves what the opaque id stands for and Delta, which can't know the item's own id, sees the same item.
/// </summary>
public sealed class OpaqueIds
{
    private readonly byte[] _key;
    private readonly DeltaOptions _options;
    private readonly ConcurrentDictionary<string, string> _known = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _given = new(StringComparer.Ordinal);

    /// <param name="options">The workspace's: its folder has the key (id-key), its publish.db what each opaque id stands for.</param>
    public OpaqueIds(DeltaOptions options)
    {
        var path = options.DataPath("id-key");
        if (!File.Exists(path))
        {
            File.WriteAllText(path, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        }
        _key = Convert.FromBase64String(File.ReadAllText(path).Trim());
        _options = options;
        using var db = PublishDb.Open(options);
        foreach (var o in db.OpaqueIds.AsNoTracking())
        {
            _known[o.Opaque] = o.Id;
            _given.TryAdd(o.Id, o.Opaque);
        }
    }

    /// <summary>The id a Sealed workspace's item is known by on Delta: as it is when its own part is safe, else opaque.</summary>
    public ItemId Of(ItemId id)
    {
        if (SealedShape.SafeLocal(id.Local))
        {
            return id;
        }
        if (_given.TryGetValue(id.ToString(), out var given) && ItemId.TryParse(given, out var kept))
        {
            return kept;
        }
        var opaque = SealedShape.OpaquePrefix + Hash($"id\n{id}");
        var named = new ItemId(id.Owner, id.Kind, opaque);
        _given.TryAdd(id.ToString(), named.ToString());
        if (_known.TryAdd(named.ToString(), id.ToString()))
        {
            using var db = PublishDb.Open(_options);
            if (db.OpaqueIds.Find(named.ToString()) is null)
            {
                db.OpaqueIds.Add(new OpaqueId { Opaque = named.ToString(), Id = id.ToString() });
                db.SaveChanges();
            }
        }
        return named;
    }

    /// <summary>The item an id Delta sent stands for: the one it was made from when it's opaque (and known here), else itself.</summary>
    public ItemId Resolve(ItemId id) =>
        id.Local.StartsWith(SealedShape.OpaquePrefix, StringComparison.Ordinal) && _known.TryGetValue(id.ToString(), out var original)
            && ItemId.TryParse(original, out var item) ? item : id;

    /// <summary>An identifying value (an insight's key) as it leaves: the same value gives the same token, which says nothing.</summary>
    public string Token(string field, string value) => Hash($"{field}\n{value}");

    private string Hash(string text)
    {
        var mac = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(text));
        return Convert.ToBase64String(mac, 0, 16).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

}

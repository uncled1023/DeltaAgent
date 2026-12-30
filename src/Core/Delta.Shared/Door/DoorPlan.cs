using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Delta.Door;

/// <summary>Someone else on this install, with a Delta of their own (docs/architecture/household.md).</summary>
/// <param name="Id">Short and permanent: it's in their tokens and their folder's name.</param>
/// <param name="Name">What they're called.</param>
/// <param name="Url">Where their Delta listens: an address of this machine only.</param>
/// <param name="DailyTokens">How many tokens a day they may use on the install's Claude key; null: no limit.</param>
public sealed record DoorPerson(string Id, string Name, string Url, long? DailyTokens = null);

/// <summary>
/// Who has a Delta on this install and where each listens: <c>door\door.json</c> in the install's data folder. There's none
/// until a second person is added, and then Delta listens where it always did. Once there is one, the front door has the
/// public address and every Delta listens on this machine only.
/// </summary>
/// <param name="Public">Where the door listens: Delta's address from before there was one.</param>
/// <param name="Primary">Where the Delta of whoever runs the install listens.</param>
public sealed record DoorPlan(string Public, string Primary, IReadOnlyList<DoorPerson> People)
{
    public const string FolderName = "door";
    private const string FileName = "door.json";
    private const string KeyName = "door.key";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static string Folder(string installData) => Path.Combine(installData, FolderName);
    public static string PathIn(string installData) => Path.Combine(Folder(installData), FileName);
    private static string KeyPath(string installData) => Path.Combine(Folder(installData), KeyName);

    /// <summary>A person's own folder: their Delta's whole data directory.</summary>
    public static string PersonFolder(string installData, string id) => Path.Combine(installData, "people", id);

    public DoorPerson? Find(string? id) => People.FirstOrDefault(p => p.Id == id);

    /// <summary>The install's plan, or null when nobody has been added. A broken one throws: guessing could mix people up.</summary>
    public static DoorPlan? Load(string installData)
    {
        var path = PathIn(installData);
        if (!File.Exists(path))
        {
            return null;
        }
        var plan = JsonSerializer.Deserialize<DoorPlan>(Read(path), Json);
        if (plan?.People is null || string.IsNullOrWhiteSpace(plan.Public) || !IsHere(plan.Primary) || plan.People.Any(p => !PersonId.IsValid(p.Id) || !IsHere(p.Url))
            || plan.People.Select(p => p.Id).Distinct().Count() != plan.People.Count
            || plan.People.Select(p => new Uri(p.Url).Port).Append(new Uri(plan.Primary).Port).Distinct().Count() != plan.People.Count + 1)
        {
            throw new InvalidDataException($"{path} isn't a front door's plan: every person needs an id and an address of their own on this machine.");
        }
        return plan;
    }

    /// <summary>Written whole, then moved into place. Makes the door's key the first time.</summary>
    public void Save(string installData)
    {
        Directory.CreateDirectory(Folder(installData));
        if (!File.Exists(KeyPath(installData)))
        {
            File.WriteAllText(KeyPath(installData), Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        }
        var temp = PathIn(installData) + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
        for (var tries = 0; ; tries++)
        {
            try
            {
                File.Move(temp, PathIn(installData), overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && tries < 20)
            {
                Thread.Sleep(50);  // a Delta is reading it just now
            }
        }
    }

    /// <summary>Without keeping Host from putting a new one in its place: every Delta reads it often.</summary>
    private static string Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file);
        return reader.ReadToEnd();
    }

    /// <summary>What the door shows each Delta, so a Delta knows a call's real address came from the door.</summary>
    public static string Key(string installData) => File.ReadAllText(KeyPath(installData)).Trim();

    private static bool IsHere(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp && uri.Host == "127.0.0.1" && uri.AbsolutePath == "/";
}

/// <summary>A person's id, and the tokens that carry it: the door sends a token to the Delta it names, which then checks it.</summary>
public static partial class PersonId
{
    /// <summary>Between the id and the secret: in neither an id nor base64url.</summary>
    private const char End = '.';

    /// <summary>What every device's token starts with.</summary>
    public const string TokenPrefix = "dlt_";

    [GeneratedRegex("^[a-z][a-z0-9]{0,19}\\z")]
    private static partial Regex Pattern();

    public static bool IsValid(string? id) => id is not null && Pattern().IsMatch(id);

    /// <summary>What goes before a token's secret: nothing for whoever runs the install, whose tokens are as they always were.</summary>
    public static string Prefix(string person) => person.Length == 0 ? "" : person + End;

    /// <summary>The person a token (or an invitation) names; "" for whoever runs the install. This says only where to ask.</summary>
    public static string Of(string? token)
    {
        var rest = token is null ? ""
            : token.StartsWith(TokenPrefix, StringComparison.Ordinal) ? token[TokenPrefix.Length..] : token;
        var end = rest.IndexOf(End);
        return end > 0 && IsValid(rest[..end]) ? rest[..end] : "";
    }
}

/// <summary>
/// The one invitation a new person's Delta takes: whoever opens it chooses the username and password. It works once and for
/// a few days, and only its hash is kept, in that person's folder.
/// </summary>
public sealed class Invitation(string personFolder)
{
    public static readonly TimeSpan Lasts = TimeSpan.FromDays(3);

    private sealed record Kept(string Hash, DateTimeOffset Expires);

    private string FilePath => Path.Combine(personFolder, "invitation.json");

    /// <summary>A new one, in place of any before it: what goes in the link.</summary>
    public string Make(string person, DateTimeOffset now)
    {
        var token = PersonId.Prefix(person) + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        Directory.CreateDirectory(personFolder);
        Keep(Hash(token), now);
        return token;
    }

    /// <summary>
    /// One a device made, by its hash (<see cref="IsHash"/>): then only the device that made the link ever had it. Always a
    /// new file: Host writes this in a folder that isn't its own, so a link left there mustn't be written through.
    /// </summary>
    public void Keep(string hash, DateTimeOffset now)
    {
        File.Delete(FilePath);
        using var file = new FileStream(FilePath, FileMode.CreateNew, FileAccess.Write);
        JsonSerializer.Serialize(file, new Kept(hash.ToUpperInvariant(), now + Lasts));
    }

    public static bool IsHash(string? hash) => hash is { Length: 64 } && hash.All(char.IsAsciiHexDigit);

    public bool Opens(string? token, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(token) || !File.Exists(FilePath))
        {
            return false;
        }
        try
        {
            return JsonSerializer.Deserialize<Kept>(File.ReadAllText(FilePath)) is { } kept && now < kept.Expires
                && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(kept.Hash), Encoding.ASCII.GetBytes(Hash(token)));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public void Used() => File.Delete(FilePath);

    /// <summary>SHA-256 of the whole invitation ("robin.…"), in hex.</summary>
    public static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}

using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Sealing;

namespace Delta.Host;

/// <summary>
/// What a device asks Delta Host to do with the workspaces or server on this machine: signed by one of the user's
/// approved devices, so neither Delta nor a stolen sign-in can ask it alone.
/// </summary>
/// <param name="Id">A fresh id per request: Host does each once.</param>
/// <param name="Op">create, start, stop, update, remove, check-updates, update-server, configure-releases, add-person, remove-person, invite-person, or limit-person.</param>
/// <param name="Name">The workspace name (for workspace ops), the person's id (for the person ones), or null for host-wide ops.</param>
/// <param name="Repo">For configure-releases: GitHub <c>owner/repo</c>.</param>
/// <param name="Token">For configure-releases: optional GitHub PAT for private repos (empty = keep/clear per <paramref name="ClearToken"/>).</param>
/// <param name="ClearToken">For configure-releases: true to remove any stored GitHub token.</param>
/// <param name="Title">For add-person: what they're called.</param>
/// <param name="Invitation">For add-person and invite-person: the invitation's hash (<see cref="Door.Invitation.Hash"/>). The device keeps the link itself.</param>
/// <param name="DailyTokens">For add-person and limit-person: their daily limit; null for none.</param>
public sealed record HostRequest(string Id, string Op, string? Name, string? Repo = null, string? Token = null, bool ClearToken = false,
    string? Title = null, string? Invitation = null, long? DailyTokens = null)
{
    public static readonly string[] Ops = ["create", "start", "stop", "update", "remove", "check-updates", "update-server", "configure-releases",
        "add-person", "remove-person", "invite-person", "limit-person"];
    private static readonly string[] HostWideOps = ["update", "check-updates", "update-server", "configure-releases"];

    public string ToJson()
    {
        var obj = new JsonObject { ["id"] = Id, ["op"] = Op, ["name"] = Name };
        if (Repo is not null) obj["repo"] = Repo;
        if (Token is not null) obj["token"] = Token;
        if (ClearToken) obj["clearToken"] = true;
        if (Title is not null) obj["title"] = Title;
        if (Invitation is not null) obj["invitation"] = Invitation;
        if (DailyTokens is not null) obj["dailyTokens"] = DailyTokens;
        return obj.ToJsonString();
    }

    /// <summary>The request a device signed, or null when it isn't one.</summary>
    public static HostRequest? Parse(string? json)
    {
        try
        {
            if (json is null || JsonNode.Parse(json) is not JsonObject o || (string?)o["id"] is not { Length: >= 8 and <= 64 } id
                || (string?)o["op"] is not { } op || !Ops.Contains(op))
            {
                return null;
            }
            var hostWide = HostWideOps.Contains(op);
            var name = (string?)o["name"];
            if (op.EndsWith("-person", StringComparison.Ordinal))
            {
                var title = ((string?)o["title"])?.Trim();
                var invitation = (string?)o["invitation"];
                var daily = (long?)o["dailyTokens"];
                return !Door.PersonId.IsValid(name) || op == "add-person" && (title is not { Length: > 0 and <= 40 } || title.Any(char.IsControl))
                    || op is "add-person" or "invite-person" && !Door.Invitation.IsHash(invitation) || daily < 0
                    ? null : new HostRequest(id, op, name, Title: title, Invitation: invitation, DailyTokens: daily);
            }
            if (!hostWide && (name is null || !Delta.Workspaces.WorkspaceHub.NamePattern().IsMatch(name) || name == "delta"))
            {
                return null;
            }
            var repo = (string?)o["repo"];
            var token = (string?)o["token"];
            var clearToken = (bool?)o["clearToken"] == true;
            if (op == "configure-releases" && !string.IsNullOrWhiteSpace(repo) && !ReleaseUpdater.IsValidRepo(repo.Trim()))
            {
                return null;
            }
            return new HostRequest(id, op, hostWide ? null : name, repo?.Trim(), token, clearToken);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            return null;  // not JSON, a field that isn't what it should be, or one there twice
        }
    }

    /// <summary>The device key that signed it, among the approved ones (or the owner's own key); null when none did.</summary>
    public static string? Signer(string json, KeySignature? signature, IReadOnlyList<DirectoryKey> keys, string ownerPub)
    {
        if (signature is not { } s)
        {
            return null;
        }
        var pub = s.By == SealFormat.Owner ? ownerPub : SealFormat.ValidKeys(keys, ownerPub).FirstOrDefault(k => k.KeyId == s.By)?.SignPub;
        return pub is not null && SealFormat.Verify(pub, SealFormat.HostStatement(json, s.At, s.By), s.Sig) ? s.By : null;
    }
}

/// <summary>A request as Delta hands it to Host: what the device signed, the key directory to check it by, and how to pair.</summary>
/// <param name="Code">For create: a pairing code Delta made for that name (the new workspace pairs with it).</param>
/// <param name="Hub">For create: Delta's address on this machine.</param>
public sealed record HostEnvelope(string Json, KeySignature Signature, KeyDirectoryView Directory, string? Code = null, string? Hub = null);

/// <summary>How a request went.</summary>
public sealed record HostResult(bool Ok, string? Error, string At);

/// <summary>A workspace's service on the server, as Host sees it.</summary>
public sealed record HostedWorkspace(string Name, string State);

/// <summary>Latest GitHub release state as checked by Delta Host (no tokens ever exposed here).</summary>
public sealed record ReleaseStatus(
    string Repo,
    bool HasToken,
    string? LatestVersion,
    bool UpdateAvailable,
    string? PublishedAt,
    string? Notes,
    bool HasServer,
    bool HasDesktop,
    bool HasWorkspace,
    bool HasPhone,
    string? CheckedAt,
    string? Error);

/// <summary>Host's state, written every half minute: when, its version, the workspaces it runs, and latest GitHub release status.</summary>
public sealed record HostStatus(string At, string Version, IReadOnlyList<HostedWorkspace> Workspaces, ReleaseStatus? Release = null,
    IReadOnlyList<HostedPerson>? People = null);

/// <summary>
/// The folder Delta and Delta Host share (&lt;Delta's folder&gt;\host): requests in, results and Host's status out. Delta writes
/// it as its own account (NT SERVICE\Delta) and Host as LocalSystem, so what's trusted isn't the folder but the device's
/// signature on each request, which Host checks itself. Nor does Host write or delete through a link Delta put there (a
/// junction or a link in place of a file, to have LocalSystem write somewhere Delta can't): it refuses the folders when
/// they're links, and passes over files that are.
/// </summary>
public sealed class HostQueue(string directory)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Host's status counts as running when it's fresher than this.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(2);

    public string Directory { get; } = directory;
    private string Requests => Path.Combine(Directory, "requests");
    private string Results => Path.Combine(Directory, "results");
    private string StatusPath => Path.Combine(Directory, "status.json");

    public void Submit(HostEnvelope envelope)
    {
        var id = HostRequest.Parse(envelope.Json)?.Id ?? throw new ArgumentException("Not a request.");
        Write(Path.Combine(Requests, $"{Safe(id)}.json"), envelope);
    }

    /// <summary>The requests waiting, oldest first, with their file (to take once done).</summary>
    public IEnumerable<(string File, HostEnvelope? Envelope)> Waiting()
    {
        Guard();
        if (!System.IO.Directory.Exists(Requests))
        {
            yield break;
        }
        foreach (var file in new DirectoryInfo(Requests).GetFiles("*.json").Where(NotALink).OrderBy(f => f.CreationTimeUtc).Select(f => f.FullName))
        {
            HostEnvelope? envelope;
            try
            {
                envelope = JsonSerializer.Deserialize<HostEnvelope>(File.ReadAllText(file), Json);
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                envelope = null;
            }
            yield return (file, envelope);
        }
    }

    public void Answer(string requestFile, string id, HostResult result)
    {
        Write(Path.Combine(Results, $"{Safe(id)}.json"), result);
        Guard();
        File.Delete(requestFile);
    }

    /// <summary>
    /// Refuses the queue's folders when one is a link somewhere else (Delta's account can't replace them once
    /// install-service.ps1 has set the folder up; this holds without it too).
    /// </summary>
    private void Guard()
    {
        HostFolders.NotALink(Directory);
        HostFolders.NotALink(Requests);
        HostFolders.NotALink(Results);
    }

    private static bool NotALink(FileInfo file) => !file.Attributes.HasFlag(FileAttributes.ReparsePoint);

    /// <summary>How a request went; null while it waits.</summary>
    public HostResult? Result(string id)
    {
        var path = Path.Combine(Results, $"{Safe(id)}.json");
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<HostResult>(File.ReadAllText(path), Json) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    public void WriteStatus(HostStatus status) => Write(StatusPath, status);

    /// <summary>Host's status while it's running (written within <see cref="Fresh"/>), else null.</summary>
    public HostStatus? Status(DateTimeOffset now)
    {
        try
        {
            return File.Exists(StatusPath) && JsonSerializer.Deserialize<HostStatus>(File.ReadAllText(StatusPath), Json) is { } s
                && DateTimeOffset.TryParse(s.At, out var at) && now - at < Fresh ? s : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    /// <summary>Results older than a day go.</summary>
    public void Prune(DateTimeOffset now)
    {
        if (!System.IO.Directory.Exists(Results))
        {
            return;
        }
        Guard();
        foreach (var f in new DirectoryInfo(Results).GetFiles("*.json").Where(NotALink).Where(f => now - f.LastWriteTimeUtc > TimeSpan.FromDays(1)))
        {
            f.Delete();
        }
    }

    private static string Safe(string id) => new([.. id.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')]);

    /// <summary>
    /// Written whole, then moved into place, so a reader never sees half a file. The file it's written to is always a new
    /// one (whatever was at its name goes first), so a link left there isn't written through.
    /// </summary>
    private void Write<T>(string path, T value)
    {
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Guard();
        var temp = path + ".tmp";
        File.Delete(temp);
        using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
        {
            JsonSerializer.Serialize(file, value, Json);
        }
        File.Move(temp, path, overwrite: true);
    }
}

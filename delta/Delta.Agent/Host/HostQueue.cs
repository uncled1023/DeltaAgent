using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Sealing;

namespace Delta.Host;

/// <summary>
/// What a device asks Delta Host to do with the workspaces on the server (docs/orchestrator.md, "Where workspaces run"):
/// signed by one of the user's approved devices, so neither Delta nor a stolen sign-in can ask it alone.
/// </summary>
/// <param name="Id">A fresh id per request: Host does each once.</param>
/// <param name="Op">create, start, stop, update or remove.</param>
/// <param name="Name">The workspace (none for update: every workspace's app is updated together).</param>
public sealed record HostRequest(string Id, string Op, string? Name)
{
    public static readonly string[] Ops = ["create", "start", "stop", "update", "remove"];

    public string ToJson() => new JsonObject { ["id"] = Id, ["op"] = Op, ["name"] = Name }.ToJsonString();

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
            var name = (string?)o["name"];
            if (op != "update" && (name is null || !Delta.Workspaces.WorkspaceHub.NamePattern().IsMatch(name) || name == "delta"))
            {
                return null;
            }
            return new HostRequest(id, op, op == "update" ? null : name);
        }
        catch (JsonException)
        {
            return null;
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

/// <summary>Host's state, written every half minute: when, its version, and the workspaces it runs.</summary>
public sealed record HostStatus(string At, string Version, IReadOnlyList<HostedWorkspace> Workspaces);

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

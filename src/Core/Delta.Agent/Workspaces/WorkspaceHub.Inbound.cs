using System.Text.Json;
using Delta.Agent.Data;
using Delta.Sealing;
using Microsoft.EntityFrameworkCore;

namespace Delta.Workspaces;

/// <summary>Something sealed for a workspace, waiting for it to collect: the envelope, and the size of its encrypted file (0: none).</summary>
public sealed record InboundItem(string Id, InboundEnvelope Envelope, long Size, DateTimeOffset Created);

/// <summary>
/// Notes the user sends to a workspace (docs/sealing.md, "Sealed for a workspace"): a device seals each one for the
/// workspace's receiving key and signs it; Delta keeps only the ciphertext until the workspace collects it, then deletes it.
/// Delta checks it came from one of the user's approved devices and is addressed to that workspace's key, and can't read it.
/// </summary>
public sealed partial class WorkspaceHub
{
    /// <summary>The most an encrypted file may be (the notes' own limit, and GCM's tag).</summary>
    public const long MaxInboundFile = Delta.Agent.Captures.MaxFile + 16;

    private static readonly TimeSpan InboundKeep = TimeSpan.FromDays(30);

    private string UploadPath(string id) => Path.Combine(_inbound, $"{id}.part");

    private string FilePath(string id) => Path.Combine(_inbound, $"{id}.bin");

    /// <summary>Starts an encrypted file's upload (sent in pieces); its id is used when the note is sent.</summary>
    public string StartInboundUpload()
    {
        var id = Guid.NewGuid().ToString("N");
        File.WriteAllBytes(UploadPath(id), []);
        return id;
    }

    /// <summary>A piece of an encrypted file, at <paramref name="offset"/> (a piece sent again is written again). Null: no such upload.</summary>
    public async Task<long?> AppendInboundAsync(string id, long offset, Stream body, CancellationToken ct)
    {
        if (!Guid.TryParseExact(id, "N", out _) || !File.Exists(UploadPath(id)))
        {
            return null;
        }
        await using var file = new FileStream(UploadPath(id), FileMode.Open, FileAccess.Write, FileShare.None);
        if (offset < 0 || offset > file.Length)
        {
            throw new InvalidOperationException("That piece doesn't follow the ones before it.");
        }
        file.Position = offset;
        await body.CopyToAsync(file, ct);
        file.SetLength(file.Position);
        if (file.Length > MaxInboundFile)
        {
            file.Close();
            File.Delete(UploadPath(id));
            throw new InvalidOperationException($"Too big: at most {Delta.Agent.Captures.MaxFile / 1024 / 1024} MB.");
        }
        return file.Length;
    }

    /// <summary>
    /// Queues a sealed note for <paramref name="name"/>, with its encrypted file when there's one. Refused unless it's addressed
    /// to that workspace's receiving key and signed by one of the user's approved devices. Null when queued, else why not.
    /// </summary>
    public string? AddInbound(string name, InboundEnvelope envelope, string? upload)
    {
        if (Link(name) is not { AgreePub: not null })
        {
            return $"The {name} workspace can't receive notes yet (it needs to connect once more).";
        }
        if (envelope.V != SealFormat.Version || envelope.Workspace != name || envelope.Wrap.Key != SealFormat.WorkspaceKeyId(name)
            || !envelope.Ref.StartsWith($"{name}:", StringComparison.Ordinal) || envelope.Ref.Length > 80)
        {
            return "That isn't sealed for this workspace.";
        }
        if (_keys.ValidKeys().FirstOrDefault(k => k.KeyId == envelope.By) is not { } device
            || !SealFormat.Verify(device.SignPub, SealFormat.InboundStatement(envelope), envelope.Signature))
        {
            return "That isn't signed by one of your approved devices.";
        }
        var id = Guid.NewGuid().ToString("N");
        long size = 0;
        if (upload is { Length: > 0 })
        {
            if (!Guid.TryParseExact(upload, "N", out _) || !File.Exists(UploadPath(upload)))
            {
                return "No such upload (they expire after a day).";
            }
            File.Move(UploadPath(upload), FilePath(id));
            size = new FileInfo(FilePath(id)).Length;
        }
        using (var db = Db())
        {
            db.InboundNotes.Add(new InboundNote
            {
                Id = id, Workspace = name, Envelope = JsonSerializer.Serialize(envelope), Size = size, Created = DateTimeOffset.UtcNow,
            });
            db.SaveChanges();
        }
        _signals.GetOrAdd(name, _ => new SemaphoreSlim(0)).Release();
        _log.LogInformation("A sealed note for the {Name} workspace is waiting ({Size} bytes of file).", name, size);
        return null;
    }

    /// <summary>Something the workspace sealed for the user's devices outside an answer (a setup request's answer).</summary>
    public string? PutSealed(string name, SealedEnvelope envelope) =>
        envelope.Workspace != name ? "That isn't this workspace's." : _sealed.Put(envelope, _keys);

    /// <summary>What's waiting for <paramref name="name"/>, oldest first (old ones and stale uploads are cleared on the way).</summary>
    public IReadOnlyList<InboundItem> Inbound(string name)
    {
        Sweep();
        using var db = Db();
        var list = new List<InboundItem>();
        foreach (var note in db.InboundNotes.AsNoTracking().Where(n => n.Workspace == name).AsEnumerable().OrderBy(n => n.Created))
        {
            if (JsonSerializer.Deserialize<InboundEnvelope>(note.Envelope) is { } envelope)
            {
                list.Add(new InboundItem(note.Id, envelope, note.Size, note.Created));
            }
        }
        return list;
    }

    private bool HasInbound(string name) => Inbound(name).Count > 0;

    /// <summary>The encrypted file of one of <paramref name="name"/>'s items, or null.</summary>
    public string? InboundFile(string name, string id) =>
        Inbound(name).Any(i => i.Id == id && i.Size > 0) && File.Exists(FilePath(id)) ? FilePath(id) : null;

    /// <summary>The workspace has it: Delta deletes its copy.</summary>
    public bool InboundDone(string name, string id)
    {
        if (Inbound(name).All(i => i.Id != id))
        {
            return false;
        }
        using (var db = Db())
        {
            db.InboundNotes.Where(n => n.Id == id && n.Workspace == name).ExecuteDelete();
        }
        File.Delete(FilePath(id));
        return true;
    }

    private DateTimeOffset _swept;

    /// <summary>Uploads never sent within a day, and notes never collected within 30 days, are deleted.</summary>
    private void Sweep()
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _swept < TimeSpan.FromHours(1))
        {
            return;
        }
        _swept = now;
        foreach (var part in Directory.EnumerateFiles(_inbound, "*.part").Where(f => File.GetLastWriteTimeUtc(f) < now.UtcDateTime.AddDays(-1)))
        {
            File.Delete(part);
        }
        using var db = Db();
        var before = now - InboundKeep;
        foreach (var old in db.InboundNotes.AsEnumerable().Where(n => n.Created < before).ToList())
        {
            db.InboundNotes.Remove(old);
            File.Delete(FilePath(old.Id));
        }
        db.SaveChanges();
    }
}

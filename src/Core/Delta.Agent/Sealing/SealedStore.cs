using System.Text.Json;
using Delta.Sealing;
using System.Globalization;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>A workspace Delta relays sealed content for: its name, signing key and the user's approval of it.</summary>
public sealed record WorkspaceEntry(string Name, string SignPub, KeySignature? Approval, DateTimeOffset Added);

/// <summary>
/// Sealed content as Delta keeps it: ciphertext only. Each item is signed by the workspace that made it and has its content
/// key wrapped for each approved device; Delta hands a device the item with only its own wrap. Nothing here can decrypt
/// anything, and nothing reads this table into a prompt: a model only ever sees an item's ref ([[work:T12]]).
/// </summary>
public sealed class SealedStore
{
    /// <summary>The largest sealed item Delta keeps (a meeting summary or a brief section, not files).</summary>
    public const int MaxBytes = 256 * 1024;

    private readonly DeltaOptions _options;
    private readonly ILogger<SealedStore> _log;

    public SealedStore(DeltaOptions options, ILogger<SealedStore> log)
    {
        _options = options;
        _log = log;
    }

    private DeltaDb Db() => DeltaDb.Open(_options);

    // ---- workspaces ----------------------------------------------------------------------------------------------

    public IReadOnlyList<WorkspaceEntry> Workspaces()
    {
        using var db = Db();
        return [.. db.SealedWorkspaces.AsNoTracking().OrderBy(w => w.Name).AsEnumerable().Select(w => w.ToEntry())];
    }

    public WorkspaceEntry? Workspace(string name) => Workspaces().FirstOrDefault(w => w.Name == name);

    /// <summary>Adds (or re-keys) a workspace. It may seal only once the user approved it (<see cref="ApproveWorkspace"/>).</summary>
    public void AddWorkspace(string name, string signPub)
    {
        using var db = Db();
        if (db.SealedWorkspaces.Find(name) is { } known)
        {
            (known.SignPub, known.Approval) = (signPub, null);
        }
        else
        {
            db.SealedWorkspaces.Add(new SealedWorkspace { Name = name, SignPub = signPub, Added = DateTimeOffset.UtcNow });
        }
        db.SaveChanges();
    }

    /// <summary>The user's approval of a workspace, signed on one of their devices (or with the recovery key).</summary>
    public string? ApproveWorkspace(string name, KeySignature approval, KeyDirectory keys)
    {
        if (Workspace(name) is not { } ws)
        {
            return "No such workspace.";
        }
        if (keys.OwnerPub is not { } owner || !SealFormat.WorkspaceApproved(name, ws.SignPub, approval, keys.ValidKeys(), owner))
        {
            return "The approval isn't signed by the recovery key or an approved device.";
        }
        using var db = Db();
        db.SealedWorkspaces.Find(name)!.Approval = approval;
        db.SaveChanges();
        return null;
    }

    /// <summary>Removes a workspace and everything it sealed.</summary>
    public int RemoveWorkspace(string name)
    {
        using var db = Db();
        using var tx = db.Database.BeginTransaction();
        var removed = db.SealedItems.Where(i => i.Workspace == name).ExecuteDelete();
        db.SealedWorkspaces.Where(w => w.Name == name).ExecuteDelete();
        tx.Commit();
        _log.LogInformation("Workspace {Name} removed with its {Count} sealed items.", name, removed);
        return removed;
    }

    // ---- sealed items ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Keeps a sealed item from a workspace (a newer one with the same ref replaces it). Refused unless the workspace is known
    /// and approved, the ref is its own ("work:…"), and its signature is right.
    /// </summary>
    public string? Put(SealedEnvelope envelope, KeyDirectory keys)
    {
        var json = JsonSerializer.Serialize(envelope);
        if (json.Length > MaxBytes)
        {
            return "Too large to keep.";
        }
        if (envelope.V != SealFormat.Version || SealedRefs.Pattern().Match($"[[{envelope.Ref}]]") is not { Success: true }
            || !envelope.Ref.StartsWith(envelope.Workspace + ":", StringComparison.Ordinal))
        {
            return "Not a sealed item of this workspace.";
        }
        if (Workspace(envelope.Workspace) is not { } ws || keys.OwnerPub is not { } owner
            || !SealFormat.WorkspaceApproved(ws.Name, ws.SignPub, ws.Approval, keys.ValidKeys(), owner))
        {
            return "That workspace isn't approved.";
        }
        if (!SealFormat.Verify(ws.SignPub, SealFormat.SealedStatement(envelope.Ref, envelope.Workspace, envelope.Created, envelope.Expires,
                envelope.Nonce, envelope.Ciphertext, envelope.Commit), envelope.Signature))
        {
            return "The workspace's signature is wrong.";
        }
        DateTimeOffset? expires = null;
        if (envelope.Expires != SealFormat.Never)
        {
            if (!DateTimeOffset.TryParse(envelope.Expires, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) || at <= DateTimeOffset.UtcNow)
            {
                return "Already expired.";
            }
            expires = at;
        }
        if (!DateTimeOffset.TryParse(envelope.Created, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var created))
        {
            return "Its time isn't one.";
        }
        using var db = Db();
        if (db.SealedItems.Find(envelope.Ref) is { } kept)
        {
            (kept.Created, kept.Expires, kept.Envelope) = (created, expires, json);
        }
        else
        {
            db.SealedItems.Add(new SealedItem { Ref = envelope.Ref, Workspace = envelope.Workspace, Created = created, Expires = expires, Envelope = json });
        }
        db.SaveChanges();
        return null;
    }

    /// <summary>The item as one device may have it: only that key's wrap. Null when there's none for it.</summary>
    public SealedEnvelope? Get(string @ref, string keyId)
    {
        PurgeExpired();
        using var db = Db();
        if (db.SealedItems.Where(i => i.Ref == @ref).Select(i => i.Envelope).FirstOrDefault() is not { } json
            || JsonSerializer.Deserialize<SealedEnvelope>(json) is not { } envelope)
        {
            return null;
        }
        var mine = envelope.Wraps.Where(w => w.Key == keyId).ToList();
        return mine.Count == 0 ? null : envelope with { Wraps = mine };
    }

    /// <summary>Whether Delta keeps <paramref name="ref"/> at all (for any device), and it hasn't expired.</summary>
    public bool Has(string @ref)
    {
        PurgeExpired();
        using var db = Db();
        return db.SealedItems.Any(i => i.Ref == @ref);
    }

    /// <summary>A workspace's sealed items whose ref starts with "{workspace}:{prefix}", newest first: (ref, created).</summary>
    public IReadOnlyList<(string Ref, DateTimeOffset Created)> Refs(string workspace, string prefix)
    {
        PurgeExpired();
        var start = $"{workspace}:{prefix}";
        using var db = Db();
        return [.. db.SealedItems.Where(i => i.Workspace == workspace && i.Ref.StartsWith(start)).OrderByDescending(i => i.Ref)
            .Select(i => new { i.Ref, i.Created }).AsEnumerable().Select(i => (i.Ref, i.Created))];
    }

    public int Count(string? workspace = null)
    {
        using var db = Db();
        return workspace is null ? db.SealedItems.Count() : db.SealedItems.Count(i => i.Workspace == workspace);
    }

    /// <summary>Everything sealed so far (after an encryption reset nothing could open it anyway).</summary>
    public void Clear()
    {
        using var db = Db();
        using var tx = db.Database.BeginTransaction();
        db.SealedItems.ExecuteDelete();
        foreach (var workspace in db.SealedWorkspaces)
        {
            workspace.Approval = null;
        }
        db.SaveChanges();
        tx.Commit();
    }

    public void PurgeExpired()
    {
        var now = DateTimeOffset.UtcNow;
        using var db = Db();
        db.SealedItems.Where(i => i.Expires != null && i.Expires <= now).ExecuteDelete();
    }
}

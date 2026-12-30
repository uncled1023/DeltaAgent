using Delta.Agent.Data;
using Delta.Sealing;
using Microsoft.EntityFrameworkCore;

namespace Delta.Workspaces.Spoke;

/// <summary>
/// The workspace's own database (workspace.db in its folder): the audit log of everything that crossed to Delta, and the
/// outbox of answers not delivered yet (sent again until Delta takes them, so a dropped connection loses nothing). The
/// for-you part is never kept here: it exists only sealed. A member's link has its own (in <paramref name="folder"/>), so
/// what one person's Delta asked is never in another's log.
/// </summary>
public sealed class WorkspaceStore(WorkspaceInstance instance, string folder = "")
{
    private WorkspaceDb Db() => WorkspaceDb.Open(instance, folder);

    public void Audit(string askId, string question, string forDelta, AuditOutcome outcome, IReadOnlyList<string> reasons, string? @ref)
    {
        using var db = Db();
        db.Audit.Add(new AuditEntry
        {
            At = DateTimeOffset.UtcNow, AskId = askId.Length > 0 ? askId : null, Question = question, ForDelta = forDelta, Outcome = outcome,
            Reasons = [.. reasons], Ref = @ref,
        });
        db.SaveChanges();
    }

    /// <summary>Something that came in from Delta (the context, a note from a device): logged as what came in, no answer.</summary>
    public void AuditIn(string what, string detail) => Audit("", what, detail, AuditOutcome.CameIn, [], null);

    /// <summary>The entries of one day (from, to: instants), oldest first.</summary>
    public IReadOnlyList<AuditEntry> AuditBetween(DateTimeOffset from, DateTimeOffset to)
    {
        using var db = Db();
        return [.. db.Audit.AsNoTracking().Where(e => e.At >= from && e.At < to).OrderBy(e => e.Id)];
    }

    /// <summary>What a day's sealed log last was (so it's sealed again only when it changed).</summary>
    public string? AuditSealed(DateOnly day)
    {
        using var db = Db();
        return db.SealedAuditDays.Find(day)?.Hash;
    }

    public void MarkAuditSealed(DateOnly day, string hash)
    {
        using var db = Db();
        if (db.SealedAuditDays.Find(day) is not { } sealedDay)
        {
            sealedDay = db.SealedAuditDays.Add(new SealedAuditDay { Day = day }).Entity;
        }
        sealedDay.Hash = hash;
        db.SaveChanges();
    }

    public IReadOnlyList<AuditEntry> RecentAudit(int count)
    {
        using var db = Db();
        return [.. db.Audit.AsNoTracking().OrderByDescending(e => e.Id).Take(count)];
    }

    /// <summary>Whether a note the user sent (by its ref) was already added here (so one sent again isn't added twice).</summary>
    public bool Received(string @ref)
    {
        using var db = Db();
        return db.ReceivedNotes.Any(n => n.Ref == @ref);
    }

    public void MarkReceived(string @ref, long? note)
    {
        using var db = Db();
        if (db.ReceivedNotes.Find(@ref) is null)
        {
            db.ReceivedNotes.Add(new ReceivedNote { Ref = @ref, At = DateTimeOffset.UtcNow, NoteId = note });
            db.SaveChanges();
        }
    }

    public void Enqueue(SpokeAnswer answer)
    {
        using var db = Db();
        if (db.Outbox.Find(answer.Id) is { } had)
        {
            db.Outbox.Remove(had);
            db.SaveChanges();
        }
        db.Outbox.Add(new OutboxAnswer { AskId = answer.Id, Answer = answer, Created = DateTimeOffset.UtcNow });
        db.SaveChanges();
    }

    public IReadOnlyList<SpokeAnswer> Outbox()
    {
        using var db = Db();
        // Older than a day: nobody is waiting, and its sealed part has likely expired. Dropped.
        var cutoff = DateTimeOffset.UtcNow.AddDays(-1);
        db.Outbox.Where(a => a.Created < cutoff).ExecuteDelete();
        return [.. db.Outbox.AsNoTracking().OrderBy(a => a.Created).Select(a => a.Answer)];
    }

    public void Delivered(string askId)
    {
        using var db = Db();
        db.Outbox.Where(a => a.AskId == askId).ExecuteDelete();
    }

    public void Failed(string askId, string error)
    {
        using var db = Db();
        db.Outbox.Where(a => a.AskId == askId).ExecuteUpdate(s => s.SetProperty(a => a.Attempts, a => a.Attempts + 1).SetProperty(a => a.LastError, error));
    }
}

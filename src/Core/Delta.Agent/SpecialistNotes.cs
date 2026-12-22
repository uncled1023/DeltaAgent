using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Delta.Agent;

/// <summary>
/// A correction or adjustment the user gave a specialist ("the other four have annual passes", "we're getting a ride, skip the
/// parking"), and the finding it answered, if any. <paramref name="Note"/> is how the chat put it; <paramref name="Said"/> is
/// what the user actually said (their message), kept because a paraphrase can get the specifics wrong (it once named the other
/// dinner for 6 on the same trip).
/// </summary>
public sealed record SpecialistNote(long Id, string Specialist, string Note, string? AboutKey, string? AboutTitle, DateTimeOffset Created,
    string? Said = null, bool Active = true, DateOnly? ValidUntil = null)
{
    /// <summary>Whether the desk still reads it (<see cref="SpecialistNotes.For"/>): not set aside, not past its day, not too old.</summary>
    public bool InUse => Active && !Old && (ValidUntil is null || ValidUntil >= DateOnly.FromDateTime(DateTime.Now));

    /// <summary>From so long ago that desks don't read it any more (<see cref="SpecialistNotes.KeptDays"/>).</summary>
    public bool Old => Created <= DateTimeOffset.Now.AddDays(-SpecialistNotes.KeptDays);

    /// <summary>The note as readers get it: the summary and, when they differ, the user's own words, which win.</summary>
    public string Text => Said is { Length: > 0 } said && !said.Equals(Note, StringComparison.OrdinalIgnoreCase)
        ? $"{Note} (the user's own words, which win where this summary disagrees: \"{said}\")"
        : Note;
}

/// <summary>A note as kept (<see cref="SpecialistNotes"/>, every process's own).</summary>
[EntityTypeConfiguration(typeof(StoredSpecialistNoteConfiguration))]
[Logged("deskNote", "Desk's note", nameof(Note))]
public sealed class StoredSpecialistNote
{
    public long Id { get; set; }

    /// <summary>The specialist's name (its <c>specialists/*.md</c>).</summary>
    public required string Specialist { get; set; }

    public required string Note { get; set; }

    /// <summary>The finding it answered (its insight key), if any.</summary>
    public string? AboutKey { get; set; }

    public string? AboutTitle { get; set; }

    public DateTimeOffset Created { get; set; }

    /// <summary>What the user said (their message), when the note is the chat's summary of it.</summary>
    public string? Said { get; set; }

    /// <summary>False once retired (e.g. about a past trip or superseded); reversible via <see cref="SpecialistNotes.Restore"/>.</summary>
    public bool Active { get; set; } = true;

    /// <summary>Optional expiration date after which this note no longer enters dossiers.</summary>
    public DateOnly? ValidUntil { get; set; }

    /// <summary>The newer note that replaced this one, if superseded.</summary>
    public long? SupersededById { get; set; }

    public SpecialistNote ToNote() => new(Id, Specialist, Note, AboutKey, AboutTitle, Created, Said, Active, ValidUntil);
}

internal sealed class StoredSpecialistNoteConfiguration : IEntityTypeConfiguration<StoredSpecialistNote>
{
    public void Configure(EntityTypeBuilder<StoredSpecialistNote> note) =>
        note.Property(n => n.Active).HasDefaultValue(true);
}

/// <summary>
/// What the user told each specialist (<see cref="StoredSpecialistNote"/>, every process's own): read into its dossier on
/// every run, ahead of everything else, so a correction sticks and the finding it answers changes or goes.
/// </summary>
public sealed class SpecialistNotes(DeltaOptions options)
{
    /// <summary>How long desks go by a note.</summary>
    public const int KeptDays = 365;

    /// <param name="said">What the user said (their message), when the note is the chat's summary of it.</param>
    public SpecialistNote Add(string specialist, string note, string? aboutKey = null, string? aboutTitle = null, string? said = null)
    {
        using var db = LocalDb.Open(options);
        var row = db.SpecialistNotes.Add(new StoredSpecialistNote
        {
            Specialist = specialist, Note = Quarantine.Clip(note, 1000), AboutKey = aboutKey, AboutTitle = aboutTitle, Created = DateTimeOffset.Now,
            Said = said is { Length: > 0 } ? Quarantine.Clip(said.Trim(), 1000) : null, Active = true,
        }).Entity;
        db.SaveChanges();
        return row.ToNote();
    }

    /// <summary>A specialist's active notes from the last <paramref name="days"/> days, newest first.</summary>
    public List<SpecialistNote> For(string specialist, int days = KeptDays, bool includeInactive = false) => Query(specialist, days, includeInactive);

    /// <summary>Every specialist's active notes from the last <paramref name="days"/> days, newest first.</summary>
    public List<SpecialistNote> All(int days = KeptDays, bool includeInactive = false) => Query(null, days, includeInactive);

    /// <summary>Every note there is, also the ones set aside, the ones in use first, then newest first (for the Notebook).</summary>
    public List<SpecialistNote> Every()
    {
        using var db = LocalDb.Open(options);
        return [.. db.SpecialistNotes.AsNoTracking().OrderByDescending(n => n.Id).AsEnumerable().Select(n => n.ToNote()).OrderBy(n => n.InUse ? 0 : 1)];
    }

    private List<SpecialistNote> Query(string? specialist, int days, bool includeInactive)
    {
        var since = DateTimeOffset.Now.AddDays(-days);
        var today = DateOnly.FromDateTime(DateTime.Now);
        using var db = LocalDb.Open(options);
        return [.. db.SpecialistNotes.AsNoTracking()
            .Where(n => (specialist == null || n.Specialist == specialist) && n.Created > since
                && (includeInactive || (n.Active && (n.ValidUntil == null || n.ValidUntil >= today))))
            .OrderByDescending(n => n.Id).AsEnumerable().Select(n => n.ToNote())];
    }

    /// <summary>Retires an expired or superseded note so it no longer bloats specialist dossiers (reversible).</summary>
    public bool Retire(long id, DateOnly? validUntil = null, long? supersededById = null)
    {
        using var db = LocalDb.Open(options);
        return db.SpecialistNotes.Where(n => n.Id == id && n.Active)
            .ExecuteUpdate(s => s.SetProperty(n => n.Active, false)
                .SetProperty(n => n.ValidUntil, validUntil ?? DateOnly.FromDateTime(DateTime.Now))
                .SetProperty(n => n.SupersededById, supersededById)) == 1;
    }

    /// <summary>Restores a previously retired note back into active specialist dossiers.</summary>
    public bool Restore(long id)
    {
        using var db = LocalDb.Open(options);
        var today = DateOnly.FromDateTime(DateTime.Now);
        return db.SpecialistNotes.Where(n => n.Id == id && (!n.Active || n.ValidUntil < today))
            .ExecuteUpdate(s => s.SetProperty(n => n.Active, true)
                .SetProperty(n => n.ValidUntil, (DateOnly?)null)
                .SetProperty(n => n.SupersededById, (long?)null)) == 1;
    }

    public bool Remove(long id)
    {
        using var db = LocalDb.Open(options);
        if (db.SpecialistNotes.Find(id) is not { } note)
        {
            return false;
        }
        db.SpecialistNotes.Remove(note);
        db.SaveChanges();
        return true;
    }
}

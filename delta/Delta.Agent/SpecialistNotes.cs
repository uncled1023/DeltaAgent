using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>
/// A correction or adjustment the user gave a specialist ("the other four have annual passes", "we're getting a ride, skip the
/// parking"), and the finding it answered, if any. <paramref name="Note"/> is how the chat put it; <paramref name="Said"/> is
/// what the user actually said (their message), kept because a paraphrase can get the specifics wrong (it once named the other
/// dinner for 6 on the same trip).
/// </summary>
public sealed record SpecialistNote(long Id, string Specialist, string Note, string? AboutKey, string? AboutTitle, DateTimeOffset Created,
    string? Said = null)
{
    /// <summary>The note as readers get it: the summary and, when they differ, the user's own words, which win.</summary>
    public string Text => Said is { Length: > 0 } said && !said.Equals(Note, StringComparison.OrdinalIgnoreCase)
        ? $"{Note} (the user's own words, which win where this summary disagrees: \"{said}\")"
        : Note;
}

/// <summary>A note as kept (<see cref="SpecialistNotes"/>, every process's own).</summary>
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

    public SpecialistNote ToNote() => new(Id, Specialist, Note, AboutKey, AboutTitle, Created, Said);
}

/// <summary>
/// What the user told each specialist (<see cref="StoredSpecialistNote"/>, every process's own): read into its dossier on
/// every run, ahead of everything else, so a correction sticks and the finding it answers changes or goes.
/// </summary>
public sealed class SpecialistNotes(DeltaOptions options)
{
    /// <param name="said">What the user said (their message), when the note is the chat's summary of it.</param>
    public SpecialistNote Add(string specialist, string note, string? aboutKey = null, string? aboutTitle = null, string? said = null)
    {
        using var db = LocalDb.Open(options);
        var row = db.SpecialistNotes.Add(new StoredSpecialistNote
        {
            Specialist = specialist, Note = Quarantine.Clip(note, 1000), AboutKey = aboutKey, AboutTitle = aboutTitle, Created = DateTimeOffset.Now,
            Said = said is { Length: > 0 } ? Quarantine.Clip(said.Trim(), 1000) : null,
        }).Entity;
        db.SaveChanges();
        return row.ToNote();
    }

    /// <summary>A specialist's notes from the last <paramref name="days"/> days, newest first.</summary>
    public List<SpecialistNote> For(string specialist, int days = 365) => Query(specialist, days);

    /// <summary>Every specialist's notes from the last <paramref name="days"/> days, newest first.</summary>
    public List<SpecialistNote> All(int days = 365) => Query(null, days);

    private List<SpecialistNote> Query(string? specialist, int days)
    {
        var since = DateTimeOffset.Now.AddDays(-days);
        using var db = LocalDb.Open(options);
        return [.. db.SpecialistNotes.AsNoTracking().Where(n => (specialist == null || n.Specialist == specialist) && n.Created > since)
            .OrderByDescending(n => n.Id).AsEnumerable().Select(n => n.ToNote())];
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

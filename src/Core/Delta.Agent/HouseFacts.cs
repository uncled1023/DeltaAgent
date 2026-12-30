using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>
/// A lasting fact about the house ("The water shutoff is behind the stairs"), kept by the workspace the house is in
/// (docs/architecture/household.md). What Delta knows about a person is that person's own (<see cref="StoredProfileFact"/>).
/// </summary>
[Index(nameof(Key))]
[Logged("houseFact", "Fact about the house", nameof(Text), Quiet = [nameof(Key)])]
public sealed class StoredHouseFact
{
    public long Id { get; set; }

    public required string Text { get; set; }

    /// <summary>The text as it's compared (<see cref="TodoMatch.Normalize"/>): said twice, it's one fact.</summary>
    public required string Key { get; set; }

    /// <summary>Always in the context of everyone's Delta; the rest come up when they matter.</summary>
    public bool Pinned { get; set; }

    public DateTimeOffset Created { get; set; }

    public HouseFact ToFact() => new(Id, Text, Pinned, Created);
}

/// <summary>A fact about the house, as it's shown.</summary>
public sealed record HouseFact(long Id, string Text, bool Pinned, DateTimeOffset Created);

/// <summary>
/// The facts about the house, in the workspace that keeps them. Every member's Delta gets a copy of the ones they may see
/// (<see cref="Picture.HouseFactProjector"/>) and reads that (<see cref="Picture.HouseFactsView"/>).
/// </summary>
/// <param name="changed">Told after each change, so the members' Deltas hear of it now.</param>
public sealed class HouseFacts(DeltaOptions options, Action? changed = null)
{
    public const int MaxLength = 1000;

    private readonly Lock _gate = new();

    /// <summary>Why a text can't be kept; null when it can.</summary>
    public static string? Problem(string? text) => string.IsNullOrWhiteSpace(text) ? "text is required"
        : text.Trim().Length > MaxLength ? $"That's too long to keep as one fact (at most {MaxLength} characters)." : null;

    /// <summary>All of them, the pinned ones first.</summary>
    public List<HouseFact> All()
    {
        using var db = EngineDb.Open(options);
        return [.. db.HouseFacts.AsNoTracking().OrderByDescending(f => f.Pinned).ThenBy(f => f.Id).AsEnumerable().Select(f => f.ToFact())];
    }

    /// <summary>Keeps a fact. One that's already kept, however it's capitalized or spaced, stays the one it is (pinned, when this one is).</summary>
    public (HouseFact Fact, bool Already) Add(string text, bool pinned = false)
    {
        text = text.Trim();
        var key = TodoMatch.Normalize(text);
        lock (_gate)
        {
            using var db = EngineDb.Open(options);
            var row = db.HouseFacts.Where(f => f.Key == key).OrderBy(f => f.Id).FirstOrDefault();
            var already = row is not null;
            row ??= db.HouseFacts.Add(new StoredHouseFact { Text = text, Key = key, Created = DateTimeOffset.Now }).Entity;
            row.Pinned |= pinned;
            db.SaveChanges();
            changed?.Invoke();
            return (row.ToFact(), already);
        }
    }

    public bool Edit(long id, string text) => Change(id, f => (f.Text, f.Key) = (text.Trim(), TodoMatch.Normalize(text.Trim())));

    public bool Pin(long id, bool pinned) => Change(id, f => f.Pinned = pinned);

    public bool Remove(long id)
    {
        lock (_gate)
        {
            using var db = EngineDb.Open(options);
            if (db.HouseFacts.Find(id) is not { } fact)
            {
                return false;
            }
            db.HouseFacts.Remove(fact);
            db.SaveChanges();
        }
        changed?.Invoke();
        return true;
    }

    private bool Change(long id, Action<StoredHouseFact> change)
    {
        lock (_gate)
        {
            using var db = EngineDb.Open(options);
            if (db.HouseFacts.Find(id) is not { } fact)
            {
                return false;
            }
            change(fact);
            db.SaveChanges();
        }
        changed?.Invoke();
        return true;
    }
}

/// <summary>A fact about the house, sent to be kept or changed.</summary>
public sealed record HouseFactRequest(string? Text, bool? Pinned = null);

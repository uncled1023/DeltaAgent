using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Delta.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent.Picture;

/// <summary>
/// Keeps what the user shares of one kind the same at home as it is here: the house gets all of it whenever something is new,
/// and it's taken back when nothing is shared. It also makes the changes that wait there for the user's Delta
/// (<see cref="HouseAsks{T}"/>).
/// </summary>
/// <param name="page">Where the house takes it (PUT all of it, DELETE to take it back, /asked/… for the changes).</param>
internal sealed class HouseCopy(DeltaOptions options, WorkspaceHub hub, EngineForward forward, ILogger log, string page)
{
    /// <summary>How often the user's own is looked at for something new. It's the picture that's looked at, not the source.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(15);

    /// <summary>How soon a change that's asked for is seen: someone waits for it.</summary>
    public static readonly TimeSpan Listen = TimeSpan.FromSeconds(1);

    /// <summary>The house is told again after this even when nothing is new: it may have been put back to an earlier day.</summary>
    public static readonly TimeSpan Again = TimeSpan.FromHours(6);

    private readonly SemaphoreSlim _one = new(1, 1);
    private string? _told;
    private DateTimeOffset _toldAt;
    private DateTimeOffset _looked;

    /// <summary>Why the house isn't up to date, for the user; null when it is.</summary>
    public string? Problem { get; private set; }

    /// <summary>One round. Whether the house has it as it is now.</summary>
    /// <param name="given">All that's shared; null when nothing is.</param>
    public async Task<bool> PassAsync(Func<JsonNode?> given, bool force, CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (!options.HasHouse || !force && now - _looked < Every)
            {
                return false;
            }
            _looked = now;
            if (!hub.Online(options.House))
            {
                return false;
            }
            var sent = given();
            var hash = sent is null ? "" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sent.ToJsonString())));
            if (hash == _told && now - _toldAt < Again)
            {
                return true;
            }
            // Told once each time Delta starts too: what was stopped while the house was off goes.
            var (status, answer, problem) = await forward.SendAsync(options.House, sent is null ? "DELETE" : "PUT", page, sent, ct);
            if (status == 200 || sent is null && status == 404)
            {
                (_told, _toldAt, Problem) = (hash, now, null);
                return true;
            }
            Problem = problem ?? (string?)(answer as JsonObject)?["error"] ?? (status == 404 ? "The house's workspace doesn't know how to do this yet: update it first." : $"The house wouldn't take it (HTTP {status}).");
            log.LogInformation("What's shared isn't up to date at home ({Page}): {Why}", page, Problem);
            return false;
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>Carries it over at once, while the user waits a little. Whether it's there.</summary>
    public async Task<bool> NowAsync(Func<JsonNode?> given, CancellationToken ct)
    {
        var run = Task.Run(() => PassAsync(given, force: true, CancellationToken.None), CancellationToken.None);
        _ = run.ContinueWith(t => log.LogWarning(t.Exception, "Sharing stopped ({Page}); it's carried on with shortly.", page), TaskContinuationOptions.OnlyOnFaulted);
        return await Task.WhenAny(run, Task.Delay(Shares.Patience, ct)) == run && run.IsCompletedSuccessfully && run.Result;
    }

    /// <summary>Makes the changes that wait at home, each once.</summary>
    /// <param name="waiting">The record that says which do (its <c>ids</c>).</param>
    /// <param name="make">Makes one. Why it wasn't, for whoever asked; null when it was.</param>
    public async Task ChangesAsync<T>(PictureRecord? waiting, Func<T, Task<string?>> make, CancellationToken ct) where T : class
    {
        if (!options.HasHouse || waiting is not { Deleted: false, Content: { } asked } || !hub.Online(options.House))
        {
            return;
        }
        foreach (var id in (asked["ids"] as JsonArray ?? []).Select(n => (string?)n).OfType<string>())
        {
            // Started there first: stopped after this, it's never made twice.
            var one = $"{page}/asked/{Uri.EscapeDataString(id)}";
            var (status, body, _) = await forward.SendAsync(options.House, "POST", $"{one}/start", null, ct);
            if (status != 200 || body.Deserialize<T>(JsonSerializerOptions.Web) is not { } ask)
            {
                continue;  // done already, or nobody waits for it any more
            }
            string? error;
            try
            {
                error = await make(ask);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogWarning(ex, "A change someone at home asked for failed ({Page}).", page);
                error = "It may not have been done. Look at it before asking again.";
            }
            await forward.SendAsync(options.House, "POST", $"{one}/done", new JsonObject { ["error"] = error }, ct);
        }
    }

    /// <summary>What the house calls something of the user's: always the same, and saying nothing of where it is.</summary>
    public static string NameOf(string what) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(what)))[..16];
}

/// <summary>
/// The user's own plans that some or all of the others don't see (<see cref="PrivateEvent"/>), whichever way they're shared: an
/// event on a shared calendar and the booking on a shared trip are the same surprise.
/// </summary>
internal static class PrivatePlans
{
    public static List<PrivateEvent> Now(DeltaOptions options)
    {
        var today = Days.Today;
        using var db = DeltaDb.Open(options);
        return [.. db.PrivateEvents.AsNoTracking().Where(e => e.Until == null || e.Until > today)];
    }

    /// <summary>Who of <paramref name="people"/> doesn't see it.</summary>
    /// <param name="start">Null: a ticket with no date yet.</param>
    public static List<string> From(List<PrivateEvent> hidden, string title, DateTimeOffset? start, IEnumerable<string> people) =>
        hidden.Count == 0 ? [] : [.. people.Where(p => hidden.Any(h => h.From?.Contains(p) != false && h.Is(title, start)))];

    /// <summary>The state of one that <paramref name="others"/> could see, for the page that hides it.</summary>
    public static HideState StateOf(DeltaOptions options, string title, DateTimeOffset? start, List<HousePerson> others)
    {
        var hidden = Now(options);
        var from = From(hidden, title, start, others.Select(p => p.Id));
        if (from.Count == 0)
        {
            return new HideState(false, null, others);
        }
        var until = hidden.FirstOrDefault(h => h.Is(title, start) && (h.From is null || h.From.Any(from.Contains)))?.Until;
        return new HideState(true, Hides.Say(others.Where(p => from.Contains(p.Id)).Select(p => p.Name), until), others, false, from, until.Iso());
    }

    /// <summary>
    /// Keeps it from some or all of <paramref name="state"/>'s others, or shows it to them again. Whoever else it's hidden from
    /// stays so: they see it another way. Why not, for the user; null when it's kept.
    /// </summary>
    /// <param name="everyone">Everyone else at home, by id.</param>
    public static string? Hide(DeltaOptions options, string title, DateTimeOffset? start, HideState state, HideAsk ask, IReadOnlyCollection<string> everyone)
    {
        var until = Days.Parse(ask.Until);
        if (!ask.Show && ask.Until is { Length: > 0 } && (until is null || until <= Days.Today))
        {
            return "Give a day after today (YYYY-MM-DD).";
        }
        if (ask.From?.Any(p => state.Others.All(o => o.Id != p)) == true)
        {
            return "That isn't someone who sees it.";
        }
        var others = state.Others.Select(o => o.Id).ToHashSet(StringComparer.Ordinal);
        using var db = DeltaDb.Open(options);
        foreach (var h in db.PrivateEvents.AsEnumerable().Where(h => h.Is(title, start)).ToList())
        {
            var left = (h.From ?? [.. everyone]).Where(p => !others.Contains(p)).ToList();
            if (left.Count > 0)
            {
                h.From = left;
            }
            else
            {
                db.PrivateEvents.Remove(h);
            }
        }
        if (!ask.Show)
        {
            db.PrivateEvents.Add(new PrivateEvent { Title = title, Start = start ?? DateTimeOffset.UnixEpoch, From = ask.From is { Count: > 0 } from ? [.. from.Distinct()] : null, Until = until });
        }
        db.SaveChanges();
        return null;
    }
}

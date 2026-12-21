using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;
using System.Text.Json.Serialization;

namespace Delta.Agent;

/// <summary>Something the user asked Delta to keep an eye out for ("packages", "an email from Hazel about the budget").</summary>
[Logged("watch", "Something to watch for", nameof(What), Quiet = [nameof(Since), nameof(Hits)])]
public sealed class Watch
{
    public long Id { get; set; }

    public required string What { get; set; }

    public DateTimeOffset Created { get; set; }

    /// <summary>When it ends (two weeks unless asked otherwise).</summary>
    public DateTimeOffset Until { get; set; }

    /// <summary>New mail and texts after this are checked against it (moves forward as they are).</summary>
    public DateTimeOffset Since { get; set; }

    public WatchStatus Status { get; set; } = WatchStatus.Active;

    /// <summary>How many emails and texts have matched it.</summary>
    public int Hits { get; set; }
}

[JsonConverter(typeof(CamelCaseEnum<WatchStatus>))]
public enum WatchStatus
{
    Active,
    Stopped,
}

/// <summary>A new email or text a watch might be about.</summary>
/// <param name="Ref">"email:{message id}" or "text:{id}".</param>
public sealed record WatchItem(string Ref, string Source, DateTimeOffset Time, string Text, string Account, string ThreadId,
    string MessageId, string Conversation);

/// <summary>
/// Standing requests to keep an eye out for something (<see cref="EngineDb.Watches"/>): the <c>watchFor</c> tool adds them, the
/// watchtower checks each new email (bulk mail included: that's where shipping and billing mail goes) and text against
/// them, and tells the user when one shows up. A watch lasts until its end date (two weeks unless asked otherwise) or until
/// the user stops it; it keeps reporting every match until then ("packages" means every package).
/// </summary>
public sealed class Watches(DeltaOptions options)
{
    public const int DefaultDays = 14;


    /// <summary>Starts watching from now (what's already arrived isn't news).</summary>
    public Watch Add(string what, int days = DefaultDays)
    {
        var now = DateTimeOffset.Now;
        var watch = new Watch { What = Quarantine.Clip(what, 200), Created = now, Until = now.AddDays(Math.Clamp(days, 1, 365)), Since = now };
        using var db = EngineDb.Open(options);
        db.Watches.Add(watch);
        db.SaveChanges();
        return watch;
    }

    /// <summary>Active and not past their end, oldest first.</summary>
    public List<Watch> Active()
    {
        var now = DateTimeOffset.Now;
        using var db = EngineDb.Open(options);
        return [.. db.Watches.AsNoTracking().Where(w => w.Status == WatchStatus.Active && w.Until > now).OrderBy(w => w.Id)];
    }

    /// <summary>Stops the active watches whose words match <paramref name="match"/> (all of them for "all"). Returns what was stopped.</summary>
    public List<string> Stop(string match)
    {
        var stopped = Active().Where(w => match.Equals("all", StringComparison.OrdinalIgnoreCase)
            || w.What.Contains(match, StringComparison.OrdinalIgnoreCase) || match.Contains(w.What, StringComparison.OrdinalIgnoreCase)).ToList();
        var ids = stopped.Select(w => w.Id).ToList();
        using var db = EngineDb.Open(options);
        db.Watches.Where(w => ids.Contains(w.Id)).ExecuteUpdate(set => set.SetProperty(w => w.Status, WatchStatus.Stopped));
        return [.. stopped.Select(w => w.What)];
    }

    /// <summary>Everything up to <paramref name="until"/> has been checked against this watch (and <paramref name="hits"/> matched).</summary>
    public void Checked(long id, DateTimeOffset until, int hits)
    {
        using var db = EngineDb.Open(options);
        db.Watches.Where(w => w.Id == id).ExecuteUpdate(set => set
            .SetProperty(w => w.Since, w => w.Since > until ? w.Since : until)
            .SetProperty(w => w.Hits, w => w.Hits + hits));
    }

    /// <summary>
    /// Emails (any, bulk included; not the user's own) and texts from others that arrived after <paramref name="since"/>,
    /// oldest first, at most <paramref name="max"/>.
    /// </summary>
    public List<WatchItem> NewItems(DateTimeOffset since, int max)
    {
        var items = new List<WatchItem>();
        if (options.Engine)  // Delta's process keeps no mail or texts
        {
            using var db = EngineDb.Open(options);
            foreach (var e in db.Emails.AsNoTracking().Where(e => e.Date > since && e.MessageId != "").OrderBy(e => e.Date).Take(max).ToList())
            {
                items.Add(new WatchItem($"email:{e.MessageId}", "email", e.Date,
                    $"Email from {e.Person}: \"{e.Subject}\"" + (e.Summary.Length > 0 ? $" ({e.Summary})" : ""),
                    e.Account, e.ThreadId, e.MessageId, ""));
            }
            foreach (var t in db.Texts.AsNoTracking().Where(t => t.Time > since && !t.FromMe && t.Kind == TextKind.Text).OrderBy(t => t.Time).Take(max).ToList())
            {
                var where = t.IsGroup ? $" in \"{t.Conversation}\"" : "";
                items.Add(new WatchItem($"text:{t.Id}", "text", t.Time,
                    $"Text from {t.Sender}{where}: {Quarantine.Clip(t.Body.Replace('\n', ' '), 300)}", "", "", "", t.Conversation));
            }
        }
        return [.. items.OrderBy(i => i.Time).Take(max)];
    }
}

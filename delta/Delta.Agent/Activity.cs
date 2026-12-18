using System.Globalization;
using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>One thing that happened, in the activity log patterns are found in (<see cref="StoredActivity"/> as kept).</summary>
/// <param name="Entity">Who or what it's about (a company, a person, "alarm", a list item, a home command).</param>
/// <param name="Kind">What happened, in its stream's words (<see cref="StoredActivity.Kind"/>).</param>
/// <param name="Value">An amount, if there is one.</param>
/// <param name="Due">The date it's due by (a bill), if there is one.</param>
public sealed record ActivityEvent(ActivityStream Stream, string Entity, string Kind, DateTimeOffset Time, double? Value = null, DateOnly? Due = null,
    string Ref = "", string Label = "");

/// <summary>The other workspaces' activity (from Delta's picture), so Delta's patterns are found across all of them.</summary>
public interface IOtherActivity
{
    List<ActivityEvent> Activity(DateTimeOffset since);
}

/// <summary>
/// The activity log (<see cref="StoredActivity"/>, every process's own): one timeline of what happens across every source, for
/// <see cref="Patterns"/>. Most of it is collected from what an engine already stores (mail notices, texts, mail from people), on
/// every watchtower pass; the rest is recorded as it happens (calls from the phone, what the user has Delta do) or read from
/// Home Assistant's history (who left and came home), which only keeps about ten days, so Delta keeps its own copy.
/// </summary>
public sealed class Activity(DeltaOptions options)
{
    /// <summary>The streams read from what an engine stores, on every pass.</summary>
    private static readonly ActivityStream[] Stored = [ActivityStream.Money, ActivityStream.Delivery, ActivityStream.Email, ActivityStream.Text];

    /// <summary>Records one event (again with the same stream and ref: replaced, so a re-read updates it).</summary>
    public void Record(ActivityEvent e)
    {
        if (string.IsNullOrWhiteSpace(e.Entity))
        {
            return;
        }
        using var db = LocalDb.Open(options);
        var reference = e.Ref.Length > 0 ? e.Ref : $"{e.Kind}:{e.Entity}:{e.Time.ToUnixTimeSeconds()}";
        var row = db.Activity.FirstOrDefault(a => a.Stream == e.Stream && a.Ref == reference)
            ?? db.Activity.Add(new StoredActivity { Stream = e.Stream, Entity = "", Kind = "", Ref = reference }).Entity;
        Fill(row, e with { Ref = reference });
        db.SaveChanges();
    }

    private static void Fill(StoredActivity row, ActivityEvent e)
    {
        (row.Entity, row.Kind, row.Time, row.Value, row.Due, row.Label) =
            (Quarantine.Clip(e.Entity, 80), e.Kind, e.Time, e.Value, e.Due, Quarantine.Clip(e.Label, 200));
    }

    /// <summary>
    /// Brings the log up to date from what an engine stores: money and delivery notices (by payee, every notice: re-reads
    /// replace theirs), 1:1 texts with contacts (in and out), and mail from people (not bulk: bulk mail is companies, in the
    /// money stream when it matters). Delta keeps no mail. Returns how many were added or changed.
    /// </summary>
    public int CollectStored(IReadOnlyCollection<string> contactNames)
    {
        if (!options.Engine)  // read now: Delta's process is told it isn't one as it starts
        {
            return 0;
        }
        var events = new List<(ActivityEvent Event, bool Replaces)>();
        using (var engine = EngineDb.Open(options))
        {
            // Texts: one-to-one conversations with contacts, both ways.
            var known = contactNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (known.Count > 0)
            {
                events.AddRange(engine.Texts.Where(t => !t.IsGroup && t.Kind == TextKind.Text)
                    .Select(t => new { t.Id, t.Conversation, t.FromMe, t.Time }).AsEnumerable().Where(t => known.Contains(t.Conversation))
                    .Select(t => (new ActivityEvent(ActivityStream.Text, t.Conversation, t.FromMe ? "out" : "in", t.Time, Ref: $"text:{t.Id}"), false)));
            }
            events.AddRange(engine.MailNotices.AsNoTracking().Where(n => n.Kind != NoticeKind.Promo && n.Kind != NoticeKind.Other).AsEnumerable()
                .Select(n => (new ActivityEvent(n.Kind is NoticeKind.Delivery or NoticeKind.Delivered ? ActivityStream.Delivery : ActivityStream.Money,
                    n.Payee.Length > 0 ? n.Payee : n.Domain, n.Kind.Name(), n.Received, n.Value, n.Date, n.MessageId, n.Summary), true)));
            events.AddRange(engine.Emails.Where(e => !e.Bulk && e.MessageId != "" && e.Person != "")
                .Select(e => new { e.Person, e.Date, e.MessageId, e.Subject }).AsEnumerable()
                .Select(e => (new ActivityEvent(ActivityStream.Email, e.Person, "in", e.Date, Ref: $"email:{e.MessageId}", Label: e.Subject), false)));
        }
        using var db = LocalDb.Open(options);
        var have = db.Activity.Where(a => Stored.Contains(a.Stream)).AsEnumerable().ToDictionary(a => (a.Stream, a.Ref));
        var added = 0;
        foreach (var (e, replaces) in events.Where(x => x.Event.Entity.Trim().Length > 0))
        {
            if (have.TryGetValue((e.Stream, e.Ref), out var row))
            {
                if (!replaces || row.ToEvent() == e with { Entity = Quarantine.Clip(e.Entity, 80), Label = Quarantine.Clip(e.Label, 200) })
                {
                    continue;
                }
            }
            else
            {
                row = db.Activity.Add(new StoredActivity { Stream = e.Stream, Entity = "", Kind = "", Ref = e.Ref }).Entity;
                have[(e.Stream, e.Ref)] = row;
            }
            Fill(row, e);
            added++;
        }
        db.SaveChanges();
        return added;
    }

    /// <summary>
    /// Who left and came home, from Home Assistant's history of its <c>person.*</c> entities since the last copy (HA keeps
    /// about ten days). Each change to or from "home" is an event.
    /// </summary>
    public async Task<int> CollectPresenceAsync(HomeAssistant ha, CancellationToken ct, Func<string, bool>? follows = null)
    {
        follows ??= e => e.StartsWith("person.", StringComparison.Ordinal);
        var people = (await ha.GetStatesAsync(ct))
            .Select(s => ((string?)s?["entity_id"] ?? "", (string?)s?["attributes"]?["friendly_name"]))
            .Where(p => follows(p.Item1))
            .ToList();
        if (people.Count == 0)
        {
            return 0;
        }
        var since = Latest(ActivityStream.Home) is { } last ? last.AddMinutes(-1) : DateTimeOffset.Now.AddDays(-10);
        var history = await ha.HistoryAsync(people.Select(p => p.Item1), since, ct);
        var added = 0;
        foreach (var series in history)
        {
            var entity = (string?)series.FirstOrDefault()?["entity_id"] ?? "";
            var name = people.FirstOrDefault(p => p.Item1 == entity).Item2 ?? entity.Replace("person.", "");
            string? previous = null;
            foreach (var change in series)
            {
                var state = (string?)change?["state"] ?? "";
                if (state is "unavailable" or "unknown" || !DateTimeOffset.TryParse((string?)change?["last_changed"], CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var at))
                {
                    continue;
                }
                if (previous is not null && (previous == "home") != (state == "home"))
                {
                    Record(new ActivityEvent(ActivityStream.Home, name, state == "home" ? "arrived" : "left", at, Ref: $"{entity}:{at.ToUnixTimeSeconds()}"));
                    added++;
                }
                previous = state;
            }
        }
        return added;
    }

    /// <summary>
    /// Lights, locks and garage or other doors from Home Assistant's history since the last copy (about ten days): each light
    /// turning on or off, each lock locking or unlocking, each door or cover opening or closing.
    /// </summary>
    public async Task<int> CollectDevicesAsync(HomeAssistant ha, CancellationToken ct)
    {
        var states = await ha.GetStatesAsync(ct);
        // A group's bulbs ("Dining room ceiling 3" in "Dining") change with it: only the group is recorded.
        var members = states.SelectMany(s => s?["attributes"]?["entity_id"] as JsonArray ?? []).Select(m => (string?)m ?? "").ToHashSet();
        var devices = states
            .Select(s => ((string?)s?["entity_id"] ?? "", (string?)s?["attributes"]?["friendly_name"]))
            .Where(d => (d.Item1.StartsWith("light.", StringComparison.Ordinal) || d.Item1.StartsWith("lock.", StringComparison.Ordinal)
                || d.Item1.StartsWith("cover.", StringComparison.Ordinal)) && !members.Contains(d.Item1))
            .ToList();
        if (devices.Count == 0)
        {
            return 0;
        }
        var since = Latest(ActivityStream.Device) is { } last ? last.AddMinutes(-1) : DateTimeOffset.Now.AddDays(-10);
        var added = 0;
        foreach (var chunk in devices.Chunk(40))
        {
            foreach (var series in await ha.HistoryAsync(chunk.Select(d => d.Item1), since, ct))
            {
                var entity = (string?)series.FirstOrDefault()?["entity_id"] ?? "";
                var name = chunk.FirstOrDefault(d => d.Item1 == entity).Item2 ?? entity;
                string? previous = null;
                foreach (var change in series)
                {
                    var state = (string?)change?["state"] ?? "";
                    if (state is "unavailable" or "unknown" || !DateTimeOffset.TryParse((string?)change?["last_changed"], CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var at))
                    {
                        continue;
                    }
                    var kind = state switch
                    {
                        "on" or "off" or "locked" or "unlocked" => state,
                        "open" or "opening" => "opened",
                        "closed" or "closing" => "closed",
                        _ => null,
                    };
                    if (previous is not null && kind is not null && kind != previous)
                    {
                        Record(new ActivityEvent(ActivityStream.Device, name, kind, at, Ref: $"{entity}:{at.ToUnixTimeSeconds()}"));
                        added++;
                    }
                    previous = kind ?? previous;
                }
            }
        }
        return added;
    }

    /// <summary>Calendar events (by title, at their start), so rhythms the calendar doesn't mark as recurring can be found.</summary>
    public int CollectCalendar(IEnumerable<CalendarEvent> events, TimeSpan offset)
    {
        var added = 0;
        foreach (var e in events.Where(e => e.Title.Trim().Length > 0))
        {
            var start = new DateTimeOffset(e.Start, offset);
            Record(new ActivityEvent(ActivityStream.Calendar, e.Title.Trim(), e.AllDay ? "allDay" : "event", start,
                Ref: $"cal:{e.Title.Trim().ToLowerInvariant()}:{start.ToUnixTimeSeconds()}", Label: e.Location));
            added++;
        }
        return added;
    }

    /// <summary>When the user opened each brief (from what the phone reports), so the Patterns tab can say when they read it.</summary>
    public int CollectEngagement(IEnumerable<(string Brief, DateTimeOffset OpenedAt)> opened)
    {
        var added = 0;
        foreach (var (brief, at) in opened)
        {
            Record(new ActivityEvent(ActivityStream.Delta, brief, "opened", at, Ref: $"opened:{brief}:{at.ToUnixTimeSeconds()}"));
            added++;
        }
        return added;
    }

    /// <summary>The newest event in a stream.</summary>
    public DateTimeOffset? Latest(ActivityStream stream)
    {
        using var db = LocalDb.Open(options);
        return db.Activity.Where(a => a.Stream == stream).OrderByDescending(a => a.Time).Select(a => (DateTimeOffset?)a.Time).FirstOrDefault();
    }

    /// <summary>Every event since <paramref name="since"/>, oldest first.</summary>
    public List<ActivityEvent> Since(DateTimeOffset since)
    {
        using var db = LocalDb.Open(options);
        return [.. db.Activity.AsNoTracking().Where(a => a.Time >= since).OrderBy(a => a.Time).AsEnumerable().Select(a => a.ToEvent())];
    }
}

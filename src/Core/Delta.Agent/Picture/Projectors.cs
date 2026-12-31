using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;
using System.Globalization;
using System.Text.Json.Nodes;
using Delta.Agent.Compartments;

namespace Delta.Agent.Picture;

/// <summary>What the projectors share.</summary>
internal static class Rows
{
    public static Task<IReadOnlyList<PictureRecord>?> Done(List<PictureRecord> list) => Task.FromResult<IReadOnlyList<PictureRecord>?>(list);
}

/// <summary>
/// Calendar events, 45 days back and 120 ahead, from every calendar this process reads. Structure: when (busy). Content: the
/// title, place and calendar. Owner: the calendar's workspace.
/// </summary>
public sealed class EventProjector(DeltaOptions options, Owners owners, CalendarReader calendar, RecordShape shape, MatchTokens? tokens = null) : IProjector
{
    public string Kind => RecordKinds.Event;

    public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct) => ProjectForAsync("", ct);

    /// <summary>With the calendars given to them here, which nobody else has as plans.</summary>
    public async Task<IReadOnlyList<PictureRecord>?> ProjectForAsync(string person, CancellationToken ct)
    {
        if (!calendar.Reads(person))
        {
            return [];
        }
        List<CalendarEvent> events;
        try
        {
            events = await calendar.EventsOfAsync(person, DateTime.Today.AddDays(-45), DateTime.Today.AddDays(120), ct, whole: true);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;  // the calendar can't be read now: keep what Delta has
        }
        var list = new List<PictureRecord>();
        foreach (var e in events)
        {
            var first = e.Calendar.Split(',', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            var owner = owners.OfCalendar(first);
            // Calendars give no stable id through Home Assistant: the title and start name it, as the calendar's own links do.
            var local = $"{e.Start:yyyyMMddTHHmm}-{Watchtower.Norm(e.Title)}";
            var structure = new JsonObject
            {
                ["start"] = e.Start.ToString("s", CultureInfo.InvariantCulture),
                ["end"] = e.End.ToString("s", CultureInfo.InvariantCulture),
                ["startUtc"] = calendar.Instant(e.Start).ToUnixTimeMilliseconds(),
                ["endUtc"] = calendar.Instant(e.End).ToUnixTimeMilliseconds(),
                ["allDay"] = e.AllDay,
                ["busy"] = !e.AllDay,
                ["located"] = e.Location.Length > 0,
                ["title"] = tokens?.Title(e.Title),  // so Delta knows a Sealed workspace's copy of an invite it has too
            };
            var content = new JsonObject
            {
                ["title"] = e.Title,
                ["location"] = e.Location,
                ["calendar"] = e.Calendar,
                ["id"] = e.Gid,  // Google's own, where that's read directly: what a change to it names
                ["description"] = Quarantine.Clip(e.Description, 500),
            };
            list.Add(shape.Make(ItemId.Of(owner, Kind, local), structure, content));
        }
        return list;
    }
}

/// <summary>
/// What's on the calendars this process reads that aren't the user's own (<see cref="RecordKinds.Shared"/>), so Delta, which
/// holds no Home Assistant token of its own, has them for every feature that reads them (their calendar, free evenings, the
/// brief, clashes with their plans, the user's birthday): each calendar someone shares with the user (one record per whose,
/// so Delta knows it's there even with nothing on it), their events from 45 days back to 120 ahead, and the birthdays
/// calendar's next year. Structure: when. Content: whose, the title and place. A Sealed workspace's go as structure only
/// (<see cref="RecordShape"/>), so Delta can't say whose they are.
/// </summary>
public sealed class SharedEventProjector(DeltaOptions options, Owners owners, CalendarReader calendar, RecordShape shape) : IProjector
{
    /// <summary>How far back and ahead someone's shared calendar is published.</summary>
    public const int DaysBack = 45, DaysAhead = 120;

    /// <summary>How far ahead the birthdays calendar is published (a year: every birthday once).</summary>
    public const int BirthdayDays = 366;

    public string Kind => RecordKinds.Shared;

    /// <summary>A calendar's record's local id, for whose it is.</summary>
    public static string CalendarLocal(string whose) => $"calendar-{Watchtower.Norm(whose)}";

    public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct) => ProjectForAsync("", ct);

    /// <summary>Without the calendars that are their own: those are their plans (<see cref="EventProjector"/>).</summary>
    public async Task<IReadOnlyList<PictureRecord>?> ProjectForAsync(string person, CancellationToken ct)
    {
        var theirs = options.SharedCalendarsFor(person);
        // Delta without an engine reads no calendar: what's shared with the user is a workspace's connector.
        if (!options.Engine || theirs.Count == 0 && options.BirthdayCalendars.Length == 0)
        {
            return [];
        }
        var list = new List<PictureRecord>();
        try
        {
            foreach (var (whose, calendars) in theirs.Where(x => x.Value.Length > 0))
            {
                list.Add(shape.Make(ItemId.Of(owners.Self, Kind, CalendarLocal(whose)), new JsonObject { ["kind"] = "calendar" },
                    new JsonObject { ["whose"] = whose, ["title"] = $"{whose}'s calendar" }));
                foreach (var e in await calendar.EventsAsync(DateTime.Today.AddDays(-DaysBack), DateTime.Today.AddDays(DaysAhead), ct, calendars))
                {
                    list.Add(Event($"{Watchtower.Norm(whose)}-{e.Start:yyyyMMddTHHmm}-{Watchtower.Norm(e.Title)}", "event", e, whose));
                }
            }
            if (options.BirthdayCalendars.Length > 0)
            {
                foreach (var e in await calendar.EventsAsync(DateTime.Today.AddDays(-1), DateTime.Today.AddDays(BirthdayDays), ct, options.BirthdayCalendars))
                {
                    list.Add(Event($"birthday-{e.Start:yyyyMMdd}-{Watchtower.Norm(e.Title)}", "birthday", e, null));
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or HomeAssistantNotConnectedException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;  // the calendars can't be read now: keep what Delta has
        }
        // The same event twice (on two of their calendars) is one record.
        return [.. list.DistinctBy(r => r.Id)];
    }

    private PictureRecord Event(string local, string kind, CalendarEvent e, string? whose) => shape.Make(ItemId.Of(owners.Self, Kind, local),
        new JsonObject
        {
            ["kind"] = kind,
            ["start"] = e.Start.ToString("s", CultureInfo.InvariantCulture),
            ["end"] = e.End.ToString("s", CultureInfo.InvariantCulture),
            ["startUtc"] = calendar.Instant(e.Start).ToUnixTimeMilliseconds(),
            ["endUtc"] = calendar.Instant(e.End).ToUnixTimeMilliseconds(),
            ["allDay"] = e.AllDay,
        },
        new JsonObject { ["whose"] = whose, ["title"] = e.Title, ["location"] = e.Location });
}

/// <summary>
/// Bookings (flights, hotels, tables, tickets, appointments) from the last 120 days on, as this workspace shows them
/// (<see cref="Itineraries.Bookings"/>): the same thing told twice (the theater's email, the ticket site's, the calendar
/// entry) is one record, the one it keeps, with the fullest title. Cancelled and removed ones aren't shown, so aren't here.
/// Structure: kind, when, away.
/// </summary>
public sealed class BookingProjector(Owners owners, MatchTokens tokens, RecordShape shape, Itineraries itineraries, FlightStatus flightStatus)
    : IProjector
{
    public string Kind => RecordKinds.Booking;

    public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct)
    {
        var list = new List<PictureRecord>();
        foreach (var b in itineraries.Bookings(new DateTimeOffset(DateTime.Today.AddDays(-120))))
        {
            // A flight's latest status (the airline's notifications and emails), so every workspace's trip pages show it.
            var flight = b.Kind == BookingKind.Flight ? flightStatus.Get(b.Id) : null;
            var structure = new JsonObject
            {
                ["kind"] = b.Kind.Name(),
                ["status"] = b.Status.Name(),
                ["start"] = b.Start?.ToString(),
                ["end"] = b.End?.ToString(),
                ["startsAt"] = b.StartsAt?.ToString("O", CultureInfo.InvariantCulture),
                ["endsAt"] = b.EndsAt?.ToString("O", CultureInfo.InvariantCulture),
                ["away"] = b.Kind.IsTravel(),
                ["source"] = b.Source.Name(),
                ["message"] = b.Source == BookingSource.Email ? tokens.MessageId(b.MessageId) : null,
                ["flightStatus"] = flight is null ? null : new JsonObject
                {
                    ["status"] = flight.Status.Name(), ["gate"] = flight.Gate, ["terminal"] = flight.Terminal, ["departs"] = flight.Departs,
                    ["arrives"] = flight.Arrives, ["updated"] = flight.Updated.ToString("O", CultureInfo.InvariantCulture),
                },
            };
            var content = new JsonObject
            {
                ["title"] = b.Title, ["provider"] = b.Provider, ["confirmation"] = b.Confirmation, ["flight"] = b.FlightNumber,
                ["from"] = b.FromPlace, ["to"] = b.ToPlace, ["address"] = b.Address, ["details"] = b.Details,
                ["account"] = b.Account, ["messageId"] = b.MessageId, ["thread"] = b.ThreadId,
                ["flightSummary"] = flight?.Summary,
            };
            list.Add(shape.Make(ItemId.Of(owners.OfSource(b.Source, b.Account), Kind, b.Id), structure, content));
        }
        return Rows.Done(list);
    }
}

/// <summary>
/// Messages: received email from the last 120 days, and texts from the last 60. Structure: when, which way, match tokens for
/// the message, what it answers and who sent it, and whether it was answered. Content: who, the subject and Delta's summary,
/// never the body (that stays in the workspace).
/// </summary>
public sealed class MessageProjector(DeltaOptions options, Owners owners, MatchTokens tokens, RecordShape shape) : IProjector
{
    public string Kind => RecordKinds.Message;

    public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct)
    {
        var list = new List<PictureRecord>();
        if (options.Engine)
        {
            using var db = EngineDb.Open(options);
            var since = DateTimeOffset.Now.AddDays(-120);
            foreach (var e in db.Emails.AsNoTracking().Where(e => e.Date >= since))
            {
                var refs = e.Refs.Split([' ', '\t', '\n', ','], StringSplitOptions.RemoveEmptyEntries)
                    .Select(tokens.MessageId).OfType<string>().Distinct().Select(t => (JsonNode)t).ToArray();
                var structure = new JsonObject
                {
                    ["channel"] = "email",
                    ["way"] = "received",
                    ["at"] = e.Date.ToString("O", CultureInfo.InvariantCulture),
                    ["message"] = tokens.MessageId(e.MessageId),
                    ["answers"] = new JsonArray(refs),
                    ["from"] = tokens.Address(e.FromAddress),
                    ["known"] = e.Known,
                    ["bulk"] = e.Bulk,
                    ["needsReply"] = e.NeedsReply,
                    ["replied"] = e.Replied,
                    ["meeting"] = e.Meeting,
                };
                var content = new JsonObject
                {
                    ["account"] = e.Account, ["fromName"] = e.FromName, ["from"] = e.FromAddress, ["person"] = e.Person, ["subject"] = e.Subject,
                    ["summary"] = e.Summary, ["urgency"] = e.Urgency.Name(), ["thread"] = e.ThreadId, ["messageId"] = e.MessageId, ["refs"] = e.Refs,
                    // Its Gmail mailbox, so Delta's links open it (Delta holds no mail account of its own).
                    ["gmail"] = options.MailAccounts.FirstOrDefault(a => a.Name == e.Account && a.IsGmail)?.Address,
                };
                list.Add(shape.Make(ItemId.Of(owners.OfAccount(e.Account), Kind, $"{e.Account}-{e.UidValidity}-{e.Uid}"), structure, content));
            }

            // What the user sent: what it answers and to whom, as tokens (so another workspace's message it answers is found).
            static IEnumerable<string> Split(string s) => s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            foreach (var s in db.SentMessages.AsNoTracking().Where(s => s.Date >= since))
            {
                var structure = new JsonObject
                {
                    ["channel"] = "email",
                    ["way"] = "sent",
                    ["at"] = s.Date.ToString("O", CultureInfo.InvariantCulture),
                    ["message"] = tokens.MessageId(s.MessageId),
                    ["answers"] = new JsonArray([.. Split(s.Refs).Select(tokens.MessageId).OfType<string>().Distinct().Select(t => (JsonNode)t)]),
                    ["to"] = new JsonArray([.. Split(s.Recipients).Select(tokens.Address).OfType<string>().Distinct().Select(t => (JsonNode)t)]),
                };
                var content = new JsonObject
                {
                    ["account"] = s.Account, ["messageId"] = s.MessageId, ["refs"] = s.Refs, ["to"] = s.Recipients, ["subject"] = s.SubjectNorm,
                };
                list.Add(shape.Make(ItemId.Of(owners.OfAccount(s.Account), Kind, $"sent-{s.Id}"), structure, content));
            }
        }

        if (options.Engine)
        {
            using var db = EngineDb.Open(options);
            var since = DateTimeOffset.Now.AddDays(-60);
            foreach (var t in db.Texts.AsNoTracking().Where(t => t.Time >= since))
            {
                var structure = new JsonObject
                {
                    ["channel"] = t.Kind.Name(),
                    ["way"] = t.FromMe ? "sent" : "received",
                    ["at"] = t.Time.ToString("O", CultureInfo.InvariantCulture),
                    ["group"] = t.IsGroup,
                };
                var content = new JsonObject { ["app"] = t.App, ["conversation"] = t.Conversation, ["sender"] = t.Sender };
                list.Add(shape.Make(ItemId.Of(owners.Self, Kind, $"text-{t.Id}"), structure, content));
            }
        }
        return Rows.Done(list);
    }
}

/// <summary>Notices read from mail (bills, payments, renewals, deliveries, expiries) from the last 180 days.</summary>
public sealed class NoticeProjector(DeltaOptions options, Owners owners, MatchTokens tokens, RecordShape shape) : IProjector
{
    public string Kind => RecordKinds.Notice;

    public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct)
    {
        var list = new List<PictureRecord>();
        if (!options.Engine)
        {
            return Rows.Done(list);
        }
        using var db = EngineDb.Open(options);
        var since = DateTimeOffset.Now.AddDays(-180);
        foreach (var n in db.MailNotices.AsNoTracking().Where(n => n.Received >= since))
        {
            var structure = new JsonObject
            {
                ["kind"] = n.Kind.Name(),
                ["received"] = n.Received.ToString("O", CultureInfo.InvariantCulture),
                ["date"] = n.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["actionNeeded"] = n.ActionNeeded,
                ["message"] = tokens.MessageId(n.MessageId),
            };
            var content = new JsonObject
            {
                ["service"] = n.Service, ["amount"] = n.Amount, ["sender"] = n.Sender, ["domain"] = n.Domain, ["subject"] = n.Subject,
                ["summary"] = n.Summary, ["account"] = n.Account, ["thread"] = n.ThreadId, ["payee"] = n.Payee,
            };
            list.Add(shape.Make(ItemId.Of(owners.OfAccount(n.Account), Kind, n.MessageId), structure, content));
        }
        return Rows.Done(list);
    }
}

/// <summary>Packages still on their way or delivered in the last 60 days. Structure: status and the dates that matter.</summary>
public sealed class PackageProjector(DeltaOptions options, Owners owners, RecordShape shape) : IProjector
{
    public string Kind => RecordKinds.Package;

    public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct)
    {
        if (!options.Engine)
        {
            return Task.FromResult<IReadOnlyList<PictureRecord>?>([]);  // packages are an engine's
        }
        using var db = EngineDb.Open(options);
        var since = DateTimeOffset.Now.AddDays(-60);
        var list = new List<PictureRecord>();
        foreach (var p in db.Packages.AsNoTracking().Where(p => p.DeliveredAt == null || p.DeliveredAt >= since || p.Updated >= since).ToList())
        {
            var structure = new JsonObject
            {
                ["status"] = p.Status.Name(), ["state"] = p.State.Name(), ["expected"] = p.Expected.Iso(), ["heldSince"] = p.HeldSince.Iso(),
                ["pickupBy"] = p.PickupBy.Iso(), ["delivered"] = p.DeliveredAt?.ToString("o"), ["poBox"] = p.ToPoBox, ["signature"] = p.Signature,
                ["updated"] = p.Updated.ToString("o"),
            };
            var content = new JsonObject
            {
                ["carrier"] = p.Carrier.Name(), ["tracking"] = p.Tracking, ["store"] = p.Store, ["items"] = p.Items,
                ["order"] = p.OrderRef, ["location"] = p.Location, ["detail"] = p.Detail,
            };
            list.Add(shape.Make(ItemId.Of(owners.Self, Kind, p.Id), structure, content));
        }
        return Task.FromResult<IReadOnlyList<PictureRecord>?>(list);
    }
}

/// <summary>
/// What a workspace's own reflection proposes to keep, waiting for the user (docs/orchestrator.md, "Learning": each workspace
/// runs its own reflection). Only in a workspace's engine: Delta shows its own from its Notebook. Structure: the kind and when.
/// Content: what it would keep and why.
/// </summary>
public sealed class SuggestionProjector(DeltaOptions options, Owners owners, RecordShape shape) : IProjector
{
    public string Kind => RecordKinds.Suggestion;

    public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct)
    {
        using var db = LocalDb.Open(options);
        // A question about one of the user's details goes with its kind (structure) and the answer it proposes (content), for
        // Delta to ask (DetailIntake) or, from a Sealed workspace, for a device to open and the user to keep everywhere.
        var list = db.Suggestions.AsNoTracking()
            .Where(s => s.Status == SuggestionStatus.Pending && (Suggestions.Kinds.Contains(s.Kind) || s.Kind == SuggestionKind.Detail)).AsEnumerable()
            .Select(s => shape.Make(ItemId.Of(owners.Self, Kind, s.Id),
                new JsonObject
                {
                    ["kind"] = s.Kind.Name(), ["created"] = s.Created.ToString("o"), ["guess"] = s.Confidence != SuggestionConfidence.High,
                    ["detailKind"] = s.Detail?.Kind.Name(),
                },
                new JsonObject { ["title"] = s.Text, ["detail"] = s.Why, ["value"] = s.Detail?.Line() }))
            .ToList();
        return Task.FromResult<IReadOnlyList<PictureRecord>?>(list);
    }
}

/// <summary>Notes (recordings, documents, pictures, meeting notes). Structure: when and the meeting it belongs to. Content: title and summary.</summary>
public sealed class NoteProjector(DeltaOptions options, Owners owners, RecordShape shape) : IProjector
{
    public string Kind => RecordKinds.Note;

    public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct)
    {
        var list = new List<PictureRecord>();
        if (options.Engine)  // Delta's process keeps none: each workspace's come through the picture
        {
            using var db = EngineDb.Open(options);
            foreach (var c in db.Captures.AsNoTracking()
                .Select(c => new { c.Id, c.Kind, c.Title, c.At, c.Status, c.Summary, c.People, c.EventTitle, c.EventStart, c.Duration }))
            {
                var structure = new JsonObject
                {
                    ["kind"] = c.Kind.Name(), ["at"] = c.At.ToString("O", CultureInfo.InvariantCulture), ["status"] = c.Status.Name(),
                    ["eventStart"] = c.EventStart?.ToString("O", CultureInfo.InvariantCulture),
                    ["minutes"] = c.Duration is { } seconds ? Math.Round(seconds / 60, 1) : null,
                };
                var content = new JsonObject
                {
                    ["title"] = c.Title, ["summary"] = c.Summary, ["event"] = c.EventTitle,
                    ["people"] = new JsonArray([.. c.People.Select(p => (JsonNode?)p)]),
                };
                list.Add(shape.Make(ItemId.Of(owners.Self, Kind, c.Id), structure, content));
            }
        }
        return Rows.Done(list);
    }
}

/// <summary>
/// The activity timeline patterns are found in, 200 days of it. Structure: which stream, what happened, when, how much, and
/// the day it was due. Content: who or what it was about.
/// </summary>
public sealed class ActivityProjector(DeltaOptions options, Owners owners, RecordShape shape) : IProjector
{
    public string Kind => RecordKinds.Activity;

    public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct)
    {
        var since = DateTimeOffset.UtcNow.AddDays(-200);
        using var db = LocalDb.Open(options);
        var list = db.Activity.AsNoTracking().Where(a => a.Time >= since).AsEnumerable().Select(a =>
        {
            var structure = new JsonObject
            {
                ["stream"] = a.Stream.Name(), ["kind"] = a.Kind, ["at"] = a.Time.ToString("o"), ["value"] = a.Value,
                ["due"] = a.Due?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            };
            var content = new JsonObject { ["entity"] = a.Entity, ["ref"] = a.Ref, ["label"] = a.Label };
            return shape.Make(ItemId.Of(owners.Self, Kind, a.Id), structure, content);
        }).ToList();
        return Task.FromResult<IReadOnlyList<PictureRecord>?>(list);
    }
}

/// <summary>
/// Insights this process found (its candidates for your attention): active and snoozed ones. Structure: kind, severity, when,
/// whether it was already told. Content: what it says.
/// </summary>
/// <param name="insights">Withholds first what Delta's model may no longer see (<see cref="Insights.Withhold"/>), when given.</param>
public sealed class InsightProjector(DeltaOptions options, Owners owners, RecordShape shape, Insights? insights = null) : IProjector
{
    public string Kind => RecordKinds.Insight;

    /// <summary>The local id of the record with how useful the user finds each kind (<see cref="Insights.KindCounts"/>).</summary>
    public const string ScoresLocal = "kind-scores";

    public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct)
    {
        insights?.Withhold();
        using var db = LocalDb.Open(options);
        var list = db.Insights.AsNoTracking().Where(i => i.Status == InsightStatus.Active).AsEnumerable().Select(i =>
        {
            var structure = new JsonObject
            {
                ["key"] = i.Key, ["kind"] = i.Kind.Name(), ["severity"] = i.Severity.Name(), ["at"] = i.When, ["expires"] = i.Expires?.ToString("o"),
                ["status"] = i.Status.Name(), ["created"] = i.Created.ToString("o"), ["notified"] = i.NotifiedAt?.ToString("o"),
                ["reaction"] = i.Reaction?.Name(), ["snoozed"] = i.SnoozedUntil is { } until ? Later.Format(until) : null,
            };
            var content = new JsonObject { ["title"] = i.Title, ["detail"] = i.Detail, ["person"] = i.Person, ["link"] = i.Link };
            return shape.Make(ItemId.Of(owners.Self, Kind, i.Id), structure, content);
        }).ToList();
        // How useful the user finds each kind, from every reaction it ever had (the settled ones aren't sent): Delta ranks every
        // workspace's findings with all of them.
        var counts = new JsonObject();
        foreach (var (kind, (useful, rated)) in Insights.KindCounts(db))
        {
            counts[kind.Name()] = new JsonArray(useful, rated);
        }
        if (counts.Count > 0)
        {
            list.Add(new PictureRecord(ItemId.Of(owners.Self, Kind, ScoresLocal), new JsonObject { ["kind"] = "scores", ["counts"] = counts },
                null, Label.None, null));
        }
        return Rows.Done(list);
    }
}

/// <summary>
/// People from the phone's contacts. Structure: the match tokens of their addresses and numbers (how Delta knows two
/// workspaces mean the same person). Content: their name, nicknames, addresses, numbers and birthday.
/// </summary>
public sealed class PersonProjector(Owners owners, Contacts contacts, MatchTokens tokens, RecordShape shape, People? people = null) : IProjector
{
    public string Kind => RecordKinds.Person;

    public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct)
    {
        var list = new List<PictureRecord>();
        var today = DateOnly.FromDateTime(DateTime.Now);
        // What this workspace learned about them (kept facts, what's going on now): how their profile is put together across
        // every workspace (docs/orchestrator.md, Identity).
        void AddNotes(JsonObject structure, JsonObject content, string name)
        {
            var all = people?.Notes(name) ?? [];
            var notes = all.Where(n => n.Status == PersonNoteStatus.Kept).ToList();
            var facts = notes.Where(n => n.Kind == PersonNoteKind.Fact).ToList();
            // What it noted and waits for the user's OK on (kept or dropped by a command on this record), and when it last noted something.
            var pending = all.Where(n => n.Status == PersonNoteStatus.Pending).ToList();
            structure["pending"] = pending.Count;
            structure["last"] = all.Where(n => n.Status is PersonNoteStatus.Kept or PersonNoteStatus.Pending).Select(n => (DateTimeOffset?)n.Created).Max()?.ToString("o");
            content["pending"] = new JsonArray([.. pending.Select(n => (JsonNode)new JsonObject
            {
                ["id"] = n.Id, ["kind"] = n.Kind.Name(), ["topic"] = n.Topic.Name(), ["text"] = n.Text, ["why"] = n.Why, ["created"] = n.Created.ToString("o"),
            })]);
            var now = notes.Where(n => n.Kind == PersonNoteKind.Now && n.Until >= today).ToList();
            structure["facts"] = facts.Count;
            structure["now"] = now.Count;
            var relations = people?.RelationsOf(name, includePending: true) ?? [];
            structure["relations"] = relations.Count(r => r.Status == PersonRelationStatus.Kept);
            // That there's something on how they communicate, not what (their page shows it, and drafts go by it).
            structure["style"] = people?.StyleView(name).Updated is null ? 0 : 1;
            content["relationsWaiting"] = relations.Count(r => r.Status == PersonRelationStatus.Pending && r.PersonA.Equals(name, StringComparison.OrdinalIgnoreCase));
            content["facts"] = new JsonArray([.. facts.Select(n => (JsonNode)new JsonObject { ["topic"] = n.Topic.Name(), ["text"] = n.Text })]);
            content["now"] = new JsonArray([.. now.Select(n => (JsonNode)new JsonObject { ["text"] = n.Text, ["until"] = n.Until.Iso() })]);
            // What they usually need from the user, so Delta can raise it before a meeting on another workspace's calendar.
            var needs = people?.Needs(name) ?? [];
            structure["needs"] = needs.Count;
            content["needs"] = new JsonArray([.. needs.Select(n => (JsonNode)new JsonObject
            {
                ["id"] = n.Id, ["need"] = n.Need, ["times"] = n.Times, ["last"] = n.Last.ToString("o"), ["before"] = n.Before,
                ["leadDays"] = n.LeadDays, ["everyDays"] = n.EveryDays,
            })]);
        }
        var named = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in contacts.OwnCards())  // not the directory Delta sent: that's other workspaces' people
        {
            var addresses = card.Emails.Select(tokens.Address).OfType<string>();
            var numbers = card.Phones.Select(tokens.Phone).OfType<string>();
            var structure = new JsonObject
            {
                ["tokens"] = new JsonArray(addresses.Concat(numbers).Distinct().Select(t => (JsonNode)t).ToArray()),
                ["source"] = "contacts",
                ["me"] = card.IsMe,
            };
            var content = new JsonObject
            {
                ["name"] = card.Name,
                ["nicknames"] = new JsonArray(card.Nicknames.Select(n => (JsonNode)n).ToArray()),
                ["emails"] = new JsonArray(card.Emails.Select(e => (JsonNode)e).ToArray()),
                ["phones"] = new JsonArray(card.Phones.Select(p => (JsonNode)p).ToArray()),
                ["birthday"] = card.BirthMonth is { } m && card.BirthDay is { } d ? $"{m:00}-{d:00}" : null,
                // What they are to the user, and the rest of their card (birthdays, gifts and reflection read them).
                ["relation"] = card.IsMe ? null : contacts.RelationOf(card),
                ["organization"] = card.Organization,
                ["city"] = card.City,
                ["notes"] = Quarantine.Clip(card.Notes, 600),
            };
            AddNotes(structure, content, card.Name);
            named.Add(card.Name);
            list.Add(shape.Make(ItemId.Of(owners.Self, Kind, card.ResourceName.Replace(':', '-')), structure, content));
        }
        // People this workspace knows only from what it read (no card): no tokens, so only the user can join them to someone.
        foreach (var (name, _, _, _, _) in people?.Everyone() ?? [])
        {
            if (named.Contains(name) || contacts.Resolve(name) is { } card && named.Contains(card.Name))  // a directory name still counts
            {
                continue;
            }
            var structure = new JsonObject { ["tokens"] = new JsonArray(), ["source"] = "notes", ["me"] = false };
            var content = new JsonObject { ["name"] = name, ["nicknames"] = new JsonArray(), ["emails"] = new JsonArray(), ["phones"] = new JsonArray() };
            AddNotes(structure, content, name);
            var id = "named-" + new string([.. name.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-')]);
            list.Add(shape.Make(ItemId.Of(owners.Self, Kind, id), structure, content));
        }
        return Rows.Done(list);
    }
}

/// <summary>
/// How this workspace is doing, for Delta's Today: its message bridge (each one's state, or "offline" when it has one it can't
/// reach), whether its background reading is paused for the day's budget, and which of its local models (Ollama) aren't
/// answering since when (<see cref="LocalModelWatch"/>). Structure only, so a Sealed workspace's goes too.
/// </summary>
public sealed class HealthProjector(Owners owners, Quarantine quarantine, ILogger<HealthProjector> log,
    Delta.Workspaces.Spoke.BridgeLink? bridge = null, LocalModelWatch? models = null) : IProjector
{
    public const string Local = "now";

    public string Kind => RecordKinds.Health;

    public async Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct)
    {
        // Today's use, in thousands of tokens (so the record changes a few times an hour, not on every call).
        var (used, budget) = quarantine.BackgroundToday;
        var structure = new JsonObject
        {
            ["kind"] = "health", ["overBudget"] = quarantine.OverBudget, ["kTokensToday"] = used / 1000, ["kBudget"] = budget / 1000,
        };
        if (bridge is not null)
        {
            try
            {
                var status = await bridge.StatusAsync(ct);
                structure["bridges"] = new JsonObject((status["bridges"] as JsonObject ?? [])
                    .Select(b => KeyValuePair.Create(b.Key, (JsonNode?)JsonValue.Create(Bridges.StateOf(b.Value).Name()))));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogDebug("The message bridge didn't answer: {Message}", ex.Message);
                structure["bridges"] = "offline";
            }
        }
        // Its local models that aren't answering (LocalModelWatch), and since when: Delta says which, on Today and in Settings.
        if (models?.Down() is { Count: > 0 } down)
        {
            structure["localModelsDown"] = new JsonArray([.. down.Select(d => (JsonNode)new JsonObject
            {
                ["url"] = d.Url, ["since"] = d.Since.ToUnixTimeMilliseconds(),
            })]);
        }
        return [new PictureRecord(ItemId.Of(owners.Self, Kind, Local), structure, null, Label.None, null)];
    }
}

/// <summary>
/// The habits this engine learned and trusts (what the daily review reads), by a hash of their key. Structure: the kind of
/// pattern, how sure, when it's next expected. Content: what it says.
/// </summary>
public sealed class PatternProjector(Owners owners, Patterns patterns, RecordShape shape) : IProjector
{
    /// <summary>A pattern's local id: from its key (patterns have no number).</summary>
    public static string LocalId(string key) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..16];

    /// <summary>The least confidence a habit needs to be read (as the review reads them).</summary>
    public const double Trusted = 0.5;

    public string Kind => RecordKinds.Pattern;

    public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<PictureRecord>?>(
        [.. patterns.All().Where(p => !p.Hidden && p.Confidence >= Trusted).Select(p => shape.Make(
            ItemId.Of(owners.Self, Kind, LocalId(p.Key)),
            new JsonObject
            {
                ["kind"] = p.Type.Name(), ["confidence"] = Math.Round(p.Confidence, 2), ["next"] = p.Next?.ToString("o"),
            },
            new JsonObject { ["text"] = p.Text }))]);
}

/// <summary>
/// Proactive actions staged or queued by this engine (<see cref="Actions"/>): plain in Open workspaces, sealed cards in
/// Sealed workspaces so 1-tap approval/undo/cancel commands route back to the owning workspace via <see cref="ItemCommand"/>.
/// </summary>
public sealed class ActionProjector(Owners owners, Actions actions, RecordShape shape) : IProjector
{
    public string Kind => RecordKinds.Action;

    public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct)
    {
        var cutoff = DateTimeOffset.Now.AddHours(-24);
        var items = actions.Recent(100)
            .Where(a => a.Status is ActionStatus.Staged or ActionStatus.PendingSend
                || (a.Status == ActionStatus.Executed && a.DecidedAt >= cutoff && !string.IsNullOrWhiteSpace(a.UndoPayloadJson)))
            .Select(a => shape.Make(
                ItemId.Of(owners.Self, Kind, a.Id),
                new JsonObject
                {
                    ["actionKind"] = a.ActionKind.Name(),
                    ["status"] = a.Status.Name(),
                    ["patternKey"] = a.PatternKey,
                    ["canUndo"] = a.Status == ActionStatus.Executed && !string.IsNullOrWhiteSpace(a.UndoPayloadJson),
                    ["executeAt"] = a.ExecuteAt?.ToString("o"),
                    ["created"] = a.Created.ToString("o"),
                },
                new JsonObject
                {
                    ["title"] = a.Title,
                    ["summary"] = a.Summary,
                    ["resultNote"] = a.ResultNote,
                }))
            .ToList();
        return Task.FromResult<IReadOnlyList<PictureRecord>?>(items);
    }
}

/// <summary>
/// Daily personal health &amp; readiness metrics projected from <see cref="HealthStore"/> so Delta's orchestrator sees
/// sleep, Body Battery, HRV, stress, and low-recovery flags when writing briefs or advising on load.
/// </summary>
public sealed class WellnessProjector(Owners owners, HealthStore health, RecordShape shape) : IProjector
{
    public string Kind => RecordKinds.Wellness;

    public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct)
    {
        var list = health.RecentDays(7).Select(d => shape.Make(
            ItemId.Of(owners.Self, Kind, d.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            new JsonObject
            {
                ["day"] = d.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["sleepMinutes"] = d.SleepMinutes,
                ["sleepScore"] = d.SleepScore,
                ["bodyBatteryNow"] = d.BodyBatteryNow,
                ["bodyBatteryHigh"] = d.BodyBatteryHigh,
                ["restingHr"] = d.RestingHr,
                ["hrvStatus"] = d.HrvStatus,
                ["avgStress"] = d.AvgStress,
                ["steps"] = d.Steps,
                ["lowReadiness"] = HealthStore.IsLowReadiness(d),
            },
            new JsonObject
            {
                ["readinessNote"] = HealthStore.ComputeReadinessNote(d),
            })).ToList();
        return Task.FromResult<IReadOnlyList<PictureRecord>?>(list);
    }
}

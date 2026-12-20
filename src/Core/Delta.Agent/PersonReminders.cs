using System.Globalization;
using System.Collections.Concurrent;

namespace Delta.Agent;

/// <summary>
/// "Next time I talk to Mom, ask about her trip." Stored as an open loop the user owes (source
/// <see cref="LoopSource.WhenTalking"/>, person = the contact), so it shows on the Loops screen and closes like any loop.
/// It surfaces the moment the user is in touch with that person on any channel: a text / RCS /
/// Messenger message either way (reconciled threads), an email from or to them, or a phone call
/// (the phone app reports it). At most once per reminder every 2 hours, and only for live
/// contact (never for history imports or catch-up). The text worker also checks whether the
/// conversation took care of it and closes it.
/// The notification is a nudge like any other (<see cref="Proactive.TryNudgeAsync"/>): quiet hours, the daily budget and
/// muting apply, and what wasn't sent comes up at the next contact. Things worth asking them go out in one once.
/// </summary>
public sealed class PersonReminders(Loops loops, Contacts contacts, IServiceProvider services, People people, ILogger<PersonReminders> log)
{
    // Proactive needs mail triage, which needs this: resolved when a nudge goes out.
    private Proactive Proactive => services.GetRequiredService<Proactive>();

    // One "Talking with" nudge at a time, so a burst of texts can't send it twice.
    private readonly SemaphoreSlim _nudging = new(1, 1);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _askShown = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// What's worth asking this person (from what's going on with them, <see cref="People"/>), not shown in the last two
    /// hours. Marks them shown when <paramref name="mark"/>.
    /// </summary>
    public List<string> Asks(string person, bool mark)
    {
        var now = DateTimeOffset.Now;
        var asks = people.AsksFor(Canonical(person)).Where(a => !_askShown.TryGetValue(a, out var at) || now - at > Cooldown).ToList();
        if (mark)
        {
            foreach (var a in asks)
            {
                _askShown[a] = now;
            }
        }
        return asks;
    }

    public const LoopSource Source = LoopSource.WhenTalking;
    private static readonly TimeSpan Cooldown = TimeSpan.FromHours(2);
    private static readonly TimeSpan Live = TimeSpan.FromMinutes(15);

    private readonly ConcurrentDictionary<long, DateTimeOffset> _lastShown = new();

    /// <summary>Saves a reminder for the next contact with this person. Returns the contact's name as stored.</summary>
    public (long? Id, string Person) Add(string who, string what)
    {
        var person = Canonical(who);
        var id = loops.Add(Loops.Mine, Source, "", person, null, what.Trim(), null, DateTimeOffset.Now, null,
            context: $"next time you talk to {person}");
        return (id, person);
    }

    /// <summary>
    /// Open reminders for this person (matched through contacts: "Mom", "Robin" and full names all work), from every
    /// workspace: this engine's own, and the other workspaces' from the picture (<see cref="IOtherLoops"/>, Delta's process).
    /// Without an engine Delta has none of its own, so they're all the workspaces'. A Sealed workspace's carry no person, so
    /// they never match.
    /// </summary>
    public List<Loop> PendingFor(string person)
    {
        var name = Canonical(person);
        return loops.Everywhere(services.GetService<IOtherLoops>(), Loops.Mine)
            .Where(l => l.Source == Source && l.Status == LoopStatus.Open && SamePerson(l.Person, name)).ToList();
    }

    /// <summary>
    /// The user is in touch with this person right now (message at <paramref name="when"/>). Returns the reminders to show.
    /// Without <paramref name="notify"/> (the phone's call screen shows them) they count as shown now; with it a "Talking
    /// with" nudge goes out in the background, and they count as shown only once it has.
    /// </summary>
    public List<Loop> Touch(string person, string channel, DateTimeOffset when, bool notify)
    {
        if (string.IsNullOrWhiteSpace(person) || DateTimeOffset.Now - when > Live)
        {
            return [];  // history, catch-up or an old email: not a conversation happening now
        }
        var due = Due(person);
        if (notify)
        {
            _ = NudgeAsync(person, channel);
            return due;
        }
        var now = DateTimeOffset.Now;
        foreach (var l in due)
        {
            _lastShown[l.Id] = now;
        }
        return due;
    }

    /// <summary>
    /// This engine's own reminders for this person not shown in the last two hours. Only its own: the buttons act on its loops
    /// by id, and each workspace nudges for the reminders it holds (another workspace's, from the picture, have no id here).
    /// </summary>
    private List<Loop> Due(string person)
    {
        var now = DateTimeOffset.Now;
        return [.. PendingFor(person).Where(l => l.Id > 0 && (!_lastShown.TryGetValue(l.Id, out var shown) || now - shown > Cooldown))];
    }

    /// <summary>
    /// The "Talking with" notification, when the user set reminders for this person that weren't shown lately: they asked
    /// for it, so it goes out whatever the budget or quiet hours say, with Asked it / Drop it. What's worth asking them
    /// (that no notification has carried yet) rides along; on its own it's on their page and Today, never pushed.
    /// </summary>
    private async Task NudgeAsync(string person, string channel)
    {
        await _nudging.WaitAsync();
        try
        {
            var due = Due(person);
            if (due.Count == 0)
            {
                return;
            }
            var asks = people.AsksToNotify(Canonical(person));
            var name = due[0].Person;
            var message = string.Join("\n", due.Select(l => "• " + l.What).Concat(asks.Select(a => "• Ask: " + a.Ask)));
            var subject = string.Join(",", due.Select(l => $"loop:{l.Id}"));
            await Proactive.NotifyAsync($"Talking with {name}", message, $"delta-person-{name.ToLowerInvariant()}", CancellationToken.None,
                subject: subject, actions: [new(Triage.Done, "Asked it", subject), new(Triage.Drop, "Drop it", subject)]);
            var now = DateTimeOffset.Now;
            foreach (var l in due)
            {
                _lastShown[l.Id] = now;
            }
            foreach (var (id, _) in asks)
            {
                people.MarkAskNotified(id);
            }
            log.LogInformation("In touch with {Person} ({Channel}): {Count} reminder(s), {Asks} thing(s) to ask.", name, channel, due.Count, asks.Count);
        }
        catch (Exception ex)
        {
            log.LogWarning("The \"Talking with\" nudge for {Person} failed: {Message}", person, ex.Message);
        }
        finally
        {
            _nudging.Release();
        }
    }

    /// <summary>Reminders as notification items: what, when it's due, and whether it's yours to do or theirs.</summary>
    public static List<NoticeItem> Items(IEnumerable<Loop> due) => due.Select(l => new NoticeItem(l.What, When: l.DatesText(),
        Category: l.Direction == Loops.Mine ? "owe" : "waiting")).ToList();

    /// <summary>The contact's full name if this resolves to one (by name, nickname or relationship), else the text.</summary>
    public string Canonical(string who)
    {
        who = who.Trim();
        if (Contacts.PhoneDigits(who).Length > 0 && contacts.ByPhone(who) is { } byPhone)
        {
            return byPhone.Name;
        }
        return contacts.Resolve(who) is { } match && Plausible(match.Name, who) ? match.Name : who;
    }

    private bool SamePerson(string a, string b) =>
        a.Equals(b, StringComparison.OrdinalIgnoreCase)
        || a.StartsWith(b + " ", StringComparison.OrdinalIgnoreCase)
        || b.StartsWith(a + " ", StringComparison.OrdinalIgnoreCase)
        || Canonical(a).Equals(Canonical(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>Guards against a fuzzy contact match that shares nothing with the name ("Unknown sender").</summary>
    private static bool Plausible(string contactName, string who)
    {
        var words = who.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var name = contactName.ToLowerInvariant();
        return words.Length == 0 || words.Any(w => name.Contains(w)) || words.Length <= 2;  // short words may be a relationship ("mom")
    }
}

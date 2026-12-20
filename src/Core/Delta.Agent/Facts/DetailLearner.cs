using System.Globalization;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>
/// What a workspace's engine learns about the user's details from what it reads (docs/data.md, "How each is learned"), proposed
/// as questions (<see cref="Suggestions.AddDetail"/>) that Delta asks (<see cref="DetailIntake"/>). Nothing here is kept: each
/// is only proposed, once, and the user's yes keeps it in Delta.
/// </summary>
/// <remarks>
/// <list type="table">
/// <item><term>Nicknames</term><description>the user's own contact card; a name two people they know greet them by in mail
/// sent to them alone ("Hi Jay,").</description></item>
/// <item><term>Email addresses</term><description>the From of mail they sent; the one address people they know write to them
/// at, alone, twice or more; their own contact card.</description></item>
/// <item><term>Shipping address</term><description>where two or more of their orders shipped (a PO box, also their mailing
/// address when Delta has none).</description></item>
/// <item><term>Post office</term><description>where USPS says a package waits to be picked up.</description></item>
/// <item><term>Carriers deliver to the box</term><description>a UPS or FedEx package to the box, delivered (yes) or sent
/// back (no).</description></item>
/// </list>
/// A card's due day is a fact its bank's emails state, not a guess about the user: it's kept as learned
/// (<see cref="CreditCards.LearnDueDays"/>), shown where it came from, and the user can change it.
/// </remarks>
public sealed class DetailLearner(DeltaOptions options, Suggestions suggestions, Contacts contacts, MailNotices notices, MonarchData monarch,
    CreditCards cards, ILogger<DetailLearner> log) : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromHours(1);

    /// <summary>How far back orders and mail are looked at.</summary>
    public const int Days = 365;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Engine)
        {
            return;  // Delta's process reads no mail or orders: its workspaces do, and propose what they learn
        }
        await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);  // after the first mail and packages are read
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                Learn(DateTimeOffset.Now);
                if (monarch.Ready && cards.LearnDueDays(notices.Recent(MailNotices.LookbackDays), monarch.Accounts(), DateTimeOffset.Now) is > 0 and var n)
                {
                    log.LogInformation("Learned {Count} cards' due days from their emails.", n);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning(ex, "Learning your details failed; trying again later.");
            }
            await Task.Delay(Every, stoppingToken);
        }
    }

    /// <summary>One look over what's been read. Returns how many questions were proposed.</summary>
    public int Learn(DateTimeOffset now)
    {
        var proposed = 0;
        void Propose(DetailKind kind, string? line, string why, SuggestionSource source, bool sure)
        {
            if (DetailProposal.FromLine(kind, line) is { } d
                && suggestions.AddDetail(d, why, source, sure ? SuggestionConfidence.High : SuggestionConfidence.Medium).Id is not null)
            {
                proposed++;
            }
        }
        var since = now.AddDays(-Days);
        using var db = EngineDb.Open(options);

        // Their own contact card: the names and addresses on it are theirs.
        foreach (var me in contacts.AllCards().Where(c => c.IsMe))
        {
            foreach (var nickname in me.Nicknames)
            {
                Propose(DetailKind.Nickname, nickname, "It's on your contact card.", SuggestionSource.Contacts, true);
            }
            foreach (var email in me.Emails)
            {
                Propose(DetailKind.Email, email.ToLowerInvariant(), "It's on your contact card.", SuggestionSource.Contacts, true);
            }
        }

        // Mail: what they sent from; where people they know write to them alone; what those people call them.
        foreach (var sent in db.SentMessages.AsNoTracking().Where(m => m.From != "" && m.Date >= since)
                     .GroupBy(m => m.From).Select(g => new { From = g.Key, Last = g.Max(m => m.Date) }).AsEnumerable())
        {
            Propose(DetailKind.Email, sent.From, $"You sent mail from it ({Day(sent.Last)}).", SuggestionSource.Mail, true);
        }
        var toThem = db.Emails.AsNoTracking().Where(e => e.Date >= since && (e.To != "" || e.Greeting != ""))
            .Select(e => new { e.To, e.Greeting, e.Person, e.Date }).AsEnumerable().ToList();
        foreach (var to in toThem.Where(e => e.To.Length > 0).GroupBy(e => e.To).Where(g => g.Count() >= 2))
        {
            Propose(DetailKind.Email, to.Key,
                $"{to.Count()} emails from people you know were sent to it alone (the latest {Day(to.Max(e => e.Date))}).", SuggestionSource.Mail, false);
        }
        foreach (var name in toThem.Where(e => e.Greeting.Length > 0).GroupBy(e => e.Greeting, StringComparer.OrdinalIgnoreCase))
        {
            var people = name.Select(e => e.Person).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (people.Count >= 2)
            {
                Propose(DetailKind.Nickname, name.First().Greeting,
                    $"{Names(people)} write \"Hi {name.First().Greeting}\" in mail to you.", SuggestionSource.Mail, false);
            }
        }

        // Orders: where they ship (twice or more), where one waits at the post office, who delivers to the box.
        var packages = db.Packages.AsNoTracking().Where(p => p.Created >= since).AsEnumerable().ToList();
        var you = options.You;
        // One place however each email writes it (one leaves out the ZIP code): asked as the fullest form of it.
        var places = new List<List<(StoredPackage Package, PostalAddress Address)>>();
        foreach (var x in packages.Select(p => (Package: p, Address: PostalAddress.Parse(p.ShipTo)?.AsBox(you.Box, you.PostOffice?.Address)))
                     .Where(x => x.Address is not null && YouStore.Problem(x.Address) is null))
        {
            if (places.FirstOrDefault(g => g.Any(y => y.Address.SamePlace(x.Address))) is { } place)
            {
                place.Add((x.Package, x.Address!));
            }
            else
            {
                places.Add([(x.Package, x.Address!)]);
            }
        }
        var shippedTo = places
            .Select(g => (Address: g.Select(x => x.Address).MaxBy(a => a.Parts), Orders: g.Select(x => x.Package.Key).Distinct().Count(),
                Last: g.Max(x => x.Package.Created), Stores: g.Select(x => x.Package.Store).Where(s => s.Length > 0).Distinct().Take(3).ToList()))
            .Where(g => g.Orders >= 2)
            .OrderByDescending(g => g.Orders).ThenByDescending(g => g.Last)
            .FirstOrDefault();
        if (shippedTo.Address is { } address)
        {
            var why = $"{shippedTo.Orders} orders shipped there{(shippedTo.Stores.Count > 0 ? $" ({string.Join(", ", shippedTo.Stores)})" : "")}, the latest {Day(shippedTo.Last)}.";
            Propose(DetailKind.Shipping, address.ToString(), why, SuggestionSource.Packages, false);
            if (address.Kind == AddressKind.PoBox && you.Mailing is null)
            {
                Propose(DetailKind.Mailing, address.ToString(), why, SuggestionSource.Packages, false);
            }
        }
        if (packages.Where(p => p.Carrier == PackageCarrier.Usps && p.PickupAt.Length > 0).OrderByDescending(p => p.Updated).FirstOrDefault() is { } held)
        {
            Propose(DetailKind.PostOffice, held.PickupAt,
                $"USPS said {(held.Store.Length > 0 ? $"your {held.Store} package" : "a package")} was waiting there ({Day(held.Updated)}).", SuggestionSource.Packages, false);
        }
        if (you.Box is not null
            && packages.Where(p => p.ToPoBox && p.Carrier is PackageCarrier.Ups or PackageCarrier.Fedex
                    && p.Status is PackageStatus.Delivered or PackageStatus.Returned)
                .OrderByDescending(p => p.StatusAt).FirstOrDefault() is { } boxed)
        {
            var carrier = Packages.CarrierName(boxed.Carrier);
            Propose(DetailKind.CarriersDeliver, boxed.Status == PackageStatus.Delivered ? "yes" : "no",
                boxed.Status == PackageStatus.Delivered
                    ? $"A {carrier} package to your PO box was delivered ({Day(boxed.StatusAt)})."
                    : $"A {carrier} package to your PO box was sent back ({Day(boxed.StatusAt)}).",
                SuggestionSource.Packages, false);
        }
        return proposed;
    }

    private static string Day(DateTimeOffset at) => at.ToString("MMM d", CultureInfo.InvariantCulture);

    private static string Names(List<string> people) => people.Count switch
    {
        2 => $"{people[0]} and {people[1]}",
        _ => $"{people[0]}, {people[1]} and {(people.Count == 3 ? people[2] : $"{people.Count - 2} others")}",
    };
}

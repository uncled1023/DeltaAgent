using Delta.Agent;
using Delta.Agent.Data;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>What a workspace's engine learns about the user's details (docs/data.md, "How each is learned"): proposed, never kept.</summary>
public sealed class DetailLearnerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-learn-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;
    private readonly Suggestions _suggestions;
    private readonly Contacts _contacts;
    private readonly DateTimeOffset _now = new(2026, 12, 18, 12, 0, 0, TimeSpan.FromHours(-7));

    public DetailLearnerTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions
        {
            DataDirectory = _dir, Engine = true, Compartment = "personal",
            You = new You { Name = "Jordan", FullName = "Jordan Ellis", Emails = ["jordan@example.com"] },
        };
        _suggestions = new Suggestions(_options, new ThreadStore(_options), new Feedback(_options, NullLogger<Feedback>.Instance), new Tuning(_options),
            new Routines(_options));
        _contacts = new Contacts(_options, NullLogger<Contacts>.Instance);
        // Learn() reads what the engine kept: the cards' due days are CreditCardsTests'.
        _learner = new DetailLearner(_options, _suggestions, _contacts, null!, null!, new CreditCards(_options), NullLogger<DetailLearner>.Instance);
    }

    private readonly DetailLearner _learner;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private DetailLearner Learner() => _learner;

    private List<(DetailKind Kind, string Line)> Asked() =>
        [.. _suggestions.Pending().Where(s => s.IsDetail).Select(s => (s.Detail!.Kind, s.Detail.Line())).OrderBy(x => x.Kind).ThenBy(x => x.Item2)];

    private void Mail(string person, string to, string greeting, int daysAgo)
    {
        using var db = EngineDb.Open(_options);
        db.Emails.Add(new StoredEmail
        {
            Account = "personal", Uid = db.Emails.Count() + 1, Date = _now.AddDays(-daysAgo), FromAddress = $"{person.ToLowerInvariant()}@example.org",
            FromName = person, Person = person, Known = true, To = to, Greeting = greeting, MessageId = Guid.NewGuid().ToString("N"),
        });
        db.SaveChanges();
    }

    private void Package(string key, PackageCarrier carrier, PackageStatus status, string shipTo = "", string pickupAt = "", bool toBox = false, string store = "")
    {
        using var db = EngineDb.Open(_options);
        db.Packages.Add(new StoredPackage
        {
            Key = key, Carrier = carrier, Status = status, ShipTo = shipTo, PickupAt = pickupAt, ToPoBox = toBox, Store = store,
            Created = _now.AddDays(-10), Updated = _now.AddDays(-2), StatusAt = _now.AddDays(-2),
        });
        db.SaveChanges();
    }

    [Theory]
    [InlineData("Hi Jay,\nHope you're well.", "Jay")]
    [InlineData("Hey Jay! Quick one about Saturday.", "Jay")]
    [InlineData("Dear Jordan", "Jordan")]
    [InlineData("Jay,\n\nThe minutes are attached.", "Jay")]
    [InlineData("\n\n  Good morning Jay,", "Jay")]
    [InlineData("Hi all,", "")]
    [InlineData("Hi there!", "")]
    [InlineData("Thanks!", "")]
    [InlineData("Hi Jay and Robin,", "")]
    [InlineData("The minutes are attached.", "")]
    public void AnEmailsGreetingIsTheNameItCallsItsReader(string body, string name) => Assert.Equal(name, MailTriage.Greeting(body));

    [Fact]
    public void MailTheyKnowAddressesThemProposesTheirOtherAddressesAndNicknames()
    {
        using (var db = EngineDb.Open(_options))
        {
            db.SentMessages.Add(new SentMessage { Account = "work", MessageId = "s1", Date = _now.AddDays(-3), From = "j.ellis@corp.example" });
            db.SentMessages.Add(new SentMessage { Account = "personal", MessageId = "s2", Date = _now.AddDays(-3), From = "jordan@example.com" });  // known
            db.SaveChanges();
        }
        Mail("Robin", "jay@example.net", "Jay", 5);
        Mail("Pat", "jay@example.net", "Jay", 4);
        Mail("Sam", "old@example.net", "Jordan", 3);  // one email to it: not enough; and the name is known

        Assert.Equal(3, Learner().Learn(_now));

        Assert.Equal([(DetailKind.Nickname, "Jay"), (DetailKind.Email, "j.ellis@corp.example"), (DetailKind.Email, "jay@example.net")], Asked());
        Assert.Contains(_suggestions.Pending(), s => s.Why == "Pat and Robin write \"Hi Jay\" in mail to you." || s.Why == "Robin and Pat write \"Hi Jay\" in mail to you.");
        Assert.Equal(0, Learner().Learn(_now));  // asked once
    }

    [Fact]
    public void AGreetingFromOnePersonAloneIsNotEnough()
    {
        Mail("Robin", "", "Jay", 5);
        Mail("Robin", "", "Jay", 4);

        Assert.Equal(0, Learner().Learn(_now));
    }

    [Fact]
    public void OrdersProposeWhereTheyShipThePostOfficeAndWhetherCarriersDeliverToTheBox()
    {
        Package("a", PackageCarrier.Usps, PackageStatus.Delivered, shipTo: "PO Box 118, Ridgeview, CO 80000", store: "Chewy");
        Package("b", PackageCarrier.Usps, PackageStatus.Delivered, shipTo: "P.O. Box 0118, Ridgeview", store: "Etsy");  // the same box, less of it
        Package("c", PackageCarrier.Usps, PackageStatus.Delivered, shipTo: "22 Pine Rd, Ridgeview, CO 80000");  // once: a gift, maybe
        Package("d", PackageCarrier.Usps, PackageStatus.Held, pickupAt: "Ridgeview Post Office, 410 Maple Dr, Ridgeview, CO 80000");

        Learner().Learn(_now);

        Assert.Equal([(DetailKind.Mailing, "PO Box 118, Ridgeview, CO 80000"), (DetailKind.Shipping, "PO Box 118, Ridgeview, CO 80000"),
            (DetailKind.PostOffice, "Ridgeview Post Office, 410 Maple Dr, Ridgeview, CO 80000")], Asked());
        Assert.Contains(_suggestions.Pending(), s => s.Why.StartsWith("2 orders shipped there (Chewy, Etsy)", StringComparison.Ordinal));

        // With a box, a UPS package delivered to it says carriers deliver there; with no box there's nothing to say it of.
        Package("e", PackageCarrier.Ups, PackageStatus.Delivered, toBox: true);
        Assert.Equal(0, Learner().Learn(_now));
        _options.You = _options.You with { Mailing = PostalAddress.Parse("PO Box 118, Ridgeview, CO 80000") };
        Assert.Equal(1, Learner().Learn(_now));
        Assert.Contains((DetailKind.CarriersDeliver, "yes"), Asked());
    }

    [Fact]
    public void TheirOwnContactCardProposesItsNicknamesAndAddresses()
    {
        _contacts.Upload([
            new UploadedContact("1", "Jordan Ellis", ["Jay"], null, null, ["Jordan@Example.com", "jay@example.net"], null, null, null, null, IsMe: true),
            new UploadedContact("2", "Robin Ellis", ["Rob"], null, null, ["robin@example.net"], null, null, null, null, IsMe: false),
        ]);

        Learner().Learn(_now);

        Assert.Equal([(DetailKind.Nickname, "Jay"), (DetailKind.Email, "jay@example.net")], Asked());
    }
}

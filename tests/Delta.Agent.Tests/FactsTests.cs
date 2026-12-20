using Delta.Agent;
using Delta.Agent.Data;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>Typed facts (docs/data.md, "Facts: typed models"): who the user is, their addresses and post office.</summary>
public sealed class FactsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-facts-" + Guid.NewGuid().ToString("N"));

    public FactsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
            // a pooled connection still closing; the temp folder is cleaned later
        }
    }

    private DeltaOptions Delta => new() { DataDirectory = _dir, Engine = false };

    [Theory]
    [InlineData("PO Box 118, Ridgeview, CO 80000", AddressKind.PoBox, "", "", "118", "Ridgeview", "CO", "80000")]
    [InlineData("P.O. Box 118", AddressKind.PoBox, "", "", "118", "", "", "")]
    [InlineData("118", AddressKind.PoBox, "", "", "118", "", "", "")]
    [InlineData("410 Maple Dr #118, Ridgeview, CO 80000", AddressKind.Street, "410 Maple Dr", "#118", "118", "Ridgeview", "CO", "80000")]
    [InlineData("1200 Main St Apt 2, Ridgeview", AddressKind.Street, "1200 Main St", "Apt 2", "", "Ridgeview", "", "")]
    [InlineData("100 Main St, Ridgeview, CO 80000-1234, USA", AddressKind.Street, "100 Main St", "", "", "Ridgeview", "CO", "80000-1234")]
    [InlineData("100 Main St, Ridgeview, co 80000", AddressKind.Street, "100 Main St", "", "", "Ridgeview", "CO", "80000")]
    public void AnAddressOnOneLineIsReadIntoItsParts(string line, AddressKind kind, string street, string unit, string box, string city, string state, string zip)
    {
        var a = PostalAddress.Parse(line)!;

        Assert.Equal((kind, street, unit, box, city, state, zip), (a.Kind, a.Street, a.Unit, a.Box, a.City, a.State, a.Zip));
        Assert.Equal(a, PostalAddress.Parse(a.ToString()));  // and written back as one line that reads the same
    }

    [Theory]
    [InlineData("410 Maple Dr #118, Ridgeview, CO 80000", "410 Maple Drive # 118, Ridgeview", true)]
    [InlineData("PO Box 118, Ridgeview, CO 80000", "P.O. Box 0118", true)]
    [InlineData("22 Pine Rd, Ridgeview, CO 80000", "22 Pine Road, Ridgeview, CO 80000-1234", true)]
    [InlineData("22 Pine Rd, Ridgeview, CO 80000", "22 Pine Rd, Lakeside, CO 80000", false)]  // another town
    [InlineData("22 Pine Rd, Ridgeview, CO 80000", "24 Pine Rd, Ridgeview, CO 80000", false)]
    [InlineData("410 Maple Dr #118, Ridgeview", "410 Maple Dr #119, Ridgeview", false)]
    [InlineData("PO Box 118, Ridgeview", "410 Maple Dr #118, Ridgeview", false)]  // the box, but not as its street address
    public void AnAddressIsTheSamePlaceHoweverMuchOfItIsWritten(string a, string b, bool same) =>
        Assert.Equal(same, PostalAddress.Parse(a)!.SamePlace(PostalAddress.Parse(b)));

    [Fact]
    public void ABoxNumberAfterThePostOfficesStreetIsTheBoxStreetAddressed()
    {
        var office = PostalAddress.Parse("410 Maple Drive, Ridgeview, CO 80000");
        var box = PostalAddress.Parse("PO Box 118, Ridgeview, CO 80000");

        Assert.Equal(AddressKind.StreetAddressedBox, PostalAddress.Parse("410 Maple Dr #118, Ridgeview, CO 80000")!.AsBox(null, office).Kind);
        // The box's own number in its town, whatever street the post office gives for it.
        Assert.Equal(AddressKind.StreetAddressedBox, PostalAddress.Parse("22 Pine Rd #0118, Ridgeview, CO 80000")!.AsBox(box, office).Kind);
        Assert.Equal(AddressKind.Street, PostalAddress.Parse("22 Pine Rd #118, Lakeside, CO 80001")!.AsBox(box, office).Kind);  // another town
        Assert.Equal(AddressKind.Street, PostalAddress.Parse("1200 Main St #4, Ridgeview")!.AsBox(box, office).Kind);  // another number
        Assert.Equal(AddressKind.Street, PostalAddress.Parse("410 Maple Dr, Ridgeview")!.AsBox(box, office).Kind);  // no box number
        Assert.Null(PostalAddress.Parse("  "));
    }

    private static IConfiguration Setup(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(kv => $"Delta:{kv.Key}", kv => kv.Value)).Build().GetSection("Delta");

    [Fact]
    public void WhatSetupSaidAboutTheUserIsKeptOnceThenSetupIsIgnored()
    {
        var setup = Setup(new()
        {
            ["UserName"] = "Jordan", ["UserFullName"] = "Jordan Ellis", ["UserAliases:0"] = "Jay", ["TimeZone"] = "America/Denver",
            ["MailAccounts:0:Name"] = "personal", ["MailAccounts:0:Address"] = "Jordan@Example.com", ["OwnAddresses:0"] = "jordan@hillsidegardens.example",
            ["PostOffice"] = "Ridgeview Post Office", ["PostOfficeAddress"] = "410 Maple Dr, Ridgeview, CO 80000", ["PoBox"] = "PO Box 118",
            ["ShippingAddress"] = "410 Maple Dr #118, Ridgeview, CO 80000", ["PoBoxAcceptsCarriers"] = "true",
        });

        var you = YouStore.Ready(Delta, setup);

        Assert.Equal(("Jordan", "Jordan Ellis", "America/Denver"), (you.Name, you.FullName, you.TimeZone));
        Assert.Equal(["Jay"], you.Nicknames);
        Assert.Equal(["jordan@example.com", "jordan@hillsidegardens.example"], you.Emails);
        // The box takes the post office's city; packages go to it street-addressed, which UPS and FedEx deliver to.
        Assert.Equal("PO Box 118, Ridgeview, CO 80000", you.Mailing?.ToString());
        Assert.Equal((AddressKind.StreetAddressedBox, "118"), (you.Shipping!.Kind, you.Shipping.Box));
        Assert.Equal(("Ridgeview Post Office", "410 Maple Dr, Ridgeview, CO 80000"), (you.PostOfficeName, you.PostOffice?.Address?.ToString()));
        Assert.True(you.CarriersDeliverToBox);
        using (var db = DeltaDb.Open(Delta))
        {
            var row = db.You.Single();
            Assert.Equal(("setup", true), (row.Source, row.Confirmed));
            Assert.Equal(["Name", "FullName", "Nicknames", "TimeZone", "Mailing", "Shipping"], row.YourFields);
            Assert.All(db.Addresses, a => Assert.Equal("setup", a.Source));
        }

        // From then on, it's what Delta knows: setup's keys aren't read again.
        var again = YouStore.Ready(Delta, Setup(new() { ["UserName"] = "Someone else" }));
        Assert.Equal("Jordan", again.Name);
    }

    [Fact]
    public void WithNothingInSetupTheUserIsNotKnownYet()
    {
        var you = YouStore.Ready(Delta, Setup([]));

        Assert.Equal((You.Unnamed, DeltaOptions.MachineTimeZone()), (you.Name, you.TimeZone));
        Assert.Null(you.Box);
        using var db = DeltaDb.Open(Delta);
        Assert.Empty(db.You.Single().YourFields);
    }

    [Fact]
    public void WhatTheUserSetsIsTheirsConfirmedAndReadAgainAtOnce()
    {
        var options = Delta;
        YouStore.Ready(options, Setup(new() { ["UserName"] = "Jordan", ["TimeZone"] = "America/Denver" }));
        var store = new YouStore(options);

        Assert.Null(store.SetNames(" Jordan ", "Jordan Ellis", ["Jay", "jay", " "], "America/Chicago", DateTimeOffset.UtcNow));

        // This process sees it at once (and so does every workspace's next context, which is built from it).
        Assert.Equal(("Jordan Ellis", "America/Chicago"), (options.You.FullName, options.You.TimeZone));
        Assert.Equal(["Jay"], options.You.Nicknames);
        var src = store.Sources()["you"];
        Assert.Equal(("you", true), (src.Source, src.Confirmed));
        Assert.Equal(["Name", "TimeZone", "FullName", "Nicknames"], src.YourFields);

        Assert.NotNull(store.SetNames("", "", [], "", DateTimeOffset.UtcNow));  // no name
        Assert.NotNull(store.SetNames("Jordan", "", [], "Mars/Olympus", DateTimeOffset.UtcNow));  // no such zone
        Assert.Equal("America/Chicago", store.Load().TimeZone);
    }

    [Fact]
    public void AnAddressInTwoRolesIsOneRowUntilOneOfThemChanges()
    {
        var options = Delta;
        YouStore.Ready(options, Setup([]));
        var store = new YouStore(options);
        var box = PostalAddress.Parse("PO Box 118, Ridgeview, CO 80000")!;

        Assert.Null(store.SetAddress("mailing", box, DateTimeOffset.UtcNow));
        Assert.Null(store.SetAddress("home", box, DateTimeOffset.UtcNow));
        using (var db = DeltaDb.Open(options))
        {
            Assert.Single(db.Addresses);
        }

        // Home changes: it gets its own row, and the box stays the mailing address.
        Assert.Null(store.SetAddress("home", PostalAddress.Parse("22 Pine Rd, Ridgeview, CO 80000"), DateTimeOffset.UtcNow));
        var you = store.Load();
        Assert.Equal(("PO Box 118, Ridgeview, CO 80000", "22 Pine Rd, Ridgeview, CO 80000"), (you.Mailing?.ToString(), you.Home?.ToString()));
        Assert.Equal(you.Mailing, you.Box);
        Assert.Equal(["Home", "Mailing"], new HashSet<string>(store.Sources()["you"].YourFields).Order());
        Assert.Equal("setup", store.Sources()["you"].Source);  // an address set doesn't say the names were

        // Cleared: the address nothing uses is gone.
        Assert.Null(store.SetAddress("home", null, DateTimeOffset.UtcNow));
        using (var db = DeltaDb.Open(options))
        {
            Assert.Equal(box, db.Addresses.Single().Address);
        }

        Assert.NotNull(store.SetAddress("work", box, DateTimeOffset.UtcNow));
        Assert.NotNull(store.SetAddress("mailing", new PostalAddress { Kind = AddressKind.PoBox, City = "Ridgeview" }, DateTimeOffset.UtcNow));  // no number
        Assert.NotNull(store.SetAddress("home", new PostalAddress { Street = "22 Pine Rd" }, DateTimeOffset.UtcNow));  // no town or ZIP
    }

    [Fact]
    public void ThePostOfficeIsTheBoxesAndSaysWhetherCarriersDeliverToIt()
    {
        var options = Delta;
        var store = new YouStore(options);
        store.SetAddress("mailing", PostalAddress.Parse("PO Box 118, Ridgeview, CO 80000"), DateTimeOffset.UtcNow);

        Assert.Null(store.SetPostOffice("Ridgeview Post Office", PostalAddress.Parse("410 Maple Dr, Ridgeview, CO 80000"), true, DateTimeOffset.UtcNow));

        var you = store.Load();
        Assert.Equal(("Ridgeview Post Office", "410 Maple Dr, Ridgeview, CO 80000"), (you.PostOfficeName, you.PostOffice?.Address?.ToString()));
        Assert.True(you.CarriersDeliverToBox);

        Assert.Null(store.SetPostOffice("Ridgeview Post Office", null, false, DateTimeOffset.UtcNow));
        you = store.Load();
        Assert.Null(you.PostOffice?.Address);
        Assert.False(you.CarriersDeliverToBox);
        using var db = DeltaDb.Open(options);
        Assert.Single(db.Addresses);  // the post office's old address went with it
    }

    [Fact]
    public void EmailAddressesAreAddedLowercasedAndRemoved()
    {
        var options = Delta;
        var store = new YouStore(options);

        Assert.Null(store.AddEmail(" Jordan@Example.com ", DateTimeOffset.UtcNow));
        Assert.Null(store.AddEmail("jordan@example.com", DateTimeOffset.UtcNow));
        Assert.NotNull(store.AddEmail("not an address", DateTimeOffset.UtcNow));
        Assert.Equal(["jordan@example.com"], options.You.Emails);

        Assert.True(store.RemoveEmail("JORDAN@example.com"));
        Assert.False(store.RemoveEmail("jordan@example.com"));
        Assert.Empty(store.Load().Emails);
    }

    [Fact]
    public void TheCardsAndTheModelReadTheSameShape()
    {
        var you = new You
        {
            Name = "Jordan", Mailing = PostalAddress.Parse("PO Box 118, Ridgeview, CO 80000"),
            Shipping = PostalAddress.Parse("410 Maple Dr #118, Ridgeview, CO 80000")! with { Kind = AddressKind.StreetAddressedBox },
        };

        var json = you.ToJson();

        Assert.Equal("poBox", (string?)json["mailing"]!["kind"]);
        Assert.Equal("streetAddressedBox", (string?)json["shipping"]!["kind"]);
        Assert.True(you.Same(You.From(json)));
        // What the website sends back is read the same way.
        var sent = System.Text.Json.JsonSerializer.Deserialize<PostalAddress>(
            """{"kind":"poBox","box":"118","city":"Ridgeview","state":"CO","zip":"80000","country":"US"}""", System.Text.Json.JsonSerializerOptions.Web);
        Assert.Equal(you.Mailing, sent);
    }

    [Fact]
    public void WithNoNameTheSettingsCheckSuggestsTellingDelta()
    {
        static SettingsCheck.Facts Facts(bool known) => new(true, true, true, false, "personal", [], [], NameKnown: known);

        Assert.Contains(SettingsCheck.Find(Facts(false)), f => f.Page == "you" && f.Severity == SettingsCheck.Suggest);
        Assert.DoesNotContain(SettingsCheck.Find(Facts(true)), f => f.Page == "you");
    }

    private Suggestions Asking(DeltaOptions options, YouStore? you) =>
        new(options, new ThreadStore(options), new Feedback(options, Microsoft.Extensions.Logging.Abstractions.NullLogger<Feedback>.Instance),
            new Tuning(options), new Routines(options), you);

    private static DetailProposal Mailing(string line) => DetailProposal.FromLine(DetailKind.Mailing, line)!;

    [Fact]
    public void ADetailIsAskedOnceAndKeptOnlyOnYes()
    {
        var options = Delta;
        var store = new YouStore(options);
        var asking = Asking(options, store);

        var (id, error) = asking.AddDetail(Mailing("PO Box 118, Ridgeview, CO 80000"), "You said so", SuggestionSource.Chat, SuggestionConfidence.High);

        Assert.Null(error);
        Assert.Null(store.Load().Mailing);  // asked, not kept
        Assert.Equal("Is PO Box 118, Ridgeview, CO 80000 your mailing address?", asking.Get(id!.Value)!.Text);
        Assert.Null(asking.AddDetail(Mailing("PO Box 118, Ridgeview, CO 80000"), "again", SuggestionSource.Chat, SuggestionConfidence.High).Id);  // once

        Assert.Equal((true, "PO Box 118, Ridgeview, CO 80000", (string?)null), asking.Decide(id.Value, true, null, null, "web"));

        Assert.Equal("PO Box 118, Ridgeview, CO 80000", store.Load().Mailing?.ToString());
        var src = store.Sources()["mailing"];
        Assert.Equal(($"suggested:{id}", true), (src.Source, src.Confirmed));
        Assert.Empty(src.YourFields);  // confirmed, but not set by hand: what Delta learns later may still ask to change it
        Assert.DoesNotContain("Mailing", store.Sources()["you"].YourFields);

        // Turned down: never asked again.
        var (other, _) = asking.AddDetail(Mailing("PO Box 9, Ridgeview, CO 80000"), "", SuggestionSource.Chat, SuggestionConfidence.Medium);
        asking.Decide(other!.Value, false, null, null, "web");
        Assert.Null(asking.AddDetail(Mailing("PO Box 9, Ridgeview, CO 80000"), "", SuggestionSource.Chat, SuggestionConfidence.Medium).Id);
        Assert.Equal("PO Box 118, Ridgeview, CO 80000", store.Load().Mailing?.ToString());
    }

    [Fact]
    public void WhatTheUserSetOrDeltaKnowsIsNeverAsked()
    {
        var options = Delta;
        var store = new YouStore(options);
        var asking = Asking(options, store);
        store.SetNames("Jordan", "", ["Jay"], "", DateTimeOffset.UtcNow);
        store.SetAddress("mailing", PostalAddress.Parse("PO Box 118, Ridgeview, CO 80000"), DateTimeOffset.UtcNow);
        store.AddEmail("jordan@example.com", DateTimeOffset.UtcNow);

        DetailProposal[] known =
        [
            Mailing("PO Box 9, Ridgeview, CO 80000"),  // set by hand: learning leaves it alone
            DetailProposal.FromLine(DetailKind.Nickname, "jay")!,
            DetailProposal.FromLine(DetailKind.Email, "Jordan@Example.com")!,
        ];
        Assert.All(known, d => Assert.Equal((null, null), asking.AddDetail(d, "", SuggestionSource.Chat, SuggestionConfidence.High)));
        Assert.Empty(asking.Pending());

        // With no PO box there's nothing to say carriers deliver to; with one, it's asked.
        var carriers = DetailProposal.FromLine(DetailKind.CarriersDeliver, "yes")!;
        var none = new DeltaOptions { DataDirectory = Directory.CreateDirectory(Path.Combine(_dir, "none")).FullName, Engine = false };
        Assert.Equal((null, null), Asking(none, new YouStore(none)).AddDetail(carriers, "", SuggestionSource.Chat, SuggestionConfidence.High));
        var (id, _) = asking.AddDetail(carriers, "A UPS package was delivered to the box", SuggestionSource.Chat, SuggestionConfidence.Medium);
        asking.Decide(id!.Value, true, null, null, "web");
        Assert.True(store.Load().CarriersDeliverToBox);
    }

    [Fact]
    public void AnAnswerChangedBeforeKeepingIsTheUsersAndCheckedAgainstItsType()
    {
        var options = Delta;
        var store = new YouStore(options);
        var asking = Asking(options, store);
        var (id, _) = asking.AddDetail(DetailProposal.FromLine(DetailKind.Home, "22 Pine Rd, Ridgeview, CO 80000")!, "", SuggestionSource.Chat, SuggestionConfidence.High);

        Assert.Equal((true, (string?)null, "That isn't a home Delta can keep."), asking.Decide(id!.Value, true, "somewhere", null, "web"));
        Assert.Single(asking.Pending());  // still waiting

        var (found, kept, error) = asking.Decide(id.Value, true, "24 Pine Rd, Ridgeview, CO 80000", null, "web");

        Assert.Equal((true, "24 Pine Rd, Ridgeview, CO 80000", (string?)null), (found, kept, error));
        Assert.Equal("24 Pine Rd, Ridgeview, CO 80000", store.Load().Home?.ToString());
        Assert.Equal("you", store.Sources()["home"].Source);  // changed by the user: theirs
        Assert.Contains("Home", store.Sources()["you"].YourFields);
        Assert.Equal(SuggestionStatus.Edited, asking.Get(id.Value)!.Status);

        // A typed answer from the cards: the same.
        var (nick, _) = asking.AddDetail(DetailProposal.FromLine(DetailKind.Nickname, "J")!, "", SuggestionSource.Chat, SuggestionConfidence.High);
        asking.Decide(nick!.Value, true, null, new DetailProposal(DetailKind.Nickname, "Jay"), "web");
        Assert.Equal(["Jay"], store.Load().Nicknames);
    }

    [Theory]
    [InlineData(DetailKind.Email, "not an address")]
    [InlineData(DetailKind.Nickname, "")]
    [InlineData(DetailKind.Mailing, "")]
    [InlineData(DetailKind.CarriersDeliver, "maybe")]
    public void AProposalThatIsntItsTypeIsNeverAsked(DetailKind kind, string line) => Assert.Null(DetailProposal.FromLine(kind, line));

    [Fact]
    public void AnEngineProposesFromWhatItWasSentAndOnlyRecordsTheAnswer()
    {
        var engine = new DeltaOptions
        {
            DataDirectory = _dir, Engine = true,
            You = new You { Name = "Jordan", Nicknames = ["Jay"], Mailing = PostalAddress.Parse("PO Box 118, Ridgeview, CO 80000") },
        };
        var asking = Asking(engine, null);

        Assert.Null(asking.AddDetail(Mailing("PO Box 118, Ridgeview, CO 80000"), "", SuggestionSource.Packages, SuggestionConfidence.High).Id);  // known
        Assert.Null(asking.AddDetail(DetailProposal.FromLine(DetailKind.Nickname, "jay")!, "", SuggestionSource.Mail, SuggestionConfidence.High).Id);
        var (id, error) = asking.AddDetail(DetailProposal.FromLine(DetailKind.Nickname, "J")!, "", SuggestionSource.Mail, SuggestionConfidence.High);

        Assert.Null(error);
        Assert.Equal((true, "J", (string?)null), asking.Decide(id!.Value, true, null, null, "delta"));  // Delta kept it; here it's recorded
        Assert.Equal(SuggestionStatus.Kept, asking.Get(id.Value)!.Status);
        Assert.Null(asking.AddDetail(DetailProposal.FromLine(DetailKind.Nickname, "J")!, "", SuggestionSource.Mail, SuggestionConfidence.High).Id);  // answered
    }
}

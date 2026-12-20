using Xunit;
using Delta.Agent;
using Delta.Agent.Data;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Delta.Agent.Tests;

/// <summary>Who's read, what's kept about people, and where it's used (asks, gift ideas, chat context).</summary>
public sealed class PeopleTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-people-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;
    private readonly Contacts _contacts;
    private readonly People _people;

    public PeopleTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions { DataDirectory = _dir, You = new You { Name = "Jordan" } };
        _contacts = new Contacts(_options, NullLogger<Contacts>.Instance);
        _contacts.Upload([
            new UploadedContact("1", "Jordan Ellis", null, null, [new UploadedRelation("Robin Ellis", "spouse")], null, null, null, null, null, true),
            new UploadedContact("2", "Robin Ellis", ["Robin"], null, null, null, ["+15550001111"], null, null, null, false),
            new UploadedContact("3", "Felix Walsh", null, null, null, null, null, null, null, null, false),
        ]);
        _people = new People(_options, _contacts, null!, new Patterns(_options, new Activity(_options)),
            new Loops(_options, NullLogger<Loops>.Instance), NullLogger<People>.Instance);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    private void Text(string conversation, bool fromMe, string body, int hoursAgo, bool group = false)
    {
        using var db = EngineDb.Open(_options);
        var at = DateTimeOffset.Now.AddHours(-hoursAgo);
        db.Texts.Add(new StoredText
        {
            App = "sms", Conversation = conversation, IsGroup = group, Sender = conversation, FromMe = fromMe, Body = body, Time = at,
            Kind = TextKind.Text, Hash = Guid.NewGuid().ToString("N"), Processed = true, Received = at, ThreadKey = $"p:{conversation.ToLowerInvariant()}",
        });
        db.SaveChanges();
    }

    [Fact]
    public void OnlyPeopleAreRead()
    {
        for (var i = 0; i < 4; i++)
        {
            Text("Robin Ellis", i % 2 == 0, $"message {i}", 10 - i);
            Text("Device pairing", false, $"Your code is 12345{i}", 10 - i);      // a service: never answered, not a contact
            Text("Family", i % 2 == 0, $"group {i}", 10 - i, group: true);    // groups aren't one person
        }
        Text("Felix Walsh", false, "Flight's booked", 3);
        Text("Felix Walsh", false, "Landing at 6", 2);
        Text("Felix Walsh", false, "Can you pick me up?", 1);       // a contact: counts even before a reply
        Text("Sam", false, "hey", 1);                                      // too few

        Assert.Equal(["Robin Ellis", "Felix Walsh"], _people.NewExchanges().Select(e => e.Person));
    }

    [Fact]
    public void FactsAboutSomeoneElseWaitForTheUsersOk()
    {
        var told = _people.AddFact("Robin", "Robin is allergic to peanuts.");
        Assert.Equal(("Robin Ellis", PersonNoteStatus.Kept), (told.Person, told.Status));

        var profile = _people.Profile("Robin");
        Assert.Equal(["Robin is allergic to peanuts."], profile.Facts.Select(f => f.Text));
        Assert.Contains("Known: Robin is allergic to peanuts.", _people.Describe("Robin Ellis"));

        Assert.True(_people.Remove(told.Id));
        Assert.Empty(_people.Profile("Robin").Facts);
        Assert.Equal("", _people.Describe("Robin Ellis"));
        Assert.False(_people.Decide(told.Id, true, null));  // nothing pending by that id
    }

    [Fact]
    public void EveryoneListsWhoDeltaKnowsSomethingAbout()
    {
        _people.AddFact("Felix Walsh", "Felix works on databases.");
        _people.AddFact("Robin", "Robin likes The Paper Lanterns.");

        Assert.Equal(["Robin Ellis", "Felix Walsh"], _people.Everyone().Select(p => p.Person));
        Assert.Equal(1, _people.Everyone().Single(p => p.Person == "Felix Walsh").Facts);
    }

    [Fact]
    public void HowItWentIsOnlyAskedOnceItHappened()
    {
        var today = DateTimeOffset.Now;
        string Ymd(int d) => Day(d).Iso();
        DateOnly Day(int d) => DateOnly.FromDateTime(today.Date).AddDays(d);

        Assert.True(_people.ProposeNow("Robin", "Robin has the garden show on Friday.", "How did the garden show go?", Ymd(3), "", today, "capture:1"));
        Assert.True(_people.ProposeNow("Robin", "Robin's car is in the shop.", "Is the car back yet?", "", "", today, "capture:1"));
        Assert.True(_people.ProposeNow("Robin", "Robin's book club met yesterday.", "How did book club go?", Ymd(-1), "", today.AddDays(-2), "capture:2"));

        Assert.Equal(["How did book club go?", "Is the car back yet?"], _people.AsksFor("Robin"));
        var show = _people.Profile("Robin").Now.Single(n => n.Text.Contains("garden show"));
        Assert.Equal(((DateOnly?)Day(3), (DateOnly?)Day(17)), (show.Happens, show.Until));  // kept two weeks past it, to ask how it went
        Assert.Contains("hasn't happened yet", _people.Describe("Robin"));
        Assert.DoesNotContain("worth asking: How did the garden show go?", _people.Describe("Robin"));
        Assert.True(People.Askable(show, Day(4)));
        Assert.False(People.Askable(show, Day(3)));
        Assert.False(People.Askable(show with { Happens = null, Version = 1 }, Day(4)));  // older rules: held back until read again
    }

    [Fact]
    public void AComingEventIsKeptUntilAfterItHappens()
    {
        var day = new DateOnly(2026, 12, 2);
        Assert.Equal(((DateOnly?)new DateOnly(2026, 12, 20), new DateOnly(2026, 12, 27)), People.Window("2026-12-20", "2026-12-20", day, day));  // until moved past it
        Assert.Equal(((DateOnly?)null, new DateOnly(2026, 12, 16)), People.Window("2026-11-30", "", day, day));                                 // already past: no day
        Assert.Equal(((DateOnly?)null, new DateOnly(2026, 12, 10)), People.Window("", "2026-12-10", day, day));
        Assert.Null(People.Window("", "", day.AddDays(-30), day));                                         // long over
    }

    [Fact]
    public void ABirthdayComesWithGiftIdeasFromWhatTheyMentioned()
    {
        var found = Watchtower.Birthdays([("Paige Ellis", "sister", DateTime.Today.AddDays(5), 5)], "", DateTimeOffset.Now,
            wants: name => name == "Paige Ellis" ? ["Paige wants a red serving dish."] : []);

        Assert.Contains("Gift ideas from what Paige mentioned: Paige wants a red serving dish.", Assert.Single(found).Detail);
    }
}

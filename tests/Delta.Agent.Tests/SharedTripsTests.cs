using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Delta.Agent.Picture;
using Delta.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// Someone's own trips and plans shared at home: each of the others sees what they were given and no more, whoever is going
/// too has it among their own trips, it follows the original, and a change is made by its owner's Delta.
/// </summary>
public sealed partial class HouseholdMembersTests
{
    private static BookingEdit NewBooking(BookingKind kind, string title, DateTime start, DateTime? end = null, string? to = null, string? address = null, string? confirmation = null, string? details = null) =>
        new(kind, null, null, title, confirmation, start.ToString("yyyy-MM-ddTHH:mm"), end?.ToString("yyyy-MM-ddTHH:mm"), null, to, address, details);

    private static bool Offers(DeltaTools tools, string name) => tools.Definitions.Any(t => t.TryPickTool(out var tool) && tool.Name == name);

    [Fact]
    public async Task ATripOfSomeonesOwnIsSeenAtHomeAsFarAsTheySayAndJoinsWhoeverGoesToo()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = cts.Token;
        await using var jordan = await APersonsDelta.StartAsync(Path.Combine(_dir, "jordan"));
        await using var robin = await APersonsDelta.StartAsync(Path.Combine(_dir, "robin"), "robin");
        await using var household = await AWorkspace.StartAsync(Path.Combine(_dir, "household"), "household", jordan, ct);
        await using var robins = await AWorkspace.StartAsync(Path.Combine(_dir, "robins"), robin.Options.DefaultWorkspace, robin, ct);
        var mine = robin.Options.DefaultWorkspace;
        robin.Sign(robins.Instance, new WorkspaceSettings { Out = "full", Actions = "act" }, mine);
        jordan.Sign(household.Instance, new WorkspaceSettings
        {
            Out = "full", Actions = "act",
            Members = new Dictionary<string, IReadOnlyDictionary<string, string>> { ["robin"] = new Dictionary<string, string> { [Areas.Calendars] = "see" } },
        });
        var joined = new Delta.Door.HouseholdShare(jordan.Options, jordan.Hub, jordan.Http, NullLogger<Delta.Door.HouseholdShare>.Instance);
        Delta.Door.DoorPerson[] people = [new("robin", "Robin", robin.Url)];
        await Until(() => household.Instance.Settings.AccessOf("robin").Any, ct);
        await joined.PassAsync(people, "", ct);
        Assert.Null(robin.Invite.Join("robin", Delta.Sealing.SealFormat.OwnerCheck(robin.OwnerPub, "household")));
        await joined.PassAsync(people, "", ct);
        await Until(() => robin.Hub.Online("household"), ct);
        robin.Approve(household.Identity);
        robin.Sign(null, new WorkspaceSettings { Out = "full", Actions = "act" });
        await Until(() => robin.Sharing.Among("household", Areas.Calendars).Count > 0, ct);

        // Robin's own: a trip of two bookings, and a dinner on no trip.
        var day = DateTime.Today.AddDays(20);
        var own = robins.Get<Itineraries>();
        var hotel = own.Add(NewBooking(BookingKind.Hotel, "Harbor Inn", day.AddHours(15), day.AddDays(3).AddHours(11), to: "Seattle", address: "1 Pier Rd", confirmation: "HX77", details: "Late arrival is fine"));
        own.Add(NewBooking(BookingKind.Train, "Train to Seattle", day.AddHours(8), day.AddHours(13), to: "Seattle", confirmation: "TR12"));
        var dinner = own.Add(NewBooking(BookingKind.Restaurant, "Kai's Table", DateTime.Today.AddDays(5).AddHours(19), confirmation: "K5"));
        robins.Poke();
        await Until(() => robin.Get<Itineraries>().Trips(DateTimeOffset.Now).Sum(t => t.Bookings.Count) == 3, ct);

        var shares = robin.Get<TripShares>();
        var key = TripPlanner.Key(robin.Get<Itineraries>().Trips(DateTimeOffset.Now).Single(t => t.Title != "Plans"));
        var hotelGid = ItemId.Of(mine, RecordKinds.Booking, hotel).ToString();
        var dinnerGid = ItemId.Of(mine, RecordKinds.Booking, dinner).ToString();
        var jordans = jordan.Get<Itineraries>();
        List<Booking> Going() => [.. jordans.Trips(DateTimeOffset.Now).SelectMany(t => t.Bookings)];
        List<Booking> Apart() => [.. jordans.OfOthers(DateTimeOffset.Now).SelectMany(t => t.Trip.Bookings)];
        Task<(string? Error, bool Moving)> Share(string what, string? level, bool going = false) =>
            shares.ChooseAsync(what, new TripShareRequest(level is null ? [] : new() { [""] = new TripFor(level, going) }), ct);

        // ---- nothing until it's picked, and only what makes sense
        Assert.Empty(Going().Concat(Apart()));
        var state = shares.State(key)!;
        Assert.Equal((true, 2, null, ""), ((bool)state["trip"]!, (int)state["bookings"]!, (string?)state["why"], (string?)state["with"]![0]!["level"]));
        Assert.Null(shares.State("t19990101"));
        Assert.Contains("isn't one of your own", (await Share("household:booking:1", "plan")).Error);
        Assert.Contains("Say for each", (await Share(key, "all")).Error);
        Assert.Contains("isn't someone at home", (await shares.ChooseAsync(key, new TripShareRequest(new() { ["sam"] = new TripFor("plan") }), ct)).Error);

        // ---- the plan: what, when and where. Not going: apart, and never among Jordan's own. Not even the house has the number
        Assert.Null((await Share(key, "plan")).Error);
        await Until(() => Apart().Count == 2, ct);
        Assert.Empty(Going());
        Assert.Empty(jordan.Get<Others>().Bookings(DateTimeOffset.Now));
        var seen = Apart().Single(b => b.Kind == BookingKind.Hotel);
        Assert.Equal(("Harbor Inn", "1 Pier Rd", "", "", "Robin", false), (seen.Title, seen.Address, seen.Confirmation, seen.Details, seen.Theirs!.Name, seen.Theirs.MayChange));
        Assert.Single(jordans.OfOthers(DateTimeOffset.Now));
        using (var db = EngineDb.Open(household.Get<DeltaOptions>()))
        {
            var kept = string.Join("|", db.SharedBookings.AsNoTracking().Select(b => b.Given));
            Assert.DoesNotContain("HX77", kept);
            Assert.DoesNotContain("Late arrival", kept);
            Assert.DoesNotContain(mine + ":", kept);
        }
        Assert.Empty(robin.Get<Itineraries>().OfOthers(DateTimeOffset.Now));  // never one's own
        Assert.StartsWith("Shared with", shares.Seen().Of(robin.Get<Itineraries>().Trips(DateTimeOffset.Now).Single(t => t.Title != "Plans").Bookings));
        Assert.Contains("only they can change", await jordan.Get<TripShares>().ChangeTheirsAsync(seen.Gid!, "remove", null, ct));

        // Jordan's page and chat say whose it is; the owner's tool isn't Jordan's plan.
        var page = await jordan.Get<TripPlanner>().ListAsync(ct);
        Assert.Equal(("Robin", 0), ((string?)page["theirs"]![0]!["whose"], page["trips"]!.AsArray().Count));
        Assert.False((bool)(await jordan.Get<TripPlanner>().BookingAsync(seen.Key, ct))!["mayChange"]!);
        var said = await jordan.Get<DeltaTools>().RunAsync("trips", Input(new { }), ct);
        Assert.Contains("the user isn't going", said);
        Assert.Contains("Harbor Inn", said);

        // ---- going too, with the details: it's on Jordan's own trips
        Assert.Null((await Share(key, "details", going: true)).Error);
        await Until(() => Going().Count == 2 && Apart().Count == 0, ct);
        Assert.Equal(("HX77", "Late arrival is fine"), (Going().Single(b => b.Kind == BookingKind.Hotel).Confirmation, Going().Single(b => b.Kind == BookingKind.Hotel).Details));
        Assert.Null(jordan.Get<TripShares>().StateOf(ItemId.TryParse(Going()[0].Gid, out var id) ? id : default));
        Assert.Null(jordan.Get<Hides>().Of(Going()[0].Gid!));  // Robin's to hide, not Jordan's

        // ---- it follows: what's booked later is on it too, one that's kept from Jordan isn't, and a change comes along
        own.Add(NewBooking(BookingKind.Restaurant, "Pier Grill", day.AddDays(1).AddHours(19), confirmation: "P9"));
        var gift = own.Add(NewBooking(BookingKind.Event, "Surprise boat ride", day.AddDays(2).AddHours(10)));
        Assert.True(own.Edit(hotel, new BookingEdit(null, null, null, null, null, null, null, null, null, "2 Pier Rd", null)));
        robins.Poke();
        await Until(() => robin.Get<Itineraries>().Trips(DateTimeOffset.Now).Sum(t => t.Bookings.Count) == 5, ct);
        await shares.PassAsync(ct, force: true);
        await Until(() => Going().Count == 4 && Going().Any(b => b.Address == "2 Pier Rd"), ct);
        var giftGid = ItemId.Of(mine, RecordKinds.Booking, gift).ToString();
        Assert.Null((await robin.Get<Hides>().AskAsync(giftGid, new HideAsk([""]), ct)).Error);
        await Until(() => Going().Count == 3 && Going().All(b => b.Title != "Surprise boat ride"), ct);
        Assert.True(robin.Get<Hides>().Of(giftGid)!.Mine);
        Assert.StartsWith("Hidden from", shares.Seen().One(robin.Get<Itineraries>().Trips(DateTimeOffset.Now).SelectMany(t => t.Bookings).Single(b => b.Gid == giftGid)));

        // ---- in chat: only with Robin's words, and it asks whether they're going
        var chat = robin.Get<DeltaTools>();
        Assert.True(Offers(chat, DeltaTools.ShareTripTool));
        Assert.StartsWith("Failed: not shared", await chat.RunAsync(DeltaTools.ShareTripTool, Input(new { trip = "Kai", said = "share the dinner at Kai's" }), ct));
        chat.Hear("share the dinner at Kai's with everyone");
        Assert.Contains("whether they're going", await chat.RunAsync(DeltaTools.ShareTripTool, Input(new { trip = "Kai", said = "share the dinner at Kai's" }), ct));
        Assert.Contains("is shared with", await chat.RunAsync(DeltaTools.ShareTripTool, Input(new { trip = "Kai", going = false, said = "share the dinner at Kai's" }), ct));
        await Until(() => Apart().Any(b => b.Title == "Kai's Table"), ct);
        Assert.Equal(3, Going().Count);

        // ---- and changes: Robin's Delta makes them
        Assert.Null((await Share(key, "change", going: true)).Error);
        await Until(() => Going().Count == 3 && Going().All(b => b.Theirs!.MayChange), ct);
        var asking = jordan.Get<TripShares>();
        async Task<string?> Ask(string gid, string act, BookingEdit? edit)
        {
            var asked = asking.ChangeTheirsAsync(gid, act, edit, ct);
            while (!asked.IsCompleted)
            {
                await shares.ChangesAsync(ct);
                await Task.Delay(100, ct);
            }
            return await asked;
        }
        string Theirs(string title) => Going().Single(b => b.Title == title).Gid!;
        Assert.Equal("", await Ask(Theirs("Harbor Inn"), "change", new BookingEdit(null, null, null, null, null, null, null, null, null, "3 Pier Rd", null)));
        await Until(() => own.Bookings(DateTimeOffset.Now).Any(b => b.Address == "3 Pier Rd"), ct);
        Assert.Equal("", await Ask(Theirs("Pier Grill"), "remove", null));
        await Until(() => own.Bookings(DateTimeOffset.Now).All(b => b.Title != "Pier Grill"), ct);
        using (var db = DeltaDb.Open(robin.Options))
        {
            Assert.Equal(2, db.TripChanges.Count());
            Assert.Contains("address 3 Pier Rd", string.Join("|", db.TripChanges.Select(c => c.What)));
            // Taken back in Robin's Delta counts, whatever the house still says.
            db.TripShares.ExecuteUpdate(s => s.SetProperty(x => x.Level, "details"));
        }
        Assert.Contains("isn't shared with you to change any more", await Ask(Theirs("Harbor Inn"), "remove", null));

        // ---- and all of it goes when it's stopped
        Assert.Null((await Share(key, null)).Error);
        await Until(() => Going().Count == 0, ct);
        Assert.Single(Apart());
        Assert.Null((await Share(dinnerGid, null)).Error);
        await Until(() => Apart().Count == 0, ct);
        using var gone = EngineDb.Open(household.Get<DeltaOptions>());
        Assert.Equal(0, gone.SharedBookings.Count());
        Assert.NotNull(shares.State(hotelGid) is null ? "one on a trip is shared with the trip" : null);
    }

    private HouseTrips SomeonesTrips(DeltaOptions options) =>
        new(options, p => p switch { "" => "Jordan", "robin" => "Robin", "sam" => "Sam", _ => null }) { Reach = TimeSpan.FromMilliseconds(300) };

    private static HandedBooking Handed(string key, Dictionary<string, string> levels, List<string>? going = null) =>
        new(key, "t1", levels, going, BookingKind.Hotel, "Harbor Inn", "", "2027-02-01", "2027-02-03", Noon(1), Noon(2), null, "", "Seattle", "1 Pier Rd", null, "HX77", "Notes");

    [Fact]
    public void EachPersonSeesOfABookingWhatTheyWereGiven()
    {
        var options = new DeltaOptions { DataDirectory = _dir, Engine = true };
        var house = SomeonesTrips(options);
        Assert.NotNull(house.Take("robin", new SharedTripsRequest([Handed("a", []), Handed("a", [])])));
        Assert.Null(house.Take("robin", new SharedTripsRequest([Handed("a", new() { [""] = "details", ["sam"] = "plan", ["robin"] = "change", ["tam"] = "everything" }, ["sam"])])));
        Assert.Equal(("HX77", "Notes"), (Assert.Single(house.For("")).Booking.Confirmation, house.For("")[0].Booking.Details));
        Assert.Equal((null, null), (Assert.Single(house.For("sam")).Booking.Confirmation, house.For("sam")[0].Booking.Details));
        Assert.Empty(house.For("robin"));
        Assert.Empty(house.For("tam"));
        house.Keep(["sam"]);
        Assert.Empty(house.For(""));
    }

    [Fact]
    public async Task AChangeToABookingNobodyTakesIsNeverMadeLater()
    {
        var house = SomeonesTrips(new DeltaOptions { DataDirectory = _dir, Engine = true });
        house.Take("robin", new SharedTripsRequest([Handed("a", new() { [""] = "change", ["sam"] = "details" })]));
        Assert.Contains("isn't shared", await house.AskAsync("sam", new TripAskRequest("robin", "a", "remove"), default));
        Assert.Contains("Say what", await house.AskAsync("", new TripAskRequest("robin", "a", "change"), default));
        var asked = house.AskAsync("", new TripAskRequest("robin", "a", "remove"), default);
        var id = Assert.Single(house.Asks.Asked("robin"));
        Assert.Contains("nothing was changed", await asked);
        Assert.Null(house.Asks.Start("robin", id));
    }

    [Fact]
    public void ABookingTheUserHasTooIsTheirsOnce()
    {
        var options = new DeltaOptions { DataDirectory = _dir };
        var itineraries = new Itineraries(options, null!, NullLogger<Itineraries>.Instance);
        var at = Noon(8);
        Booking Flight(string title, string number, TheirBooking? theirs = null) =>
            new(0, BookingKind.Flight, BookingStatus.Confirmed, "", title, "", number, null, null, at, null, "", "", "", "", "", "", "") { Theirs = theirs };
        var robins = new TheirBooking("robin", "Robin", "k", "t", false, true);
        Assert.Null(Assert.Single(itineraries.Once([Flight("Flight to Seattle", "AS 12", robins), Flight("AS12 to SEA", "AS12")])).Theirs);
        Assert.Equal(2, itineraries.Once([Flight("Flight to Seattle", "AS 12", robins), Flight("Flight to Boise", "AS 40")]).Count);
    }
}

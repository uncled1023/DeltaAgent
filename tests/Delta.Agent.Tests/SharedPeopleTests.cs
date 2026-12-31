using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Delta.Agent.Picture;
using Delta.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// People in someone's own contacts shared at home: each of the others sees nobody, a birthday, or how to reach them too, with
/// only what was picked of what Delta keeps about them. They stay the sharer's people: never the user's own, and never told to
/// the user's other workspaces.
/// </summary>
public sealed partial class HouseholdMembersTests
{
    private static void Meet(AWorkspace workspace, string? paigesPhone = "555-0142")
    {
        static string In(int days) => $"--{DateTime.Today.AddDays(days):MM-dd}";
        workspace.Get<Contacts>().Upload(
        [
            new("me", "Robin Ellis", null, null, [new("Paige Vale", "sister"), new("Dana Vale", "mother")], null, null, null, null, null, true),
            new("paige", "Paige Vale", ["Pip"], In(5), null, ["paige@example.com"], paigesPhone is null ? null : [paigesPhone], "Ridgeview", "Trailhead", "private card note", false),
            new("dana", "Dana Vale", null, In(8), null, null, ["555-0143"], null, null, null, false),
            new("coach", "Coach Ray", null, null, null, null, ["555-0144"], null, null, null, false),
        ]);
        workspace.Poke();
    }

    [Fact]
    public async Task SomeoneInTheContactsIsSeenAtHomeAsFarAsIsPickedAndStaysTheSharersOwn()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = cts.Token;
        await using var jordan = await APersonsDelta.StartAsync(Path.Combine(_dir, "jordan"));
        await using var robin = await APersonsDelta.StartAsync(Path.Combine(_dir, "robin"), "robin");
        await using var household = await AWorkspace.StartAsync(Path.Combine(_dir, "household"), "household", jordan, ct);
        await using var robins = await AWorkspace.StartAsync(Path.Combine(_dir, "robins"), robin.Options.DefaultWorkspace, robin, ct);
        var mine = robin.Options.DefaultWorkspace;
        robin.Sign(robins.Instance, new WorkspaceSettings { Out = "full", Actions = "act" }, mine);
        // Robin may see calendars at home, and nothing else.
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

        Meet(robins);
        robins.Get<People>().AddFact("Paige Vale", "Is allergic to cats");
        robins.Get<People>().AddFact("Paige Vale", "Is thinking of leaving Trailhead");
        Assert.True(robins.Get<People>().Propose("Paige Vale", "Might be moving to Denver", "a meeting", "capture:1"));
        robins.Get<Publisher>().Resend();
        var shares = robin.Get<PersonShares>();
        await Until(() => shares.Find("Paige Vale") is [{ Facts.Count: 2 }], ct);
        var paige = shares.Find("my sister").Single().Gid;
        var dana = shares.Find("Dana").Single().Gid;
        Assert.Equal(paige, shares.Find("pip").Single().Gid);
        Assert.Equal(2, shares.Find("Vale").Count);
        List<TheirPerson> Theirs() => jordan.Get<Others>().PeopleOfOthers();
        static PersonShareRequest To(string? level, params string[] facts) => new(new() { [""] = new(level, [.. facts]) });

        // ---- nobody until they're picked, and only what makes sense
        Assert.Empty(Theirs());
        var state = shares.State();
        Assert.Null((string?)state["why"]);
        Assert.Equal(["Coach Ray", "Dana Vale", "Paige Vale"], ((JsonArray)state["people"]!).Select(p => (string?)p!["name"]));  // not Robin's own card
        Assert.Contains("Say for each", (await shares.ChooseAsync(paige, To("everything"), ct)).Error);
        Assert.Contains("isn't someone at home", (await shares.ChooseAsync(paige, new PersonShareRequest(new() { ["sam"] = new("birthday") }), ct)).Error);
        Assert.Contains("isn't someone in your own", (await shares.ChooseAsync("household:person:1", To("birthday"), ct)).Error);
        // What Delta only noticed can't be told, whoever asks for it.
        Assert.Contains("changed in the meantime", (await shares.ChooseAsync(paige, To("birthday", "Might be moving to Denver"), ct)).Error);

        // ---- two birthdays at once. Not even the house has more
        Assert.Null((await shares.ChooseAsync(new PeopleShareRequest("", [paige, dana]), ct)).Error);
        await Until(() => Theirs().Count == 2, ct);
        var seen = Theirs().Single(p => p.Name == "Paige Vale");
        Assert.Equal(("Robin", "sister", "Robin's sister", null, null), (seen.Whose, seen.Relation, seen.Who, seen.City, seen.Organization));
        Assert.Equal(DateTime.Today.AddDays(5), PeopleOfOthers.Next(seen.Birthday, DateTime.Today));
        Assert.Empty(seen.Emails.Concat(seen.Phones).Concat(seen.Nicknames).Concat(seen.Facts));
        string Kept()
        {
            using var db = EngineDb.Open(household.Get<DeltaOptions>());
            return string.Join("|", db.SharedContacts.AsNoTracking().Select(p => p.Given));
        }
        Assert.All(new[] { "example.com", "555-", "Pip", "Ridgeview", "Trailhead", "private", "cats", "Denver", "Coach", mine + ":" }, said => Assert.DoesNotContain(said, Kept()));
        Assert.Empty(robin.Get<Others>().PeopleOfOthers());  // never one's own

        // ---- they're Robin's people, not Jordan's: not in Jordan's index, or what Jordan's workspaces are told of who's who
        Assert.DoesNotContain(jordan.Get<PeopleIndex>().Everyone(), p => p.Called("Paige Vale"));
        Assert.DoesNotContain("Paige", new WorkspaceContext(jordan.Get<PeopleIndex>()).Directory("work").ToJsonString());
        Assert.Contains("Paige", jordan.Get<WorkspaceIngress>().ForbiddenNames("work", WorkspaceSettings.Default));  // and a question may not name them there

        // ---- in Jordan's chat: whose they are is said
        var asks = jordan.Get<DeltaTools>();
        var birthdays = await asks.RunAsync("upcomingBirthdays", Input(new { days = 14 }), ct);
        Assert.Contains("Paige Vale (Robin's sister)", birthdays);
        Assert.Contains("Dana Vale (Robin's mother)", birthdays);
        Assert.Contains("Robin's sister", await asks.RunAsync("findPerson", Input(new { query = "Robin's sister" }), ct));
        Assert.DoesNotContain("Paige", await asks.RunAsync("findPerson", Input(new { query = "my sister" }), ct));
        Assert.Contains("Paige Vale", await asks.RunAsync("aboutPerson", Input(new { name = "Paige" }), ct));
        var offline = (JsonArray)(await jordan.Get<OfflineData>().SnapshotAsync(ct))["people"]!;
        var saved = offline.Single(p => (string?)p!["name"] == "Paige Vale")!;
        Assert.Equal((null, 5), ((string?)saved["relation"], (int?)saved["nextBirthdayDays"]));
        Assert.StartsWith("Robin's sister, shared by Robin", (string?)saved["notes"]);

        // ---- how to reach her, and one thing Delta keeps: not the other
        Assert.Null((await shares.ChooseAsync(paige, To("contact", "Is allergic to cats"), ct)).Error);
        await Until(() => Theirs().Any(p => p.Facts.Count == 1), ct);
        seen = Theirs().Single(p => p.Name == "Paige Vale");
        Assert.Equal(("555-0142", "paige@example.com", "Is allergic to cats"), (seen.Phones.Single(), seen.Emails.Single(), seen.Facts.Single()));
        Assert.All(new[] { "leaving", "private", "Denver", "555-0143" }, said => Assert.DoesNotContain(said, Kept()));
        Assert.Contains("allergic to cats", await asks.RunAsync("findPerson", Input(new { query = "Paige" }), ct));
        var one = shares.State(paige)!;
        Assert.Equal(("contact", "Is allergic to cats"), ((string?)one["with"]![0]!["level"], (string?)one["with"]![0]!["facts"]![0]));
        Assert.StartsWith("Shared with", shares.Sayer()(robin.Get<PeopleIndex>().Named("Paige Vale")!).Seen);

        // ---- it follows Robin's contacts, and a fact that's forgotten isn't told any more
        Meet(robins, "555-0199");
        await Until(() => shares.Find("Paige Vale").Count == 1 && robin.Get<PeopleIndex>().Named("Paige Vale")!.Phones.Contains("555-0199"), ct);
        Assert.True(await shares.PassAsync(ct, force: true));
        await Until(() => Theirs().Any(p => p.Phones.Contains("555-0199")), ct);
        Assert.True(robins.Get<People>().Remove(robins.Get<People>().Notes("Paige Vale").Single(n => n.Text.Contains("cats")).Id));
        robins.Poke();
        await Until(() => shares.Find("Paige Vale") is [{ Facts.Count: 1 }], ct);
        Assert.True(await shares.PassAsync(ct, force: true));
        await Until(() => Theirs().All(p => p.Facts.Count == 0), ct);
        Assert.DoesNotContain("cats", Kept());

        // ---- in chat: only with Robin's words, and what was picked before stays
        var chat = robin.Get<DeltaTools>();
        Assert.True(Offers(chat, DeltaTools.SharePersonTool));
        Assert.StartsWith("Failed: not shared", await chat.RunAsync(DeltaTools.SharePersonTool, Input(new { person = "Dana", said = "share my mom's number" }), ct));
        chat.Hear("share my mom's number, and stop sharing my sister");
        Assert.Contains("how to reach them", await chat.RunAsync(DeltaTools.SharePersonTool, Input(new { person = "Dana", level = "contact", said = "share my mom's number" }), ct));
        await Until(() => Theirs().Any(p => p.Name == "Dana Vale" && p.Phones.Contains("555-0143")), ct);
        Assert.Contains("how to reach them", await chat.RunAsync(DeltaTools.SharePersonTool, Input(new { person = "Dana", said = "share my mom's number" }), ct));  // not less than before, unless it's said
        Assert.Contains("Which \"Vale\"", await chat.RunAsync(DeltaTools.SharePersonTool, Input(new { person = "Vale", said = "share my mom's number" }), ct));
        Assert.Contains("keeps nothing like", await chat.RunAsync(DeltaTools.SharePersonTool, Input(new { person = "Paige", tell = "Denver", said = "share my mom's number" }), ct));
        Assert.Contains("isn't shared", await chat.RunAsync(DeltaTools.SharePersonTool, Input(new { person = "my sister", stop = true }), ct));
        await Until(() => Theirs() is [{ Name: "Dana Vale" }], ct);

        // ---- and it all goes when it's stopped
        Assert.Null((await shares.ChooseAsync(new PeopleShareRequest("", null, [dana]), ct)).Error);
        await Until(() => Theirs().Count == 0, ct);
        Assert.Equal("", Kept());
    }

    [Fact]
    public void EachPersonSeesOfSomeoneWhatTheyWereGiven()
    {
        var house = new HousePeople(new DeltaOptions { DataDirectory = _dir, Engine = true }, p => p switch { "" => "Jordan", "robin" => "Robin", "sam" => "Sam", _ => null });
        static HandedPerson One(string key, Dictionary<string, HandedTo> to) => new(key, "Paige Vale", to, "sister", "05-12", ["Pip"], ["paige@example.com"], ["555-0142"], "Ridgeview", "Trailhead");
        Assert.NotNull(house.Take("robin", new SharedPeopleRequest([One("a", []), One("a", [])])));
        Assert.NotNull(house.Take("robin", new SharedPeopleRequest([One("a", []) with { Name = "" }])));
        Assert.Null(house.Take("robin", new SharedPeopleRequest([One("a", new()
        {
            [""] = new("contact", ["Is allergic to cats"]), ["sam"] = new("birthday", ["Likes tea"]), ["robin"] = new("contact"), ["tam"] = new("everything"),
        })])));
        var (_, whose, all, to) = Assert.Single(house.For(""));
        Assert.Equal(("Robin", "555-0142", "Is allergic to cats"), (whose, all.Phones!.Single(), to.Facts!.Single()));
        var (_, _, some, toSam) = Assert.Single(house.For("sam"));
        Assert.Equal((null, null, null, null, null, "05-12", "Likes tea"), (some.Nicknames, some.Emails, some.Phones, some.City, some.Organization, some.Birthday, toSam.Facts!.Single()));
        Assert.Empty(house.For("robin"));
        Assert.Empty(house.For("tam"));
        house.Keep(["sam"]);
        Assert.Empty(house.For(""));
    }

    [Fact]
    public void ABirthdayTheUserKnowsAlreadyIsntSaidTwiceAndSomeoneElsesSisterIsntTheirs()
    {
        static TheirPerson P(string whose, string name, string? relation, string? birthday) => new("household:shared-person:x", whose, name, relation, birthday, [], [], [], null, null, []);
        var today = new DateTime(2027, 2, 20);
        var paige = P("Robin", "Paige Vale", "sister", "02-25");
        var list = PeopleOfOthers.Birthdays([paige, P("Sam", "Paige Vale", null, "02-25"), P("Robin", "Milo", "nephew", "02-29"), P("Robin", "Dana", null, null), P("Robin", "Lee", null, "13-40")],
            today, 14, [("Paige Vale", new DateTime(2027, 3, 1))]);
        Assert.Equal([("Paige Vale", new DateTime(2027, 2, 25)), ("Milo", new DateTime(2027, 2, 28))], list.Select(x => (x.Person.Name, x.Next)));  // another day: another Paige
        Assert.Empty(PeopleOfOthers.Birthdays([paige], today, 14, [("Paige", new DateTime(2027, 2, 25))]));
        Assert.Equal(new DateTime(2028, 2, 19), PeopleOfOthers.Next("02-19", today));

        Assert.Single(PeopleOfOthers.Find([paige], "Robin's sister"));
        Assert.Single(PeopleOfOthers.Find([paige], "paige"));
        Assert.Empty(PeopleOfOthers.Find([paige], "my sister"));
        Assert.Equal("from Sam's contacts", P("Sam", "Lee", null, null).Who);
        Assert.Equal("Paige Vale (Robin's sister): birthday February 25, in 5 days", paige.Describe(today));
    }

    [Fact]
    public void WhoeverMaySeeCalendarsMayShareAndIsShownPeople()
    {
        var sees = new MemberAccess(new Dictionary<string, string> { [Areas.Calendars] = "see" });
        var not = new MemberAccess(new Dictionary<string, string> { [Areas.Lists] = "change" });
        Assert.Null(sees.RefusesPage("PUT", MemberAccess.SharedPeoplePage));
        Assert.NotNull(not.RefusesPage("PUT", MemberAccess.SharedPeoplePage));
        Assert.Null(not.RefusesPage("DELETE", MemberAccess.SharedPeoplePage));  // taking back one's own always works
        Assert.Equal((true, false), (sees.SeesKind(RecordKinds.SharedPerson), not.SeesKind(RecordKinds.SharedPerson)));
        Assert.False(sees.SeesKind(RecordKinds.Person));
    }
}

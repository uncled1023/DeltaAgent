using System.Text.Json.Nodes;
using Delta.Phone.Assistant;
using Xunit;

namespace Delta.Phone.Tests;

/// <summary>What the phone says about things others see too, and the notifications Delta takes back.</summary>
public class SharingTests
{
    [Fact]
    public void AnItemSaysWhoElseSeesIt()
    {
        static JsonObject In(string workspace) => new() { ["workspace"] = workspace };
        Workspaces.TakeSharing(JsonNode.Parse("""{ "household": { "lists": ["Robin"], "home": ["Robin", "Pat", "Sam"], "money": [] } }"""));
        Assert.Equal("Shared with Robin", Workspaces.Of(In("household"), "lists"));
        Assert.Equal("Shared with Robin, Pat and Sam", Workspaces.Of(In("household"), "home"));
        Assert.Equal("Household", Workspaces.Of(In("household"), "money"));
        Assert.Equal("Household", Workspaces.Of(In("household"), null));
        Assert.Null(Workspaces.Of(In("personal"), "lists"));
        Assert.Null(Workspaces.SharedWith(null, "shopping"));
        // Hidden from some of them: only those who see it are named. By id, "" for whoever runs it.
        Workspaces.TakePeople(JsonNode.Parse("""{ "household": { "home": [{ "id": "", "name": "Robin" }, { "id": "pat", "name": "Pat" }, { "id": "sam", "name": "Sam" }] } }"""));
        static JsonObject Hidden(string mark) => new() { ["workspace"] = "household", ["hidden"] = JsonNode.Parse(mark) };
        Assert.Equal("Shared with Robin and Pat, not Sam", Workspaces.Of(Hidden("""{ "by": "kim", "from": ["sam"] }"""), "home"));
        Assert.Equal("Shared with Pat, not Robin and Sam", Workspaces.Of(Hidden("""{ "by": "kim", "from": ["", "sam"] }"""), "home"));
        Assert.Equal("Shared with Pat, not Robin and Sam", Workspaces.Of(Hidden("""{ "by": "pat", "from": null }"""), "home"));
        Assert.Equal("Hidden from Robin, Pat and Sam", Workspaces.Of(Hidden("""{ "by": "kim", "from": null }"""), "home"));
        Workspaces.TakePeople(null);
        // No longer shared, or a Delta that doesn't say.
        Workspaces.TakeSharing(null);
        Assert.Equal("Household", Workspaces.Of(In("household"), "lists"));
    }

    [Fact]
    public void ASharedToDoCanBeGivenToEitherOneOrBoth()
    {
        Workspaces.TakeDoers(JsonNode.Parse("""{ "household": [{ "id": "", "name": "Jordan", "me": false }, { "id": "robin", "name": "Robin", "me": true }] }"""));
        Assert.Equal("household", Workspaces.DoersPlace);
        Assert.Equal([new("Either of you", "either", null), new("You", "one", "robin"), new("Jordan", "one", ""), new("Both of you", "both", null)],
            Workspaces.DoingChoices("household"));
        Assert.Empty(Workspaces.DoingChoices("personal"));
        Assert.Empty(Workspaces.DoingChoices("household", [""]));  // who doesn't see it can't do it
        // Only the user's own can be shared, and only with someone there.
        Assert.True(Workspaces.CanShare("personal:loop:4"));
        Assert.False(Workspaces.CanShare("household:loop:4"));
        Assert.False(Workspaces.CanShare(null));
        Assert.False(Workspaces.CanShare("4"));
        Workspaces.TakeDoers(null);
        Assert.False(Workspaces.CanShare("personal:loop:4"));
        Assert.Null(Workspaces.DoersPlace);
        Assert.Empty(Workspaces.DoingChoices(null));
    }

    [Fact]
    public void TheMoneyPageSaysWhichAccountsAreSharedAndWhose()
    {
        var sharing = (JsonObject)JsonNode.Parse("""
            { "house": "household", "with": ["Robin"], "workspaces": [{ "workspace": "personal", "budget": { "available": true, "shared": true },
              "accounts": [{ "id": "a1", "name": "Checking", "shared": true }, { "id": "a2", "name": "Ring fund", "shared": false }] }] }
            """)!;
        var plan = (JsonObject)JsonNode.Parse("""{ "shared": [{ "id": "a1", "name": "Checking", "by": "" }, { "id": "r1", "name": "Topas Visa", "by": "robin" }] }""")!;
        Workspaces.TakePeople(JsonNode.Parse("""{ "household": { "money": [{ "id": "robin", "name": "Robin" }] } }"""));
        Assert.Equal("Only accounts shared at home count here: Checking (from you); Topas Visa (from Robin).", MoneySharing.Counted(sharing, plan, "household"));
        Assert.Null(MoneySharing.Counted(sharing, plan, null));
        Assert.Equal("Shared with Robin: Checking and the budget", Assert.Single(MoneySharing.Mine(sharing, null)).Title);
        Assert.Empty(MoneySharing.Mine(sharing, "work"));
        sharing["with"] = new JsonArray();
        Assert.StartsWith("Shared at home, where nobody else", Assert.Single(MoneySharing.Mine(sharing, "household")).Title);
        sharing["workspaces"] = new JsonArray();
        Assert.Empty(MoneySharing.Mine(sharing, null));
        Assert.Empty(MoneySharing.Mine(null, null));
        Workspaces.TakePeople(null);
    }

    [Fact]
    public void WhatSomeoneSeesOfAnOwnCalendarIsPickedPersonByPerson()
    {
        var sharing = (JsonObject)JsonNode.Parse("""
            { "house": "household", "with": [{ "id": "", "name": "Jordan" }, { "id": "sam", "name": "Sam" }], "workspaces": [{ "workspace": "personal", "calendars": [
              { "id": "google:primary", "name": "Google Calendar", "adds": true, "edits": true, "missing": false, "levels": { "": "busy", "tam": "details" } },
              { "id": "ical:club", "name": "club", "adds": false, "edits": false, "missing": false, "levels": {} },
              { "id": "calendar.old", "name": "Old", "adds": false, "edits": false, "missing": true, "levels": { "sam": "details" } }] }] }
            """)!;
        Assert.StartsWith("Google Calendar with Jordan (busy times); Old with Sam (all of it).", CalendarSharing.Said(sharing, "personal"));
        Assert.Empty(CalendarSharing.Of(sharing, "household"));
        var (google, club, old) = (CalendarSharing.Of(sharing, "personal")[0], CalendarSharing.Of(sharing, "personal")[1], CalendarSharing.Of(sharing, "personal")[2]);
        Assert.Equal(["", "busy", "details", "change"], CalendarSharing.Choices(google, "busy").Select(c => c.Level));
        Assert.Equal(["", "busy", "details"], CalendarSharing.Choices(club, "").Select(c => c.Level));
        Assert.Equal(["", "details"], CalendarSharing.Choices(old, "details").Select(c => c.Level));
        // Jordan's stops, Sam's starts; Tam, who may not see calendars now, keeps theirs.
        var asked = CalendarSharing.Request(sharing, "personal", new Dictionary<(string, string), string>
        {
            [("google:primary", "")] = "", [("google:primary", "sam")] = "change", [("ical:club", "")] = "", [("calendar.old", "sam")] = "",
        });
        Assert.Equal("""{"workspace":"personal","calendars":[{"id":"google:primary","levels":{"tam":"details","sam":"change"}}]}""", asked.ToJsonString());
        Assert.Equal("Shared with Jordan", Workspaces.Of(new JsonObject { ["workspace"] = "personal", ["seen"] = "Shared with Jordan" }, "calendars"));
    }

    [Fact]
    public void WhoSeesATripAndWhoIsGoingIsPickedPersonByPerson()
    {
        var state = (JsonObject)JsonNode.Parse("""
            { "name": "Trip to Seattle", "trip": true, "bookings": 2, "others": 1, "with": [{ "id": "", "name": "Jordan", "level": "plan", "going": true }, { "id": "sam", "name": "Sam", "level": "", "going": false }] }
            """)!;
        Assert.Equal([("", "Jordan", "plan", true), ("sam", "Sam", "", false)], TripSharing.With(state));
        Assert.Contains("All 2 of your bookings", TripSharing.About(state));
        Assert.Contains("isn't yours to share from here", TripSharing.About(state));
        Assert.Equal("""{"people":{"sam":{"level":"details","going":true}}}""", TripSharing.Request([("", "", true), ("sam", "details", true)]).ToJsonString());
        Assert.Equal(["", "plan", "details", "change"], TripSharing.Levels.Select(l => l.Level));

        var list = (JsonObject)JsonNode.Parse("""{ "theirs": [{ "whose": "Robin", "title": "A" }, { "whose": "Sam", "title": "B" }, { "whose": "Robin", "title": "C" }] }""")!;
        Assert.Equal([("Robin", 2), ("Sam", 1)], TripSharing.Theirs(list).Select(t => (t.Whose, t.Trips.Count)));
        Assert.Empty(TripSharing.Theirs(new JsonObject()));  // an older Delta
        Assert.Equal("Robin's", TripSharing.Of(new JsonObject { ["whose"] = "Robin" }));
        Assert.Equal("Shared with Sam", TripSharing.Of(new JsonObject { ["seen"] = "Shared with Sam" }));
        Assert.Equal(("Change who sees it", "Share at home"), (TripSharing.Button(new JsonObject { ["seen"] = "Shared with Sam" }), TripSharing.Button([])));
    }

    [Fact]
    public void WhoSeesAPackageIsPickedPersonByPerson()
    {
        var state = (JsonObject)JsonNode.Parse("""{ "name": "Chewy", "with": [{ "id": "", "name": "Jordan", "level": "coming" }, { "id": "sam", "name": "Sam", "level": "" }] }""")!;
        Assert.Equal([("", "Jordan", "coming"), ("sam", "Sam", "")], DeliverySharing.With(state));
        Assert.Equal("""{"people":{"":"coming"}}""", DeliverySharing.Request([("", "coming"), ("sam", "")]).ToJsonString());
        Assert.Equal(["", "coming", "details"], DeliverySharing.Levels.Select(l => l.Level));
        Assert.Equal(("/api/delivery-shares", "/api/delivery-shares/personal%3Apackage%3A4"), (DeliverySharing.Page(null), DeliverySharing.Page("personal:package:4")));
        static JsonObject Card(string json) => (JsonObject)JsonNode.Parse(json)!;
        Assert.StartsWith("Robin shares this with you. If you have it", DeliverySharing.Note(Card("""{ "whose": "Robin", "state": "active", "status": "inTransit" }""")));
        Assert.Equal("Robin shares this with you.", DeliverySharing.Note(Card("""{ "whose": "Robin", "state": "pickedUp", "status": "inTransit" }""")));
        Assert.Equal("Shared with Sam.", DeliverySharing.Note(Card("""{ "seen": "Shared with Sam" }""")));
        Assert.Null(DeliverySharing.Note(Card("""{ "seen": "Hidden from Sam" }""")));  // the hiding says that itself
        Assert.Null(DeliverySharing.Note([]));
        Assert.Equal(("Change who sees it", "Share at home"), (DeliverySharing.Button(Card("""{ "seen": "Shared with Sam" }""")), DeliverySharing.Button([])));
    }

    [Fact]
    public void WhoSeesSomeoneInTheContactsIsPickedPersonByPerson()
    {
        static JsonObject Read(string json) => (JsonObject)JsonNode.Parse(json)!;
        var state = Read("""
            { "name": "Paige Vale", "relation": "half_sister", "facts": [{ "topic": "food", "text": "Likes tea" }, { "topic": "other", "text": "Has a cat" }],
              "with": [{ "id": "", "name": "Jordan", "level": "contact", "facts": ["Likes tea"] }, { "id": "sam", "name": "Sam", "level": "", "facts": [] }] }
            """);
        Assert.Equal([("", "contact"), ("sam", "")], PersonSharing.With(state).Select(p => (p.Id, p.Level)));
        Assert.Equal(["Likes tea"], PersonSharing.With(state)[0].Facts);
        Assert.Equal(["Likes tea", "Has a cat"], PersonSharing.Facts(state));
        Assert.Equal("Shared with Jordan", PersonSharing.Seen(state));
        Assert.Null(PersonSharing.Seen(null));  // an older Delta
        Assert.Contains("they're your half sister", PersonSharing.Hint(state));
        Assert.Equal("""{"people":{"":{"level":"birthday","facts":["Has a cat"]}}}""", PersonSharing.Request([("", "birthday", ["Has a cat"]), ("sam", "", ["Likes tea"])]).ToJsonString());
        Assert.Equal(("/api/person-shares", "/api/person-shares/personal%3Aperson%3Ap1"), (PersonSharing.Page(null), PersonSharing.Page("personal:person:p1")));
    }

    [Fact]
    public void SeveralPeopleAreSharedAtOnceAndThoseOfOthersSayWhoseTheyAre()
    {
        var all = PersonSharing.All((JsonObject)JsonNode.Parse("""
            { "people": [{ "gid": "a", "name": "Paige Vale", "relation": "sister", "birthday": "02-29", "to": { "": "contact" } }, { "gid": "b", "name": "Dana Vale", "relation": null, "birthday": "05-12", "to": {} },
              { "gid": "c", "name": "Coach Ray", "relation": null, "birthday": null, "to": {} }] }
            """)!, "");
        Assert.Equal([("a", "sister · Feb 29", "contact", true), ("b", "May 12", "", true), ("c", "", "", false)], all.Select(p => (p.Gid, p.Sub, p.Level, p.Shown)));
        Assert.Equal((false, true, true), (PersonSharing.InSight(all[2], "", ""), PersonSharing.InSight(all[2], "", "contact"), PersonSharing.InSight(all[2], "ray", "")));
        Assert.Empty(PersonSharing.Changes("", all.Select(p => (p, p.Level))));
        Assert.Equal(["""{"person":"sam","remove":["a"]}""", """{"person":"sam","level":"birthday","add":["b"]}"""],
            PersonSharing.Changes("sam", [(all[0], ""), (all[1], "birthday"), (all[2], "")]).Select(r => r.ToJsonString()));

        var (name, lines) = Assert.Single(PersonSharing.Theirs((JsonObject)JsonNode.Parse("""
            { "theirs": [{ "name": "Lee Vale", "who": "Robin's brother", "birthday": "02-25", "phones": ["555-0142"], "emails": [], "city": "Ridgeview", "organization": null, "facts": ["Likes tea"] }] }
            """)!));
        Assert.Equal("Lee Vale", name);
        Assert.Equal(["Robin's brother · birthday Feb 25 · Ridgeview", "555-0142", "Likes tea"], lines);
        Assert.Empty(PersonSharing.Theirs([]));
    }

    [Fact]
    public void AGoalIsSharedPersonByPersonAndSomeoneElsesSaysWhoseItIs()
    {
        static JsonObject Read(string json) => (JsonObject)JsonNode.Parse(json)!;
        var state = Read("""{ "name": "Redo the kitchen", "with": [{ "id": "", "name": "Jordan", "level": "together" }, { "id": "sam", "name": "Sam", "level": "" }] }""");
        Assert.Equal([("", "Jordan", "together"), ("sam", "Sam", "")], GoalSharing.With(state));
        Assert.Empty(GoalSharing.With(null));  // an older Delta
        Assert.Equal("""{"people":{"sam":"see"}}""", GoalSharing.Request([("", ""), ("sam", "see")]).ToJsonString());

        var goals = Read("""
            { "goals": [], "seen": { "4": "Shared with Jordan" }, "theirs": [{ "gid": "household:shared-goal:x", "whose": "Robin", "title": "Redo the kitchen", "together": true,
              "status": "paused", "targetDate": "2027-03-04", "steps": [{ "key": "a", "title": "Quotes", "due": null, "status": "done" }, { "key": "b", "title": "Sink", "due": null, "status": "open" },
                { "key": "c", "title": "Tiles", "due": "2027-01-09", "status": "open" }] }] }
            """);
        Assert.Equal(("Shared with Jordan", null, null), (GoalSharing.Seen(goals, 4), GoalSharing.Seen(goals, 5), GoalSharing.Seen([], 4)));
        var theirs = Assert.Single(GoalSharing.Theirs(goals));
        Assert.True(GoalSharing.Together(theirs));
        var today = new DateOnly(2027, 1, 2);
        Assert.Equal($"Robin's goal · by {GoalForm.Words(new DateOnly(2027, 3, 4), today)} · paused", GoalSharing.About(theirs, today));
        var steps = GoalSharing.Steps(theirs);
        Assert.Equal(["c", "b", "a"], steps.Select(s => (string?)s["key"]));
        Assert.Equal("""{"gid":"household:shared-goal:x","step":"c","done":true}""", GoalSharing.Mark(theirs, steps[0]).ToJsonString());
        Assert.Equal("""{"gid":"household:shared-goal:x","step":"a","done":false}""", GoalSharing.Mark(theirs, steps[2]).ToJsonString());
        Assert.Equal("""{"gid":"household:shared-goal:x","title":"Order it"}""", GoalSharing.Add(theirs, " Order it ").ToJsonString());
        Assert.Empty(GoalSharing.Theirs([]));
    }

    [Fact]
    public void OnlyAClearCommandTakesANotificationBack()
    {
        Assert.Equal("ws-household-leak", Withdrawn.Tag("command", "clear", """{"tag":"ws-household-leak"}"""));
        Assert.Null(Withdrawn.Tag("nudge", "clear", """{"tag":"ws-household-leak"}"""));
        Assert.Null(Withdrawn.Tag("command", "alarm", """{"tag":"ws-household-leak"}"""));
        Assert.Null(Withdrawn.Tag("command", "clear", "not json"));
        Assert.Null(Withdrawn.Tag("command", "clear", """{"tag":4}"""));
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Delta.Agent.Picture;
using Delta.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// Hiding from, and sharing with, some of the people at home and not others, with three people's Deltas: what one of them
/// doesn't see isn't in their lists, pages, chat or change log, and the rest have it as before.
/// </summary>
public sealed partial class HouseholdMembersTests
{
    [Fact]
    public async Task SomethingAtHomeCanBeHiddenFromOnePersonAndNotAnother()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var ct = cts.Token;
        await using var jordan = await APersonsDelta.StartAsync(Path.Combine(_dir, "jordan"));
        await using var robin = await APersonsDelta.StartAsync(Path.Combine(_dir, "robin"), "robin");
        await using var sam = await APersonsDelta.StartAsync(Path.Combine(_dir, "sam"), "sam");
        await using var household = await AWorkspace.StartAsync(Path.Combine(_dir, "household"), "household", jordan, ct);
        await using var personal = await AWorkspace.StartAsync(Path.Combine(_dir, "personal"), jordan.Options.DefaultWorkspace, jordan, ct);
        var mine = jordan.Options.DefaultWorkspace;
        jordan.Sign(personal.Instance, new WorkspaceSettings { Out = "full", Actions = "act" }, mine);
        var may = new Dictionary<string, string> { [Areas.Lists] = "change", [Areas.Shopping] = "change" };
        jordan.Sign(household.Instance, new WorkspaceSettings
        {
            Out = "full", Actions = "act", Members = new Dictionary<string, IReadOnlyDictionary<string, string>> { ["robin"] = may, ["sam"] = may },
        });
        var (own, house, now) = (personal.Get<Loops>(), household.Get<Loops>(), DateTimeOffset.Now);
        long Todo(Loops where, string who, string what)
        {
            using var viewing = Viewer.As(who);
            return where.Add(Loops.Mine, LoopSource.Manual, "", "someone", null, what, null, now, null)!.Value;
        }
        var party = Todo(house, "", "Plan the party");
        house.SetDoing(party, LoopDoing.Both, null);
        var robins = Todo(house, "robin", "Water the plants");
        long note, found;
        using (var db = EngineDb.Open(household.Get<DeltaOptions>()))
        {
            db.Captures.Add(new StoredCapture { Title = "Gift ideas", Text = "A silver ring", Status = CaptureStatus.Done, Created = now, At = now, AddedBy = "" });
            db.SaveChanges();
            note = db.Captures.Single().Id;
        }
        found = house.Add(Loops.Mine, LoopSource.Meeting, "", "someone", null, "Order the ring", null, now, Captures.SourceRef(note))!.Value;

        var share = new Delta.Door.HouseholdShare(jordan.Options, jordan.Hub, jordan.Http, NullLogger<Delta.Door.HouseholdShare>.Instance);
        Delta.Door.DoorPerson[] people = [new("robin", "Robin", robin.Url), new("sam", "Sam", sam.Url)];
        await Until(() => household.Instance.Settings.AccessOf("sam").Any, ct);
        await share.PassAsync(people, "", ct);
        foreach (var (who, id) in new[] { (robin, "robin"), (sam, "sam") })
        {
            Assert.Null(who.Invite.Join(id, Delta.Sealing.SealFormat.OwnerCheck(who.OwnerPub, "household")));
        }
        await share.PassAsync(people, "", ct);
        await Until(() => robin.Hub.Online("household") && sam.Hub.Online("household"), ct);
        foreach (var who in new[] { robin, sam })
        {
            who.Approve(household.Identity);
            who.Sign(null, new WorkspaceSettings { Out = "full", Actions = "act" });
        }

        ItemId Home(string kind, long id) => ItemId.Of("household", kind, id);
        static ItemId Id(string? gid) => ItemId.TryParse(gid, out var id) ? id : throw new Xunit.Sdk.XunitException($"No id: {gid}");
        bool Has(APersonsDelta who, ItemId id) => who.Picture.Get(id) is { Deleted: false, Content: not null };
        async Task<int> Status(APersonsDelta who, string page) => (await who.Forward.SendAsync("household", "GET", page, null, ct)).Status;
        async Task<string> Page(APersonsDelta who, string page, string place = "household") => (await who.Forward.SendAsync(place, "GET", page, null, ct)).Body?.ToJsonString() ?? "";
        var (partyId, robinsId, noteId, foundId) = (Home(RecordKinds.Loop, party), Home(RecordKinds.Loop, robins), Home(RecordKinds.Note, note), Home(RecordKinds.Loop, found));
        household.Poke();
        await Until(() => new[] { partyId, robinsId, noteId, foundId }.All(i => Has(jordan, i) && Has(robin, i) && Has(sam, i)) && jordan.Get<Shares>().Possible, ct);
        var (hides, shares, store) = (jordan.Get<Hides>(), jordan.Get<Shares>(), jordan.Get<ShareStore>());
        var day = DateTime.Today.AddDays(5).ToString("yyyy-MM-dd");
        Assert.Equal(["Robin", "Sam"], hides.Of(partyId.ToString())!.Others.Select(p => p.Name).Order());

        // ---- a to-do hidden from Sam: it stays at home, Robin still has it, and nothing waits for Sam's part
        var hidden = await hides.AskAsync(partyId.ToString(), new HideAsk(["sam"], day), ct);
        Assert.Equal((null, partyId.ToString()), (hidden.Error, hidden.Now));
        await Until(() => !Has(sam, partyId), ct);
        Assert.True(Has(robin, partyId) && Has(jordan, partyId));
        Assert.StartsWith("Hidden from Sam until", hides.Of(partyId.ToString())!.Text);
        Assert.Equal(["sam"], hides.Of(partyId.ToString())!.From!);
        await Until(() => robin.Get<Hides>().Of(partyId.ToString()) is { Mine: false, Text: { } t } && t.StartsWith("Hidden from Sam", StringComparison.Ordinal), ct);
        Assert.Equal(404, await Status(sam, $"/api/loops/{party}/whole"));
        Assert.DoesNotContain(sam.Loops.List(null, true), l => (string?)l["what"] == "Plan the party");
        Assert.Equal("For both of you", (string?)Assert.Single(robin.Loops.List(null, false), l => (string?)l["what"] == "Plan the party")["doingText"]);
        // Sam adds the same: it's another, and Sam's own.
        using (Viewer.As("sam"))
        {
            Assert.NotNull(house.Add(Loops.Mine, LoopSource.Manual, "", "someone", null, "Plan the party", null, now, null));
            Assert.Single(house.List(null), l => l.What == "Plan the party");
        }
        robin.Commands.Send(ItemCommand.New(partyId, "status", new JsonObject { ["status"] = "done" }));
        await Until(() => house.Source(party)!.Loop.Did.Contains("robin"), ct);
        Assert.Equal(LoopStatus.Open, house.Source(party)!.Loop.Status);
        jordan.Commands.Send(ItemCommand.New(partyId, "status", new JsonObject { ["status"] = "done" }));
        await Until(() => house.Source(party)!.Loop.Status == LoopStatus.Done, ct);
        jordan.Commands.Send(ItemCommand.New(partyId, "status", new JsonObject { ["status"] = "open" }));
        await Until(() => house.Source(party)!.Loop.Status == LoopStatus.Open, ct);

        // ---- someone else's: from Sam, but not from Robin, who added it
        Assert.Contains("can't be hidden from them", (await hides.AskAsync(robinsId.ToString(), new HideAsk(["robin"]), ct)).Error);
        Assert.Null((await hides.AskAsync(robinsId.ToString(), new HideAsk(["sam"]), ct)).Error);
        await Until(() => !Has(sam, robinsId), ct);
        Assert.True(Has(robin, robinsId));
        Assert.Null((await hides.AskAsync(robinsId.ToString(), new HideAsk(Show: true), ct)).Error);
        await Until(() => Has(sam, robinsId), ct);

        // ---- changed: from Robin instead, then from both (only Jordan's), then from Sam alone again
        Assert.Null((await hides.AskAsync(partyId.ToString(), new HideAsk(["robin"]), ct)).Error);
        await Until(() => Has(sam, partyId) && !Has(robin, partyId), ct);
        Assert.Equal("Hidden from Robin", hides.Of(partyId.ToString())!.Text);
        var away = await hides.AskAsync(partyId.ToString(), new HideAsk(["robin", "sam"], day), ct);
        Assert.Equal((null, mine), (away.Error, Id(away.Now).Owner));
        await Until(() => !Has(sam, partyId) && !Has(robin, partyId), ct);
        Assert.StartsWith("Hidden from Robin and Sam until", hides.Of(away.Now!)!.Text);
        // Its day comes: shared again with whoever saw it before.
        using (var db = DeltaDb.Open(jordan.Options))
        {
            db.Shares.Where(s => s.Until != null).ExecuteUpdate(s => s.SetProperty(x => x.Until, DateOnly.FromDateTime(DateTime.Today)));
        }
        await shares.PassAsync(ct);
        var again = Id(jordan.Picture.Records(RecordKinds.Loop, "household").Single(r => !r.Deleted && (string?)r.Content?["what"] == "Plan the party" && Has(jordan, r.Id)
            && r.Structure["hidden"] is not null).Id.ToString());
        await Until(() => Has(sam, again), ct);
        await Task.Delay(500, ct);
        Assert.False(Has(robin, again));
        away = await hides.AskAsync(again.ToString(), new HideAsk(Until: day), ct);
        var back = await hides.AskAsync(away.Now!, new HideAsk(["sam"]), ct);
        Assert.Equal((null, "household"), (back.Error, Id(back.Now).Owner));
        await Until(() => Has(robin, Id(back.Now)), ct);
        await Task.Delay(500, ct);
        Assert.False(Has(sam, Id(back.Now)));
        Assert.Empty(store.Hidden());

        // ---- a note, in chat: and the to-do found in it tells of it too
        var chat = jordan.Get<DeltaTools>();
        async Task<string> Say(string tool, object input) => await chat.RunAsync(tool, JsonSerializer.SerializeToElement(input).EnumerateObject().ToDictionary(p => p.Name, p => p.Value), ct);
        Assert.Contains("isn't who sees it", await Say(DeltaTools.HideTool, new { item = "gift ideas", from = "Alex" }));
        Assert.Contains("Hidden from Sam.", await Say(DeltaTools.HideTool, new { item = "gift ideas", from = "Sam" }));
        await Until(() => !Has(sam, noteId) && !Has(sam, foundId), ct);
        Assert.True(Has(robin, noteId) && Has(robin, foundId));
        Assert.Equal((404, 200), (await Status(sam, $"/api/captures/{note}"), await Status(robin, $"/api/captures/{note}")));
        Assert.DoesNotContain("Gift ideas", await Page(sam, "/api/captures"));
        Assert.Contains("\"from\":[\"sam\"]", await Page(robin, "/api/captures"));
        var notes = household.Get<Captures>();
        using (Viewer.As("sam"))
        {
            Assert.Null(notes.TextOf(note));
            Assert.Null(notes.Whole(note));
            Assert.False(notes.Delete(note));
            Assert.False(notes.Reread(note));
            Assert.Empty(await notes.SearchAsync("silver ring", 5, null, null, ct));
        }

        // ---- something to buy
        async Task<long> Buy(APersonsDelta who, string what) => (long)(await who.Forward.SendAsync("household", "POST", "/api/shopping", new JsonObject { ["name"] = what }, ct)).Body!["item"]!["id"]!;
        var candles = await Buy(jordan, "Birthday candles");
        var candlesId = Home(RecordKinds.Shopping, candles).ToString();
        Assert.Null((await hides.AskAsync(candlesId, new HideAsk(["sam"], day), ct)).Error);
        Assert.StartsWith("Hidden from Sam until", (await hides.OfAsync(candlesId, ct))!.Text);
        Assert.Null(await sam.Get<Hides>().OfAsync(candlesId, ct));
        Assert.DoesNotContain("candles", await Page(sam, "/api/shopping"));
        Assert.DoesNotContain("candles", await Page(sam, "/api/offline/lists"));
        Assert.Contains("candles", await Page(robin, "/api/shopping"));
        Assert.Contains("candles", await Page(robin, "/api/offline/lists"));
        Assert.Equal((404, 404), (await Status(sam, $"/api/shopping/{candles}/whole"),
            (await sam.Forward.SendAsync("household", "POST", $"/api/shopping/{candles}/status", new JsonObject { ["status"] = "bought" }, ct)).Status));
        // Sam wants some too: Sam's own item, which says nothing of the other.
        var added = (await sam.Forward.SendAsync("household", "POST", "/api/shopping", new JsonObject { ["name"] = "Birthday candles" }, ct)).Body!;
        Assert.False((bool)added["merged"]!);
        Assert.NotEqual(candles, (long)added["item"]!["id"]!);
        chat.Hear("Everyone can see the candles now");
        Assert.DoesNotContain("Failed", await Say(DeltaTools.HideTool, new { item = candlesId, show = true, said = "Everyone can see the candles now" }));
        Assert.Contains($"\"id\":{candles},", await Page(sam, "/api/shopping"));

        // ---- hidden from whoever runs the house: not in its change log for them either
        var ring = await Buy(robin, "Ring box");
        Assert.Null((await robin.Get<Hides>().AskAsync(Home(RecordKinds.Shopping, ring).ToString(), new HideAsk([""]), ct)).Error);
        Assert.DoesNotContain("Ring box", await Page(jordan, "/api/shopping"));
        Assert.DoesNotContain("Ring box", await Page(jordan, "/api/changes"));
        Assert.Contains("Birthday candles", await Page(jordan, "/api/changes"));
        Assert.Contains("Ring box", await Page(sam, "/api/shopping"));

        // ---- sharing one of Jordan's own with Robin only: it's never Sam's
        var visit = Todo(own, "", "Book the clown");
        var visitId = ItemId.Of(mine, RecordKinds.Loop, visit);
        personal.Poke();
        await Until(() => Has(jordan, visitId), ct);
        Assert.Contains("Pick someone", (await shares.ShareAsync(new ShareRequest(visitId.ToString(), Without: ["robin", "sam"]), ct)).Error);
        Assert.NotNull((await shares.ShareAsync(new ShareRequest(visitId.ToString(), "one", "sam", ["sam"]), ct)).Error);
        chat.Hear("Share the clown thing with Robin");
        Assert.Contains("is shared with Robin. Sam can't see it", await Say(DeltaTools.ShareTool, new { item = "clown", with = "Robin", who = "both", said = "Share the clown thing with Robin" }));
        var clown = house.List(null).Single(l => l.What == "Book the clown").Id;
        await Until(() => Has(robin, Home(RecordKinds.Loop, clown)), ct);
        var after = Todo(house, "", "Something for everyone");
        household.Poke();
        await Until(() => Has(sam, Home(RecordKinds.Loop, after)), ct);
        Assert.Null(sam.Picture.Get(Home(RecordKinds.Loop, clown)));
        using (Viewer.As("sam"))
        {
            Assert.DoesNotContain(house.List(null), l => l.What == "Book the clown");
        }
    }
}

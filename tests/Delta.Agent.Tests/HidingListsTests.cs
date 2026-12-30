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
/// Hiding a to-do, a note or something to buy at home from the others there, with two people's Deltas: what someone added
/// becomes only theirs and comes back on its day; what the house found itself is hidden where it is.
/// </summary>
public sealed partial class HouseholdMembersTests
{
    [Fact]
    public async Task WhatSomeoneAddedAtHomeIsOnlyTheirsWhileHiddenAndComesBackOnItsDay()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        var ct = cts.Token;
        await using var jordan = await APersonsDelta.StartAsync(Path.Combine(_dir, "jordan"));
        await using var robin = await APersonsDelta.StartAsync(Path.Combine(_dir, "robin"), "robin");
        await using var household = await AWorkspace.StartAsync(Path.Combine(_dir, "household"), "household", jordan, ct);
        await using var personal = await AWorkspace.StartAsync(Path.Combine(_dir, "personal"), jordan.Options.DefaultWorkspace, jordan, ct);
        var mine = jordan.Options.DefaultWorkspace;
        jordan.Sign(personal.Instance, new WorkspaceSettings { Out = "full", Actions = "act" }, mine);
        jordan.Sign(household.Instance, new WorkspaceSettings
        {
            Out = "full", Actions = "act",
            Members = new Dictionary<string, IReadOnlyDictionary<string, string>>
            {
                ["robin"] = new Dictionary<string, string> { [Areas.Lists] = "change", [Areas.Shopping] = "change" },
            },
        });
        var (own, house) = (personal.Get<Loops>(), household.Get<Loops>());
        var now = DateTimeOffset.Now;
        long Todo(string who, string what)
        {
            using var viewing = Viewer.As(who);
            return house.Add(Loops.Mine, LoopSource.Manual, "", "someone", null, what, null, now, null)!.Value;
        }
        long Found(string what, string mail) => house.Add(Loops.Mine, LoopSource.Email, "home@example.com", "Larkspur", null, what, null, now, mail)!.Value;
        var plan = Todo("", "Plan the party");
        house.SetDoing(plan, LoopDoing.One, "robin");
        var robins = Todo("robin", "Water the plants");
        var pickUp = Found("Sign for the parcel from Larkspur", "<ring@larkspur.example>");
        var pay = Found("Choose the engraving", "<engraving@larkspur.example>");
        var bill = Found("Send the meter reading", "<meter@utility.example>");
        var ring = household.Get<Packages>().Upsert(new PackageUpdate("", PackageCarrier.Other, "Larkspur Jewelers", "Silver ring", "LJ-20411",
            PackageStatus.InTransit, null, "", false, null, false, ""), now, PackageSource.Email, "<ring@larkspur.example>");
        long note;
        using (var db = EngineDb.Open(household.Get<DeltaOptions>()))
        {
            db.Captures.Add(new StoredCapture { Title = "Gift ideas", Text = "A silver ring", Status = CaptureStatus.Done, Created = now, At = now, AddedBy = "" });
            db.SaveChanges();
            note = db.Captures.Single().Id;
        }
        var share = new Delta.Door.HouseholdShare(jordan.Options, jordan.Hub, jordan.Http, NullLogger<Delta.Door.HouseholdShare>.Instance);
        Delta.Door.DoorPerson[] people = [new("robin", "Robin", robin.Url)];
        await Until(() => household.Instance.Settings.AccessOf("robin").Any, ct);
        await share.PassAsync(people, "", ct);
        Assert.Null(robin.Invite.Join("robin", Delta.Sealing.SealFormat.OwnerCheck(robin.OwnerPub, "household")));
        await share.PassAsync(people, "", ct);
        await Until(() => robin.Hub.Online("household"), ct);
        robin.Approve(household.Identity);
        robin.Sign(null, new WorkspaceSettings { Out = "full", Actions = "act" });

        ItemId Home(string kind, long id) => ItemId.Of("household", kind, id);
        static ItemId Id(string? gid) => ItemId.TryParse(gid, out var id) ? id : throw new Xunit.Sdk.XunitException($"No id: {gid}");
        bool Has(APersonsDelta who, ItemId id) => who.Picture.Get(id) is { Deleted: false, Content: not null };
        ItemId[] all = [Home(RecordKinds.Loop, plan), Home(RecordKinds.Loop, robins), Home(RecordKinds.Loop, pickUp), Home(RecordKinds.Loop, pay), Home(RecordKinds.Loop, bill), Home(RecordKinds.Note, note)];
        household.Poke();
        await Until(() => all.All(i => Has(robin, i) && Has(jordan, i)) && jordan.Get<Shares>().Possible, ct);
        var (hides, shares, store) = (jordan.Get<Hides>(), jordan.Get<Shares>(), jordan.Get<ShareStore>());
        var day = DateTime.Today.AddDays(5).ToString("yyyy-MM-dd");

        // ---- one Jordan added there: it leaves the house, with what the house logged of it
        Assert.Equal((false, true, "Robin"), (hides.Of(all[0].ToString())!.Mine, hides.Of(all[0].ToString())!.Leaves, hides.Of(all[0].ToString())!.Others.Single().Name));
        Assert.Contains("after today", (await hides.AskAsync(all[0].ToString(), new HideAsk(Until: DateTime.Today.ToString("yyyy-MM-dd")), ct)).Error);
        var hidden = await hides.AskAsync(all[0].ToString(), new HideAsk(Until: day), ct);
        Assert.Equal((null, mine), (hidden.Error, Id(hidden.Now).Owner));
        await Until(() => !Has(robin, all[0]) && Has(jordan, Id(hidden.Now)), ct);
        Assert.Single(own.List(null), l => l.What == "Plan the party");
        using (var db = LocalDb.Open(household.Get<DeltaOptions>()))
        {
            Assert.DoesNotContain(db.Changes.AsEnumerable(), c => $"{c.Name}{c.Before}{c.After}".Contains("party", StringComparison.Ordinal));
        }
        Assert.StartsWith("Hidden from Robin until", hides.Of(hidden.Now!)!.Text);
        Assert.NotEqual(200, (await robin.Forward.SendAsync("household", "GET", $"/api/loops/{plan}/whole", null, ct)).Status);

        // Its day comes: Robin's to do again, as it was. Only once.
        void ItsDay()
        {
            using var db = DeltaDb.Open(jordan.Options);
            db.Shares.Where(s => s.Until != null).ExecuteUpdate(s => s.SetProperty(x => x.Until, DateOnly.FromDateTime(DateTime.Today)));
        }
        await shares.PassAsync(ct);
        Assert.DoesNotContain(house.List(null), l => l.What == "Plan the party");
        ItsDay();
        await shares.PassAsync(ct);
        var back = Assert.Single(house.List(null), l => l.What == "Plan the party");
        Assert.Equal((LoopDoing.One, "robin"), (back.Doing, back.Doer));
        Assert.DoesNotContain(own.List(null), l => l.What == "Plan the party");
        Assert.Empty(store.Hidden());

        // ---- one Robin added isn't Jordan's to take
        Assert.Contains("Someone else added it", (await hides.AskAsync(all[1].ToString(), new HideAsk(), ct)).Error);
        Assert.Contains(house.List(null), l => l.What == "Water the plants");

        // ---- what the house found stays there, and isn't in Robin's
        Assert.Null((await hides.AskAsync(all[3].ToString(), new HideAsk(Until: day), ct)).Error);
        await Until(() => !Has(robin, all[3]) && hides.Of(all[3].ToString()) is { Mine: true, Text: not null }, ct);
        Assert.True(Has(jordan, all[3]) && Has(robin, all[4]));
        using (Viewer.As("robin"))
        {
            Assert.DoesNotContain(house.List(null), l => l.Id == pay);
            Assert.Null(house.Source(pay));
        }
        Assert.Equal(404, (await robin.Forward.SendAsync("household", "GET", $"/api/loops/{pay}/whole", null, ct)).Status);
        Assert.Equal(200, (await jordan.Forward.SendAsync("household", "GET", $"/api/loops/{pay}/whole", null, ct)).Status);
        robin.Commands.Send(ItemCommand.New(all[3], "delete"));
        robin.Commands.Send(ItemCommand.New(all[4], "status", new JsonObject { ["status"] = "done" }));
        await Until(() => house.Source(bill)!.Loop.Status == LoopStatus.Done, ct);
        Assert.Equal(LoopStatus.Open, house.Source(pay)!.Loop.Status);
        // A to-do from a hidden package's email tells of it too.
        Assert.True(Has(robin, all[2]));
        Assert.Null((await jordan.Forward.SendAsync("household", "POST", Hiding.PackagesPage, new JsonObject { ["kind"] = "package", ["id"] = $"{ring}" }, ct)).Problem);
        await Until(() => !Has(robin, all[2]), ct);
        Assert.True(Has(jordan, all[2]));
        Assert.Null((await hides.AskAsync(all[3].ToString(), new HideAsk(Show: true), ct)).Error);
        await Until(() => Has(robin, all[3]), ct);

        // ---- one Jordan had shared: Robin's copy goes, and the day shares it again
        var visit = own.Add(Loops.Mine, LoopSource.Email, "jordan@example.com", "Dr. Osei", null, "Book the visit", null, now, "<visit@clinic.example>")!.Value;
        personal.Poke();
        var visitId = ItemId.Of(mine, RecordKinds.Loop, visit);
        await Until(() => Has(jordan, visitId), ct);
        var shared = await shares.ShareAsync(new ShareRequest(visitId.ToString()), ct);
        await Until(() => Has(robin, Id(shared.Now)), ct);
        var taken = await hides.AskAsync(shared.Now!, new HideAsk(Until: day), ct);
        Assert.Equal((null, visitId.ToString()), (taken.Error, taken.Now));
        await Until(() => !Has(robin, Id(shared.Now)), ct);
        Assert.StartsWith("Hidden from Robin until", hides.Of(visitId.ToString())!.Text);
        // Done meanwhile: there's nothing to share again.
        own.SetStatus(visit, LoopStatus.Done);
        ItsDay();
        await shares.PassAsync(ct);
        Assert.Empty(store.Hidden());
        Assert.DoesNotContain(house.List(null), l => l.What == "Book the visit");

        // ---- a note, by asking in chat, and shown again by hand
        var chat = jordan.Get<DeltaTools>();
        async Task<string> Say(object input) => await chat.RunAsync(DeltaTools.HideTool, JsonSerializer.SerializeToElement(input).EnumerateObject().ToDictionary(p => p.Name, p => p.Value), ct);
        Assert.Contains("Hidden from Robin until", await Say(new { item = "gift ideas", until = day }));
        await Until(() => !Has(robin, all[5]), ct);
        Assert.Equal("Gift ideas", Assert.Single(personal.Get<Captures>().List(10)).Title);
        Assert.Empty(household.Get<Captures>().List(10));
        await Until(() => jordan.Picture.Records(RecordKinds.Note).Any(r => !r.Deleted && r.Id.Owner == mine), ct);
        chat.Hear("What gift ideas did I have?");
        Assert.StartsWith("Failed: still hidden", await Say(new { item = "gift ideas", show = true }));  // it takes Jordan's own words
        chat.Hear("Robin can see the gift ideas now");
        Assert.DoesNotContain("Failed", await Say(new { item = "gift ideas", show = true, said = "Robin can see the gift ideas now" }));
        Assert.Equal("Gift ideas", Assert.Single(household.Get<Captures>().List(10)).Title);
        Assert.Empty(store.Hidden());

        // ---- something to buy
        async Task<string> List(APersonsDelta who, string place) => (await who.Forward.SendAsync(place, "GET", "/api/shopping", null, ct)).Body!["groups"]!.ToJsonString();
        async Task<long> Buy(APersonsDelta who, string what) => (long)(await who.Forward.SendAsync("household", "POST", "/api/shopping", new JsonObject { ["name"] = what }, ct)).Body!["item"]!["id"]!;
        var candles = await Buy(jordan, "Birthday candles");
        var milk = await Buy(robin, "Oat milk");
        Assert.Contains("Someone else added it", (await hides.AskAsync(Home(RecordKinds.Shopping, milk).ToString(), new HideAsk(), ct)).Error);
        Assert.Contains("Hidden from Robin until", await Say(new { item = "birthday candles", until = day }));
        Assert.DoesNotContain("candles", await List(robin, "household"));
        Assert.Contains("milk", await List(robin, "household"));
        Assert.Contains("candles", await List(jordan, mine));
        using (var db = LocalDb.Open(household.Get<DeltaOptions>()))
        {
            Assert.DoesNotContain(db.Activity.AsEnumerable(), a => a.Ref.StartsWith($"shopping:{candles}:", StringComparison.Ordinal));
            Assert.DoesNotContain(db.Changes.AsEnumerable(), c => $"{c.Name}{c.Before}{c.After}".Contains("candles", StringComparison.Ordinal));
        }
        // "Got the candles": it's on the list only Jordan sees, and Robin's isn't told.
        Task<string> Got(string what) => chat.RunAsync("gotShopping", JsonSerializer.SerializeToElement(new { items = new[] { what } }).EnumerateObject().ToDictionary(p => p.Name, p => p.Value), ct);
        var matches = await Buy(jordan, "Long matches");
        Assert.Contains("Hidden from Robin", await Say(new { item = "long matches", until = day }));
        await chat.RefreshRemoteAsync();
        Assert.Contains("Checked off Long matches", await Got("matches"));
        Assert.DoesNotContain("matches", await List(jordan, mine));
        Assert.StartsWith("Failed", await Got("caviar"));
        ItsDay();
        await shares.PassAsync(ct);
        Assert.Contains("candles", await List(robin, "household"));
        Assert.DoesNotContain("candles", await List(jordan, mine));
        Assert.DoesNotContain("matches", await List(robin, "household"));  // bought meanwhile
        Assert.Empty(store.Hidden());
    }
}

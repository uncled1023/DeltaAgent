using Delta.Agent.Data;
using Delta.Agent.Picture;
using Delta.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// Someone's own packages shared at home: each of the others sees that something's coming, or what it is, or nothing; it follows
/// the original; whoever sees one can say they have it; and one can be kept from someone who sees the rest.
/// </summary>
public sealed partial class HouseholdMembersTests
{
    private static long NewPackage(DeltaOptions options, string store, string items, string tracking = "", string order = "", PackageStatus status = PackageStatus.InTransit)
    {
        var now = DateTimeOffset.Now;
        using var db = EngineDb.Open(options);
        var p = new StoredPackage
        {
            Key = tracking.Length > 0 ? tracking : $"{store}-{items}", Store = store, Items = items, Tracking = tracking, OrderRef = order, Status = status, State = PackageState.Active,
            Carrier = PackageCarrier.Ups, Expected = Days.Today.AddDays(2), Detail = $"{store} says {items} is coming", Created = now, Updated = now, StatusAt = now,
        };
        db.Packages.Add(p);
        db.SaveChanges();
        return p.Id;
    }

    [Fact]
    public async Task APackageOfSomeonesOwnIsSeenAtHomeAsFarAsTheySayAndWhoeverSeesItCanTakeItIn()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = cts.Token;
        await using var jordan = await APersonsDelta.StartAsync(Path.Combine(_dir, "jordan"));
        await using var robin = await APersonsDelta.StartAsync(Path.Combine(_dir, "robin"), "robin");
        await using var household = await AWorkspace.StartAsync(Path.Combine(_dir, "household"), "household", jordan, ct);
        await using var robins = await AWorkspace.StartAsync(Path.Combine(_dir, "robins"), robin.Options.DefaultWorkspace, robin, ct);
        var mine = robin.Options.DefaultWorkspace;
        robin.Sign(robins.Instance, new WorkspaceSettings { Out = "full", Actions = "act" }, mine);
        // Robin may see deliveries at home, and nothing else.
        jordan.Sign(household.Instance, new WorkspaceSettings
        {
            Out = "full", Actions = "act",
            Members = new Dictionary<string, IReadOnlyDictionary<string, string>> { ["robin"] = new Dictionary<string, string> { [Areas.Shopping] = "see" } },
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
        await Until(() => robin.Sharing.Among("household", Areas.Shopping).Count > 0, ct);

        var engine = robins.Get<DeltaOptions>();
        var boots = NewPackage(engine, "Trailhead", "Hiking boots", "1Z999AA10123456784", "T-1001");
        var gift = NewPackage(engine, "Etsy", "Engraved lantern", order: "E-77");
        robins.Get<Publisher>().Resend();
        List<Package> Own() => [.. robin.Get<Others>().Packages().Where(x => x.Gid.Owner == mine).Select(x => x.Package)];
        await Until(() => Own().Count == 2, ct);

        var shares = robin.Get<DeliveryShares>();
        var bootsGid = ItemId.Of(mine, RecordKinds.Package, boots);
        var giftGid = ItemId.Of(mine, RecordKinds.Package, gift);
        List<(Package Package, ItemId Gid, bool Sealed)> Theirs() => [.. jordan.Get<Others>().Packages().Where(x => x.Package.Theirs is not null)];
        static DeliveryShareRequest To(string? level) => new(new() { [""] = level });

        // ---- nothing until it's picked, and only what makes sense
        Assert.Empty(Theirs());
        Assert.Equal((null, ""), ((string?)shares.State()["why"], (string?)shares.State()["with"]![0]!["level"]));
        Assert.Contains("Say for each", (await shares.ChooseAsync(To("everything"), ct)).Error);
        Assert.Contains("isn't someone at home", (await shares.ChooseAsync(new DeliveryShareRequest(new() { ["sam"] = "coming" }), ct)).Error);
        Assert.Contains("isn't one of your own", (await shares.ChooseAsync("household:package:1", To("coming"), ct)).Error);
        Assert.Null(shares.StateOf(bootsGid));

        // ---- one of them: that something's coming. Not even the house has more
        Assert.Null((await shares.ChooseAsync(bootsGid.ToString(), To("coming"), ct)).Error);
        await Until(() => Theirs().Count == 1, ct);
        var seen = Theirs()[0].Package;
        Assert.Equal(("", "", "", "", "", "Robin's package", Days.Today.AddDays(2)), (seen.Store, seen.Items, seen.Tracking, seen.OrderRef, seen.Detail, seen.What, seen.Expected));
        using (var db = EngineDb.Open(household.Get<DeltaOptions>()))
        {
            var kept = string.Join("|", db.SharedPackages.AsNoTracking().Select(p => p.Given));
            Assert.All(new[] { "Trailhead", "boots", "1Z999", "T-1001", mine + ":" }, said => Assert.DoesNotContain(said, kept));
        }
        var card = jordan.Get<PackagesView>().Card(Theirs()[0], Days.Today);
        Assert.Equal(("Robin's package", "Robin", false), ((string?)card["title"], (string?)card["whose"], (bool)card["shareable"]!));
        Assert.Null(jordan.Get<Hides>().Of(Theirs()[0].Gid.ToString()));  // Robin's to hide, not Jordan's
        Assert.Empty(robin.Get<Others>().Packages().Where(x => x.Package.Theirs is not null));  // never one's own
        Assert.StartsWith("Shared with", shares.Sayer()(Own().Single(p => p.Store == "Trailhead"), bootsGid).Seen);

        // ---- all of them, with what they are: what was picked for one stays, and a new one comes along
        Assert.Null((await shares.ChooseAsync(To("details"), ct)).Error);
        await Until(() => Theirs().Count == 2, ct);
        Assert.Equal(["", "Etsy"], Theirs().Select(x => x.Package.Store).Order());
        Assert.Null((await shares.ChooseAsync(bootsGid.ToString(), To("details"), ct)).Error);
        await Until(() => Theirs().Any(x => x.Package.What == "Robin's Trailhead: Hiking boots"), ct);
        NewPackage(engine, "Chewy", "Dog food", "1Z999AA10123456785");
        robins.Poke();
        await Until(() => Own().Count == 3, ct);
        await shares.PassAsync(ct, force: true);
        await Until(() => Theirs().Count == 3, ct);

        // ---- the gift is kept from Jordan, by what it is: its next email, under another number, doesn't tell
        Assert.Contains("isn't someone who sees it", await shares.HideAsync(giftGid, new HideAsk(["sam"]), ct));
        Assert.Null((await robin.Get<Hides>().AskAsync(giftGid.ToString(), new HideAsk([""]), ct)).Error);
        await Until(() => Theirs().Count == 2 && Theirs().All(x => x.Package.Store != "Etsy"), ct);
        Assert.True(robin.Get<Hides>().Of(giftGid.ToString())!.Mine);
        NewPackage(engine, "Etsy (LanternLane)", "1 item: engraved lantern", "1Z999AA10123456786");
        robins.Poke();
        await Until(() => Own().Count == 4, ct);
        await shares.PassAsync(ct, force: true);
        Assert.StartsWith("Hidden from", shares.Sayer()(Own().Single(p => p.Tracking.EndsWith('6')), giftGid).Seen);
        using (var db = EngineDb.Open(household.Get<DeltaOptions>()))
        {
            Assert.Equal(2, db.SharedPackages.Count());
        }

        // ---- the house's chat tool says whose it is, to the one who asks only
        async Task<string> Ask(string? who, string tool, object input)
        {
            using var viewing = Viewer.As(who);
            return await household.Get<DeltaTools>().RunAsync(tool, Input(input), ct);
        }
        Assert.Contains("Robin's", await Ask("", "packages", new { about = "boots" }));
        Assert.DoesNotContain("boots", await Ask("robin", "packages", new { }));
        Assert.DoesNotContain("boots", await Ask(null, "packages", new { }));

        // ---- Jordan has it: Robin's Delta marks it, and says who
        var got = jordan.Get<DeliveryShares>().GotTheirsAsync(Theirs().Single(x => x.Package.Store == "Trailhead").Gid, ct);
        while (!got.IsCompleted)
        {
            await shares.ArrivedAsync(ct);
            await Task.Delay(100, ct);
        }
        Assert.Equal("", await got);
        Assert.Equal(PackageState.PickedUp, robins.Get<Packages>().Get(boots)!.State);
        Assert.Contains(robins.Get<Packages>().Events(boots), e => e.Detail.EndsWith("picked it up", StringComparison.Ordinal) && !e.Detail.StartsWith("You", StringComparison.Ordinal));
        await Until(() => Theirs().Single(x => x.Package.Store == "Trailhead").Package.State == PackageState.PickedUp, ct);
        Assert.Null(await jordan.Get<DeliveryShares>().GotTheirsAsync(bootsGid, ct));  // not one that someone shares

        // the same by chat, in Jordan's words
        var dogFood = jordan.Get<DeltaTools>().RunAsync("pickedUp", Input(new { match = "dog food" }), ct);
        while (!dogFood.IsCompleted)
        {
            await shares.ArrivedAsync(ct);
            await Task.Delay(100, ct);
        }
        Assert.Contains("Delta knows", await dogFood);
        await Until(() => Own().Single(p => p.Store == "Chewy").State == PackageState.PickedUp, ct);

        // ---- in chat: only with Robin's words
        var chat = robin.Get<DeltaTools>();
        Assert.True(Offers(chat, DeltaTools.ShareDeliveryTool));
        Assert.StartsWith("Failed: not shared", await chat.RunAsync(DeltaTools.ShareDeliveryTool, Input(new { package = "all", said = "share all my packages" }), ct));
        chat.Hear("share all my packages, but not what they are");
        Assert.Contains("without saying what", await chat.RunAsync(DeltaTools.ShareDeliveryTool, Input(new { package = "all", said = "share all my packages" }), ct));
        await Until(() => Theirs().Any(x => x.Package is { Store: "", Carrier: PackageCarrier.Ups }), ct);
        Assert.DoesNotContain(Theirs(), x => x.Package.Store == "Chewy");

        // ---- and all of it goes when it's stopped
        Assert.Contains("aren't shared", await chat.RunAsync(DeltaTools.ShareDeliveryTool, Input(new { package = "all", stop = true }), ct));
        Assert.Null((await shares.ChooseAsync(bootsGid.ToString(), To(""), ct)).Error);
        await Until(() => Theirs().Count == 0, ct);
        using var gone = EngineDb.Open(household.Get<DeltaOptions>());
        Assert.Equal(0, gone.SharedPackages.Count());
    }

    private static HandedPackage HandedOne(string key, Dictionary<string, string> levels) =>
        new(key, levels, PackageCarrier.Ups, PackageStatus.InTransit, PackageState.Active, Days.Today.AddDays(1), "", false, null, null, null, false, DateTimeOffset.Now,
            "Etsy", "Lantern", "E-77", "1Z1", "Shipped");

    [Fact]
    public async Task EachPersonSeesOfAPackageWhatTheyWereGivenAndNobodyElseCanTakeItIn()
    {
        var house = new HouseDeliveries(new DeltaOptions { DataDirectory = _dir, Engine = true }, p => p switch { "" => "Jordan", "robin" => "Robin", "sam" => "Sam", _ => null })
        {
            Reach = TimeSpan.FromMilliseconds(300),
        };
        Assert.NotNull(house.Take("robin", new SharedDeliveriesRequest([HandedOne("a", []), HandedOne("a", [])])));
        Assert.Null(house.Take("robin", new SharedDeliveriesRequest([HandedOne("a", new() { [""] = "details", ["sam"] = "coming", ["robin"] = "details", ["tam"] = "everything" })])));
        Assert.Equal(("Etsy", "1Z1"), (Assert.Single(house.For("")).Package.Store, house.For("")[0].Package.Tracking));
        Assert.Equal((null, null, null, null, null), Assert.Single(house.For("sam")).Package is var p ? (p.Store, p.Items, p.OrderRef, p.Tracking, p.Detail) : default);
        Assert.Empty(house.For("robin"));
        Assert.Empty(house.For("tam"));

        Assert.Contains("isn't shared", await house.GotAsync("tam", new DeliveryAskRequest("robin", "a"), default));
        var asked = house.GotAsync("sam", new DeliveryAskRequest("robin", "a"), default);
        var id = Assert.Single(house.Asks.Asked("robin"));
        Assert.Contains("nothing was changed", await asked);
        Assert.Null(house.Asks.Start("robin", id));  // nobody waits any more: never marked later

        house.Keep(["sam"]);
        Assert.Empty(house.For(""));
    }

    [Fact]
    public void ASharedPackageIsKnownByWhatItIsNotByItsNumberAlone()
    {
        static Package P(string store, string items, string tracking = "", string order = "") => new HandedPackage("k", [], PackageCarrier.Ups, PackageStatus.InTransit, PackageState.Active,
            null, "", false, null, null, null, false, DateTimeOffset.Now, store, items, order, tracking).ToPackage("", "", true) with { Theirs = null };
        var shared = new StoredPackageShare { Level = "details", Gid = "personal:package:4", Store = "Chewy", Items = "Dog food", OrderRef = "C-1" };
        Assert.True(shared.Is(P("Chewy.com", "Dog food", "1Z1", "C-1"), "personal:package:9"));  // read again: another number
        Assert.True(shared.Is(P("Chewy", "Dog food", "1Z1"), "personal:package:4"));
        Assert.False(shared.Is(P("Chewy", "Dog food", "1Z2", "C-2"), "personal:package:9"));  // next month's isn't shared by itself
        Assert.False(shared.Is(P("Etsy", "Lantern"), "personal:package:4"));  // the number is another's by now
        var hidden = new StoredPackageShare { Level = "", Gid = "personal:package:4", Store = "Etsy", Items = "Engraved lantern" };
        Assert.True(hidden.Hides(P("Etsy (LanternLane)", "engraved lantern, brass", "1Z3"), "personal:package:9"));
        Assert.False(hidden.Hides(P("Etsy", "Wool socks", "1Z4"), "personal:package:9"));
    }
}

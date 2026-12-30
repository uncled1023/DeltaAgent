using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Agent.Data;
using Delta.Agent.Picture;
using Delta.Workspaces;
using Delta.Workspaces.Spoke;
using Delta.Agent.Compartments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>Hiding a delivery or a plan at home from someone (docs/architecture/household.md, "Surprises"), with two people's Deltas.</summary>
public sealed partial class HouseholdMembersTests
{
    [Fact]
    public async Task WhatsHiddenFromSomeoneIsNowhereInTheirDeltaAndEveryoneElseStillHasIt()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        var ct = cts.Token;
        await using var jordan = await APersonsDelta.StartAsync(Path.Combine(_dir, "jordan"));
        await using var robin = await APersonsDelta.StartAsync(Path.Combine(_dir, "robin"), "robin");
        await using var household = await AWorkspace.StartAsync(Path.Combine(_dir, "household"), "household", jordan, ct);
        jordan.Sign(household.Instance, new WorkspaceSettings
        {
            Out = "full", Actions = "act",
            Members = new Dictionary<string, IReadOnlyDictionary<string, string>> { ["robin"] = new Dictionary<string, string> { [Areas.Shopping] = "change", [Areas.Calendars] = "change" } },
        });
        var packages = household.Get<Packages>();
        var now = DateTimeOffset.Now;
        long Order(string store, string items, string order, string mail) => packages.Upsert(new PackageUpdate("", PackageCarrier.Other, store, items, order,
            PackageStatus.InTransit, null, "", false, null, false, ""), now, PackageSource.Email, mail);
        var ring = Order("Larkspur Jewelers", "Silver ring", "LJ-20411", "<ring@larkspur.example>");
        var hose = Order("Ridgeview Hardware", "Garden hose", "RH-55102", "<hose@hardware.example>");
        var trips = household.Get<Itineraries>();
        var evening = DateTime.Today.AddDays(9).AddHours(19);
        var dinner = trips.Add(new BookingEdit(BookingKind.Event, null, null, "Surprise dinner at Bellweather", null, $"{evening:yyyy-MM-ddTHH:mm}", null, null, null, null, null));
        var show = trips.Add(new BookingEdit(BookingKind.Event, null, null, "Choir concert", null, $"{evening.AddDays(1):yyyy-MM-ddTHH:mm}", null, null, null, null, null));
        // A finding and a notification about the package, as the watchtower makes them.
        var insights = household.Get<Insights>();
        insights.Report([InsightKind.PackageProblem], [new Insight($"package-problem:{ring}:exception", InsightKind.PackageProblem, InsightSeverity.Soon, "It is delayed", "Look at its tracking")]);
        var finding = insights.Active().Single().Id;
        household.Get<Outbox>().Add(NotificationKind.Nudge, "A package is delayed", "Look at its tracking", "late", subject: ItemId.Of("household", RecordKinds.Insight, finding).ToString());
        household.Poke();

        var share = new Delta.Door.HouseholdShare(jordan.Options, jordan.Hub, jordan.Http, NullLogger<Delta.Door.HouseholdShare>.Instance);
        Delta.Door.DoorPerson[] people = [new("robin", "Robin", robin.Url)];
        await Until(() => household.Instance.Settings.AccessOf("robin").Any, ct);
        await share.PassAsync(people, "", ct);
        Assert.Null(robin.Invite.Join("robin", Delta.Sealing.SealFormat.OwnerCheck(robin.OwnerPub, "household")));
        await share.PassAsync(people, "", ct);
        await Until(() => robin.Hub.Online("household"), ct);
        robin.Approve(household.Identity);
        robin.Sign(null, new WorkspaceSettings { Out = "full", Actions = "act" });

        ItemId Id(string kind, long id) => ItemId.Of("household", kind, id);
        bool Has(APersonsDelta who, ItemId id) => who.Picture.Get(id) is { Deleted: false };
        var notify = Id(RecordKinds.Insight, 0) with { Local = $"notify-{household.Get<Outbox>().Since(now.AddDays(-1)).Single().Id}" };
        ItemId[] secret = [Id(RecordKinds.Package, ring), Id(RecordKinds.Insight, finding), notify];
        await Until(() => secret.All(i => Has(robin, i)) && Has(robin, Id(RecordKinds.Booking, dinner)) && Has(jordan, Id(RecordKinds.Booking, dinner)), ct);

        // Jordan hides both from Robin: gone from Robin's, still on Jordan's, which says so.
        var hides = jordan.Get<Hides>();
        Assert.Equal(["Robin"], hides.Of(secret[0].ToString())!.Others.Select(p => p.Name));
        Assert.Null((await hides.AskAsync(secret[0].ToString(), new HideAsk(Until: DateTime.Today.AddDays(5).ToString("yyyy-MM-dd")), ct)).Error);
        Assert.Null((await hides.AskAsync(Id(RecordKinds.Booking, dinner).ToString(), new HideAsk(["robin"]), ct)).Error);
        await Until(() => secret.All(i => !Has(robin, i)) && !Has(robin, Id(RecordKinds.Booking, dinner)), ct);
        Assert.All(secret, i => Assert.True(Has(jordan, i)));
        Assert.True(Has(robin, Id(RecordKinds.Package, hose)) && Has(robin, Id(RecordKinds.Booking, show)));
        await Until(() => hides.Of(secret[0].ToString()) is { Mine: true, Text: { } t } && t.StartsWith("Hidden from Robin until", StringComparison.Ordinal), ct);

        // Nor in what Robin's Delta asks: chat's tools and the pages, whatever the number; nor may Robin change it.
        async Task<string> Tool(APersonsDelta who, string tool) => (await who.Hub.CallAsync("household", "tool", new JsonObject { ["tool"] = tool, ["input"] = new JsonObject() }, ct)).Result!.ToJsonString();
        var asked = await Tool(robin, "packages");
        Assert.Contains("hose", asked);
        Assert.DoesNotContain("ring", asked.Replace("string", ""), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Larkspur", asked);
        Assert.Contains("ring", await Tool(jordan, "packages"));
        Assert.DoesNotContain("Bellweather", await Tool(robin, "trips"));
        Assert.Contains("Bellweather", await Tool(jordan, "trips"));
        Assert.Equal(404, (await robin.Forward.SendAsync("household", "GET", $"/api/packages/{ring}", null, ct)).Status);
        Assert.Equal(200, (await jordan.Forward.SendAsync("household", "GET", $"/api/packages/{ring}", null, ct)).Status);
        Assert.Equal(404, (await robin.Forward.SendAsync("household", "GET", $"/api/bookings/{dinner}/edit", null, ct)).Status);
        Assert.Equal(404, (await robin.Forward.SendAsync("household", "DELETE", $"/api/bookings/{dinner}", null, ct)).Status);
        var tried = await robin.Forward.SendAsync("household", "POST", Hiding.PackagesPage, new JsonObject { ["kind"] = "package", ["id"] = $"{ring}", ["show"] = true }, ct);
        Assert.Equal(400, tried.Status);
        Assert.DoesNotContain("hid", tried.Body!.ToJsonString());  // not even that there's something hidden

        // Its next email doesn't bring it back, with a tracking number it didn't have, nor when everything is numbered anew.
        packages.Upsert(new PackageUpdate("1Z999AA10123456784", PackageCarrier.Ups, "Larkspur Jewelers", "Silver ring", "LJ-20411",
            PackageStatus.OutForDelivery, null, "", false, null, false, ""), now.AddMinutes(1), PackageSource.Email, "<ring-2@larkspur.example>");
        household.Poke();
        await Until(() => (string?)jordan.Picture.Get(secret[0])?.Structure["status"] == "outForDelivery", ct);
        await robin.Get<EngineForward>().SendAsync("household", "GET", $"/api/packages/{hose}", null, ct);
        Assert.False(Has(robin, secret[0]));

        // Robin hides something from Jordan, who runs it all: gone from Jordan's too.
        var theirs = robin.Get<Hides>();
        Assert.Null((await theirs.AskAsync(Id(RecordKinds.Package, hose).ToString(), new HideAsk(), ct)).Error);
        await Until(() => !Has(jordan, Id(RecordKinds.Package, hose)), ct);
        Assert.True(Has(robin, Id(RecordKinds.Package, hose)));
        Assert.DoesNotContain("hose", await Tool(jordan, "packages"));

        // Its day comes, or Jordan shows it: Robin has it again.
        using (var db = EngineDb.Open(household.Get<DeltaOptions>()))
        {
            db.Hidden.Where(h => h.Title.Contains("ring")).ExecuteUpdate(s => s.SetProperty(h => h.Until, DateOnly.FromDateTime(DateTime.Today)));
        }
        Assert.Null((await hides.AskAsync(Id(RecordKinds.Booking, dinner).ToString(), new HideAsk(Show: true), ct)).Error);
        await Until(() => Has(robin, secret[0]) && Has(robin, Id(RecordKinds.Booking, dinner)), ct);
    }

    [Fact]
    public void AnEventIsHiddenInRecordsFindingsAndWhatHomeAssistantSays()
    {
        var options = new DeltaOptions { DataDirectory = _dir };
        var start = new DateTimeOffset(2027, 1, 8, 19, 0, 0, TimeSpan.Zero);
        using (var db = EngineDb.Open(options))
        {
            db.Hidden.Add(new HiddenThing { Kind = RecordKinds.Event, Title = "Surprise dinner", Start = start, By = "", From = ["robin"], Created = start });
            db.Hidden.Add(new HiddenThing { Kind = RecordKinds.Event, Title = "Choir concert", Start = start, By = "", Until = DateOnly.FromDateTime(DateTime.Today), Created = start });
            db.SaveChanges();
        }
        PictureRecord Event(string title) => new(ItemId.Of("household", RecordKinds.Event, 1), new JsonObject { ["startUtc"] = start.ToUnixTimeMilliseconds() },
            new JsonObject { ["title"] = title }, Label.None, null);
        var robin = HiddenSet.Of(options, "robin");
        Assert.True(robin.Hides(Event("Surprise dinner"), _ => null));
        Assert.False(robin.Hides(Event("Dentist"), _ => null));
        Assert.False(robin.Hides(Event("Choir concert"), _ => null));  // its day has come
        Assert.True(robin.HidesFinding("conflict:1", "Two things at 7 PM", "Surprise dinner and the dentist"));
        Assert.True(robin.Tells("calendar.family: Surprise Dinner, 7:00 PM"));
        Assert.False(HiddenSet.Of(options, "").Any);
        Assert.False(HiddenSet.Of(options, "sam").Any);
        Assert.False(HiddenSet.Of(options).Any);  // the workspace's own work sees everything
        using (Viewer.As("robin"))
        {
            Assert.True(HiddenSet.Of(options).HidesPlan("Surprise dinner", start.AddDays(2)));
        }
    }

    [Fact]
    public void APlanIsTheSameOneMovedOrToldAnotherWay()
    {
        var at = new DateTimeOffset(2027, 1, 8, 19, 0, 0, TimeSpan.Zero);
        var hidden = new HiddenThing { Kind = RecordKinds.Event, Title = "Surprise dinner at Bellweather", Start = at };
        Assert.True(hidden.Is("Surprise Dinner at Bellweather!", at.AddDays(3)));
        Assert.True(hidden.Is("Reservation: Bellweather", at.AddMinutes(30)));
        Assert.False(hidden.Is("Dinner with Sam", at));
        Assert.False(hidden.Is("Bellweather brunch", at.AddDays(1)));
        Assert.True(new HiddenThing { By = "robin" }.HidesFrom(""));
        Assert.False(new HiddenThing { By = "robin", From = ["sam"] }.HidesFrom(""));
        Assert.False(new HiddenThing { By = "" }.HidesFrom(""));
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Delta.Agent.Picture;
using Delta.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>Hiding one transaction of an account shared at home from one person there: they get neither it nor a total that has it. Amounts are made up.</summary>
public sealed partial class HouseholdMembersTests
{
    [Fact]
    public async Task ATransactionHiddenFromOnePersonIsInNothingTheyGet()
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
        jordan.Sign(household.Instance, new WorkspaceSettings
        {
            Out = "full", Actions = "act", Members = new Dictionary<string, IReadOnlyDictionary<string, string>>
            {
                ["robin"] = new Dictionary<string, string> { [Areas.Money] = "change" }, ["sam"] = new Dictionary<string, string> { [Areas.Money] = "see" },
            },
        });
        var today = DateOnly.FromDateTime(DateTime.Today);
        var joint = new MonarchAccount("a1", "Checking (...1111)", "Checking", "Harbor", 2400, "joint");
        MonarchTransaction[] bought =
        [
            new("t1", today, "Silver Lane", "m3", -900, "Gifts", joint.Name, true),
            new("t2", today, "Corner Market", "m1", -52.10, "Groceries", joint.Name, false),
            new("t3", today, "Card Shop", "m4", -20, "Gifts", joint.Name, false),
        ];
        MonarchBudgetLine[] budget = [new(null, "Groceries", "Food", BudgetLineType.Expense, 400, 52.10, null), new(null, "Gifts", "Fun", BudgetLineType.Expense, 100, 920, null)];
        Synced(personal.Get<DeltaOptions>(), [joint], bought, budget);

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
        await Until(() => jordan.Sharing.Among("household", Areas.Money).Count == 2 && robin.Sharing.Among("household", Areas.Money).Count == 2
            && sam.Sharing.Among("household", Areas.Money).Count == 2, ct);
        var house = household.Get<MonarchData>();
        Assert.Null((await jordan.Get<MoneyShares>().ChooseAsync(new MoneyShareRequest(mine, ["a1"], true), ct)).Error);
        await Until(() => house.Transactions(DateOnly.MinValue).Count == 3 && house.Budget().Count == 2, ct);
        async Task<string> Page(APersonsDelta who, string page) => (await who.Forward.SendAsync("household", "GET", page, null, ct)).Body?.ToJsonString() ?? "";
        async Task<string> Says(string who, string tool, string input = "{}")
        {
            using var viewing = Viewer.As(who);
            return await household.Get<DeltaTools>().RunAsync(tool, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(input)!, ct);
        }
        var finding = MonarchData.DoubleCharges([bought[0] with { Pending = false }, bought[0] with { Id = "t0", Pending = false }], DateTimeOffset.Now);
        Assert.Single(finding);
        household.Get<Insights>().Report([InsightKind.Money], finding);
        household.Poke();
        bool Finds(APersonsDelta who) => who.Picture.Records(RecordKinds.Insight, "household").Any(r => !r.Deleted && (string?)r.Structure["key"] == finding[0].Key);
        await Until(() => Finds(robin) && Finds(sam), ct);

        // ---- in words, as chat finds it; from Robin alone
        var hides = jordan.Get<Hides>();
        Assert.Contains("Silver", await Page(robin, "/api/transactions"));
        var found = Assert.Single(await hides.FindAsync("silver", false, ct));
        Assert.Equal("household:transaction:t1", found.Id.ToString());
        Assert.Equal(["Robin", "Sam"], (await hides.OfAsync(found.Id.ToString(), ct))!.Others.Select(p => p.Name).Order());
        Assert.Null((await hides.AskAsync(found.Id.ToString(), new HideAsk(["robin"]), ct)).Error);
        Assert.Equal("Hidden from Robin", (await hides.OfAsync(found.Id.ToString(), ct))!.Text);

        async Task Gone(string merchant)
        {
            foreach (var page in new[] { "/api/transactions", "/api/spending", "/api/cashplan", "/api/budget" })
            {
                var seen = await Page(robin, page);
                Assert.DoesNotContain(merchant, seen);
                Assert.DoesNotContain("920", seen);
            }
            foreach (var input in new[] { """{"view":"transactions","search":"silver"}""", """{"view":"spending"}""", """{"view":"income"}""" })
            {
                var said = await Says("robin", "moneyHistory", input);
                Assert.DoesNotContain(merchant + " $", said);
                Assert.DoesNotContain("$972", said);
                Assert.Contains("Some items are hidden", said);
            }
        }
        await Gone("Silver Lane");
        Assert.Contains("\"actual\":20", await Page(robin, "/api/budget"));
        Assert.Contains("$20.00 of $100.00", await Says("robin", "finances", """{"about":"budget"}"""));
        Assert.Contains("\"someHidden\":true", await Page(robin, "/api/cashplan"));
        Assert.Equal(404, (await robin.Forward.SendAsync("household", "GET", "/api/transactions/t1", null, ct)).Status);
        await Until(() => !Finds(robin), ct);
        Assert.True(Finds(sam));
        // Sam still has it, and is told who hasn't; nobody else's totals changed.
        Assert.Contains("\"from\":[\"robin\"]", await Page(sam, "/api/transactions"));
        Assert.Contains("\"actual\":920", await Page(sam, "/api/budget"));
        Assert.Contains("\"someHidden\":false", await Page(sam, "/api/cashplan"));
        Assert.Contains("\"actual\":920", await Page(jordan, "/api/budget"));
        Assert.Equal(3, house.Transactions(DateOnly.MinValue).Count);  // the checks see everything
        // Robin can't find it by its id, nor Sam, who may only look, hide or show anything.
        Assert.NotNull((await robin.Get<Hides>().AskAsync(found.Id.ToString(), new HideAsk(Show: true), ct)).Error);
        Assert.NotNull((await sam.Get<Hides>().AskAsync(found.Id.ToString(), new HideAsk(["robin"]), ct)).Error);

        // ---- it posts, with a new number and the tip on it: still hidden
        Synced(personal.Get<DeltaOptions>(), [joint], [bought[0] with { Id = "t9", Amount = -950, Date = today.AddDays(1), Pending = false }, bought[1], bought[2]], budget);
        await jordan.Get<MoneyShares>().PassAsync(ct, force: true);
        Assert.Contains(house.Transactions(DateOnly.MinValue), t => t.Id == "t9");
        await Gone("Silver Lane");

        // ---- shown again: only by Jordan, who hid it
        var hidden = Assert.Single(await hides.FindAsync("silver", true, ct));
        Assert.Null((await hides.AskAsync(hidden.Id.ToString(), new HideAsk(Show: true), ct)).Error);
        Assert.Contains("Silver", await Page(robin, "/api/transactions"));
        Assert.Contains("\"someHidden\":false", await Page(robin, "/api/transactions"));

        // ---- not from someone who has the account themselves
        household.Get<SharedMoney>().Take("sam", new SharedMoneyRequest("Sam", [new(new HandedAccount("s1", "Joint (...1111)", "Checking", "Harbor", 2400, "joint", null, null, null, []), DateTimeOffset.Now)], null, null, null));
        Assert.Equal("Robin", Assert.Single((await hides.OfAsync(hidden.Id.ToString(), ct))!.Others).Name);
        Assert.Contains("themselves", (await hides.AskAsync(hidden.Id.ToString(), new HideAsk(["sam"]), ct)).Error);
        Assert.Null((await hides.AskAsync(hidden.Id.ToString(), new HideAsk(), ct)).Error);  // everyone it can be hidden from
        Assert.DoesNotContain("Silver", await Page(robin, "/api/transactions"));
    }

    [Fact]
    public void AHiddenTransactionIsKnownWhenItPostsAndOthersAreNot()
    {
        var day = new DateOnly(2026, 12, 20);
        var hidden = new HiddenThing { Kind = RecordKinds.Transaction, Local = "p1", Title = "Silver Lane", Amount = -900, Date = day, Account = "Checking", Pending = true };
        MonarchTransaction T(string id, int days, string merchant, double amount, string account = "Checking") => new(id, day.AddDays(days), merchant, "", amount, "Gifts", account, false);
        Assert.True(hidden.Is(T("x", 2, "Silver Lane", -950)));
        Assert.True(hidden.Is(T("x", 2, "SLV 0042", -900)));
        Assert.False(hidden.Is(T("x", 2, "Corner Market", -900, "Topas Visa")));
        Assert.False(hidden.Is(T("x", 2, "Silver Lane", -30)));
        Assert.False(hidden.Is(T("x", 2, "Silver Lane", 900)));  // the refund is another
        Assert.False(hidden.Is(T("x", 30, "Silver Lane", -900)));
        hidden.Pending = false;
        Assert.True(hidden.Is(T("x", 0, "Silver Lane", -900, "Joint")));
        Assert.False(hidden.Is(T("x", 2, "Silver Lane", -900)));
    }

    [Fact]
    public void ABudgetWithoutATransactionSaysNothingOfIt()
    {
        MonarchBudgetLine L(string category, string group, double actual, BudgetVariability? v = null) => new(null, category, group, BudgetLineType.Expense, 100, actual, v);
        List<MonarchBudgetLine> lines = [L("Gifts", "Fun", 920, BudgetVariability.Flexible), L("Rent", "Home", 50, BudgetVariability.Fixed), L("", "Fun", 930), L("", "Home", 50), L("", "", 1500)];
        MonarchTransaction T(string category) => new("t", Days.Today, "Silver Lane", "", -900, category, "Checking", false);
        Assert.Equal([20, 50, 30, 50, 600], MonarchData.Without(lines, [T("Gifts")]).Select(b => b.Actual));
        Assert.Equal([920, 50], MonarchData.Without(lines, [T("Something else")]).Select(b => b.Actual));  // no telling which total has it
        Assert.Equal(lines, MonarchData.Without(lines, [T("Transfer")]));
    }
}

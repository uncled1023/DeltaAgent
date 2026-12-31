using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Delta.Agent.Picture;
using Delta.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// Accounts and the budget shared with the house: only those picked are there, they follow their owner's, and they go when
/// they're taken back. All amounts are made up.
/// </summary>
public sealed partial class HouseholdMembersTests
{
    /// <summary>A workspace's Monarch as a sync would leave it.</summary>
    private static void Synced(DeltaOptions options, IEnumerable<MonarchAccount> accounts, IEnumerable<MonarchTransaction> transactions, IEnumerable<MonarchBudgetLine>? budget = null)
    {
        File.WriteAllText(options.DataPath("monarch.json"), """{ "AccessToken": "made-up" }""");
        using var db = EngineDb.Open(options);
        db.MonarchAccounts.ExecuteDelete();
        db.MonarchTransactions.ExecuteDelete();
        db.MonarchBudget.ExecuteDelete();
        db.MonarchStates.ExecuteDelete();
        db.MonarchAccounts.AddRange(accounts.Select(a => new StoredMonarchAccount { Id = a.Id, Name = a.Name, Type = a.Type, Institution = a.Institution, Balance = a.Balance, Owner = a.Owner }));
        db.MonarchTransactions.AddRange(transactions.Select(t => new StoredMonarchTransaction
        {
            Id = t.Id, Date = t.Date, Merchant = t.Merchant, MerchantId = t.MerchantId, Amount = t.Amount, Category = t.Category, Account = t.Account, Pending = t.Pending,
        }));
        db.MonarchBudget.AddRange((budget ?? []).Select(b => new StoredMonarchBudgetLine
        {
            Month = new DateOnly(DateTime.Today.Year, DateTime.Today.Month, 1), Category = b.Category, Group = b.Group, Type = b.Type, Budget = b.Budget, Actual = b.Actual,
        }));
        db.MonarchStates.Add(new MonarchState { Synced = DateTimeOffset.Now, TransactionsThrough = DateOnly.FromDateTime(DateTime.Today) });
        db.SaveChanges();
    }

    [Fact]
    public async Task OnlyTheAccountsSomeoneSharesAreAtHomeAndTheyFollowTheirs()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var ct = cts.Token;
        await using var jordan = await APersonsDelta.StartAsync(Path.Combine(_dir, "jordan"));
        await using var robin = await APersonsDelta.StartAsync(Path.Combine(_dir, "robin"), "robin");
        await using var household = await AWorkspace.StartAsync(Path.Combine(_dir, "household"), "household", jordan, ct);
        await using var personal = await AWorkspace.StartAsync(Path.Combine(_dir, "personal"), jordan.Options.DefaultWorkspace, jordan, ct);
        await using var robins = await AWorkspace.StartAsync(Path.Combine(_dir, "robins"), robin.Options.DefaultWorkspace, robin, ct);
        var mine = jordan.Options.DefaultWorkspace;
        jordan.Sign(personal.Instance, new WorkspaceSettings { Out = "full", Actions = "act" }, mine);
        robin.Sign(robins.Instance, new WorkspaceSettings { Out = "full", Actions = "act" }, robin.Options.DefaultWorkspace);
        void Let(string money) => jordan.Sign(household.Instance, new WorkspaceSettings
        {
            Out = "full", Actions = "act",
            Members = new Dictionary<string, IReadOnlyDictionary<string, string>> { ["robin"] = new Dictionary<string, string> { [Areas.Lists] = "change", [Areas.Money] = money } },
        });
        Let("change");

        var today = DateOnly.FromDateTime(DateTime.Today);
        var joint = new MonarchAccount("a1", "Checking (...1111)", "Checking", "Harbor", 2400, "joint");
        var card = new MonarchAccount("a2", "Topas Visa (...2222)", "Credit Card", "Harbor", -600, "self");
        var secret = new MonarchAccount("a3", "Ring fund", "Savings", "Lakeside", 5000, "self");
        MonarchTransaction[] bought =
        [
            new("t1", today.AddDays(-1), "Corner Market", "m1", -52.10, "Groceries", joint.Name, false),
            new("t2", today.AddDays(-1), "Corner Market", "m1", -52.10, "Groceries", joint.Name, false),
            new("t3", today.AddDays(-70), "CPL", "m2", -120, "Gas & Electric", joint.Name, false),
            new("t4", today.AddDays(-2), "Silver & Co", "m3", -900, "Gifts", secret.Name, false),
            new("t5", today.AddDays(-3), "Bookshop", "m4", -20, "Books", card.Name, false),
            // More than one part of a month carries.
            .. Enumerable.Range(0, SharedMoney.Part + 40).Select(n => new MonarchTransaction($"b{n}", today.AddDays(-100), $"Stall {n}", "", -1, "Fun", joint.Name, false)),
        ];
        Synced(personal.Get<DeltaOptions>(), [joint, card, secret], bought, [new MonarchBudgetLine(null, "Groceries", "Food", BudgetLineType.Expense, 400, 210, null)]);
        personal.Get<CreditCards>().Tell(new CardChange("Topas Visa", Apr: 24.9), card, DateTimeOffset.Now);

        var share = new Delta.Door.HouseholdShare(jordan.Options, jordan.Hub, jordan.Http, NullLogger<Delta.Door.HouseholdShare>.Instance);
        Delta.Door.DoorPerson[] people = [new("robin", "Robin", robin.Url)];
        await Until(() => household.Instance.Settings.AccessOf("robin").Any, ct);
        await share.PassAsync(people, "", ct);
        Assert.Null(robin.Invite.Join("robin", Delta.Sealing.SealFormat.OwnerCheck(robin.OwnerPub, "household")));
        await share.PassAsync(people, "", ct);
        await Until(() => robin.Hub.Online("household"), ct);
        robin.Approve(household.Identity);
        robin.Sign(null, new WorkspaceSettings { Out = "full", Actions = "act" });
        var (shares, theirs) = (jordan.Get<MoneyShares>(), robin.Get<MoneyShares>());
        await Until(() => jordan.Sharing.Among("household", Areas.Money).Count > 0 && robin.Sharing.Among("household", Areas.Money).Count > 0, ct);
        var house = household.Get<MonarchData>();
        async Task<string> Page(APersonsDelta who, string page) => (await who.Forward.SendAsync("household", "GET", page, null, ct)).Body?.ToJsonString() ?? "";

        // ---- nothing until it's picked, and then only that
        Assert.False(house.Ready);
        var state = await shares.StateAsync(ct);
        Assert.Equal((3, null, "Robin"), (state["workspaces"]![0]!["accounts"]!.AsArray().Count, (string?)state["why"], (string?)state["with"]![0]));
        Assert.Contains("isn't one of your own", (await shares.ChooseAsync(new MoneyShareRequest("household", ["a1"]), ct)).Error);
        Assert.Contains("isn't there", (await shares.ChooseAsync(new MoneyShareRequest(mine, ["a9"]), ct)).Error);
        Assert.Null((await shares.ChooseAsync(new MoneyShareRequest(mine, ["a1", "a2"]), ct)).Error);
        await Until(() => house.Transactions(DateOnly.MinValue).Count == bought.Length - 1, ct);
        Assert.Equal([joint.Name, card.Name], house.Accounts().Select(a => a.Name));
        Assert.Equal(24.9, household.Get<CreditCards>().All().Single().Apr);
        Assert.Empty(house.Budget());
        foreach (var page in new[] { "/api/cashplan", "/api/spending", "/api/shared-money", "/api/cards" })
        {
            var seen = await Page(robin, page);
            Assert.DoesNotContain("Ring fund", seen);
            Assert.DoesNotContain("Silver", seen);
        }
        Assert.Contains("Checking", await Page(robin, "/api/cashplan"));
        // Its terms are its owner's.
        var (refused, why, _) = await robin.Forward.SendAsync("household", "PUT", "/api/cards", new JsonObject { ["card"] = "Topas Visa", ["accountId"] = "a2", ["apr"] = 1 }, ct);
        Assert.Equal(400, refused);
        Assert.Contains("own accounts", (string?)why?["error"]);

        // Chat asks both workspaces: Jordan's own has these, so home only says so; Robin hears whose they are.
        var none = new Dictionary<string, System.Text.Json.JsonElement>();
        async Task<string> Says(string who, string tool)
        {
            using var viewing = Viewer.As(who);
            return await household.Get<DeltaTools>().RunAsync(tool, none, ct);
        }
        foreach (var tool in new[] { "finances", "cashPlan", "moneyHistory" })
        {
            Assert.StartsWith("Nothing more here", await Says("", tool));
            Assert.Contains("shared by", await Says("robin", tool));
        }

        // ---- what the checks find there is Robin's to hear; Jordan's own workspace tells Jordan
        household.Get<Insights>().Report([InsightKind.Money], MonarchData.DoubleCharges(house.Transactions(today.AddDays(-14)), DateTimeOffset.Now));
        household.Poke();
        bool Finds(APersonsDelta who) => who.Picture.Records(RecordKinds.Insight, "household").Any(r => !r.Deleted && ((string?)r.Structure["key"])?.StartsWith("double:m:", StringComparison.Ordinal) == true);
        await Until(() => Finds(robin), ct);
        await Task.Delay(500, ct);
        Assert.False(Finds(jordan));

        // ---- it follows: a charge goes, another comes, the balance moves; and the budget is a choice of its own
        Synced(personal.Get<DeltaOptions>(), [joint with { Balance = 2000 }, card, secret], [.. bought.Skip(1), new("t9", today, "Garage", "m5", -400, "Car", joint.Name, false)],
            [new MonarchBudgetLine(null, "Groceries", "Food", BudgetLineType.Expense, 400, 210, null)]);
        await shares.PassAsync(ct, force: true);
        Assert.Equal(2000, house.Accounts().Single(a => a.Id == "a1").Balance);
        Assert.DoesNotContain(house.Transactions(DateOnly.MinValue), t => t.Id == "t1");
        Assert.Contains(house.Transactions(DateOnly.MinValue), t => t.Id == "t9");
        Assert.Null((await shares.ChooseAsync(new MoneyShareRequest(mine, ["a1", "a2"], true), ct)).Error);
        await Until(() => house.Budget().Count == 1, ct);
        Assert.Contains("Groceries", await Page(robin, "/api/budget"));

        // ---- the same joint account from Robin's own Monarch counts once; Robin's own Checking is another
        var robinsOptions = robins.Get<DeltaOptions>();
        Synced(robinsOptions, [new("r1", "Joint Checking (...1111)", "Checking", "Harbor", 2000, "joint"), new("r2", "Topas Visa (...2222)", "Credit Card", "Elsewhere", -10, "self")], []);
        Assert.Null((await theirs.ChooseAsync(new MoneyShareRequest(robin.Options.DefaultWorkspace, ["r1", "r2"]), ct)).Error);
        await Until(() => household.Get<SharedMoney>().Accounts([]).Count == 3, ct);
        Assert.Equal(["a1", "a2", "r2"], house.Accounts().Select(a => a.Id).Order());
        Assert.Equal(3, house.Accounts().Select(a => a.Name).Distinct().Count());

        // Both share some now, so home has findings for each. One that Jordan's own workspace has too is told once, by theirs.
        var twice = MonarchData.DoubleCharges([bought[0], bought[1]], DateTimeOffset.Now);
        personal.Get<Insights>().Report([InsightKind.Money], twice);
        household.Get<Insights>().Report([InsightKind.Money], twice);
        long Found(AWorkspace where)
        {
            using var db = LocalDb.Open(where.Get<DeltaOptions>());
            return db.Insights.AsNoTracking().Single(i => i.Key == twice.Single().Key).Id;
        }
        household.Get<Outbox>().Add(NotificationKind.Note, "Charged twice?", "Corner Market", "money", subject: $"insight:{Found(household)}");
        personal.Poke();
        household.Poke();
        await Until(() => jordan.Picture.Records(RecordKinds.Insight).Count(r => !r.Deleted && (string?)r.Structure["key"] == twice.Single().Key) == 2, ct);
        await Until(() => robin.Picture.Records(RecordKinds.Insight, "household").Any(r => (string?)r.Structure["kind"] == OutboxProjector.Notify), ct);
        await Until(() => jordan.Picture.Records(RecordKinds.Insight, "household").Any(r => (string?)r.Structure["kind"] == OutboxProjector.Notify), ct);
        Assert.Empty(await jordan.NotifiedAsync(new Hours(), ct));
        Assert.Single(await robin.NotifiedAsync(new Hours(), ct));

        // ---- two with one name: its transactions can't be told from the other's, so they aren't there
        Synced(personal.Get<DeltaOptions>(), [joint, card, secret with { Name = joint.Name }], bought);
        await shares.PassAsync(ct, force: true);
        Assert.DoesNotContain(house.Transactions(DateOnly.MinValue), t => t.Account == joint.Name);
        Assert.Contains("called", (await shares.ChooseAsync(new MoneyShareRequest(mine, ["a1", "a2", "a3"]), ct)).Error);

        // ---- may only look now: nothing new, but what's theirs can always be taken back
        Let("see");
        await Until(() => !robin.Sharing.MayChange("household", Areas.Money), ct);
        Assert.Contains("not change it", (await theirs.ChooseAsync(new MoneyShareRequest(robin.Options.DefaultWorkspace, ["r1", "r2"], true), ct)).Error);
        Assert.Null((await theirs.ChooseAsync(new MoneyShareRequest(robin.Options.DefaultWorkspace, []), ct)).Error);
        await Until(() => house.Accounts().All(a => a.Id is "a1" or "a2"), ct);
        Assert.Null((await shares.ChooseAsync(new MoneyShareRequest(mine, []), ct)).Error);
        await Until(() => !house.Ready, ct);
        using var db = EngineDb.Open(household.Get<DeltaOptions>());
        Assert.Equal((0, 0, 0), (db.SharedAccounts.Count(), db.SharedTransactions.Count(), db.SharedBudget.Count()));
    }

    [Fact]
    public void ANameThatSaysAnotherAccountIsNoticed()
    {
        static MonarchAccount A(string id, string name) => new(id, name, "Checking", "Harbor", 1, "self");
        Assert.False(MonarchData.Renamed([], [A("1", "Checking")]));
        Assert.False(MonarchData.Renamed([A("1", "Checking")], [A("1", "checking"), A("2", "Savings")]));
        Assert.True(MonarchData.Renamed([A("1", "Checking")], [A("1", "Old checking")]));
        Assert.True(MonarchData.Renamed([A("1", "Checking")], [A("2", "Checking")]));
    }

    [Fact]
    public void AMembersAccountsGoWithThem()
    {
        var options = new DeltaOptions { DataDirectory = _dir };
        var shared = new SharedMoney(options);
        var month = SharedMoney.MonthOf(Days.Today);
        HandedTransaction[] list = [new("t1", Days.Today, "Garage", "", -4, "Car", false)];
        var account = new HandedAccount("a1", "Checking", "Checking", "Harbor", 10, "self", null, null, null, new() { [month] = SharedMoney.Stamp(list) });
        var needed = shared.Take("sam", new SharedMoneyRequest("Sam", [new(account, DateTimeOffset.Now)], null, null, null));
        Assert.Equal([new MonthNeeded("a1", month)], needed);
        Assert.False(shared.TakeMonth("robin", new HandedMonth("a1", month, SharedMoney.Stamp(list), true, [.. list])));  // not Robin's
        Assert.True(shared.TakeMonth("sam", new HandedMonth("a1", month, SharedMoney.Stamp(list), true, [.. list])));
        Assert.Empty(shared.Take("sam", new SharedMoneyRequest("Sam", [new(account, DateTimeOffset.Now)], null, null, null)));
        // Two people's "Checking": the second says whose.
        shared.Take("tam", new SharedMoneyRequest("Tam", [new(account with { Id = "a2" }, DateTimeOffset.Now)], null, null, null));
        Assert.Equal(["Checking", "Checking (Tam)"], shared.Accounts([]).Select(a => a.Name));
        shared.Keep(["tam"]);
        Assert.Equal("a2", Assert.Single(shared.Accounts([])).Row.Id);
        using var db = EngineDb.Open(options);
        Assert.Empty(db.SharedTransactions);
    }
}

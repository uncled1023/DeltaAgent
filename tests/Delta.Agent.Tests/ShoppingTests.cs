using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Delta.Agent;

namespace Delta.Agent.Tests;

/// <summary>The shopping list: reading amounts, one item per thing, bought and back, groups by store, buy-again.</summary>
public sealed class ShoppingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-shopping-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;
    private readonly Activity _activity;

    public ShoppingTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions { DataDirectory = _dir };
        _activity = new Activity(_options);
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

    private Shopping New() => new(_options, _activity, NullLogger<Shopping>.Instance);

    [Theory]
    [InlineData("2 lbs ground beef", "Ground beef", "2 lbs")]
    [InlineData("1.5 kg flour", "Flour", "1.5 kg")]
    [InlineData("a gallon of milk", "Milk", "a gallon")]
    [InlineData("half a dozen eggs", "Eggs", "half a dozen")]
    [InlineData("3 cans of beans", "Beans", "3 cans")]
    [InlineData("6 apples", "Apples", "6")]
    [InlineData("two avocados", "Avocados", "two")]
    [InlineData("milk x2", "Milk", "2")]
    [InlineData("eggs (a dozen)", "Eggs", "a dozen")]
    [InlineData("Cheese and crackers", "Cheese and crackers", "")]
    [InlineData("a birthday card", "A birthday card", "")]
    [InlineData("2 green peppers", "Green peppers", "2")]
    [InlineData("2 lemons", "Lemons", "2")]
    [InlineData("2% milk", "2% milk", "")]
    [InlineData("paper towels.", "Paper towels", "")]
    public void Reads_the_amount_from_the_text(string text, string name, string quantity) =>
        Assert.Equal((name, quantity), ShoppingText.Parse(text));

    [Fact]
    public void The_same_thing_twice_is_one_item_with_the_new_amount()
    {
        var shopping = New();
        var (first, merged1) = shopping.Add("milk", null, null, null, ShoppingSource.Chat);
        var (second, merged2) = shopping.Add("Milk", "2 gallons", null, "Costco", ShoppingSource.App);
        Assert.False(merged1);
        Assert.True(merged2);
        Assert.Equal(first.Id, second.Id);
        var item = Assert.Single(shopping.OpenItems());
        Assert.Equal(("Milk", "2 gallons", "Costco"), (item.Name, item.Quantity, item.Store));
    }

    [Fact]
    public void Bought_comes_off_the_list_and_into_history_and_activity()
    {
        var shopping = New();
        var (item, _) = shopping.Add("2 lbs ground beef", null, "lean", null, ShoppingSource.Chat);
        Assert.True(shopping.SetStatus(item.Id, ShoppingStatus.Bought));
        Assert.Empty(shopping.OpenItems());
        Assert.Equal("Ground beef", Assert.Single(shopping.RecentlyBought(30, DateTimeOffset.Now)).Name);
        Assert.Contains(_activity.Since(DateTimeOffset.Now.AddMinutes(-5)), e => e is { Stream: ActivityStream.List, Entity: "ground beef", Kind: "bought" });

        // Buying it again puts it back as it was last bought.
        var again = shopping.Again("ground beef", ShoppingSource.App);
        Assert.NotNull(again);
        Assert.Equal("2 lbs", again.Value.Item.Quantity);
        Assert.Empty(shopping.RecentlyBought(30, DateTimeOffset.Now));  // it's on the list again
    }

    [Fact]
    public void Finds_what_the_user_means()
    {
        var shopping = New();
        shopping.Add("Cheese and crackers", null, null, null, ShoppingSource.Chat);
        shopping.Add("Beans", null, null, null, ShoppingSource.Chat);
        Assert.Equal("Cheese and crackers", shopping.Find("the cheese")?.Name);
        Assert.Null(shopping.Find("eggs"));
    }

    [Fact]
    public void Removed_is_not_bought()
    {
        var shopping = New();
        var (item, _) = shopping.Add("beans", null, null, null, ShoppingSource.Chat);
        shopping.SetStatus(item.Id, ShoppingStatus.Removed);
        Assert.Empty(shopping.OpenItems());
        Assert.Empty(shopping.RecentlyBought(30, DateTimeOffset.Now));
    }

    [Fact]
    public void Buy_again_when_about_due_from_the_usual_gap()
    {
        var now = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.FromHours(-7));
        ShoppingItem Bought(string name, int daysAgo) =>
            new(0, name, TodoMatch.Normalize(name), "", "", "", now.AddDays(-daysAgo - 1), ShoppingSource.Chat, ShoppingStatus.Bought, now.AddDays(-daysAgo));
        List<ShoppingItem> history =
        [
            Bought("Milk", 37), Bought("Milk", 28), Bought("Milk", 19), Bought("Milk", 10),  // every 9 days, last 10 ago: due
            Bought("Coffee", 60), Bought("Coffee", 40), Bought("Coffee", 20), Bought("Coffee", 5),  // every 20ish, 5 ago: not yet
            Bought("Batteries", 200), Bought("Batteries", 30),  // twice isn't a habit
        ];
        var ideas = Shopping.FindBuyAgain(history, new HashSet<string>(), new Dictionary<string, DateTimeOffset>(), now);
        var milk = Assert.Single(ideas);
        Assert.Equal(("Milk", 9, 10), (milk.Name, milk.EveryDays, milk.DaysSince));

        Assert.Empty(Shopping.FindBuyAgain(history, new HashSet<string> { "milk" }, new Dictionary<string, DateTimeOffset>(), now));  // on the list
        Assert.Empty(Shopping.FindBuyAgain(history, new HashSet<string>(), new Dictionary<string, DateTimeOffset> { ["milk"] = now.AddDays(3) }, now));
    }

    [Fact]
    public void Groups_by_pinned_store_then_most_specific_kind()
    {
        var now = DateTimeOffset.Now;
        ShoppingItem Item(string name, string store = "") => new(0, name, TodoMatch.Normalize(name), "", "", store, now, ShoppingSource.Chat, ShoppingStatus.Open, null);
        var items = new List<ShoppingItem> { Item("Cheese"), Item("Furnace filters"), Item("Paper towels", "Costco"), Item("Mystery thing"), Item("Aspirin") };
        var kinds = new Dictionary<string, List<PlaceKind>>
        {
            ["cheese"] = [PlaceKind.General, PlaceKind.Grocery],
            ["furnace filters"] = [PlaceKind.Hardware, PlaceKind.General],
            ["paper towels"] = [PlaceKind.Grocery, PlaceKind.General],
            ["aspirin"] = [PlaceKind.Pharmacy, PlaceKind.Grocery, PlaceKind.General],
        };
        var groups = ShoppingView.Group(items, kinds);
        Assert.Equal(["Costco", "Grocery", "Hardware store", "Other"], groups.Select(g => g.Title));
        Assert.Equal(["Cheese", "Aspirin"], groups[1].Items.Select(i => i.Name));  // aspirin: grocery comes before pharmacy
        Assert.Equal("Mystery thing", groups[3].Items.Single().Name);
    }

    [Theory]
    [InlineData("Costco", "Costco Wholesale", true)]
    [InlineData("target", "Target", true)]
    [InlineData("Costco", "Target", false)]
    [InlineData("Home Depot", "The Home Depot", true)]
    public void Same_store_by_name(string store, string place, bool same) => Assert.Equal(same, Errands.SameStore(store, place));
}

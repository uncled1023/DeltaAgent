using Delta.Agent;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>A brief's days come from dates, not from the model's idea of how far off they are.</summary>
public class BriefDaysTests
{
    private static readonly DateOnly Today = new(2027, 3, 9);  // a Tuesday

    private static BriefDays.Draft Draft(string date, string detail = "", string when = "", string title = "Robin's birthday", string category = "birthday") =>
        new(new BriefItem(category, title, detail, "Robin Ellis", when), date);

    [Theory]
    [InlineData("2027-03-09", "", "birthday", "Today")]
    [InlineData("2027-03-10", "", "birthday", "Tomorrow")]
    [InlineData("2027-03-16", "", "birthday", "Tue Mar 16")]
    [InlineData("2027-03-16", "tomorrow", "birthday", "Tue Mar 16")]            // the date wins over the model's word
    [InlineData("2027-03-09", "6:00 PM", "schedule", "6:00 PM")]
    [InlineData("2027-03-10", "6:00 PM tomorrow", "schedule", "Tomorrow 6:00 PM")]
    [InlineData("2027-03-16", "1:00–2:30 PM", "travel", "Tue Mar 16 1:00–2:30 PM")]
    [InlineData("2027-03-09", "", "owe", "Due today")]
    [InlineData("2027-03-16", "", "owe", "Due Tue Mar 16")]
    [InlineData("2027-03-04", "", "owe", "Overdue since Mar 4")]
    [InlineData("2027-03-04", "overdue since Mar 4", "owe", "overdue since Mar 4")]
    [InlineData("", "since Feb 25", "waiting", "since Feb 25")]
    [InlineData("", "{2027-03-10}", "note", "Tomorrow")]
    [InlineData("", "today", "weather", "today")]                               // no date: as written
    public void WhenIsWordedFromTheDate(string date, string when, string category, string shown) =>
        Assert.Equal(shown, BriefDays.Settle(Draft(date, when: when, category: category), Today).When);

    [Theory]
    [InlineData("2027-03-16", "Robin's birthday is tomorrow, Mar 16's neighbor, so plan ahead for it.", true)]
    [InlineData("2027-03-10", "Robin's birthday is tomorrow.", false)]
    [InlineData("2027-03-16", "It's in 7 days.", false)]
    [InlineData("2027-03-16", "It's in 6 days.", true)]
    [InlineData("2027-03-09", "Doors open tonight at 6.", false)]
    [InlineData("2027-03-10", "Doors open this evening.", true)]
    [InlineData("2027-03-08", "It was due yesterday.", false)]
    [InlineData("", "It's due tomorrow.", true)]
    [InlineData("2027-03-16", "Order the gift {2027-03-09}.", false)]
    [InlineData("", "They're waiting on the signed cards.", false)]
    public void WordsTheDateDoesntBearOutAreAskedAbout(string date, string detail, bool wrong) =>
        Assert.Equal(wrong, BriefDays.Unsure(Draft(date, detail), Today));

    [Fact]
    public async Task AWrongDayIsAskedAboutOnceAndTheSecondAnswerUsed()
    {
        var asked = new List<string>();
        var brief = await BriefDays.WriteAsync(prompt =>
        {
            asked.Add(prompt);
            return Task.FromResult<BriefDays.Written?>(new("A light day.",
                [asked.Count == 1 ? Draft("2027-03-16", "Robin's birthday is tomorrow.") : Draft("2027-03-16", "A week to find a gift.")]));
        }, "THE FACTS", Today);
        Assert.Equal(2, asked.Count);
        Assert.Equal("THE FACTS", asked[0]);
        Assert.StartsWith("THE FACTS", asked[1]);
        Assert.Contains("Robin's birthday is tomorrow.", asked[1]);
        var item = Assert.Single(brief!.Value.Items);
        Assert.Equal(("A week to find a gift.", "Tue Mar 16"), (item.Detail, item.When));
    }

    /// <summary>A line may speak of another day than its own ("order the gift today" for a birthday a week off): it's never cut.</summary>
    [Fact]
    public async Task NothingTheModelWroteIsEverLeftOut()
    {
        var asks = 0;
        const string Detail = "Order the gift today. She asked for a kite.";
        var brief = await BriefDays.WriteAsync(_ =>
        {
            asks++;
            return Task.FromResult<BriefDays.Written?>(new("A light day.", [Draft("2027-03-16", Detail, title: "Gift for Robin today")]));
        }, "facts", Today);
        Assert.Equal(3, asks);
        var item = Assert.Single(brief!.Value.Items);
        Assert.Equal(("Gift for Robin today", Detail, "Tue Mar 16"), (item.Title, item.Detail, item.When));
    }

    [Fact]
    public async Task AnotherAnswerWithFewerItemsIsntUsed()
    {
        var asks = 0;
        var brief = await BriefDays.WriteAsync(_ => Task.FromResult<BriefDays.Written?>(++asks == 1
            ? new("A light day.", [Draft("2027-03-16", "Order the gift today."), Draft("2027-03-10", title: "Dinner")])
            : new("A light day.", [Draft("2027-03-10", title: "Dinner")])), "facts", Today);
        Assert.Equal(2, brief!.Value.Items.Count);
    }

    [Theory]
    [InlineData("Order the gift {2027-03-09}; the birthday is {2027-03-16}.", "Order the gift today; the birthday is Tue Mar 16.")]
    [InlineData("Dinner is on {2027-03-10} at 7.", "Dinner is tomorrow at 7.")]
    [InlineData("Dinner is on {2027-03-16} at 7.", "Dinner is on Tue Mar 16 at 7.")]
    [InlineData("{2027-03-10}'s dinner", "Tomorrow's dinner")]
    [InlineData("It moved. {2027-03-09} works.", "It moved. Today works.")]
    [InlineData("Due by {2028-01-05}", "Due by Jan 5, 2028")]
    [InlineData("Ask {Robin} first", "Ask Robin first")]
    [InlineData("No days here", "No days here")]
    public void EachDayInTheTextIsSaidFromItsOwnDate(string text, string said) => Assert.Equal(said, BriefDays.Say(text, Today));

    [Fact]
    public async Task ABriefWithItsDaysRightIsAskedForOnce()
    {
        var asks = 0;
        var brief = await BriefDays.WriteAsync(_ =>
        {
            asks++;
            return Task.FromResult<BriefDays.Written?>(new("A light day.", [Draft("2027-03-10", "Robin's birthday is tomorrow.")]));
        }, "facts", Today);
        Assert.Equal(1, asks);
        Assert.Equal("Tomorrow", Assert.Single(brief!.Value.Items).When);
    }

    [Fact]
    public async Task ASecondAnswerThatCantBeReadLeavesTheFirst()
    {
        var asks = 0;
        var brief = await BriefDays.WriteAsync(_ => Task.FromResult(++asks == 1
            ? new BriefDays.Written("A light day.", [Draft("2027-03-16", "It's tomorrow.")])
            : null), "facts", Today);
        Assert.Equal("A light day.", brief!.Value.Blurb);
        Assert.Equal("It's tomorrow.", Assert.Single(brief.Value.Items).Detail);
        Assert.Null(await BriefDays.WriteAsync(_ => Task.FromResult<BriefDays.Written?>(null), "facts", Today));
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(1, "")]
    [InlineData(2, ", in 2 days")]
    [InlineData(7, ", in 7 days")]
    public void ABirthdayFactSaysHowFarOffItIs(int days, string said) =>
        Assert.Equal(said, DeltaTools.DaysOff(new DateTime(2027, 3, 9).AddDays(days), new DateTime(2027, 3, 9, 15, 0, 0)));
}

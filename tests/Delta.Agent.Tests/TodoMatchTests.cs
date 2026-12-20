using Xunit;
using Delta.Agent;

namespace Delta.Agent.Tests;

/// <summary>Which list item the user means when they check something off.</summary>
public class TodoMatchTests
{
    private static readonly string[] List = ["Cheese and crackers", "Beans", "Oat milk", "Milkshake mix", "Paper towels"];

    [Theory]
    [InlineData("cheese and crackers", 0)]
    [InlineData("Cheese & crackers", 0)]
    [InlineData("the beans", 1)]
    [InlineData("Beans.", 1)]
    [InlineData("cheese", 0)]          // part of one item, whole words
    [InlineData("crackers", 0)]
    [InlineData("milk", 2)]            // "Oat milk", never "Milkshake mix"
    [InlineData("some paper towels", 4)]
    public void Finds_the_item_meant(string said, int expected) => Assert.Equal(expected, TodoMatch.Find(said, List));

    [Theory]
    [InlineData("eggs")]
    [InlineData("")]
    [InlineData("mix shake")]
    public void Nothing_when_nothing_fits(string said) => Assert.Null(TodoMatch.Find(said, List));

    [Fact]
    public void Nothing_when_two_items_fit_rather_than_a_guess() =>
        Assert.Null(TodoMatch.Find("milk", ["Oat milk", "Whole milk"]));

    [Fact]
    public void Exact_text_wins_over_a_partial() =>
        Assert.Equal(1, TodoMatch.Find("milk", ["Oat milk", "Milk"]));
}

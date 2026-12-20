using Delta.Phone.Voice;
using Xunit;

namespace Delta.Phone.Tests;

/// <summary>A pause mid-sentence keeps the mic open for the rest; a finished request doesn't.</summary>
public class UnfinishedTests
{
    [Theory]
    [InlineData("If we drive past a pharmacy this weekend after the")]  // cut off mid-thought
    [InlineData("Add milk and")]
    [InlineData("Remind me to")]
    [InlineData("What's the weather like for um")]
    [InlineData("Turn on the lights and then")]
    [InlineData("Text Robin that I'm at the store,")]
    public void APauseMidSentenceIsNotTheEnd(string said) => Assert.True(Unfinished.Sounds(said));

    [Theory]
    [InlineData("Turn the porch light on")]
    [InlineData("Set a timer for 10 minutes")]
    [InlineData("What's the thermostat set to?")]
    [InlineData("What's the thermostat set to")]
    [InlineData("Who's that package from")]
    [InlineData("Pick me up")]
    [InlineData("What happens then")]
    [InlineData("Remind me the day before")]
    [InlineData("")]
    public void AFinishedRequestIsSent(string said) => Assert.False(Unfinished.Sounds(said));

    [Fact]
    public void TheTwoHalvesAreOneRequest() =>
        Assert.Equal("If we drive past a pharmacy this weekend after the parade, get batteries",
            Unfinished.Join("If we drive past a pharmacy this weekend after the", "parade, get batteries"));
}

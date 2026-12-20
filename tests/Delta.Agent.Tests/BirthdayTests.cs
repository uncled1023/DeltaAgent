using Xunit;
using Delta.Agent;

namespace Delta.Agent.Tests;

/// <summary>The user's own birthday, as Google's birthdays calendar shows it.</summary>
public sealed class BirthdayTests
{
    [Theory]
    [InlineData("Happy birthday!", true)]   // the account owner's own
    [InlineData("Happy Birthday", true)]
    [InlineData("Robin's birthday", false)]
    [InlineData("Happy birthday party for Robin", false)]
    public void GooglesHappyBirthdayIsTheUsersOwn(string title, bool own) => Assert.Equal(own, DeltaTools.IsOwnBirthdayTitle(title));
}

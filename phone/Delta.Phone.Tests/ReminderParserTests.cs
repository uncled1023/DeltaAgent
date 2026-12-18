using Delta.Phone.Assistant;
using Xunit;

namespace Delta.Phone.Tests;

public class ReminderParserTests
{
    // Monday 23 Nov 2026, 3:00 PM.
    private static readonly DateTime Now = new(2026, 11, 23, 15, 0, 0);

    [Theory]
    [InlineData("remind me to call mom at 5 p.m.", "Call mom", "2026-11-23 17:00")]
    [InlineData("remind me to call mom at 5", "Call mom", "2026-11-23 17:00")]
    [InlineData("remind me to take out the trash at 9", "Take out the trash", "2026-11-23 21:00")]
    [InlineData("call the dentist at 5:30 PM", "Call the dentist", "2026-11-23 17:30")]
    [InlineData("remind me at 17:45 to stretch", "Stretch", "2026-11-23 17:45")]
    [InlineData("remind me to pay rent at 2 p.m.", "Pay rent", "2026-11-24 14:00")]
    [InlineData("remind me in 20 minutes to check the oven", "Check the oven", "2026-11-23 15:20")]
    [InlineData("in an hour stand up", "Stand up", "2026-11-23 16:00")]
    [InlineData("remind me in half an hour to call Sam", "Call Sam", "2026-11-23 15:30")]
    [InlineData("in an hour and a half leave for practice", "Leave for practice", "2026-11-23 16:30")]
    [InlineData("in 1 hour 15 minutes move the car", "Move the car", "2026-11-23 16:15")]
    [InlineData("in five minutes flip the steak", "Flip the steak", "2026-11-23 15:05")]
    [InlineData("remind me tomorrow at 9 to email Bob", "Email Bob", "2026-11-24 09:00")]
    [InlineData("tomorrow at 3 dentist appointment", "Dentist appointment", "2026-11-24 15:00")]
    [InlineData("remind me tomorrow to water the plants", "Water the plants", "2026-11-24 09:00")]
    [InlineData("remind me tonight to charge the watch", "Charge the watch", "2026-11-23 20:00")]
    [InlineData("this evening at 7 call grandma", "Call grandma", "2026-11-23 19:00")]
    [InlineData("on Friday at noon lunch with Alex", "Lunch with Alex", "2026-11-27 12:00")]
    [InlineData("remind me Monday at 8 a.m. gym", "Gym", "2026-11-30 08:00")]
    [InlineData("remind me at noon to eat", "Eat", "2026-11-24 12:00")]
    [InlineData("buy 2 dozen eggs at 6", "Buy 2 dozen eggs", "2026-11-23 18:00")]
    public void Parses(string input, string task, string expected)
    {
        var result = ReminderParser.Parse(input, Now);

        Assert.NotNull(result);
        Assert.Equal(task, result!.Task);
        Assert.Equal(DateTime.Parse(expected), result.When);
    }

    [Theory]
    [InlineData("remind me to buy milk")]
    [InlineData("buy 2 eggs")]
    [InlineData("remind me this morning to stretch")]  // already past at 3 PM
    public void ReturnsNullWithoutAUsableTime(string input)
    {
        Assert.Null(ReminderParser.Parse(input, Now));
    }

    [Fact]
    public void EmptyTaskBecomesReminder()
    {
        var result = ReminderParser.Parse("remind me in 10 minutes", Now);
        Assert.Equal("Reminder", result!.Task);
        Assert.Equal(Now.AddMinutes(10), result.When);
    }
}

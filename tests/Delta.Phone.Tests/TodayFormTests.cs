using System.Text.Json.Nodes;
using Delta.Phone.Assistant;
using Xunit;

namespace Delta.Phone.Tests;

/// <summary>Today's cards: whether you're free at your PC, what can be approved right there, and the week's milestones.</summary>
public class TodayFormTests
{
    private static readonly DateOnly Today = new(2026, 12, 21);

    private static JsonObject Json(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Theory]
    [InlineData("""{"state":"available","holdingNonUrgent":false}""", "Available")]
    [InlineData("""{"state":"inMeeting","holdingNonUrgent":true}""", "In a meeting · nudges held")]
    [InlineData("""{"state":"deepFocus","holdingNonUrgent":false}""", "Deep focus")]
    [InlineData("""{"state":null,"holdingNonUrgent":false}""", null)]
    [InlineData("""{"state":"somethingNew"}""", null)]
    public void ThePcSaysWhetherYoureFreeOrNothing(string presence, string? says) => Assert.Equal(says, TodayForm.AtThePc(Json(presence)));

    [Fact]
    public void AMessageIsReadFirstAndOneOnItsWayIsNotApprovedHere()
    {
        Assert.True(TodayForm.CanDoHere(Json("""{"status":"staged","message":null}""")));
        Assert.False(TodayForm.CanDoHere(Json("""{"status":"staged","message":{"to":"robin@example.com","body":"Hi"}}""")));
        Assert.False(TodayForm.CanDoHere(Json("""{"status":"pendingSend"}""")));
    }

    [Fact]
    public void WhatWentWrongComesBeforeWhyAndTheTitleIsntSaidTwice()
    {
        Assert.Equal("It didn't work", TodayForm.Why(Json("""{"title":"Lock","resultNote":"It didn't work","because":"Unlocked"}""")));
        Assert.Equal("Unlocked", TodayForm.Why(Json("""{"title":"Lock","resultNote":"","because":"Unlocked","summary":"Front door"}""")));
        Assert.Equal("", TodayForm.Why(Json("""{"title":"Lock","summary":"Lock"}""")));
    }

    [Theory]
    [InlineData("2026-12-21", "Race · today", false)]
    [InlineData("2026-12-22", "Race · tomorrow", false)]
    [InlineData("2026-12-20", null, true)]
    public void AMilestoneSaysHowFarOffItIs(string due, string? says, bool late)
    {
        var milestone = Json($$"""{"goal":"Race","due":"{{due}}"}""");
        Assert.Equal(late, TodayForm.Late(milestone, Today));
        Assert.Equal(says ?? $"Race · was due {GoalForm.Words(new(2026, 12, 20), Today)}", TodayForm.Due(milestone, Today));
    }
}

using System.Text.Json.Nodes;
using Delta.Phone.Assistant;
using Xunit;

namespace Delta.Phone.Tests;

/// <summary>What the History screen works out for itself: several logs as one, page by page, and how a change reads.</summary>
public sealed class ChangeFormTests
{
    private static readonly DateOnly Today = new(2026, 12, 21);

    private static ChangePart Part(string place, string group, string at, params int[] changes) => new(place, new JsonObject
    {
        ["group"] = group, ["at"] = at, ["by"] = "asked", ["why"] = place.Length > 0 ? "Because" : "", ["more"] = 1,
        ["changes"] = new JsonArray([.. changes.Select(id => (JsonNode)new JsonObject { ["id"] = id })]),
    });

    [Fact]
    public void WhatOneRequestChangedInTwoPlacesIsOneCard()
    {
        var cards = ChangeForm.Cards([Part("", "b", "2026-12-21T10:00:00Z", 1), Part("board", "a", "2026-12-21T11:00:00Z", 7), Part("board", "b", "2026-12-21T10:00:01Z", 3)]);

        Assert.Equal(["a", "b"], cards.Select(c => c.Id));
        Assert.Equal([("", 1), ("board", 3)], cards[1].Changes.Select(c => (c.Place, (int)c.Change["id"]!)));
        Assert.Equal(("Because", 2), (cards[1].Why, cards[1].More));
        Assert.Equal(ChangeForm.Instant("2026-12-21T10:00:01Z"), cards[1].At);
    }

    [Fact]
    public void APageStopsWhereAPlaceMayHaveMoreAndTheNextTakesUpThere()
    {
        // Delta gave its whole page (two), back to 9:00; the board has something older, but Delta may have more in between.
        List<ChangePart> delta = [Part("", "d1", "2026-12-21T10:00:00Z", 1), Part("", "d2", "2026-12-21T09:00:00Z", 2)];
        List<ChangePart> board = [Part("board", "b1", "2026-12-21T08:00:00Z", 1)];
        var edge = ChangeForm.Edge([delta, board], 2);
        Assert.Equal("2026-12-21T09:00:00Z", edge);
        Assert.Equal(["d1", "d2"], ChangeForm.Cards([.. delta, .. board], edge).Select(c => c.Id));

        // The next page: Delta's one more, and the board's again (counted once).
        List<ChangePart> more = [Part("", "d3", "2026-12-21T08:30:00Z", 3)];
        Assert.Null(ChangeForm.Edge([more, board], 2));
        var all = ChangeForm.Cards([.. delta, .. board, .. more, .. board]);
        Assert.Equal(["d1", "d2", "d3", "b1"], all.Select(c => c.Id));
        Assert.Single(all[^1].Parts);
    }

    [Theory]
    [InlineData("you", "phone", "Pixel", "You on the phone (Pixel)")]
    [InlineData("you", "web", "", "You on the website")]
    [InlineData("asked", "chat", "phone", "Delta, because you asked")]
    [InlineData("guest", "chat", "Kitchen", "Delta, for a guest (Kitchen)")]
    [InlineData("delta", "Curation", "", "Delta, tidying what it remembers")]
    [InlineData("delta", "PlaceReminders", "", "Delta, place reminders")]
    [InlineData("delta", "", "", "Delta")]
    public void ItSaysWho(string by, string via, string device, string said) =>
        Assert.Equal(said, ChangeForm.Who(new JsonObject { ["by"] = by, ["via"] = via, ["device"] = device }));

    [Theory]
    [InlineData("""{"title":"Goal","kind":"goal","action":"created","undoes":null}""", "Goal added")]
    [InlineData("""{"title":"Goal","kind":"goal","action":"changed","undoes":12}""", "Goal put back")]
    [InlineData("""{"title":"Goal","kind":"goal","action":"erased"}""", "Goal erased for good")]
    [InlineData("""{"title":"Message sent","kind":"sentMessage","action":"created"}""", "Message sent")]
    public void ItSaysWhatWasDone(string change, string said) => Assert.Equal(said, ChangeForm.Did((JsonObject)JsonNode.Parse(change)!));

    [Theory]
    [InlineData("""{"field":"Title","type":"text","before":"Run a half","after":"Run a spring half"}""", "changed", "Title: Run a half → Run a spring half")]
    [InlineData("""{"field":"Title","type":"text","before":null,"after":"Run a half"}""", "created", "Title: Run a half")]
    [InlineData("""{"field":"Title","type":"text","before":"Run a half","after":null}""", "deleted", "Title: Run a half")]
    [InlineData("""{"field":"Target date","type":"date","before":null,"after":"2027-04-15"}""", "changed", "Target date: empty → Apr 15, 2027")]
    [InlineData("""{"field":"Active","type":"yesNo","before":true,"after":false}""", "changed", "Active: yes → no")]
    [InlineData("""{"field":"Facts","type":"list","before":[],"after":["One","Two"]}""", "changed", "Facts: empty → One, Two")]
    [InlineData("""{"field":"Start","type":"time","before":null,"after":"2026-12-24T19:00"}""", "created", "Start: Dec 24, 2026 7:00 PM")]
    [InlineData("""{"field":"Amount","type":"number","before":2,"after":3.5}""", "changed", "Amount: 2 → 3.5")]
    public void AFieldReadsPlainly(string field, string action, string said) =>
        Assert.Equal(said, ChangeForm.Field((JsonObject)JsonNode.Parse(field)!, action, Today));

    [Fact]
    public void OnlyWhatCanBeIsOfferedToUndo()
    {
        Assert.True(ChangeForm.Undoable(new JsonObject { ["undone"] = false, ["fixed"] = null }));
        Assert.False(ChangeForm.Undoable(new JsonObject { ["undone"] = true, ["fixed"] = null }));
        Assert.False(ChangeForm.Undoable(new JsonObject { ["undone"] = false, ["fixed"] = "It's sent." }));
        Assert.Equal("", ChangeForm.Name(new JsonObject { ["name"] = "4", ["itemId"] = "4" }));
    }
}

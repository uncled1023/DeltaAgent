using System.Text.Json.Nodes;
using Delta.Phone.Assistant;
using Xunit;

namespace Delta.Phone.Tests;

/// <summary>The Actions screens: the queue's order, the same thing in several places as one row, and what a playbook's form sends.</summary>
public class ActionFormTests
{
    private static Placed At(string place, string json) => new(place, (JsonObject)JsonNode.Parse(json)!);

    [Fact]
    public void WhatsAboutToGoIsFirstThenTheNewest()
    {
        var queue = ActionForm.Queue(
        [
            At("", """{"active":[{"id":1,"status":"staged","created":"2026-12-21T10:00:00Z"}]}"""),
            At("personal", """
                {"active":[{"id":2,"status":"staged","created":"2026-12-21T11:00:00Z"},
                           {"id":3,"status":"pendingSend","created":"2026-12-21T09:00:00Z","executeAt":"2026-12-21T12:01:00Z"},
                           {"id":4,"status":"pendingSend","created":"2026-12-21T09:00:00Z","executeAt":"2026-12-21T12:00:30Z"}]}
                """),
        ]);
        Assert.Equal([4L, 3L, 2L, 1L], queue.Select(a => (long)a.Item["id"]!));
        Assert.Equal("", queue[^1].Place);
    }

    [Theory]
    [InlineData(41.2, "Goes in 42 s")]
    [InlineData(0.3, "Goes in 1 s")]
    [InlineData(0, "Going now…")]
    [InlineData(-4, "Going now…")]
    public void AMessagesMinuteCountsDown(double seconds, string says)
    {
        var now = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(says, ActionForm.Countdown(now.AddSeconds(seconds), now));
    }

    [Fact]
    public void OneRowForTheSameThingEverywhere()
    {
        var rows = ActionForm.Autonomy(
        [
            At("", """{"autonomy":[{"pattern":"a","title":"Bills","tier":"stage","used":false},{"pattern":"b","title":"Lock a door","tier":"stage","used":false}]}"""),
            At("personal", """{"autonomy":[{"pattern":"a","title":"Bills","tier":"stage","used":false},{"pattern":"b","title":"Lock a door","tier":"autonomous","used":true,"undos":1}]}"""),
        ]);
        Assert.Equal(["Lock a door", "Bills"], rows.Select(r => r.Title));  // what has come up is first
        Assert.Null(rows[0].Tier);
        Assert.Equal("Delta itself: Ask first · Personal: Just do it · undone once", ActionForm.Says(rows[0]));
        Assert.Equal("personal", Assert.Single(rows[0].Used).Place);
        Assert.Equal("It's ready, and waits for your tap.", ActionForm.Says(rows[1]));
    }

    [Fact]
    public void AFormKeepsWhatItDoesntShow()
    {
        var given = (JsonObject)JsonNode.Parse("""{"to":"+15550100","account":"home"}""")!;
        var sent = ActionForm.Filled(given, [("to", " +15550111 "), ("body", "Late")]);
        Assert.Equal("""{"to":"+15550111","account":"home","body":"Late"}""", JsonNode.Parse(sent.ToJsonString())!.ToJsonString().Replace("\\u002B", "+"));
        Assert.Equal("+15550100", (string?)given["to"]);  // the playbook as Delta sent it isn't touched
        var field = (JsonObject)JsonNode.Parse("""{"name":"minutes","default":"15"}""")!;
        Assert.Equal("15", ActionForm.Value(field, null));
        Assert.Equal("", ActionForm.Value(field, given));  // left empty in one that's kept: not what a new one starts as
        Assert.Equal("30", ActionForm.Value(field, new JsonObject { ["minutes"] = 30 }));
    }

    [Fact]
    public void WeekdaysAsTheChatSaysThemAreDays()
    {
        Assert.Equal(["monday", "tuesday", "wednesday", "thursday", "friday", "sunday"], ActionForm.Days(new JsonArray("Sunday", "weekdays")));
    }
}

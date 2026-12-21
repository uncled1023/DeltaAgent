using System.Text.Json.Nodes;
using Delta.Phone.Assistant;
using Xunit;

namespace Delta.Phone.Tests;

/// <summary>The Wellness screen: gaps stay gaps, a chart's scale, and what typing in a day sends.</summary>
public class WellnessFormTests
{
    private static JsonObject Json(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static readonly JsonObject Data = Json("""
        {"today":"2026-12-21","days":[
            {"day":"2026-12-21","steps":4000,"sleepMinutes":null,"sources":{"steps":"garmin"}},
            {"day":"2026-12-19","steps":9000,"sleepMinutes":445,"hrvMs":61.5,"sources":{"steps":"garmin","sleepMinutes":"manual","hrvMs":"manual"}}]}
        """);

    private static readonly JsonObject Sleep = Json("""{"name":"sleepMinutes","label":"Sleep","type":"duration"}""");
    private static readonly JsonObject Steps = Json("""{"name":"steps","label":"Steps","type":"number"}""");

    [Fact]
    public void ADayWithoutAValueIsAGap()
    {
        Assert.Equal([null, 9000d, null, 4000d], WellnessForm.Span(Data, "steps", 4).Select(p => p.Value));
        Assert.Equal([null, 445d, null, null], WellnessForm.Span(Data, "sleepMinutes", 4).Select(p => p.Value));
        Assert.Equal(new DateOnly(2026, 12, 18), WellnessForm.Span(Data, "steps", 4)[0].Day);
    }

    [Fact]
    public void AScaleHasRoundMarks()
    {
        Trend Of(string key) => WellnessForm.Trends.Single(t => t.Key == key);
        List<DayValue> Points(params double?[] values) => [.. values.Select((v, i) => new DayValue(new DateOnly(2026, 12, 1).AddDays(i), v))];
        var sleep = WellnessForm.Scale(Of("sleepMinutes"), Points(400, null, 495));
        Assert.Equal((0, 495), sleep);
        Assert.Equal(["0h", "3h", "6h"], WellnessForm.Marks(Of("sleepMinutes"), sleep.Low, sleep.High).Select(Of("sleepMinutes").Axis));
        // A level has room around it, and one that never changes still has a scale.
        var heart = WellnessForm.Scale(Of("restingHr"), Points(52, 52));
        Assert.Equal((50, 54), heart);
        Assert.InRange(WellnessForm.Marks(Of("restingHr"), heart.Low, heart.High).Count, 2, 4);
        Assert.Equal((0, 100), WellnessForm.Scale(Of("bodyBatteryHigh"), Points(70)));
        // Nothing above zero: still drawn.
        var none = WellnessForm.Scale(Of("steps"), Points(0));
        Assert.True(none.High > none.Low);
    }

    [Theory]
    [InlineData("7:30", 450)]
    [InlineData("7.5", 450)]
    [InlineData("8", 480)]
    [InlineData("7:75", null)]
    [InlineData("7h", null)]
    [InlineData("-1", null)]
    public void SleepIsTypedAsHoursAndMinutes(string text, int? minutes) => Assert.Equal(minutes, WellnessForm.Minutes(text));

    [Fact]
    public void OnlyWhatChangedIsSent()
    {
        var day = (JsonObject)Data["days"]![1]!;
        Assert.Equal(("7:25", null), (WellnessForm.Typed(Sleep, day), WellnessForm.Device(Sleep, day)));
        Assert.Equal(("9000", "Garmin"), (WellnessForm.Typed(Steps, day), WellnessForm.Device(Steps, day)));
        Assert.Equal("", WellnessForm.Typed(Sleep, null));

        Assert.Equal("""{"sleepMinutes":480}""", WellnessForm.Changes([(Sleep, "7:25", "8:00"), (Steps, "", "")]).Values.ToJsonString());
        Assert.Equal("""{"sleepMinutes":null}""", WellnessForm.Changes([(Sleep, "7:25", " ")]).Values.ToJsonString());
        Assert.Empty(WellnessForm.Changes([(Sleep, "7:25", "7:25")]).Values);
        Assert.Contains("7:30", WellnessForm.Changes([(Sleep, "", "lots")]).Problem);
        Assert.Contains("Steps", WellnessForm.Changes([(Steps, "", "many")]).Problem);
    }

    [Fact]
    public void AWorkoutInALine()
    {
        var run = Json("""{"activityType":"trail_running","durationMinutes":52.4,"distanceMeters":8650,"avgHr":151,"calories":640,"trainingLoad":118.2}""");
        Assert.Equal(("Trail running", "52m · 5.4 mi · 151 bpm on average · 640 calories · load 118"), (WellnessForm.KindOf(run), WellnessForm.Facts(run)));
        Assert.Equal("1h 05m", WellnessForm.Facts(Json("""{"activityType":"Yoga","durationMinutes":65}""")));
    }
}

using Delta.Agent;
using Xunit;

namespace Delta.Agent.Tests;

public class InsightDaysTests
{
    private static readonly DateOnly Monday = new(2026, 11, 30);

    [Theory]
    [InlineData("2026-11-30", "Today")]
    [InlineData("2026-12-01", "Tomorrow")]
    [InlineData("2026-11-29", "Yesterday")]
    [InlineData("2026-12-08", "Tue Dec 8")]
    [InlineData("2027-01-24", "Jan 24, 2027")]
    [InlineData("Tue Dec 8 7:00 PM", "Tue Dec 8 7:00 PM")]  // not a plain date: as the check gave it
    [InlineData(null, null)]
    public void ADateIsShownByHowFarOffItIsToday(string? when, string? shown) => Assert.Equal(shown, InsightDays.Show(when, Monday));

    [Theory]
    [InlineData("2026-05-21", "Your The Paper Lanterns show, Fri May 21 at 6:30 PM", "2027-05-21")]     // a year off: Friday in 2027
    [InlineData("2026-01-17", "The tour starts Sun Jan 17 at 10:00 AM", "2027-01-17")]
    [InlineData("2026-12-03", "The board meets Thu Dec 3 at 6:30 PM", "2026-12-03")]          // right already
    [InlineData("2026-12-03", "The board meets Dec 3", "2026-12-03")]                         // no weekday to check by
    [InlineData("Feb 7", "Fri Feb 7", "Feb 7")]                                               // not a plain date
    public void AYearOffIsPutRightByTheWeekdayTheFindingNames(string when, string text, string fixedWhen) =>
        Assert.Equal(fixedWhen, InsightDays.CheckYear(when, text));

    [Theory]
    [InlineData("Seed order call before tonight's board", true)]
    [InlineData("Answer Ray today so the plan is set.", true)]
    [InlineData("It's due tomorrow.", true)]
    [InlineData("Free up this evening", true)]
    [InlineData("The HGC Board Meeting is Thu Dec 3 at 6:30 PM.", false)]
    [InlineData("Todays, tomorrowland", false)]
    public void ADayNamedByHowFarOffItIsIsCaught(string text, bool relative) => Assert.Equal(relative, InsightDays.Relative(text));
}

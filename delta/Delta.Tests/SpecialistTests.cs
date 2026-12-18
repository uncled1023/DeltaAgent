using Xunit;
using Delta.Agent;

namespace Delta.Tests;

/// <summary>Specialists are defined in files: a header, then the brief.</summary>
public class SpecialistTests
{
    [Fact]
    public void ADeskLooksAgainWhenTheCashItsFindingsRestOnHasMoved()
    {
        Assert.True(Specialists.Moved(null, "free=0"));  // a run from before it was kept: once
        Assert.True(Specialists.Moved("free=0", "free=3170"));  // "no cash to pay it down" isn't so now
        Assert.True(Specialists.Moved("free=3170", "free=0"));
        Assert.True(Specialists.Moved("free=3170", "free=2800"));
        Assert.False(Specialists.Moved("free=3170", "free=3050"));  // the day's spending: not worth looking again
        Assert.False(Specialists.Moved("free=0", "free=0"));
        Assert.False(Specialists.Moved("free=100", "free=300"));
    }

    [Fact]
    public void AHandWrittenDefinitionsNamesAreReadHoweverTheyreWritten()
    {
        var d = SpecialistDefinition.Parse("---\nname: finance\nMax_Findings: 2\nsources: money_emails, CashPlan, spending-by-month\n---\nThe brief.", "finance.md")!;

        Assert.Equal(2, d.MaxFindings);
        Assert.Equal(["moneyEmails", "cashPlan", "spendingByMonth"], d.Sources);
    }

    [Fact]
    public void ADefinitionIsItsHeaderAndBrief()
    {
        var d = SpecialistDefinition.Parse("""
            ---
            name: finance
            title: Finance desk
            kind: finance
            time: "07:20"
            maxFindings: 3
            sources: accounts, cashPlan , moneyEmails
            ---
            You are Delta's finance desk.

            Look for good money moves.
            """, "finance.md");

        Assert.NotNull(d);
        Assert.Equal(("finance", "Finance desk", InsightKind.Finance, "07:20", 3, ""), (d.Name, d.Title, d.Kind, d.Time, d.MaxFindings, d.Model));
        Assert.Equal(["accounts", "cashPlan", "moneyEmails"], d.Sources);
        Assert.Equal("You are Delta's finance desk.\n\nLook for good money moves.", d.Brief);
    }

    [Fact]
    public void MissingKeysGetDefaultsAndAFileWithoutANameOrBriefIsNotOne()
    {
        var d = SpecialistDefinition.Parse("---\r\nname: travel\r\n---\r\nWatch the trips.", "travel.md");
        Assert.Equal(("travel", InsightKind.Travel, "07:30", 4), (d!.Title, d.Kind, d.Time, d.MaxFindings));
        Assert.Empty(d.Sources);

        Assert.Null(SpecialistDefinition.Parse("---\ntitle: No name\n---\nA brief.", "x.md"));
        Assert.Null(SpecialistDefinition.Parse("---\nname: empty\n---\n", "x.md"));
        Assert.Null(SpecialistDefinition.Parse("Just a brief, no header.", "x.md"));
    }

    [Fact]
    public void EveryBuiltInDeskReadsOnlySourcesThatExistAndHasItsOwnKind()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Delta.Agent", "specialists");
        var desks = Directory.GetFiles(dir, "*.md").Select(f => SpecialistDefinition.Parse(File.ReadAllText(f), f)).ToList();

        Assert.All(desks, d => Assert.NotNull(d));
        Assert.Equal(["finance", "people", "review", "travel"], desks.Select(d => d!.Name).Order());
        Assert.Equal(desks.Count, desks.Select(d => d!.Kind).Distinct().Count());  // reactions tune each one alone
        Assert.All(desks, d => Assert.All(d!.Sources, s => Assert.Contains(s, SpecialistSources.Names)));
        Assert.Equal(
            [InsightKind.Finance, InsightKind.People, InsightKind.Review, InsightKind.Travel],
            desks.OrderBy(d => d!.Name).Select(d => d!.Kind));
    }

    [Theory]
    [InlineData("money", "finance")]
    [InlineData("cash-plan", "finance")]
    [InlineData("trip-lodging", "travel")]
    [InlineData("their-clash", "people")]
    [InlineData("birthday", "people")]
    [InlineData("home-battery", "review")]
    public void ANoteOnAFixedCheckGoesToTheDeskForItsArea(string kind, string desk) => Assert.Equal(desk, Specialists.AreaOf(EnumText.Parse<InsightKind>(kind)!.Value));
}

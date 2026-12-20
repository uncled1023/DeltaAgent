using System.Text.Json;
using Xunit;
using Delta.Agent;
using Microsoft.Data.Sqlite;

namespace Delta.Agent.Tests;

/// <summary>The user's credit cards (<see cref="CreditCards"/>): one row per card, what the user says kept as theirs.</summary>
public sealed class CreditCardsTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-cards-" + Guid.NewGuid().ToString("N"));
    private readonly CreditCards _cards;

    public CreditCardsTests()
    {
        Directory.CreateDirectory(_dir);
        _cards = new CreditCards(new DeltaOptions { DataDirectory = _dir });
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
            // still held by a pooled connection being closed; the temp folder is cleaned later
        }
    }

    [Fact]
    public void WhatsSaidReplacesWhatWasKeptAndTheRestStays()
    {
        _cards.Tell(new CardChange("Meridian", Apr: 26.99, Note: "the travel card"), null, Now);
        var both = _cards.Tell(new CardChange("meridian", PromoApr: 0, PromoEnds: new DateOnly(2027, 1, 31), PromoBalance: 4200), null, Now);

        Assert.Equal("Meridian", both.Name);  // the name as first saved
        Assert.Equal((26.99, 0.0, PromoKind.BalanceTransfer, 4200.0, "the travel card"),
            (both.Apr, both.PromoApr, both.PromoKind, both.PromoBalance, both.Note));  // a 0% promotion is a balance transfer
        Assert.Equal(("you", true), (both.Source, both.Confirmed));
        Assert.Equal(["Apr", "Note", "PromoApr", "PromoEnds", "PromoBalance"], both.YourFields);
        Assert.Equal(both.Id, Assert.Single(_cards.All()).Id);
    }

    [Fact]
    public void PaidInFullIsSaidAndUnsaid()
    {
        Assert.True(_cards.Tell(new CardChange("Northfield", PaidInFull: true), null, Now).PaidInFull);
        Assert.True(_cards.Tell(new CardChange("Northfield", Apr: 29.99), null, Now).PaidInFull);  // not said again: kept
        Assert.False(_cards.Tell(new CardChange("northfield", PaidInFull: false), null, Now).PaidInFull);
    }

    [Theory]
    [InlineData("2026-10-14 2026-11-14 2026-12-14", 14)]
    [InlineData("2026-10-31 2026-11-30", 31)]  // the month's last day
    [InlineData("2026-08-30 2026-09-30 2026-06-29", 30)]  // the 30th is September's last day too; two of three months
    [InlineData("2027-01-30 2027-02-28", 30)]  // and February's
    [InlineData("2026-10-14 2026-11-20", null)]  // no two months agree
    [InlineData("2026-09-04 2026-10-16 2026-11-04 2026-12-16", 16)]  // as many months each: the latest (a bank can move it)
    [InlineData("2026-09-04 2026-10-04 2026-11-04 2026-12-16", 4)]  // the most months
    [InlineData("2026-12-14", null)]  // one month isn't enough
    public void ACardsDueDayIsTheDayItsMonthsAgreeOn(string dates, int? day) =>
        Assert.Equal(day, CreditCards.DueDayOf(dates.Split(' ').Select(d => DateOnly.Parse(d, System.Globalization.CultureInfo.InvariantCulture))));

    [Fact]
    public void ACardsDueDayIsLearnedFromItsBanksEmailsAndTheUsersStaysTheirs()
    {
        MonarchAccount[] accounts =
        [
            new("pv", "Market Juniper Visa (...4821)", "Credit Card", "Harbor", -186.91, "self"),
            new("sp", "Topas Preferred Visa", "Credit Card", "Harbor", -2434.25, "self"),
            new("ci", "Meridian Classic", "Credit Card", "Meridian Online", -5040, "self"),
            new("nf", "Signal Visa Signature Card", "Credit Card", "Northfield Bank", -89.81, "self"),
        ];
        MailNotice N(NoticeKind kind, string service, string date, string payee = "Harbor", string summary = "") =>
            new("m" + service + date, "personal", Now, "x", "x.com", "s", kind, service, "$35.00",
                DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture), false, summary, "", payee);
        MailNotice[] notices =
        [
            N(NoticeKind.BillDue, "Juniper Visa statement", "2026-10-14"),
            N(NoticeKind.Autopay, "Juniper Visa automatic payment", "2026-11-14"),
            N(NoticeKind.PaymentScheduled, "Juniper Visa", "2026-12-14", summary: "Harbor will pay the $35.00 minimum on Juniper Visa Dec 14."),
            N(NoticeKind.BillDue, "Topaz Preferred statement", "2026-10-31"),
            N(NoticeKind.BillDue, "Topaz Preferred statement", "2026-11-30"),
            // Payments the user scheduled, on days they chose: not its due day.
            N(NoticeKind.PaymentScheduled, "Meridian payment", "2026-11-02", "Meridian", "Meridian scheduled a $600.00 card payment from your account."),
            N(NoticeKind.PaymentScheduled, "Meridian payment", "2026-12-02", "Meridian", "Meridian scheduled a $600.00 card payment from your account."),
            N(NoticeKind.Autopay, "Signal Visa autopay", "2026-11-22", "Northfield Bank"),
            N(NoticeKind.Autopay, "Signal Visa autopay", "2026-12-22", "Northfield Bank"),
        ];
        // Told of before by its bank's name alone: the same card, not a second one.
        _cards.Tell(new CardChange("Northfield", PaidInFull: true), null, Now);
        // "Harbor" would be either of Harbor's two cards: neither is it, and each gets its own.
        _cards.Tell(new CardChange("Harbor", Note: "both of them"), null, Now);

        Assert.Equal(3, _cards.LearnDueDays(notices, accounts, Now));

        var juniper = _cards.All().Single(c => c.MonarchAccountId == "pv");
        Assert.Equal((14, "Market Juniper Visa", "Harbor's emails", false), (juniper.DueDay, juniper.Name, juniper.Source, juniper.Confirmed));
        Assert.Equal(31, _cards.All().Single(c => c.MonarchAccountId == "sp").DueDay);
        Assert.Equal(new DateOnly(2027, 2, 28), _cards.All().Single(c => c.MonarchAccountId == "sp").NextDue(new DateOnly(2027, 2, 1)));
        var northfield = _cards.All().Single(c => c.Name == "Northfield");
        Assert.Equal((22, true, "you", (string?)null), (northfield.DueDay, northfield.PaidInFull, northfield.Source, northfield.MonarchAccountId));
        Assert.Null(_cards.All().Single(c => c.Name == "Harbor").DueDay);
        Assert.Equal(4, _cards.All().Count);  // Northfield, Harbor, and Harbor's two; nothing of Meridian
        // The cash plan finds each by its account before any name.
        Assert.Equal(14, CreditCard.For(_cards.All(), accounts[0])?.DueDay);
        Assert.Equal(0, _cards.LearnDueDays(notices, accounts, Now));  // nothing new

        // The user's own day stays, whatever the emails say; set from chat or the page.
        _cards.Tell(new CardChange("Juniper", DueDay: 16), accounts[0], Now);
        Assert.Equal(0, _cards.LearnDueDays(notices, accounts, Now));
        Assert.Equal(16, _cards.All().Single(c => c.MonarchAccountId == "pv").DueDay);
        // The page's editor, left as it was learned, leaves it learned.
        var topaz = _cards.Replace(new CardChange("Topaz", Apr: 25.99, PaidInFull: false, DueDay: 31), accounts[1], Now);
        Assert.DoesNotContain("DueDay", topaz.YourFields);
    }

    [Fact]
    public void FromItsMonarchAccountACardKnowsWhichCardItIs()
    {
        var account = new MonarchAccount("acc-7", "Market Juniper Visa (...4821)®", "Credit Card", "Harbor", -310, "self");

        var card = _cards.Replace(new CardChange("Juniper", Apr: 24.24, PaidInFull: false), account, Now);

        Assert.Equal(("acc-7", "Harbor", "Market Juniper Visa", "Visa", "4821"),
            (card.MonarchAccountId, card.Issuer, card.Product, card.Network, card.Last4));
        // Its bank's other card isn't it, whatever the names.
        Assert.False(card.Matches(new MonarchAccount("acc-8", "Juniper Rewards", "Credit Card", "Harbor", -20, "self")));
        Assert.True(card.Matches(account with { Name = "Renamed in Monarch" }));
        // Saved again from the page under another name: the same card, by its account.
        Assert.Equal(card.Id, _cards.Replace(new CardChange("Harbor Juniper", Apr: 22.0), account, Now).Id);
        Assert.Single(_cards.All());
    }

    [Fact]
    public void ThePagesEditorSetsTheTermsExactlyAndKeepsWhichCardItIs()
    {
        var account = new MonarchAccount("acc-1", "Keystone Card", "Credit Card", "Keystone", -900, "self");
        _cards.Replace(new CardChange("Keystone", 22.5, 9.99, new DateOnly(2027, 3, 1), PromoKind.Intro, null, false, "promo from the mailer"), account, Now);

        var card = _cards.Replace(new CardChange("Keystone", Apr: 22.5), account, Now);  // the promotion removed

        Assert.Equal(((DateOnly?)null, (double?)null, (bool?)null), (card.PromoEnds, card.PromoApr, card.PaidInFull));
        Assert.Equal(("acc-1", "promo from the mailer"), (card.MonarchAccountId, card.Note));
    }

    [Fact]
    public void ACardIsForgottenByItsNameInAnyCase()
    {
        _cards.Tell(new CardChange("Keystone", 22.5, 9.99, new DateOnly(2027, 3, 1), PromoKind.Intro), null, Now);

        Assert.True(_cards.Remove(" KEYSTONE "));
        Assert.False(_cards.Remove("Keystone"));
        Assert.Empty(_cards.All());
    }

    [Fact]
    public void AKindGoesOutByItsCamelCaseNameAndIsReadFromAnyWords()
    {
        var card = _cards.Tell(new CardChange("Store", PromoApr: 0, PromoEnds: new DateOnly(2027, 6, 1), PromoKind: PromoKind.DeferredInterest), null, Now);

        Assert.Contains("\"promoKind\":\"deferredInterest\"", JsonSerializer.Serialize(card, JsonSerializerOptions.Web));
        Assert.Equal(PromoKind.BalanceTransfer, JsonSerializer.Deserialize<PromoKind>("\"balanceTransfer\"", JsonSerializerOptions.Web));
        foreach (var words in new[] { "balance_transfer", "balance transfer", "balanceTransfer", "BalanceTransfer", "BALANCE-TRANSFER" })
        {
            Assert.Equal(PromoKind.BalanceTransfer, EnumText.Parse<PromoKind>(words));
        }
        Assert.Null(EnumText.Parse<PromoKind>("1"));
        Assert.Null(EnumText.Parse<PromoKind>("cashback"));
        Assert.Equal("deferred interest", PromoKind.DeferredInterest.Words());
    }
}

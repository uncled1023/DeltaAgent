using Xunit;
using Delta.Agent;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Delta.Agent.Tests;

/// <summary>Packages from shipping emails and Informed Delivery, pickup deadlines at the post office, and the cards.</summary>
public sealed class PackagesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-packages-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;
    private readonly Packages _packages;

    private static readonly DateTimeOffset Nov20 = new(2026, 11, 20, 9, 0, 0, TimeSpan.FromHours(-7));

    public PackagesTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions { DataDirectory = _dir, You = new You { Name = "Jordan" } };
        // Reading mail needs the IMAP side, which these tests don't touch: only the records, merging and cards.
        _packages = new Packages(_options, null!, null!, NullLogger<Packages>.Instance);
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
        }
    }

    private static PackageUpdate U(PackageStatus status, string tracking = "", string store = "", string items = "", string order = "",
        DateOnly? expected = null, PackageCarrier carrier = PackageCarrier.Other, bool signature = false, DateOnly? pickupBy = null, bool poBox = false) =>
        new(tracking, carrier, store, items, order, status, expected, "", signature, pickupBy, poBox, "");

    private static DateOnly D(string day) => Days.Parse(day) ?? throw new ArgumentException(day);

    [Fact]
    public void ADigestsPackageListIsReadWithoutAModel()
    {
        // As the HTML reads once its tags are stripped (a made-up digest in the real layout).
        const string text = "MAIL View Dashboard Expected Today 1 item(s) PACKAGES View Dashboard Expected Today 0 item(s) No packages are available " +
            "to display. Expected 1-2 Days 1 item(s) FROM: PARCELHAUS - NV 9261290100000000123456 9261290100000000123456 Estimated Delivery on: " +
            "Friday, Nov 13 Awaiting From Sender 1 item(s) FROM: PRINTLOFT WEST 9261290100000000654321 9261290100000000654321 Outbound 0 " +
            "item(s) No packages are available to display. Informed Delivery ® at Your Fingertips!";

        var rows = Packages.ParseDigest(text, new DateOnly(2026, 11, 12));

        Assert.Equal(2, rows.Count);
        Assert.Equal(new Packages.DigestPackage("expected", "PARCELHAUS - NV", "9261290100000000123456", D("2026-11-13")), rows[0]);
        Assert.Equal(new Packages.DigestPackage("awaiting", "PRINTLOFT WEST", "9261290100000000654321", null), rows[1]);
        Assert.Empty(Packages.ParseDigest("No packages are available to display.", new DateOnly(2026, 11, 12)));
    }

    [Fact]
    public void UpdatesForOneTrackingNumberAreOnePackage()
    {
        var id = _packages.Upsert(U(PackageStatus.LabelCreated, "9261 2901 0000 0000 1234 56", "Parcelhaus", carrier: PackageCarrier.Usps), Nov20, PackageSource.Digest, "d1");
        _packages.Upsert(U(PackageStatus.InTransit, "9261290100000000123456", "Etsy", "Birthday card", expected: D("2026-11-22")), Nov20.AddDays(1), PackageSource.Email, "e1");
        _packages.Upsert(U(PackageStatus.OutForDelivery, "9261290100000000123456"), Nov20.AddDays(2), PackageSource.Email, "e2");
        _packages.Upsert(U(PackageStatus.InTransit, "9261290100000000123456"), Nov20.AddHours(30), PackageSource.Digest, "d2");  // older news arriving late

        var p = _packages.Get(id)!;
        Assert.Equal((PackageCarrier.Usps, "Parcelhaus", "Birthday card", PackageStatus.OutForDelivery), (p.Carrier, p.Store, p.Items, p.Status));
        Assert.Equal(4, _packages.Events(id).Count);
    }

    [Fact]
    public void WaitingAtThePostOfficeStartsTheTwoWeekClock()
    {
        var id = _packages.Upsert(U(PackageStatus.Held, "9405511800000000111111", "Amazon", "Kindle", carrier: PackageCarrier.Usps, signature: true), Nov20, PackageSource.Email, "e1");

        var p = _packages.Get(id)!;
        Assert.True(p.Waiting);
        Assert.Equal(((DateOnly?)D("2026-11-20"), (DateOnly?)D("2026-12-05")), (p.HeldSince, p.PickupBy));  // USPS holds 15 days

        // A notice that says the date wins.
        var other = _packages.Upsert(U(PackageStatus.Held, "EJ000000011US", pickupBy: D("2026-12-01"), carrier: PackageCarrier.Usps), Nov20, PackageSource.Slip, null);
        Assert.Equal(D("2026-12-01"), _packages.Get(other)!.PickupBy);

        Assert.True(_packages.PickedUp(id));
        Assert.False(_packages.Get(id)!.Waiting);
        Assert.Equal("Picked up", Packages.View(_packages.Get(id)!, new DateOnly(2026, 11, 22), null).Chip);
    }

    [Fact]
    public void AStoresOrderEmailAndTheCarriersEmailsBecomeOnePackage()
    {
        // Chewy writes with its own order number and no tracking; FedEx with the tracking number and a different reference.
        var order = _packages.Upsert(U(PackageStatus.Ordered, store: "Chewy", items: "Chicken dog food, 30-lb bag", order: "5200000002"), Nov20, PackageSource.Email, "c1");
        _packages.Upsert(U(PackageStatus.Delivered, store: "Chewy", items: "Chicken dog food", order: "5200000002"), Nov20.AddDays(1).AddHours(5), PackageSource.Email, "c2");
        var fedex = _packages.Upsert(U(PackageStatus.InTransit, "771200000011", "Chewy", order: "QXRT7Y2MLB4KZ9WNHPDA", carrier: PackageCarrier.Fedex), Nov20.AddDays(1), PackageSource.Email, "f1");
        _packages.Upsert(U(PackageStatus.Delivered, "771200000011", "Chewy", carrier: PackageCarrier.Fedex), Nov20.AddDays(1).AddHours(4), PackageSource.Email, "f2");
        // A second, later Chewy shipment stays its own.
        var second = _packages.Upsert(U(PackageStatus.InTransit, "771200000022", "Chewy", carrier: PackageCarrier.Fedex, expected: D("2026-11-27")), Nov20.AddDays(6), PackageSource.Email, "f3");

        Assert.Equal(1, _packages.MergeDuplicates());

        Assert.Null(_packages.Get(order));
        var p = _packages.Get(fedex)!;
        Assert.Equal(("Chicken dog food, 30-lb bag", PackageStatus.Delivered, PackageCarrier.Fedex), (p.Items, p.Status, p.Carrier));
        Assert.Equal(4, _packages.Events(fedex).Count);
        Assert.NotNull(_packages.Get(second));
    }

    [Fact]
    public void TheNextOrderOfTheSameThingIsItsOwnPackage()
    {
        // Chewy's Autoship: one bag ordered, shipped by FedEx and delivered; the next bag ordered the day after, no tracking yet.
        const string food = "Turkey and rice dog food, 28-lb bag";
        var first = _packages.Upsert(U(PackageStatus.Ordered, store: "Chewy", items: food), Nov20.AddDays(4), PackageSource.Email, "c1");
        _packages.Upsert(U(PackageStatus.LabelCreated, store: "Chewy", items: food), Nov20.AddDays(5), PackageSource.Email, "c2");
        var fedex = _packages.Upsert(U(PackageStatus.InTransit, "771200000022", "Chewy", food, carrier: PackageCarrier.Fedex), Nov20.AddDays(6), PackageSource.Email, "f1");
        _packages.Upsert(U(PackageStatus.Delivered, "771200000022", "Chewy", carrier: PackageCarrier.Fedex), Nov20.AddDays(7), PackageSource.Email, "f2");
        _packages.Upsert(U(PackageStatus.Delivered, store: "Chewy", items: food), Nov20.AddDays(7).AddMinutes(14), PackageSource.Email, "c3");
        var next = _packages.Upsert(U(PackageStatus.Ordered, store: "Chewy", items: food), Nov20.AddDays(8), PackageSource.Email, "c4");

        Assert.Equal(first, fedex);  // the tracking number found its order
        Assert.NotEqual(first, next);
        Assert.Equal(1, _packages.MergeDuplicates());  // Chewy's own "delivered" joins the shipment; the next order doesn't

        Assert.Equal((PackageStatus.Delivered, 5), (_packages.Get(fedex)!.Status, _packages.Events(fedex).Count));
        Assert.Equal((PackageStatus.Ordered, 1), (_packages.Get(next)!.Status, _packages.Events(next).Count));

        // The next order ships; one more placed while it's on its way is its own package too.
        var shipping = _packages.Upsert(U(PackageStatus.InTransit, "771200000033", "Chewy", food, carrier: PackageCarrier.Fedex), Nov20.AddDays(9), PackageSource.Email, "f3");
        var another = _packages.Upsert(U(PackageStatus.Ordered, store: "Chewy", items: food), Nov20.AddDays(9).AddHours(2), PackageSource.Email, "c5");
        Assert.Equal(next, shipping);
        Assert.NotEqual(shipping, another);
        Assert.Equal(0, _packages.MergeDuplicates());
        Assert.Equal((PackageStatus.InTransit, 2), (_packages.Get(shipping)!.Status, _packages.Events(shipping).Count));
    }

    [Fact]
    public void TwoEmailsAboutOneOrderAreOnePackage()
    {
        // Chewy, 4 seconds apart: "You're set with Autoship." and "We're getting your Autoship order ready".
        // The first one's "order number", as read, was the subscription's name.
        var set = _packages.Upsert(U(PackageStatus.Ordered, store: "Chewy", items: "Joyflex joint soft chews, dental wipes", order: "Autoship #10"), Nov20, PackageSource.Email, "c1");
        var ready = _packages.Upsert(U(PackageStatus.Ordered, store: "Chewy", items: "PetWell Joyflex dog soft chews, 120 count", order: "5200000001"), Nov20.AddSeconds(4), PackageSource.Email, "c2");
        Assert.Equal(set, ready);
        Assert.Equal(2, _packages.Events(set).Count);
        Assert.Equal("5200000001", _packages.Get(set)!.OrderRef);
        Assert.Equal(["", "5200000001", "112-4456789-1234567", "W12345", "7K2QAZ9XB3M", "QXRT7Y2MLB4KZ9WNHPDA", ""],
            new[] { "Autoship #10", "5200000001", "112-4456789-1234567", "#W12345", "Order No. 7K2QAZ9XB3M", "QXRT7Y2MLB4KZ9WNHPDA", "Gift" }
                .Select(Packages.OrderNumberOrNone));

        // Different things ordered the same minute stay apart, and so do orders with different numbers.
        var boots = _packages.Upsert(U(PackageStatus.Ordered, store: "Amazon", items: "Rain boots"), Nov20, PackageSource.Email, "a1");
        var groceries = _packages.Upsert(U(PackageStatus.Ordered, store: "Amazon", items: "Pantry staples: coffee, rice"), Nov20.AddMinutes(1), PackageSource.Email, "a2");
        var again = _packages.Upsert(U(PackageStatus.Ordered, store: "Amazon", items: "Rain boots, size 9", order: "112-555"), Nov20.AddMinutes(2), PackageSource.Email, "a3");
        var other = _packages.Upsert(U(PackageStatus.Ordered, store: "Amazon", items: "Rain boots, size 9", order: "112-777"), Nov20.AddMinutes(3), PackageSource.Email, "a4");
        Assert.NotEqual(boots, groceries);
        Assert.Equal(boots, again);
        Assert.NotEqual(again, other);
        Assert.False(Packages.SharesAThing("Chicken dog food, 30-lb bag", "Joyflex dog soft chews"));
    }

    [Fact]
    public void PackagesNothingMoreWillBeHeardAboutDropOff()
    {
        var now = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.FromHours(-7));
        _packages.Upsert(U(PackageStatus.InTransit, "9261290100000000654321", "Printloft", expected: D("2026-11-05")), Nov20.AddDays(-16), PackageSource.Digest, "d1");  // USPS never says delivered
        _packages.Upsert(U(PackageStatus.OutForDelivery, "00040200000000000011", "Etsy"), Nov20, PackageSource.Email, "e1");
        _packages.Upsert(U(PackageStatus.Cancelled, store: "Chewy", order: "5200000003"), now.AddHours(-2), PackageSource.Email, "e2");
        var waiting = _packages.Upsert(U(PackageStatus.Held, "EJ000000011US", carrier: PackageCarrier.Usps), Nov20.AddDays(-20), PackageSource.Slip, null);  // past its deadline, still shown
        var coming = _packages.Upsert(U(PackageStatus.InTransit, "1Z999AA10123456784", "Target", expected: D("2026-11-28"), carrier: PackageCarrier.Ups), now.AddHours(-3), PackageSource.Email, "e3");

        Assert.Equal([waiting, coming], _packages.Current(now).Select(p => p.Id));
    }

    [Fact]
    public void TheCardSaysWhatMattersNow()
    {
        var today = new DateOnly(2026, 11, 27);
        var id = _packages.Upsert(U(PackageStatus.Held, "EJ000000011US", "County of Riverton", "certified letter", carrier: PackageCarrier.Usps, signature: true,
            pickupBy: D("2026-11-29")), Nov20, PackageSource.Slip, null);

        var card = Packages.View(_packages.Get(id)!, today, "Ridgeview Post Office");

        Assert.Equal(("At the post office · pick up by Sunday", "bad", 3, 2), (card.Chip, card.Tone, card.Stage, card.DaysLeft));
        Assert.Equal("At the post office", card.Steps[3]);
        Assert.Contains(card.Notes, n => n.Text.StartsWith("Goes back to the sender after Sun Nov 29 (2 days left)", StringComparison.Ordinal));
        Assert.Contains(card.Notes, n => n.Text == "Needs a signature: bring ID.");
        Assert.Contains(card.Notes, n => n.Text == "Waiting at Ridgeview Post Office.");
        Assert.StartsWith("https://tools.usps.com/", card.TrackUrl);

        var coming = _packages.Upsert(U(PackageStatus.InTransit, "1Z999AA10123456784", "Target", "towels", expected: D("2026-11-28"), carrier: PackageCarrier.Ups), Nov20, PackageSource.Email, "e1");
        Assert.Equal(("Arriving tomorrow", "info", 1), (Packages.View(_packages.Get(coming)!, today, null) is var c ? (c.Chip, c.Tone, c.Stage) : default));
    }

    [Fact]
    public void TheWatchtowerRemindsUntilItsPickedUp()
    {
        var today = new DateOnly(2026, 11, 27);
        var soon = _packages.Upsert(U(PackageStatus.Held, "EJ1", "Amazon", "Kindle", carrier: PackageCarrier.Usps, pickupBy: D("2026-12-05")), Nov20, PackageSource.Email, "e1");
        var last = _packages.Upsert(U(PackageStatus.Held, "EJ2", "County Assessor", "certified letter", carrier: PackageCarrier.Usps, pickupBy: D("2026-11-28"), signature: true), Nov20, PackageSource.Slip, null);
        _packages.Upsert(U(PackageStatus.InTransit, "1Z2", "Target", "towels", carrier: PackageCarrier.Ups, poBox: true, expected: D("2026-11-29")), Nov20, PackageSource.Email, "e2");
        var mail = new List<MailPiece>
        {
            new(1, "m1", D("2026-11-27"), 0, "Ridgeview County Clerk", MailPieceKind.Legal, true, "Property tax notice"),
            new(2, "m1", D("2026-11-27"), 1, "Express", MailPieceKind.CatalogOrAd, false, "Holiday ad"),
        };

        var found = Watchtower.FromPackages(_packages.Current(new DateTimeOffset(2026, 11, 27, 9, 0, 0, TimeSpan.FromHours(-7))), mail, today,
            new You { PostOffice = new PostOffice { Name = "the Ridgeview post office" } });

        Assert.Contains(found, i => i.Key == $"pickup:{soon}:new" && i.Severity == InsightSeverity.Urgent && i.Title == "Pick up Amazon: Kindle at the Ridgeview post office");
        var lastDay = Assert.Single(found, i => i.Key == $"pickup:{last}:last");
        Assert.Contains("(tomorrow is the last day). It needs a signature: bring ID.", lastDay.Detail);
        Assert.Contains(found, i => i.Kind == InsightKind.PackageAddress && i.Title == "UPS can't deliver to your PO box");
        Assert.Single(found, i => i.Kind == InsightKind.MailPiece && i.Title == "Mail from Ridgeview County Clerk today");

        Assert.DoesNotContain(Watchtower.FromPackages(_packages.Current(DateTimeOffset.Now), [], today, new You { CarriersDeliverToBox = true }), i => i.Kind == InsightKind.PackageAddress);
        Assert.False(Tuning.Mutable($"insight:{InsightKind.PackagePickup.Name()}"));
    }

    [Fact]
    public void OnlyUspsNeedsTheBoxNumber()
    {
        // As the user put it: UPS, FedEx, OnTrac and the others deliver to the PO box or the house either way; USPS doesn't deliver to the house.
        var you = new You
        {
            Mailing = PostalAddress.Parse("PO Box 118, Ridgeview, CO 80000"), Shipping = PostalAddress.Parse("410 Maple Dr #118, Ridgeview, CO 80000"),
            PostOffice = new PostOffice { Name = "Ridgeview Post Office" }, CarriersDeliverToBox = true,
        };
        Package Shipped(PackageCarrier carrier, string shipTo, bool poBox = false) =>
            _packages.Get(_packages.Upsert(U(PackageStatus.InTransit, $"T{Guid.NewGuid():N}", "Target", "towels", carrier: carrier, poBox: poBox) with { ShipTo = shipTo },
                Nov20, PackageSource.Email, null))!;

        string? Check(Package p) => Packages.AddressProblem(p, you);

        // As real shipping emails show it (Etsy by USPS; Chewy by FedEx without the box, left at the front door).
        Assert.Null(Check(Shipped(PackageCarrier.Usps, "410 Maple Dr #118, RIDGEVIEW, CO 80000")));
        Assert.Null(Check(Shipped(PackageCarrier.Fedex, "410 MAPLE DR, RIDGEVIEW, CO 800001234")));
        Assert.Null(Check(Shipped(PackageCarrier.Ups, "PO Box 118, Ridgeview, CO 80000", poBox: true)));
        Assert.Null(Check(Shipped(PackageCarrier.Usps, "410 MAPLE DR PO BOX 118 RIDGEVIEW CO 80000 USA")));
        Assert.Null(Check(Shipped(PackageCarrier.Usps, "PO Box 118, Ridgeview, CO 80000", poBox: true)));
        Assert.Equal(Packages.NoBox, Check(Shipped(PackageCarrier.Usps, "410 Maple Drive, Ridgeview, CO 80000")));
        Assert.Null(Check(Shipped(PackageCarrier.Usps, "Ridgeview, CO")));  // the email hides the street: can't tell
        Assert.Null(Check(Shipped(PackageCarrier.Usps, "1200 Main St, Springfield, IL 62701")));  // somewhere else (a gift, work)
        // Without street addressing, any carrier but USPS to the box is wrong, address shown or not.
        Assert.Equal(Packages.OnlyUsps, Packages.AddressProblem(Shipped(PackageCarrier.Ups, "", poBox: true), you with { CarriersDeliverToBox = false }));

        var found = Watchtower.FromPackages([Shipped(PackageCarrier.Usps, "410 MAPLE DR, RIDGEVIEW, CO 80000")], [], new DateOnly(2026, 11, 27), you);
        var insight = Assert.Single(found, i => i.Kind == InsightKind.PackageAddress);
        Assert.Equal("Target: towels is missing your box number", insight.Title);
        Assert.Equal("It's shipping by USPS to \"410 MAPLE DR, RIDGEVIEW, CO 80000\" without #118, and USPS only delivers to the box. Change " +
            "the address with Target if you still can. Use 410 Maple Dr #118, Ridgeview, CO 80000.", insight.Detail);
    }

    [Fact]
    public void AStoresOrdersWithDifferentItemsStayApart()
    {
        // Amazon's emails had no tracking numbers: one order's items were joined to another's.
        var grocery = _packages.Upsert(U(PackageStatus.InTransit, store: "Amazon", items: "Grocery", carrier: PackageCarrier.Amazon), Nov20, PackageSource.Email, "g1");
        var boots = _packages.Upsert(U(PackageStatus.InTransit, store: "Amazon", items: "Boots", carrier: PackageCarrier.Amazon), Nov20.AddHours(6), PackageSource.Email, "j1");
        var update = _packages.Upsert(U(PackageStatus.Delivered, store: "Amazon", carrier: PackageCarrier.Amazon), Nov20.AddDays(1), PackageSource.Email, "j2");  // says nothing of what

        Assert.NotEqual(grocery, boots);
        Assert.Equal("Grocery", _packages.Get(grocery)!.Items);
        Assert.Equal(PackageStatus.InTransit, _packages.Get(grocery)!.Status);
        Assert.NotEqual(grocery, update);  // with two open, an update that doesn't say which joins neither
    }

    [Fact]
    public void ACarrierIsAskedAboutPackagesOnTheirWayEveryCoupleOfHours()
    {
        var now = Nov20.AddDays(2);
        PackageCarrier[] keys = [PackageCarrier.Ups, PackageCarrier.Fedex];
        var ups = _packages.Get(_packages.Upsert(U(PackageStatus.InTransit, "1Z999AA10123456784", "Target", "towels", carrier: PackageCarrier.Ups), Nov20, PackageSource.Email, "u1"))!;
        var usps = _packages.Get(_packages.Upsert(U(PackageStatus.InTransit, "9400111899223456789012", "Etsy", "cards", carrier: PackageCarrier.Usps), Nov20, PackageSource.Email, "s1"))!;
        var done = _packages.Get(_packages.Upsert(U(PackageStatus.Delivered, "771234567890", "Chewy", "dog food", carrier: PackageCarrier.Fedex), Nov20, PackageSource.Email, "f1"))!;

        Assert.True(CarrierTracking.Due(ups, null, now, keys));
        Assert.True(CarrierTracking.Due(ups, now.AddHours(-3), now, keys));
        Assert.False(CarrierTracking.Due(ups, now.AddHours(-1), now, keys));               // checked an hour ago
        Assert.True(CarrierTracking.Due(ups with { Status = PackageStatus.OutForDelivery }, now.AddHours(-1), now, keys));  // today: every half hour
        Assert.False(CarrierTracking.Due(usps, null, now, keys));                          // no USPS keys
        Assert.False(CarrierTracking.Due(done, null, now, keys));                          // delivered
        Assert.False(CarrierTracking.Due(ups with { Tracking = "" }, null, now, keys));    // nothing to ask about
    }

    [Fact]
    public void AStoreIsOneStoreHoweverItsNamedAndAnOrderNumberIsntItems()
    {
        // Chewy's own email said "Chewy", FedEx's "Chewy.com".
        Assert.Equal(Packages.StoreKey("Chewy"), Packages.StoreKey("Chewy.com"));
        Assert.Equal(Packages.StoreKey("Chewy"), Packages.StoreKey("Chewy, Inc."));
        Assert.Equal(Packages.StoreKey("Etsy"), Packages.StoreKey("Etsy (MossAndMapleCo)"));
        Assert.NotEqual(Packages.StoreKey("Chewy"), Packages.StoreKey("Etsy"));

        Assert.Equal("", Packages.ItemsOrNone("Order 7K2QAZ9XB3M4TPLD8NWQ"));
        Assert.Equal("", Packages.ItemsOrNone("#112-4456789-1234567"));
        Assert.Equal("Kindle", Packages.ItemsOrNone("Kindle"));
        Assert.Equal("PS5 controller", Packages.ItemsOrNone("PS5 controller"));
    }

    [Fact]
    public void WhatTheUserDidSurvivesARebuild()
    {
        var kindle = _packages.Upsert(U(PackageStatus.Held, "EJ987654321US", "Amazon", "Kindle", carrier: PackageCarrier.Usps), Nov20, PackageSource.Email, "k1");
        var junk = _packages.Upsert(U(PackageStatus.InTransit, "1Z999AA10123456784", "Temu", "phone case", carrier: PackageCarrier.Ups), Nov20, PackageSource.Email, "t1");
        _packages.PickedUp(kindle);
        _packages.Hide(junk);

        _packages.RebuildIfOutdated();  // the packages go; the emails are read again
        Assert.Null(_packages.Get(kindle));
        var again = _packages.Upsert(U(PackageStatus.Held, "EJ987654321US", "Amazon", "Kindle", carrier: PackageCarrier.Usps), Nov20, PackageSource.Email, "k1");
        var junkAgain = _packages.Upsert(U(PackageStatus.InTransit, "1Z999AA10123456784", "Temu", "phone case", carrier: PackageCarrier.Ups), Nov20, PackageSource.Email, "t1");
        _packages.ApplyDecisions();

        Assert.Equal(PackageState.PickedUp, _packages.Get(again)!.State);
        Assert.Equal(PackageState.Hidden, _packages.Get(junkAgain)!.State);
        _packages.RebuildIfOutdated();  // once per build version
        Assert.NotNull(_packages.Get(again));
    }

    [Fact]
    public void AnOlderNoticeReadLaterMovesTheWaitsStart()
    {
        var p = _packages.Upsert(U(PackageStatus.Held, "EJ123456789US", "County Assessor", "letter", carrier: PackageCarrier.Usps), Nov20.AddDays(3), PackageSource.Email, "late");
        _packages.Upsert(U(PackageStatus.Held, "EJ123456789US", "County Assessor", "letter", carrier: PackageCarrier.Usps), Nov20, PackageSource.Email, "early");

        var held = _packages.Get(p)!;
        Assert.Equal(D("2026-11-20"), held.HeldSince);
        Assert.Equal(D("2026-12-05"), held.PickupBy);  // 15 days from the first notice, not the second
    }

    [Fact]
    public void OnlyShippingMailIsRead()
    {
        Assert.True(Packages.IsShipping("TrackingUpdates@fedex.com", "Your shipment was delivered 771200000022"));
        Assert.True(Packages.IsShipping("service@chewy.com", "Your Autoship package will arrive today between 9 am and 1 pm"));
        Assert.True(Packages.IsShipping("no-reply@account.etsy.com", "Etsy order 4200000001 is out for delivery"));
        Assert.True(Packages.IsShipping("auto-reply@usps.com", "USPS® Item Available for Pickup"));
        Assert.False(Packages.IsShipping("updates@news.bulkpantry.example", "Bulk deals this week, while they last"));
        Assert.False(Packages.IsShipping("news@club.cinemaplex.example", "Jordan, holiday deals on memberships are here!"));
        Assert.True(Packages.IsDigest("USPSInformeddelivery@email.informeddelivery.usps.com", "Your Daily Digest for Mon, 11/30 is ready to view"));
        // Informed Delivery's package alerts come from the same place: read as shipping news, not as a digest.
        Assert.False(Packages.IsDigest("USPSInformeddelivery@email.informeddelivery.usps.com", "USPS® Item Available for Pickup"));
        Assert.True(Packages.IsShipping("USPSInformeddelivery@email.informeddelivery.usps.com", "USPS® Item Available for Pickup"));
    }
}

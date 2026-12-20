using Xunit;
using Delta.Agent;
using Microsoft.Data.Sqlite;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Delta.Agent.Tests;

/// <summary>Phone actions sent to the app (never through Home Assistant), and standing watches.</summary>
public sealed class PhoneAndWatchTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-phone-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;
    private readonly Outbox _outbox;
    private readonly PhoneCommands _phone;

    public PhoneAndWatchTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions { DataDirectory = _dir };
        _outbox = new Outbox(_options);
        _phone = new PhoneCommands(_outbox, NullLogger<PhoneCommands>.Instance);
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

    [Fact]
    public async Task WithNoAppListeningNothingIsSent()
    {
        Assert.Null(await _phone.RunAsync("alarm", PhoneCommands.Args(("time", "06:30")), CancellationToken.None));
        Assert.Empty((await _outbox.WaitAsync(0, TimeSpan.Zero, CancellationToken.None)).Items);
    }

    [Fact]
    public async Task TheAppGetsTheCommandAndItsAnswerComesBack()
    {
        _phone.Polled();
        var run = _phone.RunAsync("alarm", PhoneCommands.Args(("time", "06:30"), ("label", "Gym")), CancellationToken.None);

        // What the app's long-poll sees.
        var (items, _) = await _outbox.WaitAsync(0, TimeSpan.FromSeconds(2), CancellationToken.None);
        var command = Assert.Single(items);
        Assert.Equal((PhoneCommands.Kind, "alarm"), (command.Kind, command.Title));
        Assert.Contains("\"time\":\"06:30\"", command.Message);

        Assert.True(_phone.Answer(command.Id, true, "alarm set for 6:30 AM (Gym)"));
        var answer = await run;
        Assert.Equal(new PhoneResult(true, "alarm set for 6:30 AM (Gym)"), answer);
    }

    /// <summary>The phone tools go to the Delta app only: with no app listening they say so, and Home Assistant is never asked.</summary>
    [Fact]
    public async Task ThePhoneToolsUseTheAppAndNeverHomeAssistant()
    {
        var options = new DeltaOptions
        {
            DataDirectory = Path.Combine(_dir, "delta"), HomeAssistantUrl = "http://127.0.0.1:9", You = new You { TimeZone = "America/Denver", Name = "Sam" },
        };
        Directory.CreateDirectory(options.DataDirectory);
        File.WriteAllText(options.DataPath("anthropic-key.txt"), "sk-test");
        File.WriteAllText(options.DataPath("ha-token.txt"), "ha-test");  // connected: a fallback would try it
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        DeltaServices.Add(services, options);
        await using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<MailTriage>().EnsureReady();
        var tools = provider.GetRequiredService<DeltaTools>();
        var phone = provider.GetRequiredService<PhoneCommands>();
        var outbox = provider.GetRequiredService<Outbox>();
        static Dictionary<string, JsonElement> In(params (string Name, object Value)[] values) =>
            values.ToDictionary(v => v.Name, v => JsonSerializer.SerializeToElement(v.Value));

        foreach (var (name, input) in new[]
        {
            ("setAlarm", In(("time", "06:30"))), ("setTimer", In(("minutes", 10))),
            ("setReminder", In(("task", "Call Mom"), ("when", "2026-12-16 09:00"))), ("phoneSetting", In(("setting", "dnd"), ("value", "on"))),
        })
        {
            var result = await tools.RunAsync(name, input, CancellationToken.None);
            Assert.StartsWith("Failed: the Delta app on the phone isn't connected", result);
            Assert.DoesNotContain("Home Assistant", result);
        }

        // Connected: the app does it, and says what it did.
        phone.Polled();
        var run = tools.RunAsync("phoneSetting", In(("setting", "flashlight"), ("value", "on")), CancellationToken.None);
        var (items, _) = await outbox.WaitAsync(0, TimeSpan.FromSeconds(2), CancellationToken.None);
        var command = Assert.Single(items, i => i.Kind == PhoneCommands.Kind);
        Assert.Equal("flashlight", command.Title);
        Assert.True(phone.Answer(command.Id, false, "no flashlight on this phone"));
        Assert.Equal("Failed: the phone app couldn't (no flashlight on this phone).", await run);
    }

    [Fact]
    public async Task NoAnswerInTimeMeansNotDone()
    {
        _phone.Polled();
        using var cts = new CancellationTokenSource();
        var run = _phone.RunAsync("timer", PhoneCommands.Args(("seconds", 600)), cts.Token);
        cts.CancelAfter(TimeSpan.FromMilliseconds(200));  // stands in for the 8-second wait

        Assert.Null(await run);  // no answer: the tool says the phone couldn't be reached
        Assert.False(_phone.Answer(1, true, "too late"));  // nobody's waiting any more
    }

    [Fact]
    public void WatchesStartNowAndStopByTheirWords()
    {
        var watches = new Watches(_options);
        var packages = watches.Add("packages");
        watches.Add("an email from Hazel about the budget", days: 3);

        Assert.Equal(2, watches.Active().Count);
        Assert.True(packages.Until > DateTimeOffset.Now.AddDays(13));
        Assert.Equal(["packages"], watches.Stop("package"));
        Assert.Equal(["an email from Hazel about the budget"], watches.Active().Select(w => w.What));
    }

    [Fact]
    public void NewMailAndTextsSinceTheBookmarkAreWhatGetsChecked()
    {
        using (var db = Delta.Agent.Data.EngineDb.Open(_options))
        {
            var fresh = DateTimeOffset.Now.AddMinutes(-5);
            db.Emails.AddRange(
                new StoredEmail { Account = "personal", Uid = 1, MessageId = "<old>", Date = DateTimeOffset.Now.AddHours(-3), Person = "FedEx", FromName = "FedEx", Subject = "Delivered" },
                new StoredEmail
                {
                    Account = "personal", Uid = 2, MessageId = "<new>", Date = fresh, FromName = "FedEx Delivery Manager", Person = "FedEx Delivery Manager",
                    Subject = "Your shipment is out for delivery today", ThreadId = "t1",
                });
            StoredText Text(long id, string sender, string body, bool fromMe) => new()
            {
                Id = id, App = "sms", Conversation = "Robin", Sender = sender, Body = body, FromMe = fromMe, Time = fresh, Kind = TextKind.Text,
                Hash = $"h{id}", Received = fresh, ThreadKey = "p:robin",
            };
            db.Texts.AddRange(Text(7, "Robin", "The package is on the porch", false), Text(8, "me", "Thanks!", true));
            db.SaveChanges();
        }
        var watches = new Watches(_options);

        var items = watches.NewItems(DateTimeOffset.Now.AddHours(-1), 60);

        Assert.Equal(["email:<new>", "text:7"], items.Select(i => i.Ref).Order());
        Assert.Contains(items, i => i.Text == "Email from FedEx Delivery Manager: \"Your shipment is out for delivery today\"");
        Assert.Contains(items, i => i.Text == "Text from Robin: The package is on the porch");
    }

    [Fact]
    public void AWatchsMatchesAreEventsThatExpireRatherThanClear()
    {
        var insights = new Insights(_options, new Feedback(_options, NullLogger<Feedback>.Instance));
        var match = new Insight("watch:1:email:<new>", InsightKind.Watch, InsightSeverity.Urgent, "FedEx: the Chewy order arrives today", "detail",
            Expires: DateTimeOffset.Now.AddDays(3));

        Assert.Single(insights.Report([], [match]));
        insights.Report([], []);  // the next run finds nothing new...
        Assert.Single(insights.Active());  // ...and the match is still there until it expires
    }
}

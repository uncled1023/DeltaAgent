using Delta.Agent;
using Delta.Door;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>The front door's parts by themselves: whose a token is, the plan, invitations, and what it remembers.</summary>
public sealed class DoorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-door-" + Guid.NewGuid().ToString("N"));

    public DoorTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    [Theory]
    [InlineData("dlt_robin.abc", "robin")]
    [InlineData("robin.abc", "robin")]      // an invitation
    [InlineData("dlt_abc-DEF_123", "")]     // whoever runs the install: as tokens always were
    [InlineData("dlt_Robin.abc", "")]
    [InlineData("dlt_../x.abc", "")]
    [InlineData("dlt_.abc", "")]
    [InlineData("dlt_robin\n.abc", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void ATokenSaysWhoseItIs(string? token, string person) => Assert.Equal(person, PersonId.Of(token));

    [Fact]
    public void ThePlanIsKeptAndABrokenOneIsRefused()
    {
        Assert.Null(DoorPlan.Load(_dir));
        new DoorPlan("http://0.0.0.0:5180", "http://127.0.0.1:5181", [new("robin", "Robin", "http://127.0.0.1:5182")]).Save(_dir);
        var key = DoorPlan.Key(_dir);
        Assert.Equal("Robin", DoorPlan.Load(_dir)!.Find("robin")!.Name);
        Assert.Null(DoorPlan.Load(_dir)!.Find("jordan"));

        DoorPlan[] broken =
        [
            new("http://0.0.0.0:5180", "http://127.0.0.1:5181", [new("robin", "Robin", "http://127.0.0.1:5181")]),   // two people, one address
            new("http://0.0.0.0:5180", "http://127.0.0.1:5181", [new("robin", "Robin", "http://192.168.1.5:5182")]), // not this machine
            new("http://0.0.0.0:5180", "http://127.0.0.1:5181", [new("../x", "X", "http://127.0.0.1:5182")]),
            new("http://0.0.0.0:5180", "http://0.0.0.0:5181", []),
            new("http://0.0.0.0:5180", "http://127.0.0.1:5181", [new("robin", "Robin", "http://127.0.0.1:5182"), new("robin", "Robin", "http://127.0.0.1:5183")]),
        ];
        foreach (var plan in broken)
        {
            plan.Save(_dir);
            Assert.Throws<InvalidDataException>(() => DoorPlan.Load(_dir));
        }
        Assert.Equal(key, DoorPlan.Key(_dir));  // saving again keeps it
    }

    [Fact]
    public void AnInvitationOpensOnceAndExpires()
    {
        var now = DateTimeOffset.UtcNow;
        var invitation = new Invitation(_dir);
        Assert.False(invitation.Opens("robin.x", now));
        var first = invitation.Make("robin", now);
        Assert.Equal("robin", PersonId.Of(first));
        Assert.True(invitation.Opens(first, now));
        Assert.False(invitation.Opens(first + "x", now));
        Assert.False(invitation.Opens(first, now + Invitation.Lasts));
        Assert.DoesNotContain(first, File.ReadAllText(Path.Combine(_dir, "invitation.json")));

        var second = invitation.Make("robin", now);
        Assert.False(invitation.Opens(first, now));
        invitation.Used();
        Assert.False(invitation.Opens(second, now));
    }

    [Fact]
    public void ACodeIsOnePersonsAndGuessingForgetsThemAll()
    {
        var time = new Clock();
        var routes = new DoorRoutes(time);
        Assert.True(routes.AddCode("123456", "robin"));
        Assert.Equal("robin", routes.CodeOf("123 456"));
        Assert.False(routes.AddCode("123456", ""));  // somebody else's just now: another is made
        routes.Paired("123456", ok: true);
        Assert.Null(routes.CodeOf("123456"));

        Assert.True(routes.AddCode("222222", "robin"));
        Assert.True(routes.AddState("a-sign-in-elsewhere", "robin"));
        for (var i = 0; i < 10; i++)
        {
            routes.Paired("999999", ok: false);
        }
        Assert.Null(routes.CodeOf("222222"));
        Assert.Equal("robin", routes.StateOf("a-sign-in-elsewhere"));  // guessing codes doesn't stop a sign-in

        Assert.True(routes.AddCode("333333", "robin"));
        time.Now += Devices.CodeLifetime;
        Assert.Null(routes.CodeOf("333333"));
        Assert.True(routes.AddCode("333333", ""));
    }

    [Fact]
    public void AnotherPersonsDeltaHasItsOwnFolderAndTheMachinesSharedThings()
    {
        var options = new DeltaOptions { DataDirectory = _dir, Engine = false };
        File.WriteAllText(Path.Combine(_dir, "anthropic-key.txt"), "sk-ant-the-installs");
        Assert.True(options.RunsInstall);
        options.UsePerson("robin");
        Assert.False(options.RunsInstall);
        Assert.Equal(Path.Combine(_dir, "people", "robin"), options.DataDirectory);
        Assert.Equal(_dir, options.InstallDirectory);
        Assert.Equal(Path.Combine(_dir, "machine"), options.MachinePath);
        Assert.Equal("sk-ant-the-installs", new Secrets(options).AnthropicApiKey);
        Assert.Throws<InvalidOperationException>(() => new DeltaOptions { DataDirectory = _dir }.UsePerson("..\\other"));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Delta.Agent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>Learning UI stage F: the milestones due this week on Today, and whether you're free at your PC, over HTTP.</summary>
public sealed class TodayCardsTests : IAsyncLifetime
{
    private static readonly DateOnly Today = new(2026, 12, 21);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-today-cards-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;
    private readonly DesktopPresence _presence = new();
    private WebApplication? _app;
    private HttpClient _http = null!;

    public TodayCardsTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions { DataDirectory = _dir, Engine = false, You = new You { Name = "Jordan", TimeZone = "America/Denver" } };
    }

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton(_presence);
        _app = builder.Build();
        DesktopPresence.Map(_app.MapGroup("/api"));
        await _app.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri(_app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()) };
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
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
    public void TheWeeksMilestonesAreTheOpenOnesOfActiveGoalsLateOnesFirst()
    {
        var goals = new Goals(_options);
        var race = goals.Create("Half marathon", priority: GoalPriority.High);
        goals.AddMilestone(race.Id, "Long run", Today.AddDays(-3));
        goals.AddMilestone(race.Id, "Register", Today.AddDays(7));
        goals.AddMilestone(race.Id, "Taper", Today.AddDays(8));
        goals.AddMilestone(race.Id, "Shoes");
        var done = goals.AddMilestone(race.Id, "Plan", Today)!;
        goals.SetMilestoneStatus(race.Id, done.Id, MilestoneStatus.Done);
        var basement = goals.Create("Basement");
        goals.AddMilestone(basement.Id, "Paint", Today);
        var paused = goals.Create("Spanish");
        goals.AddMilestone(paused.Id, "Lesson one", Today);
        goals.Update(paused.Id, status: GoalStatus.Paused);

        var due = goals.DueWithin(Today, 7);
        Assert.Equal(["Long run", "Paint", "Register"], due.Select(d => d.Title));

        var first = TodaySummary.GoalsThisWeek(due)[0]!;
        Assert.Equal((race.Id, "Half marathon", "2026-12-18"), ((long)first["goalId"]!, (string?)first["goal"], (string?)first["due"]));
    }

    [Fact]
    public async Task WithNoPcReportingNobodySaysYouAreAvailable()
    {
        _presence.Report("Old PC", DesktopFocusState.Presenting, DateTimeOffset.Now.AddMinutes(-6));  // stopped reporting
        var says = await Get();
        Assert.Null(says["state"]);
        Assert.False((bool?)says["holdingNonUrgent"]);
        Assert.Empty(says["devices"]!.AsArray());
    }

    [Theory]
    [InlineData("available", false)]
    [InlineData("inMeeting", true)]
    [InlineData("presenting", true)]
    [InlineData("deepFocus", false)]
    [InlineData("away", false)]
    public async Task WhatAPcReportsIsShownAndWhetherNudgesAreHeld(string state, bool held)
    {
        (await _http.PostAsJsonAsync("/api/presence/desktop", new { device = "Study PC", state })).EnsureSuccessStatusCode();
        var says = await Get();
        Assert.Equal((state, held), ((string?)says["state"], (bool)says["holdingNonUrgent"]!));
        var device = Assert.Single(says["devices"]!.AsArray())!;
        Assert.Equal(("Study PC", state), ((string?)device["device"], (string?)device["state"]));
    }

    private async Task<JsonObject> Get() => (await _http.GetFromJsonAsync<JsonObject>("/api/presence/desktop"))!;
}

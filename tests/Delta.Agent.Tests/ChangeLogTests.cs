using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Agent.Compartments;
using Delta.Agent.Data;
using Delta.Workspaces.Spoke;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// The change log: whatever changes a logged table is recorded with who and why, can be put back (and that put back too), and
/// can be erased so nothing of it is left in the file.
/// </summary>
public sealed class ChangeLogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-changes-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;
    private readonly DeltaOptions _engine;
    private readonly Feedback _feedback;
    private readonly ServiceProvider _services;
    private readonly ChangeLog _log;

    public ChangeLogTests()
    {
        _options = new DeltaOptions { DataDirectory = Path.Combine(_dir, "delta"), Engine = false, You = new You { Name = "Jordan", TimeZone = "America/Denver" } };
        _engine = new DeltaOptions { DataDirectory = Path.Combine(_dir, "engine"), Engine = true };
        Directory.CreateDirectory(_options.DataDirectory);
        Directory.CreateDirectory(_engine.DataDirectory);
        _feedback = new Feedback(_options, NullLogger<Feedback>.Instance);
        _services = new ServiceCollection().AddSingleton(_options).AddSingleton(new Tuning(_options)).AddSingleton(new DeltaSettings(_options))
            .AddSingleton<IChangeReverter, TuningReverter>().AddSingleton<IChangeReverter, SettingsReverter>().AddSingleton<IChangeReverter, DeskBriefReverter>()
            .BuildServiceProvider();
        _log = new ChangeLog(_options, _feedback, NullLogger<ChangeLog>.Instance, _services);
    }

    public void Dispose()
    {
        _services.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    private static ChangeScope Web() => ChangeScope.Begin(ChangeBy.You, "web", "Study");

    private ChangeView Newest(string kind, string? item = null) => _log.List(new ChangeQuery(kind, item)).First().Changes[0];

    // ---- every logged table ----------------------------------------------------

    public static TheoryData<string> Contexts => ["delta", "engine"];

    [Theory]
    [MemberData(nameof(Contexts))]
    public void EveryLoggedTableIsDescribedByWhatItHas(string which)
    {
        using var db = LocalDb.Open(which == "delta" ? _options : _engine);
        var tables = ChangeTriggers.Tables(db);

        Assert.NotEmpty(tables);
        Assert.Equal(tables.Count, tables.Select(t => t.Logged.Kind).Distinct().Count());
        foreach (var t in tables)
        {
            var entity = db.Model.FindEntityType(t.Entity)!;
            var names = entity.GetFlattenedProperties().Select(p => p.GetColumnName(Microsoft.EntityFrameworkCore.Metadata.StoreObjectIdentifier.Table(t.Table))).ToHashSet();
            foreach (var named in t.Logged.Quiet.Concat(t.Logged.Omit).Append(t.Logged.Name).Append(t.Logged.ParentId).Append(t.Logged.Label).OfType<string>())
            {
                Assert.True(names.Contains(named), $"{t.Table} has no {named}");
            }
            Assert.Contains(t.Columns, c => !c.Quiet);
            // One that can come back must have been kept whole: a column that's left out can be empty.
            if (t.Logged.Fixed is null && t.Logged.DeletedForGood is null)
            {
                var kept = t.Columns.Select(c => c.Name).ToHashSet();
                Assert.All(entity.GetFlattenedProperties().Where(p => !p.IsNullable),
                    p => Assert.Contains(p.GetColumnName(Microsoft.EntityFrameworkCore.Metadata.StoreObjectIdentifier.Table(t.Table))!, kept));
            }
        }
    }

    [Theory]
    [MemberData(nameof(Contexts))]
    public void ItsTriggersAreThereAndComeBackWhenARebuildDropsThem(string which)
    {
        var options = which == "delta" ? _options : _engine;
        using var db = LocalDb.Open(options);
        List<string> Triggers() => [.. db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type = 'trigger' AND name LIKE 'Log\\_%' ESCAPE '\\'")];
        Assert.Equal(ChangeTriggers.Tables(db).Count * 3, Triggers().Count);

        db.Database.ExecuteSqlRaw($"DROP TRIGGER \"{Triggers()[0]}\"");
        ChangeTriggers.Install(db);

        Assert.Equal(ChangeTriggers.Tables(db).Count * 3, Triggers().Count);
    }

    [Fact]
    public void EveryBackgroundJobSaysItsNameInTheLog()
    {
        var loose = typeof(DeltaOptions).Assembly.GetTypes()
            .Where(t => t.IsSubclassOf(typeof(BackgroundService)) && !t.IsSubclassOf(typeof(Job)) && t != typeof(Job) && t != typeof(Supervisor))
            .Select(t => t.FullName!).Where(n => !n.StartsWith("Delta.Host.", StringComparison.Ordinal));

        Assert.Empty(loose);
    }

    // ---- recording --------------------------------------------------------------

    [Fact]
    public void AChangeSaysWhatWhenAndWhoWithOldAndNew()
    {
        var goals = new Goals(_options);
        long id;
        using (Web())
        {
            id = goals.Create("Half marathon", "", new DateOnly(2027, 4, 15), GoalPriority.Normal, "").Id;
        }
        using (Web())
        {
            using var db = DeltaDb.Open(_options);
            db.Goals.Where(g => g.Id == id).ExecuteUpdate(s => s.SetProperty(g => g.Title, "Marathon").SetProperty(g => g.TargetDate, (DateOnly?)null));
        }

        var groups = _log.List(new ChangeQuery("goal", $"{id}"));

        Assert.Equal(2, groups.Count);
        Assert.Equal((ChangeBy.You, "web", "Study"), (groups[0].By, groups[0].Via, groups[0].Device));
        var change = Assert.Single(groups[0].Changes);
        Assert.Equal((ChangeAction.Changed, "Marathon"), (change.Action, change.Name));
        var title = change.Fields.Single(f => f.Field == "Title");
        Assert.Equal(("Half marathon", "Marathon"), ((string?)title.Before, (string?)title.After));
        var date = change.Fields.Single(f => f.Field == "Target date");
        Assert.Equal("date", date.Type);
        Assert.Equal("2027-04-15", (string?)date.Before);
        Assert.Null(date.After);
        Assert.InRange(change.At, DateTimeOffset.Now.AddMinutes(-1), DateTimeOffset.Now.AddMinutes(1));
        Assert.Equal(ChangeAction.Created, groups[1].Changes.Single().Action);
    }

    [Fact]
    public void WhatChangesByItselfIsntLogged()
    {
        using var db = LocalDb.Open(_options);
        db.Add(new LearnedToolPhrase { Phrase = "box store", ToolName = "addTodo", Hits = 1, LastSeen = DateTimeOffset.Now });
        db.SaveChanges();
        db.LearnedToolPhrases.ExecuteUpdate(s => s.SetProperty(p => p.Hits, 9));

        var change = Assert.Single(_log.List(new ChangeQuery("toolPhrase"))).Changes.Single();
        Assert.Equal(ChangeAction.Created, change.Action);
        Assert.DoesNotContain(change.Fields, f => f.Field == "Hits");
    }

    private sealed class Tinkerer(Goals goals) : Job
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Yield();
            goals.Create("From a job", "", null, GoalPriority.Normal, "");
            goals.Create("And another", "", null, GoalPriority.Normal, "");
        }
    }

    [Fact]
    public async Task AJobsChangesAreUnderItsNameTogether()
    {
        using var job = new Tinkerer(new Goals(_options));
        await job.StartAsync(CancellationToken.None);
        Assert.Null(ChangeScope.Current);  // the host's own flow doesn't have it
        await job.ExecuteTask!;

        var group = Assert.Single(_log.List(new ChangeQuery("goal")));
        Assert.Equal((ChangeBy.Delta, "Tinkerer"), (group.By, group.Via));
        Assert.Equal(2, group.Changes.Count);
    }

    [Fact]
    public void WhoAskedGoesAlongToAWorkspaceButNeverWhy()
    {
        JsonObject sent;
        string group;
        using (ChangeScope.Begin(ChangeBy.Asked, "chat", "Jordan’s phone"))
        using (var pass = ChangeScope.Pass("Playbooks", "something private"))
        {
            sent = ChangeScope.ToJson()!;
            group = pass.Group;
        }

        Assert.DoesNotContain("private", sent.ToJsonString());
        using var there = ChangeScope.From(JsonNode.Parse(sent.ToJsonString()));
        Assert.Equal((ChangeBy.Asked, "chat", "Jordan’s phone", group), (there.By, there.Via, there.Device, there.Group));
    }

    [Fact]
    public void WhatExpiresWhileThePageIsOpenedIsDeltasNotTheUsers()
    {
        var suggestions = new Suggestions(_options, new ThreadStore(_options), _feedback, new Tuning(_options), new Routines(_options));
        var old = suggestions.Add(SuggestionKind.Fact, "Jordan drives a Honda.", "Service emails.", SuggestionSource.Bills, SuggestionConfidence.High, null,
            DateTimeOffset.Now.AddDays(-60));
        long action;
        using (var db = LocalDb.Open(_options))
        {
            var row = db.ProposedActions.Add(new ProposedAction { Key = "lock:1", PatternKey = "ha:lockDoor", Title = "Lock the door", Status = ActionStatus.Staged, Created = DateTimeOffset.Now.AddDays(-9) }).Entity;
            db.SaveChanges();
            action = row.Id;
        }

        using (var web = Web())
        {
            suggestions.Pending();
            new Actions(_options, _feedback).Active();
            Assert.Same(web, ChangeScope.Current);
        }

        Assert.Equal(SuggestionStatus.Expired, suggestions.Get(old)!.Status);
        foreach (var (kind, id) in new[] { ("suggestion", old), ("action", action) })
        {
            var group = _log.List(new ChangeQuery(kind, id.ToString(System.Globalization.CultureInfo.InvariantCulture))).First();
            Assert.Equal((ChangeBy.Delta, "Upkeep", ""), (group.By, group.Via, group.Device));
        }
    }

    // ---- putting back -----------------------------------------------------------

    [Fact]
    public void AnEditIsPutBackAndThatPutBackToo()
    {
        var goals = new Goals(_options);
        var id = goals.Create("Learn the cello", "", null, GoalPriority.Normal, "").Id;
        using (Web())
        {
            goals.Update(id, title: "Learn the viola");
        }
        var edit = Newest("goal");

        Assert.True(_log.Revert(edit.Id).Ok);
        Assert.Equal("Learn the cello", goals.Get(id)!.Title);
        Assert.True(_log.List(new ChangeQuery("goal")).SelectMany(g => g.Changes).Single(c => c.Id == edit.Id).Undone);
        var undo = Newest("goal");
        Assert.Equal(edit.Id, undo.Undoes);
        Assert.False(_log.Revert(edit.Id).Ok);  // already

        Assert.True(_log.Revert(undo.Id).Ok);
        Assert.Equal("Learn the viola", goals.Get(id)!.Title);
        Assert.False(_log.List(new ChangeQuery("goal")).SelectMany(g => g.Changes).Single(c => c.Id == edit.Id).Undone);
    }

    [Fact]
    public void ADeletedGoalComesBackWhole()
    {
        var goals = new Goals(_options);
        var id = goals.Create("Repaint the porch", "It peels", null, GoalPriority.High, "Blue").Id;
        goals.AddMilestone(id, "Sand it", new DateOnly(2027, 5, 1));
        goals.AddMilestone(id, "Prime it", null);
        var before = goals.Get(id)!;
        using (Web())
        {
            goals.Delete(id);
        }
        var group = _log.List(new ChangeQuery("goal", $"{id}"))[0];
        Assert.Equal(3, group.Changes.Count);  // the cascade too

        var result = _log.RevertGroup(group.Group);

        Assert.True(result.Ok, result.Error);
        var after = goals.Get(id)!;
        Assert.Equal((before.Title, before.Why, before.Priority, before.Notes, before.Created), (after.Title, after.Why, after.Priority, after.Notes, after.Created));
        Assert.Equal(before.Milestones.Select(m => (m.Id, m.Title, m.Due)).Order(), after.Milestones.Select(m => (m.Id, m.Title, m.Due)).Order());
    }

    [Fact]
    public void APartCantComeBackWithoutWhatItBelongsTo()
    {
        var goals = new Goals(_options);
        var id = goals.Create("Repaint the porch", "", null, GoalPriority.Normal, "").Id;
        goals.AddMilestone(id, "Sand it", null);
        goals.Delete(id);
        var milestone = _log.List(new ChangeQuery("milestone")).SelectMany(g => g.Changes).First(c => c.Action == ChangeAction.Deleted);

        var result = _log.Revert(milestone.Id);

        Assert.False(result.Ok);
        Assert.Contains("belongs to", result.Error);
        Assert.Null(goals.Get(id));
    }

    [Fact]
    public void ItAsksFirstWhenItChangedSince()
    {
        var goals = new Goals(_options);
        var id = goals.Create("Learn the cello", "", null, GoalPriority.Normal, "").Id;
        goals.Update(id, title: "Learn the viola");
        var edit = Newest("goal");
        goals.Update(id, title: "Learn the harp");

        var asked = _log.Revert(edit.Id);
        Assert.False(asked.Ok);
        Assert.Contains("Learn the harp", Assert.Single(asked.Conflicts!));
        Assert.Equal("Learn the harp", goals.Get(id)!.Title);

        Assert.True(_log.Revert(edit.Id, force: true).Ok);
        Assert.Equal("Learn the cello", goals.Get(id)!.Title);
    }

    [Fact]
    public void WhatDeltaDidAndTheUserPutBackIsLearnedFrom()
    {
        var goals = new Goals(_options);
        var id = goals.Create("Learn the cello", "", null, GoalPriority.Normal, "").Id;
        using (ChangeScope.Pass("Curation", "Tidying"))
        {
            goals.Update(id, status: GoalStatus.Paused);
        }
        using (Web())
        {
            Assert.True(_log.Revert(Newest("goal").Id).Ok);
        }

        var learned = Assert.Single(_feedback.List(1, FeedbackKind.Change));
        Assert.Equal((FeedbackSignal.Undo, $"goal:{id}", "web"), (learned.Signal, learned.Subject, learned.Via));
        Assert.Contains("Curation", learned.Detail);
        Assert.Equal(GoalStatus.Active, goals.Get(id)!.Status);

        // Their own change put back says nothing about Delta.
        using (Web())
        {
            goals.Update(id, title: "Learn the harp");
        }
        Assert.True(_log.Revert(Newest("goal").Id).Ok);
        Assert.Single(_feedback.List(1, FeedbackKind.Change));
    }

    [Fact]
    public void ASentMessageStaysSent()
    {
        var log = new ChangeLog(_engine, new Feedback(_engine, NullLogger<Feedback>.Instance), NullLogger<ChangeLog>.Instance);
        using (var db = LocalDb.Open(_engine))
        {
            db.Add(new OutboundMessageLog { SentAt = DateTimeOffset.Now, Channel = "email", Recipient = "robin@example.com", ContactName = "Robin Ellis", RuleKey = "r", Subject = "Hi", BodyPreview = "Hello", Status = "sent" });
            db.SaveChanges();
        }
        var sent = log.List(new ChangeQuery("sentMessage"))[0].Changes[0];

        Assert.NotNull(sent.Fixed);
        Assert.False(log.Revert(sent.Id).Ok);
    }

    [Fact]
    public void ADevicesTokenIsNeverInTheLog()
    {
        using var db = DeltaDb.Open(_options);
        db.Add(new StoredDevice { Name = "Pixel", Kind = "phone", TokenHash = "s3cret-hash", Paired = DateTimeOffset.Now });
        db.SaveChanges();

        Assert.DoesNotContain("s3cret-hash", db.Changes.Single(c => c.Kind == "device").After);
    }

    // ---- what isn't a row ---------------------------------------------------------

    [Fact]
    public void ASettingIsPutBackEvenToNeverSet()
    {
        var settings = _services.GetRequiredService<DeltaSettings>();
        var quiet = _options.QuietStart;
        using (Web())
        {
            Assert.Null(settings.Change(new JsonObject { ["quietStart"] = "20:15" }));
        }
        Assert.Equal("20:15", _options.QuietStart);

        Assert.True(_log.Revert(Newest("settings").Id).Ok);

        Assert.Equal(quiet, _options.QuietStart);
        Assert.Null(DeltaSettings.Read(_options.DataDirectory).QuietStart);
        Assert.NotNull(Newest("settings").Undoes);
    }

    [Fact]
    public void ATunedSettingIsPutBackAndNotMadeAgain()
    {
        var tuning = _services.GetRequiredService<Tuning>();
        var was = tuning.Value(Tuning.MemoryScore);
        Assert.True(tuning.Set(Tuning.MemoryScore, "0.33", TuningBy.Delta, "measured"));

        var result = _log.Revert(Newest("tuning").Id);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(was, tuning.Value(Tuning.MemoryScore));
        Assert.True(tuning.WasUndone(Tuning.MemoryScore, "0.33"));
    }

    [Fact]
    public void ADesksBriefIsPutBack()
    {
        SpecialistTuner.Write(_options, "finance", "First");
        SpecialistTuner.Write(_options, "finance", "Second");

        Assert.True(_log.Revert(Newest("deskBrief").Id).Ok);

        Assert.Equal("First", SpecialistTuner.Written(_options, "finance"));
    }

    // ---- erasing -------------------------------------------------------------------

    [Fact]
    public void ErasedForGoodLeavesNothingInTheFile()
    {
        var goals = new Goals(_options);
        var id = goals.Create("Zanzibarquest", "", null, GoalPriority.Normal, "").Id;
        goals.AddMilestone(id, "Zanzibarstep", null);
        goals.Update(id, notes: "Zanzibarnotes");
        using (Web())
        {
            Assert.Null(_log.Erase("goal", $"{id}", item: true));
        }

        Assert.Null(goals.Get(id));
        var left = Assert.Single(_log.List(new ChangeQuery("goal", $"{id}")));
        Assert.Equal((ChangeAction.Erased, "", ChangeBy.You), (left.Changes.Single().Action, left.Changes.Single().Name, left.By));
        Assert.False(_log.Revert(left.Changes.Single().Id).Ok);
        SqliteConnection.ClearAllPools();
        foreach (var file in Directory.GetFiles(_options.DataDirectory, "delta.db*"))
        {
            Assert.DoesNotContain("Zanzibar", System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(file)));
        }
    }

    [Fact]
    public void OnlyItsHistoryCanBeErased()
    {
        var goals = new Goals(_options);
        var id = goals.Create("Learn the cello", "", null, GoalPriority.Normal, "").Id;

        Assert.Null(_log.Erase("goal", $"{id}", item: false));

        Assert.NotNull(goals.Get(id));
        Assert.Equal(ChangeAction.Erased, Newest("goal").Action);
        Assert.NotNull(_log.Erase("device", "1", item: true));
    }

    // ---- chat, and other databases ----------------------------------------------------

    [Fact]
    public void WhatWasAskedInChatIsLookedUpNotCopied()
    {
        var thread = new ThreadStore(_options);
        var goals = new Goals(_options);
        var topic = thread.OpenTopicId();
        string group;
        using (ChangeScope.Begin(ChangeBy.Asked, "chat", "phone"))
        {
            group = ChangeScope.Current!.Group;
            thread.AddMessage(topic, MessageRole.User, "Add a goal to learn the cello", [], "app");
            goals.Create("Learn the cello", "", null, GoalPriority.Normal, "");
            thread.AddMessage(topic, MessageRole.Assistant, "Added.", [], "app");
            thread.Because(group, thread.TopicMessages(topic)[^1].Id);
        }
        thread.AddMessage(topic, MessageRole.User, "Thanks!", [], "app");

        var made = Assert.Single(_log.List(new ChangeQuery("goal")));
        Assert.Equal((group, ChangeBy.Asked, "chat", ""), (made.Group, made.By, made.Via, made.Why));
        Assert.Equal("Add a goal to learn the cello", Assert.Single(thread.Asked([group, "no-such-group"])).Value);
    }

    // ---- the routes ------------------------------------------------------------------

    [Fact]
    public async Task ThePageReadsPutsBackAndErasesOverHttp()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton(_log).AddSingleton(new Goals(_options)).AddSingleton(new ThreadStore(_options));
        await using var app = builder.Build();
        var api = app.MapGroup("/api").AddEndpointFilter(async (context, next) =>
        {
            using var changing = Web();
            return await next(context);
        });
        ChangesApi.Map(api.MapGroup("/delta"));
        ChangesApi.MapAsked(api);
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()) };
        var goals = new Goals(_options);
        var id = goals.Create("Learn the cello", "", null, GoalPriority.Normal, "").Id;
        goals.Update(id, title: "Learn the viola");
        goals.Update(id, title: "Learn the harp");

        var list = (await http.GetFromJsonAsync<JsonObject>($"/api/delta/changes?kind=goal&item={id}&before={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(1).ToString("O"))}"))!["groups"]!.AsArray();
        Assert.Equal(3, list.Count);
        var change = list[1]!["changes"]![0]!;
        Assert.Equal("changed", (string?)change["action"]);
        Assert.Equal("Learn the viola", (string?)change["fields"]!.AsArray().Single(f => (string?)f!["field"] == "Title")!["after"]);

        var asked = await http.PostAsJsonAsync($"/api/delta/changes/{(long)change["id"]!}/revert", new { });
        Assert.Equal(HttpStatusCode.Conflict, asked.StatusCode);
        Assert.Single((await asked.Content.ReadFromJsonAsync<JsonObject>())!["conflicts"]!.AsArray());
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsJsonAsync($"/api/delta/changes/{(long)change["id"]!}/revert", new { force = true })).StatusCode);
        Assert.Equal("Learn the cello", goals.Get(id)!.Title);
        Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsJsonAsync("/api/delta/changes/99999/revert", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync("/api/delta/changes?by=nobody")).StatusCode);

        var kinds = await http.GetFromJsonAsync<JsonArray>("/api/delta/changes/kinds");
        Assert.Contains(kinds!, k => (string?)k!["kind"] == "goal" && (string?)k["title"] == "Goal");
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsJsonAsync("/api/delta/changes/erase", new { kind = "goal", item = $"{id}" })).StatusCode);
        Assert.Null(goals.Get(id));
    }
}

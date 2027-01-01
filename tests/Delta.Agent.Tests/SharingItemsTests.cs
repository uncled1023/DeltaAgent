using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Delta.Agent.Picture;
using Delta.Workspaces;
using Delta.Workspaces.Spoke;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// Sharing one to-do or note with the house and taking it back (<see cref="Shares"/>), with two people's Deltas, the house's
/// workspace and one person's own.
/// </summary>
public sealed partial class HouseholdMembersTests
{
    /// <summary>A workspace as its own process has it: its engine, its pages, and its links (nothing else in the background).</summary>
    private sealed class AWorkspace : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HubConnection _connection;
        private readonly HubLink _link;
        private readonly MemberLinks _members;
        private readonly Publisher _own;

        public WorkspaceInstance Instance { get; }

        public WorkspaceIdentity Identity { get; }

        public T Get<T>() where T : notnull => _app.Services.GetRequiredService<T>();

        public void Poke() => _own.Poke();

        private AWorkspace(WebApplication app, HubConnection connection, HubLink link, MemberLinks members, WorkspaceInstance instance, WorkspaceIdentity identity) =>
            (_app, _connection, _link, _members, Instance, Identity, _own) =
                (app, connection, link, members, instance, identity, app.Services.GetRequiredService<Publisher>());

        public static async Task<AWorkspace> StartAsync(string folder, string name, APersonsDelta owner, CancellationToken ct, Action<IServiceCollection>? instead = null)
        {
            var instance = new WorkspaceInstance(name, folder, machineScope: false);
            TestSettings.Put(instance, new WorkspaceSettings { Out = "full", Actions = "act" }, (owner.OwnerPub, owner.Owner));
            var secrets = new WorkspaceSecrets(instance);
            secrets.Set(WorkspaceSecrets.Anthropic, "sk-test");
            var identity = WorkspaceIdentity.Load(secrets);
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel(k => k.Listen(System.Net.IPAddress.Loopback, 0));
            builder.Services.AddSingleton<EnginePages>();
            var connection = new HubConnection(instance, secrets);
            var before = builder.Services.Where(d => d.ServiceType == typeof(IHostedService)).ToList();
            Assert.True(WorkspaceEngine.Add(builder.Services, instance, secrets, connection: connection));
            foreach (var work in builder.Services.Where(d => d.ServiceType == typeof(IHostedService) && !before.Contains(d)).ToList())
            {
                builder.Services.Remove(work);
            }
            instead?.Invoke(builder.Services);
            var app = builder.Build();
            var pages = app.MapGroup("/api");
            EnginePages.Guard(pages);
            EngineApi.Map(pages, app.Services.GetRequiredService<DeltaOptions>());
            await app.StartAsync(ct);
            app.Services.GetRequiredService<MailTriage>().EnsureReady();
            owner.Pairs(new HubPairing(instance, secrets), "", name);
            var store = new WorkspaceStore(instance);
            var members = new MemberLinks(instance, secrets, identity, app.Services, NullLoggerFactory.Instance);
            var link = new HubLink(instance, secrets, identity, store, () => null, [], NullLogger<HubLink>.Instance, connection)
            {
                Commands = app.Services.GetRequiredService<CommandApplier>(),
                Calls = WorkspaceCalls.From(app.Services, instance, identity, store, NullLogger<HubLink>.Instance, secrets: secrets),
                Changed = members.Poke,
            };
            var started = new AWorkspace(app, connection, link, members, instance, identity);
            WorkspaceEngine.Wire(connection, started._own);
            await started._own.StartAsync(ct);
            await link.StartAsync(ct);
            await members.StartAsync(ct);
            await Until(() => owner.Hub.Online(name), ct);
            owner.Approve(identity, name);
            return started;
        }

        public async ValueTask DisposeAsync()
        {
            await _members.StopAsync(CancellationToken.None);
            await _link.StopAsync(CancellationToken.None);
            await _own.StopAsync(CancellationToken.None);
            _link.Dispose();
            _members.Dispose();
            _connection.Dispose();
            Identity.Dispose();
            await _app.DisposeAsync();
        }
    }

    [Fact]
    public async Task WhatOnePersonSharesIsBothsAndWhatItCameFromStaysTheirs()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        var ct = cts.Token;
        await using var jordan = await APersonsDelta.StartAsync(Path.Combine(_dir, "jordan"));
        await using var robin = await APersonsDelta.StartAsync(Path.Combine(_dir, "robin"), "robin");
        await using var household = await AWorkspace.StartAsync(Path.Combine(_dir, "household"), "household", jordan, ct);
        await using var personal = await AWorkspace.StartAsync(Path.Combine(_dir, "personal"), jordan.Options.DefaultWorkspace, jordan, ct);
        var mine = jordan.Options.DefaultWorkspace;
        jordan.Sign(personal.Instance, new WorkspaceSettings { Out = "full", Actions = "act" }, mine);
        WorkspaceSettings Lists(string level) => new()
        {
            Out = "full", Actions = "act",
            Members = new Dictionary<string, IReadOnlyDictionary<string, string>> { ["robin"] = new Dictionary<string, string> { [Areas.Lists] = level } },
        };
        jordan.Sign(household.Instance, Lists(Areas.Change));

        var own = personal.Get<Loops>();
        var house = household.Get<Loops>();
        var shares = jordan.Get<Shares>();
        var store = jordan.Get<ShareStore>();
        long Email(string what, int n) => own.Add(Loops.Mine, LoopSource.Email, "jordan@example.com", "Dr. Osei's office", "desk@clinic.example", what,
            new DateOnly(2027, 1, 8), DateTimeOffset.Now, $"<visit-{n}@clinic.example>", context: "Your test results")!.Value;
        var visit = Email("Book the follow-up visit", 1);
        own.SetQuote(visit, "Your results are back; please book a follow-up.");
        var typed = own.Add(Loops.Mine, LoopSource.Manual, "", "someone", null, "Order the new sofa", null, DateTimeOffset.Now, null)!.Value;
        personal.Poke();
        var (visitId, typedId) = (ItemId.Of(mine, RecordKinds.Loop, visit), ItemId.Of(mine, RecordKinds.Loop, typed));
        await Until(() => jordan.Picture.Get(visitId) is not null && jordan.Picture.Get(typedId) is not null, ct);

        // Nobody to share with until Robin is in, and may change the lists.
        Assert.Contains("nobody to share it with", (await shares.ShareAsync(new ShareRequest(visitId.ToString()), ct)).Error);
        await Until(() => household.Instance.Settings.AccessOf("robin").May(Areas.Lists, change: true), ct);
        var share = new Delta.Door.HouseholdShare(jordan.Options, jordan.Hub, jordan.Http, NullLogger<Delta.Door.HouseholdShare>.Instance);
        Delta.Door.DoorPerson[] people = [new("robin", "Robin", robin.Url)];
        await share.PassAsync(people, "", ct);
        Assert.Null(robin.Invite.Join("robin", Delta.Sealing.SealFormat.OwnerCheck(robin.OwnerPub, "household")));
        await share.PassAsync(people, "", ct);
        await Until(() => robin.Hub.Online("household"), ct);
        robin.Approve(household.Identity);
        robin.Sign(null, new WorkspaceSettings { Out = "full", Actions = "act" });
        await Until(() => shares.Possible, ct);

        JsonObject? Row(APersonsDelta who, string what) => who.Loops.List(null, includeClosed: true).SingleOrDefault(l => (string?)l["what"] == what);
        string? Status(APersonsDelta who, string what) => (string?)Row(who, what)?["status"];

        // In chat it takes Jordan's own words: what Delta makes of them isn't enough.
        var chat = jordan.Get<DeltaTools>();
        async Task<string> Say(string tool, object input) => await chat.RunAsync(tool, JsonSerializer.SerializeToElement(input).EnumerateObject().ToDictionary(p => p.Name, p => p.Value), ct);
        chat.Hear("What's left to do about the visit?");
        Assert.StartsWith("Failed: not shared", await Say(DeltaTools.ShareTool, new { item = "follow-up visit" }));
        Assert.StartsWith("Failed: not shared", await Say(DeltaTools.ShareTool, new { item = "follow-up visit", said = "share it with Robin" }));
        Assert.DoesNotContain(store.All(), _ => true);
        // Something new is Jordan's own, and the answer says who sees it and offers to share it.
        await chat.RefreshRemoteAsync();
        chat.Hear("I need to call the plumber");
        var answer = await Say("trackLoop", new { direction = "mine", person = "the plumber", what = "Call the plumber" });
        Assert.Contains("sees it. If it may well concern Robin too", answer);
        // One for nobody in particular, as on the To-dos page.
        Assert.StartsWith("Added to the to-dos: Clean the gutters.", await Say("trackLoop", new { direction = "mine", what = "Clean the gutters" }));
        Assert.Contains("\n- Clean the gutters (", await Say("openLoops", new { direction = "mine" }));
        answer = await Say("trackLoop", new { direction = "mine", person = "the landlord", what = "Write to the landlord", workspace = "household", doing = "both", forEveryone = "for us both" });
        Assert.Contains("offer to share it with Robin", answer);
        Assert.Single(own.List(null), l => l.What == "Write to the landlord");
        Assert.DoesNotContain(house.List(null), l => l.What == "Write to the landlord");
        chat.Hear("We both need to write to the bank");
        await Say("trackLoop", new { direction = "mine", person = "the bank", what = "Write to the bank", workspace = "household", doing = "both", forEveryone = "we both" });
        Assert.Single(house.List(null), l => l.What == "Write to the bank");

        // ---- one from an email: Robin gets the task and its day, and nothing of the email
        var shared = await shares.ShareAsync(new ShareRequest(visitId.ToString()), ct);
        Assert.Null(shared.Error);
        Assert.True(ItemId.TryParse(shared.Now, out var copy) && copy.Owner == "household");
        await Until(() => Row(robin, "Book the follow-up visit") is not null, ct);
        Assert.Equal("2027-01-08", (string?)Row(robin, "Book the follow-up visit")!["due"]);
        var theirs = robin.Picture.Get(copy)!;
        foreach (var secret in new[] { "Osei", "clinic", "results", "jordan@", mine + ":", visitId.ToString() })
        {
            Assert.DoesNotContain(secret, theirs.Structure.ToJsonString() + theirs.Content!.ToJsonString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(secret, (await robin.Forward.SendAsync("household", "GET", $"/api/loops/{copy.Local}/whole", null, ct)).Body!.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        }
        // Jordan sees one to-do, which still says where it came from; asked for again, it's one.
        var row = Row(jordan, "Book the follow-up visit")!;
        Assert.Equal((copy.ToString(), visitId.ToString(), true), ((string?)row["gid"], (string?)row["original"], (bool)row["byMe"]!));
        Assert.Equal(("email", "Dr. Osei's office", "Your test results"), ((string?)row["source"], (string?)row["person"], (string?)row["context"]));
        Assert.Single(jordan.Loops.Others(null), l => l.Loop.What == "Book the follow-up visit");
        Assert.Contains("already", (await shares.ShareAsync(new ShareRequest(visitId.ToString()), ct)).Error);
        Assert.Contains("already", (await shares.ShareAsync(new ShareRequest(copy.ToString()), ct)).Error);

        // Jordan's own workspace isn't the one to remind of it now.
        var day = new Hours();
        personal.Get<Outbox>().Add(NotificationKind.Interrupt, "Visit", "Book it", "visit", subject: $"loop:{visit}");
        personal.Get<Outbox>().Add(NotificationKind.Interrupt, "Sofa", "Order it", "sofa", subject: $"loop:{typed}");
        personal.Poke();
        await Until(() => jordan.Picture.RecordsFromOthers(RecordKinds.Insight, "").Count(r => (string?)r.Structure["kind"] == "notify") == 2, ct);
        await new Attention(jordan.Options, jordan.Picture, jordan.Get<Outbox>(), day, jordan.Get<Delta.Agent.Compartments.Owners>(), NullLogger<Attention>.Instance,
            jordan.Sharing, store).PassAsync(DateTimeOffset.Now, ct);
        Assert.Equal(["Sofa"], day.Shown.Keys);

        // Changed by Robin, it changes in Jordan's own, which learns nothing from it; and the other way, whichever the change is made on.
        async Task Same(Func<bool> done)
        {
            while (!done())
            {
                await shares.PassAsync(ct);
                await Task.Delay(100, ct);
            }
        }
        var lessons = personal.Get<Feedback>().List(1).Count;
        robin.Commands.Send(ItemCommand.New(copy, "edit", new JsonObject { ["what"] = "Book the follow-up visit for the 12th" }));
        robin.Commands.Send(ItemCommand.New(copy, "due", new JsonObject { ["due"] = "2027-01-12" }));
        await Same(() => own.Source(visit)!.Loop is { What: "Book the follow-up visit for the 12th", Due: { Day: 12 } });
        Assert.Equal(lessons, personal.Get<Feedback>().List(1).Count);
        Assert.Equal("Dr. Osei's office", own.Source(visit)!.Loop.Person);
        own.SetDeadline(visit, new DateOnly(2027, 1, 20));
        personal.Poke();
        await Same(() => house.Source(long.Parse(copy.Local))!.Loop.Deadline == new DateOnly(2027, 1, 20));
        // Who it's for is Jordan's to know: rewritten on the row they see, only the wording reaches the house.
        jordan.Commands.Send(ItemCommand.New(copy, "edit", new JsonObject { ["what"] = "Book the visit", ["person"] = "Dr. Osei" }));
        await Same(() => own.Source(visit)!.Loop is { What: "Book the visit", Person: "Dr. Osei" } && Row(robin, "Book the visit") is not null);
        Assert.DoesNotContain("Osei", robin.Picture.Get(copy)!.Content!.ToJsonString());

        // Done by Robin: done. Opened again from Jordan's own side, it's open for both.
        robin.Commands.Send(ItemCommand.New(copy, "status", new JsonObject { ["status"] = "done" }));
        await Same(() => own.Source(visit)!.Loop.Status == LoopStatus.Done && Status(jordan, "Book the visit") == "done");
        jordan.Get<WorkspaceCommands>().SendAsIs(ItemCommand.New(visitId, "status", new JsonObject { ["status"] = "open" }));
        await Same(() => Status(robin, "Book the visit") == "open");

        // Taken back: gone from Robin's, and Jordan's is as it was before it was shared, with what changed since.
        Assert.Contains("yourself", (await robin.Get<Shares>().TakeBackAsync(copy.ToString(), ct)).Error);
        Assert.Equal(new ShareResult(visitId.ToString()), await shares.TakeBackAsync(copy.ToString(), ct));
        await Until(() => Row(robin, "Book the visit") is null, ct);
        Assert.Equal((visitId.ToString(), "Dr. Osei"), ((string?)Row(jordan, "Book the visit")!["gid"], (string?)Row(jordan, "Book the visit")!["person"]));
        await shares.PassAsync(ct);
        Assert.Equal(LoopStatus.Open, own.Source(visit)!.Loop.Status);

        // Both do one: Jordan's part done is done for Jordan's own, and the rest is Robin's.
        var forms = Email("Fill in the forms", 2);
        personal.Poke();
        var formsId = ItemId.Of(mine, RecordKinds.Loop, forms);
        await Until(() => jordan.Picture.Get(formsId) is not null, ct);
        var both = await shares.ShareAsync(new ShareRequest(formsId.ToString(), "both"), ct);
        jordan.Commands.Send(ItemCommand.New(Id(both.Now), "status", new JsonObject { ["status"] = "done" }));
        await Same(() => own.Source(forms)!.Loop.Status == LoopStatus.Done && ((string?)Row(robin, "Fill in the forms")?["doingText"])?.EndsWith("part is done", StringComparison.Ordinal) == true);
        Assert.Equal("open", Status(robin, "Fill in the forms"));
        // Deleted by Robin: only the house's copy is Robin's to delete.
        robin.Commands.Send(ItemCommand.New(Id(both.Now), "delete"));
        await Same(() => store.All().Count == 0);
        Assert.Equal(LoopStatus.Done, own.Source(forms)!.Loop.Status);

        // ---- one Jordan typed: it moves, and its old id leads to it
        var moved = await shares.ShareAsync(new ShareRequest(typedId.ToString(), "one", "robin"), ct);
        Assert.Null(moved.Error);
        Assert.Null(own.Source(typed));
        await Until(() => (string?)Row(robin, "Order the new sofa")?["doingText"] == "For you", ct);
        Assert.Equal("For Robin", (string?)Row(jordan, "Order the new sofa")!["doingText"]);
        Assert.Equal(200, (await jordan.Forward.SendAsync("household", "GET", $"/api/loops/{Id(moved.Now).Local}/whole", null, ct)).Status);
        var op = new SyncOp(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, "loop.due", new JsonObject { ["id"] = typedId.ToString(), ["due"] = "2027-02-01" });
        Assert.Equal(SyncStatus.Applied, Assert.Single(await jordan.Get<Sync>().ApplyAsync(new SyncBatch(null, DateTimeOffset.UtcNow, [op]), ct)).Status);  // made offline, before it moved
        await Until(() => (string?)Row(robin, "Order the new sofa")!["due"] == "2027-02-01", ct);
        var back = await shares.TakeBackAsync(typedId.ToString(), ct);
        Assert.Equal((null, mine), (back.Error, Id(back.Now).Owner));
        Assert.Equal("Order the new sofa", own.Source(long.Parse(Id(back.Now).Local))!.Loop.What);
        Assert.Equal(Id(back.Now), store.Now(typedId));
        await Until(() => Row(robin, "Order the new sofa") is null, ct);

        // ---- a note with a file: whole, not read again, and its old address leads to it
        var captures = personal.Get<Captures>();
        var upload = captures.StartUpload();
        var bytes = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 40000).Select(i => $"Line {i} of the plan.\n")));
        Assert.True(bytes.Length > 2 * EnginePages.MaxChunk);
        await captures.AppendUploadAsync(upload, 0, new MemoryStream(bytes), ct);
        var note = (await captures.AddAsync(new CaptureInput(Kind: "document", Title: "Garden plan", Upload: upload, FileName: "garden.txt"), ct)).Id;
        personal.Poke();
        var noteId = ItemId.Of(mine, RecordKinds.Note, note);
        await Until(() => jordan.Picture.Get(noteId) is not null, ct);
        Assert.Contains("still reading", (await shares.ShareAsync(new ShareRequest(noteId.ToString()), ct)).Error);
        using (var db = EngineDb.Open(personal.Get<DeltaOptions>()))
        {
            var c = db.Captures.Single(x => x.Id == note);
            (c.Status, c.Summary, c.Decisions) = (CaptureStatus.Done, "Where the beds go", ["Two beds by the fence"]);
            db.SaveChanges();
        }
        own.Add(Loops.Mine, LoopSource.Note, "", "someone", null, "Buy the timber", null, DateTimeOffset.Now, Captures.SourceRef(note));
        var given = await shares.ShareAsync(new ShareRequest(noteId.ToString()), ct);
        Assert.Null(given.Error);
        var there = household.Get<Captures>();
        var kept = there.Get(long.Parse(Id(given.Now).Local))!;
        Assert.Equal(("Garden plan", CaptureStatus.Done, "Where the beds go", "garden.txt"), (kept.Title, kept.Status, kept.Summary, kept.FileName));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(there.FilePath(kept.Id)!, ct));
        Assert.Null(captures.Get(note));
        Assert.Single(own.List(null), l => l.What == "Buy the timber");  // what it led to is still Jordan's alone
        Assert.DoesNotContain(house.List(null), l => l.What == "Buy the timber");
        Assert.Equal(("household", $"/api/captures/{kept.Id}/file"), jordan.Forward.Moved(mine, $"/api/captures/{note}/file"));
        Assert.Equal(200, (await robin.Forward.SendAsync("household", "GET", $"/api/captures/{kept.Id}", null, ct)).Status);
        Assert.NotEmpty(there.List(10, q: "Garden"));
        // Words find what's shared, and only that when it's to be taken back.
        Assert.Equal(Id(given.Now), Assert.Single(shares.Find("garden plan", shared: true)).Id);
        Assert.Empty(shares.Find("garden plan", shared: false));

        // ---- a move cut off after the copy was made carries on, and makes one
        var again = ItemId.Of(mine, RecordKinds.Loop, own.Add(Loops.Mine, LoopSource.Manual, "", "someone", null, "Fix the gate", null, DateTimeOffset.Now, null)!.Value);
        personal.Poke();
        await Until(() => jordan.Picture.Get(again) is not null, ct);
        var cut = new StoredShare { Key = Guid.NewGuid().ToString("N"), From = again.ToString(), Into = "household", Created = DateTimeOffset.Now };
        var whole = (await jordan.Forward.SendAsync(mine, "GET", $"/api/loops/{again.Local}/whole", null, ct)).Body!;
        var made = await jordan.Forward.SendAsync("household", "POST", "/api/loops/whole", new JsonObject { ["key"] = cut.Key, ["item"] = whole["item"]!.DeepClone() }, ct);
        cut.To = ItemId.Of("household", RecordKinds.Loop, (long)made.Body!["id"]!).ToString();
        own.SetDue(long.Parse(again.Local), new DateOnly(2027, 3, 1));  // and it was changed in between
        store.Save(cut);
        await Same(() => store.All().Single(s => s.Key == cut.Key).Done);
        Assert.Null(own.Source(long.Parse(again.Local)));
        Assert.Equal(new DateOnly(2027, 3, 1), Assert.Single(house.List(null), l => l.What == "Fix the gate").Due);

        // What was changed since it was sent isn't let go of.
        Assert.Equal(409, (await jordan.Forward.SendAsync(mine, "POST", $"/api/loops/{visit}/let-go", new JsonObject { ["stamp"] = "older" }, ct)).Status);

        // Robin may only look: Robin's Delta can't put anything there.
        jordan.Sign(household.Instance, Lists(Areas.See));
        await Until(() => !robin.Sharing.MayChange("household", Areas.Lists), ct);
        await Until(() => !household.Instance.Settings.AccessOf("robin").May(Areas.Lists, change: true), ct);
        Assert.False(robin.Get<Shares>().Possible);
        Assert.Equal(403, (await robin.Forward.SendAsync("household", "POST", "/api/loops/whole",
            new JsonObject { ["key"] = Guid.NewGuid().ToString("N"), ["item"] = whole["item"]!.DeepClone() }, ct)).Status);

        static ItemId Id(string? gid) => ItemId.TryParse(gid, out var id) ? id : throw new Xunit.Sdk.XunitException($"No id: {gid}");
    }
}

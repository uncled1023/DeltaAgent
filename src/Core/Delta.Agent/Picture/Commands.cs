using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Delta.Agent.Compartments;
using Delta.Agent.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent.Picture;

/// <summary>
/// Something the user did to an item, sent to the workspace that owns it (docs/orchestrator.md, "Protocol": command). Only
/// a verb and small arguments (a date, a status, a reason, the user's own edit): never another workspace's content. Its id
/// makes it safe to send twice.
/// </summary>
public sealed record ItemCommand(string Id, string Target, string Verb, JsonObject Args, string At)
{
    /// <summary>Who asked for it (<see cref="ChangeScope.ToJson"/>), for the change log where the item is.</summary>
    public JsonObject? By { get; init; }

    public static ItemCommand New(ItemId target, string verb, JsonObject? args = null) =>
        new(Guid.NewGuid().ToString("N"), target.ToString(), verb, args ?? [], DateTimeOffset.UtcNow.ToString("o"));

    public JsonObject ToJson()
    {
        var json = new JsonObject { ["id"] = Id, ["target"] = Target, ["verb"] = Verb, ["args"] = Args.DeepClone(), ["at"] = At };
        if (By is not null)
        {
            json["by"] = By.DeepClone();
        }
        return json;
    }

    public static ItemCommand? FromJson(JsonNode? node) =>
        node is JsonObject o && (string?)o["id"] is { Length: > 0 } id && (string?)o["target"] is { } target && (string?)o["verb"] is { } verb
            ? new ItemCommand(id, target, verb, o["args"]?.DeepClone() as JsonObject ?? [], (string?)o["at"] ?? "") { By = o["by"]?.DeepClone() as JsonObject }
            : null;
}

/// <summary>
/// How a command went: applied, or why not (Missing: there's no such item; Refused: not this owner's, or not a verb; Retry:
/// not now, for a passing reason, so it's sent again later).
/// </summary>
public sealed record CommandResult(bool Ok, string? Error = null, bool Missing = false, bool Retry = false)
{
    public static readonly CommandResult Done = new(true);

    public static CommandResult Refused(string why) => new(false, why);

    public static readonly CommandResult NotFound = new(false, "There's no such item.", Missing: true);

    /// <summary>It couldn't be done now (the engine isn't running, its database was busy): it's sent again later.</summary>
    public static CommandResult NotNow(string why) => new(false, why, Retry: true);

    /// <summary>
    /// What a Sealed workspace says of a failure: fixed words, never the reason it had (which may name what's in an item).
    /// </summary>
    public CommandResult Plain() => Ok ? this : this with
    {
        Error = Missing ? NotFound.Error : Retry ? "It couldn't be done just now." : "It couldn't be done.",
    };
}

/// <summary>
/// Applies the user's commands to the items this engine owns, as Delta's own endpoints do (the same lessons for the
/// extractors), each command once. Runs in every engine: Delta's own and each workspace's.
/// </summary>
public sealed class CommandApplier
{
    /// <summary>What can be done, by kind.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Verbs = new Dictionary<string, string[]>
    {
        [RecordKinds.Loop] = ["status", "snooze", "later", "due", "deadline", "edit", "delete", "separate", "touch", "recheck", "doing"],
        [RecordKinds.Package] = ["picked-up", "hide"],
        // A note: what the user said about it, for the desk that found it (or the desk for its area), which looks again.
        [RecordKinds.Insight] = ["react", "later", "note"],
        [RecordKinds.Booking] = ["edit", "remove"],
        [RecordKinds.Message] = ["answered"],
        [RecordKinds.Suggestion] = ["keep", "turn-down"],
        // A note its engine made about someone (args: note, the note's id; text, the user's words): kept, dropped, or forgotten.
        [RecordKinds.Person] = ["keep-note", "drop-note", "remove-note"],
        // Proactive actions executed locally inside the owning workspace (including Sealed workspaces).
        [RecordKinds.Action] = [Triage.ApproveAction, Triage.UndoAction, Triage.CancelSend, Triage.DismissAction],
    };

    private readonly Owners _owners;
    private readonly Loops _loops;
    private readonly Corrections _corrections;
    private readonly LoopMerge _merge;
    private readonly Packages _packages;
    private readonly Insights _insights;
    private readonly Contacts _contacts;
    private readonly MailTriage _mail;
    private readonly Publisher _publisher;
    private readonly Itineraries _itineraries;
    private readonly Suggestions? _suggestions;
    private readonly People? _people;
    private readonly Specialists? _desks;
    private readonly Actions? _actions;
    private readonly IHouseDoers? _doers;
    private readonly ILogger<CommandApplier> _log;
    private readonly DeltaOptions _options;

    public CommandApplier(DeltaOptions options, Owners owners, Loops loops, Corrections corrections, LoopMerge merge, Packages packages,
        Insights insights, Contacts contacts, MailTriage mail, Publisher publisher, Itineraries itineraries, ILogger<CommandApplier> log,
        Suggestions? suggestions = null, People? people = null, Specialists? desks = null, Actions? actions = null, IHouseDoers? doers = null)
    {
        _doers = doers;
        _suggestions = suggestions;
        _people = people;
        _desks = desks;
        _actions = actions;
        (_owners, _loops, _corrections, _merge, _packages, _insights, _contacts, _mail, _publisher, _itineraries, _log) =
            (owners, loops, corrections, merge, packages, insights, contacts, mail, publisher, itineraries, log);
        _options = options;
    }

    public CommandResult Apply(ItemCommand command)
    {
        if (Applied(command.Id) is { } before)
        {
            return before;  // sent twice: the first answer stands
        }
        // A Sealed workspace's items go by opaque ids on Delta: the command is for the item the id stands for.
        if (ItemId.TryParse(command.Target, out var named) && named.Local.StartsWith(SealedShape.OpaquePrefix, StringComparison.Ordinal))
        {
            command = command with { Target = _publisher.Ids.Resolve(named).ToString() };
        }
        CommandResult result;
        try
        {
            _mail.EnsureReady();  // loops read the mail tables
            using var changing = command.By is { } by ? ChangeScope.From(by) : null;
            result = Run(command);
        }
        catch (Exception ex) when (ex is SqliteException or DbUpdateException or InvalidOperationException or IOException or FormatException)
        {
            // Not remembered: sent again later, it's tried again. Why stays in this log (it may name what's in the item).
            _log.LogWarning(ex, "Applying {Verb} to {Target} failed.", command.Verb, command.Target);
            return CommandResult.NotNow("It couldn't be done just now.");
        }
        Remember(command, result);
        if (result.Ok)
        {
            _log.LogInformation("Applied {Verb} to {Target}.", command.Verb, command.Target);
            _publisher.Poke();  // Delta's picture shows it within seconds, not at the next minute
        }
        return result;
    }

    private CommandResult Run(ItemCommand c)
    {
        // A received email (its id is account-uidvalidity-uid): the user answered it from another workspace's account.
        if (ItemId.TryParse(c.Target, out var message) && message.Kind == RecordKinds.Message && c.Verb == "answered")
        {
            var dash2 = message.Local.LastIndexOf('-');
            var dash1 = dash2 > 0 ? message.Local.LastIndexOf('-', dash2 - 1) : -1;
            return !_owners.Held.Contains(message.Owner) ? CommandResult.Refused($"{c.Target} isn't one of {_owners.Self}'s items.")
                : dash1 > 0 && long.TryParse(message.Local[(dash1 + 1)..dash2], out var validity) && long.TryParse(message.Local[(dash2 + 1)..], out var uid)
                    ? Result(_mail.MarkAnswered(message.Local[..dash1], validity, uid))
                    : CommandResult.Refused($"{c.Target} isn't a received email.");
        }
        // Someone's record (named by their card, not a number): a note about them, by the note's own id.
        if (ItemId.TryParse(c.Target, out var person) && person.Kind == RecordKinds.Person && Verbs[RecordKinds.Person].Contains(c.Verb))
        {
            return !_owners.Held.Contains(person.Owner) ? CommandResult.Refused($"{c.Target} isn't one of {_owners.Self}'s people.")
                : _people is null ? CommandResult.Refused("It keeps no notes on people.")
                : !long.TryParse(c.Args["note"]?.ToJsonString().Trim('"'), out var note) ? CommandResult.Refused("note must be the note's id")
                : Result(c.Verb == "remove-note" ? _people.Remove(note) : _people.Decide(note, c.Verb == "keep-note", (string?)c.Args["text"]));
        }
        if (!ItemId.TryParse(c.Target, out var target) || !long.TryParse(target.Local, out var id))
        {
            return CommandResult.Refused($"{c.Target} isn't an item id.");
        }
        if (!_owners.Held.Contains(target.Owner))
        {
            return CommandResult.Refused($"{c.Target} isn't one of {_owners.Self}'s items.");
        }
        if (!Verbs.TryGetValue(target.Kind, out var verbs) || !verbs.Contains(c.Verb))
        {
            return CommandResult.Refused($"{c.Verb} can't be done to a {target.Kind}.");
        }
        if (target.Kind == RecordKinds.Loop && !HiddenSet.Of(_options).Sees(id) || target.Kind == RecordKinds.Note && HiddenSet.Of(_options).Notes.Contains(id))
        {
            return Result(false);  // hidden from whoever asks: it isn't there
        }
        string? Arg(string name) => (string?)c.Args[name];
        bool BadDate(string name) => Arg(name) is { Length: > 0 } d && Quarantine.DateOrNull(d) is null;
        DateTime? UntilTime() => DateTime.TryParse(Arg("until"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var t)
            ? t : null;
        return (target.Kind, c.Verb) switch
        {
            // What its reflection proposed: kept (in the user's words, when they changed it) or turned down, here.
            (RecordKinds.Suggestion, "keep" or "turn-down") => _suggestions is null ? CommandResult.Refused("It has no suggestions.")
                : Result(_suggestions.Decide(id, c.Verb == "keep", Arg("text"), Arg("via") ?? "app").Found),
            (RecordKinds.Loop, "status") => Corrections.Parse(Arg("status"), Arg("reason")) is not { } s || !Corrections.ValidStatus(s.Status, s.Reason)
                ? CommandResult.Refused("status must be done, wontDo, open (reason: reopened) or notMine (with a reason)")
                : Result(_corrections.ApplyUserStatus(id, s.Status, s.Reason, Arg("via") ?? "app")),
            (RecordKinds.Loop, "snooze") => Arg("until") is { Length: > 0 } && WallTime.Parse(Arg("until")) is null
                ? CommandResult.Refused("until must be YYYY-MM-DD, YYYY-MM-DDTHH:mm or null")
                : Result(_loops.Snooze(id, WallTime.Parse(Arg("until")))),
            (RecordKinds.Loop, "due") => BadDate("due") ? CommandResult.Refused("due must be YYYY-MM-DD or null")
                : Result(_loops.SetDue(id, Loops.Day(Arg("due")))),
            (RecordKinds.Loop, "deadline") => BadDate("deadline") ? CommandResult.Refused("deadline must be YYYY-MM-DD or null")
                : Result(_loops.SetDeadline(id, Loops.Day(Arg("deadline")))),
            // Later…: hidden until a day and time (Delta brings it back then, from its own list).
            (RecordKinds.Loop, "later") => UntilTime() is { } until ? Result(_loops.Snooze(id, WallTime.Of(until)))
                : CommandResult.Refused("until must be a local date and time"),
            (RecordKinds.Insight, "later") => UntilTime() is { } at ? Result(_insights.Snooze(id, at)) : CommandResult.Refused("until must be a local date and time"),
            (RecordKinds.Insight, "note") => Note(id, Arg("text"), Arg("said")),
            (RecordKinds.Loop, "edit") => Edit(id, Arg("what"), Arg("person"), Arg("direction"), Arg("via") ?? "web"),
            // Who does it, where several people share it: either, both, or one (person: their id; none is whoever asks).
            (RecordKinds.Loop, "doing") => Doing.Read(_doers.For(id), Arg("doing"), Arg("person")) switch
            {
                ({ } does, _) => Result(_loops.SetDoing(id, does.Doing, does.Doer)),
                (_, var problem) => CommandResult.Refused(problem ?? "It can't be given to them."),
            },
            (RecordKinds.Loop, "delete") => Delete(id, Arg("via") ?? "web"),
            // They wrote back, to another workspace (a message there references this loop's): a waiting-on loop is done.
            (RecordKinds.Loop, "touch") => DateTimeOffset.TryParse(Arg("at"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var touched)
                ? Result(_loops.ResolveAnsweredElsewhere(id, touched)) : CommandResult.Refused("at must be a time"),
            // The user marked something like it "not for me" in another workspace: checked again, with that in front of the model.
            (RecordKinds.Loop, "recheck") => EnumText.Parse<LoopReason>(Arg("reason")) is { } why && Corrections.WrongReasons.Contains(why)
                ? Result(_corrections.QueueRecheck(id, new LoopLabel(0, Corrections.Wrong, why, EnumText.Parse<LoopSource>(Arg("source")) ?? LoopSource.Unknown,
                    EnumText.Parse<LoopDirection>(Arg("direction")) ?? Loops.Mine,
                    Arg("person") ?? "", Quarantine.Clip(Arg("evidence"), 800) ?? "", Quarantine.Clip(Arg("item"), 300) ?? "", DateTimeOffset.Now)))
                : CommandResult.Refused("reason must be one of the not-for-me reasons"),
            (RecordKinds.Loop, "separate") => _merge.Separate(id) ? CommandResult.Done : CommandResult.Refused("That isn't merged into another loop."),
            // A booking changed by hand (the fields as the website's editor sends them; null leaves one as it is), or taken off.
            (RecordKinds.Booking, "edit") => System.Text.Json.JsonSerializer.Deserialize<BookingEdit>(c.Args, System.Text.Json.JsonSerializerOptions.Web) is { } edit
                ? Result(_itineraries.Edit(id, edit)) : CommandResult.Refused("edit needs the booking's fields"),
            (RecordKinds.Booking, "remove") => Result(_itineraries.Remove(id)),
            (RecordKinds.Package, "picked-up") => Result(_packages.PickedUp(id, Quarantine.Clip(Arg("by"), 60))),
            (RecordKinds.Package, "hide") => Result(_packages.Hide(id)),
            (RecordKinds.Insight, "react") => EnumText.Parse<InsightAction>(Arg("action")) is not { } action
                ? CommandResult.Refused("action must be useful, notUseful, dismiss, done or mute")
                : Result(_insights.React(id, action, Arg("via") ?? "app")),
            (RecordKinds.Action, Triage.ApproveAction) => _actions is null ? CommandResult.Refused("Actions are not available here.")
                : _actions.ApproveAsync(id, Arg("via") ?? "app", CancellationToken.None).GetAwaiter().GetResult() is { Ok: true } ? CommandResult.Done : CommandResult.Refused("Action failed."),
            (RecordKinds.Action, Triage.UndoAction) => _actions is null ? CommandResult.Refused("Actions are not available here.")
                : _actions.UndoAsync(id, Arg("via") ?? "app", CancellationToken.None).GetAwaiter().GetResult() is { Ok: true } ? CommandResult.Done : CommandResult.Refused("Undo failed."),
            (RecordKinds.Action, Triage.CancelSend or Triage.DismissAction) => _actions is null ? CommandResult.Refused("Actions are not available here.")
                : Result(_actions.DismissOrCancel(id, Arg("via") ?? "app")),
            _ => CommandResult.Refused($"{c.Verb} can't be done to a {target.Kind}."),
        };
    }

    private static CommandResult Result(bool found) => found ? CommandResult.Done : CommandResult.NotFound;

    /// <summary>
    /// What the user said about a finding, kept for the desk that found it (which looks again now, and rewords or drops it), or
    /// for the desk for its area (a fixed check's: weighed from its next look).
    /// </summary>
    private CommandResult Note(long id, string? text, string? said)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return CommandResult.Refused("text must say what the user said");
        }
        if (_insights.Get(id) is not { } found)
        {
            return CommandResult.NotFound;
        }
        if (_desks?.ForKind(found.Insight.Kind) is { } own)
        {
            _desks.Correct(own, text.Trim(), found.Insight.Key, found.Insight.Title, said: said);
            return CommandResult.Done;
        }
        if (_desks?.ForArea(found.Insight.Kind) is { } area)
        {
            _desks.Correct(area, text.Trim(), found.Insight.Key, found.Insight.Title, rerun: false, said: said);
            return CommandResult.Done;
        }
        return CommandResult.Refused("No desk keeps notes on this: dismiss or mute it instead.");
    }

    private CommandResult Edit(long id, string? what, string? person, string? direction, string via)
    {
        if (what is not null && string.IsNullOrWhiteSpace(what))
        {
            return CommandResult.Refused("what can't be empty");
        }
        var way = EnumText.Parse<LoopDirection>(direction);
        if (direction is not null && way is null)
        {
            return CommandResult.Refused("direction must be mine or theirs");
        }
        var name = person is null ? null : string.IsNullOrWhiteSpace(person) ? "someone" : _contacts.NameFor(person);
        var before = _loops.Source(id)?.Loop;
        if (before is null || !_loops.Edit(id, what?.Trim(), name, way))
        {
            return CommandResult.NotFound;
        }
        if (via != Shares.Via)  // someone else's wording of a shared to-do teaches nothing about the user's
        {
            _corrections.LearnFromEdit(before, what?.Trim(), name, way, via);
        }
        return CommandResult.Done;
    }

    private CommandResult Delete(long id, string via)
    {
        if (_loops.Source(id) is null)
        {
            return CommandResult.NotFound;
        }
        _corrections.LearnFromDelete(id, via);
        return Result(_loops.Delete(id));
    }

    private CommandResult? Applied(string commandId)
    {
        using var db = LocalDb.Open(_options);
        return db.AppliedCommands.Find(commandId) is { } a
            ? new CommandResult(a.Ok, a.Error, Missing: a.Error is not null && a.Error == CommandResult.NotFound.Error) : null;
    }

    /// <summary>What kind of finding this is (which says whose it may be, <see cref="Delta.Workspaces.MemberAccess"/>); null: there's none.</summary>
    public InsightKind? KindOf(long insight) => _insights.Get(insight)?.Insight.Kind;

    /// <summary>Whether a command with this id was applied here before.</summary>
    public bool Knows(string commandId) => Applied(commandId) is not null;

    private void Remember(ItemCommand c, CommandResult result)
    {
        using var db = LocalDb.Open(_options);
        if (db.AppliedCommands.Find(c.Id) is null)  // the first answer stands
        {
            db.AppliedCommands.Add(new AppliedCommand
            {
                Id = c.Id, Target = c.Target, Verb = c.Verb, Ok = result.Ok, Error = result.Error, At = DateTimeOffset.UtcNow,
            });
            db.SaveChanges();
        }
    }
}

/// <summary>Sends a command to the item's owner (Delta: <see cref="WorkspaceCommands"/>).</summary>
public interface IItemCommands
{
    (CommandResult Result, bool Queued) Send(ItemCommand command);

    /// <summary>
    /// Whether a command with this id was sent already (it's waiting, done, or was given up): a rule that finds the same
    /// thing again has nothing to send, and doesn't count it as sent.
    /// </summary>
    bool Has(string commandId) => false;
}

/// <summary>Items with a command still on its way to their workspace (the pages show them as pending).</summary>
public interface IPendingCommands
{
    HashSet<string> Pending();
}

/// <summary>Where a workspace's commands wait for it (its long poll), and how Delta hears it's ready for them.</summary>
public interface ICommandQueue
{
    /// <summary>Whether this workspace is linked (paired): commands for any other owner have nowhere to go.</summary>
    bool Has(string workspace);

    /// <summary>Wakes the workspace's waiting poll.</summary>
    void Wake(string workspace);

    /// <summary>
    /// A command the user gave won't be done (no such item, it can't be done to it, or the workspace didn't take it in
    /// time): the user is told (<see cref="Delta.Workspaces.WorkspaceHub"/> keeps it for Today).
    /// </summary>
    void Failed(string workspace, ItemCommand command, CommandResult result, DateTimeOffset at)
    {
    }
}

/// <summary>
/// Delta's side: sends each command to the item's owner (docs/orchestrator.md, "Commands go to the owners"). Items Delta's
/// own engine holds are applied here at once; a workspace's wait in picture.db until its poll takes them, and stay there
/// until it says they're done, so nothing is lost while it's offline. One that couldn't be done for a passing reason (its
/// engine wasn't running, its database was busy) stays and is sent again later, a little later each time, until it's done
/// or a week has gone; one that can't be done at all is closed and the user told. A done one still shows as pending until
/// the workspace's records that carry the change have come (so the item doesn't flash back to how it was).
/// </summary>
public sealed class WorkspaceCommands : IPendingCommands, IItemCommands
{
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromDays(7);

    /// <summary>The longest a command that couldn't be done now waits before it's sent again.</summary>
    public static readonly TimeSpan RetryAtMost = TimeSpan.FromMinutes(30);

    /// <summary>How long a done command shows as pending at most, waiting for the records that carry it.</summary>
    public static readonly TimeSpan SettleAtMost = TimeSpan.FromMinutes(2);

    private readonly CommandApplier _local;
    private readonly Owners _owners;
    private readonly ICommandQueue _queue;
    private readonly ILogger<WorkspaceCommands> _log;
    private readonly DeltaOptions _options;
    private readonly ShareStore? _shares;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _handedOut = new();

    public WorkspaceCommands(DeltaOptions options, CommandApplier local, Owners owners, ICommandQueue queue, ILogger<WorkspaceCommands> log, ShareStore? shares = null)
    {
        _shares = shares;
        (_local, _owners, _queue, _log, _options) = (local, owners, queue, log, options);
    }

    private PictureDb Db() => PictureDb.Open(_options);

    /// <summary>
    /// Applies it here, or queues it for its workspace (Queued: true). Refused when no one owns the item. The same command
    /// again (its id) is queued once: the workspace is woken only for a new one. What the user shared goes where it is now
    /// (<see cref="ShareStore.Route"/>).
    /// </summary>
    public (CommandResult Result, bool Queued) Send(ItemCommand command)
    {
        (CommandResult Result, bool Queued)? answer = null;
        foreach (var routed in _shares?.Route(command) ?? [command])
        {
            var sent = SendAsIs(routed);
            answer = answer is { Result.Ok: false } ? answer : sent;
        }
        return answer!.Value;
    }

    /// <summary>The same for the very item it names, wherever the user's copy of it is.</summary>
    public (CommandResult Result, bool Queued) SendAsIs(ItemCommand command)
    {
        if (!ItemId.TryParse(command.Target, out var target))
        {
            return (CommandResult.Refused($"{command.Target} isn't an item id."), false);
        }
        command = command with { By = command.By ?? ChangeScope.ToJson() };  // it may wait: whoever asked is only here now
        if (_owners.Held.Contains(target.Owner))
        {
            return (_local.Apply(command), false);
        }
        if (!_queue.Has(target.Owner))
        {
            return (CommandResult.Refused($"No workspace named {target.Owner} is linked."), false);
        }
        if (!CommandApplier.Verbs.TryGetValue(target.Kind, out var verbs) || !verbs.Contains(command.Verb))
        {
            return (CommandResult.Refused($"{command.Verb} can't be done to a {target.Kind}."), false);
        }
        bool added;
        using (var db = Db())
        {
            added = db.Commands.Find(command.Id) is null;
            if (added)
            {
                db.Commands.Add(new QueuedCommand
                {
                    Id = command.Id, Workspace = target.Owner, Target = command.Target, Command = command, Created = DateTimeOffset.UtcNow,
                });
                db.SaveChanges();
            }
        }
        if (added)
        {
            _queue.Wake(target.Owner);
        }
        return (CommandResult.Done, true);
    }

    /// <summary>Whether a command with this id was sent (to a workspace, or applied here) before.</summary>
    public bool Has(string commandId)
    {
        using var db = Db();
        return db.Commands.Any(c => c.Id == commandId) || _local.Knows(commandId);
    }

    /// <summary>
    /// What a workspace's poll takes: its waiting commands, oldest first. One handed out in the last minute isn't handed out
    /// again (it's being applied); after that it is, until the workspace says it's done. One to be tried again later waits
    /// until then. One not done in <see cref="GiveUpAfter"/> is given up, and the user told.
    /// </summary>
    public List<ItemCommand> Waiting(string workspace)
    {
        var now = DateTimeOffset.UtcNow;
        GiveUp(now);
        var list = new List<ItemCommand>();
        using var db = Db();
        foreach (var c in db.Commands.AsNoTracking().Where(c => c.Workspace == workspace && c.Done == null && (c.RetryAt == null || c.RetryAt <= now))
            .OrderBy(c => c.Created).Take(50).ToList())
        {
            if (_handedOut.TryGetValue(c.Id, out var at) && now - at < TimeSpan.FromMinutes(1))
            {
                continue;
            }
            _handedOut[c.Id] = now;
            list.Add(c.Command);
        }
        return list;
    }

    /// <summary>Closes the commands not done in <see cref="GiveUpAfter"/>, and tells the user which.</summary>
    private void GiveUp(DateTimeOffset now)
    {
        var cutoff = now - GiveUpAfter;
        using var db = Db();
        foreach (var c in db.Commands.AsNoTracking().Where(c => c.Done == null && c.Created < cutoff).ToList())
        {
            var closed = db.Commands.Where(x => x.Id == c.Id && x.Done == null).ExecuteUpdate(s => s
                .SetProperty(x => x.Done, now).SetProperty(x => x.Ok, false).SetProperty(x => x.Error, "Not taken in 7 days."));
            if (closed > 0)
            {
                _queue.Failed(c.Workspace, c.Command, new CommandResult(false, "Not taken in 7 days.", Retry: true), now);
            }
        }
    }

    /// <summary>Whether the workspace has commands waiting now (its poll answers at once).</summary>
    public bool AnyWaiting(string workspace)
    {
        var now = DateTimeOffset.UtcNow;
        using var db = Db();
        return db.Commands.Any(c => c.Workspace == workspace && c.Done == null && (c.RetryAt == null || c.RetryAt <= now));
    }

    /// <summary>
    /// The workspace says how one went. Only its own commands. Not done for a passing reason: it stays, and is sent again
    /// later. Done: it shows as pending until the workspace's records have caught up to <paramref name="seq"/> (the batch
    /// that carries the change; an older workspace doesn't say, so its next batch). Can't be done: closed, and the user told.
    /// </summary>
    public bool Done(string workspace, string id, CommandResult result, long? seq = null)
    {
        var now = DateTimeOffset.UtcNow;
        _handedOut.TryRemove(id, out _);
        using var db = Db();
        if (db.Commands.FirstOrDefault(c => c.Id == id && c.Workspace == workspace && c.Done == null) is not { } c)
        {
            return false;
        }
        if (result.Retry)
        {
            // A minute, then two, four... at most half an hour: the reason passes, and a workspace isn't asked every second.
            var wait = TimeSpan.FromMinutes(Math.Min(Math.Pow(2, Math.Min(c.Tries, 10)), RetryAtMost.TotalMinutes));
            c.Tries++;
            c.RetryAt = now + wait;
            db.SaveChanges();
            _log.LogInformation("The {Workspace} workspace couldn't apply a command just now: it's sent again in {Minutes:0} minutes.", workspace, wait.TotalMinutes);
            return true;
        }
        (c.Done, c.Ok, c.Error) = (now, result.Ok, result.Error);
        c.DoneSeq = seq ?? (db.Feeds.Find(workspace) is { } feed ? feed.LastSeq + 1 : 1);
        db.SaveChanges();
        if (!result.Ok)
        {
            _log.LogWarning("The {Workspace} workspace didn't apply a command{Missing}.", workspace, result.Missing ? " (no such item)" : "");
            _queue.Failed(workspace, c.Command, result, now);
        }
        return true;
    }

    /// <summary>
    /// Items with a command still on its way to their workspace (the pages show them as pending): waiting, or done but not
    /// yet in the records the workspace has sent since (for <see cref="SettleAtMost"/> at most).
    /// </summary>
    public HashSet<string> Pending()
    {
        var settled = DateTimeOffset.UtcNow - SettleAtMost;
        using var db = Db();
        var seen = db.Feeds.AsNoTracking().ToDictionary(f => f.Feed, f => f.LastSeq, StringComparer.Ordinal);
        return db.Commands.AsNoTracking()
            .Where(c => c.Done == null || c.Ok == true && c.DoneSeq != null && c.Done >= settled)
            .Select(c => new { c.Target, c.Workspace, c.Done, c.DoneSeq }).AsEnumerable()
            .Where(c => c.Done is null || c.DoneSeq > seen.GetValueOrDefault(c.Workspace))
            .Select(c => c.Target).ToHashSet(StringComparer.Ordinal);
    }
}

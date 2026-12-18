using System.Globalization;
using System.Text.Json.Nodes;
using Delta.Agent.Compartments;

namespace Delta.Agent.Picture;

/// <summary>
/// The rules that act across workspaces (docs/orchestrator.md, "How each joined job works"), run by Delta on the picture.
/// Each finds something one workspace's records say about another's item, and sends the owner a command (applied once:
/// each command's id is the finding's, so finding it again changes nothing). Within one process the engine's own rules
/// already do the same; these act only between processes.
/// </summary>
public sealed class CrossRules(PictureStore picture, Owners owners, IItemCommands commands, ILogger<CrossRules> log, LoopGroups? loopGroups = null)
    : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Runs every rule once; returns the commands sent. A finding that was sent before (it's waiting for its workspace, or
    /// done) isn't sent or counted again, and doesn't wake the workspace.
    /// </summary>
    public List<ItemCommand> Run()
    {
        var sent = new List<ItemCommand>();
        foreach (var command in Answered().Concat(WroteBack()).Concat(Twins()))
        {
            if (commands.Has(command.Id))
            {
                continue;
            }
            var (result, _) = commands.Send(command);
            if (result.Ok)
            {
                sent.Add(command);
            }
            else if (result.Error is { } error)
            {
                log.LogInformation("{Verb} for {Target} wasn't taken: {Error}", command.Verb, command.Target, error);
            }
        }
        return sent;
    }

    /// <summary>
    /// Answered from another account: an email waiting for the user's reply in one workspace, and a message the user sent
    /// from another workspace's account that answers it (In-Reply-To or References name it: the same token, or, where both
    /// are plain to Delta, the same message id) after it came. The owner hears <c>answered</c> and closes what it made.
    /// </summary>
    public IEnumerable<ItemCommand> Answered()
    {
        var messages = picture.Records(RecordKinds.Message).Where(r => !r.Deleted && (string?)r.Structure["channel"] == "email").ToList();
        var replies = messages.Where(r => (string?)r.Structure["way"] == "sent").Select(r => (Record: r, At: At(r),
            Tokens: Strings(r.Structure["answers"]).ToHashSet(StringComparer.Ordinal),
            Ids: ((string?)r.Content?["refs"] ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase))).ToList();
        if (replies.Count == 0)
        {
            yield break;
        }
        var held = owners.Held;
        foreach (var r in messages.Where(r => (string?)r.Structure["way"] == "received" && (bool?)r.Structure["needsReply"] == true
            && (bool?)r.Structure["replied"] != true))
        {
            var token = (string?)r.Structure["message"];
            var id = ((string?)r.Content?["messageId"])?.Trim().Trim('<', '>').ToLowerInvariant();
            var at = At(r);
            var reply = replies.FirstOrDefault(s => s.Record.Owner != r.Owner && !(held.Contains(s.Record.Owner) && held.Contains(r.Owner))
                && s.At >= at && (token is not null && s.Tokens.Contains(token) || id is { Length: > 0 } && s.Ids.Contains(id)));
            if (reply.Record is { } answer)
            {
                yield return new ItemCommand($"answered:{r.Id}", r.Id.ToString(), "answered", new JsonObject { ["via"] = answer.Owner },
                    DateTimeOffset.UtcNow.ToString("o"));
            }
        }
    }

    /// <summary>
    /// Someone wrote in: a loop waiting on someone in one workspace, and a message that came into another that references
    /// the message the loop came from (In-Reply-To or References: the same token, or the same plain id), after the loop
    /// began. The owner hears <c>touch</c>, and the loop is done, as when their answer comes in to it. A name alone, or a
    /// message from them about something else, closes nothing.
    /// </summary>
    public IEnumerable<ItemCommand> WroteBack()
    {
        var waiting = picture.Records(RecordKinds.Loop).Where(r => !r.Deleted && r.Direction() == Loops.Theirs
            && r.Status() is LoopStatus.Open or LoopStatus.Merged).ToList();
        if (waiting.Count == 0)
        {
            yield break;
        }
        var held = owners.Held;
        var incoming = picture.Records(RecordKinds.Message).Where(r => !r.Deleted && (string?)r.Structure["way"] == "received")
            .Select(r => (Record: r, At: At(r), Tokens: Strings(r.Structure["answers"]).ToHashSet(StringComparer.Ordinal),
                Ids: ((string?)r.Content?["refs"] ?? "").Split([' ', '\t', '\n', ','], StringSplitOptions.RemoveEmptyEntries)
                    .Select(i => i.Trim().Trim('<', '>').ToLowerInvariant()).ToHashSet(StringComparer.Ordinal)))
            .Where(m => m.Tokens.Count + m.Ids.Count > 0).ToList();
        foreach (var loop in waiting)
        {
            var token = (string?)loop.Structure["message"];
            var id = ((string?)loop.Content?["sourceRef"])?.Trim().Trim('<', '>').ToLowerInvariant();
            var since = DateTimeOffset.TryParse((string?)loop.Structure["since"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var s) ? s : DateTimeOffset.MaxValue;
            var reply = incoming.Where(m => m.Record.Owner != loop.Owner && !(held.Contains(m.Record.Owner) && held.Contains(loop.Owner)) && m.At > since
                    && (token is not null && m.Tokens.Contains(token) || id is { Length: > 0 } && m.Ids.Contains(id)))
                .OrderBy(m => m.At).FirstOrDefault();
            if (reply.Record is { } message)
            {
                yield return new ItemCommand($"touch:{loop.Id}", loop.Id.ToString(), "touch",
                    new JsonObject { ["at"] = reply.At.ToString("o"), ["via"] = message.Owner }, DateTimeOffset.UtcNow.ToString("o"));
            }
        }
    }

    /// <summary>
    /// The same thing twice: one email sent to two of the user's addresses made a loop in two workspaces. When the user closes
    /// one (done or won't do; not Delta's own closures, nor a reply, which <see cref="Answered"/> covers), the open twin gets
    /// the same status. So do the loops of one task in two workspaces (<see cref="LoopGroups"/>).
    /// </summary>
    public IEnumerable<ItemCommand> Twins()
    {
        var held = owners.Held;
        var groups = new Dictionary<string, List<PictureRecord>>(StringComparer.Ordinal);
        foreach (var r in picture.Records(RecordKinds.Loop).Where(r => !r.Deleted && r.Source() is LoopSource.Email or LoopSource.EmailSent))
        {
            foreach (var key in LoopsView.Keys((string?)r.Structure["message"], (string?)r.Content?["sourceRef"]))
            {
                (groups.TryGetValue(key, out var g) ? g : groups[key] = []).Add(r);
            }
        }
        // One task in two workspaces (a loop group): the same.
        var byGid = picture.Records(RecordKinds.Loop).Where(r => !r.Deleted).ToDictionary(r => r.Id.ToString(), StringComparer.Ordinal);
        foreach (var (gid, group) in loopGroups?.Groups() ?? [])
        {
            if (byGid.TryGetValue(gid, out var r))
            {
                (groups.TryGetValue("g:" + group, out var g) ? g : groups["g:" + group] = []).Add(r);
            }
        }
        var done = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in groups.Values.Where(g => g.Count > 1))
        {
            var closed = group.Where(r => r.Status() is LoopStatus.Done or LoopStatus.WontDo && r.ClosedBy() != LoopCloser.Delta)
                .OrderByDescending(r => (string?)r.Structure["resolved"], StringComparer.Ordinal).FirstOrDefault();
            if (closed is null)
            {
                continue;
            }
            foreach (var twin in group.Where(r => r.Owner != closed.Owner && r.Status() == LoopStatus.Open
                && !(held.Contains(r.Owner) && held.Contains(closed.Owner)) && done.Add(r.Id.ToString())))
            {
                yield return new ItemCommand($"twin:{twin.Id}:{closed.Id}", twin.Id.ToString(), "status",
                    new JsonObject { ["status"] = closed.Status().Name(), ["via"] = "twin" }, DateTimeOffset.UtcNow.ToString("o"));
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromMinutes(1), ct);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (Run() is { Count: > 0 } sent)
                {
                    log.LogInformation("Rules across workspaces: {Count} command(s) sent.", sent.Count);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "The rules across workspaces failed this time.");
            }
            await Task.Delay(Every, ct);
        }
    }

    private static DateTimeOffset At(PictureRecord r) =>
        DateTimeOffset.TryParse((string?)r.Structure["at"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : DateTimeOffset.MinValue;

    private static IEnumerable<string> Strings(JsonNode? node) => (node as JsonArray ?? []).Select(n => (string?)n).OfType<string>();
}

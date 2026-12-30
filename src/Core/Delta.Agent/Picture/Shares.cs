using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Workspaces;
using Delta.Workspaces.Spoke;

namespace Delta.Agent.Picture;

/// <summary>A to-do or note to share, by global id, and who does it (a to-do: either, both, or one with their id).</summary>
/// <param name="Without">Who at home shouldn't see it, by id; none: everyone there does.</param>
/// <param name="WithoutUntil">The day they see it too (YYYY-MM-DD); none: not until the user says so.</param>
public sealed record ShareRequest(string Gid, string? Doing = null, string? Doer = null, IReadOnlyList<string>? Without = null, string? WithoutUntil = null);

/// <param name="Now">Where it is now, by global id; null while it's on its way, or when it couldn't be done.</param>
/// <param name="Error">Why not, for the user.</param>
/// <param name="Moving">It's still being moved (a long recording): it goes on by itself.</param>
public sealed record ShareResult(string? Now, string? Error = null, bool Moving = false);

/// <summary>
/// Sharing one to-do or note with the house, and taking it back (docs/architecture/household.md, "Two ways"). What the user
/// made in Delta moves there. A to-do found in something of theirs (an email, a meeting) stays, and the house gets a copy
/// with the task and its days, never what it came from; this keeps the two the same. All of it goes through the user's own
/// Delta, by the workspaces' pages: neither workspace is told of the other. Only what the user picked is shared.
/// </summary>
/// <remarks>
/// A move is made before the original is let go of, and the original only if it still is as it was sent. Stopped anywhere, it
/// carries on (<see cref="PassAsync"/>), and asking twice makes one.
/// </remarks>
public sealed class Shares(DeltaOptions options, ShareStore store, PictureStore picture, WorkspaceHub hub, EngineForward forward,
    WorkspaceCommands commands, SharingView sharing, ILogger<Shares> log) : Job
{
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(5);

    /// <summary>How long the user waits for a move before it goes on without them.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    /// <summary>What a change that came from the other side of a mirror says it came through.</summary>
    public const string Via = "shared";

    private readonly ConcurrentDictionary<string, Task<ShareResult>> _running = new();

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/shares", (ShareStore shares, DeltaOptions options) => Results.Ok(shares.All().Where(s => s.Into == options.House)
            .Select(s => new { s.From, s.To, s.Kind, moving = !s.Done })));
        api.MapGet("/shares/where/{gid}", (string gid, ShareStore shares) => ItemId.TryParse(Uri.UnescapeDataString(gid), out var id)
            ? Results.Ok(new { now = shares.Now(id).ToString() }) : Results.BadRequest(new { error = "Give an item's global id: owner:kind:id." }));
        api.MapPost("/shares", async (ShareRequest request, Shares shares, CancellationToken ct) => Answer(await shares.ShareAsync(request, ct)));
        api.MapDelete("/shares/{gid}", async (string gid, Shares shares, CancellationToken ct) => Answer(await shares.TakeBackAsync(Uri.UnescapeDataString(gid), ct)));
    }

    private static IResult Answer(ShareResult r) => r.Error is not null ? Results.BadRequest(new { error = r.Error }) : Results.Ok(new { now = r.Now, moving = r.Moving });

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PassAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning(ex, "Keeping shared items the same failed; trying again shortly.");
            }
            await Task.Delay(Every, stoppingToken);
        }
    }

    // ---- what the user asks for --------------------------------------------------------------------------------------------

    public async Task<ShareResult> ShareAsync(ShareRequest request, CancellationToken ct)
    {
        if (!ItemId.TryParse(request.Gid, out var id) || id.Kind is not (RecordKinds.Loop or RecordKinds.Note or RecordKinds.Shopping))
        {
            return new ShareResult(null, "Only a to-do, a note or something to buy can be shared this way.");
        }
        id = store.Now(id);
        if (id.Kind == RecordKinds.Shopping ? !MayHide(id.Kind) : !Possible)
        {
            return new ShareResult(null, "There's nobody to share it with yet: the house needs a workspace, and someone else who may change " + (id.Kind == RecordKinds.Shopping ? "what's bought." : "its lists."));
        }
        if (id.Owner == options.House || store.All().Any(s => s.From == id.ToString()))
        {
            return new ShareResult(null, "It's shared already.");
        }
        var record = picture.Get(id);
        if (id.Kind != RecordKinds.Shopping && record is not { Deleted: false })
        {
            return new ShareResult(null, "It isn't there any more.");
        }
        if (record is { Content: null })
        {
            return new ShareResult(null, $"What's in {Others.Name(id.Owner)} stays there: Delta can't read it, so it can't share it.");
        }
        var without = request.Without?.Distinct().ToList() ?? [];
        if (without.Count > 0)
        {
            var others = sharing.Among(options.House, AreaOf(id.Kind));
            if (without.Any(w => others.All(p => p.Id != w)))
            {
                return new ShareResult(null, "That isn't someone it would be shared with.");
            }
            if (others.All(p => without.Contains(p.Id)))
            {
                return new ShareResult(null, "Pick someone to share it with.");
            }
        }
        var doers = With.Where(d => !without.Contains(d.Id)).ToList();
        if (!doers.Shared() && request.Doer is { } doer && doer != options.Person)
        {
            return new ShareResult(null, "Someone who doesn't see it can't do it.");
        }
        var doing = id.Kind == RecordKinds.Loop && doers.Shared() ? Doing.Read(doers, request.Doing ?? LoopDoing.Either.Name(), request.Doer ?? options.Person) : default;
        if (doing.Problem is { } problem)
        {
            return new ShareResult(null, problem);
        }
        return await StartAsync(new StoredShare
        {
            Key = Guid.NewGuid().ToString("N"), From = id.ToString(), Into = options.House, Doing = doing.Is?.Doing.Name(), Doer = doing.Is?.Doer,
            Created = DateTimeOffset.Now, Without = without.Count > 0 ? without : null, WithoutUntil = without.Count > 0 ? Days.Parse(request.WithoutUntil) : null,
        }, ct);
    }

    /// <summary>Takes back what the user shared: what moved comes back to where it was, and a mirror's copy goes.</summary>
    /// <param name="until">The day it's shared again.</param>
    /// <param name="without">Who doesn't see it there now, as the house says it: they don't then either.</param>
    public async Task<ShareResult> TakeBackAsync(string gid, CancellationToken ct, DateOnly? until = null, JsonObject? without = null)
    {
        if (!ItemId.TryParse(gid, out var id) || store.ByMe(store.Now(id)) is not { } share || !ItemId.TryParse(share.From, out var from) || !ItemId.TryParse(share.To, out var to))
        {
            return new ShareResult(null, "Only what you shared yourself can be taken back.");
        }
        if (share.Kind == ShareKind.Moved)
        {
            return store.All().Any(s => s.From == share.To) ? new ShareResult(null, "It's on its way back already.")
                : await StartAsync(Back(to, from.Owner, until, without), ct);
        }
        var again = Back(to, from.Owner, until, without);
        // What was changed there lately comes along first.
        Follow(share, toCopies: false);
        var (status, answer, problem) = await forward.SendAsync(to.Owner, "POST", $"{Page(to)}/let-go", new JsonObject { ["key"] = share.Key }, ct);
        if (problem is not null || status != 200 && !Gone(status, answer))
        {
            return new ShareResult(null, problem ?? (string?)(answer as JsonObject)?["error"] ?? $"The {to.Owner} workspace wouldn't let go of it.");
        }
        store.Remove(share.Key);
        if (until is not null)
        {
            (again.To, again.Done) = (share.From, true);
            store.Save(again);
        }
        await SeenAsync(() => picture.Get(to) is not { Deleted: false }, ct);
        return new ShareResult(share.From);
    }

    /// <summary>The house's item made only the user's, remembering who did it for when it's shared again.</summary>
    private StoredShare Back(ItemId id, string into, DateOnly? until, JsonObject? without)
    {
        var loop = id.Kind == RecordKinds.Loop && picture.Get(id) is { Deleted: false, Content: not null } r ? LoopsView.Shape(r).Loop : null;
        return new StoredShare
        {
            Key = Guid.NewGuid().ToString("N"), From = id.ToString(), Into = into, Created = DateTimeOffset.Now, Until = until,
            Doing = loop?.Doing.Name(), Doer = loop?.Doer,
            Without = (string?)without?["by"] == options.Person ? (without?["from"] as JsonArray)?.Select(p => (string?)p ?? "").ToList() : null,
            WithoutUntil = Days.Parse((string?)without?["until"]),
        };
    }

    /// <summary>Whether something of this kind in the house could be made only the user's: there's someone else who sees it, and the user may change it.</summary>
    public bool MayHide(string kind) => options.HasHouse && kind is RecordKinds.Loop or RecordKinds.Note or RecordKinds.Shopping
        && AreaOf(kind) is var area && sharing.MayChange(options.House, area) && sharing.Among(options.House, area).Count > 0;

    public static string AreaOf(string kind) => kind == RecordKinds.Shopping ? Areas.Shopping : Areas.Lists;

    /// <summary>
    /// Makes something in the house only the user's: what they shared is taken back, what was made there moves to their own
    /// workspace, and nothing of it stays. <c>Found</c>: the house found it itself (in its email), so it can't leave; it's
    /// hidden where it is instead (<see cref="Hiding"/>).
    /// </summary>
    public async Task<(ShareResult Result, bool Found)> HideAsync(ItemId id, DateOnly? until, CancellationToken ct)
    {
        id = store.Now(id);
        if (id.Owner != options.House || !MayHide(id.Kind))
        {
            return (new ShareResult(null, "Only something that's shared at home, and that you may change, can be hidden."), false);
        }
        if (store.All().Any(s => s.From == id.ToString() && !s.Done))
        {
            return (new ShareResult(null, "It's on its way already."), false);
        }
        var (status, whole, problem) = await forward.SendAsync(id.Owner, "GET", $"{Page(id)}/whole", null, ct);
        if (problem is not null || status != 200 || whole is not JsonObject sent)
        {
            return (new ShareResult(null, problem ?? (string?)(whole as JsonObject)?["error"] ?? $"It couldn't be done (HTTP {status})."), false);
        }
        var without = sent["hidden"] as JsonObject;
        if (store.ByMe(id) is not null)
        {
            return (await TakeBackAsync(id.ToString(), ct, until, without), false);
        }
        if ((bool?)sent["found"] == true)
        {
            return (new ShareResult(null), true);
        }
        return (bool?)sent["theirs"] == true ? (new ShareResult(null, "Someone else added it, so it can't be hidden from them."), false)
            : (await StartAsync(Back(id, options.DefaultWorkspace, until, without), ct), false);
    }

    private async Task<ShareResult> StartAsync(StoredShare share, CancellationToken ct)
    {
        var from = ItemId.TryParse(share.From, out var id) ? id.Owner : "";
        foreach (var workspace in new[] { from, share.Into })
        {
            if (!hub.Online(workspace))
            {
                return new ShareResult(null, $"{Others.Name(workspace)} isn't connected right now. Try again when it's back.");
            }
        }
        store.Save(share);
        var run = Run(share);
        return await Task.WhenAny(run, Task.Delay(Patience, ct)) == run ? await run : new ShareResult(null, Moving: true);
    }

    /// <summary>One move at a time for each share, whoever asks; it isn't stopped by the page that asked for it going away.</summary>
    private Task<ShareResult> Run(StoredShare share) => _running.GetOrAdd(share.Key, _ => Task.Run(async () =>
    {
        try
        {
            return await MoveAsync(share, CancellationToken.None);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Moving a shared item stopped; it's carried on with shortly.");
            return new ShareResult(null, Moving: true);
        }
        finally
        {
            _running.TryRemove(share.Key, out var _);
        }
    }));

    /// <summary>
    /// The to-dos and notes <paramref name="said"/> could mean: by global id, or by words in what they say. The user's own that
    /// can be shared, or with <paramref name="shared"/>, the ones they shared.
    /// </summary>
    public List<(ItemId Id, string What)> Find(string said, bool shared)
    {
        var words = said.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var exact = ItemId.TryParse(said.Trim(), out var id) ? store.Now(id).ToString() : null;
        var all = store.All();
        return [.. new[] { RecordKinds.Loop, RecordKinds.Note }.SelectMany(kind => picture.Records(kind))
            .Where(r => !r.Deleted && r.Content is not null && (string?)r.Structure["mergedInto"] is null && (r.Id.Kind == RecordKinds.Note || r.IsOpen()))
            .Where(r => shared ? store.ByMe(r.Id) is not null : r.Owner != options.House && all.All(s => s.From != r.Id.ToString()))
            .Select(r => (r.Id, What: (string?)r.Content![r.Id.Kind == RecordKinds.Loop ? "what" : "title"] ?? ""))
            .Where(r => exact is not null ? r.Id.ToString() == exact : words.Length > 0 && words.All(w => r.What.Contains(w, StringComparison.OrdinalIgnoreCase)))];
    }

    /// <summary>Whether there's anyone to share with now.</summary>
    public bool Possible => options.HasHouse && sharing.Doers().TryGetValue(options.House, out var doers) && doers.Shared() && doers.Any(d => d.Id == options.Person);

    /// <summary>Who else at home would see something of this kind.</summary>
    public IReadOnlyList<HousePerson> Audience(string kind) => sharing.Among(options.House, AreaOf(kind));

    /// <summary>Who may do what's shared, by name, the user among them.</summary>
    public IReadOnlyList<HousePerson> With => sharing.Doers().GetValueOrDefault(options.House) ?? [];

    // ---- moving --------------------------------------------------------------------------------------------------------------

    private static bool Gone(int status, JsonNode? body) => status == 404 && body is JsonObject o && (bool?)o["gone"] == true;

    private static string Page(ItemId id) => $"/api/{(id.Kind switch { RecordKinds.Note => "captures", RecordKinds.Shopping => "shopping", _ => "loops" })}/{id.Local}";

    private async Task<ShareResult> MoveAsync(StoredShare share, CancellationToken ct)
    {
        var from = ItemId.TryParse(share.From, out var parsed) ? parsed : throw new InvalidOperationException("A share without an item.");
        // What the user just did to it is there first, so it goes as they see it.
        await SeenAsync(() => !commands.Pending().Contains(share.From), ct);
        for (var tries = 0; tries < 5; tries++)
        {
            var (status, whole, problem) = await forward.SendAsync(from.Owner, "GET", $"{Page(from)}/whole", null, ct);
            if (Gone(status, whole) && share.To is not null)
            {
                return await FinishedAsync(share, ct);  // let go of just before a stop
            }
            if (problem is not null || status != 200 || whole is not JsonObject sent)
            {
                return Stopped(share, problem, whole, status);
            }
            if ((string?)sent["item"]?["status"] is { } was && from.Kind == RecordKinds.Loop && was != LoopStatus.Open.Name())
            {
                return Stopped(share, null, new JsonObject { ["error"] = "It isn't open any more." }, 409);
            }
            share.Kind = from.Kind == RecordKinds.Loop && share.Into == options.House && (bool?)sent["found"] == true ? ShareKind.Mirror : ShareKind.Moved;

            if (share.Kind == ShareKind.Moved && (bool?)sent["found"] == true)
            {
                return Stopped(share, null, new JsonObject { ["error"] = "Delta found it there, so it stays there." }, 409);
            }

            var made = from.Kind switch
            {
                RecordKinds.Note => await CopyNoteAsync(share, from, sent, ct),
                RecordKinds.Shopping => await forward.SendAsync(share.Into, "POST", "/api/shopping/whole", new JsonObject { ["key"] = share.Key, ["item"] = sent["item"]?.DeepClone(), ["hide"] = Hide(share) }, ct),
                _ => await CopyLoopAsync(share, sent, ct),
            };
            if (made.Problem is not null || made.Status != 200 || made.Body?["id"] is not { } newId)
            {
                return Stopped(share, made.Problem, made.Body, made.Status);
            }
            var to = ItemId.Of(share.Into, from.Kind, (long)newId);
            share.To = to.ToString();
            store.Save(share);
            if (share.Kind == ShareKind.Mirror)
            {
                // Both sides start as what was sent; the user's own record may be a moment behind it.
                var state = MirrorState.Of((JsonObject)sent["item"]!);
                share.SeenFrom = share.SeenTo = JsonSerializer.Serialize(state);
                await SeenAsync(() => picture.Get(from) is { Deleted: false } r && MirrorState.Of(r) == state, ct);
                return await FinishedAsync(share, ct);
            }
            var (let, answer, why) = await forward.SendAsync(from.Owner, "POST", $"{Page(from)}/let-go", new JsonObject
            {
                ["stamp"] = (string?)sent["stamp"], ["forget"] = from.Owner == options.House,  // the others may read what the house logs
            }, ct);
            if (let == 200 || Gone(let, answer))
            {
                return await FinishedAsync(share, ct);
            }
            if (let != 409)
            {
                return Stopped(share, why, answer, let);
            }
            // Changed since it was sent: as it is now goes instead (the same key: still one there).
        }
        return new ShareResult(null, Moving: true);
    }

    /// <summary>Who shouldn't see it in the house, said as it's made there, so it never goes to them.</summary>
    private JsonNode? Hide(StoredShare share) => share.Into == options.House && share.Hide() is { } hide ? JsonSerializer.SerializeToNode(hide, JsonSerializerOptions.Web) : null;

    private Task<(int Status, JsonNode? Body, string? Problem)> CopyLoopAsync(StoredShare share, JsonObject sent, CancellationToken ct)
    {
        var item = (JsonObject)sent["item"]!.DeepClone();
        if (share.Kind == ShareKind.Mirror)
        {
            item["person"] = null;  // whose email it was, or who was in the meeting, stays the user's
        }
        return forward.SendAsync(share.Into, "POST", "/api/loops/whole",
            new JsonObject
            {
                ["key"] = share.Key, ["item"] = item,
                ["doing"] = share.Into == options.House ? share.Doing : null, ["doer"] = share.Into == options.House ? share.Doer : null, ["hide"] = Hide(share),
            }, ct);
    }

    /// <summary>A note goes as a file of its own, in pieces, whatever its length; then what's attached to it; then it's made.</summary>
    private async Task<(int Status, JsonNode? Body, string? Problem)> CopyNoteAsync(StoredShare share, ItemId from, JsonObject sent, CancellationToken ct)
    {
        var text = Encoding.UTF8.GetBytes(sent["item"]!.ToJsonString());
        var note = await UploadAsync(share.Into, (at, _) => Task.FromResult<(byte[]?, long, string?)>(
            (text[(int)at..(int)Math.Min(text.Length, at + EnginePages.MaxChunk)], text.Length, null)), ct);
        if (note.Problem is not null)
        {
            return (0, null, note.Problem);
        }
        string? file = null;
        if ((bool?)sent["file"] == true)
        {
            var copied = await UploadAsync(share.Into, async (at, token) =>
            {
                var part = await forward.PageAsync(from.Owner, new JsonObject
                {
                    ["method"] = "GET", ["path"] = $"{Page(from)}/file", ["query"] = "", ["range"] = $"bytes={at}-{at + EnginePages.MaxChunk - 1}",
                }, token);
                return part.Page?["data"] is { } data ? (Convert.FromBase64String((string)data!), (long)part.Page["length"]!, null)
                    : (null, 0, part.Problem ?? "Its file couldn't be read.");
            }, ct);
            if (copied.Problem is not null)
            {
                return (0, null, copied.Problem);
            }
            file = copied.Id;
        }
        return await forward.SendAsync(share.Into, "POST", "/api/captures/whole", new JsonObject { ["key"] = share.Key, ["note"] = note.Id, ["file"] = file, ["hide"] = Hide(share) }, ct);
    }

    private async Task<(string? Id, string? Problem)> UploadAsync(string workspace, Func<long, CancellationToken, Task<(byte[]? Part, long Length, string? Problem)>> read,
        CancellationToken ct)
    {
        var (status, started, problem) = await forward.SendAsync(workspace, "POST", "/api/captures/uploads", null, ct);
        if ((string?)started?["id"] is not { } id)
        {
            return (null, problem ?? (string?)started?["error"] ?? $"It answered {status}.");
        }
        for (long at = 0, length = 1; at < length;)
        {
            var (part, whole, why) = await read(at, ct);
            if (part is not { Length: > 0 })
            {
                return (null, why ?? "Part of it couldn't be read.");
            }
            var put = await forward.PageAsync(workspace, new JsonObject
            {
                ["method"] = "PUT", ["path"] = $"/api/captures/uploads/{id}", ["query"] = $"?offset={at}", ["data"] = Convert.ToBase64String(part),
                ["contentType"] = "application/octet-stream",
            }, ct);
            if ((int?)put.Page?["status"] != 200)
            {
                return (null, put.Problem ?? "Part of it didn't arrive.");
            }
            (at, length) = (at + part.Length, whole);
        }
        return (id, null);
    }

    /// <summary>
    /// It couldn't go on. Nothing made there yet, or it was refused: that's the end of it, and the user is told. Else it's
    /// tried again: what's there and what's here are never left as two.
    /// </summary>
    private ShareResult Stopped(StoredShare share, string? problem, JsonNode? answer, int status)
    {
        if (share.To is not null)
        {
            log.LogInformation("A shared item isn't settled yet ({Why}); it's carried on with shortly.", problem ?? $"HTTP {status}");
            return new ShareResult(null, Moving: true);
        }
        store.Remove(share.Key);
        return new ShareResult(null, problem ?? (string?)(answer as JsonObject)?["error"] ?? (status == 404 ? "The workspace doesn't know how to do this yet: update it first." : $"It couldn't be done (HTTP {status})."));
    }

    private async Task<ShareResult> FinishedAsync(StoredShare share, CancellationToken ct)
    {
        share.Done = true;
        store.Save(share);
        // The lists show it as it is now, not in both places or in neither.
        var (from, to) = (ItemId.TryParse(share.From, out var f) ? f : default, ItemId.TryParse(share.To, out var t) ? t : default);
        if (share.Into == options.House)
        {
            foreach (var waiting in store.Hidden().Where(h => h.Key == share.From || h.Key == share.To).Select(h => h.Value))
            {
                waiting.Until = null;  // it's shared again, by hand or because its day came
                store.Save(waiting);
            }
        }
        if (from.Kind == RecordKinds.Shopping)
        {
            return new ShareResult(share.To);  // no record of it: the list is read as it is
        }
        await SeenAsync(() => picture.Get(to) is { Deleted: false } && (share.Kind == ShareKind.Mirror || picture.Get(from) is not { Deleted: false }), ct);
        if (share.Kind == ShareKind.Mirror)
        {
            Follow(share);
        }
        return new ShareResult(share.To);
    }

    private static async Task SeenAsync(Func<bool> seen, CancellationToken ct)
    {
        for (var until = DateTimeOffset.UtcNow.AddSeconds(8); !seen() && DateTimeOffset.UtcNow < until;)
        {
            await Task.Delay(150, ct);
        }
    }

    // ---- keeping mirrors the same ----------------------------------------------------------------------------------------------

    /// <summary>One round: moves that were stopped go on, and what changed on one side of a mirror is changed on the other.</summary>
    public async Task PassAsync(CancellationToken ct)
    {
        var all = store.All();
        foreach (var share in all.Where(s => !s.Done && !_running.ContainsKey(s.Key)))
        {
            if (ItemId.TryParse(share.From, out var from) && hub.Online(from.Owner) && hub.Online(share.Into) && store.All().Any(s => s.Key == share.Key && !s.Done))
            {
                _ = Run(share);
            }
        }
        foreach (var share in all.Where(s => s is { Done: true, Kind: ShareKind.Mirror }))
        {
            if (!Follow(share))
            {
                await EndAsync(share, ct);
            }
        }
        foreach (var (now, share) in store.Hidden().Where(h => h.Value.Until <= Days.Today))
        {
            if (_tries.GetValueOrDefault(share.Key) <= DateTimeOffset.UtcNow && ItemId.TryParse(now, out var id))
            {
                _tries[share.Key] = DateTimeOffset.UtcNow.AddMinutes(1);
                await AgainAsync(id, share, ct);
            }
        }
    }

    private readonly ConcurrentDictionary<string, DateTimeOffset> _tries = new();

    /// <summary>Its day has come: it's shared again as it was, unless it's done or gone meanwhile. What can't be done now is tried again.</summary>
    private async Task AgainAsync(ItemId id, StoredShare share, CancellationToken ct)
    {
        if (!hub.Online(id.Owner) || !hub.Online(options.House))
        {
            return;
        }
        var (status, whole, _) = await forward.SendAsync(id.Owner, "GET", $"{Page(id)}/whole", null, ct);
        if (Gone(status, whole) || id.Kind == RecordKinds.Loop && (string?)whole?["item"]?["status"] is { } was && was != LoopStatus.Open.Name())
        {
            share.Until = null;
            store.Save(share);
            return;
        }
        var result = await ShowAsync(id, share, ct, asBefore: true);
        if (result.Error is { } why)
        {
            log.LogInformation("Something hidden until today isn't shared again yet: {Why}", why);
        }
    }

    /// <summary>Shares something that was hidden again, for whoever did it before, if they're still there.</summary>
    /// <param name="asBefore">Only with those who saw it before; else with everyone but <paramref name="without"/>.</param>
    public Task<ShareResult> ShowAsync(ItemId id, StoredShare share, CancellationToken ct, bool asBefore = false, HiddenFrom? without = null)
    {
        var hide = asBefore ? share.Hide() : without;
        if (hide is not null)
        {
            var others = sharing.Among(options.House, AreaOf(id.Kind)).Select(p => p.Id).ToHashSet();
            hide = hide with { From = [.. hide.From!.Where(others.Contains)] };  // who's gone since isn't kept out of anything
        }
        var doers = With.Where(d => hide?.From?.Contains(d.Id) != true).ToList();
        var same = id.Kind == RecordKinds.Loop && doers.Shared() && Doing.Read(doers, share.Doing ?? LoopDoing.Either.Name(), share.Doer).Problem is null;
        return ShareAsync(new ShareRequest(id.ToString(), same ? share.Doing : null, same ? share.Doer : null, hide?.From, hide?.Until), ct);
    }

    /// <summary>
    /// Sends each side what changed on the other; the user's own wins when both did. False: one of them isn't there. While
    /// something is still on its way to either, it waits: the records don't show it yet.
    /// </summary>
    private bool Follow(StoredShare share, bool toCopies = true)
    {
        if (!ItemId.TryParse(share.From, out var fromId) || !ItemId.TryParse(share.To, out var toId)
            || picture.Get(fromId) is not { Deleted: false } from || picture.Get(toId) is not { Deleted: false } to)
        {
            return false;
        }
        var pending = commands.Pending();
        if (pending.Contains(share.From) || pending.Contains(share.To!) || from.Content is null || to.Content is null)
        {
            return true;
        }
        // Found to be the same task as another: it goes on as that one.
        if ((string?)from.Structure["mergedInto"] is { } mine || (string?)to.Structure["mergedInto"] is { })
        {
            (share.From, share.To) = ((string?)from.Structure["mergedInto"] ?? share.From, (string?)to.Structure["mergedInto"] ?? share.To);
            store.Save(share);
            return true;
        }
        var (own, copy) = (MirrorState.Of(from), MirrorState.Of(to, options.Person));
        var seenOwn = Read(share.SeenFrom) ?? own;
        var seenCopy = Read(share.SeenTo) ?? own;
        var toCopy = own.Changes(seenOwn, copy).ToList();  // the user's own stands where both changed
        var toOwn = copy.Changes(seenCopy, own).Where(c => toCopy.All(o => o.Verb != c.Verb)).ToList();
        if (!toCopies)
        {
            toCopy = [];
        }
        foreach (var (verb, args) in toCopy)
        {
            args["via"] = Via;
            commands.SendAsIs(ItemCommand.New(toId, verb, args));
        }
        foreach (var (verb, args) in toOwn)
        {
            args["via"] = Via;
            commands.SendAsIs(ItemCommand.New(fromId, verb, args));
        }
        // What each side becomes, not what it still is: undone before its record came, it would look as if nothing had changed;
        // and one that wasn't taken shows as a difference, which goes back.
        var (a, b) = (JsonSerializer.Serialize(own.With(toOwn)), JsonSerializer.Serialize(copy.With(toCopy)));
        if (a != share.SeenFrom || b != share.SeenTo)
        {
            (share.SeenFrom, share.SeenTo) = (a, b);
            store.Save(share);
        }
        return true;

        static MirrorState? Read(string? json) => json is null ? null : JsonSerializer.Deserialize<MirrorState>(json);
    }

    /// <summary>
    /// One side isn't among what Delta has: only when its workspace says it's gone is the sharing over (it may just not have
    /// sent it, or not be reachable). The user's own gone takes the copy with it; the copy gone leaves the user's own.
    /// </summary>
    private async Task EndAsync(StoredShare share, CancellationToken ct)
    {
        if (!ItemId.TryParse(share.From, out var from) || !ItemId.TryParse(share.To, out var to) || !hub.Online(from.Owner) || !hub.Online(to.Owner))
        {
            return;
        }
        var over = await IsGoneAsync(to, ct);
        if (!over && await IsGoneAsync(from, ct))
        {
            var (status, answer, _) = await forward.SendAsync(to.Owner, "POST", $"{Page(to)}/let-go", new JsonObject { ["key"] = share.Key }, ct);
            over = status == 200 || Gone(status, answer);
        }
        if (over)
        {
            store.Remove(share.Key);
        }
    }

    private async Task<bool> IsGoneAsync(ItemId id, CancellationToken ct)
    {
        var (status, answer, _) = await forward.SendAsync(id.Owner, "GET", $"{Page(id)}/whole", null, ct);
        return Gone(status, answer);
    }
}

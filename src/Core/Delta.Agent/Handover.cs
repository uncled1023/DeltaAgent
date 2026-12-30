using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>A to-do as it goes from one workspace to another: the task and its days, never what it came from.</summary>
public sealed record HandedLoop(string What, string? Person, string Direction, string? Due, string? Deadline, string Status, string? Snoozed, DateTimeOffset Since);

/// <param name="Key">What it's known by here (<see cref="StoredLoop.ShareKey"/>): sent twice, there's still one.</param>
public sealed record HandedLoopRequest(string? Key, HandedLoop? Item, string? Doing = null, string? Doer = null);

/// <param name="Note">The upload with the note (<see cref="StoredCapture"/> as JSON).</param>
/// <param name="File">The upload with its file, when it has one.</param>
public sealed record HandedNoteRequest(string? Key, string? Note, string? File = null);

/// <param name="Stamp">What it was when it was sent: changed since, it isn't let go of.</param>
/// <param name="Key">Or the key a copy was made with.</param>
public sealed record LetGoRequest(string? Stamp = null, string? Key = null);

/// <summary>
/// The workspace's part when the user's Delta moves or copies a to-do or note between workspaces
/// (<see cref="Picture.Shares"/>): it gives one whole, takes one in, and lets go of one. It isn't told where it goes or
/// comes from, and nothing is learned from it: nobody deleted or wrote anything.
/// </summary>
public static class Handover
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/loops/{id:long}/whole", (long id, DeltaOptions options) =>
        {
            using var db = EngineDb.Open(options);
            return db.Loops.AsNoTracking().FirstOrDefault(l => l.Id == id && l.Status != LoopStatus.Deleted && l.Status != LoopStatus.Merged) is { } l
                ? Results.Ok(new { item = Of(l), found = Found(db, l), stamp = Stamp(Of(l)) }) : Gone();
        });

        api.MapPost("/loops/whole", (HandedLoopRequest request, DeltaOptions options, IServiceProvider services) =>
        {
            if (!IsKey(request.Key) || request.Item is not { } item || string.IsNullOrWhiteSpace(item.What)
                || EnumText.Parse<LoopDirection>(item.Direction) is not { } direction || EnumText.Parse<LoopStatus>(item.Status) != LoopStatus.Open)
            {
                return Results.BadRequest(new { error = "That isn't an open to-do." });
            }
            var does = request.Doing is null ? default : Doing.Read(services.GetService<IHouseDoers>()?.Doers() ?? [], request.Doing, request.Doer);
            if (does.Problem is { } problem)
            {
                return Results.BadRequest(new { error = problem });
            }
            using var db = EngineDb.Open(options);
            if (db.Loops.FirstOrDefault(l => l.ShareKey == request.Key) is not { } loop)
            {
                db.Loops.Add(loop = new StoredLoop { What = "", Person = "", ShareKey = request.Key, Source = LoopSource.Manual, ThreadId = "", SubjectNorm = "", Context = "", Account = "" });
            }
            (loop.What, loop.Direction, loop.Status) = (Quarantine.Clip(item.What.Trim(), 400), direction, LoopStatus.Open);
            loop.Person = string.IsNullOrWhiteSpace(item.Person) ? "someone" : Quarantine.Clip(item.Person.Trim(), 80);
            (loop.Due, loop.Deadline) = (Loops.Day(item.Due), Loops.Day(item.Deadline));
            (loop.SnoozedUntil, loop.Created) = (WallTime.Parse(item.Snoozed), item.Since);
            (loop.Doing, loop.Doer) = does.Is is { } who ? (who.Doing, who.Doing == LoopDoing.One ? who.Doer ?? "" : null) : (LoopDoing.Either, null);
            db.SaveChanges();
            Poke(services);
            return Results.Ok(new { id = loop.Id });
        });

        api.MapPost("/loops/{id:long}/let-go", (long id, LetGoRequest request, DeltaOptions options, IServiceProvider services) =>
        {
            using var db = EngineDb.Open(options);
            using var tx = db.Database.BeginTransaction();
            if (db.Loops.FirstOrDefault(l => l.Id == id && l.Status != LoopStatus.Deleted) is not { } loop)
            {
                return Gone();
            }
            if (request.Key is { } key ? loop.ShareKey != key : request.Stamp != Stamp(Of(loop)) || Found(db, loop))
            {
                return Changed();
            }
            db.Loops.Remove(loop);
            db.SaveChanges();
            tx.Commit();
            Poke(services);
            return Results.Ok(new { ok = true });
        });

        api.MapGet("/captures/{id:long}/whole", (long id, Captures captures) => captures.Whole(id) is not { } note ? Gone()
            : note.Status is not (CaptureStatus.Done or CaptureStatus.Failed) ? Results.Json(new { error = "Delta is still reading it. Try again when it's done." }, statusCode: StatusCodes.Status409Conflict)
            : Results.Ok(new { item = JsonSerializer.SerializeToNode(note, Web), file = captures.FilePath(id) is not null, stamp = Stamp(note) }));

        api.MapPost("/captures/whole", (HandedNoteRequest request, Captures captures, IServiceProvider services) =>
        {
            if (!IsKey(request.Key))
            {
                return Results.BadRequest(new { error = "It needs a key." });
            }
            try
            {
                var id = captures.TakeIn(request.Key!, request.Note, request.File);
                Poke(services);
                return Results.Ok(new { id });
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException)
            {
                return Results.BadRequest(new { error = ex is JsonException ? "That isn't a note." : ex.Message });
            }
        });

        api.MapPost("/captures/{id:long}/let-go", (long id, LetGoRequest request, Captures captures, IServiceProvider services) =>
        {
            if (captures.Whole(id) is not { } note)
            {
                return Gone();
            }
            if (request.Stamp != Stamp(note))
            {
                return Changed();
            }
            captures.LetGo(id);
            Poke(services);
            return Results.Ok(new { ok = true });
        });
    }

    private static HandedLoop Of(StoredLoop l) =>
        new(l.What, l.Person, l.Direction.Name(), l.Due.Iso(), l.Deadline.Iso(), l.Status.Name(), l.SnoozedUntil?.ToString(), l.Created);

    /// <summary>Delta found it in something (an email, a meeting), or it was made one with something it found: that stays here, and so does it.</summary>
    private static bool Found(EngineDb db, StoredLoop l) =>
        l.Source != LoopSource.Manual || db.Loops.Any(o => o.MergedInto == l.Id && o.Status == LoopStatus.Merged && o.Source != LoopSource.Manual);

    private static bool IsKey(string? key) => Guid.TryParseExact(key, "N", out _);

    private static string Stamp(object item) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(item, Web))));

    /// <summary>Says so itself (<c>gone</c>): a page this program doesn't have is a 404 too, and isn't an item that's gone.</summary>
    private static IResult Gone() => Results.NotFound(new { error = "It isn't there any more.", gone = true });

    private static IResult Changed() => Results.Json(new { error = "It was changed meanwhile." }, statusCode: StatusCodes.Status409Conflict);

    private static void Poke(IServiceProvider services) => services.GetService<Picture.Publisher>()?.Poke();
}

using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent.Picture;

/// <summary>How one thing of the user's came to be shared (docs/architecture/household.md, "Two ways").</summary>
[JsonConverter(typeof(CamelCaseEnum<ShareKind>))]
public enum ShareKind
{
    /// <summary>It lives in the other workspace now; its old id leads there.</summary>
    Moved,

    /// <summary>It stays where it is, and the house has a copy that follows it, without what it came from.</summary>
    Mirror,
}

/// <summary>
/// One to-do or note the user shared with the house (or took back), kept by their own Delta: neither workspace knows of the
/// other. It outlives the item, so an old link or a change made offline still finds where it went.
/// </summary>
[Index(nameof(From))]
[Index(nameof(To))]
public sealed class StoredShare
{
    /// <summary>What the copy is known by where it's made, so asking twice makes one.</summary>
    [Key]
    public string Key { get; set; } = "";

    public ShareKind Kind { get; set; }

    /// <summary>The user's own, by global id.</summary>
    public string From { get; set; } = "";

    /// <summary>The workspace it goes to.</summary>
    public string Into { get; set; } = "";

    /// <summary>What it is there; null until it's made.</summary>
    public string? To { get; set; }

    /// <summary>Everything is where it belongs; until then it's being moved, and carried on with after a stop.</summary>
    public bool Done { get; set; }

    /// <summary>Who does it there (<see cref="LoopDoing"/>), as the user picked.</summary>
    public string? Doing { get; set; }

    public string? Doer { get; set; }

    /// <summary>A mirror's two sides as they last were (<see cref="MirrorState"/>): what differs from this was changed there.</summary>
    public string? SeenFrom { get; set; }

    public string? SeenTo { get; set; }

    public DateTimeOffset Created { get; set; }

    /// <summary>
    /// For something the user hid from the others at home by making it only theirs: the day it's shared again, with
    /// <see cref="Doing"/> as it was. Null: when they share it themselves.
    /// </summary>
    public DateOnly? Until { get; set; }

    /// <summary>Who at home shouldn't see it there, by id; null: it's for everyone. Something made only the user's keeps who that was, for when it's shared again.</summary>
    public List<string>? Without { get; set; }

    /// <summary>The day they see it too; null: not until the user says so.</summary>
    public DateOnly? WithoutUntil { get; set; }

    /// <summary>The same as the house takes it, as of today; null: nobody.</summary>
    public HiddenFrom? Hide() => Without is { Count: > 0 } && !(WithoutUntil <= Days.Today) ? new HiddenFrom(Without, WithoutUntil.Iso()) : null;
}

/// <summary>What the user shared, one thing at a time. In a workspace's process there's none: this is their Delta's.</summary>
public sealed class ShareStore(DeltaOptions options)
{
    private DeltaDb Db() => DeltaDb.Open(options);

    public List<StoredShare> All()
    {
        if (options.Engine)
        {
            return [];
        }
        using var db = Db();
        return [.. db.Shares.AsNoTracking()];
    }

    public void Save(StoredShare share)
    {
        using var db = Db();
        db.Update(share).State = db.Shares.Any(s => s.Key == share.Key) ? EntityState.Modified : EntityState.Added;
        db.SaveChanges();
    }

    public void Remove(string key)
    {
        using var db = Db();
        db.Shares.Where(s => s.Key == key).ExecuteDelete();
    }

    /// <summary>Where an item is now: itself, unless it was moved (and moved back...).</summary>
    public ItemId Now(ItemId id)
    {
        var moved = All().Where(s => s is { Kind: ShareKind.Moved, Done: true, To: not null }).DistinctBy(s => s.From).ToDictionary(s => s.From, s => s.To!, StringComparer.Ordinal);
        for (var hops = 0; hops < 50 && moved.TryGetValue(id.ToString(), out var to) && ItemId.TryParse(to, out var next); hops++)
        {
            id = next;
        }
        return id;
    }

    /// <summary>What's to be shared again on a day: the share that says so, by where the item is now.</summary>
    public Dictionary<string, StoredShare> Hidden() => All().Where(s => s is { Done: true, To: not null, Until: not null })
        .Select(s => (Now: ItemId.TryParse(s.To, out var to) ? Now(to).ToString() : "", Share: s)).DistinctBy(s => s.Now).ToDictionary(s => s.Now, s => s.Share, StringComparer.Ordinal);

    /// <summary>The house's copies of the user's own to-dos: which one each is a copy of.</summary>
    public Dictionary<string, string> Copies() => All().Where(s => s is { Kind: ShareKind.Mirror, Done: true, To: not null })
        .DistinctBy(s => s.To).ToDictionary(s => s.To!, s => s.From, StringComparer.Ordinal);

    /// <summary>The share that put this in the house, when the user is the one who did.</summary>
    public StoredShare? ByMe(ItemId id) => All().FirstOrDefault(s => s.Done && s.To == id.ToString() && s.Into == options.House && id.Owner == options.House);

    /// <summary>
    /// What the user did to an item, as commands for where it is. One for something moved goes to where it went. A mirror's
    /// copy is what the user sees and acts on; what isn't the others' to know (who it's for, why it isn't the user's) goes
    /// only to their own, and deleting it deletes both.
    /// </summary>
    public IReadOnlyList<ItemCommand> Route(ItemCommand command)
    {
        if (!ItemId.TryParse(command.Target, out var target) || target.Kind is not (RecordKinds.Loop or RecordKinds.Note))
        {
            return [command];
        }
        var now = Now(target);
        command = command with { Target = now.ToString() };
        if (ByMe(now) is not { Kind: ShareKind.Mirror } mirror)
        {
            return [command];
        }
        var own = command with { Id = command.Id + "-own", Target = mirror.From };
        switch (command.Verb)
        {
            case "edit":
                var others = (JsonObject)command.Args.DeepClone();
                others.Remove("person");
                return others.ContainsKey("what") || others.ContainsKey("direction") ? [own, command with { Args = others }] : [own];
            case "delete":
                return [own, command];
            case "status" when Corrections.Parse((string?)command.Args["status"], null)?.Status == LoopStatus.NotMine:
                return [own, command with { Args = new JsonObject { ["status"] = LoopStatus.WontDo.Name() } }];
            case "separate" or "touch" or "recheck":
                return [own];
            default:
                return [command];
        }
    }
}

/// <summary>What a mirror's two sides keep the same.</summary>
public sealed record MirrorState(string What, string? Due, string? Deadline, string Status)
{
    /// <param name="me">For the shared copy: the user, whose own part done is done as far as their own to-do goes.</param>
    public static MirrorState Of(PictureRecord r, string? me = null)
    {
        var loop = LoopsView.Shape(r).Loop;
        var status = loop.Status == LoopStatus.Open && me is not null && loop.Doing == LoopDoing.Both && loop.Did.Contains(me) ? LoopStatus.Done
            : loop.Status is LoopStatus.Open or LoopStatus.Done ? loop.Status : LoopStatus.WontDo;
        return new MirrorState(loop.What, loop.Due.Iso(), loop.Deadline.Iso(), status.Name());
    }

    /// <summary>As it was sent (<see cref="HandedLoop"/>).</summary>
    public static MirrorState Of(JsonObject sent) => new((string?)sent["what"] ?? "", (string?)sent["due"], (string?)sent["deadline"], (string?)sent["status"] ?? "");

    /// <summary>This, once <paramref name="changes"/> are made to it.</summary>
    public MirrorState With(IEnumerable<(string Verb, JsonObject Args)> changes) => changes.Aggregate(this, (s, c) => c.Verb switch
    {
        "edit" => s with { What = (string)c.Args["what"]! },
        "due" => s with { Due = (string?)c.Args["due"] },
        "deadline" => s with { Deadline = (string?)c.Args["deadline"] },
        _ => s with { Status = (string)c.Args["status"]! },
    });

    /// <summary>What to change on the other side: what changed here since <paramref name="before"/>, unless it's so there already.</summary>
    public IEnumerable<(string Verb, JsonObject Args)> Changes(MirrorState before, MirrorState there)
    {
        if (What != before.What && What != there.What)
        {
            yield return ("edit", new JsonObject { ["what"] = What });
        }
        if (Due != before.Due && Due != there.Due)
        {
            yield return ("due", new JsonObject { ["due"] = Due });
        }
        if (Deadline != before.Deadline && Deadline != there.Deadline)
        {
            yield return ("deadline", new JsonObject { ["deadline"] = Deadline });
        }
        if (Status != before.Status && Status != there.Status)
        {
            yield return ("status", new JsonObject { ["status"] = Status });
        }
    }
}

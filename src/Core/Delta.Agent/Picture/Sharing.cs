using System.Text.Json.Nodes;
using Delta.Agent.Compartments;
using Delta.Workspaces;
using Delta.Workspaces.Spoke;

namespace Delta.Agent.Picture;

/// <summary>
/// Who a shared workspace is shared with (docs/architecture/household.md, "Everything shared shows who it's shared with"): a
/// record for each area someone besides its owner may see, named by the area. A member gets only the areas that are theirs.
/// Someone it isn't connected to yet isn't named: nothing reaches them. Registered only in a workspace's process.
/// </summary>
public sealed class SharingProjector(WorkspaceInstance instance, Owners owners, RecordShape shape) : IProjector
{
    public string Kind => RecordKinds.Sharing;

    public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct)
    {
        var settings = instance.Settings;
        var members = settings.Open ? instance.Config.Members.Select(m => (m.Id, m.Name, Access: settings.AccessOf(m.Id)))
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList() : [];  // the same order everywhere, whoever connected first
        var list = new List<PictureRecord>();
        foreach (var area in Areas.All)
        {
            var with = members.Where(m => m.Access.May(area)).ToList();
            if (with.Count == 0)
            {
                continue;
            }
            JsonArray people = [Person("", instance.Config.You?.Name ?? "", change: true), .. with.Select(m => Person(m.Id, m.Name, m.Access.May(area, change: true)))];
            list.Add(shape.Make(ItemId.Of(owners.Self, Kind, area), [], new JsonObject { ["people"] = people }));
        }
        return Task.FromResult<IReadOnlyList<PictureRecord>?>(list);
    }

    private static JsonObject Person(string id, string name, bool change) =>
        new() { ["id"] = id, ["name"] = name == Delta.Agent.You.Unnamed ? "" : name, ["change"] = change };
}

/// <summary>Who else sees what's in a workspace, as it last said: Delta's side of <see cref="SharingProjector"/>.</summary>
public sealed class SharingView(DeltaOptions options, PictureStore picture, Owners owners)
{
    /// <summary>For each shared workspace, the others by area ("household": "lists": ["Robin"]). Never the user themself.</summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>> All() => picture.RecordsFromOthers(RecordKinds.Sharing, owners.Self)
        .Where(r => !r.Deleted).GroupBy(r => r.Owner, StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => (IReadOnlyDictionary<string, IReadOnlyList<string>>)g
            .Select(r => (r.Id.Local, Names: People(r).Where(p => p.Id != options.Person && p.Name.Length > 0).Select(p => p.Name).ToList()))
            .Where(a => a.Names.Count > 0).ToDictionary(a => a.Local, a => (IReadOnlyList<string>)a.Names, StringComparer.Ordinal), StringComparer.Ordinal);

    /// <summary>The same by id and name, for what's said of one item: an item can be hidden from some of them.</summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyList<HousePerson>>> People() => All().ToDictionary(w => w.Key,
        w => (IReadOnlyDictionary<string, IReadOnlyList<HousePerson>>)w.Value.Keys.ToDictionary(a => a, a => (IReadOnlyList<HousePerson>)Among(w.Key, a)));

    /// <summary>Who else sees an area of a shared workspace, by id and name.</summary>
    public List<HousePerson> Among(string workspace, string area) => picture.Get(ItemId.Of(workspace, RecordKinds.Sharing, area)) is { Deleted: false } r
        ? [.. People(r).Where(p => p.Id != options.Person).Select(p => new HousePerson(p.Id, p.Name))] : [];

    /// <summary>Who may do a shared workspace's to-dos, by its name; the user among them, by <see cref="DeltaOptions.Person"/>.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<HousePerson>> Doers() => picture.RecordsFromOthers(RecordKinds.Sharing, owners.Self)
        .Where(r => !r.Deleted && r.Id.Local == Areas.Lists).ToDictionary(r => r.Owner,
            r => (IReadOnlyList<HousePerson>)[.. People(r).Where(p => p.Change).Select(p => new HousePerson(p.Id, p.Name))], StringComparer.Ordinal);

    /// <summary>Whether the user may change what's in an area: always, unless it's shared with them to see.</summary>
    public bool MayChange(string workspace, string area) =>
        picture.Get(ItemId.Of(workspace, RecordKinds.Sharing, area)) is not { Deleted: false } r
        || People(r).FirstOrDefault(p => p.Id == options.Person) is not { Id: not null } me || me.Change;

    private static IEnumerable<(string Id, string Name, bool Change)> People(PictureRecord r) =>
        (r.Content?["people"] as JsonArray ?? []).OfType<JsonObject>().Select(p => ((string?)p["id"] ?? "", (string?)p["name"] ?? "", (bool?)p["change"] ?? false));
}

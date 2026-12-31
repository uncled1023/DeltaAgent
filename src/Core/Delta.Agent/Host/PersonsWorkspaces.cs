using Delta.Door;
using Delta.Installing;

namespace Delta.Host;

/// <summary>
/// The workspaces of one person on somebody else's server, as their own devices see them: only theirs, by the names they gave
/// them (docs/architecture/household.md, "A workspace of your own on their server").
/// </summary>
public sealed class PersonsWorkspaces(IHostActions actions, PeopleHost people, DoorPerson person) : IHostActions
{
    private string On(string name) => WorkspaceServices.On(person.Id, name);

    public IReadOnlyList<HostedWorkspace> List() =>
        [.. actions.List().Select(w => (WorkspaceServices.Split(w.Name), w.State)).Where(w => w.Item1.Person == person.Id).Select(w => new HostedWorkspace(w.Item1.Name, w.State))];

    /// <param name="hub">What their Delta says its address is. Not used: Host gave it the one it has.</param>
    public Task CreateAsync(string name, string hub, string code, CancellationToken ct)
    {
        people.ShareWorkspace(person.Id, WorkspaceServices.Prefix + On(name));
        return actions.CreateAsync(On(name), person.Url, code, ct);
    }

    public Task StartAsync(string name, CancellationToken ct) => actions.StartAsync(On(name), ct);

    public Task StopAsync(string name, CancellationToken ct) => actions.StopAsync(On(name), ct);

    public Task UpdateAsync(CancellationToken ct) => throw new InvalidOperationException("Whoever runs this server updates it.");

    public Task RemoveAsync(string name, CancellationToken ct) => actions.RemoveAsync(On(name), ct);
}

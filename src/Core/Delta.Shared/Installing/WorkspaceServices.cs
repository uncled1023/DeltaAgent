namespace Delta.Installing;

/// <summary>
/// What a workspace on the server is called there. Whoever runs the install has theirs under its own name (<c>personal</c>);
/// another person's says whose it is first (<c>robin.personal</c>), so two people can each have a Personal. Neither a person's
/// id nor a workspace's name can have a dot. It's the end of its service's name, and its folder's name in <c>workspaces</c>.
/// </summary>
public static class WorkspaceServices
{
    public const string Prefix = "DeltaWorkspace-";

    public static string On(string? person, string name) => person is { Length: > 0 } ? $"{person}.{name}" : name;

    /// <summary>Whose it is ("" for whoever runs the install), and its own name.</summary>
    public static (string Person, string Name) Split(string onServer)
    {
        var dot = onServer.IndexOf('.');
        return dot < 0 ? ("", onServer) : (onServer[..dot], onServer[(dot + 1)..]);
    }

    /// <summary>What its service runs, after the program.</summary>
    public static string Arguments(string onServer) =>
        Split(onServer) is { Person.Length: > 0 } theirs ? $"workspace --name {theirs.Name} --of {theirs.Person}" : $"workspace --name {onServer}";
}

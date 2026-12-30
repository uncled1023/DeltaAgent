namespace Delta.Agent;

/// <summary>
/// Which of the two default workspaces something is for when nothing says which (docs/architecture/household.md): the house's
/// (<see cref="DeltaOptions.House"/>), where Home Assistant and the shopping list are, which others may see; or the user's own
/// (<see cref="DeltaOptions.DefaultWorkspace"/>). Only what's listed here is the house's: anything else is kept private, and
/// never goes to the house for want of somewhere better. Until a house is chosen the two are one workspace.
/// </summary>
public static class WhereThingsGo
{
    private static readonly HashSet<string> ShoppingTools = new(StringComparer.Ordinal) { "shoppingList", "addShopping", "gotShopping", "removeShopping" };

    private static readonly string[] HousePages = ["/api/shopping", "/api/house-facts"];

    /// <summary>The names the shopping list goes by among to-do lists.</summary>
    public static bool IsShopping(string? list) => list?.Trim().ToLowerInvariant() is "shopping" or "grocery" or "groceries";

    /// <summary>Whether a chat tool works on the house's devices.</summary>
    public static bool IsHomeTool(string tool) => tool == "homeControl" || HomeTools.IsHaName(tool);

    /// <summary>The workspace a chat tool works in, by its name and the list it's given.</summary>
    public static string ForTool(DeltaOptions options, string tool, string? list = null) =>
        IsHomeTool(tool) || ShoppingTools.Contains(tool) || tool == DeltaTools.HouseMemory || tool is "addTodo" or "completeTodo" && IsShopping(list) ? options.House : options.DefaultWorkspace;

    /// <summary>The workspace one of the engine's pages is read in.</summary>
    public static string ForPage(DeltaOptions options, string? path) =>
        path is not null && HousePages.Any(p => path.Equals(p, StringComparison.OrdinalIgnoreCase) || path.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase))
            ? options.House : options.DefaultWorkspace;

    /// <summary>The workspace a device's offline change goes to (<see cref="Sync.EngineKinds"/>).</summary>
    public static string ForChange(DeltaOptions options, string kind, string? list) =>
        kind.StartsWith("shopping.", StringComparison.Ordinal) || kind == "todo.add" && IsShopping(list) ? options.House : options.DefaultWorkspace;

    /// <summary>Workspaces in the order their answers are joined: the user's own, the house's, then the others by name.</summary>
    public static int Order(DeltaOptions options, string workspace) => workspace == options.DefaultWorkspace ? 0 : workspace == options.House ? 1 : 2;

    /// <summary>
    /// What a workspace's list is called beside the others': its own name, or with its workspace's when that's
    /// <paramref name="taken"/>. "shopping" is always the house's, even while the house can't be reached.
    /// </summary>
    public static string ListName(DeltaOptions options, string workspace, string list, Func<string, bool> taken) =>
        taken(list) || IsShopping(list) && workspace != options.House && options.HasHouse ? $"{list} ({workspace})" : list;
}

namespace Delta.Agent;

/// <summary>
/// What each chat tool does to the user's data, in one place: it only reads, it drafts something for the user to send, or it
/// acts (writes, sends, changes the house or the phone). A workspace's "what it may do" setting (read, draft, act) decides
/// which of its tools Delta may run there and which its own agent may use, and Delta reads every Open workspace with a tool
/// that only reads but acts in one workspace at a time. A tool that isn't listed acts: a new tool is never run somewhere it
/// may only read by mistake.
/// </summary>
public static class ToolAccess
{
    public const string Read = "read";
    public const string Draft = "draft";
    public const string Act = "act";

    /// <summary>The levels from least to most, as a workspace's settings name them.</summary>
    public static readonly string[] Levels = [Read, Draft, Act];

    /// <summary>
    /// Tools that only read: they look things up and change nothing the user keeps. (A specialist's answer and Monarch's
    /// tool read too: the desk reads its area, and only Monarch's Get and List calls are made.) The house's own tools that
    /// read are Home Assistant's, named by <see cref="HomeTools.ReadsOnly"/>.
    /// </summary>
    public static readonly IReadOnlySet<string> Reads = new HashSet<string>(StringComparer.Ordinal)
    {
        // Notes, calendars and lists.
        "searchNotes", "recentNotes", "readNote", "getCalendarEvents", "theirCalendar", "freeEvenings", "getTodos", "shoppingList",
        // Packages and money.
        "packages", "spending", "finances", "cashPlan", "cardPayoff", "moneyHistory", "monarch", "askSpecialist",
        // People, mail and texts, loops and trips.
        "aboutPerson", "findPerson", "upcomingBirthdays", "emailsNeedingReply", "recentEmails", "searchEmails", "recentTexts",
        "openLoops", "trips", "travelTime",
        // Delta's own memory and what it keeps an eye on.
        "mySuggestions", "placeReminders", "myWatches", "myPatterns", "searchMemory", "listPlaybooks", "myGoals", "healthSummary",
        // The workspaces, read through Delta.
        "searchWorkspaces", "workspaceItem", "workspaceTools",
    };

    /// <summary>Tools that make a draft for the user to send themselves: Delta never sends it.</summary>
    public static readonly IReadOnlySet<string> Drafts = new HashSet<string>(StringComparer.Ordinal) { "draftReply", "saveGmailDraft" };

    /// <summary>What <paramref name="tool"/> does: <see cref="Read"/>, <see cref="Draft"/> or <see cref="Act"/>.</summary>
    public static string Level(string tool) =>
        Reads.Contains(tool) || HomeTools.ReadsOnly(tool) ? Read
        : Drafts.Contains(tool) ? Draft
        : Act;

    /// <summary>Whether <paramref name="tool"/> only reads.</summary>
    public static bool OnlyReads(string tool) => Level(tool) == Read;

    /// <summary>
    /// Whether a workspace whose "what it may do" is <paramref name="actions"/> may run <paramref name="tool"/>: read is every
    /// tool that only reads; draft is those and the drafting tools; act is every tool. An unknown level is read.
    /// </summary>
    public static bool Allowed(string actions, string tool) =>
        Array.IndexOf(Levels, Level(tool)) <= Math.Max(0, Array.IndexOf(Levels, actions));
}

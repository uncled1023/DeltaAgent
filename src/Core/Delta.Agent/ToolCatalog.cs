using System.Text.Json;
using Anthropic.Models.Messages;

namespace Delta.Agent;

/// <summary>
/// Which of Delta's chat tools the model sees up front, so a turn doesn't carry every tool's definition (about 5,500 tokens
/// for 43 tools) when it uses one or two.
/// <list type="bullet">
/// <item><b>On Claude</b>, tool search: the core tools (<see cref="Core"/>, the everyday ones) load up front, and so do the groups
/// the request's words call for and the tools the open topic already used (as locally: the model may not think to search, and
/// then answers from memory instead of live data). The rest are deferred; the model finds one by searching
/// (<c>tool_search_tool_bm25</c>) and the API loads its definition then. The list is the same for the same request and topic,
/// so the cache holds through a conversation.</item>
/// <item><b>On the local model</b>, which can't search: the core tools, the groups whose words the request (or the turn before)
/// uses, and every tool already used in the open topic.</item>
/// </list>
/// A tool in no group counts as core, so a new tool is never hidden by mistake.
/// </summary>
public static class ToolCatalog
{
    /// <summary>Loaded up front: what most requests (and every watch command) need.</summary>
    public static readonly HashSet<string> Core =
        ["setAlarm", "setTimer", "setReminder", "getCalendarEvents", "addTodo", "openLoops", "trackLoop", "closeLoop", "addShopping", "gotShopping", "homeControl", "searchMemory",
         // The house through Home Assistant's tools (HomeTools), when they're loaded: what most home commands need.
         "homeGetLiveContext", "homeTurnOn", "homeTurnOff", "homeLightSet", "homeThermostatSet", "homeThermostatPreset", "homeThermostatStatus"];

    /// <summary>The groups, each with what it covers (said in the system prompt) and the words that call for it (local model).</summary>
    public static readonly (string Name, string Covers, string[] Tools, string[] Words)[] Groups =
    [
        ("phone", "the phone: alarms, timers, reminders, settings like do not disturb",
            ["setAlarm", "setTimer", "setReminder", "phoneSetting"],
            ["alarm", "timer", "remind", "wake", "disturb", "dnd", "volume", "flashlight", "wifi", "bluetooth", "setting", "silent", "ringer"]),
        ("calendar", "calendars: yours, shared ones (a partner's, a group's), free evenings, adding, updating, deleting and blocking events",
            ["getCalendarEvents", "createCalendarEvent", "updateCalendarEvent", "deleteCalendarEvent", "blockTime", "theirCalendar", "freeEvenings", DeltaTools.TheirCalendarTool],
            ["calendar", "schedule", "meeting", "appointment", "event", "free", "busy", "evening", "plans", "council", "block time", "reschedule", "cancel event"]),
        ("lists", "the plain lists in Home Assistant (notes, reminders), not the to-dos: adding, reading, checking items off", ["addTodo", "getTodos", "completeTodo"],
            ["list", "todo", "to-do", "to do", "note", "reminders list", "check off", "done", "finished"]),
        ("shopping", "the shopping list: adding, what's on it by store, what's usually bought by now, checking things off",
            ["addShopping", "shoppingList", "gotShopping", "removeShopping"],
            ["shopping", "grocer", "buy", "pick up", "picked up", "got them", "got it", "got the", "bought", "need more", "out of", "ran out",
             "running low", "on the list", "off the list", "costco", "target", "store"]),
        ("places", "location reminders: when you're at a kind of store or a particular one, or when you get home", ["remindAtPlace", "placeReminders"],
            ["near", "when i'm at", "when we're at", "when i get to", "next time i'm at", "next time we're at", "store", "grocer", "pharmacy",
             "target", "costco", "walmart", "home depot", "lowe's", "location", "when i'm out", "get home", "gets home", "get back home",
             "when i'm home", "when we're home", "arrive home", "back home"]),
        ("memory", "memory: facts, rules for how you work, suggestions, habits, and your details (names, email and postal addresses, post office)",
            ["remember", DeltaTools.HouseMemory, "rememberRule", "searchMemory", "mySuggestions", "answerSuggestions", "myPatterns", "yourDetails", "proposeDetail"],
            ["remember", "rule", "from now on", "always", "never", "suggest", "pattern", "habit", "forgot", "usually", "address", "po box",
             "post office", "nickname", "go by", "call me", "my name", "email address", "time zone", "zip"]),
        ("people", "people: what you know about someone, birthdays, sharing someone in the contacts at home, reminders for when you talk, drafting replies and saving Gmail drafts",
            ["aboutPerson", "noteAboutPerson", "answerPersonFacts", "findPerson", "upcomingBirthdays", DeltaTools.SharePersonTool, "remindWhenTalking", "draftReply", "saveGmailDraft"],
            ["birthday", "who is", "who's", "know about", "contact", "talk to", "next time", "reply", "draft", "respond"]),
        ("messages", "email and texts", ["emailsNeedingReply", "recentEmails", "searchEmails", "recentTexts"],
            ["email", "mail", "inbox", "text", "message", "sms", "wrote", "sent"]),
        ("money", "money: accounts, spending and subscriptions, the cash plan, how long the cards take to pay off, card rates and promotions, Monarch",
            ["spending", "finances", "cashPlan", "cardPayoff", "cardTerms", "monarch", "moneyHistory"],
            ["money", "spend", "subscription", "bill", "card", "budget", "balance", "pay", "account", "apr", "cash", "bank", "afford", "monarch", "debt", "promotion", "interest",
             "credit", " cc", "checking", "income", "earn", "raise", "spent", "savings", "loan", "mortgage", "income", "salary", "net worth", "dollar", "$"]),
        ("packages", "packages and deliveries, and sharing them with someone at home", ["packages", "pickedUp", DeltaTools.ShareDeliveryTool],
            ["package", "order", "deliver", "shipping", "shipment", "chewy", "amazon", "ups", "fedex", "usps", "tracking", "po box", "picked up"]),
        ("trips", "trips, flights and reservations, and sharing one with someone at home", ["trips", DeltaTools.ShareTripTool],
            ["trip", "flight", "fly", "hotel", "travel", "airport", "vacation", "reservation", "itinerary", "booking"]),
        ("travel", "travel times with live traffic: how long or far somewhere is, when to leave, the way there", ["travelTime"],
            ["how long", "how far", "drive", "driving", "traffic", "directions", "commute", "leave", "get to", "get there", "get home", " eta", "route", "miles", "walk to",
             "far away", "the way to", "transit", "bus ", "train", "airport", "on time", "head out", "travel"]),
        ("notes", "what the user saved to keep: meeting transcripts and notes, recorded conversations, voice notes, documents and photos (saving, searching, reading)",
            ["saveNote", "searchNotes", "recentNotes", "readNote"],
            ["meeting", "transcript", "minutes", "recording", "recorded", "conversation", "said", "say about", "decided", "decision", "agreed",
             "take a note", "note that", "jot", "write down", "write that down", "save this", "save that", "keep this", "keep that", "saved",
             "document", "receipt", "letter", "whiteboard", "photo", "picture", "what did", "code is"]),
        ("loops", "to-dos (what the user has to do and is waiting on), promises and standing watches (\"keep an eye out\", \"let me know when\")",
            ["openLoops", "trackLoop", "closeLoop", "whoDoesLoop", DeltaTools.ShareTool, DeltaTools.HideTool, "watchFor", "myWatches", "stopWatch"],
            ["loop", "todo", "to-do", "to do", "task", "done", "finished", "waiting", "follow up", "owe", "promise", "keep an eye", "let me know", "tell me if", "tell me when", "watch for", "watches", "share", "sharing"]),
        // Also every one of Home Assistant's tools (named home_..., see HomeTools), whatever HA has.
        ("home", "the house: lights, plugs, thermostat, TVs and media, locks, sensors, whether guests are over", ["homeControl", "guestsOver"],
            ["guest", "visitor", "company", "light", "lamp", "bright", "dim", "color", "lock", "door", "thermostat", "garage", "temperature", "turn on", "turn off",
             "switch on", "switch off", "heat", "cool", "a/c", "air conditioning", "degrees", "warmer", "colder", "fan", "house", "plug", "tv",
             "volume", "pause", "resume", "mute", "christmas", "patio", "porch", "outside", "room"]),
        // Also each linked workspace's own name (Wanted's workspaces): which there are is the hub's to say, not the code's.
        ("workspaces", "the user's workspaces: siloed agents with their own data, asked for cleaned answers",
            ["askWorkspace", "workspaceTools", "workspaceTool", "searchWorkspaces", "workspaceItem"],
            ["work", "job", "office", "coworker", "colleague", "boss", "manager", "team", "slack", "linear", "zendesk", "zoom", "standup",
             "sprint", "ticket", "customer", "workspace"]),
        ("specialists", "what Delta noticed (handled, wrong, a note on one), specialists for deep questions (the finance desk, the travel desk), and corrections to what they said",
            ["noticed", "askSpecialist", "correctSpecialist"],
            ["notice", "noticed", "insight", "dismiss", "smartest", "best way", "should i", "plan my", "afford", "strategy", "where is our money", "actually", "that's wrong", "correction",
             "not right", "they have", "already", "skip the", "ignore"]),
        ("playbooks", "automated playbooks: event-driven or scheduled multi-step routines (creating, listing, updating, deleting)",
            ["createPlaybook", "listPlaybooks", "updatePlaybook", "deletePlaybook"],
            ["playbook", "playbooks", "automation", "automate", "routine", "whenever", "automatically", "if nobody", "when my flight"]),
        ("goals", "long-running goals, missions, milestones, and linked items across workspaces; sharing a goal at home, and the goals others at home share",
            ["createGoal", "updateGoal", "myGoals", "linkToGoal", DeltaTools.ShareGoalTool, DeltaTools.TheirGoalTool],
            ["goal", "goals", "mission", "milestone", "objective", "priority", "priorities", "progress"]),
        ("health", "personal health, sleep, recovery, Body Battery, HRV, steps, and recent workouts",
            ["healthSummary"],
            ["sleep", "slept", "recovery", "recovered", "body battery", "hrv", "resting heart", "workout", "workouts", "steps", "stress", "garmin", "health"]),
    ];

    private static readonly Dictionary<string, string[]> GroupsOf = Groups.SelectMany(g => g.Tools.Select(t => (t, g.Name)))
        .GroupBy(x => x.t).ToDictionary(g => g.Key, g => g.Select(x => x.Name).ToArray());

    /// <summary>The groups a tool is in: its listed groups, or "home" for one of Home Assistant's (home_...).</summary>
    public static string[] GroupOf(string tool) =>
        GroupsOf.TryGetValue(tool, out var groups) ? groups : HomeTools.IsHaName(tool) ? ["home"] : [];

    /// <summary>Whether a tool loads up front: core, or in no group at all.</summary>
    public static bool UpFront(string tool) => Core.Contains(tool) || GroupOf(tool).Length == 0;

    /// <summary>
    /// For Claude: every tool and the search tool; deferred unless core, in a group the request's words call for, already
    /// used in the open topic, or preloaded via <paramref name="extraTools"/> (<see cref="ToolVocabulary"/>).
    /// </summary>
    /// <param name="workspaces">The linked workspaces' names: saying one calls for the workspace tools.</param>
    /// <param name="extraTools">Additional tools preloaded by learned phrase mappings (<see cref="ToolVocabulary"/>).</param>
    public static List<ToolUnion> Searchable(IReadOnlyList<ToolUnion> all, string text = "", IEnumerable<string>? usedInTopic = null,
        IEnumerable<string>? workspaces = null, IReadOnlySet<string>? extraTools = null)
    {
        var wanted = Wanted(text, usedInTopic ?? [], workspaces, extraTools);
        return
        [
            new ToolUnion(new ToolSearchToolBm25_20251119 { Type = ToolSearchToolBm25_20251119Type.ToolSearchToolBm25_20251119 }),
            .. all.Select(t => t.TryPickTool(out var tool) && !wanted(tool.Name) ? new ToolUnion(tool with { DeferLoading = true }) : t),
        ];
    }

    /// <summary>
    /// For the local model: the core tools, the groups the request's words call for, what the open topic already used,
    /// and any learned preload tools (<paramref name="extraTools"/>).
    /// </summary>
    public static List<ToolUnion> Chosen(IReadOnlyList<ToolUnion> all, string text, IEnumerable<string> usedInTopic,
        IEnumerable<string>? workspaces = null, IReadOnlySet<string>? extraTools = null)
    {
        var wanted = Wanted(text, usedInTopic, workspaces, extraTools);
        return [.. all.Where(t => !t.TryPickTool(out var tool) || wanted(tool.Name))];
    }

    /// <summary>The tool groups triggered by the request text, topic tools, workspace names, and learned extra tools.</summary>
    public static List<string> MatchedGroups(string text, IEnumerable<string> usedInTopic, IEnumerable<string>? workspaces = null,
        IReadOnlySet<string>? extraTools = null)
    {
        var lower = text.ToLowerInvariant();
        var groups = Groups.Where(g => g.Words.Any(w => lower.Contains(w, StringComparison.Ordinal))).Select(g => g.Name)
            .ToHashSet(StringComparer.Ordinal);
        var said = lower.Split([' ', ',', '.', '?', '!', '\'', '"', ':', ';', '(', ')'], StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        if ((workspaces ?? []).Any(w => said.Contains(w.ToLowerInvariant())))
        {
            groups.Add("workspaces");
        }
        foreach (var tool in usedInTopic)
        {
            foreach (var g in GroupOf(tool))
            {
                groups.Add(g);
            }
        }
        if (extraTools is not null)
        {
            foreach (var tool in extraTools)
            {
                foreach (var g in GroupOf(tool))
                {
                    groups.Add(g);
                }
            }
        }
        return [.. groups.Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Whether a tool loads for this request: up front anyway, in a group its words call for, used in the topic, or matched
    /// by <paramref name="extraTools"/>. A linked workspace's name (<paramref name="workspaces"/>), said as a word, calls for the workspace tools.
    /// </summary>
    public static Func<string, bool> Wanted(string text, IEnumerable<string> usedInTopic, IEnumerable<string>? workspaces = null,
        IReadOnlySet<string>? extraTools = null)
    {
        var lower = text.ToLowerInvariant();
        var groups = Groups.Where(g => g.Words.Any(w => lower.Contains(w, StringComparison.Ordinal))).Select(g => g.Name)
            .ToHashSet(StringComparer.Ordinal);
        var said = lower.Split([' ', ',', '.', '?', '!', '\'', '"', ':', ';', '(', ')'], StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        if ((workspaces ?? []).Any(w => said.Contains(w.ToLowerInvariant())))
        {
            groups.Add("workspaces");
        }
        var used = usedInTopic.ToHashSet(StringComparer.Ordinal);
        return name => UpFront(name) || used.Contains(name) || (extraTools?.Contains(name) == true) || GroupOf(name).Any(groups.Contains);
    }

    /// <summary>The system prompt's line about what can be searched for (Claude only).</summary>
    public static string SearchHint(IReadOnlyList<ToolUnion> all)
    {
        var names = all.Select(t => t.TryPickTool(out var tool) ? tool.Name : null).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var present = Groups.Where(g => names.Any(n => !Core.Contains(n) && GroupOf(n).Contains(g.Name))).Select(g => g.Covers);
        return "Most of your tools aren't loaded until you need them: search for one with tool_search_tool_bm25 (a few plain words, " +
            "like \"package delivery status\" or \"card promotion terms\") before saying you can't do something. You can search for tools for " +
            string.Join("; ", present) + ".";
    }

    /// <summary>A response block as the block to send back next round, unchanged (tool search results must be replayed as-is).</summary>
    public static ContentBlockParam Replay(ContentBlock block) =>
        JsonSerializer.Deserialize<ContentBlockParam>(JsonSerializer.SerializeToElement(block))
            ?? throw new InvalidOperationException("Couldn't replay a content block.");
}

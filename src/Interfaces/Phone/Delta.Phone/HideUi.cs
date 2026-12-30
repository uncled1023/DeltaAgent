using System.Text.Json.Nodes;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// Hiding something at home from someone else there, or showing it to them again (Delta's Hides). It can be one of them,
/// several or all: a to-do, a note or something to buy that's hidden from all of them becomes only the user's meanwhile, so it's somewhere else then. Only while Delta can be reached.
/// </summary>
internal static class HideUi
{
    /// <summary>Under an item: from whom it's hidden, and the button; nothing when there's nobody to hide it from.</summary>
    public static async Task AddToAsync(VerticalStackLayout content, DeltaClient delta, string? gid, string name, Func<string?, Task> reload)
    {
        if (await StateAsync(delta, gid) is not { } state)
        {
            return;
        }
        if ((string?)state["text"] is { } text)
        {
            content.Children.Add(DeltaTheme.Secondary($"{text}.", 13));
        }
        if (Label(state) is { } label)
        {
            content.Children.Add(DeltaTheme.SheetButton(state["text"] is null ? Icons.Hide : Icons.Check, label, false, () => AskAsync(delta, state, gid!, name, reload)));
        }
    }

    /// <summary>The same from a list: asks at once.</summary>
    public static async Task OpenAsync(DeltaClient delta, string gid, string name, Func<string?, Task> reload)
    {
        if (await StateAsync(delta, gid) is not { } state || Label(state) is null)
        {
            await DeltaSheet.NoticeAsync(name, "You can't hide this one.");
            return;
        }
        await AskAsync(delta, state, gid, name, reload);
    }

    /// <param name="reload">Gets where the item is now; null while it's still on its way.</param>
    public static Task AddToAsync(VerticalStackLayout content, DeltaClient delta, string? gid, string name, Func<Task> reload) =>
        AddToAsync(content, delta, gid, name, _ => reload());

    public static Task OpenAsync(DeltaClient delta, string gid, string name, Func<Task> reload) => OpenAsync(delta, gid, name, _ => reload());

    private static async Task<JsonObject?> StateAsync(DeltaClient delta, string? gid)
    {
        if (gid is not { Length: > 0 } || !gid.Contains(':'))
        {
            return null;
        }
        try
        {
            return await delta.HiddenAsync(gid);
        }
        catch (Exception)
        {
            return null;  // offline, nobody to hide it from, or an older Delta
        }
    }

    private static List<(string Id, string Name)> Others(JsonObject state) =>
        [.. (state["others"] as JsonArray ?? []).OfType<JsonObject>().Select(p => ((string?)p["id"] ?? "", (string?)p["name"] ?? ""))];

    private static bool Several(JsonObject state) => Others(state).Count > 1;

    private static string? Label(JsonObject state) => state["text"] is not null
        ? (bool?)state["mine"] != true ? null : Several(state) ? "Change who sees it" : "Show it to them again"
        : Others(state) is [var one] ? $"Hide from {one.Name}" : "Hide from someone";

    /// <summary>Hidden from all of them, it's only the user's.</summary>
    private static bool Leaves(JsonObject state) => (bool?)state["leaves"] == true;

    private static async Task AskAsync(DeltaClient delta, JsonObject state, string gid, string name, Func<string?, Task> reload)
    {
        async Task Send(IReadOnlyList<string>? from, DateTime? until, bool show)
        {
            try
            {
                await reload(await delta.HideAsync(gid, from, until, show));
            }
            catch (Exception ex)
            {
                await DeltaSheet.NoticeAsync(show ? "Couldn't show it" : "Couldn't hide it", ex.Message);
            }
        }
        if ((string?)state["text"] is { } text && !Several(state))
        {
            if (await DeltaSheet.ConfirmAsync("Show it to them again?", $"\"{name}\": {text.ToLowerInvariant()[..1]}{text[1..]}. Their Delta gets it again.", "Show it", Icons.Check))
            {
                await Send(null, null, true);
            }
            return;
        }
        var others = Others(state);
        if (others.Count == 1)
        {
            HowLong(others[0].Name, null);
            return;
        }
        // One of them, several, or all; as it is now to start with.
        var picked = await PeoplePicker.AskAsync("Who shouldn't see it?", $"\"{name}\": not in their lists, chat or notifications.",
            [.. others.Select(p => new HomePerson(p.Id, p.Name))], all: false, "Next", Icons.Hide, state["text"] is null ? "Pick who shouldn't see it." : null,
            [.. (state["from"] as JsonArray ?? []).Select(p => (string?)p ?? "")]);
        if (picked is null)
        {
            return;
        }
        if (picked.Count == 0)
        {
            await Send(null, null, true);  // hidden from nobody: everyone sees it again
            return;
        }
        HowLong(Workspaces.And([.. others.Where(p => picked.Contains(p.Id)).Select(p => p.Name)]), picked);

        void HowLong(string who, IReadOnlyList<string>? from) => DeltaSheet.Show($"Hide it from {who}?",
        [
            new(Icons.Hide, DeltaTheme.Teal, "Until I show it", Leaves(state) ? from is null || from.Count == others.Count ? "It's only yours: not in their lists, chat or notifications." : "Not in their lists, chat or notifications. The others still see it."
                : "Not in their lists, chat or notifications. Only in Delta: not in an email or the store's app.", () => Send(from, null, false)),
            new(Icons.DateRange, DeltaTheme.Teal, "Until a day…", "They see it again from that day", async () =>
            {
                if (await DeltaSheet.PickDateAsync(DateTime.Today.AddDays(7), DateTime.Today.AddDays(1)) is { } day)
                {
                    await Send(from, day, false);
                }
            }),
        ], chevrons: false);
    }
}

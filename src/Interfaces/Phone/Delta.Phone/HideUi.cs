using System.Text.Json.Nodes;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// Hiding a delivery or a plan at home from someone else there, or showing it to them again (Delta's Hides). Only while
/// Delta can be reached.
/// </summary>
internal static class HideUi
{
    /// <summary>Under an item: from whom it's hidden, and the button; nothing when there's nobody to hide it from.</summary>
    public static async Task AddToAsync(VerticalStackLayout content, DeltaClient delta, string? gid, string name, Func<Task> reload)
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
    public static async Task OpenAsync(DeltaClient delta, string gid, string name, Func<Task> reload)
    {
        if (await StateAsync(delta, gid) is not { } state || Label(state) is null)
        {
            await DeltaSheet.NoticeAsync(name, "You can't hide this one.");
            return;
        }
        await AskAsync(delta, state, gid, name, reload);
    }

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

    private static string? Label(JsonObject state) => state["text"] is not null ? (bool?)state["mine"] == true ? "Show it to them again" : null
        : Others(state) is [var one] ? $"Hide from {one.Name}" : "Hide from someone";

    private static async Task AskAsync(DeltaClient delta, JsonObject state, string gid, string name, Func<Task> reload)
    {
        async Task Send(IReadOnlyList<string>? from, DateTime? until, bool show)
        {
            try
            {
                await delta.HideAsync(gid, from, until, show);
                await reload();
            }
            catch (Exception ex)
            {
                await DeltaSheet.NoticeAsync(show ? "Couldn't show it" : "Couldn't hide it", ex.Message);
            }
        }
        if ((string?)state["text"] is { } text)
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
        DeltaSheet.Show("Hide it from", [new(Icons.People, DeltaTheme.Teal, "Everyone else", null, () => Later(() => HowLong("them", null))),
            .. others.Select(p => new DeltaSheet.Item(Icons.Person, DeltaTheme.Teal, p.Name, null, () => Later(() => HowLong(p.Name, [p.Id]))))]);

        void HowLong(string who, IReadOnlyList<string>? from) => DeltaSheet.Show($"Hide it from {who}?",
        [
            new(Icons.Hide, DeltaTheme.Teal, "Until I show it", "Not in their lists, chat or notifications. Only in Delta: not in an email or the store's app.", () => Send(from, null, false)),
            new(Icons.DateRange, DeltaTheme.Teal, "Until a day…", "They see it again from that day", async () =>
            {
                if (await DeltaSheet.PickDateAsync(DateTime.Today.AddDays(7), DateTime.Today.AddDays(1)) is { } day)
                {
                    await Send(from, day, false);
                }
            }),
        ], chevrons: false);

        static Task Later(Action show)
        {
            show();
            return Task.CompletedTask;
        }
    }
}

using System.Globalization;
using System.Text.Json.Nodes;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// Delta's own settings (docs/orchestrator.md, "Settings, as pages"), one part to a page, as on the website: what may buzz you
/// (notifications), its limits and what it used today (usage), and where the home is, search and the checks across workspaces
/// (advanced). Delta's model and the brief times have their own pages.
/// </summary>
public sealed class DeltaSettingsPage : ContentPage
{
    private readonly DeltaClient _delta;
    private readonly VerticalStackLayout _layout = new() { Padding = new Thickness(16, 12, 16, 40), Spacing = 12 };

    private readonly string _part;

    /// <param name="part">notifications, usage or advanced.</param>
    public DeltaSettingsPage(DeltaClient delta, string part)
    {
        (_delta, _part) = (delta, part);
        Title = part switch { "notifications" => "What may buzz you", "usage" => "Limits and usage", _ => "Advanced" };
        this.Styled();
        Content = new ScrollView { Content = _layout };
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        _layout.Children.Clear();
        _layout.Children.Add(new LoadingView());
        JsonObject s, usage;
        PagePlaces? places;
        try
        {
            (s, usage, places) = (await _delta.GetDeltaSettingsAsync(), await _delta.GetUsageAsync(), await _delta.GetPagePlacesAsync(fresh: true));
        }
        catch (Exception ex)
        {
            _layout.Children.Clear();
            _layout.Children.Add(TripUi.Note($"Couldn't ask Delta: {ex.Message}"));
            return;
        }
        _layout.Children.Clear();

        Add("advanced", "Search",
            Hint("The Ollama model every space embeds its text with, so what search finds in each compares. A change embeds everything again, in every space."),
            Text("embeddingModel", (string?)s["embeddingModel"], Keyboard.Plain));
        Add("usage", "Limits",
            Hint("Chat, tokens a day: past it, Delta stops answering in chat until midnight."),
            Number("dailyTokenBudget", (long?)s["dailyTokenBudget"]),
            Hint("Background reading, tokens a day: Delta's own reading and checks pause until midnight past it. Each space has its own, on its own key (its page)."),
            Number("backgroundDailyTokenBudget", (long?)s["backgroundDailyTokenBudget"]));
        Add("notifications", "Nudges and quiet hours",
            Hint("What may buzz you, from every space together. Nudges a day: what buzzes for something that can wait. What can't wait (a flight leaving within hours changed) interrupts apart from these."),
            Number("dailyNudgeBudget", (long?)s["dailyNudgeBudget"]),
            Hint("Quiet from, and until (like 21:30 and 07:00)"),
            Text("quietStart", (string?)s["quietStart"], Keyboard.Text),
            Text("quietEnd", (string?)s["quietEnd"], Keyboard.Text));

        AddHouse((string?)s["defaultWorkspace"] ?? "personal", (string?)s["houseWorkspace"], places);

        var checks = (s["checks"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(c => ((string?)c["kind"] ?? "", (string?)c["title"] ?? "", new Switch { IsToggled = c["on"]?.GetValue<bool>() == true })).ToList();
        foreach (var (_, _, toggle) in checks)
        {
            toggle.Toggled += async (_, _) => await SaveAsync(new JsonObject
            {
                ["checksOff"] = new JsonArray([.. checks.Where(c => !c.Item3.IsToggled).Select(c => (JsonNode)c.Item1)]),
            });
        }
        Add("advanced", "Checks across spaces", [Hint("What Delta checks where your spaces meet: one schedule, trips, the people in more than one."),
            .. checks.Select(c => DeltaTheme.SwitchRow(c.Item3, c.Item2))]);

        var rows = new List<View> { DeltaTheme.SectionLabel("Delta") };
        var today = (usage["days"] as JsonArray)?.FirstOrDefault() as JsonObject;
        var jobs = (today?["jobs"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (usage["backgroundPaused"]?.GetValue<bool>() == true)
        {
            rows.Add(Hint("Background reading is on the local model until midnight (over budget)."));
        }
        rows.AddRange(jobs.Count == 0 ? [Hint("Nothing yet today.")] : jobs.Select(j => DeltaTheme.Row(Icons.Bolt, (string?)j["job"] ?? "",
            $"{(string?)j["model"]} · {(int?)j["requests"]} requests", DeltaTheme.Secondary($"{((long?)j["inputTokens"] ?? 0) + ((long?)j["outputTokens"] ?? 0):N0} tokens", 12))));
        var spaces = (usage["workspaces"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (spaces.Count > 0)
        {
            rows.Add(DeltaTheme.SectionLabel("Spaces"));
            foreach (var w in spaces)
            {
                var over = w["overBudget"]?.GetValue<bool>() == true;
                var budget = (long?)w["budget"] ?? 0;
                rows.Add(DeltaTheme.Row(Icons.Work, Workspaces.Name((string?)w["name"] ?? ""),
                    over ? "background reading paused until midnight (over its budget)" : "background reading, on its own key",
                    DeltaTheme.Secondary($"{(long?)w["tokensToday"] ?? 0:N0}{(budget > 0 ? $" of {budget:N0}" : "")} tokens", 12)));
            }
        }
        Add("usage", "Usage today", [.. rows]);
    }

    /// <summary>Which workspace the house is in: a question only once there's more than one it could be.</summary>
    private void AddHouse(string own, string? house, PagePlaces? places)
    {
        List<string> names = [own, .. (places?.List.Select(p => p.Name) ?? []).Append(house).OfType<string>().Distinct().Where(n => n != own)];
        if (names.Count < 2)
        {
            return;
        }
        var picker = new Picker { Title = "The house is in", ItemsSource = names.ConvertAll(n => n == own ? $"{Workspaces.Name(n)}, with my own things" : Workspaces.Name(n)) };
        picker.SelectedIndex = Math.Max(0, names.IndexOf(house ?? own));
        picker.SelectedIndexChanged += async (_, _) =>
        {
            if (picker.SelectedIndex >= 0)
            {
                await SaveAsync(new JsonObject { ["houseWorkspace"] = names[picker.SelectedIndex] });
            }
        };
        Add("advanced", "Where the home is",
            Hint($"Shopping and home control go there. Your own to-dos, notes and reminders stay in {Workspaces.Name(own)} unless you say otherwise. What's already in a space doesn't move."),
            DeltaTheme.Field(picker));
    }

    /// <summary>A card, on the page for its part only.</summary>
    private void Add(string part, string title, params View[] content)
    {
        if (part != _part)
        {
            return;
        }
        var stack = new VerticalStackLayout { Spacing = 8 };
        foreach (var c in content)
        {
            stack.Children.Add(c);
        }
        _layout.Children.Add(DeltaTheme.SectionLabel(title));
        _layout.Children.Add(DeltaTheme.Card(stack));
    }

    private static Label Hint(string text) => DeltaTheme.Secondary(text, 12);

    /// <summary>A setting saved when the field is left (or Enter).</summary>
    private Border Text(string key, string? value, Keyboard keyboard)
    {
        var entry = new Entry { Text = value ?? "", Keyboard = keyboard };
        entry.Completed += async (_, _) => await SaveAsync(new JsonObject { [key] = entry.Text?.Trim() });
        entry.Unfocused += async (_, _) =>
        {
            if ((entry.Text?.Trim() ?? "") != (value ?? ""))
            {
                value = entry.Text?.Trim();
                await SaveAsync(new JsonObject { [key] = value });
            }
        };
        return DeltaTheme.Field(entry);
    }

    private Border Number(string key, long? value)
    {
        var entry = new Entry { Text = value?.ToString(CultureInfo.InvariantCulture) ?? "", Keyboard = Keyboard.Numeric };
        async Task Save()
        {
            if (!long.TryParse(entry.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n == value)
            {
                return;
            }
            value = n;
            await SaveAsync(new JsonObject { [key] = n });
        }
        entry.Completed += async (_, _) => await Save();
        entry.Unfocused += async (_, _) => await Save();
        return DeltaTheme.Field(entry);
    }

    private async Task SaveAsync(JsonObject change)
    {
        try
        {
            await _delta.SaveDeltaSettingsAsync(change);
        }
        catch (Exception ex)
        {
            await DisplayAlert("Settings", $"Couldn't save it: {ex.Message}", "OK");
        }
    }
}

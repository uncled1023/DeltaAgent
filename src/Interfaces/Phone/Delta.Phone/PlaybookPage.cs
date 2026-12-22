using System.Globalization;
using System.Text.Json.Nodes;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// One playbook: what starts it, its steps, how far it may go, when it ran. The fields are the ones the server says a trigger or a
/// step takes (PlaybookForm.cs), as the website's form is. Nothing is saved until Save.
/// </summary>
public sealed class PlaybookPage : ContentPage, IKeepsTyping
{
    /// <summary>One step as it's being edited: what it was, and what's typed (<see cref="Read"/>).</summary>
    private sealed class Step(JsonObject was)
    {
        public JsonObject Was { get; set; } = was;

        public Func<JsonObject> Read { get; set; } = () => was;
    }

    private readonly DeltaClient _delta;
    private readonly JsonObject? _playbook;
    private readonly VerticalStackLayout _stack = new() { Padding = new Thickness(16, 8, 16, 40), Spacing = 10 };
    private readonly VerticalStackLayout _startFields = new() { Spacing = 10 };
    private readonly VerticalStackLayout _stepList = new() { Spacing = 10 };
    private readonly VerticalStackLayout _runs = new() { Spacing = 10 };
    private readonly Label _startHint = DeltaTheme.Status();
    private readonly ChoiceField _starts = new("What starts it");
    private readonly HashSet<string> _days;

    /// <summary>What each kind of trigger had, while you look at another.</summary>
    private readonly Dictionary<string, JsonObject> _filled = [];

    private readonly List<Step> _steps;
    private List<JsonObject> _triggers = [];
    private List<JsonObject> _kinds = [];
    private Func<JsonObject> _readTrigger = () => [];
    private string _trigger;
    private string _place;
    private bool _drawing;
    private HistoryPage? _history;

    /// <summary>What Save would send, once it's drawn; and that as it was opened.</summary>
    private Func<JsonObject>? _filledIn;
    private string _opened = "";

    public bool Unsaved => _filledIn is { } now && now().ToJsonString() != _opened;

    /// <param name="place">Where it is ("": Delta itself).</param>
    /// <param name="playbook">The playbook as Delta sent it; null makes a new one.</param>
    public PlaybookPage(DeltaClient delta, string? place = null, JsonObject? playbook = null)
    {
        _delta = delta;
        _playbook = playbook;
        _place = place ?? delta.Places?.List.Where(p => p.Online).Select(p => p.Name).FirstOrDefault() ?? "";
        _trigger = (string?)playbook?["triggerKind"] ?? "schedule";
        if (playbook is not null)
        {
            _filled[_trigger] = playbook["trigger"] as JsonObject ?? [];
        }
        _steps = [.. (playbook is null ? [new JsonObject { ["kind"] = "homeControl" }] : GoalForm.Items(playbook["steps"])).Select(s => new Step(s))];
        _days = [.. ActionForm.Days(playbook?["conditions"]?["days"])];
        Title = playbook is null ? "New playbook" : "Playbook";
        this.Styled();
        _stack.Children.Add(new LoadingView());
        Content = new ScrollView { Content = _stack };
        _ = StartAsync();
    }

    /// <summary>Back from its history: when that changed it, back to the list, which reads it again.</summary>
    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (_history?.Changed == true)
        {
            _history = null;
            _filledIn = null;
            await Navigation.PopAsync();
        }
    }

    private async Task StartAsync()
    {
        try
        {
            await ReadFormAsync(_place);
        }
        catch (Exception ex)
        {
            _stack.Children.Clear();
            _stack.Children.Add(TripUi.Note(DeltaClient.IsUnreachable(ex, default) ? "Delta can't be reached. Try again when it's back." : $"Couldn't open it: {ex.Message}"));
            return;
        }
        Draw();
    }

    /// <summary>What can start one and what it can do, in a place: it depends on what's connected there.</summary>
    private async Task ReadFormAsync(string place)
    {
        var form = await _delta.ActionAsync(place, HttpMethod.Get, "/playbooks/form");
        (_triggers, _kinds, _place) = (GoalForm.Items(form["triggers"]), GoalForm.Items(form["steps"]), place);
    }

    private void Draw()
    {
        var p = _playbook;
        var conditions = p?["conditions"] as JsonObject;
        var name = new Entry { Text = (string?)p?["name"], Placeholder = "Leaving for work", FontSize = 16, MaxLength = 120 };
        var about = GoalUi.TextBox((string?)p?["description"] ?? "", "", 500);
        var tier = GoalUi.Choice("How far it may go", ActionForm.Tiers, (string?)p?["tier"] ?? "stage");
        var tierSays = DeltaTheme.Secondary("");
        void SayTier()
        {
            var key = ActionForm.Tiers[tier.SelectedIndex].Key;
            tierSays.Text = ActionForm.TierSays(key) + (key == "autonomous" ? " A message goes only to someone allowed under Sending, after a minute to stop it." : "");
        }
        tier.SelectedIndexChanged += (_, _) => SayTier();
        SayTier();
        var quiet = new Switch { IsToggled = (bool?)conditions?["respectQuietHours"] ?? true };
        var home = new Switch { IsToggled = (bool?)conditions?["atHomeOnly"] ?? false };
        var cooldown = new Entry { Text = $"{(int?)p?["cooldownMinutes"] ?? 60}", Keyboard = Keyboard.Numeric, FontSize = 16, MaxLength = 5 };

        _stack.Children.Clear();
        _stack.Children.Add(DeltaTheme.Secondary("Name"));
        _stack.Children.Add(DeltaTheme.Field(name));
        _stack.Children.Add(DeltaTheme.Secondary("What it's for (optional)"));
        _stack.Children.Add(DeltaTheme.Field(about));
        List<string> places = ["", .. _delta.Places?.List.Select(w => w.Name) ?? []];
        if (p is null && places.Count > 1)
        {
            _stack.Children.Add(DeltaTheme.Secondary("The workspace whose calendar, house and messages it uses"));
            _stack.Children.Add(Where(places));
        }

        _stack.Children.Add(DeltaTheme.SectionLabel("When"));
        _starts.SelectedIndexChanged += async (_, _) => await ChooseTriggerAsync();
        _stack.Children.Add(_starts);
        _stack.Children.Add(_startHint);
        _stack.Children.Add(_startFields);
        DrawTriggers();

        _stack.Children.Add(DeltaTheme.SectionLabel("Do"));
        _stack.Children.Add(_stepList);
        DrawSteps();
        _stack.Children.Add(DeltaTheme.SheetButton(Icons.Add, "Add a step", false, () =>
        {
            Keep();
            _steps.Add(new Step(new JsonObject { ["kind"] = "notify" }));
            DrawSteps();
            return Task.CompletedTask;
        }));

        _stack.Children.Add(DeltaTheme.SectionLabel("How"));
        _stack.Children.Add(tier);
        _stack.Children.Add(tierSays);
        _stack.Children.Add(DeltaTheme.Card(new VerticalStackLayout
        {
            Spacing = 8,
            Children = { DeltaTheme.SwitchRow(quiet, "Not in quiet hours"), DeltaTheme.SwitchRow(home, "Only when I'm home"), DeltaTheme.Secondary("Only on these days (none: any day)"), Week() },
        }));
        _stack.Children.Add(DeltaTheme.Secondary("At most every (minutes)"));
        _stack.Children.Add(DeltaTheme.Field(cooldown));

        _filledIn = () => new JsonObject
        {
            ["name"] = name.Text?.Trim() ?? "", ["description"] = about.Text?.Trim() ?? "", ["triggerKind"] = _trigger, ["trigger"] = _readTrigger(),
            ["steps"] = new JsonArray([.. _steps.Select(s => (JsonNode)s.Read())]), ["tier"] = ActionForm.Tiers[tier.SelectedIndex].Key,
            ["conditions"] = new JsonObject
            {
                ["respectQuietHours"] = quiet.IsToggled, ["atHomeOnly"] = home.IsToggled,
                ["days"] = _days.Count == 0 ? null : new JsonArray([.. ActionForm.Week.Where(_days.Contains).Select(d => (JsonNode)d)]),
            },
            ["cooldownMinutes"] = int.TryParse(cooldown.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var every) ? every : 60,
        };
        _opened = _filledIn().ToJsonString();
        _stack.Children.Add(DeltaTheme.SheetButton(Icons.Check, p is null ? "Add playbook" : "Save", true, async () =>
        {
            if (string.IsNullOrWhiteSpace(name.Text) || _filledIn?.Invoke() is not { } body)
            {
                name.Focus();
                return;
            }
            if (await GoalUi.TryAsync("Couldn't save it", () => p is null ? _delta.ActionAsync(_place, HttpMethod.Post, "/playbooks", body)
                    : _delta.ActionAsync(_place, HttpMethod.Put, $"/playbooks/{PlaybookId}", body)))
            {
                _filledIn = null;
                await Navigation.PopAsync();
            }
        }));
        if (p is null)
        {
            return;
        }
        _stack.Children.Add(DeltaTheme.SheetButton(Icons.Bolt, "Run now, as it's saved", false, RunAsync));
        _stack.Children.Add(DeltaTheme.SheetButton(Icons.History, "History", false,
            () => Navigation.PushAsync(_history = new HistoryPage(_delta, new ChangeFilter(Kind: "playbook", Item: $"{PlaybookId}", Place: _place), (string?)p["name"] ?? ""))));
        _stack.Children.Add(DeltaTheme.SheetButton(Icons.Delete, "Delete playbook", false, DeleteAsync));
        _stack.Children.Add(DeltaTheme.SectionLabel("When it ran"));
        _stack.Children.Add(_runs);
        _ = LoadRunsAsync();
    }

    private long PlaybookId => (long?)_playbook?["id"] ?? 0;

    private ChoiceField Where(List<string> places)
    {
        var where = new ChoiceField("Where") { ItemsSource = [.. places.Select(ActionForm.PlaceName)], SelectedIndex = places.IndexOf(_place) };
        where.SelectedIndexChanged += async (_, _) =>
        {
            var chosen = places[where.SelectedIndex];
            if (chosen == _place)
            {
                return;
            }
            if (!await GoalUi.TryAsync("Couldn't look there", () => ReadFormAsync(chosen)))
            {
                where.SelectedIndex = places.IndexOf(_place);
                return;
            }
            Keep();
            DrawTriggers();
            DrawSteps();
        };
        return where;
    }

    private FlexLayout Week()
    {
        var row = new FlexLayout { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap };
        void DrawDays()
        {
            row.Children.Clear();
            foreach (var day in ActionForm.Week)
            {
                var on = _days.Contains(day);
                var chip = DeltaTheme.Chip(ActionForm.Capital(day[..3]), on ? DeltaTheme.ChipOn : DeltaTheme.ChipFill, on ? DeltaTheme.ChipOnInk : DeltaTheme.ChipInk);
                chip.Margin = new Thickness(0, 0, 6, 6);
                chip.Padding = new Thickness(10, 8);
                SemanticProperties.SetDescription(chip, $"{ActionForm.Capital(day)}{(on ? ", chosen" : "")}");
                GoalUi.OnTap(chip, () =>
                {
                    if (!_days.Remove(day))
                    {
                        _days.Add(day);
                    }
                    DrawDays();
                    return Task.CompletedTask;
                });
                row.Children.Add(chip);
            }
        }
        DrawDays();
        return row;
    }

    // ---- what starts it ---------------------------------------------------------------------------

    private void DrawTriggers()
    {
        _drawing = true;
        _starts.ItemsSource = [.. _triggers.Select(t => (string?)t["title"] + ((string?)t["unavailable"] is { Length: > 0 } ? " (not here)" : ""))];
        _starts.SelectedIndex = Math.Max(0, _triggers.FindIndex(t => (string?)t["kind"] == _trigger));
        _drawing = false;
        DrawTrigger();
    }

    private async Task ChooseTriggerAsync()
    {
        if (_drawing || _triggers.ElementAtOrDefault(_starts.SelectedIndex) is not { } chosen || (string?)chosen["kind"] is not { } kind || kind == _trigger)
        {
            return;
        }
        if ((string?)chosen["unavailable"] is { Length: > 0 } why)
        {
            _starts.SelectedIndex = _triggers.FindIndex(t => (string?)t["kind"] == _trigger);
            await DeltaSheet.NoticeAsync("Not here", why);
            return;
        }
        _filled[_trigger] = _readTrigger();
        _trigger = kind;
        DrawTrigger();
    }

    private void DrawTrigger()
    {
        var kind = _triggers.First(t => (string?)t["kind"] == _trigger);
        _startHint.Text = (string?)kind["unavailable"] is { Length: > 0 } why ? why : (string?)kind["hint"] ?? "";
        _startFields.Children.Clear();
        var given = _filled.GetValueOrDefault(_trigger);
        var controls = Controls(_startFields, GoalForm.Items(kind["fields"]), given);
        _readTrigger = () => ActionForm.Filled(given, controls());
    }

    // ---- its steps ----------------------------------------------------------------------------------

    /// <summary>What's typed in the steps so far, before they're drawn again.</summary>
    private void Keep()
    {
        _filled[_trigger] = _readTrigger();
        foreach (var step in _steps)
        {
            step.Was = step.Read();
        }
    }

    private void DrawSteps()
    {
        _stepList.Children.Clear();
        foreach (var (step, i) in _steps.Select((s, i) => (s, i)).ToList())
        {
            _stepList.Children.Add(StepCard(step, i));
        }
    }

    private Border StepCard(Step step, int i)
    {
        var was = step.Was;
        var kindKey = (string?)was["kind"] ?? "";
        var kind = _kinds.FirstOrDefault(k => (string?)k["kind"] == kindKey);
        var kindTitle = (string?)kind?["title"] ?? "Not possible here";
        var stack = new VerticalStackLayout { Spacing = 10 };

        var pick = new ChoiceField(kindTitle) { ItemsSource = [.. _kinds.Select(k => (string?)k["title"] ?? "")], SelectedIndex = kind is null ? -1 : _kinds.IndexOf(kind) };
        pick.SelectedIndexChanged += (_, _) =>
        {
            Keep();
            step.Was = new JsonObject { ["kind"] = (string?)_kinds[pick.SelectedIndex]["kind"], ["title"] = step.Was["title"]?.DeepClone() };
            DrawSteps();
        };
        var head = new Grid
        {
            ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)], ColumnSpacing = 4,
        };
        head.Add(pick, 0, 0);
        var more = DeltaTheme.IconButton(Icons.More, () =>
        {
            MoreFor(step, i);
            return Task.CompletedTask;
        });
        SemanticProperties.SetDescription(more, $"Move or remove step {i + 1}");
        head.Add(more, 1, 0);
        stack.Children.Add(head);
        if ((string?)kind?["hint"] is { Length: > 0 } hint)
        {
            stack.Children.Add(DeltaTheme.Secondary(hint));
        }
        var payload = was["payload"] as JsonObject;
        var fields = Controls(stack, GoalForm.Items(kind?["fields"]), payload);
        var undoField = kind?["undo"] as JsonObject;
        var undo = undoField is null ? null : Controls(stack, [undoField], was["undoPayload"] as JsonObject);
        // The kind's own name, when it wasn't called anything else, isn't something typed.
        var title = new Entry { Text = (string?)was["title"] == kindTitle ? "" : (string?)was["title"], FontSize = 16, MaxLength = 120 };
        stack.Children.Add(DeltaTheme.Secondary("Call it (optional)"));
        stack.Children.Add(DeltaTheme.Field(title));
        step.Read = () => new JsonObject
        {
            ["kind"] = kindKey, ["title"] = title.Text?.Trim() is { Length: > 0 } called ? called : kindTitle,
            ["payload"] = ActionForm.Filled(payload, fields()),
            ["undoPayload"] = undo is null ? was["undoPayload"]?.DeepClone() : ActionForm.Filled(null, undo()),
        };
        return DeltaTheme.Card(stack);
    }

    private void MoreFor(Step step, int i) => DeltaSheet.ShowContent(close =>
    {
        View Do(string icon, string text, System.Action change) => DeltaTheme.SheetButton(icon, text, false, () =>
        {
            close();
            Keep();
            change();
            DrawSteps();
            return Task.CompletedTask;
        });
        var stack = new VerticalStackLayout { Spacing = 10, Children = { DeltaSheet.Title($"Step {i + 1}") } };
        if (i > 0)
        {
            stack.Children.Add(Do(Icons.Undo, "Do it earlier", () => (_steps[i - 1], _steps[i]) = (_steps[i], _steps[i - 1])));
        }
        if (i < _steps.Count - 1)
        {
            stack.Children.Add(Do(Icons.ExpandMore, "Do it later", () => (_steps[i + 1], _steps[i]) = (_steps[i], _steps[i + 1])));
        }
        stack.Children.Add(Do(Icons.Delete, "Remove", () => _steps.Remove(step)));
        return stack;
    });

    // ---- the fields the server describes ---------------------------------------------------------------

    /// <summary>Adds a control for each field; what comes back reads them all.</summary>
    private static Func<List<(string Name, string Value)>> Controls(VerticalStackLayout into, List<JsonObject> fields, JsonObject? given)
    {
        var read = new List<(string Name, Func<string> Value)>();
        foreach (var f in fields)
        {
            var name = (string?)f["name"] ?? "";
            var label = (string?)f["label"] ?? "";
            var type = (string?)f["type"];
            var value = ActionForm.Value(f, given);
            if (type == "yesNo")
            {
                var on = new Switch { IsToggled = value.Equals("true", StringComparison.OrdinalIgnoreCase) };
                into.Children.Add(DeltaTheme.SwitchRow(on, label));
                read.Add((name, () => on.IsToggled ? "true" : "false"));
                continue;
            }
            into.Children.Add(DeltaTheme.Secondary((bool?)f["required"] == true || type == "choice" ? label : $"{label} (optional)"));
            switch (type)
            {
                case "choice":
                    var options = GoalForm.Items(f["options"]).Select(o => ((string?)o["value"] ?? "", (string?)o["label"] ?? "")).ToArray();
                    var choice = GoalUi.Choice(label, options, value);
                    into.Children.Add(choice);
                    read.Add((name, () => options[choice.SelectedIndex].Item1));
                    break;
                case "time":
                    var time = new TimeField(label, value);
                    into.Children.Add(time);
                    read.Add((name, () => time.Value));
                    break;
                case "long":
                    var box = GoalUi.TextBox(value, "", 4000);
                    into.Children.Add(DeltaTheme.Field(box));
                    read.Add((name, () => box.Text ?? ""));
                    break;
                default:
                    var entry = new Entry { Text = value, Keyboard = type == "number" ? Keyboard.Numeric : Keyboard.Default, FontSize = 16, MaxLength = 500 };
                    into.Children.Add(DeltaTheme.Field(entry));
                    read.Add((name, () => entry.Text ?? ""));
                    break;
            }
            if ((string?)f["hint"] is { Length: > 0 } hint)
            {
                into.Children.Add(DeltaTheme.Secondary(hint).Themed(Label.TextColorProperty, DeltaTheme.TextMuted));
            }
        }
        return () => [.. read.Select(r => (r.Name, r.Value()))];
    }

    // ---- running and deleting it ------------------------------------------------------------------------

    private async Task RunAsync()
    {
        JsonObject? run = null;
        if (!await GoalUi.TryAsync("Couldn't run it", async () => run = await _delta.ActionAsync(_place, HttpMethod.Post, $"/playbooks/{PlaybookId}/run")))
        {
            return;
        }
        await LoadRunsAsync();
        await DeltaSheet.NoticeAsync((string?)run?["status"] == "done" ? "Done" : "Some of it didn't work", Lines(run));
    }

    private static string Lines(JsonObject? run) => ((string?)run?["result"] ?? "").Replace(" | ", "\n");

    private async Task LoadRunsAsync()
    {
        List<JsonObject> runs;
        try
        {
            runs = GoalForm.Items((await _delta.ActionAsync(_place, HttpMethod.Get, $"/playbooks/{PlaybookId}/runs?take=10"))["runs"]);
        }
        catch (Exception ex)
        {
            _runs.Children.Clear();
            _runs.Children.Add(TripUi.Note($"Couldn't load: {ex.Message}"));
            return;
        }
        _runs.Children.Clear();
        if (runs.Count == 0)
        {
            _runs.Children.Add(TripUi.Note("It hasn't run yet."));
        }
        foreach (var r in runs)
        {
            _runs.Children.Add(DeltaTheme.Card(new VerticalStackLayout
            {
                Spacing = 2,
                Children =
                {
                    DeltaTheme.Body((string?)r["triggerDetail"] ?? ""), DeltaTheme.Secondary(Lines(r)),
                    DeltaTheme.Secondary($"{ActionForm.Time(r["triggeredAt"])?.LocalDateTime:MMM d, h:mm tt}{((string?)r["status"] == "done" ? "" : " · not all of it worked")}")
                        .Themed(Label.TextColorProperty, (string?)r["status"] == "done" ? DeltaTheme.TextMuted : DeltaTheme.Warning),
                },
            }));
        }
    }

    private async Task DeleteAsync()
    {
        if (await DeltaSheet.ConfirmAsync($"Delete \"{(string?)_playbook?["name"]}\"?", "You can bring it back from History. To stop it for a while, turn it off.", "Delete", Icons.Delete)
            && await GoalUi.TryAsync("Couldn't delete it", () => _delta.ActionAsync(_place, HttpMethod.Delete, $"/playbooks/{PlaybookId}")))
        {
            _filledIn = null;
            await Navigation.PopAsync();
        }
    }
}

/// <summary>A time of day: tap to pick one. <see cref="Value"/> is "17:30", or "" until one is picked.</summary>
public sealed class TimeField : ContentView
{
    private readonly Label _label = new() { FontSize = 16, VerticalOptions = LayoutOptions.Center, MinimumHeightRequest = 44, VerticalTextAlignment = TextAlignment.Center };
    private readonly string _title;
    private TimeOnly? _time;

    public TimeField(string title, string value)
    {
        _title = title;
        _time = TimeOnly.TryParse(value, CultureInfo.InvariantCulture, out var at) ? at : null;
        Content = DeltaTheme.Field(_label);
        GoalUi.OnTap(this, async () =>
        {
            if (await DeltaSheet.PickTimeAsync((_time ?? new TimeOnly(8, 0)).ToTimeSpan()) is { } picked)
            {
                _time = TimeOnly.FromTimeSpan(picked);
                Show();
            }
        });
        Show();
    }

    public string Value => _time?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "";

    private void Show()
    {
        _label.Text = _time is { } at ? at.ToString("h:mm tt", CultureInfo.CurrentCulture) : $"{_title}: tap to choose";
        _label.TextColor = _time is null ? DeltaTheme.TextMuted.Dark : DeltaTheme.Text.Dark;
    }
}

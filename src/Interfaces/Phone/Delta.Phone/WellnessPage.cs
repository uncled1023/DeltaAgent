using System.Globalization;
using System.Text.Json.Nodes;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// Wellness: how you slept and recovered, the last weeks, workouts, and where it all comes from. Each workspace has its own; the
/// ones with any are here, one at a time. The same as the website's Wellness page.
/// </summary>
public sealed class WellnessPage : ContentPage
{
    private readonly DeltaClient _delta;
    private readonly VerticalStackLayout _body = new() { Spacing = 10 };
    private readonly VerticalStackLayout _sources = new() { Spacing = 10 };
    private List<Placed> _places = [];
    private IReadOnlyList<string> _lost = [];
    private string _place = "";
    private int _range = 30;
    private int _loading;
    private int _looking;
    private bool _shown;

    public WellnessPage(DeltaClient delta)
    {
        _delta = delta;
        Title = "Wellness";
        this.Styled();
        var refresh = new RefreshView
        {
            Content = new ScrollView { Content = new VerticalStackLayout { Padding = new Thickness(16, 8, 16, 40), Children = { _body } } },
        };
        refresh.Refreshing += async (_, _) =>
        {
            await LoadAsync();
            refresh.IsRefreshing = false;
        };
        Content = refresh;
        _body.Children.Add(new LoadingView());
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _shown = true;
        await LoadAsync();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _shown = false;
    }

    private JsonObject? Data => _places.FirstOrDefault(p => p.Place == _place)?.Item;

    private async Task LoadAsync()
    {
        var mine = ++_loading;
        Everywhere found;
        try
        {
            found = await _delta.GetEverywhereAsync("/wellness?days=90", hub: false);
        }
        catch (Exception ex)
        {
            if (mine == _loading)
            {
                _body.Children.Clear();
                _body.Children.Add(TripUi.Note(DeltaClient.IsUnreachable(ex, default) ? "Delta can't be reached. This shows when it's back." : $"Couldn't load it: {ex.Message}"));
            }
            return;
        }
        if (mine != _loading)
        {
            return;
        }
        // One that didn't answer this time shows what it said last, so the page doesn't move to another.
        List<Placed> all = [.. found.Found, .. _places.Where(p => found.Lost.Contains(p.Place))];
        var full = all.Where(p => WellnessForm.HasAny(p.Item)).ToList();
        (_places, _lost) = (full.Count > 0 ? full : all, found.Lost);
        if (_places.All(p => p.Place != _place))
        {
            _place = _places.FirstOrDefault()?.Place ?? "";
        }
        Draw();
    }

    /// <summary>While something is being fetched, looks again until it's in. Only the sources are drawn meanwhile: what's being read stays put.</summary>
    private async Task LookAgainAsync()
    {
        var (mine, place) = (++_looking, _place);
        while (Data is { } d && WellnessForm.Syncing(d))
        {
            await Task.Delay(4000);
            if (!_shown || mine != _looking)
            {
                return;
            }
            JsonObject fresh;
            try
            {
                fresh = await _delta.ActionAsync(place, HttpMethod.Get, "/wellness?days=90");
            }
            catch (Exception)
            {
                continue;  // it may answer the next time
            }
            if (!_shown || mine != _looking)
            {
                return;
            }
            _places = [.. _places.Select(p => p.Place == place ? new Placed(place, fresh) : p)];
            if (WellnessForm.Syncing(fresh))
            {
                DrawSources(fresh);
            }
            else
            {
                Draw();
                return;
            }
        }
    }

    /// <summary>To the workspace it was asked for in, whichever is shown by the time it goes.</summary>
    private async Task DoAsync(string place, string failed, HttpMethod method, string path, JsonObject? body = null)
    {
        await GoalUi.TryAsync(failed, () => _delta.ActionAsync(place, method, path, body));
        await LoadAsync();
    }

    private static Label Muted(string text) => DeltaTheme.Secondary(text).Themed(Label.TextColorProperty, DeltaTheme.TextMuted);

    private static Label Warned(string text) => DeltaTheme.Secondary(text).Themed(Label.TextColorProperty, DeltaTheme.Warning);

    private static string When(DateTimeOffset? at) => at is { } t ? t.LocalDateTime.ToString("MMM d, h:mm tt", CultureInfo.CurrentCulture) : "";

    private static Grid Pair(View left, View right)
    {
        var grid = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 8 };
        grid.Add(left, 0, 0);
        grid.Add(right, 1, 0);
        return grid;
    }

    private void Draw()
    {
        _body.Children.Clear();
        if (_lost.Count > 0)
        {
            _body.Children.Add(TripUi.Note($"{string.Join(", ", _lost.Select(ActionForm.PlaceName))} didn't answer, so what's there is missing or may be old."));
        }
        if (Data is not { } d)
        {
            _body.Children.Add(TripUi.Note("No workspace answered. Pull down to try again."));
            return;
        }
        if (_places.Count > 1)
        {
            var pick = new ChoiceField("Workspace") { ItemsSource = [.. _places.Select(p => ActionForm.PlaceName(p.Place))], SelectedIndex = _places.FindIndex(p => p.Place == _place) };
            pick.SelectedIndexChanged += (_, _) =>
            {
                _place = _places[pick.SelectedIndex].Place;
                Draw();
            };
            _body.Children.Add(pick);
        }
        var days = GoalForm.Items(d["days"]);
        if (days.Count > 0)
        {
            DrawLatest(d, days[0]);
        }
        else
        {
            _body.Children.Add(TripUi.Note("Nothing yet. Connect Garmin below, or type in a day yourself."));
        }
        _body.Children.Add(Pair(
            DeltaTheme.SheetButton(Icons.Edit, "Fill in a day", false, () => Navigation.PushAsync(new WellnessDayPage(_delta, _place, d))),
            DeltaTheme.SheetButton(Icons.Add, "Add a workout", false, () => Navigation.PushAsync(new WorkoutPage(_delta, _place)))));
        if (days.Count > 0)
        {
            DrawTrends(d);
        }
        DrawWorkouts(d);
        _body.Children.Add(DeltaTheme.SectionLabel("Where it comes from"));
        _body.Children.Add(_sources);
        DrawSources(d);
        _ = LookAgainAsync();
    }

    // ---- today ----------------------------------------------------------------------------------

    private void DrawLatest(JsonObject d, JsonObject latest)
    {
        var day = GoalForm.Day(latest["day"]) ?? default;
        var today = day == GoalForm.Day(d["today"]);
        _body.Children.Add(DeltaTheme.SectionLabel(today ? "Today" : day.ToString("dddd, MMM d", CultureInfo.CurrentCulture)));
        if ((bool?)latest["low"] == true)
        {
            _body.Children.Add(DeltaTheme.Card(Warned(today ? "Low recovery. Your morning brief goes easier on days like this." : "Low recovery that day."), background: DeltaTheme.WarningSoft));
        }
        double? N(string key) => WellnessForm.Number(latest[key]);
        string? Of(string key, Func<double, string> say) => N(key) is { } n ? say(n) : null;
        static string Join(string between, params string?[] parts) => string.Join(between, parts.OfType<string>());
        var hrv = (string?)latest["hrvStatus"];
        var tiles = new List<View>();
        void Tile(string label, string? value, string? under = null)
        {
            if (value is null)
            {
                return;
            }
            var stack = new VerticalStackLayout
            {
                Spacing = 1,
                Children = { DeltaTheme.Secondary(label), DeltaTheme.Body(value, 22).Apply(l => l.FontAttributes = FontAttributes.Bold) },
            };
            if (!string.IsNullOrEmpty(under))
            {
                stack.Children.Add(Muted(under));
            }
            tiles.Add(DeltaTheme.Card(stack));
        }
        Tile("Sleep", Of("sleepMinutes", WellnessForm.Duration), Join(" · ", Of("sleepScore", n => $"Score {n:0}"),
            Of("deepMinutes", n => $"{WellnessForm.Duration(n)} deep"), Of("remMinutes", n => $"{WellnessForm.Duration(n)} REM")));
        Tile(today && N("bodyBatteryNow") is not null ? "Body Battery now" : "Body Battery", today ? Of("bodyBatteryNow", WellnessForm.Whole) ?? Of("bodyBatteryHigh", WellnessForm.Whole)
            : Of("bodyBatteryHigh", WellnessForm.Whole) ?? Of("bodyBatteryNow", WellnessForm.Whole),  // of a day that's over, how full it got
            Join(", ", Of("bodyBatteryHigh", n => $"High {n:0}"), Of("bodyBatteryLow", n => $"low {n:0}")));
        Tile("Resting heart rate", Of("restingHr", n => $"{n:0} bpm"));
        Tile("HRV", Of("hrvMs", n => $"{n:0} ms") ?? hrv, N("hrvMs") is null ? null : hrv);
        Tile("Stress", Of("avgStress", WellnessForm.Whole), "Average, of 100");
        Tile("Steps", Of("steps", WellnessForm.Whole), Of("activeMinutes", n => $"{n:0} active minutes"));
        for (var i = 0; i < tiles.Count; i += 2)
        {
            _body.Children.Add(Pair(tiles[i], i + 1 < tiles.Count ? tiles[i + 1] : new ContentView()));
        }
        if (today && N("sleepMinutes") is null)
        {
            _body.Children.Add(Muted("Last night's sleep isn't in yet."));
        }
    }

    // ---- the last weeks ---------------------------------------------------------------------------

    private void DrawTrends(JsonObject d)
    {
        _body.Children.Add(DeltaTheme.SectionLabel("Trends"));
        var tabs = WellnessForm.Ranges.Select(n =>
        {
            var label = DeltaTheme.SegmentLabel($"{n} days");
            var tab = DeltaTheme.SegmentTab(label, () =>
            {
                _range = n;
                Draw();
            });
            DeltaTheme.SetSegment(tab, label, n == _range);
            SemanticProperties.SetDescription(tab, $"{n} days{(n == _range ? ", chosen" : "")}");
            return tab;
        }).ToArray();
        _body.Children.Add(DeltaTheme.Segment(tabs));
        var any = false;
        foreach (var trend in WellnessForm.Trends)
        {
            var points = WellnessForm.Span(d, trend.Key, _range);
            if (points.Any(p => p.Value is not null))
            {
                _body.Children.Add(new DayChart(trend, points));
                any = true;
            }
        }
        if (!any)
        {
            _body.Children.Add(TripUi.Note("Nothing in these days."));
        }
    }

    // ---- workouts ---------------------------------------------------------------------------------

    private void DrawWorkouts(JsonObject d)
    {
        var place = _place;
        _body.Children.Add(DeltaTheme.SectionLabel("Workouts"));
        var since = (GoalForm.Day(d["today"]) ?? DateOnly.FromDateTime(DateTime.Today)).AddDays(1 - _range).ToDateTime(TimeOnly.MinValue);
        var list = GoalForm.Items(d["workouts"]).Where(w => ActionForm.Time(w["start"])?.LocalDateTime >= since).ToList();
        if (list.Count == 0)
        {
            _body.Children.Add(TripUi.Note($"None in the last {_range} days."));
        }
        foreach (var w in list)
        {
            var kind = WellnessForm.KindOf(w);
            var text = new VerticalStackLayout
            {
                Spacing = 2,
                Children =
                {
                    DeltaTheme.Body(kind), DeltaTheme.Secondary(WellnessForm.Facts(w)),
                    Muted($"{When(ActionForm.Time(w["start"]))} · from {WellnessForm.SourceName((string?)w["source"])}"),
                },
            };
            if ((string?)w["source"] != "manual")
            {
                _body.Children.Add(DeltaTheme.Card(text));
                continue;
            }
            var id = (long?)w["id"] ?? 0;
            var history = DeltaTheme.IconButton(Icons.History, () => Navigation.PushAsync(new HistoryPage(_delta, new ChangeFilter(Kind: "workout", Item: $"{id}", Place: _place), kind)));
            SemanticProperties.SetDescription(history, $"History of {kind}");
            var delete = DeltaTheme.IconButton(Icons.Delete, async () =>
            {
                if (await DeltaSheet.ConfirmAsync($"Delete this {kind.ToLowerInvariant()}?", "You can bring it back from History.", "Delete", Icons.Delete))
                {
                    await DoAsync(place, "Couldn't delete it", HttpMethod.Delete, $"/health/workouts/{id}");
                }
            });
            SemanticProperties.SetDescription(delete, $"Delete {kind}");
            var row = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Auto)] };
            row.Add(text, 0, 0);
            row.Add(history, 1, 0);
            row.Add(delete, 2, 0);
            _body.Children.Add(DeltaTheme.Card(row));
        }
    }

    // ---- where it comes from ------------------------------------------------------------------------

    private void DrawSources(JsonObject d)
    {
        var place = _place;
        _sources.Children.Clear();
        foreach (var s in GoalForm.Items(d["sources"]))
        {
            var (name, title, unavailable) = ((string?)s["name"] ?? "", (string?)s["title"] ?? "", (string?)s["unavailable"] ?? "");
            var (on, syncing, last) = ((bool?)s["enabled"] != false, (bool?)s["syncing"] == true, ActionForm.Time(s["lastSync"]));
            var stack = new VerticalStackLayout { Spacing = 4 };
            if (unavailable.Length > 0)
            {
                stack.Children.Add(DeltaTheme.Body(title));
                stack.Children.Add(DeltaTheme.Secondary(unavailable));
                stack.Children.Add(DeltaTheme.SheetButton(Icons.Add, "Connect", false, () => Navigation.PushAsync(new Sealing.WorkspaceConnectorsPage(place))));
                _sources.Children.Add(DeltaTheme.Card(stack));
                continue;
            }
            var toggle = new Switch { IsToggled = on };
            toggle.Toggled += async (_, e) => await DoAsync(place, "Couldn't change it", HttpMethod.Put, $"/health/connectors/{name}", new JsonObject { ["enabled"] = e.Value });
            stack.Children.Add(DeltaTheme.SwitchRow(toggle, title));
            stack.Children.Add(DeltaTheme.Secondary(syncing ? $"Fetching now.{(last is null ? " The first time takes a few minutes." : "")}" : last is null ? "Not fetched yet" : $"Last fetched {When(last)}"));
            if (on && !syncing && (string?)s["lastError"] is { Length: > 0 } error)
            {
                stack.Children.Add(Warned($"The last try failed: {error}"));
            }
            if (on && !syncing && (bool?)s["canSync"] == true)
            {
                stack.Children.Add(DeltaTheme.SheetButton(Icons.Refresh, "Sync now", false, () => DoAsync(place, "Couldn't fetch it", HttpMethod.Post, $"/health/connectors/{name}/sync")));
            }
            _sources.Children.Add(DeltaTheme.Card(stack));
        }
    }
}

/// <summary>Typing in a day: what a watch or phone knows stays as it says, and the rest can be filled in.</summary>
public sealed class WellnessDayPage : ContentPage
{
    private readonly List<(JsonObject Field, string Was, Entry Entry)> _typed = [];

    public WellnessDayPage(DeltaClient delta, string place, JsonObject data)
    {
        Title = "Fill in a day";
        this.Styled();
        var fields = new VerticalStackLayout { Spacing = 8 };
        var today = GoalForm.Day(data["today"]) ?? DateOnly.FromDateTime(DateTime.Today);
        var day = new DateField("Day") { Day = today, Earliest = today.AddDays(-89), Latest = today };
        View? save = null;
        void Fill()
        {
            _typed.Clear();
            fields.Children.Clear();
            var known = GoalForm.Items(data["days"]).FirstOrDefault(x => GoalForm.Day(x["day"]) == day.Day);
            foreach (var f in GoalForm.Items(data["fields"]))
            {
                var (text, device, unit) = (WellnessForm.Typed(f, known), WellnessForm.Device(f, known), (string?)f["unit"] ?? "");
                var timed = (string?)f["type"] == "duration";
                fields.Children.Add(DeltaTheme.Secondary($"{(string?)f["label"]}{(timed ? " (hours:minutes)" : unit.Length > 0 ? $" ({unit})" : "")}"));
                if (device is not null)
                {
                    fields.Children.Add(DeltaTheme.Body($"{text}, from {device}"));
                    continue;
                }
                var entry = new Entry { Text = text, Placeholder = !timed ? "" : (string?)f["name"] == "sleepMinutes" ? "7:30" : "1:30", Keyboard = timed ? Keyboard.Default : Keyboard.Numeric, FontSize = 16, MaxLength = 10 };
                fields.Children.Add(DeltaTheme.Field(entry));
                _typed.Add((f, text, entry));
            }
            save?.IsVisible = _typed.Count > 0;  // a day the watch knows all of has nothing to type
        }
        day.Changed += (_, _) => Fill();
        save = DeltaTheme.SheetButton(Icons.Check, "Save", true, async () =>
        {
            // As far back as the page knows: a day it hasn't read would look empty.
            if (day.Day is not { } on || on > today || on <= today.AddDays(-90))
            {
                await DeltaSheet.NoticeAsync("Which day?", "Choose a day in the last 90.");
                return;
            }
            var (values, problem) = WellnessForm.Changes(_typed.Select(t => (t.Field, t.Was, t.Entry.Text ?? "")));
            if (problem is not null)
            {
                await DeltaSheet.NoticeAsync("Check that", problem);
                return;
            }
            JsonObject answer = [];
            if (values.Count > 0 && !await GoalUi.TryAsync("Couldn't save it", async () =>
                answer = await delta.ActionAsync(place, HttpMethod.Put, $"/health/days/{GoalForm.Iso(on)}", new JsonObject { ["values"] = values })))
            {
                return;
            }
            if (answer["kept"] is JsonArray { Count: > 0 } kept)
            {
                await DeltaSheet.NoticeAsync("Saved, except for one thing", $"A device already has {string.Join(", ", kept.Select(k => ((string?)k ?? "").ToLowerInvariant()))}, so that stays as it says.");
            }
            await Navigation.PopAsync();
        });
        Fill();
        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = new Thickness(16, 8, 16, 40), Spacing = 10,
                Children = { day, fields, DeltaTheme.Secondary("What your watch or phone knows stays as it is. Empty a number you typed before to take it away."), save },
            },
        };
    }
}

/// <summary>Adding a workout no watch recorded.</summary>
public sealed class WorkoutPage : ContentPage
{
    public WorkoutPage(DeltaClient delta, string place)
    {
        Title = "Add a workout";
        this.Styled();
        static Entry Number() => new() { Keyboard = Keyboard.Numeric, FontSize = 16, MaxLength = 8 };
        var type = new Entry { Placeholder = "What was it? Running, yoga…", FontSize = 16, MaxLength = 60 };
        var day = new DateField("Day") { Day = DateOnly.FromDateTime(DateTime.Today), Latest = DateOnly.FromDateTime(DateTime.Today) };
        var time = new TimeField("Started", DateTime.Now.AddHours(-1).ToString("HH:mm", CultureInfo.InvariantCulture));
        var (minutes, miles, heart, calories) = (Number(), Number(), Number(), Number());
        static double? Read(Entry e) => double.TryParse(e.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : null;
        var save = DeltaTheme.SheetButton(Icons.Check, "Add workout", true, async () =>
        {
            if (string.IsNullOrWhiteSpace(type.Text) || day.Day is not { } on || !TimeOnly.TryParse(time.Value, CultureInfo.InvariantCulture, out var at) || Read(minutes) is not > 0)
            {
                await DeltaSheet.NoticeAsync("Something's missing", "It needs what it was, when it started, and how many minutes it took.");
                return;
            }
            if (new[] { miles, heart, calories }.Any(e => !string.IsNullOrWhiteSpace(e.Text) && Read(e) is null))
            {
                await DeltaSheet.NoticeAsync("Check that", "Miles, heart rate and calories are numbers.");
                return;
            }
            var start = new DateTimeOffset(on.ToDateTime(at, DateTimeKind.Local));
            JsonObject row = [];
            if (!await GoalUi.TryAsync("Couldn't add it", async () => row = await delta.ActionAsync(place, HttpMethod.Post, "/health/workouts", new JsonObject
                {
                    ["activityType"] = type.Text.Trim(), ["start"] = start.ToString("O", CultureInfo.InvariantCulture), ["durationMinutes"] = Read(minutes),
                    ["distanceMeters"] = Read(miles) * WellnessForm.Mile, ["avgHr"] = Read(heart) is { } h ? (int)Math.Round(h) : null,
                    ["calories"] = Read(calories) is { } c ? (int)Math.Round(c) : null,
                })))
            {
                return;
            }
            if ((string?)row["source"] is { } source && source != "manual")
            {
                await DeltaSheet.NoticeAsync("Already there", $"{WellnessForm.SourceName(source)} already has that one, so it isn't added twice.");
            }
            await Navigation.PopAsync();
        });
        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = new Thickness(16, 8, 16, 40), Spacing = 10,
                Children =
                {
                    DeltaTheme.Field(type), day, time, DeltaTheme.Secondary("Minutes"), DeltaTheme.Field(minutes), DeltaTheme.Secondary("Miles (optional)"), DeltaTheme.Field(miles),
                    DeltaTheme.Secondary("Average heart rate (optional)"), DeltaTheme.Field(heart), DeltaTheme.Secondary("Calories (optional)"), DeltaTheme.Field(calories), save,
                },
            },
        };
    }
}

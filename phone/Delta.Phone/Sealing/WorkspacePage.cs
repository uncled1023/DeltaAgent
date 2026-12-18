using System.Text.Json.Nodes;
using Delta.Sealing;
using Delta.Phone.Assistant;

namespace Delta.Phone.Sealing;

/// <summary>
/// One workspace's page (Settings → Workspaces, docs/orchestrator.md "Settings, as pages"): its state, connectors, model,
/// what flows to and from it, attention, desks, and Remove. The same as the website's. What's set up on the workspace (its
/// key, model, desks) goes to it sealed from this phone; what flows is signed here.
/// </summary>
public sealed class WorkspacePage : ContentPage
{
    private static readonly Dictionary<string, string> Engine = new()
    {
        ["running"] = "Running",
        ["no-key"] = "Waiting for a model key",
        ["nothing-connected"] = "Nothing connected yet",
        ["held"] = "Held until its data moves from Delta",
    };

    // The same choices as the website's (settings.js).
    private static readonly (string Value, string Label)[] Out =
        [("full", "Everything, in full (Open)"), ("cleaned", "Structure and cleaned answers"), ("structure", "Structure only: times, kinds, counts")];
    private static readonly (string Value, string Label)[] Crossing =
        [("busy", "Nothing: only that it answered"), ("labels", "A short label"), ("answers", "A short cleaned answer")];
    private static readonly (string Value, string Label)[] Actions =
        [("read", "Answer only"), ("draft", "Draft things for you to send"), ("act", "Act after asking you")];
    private static readonly (string Value, string Label)[] In =
    [
        ("busy", "Your busy times"), ("howIWork", "How I work"), ("titles", "Event titles"), ("aboutYou", "About you"),
        ("directory", "The directory (who’s who)"), ("loops", "Your open loops (to link its own to)"),
        ("rules", "How to spot your items (rules learned from the Open workspaces)"),
    ];
    private static readonly (string Value, string Label)[] Attention =
        [("interrupt", "Interrupt when it can’t wait"), ("nudge", "At most a nudge, within the caps"), ("quiet", "Never buzz: only quietly, in the app")];

    private readonly string _name;
    private readonly VerticalStackLayout _layout = new() { Padding = new Thickness(16, 12, 16, 40), Spacing = 12 };
    private readonly Label _engine = DeltaTheme.Secondary("…", 13);
    private readonly VerticalStackLayout _model = new() { Spacing = 8 };
    private readonly VerticalStackLayout _desks = new() { Spacing = 8 };

    public WorkspacePage(string name)
    {
        _name = name;
        Title = Workspaces.Name(name);
        this.Styled();
        Content = new ScrollView { Content = _layout };
    }

    private static DeltaClient Delta => IPlatformApplication.Current!.Services.GetRequiredService<DeltaClient>();

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        _layout.Children.Clear();
        _layout.Children.Add(new LoadingView());
        IReadOnlyList<WorkspaceInfo> list;
        SealStatus status;
        JsonObject delta;
        try
        {
            (list, status, delta) = (await Delta.GetWorkspacesAsync(), await Sealed.StatusAsync(), await Delta.GetDeltaSettingsAsync());
        }
        catch (Exception ex)
        {
            Show(TripUi.Note($"Couldn't ask Delta: {ex.Message}"));
            return;
        }
        if (list.FirstOrDefault(w => w.Name == _name) is not { } w)
        {
            Show(TripUi.Note($"There's no {Workspaces.Name(_name)} workspace here. It may have been removed."));
            return;
        }
        // Worked out here, not taken from Delta: compared with what the workspace's own machine shows.
        var fingerprint = SealFormat.WorkspaceFingerprint(w.Name, w.SignPub);
        var entry = status.Workspaces.FirstOrDefault(x => x.Name == _name);
        var approved = status.OwnerPub is { } owner && entry.Name is not null
            && SealFormat.WorkspaceApproved(entry.Name, entry.SignPub, entry.Approval, status.Valid, owner);
        var can = status.Approved;

        var views = new List<View>();
        var state = new VerticalStackLayout { Spacing = 0 };
        state.Children.Add(DeltaTheme.Row(Icons.Cloud, w.Online ? "Connected" : "Out of touch",
            w.Online ? "connected" : w.LastSeen is { } seen ? $"last there {seen.ToLocalTime():MMM d, h:mm tt}" : "never connected"));
        state.Children.Add(DeltaTheme.Divider());
        state.Children.Add(DeltaTheme.Row(Icons.Lock, "Its identity", fingerprint, approved
            ? DeltaTheme.Chip("Approved", DeltaTheme.SuccessSoft, DeltaTheme.Success)
            : DeltaTheme.Chip("Waiting", DeltaTheme.WarningSoft, DeltaTheme.Warning)));
        if (can && !approved)
        {
            state.Children.Add(Button("Approve", true, () => ApproveAsync(w, fingerprint)));
        }
        state.Children.Add(DeltaTheme.Divider());
        state.Children.Add(DeltaTheme.Row(Icons.Bolt, "Its engine", null, _engine));
        state.Children.Add(DeltaTheme.Divider());
        state.Children.Add(DeltaTheme.Row(Icons.History, "What crossed", "Its log, a day at a time", onTap: () => Navigation.PushAsync(new WorkspaceAuditPage(_name))));
        if (await HostedStateAsync() is { } hosted)
        {
            state.Children.Add(DeltaTheme.Divider());
            AddHosted(state, hosted, can);
        }
        views.AddRange(Section("State", state));

        var ready = can && approved;
        views.AddRange(Section("Connectors", ready
            ? DeltaTheme.Row(Icons.Home, "Connectors", "Home Assistant, mail, Monarch, the message bridges, Maps, a local model",
                onTap: () => Navigation.PushAsync(new WorkspaceConnectorsPage(_name)))
            : Why(can)));
        views.AddRange(Section("Model", ready ? _model : Why(can)));
        views.AddRange(Section("What flows", Flow(w, can)));
        views.AddRange(Section("Attention", AttentionChoice(delta)));
        views.AddRange(Section("Desks", ready ? _desks : Why(can)));
        // Removing one is the website's (the account's), like pairing one.
        views.AddRange(Section("Remove",
            DeltaTheme.Secondary($"On Delta's website: Settings → Workspaces → {Workspaces.Name(_name)} → Remove. Its pairing ends, and Delta forgets its identity, settings and the {w.SealedItems} item(s) it sent. Its own data stays on its machine.", 13)));
        Show([.. views]);

        if (!ready)
        {
            _engine.Text = "—";
            return;
        }
        _model.Children.Clear();
        _model.Children.Add(new LoadingView());
        _desks.Children.Clear();
        try
        {
            Draw(await AskAsync(new JsonObject { ["op"] = "connectors" }));
        }
        catch (Exception ex)
        {
            _engine.Text = "Not answering";
            _model.Children.Clear();
            _model.Children.Add(TripUi.Note($"Couldn't ask {Workspaces.Name(_name)}: {ex.Message}"));
        }
    }

    private View Why(bool can) => TripUi.Note(can ? $"Approve {Workspaces.Name(_name)} first (State, above)." : "Approve this phone under Encryption to set this up here.");

    private void Show(params View[] views)
    {
        _layout.Children.Clear();
        foreach (var v in views)
        {
            _layout.Children.Add(v);
        }
    }

    /// <summary>Its service's state when Delta Host runs it on the server; null when it runs elsewhere (or Host isn't there).</summary>
    private async Task<string?> HostedStateAsync()
    {
        try
        {
            return (await Delta.GetHostAsync()).StateOf(_name);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>On this server: the service's state, and starting or stopping it (signed here, for Delta Host).</summary>
    private void AddHosted(VerticalStackLayout state, string hosted, bool can)
    {
        var running = hosted == "running";
        state.Children.Add(DeltaTheme.Row(Icons.Home, "On the server", "Delta Host runs it there", running
            ? DeltaTheme.Chip("Running", DeltaTheme.SuccessSoft, DeltaTheme.Success)
            : DeltaTheme.Chip(char.ToUpperInvariant(hosted[0]) + hosted[1..], DeltaTheme.WarningSoft, DeltaTheme.Warning)));
        if (!can)
        {
            return;
        }
        state.Children.Add(Button(running ? "Stop it" : "Start it", false, async () =>
        {
            if (running && !await DisplayAlert($"Stop {Workspaces.Name(_name)}?", "It stops reading and answering until you start it again. Its data stays.", "Stop", "Cancel"))
            {
                return;
            }
            try
            {
                await Sealed.AskHostAsync(running ? "stop" : "start", _name);
                await LoadAsync();
            }
            catch (Exception ex)
            {
                await DisplayAlert("Delta Host", $"Couldn't {(running ? "stop" : "start")} it: {ex.Message}", "OK");
            }
        }));
    }

    private static View[] Section(string title, params View[] content)
    {
        var stack = new VerticalStackLayout { Spacing = 8 };
        foreach (var c in content)
        {
            stack.Children.Add(c);
        }
        return [DeltaTheme.SectionLabel(title), DeltaTheme.Card(stack)];
    }

    private static DeltaButton Button(string text, bool primary, Func<Task> onTap)
    {
        var button = new DeltaButton(text, primary, compact: true);
        button.Clicked += async (_, _) => await onTap();
        return button;
    }

    private static ChoiceField Choice(string title, (string Value, string Label)[] choices, string? value)
    {
        var field = new ChoiceField(title) { ItemsSource = [.. choices.Select(c => c.Label)] };
        field.SelectedIndex = Math.Max(0, Array.FindIndex(choices, c => c.Value == value));
        return field;
    }

    private async Task<JsonObject> AskAsync(JsonObject request)
    {
        var reply = await Sealed.SetupAsync(_name, request);
        if (reply["ok"]?.GetValue<bool>() != true)
        {
            throw new InvalidOperationException((string?)reply["error"] ?? "The workspace refused.");
        }
        return reply;
    }

    /// <summary>What the workspace said about itself: its engine, model and desks.</summary>
    private void Draw(JsonObject d)
    {
        var engine = (string?)d["engine"] ?? "";
        _engine.Text = Engine.GetValueOrDefault(engine, engine);
        DrawModel(d);
        DrawDesks(d);
    }

    // Its model account: its own key (billed apart from Delta's), what it answers and cleans with, its background budget.
    private void DrawModel(JsonObject d)
    {
        var models = (d["models"] as JsonArray ?? []).OfType<JsonObject>().Select(m => ((string?)m["model"] ?? "", (string?)m["label"] ?? "")).ToArray();
        var answers = Choice("Answers with", models, (string?)d["model"]);
        var cleans = Choice("Cleans with", models, (string?)d["cleanerModel"]);
        var budget = new Entry { Keyboard = Keyboard.Numeric, Placeholder = "The same as Delta’s", Text = ((long?)d["budget"])?.ToString() ?? "" };
        var key = new Entry { IsPassword = true, Placeholder = "sk-ant-…" };
        var hasKey = d["key"]?.GetValue<bool>() == true;
        _model.Children.Clear();
        _model.Children.Add(DeltaTheme.Row(Icons.Lightbulb, "Claude account", (string?)d["foundry"]?["problem"] is { } problem ? problem : !hasKey ? "None yet: it can't read or answer without one"
            : d["foundry"] is JsonObject cc && cc["claudeCode"]?.GetValue<bool>() == true
                ? (string?)cc["problem"] ?? $"Microsoft Foundry, as Claude Code on its computer is set up: {(string?)cc["resource"]}, {(string?)cc["signIn"]}"
            : d["foundry"] is JsonObject on
                ? $"Microsoft Foundry: {(string?)on["resource"]}, {(on["account"]?.GetValue<bool>() == true ? "signed in with its computer's Azure account" : "with an API key")}"
                : "Its own Anthropic key, billed apart from Delta"));
        DrawAccount(d["foundry"] as JsonObject, hasKey, key);
        _model.Children.Add(DeltaTheme.Secondary($"What {Workspaces.Name(_name)} answers Delta and you with, and what checks an answer is clean before it reaches Delta.", 12));
        _model.Children.Add(answers);
        _model.Children.Add(cleans);
        _model.Children.Add(DeltaTheme.Secondary("Background reading, tokens a day: its mail, notes and checks pause until midnight past it. Empty: the same as Delta’s.", 12));
        _model.Children.Add(DeltaTheme.Field(budget));
        _model.Children.Add(Button("Save", true, async () =>
        {
            long? tokens = null;
            if (!string.IsNullOrWhiteSpace(budget.Text))
            {
                if (!long.TryParse(budget.Text.Trim(), out var t) || t < 0)
                {
                    await DisplayAlert("Budget", "A number of tokens a day, or empty for Delta's.", "OK");
                    return;
                }
                tokens = t;
            }
            await SaveAsync(new JsonObject
            {
                ["op"] = "model-save", ["model"] = models[Math.Max(0, answers.SelectedIndex)].Item1, ["cleaner"] = models[Math.Max(0, cleans.SelectedIndex)].Item1,
                ["budget"] = tokens,
            }, "Its model");
        }));
    }

    // Its Claude account: an Anthropic key of its own, or a company's Microsoft Foundry (with a key, or its computer's Azure sign-in).
    private void DrawAccount(JsonObject? f, bool hasKey, Entry key)
    {
        var fromClaudeCode = f?["claudeCode"]?.GetValue<bool>() == true;
        var service = Choice("Service", [("anthropic", "Anthropic"), ("foundry", "Microsoft Foundry (a company’s Azure)"), ("claudecode", "Use its computer’s Claude Code settings (Foundry)")],
            f is null ? "anthropic" : fromClaudeCode ? "claudecode" : "foundry");
        var account = f?["account"]?.GetValue<bool>() == true;
        var resource = new Entry { Placeholder = "https://….services.ai.azure.com", Text = (string?)f?["resource"] ?? "", Keyboard = Keyboard.Url };
        var signIn = Choice("Sign in", [("key", "With an API key"), ("account", "With the Azure account on its computer")], account ? "account" : "key");
        var azureKey = new Entry { IsPassword = true, Placeholder = f is not null && !account ? "API key (empty keeps the one it has)" : "API key" };
        Entry Named(string model, string usual) => new() { Placeholder = $"What {model} is deployed as", Text = f is null ? usual : (string?)f[model.ToLowerInvariant()] ?? "", Keyboard = Keyboard.Plain };
        var (haiku, sonnet, opus) = (Named("Haiku", "claude-haiku-5-5"), Named("Sonnet", "claude-sonnet-5-5"), Named("Opus", "claude-opus-5-5"));
        var azureKeyField = DeltaTheme.Field(azureKey);
        var accountHint = DeltaTheme.Secondary($"Sign in on {Workspaces.Name(_name)}'s computer first: az login, or Visual Studio.", 12);
        var anthropic = new VerticalStackLayout
        {
            Spacing = 8,
            Children =
            {
                DeltaTheme.Field(key),
                Button(hasKey && f is null ? "Replace the key" : "Set the key", false, () => SaveAsync(new JsonObject { ["op"] = "set-key", ["key"] = key.Text?.Trim() }, "The key")),
            },
        };
        var foundry = new VerticalStackLayout
        {
            Spacing = 8,
            Children =
            {
                DeltaTheme.Secondary("The Foundry resource: its name, or its address from the Foundry page.", 12), DeltaTheme.Field(resource),
                signIn, azureKeyField, accountHint,
                DeltaTheme.Secondary("What Haiku, Sonnet and Opus are deployed as, in that order (Foundry → Deployments). Empty one that isn't deployed: another one does its work.", 12),
                DeltaTheme.Field(haiku), DeltaTheme.Field(sonnet), DeltaTheme.Field(opus),
                Button("Use Foundry", false, () => SaveAsync(new JsonObject
                {
                    ["op"] = "foundry-save", ["resource"] = resource.Text?.Trim(), ["account"] = signIn.SelectedIndex == 1,
                    ["key"] = signIn.SelectedIndex == 1 ? null : azureKey.Text?.Trim(),
                    ["haiku"] = haiku.Text?.Trim(), ["sonnet"] = sonnet.Text?.Trim(), ["opus"] = opus.Text?.Trim(),
                }, "Its Claude account")),
            },
        };
        var claudeCode = new VerticalStackLayout
        {
            Spacing = 8,
            Children =
            {
                DeltaTheme.Secondary($"{Workspaces.Name(_name)} uses Microsoft Foundry the way Claude Code on its computer does: the same resource, sign-in and deployments, read from there each time. Nothing is copied.", 12),
                Button("Use Claude Code's settings", false, () => SaveAsync(new JsonObject { ["op"] = "foundry-save", ["claudeCode"] = true }, "Its Claude account")),
            },
        };
        void Show()
        {
            foundry.IsVisible = service.SelectedIndex == 1;
            claudeCode.IsVisible = service.SelectedIndex == 2;
            anthropic.IsVisible = service.SelectedIndex == 0;
            accountHint.IsVisible = signIn.SelectedIndex == 1;
            azureKeyField.IsVisible = !accountHint.IsVisible;
        }
        service.SelectedIndexChanged += (_, _) => Show();
        signIn.SelectedIndexChanged += (_, _) => Show();
        Show();
        _model.Children.Add(service);
        _model.Children.Add(anthropic);
        _model.Children.Add(foundry);
        _model.Children.Add(claudeCode);
    }

    // The desks it runs on its own data (those that read every workspace, the daily review, are Delta's).
    private void DrawDesks(JsonObject d)
    {
        var desks = (d["desks"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(x => ((string?)x["name"] ?? "", (string?)x["title"] ?? (string?)x["name"] ?? "", new Switch { IsToggled = x["on"]?.GetValue<bool>() == true })).ToList();
        _desks.Children.Clear();
        _desks.Children.Add(DeltaTheme.Secondary($"The desks {Workspaces.Name(_name)} runs on its own data, each a specialist that watches one area.", 12));
        if (desks.Count == 0)
        {
            _desks.Children.Add(TripUi.Note("There are no desks it can run."));
            return;
        }
        foreach (var (_, title, on) in desks)
        {
            _desks.Children.Add(DeltaTheme.SwitchRow(on, title));
        }
        _desks.Children.Add(Button("Save", true, () => SaveAsync(new JsonObject
        {
            ["op"] = "desks-save", ["desks"] = new JsonArray([.. desks.Where(x => x.Item3.IsToggled).Select(x => (JsonNode)x.Item1)]),
        }, "Its desks")));
    }

    private async Task SaveAsync(JsonObject request, string what)
    {
        try
        {
            Draw(await AskAsync(request));
            await DisplayAlert(what, $"Saved. {Workspaces.Name(_name)} restarts to use it.", "OK");
        }
        catch (Exception ex)
        {
            await DisplayAlert(what, $"Couldn't save it: {ex.Message}", "OK");
        }
    }

    /// <summary>What flows to and from it, signed by this phone.</summary>
    private View Flow(WorkspaceInfo w, bool can)
    {
        var s = w.Settings;
        var stack = new VerticalStackLayout { Spacing = 8 };
        var outValue = (string?)s["out"] ?? "cleaned";
        var outChoice = Choice("What reaches Delta", Out, outValue);
        var crossing = Choice("What Delta's model may read", Crossing, (string?)s["crossing"] ?? "labels");
        var actions = Choice("What it may do", Actions, (string?)s["actions"] ?? "read");
        var incoming = s["in"] is JsonArray given ? given.Select(x => (string?)x).OfType<string>().ToHashSet()
            : outValue == "full" ? In.Select(i => i.Value).ToHashSet() : ["busy", "howIWork", "rules"];
        var localIn = (s["localIn"] as JsonArray ?? []).Select(x => (string?)x).OfType<string>().ToHashSet();
        var ins = In.Select(i => (i.Value, i.Label, Switch: new Switch { IsToggled = incoming.Contains(i.Value), IsEnabled = can })).ToList();
        var locals = In.Select(i => (i.Value, i.Label, Switch: new Switch { IsToggled = localIn.Contains(i.Value), IsEnabled = can })).ToList();
        var names = new Editor { AutoSize = EditorAutoSizeOption.TextChanges, Placeholder = "One per line: coworkers, internal projects and tools", IsEnabled = can,
            Text = string.Join('\n', (s["names"] as JsonArray ?? []).Select(n => (string?)n)) };
        var speak = new Switch { IsToggled = s["speak"]?.GetValue<bool>() == true, IsEnabled = can };
        // How long Delta keeps its sealed items: no limit (the default), or a number of days.
        var forever = new Switch { IsToggled = s["keepDays"] is null, IsEnabled = can };
        var keep = new Entry { Keyboard = Keyboard.Numeric, Text = ((int?)s["keepDays"] ?? 30).ToString(), IsEnabled = can };
        // The days only matter with a limit: shown only then.
        var daysLabel = DeltaTheme.Secondary("For this many days after each was sent:", 12);
        var daysField = DeltaTheme.Field(keep);
        void ShowDays() => daysLabel.IsVisible = daysField.IsVisible = !forever.IsToggled;
        forever.Toggled += (_, _) => ShowDays();
        ShowDays();
        foreach (var c in new View[] { outChoice, crossing, actions })
        {
            c.IsEnabled = can;
        }

        stack.Children.Add(DeltaTheme.Secondary(can ? "Saved with this phone's signature. The workspace takes a change that lets more reach Delta's model only when an approved device signed it."
            : "Approve this phone under Encryption to change these here.", 12));
        stack.Children.Add(outChoice);
        stack.Children.Add(DeltaTheme.Secondary("Open: its items are as plain to Delta as your own. Otherwise what isn’t structure goes only to your devices, encrypted.", 12));
        stack.Children.Add(crossing);
        stack.Children.Add(DeltaTheme.SectionLabel("What comes in from your other workspaces"));
        foreach (var i in ins)
        {
            stack.Children.Add(DeltaTheme.SwitchRow(i.Switch, i.Label));
        }
        stack.Children.Add(DeltaTheme.SectionLabel("What may come in for its local model only"));
        stack.Children.Add(DeltaTheme.Secondary("Only if it has a local model (Connectors). Never reaches the account its cloud model runs on.", 12));
        foreach (var i in locals)
        {
            stack.Children.Add(DeltaTheme.SwitchRow(i.Switch, i.Label));
        }
        stack.Children.Add(DeltaTheme.SectionLabel("Names that may cross"));
        stack.Children.Add(DeltaTheme.Field(names));
        stack.Children.Add(DeltaTheme.Secondary("Any other name holds the answer back from Delta.", 12));
        stack.Children.Add(actions);
        stack.Children.Add(DeltaTheme.SwitchRow(speak, $"Speak its content aloud on the phone and watch (otherwise \"a {_name} item\")"));
        stack.Children.Add(DeltaTheme.SwitchRow(forever, "Keep its items on Delta with no limit"));
        stack.Children.Add(daysLabel);
        stack.Children.Add(daysField);
        if (!can)
        {
            return stack;
        }
        stack.Children.Add(Button("Save", true, async () =>
        {
            var settings = (JsonObject)s.DeepClone();  // anything not shown here stays as it was
            settings["out"] = Out[Math.Max(0, outChoice.SelectedIndex)].Value;
            settings["in"] = new JsonArray([.. ins.Where(i => i.Switch.IsToggled).Select(i => (JsonNode)i.Value)]);
            settings["localIn"] = locals.Any(i => i.Switch.IsToggled) ? new JsonArray([.. locals.Where(i => i.Switch.IsToggled).Select(i => (JsonNode)i.Value)]) : null;
            settings["crossing"] = Crossing[Math.Max(0, crossing.SelectedIndex)].Value;
            settings["names"] = new JsonArray([.. (names.Text ?? "").Split('\n').Select(n => n.Trim()).Where(n => n.Length > 0).Select(n => (JsonNode)n)]);
            settings["actions"] = Actions[Math.Max(0, actions.SelectedIndex)].Value;
            settings["speak"] = speak.IsToggled;
            settings["keepDays"] = forever.IsToggled ? null : Math.Clamp(int.TryParse(keep.Text, out var days) ? days : 30, 1, 365);
            try
            {
                await Sealed.SaveWorkspaceSettingsAsync(_name, settings);
                await DisplayAlert("What flows", "Saved. The workspace picks them up within a few minutes.", "OK");
                await LoadAsync();
            }
            catch (Exception ex)
            {
                await DisplayAlert("What flows", $"Couldn't save them: {ex.Message}", "OK");
            }
        }));
        return stack;
    }

    /// <summary>How much it may interrupt; Delta applies it to what the workspace hands it.</summary>
    private View AttentionChoice(JsonObject delta)
    {
        var level = Choice("Attention", Attention, (string?)delta["attention"]?[_name] ?? "interrupt");
        level.SelectedIndexChanged += async (_, _) =>
        {
            try
            {
                await Delta.SaveDeltaSettingsAsync(new JsonObject { ["attention"] = new JsonObject { [_name] = Attention[Math.Max(0, level.SelectedIndex)].Value } });
            }
            catch (Exception ex)
            {
                await DisplayAlert("Attention", $"Couldn't save it: {ex.Message}", "OK");
            }
        };
        return new VerticalStackLayout
        {
            Spacing = 8,
            Children =
            {
                DeltaTheme.Secondary($"What {Workspaces.Name(_name)} may do to get your attention. An interrupt is for what can't wait (a flight within hours changed). Nudges go through the caps: {(int?)delta["dailyNudgeBudget"]} a day from every workspace together, none from {(string?)delta["quietStart"]} to {(string?)delta["quietEnd"]}.", 12),
                level,
            },
        };
    }

    private async Task ApproveAsync(WorkspaceInfo w, string fingerprint)
    {
        if (!await DisplayAlert($"Approve {Workspaces.Name(w.Name)}?",
                $"Only if, on its machine, its window (DeltaWorkspace.exe) or Delta.Agent.exe workspace --name {w.Name} status shows exactly {fingerprint}. Approved, it can send content to your devices.",
                "It matches: approve", "Cancel"))
        {
            return;
        }
        try
        {
            await Sealed.ApproveWorkspaceAsync(w.Name, w.SignPub);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            await DisplayAlert("Approve", $"Couldn't approve it: {ex.Message}", "OK");
        }
    }
}

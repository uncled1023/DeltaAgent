using System.Text.Json.Nodes;
using Delta.Phone.Assistant;

namespace Delta.Phone.Sealing;

/// <summary>
/// A workspace's connectors (docs/orchestrator.md, "Connectors"), set up from here, never on its machine: each request is
/// encrypted on this phone for the workspace and signed, so the passwords and tokens in it pass through Delta unread. The
/// workspace tries each before keeping it, answers encrypted for the user's devices, and restarts to use it.
/// </summary>
public sealed class WorkspaceConnectorsPage : ContentPage
{
    private static readonly Dictionary<string, string> Engine = new()
    {
        ["running"] = "Running",
        ["no-key"] = "Waiting for a model key",
        ["nothing-connected"] = "Nothing connected yet",
        ["held"] = "Held until its data moves from Delta",
    };

    private readonly string _workspace;
    private readonly VerticalStackLayout _content = new() { Padding = new Thickness(16, 8, 16, 40), Spacing = 12 };
    private JsonObject? _shown;

    public WorkspaceConnectorsPage(string workspace)
    {
        _workspace = workspace;
        Title = $"Connectors: {Workspaces.Name(workspace)}";
        this.Styled();
        _content.Children.Add(new LoadingView());
        var refresh = new RefreshView { Content = new ScrollView { Content = _content } };
        refresh.Refreshing += async (_, _) =>
        {
            await LoadAsync();
            refresh.IsRefreshing = false;
        };
        Content = refresh;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (_shown is null)
        {
            await LoadAsync();
        }
    }

    /// <summary>One request, sealed for the workspace: its answer, or an exception saying why not.</summary>
    internal async Task<JsonObject> AskAsync(JsonObject request)
    {
        var reply = await Sealed.SetupAsync(_workspace, request);
        if (reply["ok"]?.GetValue<bool>() != true)
        {
            throw new InvalidOperationException((string?)reply["error"] ?? "The workspace refused.");
        }
        return reply;
    }

    private async Task LoadAsync()
    {
        try
        {
            Draw(await AskAsync(new JsonObject { ["op"] = "connectors" }));
        }
        catch (Exception ex)
        {
            _content.Children.Clear();
            _content.Children.Add(TripUi.Note($"Couldn't ask {Workspaces.Name(_workspace)}: {ex.Message}"));
        }
    }

    internal void Draw(JsonObject d)
    {
        _shown = d;
        var name = Workspaces.Name(_workspace);
        _content.Children.Clear();
        var engine = (string?)d["engine"] ?? "";
        _content.Children.Add(TripUi.Note($"{Engine.GetValueOrDefault(engine, engine)}. What you type here is encrypted for {name} on this phone; Delta passes it on unread. After a change, {name} restarts to use it."));

        var list = new VerticalStackLayout { Spacing = 0 };

        // Its program, where it updates itself from Delta (the workspace for another computer): a new version waits for a yes.
        if (d["update"] is JsonObject up)
        {
            var ready = (string?)up["ready"];
            var auto = (string?)up["mode"] == "auto";
            list.Children.Add(DeltaTheme.Row(Icons.Refresh, $"{name}'s program", ready is null
                ? $"Version {(string?)up["running"]} · up to date{((string?)up["problem"] is { } p ? $" (last check: {p})" : "")}"
                : $"Version {(string?)up["running"]} · version {ready} is ready, checked and signed by your Delta. Tap to put it in",
                onTap: ready is null ? () => UpdateAsync("update-check") : () => UpdateApplyAsync(ready)));
            list.Children.Add(Small(auto ? "Ask me before a new version goes in" : "Put new versions in by themselves",
                () => UpdateAsync("update-mode", auto ? "ask" : "auto")));
            list.Children.Add(DeltaTheme.Divider());
        }

        var ha = d["homeAssistant"] as JsonObject;
        list.Children.Add(DeltaTheme.Row(Icons.Home, "Home Assistant", ha is null ? "Not connected" : $"{(string?)ha["url"]} · {Summary(ha)}",
            onTap: () => HomeAssistantAsync(ha)));
        if (ha is not null)
        {
            list.Children.Add(Small("Remove Home Assistant", () => RemoveAsync("Home Assistant", new JsonObject { ["op"] = "ha-remove" })));
        }
        list.Children.Add(DeltaTheme.Divider());

        // A company's Google Workspace, read live through Google's own servers.
        var google = d["google"] as JsonObject;
        var googleWeb = (string?)google?["kind"] == "web";
        list.Children.Add(DeltaTheme.Row(google?["needs"] is not null ? Icons.Warning : Icons.Cloud, "Google", google is null
            ? "Not connected: Gmail, Calendar, Drive and Docs of a work account, read only. Tap to sign in"
            : google["needs"] is not null ? $"{(string?)google["account"]} · Google stopped taking its sign-in. Tap to sign in again"
            : $"{(string?)google["account"]} · Gmail, Calendar, Drive and Docs, read only and read live. Tap to sign in again",
            onTap: () => google is null ? GoogleAsync(null) : GoogleAgainAsync()));
        if (google is not null)
        {
            list.Children.Add(Small("Change its client", () => GoogleAsync((string?)google["kind"])));
            list.Children.Add(Small("Check what it can read", () => GoogleCheckAsync(fromButton: true)));
            list.Children.Add(Small("Sign out of Google", () => RemoveAsync("the Google account", new JsonObject { ["op"] = "google-remove" })));
        }
        list.Children.Add(DeltaTheme.Divider());

        // Calendars read from their secret iCal address (no Home Assistant needed).
        foreach (var c in (d["ical"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var calendar = (string?)c["name"] ?? "";
            var whose = (string?)c["whose"] ?? "mine";
            list.Children.Add(DeltaTheme.Row(Icons.Event, $"Calendar: {calendar}", $"From its iCal address, read only · {WhoseText(whose)}", onTap: () => IcalAsync(c)));
            list.Children.Add(Small($"Remove the {calendar} calendar", () => RemoveAsync($"the {calendar} calendar", new JsonObject { ["op"] = "ical-remove", ["name"] = calendar })));
            list.Children.Add(DeltaTheme.Divider());
        }
        list.Children.Add(Small("Add a calendar (its iCal address)", () => IcalAsync(null)));
        list.Children.Add(DeltaTheme.Divider());

        // The user's own calendars, shared at home: filled in when Delta says there are any (they may be slow to answer).
        var sharing = new VerticalStackLayout { Spacing = 0 };
        list.Children.Add(sharing);
        _ = AddSharingAsync(sharing);

        foreach (var m in (d["mail"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var mailbox = (string?)m["name"] ?? "";
            var address = (string?)m["address"] ?? "";
            var folders = string.Join(", ", (m["folders"] as JsonArray ?? []).Select(f => (string?)f));
            list.Children.Add(DeltaTheme.Row(Icons.Mail, $"Mail: {mailbox}", $"{address} · {(string?)m["imapHost"]} · {folders}", onTap: () => MailAsync(m)));
            list.Children.Add(Small("Folders", () => FoldersAsync(mailbox, address)));
            list.Children.Add(Small($"Remove {address}", () => RemoveAsync($"the {address} mailbox", new JsonObject { ["op"] = "mail-remove", ["name"] = mailbox })));
            list.Children.Add(DeltaTheme.Divider());
        }

        var monarch = d["monarch"]?.GetValue<bool>() == true;
        var some = (d["monarchAccounts"] as JsonArray)?.Count;
        list.Children.Add(DeltaTheme.Row(Icons.Money, "Monarch", !monarch ? "Not connected: tap to sign in"
            : some is { } n ? $"Finances, read-only: {(n == 1 ? "1 account" : $"{n} accounts")} (not the budget). Tap to sign in again"
            : "Finances, read-only: every account and the budget. Tap to sign in again", onTap: MonarchAsync));
        if (monarch)
        {
            list.Children.Add(Small("Accounts", MonarchAccountsAsync));
            list.Children.Add(Small("Remove Monarch", () => RemoveAsync("Monarch", new JsonObject { ["op"] = "monarch-remove" })));
        }
        list.Children.Add(DeltaTheme.Divider());

        var bridge = d["bridge"]?.GetValue<bool>() == true;
        list.Children.Add(DeltaTheme.Row(Icons.Sms, "Message bridges", bridge
            ? "Google Messages and Messenger from this machine's bridge come here, not to Delta"
            : "Not connected: Google Messages and Messenger go to Delta", onTap: bridge ? BridgeStatusAsync : ConnectBridgeAsync));
        if (bridge)
        {
            list.Children.Add(Small("Re-pair Google Messages", PairAsync));
            list.Children.Add(Small("Log in to Messenger", () => Navigation.PushAsync(new MessengerLoginPage(async cookies =>
            {
                var body = new JsonObject();
                foreach (var (k, v) in cookies)
                {
                    body[k] = v;
                }
                var reply = await AskAsync(new JsonObject { ["op"] = "bridge-messenger", ["cookies"] = body });
                return (string?)reply["account"] ?? "";
            }, $"The {name} workspace"))));
            list.Children.Add(Small("Remove the message bridges", () => RemoveAsync("the message bridges",
                new JsonObject { ["op"] = "bridge-remove" })));
        }
        list.Children.Add(DeltaTheme.Divider());

        var maps = d["maps"]?.GetValue<bool>() == true;
        list.Children.Add(DeltaTheme.Row(Icons.Car, "Google Maps", maps ? "Travel times with traffic" : "Not set: travel times without traffic", onTap: MapsAsync));
        if (maps)
        {
            list.Children.Add(Small("Remove the Maps key", () => RemoveAsync("the Maps key", new JsonObject { ["op"] = "maps-remove" })));
        }
        list.Children.Add(DeltaTheme.Divider());

        var local = d["localModel"] as JsonObject;
        var sealedWorkspace = d["sealed"]?.GetValue<bool>() == true;
        list.Children.Add(DeltaTheme.Row(Icons.Bolt, "Local model", local is null
            ? $"None: everything runs on {Workspaces.Name(_workspace)}'s cloud model. Tap to set one up"
            : $"{(string?)local["model"]} at {(string?)local["url"]}: jobs carrying what only it may see run here", onTap: () => LocalModelAsync(local, sealedWorkspace)));
        if (local is not null)
        {
            list.Children.Add(Small("Remove the local model", () => RemoveAsync("the local model", new JsonObject { ["op"] = "local-remove" })));
        }
        _content.Children.Add(DeltaTheme.Card(list));
        _content.Children.Add(DeltaTheme.SheetButton(Icons.Add, "Add a mailbox", false, () => MailAsync(null)));
    }

    private static string Summary(JsonObject ha)
    {
        var parts = new List<string>();
        if ((ha["calendars"] as JsonArray)?.Count is > 0 and var mine)
        {
            parts.Add($"{mine} of your calendars");
        }
        if (ha["shared"] is JsonObject { Count: > 0 } shared)
        {
            parts.Add($"calendars of {string.Join(", ", shared.Select(x => x.Key))}");
        }
        if ((ha["birthdays"] as JsonArray)?.Count > 0)
        {
            parts.Add("birthdays");
        }
        if (ha["todos"] is JsonObject { Count: > 0 } todos)
        {
            parts.Add($"to-do lists {string.Join(", ", todos.Select(x => x.Key))}");
        }
        if ((ha["people"] as JsonArray)?.Count is > 0 and var followed)
        {
            parts.Add(followed == 1 ? "1 person followed" : $"{followed} people followed");
        }
        if (ha["homeControl"]?.GetValue<bool>() == true)
        {
            parts.Add("runs the house");
        }
        if ((string?)ha["shoppingInbox"] is { Length: > 0 } shopping)
        {
            parts.Add($"shopping from {shopping}");
        }
        return string.Join(" · ", parts);
    }

    private async Task UpdateAsync(string op, string? mode = null)
    {
        try
        {
            Draw(await AskAsync(new JsonObject { ["op"] = op, ["mode"] = mode }));
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Updates", ex.Message, "OK");
        }
    }

    private async Task UpdateApplyAsync(string version)
    {
        var name = Workspaces.Name(_workspace);
        if (!await DisplayAlertAsync($"Update {name} to {version}?", $"{name} stops for a minute while it does. If the new version can't reach Delta, the one before comes back.", "Update", "Not now"))
        {
            return;
        }
        try
        {
            await AskAsync(new JsonObject { ["op"] = "update-apply" });
            await DisplayAlertAsync("Updating", $"{name} is updating to {version}: it's back in a minute.", "OK");
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Updates", ex.Message, "OK");
        }
    }

    private static DeltaClient Delta => IPlatformApplication.Current!.Services.GetRequiredService<DeltaClient>();

    private async Task AddSharingAsync(VerticalStackLayout place)
    {
        try
        {
            if (await Delta.GetCalendarSharesAsync() is not { } shares || CalendarSharing.Of(shares, _workspace).Count == 0
                || CalendarSharing.With(shares).Count == 0)
            {
                return;
            }
            place.Children.Clear();
            place.Children.Add(DeltaTheme.Row(Icons.Event, "Your calendars at home", CalendarSharing.Said(shares, _workspace), onTap: () =>
            {
                ShareCalendars(shares, place);
                return Task.CompletedTask;
            }));
            place.Children.Add(DeltaTheme.Divider());
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn("Delta", $"Shared calendars: {ex.Message}");
        }
    }

    /// <summary>What each of the others sees of each calendar.</summary>
    private void ShareCalendars(JsonObject shares, VerticalStackLayout place)
    {
        var with = CalendarSharing.With(shares);
        DeltaSheet.ShowContent(close =>
        {
            var content = new VerticalStackLayout
            {
                Spacing = 10,
                Children =
                {
                    DeltaTheme.Heading("Share calendars at home", 20),
                    DeltaTheme.Secondary($"Pick what {Workspaces.And([.. with.Select(p => p.Name)])} can see of your calendars. What they see follows yours, and stops when you stop it. " +
                        "You can still hide a single event from someone, on the Schedule page.", 14),
                },
            };
            var picks = new List<(string Calendar, string Person, Picker Pick, List<(string Level, string Text)> Choices)>();
            foreach (var c in CalendarSharing.Of(shares, _workspace))
            {
                var (id, name) = ((string?)c["id"] ?? "", (string?)c["name"] ?? "");
                foreach (var person in with)
                {
                    var now = (string?)c["levels"]?[person.Id] ?? "";
                    var choices = CalendarSharing.Choices(c, now);
                    var pick = new Picker { Title = $"What {person.Name} sees", ItemsSource = choices.Select(x => x.Text).ToList(), SelectedIndex = Math.Max(0, choices.FindIndex(x => x.Level == now)) };
                    picks.Add((id, person.Id, pick, choices));
                    content.Children.Add(Label($"{name}: what {person.Name} sees"));
                    content.Children.Add(DeltaTheme.Field(pick));
                }
                if (CalendarSharing.Hint(c) is { } hint)
                {
                    content.Children.Add(DeltaTheme.Secondary(hint, 12));
                }
            }
            content.Children.Add(DeltaTheme.SheetButton(Icons.Check, "Save", true, async () =>
            {
                close();
                try
                {
                    var picked = picks.ToDictionary(p => (p.Calendar, p.Person), p => p.Choices[Math.Max(0, p.Pick.SelectedIndex)].Level);
                    if (await Delta.ShareCalendarsAsync(CalendarSharing.Request(shares, _workspace, picked)))
                    {
                        await DeltaSheet.NoticeAsync("Saved", "It's on its way; it can take a minute.");
                    }
                }
                catch (Exception ex)
                {
                    await DeltaSheet.NoticeAsync("Couldn't change what's shared", ex.Message);
                }
                await AddSharingAsync(place);
            }));
            return new ScrollView { Content = content };
        });
    }

    private static View Small(string text, Func<Task> onTap)
    {
        var button = new DeltaButton(text, false, compact: true) { HorizontalOptions = LayoutOptions.Start, Margin = new Thickness(40, 0, 0, 8) };
        button.Clicked += async (_, _) => await onTap();
        return button;
    }

    private async Task RemoveAsync(string what, JsonObject request)
    {
        var name = Workspaces.Name(_workspace);
        if (!await DisplayAlertAsync($"Remove {what} from {name}?", $"{name} forgets it and stops reading it.", "Remove", "Cancel"))
        {
            return;
        }
        try
        {
            Draw(await AskAsync(request));
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Couldn't remove it", ex.Message, "OK");
        }
    }

    /// <summary>
    /// Monarch: the workspace registers and holds the verifier; Monarch's page opens in the browser and sends it back to Delta,
    /// which keeps the code for this phone to seal on to the workspace.
    /// </summary>
    private async Task MonarchAsync()
    {
        var name = Workspaces.Name(_workspace);
        var delta = IPlatformApplication.Current?.Services.GetService<Delta.Phone.Assistant.DeltaClient>();
        if (delta is null)
        {
            return;
        }
        var status = TripUi.Note($"Asking {name} to start Monarch's sign-in…");
        _content.Children.Insert(0, status);
        try
        {
            var started = await AskAsync(new JsonObject { ["op"] = "monarch-start", ["redirect"] = $"{delta.PublicBase}/api/monarch/callback" });
            var state = (string)started["state"]!;
            await delta.ExpectMonarchAsync(_workspace, state);
            await Browser.Default.OpenAsync((string)started["url"]!, BrowserLaunchMode.SystemPreferred);
            var until = DateTime.UtcNow + TimeSpan.FromMinutes(15);
            while (DateTime.UtcNow < until)
            {
                await Task.Delay(TimeSpan.FromSeconds(2));
                if (await delta.MonarchCodeAsync(_workspace, state) is not { } code)
                {
                    continue;
                }
                Draw(await AskAsync(new JsonObject { ["op"] = "monarch-complete", ["state"] = state, ["code"] = code }));
                await DisplayAlertAsync("Monarch", $"Monarch is connected to {name}.", "OK");
                return;
            }
            _content.Children.Remove(status);
        }
        catch (Exception ex)
        {
            _content.Children.Remove(status);
            await DisplayAlertAsync("Monarch didn't connect", ex.Message, "OK");
        }
    }

    // ---- the message bridge on its machine ------------------------------------------------------------------------------

    private async Task ConnectBridgeAsync()
    {
        var name = Workspaces.Name(_workspace);
        if (!await DisplayAlertAsync($"Connect the message bridges to {name}?",
            $"Google Messages and Messenger messages from the bridge on {name}'s machine go to {name}, and Delta no longer gets them.", "Connect", "Cancel"))
        {
            return;
        }
        try
        {
            Draw(await AskAsync(new JsonObject { ["op"] = "bridge-connect" }));
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Couldn't connect them", ex.Message, "OK");
        }
    }

    private static string Describe(JsonObject? status)
    {
        var lines = new List<string>();
        foreach (var (key, label) in new[] { ("gmessages", "Google Messages"), ("messenger", "Messenger") })
        {
            if (status?["bridges"]?[key] is JsonObject b)
            {
                var state = Words.Of((string?)b["state"] ?? "");
                lines.Add($"{label}: {state}{((string?)b["account"] is { Length: > 0 } a ? $" ({a})" : "")}{((string?)b["detail"] is { Length: > 0 } d ? $": {d}" : "")}");
            }
        }
        if ((int?)status?["waiting"] is > 0 and var waiting)
        {
            lines.Add($"{waiting} message batches waiting to be fetched.");
        }
        return lines.Count > 0 ? string.Join("\n", lines) : "The bridge didn't say.";
    }

    private async Task BridgeStatusAsync()
    {
        try
        {
            var reply = await AskAsync(new JsonObject { ["op"] = "bridge-status" });
            await DisplayAlertAsync("Message bridges", Describe(reply["status"] as JsonObject), "OK");
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Couldn't ask", ex.Message, "OK");
        }
    }

    /// <summary>Re-pairing Google Messages: the emoji to tap in Google Messages on the phone shows here until it's paired.</summary>
    private async Task PairAsync()
    {
        var note = TripUi.Note("Starting Google Messages pairing…");
        _content.Children.Insert(0, note);
        try
        {
            await AskAsync(new JsonObject { ["op"] = "bridge-pair" });
            var until = DateTime.UtcNow + TimeSpan.FromMinutes(5);
            string? shown = null;
            while (DateTime.UtcNow < until)
            {
                var status = (await AskAsync(new JsonObject { ["op"] = "bridge-status" }))["status"];
                var pairing = status?["bridges"]?["gmessages"]?["pairing"];
                var state = (string?)pairing?["state"];
                if (state == "paired")
                {
                    await DisplayAlertAsync("Google Messages", "Paired.", "OK");
                    break;
                }
                if (state == "failed")
                {
                    await DisplayAlertAsync("Google Messages didn't pair", (string?)pairing?["error"] ?? "Try again.", "OK");
                    break;
                }
                if ((string?)pairing?["emoji"] is { Length: > 0 } emoji && emoji != shown)
                {
                    shown = emoji;
                    _content.Children.Remove(note);
                    note = TripUi.Note($"Google Messages will ask you to tap one of a few emoji: tap  {emoji}");
                    _content.Children.Insert(0, note);
                }
                await Task.Delay(TimeSpan.FromSeconds(2));
            }
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Couldn't pair", ex.Message, "OK");
        }
        _content.Children.Remove(note);
    }

    /// <summary>Which folders of a mailbox it reads (Gmail labels are folders); a message in two of them is read once.</summary>
    private async Task FoldersAsync(string mailbox, string address)
    {
        JsonObject seen;
        try
        {
            seen = await AskAsync(new JsonObject { ["op"] = "mail-folders", ["name"] = mailbox });
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Couldn't list its folders", ex.Message, "OK");
            return;
        }
        var boxes = (seen["folders"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(f => ((string)f["name"]!, new Switch { IsToggled = f["chosen"]?.GetValue<bool>() == true })).ToList();
        var views = new List<View> { Hint("The folders it reads. Sent is read with the first one; a message in two of them is read once.") };
        views.AddRange(boxes.Select(b => DeltaTheme.SwitchRow(b.Item2, b.Item1)));
        await Navigation.PushAsync(new ConnectorForm(this, $"Mail: {address}", views, () => new JsonObject
        {
            ["op"] = "mail-folders-save", ["name"] = mailbox,
            ["folders"] = new JsonArray([.. boxes.Where(b => b.Item2.IsToggled).Select(b => JsonValue.Create(b.Item1))]),
        }));
    }

    /// <summary>Which Monarch accounts it reads; all of them brings the household's budget too.</summary>
    private async Task MonarchAccountsAsync()
    {
        JsonObject seen;
        try
        {
            seen = await AskAsync(new JsonObject { ["op"] = "monarch-accounts" });
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Couldn't ask Monarch", ex.Message, "OK");
            return;
        }
        var boxes = (seen["accounts"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(a => ((string)a["id"]!, $"{(string?)a["name"]} ({(string?)a["institution"]})", new Switch { IsToggled = a["chosen"]?.GetValue<bool>() == true }))
            .ToList();
        var views = new List<View>
        {
            Hint($"The accounts {Workspaces.Name(_workspace)} reads, with their transactions. With every one, it reads the household's budget too; with only some, it doesn't."),
        };
        views.AddRange(boxes.Select(b => DeltaTheme.SwitchRow(b.Item3, b.Item2)));
        await Navigation.PushAsync(new ConnectorForm(this, "Monarch accounts", views, () => new JsonObject
        {
            ["op"] = "monarch-accounts-save",
            ["accounts"] = new JsonArray([.. boxes.Where(b => b.Item3.IsToggled).Select(b => JsonValue.Create(b.Item1))]),
        }));
    }

    /// <summary>A local model (Ollama): a Sealed workspace's must run on its own machine.</summary>
    private async Task LocalModelAsync(JsonObject? current, bool sealedWorkspace)
    {
        var url = await DisplayPromptAsync("Local model",
            sealedWorkspace ? "Ollama's address. This workspace is Sealed: its content is processed only on its own machine, so Ollama must run there."
                : "Ollama's address.", "Look", "Cancel", initialValue: (string?)current?["url"] ?? "http://127.0.0.1:11434", keyboard: Keyboard.Url);
        if (url is null)
        {
            return;
        }
        JsonObject looked;
        try
        {
            looked = await AskAsync(new JsonObject { ["op"] = "local-probe", ["url"] = url.Trim() });
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Couldn't reach it", ex.Message, "OK");
            return;
        }
        var models = (looked["models"] as JsonArray ?? []).Select(m => (string?)m).OfType<string>().ToList();
        if (models.Count == 0)
        {
            await DisplayAlertAsync("No models yet", "Pull one where Ollama runs (ollama pull …), then try again.", "OK");
            return;
        }
        var picker = new Picker { Title = "Model", ItemsSource = models, SelectedIndex = Math.Max(0, models.IndexOf((string?)looked["chosen"] ?? "")) };
        var where = (string?)looked["url"] ?? url.Trim();
        await Navigation.PushAsync(new ConnectorForm(this, "Local model",
            [Hint($"A job that carries what only the local model may see (its settings: what may come in for its local model only) is drafted and cleaned on {where}. Its answer still leaves only cleaned and sealed."),
             Label("Model"), picker],
            () => new JsonObject { ["op"] = "local-save", ["url"] = where, ["model"] = models[Math.Max(0, picker.SelectedIndex)] }));
    }

    /// <summary>A Google account: the user's own Desktop OAuth client, then Google's sign-in on the workspace's computer.</summary>
    /// <summary>Where a Web client's sign-in comes back: Delta's internet address.</summary>
    private static string GoogleCallback() =>
        $"{IPlatformApplication.Current?.Services.GetService<Delta.Phone.Assistant.DeltaClient>()?.PublicBase}/api/google/callback";

    /// <summary>
    /// A Google account: the user's own OAuth client (personal mode). A Web client signs in here, on the phone (back through
    /// Delta); a Desktop one on the workspace's computer. <paramref name="kind"/>: the one it has, if any.
    /// </summary>
    private Task GoogleAsync(string? kind)
    {
        var connected = kind is not null;
        var id = new Entry { Placeholder = connected ? "Leave empty to keep the one it has" : "….apps.googleusercontent.com", IsSpellCheckEnabled = false, IsTextPredictionEnabled = false };
        var secret = Secret(connected ? "Leave empty to keep the one it has" : "GOCSPX-…");
        var who = Workspaces.Name(_workspace);
        var kinds = new List<string> { "Web application: sign in from any of your devices", $"Desktop app: sign in on {who}'s computer" };
        var picker = new Picker { Title = "Kind of client", ItemsSource = kinds, SelectedIndex = kind == "desktop" ? 1 : 0 };
        var where = Hint("");
        void Explain() => where.Text = picker.SelectedIndex == 0
            ? $"Its Authorized redirect URI (Google Auth Platform → Clients → the client): {GoogleCallback()}. Google's sign-in opens here, comes back to Delta, and the phone passes it on, sealed."
            : $"Google's sign-in opens on {who}'s computer: sign in with the work account there and allow what it asks (read only).";
        picker.SelectedIndexChanged += (_, _) => Explain();
        Explain();
        return Navigation.PushAsync(new ConnectorForm(this, "Google account",
            [Hint($"From Google Cloud console → Google Auth Platform → Clients (personal mode onboarding). They're encrypted for {who} here and kept only on its computer."),
             Label("Kind of client"), picker,
             Label("Client ID"), DeltaTheme.Field(id),
             Label("Client secret"), DeltaTheme.Field(secret), where],
            () => new JsonObject
            {
                ["op"] = "google-start", ["kind"] = picker.SelectedIndex == 0 ? "web" : "desktop",
                ["clientId"] = id.Text?.Trim() ?? "", ["clientSecret"] = secret.Text?.Trim() ?? "", ["redirect"] = GoogleCallback(),
            },
            ok: "Sign in", next: started => new GoogleWaitPage(this, started)));
    }

    /// <summary>Signs in again with the client it has (from its row, or after Delta said the sign-in stopped working).</summary>
    private async Task GoogleAgainAsync()
    {
        try
        {
            var started = await AskAsync(new JsonObject { ["op"] = "google-start", ["redirect"] = GoogleCallback() });
            await Navigation.PushAsync(new GoogleWaitPage(this, started));
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Google sign-in didn't start", ex.Message, "OK");
        }
    }

    /// <summary>What each of Google's servers allows, as they answered (after a sign-in, or when asked).</summary>
    internal async Task GoogleCheckAsync(bool fromButton, JsonObject? status = null)
    {
        try
        {
            status ??= await AskAsync(new JsonObject { ["op"] = "google-status" });
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Couldn't ask it", ex.Message, "OK");
            return;
        }
        if ((string?)status["state"] != "connected")
        {
            if (fromButton)
            {
                await DisplayAlertAsync("Google", (string?)status["state"] == "failed" ? $"The sign-in didn't work: {(string?)status["error"]}" : "Not signed in.", "OK");
            }
            return;
        }
        Draw(status);
        var lines = (status["servers"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(s => $"{(string?)s["name"]}: {((string?)s["error"] ?? $"{(int?)s["reads"]} read-only tools")}");
        await DisplayAlertAsync($"Signed in as {(string?)status["google"]?["account"]}", string.Join("\n\n", lines), "OK");
    }

    /// <summary>Waits for the sign-in on the workspace's computer.</summary>
    private sealed class GoogleWaitPage : ContentPage
    {
        public GoogleWaitPage(WorkspaceConnectorsPage owner, JsonObject started)
        {
            Title = "Signing in to Google";
            this.Styled();
            if (started["web"]?.GetValue<bool>() == true)
            {
                Web(owner, started);
                return;
            }
            var where = (string?)started["machine"] is { Length: > 0 } m ? $"on {m}" : "on the workspace's computer";
            var opened = started["opened"]?.GetValue<bool>() == true;
            var url = (string?)started["url"] ?? "";
            var layout = new VerticalStackLayout { Padding = new Thickness(16, 8, 16, 40), Spacing = 12 };
            layout.Children.Add(DeltaTheme.Body(opened ? $"Google's sign-in opened {where}. Sign in there with the work account and allow what it asks."
                : $"Open Google's sign-in {where} (it comes back to that computer, so it has to be opened there):", 15));
            if (!opened)
            {
                layout.Children.Add(DeltaTheme.SheetButton(Icons.Copy, "Copy the sign-in address", false, async () =>
                {
                    await Clipboard.Default.SetTextAsync(url);
                    await DisplayAlertAsync("Copied", $"Open it {where}.", "OK");
                }));
            }
            var waiting = DeltaTheme.Secondary("Waiting for it…", 13);
            layout.Children.Add(waiting);
            Content = new ScrollView { Content = layout };
            var stop = new CancellationTokenSource();
            Disappearing += (_, _) => stop.Cancel();
            _ = Task.Run(async () =>
            {
                for (var i = 0; i < 300 && !stop.IsCancellationRequested; i++)
                {
                    await Task.Delay(2000, stop.Token).ContinueWith(_ => { });
                    JsonObject status;
                    try
                    {
                        status = await owner.AskAsync(new JsonObject { ["op"] = "google-status" });
                    }
                    catch (Exception)
                    {
                        continue;
                    }
                    var state = (string?)status["state"];
                    if (state == "waiting" || stop.IsCancellationRequested)
                    {
                        continue;
                    }
                    await MainThread.InvokeOnMainThreadAsync(async () =>
                    {
                        await Navigation.PopAsync();
                        if (state == "failed")
                        {
                            await owner.DisplayAlertAsync("Google sign-in didn't work", (string?)status["error"] ?? "", "OK");
                        }
                        else
                        {
                            await owner.GoogleCheckAsync(fromButton: false, status);
                        }
                    });
                    return;
                }
            });
        }

        /// <summary>A Web client: Google's page in the phone's browser, back to Delta, and the code sealed on to the workspace.</summary>
        private void Web(WorkspaceConnectorsPage owner, JsonObject started)
        {
            var workspace = owner._workspace;
            var state = (string?)started["state"] ?? "";
            var url = (string?)started["url"] ?? "";
            var layout = new VerticalStackLayout { Padding = new Thickness(16, 8, 16, 40), Spacing = 12 };
            layout.Children.Add(DeltaTheme.Body("Sign in to Google with the work account and allow what it asks (read only). Then come back here: it finishes on its own.", 15));
            layout.Children.Add(DeltaTheme.SheetButton(Icons.OpenInNew, "Open Google's sign-in", false, () => Browser.Default.OpenAsync(url, BrowserLaunchMode.SystemPreferred)));
            var waiting = DeltaTheme.Secondary("Waiting for it…", 13);
            layout.Children.Add(waiting);
            Content = new ScrollView { Content = layout };
            var stop = new CancellationTokenSource();
            var delta = IPlatformApplication.Current?.Services.GetService<Delta.Phone.Assistant.DeltaClient>();
            _ = Task.Run(async () =>
            {
                string? failed = null;
                JsonObject? done = null;
                try
                {
                    if (delta is null)
                    {
                        return;
                    }
                    await delta.ExpectSignInAsync(workspace, state);
                    await MainThread.InvokeOnMainThreadAsync(() => Browser.Default.OpenAsync(url, BrowserLaunchMode.SystemPreferred));
                    var until = DateTime.UtcNow + TimeSpan.FromMinutes(15);
                    while (DateTime.UtcNow < until && !stop.IsCancellationRequested)
                    {
                        await Task.Delay(2000);
                        (string? Code, string? Refused) got;
                        try
                        {
                            got = await delta.SignInCodeAsync(workspace, state);
                        }
                        catch (HttpRequestException)
                        {
                            continue;
                        }
                        if (got.Refused is { } refused)
                        {
                            failed = refused == "access_denied" ? "Cancelled, or your organization doesn't allow it." : $"Google said {refused}.";
                            break;
                        }
                        if (got.Code is { } code)
                        {
                            await MainThread.InvokeOnMainThreadAsync(() => waiting.Text = "Connecting…");
                            done = await owner.AskAsync(new JsonObject { ["op"] = "google-complete", ["state"] = state, ["code"] = code });
                            break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    failed = ex.Message;
                }
                if (failed is null && done is null)
                {
                    return;  // left, or it took too long
                }
                await MainThread.InvokeOnMainThreadAsync(async () =>
                {
                    if (Navigation.NavigationStack.Contains(this))
                    {
                        await Navigation.PopAsync();
                    }
                    if (done is not null)
                    {
                        await owner.GoogleCheckAsync(fromButton: false, done);
                    }
                    else
                    {
                        await owner.DisplayAlertAsync("Google sign-in didn't work", failed ?? "", "OK");
                    }
                });
            });
            Disappearing += (_, _) =>
            {
                // Leaving for the browser hides this page too: only stop once it's gone from the stack.
                if (!Navigation.NavigationStack.Contains(this))
                {
                    stop.Cancel();
                }
            };
        }
    }

    private static string WhoseText(string whose) => whose switch
    {
        "mine" => "yours",
        "birthdays" => "birthdays",
        _ => $"{whose}'s, shared with you",
    };

    /// <summary>A calendar by its secret iCal address: whose it is, and the address (kept as a secret on the workspace's machine).</summary>
    private Task IcalAsync(JsonObject? c)
    {
        var known = (string?)c?["whose"] ?? "mine";
        var name = new Entry { Text = (string?)c?["name"] ?? _workspace, IsEnabled = c is null, Placeholder = _workspace };
        var url = Secret(c is null ? "https://calendar.google.com/calendar/ical/…/basic.ics" : "Leave empty to keep the address it has");
        var choices = new List<string> { "Yours: your meetings and plans", "Someone else's, shared with you", "Birthdays" };
        var whose = new Picker { Title = "Whose", ItemsSource = choices, SelectedIndex = known == "mine" ? 0 : known == "birthdays" ? 2 : 1 };
        var person = new Entry { Text = known is "mine" or "birthdays" ? "" : known, Placeholder = "Whose (Pat, the team)" };
        var personLabel = Label("Whose it is");
        var personField = DeltaTheme.Field(person);
        void Show() => personLabel.IsVisible = personField.IsVisible = whose.SelectedIndex == 1;
        whose.SelectedIndexChanged += (_, _) => Show();
        Show();
        return Navigation.PushAsync(new ConnectorForm(this, c is null ? "Add a calendar" : $"Calendar: {(string?)c["name"]}",
            [Label("Short name"), DeltaTheme.Field(name), Hint("Lowercase letters, digits and dashes."),
             Label("Secret address in iCal format"), DeltaTheme.Field(url),
             Hint("Google Calendar on a computer → Settings (the gear) → under \"Settings for my calendars\" the calendar → Integrate calendar → Secret address in iCal format. It works like a password: it's encrypted for the workspace here and kept only on its machine."),
             Label("Whose"), whose, personLabel, personField,
             Hint("Someone else's is read for planning with them, never as your own plans.")],
            () => new JsonObject
            {
                ["op"] = "ical-save",
                ["name"] = name.Text?.Trim(),
                ["url"] = string.IsNullOrWhiteSpace(url.Text) ? null : url.Text.Trim(),
                ["whose"] = whose.SelectedIndex == 0 ? "mine" : whose.SelectedIndex == 2 ? "birthdays" : person.Text?.Trim(),
            }));
    }

    private Task MapsAsync()
    {
        var key = Secret("");
        return Navigation.PushAsync(new ConnectorForm(this, "Google Maps",
            [Label("API key"), DeltaTheme.Field(key),
             Hint("With the Routes API on, Places API (New) to find places by name, and Maps Static API for the maps (Google Cloud console → APIs & Services). Tried on one short route before it's kept.")],
            () => new JsonObject { ["op"] = "maps-save", ["key"] = key.Text?.Trim() }));
    }

    private Task MailAsync(JsonObject? m)
    {
        var address = new Entry { Text = (string?)m?["address"], Keyboard = Keyboard.Email, IsEnabled = m is null, Placeholder = "you@example.org" };
        var name = new Entry { Text = (string?)m?["name"], IsEnabled = m is null, Placeholder = _workspace };
        var host = new Entry { Text = (string?)m?["imapHost"] ?? "imap.gmail.com", Keyboard = Keyboard.Url };
        var port = new Entry { Text = ((int?)m?["imapPort"] ?? 993).ToString(), Keyboard = Keyboard.Numeric };
        var password = Secret("");
        return Navigation.PushAsync(new ConnectorForm(this, m is null ? "Add a mailbox" : $"Mail: {(string?)m["address"]}",
            [Label("Address"), DeltaTheme.Field(address),
             Label("Short name"), DeltaTheme.Field(name), Hint("Lowercase letters, digits and dashes."),
             Label("IMAP server"), DeltaTheme.Field(host),
             Label("Port"), DeltaTheme.Field(port),
             Label("App password"), DeltaTheme.Field(password),
             Hint("For Gmail: Google account → Security → App passwords. Signed in once before it's kept.")],
            () => new JsonObject
            {
                ["op"] = "mail-save",
                ["address"] = address.Text?.Trim(),
                ["name"] = string.IsNullOrWhiteSpace(name.Text) ? null : name.Text.Trim(),
                ["imapHost"] = host.Text?.Trim(),
                ["imapPort"] = int.TryParse(port.Text, out var p) ? p : 993,
                ["password"] = password.Text,
            }));
    }

    // Home Assistant: its address and token first (tried: what can it see?), then what this workspace reads there.
    private Task HomeAssistantAsync(JsonObject? ha)
    {
        var url = new Entry { Text = (string?)ha?["url"], Keyboard = Keyboard.Url, Placeholder = "http://192.168.1.10:8123" };
        var token = Secret(ha is null ? "" : "Leave empty to keep the one it has");
        string? Token() => string.IsNullOrEmpty(token.Text) ? null : token.Text.Trim();
        return Navigation.PushAsync(new ConnectorForm(this, "Home Assistant",
            [Label("Address"), DeltaTheme.Field(url), Hint($"As {Workspaces.Name(_workspace)}'s machine reaches it."),
             Label("Long-lived access token"), DeltaTheme.Field(token), Hint("Home Assistant → your profile → Security. Its own token, not Delta's.")],
            () => new JsonObject { ["op"] = "ha-probe", ["url"] = url.Text?.Trim(), ["token"] = Token() },
            "Next",
            seen => Choose(seen, Token())));
    }

    private ConnectorForm Choose(JsonObject seen, string? token)
    {
        string[] roles = ["Not read", "Yours", "Someone else's", "Birthdays"];
        string[] values = ["", "mine", "shared", "birthdays"];
        var views = new List<View> { DeltaTheme.SectionLabel("Calendars") };
        var calendars = new List<(string Id, string Name, Picker Role, Entry Whose)>();
        foreach (var c in (seen["calendars"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var role = new Picker { Title = "How it's read", ItemsSource = roles, SelectedIndex = Math.Max(0, Array.IndexOf(values, (string?)c["role"] ?? "")) };
            var whose = new Entry { Text = (string?)c["whose"], Placeholder = "Whose (Pat, the council)" };
            var whoseField = DeltaTheme.Field(whose);
            whoseField.IsVisible = role.SelectedIndex == 2;
            role.SelectedIndexChanged += (_, _) => whoseField.IsVisible = role.SelectedIndex == 2;
            calendars.Add(((string)c["id"]!, (string?)c["name"] ?? "", role, whose));
            views.Add(Label($"{(string?)c["name"]} ({(string?)c["id"]})"));
            views.Add(DeltaTheme.Field(role));
            views.Add(whoseField);
        }
        if (calendars.Count == 0)
        {
            views.Add(Hint("That token sees no calendars."));
        }
        views.Add(DeltaTheme.SectionLabel("To-do lists"));
        views.Add(Hint($"{Workspaces.Name(_workspace)} can read, add to and check off the ones switched on, by the name given."));
        var todos = new List<(string Id, Switch On, Entry Name)>();
        foreach (var t in (seen["todos"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var id = (string)t["id"]!;
            var on = new Switch { IsToggled = t["list"] is not null };
            var listName = new Entry { Text = (string?)t["list"] ?? id.Replace("todo.", "").Replace('_', '-'), Placeholder = "errands" };
            todos.Add((id, on, listName));
            views.Add(DeltaTheme.SwitchRow(on, $"{(string?)t["name"]} ({id})"));
            views.Add(DeltaTheme.Field(listName));
        }
        if (todos.Count == 0)
        {
            views.Add(Hint("That token sees no to-do lists."));
        }
        // The shopping list: fed from one of its to-do lists (voice, Home Assistant's app), which is emptied as it's read.
        var lists = (seen["todos"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var shopping = new Picker { Title = "Fed from" };
        shopping.Items.Add("None");
        foreach (var t in lists)
        {
            shopping.Items.Add($"{(string?)t["name"]} ({(string?)t["id"]})");
        }
        shopping.SelectedIndex = lists.FindIndex(t => t["shopping"]?.GetValue<bool>() == true) + 1;
        views.Add(DeltaTheme.SectionLabel("Shopping list"));
        views.Add(Hint($"What's put on this list by voice or in Home Assistant's app moves onto {Workspaces.Name(_workspace)}'s shopping list, and off this one."));
        views.Add(DeltaTheme.Field(shopping));
        views.Add(DeltaTheme.SectionLabel("People"));
        views.Add(Hint("Whose coming and going it follows (and who counts for \"nobody home\")."));
        var people = new List<(string Id, Switch On)>();
        foreach (var p in (seen["people"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var on = new Switch { IsToggled = p["followed"]?.GetValue<bool>() == true };
            people.Add(((string)p["id"]!, on));
            views.Add(DeltaTheme.SwitchRow(on, $"{(string?)p["name"]} ({(string?)p["id"]})"));
        }
        if (people.Count == 0)
        {
            views.Add(Hint("That token sees no people."));
        }
        views.Add(DeltaTheme.SectionLabel("The house"));
        var house = new Switch { IsToggled = seen["homeControl"]?.GetValue<bool>() == true };
        views.Add(DeltaTheme.SwitchRow(house, "Run the house from here (what Home Assistant exposes to Assist) and check on it: batteries, doors, lights left on"));
        return new ConnectorForm(this, $"What {Workspaces.Name(_workspace)} reads", views, () =>
        {
            string Role(Picker p) => values[Math.Max(0, p.SelectedIndex)];
            var shared = new JsonObject();
            foreach (var x in calendars.Where(x => Role(x.Role) == "shared"))
            {
                var who = x.Whose.Text?.Trim();
                if (string.IsNullOrEmpty(who))
                {
                    throw new InvalidOperationException($"Say whose {x.Name} is.");
                }
                ((shared[who] ??= new JsonArray()) as JsonArray)!.Add(x.Id);
            }
            var todoLists = new JsonObject();
            foreach (var x in todos.Where(x => x.On.IsToggled))
            {
                todoLists[(x.Name.Text ?? "").Trim().ToLowerInvariant()] = x.Id;
            }
            return new JsonObject
            {
                ["op"] = "ha-save",
                ["url"] = (string?)seen["url"],
                ["token"] = token,
                ["calendars"] = new JsonArray([.. calendars.Where(x => Role(x.Role) == "mine").Select(x => JsonValue.Create(x.Id))]),
                ["shared"] = shared,
                ["birthdays"] = new JsonArray([.. calendars.Where(x => Role(x.Role) == "birthdays").Select(x => JsonValue.Create(x.Id))]),
                ["todos"] = todoLists,
                ["people"] = new JsonArray([.. people.Where(x => x.On.IsToggled).Select(x => JsonValue.Create(x.Id))]),
                ["homeControl"] = house.IsToggled,
                ["shoppingInbox"] = shopping.SelectedIndex > 0 ? (string?)lists[shopping.SelectedIndex - 1]["id"] : null,
            };
        });
    }

    private static Entry Secret(string placeholder) => new() { IsPassword = true, Placeholder = placeholder, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false };

    private static Microsoft.Maui.Controls.Label Label(string text) => DeltaTheme.Body(text, 14);

    private static Microsoft.Maui.Controls.Label Hint(string text) => DeltaTheme.Secondary(text, 12);

    /// <summary>
    /// A small form whose button sends one request; it stays open (with the reason) until the workspace takes it. Then the
    /// connectors page shows the answer, or <paramref name="next"/> opens the form that follows (Home Assistant's choices).
    /// </summary>
    private sealed class ConnectorForm : ContentPage
    {
        public ConnectorForm(WorkspaceConnectorsPage owner, string title, IEnumerable<View> controls, Func<JsonObject> build, string ok = "Save",
            Func<JsonObject, ContentPage>? next = null)
        {
            Title = title;
            this.Styled();
            var note = DeltaTheme.Secondary("", 13);
            note.IsVisible = false;
            var layout = new VerticalStackLayout { Padding = new Thickness(16, 8, 16, 40), Spacing = 8 };
            foreach (var c in controls)
            {
                layout.Children.Add(c);
            }
            layout.Children.Add(note);
            var busy = false;
            layout.Children.Add(DeltaTheme.SheetButton(Icons.Check, ok, true, async () =>
            {
                if (busy)
                {
                    return;
                }
                busy = true;
                note.IsVisible = true;
                note.Themed(Microsoft.Maui.Controls.Label.TextColorProperty, DeltaTheme.TextSecondary);
                note.Text = $"Trying it on {Workspaces.Name(owner._workspace)}…";
                try
                {
                    var reply = await owner.AskAsync(build());
                    if (next is not null)
                    {
                        var following = next(reply);
                        Navigation.InsertPageBefore(following, this);
                        await Navigation.PopAsync();
                    }
                    else
                    {
                        owner.Draw(reply);
                        await Navigation.PopAsync();
                    }
                }
                catch (Exception ex)
                {
                    note.Themed(Microsoft.Maui.Controls.Label.TextColorProperty, DeltaTheme.Danger);
                    note.Text = ex.Message;
                }
                finally
                {
                    busy = false;
                }
            }));
            Content = new ScrollView { Content = layout };
        }
    }
}

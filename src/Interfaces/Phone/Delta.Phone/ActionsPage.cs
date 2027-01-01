using System.Globalization;
using System.Text.Json.Nodes;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// Approvals: what waits for your tap, and the time Delta blocked on the calendar. Made with permissions, it's Settings → What
/// Delta may do: how far it may go by itself, the routines it follows (<see cref="PlaybookPage"/>) and whom it may message. Delta
/// itself and each workspace have their own; here they're one, each row naming where it is. The same as the website's pages.
/// </summary>
public sealed class ActionsPage : ContentPage
{
    private static readonly (string Key, string Title, string Path)[] Approvals = [("queue", "Waiting", "/actions"), ("calendar", "Calendar", "/calendar/blocks")];

    private static readonly (string Key, string Title, string Path)[] Permissions =
        [("autonomy", "By itself", "/actions"), ("playbooks", "Routines", "/playbooks"), ("sending", "Messages", "/outbox")];

    private readonly DeltaClient _delta;
    private readonly FlexLayout _tabs = new() { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap };
    private readonly VerticalStackLayout _body = new() { Spacing = 10 };
    private readonly ToolbarItem _new;
    private readonly List<(Label Label, DateTimeOffset Goes)> _countdowns = [];
    private readonly (string Key, string Title, string Path)[] _pages;
    private string _tab;
    private int _loading;
    private bool _shown;

    public ActionsPage(DeltaClient delta, bool permissions = false)
    {
        _delta = delta;
        _pages = permissions ? Permissions : Approvals;
        _tab = _pages[0].Key;
        Title = permissions ? "What Delta may do" : "Approvals";
        this.Styled();
        _new = new ToolbarItem("New routine", null, async () => await Navigation.PushAsync(new PlaybookPage(_delta))) { IconImageSource = DeltaTheme.IconSource(Icons.Add, 24) };
        var refresh = new RefreshView
        {
            Content = new ScrollView { Content = new VerticalStackLayout { Padding = new Thickness(16, 8, 16, 40), Spacing = 10, Children = { _tabs, _body } } },
        };
        refresh.Refreshing += async (_, _) =>
        {
            await LoadAsync();
            refresh.IsRefreshing = false;
        };
        Content = refresh;
        _body.Children.Add(new LoadingView());
        DrawTabs();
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
        _shown = false;  // the countdown stops
    }

    private void DrawTabs()
    {
        _tabs.Children.Clear();
        foreach (var (key, title, _) in _pages)
        {
            var on = key == _tab;
            var chip = DeltaTheme.Chip(title, on ? DeltaTheme.ChipOn : DeltaTheme.ChipFill, on ? DeltaTheme.ChipOnInk : DeltaTheme.ChipInk);
            chip.Margin = new Thickness(0, 0, 8, 8);
            chip.Padding = new Thickness(14, 8);
            GoalUi.OnTap(chip, async () =>
            {
                if (key != _tab)
                {
                    _tab = key;
                    DrawTabs();
                    _body.Children.Clear();
                    _body.Children.Add(new LoadingView());
                }
                await LoadAsync();
            });
            _tabs.Children.Add(chip);
        }
        ToolbarItems.Clear();
        if (_tab == "playbooks")
        {
            ToolbarItems.Add(_new);
        }
    }

    private async Task LoadAsync()
    {
        var mine = ++_loading;
        var tab = _pages.First(t => t.Key == _tab);
        Everywhere found;
        try
        {
            found = await _delta.GetEverywhereAsync(tab.Path, hub: tab.Key is not ("sending" or "calendar"));
        }
        catch (Exception ex)
        {
            if (mine == _loading)
            {
                _countdowns.Clear();
                _body.Children.Clear();
                _body.Children.Add(TripUi.Note(DeltaClient.IsUnreachable(ex, default) ? "Delta can't be reached. This shows when it's back." : $"Couldn't load it: {ex.Message}"));
            }
            return;
        }
        if (mine != _loading)
        {
            return;  // another tab was chosen, or something changed, since
        }
        _countdowns.Clear();
        _body.Children.Clear();
        if (found.Lost.Count > 0)
        {
            _body.Children.Add(TripUi.Note($"{string.Join(", ", found.Lost.Select(ActionForm.PlaceName))} didn't answer, so what's there isn't shown."));
        }
        switch (_tab)
        {
            case "queue": DrawQueue(found.Found); break;
            case "autonomy": DrawAutonomy(found.Found); break;
            case "playbooks": DrawPlaybooks(found.Found); break;
            case "sending": DrawSending(found.Found); break;
            default: DrawCalendar(found.Found); break;
        }
    }

    /// <summary>Does something where it is, and shows what came of it, whether or not it worked.</summary>
    private async Task<bool> DoAsync(string failed, Func<Task> change)
    {
        var ok = await GoalUi.TryAsync(failed, change);
        await LoadAsync();
        return ok;
    }

    private Task<bool> DoAsync(string failed, string place, HttpMethod method, string path, JsonObject? body = null) =>
        DoAsync(failed, () => _delta.ActionAsync(place, method, path, body));

    private static string When(DateTimeOffset? at) => at is { } t ? t.LocalDateTime.ToString("MMM d, h:mm tt", CultureInfo.CurrentCulture) : "";

    internal static string KindIcon(string? kind) => kind switch
    {
        "homeControl" => Icons.Home, "todoAdd" => Icons.Check, "shoppingAdd" => Icons.Shopping, "phoneAlarm" => Icons.Alarm, "phoneSetting" => Icons.Settings,
        "calendarBlock" => Icons.Event, "gmailDraft" or "sendEmail" => Icons.Mail, "sendText" => Icons.Sms, "notify" => Icons.Bell, _ => Icons.Bolt,
    };

    private static Label Bold(string text) => DeltaTheme.Body(text, 16).Apply(l => l.FontAttributes = FontAttributes.Bold);

    private static Label Muted(string text) => DeltaTheme.Secondary(text).Themed(Label.TextColorProperty, DeltaTheme.TextMuted);

    private static Label Warned(string text) => DeltaTheme.Secondary(text).Themed(Label.TextColorProperty, DeltaTheme.Warning);

    private static Grid Beside(View main, View side)
    {
        var grid = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)], ColumnSpacing = 8 };
        side.VerticalOptions = LayoutOptions.Center;
        grid.Add(main, 0, 0);
        grid.Add(side, 1, 0);
        return grid;
    }

    // ---- the queue ----------------------------------------------------------------------------

    private void DrawQueue(IReadOnlyList<Placed> found)
    {
        DrawOffers(found);
        _body.Children.Add(DeltaTheme.SectionLabel("Waiting for you"));
        var queue = ActionForm.Queue(found);
        if (queue.Count == 0)
        {
            _body.Children.Add(TripUi.Note("Nothing is waiting. When Delta has something ready to do, it's here and in a notification."));
        }
        foreach (var a in queue)
        {
            _body.Children.Add(Waiting(a));
        }
        var lately = ActionForm.Lately(found);
        if (lately.Count > 0)
        {
            _body.Children.Add(DeltaTheme.SectionLabel("Lately"));
        }
        foreach (var a in lately)
        {
            _body.Children.Add(Past(a));
        }
        if (_countdowns.Count > 0)
        {
            _ = CountDownAsync(_loading);
        }
    }

    /// <summary>"Do this by itself?": what you've approved every time.</summary>
    private void DrawOffers(IReadOnlyList<Placed> found)
    {
        foreach (var (place, offer) in ActionForm.All(found, "offers"))
        {
            var to = (string?)offer["to"];
            Task Answer(bool keep) => DoAsync("Couldn't save that", place, HttpMethod.Post, $"/autonomy/offers/{(long?)offer["id"] ?? 0}", new JsonObject { ["keep"] = keep });
            _body.Children.Add(DeltaTheme.Card(new VerticalStackLayout
            {
                Spacing = 8,
                Children =
                {
                    DeltaTheme.Body((string?)offer["text"] ?? ""), DeltaTheme.Secondary($"{GoalForm.TitleOf(ActionForm.Tiers, to)}. {ActionForm.TierSays(to)}"),
                    Muted(ActionForm.PlaceName(place)),
                    Pair(DeltaTheme.SheetButton(Icons.Check, "Yes", true, () => Answer(true)), DeltaTheme.SheetButton(Icons.Close, "Keep asking", false, () => Answer(false))),
                },
            }));
        }
    }

    private static Grid Pair(View left, View right)
    {
        var grid = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 8 };
        grid.Add(left, 0, 0);
        grid.Add(right, 1, 0);
        return grid;
    }

    private Border Waiting(Placed at)
    {
        var (place, a) = at;
        var going = ActionForm.Going(a);
        var id = (long?)a["id"] ?? 0;
        var title = (string?)a["title"] ?? "";
        var stack = new VerticalStackLayout { Spacing = 4, Children = { Beside(Bold(title), DeltaTheme.Icon(KindIcon((string?)a["kind"]), 20, DeltaTheme.TextSecondary)) } };
        if ((string?)a["summary"] is { Length: > 0 } summary && summary != title)
        {
            stack.Children.Add(DeltaTheme.Secondary(summary));
        }
        if ((string?)a["because"] is { Length: > 0 } because)
        {
            stack.Children.Add(DeltaTheme.Secondary(because));
        }
        // All of what would be sent, and to whom: you approve what you've read.
        var message = a["message"] as JsonObject;
        if (message is not null)
        {
            var subject = (string?)message["subject"] ?? "";
            stack.Children.Add(Muted($"To {((string?)message["to"] is { Length: > 0 } to ? to : "nobody yet")}{(subject.Length > 0 ? $" · {subject}" : "")}"));
            stack.Children.Add(DeltaTheme.Field(DeltaTheme.Body((string?)message["body"] ?? "").Apply(l => l.Margin = new Thickness(0, 10))));
        }
        if ((string?)a["resultNote"] is { Length: > 0 } note)
        {
            stack.Children.Add(Warned(note));
        }
        var expires = ActionForm.Time(a["expires"]);
        stack.Children.Add(Muted($"{ActionForm.PlaceName(place)} · {When(ActionForm.Time(a["created"]))}{(!going && expires is not null ? $" · goes away {When(expires)}" : "")}"));
        if (going && ActionForm.Time(a["executeAt"]) is { } goes)
        {
            var label = Warned(ActionForm.Countdown(goes, DateTimeOffset.Now));
            _countdowns.Add((label, goes));
            stack.Children.Add(label);
        }
        var yes = DeltaTheme.SheetButton(message is null ? Icons.Check : Icons.Send, going ? "Send now" : message is null ? "Do it" : "Send", !going,
            () => DoAsync("Couldn't do it", place, HttpMethod.Post, $"/actions/{id}/approve"));
        var no = DeltaTheme.SheetButton(Icons.Close, going ? "Don't send" : "Not now", going, () => DoAsync("Couldn't stop it", place, HttpMethod.Post, $"/actions/{id}/cancel"));
        stack.Children.Add(Pair(yes, no).Apply(g => g.Margin = new Thickness(0, 6, 0, 0)));
        return DeltaTheme.Card(stack);
    }

    /// <summary>Counts the messages' minute down while this list is shown, and looks again once one has gone (within ten seconds of its end).</summary>
    private async Task CountDownAsync(int list)
    {
        for (var over = 0; _shown && list == _loading;)
        {
            var now = DateTimeOffset.Now;
            foreach (var (label, goes) in _countdowns)
            {
                label.Text = ActionForm.Countdown(goes, now);
            }
            if (_countdowns.Any(c => c.Goes <= now) && ++over % 5 == 0)
            {
                await LoadAsync();
                return;  // the new list counts its own
            }
            await Task.Delay(1000);
        }
    }

    private Border Past(Placed at)
    {
        var (place, a) = at;
        var text = new VerticalStackLayout { Spacing = 2, Children = { DeltaTheme.Body((string?)a["title"] ?? "") } };
        if ((string?)a["resultNote"] is { Length: > 0 } note)
        {
            text.Children.Add(DeltaTheme.Secondary(note));
        }
        var status = (string?)a["status"];
        text.Children.Add(Muted($"{ActionForm.StatusOf(status)} · {ActionForm.PlaceName(place)} · {When(ActionForm.Time(a["decidedAt"]) ?? ActionForm.Time(a["created"]))}"));
        if ((bool?)a["canUndo"] != true)
        {
            return DeltaTheme.Card(text);
        }
        var undo = DeltaTheme.IconButton(Icons.Undo, () => DoAsync("Couldn't undo it", place, HttpMethod.Post, $"/actions/{(long?)a["id"] ?? 0}/undo"));
        SemanticProperties.SetDescription(undo, $"Undo {(string?)a["title"]}");
        return DeltaTheme.Card(Beside(text, undo));
    }

    // ---- how far Delta may go -------------------------------------------------------------------

    private void DrawAutonomy(IReadOnlyList<Placed> found)
    {
        DrawOffers(found);
        _body.Children.Add(DeltaTheme.SectionLabel("What Delta may do by itself"));
        _body.Children.Add(DeltaTheme.Secondary($"Delta asks first until you say otherwise. After you approve the same thing {(int?)found.FirstOrDefault()?.Item["needed"] ?? 4} times in a row, " +
            "it offers to do it by itself; undo one, and it asks again. Routines have their own setting, and messages are under Messages."));
        foreach (var row in ActionForm.Autonomy(found))
        {
            var text = new VerticalStackLayout { Spacing = 2, Children = { DeltaTheme.Body(row.Title), DeltaTheme.Secondary(ActionForm.Says(row)) } };
            _body.Children.Add(DeltaTheme.Card(Beside(text, DeltaTheme.Chip(row.Tier is null ? "Differs" : GoalForm.TitleOf(ActionForm.Tiers, row.Tier), DeltaTheme.ChipFill, DeltaTheme.ChipInk)),
                () =>
                {
                    ChooseTier(row);
                    return Task.CompletedTask;
                }));
        }
    }

    private void ChooseTier(AutonomyRow row) => DeltaSheet.ShowContent(close =>
    {
        var stack = new VerticalStackLayout { Spacing = 10, Children = { DeltaSheet.Title(row.Title) } };
        foreach (var (key, title) in ActionForm.Tiers)
        {
            stack.Children.Add(DeltaTheme.Row(key == row.Tier ? Icons.Check : Icons.Open, title, ActionForm.TierSays(key), null, async () =>
            {
                close();
                // Each place on its own: one that fails doesn't stop the others, and the list then shows what each has.
                var failed = new List<string>();
                foreach (var at in row.At)
                {
                    try
                    {
                        await _delta.ActionAsync(at.Place, HttpMethod.Post, "/autonomy", new JsonObject { ["pattern"] = row.Pattern, ["tier"] = key });
                    }
                    catch (Exception ex)
                    {
                        failed.Add($"{ActionForm.PlaceName(at.Place)}: {ex.Message}");
                    }
                }
                await LoadAsync();
                if (failed.Count > 0)
                {
                    await DeltaSheet.NoticeAsync("Couldn't save it everywhere", string.Join("\n", failed));
                }
            }));
        }
        if (row.Used.Count > 0)
        {
            stack.Children.Add(DeltaTheme.SheetButton(Icons.Refresh, "Start over", false, async () =>
            {
                close();
                if (await DeltaSheet.ConfirmAsync($"Start over on \"{row.Title}\"?", "Delta forgets how often you approved or undid it, and asks first.", "Start over", Icons.Refresh))
                {
                    await DoAsync("Couldn't do it", async () =>
                    {
                        foreach (var at in row.Used)
                        {
                            await _delta.ActionAsync(at.Place, HttpMethod.Delete, $"/autonomy?pattern={Uri.EscapeDataString(row.Pattern)}");
                        }
                    });
                }
            }));
        }
        return stack;
    });

    // ---- playbooks --------------------------------------------------------------------------------

    private void DrawPlaybooks(IReadOnlyList<Placed> found)
    {
        _body.Children.Add(DeltaTheme.Secondary("When something happens, Delta does these steps. Make one with +, or tell Delta (\"when I leave for work, turn everything off\")."));
        var all = ActionForm.All(found, "playbooks").OrderByDescending(p => (bool?)p.Item["enabled"] == true).ThenBy(p => (string?)p.Item["name"], StringComparer.CurrentCulture).ToList();
        if (all.Count == 0)
        {
            _body.Children.Add(TripUi.Note("No routines yet."));
        }
        foreach (var (place, p) in all)
        {
            var last = ActionForm.Time(p["last"]?["triggeredAt"]);
            var text = new VerticalStackLayout
            {
                Spacing = 2,
                Children =
                {
                    Bold((string?)p["name"] ?? ""), DeltaTheme.Secondary((string?)p["when"] ?? ""),
                    Muted($"{ActionForm.PlaceName(place)} · {GoalForm.TitleOf(ActionForm.Tiers, (string?)p["tier"])} · {(last is null ? "hasn't run yet" : $"last ran {When(last)}")}"),
                },
            };
            GoalUi.OnTap(text, () => Navigation.PushAsync(new PlaybookPage(_delta, place, p)));
            var on = new Switch { IsToggled = (bool?)p["enabled"] == true };
            SemanticProperties.SetDescription(on, $"{(string?)p["name"]}: on");
            on.Toggled += async (_, e) => await DoAsync("Couldn't change it", place, HttpMethod.Put, $"/playbooks/{(long?)p["id"] ?? 0}", new JsonObject { ["enabled"] = e.Value });
            _body.Children.Add(DeltaTheme.Card(Beside(text, on)));
        }
    }

    // ---- sending ------------------------------------------------------------------------------------

    private void DrawSending(IReadOnlyList<Placed> found)
    {
        var can = found.Where(f => (bool?)f.Item["canSend"] == true).ToList();
        if (can.Count == 0)
        {
            _body.Children.Add(TripUi.Note("No space here can send messages for you."));
            return;
        }
        var rules = ActionForm.All(can, "rules");
        _body.Children.Add(DeltaTheme.SectionLabel("Who Delta may message by itself"));
        _body.Children.Add(DeltaTheme.Secondary("Only these, only from their routine, and always with a minute to stop it. Everything else waits for your tap."));
        var allowed = ActionForm.All(can, "allowed");
        if (allowed.Count == 0)
        {
            _body.Children.Add(TripUi.Note("Nobody. Every message waits for your tap."));
        }
        foreach (var at in allowed)
        {
            _body.Children.Add(Allowed(at, rules));
        }
        _body.Children.Add(rules.Count > 0
            ? DeltaTheme.SheetButton(Icons.Add, "Allow someone", false, () =>
            {
                Allow(rules);
                return Task.CompletedTask;
            })
            : TripUi.Note("To allow someone, first make a routine with a step that sends a message."));

        _body.Children.Add(DeltaTheme.SectionLabel("Sent for you"));
        var log = ActionForm.All(can, "log").OrderByDescending(m => ActionForm.Time(m.Item["sentAt"])).Take(50).ToList();
        if (log.Count == 0)
        {
            _body.Children.Add(TripUi.Note("Nothing yet."));
        }
        foreach (var (place, m) in log)
        {
            var who = (string?)m["contactName"] is { Length: > 0 } name ? name : (string?)m["recipient"] ?? "";
            var what = string.Join(": ", new[] { (string?)m["subject"], (string?)m["bodyPreview"] }.Where(s => !string.IsNullOrEmpty(s)));
            _body.Children.Add(DeltaTheme.Card(new VerticalStackLayout
            {
                Spacing = 2,
                Children =
                {
                    DeltaTheme.Body(who), DeltaTheme.Secondary(what),
                    Muted(string.Join(" · ", new[] { ActionForm.StatusOf((string?)m["status"]), When(ActionForm.Time(m["sentAt"])), (string?)m["rule"], ActionForm.PlaceName(place) }
                        .Where(s => !string.IsNullOrEmpty(s)))),
                },
            }));
        }
    }

    private Border Allowed(Placed at, List<Placed> rules)
    {
        var (place, a) = at;
        var rule = (string?)a["rule"] ?? "";
        var text = new VerticalStackLayout
        {
            Spacing = 2,
            Children = { Bold((string?)a["contactName"] ?? ""), DeltaTheme.Secondary($"{(string?)a["recipient"]} · from \"{rule}\"") },
        };
        var of = rules.FirstOrDefault(r => r.Place == place && string.Equals((string?)r.Item["key"], (string?)a["ruleKey"], StringComparison.OrdinalIgnoreCase));
        if (of is not null && (bool?)of.Item["byItself"] != true)
        {
            text.Children.Add(Warned($"\"{rule}\" asks first, so its messages wait for your tap. Set it to \"{GoalForm.TitleOf(ActionForm.Tiers, "autonomous")}\" to use this."));
        }
        text.Children.Add(Muted($"{((bool?)a["enabled"] == true ? "" : "Off · ")}at most {(int?)a["maxPerDay"] ?? 1} a day · {ActionForm.PlaceName(place)}"));
        return DeltaTheme.Card(text, () =>
        {
            ChangeAllowed(place, a, rule);
            return Task.CompletedTask;
        });
    }

    private static Entry PerDay(int most) => new() { Text = $"{most}", Keyboard = Keyboard.Numeric, FontSize = 16, MaxLength = 2 };

    private void ChangeAllowed(string place, JsonObject a, string rule)
    {
        var id = (long?)a["id"] ?? 0;
        var name = (string?)a["contactName"] ?? "";
        var on = new Switch { IsToggled = (bool?)a["enabled"] == true };
        var most = PerDay((int?)a["maxPerDay"] ?? 3);
        DeltaSheet.ShowContent(close => new VerticalStackLayout
        {
            Spacing = 12,
            Children =
            {
                DeltaSheet.Title(name), DeltaTheme.SwitchRow(on, "Delta may message them by itself"), DeltaTheme.Secondary("At most a day"), DeltaTheme.Field(most),
                DeltaTheme.SheetButton(Icons.Check, "Save", true, async () =>
                {
                    if (await DoAsync("Couldn't save it", place, HttpMethod.Put, $"/outbox/allowlist/{id}",
                            new JsonObject { ["enabled"] = on.IsToggled, ["maxPerDay"] = int.TryParse(most.Text, out var n) ? n : 1 }))
                    {
                        close();
                    }
                }),
                HistoryPage.Button(this, _delta, "sendRule", $"{id}", name, place, close),
                DeltaTheme.SheetButton(Icons.Delete, "Remove", false, async () =>
                {
                    close();
                    if (await DeltaSheet.ConfirmAsync($"Stop messaging {name}?", $"Messages from \"{rule}\" wait for your tap again.", "Remove", Icons.Delete))
                    {
                        await DoAsync("Couldn't remove it", place, HttpMethod.Delete, $"/outbox/allowlist/{id}");
                    }
                }),
            },
        });
    }

    /// <summary>Someone a playbook writes to. A tap allows them: the sheet lists who there is.</summary>
    private void Allow(List<Placed> rules)
    {
        var most = PerDay(3);
        DeltaSheet.ShowContent(close =>
        {
            var stack = new VerticalStackLayout
            {
                Spacing = 12,
                Children =
                {
                    DeltaSheet.Title("Allow someone"), DeltaTheme.Secondary("Delta sends these without asking. You get a notification, with a minute to stop each one."),
                    DeltaTheme.Secondary("At most a day"), DeltaTheme.Field(most), DeltaTheme.Secondary("Tap who"),
                },
            };
            foreach (var (place, rule) in rules)
            {
                foreach (var to in GoalForm.Items(rule["to"]))
                {
                    var name = (string?)to["contactName"] is { Length: > 0 } n ? n : (string?)to["recipient"] ?? "";
                    var email = (string?)to["channel"] == "email";
                    stack.Children.Add(DeltaTheme.Row(email ? Icons.Mail : Icons.Sms, name, $"{(string?)to["recipient"]} · from \"{(string?)rule["title"]}\" · {ActionForm.PlaceName(place)}", null, async () =>
                    {
                        if (await DoAsync("Couldn't save it", place, HttpMethod.Post, "/outbox/allowlist", new JsonObject
                        {
                            ["contactName"] = name, ["channel"] = (string?)to["channel"], ["recipient"] = (string?)to["recipient"], ["ruleKey"] = (string?)rule["key"],
                            ["maxPerDay"] = int.TryParse(most.Text, out var max) ? max : 3,
                        }))
                        {
                            close();
                        }
                    }));
                }
            }
            return stack;
        });
    }

    // ---- the calendar ---------------------------------------------------------------------------------

    private void DrawCalendar(IReadOnlyList<Placed> found)
    {
        _body.Children.Add(DeltaTheme.SectionLabel("Time Delta blocked"));
        var blocks = ActionForm.All(found, "blocks").Select(b => (b.Place, b.Item, Start: Clock(b.Item["start"]), End: Clock(b.Item["end"]))).OrderBy(b => b.Start).ToList();
        if (blocks.Count == 0)
        {
            _body.Children.Add(TripUi.Note(found.Any(f => (bool?)f.Item["connected"] == true) ? "Nothing now."
                : "Google Calendar isn't connected in any space. Connect it in a space's settings, and what Delta blocks is here."));
        }
        foreach (var (place, b, start, end) in blocks)
        {
            var title = (string?)b["title"] ?? "";
            var text = new VerticalStackLayout
            {
                Spacing = 2,
                Children = { DeltaTheme.Body(title), DeltaTheme.Secondary($"{start:ddd, MMM d, h:mm tt} to {end:h:mm tt}"), Muted(ActionForm.PlaceName(place)) },
            };
            var off = DeltaTheme.IconButton(Icons.EventBusy, async () =>
            {
                if (await DeltaSheet.ConfirmAsync($"Take \"{title}\" off your calendar?", "It's deleted from Google Calendar.", "Take off", Icons.EventBusy))
                {
                    await DoAsync("Couldn't take it off", place, HttpMethod.Delete, $"/calendar/blocks/{(long?)b["id"] ?? 0}");
                }
            });
            SemanticProperties.SetDescription(off, $"Take {title} off the calendar");
            _body.Children.Add(DeltaTheme.Card(Beside(text, off)));
        }
        // A clock reading, in your own zone: no offset to shift it by.
        static DateTime Clock(JsonNode? node) => DateTime.TryParse((string?)node, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : default;
    }
}

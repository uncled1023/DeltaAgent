using System.Globalization;
using System.Text.Json.Nodes;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// Money (from More), as on the website: what's free for the cards now and what's left (or short) each month; the promotions
/// ending, with what's still on each then; the cards, where the money saves the most interest (tap one for its terms); what
/// Delta noticed about money; what's coming over the next weeks; and what recurs. From Monarch when it's connected, else the
/// recurring part from bill, receipt and payment emails.
/// </summary>
public sealed class MoneyPage : ContentPage
{
    private readonly DeltaClient _delta;
    private readonly VerticalStackLayout _content = new() { Padding = new Thickness(16, 8, 16, 28), Spacing = 10 };
    private readonly SavingLook _saving = new();

    public MoneyPage(DeltaClient delta)
    {
        _delta = delta;
        Title = "Money";
        this.Styled();
        _content.Children.Add(new LoadingView());
        // The cash plan, cards and spending are a workspace's (its Monarch, its cards' emails): the chosen one's.
        var grid = new Grid { RowDefinitions = [new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Star)] };
        grid.Add(new WorkspacePicker(delta, () => _ = LoadAsync(), "money") { Padding = new Thickness(16, 8, 16, 0) }, 0, 0);
        grid.Add(new ScrollView { Content = _content }, 0, 1);
        Content = grid;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await LoadAsync();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _saving.Stop();
    }

    private async Task LoadAsync()
    {
        JsonObject? s, plan, sharing;
        JsonArray noticed, budget;
        JsonObject? latest;
        try
        {
            var spending = _delta.GetSpendingAsync();
            var cash = _delta.GetCashPlanAsync();
            var insights = _delta.GetInsightsAsync("finance,money,budget,cashPlan");
            var shares = _delta.GetMoneySharesAsync();
            s = await spending;
            plan = await cash;
            noticed = await insights.ContinueWith(t => t.IsCompletedSuccessfully ? t.Result : [], TaskScheduler.Default);
            sharing = await shares;
            budget = MoneySharing.AtHome(sharing, _delta.ChosenWorkspace) ? await _delta.GetBudgetAsync() : [];
            latest = MoneySharing.AtHome(sharing, _delta.ChosenWorkspace) ? await _delta.GetTransactionsAsync(_search) : null;
        }
        catch (Exception ex)
        {
            _content.Children.Clear();
            _content.Children.Add(TripUi.Note($"Couldn't reach Delta: {ex.Message}"));
            return;
        }
        _content.Children.Clear();
        AddShared(sharing, plan);
        if (plan is null && MoneySharing.AtHome(sharing, _delta.ChosenWorkspace))
        {
            _content.Children.Add(TripUi.Note("No accounts are shared at home yet."));
        }
        else if (plan is null)
        {
            _content.Children.Add(TripUi.Note("Connect Monarch (on the Delta website's Settings) for the cash plan, your cards and their promotions."));
        }
        else
        {
            AddOverview(plan);
            AddPromotions(plan);
            AddCards(plan);
        }
        AddBudget(budget);
        AddNoticed(noticed);
        _saving.After(noticed, LoadAsync);  // a reaction on its way to another workspace: looked at again until it's there
        if (plan is not null)
        {
            AddComing(plan);
        }
        AddLatest(sharing, latest);
        AddRecurring(s);
        if (plan is not null)
        {
            var aside = (plan["setAside"] as JsonArray ?? []).OfType<JsonObject>().Where(a => ((double?)a["balance"] ?? 0) != 0)
                .Select(a => $"{(string?)a["name"]} {Exact((double?)a["balance"] ?? 0)}").ToList();
            _content.Children.Add(TripUi.Note((aside.Count > 0 ? $"Not counted in the plan: {string.Join(", ", aside)}. " : "") +
                "From Monarch and the cards' emails. A plan, not financial advice."));
        }
    }

    // ---- what's shared at home ------------------------------------------------------------------------------------

    /// <summary>At home, which accounts count and whose they are; and which of the user's own the others see, to change it.</summary>
    private void AddShared(JsonObject? sharing, JsonObject? plan)
    {
        if (MoneySharing.Counted(sharing, plan, _delta.ChosenWorkspace) is { } counted)
        {
            _content.Children.Add(TripUi.Note(counted));
        }
        if ((bool?)plan?["someHidden"] == true)
        {
            _content.Children.Add(TripUi.Note("Some items are hidden from you, so these totals aren't everything."));
        }
        foreach (var (workspace, title, details) in MoneySharing.Mine(sharing, _delta.ChosenWorkspace))
        {
            _content.Children.Add(Row(title, details, null, () =>
            {
                Pick(sharing!, workspace);
                return Task.CompletedTask;
            }));
        }
    }

    private void Pick(JsonObject sharing, JsonObject workspace)
    {
        var why = (string?)sharing["why"];
        var with = MoneySharing.With(sharing);
        DeltaSheet.ShowContent(close =>
        {
            var content = new VerticalStackLayout
            {
                Spacing = 10,
                Children =
                {
                    DeltaTheme.Heading("Share accounts at home", 20),
                    DeltaTheme.Secondary($"{(with.Count > 0 ? Workspaces.And(with) : "Nobody else for now")} can see a shared account's balance, its transactions of the last year or so, " +
                        "and what's due on a card. It follows yours; your Monarch sign-in isn't shared.", 14),
                },
            };
            if (why is not null)
            {
                content.Children.Add(DeltaTheme.Secondary(why, 13));
            }
            var accounts = new List<(string Id, Switch On)>();
            foreach (var a in (workspace["accounts"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var (shared, twin) = ((bool?)a["shared"] == true, (bool?)a["twin"] == true);
                var on = new Switch { IsToggled = shared, IsEnabled = shared || why is null && !twin };
                accounts.Add(((string?)a["id"] ?? "", on));
                content.Children.Add(DeltaTheme.SwitchRow(on, (string?)a["name"] ?? ""));
                if (twin)
                {
                    content.Children.Add(DeltaTheme.Secondary("Another account has the same name: rename one in Monarch to share it.", 12));
                }
            }
            var isOn = (bool?)workspace["budget"]?["shared"] == true;
            var budget = new Switch { IsToggled = isOn, IsEnabled = isOn || why is null };
            if ((bool?)workspace["budget"]?["available"] == true)
            {
                content.Children.Add(DeltaTheme.SwitchRow(budget, "The whole budget"));
                content.Children.Add(DeltaTheme.Secondary("It counts spending from all your accounts, also those you don't share.", 12));
            }
            content.Children.Add(DeltaTheme.SheetButton(Icons.Check, "Save", true, async () =>
            {
                close();
                try
                {
                    if (await _delta.ShareMoneyAsync((string?)workspace["workspace"] ?? "", accounts.Where(a => a.On.IsToggled).Select(a => a.Id), budget.IsToggled))
                    {
                        await DeltaSheet.NoticeAsync("Saved", "The accounts are on their way; it can take a minute.");
                    }
                }
                catch (Exception ex)
                {
                    await DeltaSheet.NoticeAsync("Couldn't change what's shared", ex.Message);
                }
                await LoadAsync();
            }));
            return new ScrollView { Content = content };
        });
    }

    private string _search = "";

    /// <summary>The transactions of the accounts shared at home; tap one to hide it from someone, or show it again.</summary>
    private void AddLatest(JsonObject? sharing, JsonObject? latest)
    {
        var items = (latest?["items"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (latest is null || items.Count == 0 && _search.Length == 0)
        {
            return;
        }
        var house = (string?)sharing?["house"];
        _content.Children.Add(DeltaTheme.SectionLabel("Transactions"));
        var find = new SearchBar { Placeholder = "Search the last year", Text = _search };
        find.SearchButtonPressed += (_, _) =>
        {
            _search = find.Text?.Trim() ?? "";
            _ = LoadAsync();
        };
        find.TextChanged += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.NewTextValue) && _search.Length > 0)
            {
                _search = "";
                _ = LoadAsync();
            }
        };
        _content.Children.Add(find);
        foreach (var t in items.Take(_search.Length > 0 ? 60 : 15))
        {
            var amount = Exact((double?)t["amount"] ?? 0);
            var name = (string?)t["merchant"] is { Length: > 0 } merchant ? merchant : (string?)t["category"] ?? "";
            _content.Children.Add(Row(name, string.Join(" · ", new[]
            {
                Day(t["date"]), (string?)t["account"], (string?)t["category"], (bool?)t["pending"] == true ? "pending" : null,
                t["hidden"] is { } hidden ? Workspaces.SharedWith(house, "money", hidden) : null,
            }.Where(x => !string.IsNullOrEmpty(x))), amount, MoneySharing.With(sharing).Count == 0 ? null
                : () => HideUi.OpenAsync(_delta, $"{house}:transaction:{(string?)t["id"]}", $"{name} {amount}", LoadAsync), (double?)t["amount"] > 0 ? DeltaTheme.Success : DeltaTheme.TextSecondary));
        }
        _content.Children.Add(TripUi.Note(items.Count == 0 ? $"Nothing matches \"{_search}\"." : "Tap one to hide it from someone at home. Totals then leave it out and say some items are hidden; the account's balance still counts it."));
    }

    private void AddBudget(JsonArray lines)
    {
        if (lines.Count == 0)
        {
            return;
        }
        _content.Children.Add(DeltaTheme.SectionLabel("This month's budget"));
        foreach (var b in lines.OfType<JsonObject>())
        {
            var (spent, planned) = ((double?)b["actual"] ?? 0, (double?)b["budget"] ?? 0);
            _content.Children.Add(Row((string?)b["category"] ?? "", (string?)b["group"] ?? "", $"{Money(spent)} of {Money(planned)}", chipTone: spent > planned ? DeltaTheme.Warning : DeltaTheme.TextSecondary));
        }
    }

    // ---- overview -------------------------------------------------------------------------------------------------

    private void AddOverview(JsonObject p)
    {
        var cards = Cards(p);
        var interest = cards.Where(c => (double?)c["apr"] is not null).Sum(c => ((double?)c["owed"] ?? 0) * (double)c["apr"]! / 1200);
        var cash = p["spending"] is JsonArray { Count: > 0 };  // only cards shared at home: nothing to say of what's free
        var left = cash ? (double?)p["monthlyLeft"] : null;
        var tiles = new Grid { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Star) }, RowSpacing = 10, ColumnSpacing = 10 };
        var items = new List<(string Value, string Label, (Color Light, Color Dark) Tone)>
        {
            (Exact((double?)p["free"] ?? 0), "free for the cards now", DeltaTheme.Success),
            (Exact((double?)p["cardsOwed"] ?? 0), "owed on the cards", DeltaTheme.Text),
            ($"~{Money(interest)}", "interest a month now", DeltaTheme.Text),
        };
        if (!cash)
        {
            items.RemoveAt(0);
        }
        if (left is { } l)
        {
            items.Insert(1, (Exact(Math.Abs(l)), l < 0 ? "short each month" : "left each month", l < 0 ? DeltaTheme.Warning : DeltaTheme.Success));
        }
        for (var i = 0; i < items.Count; i++)
        {
            var tile = DeltaTheme.Card(new VerticalStackLayout
            {
                Spacing = 2,
                Children =
                {
                    new Label { Text = items[i].Value, FontSize = 22, FontAttributes = FontAttributes.Bold }.Themed(Label.TextColorProperty, items[i].Tone),
                    new Label { Text = items[i].Label, FontSize = 12 }.Themed(Label.TextColorProperty, DeltaTheme.TextSecondary),
                },
            });
            tile.Padding = new Thickness(14, 12);
            tiles.Add(tile, i % 2, i / 2);
            if (i % 2 == 0)
            {
                tiles.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            }
        }
        _content.Children.Add(tiles);

        var accounts = string.Join(" and ", (p["spending"] as JsonArray ?? []).Select(a => (string?)a?["name"]));
        var summary = new VerticalStackLayout
        {
            Spacing = 6,
            Children =
            {
                new Label
                {
                    Text = !cash ? "No checking account is here, so there's no saying what's free for the cards." : $"Keep {Exact((double?)p["reserve"] ?? 0)} in {accounts} ({Exact((double?)p["cash"] ?? 0)} now) for what's due through {Day(p["until"])}: " +
                        $"with paychecks, bills and card payments on their days it gets as low as {Exact((double?)p["low"] ?? 0)} on {Day(p["lowDay"])}, " +
                        $"and {Exact((double?)p["cushion"] ?? 0)} stays as a cushion.",
                    FontSize = 13, LineBreakMode = LineBreakMode.WordWrap,
                }.Themed(Label.TextColorProperty, DeltaTheme.TextMuted),
            },
        };
        if (cash && (string?)p["lately"] is { Length: > 0 } lately)
        {
            summary.Children.Add(new Label { Text = lately, FontSize = 13, LineBreakMode = LineBreakMode.WordWrap }
                .Themed(Label.TextColorProperty, left < 0 ? DeltaTheme.Warning : DeltaTheme.TextMuted));
        }
        var card = DeltaTheme.Card(summary);
        card.Padding = new Thickness(16, 14);
        _content.Children.Add(card);
    }

    // ---- promotions ending ----------------------------------------------------------------------------------------

    private void AddPromotions(JsonObject p)
    {
        var promos = Cards(p).Where(c => (string?)c["promoEnds"] is not null).OrderBy(c => (string?)c["promoEnds"], StringComparer.Ordinal).ToList();
        if (promos.Count == 0)
        {
            return;
        }
        _content.Children.Add(DeltaTheme.SectionLabel("Promotions ending"));
        var today = DateTime.Today;
        foreach (var c in promos)
        {
            var ends = DateTime.Parse((string)c["promoEnds"]!, CultureInfo.InvariantCulture);
            var days = (int)(ends - today).TotalDays;
            var after = (double?)c["aprAfter"];
            var left = (bool?)c["rateKnown"] == true && (double?)c["leftAtEnd"] is { } l ? l : (double?)c["promoBalance"] ?? (double?)c["owed"] ?? 0;
            var tone = days <= 30 ? DeltaTheme.Danger : days <= 90 ? DeltaTheme.Warning : DeltaTheme.TextSecondary;
            var details = string.Join(" · ", new[]
            {
                $"{Kind((string?)c["promoKind"])} {(double?)c["apr"] ?? 0}% → {(after is { } a ? $"{a}%" : "rate unknown")}",
                left > 0 ? $"{Exact(left)} still on it then at this pace" + (after is { } r ? $", about {Money(left * r / 1200)} a month in interest after" : "")
                    : "paid off before it ends at this pace",
                (double?)c["toClear"] is { } t ? $"{Exact(t)} a month clears it in time" : null,
            }.OfType<string>());
            var box = DeltaTheme.Card(new VerticalStackLayout
            {
                Spacing = 3,
                Children =
                {
                    new Label { Text = $"{ends:MMM d, yyyy} · {(days >= 0 ? $"in {days} day{(days == 1 ? "" : "s")}" : "ended")}".ToUpperInvariant(), FontSize = 12, FontAttributes = FontAttributes.Bold }
                        .Themed(Label.TextColorProperty, tone),
                    new Label { Text = (string?)c["name"], FontSize = 15, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.Text),
                    new Label { Text = details, FontSize = 12, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.TextMuted),
                },
            });
            box.Padding = new Thickness(14, 12);
            _content.Children.Add(box);
        }
    }

    // ---- the cards --------------------------------------------------------------------------------------------------

    private void AddCards(JsonObject p)
    {
        _content.Children.Add(DeltaTheme.SectionLabel("Cards · where the money saves the most"));
        foreach (var c in Cards(p))
        {
            var pay = (double?)c["pay"] ?? 0;
            var due = (double?)c["due"] ?? 0;
            var inFull = (bool?)c["payInFull"] == true;
            var details = string.Join(" · ", new[]
            {
                (string?)c["institution"],
                (double?)c["apr"] is { } apr ? $"{apr}% APR" : "rate unknown",
                due > 0 ? $"{Exact(due)} already due" : null,
                (string?)c["note"],
                inFull ? "paid in full" : (bool?)c["follows"] == true ? null : "tap for its terms",
            }.Where(x => !string.IsNullOrEmpty(x)));
            _content.Children.Add(Row($"{(string?)c["name"]}: owes {Exact((double?)c["owed"] ?? 0)}", details,
                pay > 0 ? $"pay {Exact(pay)}" : null,
                (bool?)c["follows"] == true ? null : async () => await Navigation.PushAsync(new CardTermsPage(_delta, c, LoadAsync))));
        }
        foreach (var u in (p["unknown"] as JsonArray ?? []).OfType<JsonObject>())
        {
            _content.Children.Add(TripUi.Note($"Also due: {(string?)u["issuer"]} on {Day(u["due"])}, amount not in the email."));
        }
    }

    // ---- what Delta noticed about money ---------------------------------------------------------------------------

    private void AddNoticed(JsonArray noticed)
    {
        var items = noticed.OfType<JsonObject>().ToList();
        if (items.Count == 0)
        {
            return;
        }
        _content.Children.Add(DeltaTheme.SectionLabel("Delta noticed"));
        foreach (var i in items)
        {
            var id = (long?)i["id"] ?? 0;
            var gid = (string?)i["gid"];
            var severity = (string?)i["severity"];
            var when = string.Join(" · ", new[] { Workspaces.Of(i, (string?)i["area"]), severity switch { "urgent" => "Today", "soon" => "This week", _ => "FYI" }, (string?)i["when"],
                (bool?)i["pending"] == true ? "saving…" : null }.Where(x => !string.IsNullOrEmpty(x)));
            _content.Children.Add(Row((string?)i["title"] ?? "", (string?)i["detail"] ?? "", when, async () =>
            {
                var correctable = (bool?)i["correctable"] == true;
                // Talked about and corrected by its gid, whoever has it (another workspace's has no id).
                var canTalk = id != 0 || gid is not null;
                string[] choices = ["Done", "Useful", "Not useful", "Dismiss",
                    .. correctable && canTalk ? new[] { "Correct…" } : [], .. canTalk ? new[] { "Talk to Delta about it" } : []];
                var choice = await DisplayActionSheet((string?)i["title"], "Cancel", null, choices);
                if (choice == "Talk to Delta about it")
                {
                    await Navigation.PushAsync(new NoticeChatPage(_delta, gid ?? id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        (string?)i["title"] ?? "", (string?)i["detail"], (string?)i["when"], LoadAsync));
                    return;
                }
                if (choice == "Correct…")
                {
                    var text = await DisplayPromptAsync("Correct this", (string?)i["title"], "Save", "Cancel", "e.g. those are my partner's, not ours", 1000);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        try
                        {
                            var desk = await _delta.CorrectInsightAsync(id, gid, text.Trim());
                            await DisplayAlert("Thanks", $"Told {(desk is null ? "it" : $"the {desk}")}. It's looking again; the note updates in a minute.", "OK");
                        }
                        catch (Exception ex)
                        {
                            await DisplayAlert("Couldn't save it", ex.Message, "OK");
                        }
                    }
                    return;
                }
                var action = choice switch { "Done" => "done", "Useful" => "useful", "Not useful" => "notUseful", "Dismiss" => "dismiss", _ => null };
                if (action is not null)
                {
                    await _delta.ReactToInsightAsync(id, action, gid);
                    await LoadAsync();
                }
            }, severity == "urgent" ? DeltaTheme.Danger : severity == "soon" ? DeltaTheme.Warning : DeltaTheme.TextSecondary));
        }
    }

    // ---- what's coming --------------------------------------------------------------------------------------------

    private void AddComing(JsonObject p)
    {
        var flows = (p["flows"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (flows.Count == 0)
        {
            return;
        }
        _content.Children.Add(DeltaTheme.SectionLabel($"Coming up through {Day(p["until"])}"));
        var low = (string?)p["lowDay"];
        foreach (var f in flows)
        {
            var amount = (double?)f["amount"] ?? 0;
            _content.Children.Add(Row($"{Day(f["day"])}: {(string?)f["what"]}",
                string.Join(" · ", new[] { (string?)f["kind"] == "card" ? "card payment" : (string?)f["account"], (string?)f["day"] == low ? "the low point" : null }.Where(x => !string.IsNullOrEmpty(x))),
                Exact(amount), null, amount > 0 ? DeltaTheme.Success : DeltaTheme.TextSecondary));
        }
    }

    // ---- what recurs ----------------------------------------------------------------------------------------------

    private void AddRecurring(JsonObject? s)
    {
        _content.Children.Add(DeltaTheme.SectionLabel("What recurs"));
        _content.Children.Add(TripUi.Note((string?)s?["source"] == "monarch"
            ? "What you pay regularly, worked out from your accounts' transactions (synced daily). Delta flags price increases, bills that come in high, possible double charges and budget categories going over."
            : "What you pay regularly, from bill, receipt and payment emails over the last six months. Delta flags price increases and gives a month's notice before bigger renewals."));
        var items = (s?["items"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (items.Count == 0)
        {
            _content.Children.Add(TripUi.Note("Nothing yet. This fills in as Delta reads bill, receipt and payment emails."));
            return;
        }
        foreach (var (key, title, totalKey) in new[] { ("subscription", "Subscriptions", "subscriptions"), ("bill", "Bills", "bills"), ("payment", "Payments (rent, loans, cards)", "payments") })
        {
            var group = items.Where(i => (string?)i["category"] == key).ToList();
            if (group.Count == 0)
            {
                continue;
            }
            _content.Children.Add(new Label { Text = $"{title} · about {Money((double?)s?["monthly"]?[totalKey])} a month", FontSize = 14, FontAttributes = FontAttributes.Bold, Margin = new Thickness(2, 6, 0, 0) }
                .Themed(Label.TextColorProperty, DeltaTheme.TextSecondary));
            foreach (var i in group)
            {
                var every = (string?)i["every"] switch
                {
                    "monthly" => "a month", "yearly" => "a year", "weekly" => "a week", { Length: > 0 } other => other, _ => "how often isn't clear yet",
                };
                var details = string.Join(" · ", new[]
                {
                    (double?)i["monthly"] is { } m && (string?)i["every"] != "monthly" ? $"about {Money(m)} a month" : null,
                    (double?)i["yearly"] is { } y ? $"{Money(y)} a year" : null,
                    (string?)i["next"] is { } n && DateTime.TryParse(n, CultureInfo.InvariantCulture, out var d) ? $"next {d:ddd MMM d}" : null,
                    i["change"] is JsonObject c ? $"was {Money((double?)c["from"])}" : null,
                }.OfType<string>());
                _content.Children.Add(Row($"{(string?)i["payee"]}: {Money((double?)i["amount"])} {every}", details));
            }
        }
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------

    private static List<JsonObject> Cards(JsonObject p) => [.. (p["cards"] as JsonArray ?? []).OfType<JsonObject>()];

    private static string Kind(string? kind) => kind switch
    {
        "balanceTransfer" => "Balance transfer", "deferredInterest" => "Deferred interest", _ => "Intro rate",
    };

    private static View Row(string title, string details, string? chip = null, Func<Task>? onTap = null, (Color Light, Color Dark)? chipTone = null)
    {
        var text = new VerticalStackLayout
        {
            Spacing = 3,
            Children =
            {
                new Label { Text = title, FontSize = 15, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.Text),
                new Label { Text = details, FontSize = 12, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.TextMuted),
            },
        };
        View content = text;
        if (chip is not null)
        {
            var grid = new Grid { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto) }, ColumnSpacing = 10 };
            grid.Add(text, 0);
            grid.Add(new Label { Text = chip, FontSize = 13, FontAttributes = FontAttributes.Bold, VerticalOptions = LayoutOptions.Center }
                .Themed(Label.TextColorProperty, chipTone ?? DeltaTheme.Success), 1);
            content = grid;
        }
        var card = DeltaTheme.Card(content, onTap);
        card.Padding = new Thickness(14, 12);
        return card;
    }

    private static string Day(JsonNode? day) =>
        DateTime.TryParse((string?)day, CultureInfo.InvariantCulture, out var d) ? d.ToString("ddd MMM d", CultureInfo.CurrentCulture) : "";

    internal static string Exact(double v) => (v < 0 ? "-" : "") + Math.Abs(v).ToString("$#,##0.00", CultureInfo.InvariantCulture);

    private static string Money(double? v) => v is not { } x ? "—" : Math.Abs(x) >= 100 ? $"${Math.Round(x):N0}" : $"${x:0.00}";
}

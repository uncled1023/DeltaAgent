using System.Text.Json.Nodes;
using Microsoft.Maui.Controls.Shapes;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// Packages: everything on its way, waiting at the post office (with the last day to pick it up) or just delivered, one card
/// each, and the mail from today's USPS Informed Delivery scans. Tapping a card opens it. "Pickup slip" reads a photo of a
/// notice left in the PO box. Cards are worked out by Delta, so the app, the website and chat say the same thing.
/// </summary>
public sealed class PackagesPage : ContentPage
{
    private readonly DeltaClient _delta;
    private readonly VerticalStackLayout _content = new() { Padding = new Thickness(16, 8, 16, 28), Spacing = 10 };
    private readonly SavingLook _saving = new();

    public PackagesPage(DeltaClient delta)
    {
        _delta = delta;
        Title = "Packages";
        this.Styled();
        ToolbarItems.Add(new ToolbarItem
        {
            Text = "Pickup slip",
            IconImageSource = DeltaTheme.IconSource(Icons.Camera, 24, DeltaTheme.TextSecondary),
            Command = new Command(async () => await AddSlipAsync()),
        });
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
        await LoadAsync();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _saving.Stop();
    }

    private async Task LoadAsync()
    {
        JsonObject? data;
        try
        {
            data = await _delta.GetPackagesAsync();
        }
        catch (Exception ex)
        {
            _content.Children.Clear();
            _content.Children.Add(TripUi.Note($"Couldn't reach Delta: {ex.Message}"));
            return;
        }
        _content.Children.Clear();
        var cards = (data?["packages"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        _saving.After(cards, LoadAsync);  // a change on its way to another workspace: looked at again until it's there
        var waiting = cards.Where(c => (bool?)c["waiting"] == true).ToList();
        var rest = cards.Except(waiting).ToList();
        if (cards.Count == 0)
        {
            _content.Children.Add(TripUi.Note("Nothing on the way. Packages show up here from shipping emails and USPS Informed Delivery; " +
                "a notice left in your PO box can be added with the camera button."));
        }
        if ((bool?)data?["sharing"] == true)
        {
            _content.Children.Add(PackageUi.ShareButton(_delta, null, "Who sees your packages", LoadAsync));
        }
        if (waiting.Count > 0)
        {
            _content.Children.Add(DeltaTheme.SectionLabel("Waiting at the post office"));
            foreach (var c in waiting)
            {
                _content.Children.Add(PackageUi.Summary(c, () => OpenAsync(c)));
            }
        }
        if (rest.Count > 0)
        {
            _content.Children.Add(DeltaTheme.SectionLabel(waiting.Count > 0 ? "Everything else" : "Packages"));
            foreach (var c in rest)
            {
                _content.Children.Add(PackageUi.Summary(c, () => OpenAsync(c)));
            }
        }
        var mail = (data?["mail"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (mail.Count > 0)
        {
            _content.Children.Add(DeltaTheme.SectionLabel("Mail (USPS scans)"));
            foreach (var day in mail.GroupBy(m => (string?)m["day"] ?? ""))
            {
                var stack = new VerticalStackLayout { Spacing = 8 };
                stack.Children.Add(DeltaTheme.Secondary(DateTime.TryParse(day.Key, out var d) ? d.ToString("dddd, MMM d") : day.Key, 12));
                foreach (var m in day)
                {
                    var important = (bool?)m["important"] == true;
                    var row = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 10 };
                    row.Add(DeltaTheme.Icon(important ? Icons.Warning : Icons.Mail, 18, important ? DeltaTheme.Warning : DeltaTheme.TextMuted), 0, 0);
                    row.Add(new VerticalStackLayout
                    {
                        Spacing = 1,
                        Children =
                        {
                            new Label { Text = (string?)m["from"] ?? "", FontSize = 14, FontAttributes = important ? FontAttributes.Bold : FontAttributes.None }
                                .Themed(Label.TextColorProperty, DeltaTheme.Text),
                            new Label { Text = (string?)m["summary"] ?? "", FontSize = 12, LineBreakMode = LineBreakMode.WordWrap }
                                .Themed(Label.TextColorProperty, DeltaTheme.TextMuted),
                        },
                    }, 1, 0);
                    stack.Children.Add(row);
                }
                _content.Children.Add(DeltaTheme.Card(stack));
            }
        }
    }

    private Task OpenAsync(JsonObject card) =>
        Navigation.PushAsync(new PackagePage(_delta, DeltaClient.PackageKey(card), (string?)card["title"] ?? "Package"));

    /// <summary>A photo of a notice left in the PO box (taken now or picked), read by Delta and kept as something to pick up.</summary>
    private async Task AddSlipAsync()
    {
        var choice = await DisplayActionSheet("A notice in your PO box", "Cancel", null, "Take a photo", "Choose a photo");
        AskAttachment? photo = choice switch
        {
            "Take a photo" => await Attachments.TakePhotoAsync(),
            "Choose a photo" => (await Attachments.PickPhotosAsync()).FirstOrDefault(),
            _ => null,
        };
        if (photo?.Data is not { } data)
        {
            return;
        }
        try
        {
            var card = await _delta.SendPickupSlipAsync(data, photo.MediaType ?? "image/jpeg");
            await LoadAsync();
            if (card is not null)
            {
                await OpenAsync(card);
            }
        }
        catch (Exception ex)
        {
            await DisplayAlert("Couldn't read it", ex.Message, "OK");
        }
    }
}

/// <summary>One package: its card (status, steps, when and where, notes), what to do, and its history.</summary>
public sealed class PackagePage : ContentPage
{
    private readonly DeltaClient _delta;
    private readonly string _id;
    private readonly VerticalStackLayout _content = new() { Padding = new Thickness(16, 8, 16, 28), Spacing = 12 };
    private readonly SavingLook _saving = new();

    /// <param name="id">The card's key: Delta's own package's number, or another workspace's global id.</param>
    public PackagePage(DeltaClient delta, string id, string title)
    {
        _delta = delta;
        _id = id;
        Title = title;
        this.Styled();
        _content.Children.Add(new LoadingView());
        Content = new ScrollView { Content = _content };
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
        JsonObject? data;
        try
        {
            data = await _delta.GetPackageAsync(_id);
        }
        catch (Exception ex)
        {
            _content.Children.Clear();
            _content.Children.Add(TripUi.Note($"Couldn't reach Delta: {ex.Message}"));
            return;
        }
        _content.Children.Clear();
        if (data?["card"] is not JsonObject card)
        {
            _content.Children.Add(TripUi.Note("This package isn't there any more."));
            return;
        }
        _saving.After([card], LoadAsync);  // a change on its way to its workspace: looked at again until it's there
        var top = new VerticalStackLayout { Spacing = 12 };
        top.Children.Add(PackageUi.Head(card));
        top.Children.Add(PackageUi.Steps(card));
        var expected = (string?)card["expected"];
        var where = (string?)card["where"] ?? "";
        var carrier = $"{(string?)card["carrierName"]}";
        top.Children.Add(TripUi.Tiles(
            ("Expected", DateTime.TryParse(expected, out var e) ? e.ToString("ddd, MMM d") : "—", ""),
            ((bool?)card["waiting"] == true ? "Pick up by" : "Where", (bool?)card["waiting"] == true && DateTime.TryParse((string?)card["pickupBy"], out var by)
                ? by.ToString("ddd, MMM d") : where.Length > 0 ? where : "—", ""),
            ("Carrier", carrier == "carrier" ? "—" : carrier, (string?)card["tracking"] ?? "")));
        var notes = (card["notes"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var theirs = card["whose"] is not null;
        if (DeliverySharing.Note(card) is { } shared)
        {
            notes.Add(new JsonObject { ["kind"] = "info", ["text"] = shared });
        }
        if (!theirs && Workspaces.Of(new JsonObject { ["workspace"] = (string?)card["workspace"] }) is { } workspace && card["id"] is null)
        {
            notes.Add(new JsonObject { ["kind"] = "info", ["text"] = $"{(Workspaces.SharedWith((string?)card["workspace"], "shopping") is { } with ? $"{with}, in" : "In")} {workspace}{((bool?)card["pending"] == true ? " · saving…" : "")}. Its updates stay there." });
        }
        foreach (var note in notes)
        {
            top.Children.Add(TripUi.NoteBox(new JsonObject
            {
                ["kind"] = (string?)note["kind"] == "bad" ? "warn" : (string?)note["kind"],
                ["icon"] = (string?)note["kind"] is "warn" or "bad" ? "warning" : "check_circle",
                ["text"] = (string?)note["text"],
            }));
        }
        _content.Children.Add(DeltaTheme.Card(top));

        // What to do.
        var buttons = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 8, RowSpacing = 8 };
        var row = 0;
        var active = (string?)card["state"] == "active" && (string?)card["status"] != "delivered";
        if ((bool?)card["waiting"] == true)
        {
            var po = data["postOffice"] as JsonObject;
            if (!theirs)  // someone else's may wait at another post office
            {
                buttons.Add(DeltaTheme.SheetButton(Icons.Map, "Directions", false, () =>
                {
                    var address = (string?)po?["address"] ?? "";
                    var name = (string?)po?["name"] ?? "";
                    SourceLinks.OpenDirections(null, null, address.Length > 0 ? address : name.Length > 0 ? name : "post office");
                    return Task.CompletedTask;
                }), 0, row);
            }
            buttons.Add(DeltaTheme.SheetButton(Icons.Check, "Picked up", true, async () =>
            {
                await RunAsync(() => _delta.PackagePickedUpAsync(_id));
            }), 1, row++);
        }
        if ((string?)card["trackUrl"] is { Length: > 0 } track)
        {
            var b = DeltaTheme.SheetButton(Icons.OpenInNew, $"Track with {(string?)card["carrierName"]}", false, () => SourceLinks.OpenAsync(track));
            buttons.Add(b, 0, row);
            Grid.SetColumnSpan(b, 2);
            row++;
        }
        if (active && (bool?)card["waiting"] != true)
        {
            buttons.Add(DeltaTheme.SheetButton(Icons.Check, "Got it", false, () => RunAsync(() => _delta.PackagePickedUpAsync(_id))), 0, row);
            if (!theirs)
            {
                buttons.Add(DeltaTheme.SheetButton(Icons.Hide, "Not mine", false, async () =>
                {
                    await RunAsync(() => _delta.HidePackageAsync(_id));
                    await Navigation.PopAsync();
                }), 1, row);
            }
        }
        if (buttons.Children.Count > 0)
        {
            _content.Children.Add(buttons);
        }
        if ((bool?)card["shareable"] == true)
        {
            _content.Children.Add(PackageUi.ShareButton(_delta, (string?)card["gid"], DeliverySharing.Button(card), LoadAsync));
        }
        await HideUi.AddToAsync(_content, _delta, (string?)card["gid"], (string?)card["title"] ?? "", LoadAsync);

        // Its story, each step linking to the email it came from.
        var events = (data["events"] as JsonArray ?? []).OfType<JsonObject>().Reverse().ToList();
        if (events.Count > 0)
        {
            var list = new VerticalStackLayout { Spacing = 12 };
            list.Children.Add(new Label { Text = "Updates", FontSize = 17, FontAttributes = FontAttributes.Bold }.Themed(Label.TextColorProperty, DeltaTheme.Text));
            foreach (var ev in events)
            {
                var when = DateTimeOffset.TryParse((string?)ev["at"], out var at) ? at.LocalDateTime.ToString("ddd MMM d, h:mm tt") : "";
                var source = (string?)ev["source"] switch { "digest" => "Informed Delivery", "slip" => "Your photo", "user" => "Marked by hand", "carrier" => "The carrier", _ => "Email" };
                var item = new VerticalStackLayout
                {
                    Spacing = 1,
                    Children =
                    {
                        new Label { Text = PackageUi.StatusName((string?)ev["status"]), FontSize = 14, FontAttributes = FontAttributes.Bold }.Themed(Label.TextColorProperty, DeltaTheme.Text),
                        new Label { Text = (string?)ev["detail"] ?? "", FontSize = 13, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.TextSecondary),
                        new Label { Text = $"{when} · {source}", FontSize = 11 }.Themed(Label.TextColorProperty, DeltaTheme.TextMuted),
                    },
                };
                if ((string?)ev["link"] is { Length: > 0 } link)
                {
                    var tap = new TapGestureRecognizer();
                    tap.Tapped += async (_, _) => await SourceLinks.OpenAsync(link);
                    item.GestureRecognizers.Add(tap);
                }
                list.Children.Add(item);
            }
            _content.Children.Add(DeltaTheme.Card(list));
        }
    }

    private async Task RunAsync(Func<Task> action)
    {
        try
        {
            await action();
            await LoadAsync();
        }
        catch (Exception ex)
        {
            await DisplayAlert("Couldn't save", ex.Message, "OK");
        }
    }
}

/// <summary>Pieces of a package card, shared by the list, the package page and Today.</summary>
internal static class PackageUi
{
    /// <summary>The chip's colours for a tone from Delta: good, info, warn, bad.</summary>
    public static Border Chip(JsonObject card)
    {
        var (bg, ink) = (string?)card["tone"] switch
        {
            "good" => (DeltaTheme.SuccessSoft, DeltaTheme.Success),
            "warn" => (DeltaTheme.WarningSoft, DeltaTheme.Warning),
            "bad" => (DeltaTheme.DangerSoft, DeltaTheme.Danger),
            _ => (DeltaTheme.ChipFill, DeltaTheme.ChipInk),
        };
        return DeltaTheme.Chip((string?)card["chip"] ?? "", bg, ink);
    }

    /// <summary>Store and items with the status chip, as a row for a list.</summary>
    public static View Summary(JsonObject card, Func<Task> onTap)
    {
        var grid = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 12 };
        grid.Add(DeltaTheme.Badge((bool?)card["waiting"] == true ? Icons.Mailbox : Icons.Shipping,
            (string?)card["tone"] is "bad" or "warn" ? DeltaTheme.Amber : DeltaTheme.Teal), 0, 0);
        var text = new VerticalStackLayout { Spacing = 4 };
        text.Children.Add(new Label { Text = (string?)card["title"] ?? "", FontSize = 15, FontAttributes = FontAttributes.Bold }.Themed(Label.TextColorProperty, DeltaTheme.Text));
        // Where it lives (another workspace's) and whether a change is on its way to it.
        var where = string.Join(" · ", new[] { card["whose"] is null ? Workspaces.Of(card, "shopping") : null, (bool?)card["pending"] == true ? "saving…" : null }.OfType<string>());
        if (string.Join(" · ", new[] { where, (string?)card["subtitle"] ?? "" }.Where(x => x.Length > 0)) is { Length: > 0 } sub)
        {
            text.Children.Add(new Label { Text = sub, FontSize = 13, MaxLines = 2, LineBreakMode = LineBreakMode.TailTruncation }.Themed(Label.TextColorProperty, DeltaTheme.TextSecondary));
        }
        text.Children.Add(Chip(card));
        grid.Add(text, 1, 0);
        var view = DeltaTheme.Card(grid, onTap);
        view.Padding = new Thickness(14, 12);
        return view;
    }

    /// <summary>Opens who sees one of the user's own packages at home, or all of them (<paramref name="gid"/> null).</summary>
    public static View ShareButton(DeltaClient delta, string? gid, string text, Func<Task> changed) => DeltaTheme.SheetButton(Icons.People, text, false, async () =>
    {
        if (await delta.GetDeliveryShareAsync(gid) is not { } state)
        {
            await DeltaSheet.NoticeAsync("Couldn't look up who sees it", "Delta can't be reached now, or it isn't yours to share any more.");
            return;
        }
        DeltaSheet.ShowContent(close =>
        {
            var content = new VerticalStackLayout
            {
                Spacing = 10,
                Children = { DeltaTheme.Heading(gid is null ? "Who sees your packages" : $"Share {(string?)state["name"]}", 20), DeltaTheme.Secondary(DeliverySharing.About(gid is null), 14) },
            };
            foreach (var problem in new[] { (string?)state["why"], (string?)state["problem"] is { Length: > 0 } p ? $"Not up to date there: {p}" : null }.OfType<string>())
            {
                content.Children.Add(DeltaTheme.Secondary(problem, 13));
            }
            var picks = new List<(string Person, Picker Pick)>();
            foreach (var person in DeliverySharing.With(state))
            {
                var pick = new Picker
                {
                    Title = $"What {person.Name} sees", ItemsSource = DeliverySharing.Levels.Select(l => l.Text).ToList(),
                    SelectedIndex = Math.Max(0, DeliverySharing.Levels.ToList().FindIndex(l => l.Level == person.Level)),
                };
                picks.Add((person.Id, pick));
                content.Children.Add(DeltaTheme.Secondary($"What {person.Name} sees", 13));
                content.Children.Add(DeltaTheme.Field(pick));
            }
            content.Children.Add(DeltaTheme.Secondary(DeliverySharing.Hint(gid is null), 12));
            content.Children.Add(DeltaTheme.SheetButton(Icons.Check, "Save", true, async () =>
            {
                close();
                try
                {
                    if (await delta.ShareDeliveryAsync(gid, DeliverySharing.Request(picks.Select(x => (x.Person, DeliverySharing.Levels[Math.Max(0, x.Pick.SelectedIndex)].Level)))))
                    {
                        await DeltaSheet.NoticeAsync("Saved", "It's on its way; it can take a minute.");
                    }
                }
                catch (Exception ex)
                {
                    await DeltaSheet.NoticeAsync("Couldn't change who sees it", ex.Message);
                }
                await changed();
            }));
            return new ScrollView { Content = content };
        });
    });

    /// <summary>The page's header: store, items, chip.</summary>
    public static View Head(JsonObject card) => new VerticalStackLayout
    {
        Spacing = 6,
        Children =
        {
            new Label { Text = (string?)card["title"] ?? "", FontSize = 21, FontAttributes = FontAttributes.Bold }.Themed(Label.TextColorProperty, DeltaTheme.Text),
            new Label { Text = (string?)card["subtitle"] ?? "", FontSize = 14, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.TextSecondary),
            Chip(card),
        },
    };

    /// <summary>Ordered → shipped → out for delivery → delivered (or at the post office), filled up to where it is.</summary>
    public static View Steps(JsonObject card)
    {
        var stage = (int?)card["stage"] ?? 0;
        var steps = (card["steps"] as JsonArray ?? []).Select(s => (string?)s ?? "").ToList();
        var grid = new Grid { ColumnSpacing = 4, RowSpacing = 6 };
        for (var i = 0; i < steps.Count; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            var done = i <= stage;
            grid.Add(new BoxView
            {
                HeightRequest = 6,
                CornerRadius = 3,
                Color = done ? (i == stage && (string?)card["tone"] is "bad" or "warn" ? DeltaTheme.Warning.Dark : DeltaTheme.Accent.Dark) : TripUi.Inset,
            }, i, 0);
            grid.Add(new Label
            {
                Text = steps[i],
                FontSize = 11,
                FontAttributes = i == stage ? FontAttributes.Bold : FontAttributes.None,
                LineBreakMode = LineBreakMode.WordWrap,
                TextColor = (i == stage ? DeltaTheme.Text : DeltaTheme.TextMuted).Dark,
            }, i, 1);
        }
        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        return grid;
    }

    public static string StatusName(string? status) => status switch
    {
        "ordered" => "Ordered",
        "labelCreated" => "Label created",
        "inTransit" => "On the way",
        "outForDelivery" => "Out for delivery",
        "delivered" => "Delivered",
        "held" => "Waiting at the post office",
        "attempted" => "Delivery attempted",
        "exception" => "Delayed",
        "returned" => "Going back to the sender",
        "cancelled" => "Cancelled",
        "pickedUp" => "Picked up",
        _ => status ?? "",
    };
}

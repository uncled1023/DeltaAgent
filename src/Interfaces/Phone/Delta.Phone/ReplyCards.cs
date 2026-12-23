using System.Text.Json.Nodes;
using Delta.Phone.Assistant;
using Delta.Phone.Sealing;
using Delta.Sealing;

namespace Delta.Phone;

/// <summary>
/// The cards Delta puts under a chat reply ({kind, data}): a package (the same card as the Packages page; tap for its page),
/// a reply Delta drafted (the text, Copy, and Open in Messages or the mail app, filled in; Delta never sends it), or how long
/// it takes to get somewhere (tap for the way in Google Maps).
/// </summary>
internal static class ReplyCards
{
    public static View? View(JsonObject card) => (string?)card["kind"] switch
    {
        "package" when card["data"] is JsonObject p => PackageUi.Summary(p, () => OpenPackageAsync(p)),
        "draft" when card["data"] is JsonObject d => Draft(d),
        "route" when card["data"] is JsonObject r => Route(r),
        "sealed" when (string?)card["data"]?["ref"] is { Length: > 0 } r => SealedCard(r),
        _ => null,
    };

    /// <summary>
    /// Workspace content (docs/sealing.md): Delta passed on only its ref; the phone fetches the ciphertext and opens it with
    /// its Keystore key. Shown here only: Delta's model never read it, and it isn't spoken or sent to the watch.
    /// </summary>
    private static View SealedCard(string @ref)
    {
        var title = new Label { Text = "Opening…", FontSize = 16, FontAttributes = FontAttributes.Bold, LineBreakMode = LineBreakMode.WordWrap }
            .Themed(Label.TextColorProperty, DeltaTheme.Text);
        var body = new VerticalStackLayout { Spacing = 6 };
        var stack = new VerticalStackLayout { Spacing = 8, Children = { DeltaTheme.Eyebrow(Icons.Lock, @ref.Split(':')[0]), title, body } };
        _ = Sealed.OpenAsync(@ref).ContinueWith(t => MainThread.BeginInvokeOnMainThread(() =>
        {
            var item = t.Result;
            if (item.Error is { } error)
            {
                title.Text = error;  // why, then what to do about it (or that there's nothing to do)
                if (item.Help is { } help)
                {
                    body.Children.Add(DeltaTheme.Secondary(help, 13));
                }
                return;
            }
            title.Text = item.Title ?? SealedRefs.Placeholder(@ref.Split(':')[0]);
            if (item.Body is { Length: > 0 } text)
            {
                body.Children.Add(new Label { FormattedText = ChatTemplateSelector.Markdown(text), FontSize = 15, LineBreakMode = LineBreakMode.WordWrap }
                    .Themed(Label.TextColorProperty, DeltaTheme.Text));
            }
            foreach (var (label, value) in item.Fields)
            {
                body.Children.Add(DeltaTheme.Secondary($"{label}: {value}", 13));
            }
        }), TaskScheduler.Default);
        return DeltaTheme.Card(stack);
    }

    private static Task OpenPackageAsync(JsonObject p) =>
        Shell.Current is { } shell && IPlatformApplication.Current?.Services.GetService<DeltaClient>() is { } delta
            ? shell.Navigation.PushAsync(new PackagePage(delta, DeltaClient.PackageKey(p), (string?)p["title"] ?? "Package"))
            : Task.CompletedTask;

    private static View Draft(JsonObject d)
    {
        var email = (string?)d["channel"] == "email";
        var text = (string?)d["text"] ?? "";
        var to = (string?)d["to"] ?? "";
        var stack = new VerticalStackLayout { Spacing = 8 };
        stack.Children.Add(DeltaTheme.Eyebrow(email ? Icons.Mail : Icons.Chat, $"{(email ? "Email" : "Text")} to {(string?)d["person"]}"));
        if (to.Length > 0)
        {
            stack.Children.Add(DeltaTheme.Secondary(to, 12));
        }
        if ((string?)d["subject"] is { Length: > 0 } subject)
        {
            stack.Children.Add(DeltaTheme.Secondary($"Subject: {subject}", 13));
        }
        stack.Children.Add(new Border
        {
            Padding = new Thickness(12, 10),
            StrokeThickness = 0,
            StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 12 },
            Content = new Label { Text = text, FontSize = 15, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.Text),
        }.Themed(VisualElement.BackgroundColorProperty, DeltaTheme.CardAlt));
        if ((string?)d["note"] is { Length: > 0 } note)
        {
            stack.Children.Add(DeltaTheme.Secondary(note, 12));
        }
        var actions = new FlexLayout { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap };
        actions.Children.Add(DeltaTheme.SuggestionChip("Copy", async () =>
        {
            await Clipboard.Default.SetTextAsync(text);
#if ANDROID
            Android.Widget.Toast.MakeText(Platform.AppContext, "Copied", Android.Widget.ToastLength.Short)?.Show();
#endif
        }));
        if ((string?)d["openUrl"] is { Length: > 0 } open)
        {
            actions.Children.Add(DeltaTheme.SuggestionChip(email ? "Open in mail" : "Open in Messages", () => Launch(open)));
        }
        if ((string?)d["threadUrl"] is { Length: > 0 } thread)
        {
            actions.Children.Add(DeltaTheme.SuggestionChip("Their email", () => Launch(thread)));
        }
        stack.Children.Add(actions);
        return DeltaTheme.Card(stack);
    }

    private static string WayIcon(JsonNode? mode) => (string?)mode switch { "walk" => Icons.Walk, "transit" => Icons.Train, _ => Icons.Car };

    // The maps shown lately, in memory only: the list makes a row's views again each time it scrolls into view.
    private static readonly Dictionary<string, (DateTimeOffset At, byte[] Image)> Maps = [];

    /// <summary>
    /// The map of the way there, asked for as the card is shown (Google's pictures may not be kept) and shown whole, with
    /// Google's name on it. Without one the card is as it was; a key that needs something says what.
    /// </summary>
    private static View RouteMap(JsonObject map, string url)
    {
        var image = new Image { Aspect = Aspect.AspectFit, HeightRequest = 130 };
        image.SizeChanged += (_, _) =>
        {
            if (image.Width > 0 && Math.Abs(image.HeightRequest - (image.Width * 280 / 640)) > 1)
            {
                image.HeightRequest = image.Width * 280 / 640;  // the picture's own shape
            }
        };
        SemanticProperties.SetDescription(image, "Map of the way there");
        var box = new Border
        {
            StrokeThickness = 0, StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 12 }, Content = image,
        }.Themed(VisualElement.BackgroundColorProperty, DeltaTheme.CardAlt);
        var tap = new TapGestureRecognizer();
        tap.Tapped += async (_, _) => await Launch(url);
        box.GestureRecognizers.Add(tap);
        _ = LoadAsync();
        return box;

        async Task LoadAsync()
        {
            var key = map.ToJsonString();
            foreach (var old in Maps.Where(m => DateTimeOffset.Now - m.Value.At > TimeSpan.FromMinutes(10)).Select(m => m.Key).ToList())
            {
                Maps.Remove(old);
            }
            try
            {
                if (!Maps.TryGetValue(key, out var shown))
                {
                    if (IPlatformApplication.Current?.Services.GetService<DeltaClient>() is not { } delta)
                    {
                        box.IsVisible = false;
                        return;
                    }
                    var (bytes, note) = await delta.GetRouteMapAsync(map);
                    if (bytes is null)
                    {
                        box.IsVisible = note is not null;
                        if (note is not null)
                        {
                            box.Padding = new Thickness(12, 10);
                            box.Content = DeltaTheme.Secondary(note, 12);
                        }
                        return;
                    }
                    Maps[key] = shown = (DateTimeOffset.Now, bytes);
                }
                image.Source = ImageSource.FromStream(() => new MemoryStream(shown.Image));
            }
            catch (Exception)
            {
                box.IsVisible = false;  // out of reach: the rest of the card is still right
            }
        }
    }

    /// <summary>The map, the time, the traffic, when to leave, the other ways, and the way there in Google Maps. Delta words all of it.</summary>
    private static View Route(JsonObject r)
    {
        var (soft, ink) = (string?)r["tone"] switch
        {
            "good" => (DeltaTheme.SuccessSoft, DeltaTheme.Success),
            "warn" => (DeltaTheme.WarningSoft, DeltaTheme.Warning),
            "bad" => (DeltaTheme.DangerSoft, DeltaTheme.Danger),
            _ => (DeltaTheme.ChipFill, DeltaTheme.ChipInk),
        };
        var stack = new VerticalStackLayout { Spacing = 8 };
        if (r["map"] is JsonObject map)
        {
            stack.Children.Add(RouteMap(map, (string?)r["url"] ?? ""));
        }
        var place = new VerticalStackLayout { Spacing = 1, Children = { DeltaTheme.Heading((string?)r["title"] ?? "", 16) } };
        if ((string?)r["address"] is { Length: > 0 } address)
        {
            place.Children.Add(DeltaTheme.Secondary(address, 12));
        }
        place.Children.Add(DeltaTheme.Secondary($"From {(string?)r["from"]}", 12));
        var head = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 12 };
        head.Add(DeltaTheme.Icon(WayIcon(r["mode"]), 26, ink), 0, 0);
        head.Add(place, 1, 0);
        stack.Children.Add(head);

        var time = new FlexLayout { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap, AlignItems = Microsoft.Maui.Layouts.FlexAlignItems.Center };
        var duration = DeltaTheme.Heading((string?)r["duration"] ?? "", 28);
        duration.Margin = new Thickness(0, 0, 10, 0);
        time.Children.Add(duration);
        if ((string?)r["chip"] is { Length: > 0 } chip)
        {
            time.Children.Add(DeltaTheme.Chip(chip, soft, ink));
        }
        stack.Children.Add(time);
        stack.Children.Add(new Label { Text = (string?)r["timing"] ?? "", FontSize = 15, FontAttributes = FontAttributes.Bold, LineBreakMode = LineBreakMode.WordWrap }
            .Themed(Label.TextColorProperty, (bool?)r["late"] == true ? DeltaTheme.Warning : DeltaTheme.Text));
        if ((string?)r["detail"] is { Length: > 0 } detail)
        {
            stack.Children.Add(DeltaTheme.Secondary(detail, 13));
        }
        foreach (var other in (r["others"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var row = new Grid
            {
                ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)],
                ColumnSpacing = 8,
            };
            row.Add(DeltaTheme.Icon(WayIcon(other["mode"]), 16, DeltaTheme.TextMuted), 0, 0);
            row.Add(DeltaTheme.Secondary($"{(string?)other["text"]} · {(string?)other["detail"]}", 13), 1, 0);
            row.Add(DeltaTheme.Body((string?)other["duration"] ?? "", 13), 2, 0);
            stack.Children.Add(row);
        }
        if ((string?)r["url"] is { Length: > 0 } url)
        {
            stack.Children.Add(DeltaTheme.SuggestionChip("Open in Google Maps", () => Launch(url)));
        }
        stack.Children.Add(DeltaTheme.Secondary((string?)r["asOf"] ?? "", 12));
        return DeltaTheme.Card(stack);
    }

    private static async Task Launch(string url)
    {
        try
        {
            await Launcher.Default.OpenAsync(new Uri(url));
        }
        catch (Exception)
        {
            // No app for it (no Messages or mail app): the text can still be copied.
        }
    }
}

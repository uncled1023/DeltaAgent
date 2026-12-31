using System.Text.Json.Nodes;
using Microsoft.Maui.Controls.Shapes;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// The Trips tab: a big card per upcoming trip (countdown, where and when, the weather there, its
/// bookings as pills, Delta's top heads-up), then standalone plans. A card opens the trip's page; a
/// pill or plan opens that booking's page. Pull down to refresh.
/// </summary>
public sealed class TripsPage : ContentPage
{
    private readonly DeltaClient _delta;
    private readonly VerticalStackLayout _content = new() { Padding = new Thickness(16, 4, 16, 28), Spacing = 12 };
    private readonly RefreshView _refresh;

    public TripsPage(DeltaClient delta)
    {
        _delta = delta;
        Title = "Trips";
        Shell.SetNavBarIsVisible(this, false);
        SystemBars.PadBelowStatusBar(this);
        this.Styled();
        var title = new Label { Text = "Trips", FontSize = 26, FontAttributes = FontAttributes.Bold, Margin = new Thickness(4, 14, 0, 4) }
            .Themed(Label.TextColorProperty, DeltaTheme.Text);
        _content.Children.Add(title);
        _content.Children.Add(new LoadingView());
        _refresh = new RefreshView { Content = new ScrollView { Content = _content } };
        _refresh.Themed(RefreshView.RefreshColorProperty, DeltaTheme.Accent);
        _refresh.Refreshing += async (_, _) => await LoadAsync();
        Content = _refresh;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        JsonObject? data = null;
        string? error = null;
        try
        {
            data = await _delta.GetTripsAsync();
            await Sealing.Sealed.OpenCardsAsync(data);  // a Sealed workspace's bookings, on an approved phone
        }
        catch (Exception ex)
        {
            error = $"Couldn't reach Delta: {ex.Message}";
        }
        _refresh.IsRefreshing = false;
        while (_content.Children.Count > 1)
        {
            _content.Children.RemoveAt(1);
        }
        if (error is not null)
        {
            _content.Children.Add(TripUi.Note(error));
            return;
        }
        var trips = data?["trips"] as JsonArray ?? [];
        var plans = data?["plans"] as JsonArray ?? [];
        var theirs = TripSharing.Theirs(data);
        if (trips.Count == 0 && plans.Count == 0 && theirs.Count == 0)
        {
            _content.Children.Add(TripUi.Note("No trips yet. Delta finds them in confirmation emails (flights, hotels, cars, tickets, tables)."));
            return;
        }
        var first = true;
        foreach (var trip in trips.OfType<JsonObject>())
        {
            _content.Children.Add(TripCard(trip, first));
            first = false;
        }
        if (plans.Count > 0)
        {
            _content.Children.Add(DeltaTheme.SectionLabel($"Plans · {plans.Count}"));
            foreach (var plan in plans.OfType<JsonObject>())
            {
                _content.Children.Add(TripUi.BookingRow(plan, () => OpenBooking(plan), card: true));
            }
        }
        // What others at home share that the user isn't going on.
        foreach (var (whose, shared) in theirs)
        {
            _content.Children.Add(DeltaTheme.SectionLabel($"{whose}'s trips and plans"));
            foreach (var trip in shared)
            {
                if ((bool?)trip["trip"] == true)
                {
                    _content.Children.Add(DeltaTheme.Secondary($"{(string?)trip["title"]} · {(string?)trip["dates"]}", 13).Apply(l => l.Margin = new Thickness(4, 4, 0, 0)));
                }
                foreach (var b in (trip["bookings"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    _content.Children.Add(TripUi.BookingRow(b, () => OpenBooking(b), card: true));
                }
            }
        }
    }

    private View TripCard(JsonObject trip, bool next)
    {
        var days = (int?)trip["days"] ?? 0;
        var header = TripUi.Header(trip, next ? "NEXT TRIP" : "TRIP", days);
        if (trip["weather"] is JsonObject w)
        {
            header.Add(new HorizontalStackLayout
            {
                Spacing = 4,
                VerticalOptions = LayoutOptions.Start,
                Children =
                {
                    DeltaTheme.Icon(TodayPage.WeatherIcon((string?)w["condition"], true), 20, DeltaTheme.Warning),
                    new Label { Text = $"{w["high"]}°", FontSize = 14, FontAttributes = FontAttributes.Bold, VerticalOptions = LayoutOptions.Center }
                        .Themed(Label.TextColorProperty, DeltaTheme.TextSecondary),
                },
            }, 2, 0);
        }
        var stack = new VerticalStackLayout { Spacing = 12, Children = { header } };

        var pills = new FlexLayout { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap, Margin = new Thickness(0, 0, 0, -8) };
        foreach (var b in (trip["bookings"] as JsonArray ?? []).OfType<JsonObject>())
        {
            pills.Children.Add(TripUi.Pill(TripUi.KindIcon(b), (string?)b["short"] ?? (string?)b["title"] ?? "", () => OpenBooking(b)));
        }
        stack.Children.Add(pills);
        if ((string?)trip["seen"] is { Length: > 0 } seen)
        {
            stack.Children.Add(DeltaTheme.Secondary(seen, 12));
        }
        if (trip["note"] is JsonObject note)
        {
            stack.Children.Add(TripUi.NoteBox(note));
        }
        var card = DeltaTheme.Card(stack, () => Navigation.PushAsync(new TripPage(_delta, (string?)trip["key"] ?? "", (string?)trip["destination"] ?? "Trip")));
        card.Padding = new Thickness(16);
        return card;
    }

    private Task OpenBooking(JsonObject b) => DeltaClient.BookingKey(b) is { } key
        ? Navigation.PushAsync(new BookingPage(_delta, key, (string?)b["kind"] ?? "")) : Task.CompletedTask;
}

/// <summary>A trip's page: Delta's take, the weather there by day, and the schedule day by day with travel between things.</summary>
public sealed class TripPage : ContentPage
{
    private readonly DeltaClient _delta;
    private readonly string _key;
    private readonly VerticalStackLayout _content = new() { Padding = new Thickness(16, 8, 16, 28), Spacing = 10 };

    public TripPage(DeltaClient delta, string key, string destination)
    {
        _delta = delta;
        _key = key;
        Title = destination;
        this.Styled();
        _content.Children.Add(new LoadingView());
        Content = new ScrollView { Content = _content };
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        JsonObject? trip;
        try
        {
            trip = await _delta.GetTripAsync(_key);
            await Sealing.Sealed.OpenCardsAsync(trip);
        }
        catch (Exception ex)
        {
            _content.Children.Clear();
            _content.Children.Add(TripUi.Note($"Couldn't reach Delta: {ex.Message}"));
            return;
        }
        _content.Children.Clear();
        if (trip is null)
        {
            _content.Children.Add(TripUi.Note("This trip isn't there any more."));
            return;
        }
        Render(trip);
    }

    private void Render(JsonObject trip)
    {
        // Where, when, and Delta's take.
        var top = new VerticalStackLayout { Spacing = 10 };
        var header = TripUi.Header(trip, null, (int?)trip["days"] ?? 0);
        top.Children.Add(header);
        var notes = (trip["notes"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (notes.Count > 0)
        {
            top.Children.Add(new Label { Text = "DELTA'S TAKE", FontSize = 11, FontAttributes = FontAttributes.Bold, CharacterSpacing = 0.9, Margin = new Thickness(2, 4, 0, 0) }
                .Themed(Label.TextColorProperty, DeltaTheme.TextMuted));
            foreach (var note in notes)
            {
                top.Children.Add(TripUi.NoteBox(note));
            }
        }
        // Each Sealed workspace's side of the trip: its cleaned line, and its full notes opened here if this phone is approved.
        foreach (var w in (trip["workspaceNotes"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var name = Workspaces.Name((string?)w["workspace"] ?? "");
            if ((string?)w["line"] is { Length: > 0 } line)
            {
                top.Children.Add(TripUi.NoteBox(new JsonObject { ["kind"] = "info", ["text"] = $"{name}: {line}" }));
            }
            if ((string?)w["card"] is { Length: > 0 } sealedRef
                && ReplyCards.View(new JsonObject { ["kind"] = "sealed", ["data"] = new JsonObject { ["id"] = sealedRef, ["ref"] = sealedRef } }) is { } sealedView)
            {
                top.Children.Add(sealedView);
            }
        }
        if ((string?)trip["seen"] is { Length: > 0 } seen)
        {
            top.Children.Add(DeltaTheme.Secondary(seen, 12));
        }
        if ((bool?)trip["shareable"] == true)
        {
            top.Children.Add(TripUi.ShareButton(_delta, _key, trip, LoadAsync));
        }
        var card = DeltaTheme.Card(top);
        card.Padding = new Thickness(16);
        _content.Children.Add(card);

        // The weather there.
        var weather = (trip["weather"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (weather.Count > 0)
        {
            var typical = weather.Any(w => (bool?)w["typical"] == true);
            _content.Children.Add(DeltaTheme.SectionLabel(typical ? "Weather · typical for these dates" : "Weather · forecast"));
            var row = new Grid { ColumnSpacing = 6 };
            for (var i = 0; i < weather.Count; i++)
            {
                row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
                var w = weather[i];
                row.Add(new Border
                {
                    Padding = new Thickness(4, 8),
                    StrokeThickness = 0,
                    StrokeShape = new RoundRectangle { CornerRadius = 14 },
                    BackgroundColor = TripUi.Inset,
                    Content = new VerticalStackLayout
                    {
                        Spacing = 2,
                        Children =
                        {
                            TripUi.Centered((string?)w["day"] ?? "", 11, DeltaTheme.TextSecondary),
                            DeltaTheme.Icon(TodayPage.WeatherIcon((string?)w["condition"], true), 22, DeltaTheme.Warning).Apply(l => l.HorizontalOptions = LayoutOptions.Center),
                            TripUi.Centered($"{w["high"]}°", 14, DeltaTheme.Text, bold: true),
                            TripUi.Centered($"{w["low"]}°", 11, DeltaTheme.TextMuted),
                        },
                    },
                }, i, 0);
            }
            _content.Children.Add(row);
        }

        // Day by day.
        var firstDay = true;
        foreach (var day in (trip["schedule"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var dayRow = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)], Margin = new Thickness(0, 6, 0, 0) };
            dayRow.Add(DeltaTheme.SectionLabel((string?)day["date"] ?? ""), 0, 0);
            if (firstDay && trip["fromHome"] is JsonObject home)
            {
                dayRow.Add(TripUi.Leg(Icons.Car, $"{TripUi.Duration((int?)home["minutes"] ?? 0)} drive from home"), 1, 0);
            }
            firstDay = false;
            _content.Children.Add(dayRow);
            var items = new VerticalStackLayout();
            foreach (var item in (day["items"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (items.Children.Count > 0)
                {
                    items.Children.Add(new BoxView { HeightRequest = 1, Color = Colors.White.WithAlpha(0.06f), Margin = new Thickness(46, 0, 0, 0) });
                }
                items.Children.Add(TripUi.ScheduleRow(item, () => DeltaClient.BookingKey(item) is { } key
                    ? Navigation.PushAsync(new BookingPage(_delta, key, (string?)item["kind"] ?? "")) : Task.CompletedTask));
            }
            var dayCard = DeltaTheme.Card(items);
            dayCard.Padding = new Thickness(14, 4);
            _content.Children.Add(dayCard);
        }
    }
}

/// <summary>
/// A booking's page: what matters for its kind (a flight's status, live position and when to leave
/// for the airport; a stay's check-in and check-out; a reservation's time and party), how far it is
/// from the rest of the trip, the confirmation (tap to copy), and buttons for directions and the email.
/// </summary>
public sealed class BookingPage : ContentPage
{
    private readonly DeltaClient _delta;
    private readonly string _id;
    private readonly VerticalStackLayout _content = new() { Padding = new Thickness(16, 8, 16, 28), Spacing = 12 };

    /// <param name="id">The booking's key: Delta's own booking's number, or another workspace's global id.</param>
    public BookingPage(DeltaClient delta, string id, string kind)
    {
        _delta = delta;
        _id = id;
        Title = kind switch { "flight" => "Flight", "hotel" => "Stay", "car" => "Rental car", "train" or "bus" => "Trip", "restaurant" => "Reservation", "appointment" => "Appointment", "meeting" => "Meeting", "errand" => "Errand", _ => "Booking" };
        this.Styled();
        if (kind == "flight")
        {
            ToolbarItems.Add(new ToolbarItem { Text = "Refresh", IconImageSource = DeltaTheme.IconSource(Icons.Refresh, 24, DeltaTheme.TextSecondary), Command = new Command(async () => await LoadAsync()) });
        }
        _content.Children.Add(new LoadingView());
        Content = new ScrollView { Content = _content };
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        JsonObject? b;
        try
        {
            b = await _delta.GetBookingAsync(_id);
        }
        catch (Exception ex)
        {
            _content.Children.Clear();
            _content.Children.Add(TripUi.Note($"Couldn't reach Delta: {ex.Message}"));
            return;
        }
        _content.Children.Clear();
        if (b is null)
        {
            _content.Children.Add(TripUi.Note("This booking isn't there any more."));
            return;
        }
        Render(b);
        if ((bool?)b["shareable"] == true)
        {
            _content.Children.Add(TripUi.ShareButton(_delta, _id, b, LoadAsync));
        }
        if (b["whose"] is null)
        {
            await HideUi.AddToAsync(_content, _delta, _id, (string?)b["title"] ?? "", LoadAsync);
        }
    }

    private void Render(JsonObject b)
    {
        var kind = (string?)b["kind"] ?? "";
        var top = new VerticalStackLayout { Spacing = 12 };
        var titleRow = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 12 };
        titleRow.Add(DeltaTheme.Badge(TripUi.KindIcon(b), TripUi.KindTone(kind), 46), 0, 0);
        titleRow.Add(new VerticalStackLayout
        {
            Spacing = 2,
            VerticalOptions = LayoutOptions.Center,
            Children =
            {
                new Label { Text = (string?)b["title"] ?? "", FontSize = 20, FontAttributes = FontAttributes.Bold, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.Text),
                new Label { Text = TripUi.SourceLine(b), FontSize = 12 }.Themed(Label.TextColorProperty, DeltaTheme.TextMuted),
            },
        }, 1, 0);
        top.Children.Add(titleRow);
        if ((string?)b["whose"] is { Length: > 0 } whose)
        {
            top.Children.Add(TripUi.NoteBox(new JsonObject { ["kind"] = "info", ["text"] = $"{whose} shares this with you.{((bool?)b["mayChange"] == true ? " You can change it on Delta's website: the change is made on their trips too." : "")}" }));
        }
        else if ((string?)b["seen"] is { Length: > 0 } seen)
        {
            top.Children.Add(DeltaTheme.Secondary(seen, 12));
        }
        if ((string?)b["status"] == "cancelled")
        {
            top.Children.Add(TripUi.NoteBox(new JsonObject { ["kind"] = "warn", ["icon"] = "warning", ["text"] = "This booking was cancelled." }));
        }
        // Delta's notes about this booking: the same ones (and flag) as on the trip page.
        foreach (var note in (b["notes"] as JsonArray ?? []).OfType<JsonObject>())
        {
            top.Children.Add(TripUi.NoteBox(note));
        }

        if (kind == "flight" && b["flight"] is JsonObject flight)
        {
            top.Children.Add(FlightView(b, flight));
        }
        else if (b["checkIn"] is not null)
        {
            top.Children.Add(TripUi.Tiles(("Check in", (string?)b["checkIn"] ?? "", ""), ("Check out", (string?)b["checkOut"] ?? "", $"{b["nights"]} nights")));
        }
        else
        {
            top.Children.Add(TripUi.Tiles(("When", (string?)b["start"] ?? "", (string?)b["sub"] ?? "")));
        }

        var nearby = (b["nearby"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (nearby.Count > 0)
        {
            var text = string.Join("; ", nearby.Select(n => $"{TripUi.Duration((int?)n["minutes"] ?? 0)} {((bool?)n["walk"] == true ? "walk" : "drive")} to {(string?)n["title"]}"));
            top.Children.Add(TripUi.NoteBox(new JsonObject { ["kind"] = "info", ["icon"] = nearby.Any(n => (bool?)n["walk"] == true) ? "directions_walk" : "directions_car", ["text"] = text }));
        }
        var card = DeltaTheme.Card(top);
        card.Padding = new Thickness(16);
        _content.Children.Add(card);

        // The details.
        var rows = new VerticalStackLayout();
        void Row(string label, string value, Func<Task>? tap = null, string? icon = null)
        {
            if (value.Length == 0)
            {
                return;
            }
            if (rows.Children.Count > 0)
            {
                rows.Children.Add(new BoxView { HeightRequest = 1, Color = Colors.White.WithAlpha(0.06f) });
            }
            rows.Children.Add(TripUi.KeyValue(label, value, tap, icon));
        }
        var confirmation = (string?)b["confirmation"] ?? "";
        Row("Confirmation", confirmation, async () =>
        {
            await Clipboard.SetTextAsync(confirmation);
            await DisplayAlert("Copied", $"Confirmation {confirmation} is on the clipboard.", "OK");
        }, Icons.Copy);
        Row("Details", (string?)b["details"] ?? "");
        var address = (string?)b["address"] ?? "";
        Row("Address", address, () => Directions(b), Icons.Map);
        if (rows.Children.Count > 0)
        {
            var details = DeltaTheme.Card(rows);
            details.Padding = new Thickness(14, 4);
            _content.Children.Add(details);
        }

        if (b["whose"] is null && DeltaClient.Parts((string?)b["key"] ?? _id) is { } at && _delta.Places?.List.Any(p => p.Name == at.Owner) != false)
        {
            _content.Children.Add(HistoryPage.Button(this, _delta, "booking", at.Local, (string?)b["title"] ?? "", at.Owner));
        }

        var buttons = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 8 };
        var hasPlace = address.Length > 0 || b["location"] is JsonObject;
        if (hasPlace)
        {
            buttons.Add(DeltaTheme.SheetButton(Icons.Map, "Directions", true, () => Directions(b)), 0, 0);
        }
        if ((string?)b["link"] is { } link)
        {
            var (icon, label) = (string?)b["source"] switch
            {
                "calendar" => (Icons.EditCalendar, "Open in Calendar"),
                "text" => (Icons.Sms, "Open the texts"),
                "voicemail" => (Icons.Voicemail, "Open the voicemail"),
                _ => (Icons.Mail, "Open the email"),
            };
            var open = DeltaTheme.SheetButton(icon, label, !hasPlace, () => SourceLinks.OpenAsync(link));
            buttons.Add(open, hasPlace ? 1 : 0, 0);
            if (!hasPlace)
            {
                Grid.SetColumnSpan(open, 2);
            }
        }
        if (buttons.Children.Count > 0)
        {
            _content.Children.Add(buttons);
        }
    }

    private static View FlightView(JsonObject b, JsonObject flight)
    {
        var stack = new VerticalStackLayout { Spacing = 10 };
        var status = (string?)flight["status"];
        var head = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)] };
        head.Add(new Label { Text = (string?)b["flightNumber"] ?? (string?)b["title"] ?? "", FontSize = 15, FontAttributes = FontAttributes.Bold, VerticalOptions = LayoutOptions.Center }
            .Themed(Label.TextColorProperty, DeltaTheme.Text), 0, 0);
        if (status is { Length: > 0 } s && s != "unknown")
        {
            var (text, bad) = s switch
            {
                "onTime" => ("On time", false), "delayed" => ("Delayed", true), "boarding" => ("Boarding", false), "departed" => ("Departed", false),
                "landed" => ("Landed", false), "cancelled" => ("Cancelled", true), "gateChange" => ("Gate change", true), "checkIn" => ("Check-in open", false),
                _ => (s, false),
            };
            head.Add(DeltaTheme.Chip(text, bad ? DeltaTheme.DangerSoft : DeltaTheme.SuccessSoft, bad ? DeltaTheme.Danger : DeltaTheme.Success), 1, 0);
        }
        stack.Children.Add(head);

        // DEN ✈ PDX
        var route = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)], ColumnSpacing = 10 };
        route.Add(TripUi.Airport((string?)b["fromPlace"] ?? ""), 0, 0);
        route.Add(DeltaTheme.Icon(Icons.Flight, 22, DeltaTheme.Accent).Apply(l => { l.HorizontalOptions = LayoutOptions.Center; l.Rotation = 90; }), 1, 0);
        route.Add(TripUi.Airport((string?)b["toPlace"] ?? "", end: true), 2, 0);
        stack.Children.Add(route);

        var gate = string.Join(" · ", new[] { (string?)flight["terminal"] is { Length: > 0 } t ? $"Terminal {t}" : "", (string?)flight["gate"] is { Length: > 0 } g ? $"Gate {g}" : "" }.Where(x => x.Length > 0));
        stack.Children.Add(TripUi.Tiles(("Departs", (string?)flight["departs"] ?? "", gate), ("Arrives", (string?)flight["arrives"] ?? "", "")));

        if (flight["live"] is JsonObject live)
        {
            var text = (bool?)live["airborne"] == true
                ? $"In the air at {((int?)live["altitude"] ?? 0):N0} ft, {(int?)live["speed"] ?? 0} kt" + ((int?)live["minutesToGo"] is { } m ? $"; about {TripUi.Duration(m)} to go" : "")
                : "On the ground";
            stack.Children.Add(TripUi.NoteBox(new JsonObject { ["kind"] = "info", ["icon"] = "flight", ["text"] = text }));
        }
        if ((string?)b["leaveBy"] is { Length: > 0 } leave)
        {
            stack.Children.Add(TripUi.NoteBox(new JsonObject { ["kind"] = "good", ["icon"] = "directions_car", ["text"] = $"Leave home by {leave} to be at the airport in time." }));
        }
        if ((string?)flight["summary"] is { Length: > 0 } summary)
        {
            var from = (string?)flight["source"] == "email" ? "the airline's email" : "the airline's app";
            stack.Children.Add(new Label { Text = $"{summary} (from {from})", FontSize = 12 }.Themed(Label.TextColorProperty, DeltaTheme.TextMuted));
        }
        else if (status is null)
        {
            stack.Children.Add(new Label { Text = "Gate, delays and boarding show up here from the airline's app notifications and emails; its live position once it's flying.", FontSize = 12, LineBreakMode = LineBreakMode.WordWrap }
                .Themed(Label.TextColorProperty, DeltaTheme.TextMuted));
        }
        return stack;
    }

    private static Task Directions(JsonObject b)
    {
        // The address as booked; else where Delta located it (a venue found by name); else the name.
        var address = (string?)b["address"] ?? "";
        var at = b["location"] as JsonObject;
        SourceLinks.OpenDirections((double?)at?["lat"], (double?)at?["lon"], address.Length > 0 ? address : at is null ? (string?)b["title"] ?? "" : "");
        return Task.CompletedTask;
    }
}

/// <summary>Pieces shared by the trip pages.</summary>
internal static class TripUi
{
    public static readonly Color Inset = Color.FromArgb("#222A5A");

    /// <summary>Opens who sees a trip or plan at home, and whether they're going too.</summary>
    public static View ShareButton(DeltaClient delta, string key, JsonObject item, Func<Task> changed) => DeltaTheme.SheetButton(Icons.People, TripSharing.Button(item), false, async () =>
    {
        if (await delta.GetTripShareAsync(key) is not { } state)
        {
            await DeltaSheet.NoticeAsync("Couldn't look up who sees it", "Delta can't be reached now, or it isn't yours to share any more.");
            return;
        }
        DeltaSheet.ShowContent(close =>
        {
            var content = new VerticalStackLayout
            {
                Spacing = 10,
                Children = { DeltaTheme.Heading($"Share {(string?)state["name"]}", 20), DeltaTheme.Secondary(TripSharing.About(state), 14) },
            };
            foreach (var problem in new[] { (string?)state["why"], (string?)state["problem"] is { Length: > 0 } p ? $"Not up to date there: {p}" : null }.OfType<string>())
            {
                content.Children.Add(DeltaTheme.Secondary(problem, 13));
            }
            var picks = new List<(string Person, Picker Pick, Switch Going)>();
            foreach (var person in TripSharing.With(state))
            {
                var pick = new Picker
                {
                    Title = $"What {person.Name} sees", ItemsSource = TripSharing.Levels.Select(l => l.Text).ToList(),
                    SelectedIndex = Math.Max(0, TripSharing.Levels.ToList().FindIndex(l => l.Level == person.Level)),
                };
                var going = new Switch { IsToggled = person.Going };
                var line = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)], IsVisible = pick.SelectedIndex > 0 };
                line.Add(DeltaTheme.Secondary($"{person.Name} is going too", 14).Apply(l => l.VerticalOptions = LayoutOptions.Center), 0, 0);
                line.Add(going, 1, 0);
                pick.SelectedIndexChanged += (_, _) => line.IsVisible = pick.SelectedIndex > 0;
                picks.Add((person.Id, pick, going));
                content.Children.Add(DeltaTheme.Secondary($"What {person.Name} sees", 13));
                content.Children.Add(DeltaTheme.Field(pick));
                content.Children.Add(line);
            }
            content.Children.Add(DeltaTheme.Secondary("Someone who's going has it on their own trips, and their Delta reminds them of it. For someone who isn't, it's kept apart, as yours. " +
                "A confirmation number is enough to change or cancel a booking.", 12));
            content.Children.Add(DeltaTheme.SheetButton(Icons.Check, "Save", true, async () =>
            {
                close();
                try
                {
                    if (await delta.ShareTripAsync(key, TripSharing.Request(picks.Select(x => (x.Person, TripSharing.Levels[Math.Max(0, x.Pick.SelectedIndex)].Level, x.Going.IsToggled)))))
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

    public static string KindIcon(JsonObject b) => TodayPage.KindIcon((string?)b["kind"]);

    /// <summary>Where Delta learned of it: "Booked with Lakeside Park", "From your calendar", "Planned by text with Sam".</summary>
    public static string SourceLine(JsonObject b)
    {
        var who = (string?)b["provider"] ?? "";
        return (string?)b["source"] switch
        {
            "calendar" => "From your calendar",
            "text" => who.Length > 0 ? $"Planned by text with {who}" : "Planned by text",
            "voicemail" => who.Length > 0 ? $"From a voicemail from {who}" : "From a voicemail",
            _ => who.Length > 0 ? $"Booked with {who}" : "",
        };
    }

    public static DeltaTheme.Tone KindTone(string kind) => kind switch
    {
        "flight" => DeltaTheme.Blue,
        "hotel" => DeltaTheme.Purple,
        "car" or "train" or "bus" => DeltaTheme.Teal,
        "restaurant" => DeltaTheme.Amber,
        "event" => DeltaTheme.Pink,
        "meeting" => DeltaTheme.Purple,
        "errand" => DeltaTheme.Teal,
        _ => DeltaTheme.Green,
    };

    /// <summary>Countdown, where, and when (with nights).</summary>
    public static Grid Header(JsonObject trip, string? eyebrow, int days)
    {
        var grid = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)], ColumnSpacing = 12 };
        grid.Add(new VerticalStackLayout
        {
            WidthRequest = 60,
            Spacing = -4,
            VerticalOptions = LayoutOptions.Center,
            Children =
            {
                Centered(days == 0 ? "Now" : $"{days}", days == 0 ? 20 : 34, DeltaTheme.Accent, bold: true),
                Centered(days == 0 ? "" : days == 1 ? "day" : "days", 11, DeltaTheme.TextSecondary),
            },
        }, 0, 0);
        var nights = (int?)trip["nights"] ?? 0;
        var when = $"{(string?)trip["dates"]}" + (nights > 0 ? $" · {nights} night{(nights == 1 ? "" : "s")}" : "")
            + (trip["fromHome"] is JsonObject home ? $" · {Duration((int?)home["minutes"] ?? 0)} from home" : "");
        var text = new VerticalStackLayout { Spacing = 1, VerticalOptions = LayoutOptions.Center };
        if (eyebrow is not null)
        {
            text.Children.Add(new Label { Text = eyebrow, FontSize = 10, FontAttributes = FontAttributes.Bold, CharacterSpacing = 0.9 }.Themed(Label.TextColorProperty, DeltaTheme.TextMuted));
        }
        text.Children.Add(new Label { Text = (string?)trip["destination"] ?? "", FontSize = 21, FontAttributes = FontAttributes.Bold }.Themed(Label.TextColorProperty, DeltaTheme.Text));
        text.Children.Add(new Label { Text = when, FontSize = 13, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.TextSecondary));
        grid.Add(text, 1, 0);
        return grid;
    }

    /// <summary>A note from Delta: heads-up (amber), tip (indigo) or sorted (green), with its icon.</summary>
    public static View NoteBox(JsonObject note)
    {
        var kind = (string?)note["kind"];
        var (bg, ink) = kind switch
        {
            "warn" => (DeltaTheme.WarningSoft.Dark, DeltaTheme.Warning.Dark),
            "good" => (DeltaTheme.SuccessSoft.Dark, DeltaTheme.Success.Dark),
            _ => (Inset, DeltaTheme.TextSecondary.Dark),
        };
        var icon = (string?)note["icon"] switch
        {
            "warning" => Icons.Warning, "schedule" => Icons.Schedule, "directions_car" => Icons.Car, "directions_walk" => Icons.Walk,
            "check_circle" => Icons.Check, "weather" => Icons.Cloud, "flight" => Icons.Flight, "hotel" => Icons.Hotel,
            "restaurant" => Icons.Restaurant, "event" => Icons.Ticket, _ => Icons.Info,
        };
        var grid = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 10 };
        grid.Add(new Label { Text = icon, FontFamily = DeltaTheme.IconFont, FontSize = 18, TextColor = ink, VerticalOptions = LayoutOptions.Start, Margin = new Thickness(0, 1, 0, 0) }, 0, 0);
        grid.Add(new Label { Text = (string?)note["text"] ?? "", FontSize = 13, TextColor = kind == "info" || kind is null ? DeltaTheme.Text.Dark : ink, LineBreakMode = LineBreakMode.WordWrap }, 1, 0);
        return new Border { Padding = new Thickness(12, 10), StrokeThickness = 0, StrokeShape = new RoundRectangle { CornerRadius = 14 }, BackgroundColor = bg, Content = grid };
    }

    /// <summary>A raised booking pill (icon and short name); tap to open it.</summary>
    public static View Pill(string icon, string text, Func<Task> onTap)
    {
        var pill = new Border
        {
            HeightRequest = 34,
            Padding = new Thickness(12, 0, 14, 0),
            Margin = new Thickness(0, 0, 8, 8),
            StrokeThickness = 1,
            Stroke = DeltaTheme.TopLight(0.07f),
            StrokeShape = new RoundRectangle { CornerRadius = 17 },
            Shadow = new Shadow { Brush = Colors.Black, Opacity = 0.3f, Radius = 10, Offset = new Point(0, 4) },
            BackgroundColor = DeltaTheme.ChipFill.Dark,
            Content = new HorizontalStackLayout
            {
                Spacing = 6,
                VerticalOptions = LayoutOptions.Center,
                Children =
                {
                    new Label { Text = icon, FontFamily = DeltaTheme.IconFont, FontSize = 16, TextColor = DeltaTheme.ChipInk.Dark, VerticalOptions = LayoutOptions.Center },
                    new Label { Text = text, FontSize = 13, FontAttributes = FontAttributes.Bold, TextColor = DeltaTheme.ChipInk.Dark, VerticalOptions = LayoutOptions.Center },
                },
            },
        };
        var tap = new TapGestureRecognizer();
        tap.Tapped += async (_, _) => await onTap();
        pill.GestureRecognizers.Add(tap);
        return pill;
    }

    /// <summary>A booking as a row (plans): icon square, title, when.</summary>
    public static View BookingRow(JsonObject b, Func<Task> onTap, bool card)
    {
        var grid = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)], ColumnSpacing = 12 };
        grid.Add(DeltaTheme.Badge(KindIcon(b), KindTone((string?)b["kind"] ?? ""), 38), 0, 0);
        grid.Add(new VerticalStackLayout
        {
            Spacing = 1,
            VerticalOptions = LayoutOptions.Center,
            Children =
            {
                new Label { Text = (string?)b["title"] ?? "", FontSize = 14, FontAttributes = FontAttributes.Bold, LineBreakMode = LineBreakMode.TailTruncation }.Themed(Label.TextColorProperty, DeltaTheme.Text),
                new Label { Text = string.Join(" · ", new[] { TripSharing.Of(b), (string?)b["start"] ?? "", (string?)b["provider"] ?? "" }.Where(s => s.Length > 0)), FontSize = 12 }.Themed(Label.TextColorProperty, DeltaTheme.TextMuted),
            },
        }, 1, 0);
        grid.Add(DeltaTheme.Icon(Icons.Chevron, 20, DeltaTheme.TextMuted), 2, 0);
        if (!card)
        {
            return grid;
        }
        var c = DeltaTheme.Card(grid, onTap);
        c.Padding = new Thickness(14, 12);
        c.StrokeShape = new RoundRectangle { CornerRadius = 20 };
        return c;
    }

    /// <summary>One item in a trip's day: icon square, title, time and detail, travel from the stay, ⚠ if flagged.</summary>
    public static View ScheduleRow(JsonObject item, Func<Task> onTap)
    {
        var sub = string.Join(" · ", new[] { (string?)item["time"] ?? "", TripSharing.Of(item), (string?)item["sub"] ?? "" }.Where(s => s.Length > 0));
        var text = new VerticalStackLayout
        {
            Spacing = 1,
            VerticalOptions = LayoutOptions.Center,
            Children =
            {
                new Label { Text = (string?)item["title"] ?? "", FontSize = 14, FontAttributes = FontAttributes.Bold, LineBreakMode = LineBreakMode.TailTruncation }.Themed(Label.TextColorProperty, DeltaTheme.Text),
                new Label { Text = sub, FontSize = 12, LineBreakMode = LineBreakMode.TailTruncation }.Themed(Label.TextColorProperty, DeltaTheme.TextMuted),
            },
        };
        if (item["leg"] is JsonObject leg)
        {
            var walk = (bool?)leg["walk"] == true;
            text.Children.Add(Leg(walk ? Icons.Walk : Icons.Car, $"{Duration((int?)leg["minutes"] ?? 0)} {(walk ? "walk" : "drive")} from {(string?)leg["from"]}"));
        }
        var grid = new Grid
        {
            ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)],
            ColumnSpacing = 12,
            Padding = new Thickness(0, 10),
        };
        grid.Add(DeltaTheme.Badge(TodayPage.KindIcon((string?)item["kind"]), KindTone((string?)item["kind"] ?? ""), 34), 0, 0);
        grid.Add(text, 1, 0);
        grid.Add((bool?)item["flagged"] == true
            ? DeltaTheme.Icon(Icons.Warning, 20, DeltaTheme.Warning)
            : DeltaTheme.Icon(Icons.Chevron, 20, DeltaTheme.TextMuted), 2, 0);
        var tap = new TapGestureRecognizer();
        tap.Tapped += async (_, _) => await onTap();
        grid.GestureRecognizers.Add(tap);
        return grid;
    }

    public static View Leg(string icon, string text) => new HorizontalStackLayout
    {
        Spacing = 4,
        VerticalOptions = LayoutOptions.Center,
        Children =
        {
            new Label { Text = icon, FontFamily = DeltaTheme.IconFont, FontSize = 14, TextColor = DeltaTheme.TextMuted.Dark, VerticalOptions = LayoutOptions.Center },
            new Label { Text = text, FontSize = 12, TextColor = DeltaTheme.TextMuted.Dark, VerticalOptions = LayoutOptions.Center },
        },
    };

    /// <summary>Side-by-side tiles: a label, a big value, a small line.</summary>
    public static View Tiles(params (string Label, string Value, string Sub)[] tiles)
    {
        var grid = new Grid { ColumnSpacing = 8 };
        for (var i = 0; i < tiles.Length; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            var (label, value, sub) = tiles[i];
            var stack = new VerticalStackLayout
            {
                Spacing = 1,
                Children =
                {
                    new Label { Text = label, FontSize = 11, TextColor = DeltaTheme.TextMuted.Dark },
                    new Label { Text = value, FontSize = 16, FontAttributes = FontAttributes.Bold, TextColor = DeltaTheme.Text.Dark, LineBreakMode = LineBreakMode.WordWrap },
                },
            };
            if (sub.Length > 0)
            {
                stack.Children.Add(new Label { Text = sub, FontSize = 11, TextColor = DeltaTheme.TextMuted.Dark });
            }
            grid.Add(new Border { Padding = new Thickness(12, 9), StrokeThickness = 0, StrokeShape = new RoundRectangle { CornerRadius = 14 }, BackgroundColor = Inset, Content = stack }, i, 0);
        }
        return grid;
    }

    public static View KeyValue(string label, string value, Func<Task>? onTap, string? icon)
    {
        var grid = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)], ColumnSpacing = 12, Padding = new Thickness(0, 11) };
        grid.Add(new Label { Text = label, FontSize = 13, VerticalOptions = LayoutOptions.Start }.Themed(Label.TextColorProperty, DeltaTheme.TextMuted), 0, 0);
        grid.Add(new Label { Text = value, FontSize = 13, HorizontalTextAlignment = TextAlignment.End, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.Text), 1, 0);
        if (icon is not null && onTap is not null)
        {
            grid.Add(DeltaTheme.Icon(icon, 16, DeltaTheme.TextMuted).Apply(l => l.VerticalOptions = LayoutOptions.Start), 2, 0);
        }
        if (onTap is not null)
        {
            var tap = new TapGestureRecognizer();
            tap.Tapped += async (_, _) => await onTap();
            grid.GestureRecognizers.Add(tap);
        }
        return grid;
    }

    /// <summary>"Denver (DEN)" as a big code over the city.</summary>
    public static View Airport(string place, bool end = false)
    {
        var m = System.Text.RegularExpressions.Regex.Match(place, @"^(.*?)\s*\(([A-Z]{3})\)$");
        var code = m.Success ? m.Groups[2].Value : place.Length <= 4 ? place : place.Split(' ')[0];
        var city = m.Success ? m.Groups[1].Value : "";
        var align = end ? TextAlignment.End : TextAlignment.Start;
        return new VerticalStackLayout
        {
            Children =
            {
                new Label { Text = code, FontSize = 26, FontAttributes = FontAttributes.Bold, HorizontalTextAlignment = align }.Themed(Label.TextColorProperty, DeltaTheme.Text),
                new Label { Text = city, FontSize = 12, HorizontalTextAlignment = align }.Themed(Label.TextColorProperty, DeltaTheme.TextSecondary),
            },
        };
    }

    public static Label Centered(string text, double size, (Color Light, Color Dark) color, bool bold = false) =>
        new Label { Text = text, FontSize = size, FontAttributes = bold ? FontAttributes.Bold : FontAttributes.None, HorizontalTextAlignment = TextAlignment.Center }
            .Themed(Label.TextColorProperty, color);

    public static Label Note(string text) =>
        new Label { Text = text, FontSize = 14, Margin = new Thickness(4, 8), LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.TextSecondary);

    /// <summary>"12 min", "1 hr 33 min".</summary>
    public static string Duration(int minutes) => minutes < 60 ? $"{minutes} min" : minutes % 60 == 0 ? $"{minutes / 60} hr" : $"{minutes / 60} hr {minutes % 60} min";
}

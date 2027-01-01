using Microsoft.Maui.Controls.Shapes;

namespace Delta.Phone;

/// <summary>Material Symbols (Rounded) glyphs used in the app (font alias "Icons"); comments name the symbol.</summary>
public static class Icons
{
    public const string Today = "\ue430";  // wb_sunny
    public const string Chat = "\ue0c9";  // chat
    public const string Loops = "\ue6b1";  // checklist
    public const string Trips = "\ue539";  // flight
    public const string More = "\ue5d3";  // more_horiz
    public const string Mic = "\ue31d";  // mic
    public const string Send = "\ue163";  // send
    public const string Flight = "\ue539";  // flight
    public const string Takeoff = "\ue905";  // flight_takeoff
    public const string Hotel = "\ue549";  // hotel
    public const string Car = "\ueff7";  // directions_car
    public const string Train = "\ue570";  // train
    public const string Restaurant = "\ue56c";  // restaurant
    public const string Ticket = "\ue638";  // confirmation_number
    public const string Event = "\ue878";  // event
    public const string Schedule = "\uefd6";  // schedule
    public const string People = "\uea21";  // group
    public const string Person = "\uf0d3";  // person
    public const string Warning = "\uf083";  // warning
    public const string Check = "\uf0be";  // check_circle
    public const string Done = "\ue2e6";  // task_alt
    public const string Waiting = "\ue88b";  // hourglass_empty
    public const string Chevron = "\ue5cc";  // chevron_right
    public const string ExpandMore = "\ue5cf";  // expand_more
    public const string Settings = "\ue8b8";  // settings
    public const string Watch = "\ue334";  // watch
    public const string Notebook = "\uea19";  // menu_book
    public const string Refresh = "\ue5d5";  // refresh
    public const string Cloud = "\uf15c";  // cloud
    public const string Place = "\uf1db";  // location_on
    public const string Bolt = "\uea0b";  // bolt
    public const string Inbox = "\ue156";  // inbox
    public const string Forum = "\ue8af";  // forum
    public const string Sms = "\ue625";  // sms
    public const string Voice = "\ue91f";  // record_voice_over
    public const string Bell = "\ue7f5";  // notifications
    public const string Delta = "\uf06c";  // smart_toy (until the orb)
    public const string Add = "\ue145";  // add
    public const string Close = "\ue5cd";  // close
    public const string Sunny = "\ue81a";  // sunny
    public const string PartlyCloudy = "\uf172";  // partly_cloudy_day
    public const string PartlyCloudyNight = "\uf174";  // partly_cloudy_night
    public const string ClearNight = "\uf159";  // clear_night
    public const string Rainy = "\uf176";  // rainy
    public const string RainyHeavy = "\uf61f";  // rainy_heavy
    public const string Snowy = "\ue2cd";  // weather_snowy
    public const string Thunderstorm = "\uebdb";  // thunderstorm
    public const string Foggy = "\ue818";  // foggy
    public const string Windy = "\uefd8";  // air
    public const string Cake = "\ue7e9";  // cake
    public const string Mail = "\ue159";  // mail
    public const string Lock = "\ue897";  // lock
    public const string Eye = "\ue8f4";  // visibility
    public const string Hourglass = "\uebff";  // hourglass
    public const string Luggage = "\uf235";  // luggage
    public const string Lightbulb = "\ue90f";  // lightbulb
    public const string Upcoming = "\uf238";  // event_upcoming
    public const string Search = "\uef7a";  // search
    public const string Arrow = "\ue5c8";  // arrow_forward
    public const string Stop = "\ue047";  // stop
    public const string Home = "\ue88a";  // home
    public const string Alarm = "\ue855";  // alarm
    public const string Timer = "\ue425";  // timer
    public const string Error = "\ue000";  // error
    public const string Info = "\ue88e";  // info
    public const string History = "\ue889";  // history
    public const string NewChat = "\ue745";  // edit_square
    public const string Block = "\ue14b";  // block
    public const string Snooze = "\ue046";  // snooze
    public const string EditCalendar = "\ue742";  // edit_calendar
    public const string TodayDate = "\ue8df";  // today
    public const string Weekend = "\ue16b";  // weekend
    public const string DateRange = "\ue916";  // date_range
    public const string EventBusy = "\ue615";  // event_busy
    public const string OpenInNew = "\ue89e";  // open_in_new
    public const string Groups = "\uf233";  // groups
    public const string Voicemail = "\ue0d9";  // voicemail
    public const string Note = "\uf1fc";  // sticky_note_2
    public const string Undo = "\ue166";  // undo
    public const string Star = "\ue838";  // star
    public const string Delete = "\ue872";  // delete
    public const string Edit = "\ue3c9";  // edit
    public const string Open = "\ue836";  // radio_button_unchecked
    public const string CloudOff = "\ue2c1";  // cloud_off
    public const string CloudDownload = "\ue2c0";  // cloud_download
    public const string Shopping = "\ue8cc";  // shopping_cart
    public const string Health = "\uf109";  // medical_services
    public const string Work = "\ue8f9";  // work
    public const string Money = "\uef63";  // payments
    public const string Movie = "\ue02c";  // movie
    public const string Devices = "\ue1b1";  // devices
    public const string Camera = "\ue412";  // photo_camera
    public const string Walk = "\ue536";  // directions_walk
    public const string Copy = "\ue14d";  // content_copy
    public const string Map = "\ue55b";  // map
    public const string Shipping = "\ue558";  // local_shipping
    public const string Mailbox = "\ue89b";  // markunread_mailbox
    public const string Hide = "\ue8f5";  // visibility_off
    public const string Landing = "\ue904";  // flight_land
    public const string Goals = "\uf0c6";  // flag
}

/// <summary>An icon drawn filled (the icon font's FILL axis; outlined otherwise), e.g. a favorite's star.</summary>
public sealed class FilledIcon : Label
{
}

/// <summary>
/// Delta's look, "Midnight" (docs/design): a deep indigo night with a faint wash of the orb's light,
/// solid cards with soft layered shadows and a lit top edge, big rounded corners, a pastel icon squares and a soft blue-violet main button. Delta always runs in Midnight (dark):
/// the orb is light added together, which only reads on a dark page. Pages build their UI in code
/// with these helpers so every screen matches.
/// </summary>
public static class DeltaTheme
{
    public const string IconFont = "Icons";

    // Midnight. (Light values are kept for completeness; the app runs dark.)
    public static readonly (Color Light, Color Dark) Accent = (Color.FromArgb("#3B5BDB"), Color.FromArgb("#8F9DFF"));
    public static readonly (Color Light, Color Dark) AccentSoft = (Color.FromArgb("#E7ECFF"), Color.FromArgb("#252D5C"));
    public static readonly (Color Light, Color Dark) OnAccent = (Colors.White, Color.FromArgb("#10164A"));
    public static readonly (Color Light, Color Dark) Page = (Color.FromArgb("#F4F5F9"), Color.FromArgb("#0C1024"));
    public static readonly (Color Light, Color Dark) Surface = (Colors.White, Color.FromArgb("#1B2148"));
    public static readonly (Color Light, Color Dark) CardAlt = (Color.FromArgb("#EEF0F6"), Color.FromArgb("#252D5C"));
    public static readonly (Color Light, Color Dark) Text = (Color.FromArgb("#14161C"), Color.FromArgb("#EEF0FF"));
    public static readonly (Color Light, Color Dark) TextSecondary = (Color.FromArgb("#5B6170"), Color.FromArgb("#AAB2D8"));
    public static readonly (Color Light, Color Dark) TextMuted = (Color.FromArgb("#8A90A0"), Color.FromArgb("#7A83B3"));
    public static readonly (Color Light, Color Dark) Border = (Color.FromArgb("#E2E5EC"), Color.FromArgb("#2A3160"));
    public static readonly (Color Light, Color Dark) Success = (Color.FromArgb("#1F8A5B"), Color.FromArgb("#7EE8C0"));
    public static readonly (Color Light, Color Dark) SuccessSoft = (Color.FromArgb("#E3F5EC"), Color.FromArgb("#173B45"));
    public static readonly (Color Light, Color Dark) Warning = (Color.FromArgb("#B26B00"), Color.FromArgb("#FFD98A"));
    public static readonly (Color Light, Color Dark) WarningSoft = (Color.FromArgb("#FFF2D9"), Color.FromArgb("#3A3048"));
    public static readonly (Color Light, Color Dark) Danger = (Color.FromArgb("#C93B3B"), Color.FromArgb("#FF9A9A"));
    public static readonly (Color Light, Color Dark) DangerSoft = (Color.FromArgb("#FDE7E7"), Color.FromArgb("#3E2045"));

    // The hero card, chips and the main action button.
    // A selected filter chip.
    public static readonly (Color Light, Color Dark) ChipOn = (Color.FromArgb("#C7D2FF"), Color.FromArgb("#C7D2FF"));
    public static readonly (Color Light, Color Dark) ChipOnInk = (Color.FromArgb("#18205A"), Color.FromArgb("#18205A"));
    public static readonly (Color Light, Color Dark) ChipFill = (Color.FromArgb("#E7ECFF"), Color.FromArgb("#252D5C"));
    public static readonly (Color Light, Color Dark) ChipInk = (Color.FromArgb("#24305E"), Color.FromArgb("#CDD5FF"));
    public static readonly (Color Light, Color Dark) Action = (Color.FromArgb("#8F9DFF"), Color.FromArgb("#8F9DFF"));
    public static readonly (Color Light, Color Dark) ActionInk = (Color.FromArgb("#10164A"), Color.FromArgb("#10164A"));

    /// <summary>The page: deep indigo, lifting toward the bottom (the mockup's 175 degree gradient).</summary>
    public static Brush PageBrush => new LinearGradientBrush(
    [
        new GradientStop(Color.FromArgb("#0C1024"), 0f),
        new GradientStop(Color.FromArgb("#141A3D"), 0.55f),
        new GradientStop(Color.FromArgb("#1F2760"), 1f),
    ], new Point(0.46, 0), new Point(0.54, 1));

    /// <summary>A faint wash of the orb's light behind the top of a page.</summary>
    public static View Ambient(double size = 340) => new BoxView
    {
        WidthRequest = size,
        HeightRequest = size,
        InputTransparent = true,
        HorizontalOptions = LayoutOptions.Center,
        VerticalOptions = LayoutOptions.Start,
        Margin = new Thickness(-60, -90, 0, 0),
        Color = Colors.Transparent,
        Background = new RadialGradientBrush(
        [
            new GradientStop(Color.FromArgb("#5B6CFF").WithAlpha(0.30f), 0f),
            new GradientStop(Color.FromArgb("#5B6CFF").WithAlpha(0.12f), 0.5f),
            new GradientStop(Color.FromArgb("#5B6CFF").WithAlpha(0f), 1f),
        ], new Point(0.5, 0.5), 0.5),
    };

    /// <summary>Page content over the ambient light.</summary>
    public static View WithAmbient(View content) => new Grid { Children = { Ambient(), content } };

    /// <summary>Sets a colour property with its light and dark values (follows the system theme).</summary>
    public static T Themed<T>(this T element, BindableProperty property, (Color Light, Color Dark) color) where T : BindableObject
    {
        element.SetAppThemeColor(property, color.Light, color.Dark);
        return element;
    }

    public static Color Current((Color Light, Color Dark) color) =>
        Application.Current?.RequestedTheme == AppTheme.Dark ? color.Dark : color.Light;

    /// <summary>Standard page: the Midnight backdrop.</summary>
    public static T Styled<T>(this T page) where T : Page
    {
        page.BackgroundColor = Page.Dark;
        page.Background = PageBrush;
        return page;
    }

    // ---- type --------------------------------------------------------------------------

    public static Label Heading(string text, double size = 22) =>
        new Label { Text = text, FontSize = size, FontAttributes = FontAttributes.Bold }.Themed(Label.TextColorProperty, Text);

    public static Label Body(string text, double size = 15) =>
        new Label { Text = text, FontSize = size, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, Text);

    public static Label Secondary(string text, double size = 13) =>
        new Label { Text = text, FontSize = size, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, TextSecondary);

    /// <summary>Small label above a card's content ("NOW", "NEEDS YOU"), with an icon.</summary>
    public static View Eyebrow(string icon, string text, (Color Light, Color Dark)? color = null)
    {
        var c = color ?? TextSecondary;
        return new HorizontalStackLayout
        {
            Spacing = 6,
            Children =
            {
                Icon(icon, 16, c),
                new Label { Text = text, FontSize = 12, FontAttributes = FontAttributes.Bold, CharacterSpacing = 0.6, VerticalOptions = LayoutOptions.Center }
                    .Themed(Label.TextColorProperty, c),
            },
        };
    }

    public static Label Icon(string glyph, double size = 20, (Color Light, Color Dark)? color = null) =>
        new Label { Text = glyph, FontFamily = IconFont, FontSize = size, VerticalOptions = LayoutOptions.Center }
            .Themed(Label.TextColorProperty, color ?? Text);

    public static FontImageSource IconSource(string glyph, double size = 22, (Color Light, Color Dark)? color = null)
    {
        var source = new FontImageSource { Glyph = glyph, FontFamily = IconFont, Size = size };
        source.SetAppThemeColor(FontImageSource.ColorProperty, (color ?? Text).Light, (color ?? Text).Dark);
        return source;
    }

    // ---- surfaces --------------------------------------------------------------------------

    /// <summary>
    /// A card: a solid surface with big rounded corners, a lit top edge and a soft layered shadow,
    /// so it sits slightly above the page. Taps run <paramref name="onTap"/> if given.
    /// </summary>
    public static Border Card(View content, Func<Task>? onTap = null, (Color Light, Color Dark)? background = null)
    {
        var card = new Border
        {
            Padding = new Thickness(18, 16),
            StrokeThickness = 1,
            Stroke = TopLight(0.08f),
            StrokeShape = new RoundRectangle { CornerRadius = 24 },
            Shadow = new Shadow { Brush = Colors.Black, Opacity = 0.45f, Radius = 22, Offset = new Point(0, 10) },
            Content = content,
        }.Themed(VisualElement.BackgroundColorProperty, background ?? Surface);
        return Tap(card, onTap);
    }

    /// <summary>A lit top edge: white along the top of the border, fading out a little way down.</summary>
    public static Brush TopLight(float alpha) => new LinearGradientBrush(
    [
        new GradientStop(Colors.White.WithAlpha(alpha), 0f),
        new GradientStop(Colors.White.WithAlpha(0f), 0.25f),
    ], new Point(0, 0), new Point(0, 1));

    private static T Tap<T>(T view, Func<Task>? onTap) where T : View
    {
        if (onTap is not null)
        {
            var tap = new TapGestureRecognizer();
            tap.Tapped += async (_, _) => await onTap();
            view.GestureRecognizers.Add(tap);
        }
        return view;
    }

    /// <summary>A small rounded pill ("2 connected", "Overdue").</summary>
    public static Border Chip(string text, (Color Light, Color Dark) background, (Color Light, Color Dark) foreground)
    {
        return new Border
        {
            Padding = new Thickness(12, 4),
            StrokeThickness = 0,
            StrokeShape = new RoundRectangle { CornerRadius = 13 },
            VerticalOptions = LayoutOptions.Center,
            HorizontalOptions = LayoutOptions.Start,
            Content = new Label { Text = text, FontSize = 12, FontAttributes = FontAttributes.Bold }.Themed(Label.TextColorProperty, foreground),
        }.Themed(VisualElement.BackgroundColorProperty, background);
    }

    /// <summary>A suggestion chip (tap to ask): a soft indigo pill with a lit edge.</summary>
    public static Border SuggestionChip(string text, Func<Task> onTap)
    {
        var chip = new Border
        {
            HeightRequest = 36,
            HorizontalOptions = LayoutOptions.Start,
            Padding = new Thickness(16, 0),
            StrokeThickness = 1,
            Stroke = TopLight(0.07f),
            StrokeShape = new RoundRectangle { CornerRadius = 18 },
            Shadow = new Shadow { Brush = Colors.Black, Opacity = 0.3f, Radius = 10, Offset = new Point(0, 4) },
            Content = new Label { Text = text, FontSize = 13, FontAttributes = FontAttributes.Bold, VerticalOptions = LayoutOptions.Center }
                .Themed(Label.TextColorProperty, ChipInk),
        }.Themed(VisualElement.BackgroundColorProperty, ChipFill);
        return Tap(chip, onTap);
    }

    /// <summary>The main action button: a soft rounded square in periwinkle-violet with a coloured glow.</summary>
    public static Border ActionButton(string glyph, Func<Task>? onTap = null, double size = 48)
    {
        var button = new Border
        {
            WidthRequest = size,
            HeightRequest = size,
            StrokeThickness = 1,
            Stroke = TopLight(0.45f),
            StrokeShape = new RoundRectangle { CornerRadius = size * 0.375 },
            Shadow = new Shadow { Brush = Color.FromArgb("#6E7DFF"), Opacity = 0.45f, Radius = 16, Offset = new Point(0, 6) },
            VerticalOptions = LayoutOptions.Center,
            Content = new Label
            {
                Text = glyph, FontFamily = IconFont, FontSize = size * 0.46,
                HorizontalTextAlignment = TextAlignment.Center, VerticalTextAlignment = TextAlignment.Center,
            }.Themed(Label.TextColorProperty, ActionInk),
        }.Themed(VisualElement.BackgroundColorProperty, Action);
        return Tap(button, onTap);
    }

    /// <summary>A list row: icon, title (and subtitle), optional trailing view or chevron.</summary>
    public static View Row(string icon, string title, string? subtitle = null, View? trailing = null, Func<Task>? onTap = null)
    {
        var text = new VerticalStackLayout { Spacing = 1, VerticalOptions = LayoutOptions.Center };
        text.Children.Add(Body(title, 15));
        if (!string.IsNullOrEmpty(subtitle))
        {
            text.Children.Add(Secondary(subtitle, 12));
        }
        var grid = new Grid
        {
            ColumnDefinitions = [new ColumnDefinition(32), new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)],
            Padding = new Thickness(4, 10),
            ColumnSpacing = 8,
        };
        grid.Add(Icon(icon, 22, Accent), 0, 0);
        grid.Add(text, 1, 0);
        grid.Add(trailing ?? (onTap is null ? new ContentView() : Icon(Icons.Chevron, 20, TextMuted)), 2, 0);
        if (onTap is not null)
        {
            var tap = new TapGestureRecognizer();
            tap.Tapped += async (_, _) => await onTap();
            grid.GestureRecognizers.Add(tap);
        }
        return grid;
    }

    // ---- tones: a soft fill and a strong colour per kind of thing ----------------------------

    /// <summary>
    /// A kind of thing's colours: a tinted fill and a bright colour for tiles and text on the page,
    /// and a pastel with dark ink for icon squares and avatars.
    /// </summary>
    public sealed record Tone((Color Light, Color Dark) Soft, (Color Light, Color Dark) Strong, (Color Light, Color Dark) Pastel, (Color Light, Color Dark) Ink);

    private static Tone T(string softLight, string soft, string strongLight, string strong, string pastel, string ink) => new(
        (Color.FromArgb(softLight), Color.FromArgb(soft)), (Color.FromArgb(strongLight), Color.FromArgb(strong)),
        (Color.FromArgb(pastel), Color.FromArgb(pastel)), (Color.FromArgb(ink), Color.FromArgb(ink)));

    public static readonly Tone Blue = T("#E7ECFF", "#222A5E", "#3B5BDB", "#A5B4FF", "#B9C6FF", "#18205A");
    public static readonly Tone Amber = T("#FFF1D6", "#352B4A", "#A86400", "#FFD98A", "#FFD98A", "#5A3A00");
    public static readonly Tone Teal = T("#D9F4EE", "#173B4E", "#0B7A66", "#8BE8D2", "#9FF0D0", "#0C4A36");
    public static readonly Tone Purple = T("#EEE7FF", "#2C2766", "#6A45C9", "#C9B6FF", "#D3C4FF", "#2E1A6B");
    public static readonly Tone Pink = T("#FFE4EE", "#3A2356", "#B02A63", "#FFA8CB", "#FFC2DA", "#5C1534");
    public static readonly Tone Green = T("#E2F5E7", "#1B3A4A", "#24804A", "#9BE7B4", "#B5F0C7", "#114A26");
    public static readonly Tone Gray = new(CardAlt, TextSecondary, (Color.FromArgb("#C9CEEA"), Color.FromArgb("#C9CEEA")), (Color.FromArgb("#262C55"), Color.FromArgb("#262C55")));

    private static readonly Tone[] AvatarTones = [Blue, Teal, Purple, Pink, Amber, Green];

    /// <summary>An icon square: the icon in dark ink on the tone's pastel, softly raised.</summary>
    public static View Badge(string glyph, Tone tone, double size = 40)
    {
        return new Border
        {
            WidthRequest = size,
            HeightRequest = size,
            StrokeThickness = 1,
            Stroke = TopLight(0.35f),
            StrokeShape = new RoundRectangle { CornerRadius = size * 0.35 },
            Shadow = new Shadow { Brush = Colors.Black, Opacity = 0.3f, Radius = 8, Offset = new Point(0, 3) },
            VerticalOptions = LayoutOptions.Start,
            Content = new Label
            {
                Text = glyph, FontFamily = IconFont, FontSize = size * 0.5,
                HorizontalTextAlignment = TextAlignment.Center, VerticalTextAlignment = TextAlignment.Center,
            }.Themed(Label.TextColorProperty, tone.Ink),
        }.Themed(VisualElement.BackgroundColorProperty, tone.Pastel);
    }

    /// <summary>A person's initials in a round avatar; the colour is stable per name.</summary>
    public static View Avatar(string name, double size = 40)
    {
        var initials = Initials(name);
        var tone = AvatarTone(name);
        return new Border
        {
            WidthRequest = size,
            HeightRequest = size,
            StrokeThickness = 0,
            StrokeShape = new RoundRectangle { CornerRadius = size / 2 },
            Shadow = new Shadow { Brush = Colors.Black, Opacity = 0.3f, Radius = 8, Offset = new Point(0, 3) },
            VerticalOptions = LayoutOptions.Start,
            Content = new Label
            {
                Text = initials, FontSize = size * 0.38, FontAttributes = FontAttributes.Bold,
                HorizontalTextAlignment = TextAlignment.Center, VerticalTextAlignment = TextAlignment.Center,
            }.Themed(Label.TextColorProperty, tone.Ink),
        }.Themed(VisualElement.BackgroundColorProperty, tone.Pastel);
    }

    /// <summary>"Jane Doe" → "JD" (the avatar's text; also the Today widget's).</summary>
    public static string Initials(string name)
    {
        var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => char.IsLetter(w[0])).ToList();
        return (words.Count switch { 0 => "?", 1 => words[0][..1], _ => $"{words[0][0]}{words[^1][0]}" }).ToUpperInvariant();
    }

    /// <summary>A person's avatar colour, stable per name.</summary>
    public static Tone AvatarTone(string name)
    {
        var hash = name.Aggregate(17, (h, c) => unchecked(h * 31 + c));
        return AvatarTones[(hash & 0x7fffffff) % AvatarTones.Length];
    }

    /// <summary>A metric tile: a big number over a short label, on a tone's soft fill.</summary>
    public static Border Metric(string value, string label, Tone tone, Func<Task>? onTap = null)
    {
        var stack = new VerticalStackLayout
        {
            Spacing = 0,
            Children =
            {
                new Label { Text = value, FontSize = 26, FontAttributes = FontAttributes.Bold }.Themed(Label.TextColorProperty, tone.Strong),
                new Label { Text = label, FontSize = 12 }.Themed(Label.TextColorProperty, TextSecondary),
            },
        };
        var tile = Card(stack, onTap, tone.Soft);
        tile.Padding = new Thickness(14, 10);
        return tile;
    }

    // ---- shared controls ---------------------------------------------------------------

    /// <summary>A two-way switch ("You owe / Waiting on"): two tabs on a recessed track.</summary>
    public static Border Segment(params Border[] tabs)
    {
        var grid = new Grid { ColumnSpacing = 4 };
        for (var i = 0; i < tabs.Length; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            grid.Add(tabs[i], i, 0);
        }
        return new Border
        {
            Padding = new Thickness(4),
            StrokeThickness = 0,
            StrokeShape = new RoundRectangle { CornerRadius = 17 },
            BackgroundColor = Color.FromArgb("#141A3D"),
            Content = grid,
        };
    }

    public static Label SegmentLabel(string text = "") => new()
    {
        Text = text,
        FontSize = 14,
        FontAttributes = FontAttributes.Bold,
        HorizontalTextAlignment = TextAlignment.Center,
        VerticalTextAlignment = TextAlignment.Center,
    };

    public static Border SegmentTab(Label label, System.Action onTap)
    {
        var tab = new Border { HeightRequest = 38, StrokeThickness = 1, StrokeShape = new RoundRectangle { CornerRadius = 13 }, Content = label };
        var tap = new TapGestureRecognizer();
        tap.Tapped += (_, _) => onTap();
        tab.GestureRecognizers.Add(tap);
        return tab;
    }

    /// <summary>Shows a segment tab as on (periwinkle, dark ink) or off (muted).</summary>
    public static void SetSegment(Border tab, Label label, bool on)
    {
        tab.BackgroundColor = on ? Action.Dark : Colors.Transparent;
        tab.Stroke = on ? TopLight(0.45f) : null;
        label.TextColor = on ? ActionInk.Dark : TextSecondary.Dark;
    }

    /// <summary>
    /// An input on a recessed Midnight field. Entries, pickers and time pickers inside it go clear
    /// (no Android underline, see MauiProgram) and take Midnight's ink.
    /// </summary>
    public static Border Field(View content)
    {
        switch (content)
        {
            case Entry entry:
                entry.BackgroundColor = Colors.Transparent;
                entry.Themed(Entry.TextColorProperty, Text).Themed(Entry.PlaceholderColorProperty, TextMuted);
                break;
            case Picker picker:
                picker.BackgroundColor = Colors.Transparent;
                picker.Themed(Picker.TextColorProperty, Text).Themed(Picker.TitleColorProperty, TextMuted);
                break;
            case TimePicker time:
                time.BackgroundColor = Colors.Transparent;
                time.Themed(TimePicker.TextColorProperty, Text);
                break;
            case DatePicker date:
                date.BackgroundColor = Colors.Transparent;
                date.Themed(DatePicker.TextColorProperty, Text);
                break;
        }
        return new Border
        {
            Padding = new Thickness(14, 2),
            MinimumHeightRequest = 48,
            StrokeThickness = 0,
            StrokeShape = new RoundRectangle { CornerRadius = 16 },
            BackgroundColor = Color.FromArgb("#141A3D"),
            Content = content,
        };
    }

    /// <summary>A sheet button: the main one periwinkle with dark ink, the rest soft indigo.</summary>
    public static View SheetButton(string icon, string text, bool primary, Func<Task> onTap)
    {
        var button = new DeltaButton(text, primary, icon);
        var busy = false;  // a second tap while the first still works does nothing
        button.Clicked += async (_, _) =>
        {
            if (busy)
            {
                return;
            }
            busy = true;
            try
            {
                await onTap();
            }
            finally
            {
                busy = false;
            }
        };
        return button;
    }

    /// <summary>A switch row in a settings card: what it does on the left, the switch on the right.</summary>
    public static View SwitchRow(Switch toggle, string text)
    {
        toggle.VerticalOptions = LayoutOptions.Center;
        var grid = new Grid
        {
            ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)],
            ColumnSpacing = 12,
            Padding = new Thickness(0, 4),
        };
        grid.Add(Body(text, 15).Apply(l => l.VerticalOptions = LayoutOptions.Center), 0, 0);
        grid.Add(toggle, 1, 0);
        return grid;
    }

    /// <summary>A status line that changes as things happen ("On.", "Synced 212 contacts."); hidden while empty.</summary>
    public static Label Status(double size = 13)
    {
        var label = Secondary("", size);
        label.IsVisible = false;
        label.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Label.Text))
            {
                label.IsVisible = !string.IsNullOrEmpty(label.Text);
            }
        };
        return label;
    }

    /// <summary>A plain icon button (44dp touch target).</summary>
    public static View IconButton(string icon, Func<Task> onTap)
    {
        var button = new Border
        {
            WidthRequest = 44,
            HeightRequest = 44,
            StrokeThickness = 0,
            BackgroundColor = Colors.Transparent,
            Content = Icon(icon, 24, TextSecondary).Apply(l => l.HorizontalOptions = LayoutOptions.Center),
        };
        return Tap(button, onTap);
    }

    /// <summary>A small section heading ("FAVORITES", "THIS WEEK").</summary>
    public static Label SectionLabel(string text) =>
        new Label { Text = text.ToUpperInvariant(), FontSize = 11, FontAttributes = FontAttributes.Bold, CharacterSpacing = 0.9, Margin = new Thickness(6, 10, 0, 2) }
            .Themed(Label.TextColorProperty, TextMuted);

    public static BoxView Divider() =>
        new BoxView { HeightRequest = 1, Margin = new Thickness(52, 0, 0, 0), Color = Colors.White.WithAlpha(0.07f) };
}

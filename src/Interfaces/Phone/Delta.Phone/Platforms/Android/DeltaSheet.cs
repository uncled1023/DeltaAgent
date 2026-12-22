using Google.Android.Material.BottomSheet;
using Microsoft.Maui.Controls.Shapes;
using Microsoft.Maui.Platform;

namespace Delta.Phone;

/// <summary>
/// Delta's bottom sheet: Android's own sheet (slides up, drag down or tap outside to close, dims the
/// screen behind) holding Midnight content: a card with big rounded top corners, a lit top edge and
/// a grab handle. <see cref="Show(string, IReadOnlyList{Item})"/> is a menu of rows (More, snooze
/// choices…); <see cref="ShowContent"/> takes any content (a loop, the add form).
/// </summary>
public static class DeltaSheet
{
    /// <summary>A row in a menu sheet: icon square, title, subtitle; tapping it closes the sheet, then runs.</summary>
    public sealed record Item(string Icon, DeltaTheme.Tone Tone, string Title, string? Subtitle, Func<Task> OnTap);

    /// <summary>
    /// A menu: a title and rows (with a chevron when a row opens something; a list of choices has none).
    /// A long list scrolls under its title.
    /// </summary>
    public static void Show(string title, IReadOnlyList<Item> items, bool chevrons = true) => ShowContent(close =>
    {
        var rows = new VerticalStackLayout { Spacing = 2 };
        foreach (var item in items)
        {
            rows.Children.Add(Row(item, close, chevrons));
        }
        var height = Platform.CurrentActivity?.Resources?.DisplayMetrics is { } m ? m.HeightPixels / m.Density : 800;
        return new VerticalStackLayout
        {
            Spacing = 2,
            Children = { Title(title), new ScrollView { Content = rows, MaximumHeightRequest = height * 0.6 } },
        };
    });

    /// <summary>A notice in a sheet (what to do next, a code to tap): one button closes it.</summary>
    public static Task NoticeAsync(string title, string message, string button = "OK")
    {
        var done = new TaskCompletionSource();
        ShowContent(close => new VerticalStackLayout
        {
            Spacing = 12,
            Children =
            {
                Title(title),
                new Label { Text = message, FontSize = 15, TextColor = DeltaTheme.TextSecondary.Dark, Margin = new Thickness(4, 0, 4, 4) },
                DeltaTheme.SheetButton(Icons.Check, button, true, () => { close(); return Task.CompletedTask; }),
            },
        }, onClosed: () => done.TrySetResult());
        return done.Task;
    }

    /// <summary>
    /// Any content in a sheet. <paramref name="build"/> gets a "close the sheet" action; the returned
    /// action closes it from outside too.
    /// </summary>
    public static Action ShowContent(Func<Action, View> build, Action? onClosed = null)
    {
        var activity = Platform.CurrentActivity;
        var mauiContext = Shell.Current?.Handler?.MauiContext;
        if (activity is null || mauiContext is null)
        {
            return () => { };
        }
        var dialog = new BottomSheetDialog(activity);
        void Close() => dialog.Dismiss();

        var sheet = new Border
        {
            Padding = new Thickness(18, 10, 18, 26),
            StrokeThickness = 1,
            Stroke = DeltaTheme.TopLight(0.08f),
            StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(28, 28, 0, 0) },
            BackgroundColor = DeltaTheme.Surface.Dark,
            Content = new VerticalStackLayout
            {
                Spacing = 12,
                Children =
                {
                    new Border  // grab handle
                    {
                        WidthRequest = 36, HeightRequest = 4, StrokeThickness = 0, HorizontalOptions = LayoutOptions.Center,
                        StrokeShape = new RoundRectangle { CornerRadius = 2 }, BackgroundColor = Colors.White.WithAlpha(0.2f),
                    },
                    build(Close),
                },
            },
        };

        dialog.SetContentView(sheet.ToPlatform(mauiContext));
        dialog.Behavior.State = BottomSheetBehavior.StateExpanded;
        dialog.Behavior.SkipCollapsed = true;
        dialog.Window?.SetSoftInputMode(Android.Views.SoftInput.AdjustResize);  // typing keeps the field in view
        dialog.ShowEvent += (_, _) =>
        {
            // Let the Midnight card's rounded corners show (Android's sheet container is white and square).
            dialog.FindViewById(Resource.Id.design_bottom_sheet)?.SetBackgroundColor(Android.Graphics.Color.Transparent);
        };
        if (onClosed is not null)
        {
            dialog.DismissEvent += (_, _) => onClosed();
        }
        dialog.Show();
        return Close;
    }

    /// <summary>A yes/no question in a sheet ("Forget this?"); true if confirmed. Closing the sheet is no.</summary>
    public static Task<bool> ConfirmAsync(string title, string message, string confirm, string icon)
    {
        var answer = new TaskCompletionSource<bool>();
        ShowContent(close => new VerticalStackLayout
        {
            Spacing = 12,
            Children =
            {
                Title(title),
                new Label { Text = message, FontSize = 15, TextColor = DeltaTheme.TextSecondary.Dark, Margin = new Thickness(4, 0, 4, 4) },
                DeltaTheme.SheetButton(icon, confirm, true, () => { answer.TrySetResult(true); close(); return Task.CompletedTask; }),
                DeltaTheme.SheetButton(Icons.Close, "Cancel", false, () => { close(); return Task.CompletedTask; }),
            },
        }, onClosed: () => answer.TrySetResult(false));
        return answer.Task;
    }

    /// <summary>
    /// Android's date picker (dark), starting at <paramref name="initial"/>; null if cancelled. Only the days from
    /// <paramref name="earliest"/> to <paramref name="latest"/> can be picked, where given.
    /// </summary>
    public static Task<DateTime?> PickDateAsync(DateTime initial, DateTime? earliest = null, DateTime? latest = null)
    {
        var done = new TaskCompletionSource<DateTime?>();
        if (Platform.CurrentActivity is not { } activity)
        {
            done.SetResult(null);
            return done.Task;
        }
        var picker = new Android.App.DatePickerDialog(activity, Android.Resource.Style.ThemeDeviceDefaultDialog,
            (_, e) => done.TrySetResult(new DateTime(e.Year, e.Month + 1, e.DayOfMonth)), initial.Year, initial.Month - 1, initial.Day);
        // The picker reads these in the phone's own time zone.
        static long Millis(DateTime day) => new DateTimeOffset(DateTime.SpecifyKind(day.Date, DateTimeKind.Local)).ToUnixTimeMilliseconds();
        if (earliest is { } from)
        {
            picker.DatePicker.MinDate = Millis(from);
        }
        if (latest is { } to)
        {
            picker.DatePicker.MaxDate = Millis(to);
        }
        picker.DismissEvent += (_, _) => done.TrySetResult(null);
        picker.Show();
        LightButtons(picker);
        return done.Task;
    }

    /// <summary>Android's time picker (dark), starting at <paramref name="initial"/>; null if cancelled.</summary>
    public static Task<TimeSpan?> PickTimeAsync(TimeSpan initial)
    {
        var done = new TaskCompletionSource<TimeSpan?>();
        if (Platform.CurrentActivity is not { } activity)
        {
            done.SetResult(null);
            return done.Task;
        }
        var picker = new Android.App.TimePickerDialog(activity, Android.Resource.Style.ThemeDeviceDefaultDialog,
            (_, e) => done.TrySetResult(new TimeSpan(e.HourOfDay, e.Minute, 0)), initial.Hours, initial.Minutes,
            Android.Text.Format.DateFormat.Is24HourFormat(activity));
        picker.DismissEvent += (_, _) => done.TrySetResult(null);
        picker.Show();
        LightButtons(picker);
        return done.Task;
    }

    /// <summary>Android writes OK and Cancel in black on this dark dialog on some phones; once it's shown, they get Delta's ink.</summary>
    private static void LightButtons(Android.App.AlertDialog dialog)
    {
        foreach (var which in new[] { Android.Content.DialogButtonType.Positive, Android.Content.DialogButtonType.Negative })
        {
            dialog.GetButton((int)which)?.SetTextColor(DeltaTheme.Accent.Dark.ToPlatform());
        }
    }

    public static Label Title(string text) =>
        new() { Text = text, FontSize = 18, FontAttributes = FontAttributes.Bold, TextColor = DeltaTheme.Text.Dark, Margin = new Thickness(4, 0, 0, 4) };

    private static View Row(Item item, Action close, bool chevron = true)
    {
        var text = new VerticalStackLayout { Spacing = 1, VerticalOptions = LayoutOptions.Center };
        text.Children.Add(new Label { Text = item.Title, FontSize = 16, FontAttributes = FontAttributes.Bold, TextColor = DeltaTheme.Text.Dark });
        if (!string.IsNullOrEmpty(item.Subtitle))
        {
            text.Children.Add(new Label { Text = item.Subtitle, FontSize = 13, TextColor = DeltaTheme.TextSecondary.Dark });
        }
        var row = new Grid
        {
            ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)],
            ColumnSpacing = 14,
            Padding = new Thickness(4, 10),
        };
        row.Add(DeltaTheme.Badge(item.Icon, item.Tone), 0, 0);
        row.Add(text, 1, 0);
        if (chevron)
        {
            row.Add(DeltaTheme.Icon(Icons.Chevron, 20, DeltaTheme.TextMuted), 2, 0);
        }
        var tap = new TapGestureRecognizer();
        tap.Tapped += async (_, _) =>
        {
            close();
            await item.OnTap();
        };
        row.GestureRecognizers.Add(tap);
        return row;
    }
}

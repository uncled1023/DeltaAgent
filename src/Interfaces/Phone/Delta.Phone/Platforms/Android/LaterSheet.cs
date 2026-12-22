using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// "Later…": when should Delta bring this back? A few likely times (this evening, tomorrow morning, tomorrow evening, the
/// weekend), or any day and time from Android's pickers. Delta hides it until then and sends it as a reminder at that time.
/// Opened from a notification's Later… button (delta://later?subject=…) and from the evening review.
/// </summary>
public static class LaterSheet
{
    private static readonly TimeSpan Morning = new(9, 0, 0);
    private static readonly TimeSpan Evening = new(18, 0, 0);

    /// <summary>Asks when, then tells Delta. True once it's put off; false if cancelled or Delta couldn't be reached.</summary>
    public static Task<bool> ChooseAsync(DeltaClient delta, string subject, string title, long eventId = 0, string via = "notification")
    {
        var done = new TaskCompletionSource<bool>();
        async Task Pick(DateTime when)
        {
            try
            {
                await delta.ActAsync(subject, "later", when, eventId, via);
                done.TrySetResult(true);
            }
            catch (Exception ex)
            {
                done.TrySetResult(false);
                await DeltaSheet.NoticeAsync("Couldn't reach Delta", $"It wasn't put off: {ex.Message}");
            }
        }

        var now = DateTime.Now;
        var today = now.Date;
        var items = new List<DeltaSheet.Item>();
        if (now.TimeOfDay < Evening - TimeSpan.FromHours(1))
        {
            items.Add(new(Icons.Schedule, DeltaTheme.Amber, "This evening", Say(today + Evening), () => Pick(today + Evening)));
        }
        else if (now.TimeOfDay < new TimeSpan(21, 0, 0))
        {
            var inTwo = now.AddHours(2);
            var at = inTwo.Date.AddHours(inTwo.Hour).AddMinutes(inTwo.Minute <= 30 ? 30 : 60);  // the next half hour
            items.Add(new(Icons.Hourglass, DeltaTheme.Amber, "In a couple of hours", Say(at), () => Pick(at)));
        }
        var tomorrow = today.AddDays(1);
        items.Add(new(Icons.TodayDate, DeltaTheme.Blue, "Tomorrow morning", Say(tomorrow + Morning), () => Pick(tomorrow + Morning)));
        items.Add(new(Icons.Event, DeltaTheme.Teal, "Tomorrow evening", Say(tomorrow + Evening), () => Pick(tomorrow + Evening)));
        var toSaturday = ((int)DayOfWeek.Saturday - (int)today.DayOfWeek + 7) % 7;
        if (toSaturday >= 2)
        {
            var saturday = today.AddDays(toSaturday);
            items.Add(new(Icons.Weekend, DeltaTheme.Purple, "This weekend", Say(saturday + Morning), () => Pick(saturday + Morning)));
        }
        else
        {
            // Friday (tomorrow is the weekend) or the weekend itself: next week instead.
            var monday = today.AddDays(((int)DayOfWeek.Monday - (int)today.DayOfWeek + 7) % 7 is 0 ? 7 : ((int)DayOfWeek.Monday - (int)today.DayOfWeek + 7) % 7);
            items.Add(new(Icons.DateRange, DeltaTheme.Purple, "Monday morning", Say(monday + Morning), () => Pick(monday + Morning)));
        }
        items.Add(new(Icons.EditCalendar, DeltaTheme.Blue, "Pick a day and time…", null, async () =>
        {
            if (await DeltaSheet.PickDateAsync(tomorrow, DateTime.Today) is not { } day)
            {
                done.TrySetResult(false);
                return;
            }
            if (await DeltaSheet.PickTimeAsync(day == today ? new TimeSpan(Math.Min(now.Hour + 1, 23), 0, 0) : Morning) is not { } time)
            {
                done.TrySetResult(false);
                return;
            }
            var when = day + time;
            if (when <= DateTime.Now)
            {
                done.TrySetResult(false);
                await DeltaSheet.NoticeAsync("That's already passed", "Pick a time later than now.");
                return;
            }
            await Pick(when);
        }));

        var chosen = false;
        DeltaSheet.ShowContent(close =>
        {
            var rows = new VerticalStackLayout { Spacing = 2 };
            rows.Children.Add(DeltaSheet.Title("Bring it back"));
            if (title.Length > 0)
            {
                rows.Children.Add(new Label
                {
                    Text = title, FontSize = 14, TextColor = DeltaTheme.TextSecondary.Dark, Margin = new Thickness(4, 0, 4, 8),
                    MaxLines = 2, LineBreakMode = LineBreakMode.TailTruncation,
                });
            }
            foreach (var item in items)
            {
                rows.Children.Add(Row(item, () => { chosen = true; close(); }));
            }
            return rows;
        }, onClosed: () =>
        {
            if (!chosen)
            {
                done.TrySetResult(false);  // closed without a choice; a choice settles it itself (after the pickers)
            }
        });
        return done.Task;
    }

    /// <summary>"Today 6:00 PM", "Tomorrow 9:00 AM", "Sat, Dec 13 9:00 AM".</summary>
    private static string Say(DateTime when)
    {
        var day = when.Date == DateTime.Today ? "Today" : when.Date == DateTime.Today.AddDays(1) ? "Tomorrow" : when.ToString("ddd, MMM d");
        return $"{day} {when:h:mm tt}";
    }

    private static View Row(DeltaSheet.Item item, Action close)
    {
        var text = new VerticalStackLayout { Spacing = 1, VerticalOptions = LayoutOptions.Center };
        text.Children.Add(new Label { Text = item.Title, FontSize = 16, FontAttributes = FontAttributes.Bold, TextColor = DeltaTheme.Text.Dark });
        if (!string.IsNullOrEmpty(item.Subtitle))
        {
            text.Children.Add(new Label { Text = item.Subtitle, FontSize = 13, TextColor = DeltaTheme.TextSecondary.Dark });
        }
        var row = new Grid
        {
            ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)],
            ColumnSpacing = 14,
            Padding = new Thickness(4, 10),
        };
        row.Add(DeltaTheme.Badge(item.Icon, item.Tone), 0, 0);
        row.Add(text, 1, 0);
        var tap = new TapGestureRecognizer();
        tap.Tapped += async (_, _) =>
        {
            close();  // marks it chosen first
            await item.OnTap();
        };
        row.GestureRecognizers.Add(tap);
        return row;
    }
}

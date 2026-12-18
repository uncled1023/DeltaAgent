using System.Globalization;
using System.Text.Json.Nodes;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// A card's terms, as Delta should know them (what Monarch doesn't have): whether it's paid in full every month, the day its
/// bill is due (learned from its bill emails), its regular rate, and a promotion (an intro rate, a balance transfer, deferred interest) with its rate, when it ends and how much of the
/// balance it's on. The same as the website's card editor and the cardTerms chat tool; the cash plan weighs the card by its
/// rate month by month, and puts no extra on one paid in full.
/// </summary>
public sealed class CardTermsPage : ContentPage
{
    private static readonly string[] Kinds = ["No promotion", "Intro rate", "Balance transfer", "Deferred interest"];
    private static readonly string?[] KindKeys = [null, "intro", "balanceTransfer", "deferredInterest"];

    private readonly DeltaClient _delta;
    private readonly string _card;
    private readonly string? _account;
    private readonly bool _saved;
    private readonly Switch _full;
    private readonly Func<Task> _changed;
    private readonly Entry _apr;
    private readonly Entry _dueDay;
    private readonly Entry _promoApr;
    private readonly Entry _balance;
    private readonly Picker _kind;
    private readonly DatePicker _ends;
    private readonly VerticalStackLayout _promo;

    public CardTermsPage(DeltaClient delta, JsonObject card, Func<Task> changed)
    {
        _delta = delta;
        _changed = changed;
        _saved = (string?)card["terms"] is not null;
        _account = (string?)card["accountId"] is { Length: > 0 } id ? id : null;
        _full = new Switch { IsToggled = (bool?)card["payInFull"] == true };
        // Saved under the terms it already has, else the card's own name (its bank may have two cards).
        _card = (string?)card["terms"] ?? System.Text.RegularExpressions.Regex.Replace((string?)card["name"] ?? "", @"\s*\(\.\.\.\d+\)\s*$", "").Replace("®", "").Replace("™", "").Trim();
        Title = "Card terms";
        this.Styled();

        var promoEnds = (string?)card["promoEnds"];
        var owed = (double?)card["owed"] ?? 0;
        var promoBalance = (double?)card["promoBalance"];
        _apr = Number((double?)card["aprAfter"] ?? (double?)card["apr"]);
        _dueDay = Number((int?)card["dueDay"]);
        _dueDay.Keyboard = Keyboard.Numeric;
        _dueDay.Placeholder = "1 to 31 (31: the month's last day)";
        _promoApr = Number(promoEnds is not null ? (double?)card["apr"] : null);
        _balance = Number(promoEnds is not null && promoBalance is { } b && Math.Abs(b - owed) > 0.005 ? b : null);
        _kind = new Picker { Title = "Promotion", ItemsSource = Kinds, SelectedIndex = Math.Max(0, Array.IndexOf(KindKeys, (string?)card["promoKind"])) }
            .Themed(Picker.TextColorProperty, DeltaTheme.Text);
        _ends = new DatePicker
        {
            Date = promoEnds is not null ? DateTime.Parse(promoEnds, CultureInfo.InvariantCulture) : DateTime.Today.AddMonths(12),
            Format = "MMM d, yyyy",
        }.Themed(DatePicker.TextColorProperty, DeltaTheme.Text);
        _promo = new VerticalStackLayout
        {
            Spacing = 10,
            Children =
            {
                Labelled("Promotion rate (%)", _promoApr),
                Labelled("Promotion ends", _ends),
                Labelled("On how much of the balance (empty: all of it)", _balance),
            },
        };
        _kind.SelectedIndexChanged += (_, _) => _promo.IsVisible = _kind.SelectedIndex > 0;
        _promo.IsVisible = _kind.SelectedIndex > 0;

        var content = new VerticalStackLayout
        {
            Padding = new Thickness(16, 8, 16, 28),
            Spacing = 12,
            Children =
            {
                DeltaTheme.Heading((string?)card["name"] ?? "Card", 20),
                TripUi.Note("What Monarch doesn't have. The plan weighs each card by its rate month by month: a promotion's rate until it ends, then the rate after."),
                DeltaTheme.SwitchRow(_full, "Paid in full every month"),
                TripUi.Note("Its whole balance is a bill on its due date, and the plan puts no extra on it."),
                Labelled("Its bill is due on day", _dueDay),
                TripUi.Note("Of each month. Learned from its bill emails when they say; change it if it's wrong."),
                Labelled("Regular rate (APR %), after any promotion", _apr),
                Labelled("Promotion", _kind),
                _promo,
                DeltaTheme.SheetButton(Icons.Check, "Save", true, SaveAsync),
            },
        };
        if (_saved)
        {
            content.Children.Add(DeltaTheme.SheetButton(Icons.Delete, "Forget these terms", false, ForgetAsync));
        }
        Content = new ScrollView { Content = content };
    }

    private async Task SaveAsync()
    {
        var kind = KindKeys[Math.Max(0, _kind.SelectedIndex)];
        if (!TryNumber(_apr, out var apr) || !TryNumber(_promoApr, out var promoApr) || !TryNumber(_balance, out var balance))
        {
            await DisplayAlert("Card terms", "Rates and the balance are numbers (a rate like 26.99).", "OK");
            return;
        }
        if (!TryNumber(_dueDay, out var dueDay) || dueDay is { } d && (d < 1 || d > 31 || d != Math.Floor(d)))
        {
            await DisplayAlert("Card terms", "The due day is a day of the month, 1 to 31.", "OK");
            return;
        }
        var body = new JsonObject
        {
            ["card"] = _card,
            ["accountId"] = _account,
            ["paidInFull"] = _full.IsToggled,
            ["dueDay"] = dueDay is { } day ? (int)day : null,
            ["apr"] = apr,
            ["promoApr"] = kind is null ? null : promoApr ?? 0,
            ["promoEnds"] = kind is null ? null : (_ends.Date ?? DateTime.Today).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["promoKind"] = kind,
            ["promoBalance"] = kind is null ? null : balance,
        };
        try
        {
            await _delta.SetCardAsync(body);
        }
        catch (Exception ex)
        {
            await DisplayAlert("Couldn't save it", ex.Message, "OK");
            return;
        }
        await _changed();
        await Navigation.PopAsync();
    }

    private async Task ForgetAsync()
    {
        if (!await DisplayAlert("Forget these terms?", "The plan goes back to what Monarch has for this card.", "Forget", "Cancel"))
        {
            return;
        }
        try
        {
            await _delta.DeleteCardAsync(_account ?? _card);
        }
        catch (Exception ex)
        {
            await DisplayAlert("Couldn't remove it", ex.Message, "OK");
            return;
        }
        await _changed();
        await Navigation.PopAsync();
    }

    private static Entry Number(double? value) => new Entry
    {
        Keyboard = Keyboard.Numeric,
        Text = value?.ToString("0.##", CultureInfo.InvariantCulture) ?? "",
        BackgroundColor = Colors.Transparent,
        FontSize = 16,
    }.Themed(Entry.TextColorProperty, DeltaTheme.Text).Themed(Entry.PlaceholderColorProperty, DeltaTheme.TextMuted);

    private static bool TryNumber(Entry entry, out double? value)
    {
        value = null;
        var text = entry.Text?.Trim().TrimEnd('%').Replace("$", "").Replace(",", "");
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v >= 0)
        {
            value = v;
            return true;
        }
        return false;
    }

    private static View Labelled(string label, View control) => new VerticalStackLayout
    {
        Spacing = 4,
        Children =
        {
            new Label { Text = label, FontSize = 13 }.Themed(Label.TextColorProperty, DeltaTheme.TextSecondary),
            DeltaTheme.Field(control),
        },
    };
}

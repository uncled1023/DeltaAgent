using System.Text.Json.Nodes;
using Delta.Phone.Assistant;
using Delta.Phone.Sealing;
using Delta.Sealing;

namespace Delta.Phone;

/// <summary>
/// The cards Delta puts under a chat reply ({kind, data}): a package (the same card as the Packages page; tap for its page) or
/// a reply Delta drafted (the text, Copy, and Open in Messages or the mail app, filled in; Delta never sends it).
/// </summary>
internal static class ReplyCards
{
    public static View? View(JsonObject card) => (string?)card["kind"] switch
    {
        "package" when card["data"] is JsonObject p => PackageUi.Summary(p, () => OpenPackageAsync(p)),
        "draft" when card["data"] is JsonObject d => Draft(d),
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

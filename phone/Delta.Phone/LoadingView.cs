namespace Delta.Phone;

/// <summary>
/// The app's one loading indicator: Delta's orb, thinking (its signal cascades), with an optional caption
/// underneath, centred in the page's free space. It waits a moment before fading in, so quick loads never flash it.
/// Put it where the content will go and replace it when the content arrives.
/// </summary>
public sealed class LoadingView : Grid
{
    /// <summary>How long a load may take before the indicator shows.</summary>
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(250);

    private bool _sized;
    private bool _waitingForScroll;

    public LoadingView(string? caption = null, double size = 64)
    {
        MinimumHeightRequest = 240;
        Opacity = 0;
        InputTransparent = true;
        var stack = new VerticalStackLayout { Spacing = 4, HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center };
        stack.Children.Add(new DeltaOrb(size * OrbRenderer.Room) { State = OrbState.Thinking, HorizontalOptions = LayoutOptions.Center });
        if (caption is { Length: > 0 })
        {
            stack.Children.Add(new Label { Text = caption, FontSize = 14, HorizontalTextAlignment = TextAlignment.Center, HorizontalOptions = LayoutOptions.Center }
                .Themed(Label.TextColorProperty, DeltaTheme.TextSecondary));
        }
        Children.Add(stack);
        SizeChanged += (_, _) => FillPage();
        Loaded += async (_, _) =>
        {
            await Task.Delay(Delay);
            try
            {
                if (Handler is not null && Window is not null)
                {
                    await this.FadeTo(1, 200, Easing.CubicOut);
                }
            }
            catch (ObjectDisposedException)
            {
                // The window went away during the delay (Android recreating the activity, e.g. behind the lock
                // screen): its services are disposed. Fading in no longer matters; crashing the app would.
            }
        };
    }

    /// <summary>
    /// In a scrolling page there's no height to centre in, so take the page's: from where this sits down to the page's
    /// bottom. (A list's empty view already fills the list, so it's left as is.)
    /// </summary>
    private void FillPage()
    {
        if (_sized || Width <= 0)
        {
            return;
        }
        // Fill exactly what's visible: the scroll view's height, less where this starts and the bottom padding of
        // the layouts around it. Any taller and the page scrolls (and shows a scrollbar) with nothing to scroll.
        var top = 0.0;
        var bottom = 0.0;
        Element? e = this;
        Page? page = null;
        ScrollView? scroll = null;
        while (e is not null)
        {
            if (e is ItemsView)
            {
                _sized = true;
                return;
            }
            if (e is ScrollView s)
            {
                scroll = s;
                break;
            }
            if (e is Page p)
            {
                page = p;
                break;
            }
            if (e is VisualElement v)
            {
                top += v.Y;
            }
            if (e != this && e is Layout layout)
            {
                bottom += layout.Padding.Bottom;
            }
            e = e.Parent;
        }
        var available = scroll is { Height: > 0 } ? scroll.Height - scroll.Padding.VerticalThickness
            : page is { Height: > 0 } ? page.Height - page.Padding.VerticalThickness
            : 0;
        if (available > 0)
        {
            _sized = true;
            HeightRequest = Math.Max(MinimumHeightRequest, Math.Floor(available - top - bottom - 1));
        }
        else if (scroll is not null && !_waitingForScroll)
        {
            _waitingForScroll = true;  // not laid out yet: size once it is
            scroll.SizeChanged += (_, _) => FillPage();
        }
    }
}

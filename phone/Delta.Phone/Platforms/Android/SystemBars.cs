namespace Delta.Phone;

/// <summary>The system bars' sizes, known up front (not waiting for a page's insets).</summary>
public static class SystemBars
{
    /// <summary>
    /// The status bar's real height in device-independent units: the window's current inset (taller
    /// than Android's standard status-bar size on phones with a camera cutout), falling back to the
    /// standard size before the window has its insets.
    /// </summary>
    public static double StatusBar
    {
        get
        {
            var res = Android.App.Application.Context.Resources;
            var density = res?.DisplayMetrics?.Density ?? 1f;
            var insets = Platform.CurrentActivity?.Window?.DecorView?.RootWindowInsets;
            if (insets is not null && OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var top = insets.GetInsets(Android.Views.WindowInsets.Type.StatusBars() | Android.Views.WindowInsets.Type.DisplayCutout()).Top;
                if (top > 0)
                {
                    return top / density;
                }
            }
            var id = res?.GetIdentifier("status_bar_height", "dimen", "android") ?? 0;
            return id > 0 ? res!.GetDimensionPixelSize(id) / density : 24;
        }
    }

    /// <summary>
    /// For pages without the top bar (Today, Chat): pads below the status bar by its real height up
    /// front, instead of waiting for the window's insets. Those arrive a frame after a tab switch, so
    /// the page drew too high and then jumped down (it looked caught mid-scroll). The keyboard still
    /// pushes the page up (bottom: soft input).
    /// </summary>
    public static void PadBelowStatusBar(ContentPage page)
    {
        page.SafeAreaEdges = new SafeAreaEdges(SafeAreaRegions.None, SafeAreaRegions.None, SafeAreaRegions.None, SafeAreaRegions.SoftInput);
        page.Padding = new Thickness(0, StatusBar, 0, 0);
        // The activity's insets may not be known when the first page is built: correct it once they are.
        page.Loaded += (_, _) =>
        {
            var top = StatusBar;
            Android.Util.Log.Info("DeltaLayout", $"{page.GetType().Name} status bar {top:0.#}dp (was {page.Padding.Top:0.#})");
            if (Math.Abs(page.Padding.Top - top) > 0.5)
            {
                page.Padding = new Thickness(0, top, 0, 0);
            }
        };
    }
}

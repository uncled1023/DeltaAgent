using Android.Content.Res;
using Android.Graphics.Drawables;
using Google.Android.Material.BottomNavigation;
using Google.Android.Material.Navigation;
using Google.Android.Material.Shape;
using Microsoft.Maui.Controls.Handlers.Compatibility;
using Microsoft.Maui.Controls.Platform.Compatibility;
using AColor = Android.Graphics.Color;

namespace Delta.Phone;

/// <summary>The app's Shell on Android, with the bottom tabs in Delta's Midnight look.</summary>
public sealed class DeltaShellRenderer : ShellRenderer
{
    protected override IShellBottomNavViewAppearanceTracker CreateBottomNavViewAppearanceTracker(ShellItem shellItem) =>
        new MidnightTabs(this, shellItem);

    protected override IShellToolbarAppearanceTracker CreateToolbarAppearanceTracker() => new MidnightToolbar(this);

    protected override IShellItemRenderer CreateShellItemRenderer(ShellItem shellItem) => new InstantTabs(this);
}

/// <summary>
/// Tabs that switch instantly. MAUI plays an "open" transition on every switch; tapping another tab
/// before it finishes can leave a page stuck part-way (it looks caught mid-scroll).
/// </summary>
public sealed class InstantTabs(IShellContext context) : ShellItemRenderer(context)
{
    protected override Task<bool> HandleFragmentUpdate(ShellNavigationSource navSource, ShellSection shellSection, Page page, bool animated) =>
        base.HandleFragmentUpdate(navSource, shellSection, page, animated: false);

    /// <summary>Tapping the tab you're on goes back to its main page (MAUI does nothing on Android).</summary>
    protected override void OnTabReselected(ShellSection shellSection) => _ = AppShell.ResetTabAsync(shellSection);
}

/// <summary>The top bar on pushed pages (Settings, Notebook…): Midnight's page colour up through the status bar.</summary>
public sealed class MidnightToolbar(IShellContext context) : ShellToolbarAppearanceTracker(context)
{
    public override void SetAppearance(AndroidX.AppCompat.Widget.Toolbar toolbar, IShellToolbarTracker toolbarTracker, ShellAppearance appearance)
    {
        base.SetAppearance(toolbar, toolbarTracker, appearance);
        Paint(toolbar);
    }

    public override void ResetAppearance(AndroidX.AppCompat.Widget.Toolbar toolbar, IShellToolbarTracker toolbarTracker)
    {
        base.ResetAppearance(toolbar, toolbarTracker);
        Paint(toolbar);
    }

    private static void Paint(AndroidX.AppCompat.Widget.Toolbar toolbar)
    {
        var page = AColor.ParseColor("#0C1024");
        toolbar.SetBackgroundColor(page);
        (toolbar.Parent as Android.Views.View)?.SetBackgroundColor(page);  // the app bar, behind the status bar too
    }
}

/// <summary>
/// The bottom tabs, Midnight style: a bar docked along the bottom (the page scrolls behind it),
/// solid indigo with a lit top edge, and each tab a button like the app's: the current one the bright
/// periwinkle button with dark ink, the others the darker indigo version with muted ink. No ripple.
/// MAUI applies its own colours first; this restyles after it, every time it does.
/// </summary>
public sealed class MidnightTabs(IShellContext context, ShellItem item) : ShellBottomNavViewAppearanceTracker(context, item)
{
    public override void SetAppearance(BottomNavigationView bottomView, IShellAppearanceElement appearance)
    {
        base.SetAppearance(bottomView, appearance);
        Style(bottomView);
    }

    public override void ResetAppearance(BottomNavigationView bottomView)
    {
        base.ResetAppearance(bottomView);
        Style(bottomView);
    }

    private static void Style(BottomNavigationView view)
    {
        var density = view.Resources?.DisplayMetrics?.Density ?? 1f;
        int Dp(float dp) => (int)(dp * density + 0.5f);

        // The bar: Midnight's card colour with a hairline of light along its top edge, edge to edge.
        view.Background = new Surface(AColor.ParseColor("#1B2148"), 0, Dp(1), 0.07f);
        view.Elevation = 0;

        // Each tab: a button holding its icon and label. Current: periwinkle with dark ink (like the
        // main button); the rest: darker indigo with muted ink (like a chip).
        int[][] states = [[Android.Resource.Attribute.StateChecked], []];
        view.ItemIconTintList = new ColorStateList(states, [AColor.ParseColor("#10164A"), AColor.ParseColor("#AAB2D8")]);
        view.ItemTextColor = new ColorStateList(states, [AColor.ParseColor("#10164A"), AColor.ParseColor("#AAB2D8")]);
        view.ItemActiveIndicatorEnabled = false;
        // The bar keeps its height (56dp plus the gesture bar). The buttons are smaller: 6dp of bar
        // above and below each (44dp tall), holding a 20dp icon and a 13sp label.
        view.ItemPaddingTop = Dp(4);  // icon sits higher, leaving a gap above the label
        view.ItemPaddingBottom = Dp(8);
        view.ItemIconSize = Dp(20);
        view.LabelVisibilityMode = NavigationBarView.LabelVisibilityLabeled;
        // One label size for every tab, current or not (13sp), so the label doesn't grow when selected.
        view.ItemTextAppearanceActive = Resource.Style.DeltaTabLabel;
        view.ItemTextAppearanceInactive = Resource.Style.DeltaTabLabel;

        view.ItemRippleColor = ColorStateList.ValueOf(AColor.Transparent);  // no big circle on tap
        Buttons(view, Dp);
        view.Post(() => Buttons(view, Dp));  // again once MAUI has made every tab
    }

    /// <summary>
    /// Gives every tab its own button background: centred in its slot, 9dp in from each side
    /// (all the same width, evenly spaced), 6dp of bar above and below. Each tab needs its own drawable (one can only hold one tab's checked state).
    /// </summary>
    private static void Buttons(BottomNavigationView view, Func<float, int> Dp)
    {
        if (view.ChildCount == 0 || view.GetChildAt(0) is not Android.Views.ViewGroup menu)
        {
            return;
        }
        // The buttons are scooted in toward the middle: the row is inset 24dp from each screen edge and
        // each button keeps its width (9dp side padding in its slot), so they sit closer together
        // (~18dp apart) and farther from the edges (~33dp), evenly spaced.
        if (menu.LayoutParameters is Android.Widget.FrameLayout.LayoutParams row && row.LeftMargin != Dp(24))
        {
            row.LeftMargin = Dp(24);
            row.RightMargin = Dp(24);
            menu.LayoutParameters = row;
        }
        for (var i = 0; i < menu.ChildCount; i++)
        {
            if (menu.GetChildAt(i) is NavigationBarItemView tab)
            {
                var states = new StateListDrawable();
                states.AddState([Android.Resource.Attribute.StateChecked],
                    new InsetDrawable(new Surface(AColor.ParseColor("#8F9DFF"), Dp(16), Dp(1), 0.45f), Dp(9), Dp(6), Dp(9), Dp(6)));
                states.AddState([],
                    new InsetDrawable(new Surface(AColor.ParseColor("#252D5C"), Dp(16), Dp(1), 0.07f), Dp(9), Dp(6), Dp(9), Dp(6)));
                tab.SetItemBackground(states);
            }
        }
    }

    /// <summary>A Midnight surface: solid (rounded) fill with a 1dp lit top edge.</summary>
    private sealed class Surface(AColor fill, float radius, float stroke, float edge) : Drawable
    {
        private readonly Android.Graphics.Paint _fill = new(Android.Graphics.PaintFlags.AntiAlias) { Color = fill };
        private readonly Android.Graphics.Paint _edge = new(Android.Graphics.PaintFlags.AntiAlias);

        public override void Draw(Android.Graphics.Canvas canvas)
        {
            var b = Bounds;
            var r = new Android.Graphics.RectF(b.Left, b.Top, b.Right, b.Bottom);
            canvas.DrawRoundRect(r, radius, radius, _fill);
            _edge.SetStyle(Android.Graphics.Paint.Style.Stroke);
            _edge.StrokeWidth = stroke;
            using var shader = new Android.Graphics.LinearGradient(0, b.Top, 0, b.Top + b.Height() * 0.3f,
                AColor.Argb((int)(edge * 255), 255, 255, 255), AColor.Argb(0, 255, 255, 255), Android.Graphics.Shader.TileMode.Clamp!);
            _edge.SetShader(shader);
            var inset = stroke / 2;
            canvas.DrawRoundRect(new Android.Graphics.RectF(r.Left + inset, r.Top + inset, r.Right - inset, r.Bottom - inset), Math.Max(0, radius - inset), Math.Max(0, radius - inset), _edge);
            _edge.SetShader(null);
        }

        public override void GetOutline(Android.Graphics.Outline outline) => outline.SetRoundRect(Bounds, radius);

        public override void SetAlpha(int alpha) => _fill.Alpha = alpha;

        public override void SetColorFilter(Android.Graphics.ColorFilter? colorFilter) => _fill.SetColorFilter(colorFilter);

        [Obsolete("Deprecated in Android")]
        public override int Opacity => (int)Android.Graphics.Format.Translucent;
    }
}

using Android.Content.Res;
using Microsoft.Maui.Handlers;
using AColor = Android.Graphics.Color;

namespace Delta.Phone;

/// <summary>
/// Android's own controls in Delta's Midnight look, everywhere in the app: fields on a Midnight
/// field (a clear background) lose Android's underline, switches are periwinkle when on and recessed
/// indigo when off, progress bars are periwinkle on indigo.
/// </summary>
public static class MidnightControls
{
    public static void Register()
    {
        // Inputs that sit on a DeltaTheme.Field (clear background): no underline.
        EntryHandler.Mapper.AppendToMapping("DeltaNoUnderline", (handler, view) => NoUnderline(handler.PlatformView, view));
        EditorHandler.Mapper.AppendToMapping("DeltaNoUnderline", (handler, view) => NoUnderline(handler.PlatformView, view));
        PickerHandler.Mapper.AppendToMapping("DeltaNoUnderline", (handler, view) => NoUnderline(handler.PlatformView, view));
        TimePickerHandler.Mapper.AppendToMapping("DeltaNoUnderline", (handler, view) => NoUnderline(handler.PlatformView, view));
        DatePickerHandler.Mapper.AppendToMapping("DeltaNoUnderline", (handler, view) => NoUnderline(handler.PlatformView, view));

        // MAUI repaints a switch's colours when it flips: paint Midnight's after it, each time.
        foreach (var key in new[] { nameof(ISwitch.IsOn), nameof(ISwitch.TrackColor), nameof(ISwitch.ThumbColor) })
        {
            SwitchHandler.Mapper.AppendToMapping(key, (handler, _) => Paint(handler.PlatformView));
        }
        ProgressBarHandler.Mapper.AppendToMapping("DeltaProgress", (handler, _) =>
        {
            handler.PlatformView.ProgressTintList = ColorStateList.ValueOf(AColor.ParseColor("#8F9DFF"));
            handler.PlatformView.ProgressBackgroundTintList = ColorStateList.ValueOf(AColor.ParseColor("#252D5C"));
        });
    }

    private static void NoUnderline(Android.Views.View platform, IView view)
    {
        if (view is VisualElement { BackgroundColor: { } background } && background == Colors.Transparent)
        {
            platform.BackgroundTintList = ColorStateList.ValueOf(AColor.Transparent);
        }
    }

    private static readonly int[][] States = [[Android.Resource.Attribute.StateChecked], []];

    private static void Paint(AndroidX.AppCompat.Widget.SwitchCompat view)
    {
        view.TrackDrawable?.ClearColorFilter();
        view.ThumbDrawable?.ClearColorFilter();
        view.TrackTintList = new ColorStateList(States, [AColor.ParseColor("#8F9DFF"), AColor.ParseColor("#252D5C")]);
        view.ThumbTintList = new ColorStateList(States, [AColor.ParseColor("#EEF0FF"), AColor.ParseColor("#7A83B3")]);
    }
}

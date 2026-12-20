import Toybox.Application;
import Toybox.Graphics;
import Toybox.Lang;
import Toybox.WatchUi;

// Glance (widget loop): app name + the latest exchange on one line.
// Runs in the glance process (64 KB on fr955), so it only reads storage.
(:glance)
class DeltaGlanceView extends WatchUi.GlanceView {

    function initialize() {
        GlanceView.initialize();
    }

    function onUpdate(dc as Graphics.Dc) as Void {
        var w = dc.getWidth();
        var h = dc.getHeight();
        var font = Graphics.FONT_GLANCE;
        var lineH = dc.getFontHeight(font);

        dc.setColor(Graphics.COLOR_WHITE, Graphics.COLOR_TRANSPARENT);
        dc.drawText(0, h / 2 - lineH, font, "DELTA", Graphics.TEXT_JUSTIFY_LEFT);

        var latest = History.latest();
        var text = (latest != null) ? latest : "Press START to talk";
        var fitted = Graphics.fitTextToArea(text, font, w, lineH, true);
        dc.setColor(Graphics.COLOR_LT_GRAY, Graphics.COLOR_TRANSPARENT);
        dc.drawText(0, h / 2, font, (fitted != null) ? fitted : "", Graphics.TEXT_JUSTIFY_LEFT);
    }
}

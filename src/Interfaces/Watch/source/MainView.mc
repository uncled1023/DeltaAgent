import Toybox.Graphics;
import Toybox.Lang;
import Toybox.WatchUi;

// Title + word-wrapped, scrollable body. Laid out for the 260x260 round MIP
// screen of the fr955: text stays inside the band where the circle is wide
// enough, and plain white-on-black reads best in sunlight.
class MainView extends WatchUi.View {

    private const BODY_FONT = Graphics.FONT_SMALL;

    private var _lines as Array<String> = [] as Array<String>;
    private var _wrappedVersion as Number = -1;
    private var _scroll as Number = 0;
    private var _visible as Number = 1;

    function initialize() {
        View.initialize();
    }

    // First show after launch starts listening if "Listen on open" is on.
    function onShow() as Void {
        getAssistant().onViewShown();
    }

    // Scrolls by `delta` lines. Returns true if the view moved.
    function scroll(delta as Number) as Boolean {
        var maxStart = _lines.size() - _visible;
        if (maxStart < 0) {
            maxStart = 0;
        }
        var next = _scroll + delta;
        if (next > maxStart) {
            next = maxStart;
        }
        if (next < 0) {
            next = 0;
        }
        if (next == _scroll) {
            return false;
        }
        _scroll = next;
        WatchUi.requestUpdate();
        return true;
    }

    function onUpdate(dc as Graphics.Dc) as Void {
        var app = getAssistant();
        var w = dc.getWidth();
        var h = dc.getHeight();
        var lineH = dc.getFontHeight(BODY_FONT);
        var top = (h * 0.21).toNumber();
        var bottom = (h * 0.80).toNumber();
        var textW = (w * 0.76).toNumber();

        if (app.getVersion() != _wrappedVersion) {
            _lines = TextWrap.wrap(dc, app.getBody(), BODY_FONT, textW);
            _wrappedVersion = app.getVersion();
            _scroll = 0;
        }
        _visible = (bottom - top) / lineH;
        if (_visible < 1) {
            _visible = 1;
        }

        dc.setColor(Graphics.COLOR_WHITE, Graphics.COLOR_BLACK);
        dc.clear();

        dc.setColor(Graphics.COLOR_BLUE, Graphics.COLOR_TRANSPARENT);
        dc.drawText(w / 2, (h * 0.09).toNumber(), Graphics.FONT_XTINY, app.getTitle(), Graphics.TEXT_JUSTIFY_CENTER);

        // Short text is centred vertically; long text starts at the top.
        var count = _lines.size();
        var y = top;
        if (count < _visible) {
            y = top + ((_visible - count) * lineH) / 2;
        }
        dc.setColor(Graphics.COLOR_WHITE, Graphics.COLOR_TRANSPARENT);
        for (var i = 0; i < _visible; i++) {
            var idx = _scroll + i;
            if (idx >= count) {
                break;
            }
            dc.drawText(w / 2, y + i * lineH, BODY_FONT, _lines[idx], Graphics.TEXT_JUSTIFY_CENTER);
        }

        // Scroll hints: small triangles above/below the text.
        dc.setColor(Graphics.COLOR_LT_GRAY, Graphics.COLOR_TRANSPARENT);
        var cx = w / 2;
        if (_scroll > 0) {
            dc.fillPolygon([[cx - 7, top - 3], [cx + 7, top - 3], [cx, top - 10]]);
        }
        var atEnd = _scroll + _visible >= count;
        if (!atEnd) {
            dc.fillPolygon([[cx - 7, bottom + 3], [cx + 7, bottom + 3], [cx, bottom + 10]]);
        } else if (app.hasMore()) {
            dc.drawText(cx, bottom + 2, Graphics.FONT_XTINY, "Hold UP: more", Graphics.TEXT_JUSTIFY_CENTER);
        }

        // A red dot while the phone's microphone is on.
        if (app.isListening()) {
            dc.setColor(Graphics.COLOR_RED, Graphics.COLOR_TRANSPARENT);
            dc.fillCircle(cx, (h * 0.05).toNumber() + 2, 5);
        }
    }
}

module TextWrap {

    // Greedy word wrap using real glyph widths. Honours "\n" and hard-breaks
    // words that are wider than a line.
    function wrap(dc as Graphics.Dc, text as String, font as Graphics.FontType, maxWidth as Number) as Array<String> {
        var lines = [] as Array<String>;
        var paragraphs = split(text, "\n");
        for (var p = 0; p < paragraphs.size(); p++) {
            var words = split(paragraphs[p], " ");
            var line = "";
            for (var i = 0; i < words.size(); i++) {
                var word = words[i];
                if (word.length() == 0) {
                    continue;
                }
                var candidate = (line.length() == 0) ? word : line + " " + word;
                if (dc.getTextWidthInPixels(candidate, font) <= maxWidth) {
                    line = candidate;
                    continue;
                }
                if (line.length() > 0) {
                    lines.add(line);
                }
                while (word.length() > 1 && dc.getTextWidthInPixels(word, font) > maxWidth) {
                    var cut = word.length() - 1;
                    while (cut > 1 && dc.getTextWidthInPixels(word.substring(0, cut) as String, font) > maxWidth) {
                        cut -= 1;
                    }
                    lines.add(word.substring(0, cut) as String);
                    word = word.substring(cut, word.length()) as String;
                }
                line = word;
            }
            lines.add(line);
        }
        return lines;
    }

    function split(text as String, sep as String) as Array<String> {
        var parts = [] as Array<String>;
        var rest = text;
        var idx = rest.find(sep);
        while (idx != null) {
            parts.add(rest.substring(0, idx) as String);
            rest = rest.substring(idx + sep.length(), rest.length()) as String;
            idx = rest.find(sep);
        }
        parts.add(rest);
        return parts;
    }
}

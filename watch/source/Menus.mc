import Toybox.Lang;
import Toybox.WatchUi;

// START is "Talk" (voice on the phone). Long-press UP opens the actions menu:
// reply actions, quick actions, quick questions, history and a ping.
module Menus {

    const QUESTION_LABELS = ["What's next today?", "Weather", "Lights on?", "Fun fact"];
    const QUESTION_TEXTS = [
        "What is on my calendar for the rest of today?",
        "What's the weather like?",  // HA's built-in intent answers this phrasing instantly
        "Which lights are on right now?",
        "Tell me one interesting fact."
    ];

    function pushQuickMenu() as Void {
        var menu = new WatchUi.Menu2({ :title => "Quick questions" });
        for (var i = 0; i < QUESTION_LABELS.size(); i++) {
            menu.addItem(new WatchUi.MenuItem(QUESTION_LABELS[i], null, i, null));
        }
        WatchUi.pushView(menu, new QuickMenuDelegate(), WatchUi.SLIDE_UP);
    }

    function pushActionMenu() as Void {
        var app = getAssistant();
        var menu = new WatchUi.Menu2({ :title => "Actions" });
        if (app.hasMore()) {
            menu.addItem(new WatchUi.MenuItem("Tell me more", null, :more, null));
        }
        if (app.hasReply()) {
            menu.addItem(new WatchUi.MenuItem("Save as note", "To the Notes list", :save, null));
        }
        menu.addItem(new WatchUi.MenuItem("New note", "Speak a note", :note, null));
        menu.addItem(new WatchUi.MenuItem("Remind me", "What and when", :remind, null));
        menu.addItem(new WatchUi.MenuItem("Quick questions", null, :ask, null));
        menu.addItem(new WatchUi.MenuItem("History", "Last 10", :history, null));
        menu.addItem(new WatchUi.ToggleMenuItem("Listen on open", { :enabled => "On", :disabled => "Off" },
            :autolisten, app.autoListen(), null));
        menu.addItem(new WatchUi.MenuItem("Ping phone", "Connection test", :ping, null));
        menu.addItem(new WatchUi.MenuItem("Pair with phone", Pairing.isPaired() ? "Paired; pair again" : "Not paired", :pair, null));
        WatchUi.pushView(menu, new ActionMenuDelegate(), WatchUi.SLIDE_UP);
    }

    function pushHistoryMenu() as Void {
        var entries = History.load();
        if (entries.size() == 0) {
            getAssistant().toast("No history yet");
            return;
        }
        var menu = new WatchUi.Menu2({ :title => "History" });
        // Newest first.
        for (var i = entries.size() - 1; i >= 0; i--) {
            var e = entries[i];
            menu.addItem(new WatchUi.MenuItem(e[0] as String, History.when(e[2] as Number), i, null));
        }
        WatchUi.pushView(menu, new HistoryMenuDelegate(), WatchUi.SLIDE_UP);
    }
}

class QuickMenuDelegate extends WatchUi.Menu2InputDelegate {

    function initialize() {
        Menu2InputDelegate.initialize();
    }

    function onSelect(item as WatchUi.MenuItem) as Void {
        var id = item.getId();
        // Close this submenu and the Actions menu under it.
        WatchUi.popView(WatchUi.SLIDE_IMMEDIATE);
        WatchUi.popView(WatchUi.SLIDE_DOWN);
        if (id instanceof Number) {
            getAssistant().ask(Menus.QUESTION_LABELS[id] as String, Menus.QUESTION_TEXTS[id] as String);
        }
    }
}

class ActionMenuDelegate extends WatchUi.Menu2InputDelegate {

    function initialize() {
        Menu2InputDelegate.initialize();
    }

    function onSelect(item as WatchUi.MenuItem) as Void {
        var id = item.getId();
        // Submenus open on top of this menu so BACK returns here.
        if (id == :ask) {
            Menus.pushQuickMenu();
            return;
        }
        if (id == :history) {
            Menus.pushHistoryMenu();
            return;
        }
        if (id == :autolisten) {
            // The toggle flips itself; keep the menu open.
            getAssistant().setAutoListen((item as WatchUi.ToggleMenuItem).isEnabled());
            return;
        }
        WatchUi.popView(WatchUi.SLIDE_DOWN);
        var app = getAssistant();
        if (id == :more) {
            app.askMore();
        } else if (id == :save) {
            app.saveReply();
        } else if (id == :note) {
            app.talkIn("note");
        } else if (id == :remind) {
            app.talkIn("remind");
        } else if (id == :ping) {
            app.ping();
        } else if (id == :pair) {
            app.pair();
        }
    }
}

class HistoryMenuDelegate extends WatchUi.Menu2InputDelegate {

    function initialize() {
        Menu2InputDelegate.initialize();
    }

    function onSelect(item as WatchUi.MenuItem) as Void {
        var id = item.getId();
        // Close this submenu and the Actions menu under it.
        WatchUi.popView(WatchUi.SLIDE_IMMEDIATE);
        WatchUi.popView(WatchUi.SLIDE_DOWN);
        if (id instanceof Number) {
            var entries = History.load();
            if (id < entries.size()) {
                var e = entries[id];
                getAssistant().showHistory(e[0] as String, e[1] as String);
            }
        }
    }
}

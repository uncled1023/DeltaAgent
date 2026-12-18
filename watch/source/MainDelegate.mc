import Toybox.Lang;
import Toybox.WatchUi;

// fr955 buttons: START = talk (again = finish), BACK = cancel while listening
// or waiting (otherwise exit), UP/DOWN or swipe = scroll, long-press UP = menu.
//
// Only the physical START key talks. A screen tap would also become "select"
// in BehaviorDelegate (and the tap that wakes the backlight used to restart a
// question), so onTap consumes taps first; onSelect then only sees START.
// (An earlier onKey/PRESS_TYPE_ACTION check never matched on the fr955 and
// left START dead.)
class MainDelegate extends WatchUi.BehaviorDelegate {

    private var _view as MainView;

    function initialize(view as MainView) {
        BehaviorDelegate.initialize();
        _view = view;
    }

    function onTap(clickEvent as WatchUi.ClickEvent) as Boolean {
        return true;  // wake/look only; never becomes onSelect
    }

    function onSelect() as Boolean {
        getAssistant().talk();
        return true;
    }

    function onBack() as Boolean {
        var app = getAssistant();
        if (app.isListening() || app.isBusy()) {
            app.cancelCurrent();
            app.showHome();
            return true;
        }
        if (!app.isHome()) {
            app.showHome();  // a reply/error/history entry is shown: go home first
            return true;
        }
        return false;  // on the home screen: exit the app
    }

    function onMenu() as Boolean {
        Menus.pushActionMenu();
        return true;
    }

    function onNextPage() as Boolean {
        _view.scroll(3);
        return true;
    }

    function onPreviousPage() as Boolean {
        _view.scroll(-3);
        return true;
    }
}

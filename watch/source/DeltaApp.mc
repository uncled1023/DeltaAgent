import Toybox.Application;
import Toybox.Lang;
import Toybox.WatchUi;

// Thin app class. It's (:glance) because the glance process instantiates it
// too; the real logic lives in Assistant (not loaded in the glance).
(:glance)
class DeltaApp extends Application.AppBase {

    function initialize() {
        AppBase.initialize();
    }

    function onStart(state as Dictionary?) as Void {
    }

    function onStop(state as Dictionary?) as Void {
    }

    // Typecheck off: this function references non-glance classes, which is
    // fine because it only runs in the full app.
    (:typecheck(false))
    function getInitialView() {
        gAssistant = new Assistant();
        var view = new MainView();
        return [view, new MainDelegate(view)];
    }

    function getGlanceView() {
        return [new DeltaGlanceView()];
    }
}

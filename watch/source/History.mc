import Toybox.Application;
import Toybox.Lang;
import Toybox.Time;
import Toybox.Time.Gregorian;

// The last MAX exchanges, kept in app storage so they survive restarts.
// Each entry is [question, answer, unix seconds]. LATEST is a one-line
// summary for the glance (which runs in its own, smaller process).
(:glance)
module History {
    const KEY = "history";
    const LATEST = "latest";
    const MAX = 10;

    function add(question as String, answer as String) as Void {
        var list = load();
        list.add([question, answer, Time.now().value()] as Array<String or Number>);
        while (list.size() > MAX) {
            list = list.slice(1, null);
        }
        Application.Storage.setValue(KEY, list as Array<Application.Storage.ValueType>);
        Application.Storage.setValue(LATEST, question + ": " + answer);
    }

    function load() as Array<Array<String or Number>> {
        var value = Application.Storage.getValue(KEY);
        if (value instanceof Array) {
            return value as Array<Array<String or Number>>;
        }
        return [] as Array<Array<String or Number>>;
    }

    function latest() as String? {
        var value = Application.Storage.getValue(LATEST);
        return (value instanceof String) ? value : null;
    }

    // "14:05" today, otherwise "Nov 22".
    function when(seconds as Number) as String {
        var moment = new Time.Moment(seconds);
        var info = Gregorian.info(moment, Time.FORMAT_SHORT);
        var today = Gregorian.info(Time.now(), Time.FORMAT_SHORT);
        if (info.day == today.day && info.month == today.month && info.year == today.year) {
            return info.hour.format("%02d") + ":" + info.min.format("%02d");
        }
        var medium = Gregorian.info(moment, Time.FORMAT_MEDIUM);
        return medium.month + " " + medium.day;
    }
}

import Toybox.Application;
import Toybox.Attention;
import Toybox.Communications;
import Toybox.Lang;
import Toybox.System;
import Toybox.Timer;
import Toybox.WatchUi;

// All watch-side logic: state for the view, requests to the phone, and
// handling the phone's messages. Created by DeltaApp.getInitialView()
// (never in the glance process, which only loads :glance code).
// Message format: docs/protocol.md.
class Assistant {

    private const NOT_PAIRED = "Not paired with a phone.\nPress START to pair.";

    // What MainView shows. _version bumps on every change so the view can
    // re-wrap the text and reset its scroll position.
    private var _title as String = "Delta";
    private var _body as String = Pairing.isPaired() ? "Press START and speak.\nHold UP for more." : NOT_PAIRED;
    private var _version as Number = 0;

    // The reply on screen, for "Tell me more".
    private var _replyId as String? = null;
    private var _part as Number = 0;
    private var _parts as Number = 0;
    private var _question as String = "";

    // True between "listen" and the phone's transcript (or an error).
    private var _listening as Boolean = false;
    // True while the idle/home screen is shown (BACK then exits the app).
    private var _atHome as Boolean = true;
    // After BACK cancels a request, ignore whatever the phone still sends for
    // it until the next request starts.
    private var _ignoreUntilNextRequest as Boolean = false;

    // "Listen on open": start listening as soon as the app launches (only
    // once per launch, not when returning from a menu).
    private const AUTO_LISTEN_KEY = "autoListen";
    private var _opened as Boolean = false;
    private var _openTimer as Timer.Timer? = null;

    private var _nextPingId as Number = 1;
    private var _pingSentAt as Number = 0;
    private var _waitTimer as Timer.Timer? = null;

    function initialize() {
        Communications.registerForPhoneAppMessages(method(:onPhoneMessage));
    }

    function stop() as Void {
        cancelWait();
    }

    // ---- state for the view -----------------------------------------------

    function getTitle() as String { return _title; }
    function getBody() as String { return _body; }
    function getVersion() as Number { return _version; }
    function hasMore() as Boolean { return _replyId != null && _part < _parts; }
    function hasReply() as Boolean { return _replyId != null; }
    function isListening() as Boolean { return _listening; }
    // Waiting for the phone (listening, thinking, fetching more...).
    function isBusy() as Boolean { return _waitTimer != null; }

    function show(title as String, body as String) as Void {
        _atHome = false;
        _title = title;
        _body = body;
        _version += 1;
        WatchUi.requestUpdate();
    }

    // ---- outgoing -----------------------------------------------------------

    // START: begin talking, or (while listening) finish early. Ignored while
    // a question is already on its way (BACK cancels it).
    function talk() as Void {
        talkIn("ask");
    }

    // mode: "ask" (a question, also understands "remind me…" / "take a note…"),
    // "note" (everything said becomes a note), "remind" (a reminder with a time).
    function talkIn(mode as String) as Void {
        if (!Pairing.isPaired()) {
            if (Pairing.pendingCode() == null) {
                pair();  // unpaired: START pairs
            } else {
                lightUp();  // the code is on screen; the phone has to confirm it
            }
            return;
        }
        if (_listening) {
            send({ "type" => "stop" }, "Stop");
            show("Listening", "Finishing...");
            return;
        }
        if (isBusy()) {
            lightUp();
            return;
        }
        clearReply();
        _listening = true;
        var title = "Talk";
        var hint = "Starting the microphone...";
        if ("note".equals(mode)) {
            title = "New note";
            hint = "Say the note after the buzz.";
        } else if ("remind".equals(mode)) {
            title = "Remind me";
            hint = "Say what and when, e.g. \"call mom at 5 pm\".";
        }
        _question = title;
        show(title, hint);
        send({ "type" => "listen", "mode" => mode }, "The talk request");
    }

    // ---- pairing ------------------------------------------------------------

    // Shows a new code and asks the phone to pair (the user opened "Pair a watch" on it and compares codes).
    function pair() as Void {
        cancelWait();
        clearReply();
        _listening = false;
        var code = Pairing.start();
        _question = "Pairing";
        show("Pairing", "Code " + code.substring(0, 3) + " " + code.substring(3, 6)
            + "\nOn the phone: Settings > Watch > Pair a watch, and confirm this code.");
        _ignoreUntilNextRequest = false;
        startWait();
        // Unsigned: there's no key yet. The phone only answers while its pairing window is open.
        Communications.transmit({ "type" => "pair", "code" => code } as Dictionary<Communications.TransmitKeyType, Communications.TransmitType>,
            null, new SendListener("The pairing request"));
    }

    // ---- listen on open ---------------------------------------------------

    // On by default: opening the app (from the glance or the app list) goes
    // straight to listening, so it's one press fewer.
    function autoListen() as Boolean {
        var value = Application.Storage.getValue(AUTO_LISTEN_KEY);
        return !(value instanceof Boolean) || (value as Boolean);
    }

    function setAutoListen(on as Boolean) as Void {
        Application.Storage.setValue(AUTO_LISTEN_KEY, on);
    }

    function onViewShown() as Void {
        if (_opened) {
            return;
        }
        _opened = true;
        if (autoListen()) {
            // Let the first frame draw before the request goes out.
            var timer = new Timer.Timer();
            timer.start(method(:onOpenTimer), 100, false);
            _openTimer = timer;
        }
    }

    function onOpenTimer() as Void {
        _openTimer = null;
        if (!_listening && !isBusy() && Pairing.isPaired()) {
            talk();
        }
    }

    // "Save as note" for the reply on screen.
    function saveReply() as Void {
        var id = _replyId;
        if (id == null) {
            return;
        }
        transmit({ "type" => "save", "id" => id }, "Save");
        toast("Saving...");
    }

    // Shows an entry from the history (no "Tell me more": the phone's copy may be gone).
    // The idle screen.
    function showHome() as Void {
        _question = "";
        clearReply();
        show("Delta", Pairing.isPaired() ? "Press START and speak.\nHold UP for more." : NOT_PAIRED);
        _atHome = true;
    }

    // BACK exits the app only from the home screen.
    function isHome() as Boolean { return _atHome; }

    function showHistory(question as String, answer as String) as Void {
        clearReply();
        _question = question;
        show(question, answer);
    }

    // BACK while listening or waiting for a reply.
    function cancelCurrent() as Void {
        _listening = false;
        _ignoreUntilNextRequest = true;
        cancelWait();
        if (Pairing.pendingCode() != null) {
            Pairing.cancel();
            toast("Cancelled");
            return;
        }
        transmit({ "type" => "cancel" }, "Cancel");
        toast("Cancelled");
    }

    function ask(label as String, text as String) as Void {
        clearReply();
        _question = label;
        show(label, "Asking...");
        send({ "type" => "ask", "text" => text }, "The question");
    }

    function askMore() as Void {
        var id = _replyId;
        if (id == null || !hasMore()) {
            return;
        }
        show(_question, "Getting more...");
        send({ "type" => "more", "id" => id, "part" => _part + 1 }, "The request");
    }

    function ping() as Void {
        var id = _nextPingId;
        _nextPingId += 1;
        _pingSentAt = System.getTimer();
        clearReply();
        show("Ping", "Sending ping #" + id + "...");
        send({ "type" => "ping", "id" => id }, "The ping");
    }

    private function clearReply() as Void {
        _replyId = null;
        _part = 0;
        _parts = 0;
    }

    private function send(msg as Dictionary<String, String or Number>, what as String) as Void {
        _ignoreUntilNextRequest = false;
        startWait();
        transmit(msg, what);
    }

    // Every message to the phone is signed with the key from pairing.
    private function transmit(msg as Dictionary<String, String or Number>, what as String) as Void {
        // Dictionary generics are invariant; the literal's inferred type needs a cast.
        Communications.transmit(Pairing.sign(msg) as Dictionary<Communications.TransmitKeyType, Communications.TransmitType>,
            null, new SendListener(what));
    }

    function onSendError(what as String) as Void {
        cancelWait();
        _listening = false;
        Pairing.cancel();  // a pairing request that didn't go out: START tries again
        show("Not sent", what + " didn't reach the phone. Is the phone app running?");
    }

    // ---- waiting for the phone ------------------------------------------

    private function startWait() as Void {
        cancelWait();
        var timer = new Timer.Timer();
        // Speaking + a cold local model (~40 s to load) can take a while.
        timer.start(method(:onWaitTimeout), 90000, false);
        _waitTimer = timer;
    }

    private function cancelWait() as Void {
        var timer = _waitTimer;
        if (timer != null) {
            timer.stop();
            _waitTimer = null;
        }
    }

    function onWaitTimeout() as Void {
        _waitTimer = null;
        _listening = false;
        if (Pairing.pendingCode() != null) {
            Pairing.cancel();
            show("Not paired", "The phone didn't answer. Open Settings > Watch > Pair a watch on it, then press START.");
            return;
        }
        show("No reply", "The phone didn't answer in time. Try again.");
    }

    // ---- incoming -------------------------------------------------------

    function onPhoneMessage(msg as Communications.PhoneAppMessage) as Void {
        var data = msg.data;
        if (!(data instanceof Dictionary)) {
            return;
        }
        var d = data as Dictionary<String, Object?>;
        var type = d["type"];
        var text = asString(d["text"]);

        // Pairing messages are the only unsigned ones, and each counts only in its moment.
        if ("paired".equals(type)) {
            if (Pairing.complete(asString(d["code"]), asString(d["key"]))) {
                cancelWait();
                showHome();
                toast("Paired");
                lightUp();
            }
            return;
        }
        if ("pairError".equals(type)) {
            if (Pairing.pendingCode() != null) {
                Pairing.cancel();
                cancelWait();
                show("Not paired", text);
                buzz(150);
            }
            return;
        }
        if ("unpaired".equals(type)) {
            // Saying so is all it does: the key stays until pairing again replaces it.
            cancelWait();
            _listening = false;
            clearReply();
            show("Not paired", "This phone doesn't know this watch. Hold UP > Pair with phone.");
            buzz(150);
            return;
        }
        if (!Pairing.verify(d)) {
            return;  // not from the paired phone, or a message it already had
        }

        // Toasts (e.g. "Saved to Notes") aren't part of a request.
        if ("toast".equals(type)) {
            toast(text);
            return;
        }
        if (_ignoreUntilNextRequest) {
            return;
        }

        if ("state".equals(type)) {
            // Progress from the phone; keep waiting for the reply.
            var state = asString(d["state"]);
            startWait();
            if ("listening".equals(state)) {
                _listening = true;
                show("Listening", "Speak now.\nSTART to finish, BACK to cancel.");
                buzz(40);
                lightUp();
            } else if ("heard".equals(state)) {
                _listening = false;
                _question = shorten(text, 22);
                show("Thinking", "\"" + text + "\"");
            } else {
                show(_title, text);
            }
            return;
        }

        cancelWait();
        _listening = false;
        if ("reply".equals(type) && d["confirm"] != null) {
            // "Note saved" / "Reminder set": a toast, then back to the home
            // screen (still recorded in History).
            var confirmTitle = asString(d["title"]);
            History.add(confirmTitle, text);
            clearReply();
            showHome();
            toast(confirmTitle);
            lightUp();
        } else if ("reply".equals(type)) {
            _replyId = asString(d["id"]);
            _part = asNumber(d["part"], 1);
            _parts = asNumber(d["parts"], 1);
            var phoneTitle = d["title"];
            if (phoneTitle != null && _part == 1) {
                _question = shorten(phoneTitle.toString(), 22);
            }
            var title = (_parts > 1) ? (_question + " " + _part + "/" + _parts) : _question;
            show(title, text);
            if (_part == 1) {
                History.add(phoneTitle != null ? phoneTitle.toString() : _question, text);
            }
            buzz(150);
            lightUp();
        } else if ("pong".equals(type)) {
            var elapsed = System.getTimer() - _pingSentAt;
            show("Pong", text + "\n" + elapsed + " ms round trip");
            buzz(150);
        } else if ("error".equals(type)) {
            clearReply();
            show("Problem", text);
            buzz(150);
            lightUp();
        }
    }

    // Brief message over the current view (falls back to the main text).
    function toast(text as String) as Void {
        if (WatchUi has :showToast) {
            WatchUi.showToast(text, null);
        } else {
            show(_title, text);
        }
        buzz(60);
    }

    // Turn the backlight on so the user doesn't have to tap (taps are ignored).
    private function lightUp() as Void {
        if (Attention has :backlight) {
            try {
                Attention.backlight(true);
            } catch (e) {
                // Some devices throw if the backlight is requested too often.
            }
        }
    }

    private function buzz(ms as Number) as Void {
        if (Attention has :vibrate) {
            Attention.vibrate([new Attention.VibeProfile(50, ms)]);
        }
    }
}

class SendListener extends Communications.ConnectionListener {
    private var _what as String;

    function initialize(what as String) {
        ConnectionListener.initialize();
        _what = what;
    }

    function onComplete() as Void {
    }

    function onError() as Void {
        getAssistant().onSendError(_what);
    }
}

var gAssistant as Assistant? = null;

function getAssistant() as Assistant {
    return gAssistant as Assistant;
}

function asString(value as Object?) as String {
    return (value == null) ? "" : value.toString();
}

function asNumber(value as Object?, fallback as Number) as Number {
    if (value instanceof Number) {
        return value;
    }
    if (value instanceof Long) {
        return value.toNumber();
    }
    return fallback;
}

function shorten(text as String, max as Number) as String {
    if (text.length() <= max) {
        return text;
    }
    return (text.substring(0, max - 3) as String) + "...";
}

import Toybox.Application;
import Toybox.Cryptography;
import Toybox.Lang;
import Toybox.StringUtil;

// Pairing with the phone, and signing every message after that (docs/protocol.md, "Pairing").
// The same scheme as the phone's WatchSignature.cs: HMAC-SHA256 with the key from pairing over the
// fields in FIELDS order, each as "name=N:value\n" (N = the value's length in UTF-8 bytes), plus
// "seq", one more than the sender's last message, so an old message can't be played again.
module Pairing {

    // Every field the protocol uses, in signing order (the same list as the phone's).
    const FIELDS = ["type", "id", "mode", "text", "part", "parts", "title", "confirm", "state", "code", "key", "seq"];

    const KEY = "pairKey";    // the key, as 64 hex digits
    const OUT_SEQ = "pairOut"; // the last seq this watch sent
    const IN_SEQ = "pairIn";   // the last seq it accepted from the phone

    // The code on screen while pairing (null otherwise).
    var _pendingCode as String? = null;

    function isPaired() as Boolean {
        return Application.Storage.getValue(KEY) instanceof String;
    }

    // A new six-digit code to show and send; the phone shows the same one for the user to compare.
    function start() as String {
        var b = Cryptography.randomBytes(3);
        var n = ((b[0] << 16) | (b[1] << 8) | b[2]) % 1000000;
        var code = n.format("%06d");
        _pendingCode = code;
        return code;
    }

    function pendingCode() as String? {
        return _pendingCode;
    }

    function cancel() as Void {
        _pendingCode = null;
    }

    // The phone's "paired" message: keeps its key, but only for the code on screen right now.
    function complete(code as String, keyHex as String) as Boolean {
        var pending = _pendingCode;
        if (pending == null || !pending.equals(code) || keyHex.length() != 64) {
            return false;
        }
        Application.Storage.setValue(KEY, keyHex.toLower());
        Application.Storage.setValue(OUT_SEQ, 0);
        Application.Storage.setValue(IN_SEQ, 0);
        _pendingCode = null;
        return true;
    }

    // Adds "seq" and "mac" to an outgoing message (unchanged when not paired: the phone will say so).
    function sign(msg as Dictionary<String, String or Number>) as Dictionary<String, String or Number> {
        var key = keyBytes();
        if (key == null) {
            return msg;
        }
        var seq = stored(OUT_SEQ) + 1;
        Application.Storage.setValue(OUT_SEQ, seq);
        msg["seq"] = seq;
        msg["mac"] = mac(key, msg as Dictionary<String, Object?>);
        return msg;
    }

    // True for a message from the paired phone that this watch hasn't had yet.
    function verify(d as Dictionary<String, Object?>) as Boolean {
        var key = keyBytes();
        var given = d["mac"];
        var seq = d["seq"];
        if (key == null || !(given instanceof String) || seq == null) {
            return false;
        }
        // Nothing unsigned may ride along.
        var names = d.keys();
        for (var i = 0; i < names.size(); i++) {
            var name = names[i];
            if (!(name instanceof String) || (!"mac".equals(name) && !isField(name as String))) {
                return false;
            }
        }
        var number = asNumber(seq, -1);
        if (number <= stored(IN_SEQ) || !mac(key, d).equals((given as String).toLower())) {
            return false;
        }
        Application.Storage.setValue(IN_SEQ, number);
        return true;
    }

    // ---- helpers ------------------------------------------------------------

    function mac(key as ByteArray, d as Dictionary<String, Object?>) as String {
        var hmac = new Cryptography.HashBasedMessageAuthenticationCode({
            :algorithm => Cryptography.HASH_SHA256,
            :key => key
        });
        for (var i = 0; i < FIELDS.size(); i++) {
            var name = FIELDS[i] as String;
            var value = d[name];
            if (value == null) {
                continue;
            }
            var bytes = utf8(value.toString());
            hmac.update(utf8(name + "=" + bytes.size() + ":"));
            if (bytes.size() > 0) {
                hmac.update(bytes);
            }
            hmac.update(utf8("\n"));
        }
        var hex = StringUtil.convertEncodedString(hmac.digest(), {
            :fromRepresentation => StringUtil.REPRESENTATION_BYTE_ARRAY,
            :toRepresentation => StringUtil.REPRESENTATION_STRING_HEX
        }) as String;
        return hex.toLower();
    }

    function keyBytes() as ByteArray? {
        var hex = Application.Storage.getValue(KEY);
        if (!(hex instanceof String)) {
            return null;
        }
        return StringUtil.convertEncodedString(hex, {
            :fromRepresentation => StringUtil.REPRESENTATION_STRING_HEX,
            :toRepresentation => StringUtil.REPRESENTATION_BYTE_ARRAY
        }) as ByteArray;
    }

    function utf8(text as String) as ByteArray {
        var chars = text.toUtf8Array();
        var bytes = new [chars.size()]b;
        for (var i = 0; i < chars.size(); i++) {
            bytes[i] = chars[i];
        }
        return bytes;
    }

    function isField(name as String) as Boolean {
        for (var i = 0; i < FIELDS.size(); i++) {
            if (name.equals(FIELDS[i])) {
                return true;
            }
        }
        return false;
    }

    function stored(key as String) as Number {
        var value = Application.Storage.getValue(key);
        return (value instanceof Number) ? value : 0;
    }
}

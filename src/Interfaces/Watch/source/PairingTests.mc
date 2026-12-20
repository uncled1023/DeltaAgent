import Toybox.Lang;
import Toybox.StringUtil;
import Toybox.Test;

// Unit tests for the message signing (only in test builds: ./build.ps1 -Test). The vectors are the
// same as the phone's WatchSignatureTests.SharedVectorsWithTheWatch, so both sides sign alike.

(:test)
function pairingMacMatchesThePhone(logger as Test.Logger) as Boolean {
    var key = StringUtil.convertEncodedString("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", {
        :fromRepresentation => StringUtil.REPRESENTATION_STRING_HEX,
        :toRepresentation => StringUtil.REPRESENTATION_BYTE_ARRAY
    }) as ByteArray;
    var ping = Pairing.mac(key, { "type" => "ping", "id" => 3, "seq" => 1 } as Dictionary<String, Object?>);
    logger.debug("ping: " + ping);
    var reply = Pairing.mac(key, { "type" => "reply", "text" => "Café ☕ 22°", "title" => "", "seq" => 9 } as Dictionary<String, Object?>);
    logger.debug("reply: " + reply);
    return ping.equals("6475935777ee8155ce0df0ee55b1fa39bd03ee0add973203adcd75b0535ede9c")
        && reply.equals("2a78d7d56f2af32b417bb1f5aea814786c2850b9b7e60e0ad04213fda925b925");
}

using Delta.Phone.WatchLink;
using Xunit;

namespace Delta.Phone.Tests;

/// <summary>Signing the phone ↔ watch messages (the watch's Pairing.mc computes the same MAC).</summary>
public sealed class WatchSignatureTests
{
    private static readonly byte[] Key = Convert.FromHexString(new string('a', 64));

    [Fact]
    public void SignedMessageVerifiesWithItsSeq()
    {
        var signed = WatchSignature.Sign(Key, new Dictionary<string, object?> { ["type"] = "listen", ["mode"] = "ask" }, 7);
        Assert.Equal(7L, WatchSignature.Verify(Key, signed));
    }

    [Fact]
    public void KnownVector()
    {
        // The same message and key in the watch's simulator gives this MAC (keeps both sides in step).
        // HMAC-SHA256(key = 32 × 0xAA, "type=4:ping\nid=1:3\nseq=1:1\n").
        var mac = WatchSignature.Mac(Key, new Dictionary<string, object?> { ["seq"] = 1, ["id"] = 3, ["type"] = "ping" });
        using var hmac = new System.Security.Cryptography.HMACSHA256(Key);
        var expected = Convert.ToHexStringLower(hmac.ComputeHash("type=4:ping\nid=1:3\nseq=1:1\n"u8.ToArray()));
        Assert.Equal(expected, mac);
    }

    /// <summary>The same vectors are checked on the watch (watch/source/PairingTests.mc).</summary>
    [Fact]
    public void SharedVectorsWithTheWatch()
    {
        Assert.Equal("6475935777ee8155ce0df0ee55b1fa39bd03ee0add973203adcd75b0535ede9c",
            WatchSignature.Mac(Key, new Dictionary<string, object?> { ["type"] = "ping", ["id"] = 3, ["seq"] = 1 }));
        Assert.Equal("2a78d7d56f2af32b417bb1f5aea814786c2850b9b7e60e0ad04213fda925b925",
            WatchSignature.Mac(Key, new Dictionary<string, object?> { ["type"] = "reply", ["text"] = "Café ☕ 22°", ["title"] = "", ["seq"] = 9 }));
    }

    [Fact]
    public void ChangedFieldWrongKeyOrExtraFieldFails()
    {
        var signed = WatchSignature.Sign(Key, new Dictionary<string, object?> { ["type"] = "ask", ["text"] = "Which lights are on?" }, 1);

        var changed = new Dictionary<string, object?>(signed) { ["text"] = "Unlock the front door" };
        Assert.Null(WatchSignature.Verify(Key, changed));

        Assert.Null(WatchSignature.Verify(Convert.FromHexString(new string('b', 64)), signed));

        var extra = new Dictionary<string, object?>(signed) { ["entity"] = "lock.front" };
        Assert.Null(WatchSignature.Verify(Key, extra));

        var noMac = new Dictionary<string, object?>(signed);
        noMac.Remove(WatchSignature.MacField);
        Assert.Null(WatchSignature.Verify(Key, noMac));
    }

    [Fact]
    public void TextCannotBeShiftedIntoTheNextField()
    {
        var signed = WatchSignature.Sign(Key, new Dictionary<string, object?> { ["type"] = "reply", ["text"] = "a\ntitle=1:b" }, 3);
        var shifted = new Dictionary<string, object?>(signed) { ["text"] = "a", ["title"] = "b" };
        Assert.Null(WatchSignature.Verify(Key, shifted));
    }

    [Fact]
    public void NumbersMatchWhateverIntegerTypeTheSdkHandsOver()
    {
        var signed = WatchSignature.Sign(Key, new Dictionary<string, object?> { ["type"] = "more", ["id"] = "r7", ["part"] = 2 }, 4);
        var fromJava = new Dictionary<string, object?>(signed) { ["part"] = 2L, ["seq"] = 4L };  // Long instead of Integer
        Assert.Equal(4L, WatchSignature.Verify(Key, fromJava));
    }

    [Fact]
    public void UnicodeLengthsAreUtf8Bytes()
    {
        var signed = WatchSignature.Sign(Key, new Dictionary<string, object?> { ["type"] = "reply", ["text"] = "Café ☕ 22°" }, 9);
        Assert.Equal(9L, WatchSignature.Verify(Key, signed));
    }
}

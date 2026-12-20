using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Delta.Phone.WatchLink;

/// <summary>
/// Signs and checks messages between the phone and a paired watch (docs/protocol.md, "Pairing").
/// Each side holds the watch's 32-byte key from pairing. A message carries "seq" (one more than the
/// last one the sender sent, so an old message can't be replayed) and "mac": HMAC-SHA256 over its
/// fields in the fixed order of <see cref="Fields"/>, each as <c>name=N:value\n</c> where N is the
/// value's length in UTF-8 bytes (so text can't be shifted from one field into the next). Values are
/// strings and integers; null values are left out. A message with a field outside the list fails, so
/// nothing unsigned rides along. The watch app (watch/source/Pairing.mc) does exactly the same.
/// </summary>
public static class WatchSignature
{
    public const string MacField = "mac";
    public const string SeqField = "seq";

    /// <summary>Every field the protocol uses, in signing order. Add new fields at the end, on both sides.</summary>
    public static readonly string[] Fields =
        ["type", "id", "mode", "text", "part", "parts", "title", "confirm", "state", "code", "key", SeqField];

    /// <summary>The message with "seq" and "mac" added (nulls dropped).</summary>
    public static Dictionary<string, object?> Sign(byte[] key, IReadOnlyDictionary<string, object?> message, long seq)
    {
        var signed = message.Where(kv => kv.Value is not null && kv.Key != MacField).ToDictionary(kv => kv.Key, kv => kv.Value);
        signed[SeqField] = seq;
        signed[MacField] = Mac(key, signed) ?? throw new ArgumentException("The message has a field the protocol doesn't know.", nameof(message));
        return signed;
    }

    /// <summary>The message's seq when its MAC is right, else null (wrong key, changed, unknown field, no seq).</summary>
    public static long? Verify(byte[] key, IReadOnlyDictionary<string, object?> message)
    {
        if (!message.TryGetValue(MacField, out var mac) || mac is not string macText || !message.TryGetValue(SeqField, out var seqValue)
            || !long.TryParse(Text(seqValue), NumberStyles.None, CultureInfo.InvariantCulture, out var seq)
            || Mac(key, message) is not { } expected)
        {
            return null;
        }
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(macText.ToLowerInvariant()))
            ? seq : null;
    }

    /// <summary>Lowercase hex HMAC over the signed fields, or null if the message has a field outside <see cref="Fields"/>.</summary>
    public static string? Mac(byte[] key, IReadOnlyDictionary<string, object?> message)
    {
        if (message.Keys.Any(k => k != MacField && !Fields.Contains(k)))
        {
            return null;
        }
        using var hmac = new HMACSHA256(key);
        using var stream = new MemoryStream();
        foreach (var field in Fields)
        {
            if (message.TryGetValue(field, out var value) && value is not null)
            {
                var bytes = Encoding.UTF8.GetBytes(Text(value));
                stream.Write(Encoding.UTF8.GetBytes($"{field}={bytes.Length}:"));
                stream.Write(bytes);
                stream.WriteByte((byte)'\n');
            }
        }
        return Convert.ToHexStringLower(hmac.ComputeHash(stream.ToArray()));
    }

    /// <summary>A new random key for a watch, as the hex the watch stores.</summary>
    public static string NewKey() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    private static string Text(object? value) => value switch
    {
        string s => s,
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value?.ToString() ?? "",
    };
}

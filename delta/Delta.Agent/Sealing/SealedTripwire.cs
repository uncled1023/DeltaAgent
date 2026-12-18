using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Delta.Sealing;

/// <summary>
/// Remembers fingerprints of sealed text a device decrypted, and finds it again in an outgoing model request, so the request
/// can be refused. Linked into the phone app, where decrypted text and a personal model (Claude, called directly) are on the
/// same device. Fingerprints are hashes of every run of four words, so a sealed sentence is found however it's quoted,
/// escaped or reformatted around it. A sealed text of one to three words is matched whole when it's at least 12 letters
/// long; shorter ones ("Standup") would match ordinary words and aren't checked.
/// </summary>
public sealed class SealedTripwire
{
    public const int Window = 4;
    private const int ShortMinChars = 12;

    private readonly HashSet<ulong> _windows = [];
    private readonly HashSet<(int Words, ulong Hash)> _shorts = [];
    private readonly HashSet<int> _shortLengths = [];
    private readonly Lock _gate = new();

    /// <summary>Remembers a sealed text (each field of a decrypted item: title, body...).</summary>
    public void Remember(string text)
    {
        var words = Words(text);
        lock (_gate)
        {
            if (words.Count >= Window)
            {
                for (var i = 0; i + Window <= words.Count; i++)
                {
                    _windows.Add(Hash(words, i, Window));
                }
            }
            else if (words.Count > 0 && words.Sum(w => w.Length) >= ShortMinChars)
            {
                _shorts.Add((words.Count, Hash(words, 0, words.Count)));
                _shortLengths.Add(words.Count);
            }
        }
    }

    /// <summary>Remembers every string in a decrypted item's JSON.</summary>
    public void RememberJson(JsonElement item)
    {
        foreach (var text in Strings(item))
        {
            Remember(text);
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _windows.Count + _shorts.Count;
            }
        }
    }

    /// <summary>
    /// True when the request (a model API body, JSON or plain text) contains remembered sealed text. Each JSON string is
    /// checked on its own, unescaped.
    /// </summary>
    public bool Trips(string body)
    {
        IEnumerable<string> texts;
        try
        {
            using var doc = JsonDocument.Parse(body);
            texts = Strings(doc.RootElement).ToList();
        }
        catch (JsonException)
        {
            texts = [body];
        }
        lock (_gate)
        {
            if (_windows.Count == 0 && _shorts.Count == 0)
            {
                return false;
            }
            foreach (var text in texts)
            {
                var words = Words(text);
                for (var i = 0; i + Window <= words.Count; i++)
                {
                    if (_windows.Contains(Hash(words, i, Window)))
                    {
                        return true;
                    }
                }
                foreach (var n in _shortLengths)
                {
                    for (var i = 0; i + n <= words.Count; i++)
                    {
                        if (_shorts.Contains((n, Hash(words, i, n))))
                        {
                            return true;
                        }
                    }
                }
            }
        }
        return false;
    }

    public void Clear()
    {
        lock (_gate)
        {
            _windows.Clear();
            _shorts.Clear();
            _shortLengths.Clear();
        }
    }

    private static IEnumerable<string> Strings(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.String:
                yield return e.GetString() ?? "";
                break;
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject())
                {
                    foreach (var s in Strings(p.Value))
                    {
                        yield return s;
                    }
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in e.EnumerateArray())
                {
                    foreach (var s in Strings(item))
                    {
                        yield return s;
                    }
                }
                break;
        }
    }

    /// <summary>Lower-cased runs of letters and digits.</summary>
    private static List<string> Words(string text)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        foreach (var c in text.Normalize(NormalizationForm.FormKC))
        {
            if (char.IsLetterOrDigit(c))
            {
                current.Append(char.ToLowerInvariant(c));
            }
            else if (current.Length > 0)
            {
                words.Add(current.ToString());
                current.Clear();
            }
        }
        if (current.Length > 0)
        {
            words.Add(current.ToString());
        }
        return words;
    }

    private static ulong Hash(List<string> words, int start, int count) =>
        BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u0001', words.GetRange(start, count)))));
}

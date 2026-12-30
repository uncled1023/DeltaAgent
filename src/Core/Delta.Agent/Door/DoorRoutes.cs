using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Delta.Door;

/// <summary>
/// What the door remembers for a few minutes: whose pairing code or sign-in state each one is, because neither says so
/// itself. Kept as hashes and in memory only: after a restart, a new code is made.
/// </summary>
public sealed class DoorRoutes(TimeProvider time)
{
    /// <summary>Wrong codes, from anywhere, before every code the door knows is forgotten (as each Delta does with its own).</summary>
    private const int MaxWrong = 10;
    private const int Most = 500;
    private static readonly TimeSpan StateLasts = TimeSpan.FromMinutes(15);

    private readonly ConcurrentDictionary<string, (string Person, DateTimeOffset Until)> _codes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string Person, DateTimeOffset Until)> _states = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private int _wrong;

    /// <summary>
    /// A code that person's Delta just made. False when somebody else has the same one now: it must not be given out, or a
    /// device could pair with the wrong person.
    /// </summary>
    public bool AddCode(string code, string person) => Add(_codes, Digits(code), person, Agent.Devices.CodeLifetime);

    /// <summary>A sign-in somewhere else (Google, Monarch) that person started: the browser comes back with only this state.</summary>
    public bool AddState(string state, string person) => Add(_states, state, person, StateLasts);

    public string? CodeOf(string? code) => Find(_codes, Digits(code ?? ""));
    public string? StateOf(string? state) => Find(_states, state ?? "");

    /// <summary>How pairing went: enough wrong codes in a row forget them all, so guessing doesn't pay.</summary>
    public void Paired(string? code, bool ok)
    {
        lock (_gate)
        {
            if (ok)
            {
                _wrong = 0;
                _codes.TryRemove(Hash(Digits(code ?? "")), out _);
            }
            else if (++_wrong >= MaxWrong)
            {
                _wrong = 0;
                _codes.Clear();
            }
        }
    }

    private bool Add(ConcurrentDictionary<string, (string Person, DateTimeOffset Until)> known, string what, string person, TimeSpan lasts)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            foreach (var old in known.Where(k => k.Value.Until <= now).Select(k => k.Key).ToList())
            {
                known.TryRemove(old, out _);
            }
            var key = Hash(what);
            if (known.TryGetValue(key, out var has) ? has.Person != person : known.Count >= Most)
            {
                return false;
            }
            known[key] = (person, now + lasts);
            return true;
        }
    }

    private string? Find(ConcurrentDictionary<string, (string Person, DateTimeOffset Until)> known, string what) =>
        known.TryGetValue(Hash(what), out var found) && found.Until > time.GetUtcNow() ? found.Person : null;

    private static string Digits(string code) => new([.. code.Where(char.IsAsciiDigit)]);
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

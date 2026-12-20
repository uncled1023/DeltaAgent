using Delta.Agent;

namespace Delta.Workspaces.Spoke;

/// <summary>
/// The proper nouns this workspace's own data holds (docs/workspaces.md, "Strict cleaning"): its contacts' names, nicknames and
/// organizations, the names and mail domains of the people who wrote to it, the people its loops and notes are about. The gate
/// holds any of them however it's written (<see cref="WorkspaceGate.Check"/>), since the cleaner writes in lowercase and
/// "acme corp" has no capital to give it away. Read again at most every few minutes.
/// </summary>
public sealed class WorkspaceNames(DeltaOptions options, Contacts? contacts)
{
    /// <summary>How long a list read is used before it's read again.</summary>
    public static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(5);

    private readonly object _gate = new();
    private (DateTimeOffset At, IReadOnlySet<string> Words)? _cached;

    /// <summary>The words of every name it knows (<see cref="WorkspaceGate.KnownWords"/>), from a list read at most <see cref="FreshFor"/> ago.</summary>
    public IReadOnlySet<string> Words()
    {
        lock (_gate)
        {
            if (_cached is { } c && DateTimeOffset.UtcNow - c.At < FreshFor)
            {
                return c.Words;
            }
            var words = WorkspaceGate.KnownWords(Names());
            _cached = (DateTimeOffset.UtcNow, words);
            return words;
        }
    }

    /// <summary>The names, as its data has them (a mail domain as its name: "northwind" of northwind.com).</summary>
    public IEnumerable<string> Names()
    {
        var names = new List<string>();
        foreach (var card in contacts?.AllCards() ?? [])
        {
            names.Add(card.Name);
            names.AddRange(card.Nicknames);
            if (card.Organization is { } org)
            {
                names.Add(org);
            }
            names.AddRange(card.Emails.Select(Domain).OfType<string>());
        }
        if (options.Engine)
        {
            using var engine = Delta.Agent.Data.EngineDb.Open(options);
            void Add(string? name, string? address)
            {
                if (name is { Length: > 0 } && !name.Contains('@'))
                {
                    names.Add(name);
                }
                if (Domain(address) is { } domain)
                {
                    names.Add(domain);
                }
            }
            // Who wrote (not bulk mail: that's companies), and who its loops are about.
            foreach (var e in engine.Emails.Where(e => !e.Bulk).Select(e => new { e.FromName, e.FromAddress }).Distinct().ToList())
            {
                Add(e.FromName, e.FromAddress);
            }
            foreach (var l in engine.Loops.Select(l => new { l.Person, l.Address }).Distinct().ToList())
            {
                Add(l.Person, l.Address);
            }
            // Who notes are about.
            foreach (var person in engine.PersonNotes.Select(n => n.Person).Distinct().ToList())
            {
                Add(person, null);
            }
        }
        return names;
    }

    /// <summary>
    /// The name a mail address's domain gives (its organization's, usually): "northwind" of pat@mail.northwind.com; none for
    /// the big mail providers, whose name says nothing about who wrote.
    /// </summary>
    public static string? Domain(string? address)
    {
        if (address is null || address.LastIndexOf('@') is var at && at < 0)
        {
            return null;
        }
        var parts = address[(at + 1)..].Trim().TrimEnd('>').ToLowerInvariant().Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return null;
        }
        // The label before the public suffix (co.uk and the like take one more).
        var name = parts.Length >= 3 && parts[^2] is "co" or "com" or "org" or "net" or "ac" or "gov" or "edu" ? parts[^3] : parts[^2];
        return Providers.Contains(name) ? null : name;
    }

    private static readonly HashSet<string> Providers = new(StringComparer.OrdinalIgnoreCase)
    {
        "gmail", "googlemail", "google", "outlook", "hotmail", "live", "msn", "yahoo", "ymail", "icloud", "me", "mac", "aol", "proton",
        "protonmail", "pm", "gmx", "zoho", "fastmail", "hey", "comcast", "verizon", "att", "sbcglobal", "mail", "email",
    };
}

using System.ComponentModel.DataAnnotations;

namespace Delta.Agent;

/// <summary>
/// What every fact row carries (docs/data.md): where it came from, when, whether the user confirmed it, and which of its fields
/// they set themselves. Learning never overwrites a field the user set.
/// </summary>
public abstract class Fact
{
    /// <summary>Where it came from, in words: "setup", "you", "a USPS pickup notice of Dec 3".</summary>
    public string Source { get; set; } = "";

    /// <summary>When it was learned (or last changed).</summary>
    public DateTimeOffset Learned { get; set; }

    /// <summary>Whether the user said it's right (or said it themselves).</summary>
    public bool Confirmed { get; set; }

    /// <summary>The fields the user set by hand, by name: learning leaves these alone.</summary>
    public List<string> YourFields { get; set; } = [];
}

/// <summary>Who the user is: one row. Its addresses are rows of their own (<see cref="StoredAddress"/>), by role.</summary>
[Logged("you", "Who you are", nameof(FullName), Quiet = [nameof(Learned)], Erasable = false)]
public sealed class StoredYou : Fact
{
    public const int Only = 1;

    [Key]
    public int Id { get; set; } = Only;

    public string Name { get; set; } = "";

    public string FullName { get; set; } = "";

    public List<string> Nicknames { get; set; } = [];

    /// <summary>IANA; none: the machine's.</summary>
    public string TimeZone { get; set; } = "";

    public long? HomeId { get; set; }

    public long? MailingId { get; set; }

    public long? ShippingId { get; set; }
}

/// <summary>A postal address Delta knows: one row however many roles (home, mailing, shipping) point to it.</summary>
[Logged("address", "Address", "Address_Street", Quiet = [nameof(Learned)], Erasable = false)]
public sealed class StoredAddress : Fact
{
    [Key]
    public long Id { get; set; }

    public required PostalAddress Address { get; set; }

    /// <summary>For a box: the post office it's at.</summary>
    public long? PostOfficeId { get; set; }

    /// <summary>For a box: whether UPS and FedEx deliver to it; null, not known.</summary>
    public bool? CarriersDeliver { get; set; }
}

/// <summary>A post office: its name and, when known, its address (an address row).</summary>
[Logged("postOffice", "Post office", nameof(Name), Quiet = [nameof(Learned)], Erasable = false)]
public sealed class StoredPostOffice : Fact
{
    [Key]
    public long Id { get; set; }

    public string Name { get; set; } = "";

    public long? AddressId { get; set; }
}

/// <summary>An email address Delta knows to be the user's (besides the mailboxes it reads).</summary>
[Logged("yourEmail", "Your email address", nameof(Address), Quiet = [nameof(Learned)])]
public sealed class YourEmail : Fact
{
    [Key]
    public string Address { get; set; } = "";
}

using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Delta.Agent;

/// <summary>What kind of address it is.</summary>
[JsonConverter(typeof(CamelCaseEnum<AddressKind>))]
public enum AddressKind
{
    /// <summary>A street address ("1200 Main St").</summary>
    Street,

    /// <summary>A PO box ("PO Box 118"): USPS only.</summary>
    PoBox,

    /// <summary>A PO box addressed at its post office's street ("410 Maple Dr #118"): what UPS and FedEx can deliver to.</summary>
    StreetAddressedBox,
}

/// <summary>A postal address, in its parts (a US one by default). One line of it: <see cref="ToString"/>.</summary>
public sealed partial record PostalAddress
{
    public AddressKind Kind { get; init; }

    /// <summary>The number and street ("410 Maple Dr"); none for a PO box.</summary>
    public string Street { get; init; } = "";

    /// <summary>What's after the street ("#118", "Apt 2").</summary>
    public string Unit { get; init; } = "";

    /// <summary>The box's number ("118"), for a PO box or a street-addressed one.</summary>
    public string Box { get; init; } = "";

    public string City { get; init; } = "";

    /// <summary>Its two letters ("CO").</summary>
    public string State { get; init; } = "";

    public string Zip { get; init; } = "";

    public string Country { get; init; } = "US";

    /// <summary>One line: "PO Box 118, Ridgeview, CO 80000", "410 Maple Dr #118, Ridgeview, CO 80000".</summary>
    public override string ToString()
    {
        var first = Kind == AddressKind.PoBox ? $"PO Box {Box}" : string.Join(" ", new[] { Street, Unit }.Where(p => p.Length > 0));
        var place = string.Join(" ", new[] { State, Zip }.Where(p => p.Length > 0));
        return string.Join(", ", new[] { first, City, place, Country is "US" or "" ? "" : Country }.Where(p => p.Length > 0));
    }

    /// <summary>
    /// An address as people write it on one line ("PO Box 118, Ridgeview, CO 80000", "1200 Main St Apt 2, Ridgeview"): its
    /// parts, as far as they can be told apart. Null for nothing. A box number after a street ("#118") makes it a
    /// street-addressed box only once it's known to be the user's box (<see cref="AsBox"/>).
    /// </summary>
    public static PostalAddress? Parse(string? text)
    {
        var parts = (text ?? "").Split([',', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count == 0)
        {
            return null;
        }
        var country = "US";
        if (parts.Count > 1 && CountryUs().IsMatch(parts[^1]))
        {
            parts.RemoveAt(parts.Count - 1);
        }
        string city = "", state = "", zip = "";
        if (parts.Count > 1)
        {
            var last = parts[^1];
            if (CityStateZip().Match(last) is { Success: true } csz)
            {
                (city, state, zip) = (csz.Groups["city"].Value.Trim(), csz.Groups["state"].Value.ToUpperInvariant(), csz.Groups["zip"].Value);
                parts.RemoveAt(parts.Count - 1);
                if (city.Length == 0 && parts.Count > 1)
                {
                    city = parts[^1];
                    parts.RemoveAt(parts.Count - 1);
                }
            }
            else if (parts.Count > 1)
            {
                city = last;
                parts.RemoveAt(parts.Count - 1);
            }
        }
        var first = string.Join(" ", parts);
        if (PoBoxLine().Match(first) is { Success: true } box)
        {
            return new PostalAddress { Kind = AddressKind.PoBox, Box = box.Groups["box"].Value, City = city, State = state, Zip = zip, Country = country };
        }
        var street = first;
        var unit = "";
        if (UnitAtEnd().Match(first) is { Success: true } u)
        {
            (street, unit) = (u.Groups["street"].Value.Trim(), Regex.Replace(u.Groups["unit"].Value.Trim(), @"#\s+", "#"));
        }
        return new PostalAddress
        {
            Kind = AddressKind.Street, Street = street, Unit = unit, Box = unit.StartsWith('#') ? unit[1..] : "", City = city, State = state, Zip = zip,
            Country = country,
        };
    }

    /// <summary>
    /// As the user's box, street-addressed, when that's what it is: a street address with a number after it ("#118") that is
    /// the number of their PO box (<paramref name="box"/>) in the same town, or that is at their post office's street. Anything
    /// else is as it was.
    /// </summary>
    public PostalAddress AsBox(PostalAddress? box, PostalAddress? postOffice)
    {
        if (Kind != AddressKind.Street || Box.Length == 0)
        {
            return this;
        }
        var sameBox = box is { Kind: AddressKind.PoBox } b && b.Box.TrimStart('0') == Box.TrimStart('0')
            && (b.City.Length == 0 || City.Length == 0 || string.Equals(b.City, City, StringComparison.OrdinalIgnoreCase));
        var atOffice = postOffice is { Street.Length: > 0 } po && SameStreet(Street, po.Street);
        return sameBox || atOffice ? this with { Kind = AddressKind.StreetAddressedBox } : this;
    }

    /// <summary>
    /// The same place, however much of it each says: the same kind, the same box number (or the same street and what's after
    /// it), and no part they both give that differs. An order's "410 Maple Dr #118, Ridgeview" is the kept
    /// "410 Maple Dr #118, Ridgeview, CO 80000".
    /// </summary>
    public bool SamePlace(PostalAddress? other)
    {
        if (other is null || other.Kind != Kind)
        {
            return false;
        }
        static bool Fits(string a, string b) => a.Length == 0 || b.Length == 0 || string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        static string Zip5(string zip) => zip.Length >= 5 ? zip[..5] : zip;
        static string Unit(string unit) => Regex.Replace(unit.ToLowerInvariant(), @"[^a-z0-9]", "").TrimStart('0');
        var same = Kind == AddressKind.PoBox
            ? Box.TrimStart('0') == other.Box.TrimStart('0')
            : SameStreet(Street, other.Street) && (Kind == AddressKind.StreetAddressedBox ? Box.TrimStart('0') == other.Box.TrimStart('0') : Unit(this.Unit) == Unit(other.Unit));
        return same && Fits(City, other.City) && Fits(State, other.State) && Fits(Zip5(Zip), Zip5(other.Zip));
    }

    /// <summary>How much of it is given (for keeping the fullest of several forms of one place).</summary>
    public int Parts => new[] { Street, Unit, Box, City, State, Zip }.Count(p => p.Length > 0);

    /// <summary>The same number and street, however it's abbreviated ("410 Maple Dr", "410 maple drive").</summary>
    public static bool SameStreet(string a, string b)
    {
        static string Norm(string s) => string.Join(" ", Regex.Split(s.ToLowerInvariant(), @"[^a-z0-9]+").Where(w => w.Length > 0)
            .Select(w => Abbreviations.GetValueOrDefault(w, w)));
        return Norm(a) == Norm(b) && a.Length > 0;
    }

    private static readonly Dictionary<string, string> Abbreviations = new()
    {
        ["street"] = "st", ["drive"] = "dr", ["avenue"] = "ave", ["road"] = "rd", ["boulevard"] = "blvd", ["lane"] = "ln", ["court"] = "ct",
        ["place"] = "pl", ["highway"] = "hwy", ["north"] = "n", ["south"] = "s", ["east"] = "e", ["west"] = "w", ["way"] = "wy",
    };

    [GeneratedRegex(@"^(USA?|U\.S\.A?\.?|United States( of America)?)$", RegexOptions.IgnoreCase)]
    private static partial Regex CountryUs();

    [GeneratedRegex(@"^(?<city>[A-Za-z][A-Za-z .'-]*?)?\s*(?<state>[A-Za-z]{2})\s+(?<zip>\d{5}(-\d{4})?)$")]
    private static partial Regex CityStateZip();

    [GeneratedRegex(@"^(P\.?\s*O\.?\s*Box|Post\s+Office\s+Box|Box)\s*#?\s*(?<box>[A-Za-z0-9-]+)$|^(?<box>\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex PoBoxLine();

    [GeneratedRegex(@"^(?<street>.*?\S)\s+(?<unit>#\s*[A-Za-z0-9-]+|(Apt|Apartment|Unit|Ste|Suite|Spc|Space|Rm|Room)\.?\s*#?\s*[A-Za-z0-9-]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex UnitAtEnd();
}

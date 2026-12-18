using System.Text.RegularExpressions;

namespace Delta.Agent;

/// <summary>
/// Splits what someone typed or said into the thing and how much of it: "2 lbs ground beef" → ("Ground beef", "2 lbs"),
/// "milk x2" → ("Milk", "2"), "eggs (a dozen)" → ("Eggs", "a dozen"), "a gallon of milk" → ("Milk", "a gallon"). Plain words
/// stay whole: "Cheese and crackers" has no quantity. Deterministic, so the app, chat and items moved from Home Assistant all
/// read the same way.
/// </summary>
public static partial class ShoppingText
{
    private const string Units =
        "lbs?|pounds?|oz|ounces?|kg|kilos?|g|grams?|gallons?|gal|half[- ]gallons?|quarts?|qt|pints?|liters?|litres?|l|ml|" +
        "cans?|boxes|box|bags?|bottles?|packs?|packages?|pkgs?|jars?|dozen|bunch(?:es)?|heads?|loaves|loaf|cartons?|rolls?|" +
        "cups?|sticks?|bars?|tubs?|cases?|blocks?|pieces?|pcs|ct|count";

    public static (string Name, string Quantity) Parse(string text)
    {
        var t = Regex.Replace(text.Trim(), @"\s+", " ").TrimEnd('.', ',', ';');
        if (t.Length == 0)
        {
            return ("", "");
        }
        if (Trailing().Match(t) is { Success: true } trailing)
        {
            return (Name(trailing.Groups["name"].Value), trailing.Groups["qty"].Value.Trim());
        }
        if (Parenthesized().Match(t) is { Success: true } paren)
        {
            return (Name(paren.Groups["name"].Value), paren.Groups["qty"].Value.Trim());
        }
        if (WithUnit().Match(t) is { Success: true } unit)
        {
            return (Name(unit.Groups["name"].Value), $"{unit.Groups["qty"].Value.Trim()} {unit.Groups["unit"].Value.Trim()}");
        }
        if (Count().Match(t) is { Success: true } count)
        {
            return (Name(count.Groups["name"].Value), count.Groups["qty"].Value.Trim());
        }
        return (Name(t), "");
    }

    /// <summary>"ground beef (2 lbs)": how the item reads in a sentence (nudges, chat, briefs).</summary>
    public static string Display(string name, string quantity) => quantity.Length > 0 ? $"{name} ({quantity})" : name;

    private static string Name(string s)
    {
        var name = s.Trim().TrimEnd('.', ',', ';').Trim();
        return name.Length > 0 ? char.ToUpperInvariant(name[0]) + name[1..] : name;
    }

    private const string Numbers = @"\d+(?:[.,/]\d+)?|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|a couple(?: of)?|a few";

    // A number (or "a", "half a") and a unit: "2 lbs ground beef", "1.5 kg flour", "a gallon of milk", "half a dozen eggs".
    [GeneratedRegex(@"^(?<qty>" + Numbers + @"|half an?|half|an?|one)\s*(?<unit>" + Units + @")\b\.?\s+(?:of\s+)?(?<name>.+)$",
        RegexOptions.IgnoreCase)]
    private static partial Regex WithUnit();

    // A count alone: "6 apples", "two avocados", "a few limes" (never "a birthday card": "a" needs a unit).
    [GeneratedRegex(@"^(?<qty>" + Numbers + @")\s+(?:of\s+)?(?<name>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex Count();

    // "milk x2", "milk ×2", "milk 2x".
    [GeneratedRegex(@"^(?<name>.+?)\s+(?:[x×]\s?(?<qty>\d+)|(?<qty>\d+)\s?[x×])$", RegexOptions.IgnoreCase)]
    private static partial Regex Trailing();

    // "eggs (a dozen)", "ground beef (2 lbs)".
    [GeneratedRegex(@"^(?<name>.+?)\s*\((?<qty>[^()]+)\)$")]
    private static partial Regex Parenthesized();
}

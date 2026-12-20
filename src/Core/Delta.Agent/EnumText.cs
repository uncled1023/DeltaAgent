using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Delta.Agent;

/// <summary>
/// An enum in JSON: its name in camelCase (<c>"balanceTransfer"</c>), whatever serializer options are in use. Every enum of
/// Delta's carries it (<c>[JsonConverter(typeof(CamelCaseEnum&lt;PromoKind&gt;))]</c>), so a kind reads the same on the website,
/// the phone and between processes; a test checks that none is missing it.
/// </summary>
public sealed class CamelCaseEnum<T>() : JsonStringEnumConverter<T>(JsonNamingPolicy.CamelCase, allowIntegerValues: false)
    where T : struct, Enum;

/// <summary>Kinds and statuses as words: read from what people, the model or an old database wrote, and said in a sentence.</summary>
public static class EnumText
{
    /// <summary>
    /// The value these words name, however they're written (<c>"balance_transfer"</c>, <c>"balance transfer"</c>,
    /// <c>"balanceTransfer"</c>, <c>"BalanceTransfer"</c>); null for none, a number, or words that name nothing.
    /// </summary>
    public static T? Parse<T>(string? text) where T : struct, Enum
    {
        var words = text?.Split(['_', '-', ' ', '.'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        if (words.Length == 0 || !char.IsLetter(words[0][0]))
        {
            return null;
        }
        var name = string.Concat(words.Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
        return Enum.TryParse<T>(name, ignoreCase: true, out var value) && Enum.IsDefined(value) ? value : null;
    }

    /// <summary>A name in camel case, however it's written: <c>money_emails</c>, <c>MoneyEmails</c> and <c>moneyEmails</c> are <c>moneyEmails</c>.</summary>
    public static string Camel(string name)
    {
        var words = name.Split(['_', '-', ' '], StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 0 ? "" : string.Concat(words.Select((w, i) => i == 0 ? char.ToLowerInvariant(w[0]) + w[1..] : char.ToUpperInvariant(w[0]) + w[1..]));
    }

    /// <summary>The value's name as it goes out (JSON, keys made from it): <c>BalanceTransfer</c> is "balanceTransfer".</summary>
    public static string Name(this Enum value) => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    /// <summary>The value in a sentence: <c>BalanceTransfer</c> is "balance transfer".</summary>
    public static string Words(this Enum value)
    {
        var name = value.ToString();
        var words = new StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            if (i > 0 && char.IsUpper(name[i]))
            {
                words.Append(' ');
            }
            words.Append(char.ToLowerInvariant(name[i]));
        }
        return words.ToString();
    }
}

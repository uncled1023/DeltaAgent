using System.Text;

namespace Delta.Phone;

/// <summary>A name Delta sends (camel case) as words in a sentence: <c>needsPairing</c> is "needs pairing".</summary>
public static class Words
{
    public static string Of(string name)
    {
        var words = new StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            if (i > 0 && char.IsUpper(name[i]) && !char.IsUpper(name[i - 1]))
            {
                words.Append(' ');
            }
            words.Append(char.ToLowerInvariant(name[i]));
        }
        return words.ToString();
    }
}

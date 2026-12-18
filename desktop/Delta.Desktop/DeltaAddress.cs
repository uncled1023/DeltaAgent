using System.Net;
using System.Net.Sockets;

namespace Delta.Desktop;

/// <summary>Delta's address: what may be one, and which requests may carry this computer's token.</summary>
internal static class DeltaAddress
{
    /// <summary>
    /// What was typed, as an address ("delta.example.com" → "https://delta.example.com"), or null with the reason. Plain http is
    /// only for the home network: the token goes along with every request.
    /// </summary>
    public static string? Parse(string typed, out string? problem)
    {
        problem = null;
        typed = typed.Trim();
        if (!typed.Contains("://", StringComparison.Ordinal))
        {
            typed = "https://" + typed;
        }
        if (!Uri.TryCreate(typed, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 || uri.UserInfo.Length > 0)
        {
            problem = "That isn't an address. It looks like delta.example.com.";
            return null;
        }
        if (uri.Scheme == "http" && !IsHome(uri))
        {
            problem = "Use https:// for an address outside your home network.";
            return null;
        }
        return uri.GetLeftPart(UriPartial.Authority);
    }

    /// <summary>This computer, a private address, or a name without a domain.</summary>
    private static bool IsHome(Uri uri)
    {
        if (uri.IsLoopback)
        {
            return true;
        }
        if (!IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip))
        {
            return !uri.Host.Contains('.') || uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase);
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal;
        }
        var b = ip.GetAddressBytes();
        return b[0] == 10 || b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] is >= 16 and <= 31;
    }

    public static bool SamePlace(string url, string address) =>
        Uri.TryCreate(url, UriKind.Absolute, out var a) && Uri.TryCreate(address, UriKind.Absolute, out var b)
        && a.Scheme == b.Scheme && a.Port == b.Port && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase);

    /// <summary>Only Delta's own API gets the token: not its pages, and nowhere else, whatever a page asks for.</summary>
    public static bool MayHaveToken(string url, string address) =>
        SamePlace(url, address) && new Uri(url).AbsolutePath.StartsWith("/api/", StringComparison.Ordinal);
}

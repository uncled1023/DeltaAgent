using System.Net;
using System.Net.Sockets;

namespace Delta.Phone.Assistant;

/// <summary>
/// Where the phone may talk to Delta in plain http: only on the home network (or a Tailscale one, which encrypts it), since
/// requests carry the phone's token. Anything else is https. Decided here, at run time, for whatever address you set up:
/// the app carries no address of its own (Platforms/Android/Resources/xml/network_security_config.xml leaves this to it).
/// </summary>
public static class HomeNetwork
{
    /// <summary>Whether the phone may use <paramref name="url"/>: https anywhere, http only to a home-network host.</summary>
    public static bool MayUse(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && IsHome(uri.IdnHost));

    /// <summary>Why <paramref name="url"/> can't be used, or null when it can (an empty one is "not set").</summary>
    public static string? Problem(string? url, string what) =>
        string.IsNullOrWhiteSpace(url) || MayUse(url) ? null
        : Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? $"{what}: plain http only works on your home network. Use https, or its address there (like 192.168.1.20)."
            : $"{what} isn't an address. It looks like https://delta.example.com.";

    /// <summary>A private or local address, or a name only a local network resolves (no dots, .local, .lan, .home.arpa, a tailnet's).</summary>
    public static bool IsHome(string host)
    {
        host = host.Trim('[', ']').TrimEnd('.');
        if (IPAddress.TryParse(host, out var ip))
        {
            if (IPAddress.IsLoopback(ip))
            {
                return true;
            }
            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (ip.IsIPv4MappedToIPv6)
                {
                    return IsHome(ip.MapToIPv4().ToString());
                }
                var first = ip.GetAddressBytes()[0];
                return ip.IsIPv6LinkLocal || (first & 0xFE) == 0xFC;  // fe80::/10, fc00::/7
            }
            var b = ip.GetAddressBytes();
            return b[0] == 10
                || b[0] == 172 && b[1] is >= 16 and <= 31
                || b[0] == 192 && b[1] == 168
                || b[0] == 169 && b[1] == 254
                || b[0] == 100 && b[1] is >= 64 and <= 127;  // Tailscale (CGNAT range)
        }
        return host.Length > 0 && (!host.Contains('.')
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".lan", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".home.arpa", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase));
    }
}

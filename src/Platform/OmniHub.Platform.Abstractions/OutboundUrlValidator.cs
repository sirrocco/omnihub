using System.Net;
using System.Net.Sockets;

namespace OmniHub.Platform.Abstractions;

/// <summary>
/// Validates outbound connector URLs to prevent SSRF (OWASP API7).
/// Always rejects non-HTTP(S) schemes and cloud-metadata / link-local addresses;
/// rejects loopback and private RFC-1918 ranges unless explicitly opted in for local development.
/// </summary>
public static class OutboundUrlValidator
{
    public static Uri ValidateAndParse(string url, bool allowLoopbackAndPrivate = false)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            throw new ArgumentException("Connector URL must be a valid absolute URI.", nameof(url));
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Unsupported connector URI scheme '{uri.Scheme}'. Only HTTP/HTTPS are allowed.", nameof(url));
        }

        if (!allowLoopbackAndPrivate && string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Plaintext HTTP connector URLs are forbidden outside local development.", nameof(url));
        }

        var host = uri.DnsSafeHost;
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new ArgumentException("Connector URI must specify a host.", nameof(url));
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            if (IsLinkLocalOrMetadata(ip))
            {
                throw new ArgumentException("Link-local and cloud metadata IP addresses are strictly forbidden.", nameof(url));
            }

            if (!allowLoopbackAndPrivate && (IPAddress.IsLoopback(ip) || IsPrivateAddress(ip)))
            {
                throw new ArgumentException("Loopback and private IP ranges are forbidden for production connector URLs.", nameof(url));
            }
        }
        else if (!allowLoopbackAndPrivate &&
                 (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                  host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
                  host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException($"Host '{host}' is forbidden for production connector URLs.", nameof(url));
        }

        return uri;
    }

    private static bool IsLinkLocalOrMetadata(IPAddress ip)
    {
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = ip.GetAddressBytes();
            // 169.254.0.0/16 (AWS/GCP/Azure metadata 169.254.169.254) and 0.0.0.0/8
            return (bytes[0] == 169 && bytes[1] == 254) || bytes[0] == 0;
        }

        return ip.IsIPv6LinkLocal;
    }

    private static bool IsPrivateAddress(IPAddress ip)
    {
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = ip.GetAddressBytes();
            return bytes[0] == 10 ||
                   (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                   (bytes[0] == 192 && bytes[1] == 168);
        }

        return ip.IsIPv6UniqueLocal || ip.IsIPv6SiteLocal;
    }
}

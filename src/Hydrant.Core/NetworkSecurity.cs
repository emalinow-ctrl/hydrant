using System.Net;
using System.Net.Sockets;

namespace Hydrant.Core;

/// <summary>
/// Defensive network guards against SSRF (redirect to loopback, cloud IMDS 169.254.169.254,
/// link-local, or private RFC1918 networks) and HTTPS-to-HTTP protocol downgrade attacks.
/// </summary>
public static class NetworkSecurity
{
    /// <summary>
    /// Validates an HTTP redirect from <paramref name="origin"/> to <paramref name="target"/>.
    /// Allows loopback-to-loopback redirects (for local dev/test servers) while blocking:
    /// 1. Non-HTTP(S) schemes (file://, ftp://, etc.)
    /// 2. HTTPS -> HTTP protocol downgrades
    /// 3. Redirects from a public/remote origin to loopback, link-local/IMDS (169.254.0.0/16),
    ///    or private RFC1918 / IPv6 ULA addresses.
    /// </summary>
    public static void ValidateRedirectTarget(Uri origin, Uri target)
    {
        if (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps)
        {
            throw new CloudStoreException(
                CloudStatus.STATUS_CLOUD_FILE_ACCESS_DENIED,
                $"Blocked redirect to unsupported scheme '{target.Scheme}' from '{origin}'.");
        }

        if (string.Equals(origin.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(target.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            throw new CloudStoreException(
                CloudStatus.STATUS_CLOUD_FILE_ACCESS_DENIED,
                $"Blocked insecure HTTPS-to-HTTP downgrade redirect from '{origin}' to '{target}'.");
        }

        bool originIsLocal = IsLocalOrPrivateHost(origin.Host);
        if (!originIsLocal && IsLocalOrPrivateHost(target.Host))
        {
            throw new CloudStoreException(
                CloudStatus.STATUS_CLOUD_FILE_ACCESS_DENIED,
                $"Blocked SSRF redirect from public origin '{origin.Host}' to private/local target '{target.Host}'.");
        }
    }

    public static bool IsLocalOrPrivateHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return true;
        }

        string clean = host.Trim().Trim('[', ']');
        if (string.Equals(clean, "localhost", StringComparison.OrdinalIgnoreCase) ||
            clean.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            clean.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IPAddress.TryParse(clean, out IPAddress? ip))
        {
            return IsLocalOrPrivateIp(ip);
        }

        return false;
    }

    public static bool IsLocalOrPrivateIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
        {
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = ip.GetAddressBytes();
            return b[0] == 10 ||                                      // 10.0.0.0/8 (RFC1918)
                   b[0] == 127 ||                                     // 127.0.0.0/8 (loopback)
                   b[0] == 0 ||                                       // 0.0.0.0/8
                   (b[0] == 169 && b[1] == 254) ||                    // 169.254.0.0/16 (link-local / cloud IMDS)
                   (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||       // 172.16.0.0/12 (RFC1918)
                   (b[0] == 192 && b[1] == 168) ||                    // 192.168.0.0/16 (RFC1918)
                   (b[0] == 100 && b[1] >= 64 && b[1] <= 127);        // 100.64.0.0/10 (CGNAT)
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            byte[] b = ip.GetAddressBytes();
            return ip.IsIPv6LinkLocal ||
                   ip.IsIPv6SiteLocal ||
                   (b[0] & 0xFE) == 0xFC; // fc00::/7 (Unique Local Address)
        }

        return false;
    }
}

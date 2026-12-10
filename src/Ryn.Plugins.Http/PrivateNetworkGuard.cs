using System.Net;
using System.Net.Sockets;

namespace Ryn.Plugins.Http;

/// <summary>
/// IP-level SSRF guard: decides whether a resolved address may be contacted. Loopback, RFC1918,
/// link-local, carrier-grade NAT, broadcast/multicast/reserved ranges and their IPv6 equivalents
/// are all private. IPv4-mapped and NAT64 addresses are reduced to their IPv4 form first, so an
/// address cannot smuggle a private IPv4 target through an IPv6 literal.
/// </summary>
public static class PrivateNetworkGuard
{
    /// <summary>True when <paramref name="address"/> points into a private, loopback, or link-local range.</summary>
    public static bool IsPrivate(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] == 0                                  // "this network" (0.0.0.0/8)
                || b[0] == 10                                 // RFC1918
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127) // carrier-grade NAT 100.64.0.0/10
                || b[0] == 127                                // loopback
                || (b[0] == 169 && b[1] == 254)               // link-local
                || (b[0] == 172 && b[1] is >= 16 and <= 31)   // RFC1918
                || (b[0] == 192 && b[1] == 168)               // RFC1918
                || (b[0] == 192 && b[1] == 0 && b[2] == 0)    // IETF protocol assignments
                || (b[0] == 198 && (b[1] == 18 || b[1] == 19))// benchmarking
                || b[0] >= 224;                               // multicast (224/4), reserved, broadcast
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
                return true;
            var b = address.GetAddressBytes();
            if (address.Equals(IPAddress.IPv6Loopback) || address.Equals(IPAddress.IPv6None))
                return true;
            // Unique local addresses (fc00::/7) and NAT64 (64:ff9b::/96, which routes to IPv4).
            return b[0] is 0xFC or 0xFD
                || (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b
                    && b[4] == 0 && b[5] == 0 && b[6] == 0 && b[7] == 0
                    && b[8] == 0 && b[9] == 0 && b[10] == 0 && b[11] == 0);
        }

        // Unknown family: fail closed.
        return true;
    }

    /// <summary>True when <em>any</em> resolved address for the host is private. DNS rebinding vectors
    /// typically return a mix of public and private answers, so a single private answer blocks the host.</summary>
    public static bool AnyPrivate(IReadOnlyList<IPAddress> addresses)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        for (var i = 0; i < addresses.Count; i++)
        {
            if (IsPrivate(addresses[i]))
                return true;
        }
        return false;
    }
}

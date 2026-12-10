using System.Net;
using System.Net.Sockets;

namespace Ryn.Plugins.Http;

/// <summary>
/// IP-level SSRF guard: decides whether a resolved address may be contacted. Loopback, RFC1918,
/// link-local, carrier-grade NAT, broadcast/multicast/reserved ranges and their IPv6 equivalents
/// are all private. Addresses that embed an IPv4 destination (IPv4-mapped, NAT64 <c>64:ff9b::/96</c>,
/// 6to4 <c>2002::/16</c>) are judged by that embedded IPv4 address, so an IPv6 literal cannot smuggle
/// a private IPv4 target past the guard, while NAT64 networks (IPv6-only Wi-Fi, which synthesize
/// <c>64:ff9b::</c> answers for IPv4-only hosts) still reach public servers. Translation forms whose
/// destination cannot be read off the address are refused.
/// </summary>
internal static class PrivateNetworkGuard
{
    /// <summary>True when <paramref name="address"/> points into a private, loopback, or link-local range.</summary>
    public static bool IsPrivate(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        Span<byte> b = stackalloc byte[16];
        if (!address.TryWriteBytes(b, out var written))
            return true; // unknown shape: fail closed

        if (address.AddressFamily == AddressFamily.InterNetwork && written == 4)
            return IsPrivateIPv4(b[..4]);

        if (address.AddressFamily != AddressFamily.InterNetworkV6 || written != 16)
            return true; // unknown family: fail closed

        if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
            return true;

        // ::/96 — the unspecified address, loopback, and the deprecated IPv4-compatible form (::a.b.c.d).
        if (b[..12].IndexOfAnyExcept((byte)0) < 0)
            return true;

        // ::ffff:0:a.b.c.d (IPv4-translated, RFC 2765): fail closed.
        if (b[..8].IndexOfAnyExcept((byte)0) < 0 && b[8] == 0xFF && b[9] == 0xFF && b[10] == 0 && b[11] == 0)
            return true;

        // NAT64 well-known prefix 64:ff9b::/96 (RFC 6052): the embedded IPv4 address decides.
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B && b[4..12].IndexOfAnyExcept((byte)0) < 0)
            return IsPrivateIPv4(b[12..16]);

        // Local-use NAT64 prefix 64:ff9b:1::/48 (RFC 8215): the translator and its mapping are
        // network-local, so the destination cannot be judged from the address.
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B && b[4] == 0x00 && b[5] == 0x01)
            return true;

        // 6to4 2002::/16 (RFC 3056): bytes 2..5 are the IPv4 destination.
        if (b[0] == 0x20 && b[1] == 0x02)
            return IsPrivateIPv4(b[2..6]);

        // Teredo 2001::/32 (RFC 4380): tunnelled to an obfuscated IPv4 endpoint; fail closed.
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00)
            return true;

        // Discard-only 100::/64 (RFC 6666).
        if (b[0] == 0x01 && b[1..8].IndexOfAnyExcept((byte)0) < 0)
            return true;

        // Unique local addresses fc00::/7.
        return (b[0] & 0xFE) == 0xFC;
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

    private static bool IsPrivateIPv4(ReadOnlySpan<byte> b) =>
        b[0] == 0                                     // "this network" (0.0.0.0/8)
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

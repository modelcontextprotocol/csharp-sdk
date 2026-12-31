using System.Net;
using System.Net.Sockets;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// The IANA IPv4 and IPv6 special-purpose address registries (RFC 6890), reduced to the "Globally Reachable" column.
/// The most specific matching block decides; an address in no block is globally reachable.
/// </summary>
/// <remarks>
/// Blocks whose column is "N/A" (deprecated 6to4 relay anycast, Teredo, ORCHID) count as not globally reachable.
/// Multicast and the deprecated site-local and IPv4-compatible ranges are not unicast destinations and are rejected too.
/// 6to4 (<c>2002::/16</c>) and the NAT64 well-known prefix (<c>64:ff9b::/96</c>) are judged by the IPv4 address they embed,
/// and IPv4-mapped addresses by the IPv4 address they map.
/// </remarks>
internal static class SpecialPurposeAddresses
{
    private static readonly byte[] s_nat64 = IPAddress.Parse("64:ff9b::").GetAddressBytes();

    private static readonly Block[] s_ipv4 =
    [
        new("0.0.0.0", 8, false),          // "This network"
        new("10.0.0.0", 8, false),         // Private-Use
        new("100.64.0.0", 10, false),      // Shared Address Space
        new("127.0.0.0", 8, false),        // Loopback
        new("169.254.0.0", 16, false),     // Link Local
        new("172.16.0.0", 12, false),      // Private-Use
        new("192.0.0.0", 24, false),       // IETF Protocol Assignments
        new("192.0.0.9", 32, true),        // Port Control Protocol Anycast
        new("192.0.0.10", 32, true),       // Traversal Using Relays around NAT Anycast
        new("192.0.2.0", 24, false),       // Documentation (TEST-NET-1)
        new("192.31.196.0", 24, true),     // AS112-v4
        new("192.52.193.0", 24, true),     // AMT
        new("192.88.99.0", 24, false),     // Deprecated 6to4 Relay Anycast (N/A)
        new("192.168.0.0", 16, false),     // Private-Use
        new("192.175.48.0", 24, true),     // Direct Delegation AS112 Service
        new("198.18.0.0", 15, false),      // Benchmarking
        new("198.51.100.0", 24, false),    // Documentation (TEST-NET-2)
        new("203.0.113.0", 24, false),     // Documentation (TEST-NET-3)
        new("224.0.0.0", 4, false),        // Multicast (not unicast)
        new("240.0.0.0", 4, false),        // Reserved
        new("255.255.255.255", 32, false), // Limited Broadcast
    ];

    private static readonly Block[] s_ipv6 =
    [
        new("::", 96, false),              // IPv4-compatible (deprecated), including :: and ::1
        new("::ffff:0:0", 96, false),      // IPv4-mapped (checked through the mapped address first)
        new("64:ff9b:1::", 48, false),     // IPv4-IPv6 Translation (local use)
        new("100::", 64, false),           // Discard-Only Address Block
        new("100:0:0:1::", 64, false),     // Dummy IPv6 Prefix
        new("2001::", 23, false),          // IETF Protocol Assignments
        new("2001::", 32, false),          // TEREDO (N/A)
        new("2001:1::1", 128, true),       // Port Control Protocol Anycast
        new("2001:1::2", 128, true),       // Traversal Using Relays around NAT Anycast
        new("2001:1::3", 128, true),       // DNS-SD Service Registration Protocol Anycast
        new("2001:2::", 48, false),        // Benchmarking
        new("2001:3::", 32, true),         // AMT
        new("2001:4:112::", 48, true),     // AS112-v6
        new("2001:10::", 28, false),       // Deprecated ORCHID (N/A)
        new("2001:20::", 28, true),        // ORCHIDv2
        new("2001:30::", 28, true),        // Drone Remote ID Protocol Entity Tags
        new("2001:db8::", 32, false),      // Documentation
        new("3fff::", 20, false),          // Documentation
        new("5f00::", 16, false),          // Segment Routing (SRv6) SIDs
        new("fc00::", 7, false),           // Unique-Local
        new("fe80::", 10, false),          // Link-Local Unicast
        new("fec0::", 10, false),          // Site-Local (deprecated)
        new("ff00::", 8, false),           // Multicast (not unicast)
    ];

    /// <summary>Gets whether <paramref name="address"/> is globally reachable, so that a client may connect to it.</summary>
    public static bool IsGloballyReachable(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // 6to4: 2002:AABB:CCDD::/48 carries AA.BB.CC.DD.
            if (bytes[0] == 0x20 && bytes[1] == 0x02)
            {
                return IsGloballyReachable(new IPAddress([bytes[2], bytes[3], bytes[4], bytes[5]]));
            }

            // NAT64 well-known prefix: 64:ff9b::/96 carries the IPv4 address in its last 32 bits.
            if (Matches(bytes, s_nat64, 96))
            {
                return IsGloballyReachable(new IPAddress([bytes[12], bytes[13], bytes[14], bytes[15]]));
            }
        }

        // Outside 2000::/3 (global unicast), IPv6 space is unallocated or special-purpose.
        if (address.AddressFamily == AddressFamily.InterNetworkV6 && (bytes[0] & 0xE0) != 0x20)
        {
            return false;
        }

        Block? best = null;
        foreach (var block in address.AddressFamily == AddressFamily.InterNetwork ? s_ipv4 : s_ipv6)
        {
            if ((best is null || block.PrefixLength > best.PrefixLength) && Matches(bytes, block.Prefix, block.PrefixLength))
            {
                best = block;
            }
        }

        return best?.GloballyReachable ?? true;
    }

    private static bool Matches(byte[] address, byte[] prefix, int prefixLength)
    {
        if (address.Length != prefix.Length)
        {
            return false;
        }

        var whole = prefixLength / 8;
        for (var i = 0; i < whole; i++)
        {
            if (address[i] != prefix[i])
            {
                return false;
            }
        }

        var rest = prefixLength % 8;
        if (rest == 0)
        {
            return true;
        }

        var mask = (byte)(0xFF << (8 - rest));
        return (address[whole] & mask) == (prefix[whole] & mask);
    }

    private sealed class Block(string prefix, int prefixLength, bool globallyReachable)
    {
        public byte[] Prefix { get; } = IPAddress.Parse(prefix).GetAddressBytes();

        public int PrefixLength { get; } = prefixLength;

        public bool GloballyReachable { get; } = globallyReachable;
    }
}

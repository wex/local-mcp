using System.Net;
using System.Net.Sockets;

namespace LocalMcp.Server.Transport.Remote.OAuth;

/// <summary>
/// Whether an address is a public unicast address the client metadata fetcher may connect to
/// (SSRF guard). Everything else is refused: loopback, private (RFC 1918, unique local),
/// link-local, carrier-grade NAT, multicast, documentation, benchmarking and reserved ranges,
/// and IPv6 transition forms that hide such an IPv4 address.
/// </summary>
internal static class PublicAddress
{
    public static bool IsPublic(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            return IsPublicV4(address.MapToIPv4());
        }

        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => IsPublicV4(address),
            AddressFamily.InterNetworkV6 => IsPublicV6(address),
            _ => false,
        };
    }

    private static bool IsPublicV4(IPAddress address)
    {
        Span<byte> b = stackalloc byte[4];
        if (!address.TryWriteBytes(b, out var written) || written != 4)
        {
            return false;
        }

        return !(b[0] == 0 // "this" network
            || b[0] == 10 // private
            || (b[0] == 100 && b[1] is >= 64 and <= 127) // carrier-grade NAT
            || b[0] == 127 // loopback
            || (b[0] == 169 && b[1] == 254) // link-local (cloud metadata services live here)
            || (b[0] == 172 && b[1] is >= 16 and <= 31) // private
            || (b[0] == 192 && b[1] == 0 && b[2] == 0) // IETF protocol assignments
            || (b[0] == 192 && b[1] == 0 && b[2] == 2) // documentation
            || (b[0] == 192 && b[1] == 88 && b[2] == 99) // 6to4 relay anycast
            || (b[0] == 192 && b[1] == 168) // private
            || (b[0] == 198 && b[1] is 18 or 19) // benchmarking
            || (b[0] == 198 && b[1] == 51 && b[2] == 100) // documentation
            || (b[0] == 203 && b[1] == 0 && b[2] == 113) // documentation
            || b[0] >= 224); // multicast, reserved, broadcast
    }

    private static bool IsPublicV6(IPAddress address)
    {
        Span<byte> b = stackalloc byte[16];
        if (!address.TryWriteBytes(b, out var written) || written != 16)
        {
            return false;
        }

        // Only global unicast (2000::/3) is considered at all.
        if ((b[0] & 0xE0) != 0x20)
        {
            return false;
        }

        // 2001::/23 IETF special purpose (Teredo, ORCHID, benchmarking...) and 2001:db8::/32 documentation.
        if (b[0] == 0x20 && b[1] == 0x01 && (b[2] is 0x00 or 0x01 || (b[2] == 0x0d && b[3] == 0xb8)))
        {
            return false;
        }

        // 2002::/16 6to4: the IPv4 address in bytes 2-5 decides.
        if (b[0] == 0x20 && b[1] == 0x02)
        {
            return IsPublicV4(new IPAddress(b.Slice(2, 4)));
        }

        // 3fff::/20 documentation.
        if (b[0] == 0x3f && b[1] == 0xff && (b[2] & 0xF0) == 0)
        {
            return false;
        }

        return true;
    }
}

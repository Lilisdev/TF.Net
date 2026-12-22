namespace TfNet.Peer;

/// <summary>
/// Which resolved addresses a client may connect to (discovery.md §4: no loopback, private or link-local
/// targets). Works on raw address bytes, free of networking types. Public because both the relay socket here
/// and TfNet.Client's HTTPS and WebSocket connections apply this one policy.
/// </summary>
public static class AddressPolicy
{
    /// <summary>True for a globally routable unicast address (4 or 16 bytes); false for anything else.</summary>
    public static bool IsPublic(ReadOnlySpan<byte> address)
    {
        if (address.Length == 16)
        {
            // IPv4-mapped (::ffff:a.b.c.d) and IPv4-compatible forms are judged as IPv4.
            if (address[..10].IndexOfAnyExcept((byte)0) < 0 && address[10] == 0xff && address[11] == 0xff) return IsPublicV4(address[12..]);
            return IsPublicV6(address);
        }
        return address.Length == 4 && IsPublicV4(address);
    }

    static bool IsPublicV4(ReadOnlySpan<byte> a) => a[0] switch
    {
        0 => false,                                   // "this network"
        10 => false,                                  // private
        127 => false,                                 // loopback
        100 when (a[1] & 0xC0) == 64 => false,        // 100.64/10 shared address space (CGNAT)
        169 when a[1] == 254 => false,                // link-local
        172 when (a[1] & 0xF0) == 16 => false,        // 172.16/12 private
        192 when a[1] == 168 => false,                // 192.168/16 private
        192 when a[1] == 0 && a[2] == 0 => false,     // 192.0.0/24 protocol assignments
        198 when (a[1] & 0xFE) == 18 => false,        // 198.18/15 benchmarking
        >= 224 => false,                              // multicast, reserved, broadcast
        _ => true,
    };

    static bool IsPublicV6(ReadOnlySpan<byte> a)
    {
        if (a[..15].IndexOfAnyExcept((byte)0) < 0) return false;            // :: and ::1
        if (a[..12].IndexOfAnyExcept((byte)0) < 0) return false;            // deprecated IPv4-compatible
        if (a[0] == 0x64 && a[1] == 0xff && a[2] == 0x9b) return false;     // NAT64 prefixes embed IPv4 targets
        if ((a[0] & 0xFE) == 0xFC) return false;                            // fc00::/7 unique local
        if (a[0] == 0xFE && (a[1] & 0xC0) is 0x80 or 0xC0) return false;    // fe80::/10 link-local, fec0::/10 site-local
        if (a[0] == 0xFF) return false;                                     // multicast
        if (a[0] == 0x20 && a[1] == 0x02) return false;                     // 6to4 embeds IPv4 targets
        if (a[0] == 0x20 && a[1] == 0x01 && a[2] == 0x0d && a[3] == 0xb8) return false; // documentation
        return true;
    }
}

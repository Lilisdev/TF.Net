using System.Buffers.Binary;

namespace TfNet.Domain;

/// <summary>Relay datagram kinds (protocol.md §8.2).</summary>
internal enum RelayFrameType : byte
{
    Hello = 1,
    Data = 2,
    Bye = 3,
}

/// <summary>
/// protocol.md §8.2, big-endian. Upstream: <c>magic(2)=0x544E, version(1)=1, type(1), token(16)</c>, then
/// <c>to(1)</c> and the payload for DATA. Downstream DATA: <c>0x544E 01 02, from(1)</c>, payload.
/// </summary>
internal static class RelayFrames
{
    public const ushort Magic = 0x544E;
    public const byte Version = 1;
    public const int TokenBytes = 16;
    public const int MaxBytes = 1200;
    const int UpstreamHeader = 4 + TokenBytes;

    public static byte[] Hello(ReadOnlySpan<byte> token) => Control(RelayFrameType.Hello, token);

    public static byte[] Bye(ReadOnlySpan<byte> token) => Control(RelayFrameType.Bye, token);

    static byte[] Control(RelayFrameType type, ReadOnlySpan<byte> token)
    {
        var bytes = new byte[UpstreamHeader];
        WriteHeader(bytes, type);
        token.CopyTo(bytes.AsSpan(4));
        return bytes;
    }

    /// <summary>An upstream DATA; false when it would exceed 1200 bytes.</summary>
    public static bool TryData(ReadOnlySpan<byte> token, byte to, ReadOnlySpan<byte> payload, out byte[] bytes)
    {
        bytes = [];
        if (UpstreamHeader + 1 + payload.Length > MaxBytes) return false;
        bytes = new byte[UpstreamHeader + 1 + payload.Length];
        WriteHeader(bytes, RelayFrameType.Data);
        token.CopyTo(bytes.AsSpan(4));
        bytes[UpstreamHeader] = to;
        payload.CopyTo(bytes.AsSpan(UpstreamHeader + 1));
        return true;
    }

    static void WriteHeader(Span<byte> bytes, RelayFrameType type)
    {
        BinaryPrimitives.WriteUInt16BigEndian(bytes, Magic);
        bytes[2] = Version;
        bytes[3] = (byte)type;
    }

    /// <summary>
    /// The relay's HELLO answer: the 4-byte header, optionally followed by the token. Either form is accepted;
    /// with a token it must be ours.
    /// </summary>
    public static bool IsHelloAnswer(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> token) =>
        HasHeader(bytes, RelayFrameType.Hello) && (bytes.Length == 4 || bytes.Length == UpstreamHeader && bytes[4..].SequenceEqual(token));

    /// <summary>A downstream DATA: the sender's peer number and its §9 payload.</summary>
    public static bool TryReadDownstreamData(ReadOnlySpan<byte> bytes, out byte from, out ReadOnlySpan<byte> payload)
    {
        from = 0;
        payload = default;
        if (bytes.Length < 5 || bytes.Length > MaxBytes || !HasHeader(bytes, RelayFrameType.Data)) return false;
        from = bytes[4];
        payload = bytes[5..];
        return true;
    }

    static bool HasHeader(ReadOnlySpan<byte> bytes, RelayFrameType type) =>
        bytes.Length >= 4 && BinaryPrimitives.ReadUInt16BigEndian(bytes) == Magic && bytes[2] == Version && bytes[3] == (byte)type;
}

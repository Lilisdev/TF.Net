using System.Buffers.Binary;
using TfNet.Input;

namespace TfNet.Domain;

/// <summary>protocol.md §9.1: <c>version(1)=1, type(1), match_tag(4), from(1)</c>, then the body, big-endian.</summary>
internal static class PeerDatagramCodec
{
    public const int MaxBytes = 1200;
    public const byte Version = 1;
    const int HeaderBytes = 7;

    public static byte[] Write(PeerDatagram datagram)
    {
        var body = datagram switch
        {
            InputDatagram input => InputBody(input),
            AckDatagram ack => U32(ack.Tick),
            StateDatagram state => Concat(U32(state.Tick), U64(state.Hash)),
            PingDatagram ping => Concat(U32(ping.Nonce), U32(ping.SentMs)),
            PongDatagram pong => Concat(U32(pong.Nonce), U32(pong.SentMs)),
            QuitDatagram quit => [quit.Reason],
            _ => throw new ArgumentException("Unknown datagram type.", nameof(datagram)),
        };
        if (HeaderBytes + body.Length > MaxBytes) throw new ArgumentException("The datagram exceeds 1200 bytes.", nameof(datagram));
        var bytes = new byte[HeaderBytes + body.Length];
        bytes[0] = Version;
        bytes[1] = (byte)datagram.Type;
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(2), datagram.Tag.Value);
        bytes[6] = datagram.From;
        body.CopyTo(bytes, HeaderBytes);
        return bytes;
    }

    static byte[] InputBody(InputDatagram input)
    {
        if (input.Ticks is null || input.Ticks.Count is 0 or > 255) throw new ArgumentException("An INPUT carries 1 to 255 ticks.", nameof(input));
        var size = input.Ticks[0].Length;
        if (size == 0) throw new ArgumentException("A tick carries at least one input byte.", nameof(input));
        var body = new byte[5 + input.Ticks.Count * size];
        BinaryPrimitives.WriteUInt32BigEndian(body, input.FirstTick);
        body[4] = (byte)input.Ticks.Count;
        for (int i = 0; i < input.Ticks.Count; i++)
        {
            if (input.Ticks[i].Length != size) throw new ArgumentException("Every tick carries the same number of bytes.", nameof(input));
            input.Ticks[i].Span.CopyTo(body.AsSpan(5 + i * size));
        }
        return body;
    }

    public static bool TryRead(ReadOnlySpan<byte> bytes, MatchTag expected, out PeerDatagram? datagram)
    {
        datagram = null;
        if (bytes.Length < HeaderBytes || bytes.Length > MaxBytes || bytes[0] != Version) return false;
        var tag = new MatchTag(BinaryPrimitives.ReadUInt32BigEndian(bytes[2..]));
        if (tag != expected) return false;
        var from = bytes[6];
        var body = bytes[HeaderBytes..];
        switch ((PeerDatagramType)bytes[1])
        {
            case PeerDatagramType.Input:
                if (body.Length < 5) return false;
                var count = body[4];
                var payload = body[5..];
                if (count == 0 || payload.Length == 0 || payload.Length % count != 0) return false;
                var size = payload.Length / count;
                var ticks = new ReadOnlyMemory<byte>[count];
                for (int i = 0; i < count; i++) ticks[i] = payload.Slice(i * size, size).ToArray();
                datagram = new InputDatagram(tag, from, BinaryPrimitives.ReadUInt32BigEndian(body), ticks);
                return true;
            case PeerDatagramType.Ack:
                if (body.Length != 4) return false;
                datagram = new AckDatagram(tag, from, BinaryPrimitives.ReadUInt32BigEndian(body));
                return true;
            case PeerDatagramType.State:
                if (body.Length != 12) return false;
                datagram = new StateDatagram(tag, from, BinaryPrimitives.ReadUInt32BigEndian(body), BinaryPrimitives.ReadUInt64BigEndian(body[4..]));
                return true;
            case PeerDatagramType.Ping:
                if (body.Length != 8) return false;
                datagram = new PingDatagram(tag, from, BinaryPrimitives.ReadUInt32BigEndian(body), BinaryPrimitives.ReadUInt32BigEndian(body[4..]));
                return true;
            case PeerDatagramType.Pong:
                if (body.Length != 8) return false;
                datagram = new PongDatagram(tag, from, BinaryPrimitives.ReadUInt32BigEndian(body), BinaryPrimitives.ReadUInt32BigEndian(body[4..]));
                return true;
            case PeerDatagramType.Quit:
                if (body.Length != 1) return false;
                datagram = new QuitDatagram(tag, from, body[0]);
                return true;
            default:
                return false;
        }
    }

    static byte[] U32(uint value)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, value);
        return b;
    }

    static byte[] U64(ulong value)
    {
        var b = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(b, value);
        return b;
    }

    static byte[] Concat(byte[] a, byte[] b) => [.. a, .. b];
}

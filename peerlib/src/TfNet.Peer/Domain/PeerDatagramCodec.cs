using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace TfNet.Peer.Domain;

/// <summary>§9.1 datagram types.</summary>
internal enum PeerFrameType : byte
{
    Input = 1,
    Ack = 2,
    State = 3,
    Ping = 4,
    Pong = 5,
    Quit = 6,
}

/// <summary>A decoded §9.1 datagram (the Domain model; <c>TfNet.Peer.PeerDatagram</c> wraps it for the public API).</summary>
internal abstract record PeerFrame(uint Tag, byte From)
{
    public abstract PeerFrameType Type { get; }
}

internal sealed record InputFrame(uint Tag, byte From, uint FirstTick, IReadOnlyList<ReadOnlyMemory<byte>> Ticks) : PeerFrame(Tag, From)
{
    public override PeerFrameType Type => PeerFrameType.Input;
}

internal sealed record AckFrame(uint Tag, byte From, uint Tick) : PeerFrame(Tag, From)
{
    public override PeerFrameType Type => PeerFrameType.Ack;
}

internal sealed record StateFrame(uint Tag, byte From, uint Tick, ulong Hash) : PeerFrame(Tag, From)
{
    public override PeerFrameType Type => PeerFrameType.State;
}

internal sealed record PingFrame(uint Tag, byte From, uint Nonce, uint SentMs) : PeerFrame(Tag, From)
{
    public override PeerFrameType Type => PeerFrameType.Ping;
}

internal sealed record PongFrame(uint Tag, byte From, uint Nonce, uint SentMs) : PeerFrame(Tag, From)
{
    public override PeerFrameType Type => PeerFrameType.Pong;
}

internal sealed record QuitFrame(uint Tag, byte From, byte Reason) : PeerFrame(Tag, From)
{
    public override PeerFrameType Type => PeerFrameType.Quit;
}

/// <summary>protocol.md §9.1: <c>version(1)=1, type(1), match_tag(4), from(1)</c>, then the body, big-endian.</summary>
internal static class PeerDatagramCodec
{
    public const int MaxBytes = 1200;
    public const byte Version = 1;
    public const int HeaderBytes = 7;
    /// <summary>§9.1: an INPUT carries 1 to 32 ticks.</summary>
    public const int MaxTicks = 32;

    /// <summary>The first 4 bytes of SHA-256 of the UTF-8 <c>match</c> string, big-endian.</summary>
    public static uint TagOf(string match) => BinaryPrimitives.ReadUInt32BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes(match)));

    public static byte[] Write(PeerFrame datagram)
    {
        var body = datagram switch
        {
            InputFrame input => InputBody(input),
            AckFrame ack => U32(ack.Tick),
            StateFrame state => Concat(U32(state.Tick), U64(state.Hash)),
            PingFrame ping => Concat(U32(ping.Nonce), U32(ping.SentMs)),
            PongFrame pong => Concat(U32(pong.Nonce), U32(pong.SentMs)),
            QuitFrame quit => [quit.Reason],
            _ => throw new ArgumentException("Unknown datagram type.", nameof(datagram)),
        };
        if (HeaderBytes + body.Length > MaxBytes) throw new ArgumentException("The datagram exceeds 1200 bytes.", nameof(datagram));
        var bytes = new byte[HeaderBytes + body.Length];
        bytes[0] = Version;
        bytes[1] = (byte)datagram.Type;
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(2), datagram.Tag);
        bytes[6] = datagram.From;
        body.CopyTo(bytes, HeaderBytes);
        return bytes;
    }

    static byte[] InputBody(InputFrame input)
    {
        if (input.Ticks is null || input.Ticks.Count is 0 or > MaxTicks) throw new ArgumentException("An INPUT carries 1 to 32 ticks.", nameof(input));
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

    public static bool TryRead(ReadOnlySpan<byte> bytes, uint expected, out PeerFrame? datagram)
    {
        datagram = null;
        if (bytes.Length < HeaderBytes || bytes.Length > MaxBytes || bytes[0] != Version) return false;
        var tag = BinaryPrimitives.ReadUInt32BigEndian(bytes[2..]);
        if (tag != expected) return false;
        var from = bytes[6];
        var body = bytes[HeaderBytes..];
        switch ((PeerFrameType)bytes[1])
        {
            case PeerFrameType.Input:
                if (body.Length < 5) return false;
                var count = body[4];
                var payload = body[5..];
                if (count is 0 or > MaxTicks || payload.Length == 0 || payload.Length % count != 0) return false;
                var size = payload.Length / count;
                var ticks = new ReadOnlyMemory<byte>[count];
                for (int i = 0; i < count; i++) ticks[i] = payload.Slice(i * size, size).ToArray();
                datagram = new InputFrame(tag, from, BinaryPrimitives.ReadUInt32BigEndian(body), ticks);
                return true;
            case PeerFrameType.Ack:
                if (body.Length != 4) return false;
                datagram = new AckFrame(tag, from, BinaryPrimitives.ReadUInt32BigEndian(body));
                return true;
            case PeerFrameType.State:
                if (body.Length != 12) return false;
                datagram = new StateFrame(tag, from, BinaryPrimitives.ReadUInt32BigEndian(body), BinaryPrimitives.ReadUInt64BigEndian(body[4..]));
                return true;
            case PeerFrameType.Ping:
                if (body.Length != 8) return false;
                datagram = new PingFrame(tag, from, BinaryPrimitives.ReadUInt32BigEndian(body), BinaryPrimitives.ReadUInt32BigEndian(body[4..]));
                return true;
            case PeerFrameType.Pong:
                if (body.Length != 8) return false;
                datagram = new PongFrame(tag, from, BinaryPrimitives.ReadUInt32BigEndian(body), BinaryPrimitives.ReadUInt32BigEndian(body[4..]));
                return true;
            case PeerFrameType.Quit:
                if (body.Length != 1) return false;
                datagram = new QuitFrame(tag, from, body[0]);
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

using TfNet.Peer.Domain;

namespace TfNet.Peer;

/// <summary>§9.1 datagram types.</summary>
public enum PeerDatagramType : byte
{
    /// <summary>Inputs for consecutive ticks.</summary>
    Input = 1,
    /// <summary>The highest tick up to which every input from the receiver is held (0xFFFFFFFF = none yet).</summary>
    Ack = 2,
    /// <summary>A state hash the game computed at a confirmed tick.</summary>
    State = 3,
    /// <summary>Round-trip probe.</summary>
    Ping = 4,
    /// <summary>Answer to <see cref="Ping"/>.</summary>
    Pong = 5,
    /// <summary>The sender leaves the match.</summary>
    Quit = 6,
}

/// <summary>The first 4 bytes of SHA-256 of the UTF-8 <c>match</c> string (§9.1), big-endian.</summary>
/// <param name="Value">The 4 bytes as a big-endian integer.</param>
public readonly record struct MatchTag(uint Value)
{
    /// <summary>The tag of <paramref name="match"/>.</summary>
    public static MatchTag Of(string match)
    {
        ArgumentNullException.ThrowIfNull(match);
        return new MatchTag(PeerDatagramCodec.TagOf(match));
    }

    /// <inheritdoc />
    public override string ToString() => Value.ToString("x8", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>A decoded §9.1 datagram.</summary>
/// <param name="Tag">The match tag it carried.</param>
/// <param name="From">The sender's peer number.</param>
public abstract record PeerDatagram(MatchTag Tag, byte From)
{
    /// <summary>The datagram type.</summary>
    public abstract PeerDatagramType Type { get; }

    internal PeerFrame ToFrame() => this switch
    {
        InputDatagram d => new InputFrame(d.Tag.Value, d.From, d.FirstTick, d.Ticks),
        AckDatagram d => new AckFrame(d.Tag.Value, d.From, d.Tick),
        StateDatagram d => new StateFrame(d.Tag.Value, d.From, d.Tick, d.Hash),
        PingDatagram d => new PingFrame(d.Tag.Value, d.From, d.Nonce, d.SentMs),
        PongDatagram d => new PongFrame(d.Tag.Value, d.From, d.Nonce, d.SentMs),
        QuitDatagram d => new QuitFrame(d.Tag.Value, d.From, d.Reason),
        _ => throw new ArgumentException("Unknown datagram type."),
    };

    internal static PeerDatagram FromFrame(PeerFrame frame) => frame switch
    {
        InputFrame f => new InputDatagram(new MatchTag(f.Tag), f.From, f.FirstTick, f.Ticks),
        AckFrame f => new AckDatagram(new MatchTag(f.Tag), f.From, f.Tick),
        StateFrame f => new StateDatagram(new MatchTag(f.Tag), f.From, f.Tick, f.Hash),
        PingFrame f => new PingDatagram(new MatchTag(f.Tag), f.From, f.Nonce, f.SentMs),
        PongFrame f => new PongDatagram(new MatchTag(f.Tag), f.From, f.Nonce, f.SentMs),
        QuitFrame f => new QuitDatagram(new MatchTag(f.Tag), f.From, f.Reason),
        _ => throw new ArgumentException("Unknown frame type."),
    };
}

/// <summary>INPUT: <c>Ticks[i]</c> holds the inputs of tick <c>FirstTick + i</c>, seats in the sender's <c>peers[].seats</c> order.</summary>
public sealed record InputDatagram(MatchTag Tag, byte From, uint FirstTick, IReadOnlyList<ReadOnlyMemory<byte>> Ticks) : PeerDatagram(Tag, From)
{
    /// <inheritdoc />
    public override PeerDatagramType Type => PeerDatagramType.Input;
}

/// <summary>ACK: every input from the receiver up to <paramref name="Tick"/> is held, contiguously; <see cref="uint.MaxValue"/> = none yet.</summary>
public sealed record AckDatagram(MatchTag Tag, byte From, uint Tick) : PeerDatagram(Tag, From)
{
    /// <inheritdoc />
    public override PeerDatagramType Type => PeerDatagramType.Ack;
}

/// <summary>STATE: the game's own 8-byte state hash at a confirmed tick (opaque to TF.Net).</summary>
public sealed record StateDatagram(MatchTag Tag, byte From, uint Tick, ulong Hash) : PeerDatagram(Tag, From)
{
    /// <inheritdoc />
    public override PeerDatagramType Type => PeerDatagramType.State;
}

/// <summary>PING.</summary>
public sealed record PingDatagram(MatchTag Tag, byte From, uint Nonce, uint SentMs) : PeerDatagram(Tag, From)
{
    /// <inheritdoc />
    public override PeerDatagramType Type => PeerDatagramType.Ping;
}

/// <summary>PONG: echoes a ping's nonce and time.</summary>
public sealed record PongDatagram(MatchTag Tag, byte From, uint Nonce, uint SentMs) : PeerDatagram(Tag, From)
{
    /// <inheritdoc />
    public override PeerDatagramType Type => PeerDatagramType.Pong;
}

/// <summary>§9.1 QUIT reasons.</summary>
public enum QuitReason : byte
{
    /// <summary>The sender leaves the match.</summary>
    Leaving = 1,
    /// <summary>The sender saw a desync (different state hash or conflicting inputs).</summary>
    Desync = 2,
    /// <summary>The sender stops on an error.</summary>
    Error = 3,
}

/// <summary>QUIT with its reason byte (see <see cref="QuitReason"/>; other values are carried as they are).</summary>
public sealed record QuitDatagram(MatchTag Tag, byte From, byte Reason) : PeerDatagram(Tag, From)
{
    /// <inheritdoc />
    public override PeerDatagramType Type => PeerDatagramType.Quit;
}

/// <summary>The §9.1 codec (big-endian). Reading is total: a bad datagram gives <c>false</c>.</summary>
public static class PeerDatagrams
{
    /// <summary>The largest datagram (§8.2).</summary>
    public const int MaxBytes = PeerDatagramCodec.MaxBytes;

    /// <summary>Encodes <paramref name="datagram"/>.</summary>
    /// <exception cref="ArgumentException">The datagram does not fit the format (no tick, unequal tick sizes, over 32 ticks or <see cref="MaxBytes"/>).</exception>
    public static byte[] Write(PeerDatagram datagram)
    {
        ArgumentNullException.ThrowIfNull(datagram);
        return PeerDatagramCodec.Write(datagram.ToFrame());
    }

    /// <summary>Decodes a datagram of the match whose tag is <paramref name="expected"/>; false for an unknown tag, version or type, or a bad length.</summary>
    public static bool TryRead(ReadOnlySpan<byte> bytes, MatchTag expected, out PeerDatagram? datagram)
    {
        datagram = PeerDatagramCodec.TryRead(bytes, expected.Value, out var frame) && frame is not null ? PeerDatagram.FromFrame(frame) : null;
        return datagram is not null;
    }
}

namespace TfNet.Peer;

/// <summary>One peer of a match and its seats, in the order its INPUT datagrams carry them (<c>match.prepare.peers</c>).</summary>
/// <param name="Peer">The peer number.</param>
/// <param name="Seats">Its seats.</param>
public sealed record InputPeer(byte Peer, IReadOnlyList<int> Seats);

/// <summary>Settings of an <see cref="InputExchange"/>, normally copied from <c>match.prepare</c>.</summary>
public sealed record InputExchangeOptions
{
    /// <summary>§9: every peer keeps at least this many ticks of every peer's inputs.</summary>
    public const int MinHistoryTicks = 128;

    /// <summary>The <c>match</c> ID; its tag marks every datagram.</summary>
    public required string Match { get; init; }

    /// <summary>This device's peer number (<c>match.prepare.self</c>).</summary>
    public required byte LocalPeer { get; init; }

    /// <summary>Every peer of the match, this one included.</summary>
    public required IReadOnlyList<InputPeer> Peers { get; init; }

    /// <summary><c>input.input_bytes</c>: bytes of input per seat and tick (1–64).</summary>
    public required int InputBytes { get; init; }

    /// <summary><c>input.neutral</c>: the <see cref="InputBytes"/> bytes the game defines as "nothing pressed". Ticks below <see cref="Delay"/> and a dropped peer's ticks read it.</summary>
    public required ReadOnlyMemory<byte> Neutral { get; init; }

    /// <summary><c>input.delay</c>: an input read at tick t is the input of tick t + delay (0–30).</summary>
    public int Delay { get; init; }

    /// <summary><c>input.state_every</c>: STATE hashes are for ticks that are multiples of this.</summary>
    public int StateEvery { get; init; } = 60;

    /// <summary>How many ticks of every peer's inputs stay held behind the confirmed tick (at least 128, §9).</summary>
    public int HistoryTicks { get; init; } = MinHistoryTicks;

    /// <summary>§9.2: silence after which a peer shows as interrupted.</summary>
    public TimeSpan InterruptedAfter { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>§9.2: silence after which <see cref="InputExchange.PeerSilent"/> asks the game to send <c>match.peer_silent</c>.</summary>
    public TimeSpan SilentAfter { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>How often <see cref="InputExchange.TakeOutgoing"/> adds a PING per peer, to measure the round-trip time.</summary>
    public TimeSpan PingInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Clock for liveness and PING times.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Throws when a setting is out of range.</summary>
    /// <exception cref="ArgumentException">A setting is invalid.</exception>
    public void Validate()
    {
        if (string.IsNullOrEmpty(Match)) throw new ArgumentException("Match is required.", nameof(Match));
        if (Peers is null || Peers.Count is < 2 or > 64) throw new ArgumentException("A match has 2 to 64 peers.", nameof(Peers));
        if (InputBytes is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(InputBytes), InputBytes, "input_bytes is 1 to 64.");
        if (Neutral.Length != InputBytes) throw new ArgumentException("neutral is exactly input_bytes bytes.", nameof(Neutral));
        if (Delay is < 0 or > 30) throw new ArgumentOutOfRangeException(nameof(Delay), Delay, "delay is 0 to 30.");
        if (StateEvery is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(StateEvery), StateEvery, "state_every is 1 to 65535.");
        if (HistoryTicks is < MinHistoryTicks or > 100_000) throw new ArgumentOutOfRangeException(nameof(HistoryTicks), HistoryTicks, "HistoryTicks is 128 to 100000.");
        if (InterruptedAfter <= TimeSpan.Zero || SilentAfter < InterruptedAfter) throw new ArgumentException("0 < InterruptedAfter <= SilentAfter.", nameof(SilentAfter));
        if (PingInterval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(PingInterval), PingInterval, "PingInterval must be positive.");
        ArgumentNullException.ThrowIfNull(TimeProvider);
        var peerNumbers = new HashSet<byte>();
        var seats = new HashSet<int>();
        foreach (var peer in Peers)
        {
            if (peer is null || peer.Seats is null || peer.Seats.Count == 0) throw new ArgumentException("Every peer has at least one seat.", nameof(Peers));
            if (peer.Peer > 63 || !peerNumbers.Add(peer.Peer)) throw new ArgumentException("Peer numbers are 0 to 63 and unique.", nameof(Peers));
            foreach (var seat in peer.Seats)
            {
                if (seat is < 0 or > 63 || !seats.Add(seat)) throw new ArgumentException("Seats must be 0 to 63 and belong to one peer.", nameof(Peers));
            }
            // §9.1: one INPUT for one tick must fit a relayed datagram: 7 + 5 + seats × input_bytes + 21 ≤ 1200.
            if (peer.Seats.Count * InputBytes > InputLimits.MaxInputBytesPerTick) throw new ArgumentException("A peer's inputs for one tick exceed a datagram.", nameof(Peers));
        }
        if (!peerNumbers.Contains(LocalPeer)) throw new ArgumentException("LocalPeer must be one of Peers.", nameof(LocalPeer));
    }
}

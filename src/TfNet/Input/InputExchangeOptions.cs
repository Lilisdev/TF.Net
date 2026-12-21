namespace TfNet.Input;

/// <summary>One peer of a match and its seats, in the order its INPUT datagrams carry them (<c>match.prepare.peers</c>).</summary>
/// <param name="Peer">The peer number.</param>
/// <param name="Seats">Its seats.</param>
public sealed record InputPeer(byte Peer, IReadOnlyList<int> Seats);

/// <summary>Settings of an <see cref="InputExchange"/>, normally copied from <c>match.prepare</c>.</summary>
public sealed record InputExchangeOptions
{
    /// <summary>The <c>match</c> ID; its tag marks every datagram.</summary>
    public required string Match { get; init; }

    /// <summary>This device's peer number.</summary>
    public required byte LocalPeer { get; init; }

    /// <summary>Every peer of the match, this one included.</summary>
    public required IReadOnlyList<InputPeer> Peers { get; init; }

    /// <summary><c>input.input_bytes</c>: bytes of input per seat and tick (1–64).</summary>
    public required int InputBytes { get; init; }

    /// <summary><c>input.delay</c>: local inputs apply this many ticks after they are read (0–30).</summary>
    public int Delay { get; init; }

    /// <summary><c>input.state_every</c>: STATE hashes are for ticks that are multiples of this.</summary>
    public int StateEvery { get; init; } = 60;

    /// <summary>How many confirmed ticks of inputs stay readable behind the confirmed tick.</summary>
    public int HistoryTicks { get; init; } = 128;

    /// <summary>§9.2: silence after which a peer is interrupted.</summary>
    public TimeSpan InterruptedAfter { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>§9.2: silence after which a peer is disconnected and its seats read the neutral input.</summary>
    public TimeSpan DisconnectedAfter { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Clock for liveness and PING times.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Throws when a setting is out of range.</summary>
    /// <exception cref="ArgumentException">A setting is invalid.</exception>
    public void Validate()
    {
        if (string.IsNullOrEmpty(Match)) throw new ArgumentException("Match is required.", nameof(Match));
        if (Peers is null || Peers.Count is < 2 or > 255) throw new ArgumentException("A match has 2 to 255 peers.", nameof(Peers));
        if (InputBytes is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(InputBytes), InputBytes, "input_bytes is 1 to 64.");
        if (Delay is < 0 or > 30) throw new ArgumentOutOfRangeException(nameof(Delay), Delay, "delay is 0 to 30.");
        if (StateEvery < 1) throw new ArgumentOutOfRangeException(nameof(StateEvery), StateEvery, "state_every is at least 1.");
        if (HistoryTicks is < 1 or > 100_000) throw new ArgumentOutOfRangeException(nameof(HistoryTicks), HistoryTicks, "HistoryTicks is 1 to 100000.");
        if (InterruptedAfter <= TimeSpan.Zero || DisconnectedAfter < InterruptedAfter) throw new ArgumentException("0 < InterruptedAfter <= DisconnectedAfter.", nameof(DisconnectedAfter));
        ArgumentNullException.ThrowIfNull(TimeProvider);
        var peerNumbers = new HashSet<byte>();
        var seats = new HashSet<int>();
        foreach (var peer in Peers)
        {
            if (peer is null || peer.Seats is null) throw new ArgumentException("Peers must not hold null entries.", nameof(Peers));
            if (!peerNumbers.Add(peer.Peer)) throw new ArgumentException("Peer numbers must be unique.", nameof(Peers));
            foreach (var seat in peer.Seats)
            {
                if (seat is < 0 or > 63 || !seats.Add(seat)) throw new ArgumentException("Seats must be 0 to 63 and belong to one peer.", nameof(Peers));
            }
            // One tick of one peer must fit an INPUT datagram (§8.2: at most 1200 bytes).
            if (peer.Seats.Count * InputBytes > 1200 - 12) throw new ArgumentException("A peer's inputs for one tick exceed a datagram.", nameof(Peers));
        }
        if (!peerNumbers.Contains(LocalPeer)) throw new ArgumentException("LocalPeer must be one of Peers.", nameof(LocalPeer));
    }
}

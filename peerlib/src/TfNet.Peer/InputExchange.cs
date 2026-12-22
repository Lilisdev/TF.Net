using System.Security.Cryptography;
using TfNet.Peer.Domain;

namespace TfNet.Peer;

/// <summary>§9.2 state of a remote peer.</summary>
public enum PeerLinkStatus
{
    /// <summary>Heard within <see cref="InputExchangeOptions.InterruptedAfter"/>.</summary>
    Connected,
    /// <summary>Silent for <see cref="InputExchangeOptions.InterruptedAfter"/>: show it; inputs keep being resent.</summary>
    Interrupted,
    /// <summary>Silent for <see cref="InputExchangeOptions.SilentAfter"/>: <see cref="InputExchange.PeerSilent"/> was raised.</summary>
    Silent,
    /// <summary>Dropped by the server (<c>match.drop</c>, <see cref="InputExchange.ApplyDrop"/>): from its drop tick on its seats read neutral.</summary>
    Dropped,
}

/// <summary>A datagram to send to one peer.</summary>
/// <param name="To">The peer number.</param>
/// <param name="Bytes">The §9.1 datagram.</param>
public readonly record struct OutgoingDatagram(byte To, ReadOnlyMemory<byte> Bytes);

/// <summary>What <c>match.peer_silent</c> carries (§9.2); send it with TfNet.Client's <c>TfNetSession.ReportPeerSilentAsync</c>.</summary>
/// <param name="Match">The match.</param>
/// <param name="Peer">The silent peer.</param>
/// <param name="Held">The highest contiguous tick held from it (0xFFFFFFFF when none).</param>
/// <param name="Inputs">Its inputs for ticks <c>Held − 127 … Held</c> (those ≥ 0), as in an INPUT body.</param>
public sealed record PeerSilentReport(string Match, byte Peer, uint Held, ReadOnlyMemory<byte> Inputs);

/// <summary>
/// The §9 input exchange of one device, without I/O: the game hands it local inputs and received
/// datagrams, sends what <see cref="TakeOutgoing"/> returns over its peer link (direct or relay), and reads
/// confirmed and received inputs back. It never predicts, rolls back or simulates; the game does. Thread-safe.
/// </summary>
public sealed class InputExchange
{
    readonly object gate = new();
    readonly InputExchangeOptions options;
    readonly InputLedger ledger;
    readonly long started;
    readonly Dictionary<byte, PeerLinkStatus> statuses = [];
    readonly Dictionary<byte, long> lastHeard = [];
    readonly Dictionary<byte, long> lastPinged = [];

    /// <summary>Starts an exchange; every peer counts as heard now.</summary>
    /// <exception cref="ArgumentException">The options are invalid.</exception>
    public InputExchange(InputExchangeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        this.options = options;
        ledger = new InputLedger(new LedgerSettings(options.Match, options.LocalPeer, [.. options.Peers.Select(p => (p.Peer, p.Seats))],
            options.InputBytes, options.Neutral.ToArray(), options.Delay, options.HistoryTicks));
        started = options.TimeProvider.GetTimestamp();
        foreach (var peer in ledger.Remotes)
        {
            statuses[peer.Peer] = PeerLinkStatus.Connected;
            lastHeard[peer.Peer] = started;
            lastPinged[peer.Peer] = long.MinValue;
        }
    }

    /// <summary>
    /// Raised with the tick of a desync: a peer's STATE hash differs from this device's, or a peer sent different
    /// bytes for a tick already held. The game sends <c>match.desync</c>; this exchange then sends QUIT(2) and stops.
    /// </summary>
    public event Action<uint>? Desync;

    /// <summary>Raised when a peer's §9.2 status changes.</summary>
    public event Action<byte, PeerLinkStatus>? PeerStatusChanged;

    /// <summary>Raised when a peer has been silent for <see cref="InputExchangeOptions.SilentAfter"/>; the game sends the report to the server.</summary>
    public event Action<PeerSilentReport>? PeerSilent;

    /// <summary>The match tag of every datagram.</summary>
    public MatchTag Tag => new(ledger.Tag);

    /// <summary>The tick the next <see cref="AddLocalInputs"/> call reads.</summary>
    public uint NextReadTick { get { lock (gate) return ledger.NextReadTick; } }

    /// <summary>The highest tick for which every seat's input is known (-1 when none).</summary>
    public long ConfirmedTick { get { lock (gate) return ledger.ConfirmedTick; } }

    /// <summary>The highest tick up to which every input of <paramref name="peer"/> is held, contiguously (-1 when none).</summary>
    public long ReceivedTick(byte peer)
    {
        lock (gate) return ledger.Find(peer)?.Held ?? -1;
    }

    /// <summary>The §9.2 status of a remote peer.</summary>
    public PeerLinkStatus StatusOf(byte peer)
    {
        lock (gate) return statuses.GetValueOrDefault(peer, PeerLinkStatus.Connected);
    }

    /// <summary>The reason of the QUIT <paramref name="peer"/> sent, or null.</summary>
    public QuitReason? QuitReasonOf(byte peer)
    {
        lock (gate) return (QuitReason?)ledger.Find(peer)?.QuitReason;
    }

    /// <summary>The last round-trip time to <paramref name="peer"/>, measured from a PONG that echoed an outstanding PING; null before one.</summary>
    public TimeSpan? RoundTripTime(byte peer)
    {
        lock (gate) return ledger.Find(peer)?.RoundTripMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null;
    }

    /// <summary>
    /// Stores the inputs read now for this device's seats (in its <c>peers[].seats</c> order, <c>input_bytes</c>
    /// each). They apply at the returned tick, <c>delay</c> ticks after the read.
    /// </summary>
    /// <exception cref="ArgumentException">The length is not seats × input_bytes.</exception>
    public uint AddLocalInputs(ReadOnlySpan<byte> inputs)
    {
        lock (gate)
        {
            if (inputs.Length != ledger.Local.SeatCount * options.InputBytes)
                throw new ArgumentException($"Expected {ledger.Local.SeatCount * options.InputBytes} bytes.", nameof(inputs));
            return ledger.AddLocal(inputs);
        }
    }

    /// <summary>The input of <paramref name="seat"/> at <paramref name="tick"/> when known (received, or <c>neutral</c> by §9 and §9.2); false when the game must still predict it.</summary>
    public bool TryGetInput(uint tick, int seat, out ReadOnlyMemory<byte> input)
    {
        lock (gate) return ledger.TryGetInput(tick, seat, out input);
    }

    /// <summary>
    /// Handles one received datagram. False when it is dropped: other match, bad format, unknown or dropped peer,
    /// wrong body length, <c>count</c> 0 or over 32, or ticks more than 128 past what is held.
    /// </summary>
    public bool Receive(ReadOnlySpan<byte> datagram)
    {
        uint? desync;
        lock (gate)
        {
            if (!PeerDatagramCodec.TryRead(datagram, ledger.Tag, out var read) || read is null) return false;
            if (!ledger.Receive(read, NowMs(), out desync)) return false;
            lastHeard[read.From] = options.TimeProvider.GetTimestamp();
        }
        if (desync is { } tick) Desync?.Invoke(tick);
        UpdateStatuses();
        return true;
    }

    /// <summary>True when the game should report its state hash for <paramref name="tick"/> (a multiple of <c>state_every</c> that is confirmed).</summary>
    public bool IsStateDue(uint tick) => tick % (uint)options.StateEvery == 0 && tick <= ConfirmedTick;

    /// <summary>Records the hash the game computed at a confirmed tick; it goes out with the next datagrams and is compared with the peers'.</summary>
    /// <exception cref="InvalidOperationException">The tick is not confirmed yet.</exception>
    public void SetStateHash(uint tick, ulong hash)
    {
        uint? desync;
        lock (gate)
        {
            if (tick > ledger.ConfirmedTick) throw new InvalidOperationException("STATE is only sent for confirmed ticks.");
            desync = ledger.SetLocalState(tick, hash);
        }
        if (desync is { } t) Desync?.Invoke(t);
    }

    /// <summary>
    /// Applies <c>match.drop</c> (§9.2): fills the ticks of <paramref name="peer"/> this device lacks from
    /// <paramref name="inputs"/> (ticks from <paramref name="firstTick"/>, as in an INPUT body); from
    /// <paramref name="fromTick"/> on its seats read <c>neutral</c>, and no more datagrams go to or come from it.
    /// Returns false when a tick before <paramref name="fromTick"/> is still missing: the game then sends
    /// <c>match.reject{reason: "history"}</c>.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="peer"/> is not a remote peer, or <paramref name="inputs"/> is not whole ticks.</exception>
    public bool ApplyDrop(byte peer, uint fromTick, uint firstTick, ReadOnlySpan<byte> inputs)
    {
        bool complete;
        uint? desync;
        lock (gate)
        {
            if (peer == options.LocalPeer || ledger.Find(peer) is not { } track) throw new ArgumentException("Not a remote peer of this match.", nameof(peer));
            if (inputs.Length % (track.SeatCount * options.InputBytes) != 0) throw new ArgumentException("inputs must hold whole ticks of that peer.", nameof(inputs));
            complete = ledger.ApplyDrop(track, fromTick, firstTick, inputs, out desync);
        }
        if (desync is { } tick) Desync?.Invoke(tick);
        UpdateStatuses();
        return complete;
    }

    /// <summary>
    /// The datagrams to send now: the oldest unacknowledged inputs (at most 32 ticks, the datagram within 1200 − 21 bytes),
    /// ACKs, the latest STATE, PONGs and a PING every <see cref="InputExchangeOptions.PingInterval"/>. After a desync it
    /// returns QUIT(2) once, then nothing.
    /// </summary>
    public IReadOnlyList<OutgoingDatagram> TakeOutgoing()
    {
        UpdateStatuses();
        lock (gate)
        {
            var output = ledger.Outgoing();
            if (!ledger.Stopped)
            {
                var now = options.TimeProvider.GetTimestamp();
                foreach (var peer in ledger.Remotes)
                {
                    if (peer.Dropped || (lastPinged[peer.Peer] != long.MinValue && options.TimeProvider.GetElapsedTime(lastPinged[peer.Peer], now) < options.PingInterval)) continue;
                    lastPinged[peer.Peer] = now;
                    output.Add((peer.Peer, ledger.Ping(peer, BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4)), NowMs())));
                }
            }
            return output.Select(o => new OutgoingDatagram(o.To, PeerDatagramCodec.Write(o.Datagram))).ToList();
        }
    }

    /// <summary>A QUIT with <paramref name="reason"/> for every remote peer still in the match; the exchange then sends nothing more.</summary>
    public IReadOnlyList<OutgoingDatagram> Quit(QuitReason reason)
    {
        lock (gate)
        {
            return ledger.Quit((byte)reason).Select(o => new OutgoingDatagram(o.To, PeerDatagramCodec.Write(o.Datagram))).ToList();
        }
    }

    uint NowMs() => unchecked((uint)(long)options.TimeProvider.GetElapsedTime(started).TotalMilliseconds);

    void UpdateStatuses()
    {
        List<(byte, PeerLinkStatus)>? changed = null;
        List<PeerSilentReport>? silent = null;
        lock (gate)
        {
            foreach (var peer in ledger.Remotes)
            {
                var quiet = options.TimeProvider.GetElapsedTime(lastHeard[peer.Peer]);
                var status = peer.Dropped ? PeerLinkStatus.Dropped
                    : quiet >= options.SilentAfter ? PeerLinkStatus.Silent
                    : quiet >= options.InterruptedAfter ? PeerLinkStatus.Interrupted
                    : PeerLinkStatus.Connected;
                if (statuses[peer.Peer] == status) continue;
                statuses[peer.Peer] = status;
                (changed ??= []).Add((peer.Peer, status));
                if (status == PeerLinkStatus.Silent)
                {
                    var (held, inputs) = ledger.SilentReport(peer);
                    (silent ??= []).Add(new PeerSilentReport(options.Match, peer.Peer, held, inputs));
                }
            }
        }
        if (changed is not null)
        {
            foreach (var (peer, status) in changed) PeerStatusChanged?.Invoke(peer, status);
        }
        if (silent is not null)
        {
            foreach (var report in silent) PeerSilent?.Invoke(report);
        }
    }
}

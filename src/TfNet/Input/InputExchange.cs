using TfNet.Domain;

namespace TfNet.Input;

/// <summary>§9.2 state of a remote peer.</summary>
public enum PeerLinkStatus
{
    /// <summary>Heard within <see cref="InputExchangeOptions.InterruptedAfter"/>.</summary>
    Connected,
    /// <summary>Silent for <see cref="InputExchangeOptions.InterruptedAfter"/>.</summary>
    Interrupted,
    /// <summary>Silent for <see cref="InputExchangeOptions.DisconnectedAfter"/> or sent QUIT: its seats read the neutral input.</summary>
    Disconnected,
}

/// <summary>A datagram to send to one peer.</summary>
/// <param name="To">The peer number.</param>
/// <param name="Bytes">The §9.1 datagram.</param>
public readonly record struct OutgoingDatagram(byte To, ReadOnlyMemory<byte> Bytes);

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
    readonly Dictionary<byte, PeerLinkStatus> statuses = [];
    readonly Dictionary<byte, long> lastHeard = [];

    /// <summary>Starts an exchange; every peer counts as heard now.</summary>
    /// <exception cref="ArgumentException">The options are invalid.</exception>
    public InputExchange(InputExchangeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        this.options = options;
        ledger = new InputLedger(options);
        var now = options.TimeProvider.GetTimestamp();
        foreach (var peer in ledger.Remotes)
        {
            statuses[peer.Peer] = PeerLinkStatus.Connected;
            lastHeard[peer.Peer] = now;
        }
    }

    /// <summary>Raised when this device's STATE hash differs from a peer's at <c>tick</c>; the game should send <c>match.desync</c> and stop.</summary>
    public event Action<uint>? Desync;

    /// <summary>Raised when a peer's §9.2 status changes.</summary>
    public event Action<byte, PeerLinkStatus>? PeerStatusChanged;

    /// <summary>The match tag of every datagram.</summary>
    public MatchTag Tag => ledger.Tag;

    /// <summary>The tick the next <see cref="AddLocalInputs"/> call reads.</summary>
    public uint NextReadTick { get { lock (gate) return ledger.NextReadTick; } }

    /// <summary>The highest tick for which every seat's input is known (-1 when none).</summary>
    public long ConfirmedTick { get { lock (gate) return ledger.ConfirmedTick; } }

    /// <summary>The highest tick up to which every input of <paramref name="peer"/> is held (-1 when none).</summary>
    public long ReceivedTick(byte peer)
    {
        lock (gate) return ledger.Find(peer)?.Held ?? -1;
    }

    /// <summary>The §9.2 status of a remote peer.</summary>
    public PeerLinkStatus StatusOf(byte peer)
    {
        lock (gate) return statuses.GetValueOrDefault(peer, PeerLinkStatus.Connected);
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

    /// <summary>The input of <paramref name="seat"/> at <paramref name="tick"/>, when received (or neutral by §9.2); false when the game must still predict it.</summary>
    public bool TryGetInput(uint tick, int seat, out ReadOnlyMemory<byte> input)
    {
        lock (gate) return ledger.TryGetInput(tick, seat, out input);
    }

    /// <summary>Handles one received datagram. False when it is dropped (other match, bad format, unknown peer, wrong size).</summary>
    public bool Receive(ReadOnlySpan<byte> datagram)
    {
        uint? desync;
        lock (gate)
        {
            if (!PeerDatagramCodec.TryRead(datagram, ledger.Tag, out var read) || read is null) return false;
            if (!ledger.Receive(read, out desync)) return false;
            if (ledger.Find(read.From) is { Disconnected: false })
            {
                lastHeard[read.From] = options.TimeProvider.GetTimestamp();
            }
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

    /// <summary>The datagrams to send now: unacknowledged inputs (at most 32 ticks), ACKs, the latest STATE and PONGs.</summary>
    public IReadOnlyList<OutgoingDatagram> TakeOutgoing()
    {
        UpdateStatuses();
        lock (gate)
        {
            return ledger.Outgoing().Select(o => new OutgoingDatagram(o.To, PeerDatagramCodec.Write(o.Datagram))).ToList();
        }
    }

    /// <summary>A QUIT for every remote peer.</summary>
    public IReadOnlyList<OutgoingDatagram> Quit(byte reason)
    {
        lock (gate)
        {
            return ledger.Remotes.Select(p => new OutgoingDatagram(p.Peer, PeerDatagramCodec.Write(new QuitDatagram(ledger.Tag, options.LocalPeer, reason)))).ToList();
        }
    }

    void UpdateStatuses()
    {
        List<(byte, PeerLinkStatus)>? changed = null;
        lock (gate)
        {
            foreach (var peer in ledger.Remotes)
            {
                var silent = options.TimeProvider.GetElapsedTime(lastHeard[peer.Peer]);
                var status = peer.Quit || peer.Disconnected || silent >= options.DisconnectedAfter ? PeerLinkStatus.Disconnected
                    : silent >= options.InterruptedAfter ? PeerLinkStatus.Interrupted
                    : PeerLinkStatus.Connected;
                if (status == PeerLinkStatus.Disconnected) peer.Disconnected = true;
                if (statuses[peer.Peer] != status)
                {
                    statuses[peer.Peer] = status;
                    (changed ??= []).Add((peer.Peer, status));
                }
            }
        }
        if (changed is null) return;
        foreach (var (peer, status) in changed) PeerStatusChanged?.Invoke(peer, status);
    }
}

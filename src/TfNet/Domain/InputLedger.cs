using TfNet.Input;

namespace TfNet.Domain;

/// <summary>
/// The pure state of the §9 input exchange for one device: which inputs of which peer are held, what each
/// remote peer acknowledged, the confirmed tick and the state hashes. It never predicts or simulates:
/// the game reads the inputs and does that itself. Not thread-safe; <see cref="InputExchange"/> locks.
/// </summary>
internal sealed class InputLedger
{
    public const int MaxResendTicks = 32;
    /// <summary>How far past its held tick a peer's inputs are kept (bounds memory against hostile peers).</summary>
    public const int ReceiveWindowTicks = 256;
    const int StateHistory = 32;

    readonly InputExchangeOptions options;
    readonly MatchTag tag;
    readonly Dictionary<byte, PeerTrack> peers = [];
    readonly Dictionary<int, (byte Peer, int Index)> seatOwner = [];
    readonly SortedDictionary<uint, ulong> localStates = [];
    readonly Dictionary<(byte Peer, uint Tick), ulong> remoteStates = [];
    readonly HashSet<uint> desyncTicks = [];
    readonly Queue<(byte To, PongDatagram Pong)> pongs = new();
    uint nextReadTick;

    public InputLedger(InputExchangeOptions options)
    {
        this.options = options;
        tag = MatchTag.Of(options.Match);
        foreach (var peer in options.Peers)
        {
            var track = new PeerTrack(peer.Peer, peer.Seats.Count, options.Delay - 1L);
            peers.Add(peer.Peer, track);
            for (int i = 0; i < peer.Seats.Count; i++) seatOwner.Add(peer.Seats[i], (peer.Peer, i));
        }
        Local = peers[options.LocalPeer];
    }

    public PeerTrack Local { get; }
    public MatchTag Tag => tag;
    public IEnumerable<PeerTrack> Remotes => peers.Values.Where(p => p.Peer != options.LocalPeer);
    public uint NextReadTick => nextReadTick;

    /// <summary>The highest tick for which every peer's input is known; -1 when none.</summary>
    public long ConfirmedTick
    {
        get
        {
            long confirmed = long.MaxValue;
            foreach (var p in peers.Values) confirmed = Math.Min(confirmed, p.Lost ? long.MaxValue : p.Held);
            return confirmed == long.MaxValue ? Local.Held : confirmed;
        }
    }

    public PeerTrack? Find(byte peer) => peers.GetValueOrDefault(peer);

    /// <summary>Stores the local inputs read at <c>NextReadTick</c>; they apply <c>delay</c> ticks later.</summary>
    public uint AddLocal(ReadOnlySpan<byte> inputs)
    {
        var tick = checked(nextReadTick + (uint)options.Delay);
        Local.Inputs[tick] = inputs.ToArray();
        Local.Held = tick;
        nextReadTick++;
        Prune();
        return tick;
    }

    /// <summary>The inputs of <paramref name="seat"/> at <paramref name="tick"/> when known (received, local, or neutral by rule).</summary>
    public bool TryGetInput(uint tick, int seat, out ReadOnlyMemory<byte> input)
    {
        input = default;
        if (!seatOwner.TryGetValue(seat, out var owner)) return false;
        var track = peers[owner.Peer];
        var size = options.InputBytes;
        if (tick < (uint)options.Delay)
        {
            input = new byte[size]; // before the first delayed input every seat reads the neutral input
            return true;
        }
        if (track.Inputs.TryGetValue(tick, out var all))
        {
            input = all.AsMemory(owner.Index * size, size);
            return true;
        }
        if (track.Lost && tick > track.Held)
        {
            input = new byte[size]; // §9.2: a disconnected peer's seats read the neutral input
            return true;
        }
        return false;
    }

    /// <summary>Applies one received datagram. Returns false when it is dropped.</summary>
    public bool Receive(PeerDatagram datagram, out uint? desyncTick)
    {
        desyncTick = null;
        if (datagram.From == options.LocalPeer || !peers.TryGetValue(datagram.From, out var peer)) return false;
        switch (datagram)
        {
            case InputDatagram input:
                var expected = peer.SeatCount * options.InputBytes;
                foreach (var t in input.Ticks)
                {
                    if (t.Length != expected) return false;
                }
                for (int i = 0; i < input.Ticks.Count; i++)
                {
                    var tick = (long)input.FirstTick + i;
                    if (tick < options.Delay || tick <= peer.Held || tick > peer.Held + ReceiveWindowTicks || tick > uint.MaxValue) continue;
                    peer.Inputs.TryAdd((uint)tick, input.Ticks[i].ToArray());
                }
                while (peer.Held < uint.MaxValue && peer.Inputs.ContainsKey((uint)(peer.Held + 1))) peer.Held++;
                Prune();
                return true;
            case AckDatagram ack:
                // Ignore acknowledgements of ticks this device has not sent (a hostile or confused peer).
                if (ack.Tick > Local.Held) return false;
                peer.AckedByPeer = Math.Max(peer.AckedByPeer, ack.Tick);
                return true;
            case StateDatagram state:
                if (!remoteStates.ContainsKey((state.From, state.Tick)) && remoteStates.Count >= StateHistory * peers.Count)
                {
                    var oldest = remoteStates.Keys.MinBy(k => k.Tick);
                    if (oldest.Tick > state.Tick) return true; // older than everything kept: nothing to compare
                    remoteStates.Remove(oldest);
                }
                remoteStates[(state.From, state.Tick)] = state.Hash;
                if (localStates.TryGetValue(state.Tick, out var mine) && mine != state.Hash && desyncTicks.Add(state.Tick)) desyncTick = state.Tick;
                return true;
            case PingDatagram ping:
                if (pongs.Count < 16) pongs.Enqueue((ping.From, new PongDatagram(tag, options.LocalPeer, ping.Nonce, ping.SentMs)));
                return true;
            case PongDatagram:
                return true;
            case QuitDatagram:
                peer.Quit = true;
                return true;
            default:
                return false;
        }
    }

    /// <summary>Records the game's own hash at a confirmed tick; returns the tick when a peer already sent a different one.</summary>
    public uint? SetLocalState(uint tick, ulong hash)
    {
        localStates[tick] = hash;
        while (localStates.Count > StateHistory) localStates.Remove(localStates.Keys.First());
        foreach (var ((_, t), theirs) in remoteStates)
        {
            if (t == tick && theirs != hash && desyncTicks.Add(tick)) return tick;
        }
        return null;
    }

    /// <summary>The datagrams to send now: for each remote peer, an INPUT with every unacknowledged local tick (oldest first, at most 32), an ACK and the latest STATE; then queued PONGs.</summary>
    public List<(byte To, PeerDatagram Datagram)> Outgoing()
    {
        var output = new List<(byte, PeerDatagram)>();
        var latestState = localStates.Count > 0 ? localStates.Last() : (KeyValuePair<uint, ulong>?)null;
        foreach (var peer in Remotes)
        {
            if (peer.Lost) continue;
            var first = Math.Max(peer.AckedByPeer + 1, options.Delay);
            if (first <= Local.Held)
            {
                var last = Math.Min(Local.Held, first + MaxResendTicks - 1);
                var ticks = new List<ReadOnlyMemory<byte>>((int)(last - first + 1));
                for (long t = first; t <= last; t++) ticks.Add(Local.Inputs[(uint)t]);
                output.Add((peer.Peer, new InputDatagram(tag, options.LocalPeer, (uint)first, ticks)));
            }
            if (peer.Held >= 0) output.Add((peer.Peer, new AckDatagram(tag, options.LocalPeer, (uint)peer.Held)));
            if (latestState is { } s) output.Add((peer.Peer, new StateDatagram(tag, options.LocalPeer, s.Key, s.Value)));
        }
        while (pongs.TryDequeue(out var pong)) output.Add((pong.To, pong.Pong));
        return output;
    }

    void Prune()
    {
        // Keep local inputs until every remote peer acknowledged them; keep everyone's inputs for a while
        // after confirmation so the game can still read them.
        var confirmed = ConfirmedTick;
        long minAck = Local.Held;
        foreach (var r in Remotes) if (!r.Lost) minAck = Math.Min(minAck, r.AckedByPeer);
        foreach (var p in peers.Values)
        {
            var keepFrom = Math.Min(confirmed, p == Local ? minAck : confirmed) - options.HistoryTicks;
            if (keepFrom <= 0 || p.Inputs.Count <= options.HistoryTicks) continue;
            foreach (var old in p.Inputs.Keys.Where(k => k < keepFrom).ToList()) p.Inputs.Remove(old);
        }
    }

    internal sealed class PeerTrack(byte peer, int seatCount, long held)
    {
        public byte Peer { get; } = peer;
        public int SeatCount { get; } = seatCount;
        /// <summary>The highest tick up to which every input of this peer is held (-1: none).</summary>
        public long Held { get; set; } = held;
        /// <summary>The highest local tick this remote peer acknowledged.</summary>
        public long AckedByPeer { get; set; } = held;
        public Dictionary<uint, byte[]> Inputs { get; } = [];
        public bool Quit { get; set; }
        public bool Disconnected { get; set; }
        public bool Lost => Quit || Disconnected;
    }
}

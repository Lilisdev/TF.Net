namespace TfNet.Peer.Domain;

/// <summary>What the ledger needs from the match (copied from <c>match.prepare</c> by the public options).</summary>
internal sealed record LedgerSettings(string Match, byte LocalPeer, IReadOnlyList<(byte Peer, IReadOnlyList<int> Seats)> Peers, int InputBytes, byte[] Neutral, int Delay, int HistoryTicks);

/// <summary>
/// The pure state of the §9 input exchange for one device: which inputs of which peer are held, what each
/// remote peer acknowledged, the confirmed tick, state hashes, pings and drops. It never predicts or
/// simulates: the game reads the inputs and does that itself. Not thread-safe; <c>TfNet.Peer.InputExchange</c> locks.
/// </summary>
internal sealed class InputLedger
{
    /// <summary>§9.1: an INPUT carries at most 32 ticks.</summary>
    public const int MaxTicksPerDatagram = 32;
    /// <summary>§9: every peer keeps at least the last 128 ticks of every peer, and drops ticks more than 128 past what it holds.</summary>
    public const int WindowTicks = 128;
    /// <summary>§9.1 ACK "none yet".</summary>
    public const uint NoTick = uint.MaxValue;
    /// <summary>A whole datagram, relay header included, is at most 1200 bytes; the relay header is 21 bytes.</summary>
    public const int MaxDatagramBytes = 1200 - 21;
    const int StateHistory = 32;
    const int OutstandingPings = 8;

    readonly LedgerSettings options;
    readonly uint tag;
    readonly byte[] neutral;
    readonly Dictionary<byte, PeerTrack> peers = [];
    readonly Dictionary<int, (byte Peer, int Index)> seatOwner = [];
    readonly SortedDictionary<uint, ulong> localStates = [];
    readonly Dictionary<(byte Peer, uint Tick), ulong> remoteStates = [];
    readonly HashSet<uint> desyncTicks = [];
    readonly Queue<(byte To, PongFrame Pong)> pongs = new();
    uint nextReadTick;
    bool quitPending;

    public InputLedger(LedgerSettings options)
    {
        this.options = options;
        tag = PeerDatagramCodec.TagOf(options.Match);
        neutral = options.Neutral;
        foreach (var peer in options.Peers)
        {
            // Ticks below delay read neutral for every seat, so they count as held from the start.
            var track = new PeerTrack(peer.Peer, peer.Seats.Count, options.Delay - 1L);
            peers.Add(peer.Peer, track);
            for (int i = 0; i < peer.Seats.Count; i++) seatOwner.Add(peer.Seats[i], (peer.Peer, i));
        }
        Local = peers[options.LocalPeer];
    }

    public PeerTrack Local { get; }
    public uint Tag => tag;
    public IEnumerable<PeerTrack> Remotes => peers.Values.Where(p => p.Peer != options.LocalPeer);
    public uint NextReadTick => nextReadTick;

    /// <summary>True once this device sent QUIT: it sends nothing more (§9.1).</summary>
    public bool Stopped { get; private set; }

    /// <summary>The highest tick for which every peer's input is known; -1 when none. A dropped peer whose history is complete counts as known.</summary>
    public long ConfirmedTick
    {
        get
        {
            long confirmed = long.MaxValue;
            foreach (var p in peers.Values)
            {
                if (p.Dropped && p.Held >= p.DropFrom - 1L) continue;
                confirmed = Math.Min(confirmed, p.Held);
            }
            return confirmed;
        }
    }

    public PeerTrack? Find(byte peer) => peers.GetValueOrDefault(peer);

    /// <summary>Bytes of one tick of <paramref name="peer"/>'s seats.</summary>
    int TickBytes(PeerTrack peer) => peer.SeatCount * options.InputBytes;

    /// <summary>How many ticks of this device's inputs fit one INPUT: at most 32, and the datagram within 1200 − 21 bytes.</summary>
    public int TicksPerDatagram => Math.Min(MaxTicksPerDatagram, (MaxDatagramBytes - PeerDatagramCodec.HeaderBytes - 5) / TickBytes(Local));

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

    /// <summary>The input of <paramref name="seat"/> at <paramref name="tick"/> when known: received, local, or neutral by rule (below delay, or from a drop's <c>from_tick</c>).</summary>
    public bool TryGetInput(uint tick, int seat, out ReadOnlyMemory<byte> input)
    {
        input = default;
        if (!seatOwner.TryGetValue(seat, out var owner)) return false;
        var track = peers[owner.Peer];
        var size = options.InputBytes;
        if (tick < (uint)options.Delay || (track.Dropped && tick >= track.DropFrom))
        {
            input = neutral;
            return true;
        }
        if (track.Inputs.TryGetValue(tick, out var all))
        {
            input = all.AsMemory(owner.Index * size, size);
            return true;
        }
        return false;
    }

    /// <summary>Applies one received datagram at <paramref name="nowMs"/>. False when it is dropped; <paramref name="desyncTick"/> is set when it reveals a desync.</summary>
    public bool Receive(PeerFrame datagram, uint nowMs, out uint? desyncTick)
    {
        desyncTick = null;
        if (datagram.From == options.LocalPeer || !peers.TryGetValue(datagram.From, out var peer) || peer.Dropped) return false;
        switch (datagram)
        {
            case InputFrame input:
                var expected = TickBytes(peer);
                if (input.Ticks.Count is 0 or > MaxTicksPerDatagram) return false;
                foreach (var t in input.Ticks)
                {
                    if (t.Length != expected) return false;
                }
                // Ticks more than 128 past what is held are dropped with their datagram (bounded memory).
                if ((long)input.FirstTick + input.Ticks.Count - 1 > peer.Held + WindowTicks) return false;
                for (int i = 0; i < input.Ticks.Count; i++)
                {
                    var tick = (long)input.FirstTick + i;
                    if (tick > uint.MaxValue || tick < options.Delay) continue;
                    if (Store(peer, (uint)tick, input.Ticks[i].Span) is { } conflict) desyncTick ??= conflict;
                }
                Advance(peer, long.MaxValue);
                Prune();
                return true;
            case AckFrame ack:
                if (ack.Tick == NoTick) return true; // none yet
                // An acknowledgement of a tick this device has not sent is dropped.
                if (ack.Tick > Local.Held) return false;
                peer.AckedByPeer = Math.Max(peer.AckedByPeer, ack.Tick);
                Prune();
                return true;
            case StateFrame state:
                if (!remoteStates.ContainsKey((state.From, state.Tick)) && remoteStates.Count >= StateHistory * peers.Count)
                {
                    var oldest = remoteStates.Keys.MinBy(k => k.Tick);
                    if (oldest.Tick > state.Tick) return true; // older than everything kept: nothing to compare
                    remoteStates.Remove(oldest);
                }
                remoteStates[(state.From, state.Tick)] = state.Hash;
                if (localStates.TryGetValue(state.Tick, out var mine) && mine != state.Hash && desyncTicks.Add(state.Tick))
                {
                    desyncTick = state.Tick;
                    quitPending = true;
                }
                return true;
            case PingFrame ping:
                if (pongs.Count < 16) pongs.Enqueue((ping.From, new PongFrame(tag, options.LocalPeer, ping.Nonce, ping.SentMs)));
                return true;
            case PongFrame pong:
                // Only an echo of an outstanding PING gives a round-trip time.
                var index = peer.Pings.FindIndex(p => p.Nonce == pong.Nonce && p.SentMs == pong.SentMs);
                if (index >= 0)
                {
                    peer.RoundTripMs = unchecked(nowMs - pong.SentMs);
                    peer.Pings.RemoveAt(index);
                }
                return true;
            case QuitFrame quit:
                peer.QuitReason = quit.Reason;
                return true;
            default:
                return false;
        }
    }

    /// <summary>Stores one tick of <paramref name="peer"/>; returns the tick when it conflicts with held bytes (a desync).</summary>
    uint? Store(PeerTrack peer, uint tick, ReadOnlySpan<byte> bytes)
    {
        if (peer.Inputs.TryGetValue(tick, out var held))
        {
            if (bytes.SequenceEqual(held)) return null; // an equal repeat is ignored
            if (!desyncTicks.Add(tick)) return null;
            quitPending = true;
            return tick;
        }
        if (tick <= peer.Held) return null; // held once and pruned: too old to compare
        peer.Inputs[tick] = bytes.ToArray();
        return null;
    }

    static void Advance(PeerTrack peer, long limit)
    {
        while (peer.Held < Math.Min(uint.MaxValue, limit) && peer.Inputs.ContainsKey((uint)(peer.Held + 1))) peer.Held++;
    }

    /// <summary>Records the game's own hash at a confirmed tick; returns the tick when a peer already sent a different one.</summary>
    public uint? SetLocalState(uint tick, ulong hash)
    {
        localStates[tick] = hash;
        while (localStates.Count > StateHistory) localStates.Remove(localStates.Keys.First());
        foreach (var ((_, t), theirs) in remoteStates)
        {
            if (t == tick && theirs != hash && desyncTicks.Add(tick))
            {
                quitPending = true;
                return tick;
            }
        }
        return null;
    }

    /// <summary>
    /// §9.2 <c>match.drop</c>: fills what is missing of <paramref name="peer"/> from <paramref name="inputs"/> (ticks from
    /// <paramref name="firstTick"/>, INPUT-body layout), forgets its ticks from <paramref name="fromTick"/> on (they read
    /// neutral) and stops exchanging with it. False when a tick before <paramref name="fromTick"/> is still missing.
    /// </summary>
    public bool ApplyDrop(PeerTrack peer, uint fromTick, uint firstTick, ReadOnlySpan<byte> inputs, out uint? desyncTick)
    {
        desyncTick = null;
        var size = TickBytes(peer);
        for (int i = 0; i * size < inputs.Length; i++)
        {
            var tick = (long)firstTick + i;
            if (tick >= fromTick) break;
            if (tick < options.Delay) continue;
            if (Store(peer, (uint)tick, inputs.Slice(i * size, size)) is { } conflict) desyncTick ??= conflict;
        }
        foreach (var late in peer.Inputs.Keys.Where(k => k >= fromTick).ToList()) peer.Inputs.Remove(late);
        if (peer.Held >= fromTick) peer.Held = fromTick - 1L;
        Advance(peer, fromTick - 1L);
        peer.Dropped = true;
        peer.DropFrom = fromTick;
        peer.Pings.Clear();
        Prune();
        return peer.Held >= fromTick - 1L;
    }

    /// <summary>What <c>match.peer_silent</c> needs: the highest contiguous tick held from <paramref name="peer"/> (<see cref="NoTick"/> when none) and its ticks <c>held − 127 … held</c> (those ≥ 0) in INPUT-body layout.</summary>
    public (uint Held, byte[] Inputs) SilentReport(PeerTrack peer)
    {
        if (peer.Held < 0) return (NoTick, []);
        var size = TickBytes(peer);
        var from = Math.Max(0, peer.Held - (WindowTicks - 1));
        var bytes = new List<byte>((int)(peer.Held - from + 1) * size);
        for (var t = from; t <= peer.Held; t++)
        {
            if (t < options.Delay)
            {
                for (int s = 0; s < peer.SeatCount; s++) bytes.AddRange(neutral);
            }
            else if (peer.Inputs.TryGetValue((uint)t, out var held)) bytes.AddRange(held);
            else
            {
                bytes.Clear(); // pruned: report only the contiguous ticks still kept
                from = t + 1;
            }
        }
        return ((uint)peer.Held, bytes.ToArray());
    }

    /// <summary>A PING to <paramref name="peer"/>, remembered as outstanding.</summary>
    public PingFrame Ping(PeerTrack peer, uint nonce, uint nowMs)
    {
        if (peer.Pings.Count >= OutstandingPings) peer.Pings.RemoveAt(0);
        peer.Pings.Add((nonce, nowMs));
        return new PingFrame(tag, options.LocalPeer, nonce, nowMs);
    }

    /// <summary>QUIT for every remote peer still in the match; this device then sends nothing more.</summary>
    public List<(byte To, PeerFrame Datagram)> Quit(byte reason)
    {
        var output = new List<(byte, PeerFrame)>();
        if (Stopped) return output;
        foreach (var peer in Remotes)
        {
            if (!peer.Dropped) output.Add((peer.Peer, new QuitFrame(tag, options.LocalPeer, reason)));
        }
        Stopped = true;
        quitPending = false;
        return output;
    }

    /// <summary>
    /// The datagrams to send now: for each remote peer still in the match, an INPUT with the oldest unacknowledged
    /// local ticks (as many as fit), an ACK and the latest STATE; then queued PONGs. After a desync: QUIT(2) once, then nothing.
    /// </summary>
    public List<(byte To, PeerFrame Datagram)> Outgoing()
    {
        if (Stopped) return [];
        if (quitPending) return Quit(2);
        var output = new List<(byte, PeerFrame)>();
        var latestState = localStates.Count > 0 ? localStates.Last() : (KeyValuePair<uint, ulong>?)null;
        var perDatagram = TicksPerDatagram;
        foreach (var peer in Remotes)
        {
            if (peer.Dropped) continue;
            var first = Math.Max(peer.AckedByPeer + 1, options.Delay);
            if (first <= Local.Held)
            {
                var last = Math.Min(Local.Held, first + perDatagram - 1);
                var ticks = new List<ReadOnlyMemory<byte>>((int)(last - first + 1));
                for (long t = first; t <= last; t++) ticks.Add(Local.Inputs[(uint)t]);
                output.Add((peer.Peer, new InputFrame(tag, options.LocalPeer, (uint)first, ticks)));
            }
            output.Add((peer.Peer, new AckFrame(tag, options.LocalPeer, peer.Held >= 0 ? (uint)peer.Held : NoTick)));
            if (latestState is { } s) output.Add((peer.Peer, new StateFrame(tag, options.LocalPeer, s.Key, s.Value)));
        }
        while (pongs.TryDequeue(out var pong)) output.Add((pong.To, pong.Pong));
        return output;
    }

    void Prune()
    {
        // Keep every peer's inputs for at least HistoryTicks (≥ 128) ticks up to the confirmed tick, and this
        // device's own inputs until every remote peer still in the match acknowledged them.
        var confirmed = Math.Min(ConfirmedTick, Local.Held);
        long minAck = Local.Held;
        foreach (var r in Remotes)
        {
            if (!r.Dropped) minAck = Math.Min(minAck, r.AckedByPeer);
        }
        foreach (var p in peers.Values)
        {
            var keepFrom = Math.Min(confirmed, p == Local ? minAck : confirmed) - options.HistoryTicks + 1;
            if (keepFrom <= 0 || p.Inputs.Count <= options.HistoryTicks) continue;
            foreach (var old in p.Inputs.Keys.Where(k => k < keepFrom).ToList()) p.Inputs.Remove(old);
        }
    }

    internal sealed class PeerTrack(byte peer, int seatCount, long held)
    {
        public byte Peer { get; } = peer;
        public int SeatCount { get; } = seatCount;
        /// <summary>The highest tick up to which every input of this peer is held, contiguously (-1: none).</summary>
        public long Held { get; set; } = held;
        /// <summary>The highest local tick this remote peer acknowledged.</summary>
        public long AckedByPeer { get; set; } = held;
        public Dictionary<uint, byte[]> Inputs { get; } = [];
        /// <summary>The reason of the QUIT this peer sent, or null.</summary>
        public byte? QuitReason { get; set; }
        /// <summary>Dropped by <c>match.drop</c>: from <see cref="DropFrom"/> on its seats read neutral.</summary>
        public bool Dropped { get; set; }
        public uint DropFrom { get; set; }
        public List<(uint Nonce, uint SentMs)> Pings { get; } = [];
        public uint? RoundTripMs { get; set; }
    }
}

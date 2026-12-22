using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using TfNet.Peer;
using Xunit;

namespace TfNet.Peer.Tests;

/// <summary>A clock the test moves by hand.</summary>
public sealed class ManualTimeProvider : TimeProvider
{
    long ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref ticks);
    public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero).AddTicks(GetTimestamp());
    public void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
}

public sealed class InputExchangeTests
{
    const string Match = "BwcHBwcHBwcHBwcHBwcHBw";
    static readonly InputPeer[] Peers = [new(0, [0, 1]), new(1, [2])];

    static readonly byte[] Neutral = [0x7F, 0x80];

    static InputExchange Create(byte local, int delay = 2, ManualTimeProvider? time = null, int stateEvery = 4) => new(new InputExchangeOptions
    {
        Match = Match,
        LocalPeer = local,
        Peers = Peers,
        InputBytes = 2,
        Neutral = Neutral,
        Delay = delay,
        StateEvery = stateEvery,
        TimeProvider = time ?? new ManualTimeProvider(),
    });

    static byte[] Inputs(int seats, byte value) => Enumerable.Repeat(value, seats * 2).ToArray();

    static int Deliver(InputExchange from, InputExchange to, Func<OutgoingDatagram, bool>? keep = null)
    {
        var n = 0;
        foreach (var d in from.TakeOutgoing())
        {
            if (keep is not null && !keep(d)) continue;
            Assert.True(to.Receive(d.Bytes.Span));
            n++;
        }
        return n;
    }

    static List<T> Decode<T>(IEnumerable<OutgoingDatagram> datagrams) where T : PeerDatagram =>
        datagrams.Select(d => PeerDatagrams.TryRead(d.Bytes.Span, MatchTag.Of(Match), out var x) ? x : null).OfType<T>().ToList();

    [Fact]
    public void Local_inputs_apply_delay_ticks_after_they_are_read()
    {
        var a = Create(0, delay: 2);
        Assert.Equal(2u, a.AddLocalInputs(Inputs(2, 7)));
        Assert.Equal(3u, a.AddLocalInputs(Inputs(2, 8)));
        // Ticks before the delay read input.neutral for every seat.
        Assert.True(a.TryGetInput(0, 2, out var neutral));
        Assert.Equal(Neutral, neutral.ToArray());
        Assert.True(a.TryGetInput(1, 0, out neutral));
        Assert.Equal(Neutral, neutral.ToArray());
        Assert.True(a.TryGetInput(2, 1, out var mine));
        Assert.Equal(new byte[] { 7, 7 }, mine.ToArray());
        // The remote seat at tick 2 is unknown until its INPUT arrives: the game predicts it.
        Assert.False(a.TryGetInput(2, 2, out _));
        Assert.Equal(1, a.ConfirmedTick);
    }

    [Fact]
    public void Inputs_are_exchanged_and_confirmed()
    {
        var a = Create(0);
        var b = Create(1);
        for (byte t = 0; t < 5; t++)
        {
            a.AddLocalInputs(Inputs(2, (byte)(10 + t)));
            b.AddLocalInputs(Inputs(1, (byte)(20 + t)));
        }
        Deliver(a, b);
        Deliver(b, a);
        Assert.Equal(6, a.ConfirmedTick);
        Assert.Equal(6, b.ConfirmedTick);
        Assert.True(b.TryGetInput(4, 1, out var fromA));
        Assert.Equal(new byte[] { 12, 12 }, fromA.ToArray());
        Assert.True(a.TryGetInput(6, 2, out var fromB));
        Assert.Equal(new byte[] { 24, 24 }, fromB.ToArray());
        Assert.Equal(6, a.ReceivedTick(1));
    }

    [Fact]
    public void Unacknowledged_inputs_are_resent_until_acked()
    {
        var a = Create(0);
        var b = Create(1);
        a.AddLocalInputs(Inputs(2, 1));
        a.AddLocalInputs(Inputs(2, 2));
        _ = a.TakeOutgoing(); // lost on the way
        a.AddLocalInputs(Inputs(2, 3));
        var input = Assert.Single(Decode<InputDatagram>(a.TakeOutgoing()));
        Assert.Equal(2u, input.FirstTick);
        Assert.Equal(3, input.Ticks.Count);

        Deliver(a, b);
        Deliver(b, a); // carries ACK 4
        a.AddLocalInputs(Inputs(2, 4));
        input = Assert.Single(Decode<InputDatagram>(a.TakeOutgoing()));
        Assert.Equal(5u, input.FirstTick);
        Assert.Single(input.Ticks);
    }

    [Fact]
    public void Resend_window_is_at_most_32_ticks_oldest_first()
    {
        var a = Create(0, delay: 0);
        for (int t = 0; t < 40; t++) a.AddLocalInputs(Inputs(2, (byte)t));
        var input = Assert.Single(Decode<InputDatagram>(a.TakeOutgoing()));
        Assert.Equal(0u, input.FirstTick);
        Assert.Equal(32, input.Ticks.Count);
        Assert.Equal(31, input.Ticks[31].Span[0]);
    }

    [Fact]
    public void Ack_reports_the_highest_contiguous_tick_held()
    {
        var a = Create(0, delay: 0);
        var b = Create(1, delay: 0);
        for (int t = 0; t < 3; t++) a.AddLocalInputs(Inputs(2, 1));
        Deliver(a, b);
        var ack = Assert.Single(Decode<AckDatagram>(b.TakeOutgoing()));
        Assert.Equal(2u, ack.Tick);
        // An ACK beyond what was sent is ignored.
        var tag = MatchTag.Of(Match);
        Assert.False(a.Receive(PeerDatagrams.Write(new AckDatagram(tag, 1, 1000))));
    }

    [Fact]
    public void Inputs_with_a_gap_are_held_but_not_confirmed()
    {
        var b = Create(1, delay: 0);
        var tag = MatchTag.Of(Match);
        Assert.True(b.Receive(PeerDatagrams.Write(new InputDatagram(tag, 0, 2, [Inputs(2, 9)]))));
        Assert.Equal(-1, b.ReceivedTick(0));
        Assert.True(b.TryGetInput(2, 0, out _));
        // ACK is the highest contiguous tick: with ticks 0 and 1 missing, none yet.
        Assert.Equal(0xFFFFFFFFu, Assert.Single(Decode<AckDatagram>(b.TakeOutgoing())).Tick);
        Assert.True(b.Receive(PeerDatagrams.Write(new InputDatagram(tag, 0, 0, [Inputs(2, 1)]))));
        Assert.Equal(0u, Assert.Single(Decode<AckDatagram>(b.TakeOutgoing())).Tick);
        Assert.True(b.Receive(PeerDatagrams.Write(new InputDatagram(tag, 0, 0, [Inputs(2, 1), Inputs(2, 2)]))));
        Assert.Equal(2, b.ReceivedTick(0));
        Assert.Equal(2u, Assert.Single(Decode<AckDatagram>(b.TakeOutgoing())).Tick);
    }

    [Fact]
    public void Datagrams_of_another_match_or_wrong_size_are_dropped()
    {
        var b = Create(1);
        var other = MatchTag.Of("AAAAAAAAAAAAAAAAAAAAAA");
        Assert.False(b.Receive(PeerDatagrams.Write(new InputDatagram(other, 0, 2, [Inputs(2, 1)]))));
        var tag = MatchTag.Of(Match);
        Assert.False(b.Receive(PeerDatagrams.Write(new InputDatagram(tag, 0, 2, [Inputs(1, 1)])))); // 1 seat, not 2
        Assert.False(b.Receive(PeerDatagrams.Write(new InputDatagram(tag, 9, 2, [Inputs(2, 1)])))); // unknown peer
        Assert.False(b.Receive(new byte[] { 2, 1, 0, 0, 0, 0, 0 })); // version 2
        Assert.False(b.Receive([]));
        Assert.Equal(-1 + 2, b.ReceivedTick(0));
        Assert.False(b.Receive(PeerDatagrams.Write(new InputDatagram(tag, 1, 2, [Inputs(1, 1)])))); // from itself
    }

    [Fact]
    public void Different_state_hashes_raise_desync_once()
    {
        var a = Create(0, stateEvery: 4);
        var b = Create(1, stateEvery: 4);
        for (int t = 0; t < 4; t++)
        {
            a.AddLocalInputs(Inputs(2, 1));
            b.AddLocalInputs(Inputs(1, 1));
        }
        Deliver(a, b);
        Deliver(b, a);
        Assert.True(a.IsStateDue(4));
        var desyncs = new List<uint>();
        b.Desync += desyncs.Add;
        a.SetStateHash(4, 0x1111);
        b.SetStateHash(4, 0x2222);
        Deliver(a, b);
        Deliver(a, b);
        Assert.Equal([4u], desyncs);
    }

    [Fact]
    public void Equal_state_hashes_raise_no_desync()
    {
        var a = Create(0, stateEvery: 4);
        var b = Create(1, stateEvery: 4);
        for (int t = 0; t < 4; t++)
        {
            a.AddLocalInputs(Inputs(2, 1));
            b.AddLocalInputs(Inputs(1, 1));
        }
        Deliver(a, b);
        Deliver(b, a);
        var desyncs = 0;
        a.Desync += _ => desyncs++;
        b.Desync += _ => desyncs++;
        b.SetStateHash(4, 0xABCDEF);
        Deliver(b, a);
        a.SetStateHash(4, 0xABCDEF);
        Deliver(a, b);
        Assert.Equal(0, desyncs);
        Assert.Throws<InvalidOperationException>(() => a.SetStateHash(400, 1));
    }

    [Fact]
    public void Silent_peer_is_interrupted_after_2_s_and_reported_after_15_s()
    {
        var time = new ManualTimeProvider();
        var a = Create(0, delay: 0, time: time);
        var b = Create(1, delay: 0, time: time);
        for (int t = 0; t < 200; t++)
        {
            a.AddLocalInputs(Inputs(2, 1));
            b.AddLocalInputs(Inputs(1, (byte)t));
            Deliver(a, b);
            Deliver(b, a);
        }
        Assert.Equal(199, a.ReceivedTick(1));
        var changes = new List<(byte, PeerLinkStatus)>();
        var reports = new List<PeerSilentReport>();
        a.PeerStatusChanged += (p, s) => changes.Add((p, s));
        a.PeerSilent += reports.Add;
        time.Advance(TimeSpan.FromMilliseconds(1999));
        _ = a.TakeOutgoing();
        Assert.Equal(PeerLinkStatus.Connected, a.StatusOf(1));
        time.Advance(TimeSpan.FromMilliseconds(1));
        _ = a.TakeOutgoing();
        Assert.Equal(PeerLinkStatus.Interrupted, a.StatusOf(1));
        time.Advance(TimeSpan.FromMilliseconds(12_999));
        _ = a.TakeOutgoing();
        Assert.Empty(reports);
        time.Advance(TimeSpan.FromMilliseconds(1));
        var stillSending = a.TakeOutgoing(); // an interrupted or silent peer still gets resends
        Assert.NotEmpty(Decode<AckDatagram>(stillSending));
        Assert.Equal(PeerLinkStatus.Silent, a.StatusOf(1));
        Assert.Equal([((byte)1, PeerLinkStatus.Interrupted), ((byte)1, PeerLinkStatus.Silent)], changes);
        var report = Assert.Single(reports);
        Assert.Equal((Match, (byte)1, 199u), (report.Match, report.Peer, report.Held));
        // Ticks held − 127 … held, one seat of 2 bytes each, as in an INPUT body.
        Assert.Equal(128 * 2, report.Inputs.Length);
        Assert.Equal((byte)72, report.Inputs.Span[0]);
        Assert.Equal((byte)199, report.Inputs.Span[^1]);
        // A peer that comes back is connected again; nothing else is needed.
        Deliver(b, a);
        Assert.Equal(PeerLinkStatus.Connected, a.StatusOf(1));
    }

    [Fact]
    public void Silent_report_of_a_short_match_starts_at_tick_zero()
    {
        var time = new ManualTimeProvider();
        var a = Create(0, delay: 2, time: time);
        var b = Create(1, delay: 2, time: time);
        b.AddLocalInputs(Inputs(1, 9));
        Deliver(b, a);
        PeerSilentReport? report = null;
        a.PeerSilent += r => report = r;
        time.Advance(TimeSpan.FromSeconds(15));
        _ = a.TakeOutgoing();
        Assert.NotNull(report);
        Assert.Equal(2u, report!.Held);
        Assert.Equal([.. Neutral, .. Neutral, 9, 9], report.Inputs.ToArray()); // ticks 0, 1 (neutral) and 2
    }

    [Fact]
    public void Match_drop_fills_missing_ticks_then_reads_neutral()
    {
        var a = Create(0, delay: 0);
        var tag = MatchTag.Of(Match);
        Assert.True(a.Receive(PeerDatagrams.Write(new InputDatagram(tag, 1, 0, [Inputs(1, 1), Inputs(1, 2)]))));
        Assert.Equal(1, a.ReceivedTick(1));
        // The server reports ticks 1..3 from the peer that held most; from tick 4 the seat reads neutral.
        Assert.True(a.ApplyDrop(1, 4, 1, [2, 2, 3, 3, 4, 4]));
        Assert.Equal(PeerLinkStatus.Dropped, a.StatusOf(1));
        Assert.True(a.TryGetInput(3, 2, out var filled));
        Assert.Equal(new byte[] { 4, 4 }, filled.ToArray());
        Assert.True(a.TryGetInput(4, 2, out var neutral));
        Assert.Equal(Neutral, neutral.ToArray());
        Assert.True(a.TryGetInput(500, 2, out neutral));
        Assert.Equal(Neutral, neutral.ToArray());
        // No more datagrams to or from a dropped peer.
        Assert.DoesNotContain(a.TakeOutgoing(), d => d.To == 1);
        Assert.False(a.Receive(PeerDatagrams.Write(new InputDatagram(tag, 1, 2, [Inputs(1, 3)]))));
        for (int t = 0; t < 10; t++) a.AddLocalInputs(Inputs(2, 5));
        Assert.Equal(9, a.ConfirmedTick);
    }

    [Fact]
    public void Match_drop_that_leaves_a_gap_before_from_tick_asks_for_history_reject()
    {
        var a = Create(0, delay: 0);
        var tag = MatchTag.Of(Match);
        Assert.True(a.Receive(PeerDatagrams.Write(new InputDatagram(tag, 1, 0, [Inputs(1, 1)]))));
        // Tick 1 is missing and the drop's inputs start at tick 2.
        Assert.False(a.ApplyDrop(1, 4, 2, [3, 3, 4, 4]));
        Assert.False(a.TryGetInput(1, 2, out _));
        Assert.True(a.TryGetInput(4, 2, out _));
    }

    [Fact]
    public void Conflicting_input_for_a_held_tick_is_a_desync_and_sends_quit_2()
    {
        var a = Create(0, delay: 0);
        var b = Create(1, delay: 0);
        var tag = MatchTag.Of(Match);
        var desyncs = new List<uint>();
        a.Desync += desyncs.Add;
        Assert.True(a.Receive(PeerDatagrams.Write(new InputDatagram(tag, 1, 0, [Inputs(1, 1), Inputs(1, 2)]))));
        Assert.True(a.Receive(PeerDatagrams.Write(new InputDatagram(tag, 1, 0, [Inputs(1, 1), Inputs(1, 2)])))); // equal repeat: ignored
        Assert.Empty(desyncs);
        Assert.True(a.Receive(PeerDatagrams.Write(new InputDatagram(tag, 1, 1, [Inputs(1, 9)]))));
        Assert.Equal([1u], desyncs);
        var quit = Assert.Single(Decode<QuitDatagram>(a.TakeOutgoing()));
        Assert.Equal((byte)QuitReason.Desync, quit.Reason);
        Assert.Empty(a.TakeOutgoing()); // the sender stops sending
        Assert.True(b.Receive(PeerDatagrams.Write(quit)));
        Assert.Equal(QuitReason.Desync, b.QuitReasonOf(0));
    }

    [Fact]
    public void State_desync_also_sends_quit_2()
    {
        var a = Create(0, stateEvery: 4);
        var b = Create(1, stateEvery: 4);
        for (int t = 0; t < 4; t++)
        {
            a.AddLocalInputs(Inputs(2, 1));
            b.AddLocalInputs(Inputs(1, 1));
        }
        Deliver(a, b);
        Deliver(b, a);
        a.SetStateHash(4, 1);
        b.SetStateHash(4, 2);
        Deliver(a, b);
        var quit = Assert.Single(Decode<QuitDatagram>(b.TakeOutgoing()));
        Assert.Equal((byte)2, quit.Reason);
    }

    [Fact]
    public void Quit_reasons_are_1_2_3()
    {
        Assert.Equal([1, 2, 3], new[] { QuitReason.Leaving, QuitReason.Desync, QuitReason.Error }.Select(r => (int)r));
        var a = Create(0);
        var quit = Assert.Single(Decode<QuitDatagram>(a.Quit(QuitReason.Leaving)));
        Assert.Equal((byte)1, quit.Reason);
        Assert.Empty(a.TakeOutgoing());
    }

    [Fact]
    public void Pong_counts_only_when_it_echoes_an_outstanding_ping()
    {
        var time = new ManualTimeProvider();
        var a = Create(0, time: time);
        var b = Create(1, time: time);
        var tag = MatchTag.Of(Match);
        Assert.True(a.Receive(PeerDatagrams.Write(new PongDatagram(tag, 1, 12345, 0)))); // no such PING
        Assert.Null(a.RoundTripTime(1));
        var ping = Assert.Single(Decode<PingDatagram>(a.TakeOutgoing()));
        Assert.True(b.Receive(PeerDatagrams.Write(ping)));
        time.Advance(TimeSpan.FromMilliseconds(40));
        var pong = Assert.Single(Decode<PongDatagram>(b.TakeOutgoing().Where(d => d.To == 0)));
        Assert.Equal((ping.Nonce, ping.SentMs), (pong.Nonce, pong.SentMs)); // PONG echoes the body
        Assert.True(a.Receive(PeerDatagrams.Write(pong)));
        Assert.Equal(TimeSpan.FromMilliseconds(40), a.RoundTripTime(1));
        Assert.Empty(Decode<PingDatagram>(a.TakeOutgoing())); // next PING after PingInterval
    }

    [Fact]
    public void Ack_is_none_yet_until_a_tick_is_held()
    {
        var b = Create(1, delay: 0);
        var ack = Assert.Single(Decode<AckDatagram>(b.TakeOutgoing()));
        Assert.Equal(0xFFFFFFFFu, ack.Tick);
        var a = Create(0, delay: 0);
        a.AddLocalInputs(Inputs(2, 1));
        Assert.True(a.Receive(PeerDatagrams.Write(ack)));
        Assert.Equal(0u, Assert.Single(Decode<InputDatagram>(a.TakeOutgoing())).FirstTick); // nothing acknowledged
    }

    [Fact]
    public void Inputs_are_kept_for_128_ticks_and_far_future_ticks_are_dropped()
    {
        var a = Create(0, delay: 0);
        var b = Create(1, delay: 0);
        for (int t = 0; t < 300; t++)
        {
            a.AddLocalInputs(Inputs(2, (byte)t));
            b.AddLocalInputs(Inputs(1, (byte)t));
            Deliver(a, b);
            Deliver(b, a);
        }
        Assert.Equal(299, a.ConfirmedTick);
        // The last 128 ticks of every peer, own included, stay readable.
        Assert.True(a.TryGetInput(172, 0, out var own));
        Assert.Equal((byte)172, own.Span[0]);
        Assert.True(a.TryGetInput(172, 2, out var theirs));
        Assert.Equal((byte)172, theirs.Span[0]);
        var tag = MatchTag.Of(Match);
        // Held is 299: tick 427 is 128 past it and kept, tick 428 is dropped with its datagram.
        Assert.True(a.Receive(PeerDatagrams.Write(new InputDatagram(tag, 1, 427, [Inputs(1, 1)]))));
        Assert.False(a.Receive(PeerDatagrams.Write(new InputDatagram(tag, 1, 428, [Inputs(1, 1)]))));
        Assert.True(a.TryGetInput(427, 2, out _));
        Assert.False(a.TryGetInput(428, 2, out _));
    }

    [Fact]
    public void Datagrams_with_count_0_or_over_32_are_dropped()
    {
        var b = Create(1, delay: 0);
        var tag = MatchTag.Of(Match);
        byte[] Raw(int count, int ticks)
        {
            var bytes = new byte[7 + 5 + ticks * 4];
            bytes[0] = 1; bytes[1] = 1; bytes[6] = 0;
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(2), tag.Value);
            bytes[11] = (byte)count;
            return bytes;
        }
        Assert.False(b.Receive(Raw(0, 1)));
        Assert.False(b.Receive(Raw(33, 33)));
        Assert.True(b.Receive(Raw(32, 32)));
        Assert.False(b.Receive(Raw(2, 3))); // body length is not count × seats × input_bytes
        Assert.Throws<ArgumentException>(() => PeerDatagrams.Write(new InputDatagram(tag, 0, 0, Enumerable.Repeat((ReadOnlyMemory<byte>)new byte[4], 33).ToList())));
    }

    [Fact]
    public void Resend_is_oldest_first_and_fits_one_relayed_datagram()
    {
        // 4 seats × 64 bytes = 256 bytes a tick: (1179 − 12) / 256 = 4 ticks per INPUT.
        var a = new InputExchange(new InputExchangeOptions
        {
            Match = Match, LocalPeer = 0, Peers = [new(0, [0, 1, 2, 3]), new(1, [4])], InputBytes = 64, Neutral = new byte[64],
            TimeProvider = new ManualTimeProvider(),
        });
        for (int t = 0; t < 10; t++) a.AddLocalInputs(Enumerable.Repeat((byte)t, 256).ToArray());
        var outgoing = a.TakeOutgoing();
        var input = Assert.Single(Decode<InputDatagram>(outgoing));
        Assert.Equal(0u, input.FirstTick);
        Assert.Equal(4, input.Ticks.Count);
        Assert.All(outgoing, d => Assert.True(d.Bytes.Length <= 1200 - 21));
        Assert.Throws<ArgumentException>(() => new InputExchange(new InputExchangeOptions
        {
            Match = Match, LocalPeer = 0, Peers = [new(0, Enumerable.Range(0, 19).ToList()), new(1, [40])], InputBytes = 64, Neutral = new byte[64],
        })); // 19 × 64 = 1216 bytes: one tick cannot fit
    }

    [Fact]
    public void Ping_is_answered_with_pong()
    {
        var b = Create(1);
        var tag = MatchTag.Of(Match);
        Assert.True(b.Receive(PeerDatagrams.Write(new PingDatagram(tag, 0, 77, 1234))));
        var pong = Assert.Single(Decode<PongDatagram>(b.TakeOutgoing()));
        Assert.Equal((77u, 1234u, (byte)1), (pong.Nonce, pong.SentMs, pong.From));
    }

    [Fact]
    public void Options_are_validated()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new InputExchange(new InputExchangeOptions { Match = Match, LocalPeer = 0, Peers = Peers, InputBytes = 0, Neutral = Array.Empty<byte>() }));
        Assert.Throws<ArgumentException>(() => new InputExchange(new InputExchangeOptions { Match = Match, LocalPeer = 5, Peers = Peers, InputBytes = 2, Neutral = Neutral }));
        Assert.Throws<ArgumentException>(() => new InputExchange(new InputExchangeOptions { Match = Match, LocalPeer = 0, Peers = [new(0, [0]), new(1, [0])], InputBytes = 2, Neutral = Neutral }));
        Assert.Throws<ArgumentException>(() => new InputExchange(new InputExchangeOptions { Match = Match, LocalPeer = 0, Peers = Peers, InputBytes = 2, Neutral = new byte[3] }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new InputExchange(new InputExchangeOptions { Match = Match, LocalPeer = 0, Peers = Peers, InputBytes = 2, Neutral = Neutral, HistoryTicks = 127 }));
        Assert.Throws<ArgumentException>(() => Create(0).AddLocalInputs(new byte[3]));
    }

    [Theory]
    [InlineData(PeerDatagramType.Ack, "01020102030407000000ff")]
    [InlineData(PeerDatagramType.State, "0103010203040700000040000000000000abcd")]
    [InlineData(PeerDatagramType.Ping, "010401020304070000000100000002")]
    [InlineData(PeerDatagramType.Pong, "010501020304070000000100000002")]
    [InlineData(PeerDatagramType.Quit, "0106010203040703")]
    public void Datagrams_round_trip_big_endian(PeerDatagramType type, string hex)
    {
        var tag = new MatchTag(0x01020304);
        PeerDatagram datagram = type switch
        {
            PeerDatagramType.Ack => new AckDatagram(tag, 7, 255),
            PeerDatagramType.State => new StateDatagram(tag, 7, 64, 0xABCD),
            PeerDatagramType.Ping => new PingDatagram(tag, 7, 1, 2),
            PeerDatagramType.Pong => new PongDatagram(tag, 7, 1, 2),
            _ => new QuitDatagram(tag, 7, 3),
        };
        var bytes = PeerDatagrams.Write(datagram);
        Assert.Equal(hex, Convert.ToHexStringLower(bytes));
        Assert.True(PeerDatagrams.TryRead(bytes, tag, out var read));
        Assert.Equal(datagram, read);
        // One byte more or less is a bad length.
        Assert.False(PeerDatagrams.TryRead(bytes[..^1], tag, out _));
        Assert.False(PeerDatagrams.TryRead([.. bytes, 0], tag, out _));
    }

    [Fact]
    public void Unknown_type_and_oversize_datagrams_are_dropped()
    {
        var tag = new MatchTag(0x01020304);
        Assert.False(PeerDatagrams.TryRead(Convert.FromHexString("0107010203040700"), tag, out _));
        var huge = new byte[1201];
        huge[0] = 1; huge[1] = 6;
        BinaryPrimitives.WriteUInt32BigEndian(huge.AsSpan(2), tag.Value);
        Assert.False(PeerDatagrams.TryRead(huge, tag, out _));
        Assert.Throws<ArgumentException>(() => PeerDatagrams.Write(new InputDatagram(tag, 0, 0, [new byte[600], new byte[600]])));
    }

    [Fact]
    public async Task Exchange_runs_over_real_udp_sockets()
    {
        using var sa = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var sb = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var a = Create(0, delay: 1);
        var b = Create(1, delay: 1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        for (int t = 0; t < 10; t++)
        {
            a.AddLocalInputs(Inputs(2, (byte)t));
            b.AddLocalInputs(Inputs(1, (byte)(100 + t)));
            foreach (var d in a.TakeOutgoing()) await sa.SendAsync(d.Bytes, (IPEndPoint)sb.Client.LocalEndPoint!, timeout.Token);
            foreach (var d in b.TakeOutgoing()) await sb.SendAsync(d.Bytes, (IPEndPoint)sa.Client.LocalEndPoint!, timeout.Token);
            while (b.ReceivedTick(0) < t + 1) Assert.True(b.Receive((await sb.ReceiveAsync(timeout.Token)).Buffer));
            while (a.ReceivedTick(1) < t + 1) Assert.True(a.Receive((await sa.ReceiveAsync(timeout.Token)).Buffer));
        }
        Assert.Equal(10, a.ConfirmedTick);
        Assert.True(a.TryGetInput(10, 2, out var last));
        Assert.Equal(109, last.Span[0]);
    }
}

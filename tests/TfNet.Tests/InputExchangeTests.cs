using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using TfNet.Input;
using Xunit;

namespace TfNet.Tests;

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

    static InputExchange Create(byte local, int delay = 2, ManualTimeProvider? time = null, int stateEvery = 4) => new(new InputExchangeOptions
    {
        Match = Match,
        LocalPeer = local,
        Peers = Peers,
        InputBytes = 2,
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
        // Ticks before the delay read the neutral input for every seat.
        Assert.True(a.TryGetInput(0, 2, out var neutral));
        Assert.Equal(new byte[2], neutral.ToArray());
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
        Assert.True(b.Receive(PeerDatagrams.Write(new InputDatagram(tag, 0, 0, [Inputs(2, 1), Inputs(2, 2)]))));
        Assert.Equal(2, b.ReceivedTick(0));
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
    public void Silent_peer_becomes_interrupted_then_disconnected_and_reads_neutral()
    {
        var time = new ManualTimeProvider();
        var a = Create(0, delay: 0, time: time);
        var changes = new List<(byte, PeerLinkStatus)>();
        a.PeerStatusChanged += (p, s) => changes.Add((p, s));
        time.Advance(TimeSpan.FromSeconds(6));
        _ = a.TakeOutgoing();
        Assert.Equal(PeerLinkStatus.Interrupted, a.StatusOf(1));
        time.Advance(TimeSpan.FromSeconds(10));
        _ = a.TakeOutgoing();
        Assert.Equal(PeerLinkStatus.Disconnected, a.StatusOf(1));
        Assert.Equal([((byte)1, PeerLinkStatus.Interrupted), ((byte)1, PeerLinkStatus.Disconnected)], changes);
        Assert.True(a.TryGetInput(5, 2, out var neutral));
        Assert.Equal(new byte[2], neutral.ToArray());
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
        Assert.Throws<ArgumentOutOfRangeException>(() => new InputExchange(new InputExchangeOptions { Match = Match, LocalPeer = 0, Peers = Peers, InputBytes = 0 }));
        Assert.Throws<ArgumentException>(() => new InputExchange(new InputExchangeOptions { Match = Match, LocalPeer = 5, Peers = Peers, InputBytes = 2 }));
        Assert.Throws<ArgumentException>(() => new InputExchange(new InputExchangeOptions { Match = Match, LocalPeer = 0, Peers = [new(0, [0]), new(1, [0])], InputBytes = 2 }));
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

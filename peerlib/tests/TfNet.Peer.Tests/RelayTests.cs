using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Xunit;

namespace TfNet.Peer.Tests;

/// <summary>protocol.md §8.2 against the <c>relay</c> vectors, with a hand-driven UDP relay on loopback.</summary>
public sealed class RelayTests : IDisposable
{
    static readonly JsonElement Vectors = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "vectors", "vectors.json"))).RootElement.GetProperty("relay");
    static byte[] Hex(string name) => Convert.FromHexString(Vectors.GetProperty(name).GetString()!);

    readonly UdpClient relay = new(new IPEndPoint(IPAddress.Loopback, 0));
    readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));

    string Udp => $"127.0.0.1:{((IPEndPoint)relay.Client.LocalEndPoint!).Port}";

    Task<RelayClient> Open(TimeSpan? bindTimeout = null) =>
        RelayClient.OpenAsync(Udp, Hex("token_hex"), new RelayClientOptions { AllowPrivateAddresses = true, BindTimeout = bindTimeout ?? TimeSpan.FromSeconds(10) }, timeout.Token);

    public void Dispose()
    {
        relay.Dispose();
        timeout.Dispose();
    }

    [Fact]
    public async Task Hello_is_answered_by_its_echo_and_data_frames_match_the_vectors()
    {
        var opening = Open();
        var hello = await relay.ReceiveAsync(timeout.Token);
        Assert.Equal(Hex("hello_hex"), hello.Buffer);
        await relay.SendAsync(hello.Buffer, hello.RemoteEndPoint, timeout.Token); // the answer is our HELLO, unchanged
        await using var link = await opening;

        var payload = Hex("data_to_1_hex")[21..];
        await link.SendAsync(1, payload, timeout.Token);
        var data = await NextNonHello(timeout.Token);
        Assert.Equal(Hex("data_to_1_hex"), data.Buffer);

        await relay.SendAsync(Hex("forwarded_from_0_hex"), hello.RemoteEndPoint, timeout.Token);
        await foreach (var d in link.ReceiveAllAsync(timeout.Token))
        {
            Assert.Equal((byte)0, d.From);
            Assert.Equal(payload, d.Payload.ToArray());
            break;
        }

        await link.DisposeAsync();
        var bye = await NextNonHello(timeout.Token);
        Assert.Equal(Hex("bye_hex"), bye.Buffer);
    }

    [Fact]
    public async Task A_header_only_or_foreign_hello_answer_does_not_bind()
    {
        var opening = Open(TimeSpan.FromSeconds(3));
        var hello = await relay.ReceiveAsync(timeout.Token);
        await relay.SendAsync(hello.Buffer.AsMemory(0, 4), hello.RemoteEndPoint, timeout.Token);
        var other = (byte[])hello.Buffer.Clone();
        other[^1] ^= 1;
        await relay.SendAsync(other, hello.RemoteEndPoint, timeout.Token);
        var e = await Assert.ThrowsAsync<RelayException>(() => opening);
        Assert.Equal(RelayProblem.NoAnswer, e.Problem);
    }

    [Fact]
    public async Task Dispose_never_blocks_and_is_idempotent()
    {
        var opening = Open();
        var hello = await relay.ReceiveAsync(timeout.Token);
        await relay.SendAsync(hello.Buffer, hello.RemoteEndPoint, timeout.Token);
        var link = await opening;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Parallel.For(0, 8, _ => link.Dispose()); // concurrent calls: no ObjectDisposedException
        Assert.True(clock.Elapsed < TimeSpan.FromMilliseconds(500), $"Dispose took {clock.Elapsed}");
        await link.DisposeAsync();
        Assert.Equal(Hex("bye_hex"), (await NextNonHello(timeout.Token)).Buffer); // BYE still goes out, fire-and-forget
        // Exactly one BYE: a sentinel sent afterwards is the next datagram, not a second BYE (no fixed sleep).
        using var sentinel = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await sentinel.SendAsync(new byte[] { 0x42 }, (IPEndPoint)relay.Client.LocalEndPoint!, timeout.Token);
        Assert.Equal(new byte[] { 0x42 }, (await NextNonHello(timeout.Token)).Buffer);
    }

    async Task<UdpReceiveResult> NextNonHello(CancellationToken token)
    {
        while (true)
        {
            var r = await relay.ReceiveAsync(token);
            if (r.Buffer.Length < 4 || r.Buffer[3] != 1) return r;
        }
    }
}

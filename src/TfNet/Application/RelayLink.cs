using TfNet.Domain;
using static TfNet.Application.LogExtensions;

namespace TfNet.Application;

/// <summary>Port: a UDP socket already bound to one remote address (datagrams from others are never delivered).</summary>
internal interface IDatagramSocket : IDisposable
{
    ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken);

    /// <summary>The next datagram into <paramref name="buffer"/>; its length, or -1 when the socket is closed.</summary>
    ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken);
}

/// <summary>
/// Use case: the §8.2 relay client. Binds the token with HELLO (every 500 ms until answered, then every
/// 15 s), frames DATA, and yields received payloads with their sender's peer number.
/// </summary>
internal sealed class RelayLink : IDisposable
{
    static readonly TimeSpan HelloRetry = TimeSpan.FromMilliseconds(500);
    static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(15);

    readonly IDatagramSocket socket;
    readonly byte[] token;
    readonly TimeProvider time;
    readonly ITfNetLog log;
    readonly CancellationTokenSource stop = new();
    readonly TaskCompletionSource bound = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly System.Threading.Channels.Channel<(byte From, byte[] Payload)> received =
        System.Threading.Channels.Channel.CreateBounded<(byte, byte[])>(new System.Threading.Channels.BoundedChannelOptions(4096) { FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest, SingleWriter = true });
    Task? loops;

    public RelayLink(IDatagramSocket socket, byte[] token, TimeProvider time, ITfNetLog log)
    {
        this.socket = socket;
        this.token = token;
        this.time = time;
        this.log = log;
    }

    public System.Threading.Channels.ChannelReader<(byte From, byte[] Payload)> Received => received.Reader;

    public async Task BindAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        loops = Task.WhenAll(Task.Run(ReceiveLoopAsync, CancellationToken.None), Task.Run(HelloLoopAsync, CancellationToken.None));
        try
        {
            await bound.Task.WaitAsync(timeout, time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new Relay.RelayException(Relay.RelayProblem.NoAnswer);
        }
        log.Event(TfNetLogLevel.Information, "relay.bound");
    }

    public async ValueTask SendAsync(byte to, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        if (!RelayFrames.TryData(token, to, payload.Span, out var frame)) throw new ArgumentException("The datagram exceeds 1200 bytes.", nameof(payload));
        await socket.SendAsync(frame, cancellationToken).ConfigureAwait(false);
        Telemetry.RelayDatagrams.Add(1, new KeyValuePair<string, object?>("direction", "out"), new KeyValuePair<string, object?>("type", "data"));
    }

    async Task HelloLoopAsync()
    {
        var hello = RelayFrames.Hello(token);
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await socket.SendAsync(hello, stop.Token).ConfigureAwait(false);
                Telemetry.RelayDatagrams.Add(1, new KeyValuePair<string, object?>("direction", "out"), new KeyValuePair<string, object?>("type", "hello"));
                await Task.Delay(bound.Task.IsCompleted ? KeepAlive : HelloRetry, time, stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e) when (e is System.Net.Sockets.SocketException or ObjectDisposedException)
        {
            log.Event(TfNetLogLevel.Warning, "relay.send.failed", F("error", e.GetType().Name));
        }
    }

    async Task ReceiveLoopAsync()
    {
        var buffer = new byte[RelayFrames.MaxBytes + 1];
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var length = await socket.ReceiveAsync(buffer, stop.Token).ConfigureAwait(false);
                if (length < 0) break;
                var datagram = buffer.AsSpan(0, length);
                if (RelayFrames.IsHelloAnswer(datagram, token))
                {
                    bound.TrySetResult();
                    Count("hello");
                }
                else if (RelayFrames.TryReadDownstreamData(datagram, out var from, out var payload))
                {
                    received.Writer.TryWrite((from, payload.ToArray()));
                    Count("data");
                }
                else
                {
                    Count("dropped");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e) when (e is System.Net.Sockets.SocketException or ObjectDisposedException)
        {
            log.Event(TfNetLogLevel.Warning, "relay.receive.failed", F("error", e.GetType().Name));
        }
        finally
        {
            received.Writer.TryComplete();
        }
    }

    static void Count(string type) =>
        Telemetry.RelayDatagrams.Add(1, new KeyValuePair<string, object?>("direction", "in"), new KeyValuePair<string, object?>("type", type));

    public void Dispose()
    {
        if (stop.IsCancellationRequested) return;
        try
        {
            socket.SendAsync(RelayFrames.Bye(token), CancellationToken.None).AsTask().Wait(TimeSpan.FromSeconds(1));
        }
        catch (Exception e) when (e is AggregateException or System.Net.Sockets.SocketException or ObjectDisposedException)
        {
        }
        stop.Cancel();
        socket.Dispose();
        try { loops?.Wait(TimeSpan.FromSeconds(2)); }
        catch (AggregateException) { }
        stop.Dispose();
    }
}

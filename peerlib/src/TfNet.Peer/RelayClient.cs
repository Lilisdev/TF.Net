using TfNet.Peer.Adapters.Udp;
using TfNet.Peer.Application;

namespace TfNet.Peer;

/// <summary>Why the relay could not be used.</summary>
public enum RelayProblem
{
    /// <summary>The ticket's <c>udp</c> is not "host:port".</summary>
    BadAddress = 1,
    /// <summary>The relay host resolves only to loopback, private or link-local addresses.</summary>
    ForbiddenAddress,
    /// <summary>The relay did not answer HELLO in time.</summary>
    NoAnswer,
    /// <summary>A socket error.</summary>
    Unreachable,
}

/// <summary>A relay failure with a stable <see cref="Problem"/> code.</summary>
public sealed class RelayException : Exception
{
    /// <summary>Creates the exception.</summary>
    public RelayException(RelayProblem problem) : base("TF.Net relay: " + problem) => Problem = problem;

    /// <summary>Creates the exception.</summary>
    public RelayException() : this(RelayProblem.Unreachable) { }

    /// <summary>Creates the exception.</summary>
    public RelayException(string message) : base(message) => Problem = RelayProblem.Unreachable;

    /// <summary>Creates the exception.</summary>
    public RelayException(string message, Exception innerException) : base(message, innerException) => Problem = RelayProblem.Unreachable;

    /// <summary>What went wrong.</summary>
    public RelayProblem Problem { get; }
}

/// <summary>A payload received through the relay.</summary>
/// <param name="From">The sender's peer number.</param>
/// <param name="Payload">One §9 datagram.</param>
public readonly record struct RelayDatagram(byte From, ReadOnlyMemory<byte> Payload);

/// <summary>
/// A bound relay link (protocol.md §8.2): send §9 datagrams to a peer number and read what peers send.
/// Created by <see cref="OpenAsync"/> (TfNet.Client's <c>TfNetClient.OpenRelayAsync</c> calls it with a ticket). Disposing sends BYE; <see cref="Dispose"/> never blocks,
/// <see cref="DisposeAsync"/> waits until the link is closed. Either may be called more than once.
/// </summary>
public sealed class RelayClient : IDisposable, IAsyncDisposable
{
    readonly RelayLink link;

    RelayClient(RelayLink link) => this.link = link;

    /// <summary>
    /// Binds a relay ticket (protocol.md §8.2): resolves <paramref name="udp"/> with <see cref="AddressPolicy"/>,
    /// then sends HELLO every 500 ms until the relay echoes it, within <see cref="RelayClientOptions.BindTimeout"/>.
    /// </summary>
    /// <param name="udp">The ticket's <c>udp</c>, "host:port".</param>
    /// <param name="token">The ticket's 16-byte token.</param>
    /// <param name="options">Address policy, bind timeout, clock and log; null for the defaults.</param>
    /// <param name="cancellationToken">Cancels the bind.</param>
    /// <exception cref="ArgumentException">The token is not 16 bytes.</exception>
    /// <exception cref="RelayException">Bad address, forbidden address, no answer, or socket error.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static async Task<RelayClient> OpenAsync(string udp, ReadOnlyMemory<byte> token, RelayClientOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(udp);
        if (token.Length != 16) throw new ArgumentException("A relay token is 16 bytes.", nameof(token));
        options ??= new RelayClientOptions();
        options.Validate();
        var socket = await UdpDatagramSocket.ConnectAsync(udp, options.AllowPrivateAddresses, cancellationToken).ConfigureAwait(false);
        var link = new RelayLink(socket, token.ToArray(), options.TimeProvider, options.Log);
        try
        {
            await link.BindAsync(options.BindTimeout, cancellationToken).ConfigureAwait(false);
            return new RelayClient(link);
        }
        catch
        {
            await link.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Sends one §9 datagram to <paramref name="to"/>.</summary>
    /// <exception cref="ArgumentException">The framed datagram would exceed 1200 bytes.</exception>
    public ValueTask SendAsync(byte to, ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken = default) => link.SendAsync(to, datagram, cancellationToken);

    /// <summary>The datagrams peers sent, in arrival order; ends when the link closes.</summary>
    public async IAsyncEnumerable<RelayDatagram> ReceiveAllAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var (from, payload) in link.Received.ReadAllAsync(cancellationToken).ConfigureAwait(false)) yield return new RelayDatagram(from, payload);
    }

    /// <summary>Sends BYE without waiting and closes the socket; returns at once.</summary>
    public void Dispose() => link.Dispose();

    /// <summary>Sends BYE, closes the socket and waits for the link's loops to end.</summary>
    public ValueTask DisposeAsync() => link.DisposeAsync();
}

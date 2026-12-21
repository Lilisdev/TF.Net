using TfNet.Application;

namespace TfNet.Relay;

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
/// Created by <see cref="TfNetClient.OpenRelayAsync"/>. Disposing sends BYE.
/// </summary>
public sealed class RelayClient : IDisposable
{
    readonly RelayLink link;

    internal RelayClient(RelayLink link) => this.link = link;

    /// <summary>Sends one §9 datagram to <paramref name="to"/>.</summary>
    /// <exception cref="ArgumentException">The framed datagram would exceed 1200 bytes.</exception>
    public ValueTask SendAsync(byte to, ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken = default) => link.SendAsync(to, datagram, cancellationToken);

    /// <summary>The datagrams peers sent, in arrival order; ends when the link closes.</summary>
    public async IAsyncEnumerable<RelayDatagram> ReceiveAllAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var (from, payload) in link.Received.ReadAllAsync(cancellationToken).ConfigureAwait(false)) yield return new RelayDatagram(from, payload);
    }

    /// <summary>Sends BYE and closes the socket.</summary>
    public void Dispose() => link.Dispose();
}

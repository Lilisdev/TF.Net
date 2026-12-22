using System.Net;
using System.Net.Sockets;
using TfNet.Peer.Application;

namespace TfNet.Peer.Adapters.Udp;

/// <summary><see cref="IDatagramSocket"/> over a connected UDP socket: the OS drops datagrams from any other address.</summary>
internal sealed class UdpDatagramSocket : IDatagramSocket
{
    readonly Socket socket;

    UdpDatagramSocket(Socket socket) => this.socket = socket;

    /// <summary>Resolves "host:port" with the address policy and connects a UDP socket to it.</summary>
    public static async Task<UdpDatagramSocket> ConnectAsync(string hostPort, bool allowPrivate, CancellationToken cancellationToken)
    {
        if (!TrySplit(hostPort, out var host, out var port)) throw new RelayException(RelayProblem.BadAddress);
        IPAddress[] addresses;
        try
        {
            addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException)
        {
            throw new RelayException(RelayProblem.Unreachable);
        }
        var address = addresses.FirstOrDefault(a => allowPrivate || AddressPolicy.IsPublic(a.GetAddressBytes())) ?? throw new RelayException(RelayProblem.ForbiddenAddress);
        var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken).ConfigureAwait(false);
            return new UdpDatagramSocket(socket);
        }
        catch (SocketException)
        {
            socket.Dispose();
            throw new RelayException(RelayProblem.Unreachable);
        }
    }

    static bool TrySplit(string hostPort, out string host, out int port)
    {
        host = "";
        port = 0;
        var colon = hostPort.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(hostPort.AsSpan(colon + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535) return false;
        host = hostPort[..colon];
        if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
        return host.Length > 0 && Uri.CheckHostName(host) != UriHostNameType.Unknown;
    }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken) =>
        await socket.SendAsync(datagram, SocketFlags.None, cancellationToken).ConfigureAwait(false);

    public async ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                return await socket.ReceiveAsync(buffer, SocketFlags.None, cancellationToken).ConfigureAwait(false);
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionRefused or SocketError.MessageSize)
            {
                // ICMP port unreachable or an oversized datagram: keep listening.
            }
            catch (ObjectDisposedException)
            {
                return -1;
            }
        }
    }

    public void Dispose() => socket.Dispose();
}

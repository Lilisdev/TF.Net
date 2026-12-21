using System.Runtime.CompilerServices;
using TfNet.Adapters.Https;
using TfNet.Adapters.Udp;
using TfNet.Adapters.WebSockets;
using TfNet.Application;
using TfNet.Discovery;
using TfNet.Relay;
using TfNet.Session;

namespace TfNet;

/// <summary>
/// The entry point of TF.Net: discovery, capabilities and sessions. It owns its HTTPS connections; one
/// client may serve concurrent calls. Dispose it when the game closes.
/// </summary>
public sealed class TfNetClient : IDisposable
{
    readonly HttpsDocumentFetcher fetcher;
    readonly DiscoveryService discovery;
    int disposed;

    /// <summary>Creates a client.</summary>
    /// <exception cref="ArgumentException">An option is invalid.</exception>
    public TfNetClient(TfNetClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        Options = options;
        fetcher = new HttpsDocumentFetcher(options);
        discovery = new DiscoveryService(fetcher, options);
    }

    /// <summary>The validated options.</summary>
    public TfNetClientOptions Options { get; }

    /// <summary>
    /// Reads the indexes at <paramref name="indexLocations"/> (<c>/ipns/…</c>, <c>/ipfs/…</c> or <c>https://</c>)
    /// and yields every server they list, checked (discovery.md). A bad document costs only its own entry;
    /// entries unfinished at <see cref="TfNetClientOptions.DiscoveryTimeout"/> end with <see cref="DiscoveryProblem.Timeout"/>.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async IAsyncEnumerable<DiscoveredServer> DiscoverAsync(IReadOnlyList<string> indexLocations, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(indexLocations);
        ObjectDisposedException.ThrowIf(disposed != 0, this);
        var servers = await discovery.DiscoverAsync(indexLocations, cancellationToken).ConfigureAwait(false);
        foreach (var server in servers) yield return server;
    }

    /// <summary>
    /// Reads a server's capabilities (protocol.md §3). With <paramref name="expectedServerId"/> (from a card),
    /// a document naming another <c>server_id</c> is refused (discovery.md rule 6).
    /// </summary>
    /// <param name="url"><c>https://host/.well-known/tfnet</c>.</param>
    /// <param name="expectedServerId">The card's <c>server_id</c>, or null.</param>
    /// <param name="cancellationToken">Cancels the fetch.</param>
    /// <exception cref="DiscoveryException">The document could not be read, is malformed or names another server.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task<ServerCapabilities> GetCapabilitiesAsync(Uri url, string? expectedServerId = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(url);
        ObjectDisposedException.ThrowIf(disposed != 0, this);
        var (capabilities, problem) = await discovery.FetchCapabilitiesAsync(url, expectedServerId, null, cancellationToken).ConfigureAwait(false);
        return capabilities ?? throw new DiscoveryException(problem ?? DiscoveryProblem.Malformed);
    }

    /// <summary>Opens a session (protocol.md §4.1): connects the WebSocket and exchanges hello and welcome.</summary>
    /// <exception cref="TfNetSessionException">The server refused (<c>version_unsupported</c>, <c>game_unsupported</c>, <c>busy</c>) or broke the protocol.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task<TfNetSession> ConnectAsync(SessionOptions session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ObjectDisposedException.ThrowIf(disposed != 0, this);
        session.Validate();
        IMessageChannel channel;
        try
        {
            channel = await WebSocketChannel.ConnectAsync(session.WebSocket, Options, session.MaxFrameBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is System.Net.WebSockets.WebSocketException or HttpRequestException or IOException or System.Net.Sockets.SocketException)
        {
            throw new TfNetSessionException(SessionErrorCode.ConnectionClosed);
        }
        var settings = new SessionSettings(session.ServerId, session.Game, session.Features, session.Resume, session.RequestTimeout, session.MaxFrameBytes, Options.TimeProvider);
        var core = new SessionCore(channel, settings, Options.Log);
        try
        {
            var welcome = await core.HelloAsync(cancellationToken).ConfigureAwait(false);
            return new TfNetSession(core, welcome);
        }
        catch
        {
            await core.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Binds a relay ticket (protocol.md §8.2): sends HELLO until the relay answers.</summary>
    /// <exception cref="RelayException">Bad address, forbidden address, no answer, or socket error.</exception>
    public async Task<RelayClient> OpenRelayAsync(RelayTicket ticket, TimeSpan? bindTimeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ObjectDisposedException.ThrowIf(disposed != 0, this);
        if (ticket.Token.Length != 16) throw new ArgumentException("A relay token is 16 bytes.", nameof(ticket));
        var socket = await UdpDatagramSocket.ConnectAsync(ticket.Udp, Options.AllowPrivateAddresses, cancellationToken).ConfigureAwait(false);
        var link = new RelayLink(socket, ticket.Token.ToArray(), Options.TimeProvider, Options.Log);
        try
        {
            await link.BindAsync(bindTimeout ?? TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            return new RelayClient(link);
        }
        catch
        {
            link.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        fetcher.Dispose();
    }
}

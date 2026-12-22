using TfNet.Adapters.Https;
using TfNet.Adapters.WebSockets;
using TfNet.Application;
using TfNet.Discovery;
using TfNet.Peer;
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
    /// and returns every server they list, checked (discovery.md), once the whole run is done. A bad document costs
    /// only its own entry; entries unfinished at <see cref="TfNetClientOptions.DiscoveryTimeout"/> end with <see cref="DiscoveryProblem.Timeout"/>.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public Task<IReadOnlyList<DiscoveredServer>> DiscoverAsync(IReadOnlyList<string> indexLocations, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(indexLocations);
        ObjectDisposedException.ThrowIf(disposed != 0, this);
        return discovery.DiscoverAsync(indexLocations, cancellationToken);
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

    /// <summary>
    /// Opens a session (protocol.md §4.1): connects the WebSocket and exchanges hello and welcome, all within
    /// <see cref="SessionOptions.RequestTimeout"/> (TCP, TLS, upgrade and welcome).
    /// </summary>
    /// <exception cref="TfNetSessionException">The server refused (<c>version_unsupported</c>, <c>game_unsupported</c>, <c>busy</c>) or broke the protocol,
    /// could not prove the expected <c>server_id</c> (<see cref="SessionErrorCode.ServerNotVerified"/>), took too long (<see cref="SessionErrorCode.Timeout"/>),
    /// or could not be reached (<see cref="SessionErrorCode.ForbiddenAddress"/>, <see cref="SessionErrorCode.Tls"/>, <see cref="SessionErrorCode.ConnectionClosed"/>).</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task<TfNetSession> ConnectAsync(SessionOptions session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ObjectDisposedException.ThrowIf(disposed != 0, this);
        session.Validate();
        using var deadline = new CancellationTokenSource(session.RequestTimeout, Options.TimeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        IMessageChannel channel;
        try
        {
            channel = await WebSocketChannel.ConnectAsync(session.WebSocket, Options, session.MaxFrameBytes, linked.Token).ConfigureAwait(false);
        }
        catch (ChannelConnectException e)
        {
            throw new TfNetSessionException(e.Failure switch
            {
                ConnectFailure.ForbiddenAddress => SessionErrorCode.ForbiddenAddress,
                ConnectFailure.Tls => SessionErrorCode.Tls,
                _ => SessionErrorCode.ConnectionClosed,
            });
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TfNetSessionException(SessionErrorCode.Timeout);
        }
        var settings = new SessionSettings(session.ExpectedServerId, session.WebSocket.OriginalString, SessionMapping.ToData(session.Game), session.HelloFeatures, session.Resume, session.RequestTimeout, session.MaxFrameBytes, Options.TimeProvider);
        var core = new SessionCore(channel, settings, Options.Log);
        try
        {
            var welcome = await core.HelloAsync(linked.Token).ConfigureAwait(false);
            return new TfNetSession(core, welcome);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            await core.DisposeAsync().ConfigureAwait(false);
            throw new TfNetSessionException(SessionErrorCode.Timeout);
        }
        catch
        {
            await core.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Binds a relay ticket (protocol.md §8.2) with <see cref="RelayClient.OpenAsync"/>, using this client's address
    /// policy, clock and log: sends HELLO until the relay answers.
    /// </summary>
    /// <exception cref="RelayException">Bad address, forbidden address, no answer, or socket error.</exception>
    public Task<RelayClient> OpenRelayAsync(RelayTicket ticket, TimeSpan? bindTimeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ObjectDisposedException.ThrowIf(disposed != 0, this);
        if (ticket.Token.Length != 16) throw new ArgumentException("A relay token is 16 bytes.", nameof(ticket));
        var options = new RelayClientOptions { AllowPrivateAddresses = Options.AllowPrivateAddresses, TimeProvider = Options.TimeProvider, Log = Options.Log };
        if (bindTimeout is { } timeout) options = options with { BindTimeout = timeout };
        return RelayClient.OpenAsync(ticket.Udp, ticket.Token, options, cancellationToken);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        fetcher.Dispose();
    }
}

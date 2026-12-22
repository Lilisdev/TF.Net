using System.Net;
using System.Net.WebSockets;
using TfNet.Adapters.Https;
using TfNet.Application;

namespace TfNet.Adapters.WebSockets;

/// <summary><see cref="IMessageChannel"/> over <see cref="ClientWebSocket"/>: UTF-8 text frames, one JSON object each, bounded size.</summary>
internal sealed class WebSocketChannel : IMessageChannel
{
    readonly ClientWebSocket socket;
    readonly HttpMessageInvoker invoker;
    readonly int maxMessageBytes;
    // One reader at a time (the session's receive loop), so one buffer serves every message.
    readonly byte[] buffer;

    WebSocketChannel(ClientWebSocket socket, HttpMessageInvoker invoker, int maxMessageBytes)
    {
        this.socket = socket;
        this.invoker = invoker;
        this.maxMessageBytes = maxMessageBytes;
        buffer = new byte[maxMessageBytes + 1];
    }

    /// <summary>
    /// Connects with the same address policy as HTTPS (no private targets unless allowed), no cookies, no credentials.
    /// <paramref name="cancellationToken"/> bounds the whole of TCP, TLS and the upgrade; failures throw <see cref="ChannelConnectException"/> with their cause.
    /// </summary>
    public static async Task<WebSocketChannel> ConnectAsync(Uri url, TfNetClientOptions options, int maxMessageBytes, CancellationToken cancellationToken)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            Credentials = null,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = options.DocumentTimeout,
            ConnectCallback = SafeConnect.Callback(options.AllowPrivateAddresses),
        };
        if (options.RemoteCertificateValidation is { } validate) handler.SslOptions.RemoteCertificateValidationCallback = validate;
        var invoker = new HttpMessageInvoker(handler, disposeHandler: true);
        var socket = new ClientWebSocket();
        // §4.3: pings every heartbeat (5 s until welcome says otherwise); no answer in 3 × heartbeat closes.
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(5);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(15);
        socket.Options.CollectHttpResponseDetails = false;
        try
        {
            await socket.ConnectAsync(url, invoker, cancellationToken).ConfigureAwait(false);
            return new WebSocketChannel(socket, invoker, maxMessageBytes);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            socket.Dispose();
            invoker.Dispose();
            if (e is WebSocketException or HttpRequestException or IOException or System.Net.Sockets.SocketException or System.Security.Authentication.AuthenticationException)
                throw new ChannelConnectException(CauseOf(e));
            throw;
        }
        catch
        {
            socket.Dispose();
            invoker.Dispose();
            throw;
        }
    }

    /// <summary>The first cause found down the inner exceptions: a refused address, then TLS, else a closed connection.</summary>
    static ConnectFailure CauseOf(Exception e)
    {
        for (var inner = e; inner is not null; inner = inner.InnerException)
        {
            if (inner is ForbiddenAddressException) return ConnectFailure.ForbiddenAddress;
            if (inner is System.Security.Authentication.AuthenticationException) return ConnectFailure.Tls;
            if (inner is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }) return ConnectFailure.Tls;
        }
        return ConnectFailure.Closed;
    }

    public Task SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken) =>
        socket.SendAsync(message, WebSocketMessageType.Text, endOfMessage: true, cancellationToken).AsTask();

    public async Task<byte[]?> ReceiveAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var total = 0;
            try
            {
                while (true)
                {
                    var result = await socket.ReceiveAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close) return null;
                    total += result.Count;
                    if (total > maxMessageBytes) return null; // §12: an oversized frame breaks the session
                    if (result.EndOfMessage)
                    {
                        if (result.MessageType != WebSocketMessageType.Text) break; // binary frames are not part of the protocol
                        return buffer[..total];
                    }
                }
            }
            catch (WebSocketException)
            {
                return null;
            }
            catch (IOException)
            {
                return null;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException)
        {
        }
        socket.Dispose();
        invoker.Dispose();
    }
}

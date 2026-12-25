using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using TfNet.Application;
using TfNet.Discovery;
using TfNet.Domain;
using TfNet.Peer;

namespace TfNet.Adapters.Https;

/// <summary>
/// <see cref="IDocumentFetcher"/> over HTTPS with the discovery.md §4 rules: https only, no redirect
/// followed, no cookie or credential, at most 64 KiB, a time limit per document, no decompression, and
/// no connection to loopback, private or link-local addresses (checked after DNS, per connection).
/// In a browser there are no sockets: the page's fetch is used. It hides the address, so the last rule is left to the
/// browser, and a redirect is reported as <see cref="DiscoveryProblem.Unreachable"/>.
/// </summary>
internal sealed class HttpsDocumentFetcher : IDocumentFetcher, IDisposable
{
    /// <summary>Options .NET hands to the page's fetch: a redirect is an error, no cookie is sent.</summary>
    static readonly HttpRequestOptionsKey<IDictionary<string, object>> BrowserFetch = new("WebAssemblyFetchOptions");

    readonly HttpClient http;
    readonly TimeSpan timeout;
    readonly TimeProvider time;

    public HttpsDocumentFetcher(TfNetClientOptions options)
    {
        timeout = options.DocumentTimeout;
        time = options.TimeProvider;
        http = new HttpClient(OperatingSystem.IsBrowser() ? new HttpClientHandler() : Sockets(options), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    static SocketsHttpHandler Sockets(TfNetClientOptions options)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            Credentials = null,
            PreAuthenticate = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = options.DocumentTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxResponseHeadersLength = 16,
            ConnectCallback = SafeConnect.Callback(options.AllowPrivateAddresses),
        };
        if (options.RemoteCertificateValidation is { } validate) handler.SslOptions.RemoteCertificateValidationCallback = validate;
        return handler;
    }

    public async Task<FetchResult> FetchAsync(Uri url, CancellationToken cancellationToken)
    {
        if (!DocumentLocation.IsAllowedHttps(url)) return FetchResult.Fail(DiscoveryProblem.BadLocation);
        using var timer = new CancellationTokenSource(timeout, time);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url) { Version = HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher };
            if (OperatingSystem.IsBrowser()) request.Options.Set(BrowserFetch, new Dictionary<string, object> { ["redirect"] = "error", ["credentials"] = "omit" });
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (status is >= 300 and < 400) return FetchResult.Fail(DiscoveryProblem.Redirected);
            if (status != 200) return FetchResult.Fail(DiscoveryProblem.Unreachable);
            if (response.Content.Headers.ContentLength > CardRules.MaxDocumentBytes) return FetchResult.Fail(DiscoveryProblem.TooLarge);
            var stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                var buffer = new byte[CardRules.MaxDocumentBytes + 1];
                var total = 0;
                int read;
                while ((read = await stream.ReadAsync(buffer.AsMemory(total), limit.Token).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > CardRules.MaxDocumentBytes) return FetchResult.Fail(DiscoveryProblem.TooLarge);
                }
                return FetchResult.Ok(buffer[..total]);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return FetchResult.Fail(DiscoveryProblem.Timeout);
        }
        catch (HttpRequestException e) when (e.InnerException is ForbiddenAddressException || e.HttpRequestError == HttpRequestError.ConnectionError && FindForbidden(e))
        {
            return FetchResult.Fail(DiscoveryProblem.ForbiddenAddress);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or SocketException or InvalidOperationException or System.Security.Authentication.AuthenticationException)
        {
            return FetchResult.Fail(DiscoveryProblem.Unreachable);
        }
    }

    static bool FindForbidden(Exception e)
    {
        for (var inner = e; inner is not null; inner = inner.InnerException)
        {
            if (inner is ForbiddenAddressException) return true;
        }
        return false;
    }

    public void Dispose() => http.Dispose();
}

/// <summary>Thrown by <see cref="SafeConnect"/> when every address of a host is refused.</summary>
internal sealed class ForbiddenAddressException : IOException
{
    public ForbiddenAddressException() : base("The host resolves only to loopback, private or link-local addresses.") { }
}

/// <summary>The <c>ConnectCallback</c> that resolves the host itself and connects only to public addresses.</summary>
internal static class SafeConnect
{
    public static Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> Callback(bool allowPrivate) =>
        (context, cancellationToken) => ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, allowPrivate, cancellationToken);

    public static async ValueTask<Stream> ConnectAsync(string host, int port, bool allowPrivate, CancellationToken cancellationToken)
    {
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        var allowed = addresses.Where(a => allowPrivate || AddressPolicy.IsPublic(a.GetAddressBytes())).ToArray();
        if (allowed.Length == 0) throw new ForbiddenAddressException();
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            // Connect to the checked addresses only, never to the name (no second resolution: no DNS rebinding).
            await socket.ConnectAsync(allowed, port, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

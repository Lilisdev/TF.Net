using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace TfNet.Tests;

/// <summary>What the local server answers for one URL. <paramref name="Chunked"/>: no Content-Length.</summary>
public sealed record Answer(int Status, byte[] Body, string? Location = null, TimeSpan Delay = default, bool Chunked = false);

/// <summary>One request the local server received.</summary>
public sealed record SeenRequest(string Authority, string Path, bool HasAuthorization, bool HasCookie);

/// <summary>
/// A real HTTPS server (Kestrel, TLS, sockets) on 127.0.0.1 with several ports, so each port stands for
/// one host (index, gateway, game server). Every test creates its own; clients pin its throwaway certificate.
/// </summary>
public sealed class LocalHttpsServer : IAsyncDisposable
{
    readonly WebApplication app;
    readonly X509Certificate2 certificate;
    readonly Dictionary<string, Answer> answers = new(StringComparer.Ordinal);
    readonly List<SeenRequest> requests = [];
    int inFlight, maxInFlight;

    LocalHttpsServer(WebApplication app, X509Certificate2 certificate, IReadOnlyList<int> ports)
    {
        this.app = app;
        this.certificate = certificate;
        Ports = ports;
    }

    /// <summary>The listening ports; <c>Authority(i)</c> is "127.0.0.1:port".</summary>
    public IReadOnlyList<int> Ports { get; }

    public string Authority(int i) => "127.0.0.1:" + Ports[i];

    /// <summary>The most requests that were in progress at once.</summary>
    public int MaxInFlight => Volatile.Read(ref maxInFlight);

    public IReadOnlyList<SeenRequest> Requests
    {
        get { lock (requests) return requests.ToList(); }
    }

    /// <summary>Validates only this server's certificate.</summary>
    public RemoteCertificateValidationCallback Trust => TrustOnly(certificate);

    /// <summary>A throwaway self-signed certificate for 127.0.0.1 and localhost.</summary>
    public static X509Certificate2 CreateCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=tfnet-test", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(2));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), null);
    }

    /// <summary>Validates only <paramref name="certificate"/>.</summary>
    public static RemoteCertificateValidationCallback TrustOnly(X509Certificate2 certificate)
    {
        var hash = certificate.GetCertHashString();
        return (_, cert, _, _) => cert is not null && cert.GetCertHashString() == hash;
    }

    public static async Task<LocalHttpsServer> StartAsync(int ports = 4)
    {
        var certificate = CreateCertificate();

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(k =>
        {
            for (int i = 0; i < ports; i++) k.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate));
        });
        var app = builder.Build();
        LocalHttpsServer? server = null;
        app.Run(context => server!.HandleAsync(context));
        await app.StartAsync();
        server = new LocalHttpsServer(app, certificate, app.Urls.Select(u => new Uri(u).Port).ToList());
        return server;
    }

    /// <summary>Answers <paramref name="url"/>.</summary>
    public void Serve(string url, Answer answer)
    {
        var u = new Uri(url);
        lock (answers) answers[u.Authority + u.AbsolutePath] = answer;
    }

    public void Serve(string url, byte[] body) => Serve(url, new Answer(200, body));

    async Task HandleAsync(HttpContext context)
    {
        var authority = context.Request.Host.Value ?? "";
        var path = context.Request.Path.Value ?? "";
        lock (requests) requests.Add(new SeenRequest(authority, path, context.Request.Headers.Authorization.Count > 0, context.Request.Headers.Cookie.Count > 0));
        var now = Interlocked.Increment(ref inFlight);
        int seen;
        while (now > (seen = Volatile.Read(ref maxInFlight)) && Interlocked.CompareExchange(ref maxInFlight, now, seen) != seen) { }
        try
        {
            Answer? answer;
            lock (answers) answers.TryGetValue(authority + path, out answer);
            answer ??= new Answer(404, []);
            if (answer.Delay > TimeSpan.Zero)
            {
                try { await Task.Delay(answer.Delay, context.RequestAborted); }
                catch (OperationCanceledException) { return; }
            }
            context.Response.StatusCode = answer.Status;
            context.Response.ContentType = "application/json";
            if (answer.Location is not null) context.Response.Headers.Location = answer.Location;
            if (!answer.Chunked) context.Response.ContentLength = answer.Body.Length;
            for (int at = 0; at < answer.Body.Length; at += 4096)
            {
                await context.Response.Body.WriteAsync(answer.Body.AsMemory(at, Math.Min(4096, answer.Body.Length - at)), context.RequestAborted);
                if (answer.Chunked) await context.Response.Body.FlushAsync(context.RequestAborted);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        finally
        {
            Interlocked.Decrement(ref inFlight);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync();
        await app.DisposeAsync();
        certificate.Dispose();
    }
}

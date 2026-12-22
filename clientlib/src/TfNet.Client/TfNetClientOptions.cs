using System.Net.Security;
using TfNet.Discovery;
using TfNet.Peer;

namespace TfNet;

/// <summary>Settings of a <see cref="TfNetClient"/>. <see cref="Validate"/> runs in the client's constructor.</summary>
public sealed record TfNetClientOptions
{
    /// <summary>HTTPS gateways used to read <c>/ipns/…</c> and <c>/ipfs/…</c> locations, tried in order.</summary>
    public IReadOnlyList<Uri> IpfsGateways { get; init; } = [new Uri("https://ipfs.io/"), new Uri("https://dweb.link/")];

    /// <summary>Time limit for one document (discovery.md §4).</summary>
    public TimeSpan DocumentTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Time limit for a whole discovery run; unfinished entries end with <see cref="DiscoveryProblem.Timeout"/>.</summary>
    public TimeSpan DiscoveryTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Fetches running at once during discovery (1 to 8).</summary>
    public int MaxParallelFetches { get; init; } = 8;

    /// <summary>Where card sequences and revocations persist across restarts (rule 4). The default forgets on restart: a game should give a persistent one.</summary>
    public ISequenceStore SequenceStore { get; init; } = new InMemorySequenceStore();

    /// <summary>The clock for card validity, time limits and liveness.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>The log port.</summary>
    public ITfNetLog Log { get; init; } = NullTfNetLog.Instance;

    /// <summary>
    /// Allows connections to loopback, private and link-local addresses. Off by default so an index cannot
    /// make the client probe its own network; turn it on only for tests or a local development server.
    /// </summary>
    public bool AllowPrivateAddresses { get; init; }

    /// <summary>
    /// Replaces the system's TLS certificate validation for HTTPS and WebSocket connections, e.g. to pin a
    /// test server's self-signed certificate. Null uses the system trust store.
    /// </summary>
    public RemoteCertificateValidationCallback? RemoteCertificateValidation { get; init; }

    /// <summary>Throws when a setting is out of range.</summary>
    /// <exception cref="ArgumentException">A setting is invalid.</exception>
    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(IpfsGateways, nameof(IpfsGateways));
        foreach (var gateway in IpfsGateways)
        {
            if (gateway is null || !gateway.IsAbsoluteUri || gateway.Scheme != Uri.UriSchemeHttps || gateway.UserInfo.Length > 0)
                throw new ArgumentException("IPFS gateways must be https URLs without credentials.", nameof(IpfsGateways));
        }
        if (DocumentTimeout <= TimeSpan.Zero || DocumentTimeout > TimeSpan.FromMinutes(10))
            throw new ArgumentOutOfRangeException(nameof(DocumentTimeout), DocumentTimeout, "DocumentTimeout must be between 0 and 10 minutes.");
        if (DiscoveryTimeout <= TimeSpan.Zero || DiscoveryTimeout > TimeSpan.FromHours(1))
            throw new ArgumentOutOfRangeException(nameof(DiscoveryTimeout), DiscoveryTimeout, "DiscoveryTimeout must be between 0 and 1 hour.");
        if (MaxParallelFetches is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(MaxParallelFetches), MaxParallelFetches, "MaxParallelFetches must be 1 to 8.");
        ArgumentNullException.ThrowIfNull(SequenceStore, nameof(SequenceStore));
        ArgumentNullException.ThrowIfNull(TimeProvider, nameof(TimeProvider));
        ArgumentNullException.ThrowIfNull(Log, nameof(Log));
    }
}

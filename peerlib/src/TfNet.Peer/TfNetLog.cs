namespace TfNet.Peer;

/// <summary>Log levels of <see cref="ITfNetLog"/>.</summary>
public enum TfNetLogLevel
{
    /// <summary>Detail for debugging.</summary>
    Debug,
    /// <summary>Normal events.</summary>
    Information,
    /// <summary>A refused document, a dropped message.</summary>
    Warning,
    /// <summary>A failure the caller sees.</summary>
    Error,
}

/// <summary>
/// The structured log port, shared by TfNet.Peer and TfNet.Client. TF.Net stays BCL-only, so a host adapts this to its own logger. Event names
/// are stable (<c>discovery.card.refused</c>); fields hold codes, kinds and counts only, never a host, an
/// IP address, a secret, a token or a player name.
/// </summary>
public interface ITfNetLog
{
    /// <summary>False lets TF.Net skip building the event.</summary>
    bool IsEnabled(TfNetLogLevel level);

    /// <summary>Writes one event.</summary>
    void Write(TfNetLogLevel level, string eventName, IReadOnlyList<KeyValuePair<string, object?>> fields);
}

/// <summary>An <see cref="ITfNetLog"/> that drops everything.</summary>
public sealed class NullTfNetLog : ITfNetLog
{
    /// <summary>The shared instance.</summary>
    public static readonly NullTfNetLog Instance = new();

    NullTfNetLog() { }

    /// <inheritdoc />
    public bool IsEnabled(TfNetLogLevel level) => false;

    /// <inheritdoc />
    public void Write(TfNetLogLevel level, string eventName, IReadOnlyList<KeyValuePair<string, object?>> fields) { }
}

/// <summary>
/// Names under which TF.Net publishes traces and metrics (standard .NET <c>ActivitySource</c> and <c>Meter</c>).
/// TfNet.Peer and TfNet.Client each create their own source and meter under these same names, so one listener sees both.
/// </summary>
public static class TfNetDiagnostics
{
    /// <summary>The <c>ActivitySource</c> name.</summary>
    public const string ActivitySourceName = "TfNet";
    /// <summary>The <c>Meter</c> name.</summary>
    public const string MeterName = "TfNet";
    /// <summary>Counter: documents fetched, tags <c>kind</c> (index, card, capabilities), <c>source</c> (ipfs, https), <c>outcome</c>.</summary>
    public const string FetchesMetric = "tfnet.discovery.fetches";
    /// <summary>Histogram (s): fetch duration, same tags as <see cref="FetchesMetric"/>.</summary>
    public const string FetchDurationMetric = "tfnet.discovery.fetch.duration";
    /// <summary>Counter: servers discovered, tag <c>outcome</c> (verified or the problem code).</summary>
    public const string ServersMetric = "tfnet.discovery.servers";
    /// <summary>Counter: session messages, tags <c>direction</c> (in, out) and <c>type</c>.</summary>
    public const string SessionMessagesMetric = "tfnet.session.messages";
    /// <summary>Counter: session errors received, tag <c>code</c>.</summary>
    public const string SessionErrorsMetric = "tfnet.session.errors";
    /// <summary>Counter: relay datagrams, tags <c>direction</c> and <c>type</c>.</summary>
    public const string RelayDatagramsMetric = "tfnet.relay.datagrams";
    /// <summary>Activity: one discovery run.</summary>
    public const string DiscoverActivity = "tfnet.discover";
    /// <summary>Activity: one document fetch.</summary>
    public const string FetchActivity = "tfnet.fetch";
    /// <summary>Activity: opening a session (hello, welcome).</summary>
    public const string ConnectActivity = "tfnet.session.connect";
}

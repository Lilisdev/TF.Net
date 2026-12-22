using TfNet.Discovery;

namespace TfNet.Application;

/// <summary>The outcome of one fetch: the body, or why there is none.</summary>
internal readonly record struct FetchResult(byte[]? Body, DiscoveryProblem? Problem)
{
    public static FetchResult Ok(byte[] body) => new(body, null);
    public static FetchResult Fail(DiscoveryProblem problem) => new(null, problem);
}

/// <summary>Port: reads one document over the network with the discovery.md §4 rules.</summary>
internal interface IDocumentFetcher
{
    /// <summary>Never throws for network or server faults; only a cancellation of <paramref name="cancellationToken"/> escapes.</summary>
    Task<FetchResult> FetchAsync(Uri url, CancellationToken cancellationToken);
}

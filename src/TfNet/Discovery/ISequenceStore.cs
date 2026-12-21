using System.Collections.Concurrent;

namespace TfNet.Discovery;

/// <summary>
/// What discovery must remember across restarts (discovery.md §2 rule 4 and §2.1): the highest card
/// sequence accepted per <c>server_id</c>, and revocations until they expire. Implement it over a file or
/// the game's settings; calls may run concurrently for different servers.
/// </summary>
public interface ISequenceStore
{
    /// <summary>The highest sequence stored for <paramref name="serverId"/>, or null.</summary>
    ValueTask<long?> GetSequenceAsync(string serverId, CancellationToken cancellationToken);

    /// <summary>Stores <paramref name="sequence"/> when it is higher than the stored one (never lowers it).</summary>
    ValueTask RaiseSequenceAsync(string serverId, long sequence, CancellationToken cancellationToken);

    /// <summary>When the stored revocation of <paramref name="serverId"/> expires, or null when it is not revoked.</summary>
    ValueTask<DateTimeOffset?> GetRevokedUntilAsync(string serverId, CancellationToken cancellationToken);

    /// <summary>Remembers that <paramref name="serverId"/> is revoked until <paramref name="until"/>.</summary>
    ValueTask SetRevokedAsync(string serverId, DateTimeOffset until, CancellationToken cancellationToken);
}

/// <summary>An <see cref="ISequenceStore"/> in memory: it forgets on restart, so it only suits tests and tools.</summary>
public sealed class InMemorySequenceStore : ISequenceStore
{
    readonly ConcurrentDictionary<string, long> sequences = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, DateTimeOffset> revocations = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public ValueTask<long?> GetSequenceAsync(string serverId, CancellationToken cancellationToken) =>
        ValueTask.FromResult(sequences.TryGetValue(serverId, out var s) ? s : (long?)null);

    /// <inheritdoc />
    public ValueTask RaiseSequenceAsync(string serverId, long sequence, CancellationToken cancellationToken)
    {
        sequences.AddOrUpdate(serverId, sequence, (_, old) => Math.Max(old, sequence));
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<DateTimeOffset?> GetRevokedUntilAsync(string serverId, CancellationToken cancellationToken) =>
        ValueTask.FromResult(revocations.TryGetValue(serverId, out var until) ? until : (DateTimeOffset?)null);

    /// <inheritdoc />
    public ValueTask SetRevokedAsync(string serverId, DateTimeOffset until, CancellationToken cancellationToken)
    {
        revocations.AddOrUpdate(serverId, until, (_, old) => old > until ? old : until);
        return ValueTask.CompletedTask;
    }
}

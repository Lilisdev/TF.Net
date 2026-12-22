using System.Diagnostics;
using TfNet.Discovery;
using TfNet.Domain;
using TfNet.Peer;
using static TfNet.Application.LogExtensions;

namespace TfNet.Application;

/// <summary>
/// Use case: discovery.md §3–§4. Reads indexes, deduplicates by <c>server_id</c>, checks every card (rules
/// 1–6), follows a successor once and applies revocations. Fetches run in parallel (bounded) under one
/// overall deadline; a bad document costs only its own entry.
/// </summary>
internal sealed class DiscoveryService(IDocumentFetcher fetcher, TfNetClientOptions options)
{
    public const int MaxCardsPerDiscovery = 1024;

    readonly ITfNetLog log = options.Log;
    readonly ISequenceStore store = options.SequenceStore;
    readonly TimeProvider time = options.TimeProvider;

    public async Task<IReadOnlyList<DiscoveredServer>> DiscoverAsync(IReadOnlyList<string> indexLocations, CancellationToken cancellationToken)
    {
        using var activity = Telemetry.Source.StartActivity(TfNetDiagnostics.DiscoverActivity);
        using var deadline = new CancellationTokenSource(options.DiscoveryTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        using var gate = new SemaphoreSlim(options.MaxParallelFetches, options.MaxParallelFetches);
        var token = linked.Token;

        // 1. Indexes, in parallel. A failed index costs only itself.
        var indexTasks = indexLocations.Distinct(StringComparer.Ordinal).Select(location => ReadIndexAsync(location, gate, token)).ToList();
        IReadOnlyList<IndexEntry>[] indexes;
        try
        {
            indexes = await Task.WhenAll(indexTasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            indexes = indexTasks.Where(t => t.IsCompletedSuccessfully).Select(t => t.Result).ToArray();
        }

        // 2. Deduplicate by server_id; every distinct card location of an ID is read (highest valid sequence wins).
        var byId = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var index in indexes)
        {
            foreach (var entry in index)
            {
                if (!byId.TryGetValue(entry.Id, out var cards)) byId[entry.Id] = cards = [];
                if (!cards.Contains(entry.Card, StringComparer.Ordinal)) cards.Add(entry.Card);
            }
        }

        var budget = MaxCardsPerDiscovery;
        var work = new List<Task<DiscoveredServer>>();
        var results = new List<DiscoveredServer>();
        foreach (var (id, cards) in byId)
        {
            if (cards.Count > budget)
            {
                results.Add(new DiscoveredServer(id, null, null, null, false, DiscoveryProblem.LimitReached));
                continue;
            }
            budget -= cards.Count;
            work.Add(CheckServerAsync(id, cards, gate, token, cancellationToken));
        }
        results.AddRange(await Task.WhenAll(work).ConfigureAwait(false));
        cancellationToken.ThrowIfCancellationRequested();

        // 3. Successors (discovery.md §2.1): followed once. The successor's entry records the old ID; the old
        // entry is dropped when its successor was found verified, and kept (with SuccessorId) otherwise.
        var final = FollowSuccessors(results);
        foreach (var server in final)
        {
            Telemetry.Servers.Add(1, new KeyValuePair<string, object?>("outcome", server.Verified ? "verified" : server.Problem?.ToString()));
        }
        activity?.SetTag("tfnet.servers", final.Count);
        log.Event(TfNetLogLevel.Information, "discovery.done", F("servers", final.Count), F("verified", final.Count(s => s.Verified)));
        return final;
    }

    static List<DiscoveredServer> FollowSuccessors(List<DiscoveredServer> results)
    {
        var byId = results.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var final = new List<DiscoveredServer>(results.Count);
        var successorOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var r in results)
        {
            if (r.SuccessorId is { } next && next != r.Id && byId.ContainsKey(next)) successorOf.TryAdd(next, r.Id);
        }
        foreach (var r in results)
        {
            var current = r;
            if (successorOf.TryGetValue(r.Id, out var previous)) current = current with { PreviousId = previous };
            if (r.SuccessorId is { } next && byId.TryGetValue(next, out var successor) && successor.Verified && r.Problem != DiscoveryProblem.Revoked) continue;
            final.Add(current);
        }
        return final;
    }

    async Task<IReadOnlyList<IndexEntry>> ReadIndexAsync(string location, SemaphoreSlim gate, CancellationToken token)
    {
        var fetched = await FetchLocationAsync(location, "index", gate, token).ConfigureAwait(false);
        if (fetched.Body is null)
        {
            log.Event(TfNetLogLevel.Warning, "discovery.index.refused", F("problem", fetched.Problem), F("source", DocumentLocation.KindOf(location)));
            return [];
        }
        var entries = DiscoveryDocuments.ReadIndex(fetched.Body, out var skipped);
        if (entries is null)
        {
            log.Event(TfNetLogLevel.Warning, "discovery.index.refused", F("problem", DiscoveryProblem.Malformed), F("source", DocumentLocation.KindOf(location)));
            return [];
        }
        if (skipped > 0) log.Event(TfNetLogLevel.Warning, "discovery.index.entries_skipped", F("count", skipped));
        return entries;
    }

    async Task<DiscoveredServer> CheckServerAsync(string id, List<string> cardLocations, SemaphoreSlim gate, CancellationToken token, CancellationToken callerToken)
    {
        try
        {
            return await CheckServerCoreAsync(id, cardLocations, gate, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            return new DiscoveredServer(id, null, null, null, false, DiscoveryProblem.Timeout);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Last guard: a fault in a store or a parser costs this entry only.
            log.Event(TfNetLogLevel.Error, "discovery.entry.failed", F("error", e.GetType().Name));
            return new DiscoveredServer(id, null, null, null, false, DiscoveryProblem.Malformed);
        }
    }

    async Task<DiscoveredServer> CheckServerCoreAsync(string id, List<string> cardLocations, SemaphoreSlim gate, CancellationToken token)
    {
        var fetches = await Task.WhenAll(cardLocations.Select(l => FetchLocationAsync(l, "card", gate, token))).ConfigureAwait(false);
        var now = time.GetUtcNow();
        ServerCard? best = null;
        DiscoveryProblem? problem = null;
        foreach (var fetched in fetches)
        {
            if (fetched.Body is null)
            {
                problem ??= fetched.Problem;
                continue;
            }
            var card = CardRules.Check(fetched.Body, now, out var refused, out _);
            if (card is null)
            {
                problem = DiscoveryMapping.ToPublic(refused);
                continue;
            }
            if (card.ServerId != id)
            {
                problem = DiscoveryProblem.WrongServerId;
                continue;
            }
            if (best is null || card.Sequence > best.Sequence) best = DiscoveryMapping.ToPublic(card);
        }
        if (best is null)
        {
            log.Event(TfNetLogLevel.Warning, "discovery.card.refused", F("problem", problem));
            return new DiscoveredServer(id, null, null, null, false, problem ?? DiscoveryProblem.Malformed);
        }

        // Rule 4, stored half, and revocations kept until they expire.
        if (await store.GetRevokedUntilAsync(id, token).ConfigureAwait(false) is { } revokedUntil && now < revokedUntil)
            return new DiscoveredServer(id, null, best, null, false, DiscoveryProblem.Revoked, best.SuccessorId);
        if (await store.GetSequenceAsync(id, token).ConfigureAwait(false) is { } stored && best.Sequence < stored)
        {
            log.Event(TfNetLogLevel.Warning, "discovery.card.refused", F("problem", DiscoveryProblem.RolledBack));
            return new DiscoveredServer(id, null, null, null, false, DiscoveryProblem.RolledBack);
        }
        await store.RaiseSequenceAsync(id, best.Sequence, token).ConfigureAwait(false);

        if (best.IsRevocation)
        {
            await store.SetRevokedAsync(id, best.Expires, token).ConfigureAwait(false);
            log.Event(TfNetLogLevel.Information, "discovery.card.revoked");
            return new DiscoveredServer(id, null, best, null, false, DiscoveryProblem.Revoked, best.SuccessorId);
        }

        // Rule 6.
        var capabilities = await FetchCapabilitiesAsync(best.Capabilities, id, gate, token).ConfigureAwait(false);
        if (capabilities.Capabilities is null)
            return new DiscoveredServer(id, best.Name, best, null, false, capabilities.Problem, best.SuccessorId);
        return new DiscoveredServer(id, best.Name, best, capabilities.Capabilities, true, null, best.SuccessorId);
    }

    public async Task<(ServerCapabilities? Capabilities, DiscoveryProblem? Problem)> FetchCapabilitiesAsync(Uri url, string? expectedServerId, SemaphoreSlim? gate, CancellationToken token)
    {
        if (!CardRules.TryCapabilitiesUrl(url.OriginalString, out var checkedUrl)) return (null, DiscoveryProblem.BadCapabilitiesUrl);
        var fetched = await FetchAsync(checkedUrl, "capabilities", "https", gate, token).ConfigureAwait(false);
        if (fetched.Body is null) return (null, fetched.Problem);
        var read = DiscoveryDocuments.ReadCapabilities(fetched.Body);
        if (read is null) return (null, DiscoveryProblem.CapabilitiesMalformed);
        var capabilities = DiscoveryMapping.ToPublic(read);
        if (expectedServerId is not null && capabilities.ServerId != expectedServerId)
        {
            log.Event(TfNetLogLevel.Warning, "discovery.capabilities.mismatch");
            return (null, DiscoveryProblem.CapabilitiesMismatch);
        }
        return (capabilities, null);
    }

    async Task<FetchResult> FetchLocationAsync(string location, string kind, SemaphoreSlim gate, CancellationToken token)
    {
        if (!DocumentLocation.TryResolve(location, options.IpfsGateways, out var urls)) return FetchResult.Fail(DiscoveryProblem.BadLocation);
        var result = FetchResult.Fail(DiscoveryProblem.Unreachable);
        foreach (var url in urls)
        {
            result = await FetchAsync(url, kind, DocumentLocation.KindOf(location), gate, token).ConfigureAwait(false);
            if (result.Body is not null) return result;
        }
        return result;
    }

    async Task<FetchResult> FetchAsync(Uri url, string kind, string source, SemaphoreSlim? gate, CancellationToken token)
    {
        if (gate is not null) await gate.WaitAsync(token).ConfigureAwait(false);
        var started = time.GetTimestamp();
        using var activity = Telemetry.Source.StartActivity(TfNetDiagnostics.FetchActivity);
        activity?.SetTag("tfnet.kind", kind);
        activity?.SetTag("tfnet.source", source);
        FetchResult result;
        try
        {
            result = await fetcher.FetchAsync(url, token).ConfigureAwait(false);
        }
        finally
        {
            gate?.Release();
        }
        var outcome = result.Problem?.ToString() ?? "ok";
        if (result.Problem is not null) activity?.SetStatus(ActivityStatusCode.Error, outcome);
        var tags = new TagList { { "kind", kind }, { "source", source }, { "outcome", outcome } };
        Telemetry.Fetches.Add(1, tags);
        Telemetry.FetchDuration.Record(time.GetElapsedTime(started).TotalSeconds, tags);
        return result;
    }
}

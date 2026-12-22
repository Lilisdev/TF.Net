using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TfNet.Discovery;
using Xunit;

namespace TfNet.Tests;

/// <summary>A server operator for tests: a key, its card and its capabilities, served by a <see cref="LocalHttpsServer"/>.</summary>
public sealed class TestOperator : IDisposable
{
    public static readonly DateTimeOffset Issued = new(2026, 12, 21, 0, 0, 0, TimeSpan.Zero);

    public TestOperator(LocalHttpsServer web, int port, string name = "EXAMPLE")
    {
        Web = web;
        Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Authority = web.Authority(port);
        Name = name;
        Id = ServerCards.ServerIdOf(Key);
    }

    public LocalHttpsServer Web { get; }
    public ECDsa Key { get; }
    public string Authority { get; }
    public string Name { get; }
    public string Id { get; }
    public string CapabilitiesUrl => $"https://{Authority}/.well-known/tfnet";

    public ServerCardDraft Draft(DateTimeOffset? issued = null, string? successor = null, string? name = "") =>
        new(issued ?? Issued, (issued ?? Issued).AddDays(30), name == "" ? Name : name, new Uri(CapabilitiesUrl), "FR", $"https://{Authority}/about", successor);

    /// <summary>Serves a signed card at <c>/cards/{file}</c> and returns its location.</summary>
    public string PublishCard(ServerCardDraft? draft = null, string file = "card.json")
    {
        var url = $"https://{Authority}/cards/{Id}/{file}";
        Web.Serve(url, ServerCards.Sign(Key, draft ?? Draft()));
        return url;
    }

    public string PublishRaw(byte[] envelope, string file)
    {
        var url = $"https://{Authority}/cards/{Id}/{file}";
        Web.Serve(url, envelope);
        return url;
    }

    /// <summary>An envelope over arbitrary card bytes, signed with this key.</summary>
    public byte[] SignRaw(string cardJson)
    {
        var bytes = Encoding.UTF8.GetBytes(cardJson);
        var signature = Key.SignData([.. "tfnet1/card"u8.ToArray(), .. bytes], HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return JsonSerializer.SerializeToUtf8Bytes(new { card = B64.Encode(bytes), signature = B64.Encode(signature) });
    }

    public void ServeCapabilities(string? serverId = null) =>
        Web.Serve(CapabilitiesUrl, Capabilities(serverId ?? Id, Authority));

    public static byte[] Capabilities(string serverId, string authority) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        tfnet = new[] { 1 },
        server_id = serverId,
        name = "EXAMPLE",
        ws = $"wss://{authority}/tfnet/1",
        games = new[] { new { id = "example-game", versions = new[] { "1.4" } } },
        features = new
        {
            lobbies = true, relay = true, turn = false, direct = true, spectators = 4, server_bots = Array.Empty<string>(), reports = false, leaderboard = false,
            queues = new object[]
            {
                new { name = "casual", game = "example-game", players = 2, rated = false, input = new { mode = "lockstep", tick_hz = 30, input_bytes = 1, neutral = "AA", delay = 3, max_prediction = 0, state_every = 30 } },
                new { name = "broken", game = "example-game", players = 2, rated = false, input = new { mode = "lockstep", tick_hz = 30, input_bytes = 2, neutral = "AA", delay = 3, max_prediction = 0, state_every = 30 } },
            },
        },
        limits = new { frame_bytes = 65536, messages_per_second = 20, local_players = 4, seats = 8 },
    });

    public void Dispose() => Key.Dispose();
}

public sealed class DiscoveryTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    static TfNetClient Client(LocalHttpsServer web, ISequenceStore? store = null, TimeSpan? documentTimeout = null, TimeSpan? discoveryTimeout = null, bool allowPrivate = true) => new(new TfNetClientOptions
    {
        AllowPrivateAddresses = allowPrivate,
        RemoteCertificateValidation = web.Trust,
        TimeProvider = new FixedClock(Now),
        SequenceStore = store ?? new InMemorySequenceStore(),
        IpfsGateways = [new Uri($"https://{web.Authority(3)}/")],
        DocumentTimeout = documentTimeout ?? TimeSpan.FromSeconds(10),
        DiscoveryTimeout = discoveryTimeout ?? TimeSpan.FromSeconds(60),
    });

    static string Index(LocalHttpsServer web, string file, params (string Id, string Card)[] entries)
    {
        var url = $"https://{web.Authority(0)}/{file}";
        web.Serve(url, JsonSerializer.SerializeToUtf8Bytes(new { tfnet = "index/1", servers = entries.Select(e => new { id = e.Id, card = e.Card }) }));
        return url;
    }

    static async Task<List<DiscoveredServer>> Discover(TfNetClient client, params string[] indexes)
    {
        var list = new List<DiscoveredServer>();
        list.AddRange(await client.DiscoverAsync(indexes));
        return list;
    }

    [Fact]
    public async Task Valid_card_with_matching_capabilities_is_verified()
    {
        await using var web = await LocalHttpsServer.StartAsync();
        using var op = new TestOperator(web, 1);
        op.ServeCapabilities();
        using var client = Client(web);
        var server = Assert.Single(await Discover(client, Index(web, "i.json", (op.Id, op.PublishCard()))));
        Assert.True(server.Verified);
        Assert.Null(server.Problem);
        Assert.Equal("EXAMPLE", server.Name);
        Assert.Equal(op.Id, server.Capabilities!.ServerId);
        Assert.Equal(new Uri($"wss://{op.Authority}/tfnet/1"), server.Capabilities.WebSocket);
        Assert.Equal(TestOperator.Issued.ToUnixTimeSeconds(), server.Card!.Sequence);
        Assert.All(web.Requests, r => Assert.False(r.HasAuthorization || r.HasCookie));
    }

    [Fact]
    public async Task Forged_altered_and_expired_cards_cost_only_their_entry()
    {
        await using var web = await LocalHttpsServer.StartAsync();
        using var good = new TestOperator(web, 1);
        using var forger = new TestOperator(web, 1, "FORGER");
        using var altered = new TestOperator(web, 1, "ALTERED");
        using var expired = new TestOperator(web, 1, "EXPIRED");
        using var early = new TestOperator(web, 1, "EARLY");
        good.ServeCapabilities();

        // Signed by another key than the one in the card.
        var forgedEnvelope = JsonSerializer.Deserialize<JsonElement>(ServerCards.Sign(forger.Key, good.Draft()));
        var victimCard = JsonSerializer.Deserialize<JsonElement>(ServerCards.Sign(good.Key, good.Draft()));
        var forged = JsonSerializer.SerializeToUtf8Bytes(new { card = victimCard.GetProperty("card").GetString(), signature = forgedEnvelope.GetProperty("signature").GetString() });
        // A signed card whose bytes were changed afterwards.
        var original = JsonSerializer.Deserialize<JsonElement>(ServerCards.Sign(altered.Key, altered.Draft()));
        var text = Encoding.UTF8.GetString(B64.Decode(original.GetProperty("card").GetString()!)).Replace("ALTERED", "ALTERES", StringComparison.Ordinal);
        var alteredEnvelope = JsonSerializer.SerializeToUtf8Bytes(new { card = B64.Encode(Encoding.UTF8.GetBytes(text)), signature = original.GetProperty("signature").GetString() });

        using var client = Client(web);
        var found = await Discover(client, Index(web, "i.json",
            (good.Id, good.PublishCard()),
            (forger.Id, forger.PublishRaw(forged, "forged.json")),
            (altered.Id, altered.PublishRaw(alteredEnvelope, "altered.json")),
            (expired.Id, expired.PublishCard(expired.Draft(Now.AddDays(-31)))),
            (early.Id, early.PublishCard(early.Draft(Now.AddMinutes(11))))));
        Assert.Equal(5, found.Count);
        Assert.True(found.Single(s => s.Id == good.Id).Verified);
        Assert.Equal(DiscoveryProblem.BadSignature, found.Single(s => s.Id == forger.Id).Problem);
        Assert.Equal(DiscoveryProblem.BadSignature, found.Single(s => s.Id == altered.Id).Problem);
        Assert.Equal(DiscoveryProblem.Expired, found.Single(s => s.Id == expired.Id).Problem);
        Assert.Equal(DiscoveryProblem.NotYetValid, found.Single(s => s.Id == early.Id).Problem);
        Assert.All(found.Where(s => s.Id != good.Id), s => Assert.False(s.Verified));
    }

    [Fact]
    public async Task Card_rules_two_to_five_are_enforced()
    {
        await using var web = await LocalHttpsServer.StartAsync();
        using var op = new TestOperator(web, 1);
        var key = B64.Encode(ExportPoint(op.Key));
        string Card(string sequence = "1766275200", string issued = "2025-12-21T00:00:00Z", string expires = "2026-01-20T00:00:00Z", string name = "\"OK\"", string caps = "https://play.example/.well-known/tfnet", string region = "\"FR\"") =>
            $"{{\"tfnet\":\"card/1\",\"key\":\"{key}\",\"sequence\":{sequence},\"issued\":\"{issued}\",\"expires\":\"{expires}\",\"name\":{name},\"capabilities\":\"{caps}\",\"region\":{region},\"successor\":null}}";
        var at = new DateTimeOffset(2025, 12, 22, 0, 0, 0, TimeSpan.Zero);
        Assert.Null(ServerCards.Verify(op.SignRaw(Card()), at).Problem);
        Assert.Equal(DiscoveryProblem.BadCapabilitiesUrl, ServerCards.Verify(op.SignRaw(Card(caps: "https://play.example/.well-known/tfnet?x=1")), at).Problem);
        Assert.Equal(DiscoveryProblem.BadCapabilitiesUrl, ServerCards.Verify(op.SignRaw(Card(caps: "https://u:p@play.example/.well-known/tfnet")), at).Problem);
        Assert.Equal(DiscoveryProblem.BadCapabilitiesUrl, ServerCards.Verify(op.SignRaw(Card(caps: "http://play.example/.well-known/tfnet")), at).Problem);
        Assert.Equal(DiscoveryProblem.BadCapabilitiesUrl, ServerCards.Verify(op.SignRaw(Card(caps: "https://play.example/x/.well-known/tfnet")), at).Problem);
        Assert.Equal(DiscoveryProblem.ValidityTooLong, ServerCards.Verify(op.SignRaw(Card(expires: "2026-01-20T00:00:01Z")), at).Problem);
        Assert.Equal(DiscoveryProblem.BadSequence, ServerCards.Verify(op.SignRaw(Card(sequence: "1766275201")), at).Problem);
        Assert.Equal(DiscoveryProblem.BadName, ServerCards.Verify(op.SignRaw(Card(name: "\"\"")), at).Problem);
        Assert.Equal(DiscoveryProblem.BadName, ServerCards.Verify(op.SignRaw(Card(name: "\"Cafe\u0301\"")), at).Problem); // not NFC (protocol.md §2)
        Assert.Null(ServerCards.Verify(op.SignRaw(Card(name: "\"Caf\u00e9\"")), at).Problem);
        Assert.Equal(DiscoveryProblem.BadName, ServerCards.Verify(op.SignRaw(Card(name: "\"" + new string('A', 33) + "\"")), at).Problem);
        Assert.Equal(DiscoveryProblem.BadName, ServerCards.Verify(op.SignRaw(Card(name: "\"A\\u0007B\"")), at).Problem);
        Assert.Equal(DiscoveryProblem.BadName, ServerCards.Verify(op.SignRaw(Card(name: "null")), at).Problem); // null name without successor
        Assert.Equal(DiscoveryProblem.BadRegion, ServerCards.Verify(op.SignRaw(Card(region: "\"fr\"")), at).Problem);
        Assert.Equal(DiscoveryProblem.BadRegion, ServerCards.Verify(op.SignRaw(Card(region: "null")), at).Problem);
    }

    internal static byte[] ExportPoint(ECDsa key)
    {
        var p = key.ExportParameters(false);
        return [4, .. p.Q.X!, .. p.Q.Y!];
    }

    [Theory]
    [InlineData("{\"card\":null,\"signature\":null}")]
    [InlineData("{\"card\":5,\"signature\":[]}")]
    [InlineData("{\"card\":\"!!!\",\"signature\":\"AA\"}")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("\"\\ud800\"")]
    public void Hostile_envelopes_are_malformed_never_exceptions(string envelope) =>
        Assert.Equal(DiscoveryProblem.Malformed, ServerCards.Verify(Encoding.UTF8.GetBytes(envelope), Now).Problem);

    [Theory]
    [InlineData("{\"tfnet\":\"card/1\",\"key\":KEY,\"sequence\":\"1\",\"issued\":\"2026-12-21T00:00:00Z\",\"expires\":\"2027-01-20T00:00:00Z\",\"name\":\"A\",\"capabilities\":\"https://a.example/.well-known/tfnet\"}")]
    [InlineData("{\"tfnet\":\"card/1\",\"key\":KEY,\"sequence\":1e400,\"issued\":\"2026-12-21T00:00:00Z\",\"expires\":\"2027-01-20T00:00:00Z\",\"name\":\"A\",\"capabilities\":\"https://a.example/.well-known/tfnet\"}")]
    [InlineData("{\"tfnet\":\"card/1\",\"key\":KEY,\"sequence\":99999999999999999999999,\"issued\":\"2026-12-21T00:00:00Z\",\"expires\":\"2027-01-20T00:00:00Z\",\"name\":\"A\",\"capabilities\":\"https://a.example/.well-known/tfnet\"}")]
    [InlineData("{\"tfnet\":\"card/1\",\"key\":KEY,\"sequence\":-62135596800,\"issued\":\"0001-01-01T00:00:00Z\",\"expires\":\"0001-01-31T00:00:00Z\",\"name\":\"A\",\"capabilities\":\"https://a.example/.well-known/tfnet\"}")]
    [InlineData("{\"tfnet\":\"card/1\",\"key\":KEY,\"sequence\":253402300799,\"issued\":\"9999-12-31T23:59:59Z\",\"expires\":\"9999-12-31T23:59:59Z\",\"name\":\"A\",\"capabilities\":\"https://a.example/.well-known/tfnet\"}")]
    [InlineData("{\"tfnet\":\"card/1\",\"key\":KEY,\"sequence\":1797811200,\"issued\":null,\"expires\":{},\"name\":\"A\",\"capabilities\":null}")]
    [InlineData("{\"tfnet\":\"card/1\",\"key\":KEY,\"sequence\":1797811200,\"issued\":\"2026-12-21T00:00:00Z\",\"expires\":\"2027-01-20T00:00:00Z\",\"name\":[1],\"capabilities\":\"https://a.example/.well-known/tfnet\",\"successor\":7}")]
    [InlineData("{\"tfnet\":\"card/1\",\"key\":KEY,\"key\":KEY,\"sequence\":1797811200,\"issued\":\"2026-12-21T00:00:00Z\",\"expires\":\"2027-01-20T00:00:00Z\",\"name\":\"A\",\"capabilities\":\"https://a.example/.well-known/tfnet\"}")]
    public void Hostile_signed_cards_are_refused_never_exceptions(string card)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var json = card.Replace("KEY", "\"" + B64.Encode(ExportPoint(key)) + "\"", StringComparison.Ordinal);
        var bytes = Encoding.UTF8.GetBytes(json);
        var signature = key.SignData([.. "tfnet1/card"u8.ToArray(), .. bytes], HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var envelope = JsonSerializer.SerializeToUtf8Bytes(new { card = B64.Encode(bytes), signature = B64.Encode(signature) });
        var check = ServerCards.Verify(envelope, Now);
        Assert.Null(check.Card);
        Assert.NotNull(check.Problem);
    }

    [Fact]
    public async Task Malformed_indexes_and_entries_cost_only_themselves()
    {
        await using var web = await LocalHttpsServer.StartAsync();
        using var op = new TestOperator(web, 1);
        op.ServeCapabilities();
        var card = op.PublishCard();
        var bad = $"https://{web.Authority(0)}/bad.json";
        web.Serve(bad, Encoding.UTF8.GetBytes("{\"tfnet\":\"index/1\",\"servers\":null}"));
        var weird = $"https://{web.Authority(0)}/weird.json";
        web.Serve(weird, Encoding.UTF8.GetBytes(
            "{\"tfnet\":\"index/1\",\"servers\":[null,7,{\"id\":null,\"card\":1},{\"id\":\"ABC\",\"card\":\"x\"},{\"id\":{},\"card\":[]}," +
            $"{{\"id\":\"{op.Id}\",\"card\":\"{card}\"}},{{\"id\":\"{new string('a', 32)}\",\"card\":\"ftp://x/y\"}}]}}"));
        var notJson = $"https://{web.Authority(0)}/garbage.json";
        web.Serve(notJson, Encoding.UTF8.GetBytes("\u0000\u00ff not json"));
        var deep = $"https://{web.Authority(0)}/deep.json";
        web.Serve(deep, Encoding.UTF8.GetBytes(new string('[', 5000) + new string(']', 5000)));
        using var client = Client(web);
        var found = await Discover(client, bad, weird, notJson, deep, $"https://{web.Authority(0)}/missing.json");
        Assert.Equal(2, found.Count);
        Assert.True(found.Single(s => s.Id == op.Id).Verified);
        Assert.Equal(DiscoveryProblem.BadLocation, found.Single(s => s.Id != op.Id).Problem);
    }

    [Fact]
    public async Task Malformed_capabilities_and_mismatched_server_id_are_refused()
    {
        await using var web = await LocalHttpsServer.StartAsync();
        using var mismatch = new TestOperator(web, 1);
        using var broken = new TestOperator(web, 2);
        mismatch.ServeCapabilities(serverId: new string('0', 32));
        web.Serve(broken.CapabilitiesUrl, Encoding.UTF8.GetBytes("{\"tfnet\":\"1\",\"server_id\":null,\"name\":{},\"ws\":7}"));
        using var client = Client(web);
        var found = await Discover(client, Index(web, "i.json", (mismatch.Id, mismatch.PublishCard()), (broken.Id, broken.PublishCard())));
        Assert.Equal(DiscoveryProblem.CapabilitiesMismatch, found.Single(s => s.Id == mismatch.Id).Problem);
        Assert.Equal(DiscoveryProblem.CapabilitiesMalformed, found.Single(s => s.Id == broken.Id).Problem);

        var e = await Assert.ThrowsAsync<DiscoveryException>(() => client.GetCapabilitiesAsync(new Uri(mismatch.CapabilitiesUrl), mismatch.Id));
        Assert.Equal(DiscoveryProblem.CapabilitiesMismatch, e.Problem);
        var caps = await client.GetCapabilitiesAsync(new Uri(mismatch.CapabilitiesUrl));
        Assert.Equal(new string('0', 32), caps.ServerId);
        Assert.True(caps.Features.Relay);
        Assert.False(caps.Features.Turn);
        Assert.True(caps.Features.Direct);
        Assert.Equal([1], caps.Versions);
        var queue = Assert.Single(caps.Features.Queues); // the queue whose neutral is not input_bytes long costs only itself
        Assert.Equal(("casual", 2, TfNet.Session.InputMode.Lockstep, 1), (queue.Name, queue.Players, queue.Input.Mode, queue.Input.InputBytes));
        Assert.Equal(20, caps.Limits.MessagesPerSecond);
    }

    [Fact]
    public async Task Index_listing_another_id_for_a_card_is_refused()
    {
        await using var web = await LocalHttpsServer.StartAsync();
        using var op = new TestOperator(web, 1);
        op.ServeCapabilities();
        using var client = Client(web);
        var found = Assert.Single(await Discover(client, Index(web, "i.json", (new string('b', 32), op.PublishCard()))));
        Assert.Equal(DiscoveryProblem.WrongServerId, found.Problem);
    }

    [Fact]
    public async Task Rolled_back_card_is_refused_and_sequence_persists_in_the_store()
    {
        await using var web = await LocalHttpsServer.StartAsync();
        using var op = new TestOperator(web, 1);
        op.ServeCapabilities();
        var store = new InMemorySequenceStore();
        var newer = op.PublishCard(op.Draft(TestOperator.Issued.AddDays(1)), "newer.json");
        using (var first = Client(web, store))
        {
            Assert.True(Assert.Single(await Discover(first, Index(web, "a.json", (op.Id, newer)))).Verified);
        }
        Assert.Equal(TestOperator.Issued.AddDays(1).ToUnixTimeSeconds(), await store.GetSequenceAsync(op.Id, default));

        // A new client (a restart) with the same store: an older card is a rollback.
        var older = op.PublishCard(op.Draft(), "older.json");
        using var second = Client(web, store);
        var refused = Assert.Single(await Discover(second, Index(web, "b.json", (op.Id, older))));
        Assert.Equal(DiscoveryProblem.RolledBack, refused.Problem);
        Assert.False(refused.Verified);
    }

    [Fact]
    public async Task Highest_valid_sequence_wins_across_indexes()
    {
        await using var web = await LocalHttpsServer.StartAsync();
        using var op = new TestOperator(web, 1);
        op.ServeCapabilities();
        var older = op.PublishCard(op.Draft(), "older.json");
        var newer = op.PublishCard(op.Draft(TestOperator.Issued.AddHours(5)), "newer.json");
        using var client = Client(web);
        var found = Assert.Single(await Discover(client, Index(web, "a.json", (op.Id, older)), Index(web, "b.json", (op.Id, newer))));
        Assert.Equal(TestOperator.Issued.AddHours(5).ToUnixTimeSeconds(), found.Card!.Sequence);
    }

    [Fact]
    public async Task Successor_is_followed_once_and_keeps_the_favourite()
    {
        await using var web = await LocalHttpsServer.StartAsync();
        using var oldKey = new TestOperator(web, 1);
        using var newKey = new TestOperator(web, 1);
        newKey.ServeCapabilities();
        var handover = oldKey.PublishCard(oldKey.Draft(successor: ServerCards.PublicKeyOf(newKey.Key)));
        using var client = Client(web);
        var found = await Discover(client, Index(web, "i.json", (oldKey.Id, handover), (newKey.Id, newKey.PublishCard())));
        var server = Assert.Single(found);
        Assert.Equal(newKey.Id, server.Id);
        Assert.Equal(oldKey.Id, server.PreviousId);
        Assert.True(server.Verified);
    }

    [Fact]
    public async Task Revocation_drops_the_old_id_and_is_kept_until_it_expires()
    {
        await using var web = await LocalHttpsServer.StartAsync();
        using var op = new TestOperator(web, 1);
        using var next = new TestOperator(web, 1);
        op.ServeCapabilities();
        var store = new InMemorySequenceStore();
        var revocation = op.PublishCard(op.Draft(successor: ServerCards.PublicKeyOf(next.Key), name: null), "revoke.json");
        using var client = Client(web, store);
        var revoked = Assert.Single(await Discover(client, Index(web, "a.json", (op.Id, revocation))));
        Assert.Equal(DiscoveryProblem.Revoked, revoked.Problem);
        Assert.Equal(next.Id, revoked.SuccessorId);
        Assert.Equal(TestOperator.Issued.AddDays(30), await store.GetRevokedUntilAsync(op.Id, default));

        // A later card from the revoked key (a thief) is still refused.
        var stolen = op.PublishCard(op.Draft(TestOperator.Issued.AddDays(1)), "stolen.json");
        var again = Assert.Single(await Discover(client, Index(web, "b.json", (op.Id, stolen))));
        Assert.Equal(DiscoveryProblem.Revoked, again.Problem);
        Assert.False(again.Verified);
    }

    [Fact]
    public async Task Redirect_is_refused_and_not_followed()
    {
        await using var web = await LocalHttpsServer.StartAsync();
        using var op = new TestOperator(web, 1);
        op.ServeCapabilities();
        var target = op.PublishCard();
        var moved = $"https://{web.Authority(2)}/moved.json";
        web.Serve(moved, new Answer(302, [], Location: target));
        using var client = Client(web);
        var found = Assert.Single(await Discover(client, Index(web, "i.json", (op.Id, moved))));
        Assert.Equal(DiscoveryProblem.Redirected, found.Problem);
        Assert.DoesNotContain(web.Requests, r => r.Path.StartsWith("/cards/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Documents_over_64_KiB_are_refused(bool chunked)
    {
        await using var web = await LocalHttpsServer.StartAsync();
        using var op = new TestOperator(web, 1);
        var big = $"https://{web.Authority(2)}/big.json";
        web.Serve(big, new Answer(200, new byte[64 * 1024 + 1], Chunked: chunked));
        var exact = $"https://{web.Authority(2)}/exact.json";
        web.Serve(exact, new Answer(200, Encoding.UTF8.GetBytes("{\"x\":\"" + new string('a', 64 * 1024 - 8) + "\"}"), Chunked: chunked));
        using var client = Client(web);
        var found = await Discover(client, Index(web, "i.json", (op.Id, big), (new string('c', 32), exact)));
        Assert.Equal(DiscoveryProblem.TooLarge, found.Single(s => s.Id == op.Id).Problem);
        Assert.Equal(DiscoveryProblem.Malformed, found.Single(s => s.Id != op.Id).Problem); // read in full, then refused as a card
    }

    [Fact]
    public async Task Slow_document_times_out_alone()
    {
        await using var web = await LocalHttpsServer.StartAsync();
        using var slow = new TestOperator(web, 1);
        using var fast = new TestOperator(web, 2);
        fast.ServeCapabilities();
        var slowUrl = $"https://{web.Authority(2)}/slow.json";
        web.Serve(slowUrl, new Answer(200, [], Delay: TimeSpan.FromSeconds(30)));
        using var client = Client(web, documentTimeout: TimeSpan.FromSeconds(2));
        var started = System.Diagnostics.Stopwatch.StartNew();
        var found = await Discover(client, Index(web, "i.json", (slow.Id, slowUrl), (fast.Id, fast.PublishCard())));
        Assert.Equal(DiscoveryProblem.Timeout, found.Single(s => s.Id == slow.Id).Problem);
        Assert.True(found.Single(s => s.Id == fast.Id).Verified);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Overall_deadline_ends_discovery_with_timeouts()
    {
        await using var web = await LocalHttpsServer.StartAsync();
        var entries = new List<(string, string)>();
        for (int i = 0; i < 10; i++)
        {
            var url = $"https://{web.Authority(2)}/slow{i}.json";
            web.Serve(url, new Answer(200, [], Delay: TimeSpan.FromSeconds(60)));
            entries.Add((i.ToString("x32", System.Globalization.CultureInfo.InvariantCulture), url));
        }
        using var client = Client(web, documentTimeout: TimeSpan.FromSeconds(50), discoveryTimeout: TimeSpan.FromSeconds(2));
        var started = System.Diagnostics.Stopwatch.StartNew();
        var found = await Discover(client, Index(web, "i.json", [.. entries]));
        Assert.Equal(10, found.Count);
        Assert.All(found, s => Assert.Equal(DiscoveryProblem.Timeout, s.Problem));
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Caller_cancellation_propagates()
    {
        await using var web = await LocalHttpsServer.StartAsync();
        var slow = $"https://{web.Authority(2)}/slow.json";
        web.Serve(slow, new Answer(200, [], Delay: TimeSpan.FromSeconds(60)));
        using var client = Client(web);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await client.DiscoverAsync([Index(web, "i.json", (new string('d', 32), slow))], cancel.Token);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetCapabilitiesAsync(new Uri($"https://{web.Authority(2)}/.well-known/tfnet"), null, new CancellationToken(true)));
    }

    [Fact]
    public async Task Fetches_run_in_parallel_at_most_eight_at_once()
    {
        await using var web = await LocalHttpsServer.StartAsync();
        var entries = new List<(string, string)>();
        for (int i = 0; i < 24; i++)
        {
            var url = $"https://{web.Authority(2)}/c{i}.json";
            web.Serve(url, new Answer(200, Encoding.UTF8.GetBytes("{}"), Delay: TimeSpan.FromMilliseconds(300)));
            entries.Add(((i + 1).ToString("x32", System.Globalization.CultureInfo.InvariantCulture), url));
        }
        using var client = Client(web);
        var found = await Discover(client, Index(web, "i.json", [.. entries]));
        Assert.Equal(24, found.Count);
        Assert.InRange(web.MaxInFlight, 2, 8);
    }

    [Fact]
    public async Task Ipfs_locations_are_read_through_the_gateway()
    {
        await using var web = await LocalHttpsServer.StartAsync();
        using var op = new TestOperator(web, 1);
        op.ServeCapabilities();
        web.Serve($"https://{web.Authority(3)}/ipns/k51qexample/card.json", ServerCards.Sign(op.Key, op.Draft()));
        web.Serve($"https://{web.Authority(3)}/ipfs/bafyexample/index.json", JsonSerializer.SerializeToUtf8Bytes(new { tfnet = "index/1", servers = new[] { new { id = op.Id, card = "/ipns/k51qexample/card.json" } } }));
        using var client = Client(web);
        var found = Assert.Single(await Discover(client, "/ipfs/bafyexample/index.json", "/ipns/../x", "/ipfs/a/../../etc"));
        Assert.True(found.Verified);
    }

    [Fact]
    public async Task Loopback_private_and_link_local_targets_are_refused_after_dns()
    {
        await using var web = await LocalHttpsServer.StartAsync();
        using var op = new TestOperator(web, 1);
        op.ServeCapabilities();
        var card = op.PublishCard();
        var index = Index(web, "i.json", (op.Id, card));
        using var client = Client(web, allowPrivate: false);
        Assert.Empty(await Discover(client, index, "https://localhost:" + web.Ports[0] + "/i.json", "https://10.0.0.1/i.json", "https://169.254.1.1/i.json", "https://[::1]/i.json", "https://[fe80::1]/i.json"));
        var e = await Assert.ThrowsAsync<DiscoveryException>(() => client.GetCapabilitiesAsync(new Uri(op.CapabilitiesUrl)));
        Assert.Equal(DiscoveryProblem.ForbiddenAddress, e.Problem);
        e = await Assert.ThrowsAsync<DiscoveryException>(() => client.GetCapabilitiesAsync(new Uri("https://localhost:" + web.Ports[1] + "/.well-known/tfnet")));
        Assert.Equal(DiscoveryProblem.ForbiddenAddress, e.Problem);
        Assert.Empty(web.Requests);
    }

    [Fact]
    public async Task Plain_http_and_credentials_in_locations_are_refused()
    {
        await using var web = await LocalHttpsServer.StartAsync();
        using var client = Client(web);
        var found = await Discover(client, Index(web, "i.json",
            (new string('1', 32), $"http://{web.Authority(1)}/c.json"),
            (new string('2', 32), $"https://user:pw@{web.Authority(1)}/c.json"),
            (new string('3', 32), "/ipns/")));
        Assert.All(found, s => Assert.Equal(DiscoveryProblem.BadLocation, s.Problem));
        Assert.Empty(await Discover(client, $"http://{web.Authority(0)}/i.json"));
        Assert.DoesNotContain(web.Requests, r => r.Path == "/c.json");
        var e = await Assert.ThrowsAsync<DiscoveryException>(() => client.GetCapabilitiesAsync(new Uri($"https://{web.Authority(1)}/other")));
        Assert.Equal(DiscoveryProblem.BadCapabilitiesUrl, e.Problem);
    }

    [Fact]
    public async Task Options_are_validated()
    {
        Assert.Throws<ArgumentException>(() => new TfNetClient(new TfNetClientOptions { IpfsGateways = [new Uri("http://ipfs.example/")] }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TfNetClient(new TfNetClientOptions { DocumentTimeout = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TfNetClient(new TfNetClientOptions { DiscoveryTimeout = TimeSpan.FromSeconds(-1) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TfNetClient(new TfNetClientOptions { MaxParallelFetches = 9 }));
        Assert.Throws<ArgumentNullException>(() => new TfNetClient(new TfNetClientOptions { SequenceStore = null! }));
        var client = new TfNetClient(new TfNetClientOptions());
        client.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.DiscoverAsync([]));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.GetCapabilitiesAsync(new Uri("https://a.example/.well-known/tfnet")));
    }
}

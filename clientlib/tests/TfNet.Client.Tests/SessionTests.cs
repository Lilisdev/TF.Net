using System.Text.Json;
using System.Text.Json.Nodes;
using TfNet.Peer;
using TfNet.Session;
using Xunit;

namespace TfNet.Tests;

public sealed class SessionTests : IAsyncLifetime
{
    public static readonly MatchInput Input = new(InputMode.Rollback, 60, 2, new byte[] { 0, 1 }, 2, 8, 60);

    LocalTfNetServer server = null!;
    TfNetClient client = null!;
    readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));

    public async Task InitializeAsync()
    {
        server = await LocalTfNetServer.StartAsync();
        client = new TfNetClient(new TfNetClientOptions { AllowPrivateAddresses = true, RemoteCertificateValidation = server.Trust });
    }

    public async Task DisposeAsync()
    {
        client.Dispose();
        await server.DisposeAsync();
        timeout.Dispose();
    }

    SessionOptions Options(string build = "b7c1e0", string game = "example-game") => new()
    {
        WebSocket = server.WebSocketUrl,
        ExpectedServerId = server.ServerId,
        Game = new GameInfo(game, "1.4", build),
    };

    CancellationToken Soon => timeout.Token;

    static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    static async Task<T> Next<T>(TfNetSession session, CancellationToken token, Func<T, bool>? where = null) where T : SessionEvent
    {
        await foreach (var e in session.ReadEventsAsync(token))
        {
            if (e is T match && (where is null || where(match))) return match;
        }
        throw new InvalidOperationException("session closed");
    }

    /// <summary>Waits until the server received a client message of <paramref name="type"/>, and returns the latest one (polling, bounded by the test timeout).</summary>
    async Task<JsonObject> Sent(string type)
    {
        while (true)
        {
            var found = server.Messages.LastOrDefault(m => m["type"]?.GetValue<string>() == type);
            if (found is not null) return found;
            await Task.Delay(20, Soon);
        }
    }

    async Task<(TfNetSession Host, TfNetSession Guest, LobbyState Lobby)> TwoInALobby(SessionOptions? hostOptions = null, SessionOptions? guestOptions = null)
    {
        var host = await client.ConnectAsync(hostOptions ?? Options());
        var guest = await client.ConnectAsync(guestOptions ?? Options());
        var created = await host.CreateLobbyAsync(LobbyVisibility.Public, Json("{\"map\":1}"), Input, 3, [new LocalPlayer(0)]);
        var joined = await guest.JoinLobbyAsync(created.Lobby, [new LocalPlayer(0, Name: "GUEST")]);
        return (host, guest, joined);
    }

    [Fact]
    public async Task Hello_carries_a_nonce_and_features_and_the_server_proof_verifies()
    {
        await using var session = await client.ConnectAsync(Options() with { Features = ["lobbies", "relay", "direct", "turn"] });
        var hello = await Sent("hello");
        Assert.Equal(32, B64.Decode(hello["nonce"]!.GetValue<string>()).Length);
        Assert.Equal(["lobbies", "relay", "direct", "turn"], hello["features"]!.AsArray().Select(f => f!.GetValue<string>()));
        Assert.Equal(1u, hello["id"]!.GetValue<uint>());
        Assert.True(session.ServerVerified);
        Assert.Equal(server.ServerId, session.Welcome.ServerId);
        Assert.Equal(["lobbies", "relay", "direct"], session.Welcome.Features);
        Assert.Equal(5, session.Welcome.HeartbeatSeconds);
        Assert.NotNull(session.SessionSecret);
    }

    [Fact]
    public async Task No_direct_link_leaves_direct_out_of_hello_and_the_match()
    {
        var (host, guest, lobby) = await TwoInALobby(guestOptions: Options() with { AllowDirectLink = false });
        await using var _ = host;
        await using var __ = guest;
        var hellos = server.Messages.Where(m => m["type"]!.GetValue<string>() == "hello").ToList();
        Assert.Contains(hellos, h => h["features"]!.AsArray().Select(f => f!.GetValue<string>()).Contains("direct"));
        Assert.Contains(hellos, h => !h["features"]!.AsArray().Select(f => f!.GetValue<string>()).Contains("direct"));
        Assert.DoesNotContain("direct", guest.Welcome.Features);
        var prepare = await host.StartMatchAsync(lobby.Revision, Soon);
        Assert.False(prepare.DirectAllowed);
    }

    [Fact]
    public async Task Without_an_expected_server_id_the_session_is_unverified()
    {
        await using var session = await client.ConnectAsync(Options() with { ExpectedServerId = null });
        Assert.False(session.ServerVerified);
        Assert.Equal(server.ServerId, session.Welcome.ServerId); // the ID of welcome.key, for identify
        using var identity = PlayerIdentity.Create();
        Assert.Equal(identity.PlayerId, await session.IdentifyAsync(identity, "LILI"));
    }

    [Fact]
    public async Task A_bad_proof_or_another_server_id_fails_with_server_not_verified()
    {
        var other = await Assert.ThrowsAsync<TfNetSessionException>(() => client.ConnectAsync(Options() with { ExpectedServerId = new string('0', 32) }));
        Assert.Equal(SessionErrorCode.ServerNotVerified, other.Code);
        server.CorruptProof = true;
        var forged = await Assert.ThrowsAsync<TfNetSessionException>(() => client.ConnectAsync(Options()));
        Assert.Equal(SessionErrorCode.ServerNotVerified, forged.Code);
        await using var unverified = await client.ConnectAsync(Options() with { ExpectedServerId = null });
        Assert.False(unverified.ServerVerified);
    }

    [Fact]
    public async Task Hello_for_an_unknown_game_maps_to_game_unsupported()
    {
        var e = await Assert.ThrowsAsync<TfNetSessionException>(() => client.ConnectAsync(Options(game: "other-game")));
        Assert.Equal(SessionErrorCode.GameUnsupported, e.Code);
    }

    [Fact]
    public async Task Identify_with_a_good_signature_returns_player_id()
    {
        await using var session = await client.ConnectAsync(Options());
        using var identity = PlayerIdentity.Create();
        Assert.Equal(identity.PlayerId, await session.IdentifyAsync(identity, "LILI"));
    }

    [Fact]
    public async Task Identified_local_player_gets_the_proven_player_id_and_guests_none()
    {
        await using var session = await client.ConnectAsync(Options());
        var anonymous = await Assert.ThrowsAsync<TfNetSessionException>(() => session.CreateLobbyAsync(LobbyVisibility.Public, Json("{}"), Input, 2, [new LocalPlayer(0, Identified: true)]));
        Assert.Equal(SessionErrorCode.NotAllowed, anonymous.Code);
        using var identity = PlayerIdentity.Create();
        await session.IdentifyAsync(identity, "LILI");
        var lobby = await session.CreateLobbyAsync(LobbyVisibility.Public, Json("{}"), Input, 2, [new LocalPlayer(0, Identified: true), new LocalPlayer(1, Name: "LILI+1")]);
        var create = await Sent("lobby.create");
        Assert.Equal([true, null], create["players"]!.AsArray().Select(p => (bool?)p!["identified"]?.GetValue<bool>()));
        Assert.DoesNotContain(create["players"]!.AsArray(), p => p!["player_id"] is not null);
        Assert.Equal(identity.PlayerId, lobby.Seats[0].PlayerId);
        Assert.Null(lobby.Seats[1].PlayerId);
        await Assert.ThrowsAsync<ArgumentException>(() => session.JoinLobbyAsync(lobby.Lobby, [new LocalPlayer(0, Identified: true), new LocalPlayer(1, Identified: true)]));
    }

    [Fact]
    public async Task Errors_map_to_codes_and_requests_get_distinct_ids()
    {
        await using var session = await client.ConnectAsync(Options());
        var notFound = await Assert.ThrowsAsync<TfNetSessionException>(() => session.JoinLobbyAsync("AAAAAAAAAAAAAAAAAAAAAA", [new LocalPlayer(0)]));
        Assert.Equal(SessionErrorCode.NotFound, notFound.Code);
        var off = await Assert.ThrowsAsync<TfNetSessionException>(() => session.RequestTurnAsync("AAAAAAAAAAAAAAAAAAAAAA"));
        Assert.Equal(SessionErrorCode.FeatureOff, off.Code);
        var notAllowed = await Assert.ThrowsAsync<TfNetSessionException>(() => session.StartMatchAsync(1));
        Assert.Equal(SessionErrorCode.NotAllowed, notAllowed.Code);
        Assert.NotEqual(notFound.RequestId, off.RequestId);
        var badRules = await Assert.ThrowsAsync<TfNetSessionException>(() => session.JoinQueueAsync("casual", Json("[1]"), [new LocalPlayer(0)]));
        Assert.Equal(SessionErrorCode.BadRules, badRules.Code);
        await Assert.ThrowsAsync<ArgumentException>(() => session.JoinQueueAsync("casual", Json("{\"a\":9007199254740992}"), [new LocalPlayer(0)]));
    }

    [Fact]
    public async Task Rate_limited_error_carries_retry_after()
    {
        await using var session = await client.ConnectAsync(Options());
        server.Injected.Enqueue("{\"type\":\"error\",\"code\":\"rate_limited\",\"retry_after_s\":3}");
        _ = await session.ListLobbiesAsync(cancellationToken: Soon);
        var error = await Next<SessionErrorEvent>(session, Soon);
        Assert.Equal(SessionErrorCode.RateLimited, error.Code);
        Assert.Equal(TimeSpan.FromSeconds(3), error.RetryAfter);
    }

    [Fact]
    public async Task Lobby_flow_create_join_ok_answers_and_state_events()
    {
        await using var host = await client.ConnectAsync(Options());
        await using var guest = await client.ConnectAsync(Options());
        var rules = Json("{\"mode\":\"versus\",\"map\":3,\"rounds\":5}");
        var created = await host.CreateLobbyAsync(LobbyVisibility.Private, rules, Input, 4, [new LocalPlayer(0, Name: "A"), new LocalPlayer(1, Name: "B")]);
        Assert.Equal("d1", created.You);
        Assert.Equal(created.Host, host.Device);
        Assert.Equal(LobbyVisibility.Private, created.Visibility);
        Assert.Equal("K7QX2P", created.Code);
        Assert.Equal(Input.Neutral.ToArray(), created.Input.Neutral.ToArray());
        Assert.Equal(2, created.Seats.Count(s => s.Kind == SeatKind.Human));
        Assert.Equal(MatchAgreement.RulesHash(rules), created.RulesHash);
        Assert.Equal("AAE", (await Sent("lobby.create"))["input"]!["neutral"]!.GetValue<string>());

        var wrong = await Assert.ThrowsAsync<TfNetSessionException>(() => guest.JoinLobbyAsync(created.Lobby, [new LocalPlayer(0)], "WRONG1"));
        Assert.Equal(SessionErrorCode.WrongCode, wrong.Code);
        var joined = await guest.JoinLobbyAsync(created.Lobby, [new LocalPlayer(0)], created.Code);
        Assert.Equal("d2", joined.You);
        Assert.Equal("d2", guest.Device);
        Assert.Equal("d1", host.Device);
        var pushed = await Next<LobbyStateEvent>(host, Soon, e => e.State.Revision == joined.Revision);
        Assert.Equal("d1", pushed.State.You); // the only field that differs between recipients

        await guest.UpdateSeatAsync(2, Json("{\"character\":4}"), ready: true, name: "ROBIN", cancellationToken: Soon);
        var ready = (await Next<LobbyStateEvent>(guest, Soon, e => e.State.Seats[2].Ready)).State;
        Assert.Equal(4, ready.Seats[2].Choice!.Value.GetProperty("character").GetInt32());
        Assert.Equal("ROBIN", ready.Seats[2].Name);

        var notMine = await Assert.ThrowsAsync<TfNetSessionException>(() => guest.UpdateSeatAsync(0, ready: true));
        Assert.Equal(SessionErrorCode.NotAllowed, notMine.Code);
        var stale = await Assert.ThrowsAsync<TfNetSessionException>(() => host.UpdateLobbyAsync(created.Revision, rules: Json("{\"map\":4}")));
        Assert.Equal(SessionErrorCode.StaleRevision, stale.Code);
        await host.UpdateLobbyAsync(ready.Revision, rules: Json("{\"map\":4}"), input: Input with { Delay = 3 }, newCode: true, cancellationToken: Soon);
        var update = await Sent("lobby.update");
        Assert.True(update["new_code"]!.GetValue<bool>());
        Assert.Equal(3, update["input"]!["delay"]!.GetValue<int>());
        var updated = (await Next<LobbyStateEvent>(host, Soon, e => e.State.Input.Delay == 3)).State;
        Assert.Equal("M8RY3Q", updated.Code);
        Assert.All(updated.Seats.Where(s => s.Kind == SeatKind.Human), s => Assert.False(s.Ready)); // changed rules reset ready
    }

    [Fact]
    public async Task Lobby_update_with_a_bad_input_is_refused_with_bad_input()
    {
        await using var host = await client.ConnectAsync(Options());
        var created = await host.CreateLobbyAsync(LobbyVisibility.Public, Json("{}"), Input, 2, [new LocalPlayer(0)]);
        server.Injected.Enqueue("{\"type\":\"error\",\"re\":3,\"code\":\"bad_input\"}");
        var e = await Assert.ThrowsAsync<TfNetSessionException>(() => host.UpdateLobbyAsync(created.Revision, input: Input, cancellationToken: Soon));
        Assert.Equal(SessionErrorCode.BadInput, e.Code);
        Assert.Throws<ArgumentException>(() => { _ = host.UpdateLobbyAsync(created.Revision, input: Input with { Neutral = new byte[3] }); });
    }

    [Fact]
    public async Task Leave_kick_bots_and_seat_clear_use_ok_and_lobby_left()
    {
        var (host, guest, lobby) = await TwoInALobby();
        await using var _ = host;
        await using var __ = guest;
        await host.SetBotAsync(2, "example-bot@3", BotLocation.Server, Soon);
        Assert.Equal("server", (await Sent("seat.bot"))["where"]!.GetValue<string>());
        var withBot = (await Next<LobbyStateEvent>(host, Soon, e => e.State.Seats.Any(s => s.Kind == SeatKind.Bot))).State;
        Assert.Equal("example-bot@3", withBot.Seats.First(s => s.Kind == SeatKind.Bot).Bot);
        var botSeat = withBot.Seats.First(s => s.Kind == SeatKind.Bot).Seat;
        await host.ClearSeatAsync(botSeat, Soon);
        await Next<LobbyStateEvent>(host, Soon, e => e.State.Seats.All(s => s.Kind != SeatKind.Bot));

        await host.KickAsync(lobby.Seats.First(s => s.Device == guest.Device).Seat, Soon);
        var kicked = await Next<LobbyLeftEvent>(guest, Soon);
        Assert.Equal((lobby.Lobby, LobbyLeftReason.Kicked), (kicked.Lobby, kicked.Reason));
        Assert.Null(guest.Device);

        await host.LeaveLobbyAsync(Soon);
        var left = await Next<LobbyLeftEvent>(host, Soon);
        Assert.Equal(LobbyLeftReason.Left, left.Reason);
        Assert.Null(host.Device);
    }

    [Fact]
    public async Task Queue_join_sends_rules_and_status_repeats()
    {
        await using var session = await client.ConnectAsync(Options());
        var rules = Json("{\"mode\":\"versus\"}");
        var status = await session.JoinQueueAsync("casual", rules, [new LocalPlayer(0)]);
        Assert.Equal("casual", status.Queue);
        Assert.Equal(30u, status.EstimateSeconds);
        var join = await Sent("queue.join");
        Assert.Equal("versus", join["rules"]!["mode"]!.GetValue<string>());
        Assert.Null(join["rules_hash"]);
        var again = await Next<QueueStatusEvent>(session, Soon);
        Assert.Equal(10u, again.WaitingSeconds);
        await session.LeaveQueueAsync(Soon);
    }

    [Fact]
    public async Task Match_prepare_sends_ready_with_the_agreement_and_server_goes()
    {
        var (host, guest, joined) = await TwoInALobby();
        await using var _ = host;
        await using var __ = guest;
        var prepare = await host.StartMatchAsync(joined.Revision);
        Assert.NotNull(prepare.Agreement);
        Assert.Null(prepare.Rejected);
        Assert.Equal((byte)0, prepare.LocalPeer);
        Assert.Equal(2, prepare.Peers.Count);
        Assert.Equal(2, prepare.Input.InputBytes);
        Assert.Equal(new GameInfo("example-game", "1.4", "b7c1e0"), prepare.Game);
        var guestPrepared = await Next<MatchPreparedEvent>(guest, Soon);
        Assert.Equal((byte)1, guestPrepared.Prepare.LocalPeer); // match.prepare.self
        Assert.Equal(prepare.Agreement, guestPrepared.Prepare.Agreement);
        var go = await Next<MatchGoEvent>(host, Soon);
        Assert.Equal(prepare.Match, go.Match);
        Assert.DoesNotContain("report_token", go.ToString(), StringComparison.Ordinal);
        Assert.Contains("match.ready", server.Received);
    }

    [Fact]
    public async Task Prepare_for_another_game_build_is_rejected_with_game()
    {
        var (host, guest, joined) = await TwoInALobby(guestOptions: Options("modded"));
        await using var _ = host;
        await using var __ = guest;
        var prepare = await host.StartMatchAsync(joined.Revision);
        Assert.NotNull(prepare.Agreement);
        var guestPrepare = (await Next<MatchPreparedEvent>(guest, Soon)).Prepare;
        Assert.Equal(MatchRejectReason.Game, guestPrepare.Rejected);
        Assert.Null(guestPrepare.Agreement);
        Assert.Equal("game", (await Sent("match.reject"))["reason"]!.GetValue<string>());
        var abort = await Next<MatchAbortEvent>(host, Soon);
        Assert.Equal(MatchAbortReason.Reject, abort.Reason);
    }

    [Fact]
    public async Task Prepare_whose_rules_do_not_match_rules_hash_is_rejected_without_ready()
    {
        server.CorruptPrepareRules = true;
        await using var host = await client.ConnectAsync(Options());
        var created = await host.CreateLobbyAsync(LobbyVisibility.Public, Json("{\"map\":1}"), Input, 1, [new LocalPlayer(0)]);
        var prepare = await host.StartMatchAsync(created.Revision);
        Assert.Null(prepare.Agreement);
        Assert.Equal(MatchRejectReason.RulesHash, prepare.Rejected);
        var reject = await Sent("match.reject"); // the client sends reject or ready, never both
        Assert.Equal("rules_hash", reject["reason"]!.GetValue<string>());
        Assert.Equal(prepare.Match, reject["match"]!.GetValue<string>());
        Assert.DoesNotContain("match.ready", server.Received);
    }

    [Fact]
    public async Task Prepare_whose_peers_do_not_match_the_seats_is_rejected_as_invalid()
    {
        server.CorruptPreparePeers = true;
        var (host, guest, joined) = await TwoInALobby();
        await using var _ = host;
        await using var __ = guest;
        var prepare = await host.StartMatchAsync(joined.Revision);
        Assert.Equal(MatchRejectReason.Invalid, prepare.Rejected);
        Assert.Null(prepare.Agreement);
        Assert.Equal("invalid", (await Sent("match.reject"))["reason"]!.GetValue<string>());
        Assert.DoesNotContain("match.ready", server.Received);
    }

    [Fact]
    public async Task Unknown_and_malformed_server_messages_are_survived()
    {
        await using var session = await client.ConnectAsync(Options());
        server.Injected.Enqueue("{\"type\":\"future.thing\",\"id\":9,\"x\":1}");
        server.Injected.Enqueue("not json at all");
        server.Injected.Enqueue("{\"type\":\"lobby.state\",\"lobby\":null}");
        server.Injected.Enqueue("{\"type\":\"error\",\"code\":\"brand_new_code\"}");
        var e = await Assert.ThrowsAsync<TfNetSessionException>(() => session.JoinLobbyAsync("AAAAAAAAAAAAAAAAAAAAAA", [new LocalPlayer(0)]));
        Assert.Equal(SessionErrorCode.NotFound, e.Code);
        var unknown = await Next<UnknownMessageEvent>(session, Soon);
        Assert.Equal("future.thing", unknown.Type);
        var error = await Next<SessionErrorEvent>(session, Soon);
        Assert.Equal(SessionErrorCode.Unknown, error.Code);
        // §2: the client answered the unknown type with unknown_type.
        Assert.Equal("unknown_type", (await Sent("error"))["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Results_desync_silent_report_and_drop_reach_their_side()
    {
        await using var session = await client.ConnectAsync(Options());
        await session.SendResultAsync("AAAAAAAAAAAAAAAAAAAAAA", 9123, Json("{\"winner\":0}"), [new SeatPlace(2, 2), new SeatPlace(0, 1), new SeatPlace(1, 2)], 0x0001020304050607);
        await session.ReportDesyncAsync("AAAAAAAAAAAAAAAAAAAAAA", 3600);
        await session.ReportPeerSilentAsync("AAAAAAAAAAAAAAAAAAAAAA", 1, 1200, new byte[] { 0, 1, 0, 1 });
        var result = await Sent("match.result");
        Assert.Equal("AAECAwQFBgc", result["state_hash"]!.GetValue<string>());
        Assert.Equal("[{\"seat\":0,\"place\":1},{\"seat\":1,\"place\":2},{\"seat\":2,\"place\":2}]", result["places"]!.ToJsonString());
        Assert.Null(result["scores"]);
        Assert.Equal(3600, (await Sent("match.desync"))["tick"]!.GetValue<int>());
        var silent = await Sent("match.peer_silent");
        Assert.Equal((1, 1200, "AAEAAQ"), (silent["peer"]!.GetValue<int>(), silent["held"]!.GetValue<int>(), silent["inputs"]!.GetValue<string>()));
        Assert.Throws<ArgumentException>(() => { _ = session.SendResultAsync("AAAAAAAAAAAAAAAAAAAAAA", 1, Json("{}"), [new SeatPlace(0, 0)], 0); });

        server.Injected.Enqueue("{\"type\":\"match.drop\",\"match\":\"BwcHBwcHBwcHBwcHBwcHBw\",\"peer\":1,\"from_tick\":1201,\"first_tick\":1199,\"inputs\":\"AAEAAQ\"}");
        server.Injected.Enqueue("{\"type\":\"match.end\",\"match\":\"BwcHBwcHBwcHBwcHBwcHBw\",\"outcome\":{\"winner\":0},\"places\":[{\"seat\":0,\"place\":1},{\"seat\":1,\"place\":1}],\"rated\":false}");
        _ = await session.ListLobbiesAsync(cancellationToken: Soon);
        var drop = await Next<MatchDropEvent>(session, Soon);
        Assert.Equal(((byte)1, 1201u, 1199u), (drop.Peer, drop.FromTick, drop.FirstTick));
        Assert.Equal(new byte[] { 0, 1, 0, 1 }, drop.Inputs.ToArray());
        var end = await Next<MatchEndEvent>(session, Soon);
        Assert.Equal([new SeatPlace(0, 1), new SeatPlace(1, 1)], end.Places);
    }

    [Fact]
    public async Task Cancellation_of_a_request_propagates()
    {
        await using var session = await client.ConnectAsync(Options());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.ListLobbiesAsync(cancellationToken: new CancellationToken(true)));
    }

    [Fact]
    public async Task Session_options_are_validated()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => client.ConnectAsync(Options() with { WebSocket = new Uri("ws://127.0.0.1/x") }));
        await Assert.ThrowsAsync<ArgumentException>(() => client.ConnectAsync(Options() with { ExpectedServerId = "ABC" }));
        await Assert.ThrowsAsync<ArgumentException>(() => client.ConnectAsync(Options() with { Features = ["warp"] }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.ConnectAsync(Options() with { MaxFrameBytes = 100 }));
    }

    [Fact]
    public async Task Session_to_a_private_address_is_refused_by_default()
    {
        using var strict = new TfNetClient(new TfNetClientOptions { RemoteCertificateValidation = server.Trust });
        var e = await Assert.ThrowsAsync<TfNetSessionException>(() => strict.ConnectAsync(Options()));
        Assert.Equal(SessionErrorCode.ForbiddenAddress, e.Code);
        Assert.Empty(server.Received);
    }

    [Fact]
    public async Task Session_with_an_untrusted_certificate_fails_with_tls()
    {
        using var untrusting = new TfNetClient(new TfNetClientOptions { AllowPrivateAddresses = true });
        var e = await Assert.ThrowsAsync<TfNetSessionException>(() => untrusting.ConnectAsync(Options()));
        Assert.Equal(SessionErrorCode.Tls, e.Code);
        Assert.Empty(server.Received);
    }

    [Fact]
    public async Task Connect_fails_with_timeout_when_welcome_never_comes()
    {
        server.SilentHello = true;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        // The caller's own token (10 s) only bounds a broken build: then it cancels and the assertion sees OperationCanceledException.
        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var e = await Assert.ThrowsAsync<TfNetSessionException>(() => client.ConnectAsync(Options() with { RequestTimeout = TimeSpan.FromSeconds(1) }, caller.Token));
        Assert.Equal(SessionErrorCode.Timeout, e.Code);
        Assert.Contains("hello", server.Received); // the socket, TLS and upgrade worked: only welcome was missing
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task Connect_fails_with_timeout_when_tls_never_answers()
    {
        // A TCP listener that accepts and never speaks: the TLS handshake hangs.
        using var mute = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        mute.Start();
        var url = new Uri($"wss://127.0.0.1:{((System.Net.IPEndPoint)mute.LocalEndpoint).Port}/tfnet/1");
        var e = await Assert.ThrowsAsync<TfNetSessionException>(() => client.ConnectAsync(Options() with { WebSocket = url, RequestTimeout = TimeSpan.FromSeconds(1) }, Soon));
        Assert.Equal(SessionErrorCode.Timeout, e.Code);
    }

    [Fact]
    public async Task Caller_cancellation_of_connect_is_not_a_timeout()
    {
        server.SilentHello = true;
        using var cancel = new CancellationTokenSource();
        var connecting = client.ConnectAsync(Options(), cancel.Token);
        await Sent("hello");
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);
    }

    [Fact]
    public async Task Request_without_answer_fails_with_timeout()
    {
        await using var session = await client.ConnectAsync(Options() with { RequestTimeout = TimeSpan.FromMilliseconds(500) });
        var e = await Assert.ThrowsAsync<TfNetSessionException>(() => session.GetProfileAsync(new string('a', 32), Soon));
        Assert.Equal(SessionErrorCode.Timeout, e.Code);
        Assert.NotNull(e.RequestId);
    }

    [Fact]
    public async Task Signal_reaches_the_other_peer()
    {
        var (host, guest, joined) = await TwoInALobby();
        await using var _ = host;
        await using var __ = guest;
        var prepare = await host.StartMatchAsync(joined.Revision);
        await host.SignalAsync(prepare.Match, 1, Json("{\"sdp\":\"v=0\",\"kind\":\"offer\"}"));
        var signal = await Next<SignalEvent>(guest, Soon);
        Assert.Equal((byte)0, signal.From);
        Assert.Equal("offer", signal.Data.GetProperty("kind").GetString());
    }

    [Fact]
    public async Task Relay_ticket_binds_and_carries_input_datagrams_between_peers()
    {
        var (host, guest, joined) = await TwoInALobby();
        await using var _ = host;
        await using var __ = guest;
        Assert.NotEqual(host.Device, guest.Device);
        var prepare = await host.StartMatchAsync(joined.Revision);
        var guestPrepare = (await Next<MatchPreparedEvent>(guest, Soon)).Prepare;
        Assert.Equal((byte)1, guestPrepare.LocalPeer);

        var hostTicket = await host.OpenRelayAsync(prepare.Match);
        var guestTicket = await guest.OpenRelayAsync(prepare.Match);
        Assert.Null((await Sent("relay.open"))["role"]);
        Assert.DoesNotContain(Convert.ToBase64String(hostTicket.Token.Span), hostTicket.ToString(), StringComparison.Ordinal);
        using var hostRelay = await client.OpenRelayAsync(hostTicket);
        using var guestRelay = await client.OpenRelayAsync(guestTicket);

        static InputExchange Exchange(MatchPrepare p) => new(new InputExchangeOptions
        {
            Match = p.Match,
            LocalPeer = p.LocalPeer!.Value,
            Peers = p.Peers.Select(x => new InputPeer(x.Peer, x.Seats)).ToList(),
            InputBytes = p.Input.InputBytes,
            Neutral = p.Input.Neutral,
            Delay = p.Input.Delay,
            StateEvery = p.Input.StateEvery,
        });
        var a = Exchange(prepare);
        var b = Exchange(guestPrepare);
        a.AddLocalInputs([1, 2]);
        b.AddLocalInputs([3, 4]);
        foreach (var d in a.TakeOutgoing()) await hostRelay.SendAsync(d.To, d.Bytes);
        foreach (var d in b.TakeOutgoing()) await guestRelay.SendAsync(d.To, d.Bytes);
        await foreach (var d in guestRelay.ReceiveAllAsync(Soon))
        {
            Assert.Equal((byte)0, d.From);
            Assert.True(b.Receive(d.Payload.Span));
            if (b.ReceivedTick(0) >= 2) break;
        }
        await foreach (var d in hostRelay.ReceiveAllAsync(Soon))
        {
            Assert.True(a.Receive(d.Payload.Span));
            if (a.ReceivedTick(1) >= 2) break;
        }
        Assert.Equal(2, a.ConfirmedTick);
        Assert.True(b.TryGetInput(2, 0, out var hostInput));
        Assert.Equal(new byte[] { 1, 2 }, hostInput.ToArray());
        Assert.True(b.TryGetInput(0, 0, out var neutral));
        Assert.Equal(new byte[] { 0, 1 }, neutral.ToArray()); // ticks below delay read input.neutral
    }

    [Fact]
    public async Task Relay_that_never_answers_hello_fails_with_no_answer()
    {
        server.RelayAnswersHello = false;
        await using var host = await client.ConnectAsync(Options());
        var created = await host.CreateLobbyAsync(LobbyVisibility.Public, Json("{}"), Input, 1, [new LocalPlayer(0)]);
        var prepare = await host.StartMatchAsync(created.Revision);
        var ticket = await host.OpenRelayAsync(prepare.Match);
        var e = await Assert.ThrowsAsync<RelayException>(() => client.OpenRelayAsync(ticket, TimeSpan.FromSeconds(2)));
        Assert.Equal(RelayProblem.NoAnswer, e.Problem);
    }

    [Fact]
    public async Task Relay_ticket_with_a_bad_or_private_address_is_refused()
    {
        var bad = await Assert.ThrowsAsync<RelayException>(() => client.OpenRelayAsync(new RelayTicket("m", "no-port", new byte[16], 60)));
        Assert.Equal(RelayProblem.BadAddress, bad.Problem);
        using var strict = new TfNetClient(new TfNetClientOptions());
        var e = await Assert.ThrowsAsync<RelayException>(() => strict.OpenRelayAsync(new RelayTicket("m", $"127.0.0.1:{server.RelayPort}", new byte[16], 60)));
        Assert.Equal(RelayProblem.ForbiddenAddress, e.Problem);
    }
}

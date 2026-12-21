using System.Text.Json;
using TfNet.Input;
using TfNet.Relay;
using TfNet.Session;
using Xunit;

namespace TfNet.Tests;

public sealed class SessionTests : IAsyncLifetime
{
    LocalTfNetServer server = null!;
    TfNetClient client = null!;

    public async Task InitializeAsync()
    {
        server = await LocalTfNetServer.StartAsync();
        client = new TfNetClient(new TfNetClientOptions { AllowPrivateAddresses = true, RemoteCertificateValidation = server.Trust });
    }

    public async Task DisposeAsync()
    {
        client.Dispose();
        await server.DisposeAsync();
    }

    SessionOptions Options(string build = "b7c1e0", string game = "example-game") => new()
    {
        WebSocket = server.WebSocketUrl,
        ServerId = server.ServerId,
        Game = new GameInfo(game, "1.4", build),
        Features = ["relay"],
    };

    static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    static async Task<T> Next<T>(TfNetSession session, CancellationToken token) where T : SessionEvent
    {
        await foreach (var e in session.ReadEventsAsync(token))
        {
            if (e is T match) return match;
        }
        throw new InvalidOperationException("session closed");
    }

    static CancellationToken Soon() => new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token;

    [Fact]
    public async Task Hello_gets_welcome_with_granted_features()
    {
        await using var session = await client.ConnectAsync(Options());
        Assert.Equal(["lobbies", "relay"], session.Welcome.Features);
        Assert.Equal(5, session.Welcome.HeartbeatSeconds);
        Assert.NotNull(session.SessionSecret);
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
    public async Task Identify_signed_for_another_server_is_bad_signature()
    {
        var wrong = Options() with { ServerId = new string('0', 32) };
        await using var session = await client.ConnectAsync(wrong);
        using var identity = PlayerIdentity.Create();
        var e = await Assert.ThrowsAsync<TfNetSessionException>(() => session.IdentifyAsync(identity, "LILI"));
        Assert.Equal(SessionErrorCode.BadSignature, e.Code);
        Assert.NotNull(e.RequestId);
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
    }

    [Fact]
    public async Task Lobby_flow_create_join_ready_stale_revision_and_list()
    {
        await using var host = await client.ConnectAsync(Options());
        await using var guest = await client.ConnectAsync(Options());
        var rules = Json("{\"mode\":\"versus\",\"map\":3,\"rounds\":5}");
        var created = await host.CreateLobbyAsync("public", rules, 4, [new LocalPlayer(0, Name: "A"), new LocalPlayer(1, Name: "B")]);
        Assert.Equal(created.Host, host.Device);
        Assert.Equal(2, created.Seats.Count(s => s.Kind == SeatKind.Human));
        Assert.Equal(TfNet.Session.MatchAgreement.RulesHash(rules), created.RulesHash);

        var listed = await guest.ListLobbiesAsync("example-game");
        Assert.Contains(listed, l => l.Lobby == created.Lobby && l.SeatsUsed == 2 && l.Seats == 4); // the malformed extra entry is skipped

        var joined = await guest.JoinLobbyAsync(created.Lobby, [new LocalPlayer(0)]);
        Assert.Equal(3, joined.Seats.Count(s => s.Kind == SeatKind.Human));
        var pushed = await Next<LobbyStateEvent>(host, Soon());
        Assert.True(pushed.State.Revision >= joined.Revision - 1);

        var ready = await guest.UpdateSeatAsync(2, Json("{\"character\":4}"), ready: true);
        Assert.True(ready.Seats[2].Ready);
        Assert.Equal(4, ready.Seats[2].Choice!.Value.GetProperty("character").GetInt32());

        var notMine = await Assert.ThrowsAsync<TfNetSessionException>(() => guest.UpdateSeatAsync(0, ready: true));
        Assert.Equal(SessionErrorCode.NotAllowed, notMine.Code);
        var stale = await Assert.ThrowsAsync<TfNetSessionException>(() => host.UpdateLobbyAsync(created.Revision, rules: Json("{\"map\":4}")));
        Assert.Equal(SessionErrorCode.StaleRevision, stale.Code);
        var updated = await host.UpdateLobbyAsync(ready.Revision, rules: Json("{\"map\":4}"));
        Assert.All(updated.Seats.Where(s => s.Kind == SeatKind.Human), s => Assert.False(s.Ready)); // changed rules reset ready
    }

    [Fact]
    public async Task Queue_join_returns_status()
    {
        await using var session = await client.ConnectAsync(Options());
        var status = await session.JoinQueueAsync("casual", MatchAgreement.RulesHash(Json("{}"))!, [new LocalPlayer(0)]);
        Assert.Equal("casual", status.Queue);
        Assert.Equal(30u, status.EstimateSeconds);
        await session.LeaveQueueAsync();
    }

    [Fact]
    public async Task Match_prepare_sends_ready_with_the_agreement_and_server_goes()
    {
        await using var host = await client.ConnectAsync(Options());
        await using var guest = await client.ConnectAsync(Options());
        var created = await host.CreateLobbyAsync("public", Json("{\"map\":1}"), 2, [new LocalPlayer(0)]);
        var joined = await guest.JoinLobbyAsync(created.Lobby, [new LocalPlayer(0)]);
        var prepare = await host.StartMatchAsync(joined.Revision);
        Assert.NotNull(prepare.Agreement);
        Assert.Equal((byte)0, prepare.LocalPeer);
        Assert.Equal(2, prepare.Peers.Count);
        Assert.Equal(2, prepare.Input.InputBytes);
        var guestPrepared = await Next<MatchPreparedEvent>(guest, Soon());
        Assert.Equal(prepare.Agreement, guestPrepared.Prepare.Agreement);
        var go = await Next<MatchGoEvent>(host, Soon());
        Assert.Equal(prepare.Match, go.Match);
        Assert.DoesNotContain("report_token", go.ToString(), StringComparison.Ordinal);
        Assert.Contains("match.ready", server.Received);
    }

    [Fact]
    public async Task Different_builds_disagree_and_the_match_aborts()
    {
        await using var host = await client.ConnectAsync(Options("b7c1e0"));
        await using var guest = await client.ConnectAsync(Options("modded"));
        var created = await host.CreateLobbyAsync("public", Json("{\"map\":1}"), 2, [new LocalPlayer(0)]);
        var joined = await guest.JoinLobbyAsync(created.Lobby, [new LocalPlayer(0)]);
        var prepare = await host.StartMatchAsync(joined.Revision);
        var guestPrepare = await Next<MatchPreparedEvent>(guest, Soon());
        Assert.NotEqual(prepare.Agreement, guestPrepare.Prepare.Agreement);
        var abort = await Next<MatchAbortEvent>(host, Soon());
        Assert.Equal("agreement", abort.Reason);
    }

    [Fact]
    public async Task Prepare_whose_rules_do_not_match_rules_hash_gets_no_ready()
    {
        server.CorruptPrepareRules = true;
        await using var host = await client.ConnectAsync(Options());
        var created = await host.CreateLobbyAsync("public", Json("{\"map\":1}"), 1, [new LocalPlayer(0)]);
        var prepare = await host.StartMatchAsync(created.Revision);
        Assert.Null(prepare.Agreement);
        await Task.Delay(300);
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
        var unknown = await Next<UnknownMessageEvent>(session, Soon());
        Assert.Equal("future.thing", unknown.Type);
        var error = await Next<SessionErrorEvent>(session, Soon());
        Assert.Equal(SessionErrorCode.Unknown, error.Code);
        // §2: the client answered the unknown type with unknown_type.
        for (int i = 0; i < 50 && !server.Received.Contains("error"); i++) await Task.Delay(100);
        Assert.Contains("error", server.Received);
    }

    [Fact]
    public async Task Results_and_desync_reach_the_server()
    {
        await using var session = await client.ConnectAsync(Options());
        await session.SendResultAsync("AAAAAAAAAAAAAAAAAAAAAA", 9123, Json("{\"winner\":0}"), [new SeatScore(0, 5), new SeatScore(2, 3)], 0x0001020304050607);
        await session.ReportDesyncAsync("AAAAAAAAAAAAAAAAAAAAAA", 3600);
        for (int i = 0; i < 50 && (server.Results.IsEmpty || server.Desyncs.IsEmpty); i++) await Task.Delay(100);
        Assert.True(server.Results.TryPeek(out var result));
        Assert.Equal("AAECAwQFBgc", result!["state_hash"]!.GetValue<string>());
        Assert.Equal(2, result["scores"]!.AsArray().Count);
        Assert.True(server.Desyncs.TryPeek(out var desync));
        Assert.Equal(3600, desync!["tick"]!.GetValue<int>());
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
        await Assert.ThrowsAsync<ArgumentException>(() => client.ConnectAsync(Options() with { ServerId = "ABC" }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.ConnectAsync(Options() with { MaxFrameBytes = 100 }));
    }

    [Fact]
    public async Task Session_to_a_private_address_is_refused_by_default()
    {
        using var strict = new TfNetClient(new TfNetClientOptions { RemoteCertificateValidation = server.Trust });
        var e = await Assert.ThrowsAsync<TfNetSessionException>(() => strict.ConnectAsync(Options()));
        Assert.Equal(SessionErrorCode.ConnectionClosed, e.Code);
        Assert.Empty(server.Received);
    }

    [Fact]
    public async Task Signal_reaches_the_other_peer()
    {
        await using var host = await client.ConnectAsync(Options());
        await using var guest = await client.ConnectAsync(Options());
        var created = await host.CreateLobbyAsync("public", Json("{}"), 2, [new LocalPlayer(0)]);
        var joined = await guest.JoinLobbyAsync(created.Lobby, [new LocalPlayer(0)]);
        var prepare = await host.StartMatchAsync(joined.Revision);
        await host.SignalAsync(prepare.Match, 1, Json("{\"sdp\":\"v=0\",\"kind\":\"offer\"}"));
        var signal = await Next<SignalEvent>(guest, Soon());
        Assert.Equal((byte)0, signal.From);
        Assert.Equal("offer", signal.Data.GetProperty("kind").GetString());
    }

    [Fact]
    public async Task Relay_ticket_binds_and_carries_input_datagrams_between_peers()
    {
        await using var host = await client.ConnectAsync(Options());
        await using var guest = await client.ConnectAsync(Options());
        var created = await host.CreateLobbyAsync("public", Json("{}"), 2, [new LocalPlayer(0)]);
        var joined = await guest.JoinLobbyAsync(created.Lobby, [new LocalPlayer(0, Name: "GUEST")]);
        Assert.NotNull(guest.Device);
        Assert.NotEqual(host.Device, guest.Device);
        var prepare = await host.StartMatchAsync(joined.Revision);
        var guestPrepare = (await Next<MatchPreparedEvent>(guest, Soon())).Prepare;
        Assert.Equal((byte)1, guestPrepare.LocalPeer);

        var hostTicket = await host.OpenRelayAsync(prepare.Match);
        var guestTicket = await guest.OpenRelayAsync(prepare.Match);
        Assert.DoesNotContain(Convert.ToBase64String(hostTicket.Token.Span), hostTicket.ToString(), StringComparison.Ordinal);
        using var hostRelay = await client.OpenRelayAsync(hostTicket);
        using var guestRelay = await client.OpenRelayAsync(guestTicket);

        InputExchange Exchange(MatchPrepare p) => new(new InputExchangeOptions
        {
            Match = p.Match,
            LocalPeer = p.LocalPeer!.Value,
            Peers = p.Peers.Select(x => new InputPeer(x.Peer, x.Seats)).ToList(),
            InputBytes = p.Input.InputBytes,
            Delay = p.Input.Delay,
            StateEvery = p.Input.StateEvery,
        });
        var a = Exchange(prepare);
        var b = Exchange(guestPrepare);
        a.AddLocalInputs([1, 2]);
        b.AddLocalInputs([3, 4]);
        foreach (var d in a.TakeOutgoing()) await hostRelay.SendAsync(d.To, d.Bytes);
        foreach (var d in b.TakeOutgoing()) await guestRelay.SendAsync(d.To, d.Bytes);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (var d in guestRelay.ReceiveAllAsync(timeout.Token))
        {
            Assert.Equal((byte)0, d.From);
            Assert.True(b.Receive(d.Payload.Span));
            if (b.ReceivedTick(0) >= 2) break;
        }
        await foreach (var d in hostRelay.ReceiveAllAsync(timeout.Token))
        {
            Assert.True(a.Receive(d.Payload.Span));
            if (a.ReceivedTick(1) >= 2) break;
        }
        Assert.Equal(2, a.ConfirmedTick);
        Assert.True(b.TryGetInput(2, 0, out var hostInput));
        Assert.Equal(new byte[] { 1, 2 }, hostInput.ToArray());
    }

    [Fact]
    public async Task Relay_that_never_answers_hello_fails_with_no_answer()
    {
        server.RelayAnswersHello = false;
        await using var host = await client.ConnectAsync(Options());
        var created = await host.CreateLobbyAsync("public", Json("{}"), 1, [new LocalPlayer(0)]);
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

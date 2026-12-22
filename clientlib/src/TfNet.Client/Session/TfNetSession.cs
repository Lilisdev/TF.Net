using System.Text.Json;
using TfNet.Application;
using TfNet.Domain;
using TfNet.Peer;

namespace TfNet.Session;

/// <summary>The game a session plays (<c>hello.game</c>).</summary>
/// <param name="Id">Game ID.</param>
/// <param name="Version">Game version.</param>
/// <param name="Build">A hash of the exact game content, defined by the game; it enters the agreement.</param>
public sealed record GameInfo(string Id, string Version, string Build);

/// <summary>Settings of <see cref="TfNetClient.ConnectAsync"/>.</summary>
public sealed record SessionOptions
{
    /// <summary>The server's <c>wss://</c> endpoint, exactly as its capabilities give it (<c>welcome.proof</c> signs this string).</summary>
    public required Uri WebSocket { get; init; }

    /// <summary>
    /// The server's <c>server_id</c> from a verified card, or null. When set, <c>welcome.key</c> must derive it and
    /// <c>welcome.proof</c> must verify, or <see cref="TfNetClient.ConnectAsync"/> fails with
    /// <see cref="SessionErrorCode.ServerNotVerified"/>. When null the session is unverified (<see cref="SessionWelcome.ServerVerified"/> is false).
    /// </summary>
    public string? ExpectedServerId { get; init; }

    /// <summary>The game.</summary>
    public required GameInfo Game { get; init; }

    /// <summary>The features this client wants (<c>hello.features</c>, §4.1); by default every feature of the protocol.</summary>
    public IReadOnlyList<string> Features { get; init; } = SessionMessages.Features;

    /// <summary>
    /// False when the game must not reveal the player's address to other peers: <c>direct</c> is then left out of
    /// <c>hello.features</c> and the match never gets a direct link (§8.1). True by default.
    /// </summary>
    public bool AllowDirectLink { get; init; } = true;

    /// <summary>A previous <see cref="TfNetSession.SessionSecret"/> to resume (§4.3), or null.</summary>
    public string? Resume { get; init; }

    /// <summary>How long a request waits for its answer, and how long opening the session (TCP, TLS, upgrade, welcome) may take.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The largest message sent or received (the server's <c>limits.frame_bytes</c>).</summary>
    public int MaxFrameBytes { get; init; } = 65536;

    /// <summary>The features sent in <c>hello.features</c>: <see cref="Features"/>, without <c>direct</c> unless <see cref="AllowDirectLink"/>.</summary>
    public IReadOnlyList<string> HelloFeatures => [.. Features.Where(f => AllowDirectLink || f != "direct").Distinct(StringComparer.Ordinal)];

    /// <summary>Throws when a setting is invalid.</summary>
    /// <exception cref="ArgumentException">A setting is invalid.</exception>
    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(WebSocket, nameof(WebSocket));
        if (!WebSocket.IsAbsoluteUri || WebSocket.Scheme != "wss" || WebSocket.UserInfo.Length > 0) throw new ArgumentException("WebSocket must be a wss:// URL without credentials.", nameof(WebSocket));
        if (ExpectedServerId is not null && !Hex.IsId128(ExpectedServerId)) throw new ArgumentException("ExpectedServerId must be 32 lowercase hex digits.", nameof(ExpectedServerId));
        ArgumentNullException.ThrowIfNull(Game, nameof(Game));
        if (string.IsNullOrEmpty(Game.Id) || Game.Id.Length > 64 || string.IsNullOrEmpty(Game.Version) || Game.Version.Length > 32 || string.IsNullOrEmpty(Game.Build) || Game.Build.Length > 128)
            throw new ArgumentException("Game id (1–64), version (1–32) and build (1–128) are required.", nameof(Game));
        ArgumentNullException.ThrowIfNull(Features, nameof(Features));
        foreach (var feature in Features)
        {
            if (feature is null || !SessionMessages.Features.Contains(feature)) throw new ArgumentException("Features must be names of protocol.md §4.1.", nameof(Features));
        }
        if (RequestTimeout <= TimeSpan.Zero || RequestTimeout > TimeSpan.FromMinutes(10)) throw new ArgumentOutOfRangeException(nameof(RequestTimeout), RequestTimeout, "RequestTimeout must be between 0 and 10 minutes.");
        if (MaxFrameBytes is < 16384 or > 16 << 20) throw new ArgumentOutOfRangeException(nameof(MaxFrameBytes), MaxFrameBytes, "MaxFrameBytes must be 16 KiB to 16 MiB.");
    }
}

/// <summary>
/// One session with a server (protocol.md §4–§11) over a WebSocket. Requests return the server's answer
/// or throw <see cref="TfNetSessionException"/> with its code; server pushes arrive through <see cref="ReadEventsAsync"/>.
/// On <c>match.prepare</c> the session checks it and sends <c>match.ready</c> or <c>match.reject</c> itself.
/// </summary>
public sealed class TfNetSession : IAsyncDisposable
{
    readonly SessionCore core;

    internal TfNetSession(SessionCore core, SessionWelcome welcome)
    {
        this.core = core;
        Welcome = welcome;
    }

    /// <summary>What the server granted.</summary>
    public SessionWelcome Welcome { get; }

    /// <summary>True when the server proved it holds the key of the expected <c>server_id</c> (§4.1).</summary>
    public bool ServerVerified => Welcome.ServerVerified;

    /// <summary>The <c>welcome.session</c> secret, for resuming (§4.3). Keep it private; it proves the device.</summary>
    public string? SessionSecret => core.SessionSecret;

    /// <summary>This device's handle in its lobby (<c>lobby.state.you</c>), or null outside a lobby or as a spectator.</summary>
    public string? Device => core.OwnDevice;

    /// <summary>Server pushes, in order: lobby states, queue status, match events, signals, errors. Ends when the session closes.</summary>
    public IAsyncEnumerable<SessionEvent> ReadEventsAsync(CancellationToken cancellationToken = default) => core.Events.ReadAllAsync(cancellationToken);

    /// <summary>Proves <paramref name="identity"/> (§4.2) and returns the <c>player_id</c> the server confirmed.</summary>
    /// <exception cref="TfNetSessionException"><see cref="SessionErrorCode.BadSignature"/> and other refusals.</exception>
    public Task<string> IdentifyAsync(PlayerIdentity identity, string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identity);
        CheckName(name);
        return core.IdentifyAsync(identity, name, cancellationToken);
    }

    /// <summary><c>lobby.create</c>; this device becomes host. The answer is the new lobby.</summary>
    public async Task<LobbyState> CreateLobbyAsync(LobbyVisibility visibility, JsonElement rules, MatchInput input, int seats, IReadOnlyList<LocalPlayer> players, CancellationToken cancellationToken = default)
    {
        CheckVisibility(visibility);
        CheckRules(rules);
        ArgumentNullException.ThrowIfNull(input);
        input.Validate();
        ArgumentOutOfRangeException.ThrowIfLessThan(seats, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(seats, 64);
        CheckPlayers(players);
        core.MarkSpectating(false);
        var answer = await core.RequestAsync("lobby.create", w =>
        {
            w.WriteString("visibility", SessionMapping.Name(visibility));
            w.WritePropertyName("rules");
            rules.WriteTo(w);
            SessionMessages.WriteInput(w, "input", SessionMapping.ToData(input));
            w.WriteNumber("seats", seats);
            SessionMessages.WritePlayers(w, players.Select(SessionMapping.ToData));
        }, "lobby.state", cancellationToken).ConfigureAwait(false);
        return Lobby(answer);
    }

    /// <summary><c>lobby.list</c>.</summary>
    public async Task<IReadOnlyList<LobbySummary>> ListLobbiesAsync(string? game = null, CancellationToken cancellationToken = default)
    {
        var answer = await core.RequestAsync("lobby.list", w =>
        {
            if (game is not null) w.WriteString("game", game);
        }, "lobby.list.result", cancellationToken).ConfigureAwait(false);
        return SessionMessages.ReadLobbyList(answer)?.Select(SessionMapping.ToPublic).ToList() ?? throw new TfNetSessionException(SessionErrorCode.BadMessage);
    }

    /// <summary><c>lobby.join</c>: one seat per local player.</summary>
    public async Task<LobbyState> JoinLobbyAsync(string lobby, IReadOnlyList<LocalPlayer> players, string? code = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(lobby);
        CheckPlayers(players);
        core.MarkSpectating(false);
        var answer = await core.RequestAsync("lobby.join", w =>
        {
            w.WriteString("lobby", lobby);
            if (code is not null) w.WriteString("code", code);
            SessionMessages.WritePlayers(w, players.Select(SessionMapping.ToData));
        }, "lobby.state", cancellationToken).ConfigureAwait(false);
        return Lobby(answer);
    }

    /// <summary><c>lobby.spectate</c>.</summary>
    public async Task<LobbyState> SpectateLobbyAsync(string lobby, string? code = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(lobby);
        core.MarkSpectating(true);
        var answer = await core.RequestAsync("lobby.spectate", w =>
        {
            w.WriteString("lobby", lobby);
            if (code is not null) w.WriteString("code", code);
        }, "lobby.state", cancellationToken).ConfigureAwait(false);
        return Lobby(answer);
    }

    /// <summary><c>lobby.leave</c>; the server answers <c>ok</c> and sends <c>lobby.left</c>.</summary>
    public Task LeaveLobbyAsync(CancellationToken cancellationToken = default) => Ok("lobby.leave", null, cancellationToken);

    /// <summary>
    /// <c>lobby.update</c> (host); the new <c>lobby.state</c> arrives as an event.
    /// <see cref="SessionErrorCode.StaleRevision"/> when <paramref name="revision"/> is not current, <see cref="SessionErrorCode.BadInput"/> for a bad input object.
    /// </summary>
    /// <param name="revision">The revision this change is based on.</param>
    /// <param name="rules">New rules, or null.</param>
    /// <param name="input">New input settings, or null.</param>
    /// <param name="visibility">New visibility, or null.</param>
    /// <param name="seats">New seat count, or null (it may shrink only over empty seats).</param>
    /// <param name="newCode">True to have the server draw a new join code.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    public Task UpdateLobbyAsync(uint revision, JsonElement? rules = null, MatchInput? input = null, LobbyVisibility? visibility = null, int? seats = null, bool newCode = false, CancellationToken cancellationToken = default)
    {
        if (rules is { } r) CheckRules(r);
        input?.Validate();
        if (visibility is { } v) CheckVisibility(v);
        if (seats is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(seats), seats, "A lobby has 1 to 64 seats.");
        return Ok("lobby.update", w =>
        {
            w.WriteNumber("revision", revision);
            if (rules is { } rr)
            {
                w.WritePropertyName("rules");
                rr.WriteTo(w);
            }
            if (input is not null) SessionMessages.WriteInput(w, "input", SessionMapping.ToData(input));
            if (visibility is { } vv) w.WriteString("visibility", SessionMapping.Name(vv));
            if (seats is { } s) w.WriteNumber("seats", s);
            if (newCode) w.WriteBoolean("new_code", true);
        }, cancellationToken);
    }

    /// <summary><c>seat.update</c> for one of this device's seats; <paramref name="name"/> renames a guest seat.</summary>
    public Task UpdateSeatAsync(int seat, JsonElement? choice = null, bool? ready = null, string? name = null, CancellationToken cancellationToken = default)
    {
        CheckSeat(seat);
        if (name is not null) CheckName(name);
        return Ok("seat.update", w =>
        {
            w.WriteNumber("seat", seat);
            if (choice is { } c)
            {
                w.WritePropertyName("choice");
                c.WriteTo(w);
            }
            if (ready is { } r) w.WriteBoolean("ready", r);
            if (name is not null) w.WriteString("name", name);
        }, cancellationToken);
    }

    /// <summary><c>seat.bot</c> (host): puts <paramref name="bot"/> on <paramref name="seat"/>, run where <paramref name="where"/> says.</summary>
    public Task SetBotAsync(int seat, string bot, BotLocation where, CancellationToken cancellationToken = default)
    {
        CheckSeat(seat);
        if (!Enum.IsDefined(where)) throw new ArgumentOutOfRangeException(nameof(where), where, "Unknown bot location.");
        ArgumentException.ThrowIfNullOrEmpty(bot);
        if (bot.Length > 64) throw new ArgumentException("A bot ID is at most 64 characters.", nameof(bot));
        return Ok("seat.bot", w =>
        {
            w.WriteNumber("seat", seat);
            w.WriteString("bot", bot);
            w.WriteString("where", where == BotLocation.Server ? "server" : "device");
        }, cancellationToken);
    }

    /// <summary><c>seat.clear</c> (host): empties a bot seat.</summary>
    public Task ClearSeatAsync(int seat, CancellationToken cancellationToken = default)
    {
        CheckSeat(seat);
        return Ok("seat.clear", w => w.WriteNumber("seat", seat), cancellationToken);
    }

    /// <summary><c>seat.kick</c> (host): frees every seat of that seat's device.</summary>
    public Task KickAsync(int seat, CancellationToken cancellationToken = default)
    {
        CheckSeat(seat);
        return Ok("seat.kick", w => w.WriteNumber("seat", seat), cancellationToken);
    }

    /// <summary><c>queue.join</c> with the game's <paramref name="rules"/> (§6); later status and the new lobby arrive as events.</summary>
    /// <exception cref="TfNetSessionException"><see cref="SessionErrorCode.BadRules"/> when the server refuses the rules.</exception>
    public async Task<QueueStatusEvent> JoinQueueAsync(string queue, JsonElement rules, IReadOnlyList<LocalPlayer> players, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(queue);
        if (queue.Length > 32) throw new ArgumentException("A queue name is at most 32 characters.", nameof(queue));
        CheckRules(rules);
        CheckPlayers(players);
        core.MarkSpectating(false);
        var answer = await core.RequestAsync("queue.join", w =>
        {
            w.WriteString("queue", queue);
            w.WritePropertyName("rules");
            rules.WriteTo(w);
            SessionMessages.WritePlayers(w, players.Select(SessionMapping.ToData));
        }, "queue.status", cancellationToken).ConfigureAwait(false);
        if (JsonRead.String(answer, "queue", 64) is not { } name || !JsonRead.TryUInt32(answer, "waiting_s", out var waiting)) throw new TfNetSessionException(SessionErrorCode.BadMessage);
        return new QueueStatusEvent(name, waiting, JsonRead.TryUInt32(answer, "estimate_s", out var e) ? e : null);
    }

    /// <summary><c>queue.leave</c>; <see cref="SessionErrorCode.WrongState"/> once the queue lobby was made.</summary>
    public Task LeaveQueueAsync(CancellationToken cancellationToken = default) => Ok("queue.leave", null, cancellationToken);

    /// <summary>
    /// <c>match.start</c> (host) and waits for <c>match.prepare</c>; <c>match.ready</c> or <c>match.reject</c> is already
    /// sent when this returns (see <see cref="MatchPrepare.Agreement"/> and <see cref="MatchPrepare.Rejected"/>).
    /// </summary>
    public async Task<MatchPrepare> StartMatchAsync(uint revision, CancellationToken cancellationToken = default)
    {
        var answer = await core.RequestAsync("match.start", w => w.WriteNumber("revision", revision), "match.prepare", cancellationToken, alsoType: "match.prepare").ConfigureAwait(false);
        return SessionMessages.ReadMatchPrepare(answer, core.Settings.Game, SessionCore.Version, out _) is { } prepare
            ? SessionMapping.ToPublic(prepare)
            : throw new TfNetSessionException(SessionErrorCode.BadMessage);
    }

    /// <summary><c>match.reject{match, reason}</c>, e.g. <see cref="MatchRejectReason.History"/> after <see cref="InputExchange.ApplyDrop"/> failed.</summary>
    public Task RejectMatchAsync(string match, MatchRejectReason reason, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(match);
        if (!Enum.IsDefined(reason)) throw new ArgumentOutOfRangeException(nameof(reason), reason, "Unknown reject reason.");
        return core.SendRejectAsync(match, SessionMapping.ToData(reason), cancellationToken);
    }

    /// <summary><c>signal</c> to one peer (§8.1).</summary>
    public Task SignalAsync(string match, byte to, JsonElement data, CancellationToken cancellationToken = default) =>
        core.SendAsync("signal", w =>
        {
            w.WriteString("match", match);
            w.WriteNumber("to", to);
            w.WritePropertyName("data");
            data.WriteTo(w);
        }, cancellationToken);

    /// <summary><c>relay.open</c> → <c>relay.ticket</c> (§8.2). A new ticket kills the previous one.</summary>
    public async Task<RelayTicket> OpenRelayAsync(string match, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(match);
        var answer = await core.RequestAsync("relay.open", w => w.WriteString("match", match), "relay.ticket", cancellationToken).ConfigureAwait(false);
        return SessionMessages.ReadRelayTicket(answer) is { } ticket ? SessionMapping.ToPublic(ticket) : throw new TfNetSessionException(SessionErrorCode.BadMessage);
    }

    /// <summary><c>turn.request</c> → <c>turn.credentials</c> (§8.3).</summary>
    public async Task<TurnCredentials> RequestTurnAsync(string match, CancellationToken cancellationToken = default)
    {
        var answer = await core.RequestAsync("turn.request", w => w.WriteString("match", match), "turn.credentials", cancellationToken).ConfigureAwait(false);
        return SessionMessages.ReadTurnCredentials(answer) is { } turn ? SessionMapping.ToPublic(turn) : throw new TfNetSessionException(SessionErrorCode.BadMessage);
    }

    /// <summary><c>match.desync{match, tick}</c> after <see cref="InputExchange.Desync"/>.</summary>
    public Task ReportDesyncAsync(string match, uint tick, CancellationToken cancellationToken = default) =>
        core.SendAsync("match.desync", w =>
        {
            w.WriteString("match", match);
            w.WriteNumber("tick", tick);
        }, cancellationToken);

    /// <summary>
    /// <c>match.peer_silent{match, peer, held, inputs}</c> (§9.2): <paramref name="inputs"/> are the silent peer's last
    /// ticks up to <paramref name="held"/> (at most 128), as they would appear in an INPUT body.
    /// </summary>
    public Task ReportPeerSilentAsync(string match, byte peer, uint held, ReadOnlyMemory<byte> inputs, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(match);
        return core.SendAsync("match.peer_silent", w =>
        {
            w.WriteString("match", match);
            w.WriteNumber("peer", peer);
            w.WriteNumber("held", held);
            w.WriteString("inputs", Base64Url.Encode(inputs.Span));
        }, cancellationToken);
    }

    /// <summary><c>match.peer_silent</c> from what <see cref="InputExchange.PeerSilent"/> raised.</summary>
    public Task ReportPeerSilentAsync(PeerSilentReport report, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        return ReportPeerSilentAsync(report.Match, report.Peer, report.Held, report.Inputs, cancellationToken);
    }

    /// <summary>
    /// <c>match.result</c> (§10): <paramref name="outcome"/> is the game's hashable JSON, <paramref name="places"/> one
    /// place per non-empty seat (1 = first, ties allowed), <paramref name="stateHash"/> the game's 8-byte hash at <paramref name="tick"/>.
    /// </summary>
    public Task SendResultAsync(string match, uint tick, JsonElement outcome, IReadOnlyList<SeatPlace> places, ulong stateHash, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(match);
        if (!CanonicalJson.TryEncode(outcome, out _)) throw new ArgumentException("outcome must be hashable JSON (protocol.md §2).", nameof(outcome));
        ArgumentNullException.ThrowIfNull(places);
        if (places.Any(p => p is null) || SessionMessages.SortedPlaces(places.Select(p => new PlaceData(p.Seat, p.Place))) is not { } sorted)
            throw new ArgumentException("places holds one {seat 0–63, place 1–64} per seat.", nameof(places));
        var hash = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(hash, stateHash);
        return core.SendAsync("match.result", w =>
        {
            w.WriteString("match", match);
            w.WriteNumber("tick", tick);
            w.WritePropertyName("outcome");
            outcome.WriteTo(w);
            w.WriteStartArray("places");
            foreach (var p in sorted)
            {
                w.WriteStartObject();
                w.WriteNumber("seat", p.Seat);
                w.WriteNumber("place", p.Place);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteString("state_hash", Base64Url.Encode(hash));
        }, cancellationToken);
    }

    /// <summary><c>leaderboard.get</c> → the raw <c>leaderboard</c> message (rows are server-defined numbers).</summary>
    public async Task<JsonElement> GetLeaderboardAsync(string queue, uint offset = 0, int count = 50, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, 100);
        return await core.RequestAsync("leaderboard.get", w =>
        {
            w.WriteString("queue", queue);
            w.WriteNumber("offset", offset);
            w.WriteNumber("count", count);
        }, "leaderboard", cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>profile.get</c> → the raw <c>profile</c> message.</summary>
    public async Task<JsonElement> GetProfileAsync(string playerId, CancellationToken cancellationToken = default) =>
        await core.RequestAsync("profile.get", w => w.WriteString("player_id", playerId), "profile", cancellationToken).ConfigureAwait(false);

    /// <summary>Closes the WebSocket.</summary>
    public ValueTask DisposeAsync() => core.DisposeAsync();

    async Task Ok(string type, Action<System.Text.Json.Utf8JsonWriter>? body, CancellationToken cancellationToken) =>
        await core.RequestAsync(type, body, "ok", cancellationToken).ConfigureAwait(false);

    static LobbyState Lobby(JsonElement answer) =>
        SessionMessages.ReadLobbyState(answer) is { } lobby ? SessionMapping.ToPublic(lobby) : throw new TfNetSessionException(SessionErrorCode.BadMessage);

    static void CheckVisibility(LobbyVisibility visibility)
    {
        if (!Enum.IsDefined(visibility)) throw new ArgumentOutOfRangeException(nameof(visibility), visibility, "Unknown visibility.");
    }

    static void CheckSeat(int seat)
    {
        if (seat is < 0 or > 63) throw new ArgumentOutOfRangeException(nameof(seat), seat, "Seats are 0 to 63.");
    }

    static void CheckName(string name)
    {
        if (!CardRules.IsName(name, 16)) throw new ArgumentException("A name is 1 to 16 printable characters in NFC (protocol.md §2).", nameof(name));
    }

    static void CheckRules(JsonElement rules)
    {
        if (!CanonicalJson.TryEncode(rules, out _)) throw new ArgumentException("rules must be hashable JSON (protocol.md §2).", nameof(rules));
    }

    static void CheckPlayers(IReadOnlyList<LocalPlayer> players)
    {
        ArgumentNullException.ThrowIfNull(players);
        if (players.Any(p => p is null) || !SessionMessages.ArePlayersValid([.. players.Select(SessionMapping.ToData)]))
            throw new ArgumentException("1 to 16 local players with distinct indexes 0–15, valid names, at most one identified (protocol.md §5.2).", nameof(players));
    }
}

using System.Text.Json;
using TfNet.Application;
using TfNet.Domain;

namespace TfNet.Session;

/// <summary>The game a session plays (<c>hello.game</c>).</summary>
/// <param name="Id">Game ID.</param>
/// <param name="Version">Game version.</param>
/// <param name="Build">A hash of the exact game content, defined by the game; it enters the agreement.</param>
public sealed record GameInfo(string Id, string Version, string Build);

/// <summary>Settings of <see cref="TfNetClient.ConnectAsync"/>.</summary>
public sealed record SessionOptions
{
    /// <summary>The server's <c>wss://</c> endpoint (from its capabilities).</summary>
    public required Uri WebSocket { get; init; }

    /// <summary>The server's <c>server_id</c> (from its capabilities or card); <c>identify</c> signs it.</summary>
    public required string ServerId { get; init; }

    /// <summary>The game.</summary>
    public required GameInfo Game { get; init; }

    /// <summary>Features this client wants (<c>hello.features</c>).</summary>
    public IReadOnlyList<string> Features { get; init; } = [];

    /// <summary>A previous <see cref="TfNetSession.SessionSecret"/> to resume (§4.3), or null.</summary>
    public string? Resume { get; init; }

    /// <summary>How long a request waits for its answer.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The largest message sent or received (the server's <c>limits.frame_bytes</c>).</summary>
    public int MaxFrameBytes { get; init; } = 65536;

    /// <summary>Throws when a setting is invalid.</summary>
    /// <exception cref="ArgumentException">A setting is invalid.</exception>
    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(WebSocket, nameof(WebSocket));
        if (!WebSocket.IsAbsoluteUri || WebSocket.Scheme != "wss" || WebSocket.UserInfo.Length > 0) throw new ArgumentException("WebSocket must be a wss:// URL without credentials.", nameof(WebSocket));
        if (!Hex.IsId128(ServerId)) throw new ArgumentException("ServerId must be 32 lowercase hex digits.", nameof(ServerId));
        ArgumentNullException.ThrowIfNull(Game, nameof(Game));
        if (string.IsNullOrEmpty(Game.Id) || Game.Id.Length > 64 || string.IsNullOrEmpty(Game.Version) || Game.Version.Length > 32 || Game.Build is null || Game.Build.Length > 128)
            throw new ArgumentException("Game id (≤ 64), version (≤ 32) and build (≤ 128) are required.", nameof(Game));
        ArgumentNullException.ThrowIfNull(Features, nameof(Features));
        if (RequestTimeout <= TimeSpan.Zero || RequestTimeout > TimeSpan.FromMinutes(10)) throw new ArgumentOutOfRangeException(nameof(RequestTimeout), RequestTimeout, "RequestTimeout must be between 0 and 10 minutes.");
        if (MaxFrameBytes is < 16384 or > 16 << 20) throw new ArgumentOutOfRangeException(nameof(MaxFrameBytes), MaxFrameBytes, "MaxFrameBytes must be 16 KiB to 16 MiB.");
    }
}

/// <summary>
/// One session with a server (protocol.md §4–§11) over a WebSocket. Requests return the server's answer
/// or throw <see cref="TfNetSessionException"/> with its code; server pushes arrive through <see cref="ReadEventsAsync"/>.
/// On <c>match.prepare</c> the session computes the agreement and sends <c>match.ready</c> itself.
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

    /// <summary>The <c>welcome.session</c> secret, for resuming (§4.3). Keep it private; it proves the device.</summary>
    public string? SessionSecret => core.SessionSecret;

    /// <summary>
    /// This device's lobby handle (<c>d1</c>…) once known: after creating a lobby, from the identified player's
    /// seat, or after a join when exactly one device holds the requested players. Null when it cannot be told.
    /// </summary>
    public string? Device => core.OwnDevice;

    /// <summary>Server pushes, in order: lobby states, queue status, match events, signals, errors. Ends when the session closes.</summary>
    public IAsyncEnumerable<SessionEvent> ReadEventsAsync(CancellationToken cancellationToken = default) => core.Events.ReadAllAsync(cancellationToken);

    /// <summary>Proves <paramref name="identity"/> (§4.2) and returns the <c>player_id</c> the server confirmed.</summary>
    /// <exception cref="TfNetSessionException"><see cref="SessionErrorCode.BadSignature"/> and other refusals.</exception>
    public Task<string> IdentifyAsync(PlayerIdentity identity, string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (!CardRules.IsPrintable(name, 1, 16)) throw new ArgumentException("A name is 1 to 16 printable characters.", nameof(name));
        return core.IdentifyAsync(identity, name, cancellationToken);
    }

    /// <summary><c>lobby.create</c>; this device becomes host.</summary>
    public async Task<LobbyState> CreateLobbyAsync(string visibility, JsonElement rules, int seats, IReadOnlyList<LocalPlayer> players, CancellationToken cancellationToken = default)
    {
        CheckVisibility(visibility);
        ArgumentOutOfRangeException.ThrowIfLessThan(seats, 1);
        ArgumentNullException.ThrowIfNull(players);
        core.ExpectSeats(players);
        var answer = await core.RequestAsync("lobby.create", w =>
        {
            w.WriteString("visibility", visibility);
            w.WritePropertyName("rules");
            rules.WriteTo(w);
            w.WriteNumber("seats", seats);
            SessionMessages.WritePlayers(w, players);
        }, "lobby.state", cancellationToken).ConfigureAwait(false);
        var state = Lobby(answer);
        core.SetOwnDevice(state.Host);
        return state;
    }

    /// <summary><c>lobby.list</c>.</summary>
    public async Task<IReadOnlyList<LobbySummary>> ListLobbiesAsync(string? game = null, CancellationToken cancellationToken = default)
    {
        var answer = await core.RequestAsync("lobby.list", w =>
        {
            if (game is not null) w.WriteString("game", game);
        }, "lobby.list.result", cancellationToken).ConfigureAwait(false);
        return SessionMessages.ReadLobbyList(answer) ?? throw new TfNetSessionException(SessionErrorCode.BadMessage);
    }

    /// <summary><c>lobby.join</c>: one seat per local player.</summary>
    public async Task<LobbyState> JoinLobbyAsync(string lobby, IReadOnlyList<LocalPlayer> players, string? code = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(lobby);
        ArgumentNullException.ThrowIfNull(players);
        core.MarkSpectating(false);
        core.ExpectSeats(players);
        var answer = await core.RequestAsync("lobby.join", w =>
        {
            w.WriteString("lobby", lobby);
            if (code is not null) w.WriteString("code", code);
            SessionMessages.WritePlayers(w, players);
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

    /// <summary><c>lobby.leave</c> (no answer).</summary>
    public Task LeaveLobbyAsync(CancellationToken cancellationToken = default) => core.SendAsync("lobby.leave", null, cancellationToken);

    /// <summary><c>lobby.update</c> (host); <see cref="SessionErrorCode.StaleRevision"/> when <paramref name="revision"/> is not current.</summary>
    public async Task<LobbyState> UpdateLobbyAsync(uint revision, JsonElement? rules = null, string? visibility = null, int? seats = null, CancellationToken cancellationToken = default)
    {
        if (visibility is not null) CheckVisibility(visibility);
        var answer = await core.RequestAsync("lobby.update", w =>
        {
            w.WriteNumber("revision", revision);
            if (rules is { } r)
            {
                w.WritePropertyName("rules");
                r.WriteTo(w);
            }
            if (visibility is not null) w.WriteString("visibility", visibility);
            if (seats is { } s) w.WriteNumber("seats", s);
        }, "lobby.state", cancellationToken).ConfigureAwait(false);
        return Lobby(answer);
    }

    /// <summary><c>seat.update</c> for one of this device's seats.</summary>
    public async Task<LobbyState> UpdateSeatAsync(int seat, JsonElement? choice = null, bool? ready = null, CancellationToken cancellationToken = default)
    {
        var answer = await core.RequestAsync("seat.update", w =>
        {
            w.WriteNumber("seat", seat);
            if (choice is { } c)
            {
                w.WritePropertyName("choice");
                c.WriteTo(w);
            }
            if (ready is { } r) w.WriteBoolean("ready", r);
        }, "lobby.state", cancellationToken).ConfigureAwait(false);
        return Lobby(answer);
    }

    /// <summary><c>seat.bot</c> (host): <paramref name="where"/> is <c>server</c> or <c>device</c>.</summary>
    public async Task<LobbyState> SetBotAsync(int seat, string bot, string where, CancellationToken cancellationToken = default)
    {
        if (where is not ("server" or "device")) throw new ArgumentException("where is \"server\" or \"device\".", nameof(where));
        ArgumentException.ThrowIfNullOrEmpty(bot);
        var answer = await core.RequestAsync("seat.bot", w =>
        {
            w.WriteNumber("seat", seat);
            w.WriteString("bot", bot);
            w.WriteString("where", where);
        }, "lobby.state", cancellationToken).ConfigureAwait(false);
        return Lobby(answer);
    }

    /// <summary><c>seat.kick</c> (host).</summary>
    public async Task<LobbyState> KickAsync(int seat, CancellationToken cancellationToken = default) =>
        Lobby(await core.RequestAsync("seat.kick", w => w.WriteNumber("seat", seat), "lobby.state", cancellationToken).ConfigureAwait(false));

    /// <summary><c>queue.join</c>; status and the new lobby arrive as events.</summary>
    public async Task<QueueStatusEvent> JoinQueueAsync(string queue, string rulesHash, IReadOnlyList<LocalPlayer> players, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(queue);
        ArgumentException.ThrowIfNullOrEmpty(rulesHash);
        ArgumentNullException.ThrowIfNull(players);
        var answer = await core.RequestAsync("queue.join", w =>
        {
            w.WriteString("queue", queue);
            w.WriteString("rules_hash", rulesHash);
            SessionMessages.WritePlayers(w, players);
        }, "queue.status", cancellationToken).ConfigureAwait(false);
        if (JsonRead.String(answer, "queue", 64) is not { } name || !JsonRead.TryUInt32(answer, "waiting_s", out var waiting)) throw new TfNetSessionException(SessionErrorCode.BadMessage);
        return new QueueStatusEvent(name, waiting, JsonRead.TryUInt32(answer, "estimate_s", out var e) ? e : null);
    }

    /// <summary><c>queue.leave</c> (no answer).</summary>
    public Task LeaveQueueAsync(CancellationToken cancellationToken = default) => core.SendAsync("queue.leave", null, cancellationToken);

    /// <summary>
    /// <c>match.start</c> (host) and waits for <c>match.prepare</c>; <c>match.ready</c> is already sent when this returns.
    /// <see cref="MatchPrepare.Agreement"/> is null when the prepare was inconsistent (rules not matching <c>rules_hash</c>).
    /// </summary>
    public async Task<MatchPrepare> StartMatchAsync(uint revision, CancellationToken cancellationToken = default)
    {
        var answer = await core.RequestAsync("match.start", w => w.WriteNumber("revision", revision), "match.prepare", cancellationToken, alsoType: "match.prepare").ConfigureAwait(false);
        return SessionMessages.ReadMatchPrepare(answer, core.Settings.Game.Build, core.OwnDevice) ?? throw new TfNetSessionException(SessionErrorCode.BadMessage);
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

    /// <summary><c>relay.open</c> → <c>relay.ticket</c> (§8.2).</summary>
    public async Task<RelayTicket> OpenRelayAsync(string match, bool spectator = false, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(match);
        var answer = await core.RequestAsync("relay.open", w =>
        {
            w.WriteString("match", match);
            w.WriteString("role", spectator ? "spectator" : "peer");
        }, "relay.ticket", cancellationToken).ConfigureAwait(false);
        return SessionMessages.ReadRelayTicket(answer) ?? throw new TfNetSessionException(SessionErrorCode.BadMessage);
    }

    /// <summary><c>turn.request</c> → <c>turn.credentials</c> (§8.3).</summary>
    public async Task<TurnCredentials> RequestTurnAsync(string match, CancellationToken cancellationToken = default)
    {
        var answer = await core.RequestAsync("turn.request", w => w.WriteString("match", match), "turn.credentials", cancellationToken).ConfigureAwait(false);
        return SessionMessages.ReadTurnCredentials(answer) ?? throw new TfNetSessionException(SessionErrorCode.BadMessage);
    }

    /// <summary><c>match.desync{match, tick}</c> after <see cref="Input.InputExchange.Desync"/>.</summary>
    public Task ReportDesyncAsync(string match, uint tick, CancellationToken cancellationToken = default) =>
        core.SendAsync("match.desync", w =>
        {
            w.WriteString("match", match);
            w.WriteNumber("tick", tick);
        }, cancellationToken);

    /// <summary><c>match.result</c> (§10): <paramref name="outcome"/> is opaque, <paramref name="stateHash"/> is the game's 8-byte hash at <paramref name="tick"/>.</summary>
    public Task SendResultAsync(string match, uint tick, JsonElement outcome, IReadOnlyList<SeatScore> scores, ulong stateHash, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scores);
        var hash = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(hash, stateHash);
        return core.SendAsync("match.result", w =>
        {
            w.WriteString("match", match);
            w.WriteNumber("tick", tick);
            w.WritePropertyName("outcome");
            outcome.WriteTo(w);
            w.WriteStartArray("scores");
            foreach (var s in scores)
            {
                w.WriteStartObject();
                w.WriteNumber("seat", s.Seat);
                w.WriteNumber("score", s.Score);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteString("state_hash", Base64Url.Encode(hash));
        }, cancellationToken);
    }

    /// <summary><c>leaderboard.get</c> → the raw <c>leaderboard</c> message (rows are server-defined numbers).</summary>
    public async Task<JsonElement> GetLeaderboardAsync(string queue, uint offset = 0, int count = 50, CancellationToken cancellationToken = default)
    {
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

    static LobbyState Lobby(JsonElement answer) => SessionMessages.ReadLobbyState(answer) ?? throw new TfNetSessionException(SessionErrorCode.BadMessage);

    static void CheckVisibility(string visibility)
    {
        if (visibility is not ("public" or "private")) throw new ArgumentException("visibility is \"public\" or \"private\".", nameof(visibility));
    }
}

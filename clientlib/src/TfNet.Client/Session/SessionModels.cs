using System.Text.Json;

namespace TfNet.Session;

/// <summary>Error codes of protocol.md §4.4. Branch on these, never on the message text.</summary>
public enum SessionErrorCode
{
    /// <summary>A code this library does not know (a newer server).</summary>
    Unknown = 0,
    /// <summary><c>unknown_type</c>.</summary>
    UnknownType,
    /// <summary><c>bad_message</c>.</summary>
    BadMessage,
    /// <summary><c>feature_off</c>.</summary>
    FeatureOff,
    /// <summary><c>version_unsupported</c>.</summary>
    VersionUnsupported,
    /// <summary><c>game_unsupported</c>.</summary>
    GameUnsupported,
    /// <summary><c>rate_limited</c>.</summary>
    RateLimited,
    /// <summary><c>too_large</c>.</summary>
    TooLarge,
    /// <summary><c>busy</c>.</summary>
    Busy,
    /// <summary><c>not_allowed</c>.</summary>
    NotAllowed,
    /// <summary><c>bad_signature</c>.</summary>
    BadSignature,
    /// <summary><c>replaced</c>: a newer session of this player took over.</summary>
    Replaced,
    /// <summary><c>not_found</c>.</summary>
    NotFound,
    /// <summary><c>lobby_full</c>.</summary>
    LobbyFull,
    /// <summary><c>wrong_code</c>.</summary>
    WrongCode,
    /// <summary><c>wrong_state</c>.</summary>
    WrongState,
    /// <summary><c>stale_revision</c>.</summary>
    StaleRevision,
    /// <summary><c>bad_rules</c>: the rules are not hashable or not accepted for that queue.</summary>
    BadRules,
    /// <summary><c>bad_input</c>: the input object is out of range or too large for a datagram.</summary>
    BadInput,
    /// <summary>Not a protocol code: the connection closed or the server broke the protocol.</summary>
    ConnectionClosed,
    /// <summary>Not a protocol code: no answer within <see cref="SessionOptions.RequestTimeout"/> (opening the session or a request); the connection may still be up.</summary>
    Timeout,
    /// <summary>Not a protocol code: the host resolves only to loopback, private or link-local addresses (see <see cref="TfNetClientOptions.AllowPrivateAddresses"/>).</summary>
    ForbiddenAddress,
    /// <summary>Not a protocol code: the TLS handshake failed (for example an untrusted certificate).</summary>
    Tls,
    /// <summary>Not a protocol code: the caller gave the server's <c>server_id</c> (from a card) and
    /// <c>welcome.key</c> does not derive it or <c>welcome.proof</c> does not verify (§4.1).</summary>
    ServerNotVerified,
}

/// <summary>A refusal from the server, or a closed session.</summary>
public sealed class TfNetSessionException : Exception
{
    /// <summary>Creates the exception.</summary>
    public TfNetSessionException(SessionErrorCode code, uint? requestId = null, TimeSpan? retryAfter = null) : base("TF.Net session error: " + code)
    {
        Code = code;
        RequestId = requestId;
        RetryAfter = retryAfter;
    }

    /// <summary>Creates the exception.</summary>
    public TfNetSessionException() : this(SessionErrorCode.Unknown) { }

    /// <summary>Creates the exception.</summary>
    public TfNetSessionException(string message) : base(message) { }

    /// <summary>Creates the exception.</summary>
    public TfNetSessionException(string message, Exception innerException) : base(message, innerException) { }

    /// <summary>The protocol code.</summary>
    public SessionErrorCode Code { get; }

    /// <summary>The <c>id</c> of the refused request, when known.</summary>
    public uint? RequestId { get; }

    /// <summary><c>error.retry_after_s</c> of a <c>rate_limited</c> refusal, when the server gave it.</summary>
    public TimeSpan? RetryAfter { get; }
}

/// <summary>What the server granted in <c>welcome</c>.</summary>
/// <param name="ServerId">The server's <c>server_id</c>: the expected one when verified, otherwise the ID of <c>welcome.key</c>. <c>identify</c> signs it.</param>
/// <param name="ServerVerified">True only when the caller gave the expected <c>server_id</c> (from a card), <c>welcome.key</c> derives it and <c>welcome.proof</c> verifies (§4.1).</param>
/// <param name="HeartbeatSeconds">Ping interval.</param>
/// <param name="ResumeSeconds">How long the server keeps seats after a disconnection.</param>
/// <param name="Features">The features both sides use.</param>
public sealed record SessionWelcome(string ServerId, bool ServerVerified, int HeartbeatSeconds, int ResumeSeconds, IReadOnlyList<string> Features);

/// <summary>A local player in <c>lobby.create</c>, <c>lobby.join</c> or <c>queue.join</c> (§5.2).</summary>
/// <param name="Local">The device's own controller index (0–15).</param>
/// <param name="Identified">This player takes the session's proven identity; at most one per request.</param>
/// <param name="Name">A guest's display name, or null.</param>
public sealed record LocalPlayer(int Local, bool Identified = false, string? Name = null);

/// <summary>Seat kinds.</summary>
public enum SeatKind
{
    /// <summary>No one.</summary>
    Empty,
    /// <summary>A person.</summary>
    Human,
    /// <summary>A bot.</summary>
    Bot,
}

/// <summary><c>visibility</c> of a lobby.</summary>
public enum LobbyVisibility
{
    /// <summary><c>public</c>: listed by <c>lobby.list</c>.</summary>
    Public,
    /// <summary><c>private</c>: joined with its code.</summary>
    Private,
}

/// <summary><c>seat.bot.where</c>: who runs a bot (§5.4).</summary>
public enum BotLocation
{
    /// <summary><c>server</c>: one of <c>features.server_bots</c>, run by the server as a peer of its own.</summary>
    Server,
    /// <summary><c>device</c>: this device runs it and sends its inputs.</summary>
    Device,
}

/// <summary><c>input.mode</c> (§9).</summary>
public enum InputMode
{
    /// <summary><c>rollback</c>: the game predicts up to <c>max_prediction</c> ticks.</summary>
    Rollback,
    /// <summary><c>lockstep</c>: the game waits for every input (<c>max_prediction</c> = 0).</summary>
    Lockstep,
}

/// <summary><c>match.abort.reason</c>.</summary>
public enum MatchAbortReason
{
    /// <summary>A reason this library does not know (a newer server).</summary>
    Unknown = 0,
    /// <summary><c>agreement</c>: the peers sent different agreements.</summary>
    Agreement,
    /// <summary><c>reject</c>: a peer sent <c>match.reject</c>.</summary>
    Reject,
    /// <summary><c>timeout</c>: a peer sent no <c>match.ready</c> within 10 s.</summary>
    Timeout,
    /// <summary><c>link</c>: peers disagreed about a silent peer (§9.2).</summary>
    Link,
    /// <summary><c>left</c>: a device left.</summary>
    Left,
}

/// <summary><c>match.reject.reason</c> (§7, §9.2).</summary>
public enum MatchRejectReason
{
    /// <summary><c>rules_hash</c>: the rules do not hash to <c>rules_hash</c>.</summary>
    RulesHash,
    /// <summary><c>game</c>: <c>match.prepare.game</c> is not this device's game.</summary>
    Game,
    /// <summary><c>invalid</c>: <c>peers</c>, <c>seats</c>, <c>input</c> or <c>self</c> are inconsistent.</summary>
    Invalid,
    /// <summary><c>history</c>: after <c>match.drop</c> a tick before <c>from_tick</c> is still missing.</summary>
    History,
}

/// <summary><c>lobby.left.reason</c>.</summary>
public enum LobbyLeftReason
{
    /// <summary>A reason this library does not know (a newer server).</summary>
    Unknown = 0,
    /// <summary><c>left</c>: this device left.</summary>
    Left,
    /// <summary><c>kicked</c>: the host kicked this device.</summary>
    Kicked,
    /// <summary><c>closed</c>: the lobby closed.</summary>
    Closed,
}

/// <summary>One seat of <c>lobby.state</c> or <c>match.prepare</c>.</summary>
/// <param name="Seat">Seat number.</param>
/// <param name="Kind">Who sits there.</param>
/// <param name="Device">The lobby-local device handle (<c>d1</c>, <c>server</c>), or null.</param>
/// <param name="PlayerId">The identified player, or null.</param>
/// <param name="Name">Display name, or null.</param>
/// <param name="Local">The device's controller index, or null.</param>
/// <param name="Bot">The bot ID, or null.</param>
/// <param name="Choice">The game's opaque choice, or null.</param>
/// <param name="Ready">Ready flag.</param>
public sealed record LobbySeat(int Seat, SeatKind Kind, string? Device, string? PlayerId, string? Name, int? Local, string? Bot, JsonElement? Choice, bool Ready);

/// <summary>The input settings of a lobby, queue or match (§7, §9).</summary>
/// <param name="Mode">Rollback or lockstep.</param>
/// <param name="TickHz">Ticks per second (1–1000).</param>
/// <param name="InputBytes">Bytes per seat and tick (1–64).</param>
/// <param name="Neutral">The <paramref name="InputBytes"/> bytes the game defines as "nothing pressed".</param>
/// <param name="Delay">Input delay in ticks (0–30).</param>
/// <param name="MaxPrediction">How far the game may predict (0–32; 0 in lockstep).</param>
/// <param name="StateEvery">STATE period in ticks (1–65535).</param>
public sealed record MatchInput(InputMode Mode, int TickHz, int InputBytes, ReadOnlyMemory<byte> Neutral, int Delay, int MaxPrediction, int StateEvery)
{
    /// <summary>Throws when a setting is out of the §7 ranges.</summary>
    /// <exception cref="ArgumentException">A setting is invalid.</exception>
    public void Validate()
    {
        if (!Enum.IsDefined(Mode)) throw new ArgumentOutOfRangeException(nameof(Mode), Mode, "Unknown input mode.");
        if (Domain.SessionMessages.InputProblem(SessionMapping.ToData(this)) is { } member)
            throw new ArgumentException($"input.{member} is out of the range of protocol.md §7.", member switch
            {
                "tick_hz" => nameof(TickHz),
                "input_bytes" => nameof(InputBytes),
                "neutral" => nameof(Neutral),
                "delay" => nameof(Delay),
                "max_prediction" => nameof(MaxPrediction),
                _ => nameof(StateEvery),
            });
    }
}

/// <summary><c>lobby.state</c>: the full lobby, sent after every change.</summary>
/// <param name="Lobby">Lobby ID.</param>
/// <param name="Revision">Bumped on every change.</param>
/// <param name="You">This device's own handle in the lobby (<c>d1</c>…), or null for a spectator.</param>
/// <param name="Host">The host's device handle, or <c>server</c>.</param>
/// <param name="Visibility">Public or private.</param>
/// <param name="Code">The join code of a private lobby, or null.</param>
/// <param name="Rules">The game's opaque rules.</param>
/// <param name="RulesHash">base64url SHA-256 of the canonical rules.</param>
/// <param name="Input">The input settings the match will use.</param>
/// <param name="Seats">Seats.</param>
/// <param name="Spectators">Number of spectators.</param>
public sealed record LobbyState(string Lobby, uint Revision, string? You, string Host, LobbyVisibility Visibility, string? Code, JsonElement Rules, string RulesHash,
    MatchInput Input, IReadOnlyList<LobbySeat> Seats, int Spectators);

/// <summary>One entry of <c>lobby.list.result</c>.</summary>
/// <param name="Lobby">Lobby ID.</param>
/// <param name="Name">Display name.</param>
/// <param name="Rules">Opaque rules.</param>
/// <param name="SeatsUsed">Taken seats.</param>
/// <param name="Seats">All seats.</param>
/// <param name="Spectators">Spectators.</param>
public sealed record LobbySummary(string Lobby, string? Name, JsonElement Rules, int SeatsUsed, int Seats, int Spectators);

/// <summary>A peer of <c>match.prepare</c>.</summary>
/// <param name="Peer">Peer number.</param>
/// <param name="Device">Its device handle.</param>
/// <param name="Seats">Its seats, in INPUT order.</param>
public sealed record MatchPeer(byte Peer, string Device, IReadOnlyList<int> Seats);

/// <summary><c>match.prepare</c>, with what this device answered.</summary>
/// <param name="Match">Match ID.</param>
/// <param name="Seed">The 64-bit seed (decimal string in JSON).</param>
/// <param name="Game">The game the server put in the match.</param>
/// <param name="Rules">Opaque rules.</param>
/// <param name="RulesHash">As sent.</param>
/// <param name="Seats">Seats.</param>
/// <param name="Peers">Peers, sorted by peer number.</param>
/// <param name="Input">Input settings.</param>
/// <param name="RelayAllowed"><c>link.relay</c>.</param>
/// <param name="DirectAllowed"><c>link.direct</c>.</param>
/// <param name="LocalPeer">This device's peer number (<c>self</c>), or null for a spectator.</param>
/// <param name="Agreement">The agreement sent in <c>match.ready</c>, or null when none was sent.</param>
/// <param name="Rejected">Why this device sent <c>match.reject</c> instead, or null.</param>
public sealed record MatchPrepare(string Match, ulong Seed, GameInfo Game, JsonElement Rules, string RulesHash, IReadOnlyList<LobbySeat> Seats, IReadOnlyList<MatchPeer> Peers,
    MatchInput Input, bool RelayAllowed, bool DirectAllowed, byte? LocalPeer, string? Agreement, MatchRejectReason? Rejected);

/// <summary>A seat's place in results (§10): 1 for first, equal places for a tie.</summary>
/// <param name="Seat">Seat.</param>
/// <param name="Place">Place, 1 to 64.</param>
public sealed record SeatPlace(int Seat, int Place);

/// <summary><c>relay.ticket</c>.</summary>
/// <param name="Match">Match ID.</param>
/// <param name="Udp">"host:port" of the relay.</param>
/// <param name="Token">The 16-byte token. It is a secret: never log it.</param>
/// <param name="ExpiresSeconds">Lifetime.</param>
public sealed record RelayTicket(string Match, string Udp, ReadOnlyMemory<byte> Token, uint ExpiresSeconds)
{
    /// <inheritdoc />
    public override string ToString() => $"RelayTicket {{ Match = {Match}, ExpiresSeconds = {ExpiresSeconds} }}";
}

/// <summary><c>turn.credentials</c>. The credential is a secret: never log it.</summary>
/// <param name="Urls">TURN URLs.</param>
/// <param name="Username"><c>expiry:random</c>.</param>
/// <param name="Credential">The HMAC credential (standard padded base64).</param>
/// <param name="TtlSeconds">Lifetime (≤ 600).</param>
public sealed record TurnCredentials(IReadOnlyList<string> Urls, string Username, string Credential, int TtlSeconds)
{
    /// <inheritdoc />
    public override string ToString() => $"TurnCredentials {{ Urls = {Urls.Count}, TtlSeconds = {TtlSeconds} }}";
}

/// <summary>A server-pushed message.</summary>
public abstract record SessionEvent;

/// <summary>The lobby changed.</summary>
public sealed record LobbyStateEvent(LobbyState State) : SessionEvent;

/// <summary>This device is out of its lobby (<c>lobby.left</c>); no more <c>lobby.state</c> follows.</summary>
public sealed record LobbyLeftEvent(string Lobby, LobbyLeftReason Reason) : SessionEvent;

/// <summary>A queue update (sent every 10 s while waiting).</summary>
public sealed record QueueStatusEvent(string Queue, uint WaitingSeconds, uint? EstimateSeconds) : SessionEvent;

/// <summary><c>match.prepare</c> arrived; <c>match.ready</c> (or <c>match.reject</c>) was already sent, see <see cref="MatchPrepare.Agreement"/>.</summary>
public sealed record MatchPreparedEvent(MatchPrepare Prepare) : SessionEvent;

/// <summary>Every peer agreed: play. The report token is a secret.</summary>
public sealed record MatchGoEvent(string Match, string? ReportToken) : SessionEvent
{
    /// <inheritdoc />
    public override string ToString() => $"MatchGoEvent {{ Match = {Match} }}";
}

/// <summary>The match was aborted.</summary>
public sealed record MatchAbortEvent(string Match, MatchAbortReason Reason) : SessionEvent;

/// <summary>
/// <c>match.drop</c> (§9.2): the server dropped <paramref name="Peer"/>. Give it to
/// <see cref="TfNet.Peer.InputExchange.ApplyDrop"/>: <paramref name="Inputs"/> holds that peer's inputs from
/// <paramref name="FirstTick"/> as in an INPUT body, and from <paramref name="FromTick"/> on its seats read neutral.
/// </summary>
public sealed record MatchDropEvent(string Match, byte Peer, uint FromTick, uint FirstTick, ReadOnlyMemory<byte> Inputs) : SessionEvent;

/// <summary>The match ended. <paramref name="Places"/> is empty when the results were disputed.</summary>
public sealed record MatchEndEvent(string Match, JsonElement? Outcome, IReadOnlyList<SeatPlace> Places, bool Rated, bool Disputed) : SessionEvent;

/// <summary>WebRTC signalling from a peer (§8.1).</summary>
public sealed record SignalEvent(string Match, byte From, JsonElement Data) : SessionEvent;

/// <summary>An error that answers no pending request (or a fire-and-forget one, by <see cref="RequestId"/>).</summary>
public sealed record SessionErrorEvent(SessionErrorCode Code, uint? RequestId, TimeSpan? RetryAfter = null) : SessionEvent;

/// <summary>A message type this library does not handle (newer server); carried as-is.</summary>
public sealed record UnknownMessageEvent(string Type, JsonElement Message) : SessionEvent;

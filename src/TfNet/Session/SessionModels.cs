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
    /// <summary>Not a protocol code: the connection closed or the server broke the protocol.</summary>
    ConnectionClosed,
}

/// <summary>A refusal from the server, or a closed session.</summary>
public sealed class TfNetSessionException : Exception
{
    /// <summary>Creates the exception.</summary>
    public TfNetSessionException(SessionErrorCode code, uint? requestId = null) : base("TF.Net session error: " + code)
    {
        Code = code;
        RequestId = requestId;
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
}

/// <summary>What the server granted in <c>welcome</c>.</summary>
/// <param name="ServerId">The server's <c>server_id</c> (from capabilities or a card), used to sign <c>identify</c>.</param>
/// <param name="HeartbeatSeconds">Ping interval.</param>
/// <param name="ResumeSeconds">How long the server keeps seats after a disconnection.</param>
/// <param name="Features">The features both sides use.</param>
public sealed record SessionWelcome(string ServerId, int HeartbeatSeconds, int ResumeSeconds, IReadOnlyList<string> Features);

/// <summary>A local player in <c>lobby.create</c>, <c>lobby.join</c> or <c>queue.join</c>.</summary>
/// <param name="Local">The device's own controller index (0–15).</param>
/// <param name="PlayerId">The identified player, or null for a guest.</param>
/// <param name="Name">A guest's display name, or null.</param>
public sealed record LocalPlayer(int Local, string? PlayerId = null, string? Name = null);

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

/// <summary><c>lobby.state</c>: the full lobby, sent after every change.</summary>
/// <param name="Lobby">Lobby ID.</param>
/// <param name="Revision">Bumped on every change.</param>
/// <param name="Host">The host's device handle, or <c>server</c>.</param>
/// <param name="Visibility"><c>public</c> or <c>private</c>.</param>
/// <param name="Code">The join code, or null.</param>
/// <param name="Rules">The game's opaque rules.</param>
/// <param name="RulesHash">base64url SHA-256 of the canonical rules.</param>
/// <param name="Seats">Seats.</param>
/// <param name="Spectators">Number of spectators.</param>
public sealed record LobbyState(string Lobby, uint Revision, string Host, string Visibility, string? Code, JsonElement Rules, string RulesHash, IReadOnlyList<LobbySeat> Seats, int Spectators);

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

/// <summary>The input settings of <c>match.prepare</c>.</summary>
/// <param name="Mode"><c>rollback</c> or <c>lockstep</c>.</param>
/// <param name="TickHz">Ticks per second.</param>
/// <param name="InputBytes">Bytes per seat and tick.</param>
/// <param name="Delay">Input delay in ticks.</param>
/// <param name="MaxPrediction">How far the game may predict.</param>
/// <param name="StateEvery">STATE period in ticks.</param>
public sealed record MatchInput(string Mode, int TickHz, int InputBytes, int Delay, int MaxPrediction, int StateEvery);

/// <summary><c>match.prepare</c>, with the agreement this device computed and sent.</summary>
/// <param name="Match">Match ID.</param>
/// <param name="Seed">The 64-bit seed (decimal string in JSON).</param>
/// <param name="Rules">Opaque rules.</param>
/// <param name="RulesHash">As sent.</param>
/// <param name="Seats">Seats.</param>
/// <param name="Peers">Peers.</param>
/// <param name="Input">Input settings.</param>
/// <param name="RelayAllowed"><c>link.relay</c>.</param>
/// <param name="DirectAllowed"><c>link.direct</c>.</param>
/// <param name="Agreement">The agreement sent in <c>match.ready</c>, or null when it could not be computed (then nothing was sent).</param>
/// <param name="LocalPeer">This device's peer number, when the device is a peer.</param>
public sealed record MatchPrepare(string Match, ulong Seed, JsonElement Rules, string RulesHash, IReadOnlyList<LobbySeat> Seats, IReadOnlyList<MatchPeer> Peers,
    MatchInput Input, bool RelayAllowed, bool DirectAllowed, string? Agreement, byte? LocalPeer);

/// <summary>A score in results.</summary>
/// <param name="Seat">Seat.</param>
/// <param name="Score">Score.</param>
public sealed record SeatScore(int Seat, long Score);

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
/// <param name="Username"><c>expiry:match</c>.</param>
/// <param name="Credential">The HMAC credential.</param>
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

/// <summary>A queue update.</summary>
public sealed record QueueStatusEvent(string Queue, uint WaitingSeconds, uint? EstimateSeconds) : SessionEvent;

/// <summary><c>match.prepare</c> arrived; <c>match.ready</c> was already sent with <see cref="MatchPrepare.Agreement"/>.</summary>
public sealed record MatchPreparedEvent(MatchPrepare Prepare) : SessionEvent;

/// <summary>Every peer agreed: play. The report token is a secret.</summary>
public sealed record MatchGoEvent(string Match, string? ReportToken) : SessionEvent
{
    /// <inheritdoc />
    public override string ToString() => $"MatchGoEvent {{ Match = {Match} }}";
}

/// <summary>The match was aborted (<c>agreement</c>, <c>timeout</c>, <c>left</c>, <c>host</c>).</summary>
public sealed record MatchAbortEvent(string Match, string Reason) : SessionEvent;

/// <summary>A peer was lost (§9.2).</summary>
public sealed record PeerLostEvent(string Match, byte Peer) : SessionEvent;

/// <summary>The match ended.</summary>
public sealed record MatchEndEvent(string Match, JsonElement? Outcome, IReadOnlyList<SeatScore> Scores, bool Rated, bool Disputed) : SessionEvent;

/// <summary>WebRTC signalling from a peer (§8.1).</summary>
public sealed record SignalEvent(string Match, byte From, JsonElement Data) : SessionEvent;

/// <summary>An error that answers no pending request (or a fire-and-forget one, by <see cref="RequestId"/>).</summary>
public sealed record SessionErrorEvent(SessionErrorCode Code, uint? RequestId) : SessionEvent;

/// <summary>A message type this library does not handle (newer server); carried as-is.</summary>
public sealed record UnknownMessageEvent(string Type, JsonElement Message) : SessionEvent;

using TfNet.Domain;

namespace TfNet.Session;

/// <summary>Maps the Domain's message data to the public session records, and back (the public types wrap Domain).</summary>
internal static class SessionMapping
{
    static readonly Dictionary<string, SessionErrorCode> Codes = new(StringComparer.Ordinal)
    {
        ["unknown_type"] = SessionErrorCode.UnknownType,
        ["bad_message"] = SessionErrorCode.BadMessage,
        ["feature_off"] = SessionErrorCode.FeatureOff,
        ["version_unsupported"] = SessionErrorCode.VersionUnsupported,
        ["game_unsupported"] = SessionErrorCode.GameUnsupported,
        ["rate_limited"] = SessionErrorCode.RateLimited,
        ["too_large"] = SessionErrorCode.TooLarge,
        ["busy"] = SessionErrorCode.Busy,
        ["not_allowed"] = SessionErrorCode.NotAllowed,
        ["bad_signature"] = SessionErrorCode.BadSignature,
        ["replaced"] = SessionErrorCode.Replaced,
        ["not_found"] = SessionErrorCode.NotFound,
        ["lobby_full"] = SessionErrorCode.LobbyFull,
        ["wrong_code"] = SessionErrorCode.WrongCode,
        ["wrong_state"] = SessionErrorCode.WrongState,
        ["stale_revision"] = SessionErrorCode.StaleRevision,
        ["bad_rules"] = SessionErrorCode.BadRules,
        ["bad_input"] = SessionErrorCode.BadInput,
    };

    public static SessionErrorCode Code(string? code) => code is not null && Codes.TryGetValue(code, out var c) ? c : SessionErrorCode.Unknown;

    public static TimeSpan? Seconds(uint? seconds) => seconds is { } s ? TimeSpan.FromSeconds(s) : null;

    public static GameData ToData(GameInfo game) => new(game.Id, game.Version, game.Build);

    public static GameInfo ToPublic(GameData game) => new(game.Id, game.Version, game.Build);

    public static PlayerData ToData(LocalPlayer player) => new(player.Local, player.Identified, player.Name);

    public static InputData ToData(MatchInput input) => new(input.Mode == InputMode.Lockstep ? "lockstep" : "rollback", input.TickHz, input.InputBytes, input.Neutral.ToArray(),
        input.Delay, input.MaxPrediction, input.StateEvery);

    public static MatchInput ToPublic(InputData input) => new(input.Mode == "lockstep" ? InputMode.Lockstep : InputMode.Rollback, input.TickHz, input.InputBytes, input.Neutral,
        input.Delay, input.MaxPrediction, input.StateEvery);

    public static string Name(LobbyVisibility visibility) => visibility == LobbyVisibility.Private ? "private" : "public";

    public static LobbySeat ToPublic(SeatData s) => new(s.Seat, s.Kind switch { "human" => SeatKind.Human, "bot" => SeatKind.Bot, _ => SeatKind.Empty },
        s.Device, s.PlayerId, s.Name, s.Local, s.Bot, s.Choice, s.Ready);

    public static LobbyState ToPublic(LobbyData l) => new(l.Lobby, l.Revision, l.You, l.Host, l.Visibility == "private" ? LobbyVisibility.Private : LobbyVisibility.Public,
        l.Code, l.Rules, l.RulesHash, ToPublic(l.Input), [.. l.Seats.Select(ToPublic)], l.Spectators);

    public static LobbySummary ToPublic(LobbySummaryData l) => new(l.Lobby, l.Name, l.Rules, l.SeatsUsed, l.Seats, l.Spectators);

    public static MatchRejectReason ToPublic(RejectReason reason) => reason switch
    {
        RejectReason.RulesHash => MatchRejectReason.RulesHash,
        RejectReason.Game => MatchRejectReason.Game,
        RejectReason.History => MatchRejectReason.History,
        _ => MatchRejectReason.Invalid,
    };

    public static RejectReason ToData(MatchRejectReason reason) => reason switch
    {
        MatchRejectReason.RulesHash => RejectReason.RulesHash,
        MatchRejectReason.Game => RejectReason.Game,
        MatchRejectReason.History => RejectReason.History,
        _ => RejectReason.Invalid,
    };

    public static MatchPrepare ToPublic(PrepareData p) => new(p.Match, p.Seed, ToPublic(p.Game), p.Rules, p.RulesHash, [.. p.Seats.Select(ToPublic)],
        [.. p.Peers.Select(x => new MatchPeer(x.Peer, x.Device, x.Seats))], ToPublic(p.Input), p.Relay, p.Direct, p.Self, p.Agreement,
        p.Reject is { } r ? ToPublic(r) : null);

    public static LobbyLeftReason LeftReason(string? reason) => reason switch
    {
        "left" => LobbyLeftReason.Left,
        "kicked" => LobbyLeftReason.Kicked,
        "closed" => LobbyLeftReason.Closed,
        _ => LobbyLeftReason.Unknown,
    };

    public static MatchAbortReason AbortReason(string? reason) => reason switch
    {
        "agreement" => MatchAbortReason.Agreement,
        "reject" => MatchAbortReason.Reject,
        "timeout" => MatchAbortReason.Timeout,
        "link" => MatchAbortReason.Link,
        "left" => MatchAbortReason.Left,
        _ => MatchAbortReason.Unknown,
    };

    public static IReadOnlyList<SeatPlace> ToPublic(IReadOnlyList<PlaceData> places) => [.. places.Select(p => new SeatPlace(p.Seat, p.Place))];

    public static MatchDropEvent ToPublic(DropData d) => new(d.Match, d.Peer, d.FromTick, d.FirstTick, d.Inputs);

    public static RelayTicket ToPublic(TicketData t) => new(t.Match, t.Udp, t.Token, t.ExpiresSeconds);

    public static TurnCredentials ToPublic(TurnData t) => new(t.Urls, t.Username, t.Credential, t.TtlSeconds);
}

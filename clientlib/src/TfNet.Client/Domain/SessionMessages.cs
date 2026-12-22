using System.Buffers;
using System.Globalization;
using System.Text.Json;

namespace TfNet.Domain;

/// <summary><c>hello.game</c> / <c>match.prepare.game</c>.</summary>
internal sealed record GameData(string Id, string Version, string Build);

/// <summary>One entry of <c>players</c> (§5.2).</summary>
internal sealed record PlayerData(int Local, bool Identified, string? Name);

/// <summary>The input object of §7, with <c>mode</c> as its wire string.</summary>
internal sealed record InputData(string Mode, int TickHz, int InputBytes, byte[] Neutral, int Delay, int MaxPrediction, int StateEvery);

/// <summary>A seat; <c>kind</c> is <c>human</c>, <c>bot</c> or <c>empty</c>.</summary>
internal sealed record SeatData(int Seat, string Kind, string? Device, string? PlayerId, string? Name, int? Local, string? Bot, JsonElement? Choice, bool Ready);

internal sealed record LobbyData(string Lobby, uint Revision, string? You, string Host, string Visibility, string? Code, JsonElement Rules, string RulesHash, InputData Input, IReadOnlyList<SeatData> Seats, int Spectators);

internal sealed record LobbySummaryData(string Lobby, string? Name, JsonElement Rules, int SeatsUsed, int Seats, int Spectators);

internal sealed record PeerData(byte Peer, string Device, IReadOnlyList<int> Seats);

/// <summary>Why a device refuses a <c>match.prepare</c> (§7 step 3, §9.2), as sent in <c>match.reject.reason</c>.</summary>
internal enum RejectReason
{
    RulesHash,
    Game,
    Invalid,
    History,
}

/// <summary>A read <c>match.prepare</c> with the §7 step 3 outcome: an agreement to send, or a reject reason (neither for a spectator).</summary>
internal sealed record PrepareData(string Match, ulong Seed, GameData Game, JsonElement Rules, string RulesHash, IReadOnlyList<SeatData> Seats, IReadOnlyList<PeerData> Peers,
    InputData Input, bool Relay, bool Direct, byte? Self, string? Agreement, RejectReason? Reject);

internal sealed record PlaceData(int Seat, int Place);

internal sealed record DropData(string Match, byte Peer, uint FromTick, uint FirstTick, byte[] Inputs);

internal sealed record TicketData(string Match, string Udp, byte[] Token, uint ExpiresSeconds);

internal sealed record TurnData(IReadOnlyList<string> Urls, string Username, string Credential, int TtlSeconds);

/// <summary>Writers for client messages and total readers for server messages (protocol.md §4–§10).</summary>
internal static class SessionMessages
{
    /// <summary>The features a client may ask for in <c>hello.features</c> (§4.1).</summary>
    public static readonly IReadOnlyList<string> Features = ["lobbies", "queues", "relay", "turn", "direct", "spectators", "server_bots", "reports", "leaderboard"];

    /// <summary>The error codes of §4.4.</summary>
    public static readonly IReadOnlyList<string> ErrorCodes =
    [
        "unknown_type", "bad_message", "feature_off", "version_unsupported", "game_unsupported", "rate_limited", "too_large", "busy",
        "not_allowed", "bad_signature", "replaced", "not_found", "lobby_full", "wrong_code", "wrong_state", "stale_revision", "bad_rules", "bad_input",
    ];

    /// <summary>The §4.4 code of an <c>error</c>, or null when it is missing or not a known code.</summary>
    public static string? CodeOf(JsonElement error) => JsonRead.String(error, "code", 64) is { } code && ErrorCodes.Contains(code) ? code : null;

    /// <summary><c>error.retry_after_s</c>, read only with <c>rate_limited</c> (§4.4).</summary>
    public static uint? RetryAfterOf(JsonElement error) =>
        JsonRead.String(error, "code", 64) == "rate_limited" && JsonRead.TryUInt32(error, "retry_after_s", out var s) ? s : null;

    /// <summary>Writes one message object: <c>type</c>, optional <c>id</c>, then the members <paramref name="body"/> writes.</summary>
    public static byte[] Write(string type, uint? id, Action<Utf8JsonWriter>? body = null)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", type);
            if (id is { } i) writer.WriteNumber("id", i);
            body?.Invoke(writer);
            writer.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>§5.2: one entry per local player; the identified one carries <c>identified: true</c>, guests their name.</summary>
    public static void WritePlayers(Utf8JsonWriter w, IEnumerable<PlayerData> players)
    {
        w.WriteStartArray("players");
        foreach (var p in players)
        {
            w.WriteStartObject();
            w.WriteNumber("local", p.Local);
            if (p.Identified) w.WriteBoolean("identified", true);
            if (p.Name is not null) w.WriteString("name", p.Name);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    /// <summary>§5.2: local indexes 0–15, distinct; at most one identified player.</summary>
    public static bool ArePlayersValid(IReadOnlyList<PlayerData> players)
    {
        if (players.Count is < 1 or > 16) return false;
        var locals = new HashSet<int>();
        foreach (var p in players)
        {
            if (p.Local is < 0 or > 15 || !locals.Add(p.Local)) return false;
            if (p.Name is not null && !CardRules.IsName(p.Name, 16)) return false;
        }
        return players.Count(p => p.Identified) <= 1;
    }

    public static void WriteInput(Utf8JsonWriter w, string name, InputData input)
    {
        w.WriteStartObject(name);
        w.WriteString("mode", input.Mode);
        w.WriteNumber("tick_hz", input.TickHz);
        w.WriteNumber("input_bytes", input.InputBytes);
        w.WriteString("neutral", Base64Url.Encode(input.Neutral));
        w.WriteNumber("delay", input.Delay);
        w.WriteNumber("max_prediction", input.MaxPrediction);
        w.WriteNumber("state_every", input.StateEvery);
        w.WriteEndObject();
    }

    /// <summary>The §7 ranges of the input object; null when they hold, otherwise the member at fault.</summary>
    public static string? InputProblem(InputData i) =>
        i.Mode is not ("rollback" or "lockstep") ? "mode"
        : i.TickHz is < 1 or > 1000 ? "tick_hz"
        : i.InputBytes is < 1 or > 64 ? "input_bytes"
        : i.Neutral.Length != i.InputBytes ? "neutral"
        : i.Delay is < 0 or > 30 ? "delay"
        : i.MaxPrediction is < 0 or > 32 || (i.Mode == "lockstep" && i.MaxPrediction != 0) ? "max_prediction"
        : i.StateEvery is < 1 or > 65535 ? "state_every"
        : null;

    public static string RejectReasonName(RejectReason reason) => reason switch
    {
        RejectReason.RulesHash => "rules_hash",
        RejectReason.Game => "game",
        RejectReason.History => "history",
        _ => "invalid",
    };

    public static string? TypeOf(JsonElement message) => JsonRead.String(message, "type", 64);

    public static uint? ReOf(JsonElement message) => JsonRead.TryUInt32(message, "re", out var re) ? re : null;

    public static LobbyData? ReadLobbyState(JsonElement m)
    {
        var lobby = JsonRead.String(m, "lobby", 64);
        var host = JsonRead.String(m, "host", 16);
        var rulesHash = JsonRead.String(m, "rules_hash", 64);
        var visibility = JsonRead.String(m, "visibility", 16);
        if (lobby is null || host is null || rulesHash is null || visibility is not ("public" or "private")) return null;
        if (!JsonRead.TryUInt32(m, "revision", out var revision) || !JsonRead.TryGet(m, "rules", out var rules)) return null;
        if (!JsonRead.TryObject(m, "input", out var inputElement) || ReadInput(inputElement) is not { } input) return null;
        var seats = ReadSeats(m);
        if (seats is null) return null;
        // `you` is required: a device handle, or null for a spectator.
        if (!JsonRead.HasMember(m, "you")) return null;
        var you = JsonRead.String(m, "you", 16);
        if (you is null && !JsonRead.IsAbsentOrNull(m, "you")) return null;
        var code = JsonRead.String(m, "code", 64);
        var spectators = JsonRead.TryInt32(m, "spectators", 0, int.MaxValue, out var s) ? s : 0;
        return new LobbyData(lobby, revision, you, host, visibility, code, rules.Clone(), rulesHash, input, seats, spectators);
    }

    public static IReadOnlyList<SeatData>? ReadSeats(JsonElement m)
    {
        if (!JsonRead.TryArray(m, "seats", 64, out var array)) return null;
        var seats = new List<SeatData>();
        foreach (var seat in array.EnumerateArray())
        {
            if (!JsonRead.TryInt32(seat, "seat", 0, 63, out var number)) return null;
            var kind = JsonRead.String(seat, "kind", 16);
            if (kind is not ("human" or "bot" or "empty")) return null;
            int? local = JsonRead.TryInt32(seat, "local", 0, 15, out var l) ? l : null;
            JsonElement? choice = JsonRead.TryGet(seat, "choice", out var c) ? c.Clone() : null;
            var ready = JsonRead.TryBool(seat, "ready", out var r) && r;
            seats.Add(new SeatData(number, kind, JsonRead.String(seat, "device", 16), JsonRead.String(seat, "player_id", 32),
                JsonRead.String(seat, "name", 64), local, JsonRead.String(seat, "bot", 64), choice, ready));
        }
        return seats;
    }

    public static IReadOnlyList<LobbySummaryData>? ReadLobbyList(JsonElement m)
    {
        if (!JsonRead.TryArray(m, "lobbies", 1000, out var array)) return null;
        var list = new List<LobbySummaryData>();
        foreach (var item in array.EnumerateArray())
        {
            var lobby = JsonRead.String(item, "lobby", 64);
            if (lobby is null) continue; // a bad entry costs only itself
            JsonElement rules = JsonRead.TryGet(item, "rules", out var r) ? r.Clone() : default;
            list.Add(new LobbySummaryData(lobby, JsonRead.String(item, "name", 64), rules,
                JsonRead.TryInt32(item, "seats_used", 0, 64, out var used) ? used : 0,
                JsonRead.TryInt32(item, "seats", 0, 64, out var seats) ? seats : 0,
                JsonRead.TryInt32(item, "spectators", 0, int.MaxValue, out var spec) ? spec : 0));
        }
        return list;
    }

    /// <summary>
    /// Reads <c>match.prepare</c> and runs the §7 step 3 checks in order: <c>rules_hash</c>, <c>game</c>, then the
    /// consistency of <c>peers</c>, <c>seats</c>, <c>input</c> and <c>self</c>. When they pass and this device is a peer,
    /// <see cref="PrepareData.Agreement"/> holds the value to send in <c>match.ready</c>; otherwise
    /// <see cref="PrepareData.Reject"/> holds the <c>match.reject</c> reason. Null when the message cannot be read at
    /// all; then <paramref name="match"/> tells which match to reject, when even that is readable.
    /// </summary>
    public static PrepareData? ReadMatchPrepare(JsonElement m, GameData ownGame, int tfnet, out string? match)
    {
        match = JsonRead.String(m, "match", 64);
        var seedText = JsonRead.String(m, "seed", 20);
        var rulesHash = JsonRead.String(m, "rules_hash", 64);
        if (match is null || seedText is null || rulesHash is null || !IsDecimalU64(seedText, out var seed)) return null;
        if (!JsonRead.TryGet(m, "rules", out var rules) || !JsonRead.TryObject(m, "input", out var inputElement) || !JsonRead.TryObject(m, "game", out var gameElement)) return null;
        var seats = ReadSeats(m);
        var input = ReadInput(inputElement);
        var game = ReadGame(gameElement);
        var peers = ReadPeers(m);
        if (seats is null || input is null || game is null || peers is null) return null;
        byte? self = null;
        if (!JsonRead.IsAbsentOrNull(m, "self"))
        {
            if (!JsonRead.TryInt32(m, "self", 0, 63, out var s)) return null;
            self = (byte)s;
        }
        var relay = JsonRead.TryObject(m, "link", out var link) && JsonRead.TryBool(link, "relay", out var rl) && rl;
        var direct = JsonRead.TryObject(m, "link", out link) && JsonRead.TryBool(link, "direct", out var dl) && dl;

        RejectReason? reject = null;
        if (!MatchHashing.TryRulesHash(rules, out var hash) || Base64Url.Encode(hash) != rulesHash) reject = RejectReason.RulesHash;
        else if (game != ownGame) reject = RejectReason.Game;
        else if (!IsConsistent(seats, peers, input, self)) reject = RejectReason.Invalid;
        string? agreement = null;
        if (reject is null && self is not null)
        {
            if (MatchHashing.TryAgreement(m, tfnet, out var agreed)) agreement = Base64Url.Encode(agreed);
            else reject = RejectReason.Invalid; // e.g. a seat choice that is not hashable JSON
        }
        // A spectator neither agrees nor rejects (§9.3).
        if (self is null) reject = null;
        return new PrepareData(match, seed, game, rules.Clone(), rulesHash, seats, peers, input, relay, direct, self, agreement, reject);
    }

    /// <summary>
    /// §7: peers sorted 0, 1, 2…, each with ascending seats; every non-empty seat belongs to exactly one peer, the
    /// one of its device; seat numbers are unique; every peer's INPUT for one tick fits a datagram; <c>self</c> is a peer.
    /// </summary>
    static bool IsConsistent(IReadOnlyList<SeatData> seats, IReadOnlyList<PeerData> peers, InputData input, byte? self)
    {
        var byNumber = new Dictionary<int, SeatData>();
        foreach (var seat in seats)
        {
            if (!byNumber.TryAdd(seat.Seat, seat)) return false;
        }
        var owned = new HashSet<int>();
        for (int i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            if (peer.Peer != i || peer.Seats.Count == 0) return false;
            if (peer.Seats.Count * input.InputBytes > TfNet.Peer.InputLimits.MaxInputBytesPerTick) return false;
            for (int j = 0; j < peer.Seats.Count; j++)
            {
                var number = peer.Seats[j];
                if (j > 0 && number <= peer.Seats[j - 1]) return false;
                if (!byNumber.TryGetValue(number, out var seat) || seat.Kind == "empty" || seat.Device != peer.Device || !owned.Add(number)) return false;
            }
        }
        if (seats.Any(s => s.Kind != "empty" && !owned.Contains(s.Seat))) return false;
        return self is null || self.Value < peers.Count;
    }

    static IReadOnlyList<PeerData>? ReadPeers(JsonElement m)
    {
        if (!JsonRead.TryArray(m, "peers", 64, out var peersArray) || peersArray.GetArrayLength() == 0) return null;
        var peers = new List<PeerData>();
        foreach (var p in peersArray.EnumerateArray())
        {
            if (!JsonRead.TryInt32(p, "peer", 0, 63, out var number)) return null;
            var device = JsonRead.String(p, "device", 16);
            if (device is null || !JsonRead.TryArray(p, "seats", 64, out var seatList)) return null;
            var owned = new List<int>();
            foreach (var s in seatList.EnumerateArray())
            {
                if (s.ValueKind != JsonValueKind.Number || !s.TryGetInt32(out var seat) || seat is < 0 or > 63) return null;
                owned.Add(seat);
            }
            peers.Add(new PeerData((byte)number, device, owned));
        }
        return peers;
    }

    static GameData? ReadGame(JsonElement g)
    {
        var id = JsonRead.String(g, "id", 64);
        var version = JsonRead.String(g, "version", 32);
        var build = JsonRead.String(g, "build", 128);
        return id is null || version is null || build is null ? null : new GameData(id, version, build);
    }

    public static InputData? ReadInput(JsonElement i)
    {
        var mode = JsonRead.String(i, "mode", 16);
        if (mode is null || !JsonRead.TryInt32(i, "tick_hz", int.MinValue, int.MaxValue, out var hz) || !JsonRead.TryInt32(i, "input_bytes", int.MinValue, int.MaxValue, out var bytes)
            || !JsonRead.TryInt32(i, "delay", int.MinValue, int.MaxValue, out var delay) || !JsonRead.TryInt32(i, "max_prediction", int.MinValue, int.MaxValue, out var prediction)
            || !JsonRead.TryInt32(i, "state_every", int.MinValue, int.MaxValue, out var every)) return null;
        if (!Base64Url.TryDecode(JsonRead.String(i, "neutral", 128), out var neutral)) return null;
        var input = new InputData(mode, hz, bytes, neutral, delay, prediction, every);
        return InputProblem(input) is null ? input : null;
    }

    static bool IsDecimalU64(string text, out ulong value)
    {
        value = 0;
        if (text.Length is 0 or > 20 || (text.Length > 1 && text[0] == '0')) return false;
        foreach (var c in text)
        {
            if (!char.IsAsciiDigit(c)) return false;
        }
        return ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>§10 <c>places</c>; entries that are not <c>{seat, place}</c> in range are skipped.</summary>
    public static IReadOnlyList<PlaceData> ReadPlaces(JsonElement m)
    {
        var places = new List<PlaceData>();
        if (!JsonRead.TryArray(m, "places", 64, out var array)) return places;
        foreach (var s in array.EnumerateArray())
        {
            if (JsonRead.TryInt32(s, "seat", 0, 63, out var seat) && JsonRead.TryInt32(s, "place", 1, 64, out var place)) places.Add(new PlaceData(seat, place));
        }
        return places;
    }

    /// <summary>§10: one place 1–64 per seat 0–63, no seat twice; returned sorted by seat, or null when invalid.</summary>
    public static IReadOnlyList<PlaceData>? SortedPlaces(IEnumerable<PlaceData> places)
    {
        var sorted = places.OrderBy(p => p.Seat).ToList();
        for (int i = 0; i < sorted.Count; i++)
        {
            if (sorted[i].Seat is < 0 or > 63 || sorted[i].Place is < 1 or > 64 || (i > 0 && sorted[i].Seat == sorted[i - 1].Seat)) return null;
        }
        return sorted;
    }

    public static DropData? ReadMatchDrop(JsonElement m)
    {
        var match = JsonRead.String(m, "match", 64);
        if (match is null || !JsonRead.TryInt32(m, "peer", 0, 63, out var peer) || !JsonRead.TryUInt32(m, "from_tick", out var from)
            || !JsonRead.TryUInt32(m, "first_tick", out var first) || !Base64Url.TryDecode(JsonRead.String(m, "inputs", 1 << 16), out var inputs)) return null;
        return new DropData(match, (byte)peer, from, first, inputs);
    }

    public static TicketData? ReadRelayTicket(JsonElement m)
    {
        var match = JsonRead.String(m, "match", 64);
        var udp = JsonRead.String(m, "udp", 300);
        if (match is null || udp is null || !Base64Url.TryDecode(JsonRead.String(m, "token", 64), out var token) || token.Length != 16) return null;
        if (!JsonRead.TryUInt32(m, "expires_s", out var expires)) return null;
        return new TicketData(match, udp, token, expires);
    }

    public static TurnData? ReadTurnCredentials(JsonElement m)
    {
        var urls = JsonRead.Strings(m, "urls", 16, 512);
        var username = JsonRead.String(m, "username", 256);
        var credential = JsonRead.String(m, "credential", 256);
        if (urls is null || username is null || credential is null || !JsonRead.TryInt32(m, "ttl_s", 1, 600, out var ttl)) return null;
        return new TurnData(urls, username, credential, ttl);
    }
}

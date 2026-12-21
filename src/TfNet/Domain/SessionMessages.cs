using System.Buffers;
using System.Globalization;
using System.Text.Json;
using TfNet.Session;

namespace TfNet.Domain;

/// <summary>Writers for client messages and total readers for server messages (protocol.md §4–§10).</summary>
internal static class SessionMessages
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
    };

    public static SessionErrorCode CodeOf(string? code) => code is not null && Codes.TryGetValue(code, out var c) ? c : SessionErrorCode.Unknown;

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

    public static void WritePlayers(Utf8JsonWriter w, IReadOnlyList<LocalPlayer> players)
    {
        w.WriteStartArray("players");
        foreach (var p in players)
        {
            w.WriteStartObject();
            w.WriteNumber("local", p.Local);
            if (p.PlayerId is not null) w.WriteString("player_id", p.PlayerId);
            if (p.Name is not null) w.WriteString("name", p.Name);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    public static string? TypeOf(JsonElement message) => JsonRead.String(message, "type", 64);

    public static uint? ReOf(JsonElement message) => JsonRead.TryUInt32(message, "re", out var re) ? re : null;

    public static LobbyState? ReadLobbyState(JsonElement m)
    {
        var lobby = JsonRead.String(m, "lobby", 64);
        var host = JsonRead.String(m, "host", 16);
        var visibility = JsonRead.String(m, "visibility", 16);
        var rulesHash = JsonRead.String(m, "rules_hash", 64);
        if (lobby is null || host is null || visibility is null || rulesHash is null) return null;
        if (!JsonRead.TryUInt32(m, "revision", out var revision) || !JsonRead.TryGet(m, "rules", out var rules)) return null;
        var seats = ReadSeats(m);
        if (seats is null) return null;
        var code = JsonRead.String(m, "code", 64);
        var spectators = JsonRead.TryInt32(m, "spectators", 0, int.MaxValue, out var s) ? s : 0;
        return new LobbyState(lobby, revision, host, visibility, code, rules.Clone(), rulesHash, seats, spectators);
    }

    public static IReadOnlyList<LobbySeat>? ReadSeats(JsonElement m)
    {
        if (!JsonRead.TryArray(m, "seats", 64, out var array)) return null;
        var seats = new List<LobbySeat>();
        foreach (var seat in array.EnumerateArray())
        {
            if (!JsonRead.TryInt32(seat, "seat", 0, 63, out var number)) return null;
            var kind = JsonRead.String(seat, "kind", 16) switch
            {
                "human" => SeatKind.Human,
                "bot" => SeatKind.Bot,
                "empty" => SeatKind.Empty,
                _ => (SeatKind?)null,
            };
            if (kind is null) return null;
            int? local = JsonRead.TryInt32(seat, "local", 0, 15, out var l) ? l : null;
            JsonElement? choice = JsonRead.TryGet(seat, "choice", out var c) ? c.Clone() : null;
            var ready = JsonRead.TryBool(seat, "ready", out var r) && r;
            seats.Add(new LobbySeat(number, kind.Value, JsonRead.String(seat, "device", 16), JsonRead.String(seat, "player_id", 32),
                JsonRead.String(seat, "name", 64), local, JsonRead.String(seat, "bot", 64), choice, ready));
        }
        return seats;
    }

    public static IReadOnlyList<LobbySummary>? ReadLobbyList(JsonElement m)
    {
        if (!JsonRead.TryArray(m, "lobbies", 1000, out var array)) return null;
        var list = new List<LobbySummary>();
        foreach (var item in array.EnumerateArray())
        {
            var lobby = JsonRead.String(item, "lobby", 64);
            if (lobby is null) continue; // a bad entry costs only itself
            JsonElement rules = JsonRead.TryGet(item, "rules", out var r) ? r.Clone() : default;
            list.Add(new LobbySummary(lobby, JsonRead.String(item, "name", 64), rules,
                JsonRead.TryInt32(item, "seats_used", 0, 64, out var used) ? used : 0,
                JsonRead.TryInt32(item, "seats", 0, 64, out var seats) ? seats : 0,
                JsonRead.TryInt32(item, "spectators", 0, int.MaxValue, out var spec) ? spec : 0));
        }
        return list;
    }

    /// <summary>Reads <c>match.prepare</c> and computes the agreement; <c>Agreement</c> is null when the message is inconsistent.</summary>
    public static MatchPrepare? ReadMatchPrepare(JsonElement m, string build, string? ownDevice)
    {
        var match = JsonRead.String(m, "match", 64);
        var seedText = JsonRead.String(m, "seed", 20);
        var rulesHash = JsonRead.String(m, "rules_hash", 64);
        if (match is null || seedText is null || rulesHash is null) return null;
        if (!IsDecimalU64(seedText, out var seed)) return null;
        if (!JsonRead.TryGet(m, "rules", out var rules) || !JsonRead.TryGet(m, "seats", out var seatsElement) || !JsonRead.TryObject(m, "input", out var inputElement)) return null;
        var seats = ReadSeats(m);
        if (seats is null) return null;
        var input = ReadInput(inputElement);
        if (input is null) return null;
        if (!JsonRead.TryArray(m, "peers", 255, out var peersArray)) return null;
        var peers = new List<MatchPeer>();
        foreach (var p in peersArray.EnumerateArray())
        {
            if (!JsonRead.TryInt32(p, "peer", 0, 255, out var number)) return null;
            var device = JsonRead.String(p, "device", 16);
            if (device is null || !JsonRead.TryArray(p, "seats", 64, out var seatList)) return null;
            var owned = new List<int>();
            foreach (var s in seatList.EnumerateArray())
            {
                if (s.ValueKind != JsonValueKind.Number || !s.TryGetInt32(out var seat) || seat is < 0 or > 63) return null;
                owned.Add(seat);
            }
            peers.Add(new MatchPeer((byte)number, device, owned));
        }
        var relay = JsonRead.TryObject(m, "link", out var link) && JsonRead.TryBool(link, "relay", out var rl) && rl;
        var direct = JsonRead.TryObject(m, "link", out link) && JsonRead.TryBool(link, "direct", out var dl) && dl;

        // The rules must hash to rules_hash, or devices could agree while playing other rules.
        string? agreement = null;
        if (MatchHashing.TryRulesHash(rules, out var hash) && Base64Url.Encode(hash) == rulesHash
            && MatchHashing.TryAgreement(build, inputElement, match, rulesHash, seatsElement, seedText, out var agreed))
        {
            agreement = Base64Url.Encode(agreed);
        }
        byte? localPeer = ownDevice is null ? null : peers.FirstOrDefault(p => p.Device == ownDevice)?.Peer;
        return new MatchPrepare(match, seed, rules.Clone(), rulesHash, seats, peers, input, relay, direct, agreement, localPeer);
    }

    static MatchInput? ReadInput(JsonElement i)
    {
        var mode = JsonRead.String(i, "mode", 16);
        if (mode is not ("rollback" or "lockstep")) return null;
        if (!JsonRead.TryInt32(i, "tick_hz", 1, 1000, out var hz) || !JsonRead.TryInt32(i, "input_bytes", 1, 64, out var bytes)
            || !JsonRead.TryInt32(i, "delay", 0, 30, out var delay) || !JsonRead.TryInt32(i, "max_prediction", 0, 32, out var prediction)
            || !JsonRead.TryInt32(i, "state_every", 1, int.MaxValue, out var every)) return null;
        if (mode == "lockstep" && prediction != 0) return null;
        return new MatchInput(mode, hz, bytes, delay, prediction, every);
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

    public static IReadOnlyList<SeatScore> ReadScores(JsonElement m)
    {
        var scores = new List<SeatScore>();
        if (!JsonRead.TryArray(m, "scores", 64, out var array)) return scores;
        foreach (var s in array.EnumerateArray())
        {
            if (JsonRead.TryInt32(s, "seat", 0, 63, out var seat) && JsonRead.TryInt64(s, "score", out var score)) scores.Add(new SeatScore(seat, score));
        }
        return scores;
    }

    public static RelayTicket? ReadRelayTicket(JsonElement m)
    {
        var match = JsonRead.String(m, "match", 64);
        var udp = JsonRead.String(m, "udp", 300);
        if (match is null || udp is null || !Base64Url.TryDecode(JsonRead.String(m, "token", 64), out var token) || token.Length != 16) return null;
        if (!JsonRead.TryUInt32(m, "expires_s", out var expires)) return null;
        return new RelayTicket(match, udp, token, expires);
    }

    public static TurnCredentials? ReadTurnCredentials(JsonElement m)
    {
        var urls = JsonRead.Strings(m, "urls", 16, 512);
        var username = JsonRead.String(m, "username", 256);
        var credential = JsonRead.String(m, "credential", 256);
        if (urls is null || username is null || credential is null || !JsonRead.TryInt32(m, "ttl_s", 0, 600, out var ttl)) return null;
        return new TurnCredentials(urls, username, credential, ttl);
    }
}

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace TfNet.Tests;

/// <summary>
/// A small TF.Net 1 server written from the spec for the tests: WebSocket sessions (hello with a server
/// proof, identify, lobbies, queue, match start with agreement or reject, relay tickets, results, silent
/// reports) over real TLS, and a UDP relay (§8.2) on loopback. It checks identify signatures and
/// agreements, and signs its proof, independently of the library.
/// </summary>
public sealed class LocalTfNetServer : IAsyncDisposable
{
    /// <summary>The features this server has on (§4.1); <c>welcome.features</c> is their intersection with <c>hello.features</c>.</summary>
    public static readonly string[] On = ["lobbies", "queues", "relay", "direct"];

    readonly System.Security.Cryptography.X509Certificates.X509Certificate2 certificate;
    readonly WebApplication app;
    readonly UdpClient relay;
    readonly CancellationTokenSource stop = new();
    readonly Task relayLoop;
    readonly ConcurrentDictionary<string, Conn> sessions = new();
    readonly ConcurrentDictionary<string, IPEndPoint> relayBindings = new();
    readonly ConcurrentDictionary<string, (string Match, int Peer)> relayTokens = new();
    readonly object gate = new();
    readonly List<Lobby> lobbies = [];
    readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public string ServerId { get; }
    public byte[] PublicKey { get; }
    /// <summary>Messages every session received, in order (type only).</summary>
    public ConcurrentQueue<string> Received { get; } = new();
    /// <summary>Whether to answer HELLO on the relay.</summary>
    public bool RelayAnswersHello { get; set; } = true;
    /// <summary>When set, match.prepare carries rules that do not hash to rules_hash.</summary>
    public bool CorruptPrepareRules { get; set; }
    /// <summary>When set, match.prepare lists the first peer's seats under the wrong device.</summary>
    public bool CorruptPreparePeers { get; set; }
    /// <summary>When set, welcome.proof signs another nonce.</summary>
    public bool CorruptProof { get; set; }
    /// <summary>When set, the server accepts the WebSocket but never answers hello.</summary>
    public bool SilentHello { get; set; }
    /// <summary>Client messages of these types, in order (full JSON).</summary>
    public ConcurrentQueue<JsonObject> Messages { get; } = new();
    /// <summary>When set, the next frame the server sends is this text instead of a protocol message.</summary>
    public ConcurrentQueue<string> Injected { get; } = new();
    public ConcurrentQueue<JsonObject> Results { get; } = new();
    public ConcurrentQueue<JsonObject> Desyncs { get; } = new();

    sealed class Conn(WebSocket socket)
    {
        public WebSocket Socket { get; } = socket;
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public string Device { get; set; } = "";
        public string? PlayerId { get; set; }
        public byte[] Challenge { get; } = RandomNumberGenerator.GetBytes(32);
        public JsonObject? Game { get; set; }
        public HashSet<string> Features { get; } = [];
        public Lobby? Lobby { get; set; }
    }

    sealed class Lobby
    {
        public string Id { get; } = B64.Encode(RandomNumberGenerator.GetBytes(16));
        public uint Revision { get; set; } = 1;
        public string Host { get; set; } = "";
        public string Visibility { get; set; } = "public";
        public string? Code { get; set; }
        public JsonObject Game { get; set; } = new();
        public JsonNode Rules { get; set; } = new JsonObject();
        public JsonObject Input { get; set; } = new();
        public List<JsonObject> Seats { get; } = [];
        public List<Conn> Members { get; } = [];
        public int Devices { get; set; }
        public string? Match { get; set; }
        public Dictionary<string, string> Ready { get; } = [];
        public JsonObject? Prepare { get; set; }
    }

    LocalTfNetServer(System.Security.Cryptography.X509Certificates.X509Certificate2 certificate, WebApplication app, UdpClient relay)
    {
        this.certificate = certificate;
        this.app = app;
        this.relay = relay;
        var p = key.ExportParameters(false);
        PublicKey = [4, .. p.Q.X!, .. p.Q.Y!];
        ServerId = Convert.ToHexStringLower(SHA256.HashData(PublicKey)[..16]);
        relayLoop = Task.Run(RelayLoopAsync);
    }

    public Uri WebSocketUrl { get; private set; } = null!;
    public int RelayPort => ((IPEndPoint)relay.Client.LocalEndPoint!).Port;
    public System.Net.Security.RemoteCertificateValidationCallback Trust => LocalHttpsServer.TrustOnly(certificate);

    public static async Task<LocalTfNetServer> StartAsync()
    {
        var cert = LocalHttpsServer.CreateCertificate();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(cert)));
        var app = builder.Build();
        app.UseWebSockets();
        LocalTfNetServer? server = null;
        app.Map("/tfnet/1", (Func<HttpContext, Task>)(async context =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = 400;
                return;
            }
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await server!.RunSessionAsync(socket);
        }));
        await app.StartAsync();
        var relay = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        server = new LocalTfNetServer(cert, app, relay);
        server.WebSocketUrl = new Uri($"wss://127.0.0.1:{new Uri(app.Urls.First()).Port}/tfnet/1");
        return server;
    }

    async Task RunSessionAsync(WebSocket socket)
    {
        var conn = new Conn(socket);
        var buffer = new byte[70000];
        try
        {
            // §4.1: hello first.
            var hello = await ReadAsync(conn, buffer);
            if (hello is null) return;
            Received.Enqueue(hello["type"]?.GetValue<string>() ?? "");
            Messages.Enqueue(hello);
            if (SilentHello)
            {
                while (await ReadAsync(conn, buffer) is not null) { }
                return;
            }
            uint? helloId = hello["id"] is JsonValue hv && hv.TryGetValue<uint>(out var hid) ? hid : null;
            if (hello["type"]?.GetValue<string>() != "hello" || hello["nonce"] is not JsonValue nonceValue)
            {
                await Error(conn, helloId, "bad_message");
                return;
            }
            var nonce = B64.Decode(nonceValue.GetValue<string>());
            var versions = hello["tfnet"]?.AsArray().Select(v => v!.GetValue<int>()).ToList() ?? [];
            if (!versions.Contains(1))
            {
                await Error(conn, helloId, "version_unsupported");
                return;
            }
            if (hello["game"]?["id"]?.GetValue<string>() != "example-game")
            {
                await Error(conn, helloId, "game_unsupported");
                return;
            }
            conn.Game = (JsonObject)hello["game"]!.DeepClone();
            foreach (var f in hello["features"]?.AsArray().Select(f => f!.GetValue<string>()) ?? On) conn.Features.Add(f);
            var session = B64.Encode(RandomNumberGenerator.GetBytes(32));
            sessions[session] = conn;
            // proof = ECDSA over "tfnet1/server" ‖ nonce ‖ SHA-256(ws URL), signed with the BCL directly.
            byte[] signed = [.. "tfnet1/server"u8.ToArray(), .. CorruptProof ? new byte[32] : nonce, .. SHA256.HashData(Encoding.UTF8.GetBytes(WebSocketUrl.OriginalString))];
            var proof = key.SignData(signed, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            await SendAsync(conn, new JsonObject
            {
                ["type"] = "welcome", ["re"] = helloId, ["tfnet"] = 1, ["session"] = session, ["challenge"] = B64.Encode(conn.Challenge),
                ["heartbeat_s"] = 5, ["resume_s"] = 30, ["features"] = new JsonArray(On.Where(conn.Features.Contains).Select(f => (JsonNode)f).ToArray()),
                ["key"] = B64.Encode(PublicKey), ["proof"] = B64.Encode(proof),
            });
            while (true)
            {
                var m = await ReadAsync(conn, buffer);
                if (m is null) return;
                await HandleAsync(conn, m);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException)
        {
        }
        finally
        {
            Leave(conn);
        }
    }

    async Task HandleAsync(Conn conn, JsonObject m)
    {
        var type = m["type"]?.GetValue<string>() ?? "";
        Received.Enqueue(type);
        Messages.Enqueue(m);
        uint? id = m["id"] is JsonValue v && v.TryGetValue<uint>(out var i) ? i : null;
        string? refusal = null;
        while (Injected.TryDequeue(out var raw)) await SendRawAsync(conn, raw);
        Lobby? lobby;
        switch (type)
        {
            case "identify":
                var keyBytes = B64.Decode(m["key"]!.GetValue<string>());
                var signature = B64.Decode(m["signature"]!.GetValue<string>());
                if (!VerifyIdentify(keyBytes, Convert.FromHexString(ServerId), conn.Challenge, signature))
                {
                    await Error(conn, id, "bad_signature");
                    return;
                }
                conn.PlayerId = Convert.ToHexStringLower(SHA256.HashData(keyBytes)[..16]);
                await SendAsync(conn, new JsonObject { ["type"] = "identified", ["re"] = id, ["player_id"] = conn.PlayerId });
                return;
            case "lobby.create":
                if (!IsGoodInput(m["input"]))
                {
                    await Error(conn, id, "bad_input");
                    return;
                }
                Lobby created;
                lock (gate)
                {
                    created = new Lobby
                    {
                        Visibility = m["visibility"]!.GetValue<string>(), Rules = m["rules"]!.DeepClone(), Input = (JsonObject)m["input"]!.DeepClone(), Game = (JsonObject)conn.Game!.DeepClone(),
                    };
                    if (created.Visibility == "private") created.Code = "K7QX2P";
                    var seatCount = m["seats"]!.GetValue<int>();
                    for (int s = 0; s < seatCount; s++) created.Seats.Add(new JsonObject { ["seat"] = s, ["kind"] = "empty" });
                    refusal = Seat(conn, created, m["players"]!.AsArray());
                    if (refusal is null)
                    {
                        created.Host = conn.Device;
                        lobbies.Add(created);
                    }
                }
                if (refusal is not null) await Error(conn, id, refusal);
                else await Broadcast(created, id, conn);
                return;
            case "lobby.list":
                JsonArray list;
                lock (gate)
                {
                    list = new JsonArray(lobbies.Where(l => l.Visibility == "public").Select(l => (JsonNode)new JsonObject
                    {
                        ["lobby"] = l.Id, ["name"] = "L", ["rules"] = l.Rules.DeepClone(), ["seats_used"] = l.Seats.Count(s => s["kind"]!.GetValue<string>() != "empty"),
                        ["seats"] = l.Seats.Count, ["spectators"] = 0,
                    }).ToArray());
                }
                list.Add(new JsonObject { ["lobby"] = null, ["junk"] = true });
                await SendAsync(conn, new JsonObject { ["type"] = "lobby.list.result", ["re"] = id, ["lobbies"] = list });
                return;
            case "lobby.join":
                Lobby? target;
                lock (gate)
                {
                    target = lobbies.FirstOrDefault(l => l.Id == m["lobby"]?.GetValue<string>());
                    var players = m["players"]!.AsArray();
                    if (target is null) refusal = "not_found";
                    else if (target.Code is not null && m["code"]?.GetValue<string>() != target.Code) refusal = "wrong_code";
                    else if (target.Seats.Count(s => s["kind"]!.GetValue<string>() == "empty") < players.Count) refusal = "lobby_full";
                    else refusal = Seat(conn, target, players);
                }
                if (refusal is not null) await Error(conn, id, refusal);
                else await Broadcast(target!, id, conn);
                return;
            case "lobby.update":
                lobby = conn.Lobby;
                if (lobby is null || lobby.Host != conn.Device)
                {
                    await Error(conn, id, "not_allowed");
                    return;
                }
                if (m["input"] is { } newInput && !IsGoodInput(newInput))
                {
                    await Error(conn, id, "bad_input");
                    return;
                }
                lock (gate)
                {
                    if (m["revision"]!.GetValue<uint>() != lobby.Revision) refusal = "stale_revision";
                    else
                    {
                        var reset = false;
                        if (m["rules"] is { } rules) { lobby.Rules = rules.DeepClone(); reset = true; }
                        if (m["input"] is { } input) { lobby.Input = (JsonObject)input.DeepClone(); reset = true; }
                        if (m["visibility"] is { } visibility) { lobby.Visibility = visibility.GetValue<string>(); lobby.Code = lobby.Visibility == "private" ? lobby.Code ?? "K7QX2P" : null; }
                        if (m["new_code"] is not null && lobby.Code is not null) lobby.Code = "M8RY3Q";
                        if (reset) foreach (var s in lobby.Seats) if (s["ready"] is not null) s["ready"] = false;
                        lobby.Revision++;
                    }
                }
                if (refusal is not null) await Error(conn, id, refusal);
                else await OkThenBroadcast(lobby, id, conn);
                return;
            case "seat.update":
                lobby = conn.Lobby;
                var seatNumber = m["seat"]!.GetValue<int>();
                var seat = lobby?.Seats.FirstOrDefault(s => s["seat"]!.GetValue<int>() == seatNumber);
                if (lobby is null || seat is null || seat["device"]?.GetValue<string>() != conn.Device || (m["name"] is not null && seat["player_id"] is not null))
                {
                    await Error(conn, id, "not_allowed");
                    return;
                }
                lock (gate)
                {
                    if (m["ready"] is { } ready) seat["ready"] = ready.GetValue<bool>();
                    if (m["choice"] is { } choice) seat["choice"] = choice.DeepClone();
                    if (m["name"] is { } name) seat["name"] = name.GetValue<string>();
                    lobby.Revision++;
                }
                await OkThenBroadcast(lobby, id, conn);
                return;
            case "seat.bot" or "seat.clear" or "seat.kick":
                lobby = conn.Lobby;
                var botSeat = lobby?.Seats.FirstOrDefault(s => s["seat"]!.GetValue<int>() == m["seat"]!.GetValue<int>());
                if (lobby is null || lobby.Host != conn.Device || botSeat is null)
                {
                    await Error(conn, id, "not_allowed");
                    return;
                }
                Conn? kicked = null;
                lock (gate)
                {
                    var kind = botSeat["kind"]!.GetValue<string>();
                    if (type == "seat.bot" && kind == "empty")
                    {
                        var where = m["where"]!.GetValue<string>();
                        botSeat["kind"] = "bot";
                        botSeat["device"] = where == "server" ? "server" : conn.Device;
                        botSeat["bot"] = m["bot"]!.GetValue<string>();
                        botSeat["name"] = "BOT";
                        botSeat["ready"] = where == "server";
                    }
                    else if (type == "seat.clear" && kind == "bot") Empty(lobby, botSeat);
                    else if (type == "seat.kick" && kind == "human" && botSeat["device"]!.GetValue<string>() != conn.Device)
                        kicked = lobby.Members.FirstOrDefault(c => c.Device == botSeat["device"]!.GetValue<string>());
                    else refusal = "not_allowed";
                    if (refusal is null) lobby.Revision++;
                }
                if (refusal is not null)
                {
                    await Error(conn, id, refusal);
                    return;
                }
                if (kicked is not null)
                {
                    Leave(kicked);
                    await SendAsync(kicked, new JsonObject { ["type"] = "lobby.left", ["lobby"] = lobby.Id, ["reason"] = "kicked" });
                }
                await OkThenBroadcast(lobby, id, conn);
                return;
            case "queue.join":
                if (m["rules"] is not JsonObject)
                {
                    await Error(conn, id, "bad_rules");
                    return;
                }
                await SendAsync(conn, new JsonObject { ["type"] = "queue.status", ["re"] = id, ["queue"] = m["queue"]!.GetValue<string>(), ["waiting_s"] = 0, ["estimate_s"] = 30 });
                // §6: the status repeats while waiting (here at once, not after 10 s).
                await SendAsync(conn, new JsonObject { ["type"] = "queue.status", ["queue"] = m["queue"]!.GetValue<string>(), ["waiting_s"] = 10, ["estimate_s"] = 20 });
                return;
            case "queue.leave":
                await SendAsync(conn, new JsonObject { ["type"] = "ok", ["re"] = id });
                return;
            case "match.start":
                lobby = conn.Lobby;
                if (lobby is null || lobby.Host != conn.Device)
                {
                    await Error(conn, id, "not_allowed");
                    return;
                }
                if (m["revision"]!.GetValue<uint>() != lobby.Revision)
                {
                    await Error(conn, id, "stale_revision");
                    return;
                }
                await PrepareAsync(lobby, id, conn);
                return;
            case "match.ready":
                lobby = conn.Lobby;
                if (lobby?.Match != m["match"]?.GetValue<string>() || lobby is null) return;
                bool done;
                lock (gate)
                {
                    lobby.Ready[conn.Device] = m["agreement"]!.GetValue<string>();
                    done = lobby.Ready.Count == lobby.Members.Count;
                }
                if (!done) return;
                // Every agreement must equal the one the server computes from the match.prepare it sent.
                var expected = ExpectedAgreement(lobby.Prepare!);
                var ok = lobby.Members.All(c => lobby.Ready[c.Device] == expected);
                foreach (var member in lobby.Members.ToList())
                {
                    await SendAsync(member, ok
                        ? new JsonObject { ["type"] = "match.go", ["match"] = lobby.Match, ["report_token"] = B64.Encode(new byte[24]) }
                        : new JsonObject { ["type"] = "match.abort", ["match"] = lobby.Match, ["reason"] = "agreement" });
                }
                return;
            case "match.reject":
                lobby = conn.Lobby;
                if (lobby?.Match is null || lobby.Match != m["match"]?.GetValue<string>()) return;
                foreach (var member in lobby.Members.ToList())
                    await SendAsync(member, new JsonObject { ["type"] = "match.abort", ["match"] = lobby.Match, ["reason"] = "reject" });
                return;
            case "signal":
                lobby = conn.Lobby;
                var to = m["to"]!.GetValue<int>();
                var peers = lobby?.Prepare?["peers"]?.AsArray();
                var targetDevice = peers?.FirstOrDefault(p => p!["peer"]!.GetValue<int>() == to)?["device"]?.GetValue<string>();
                var fromPeer = peers?.FirstOrDefault(p => p!["device"]!.GetValue<string>() == conn.Device)?["peer"]?.GetValue<int>();
                var targetConn = lobby?.Members.FirstOrDefault(c => c.Device == targetDevice);
                if (targetConn is null || fromPeer is null || targetConn == conn)
                {
                    await Error(conn, id, "not_allowed");
                    return;
                }
                await SendAsync(targetConn, new JsonObject { ["type"] = "signal", ["match"] = lobby!.Match, ["from"] = fromPeer, ["data"] = m["data"]!.DeepClone() });
                return;
            case "relay.open":
                lobby = conn.Lobby;
                var peerOf = lobby?.Prepare?["peers"]?.AsArray().FirstOrDefault(p => p!["device"]!.GetValue<string>() == conn.Device)?["peer"]?.GetValue<int>();
                if (lobby?.Match is null || lobby.Match != m["match"]?.GetValue<string>() || peerOf is null)
                {
                    await Error(conn, id, "not_found");
                    return;
                }
                var token = RandomNumberGenerator.GetBytes(16);
                relayTokens[Convert.ToHexString(token)] = (lobby.Match, peerOf.Value);
                await SendAsync(conn, new JsonObject { ["type"] = "relay.ticket", ["re"] = id, ["match"] = lobby.Match, ["udp"] = $"127.0.0.1:{RelayPort}", ["token"] = B64.Encode(token), ["expires_s"] = 3600 });
                return;
            case "turn.request":
                await Error(conn, id, "feature_off");
                return;
            case "match.result":
                Results.Enqueue(m);
                return;
            case "match.desync":
                Desyncs.Enqueue(m);
                return;
            case "match.peer_silent":
            case "profile.get": // never answered: lets tests see a request time out
                return;
            case "lobby.leave":
                var leaving = conn.Lobby;
                Leave(conn);
                await SendAsync(conn, new JsonObject { ["type"] = "ok", ["re"] = id });
                if (leaving is not null) await SendAsync(conn, new JsonObject { ["type"] = "lobby.left", ["lobby"] = leaving.Id, ["reason"] = "left" });
                return;
            default:
                await Error(conn, id, "unknown_type");
                return;
        }
    }

    /// <summary>§9.1 size bound and §7 ranges, checked here without the library.</summary>
    static bool IsGoodInput(JsonNode? input)
    {
        if (input is not JsonObject o || o["input_bytes"] is not JsonValue bytes || o["neutral"] is not JsonValue neutral) return false;
        var n = bytes.GetValue<int>();
        return n is >= 1 and <= 64 && B64.Decode(neutral.GetValue<string>()).Length == n;
    }

    /// <summary>§4.2, checked with the BCL directly (not through the library under test).</summary>
    static bool VerifyIdentify(byte[] key, byte[] serverId, byte[] challenge, byte[] signature)
    {
        if (key.Length != 65 || key[0] != 4 || signature.Length != 64) return false;
        try
        {
            using var ecdsa = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = key[1..33], Y = key[33..] } });
            byte[] signed = [.. "tfnet1/identify"u8.ToArray(), .. serverId, .. challenge];
            return ecdsa.VerifyData(signed, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    static string ExpectedAgreement(JsonObject prepare)
    {
        var doc = new JsonObject { ["tfnet"] = 1 };
        foreach (var name in new[] { "game", "input", "match", "peers", "rules_hash", "seats", "seed" }) doc[name] = prepare[name]!.DeepClone();
        return B64.Encode(SHA256.HashData([.. "tfnet1/match\n"u8.ToArray(), .. Encoding.UTF8.GetBytes(Jcs(doc))]));
    }

    /// <summary>An independent RFC 8785 encoder for the subset the tests use (integers, strings, booleans, null).</summary>
    public static string Jcs(JsonNode? node) => node switch
    {
        null => "null",
        JsonObject o => "{" + string.Join(",", o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => JsonSerializer.Serialize(p.Key) + ":" + Jcs(p.Value))) + "}",
        JsonArray a => "[" + string.Join(",", a.Select(Jcs)) + "]",
        JsonValue v when v.GetValueKind() == JsonValueKind.String => JsonSerializer.Serialize(v.GetValue<string>(), new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }),
        JsonValue v => v.ToJsonString(),
        _ => throw new NotSupportedException(),
    };

    async Task PrepareAsync(Lobby lobby, uint? id, Conn starter)
    {
        JsonObject prepare;
        List<(Conn Member, int? Peer)> audience;
        lock (gate)
        {
            lobby.Match = B64.Encode(RandomNumberGenerator.GetBytes(16));
            lobby.Ready.Clear();
            var peers = new JsonArray();
            audience = [];
            foreach (var member in lobby.Members.OrderBy(c => c.Device, StringComparer.Ordinal))
            {
                var seats = lobby.Seats.Where(s => s["device"]?.GetValue<string>() == member.Device).Select(s => s["seat"]!.GetValue<int>()).ToList();
                if (seats.Count == 0)
                {
                    audience.Add((member, null));
                    continue;
                }
                audience.Add((member, peers.Count));
                peers.Add(new JsonObject { ["peer"] = peers.Count, ["device"] = member.Device, ["seats"] = new JsonArray(seats.Select(x => (JsonNode)JsonValue.Create(x)).ToArray()) });
            }
            if (CorruptPreparePeers) peers[0]!["device"] = "d99";
            var rulesHash = B64.Encode(SHA256.HashData(Encoding.UTF8.GetBytes(Jcs(lobby.Rules))));
            var direct = lobby.Members.All(c => c.Features.Contains("direct"));
            prepare = new JsonObject
            {
                ["type"] = "match.prepare", ["match"] = lobby.Match, ["seed"] = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8)).ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["game"] = lobby.Game.DeepClone(),
                ["rules"] = CorruptPrepareRules ? new JsonObject { ["other"] = true } : lobby.Rules.DeepClone(), ["rules_hash"] = rulesHash,
                ["seats"] = new JsonArray(lobby.Seats.Select(s => (JsonNode)s.DeepClone()).ToArray()), ["peers"] = peers,
                ["input"] = lobby.Input.DeepClone(), ["link"] = new JsonObject { ["relay"] = true, ["direct"] = direct },
            };
            lobby.Prepare = prepare;
        }
        foreach (var (member, peer) in audience)
        {
            var copy = (JsonObject)prepare.DeepClone();
            copy["self"] = peer;
            if (member == starter && id is not null) copy["re"] = id;
            await SendAsync(member, copy);
        }
    }

    /// <summary>Seats the players (§5.2); returns an error code or null.</summary>
    string? Seat(Conn conn, Lobby lobby, JsonArray players)
    {
        if (players.Count(p => p!["identified"]?.GetValue<bool>() == true) > 1) return "bad_message";
        if (players.Any(p => p!["identified"]?.GetValue<bool>() == true) && conn.PlayerId is null) return "not_allowed";
        if (conn.Device.Length == 0) conn.Device = "d" + ++lobby.Devices;
        foreach (var player in players)
        {
            var free = lobby.Seats.First(s => s["kind"]!.GetValue<string>() == "empty");
            var local = player!["local"]!.GetValue<int>();
            free["kind"] = "human";
            free["device"] = conn.Device;
            if (player["identified"]?.GetValue<bool>() == true) free["player_id"] = conn.PlayerId;
            free["name"] = player["name"]?.GetValue<string>() ?? "P" + local;
            free["local"] = local;
            free["ready"] = false;
        }
        if (!lobby.Members.Contains(conn)) lobby.Members.Add(conn);
        conn.Lobby = lobby;
        lobby.Revision++;
        return null;
    }

    static void Empty(Lobby lobby, JsonObject seat)
    {
        var number = seat["seat"]!.GetValue<int>();
        seat.Clear();
        seat["seat"] = number;
        seat["kind"] = "empty";
    }

    void Leave(Conn conn)
    {
        lock (gate)
        {
            if (conn.Lobby is not { } lobby) return;
            lobby.Members.Remove(conn);
            foreach (var seat in lobby.Seats.Where(s => s["device"]?.GetValue<string>() == conn.Device).ToList()) Empty(lobby, seat);
            conn.Lobby = null;
            conn.Device = "";
        }
    }

    async Task OkThenBroadcast(Lobby lobby, uint? id, Conn requester)
    {
        await SendAsync(requester, new JsonObject { ["type"] = "ok", ["re"] = id });
        await Broadcast(lobby, null, requester);
    }

    async Task Broadcast(Lobby lobby, uint? id, Conn requester)
    {
        JsonObject state;
        List<Conn> members;
        lock (gate)
        {
            state = new JsonObject
            {
                ["type"] = "lobby.state", ["lobby"] = lobby.Id, ["revision"] = lobby.Revision, ["host"] = lobby.Host, ["visibility"] = lobby.Visibility,
                ["code"] = lobby.Code, ["rules"] = lobby.Rules.DeepClone(), ["rules_hash"] = B64.Encode(SHA256.HashData(Encoding.UTF8.GetBytes(Jcs(lobby.Rules)))),
                ["input"] = lobby.Input.DeepClone(), ["seats"] = new JsonArray(lobby.Seats.Select(s => (JsonNode)s.DeepClone()).ToArray()), ["spectators"] = 0,
            };
            members = lobby.Members.ToList();
        }
        foreach (var member in members)
        {
            var copy = (JsonObject)state.DeepClone();
            copy["you"] = member.Device;
            if (member == requester && id is not null) copy["re"] = id;
            await SendAsync(member, copy);
        }
    }

    Task Error(Conn conn, uint? id, string code) =>
        SendAsync(conn, new JsonObject { ["type"] = "error", ["re"] = id, ["code"] = code, ["message"] = "free text " + Guid.NewGuid() });

    static async Task<JsonObject?> ReadAsync(Conn conn, byte[] buffer)
    {
        var total = 0;
        while (true)
        {
            var result = await conn.Socket.ReceiveAsync(buffer.AsMemory(total), CancellationToken.None);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            total += result.Count;
            if (result.EndOfMessage) break;
        }
        try
        {
            return JsonNode.Parse(buffer.AsSpan(0, total)) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    static Task SendAsync(Conn conn, JsonObject message) => SendRawAsync(conn, message.ToJsonString());

    static async Task SendRawAsync(Conn conn, string text)
    {
        await conn.SendLock.WaitAsync();
        try
        {
            await conn.Socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);
        }
        finally
        {
            conn.SendLock.Release();
        }
    }

    /// <summary>§8.2 relay: HELLO binds a token to its source; DATA is forwarded to the bound address of <c>to</c>.</summary>
    async Task RelayLoopAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await relay.ReceiveAsync(stop.Token); }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { return; }
            catch (SocketException) { continue; }
            var b = r.Buffer;
            if (b.Length < 20 || b.Length > 1200 || BinaryPrimitives.ReadUInt16BigEndian(b) != 0x544E || b[2] != 1) continue;
            var token = Convert.ToHexString(b, 4, 16);
            if (!relayTokens.TryGetValue(token, out var owner)) continue;
            if (relayBindings.TryGetValue(token, out var boundTo) && !boundTo.Equals(r.RemoteEndPoint)) continue;
            switch (b[3])
            {
                case 1:
                    relayBindings.TryAdd(token, r.RemoteEndPoint);
                    if (RelayAnswersHello) await relay.SendAsync(b.AsMemory(0, 20), r.RemoteEndPoint); // §8.2: our HELLO, unchanged
                    break;
                case 2 when b.Length >= 21:
                    var to = b[20];
                    var target = relayTokens.FirstOrDefault(t => t.Value.Match == owner.Match && t.Value.Peer == to).Key;
                    if (target is null || !relayBindings.TryGetValue(target, out var dest)) break;
                    byte[] forward = [0x54, 0x4E, 1, 2, (byte)owner.Peer, .. b.AsSpan(21)];
                    await relay.SendAsync(forward, dest);
                    break;
                case 3:
                    relayBindings.TryRemove(token, out _);
                    break;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        relay.Dispose();
        try { await relayLoop; } catch (OperationCanceledException) { }
        await app.StopAsync();
        await app.DisposeAsync();
        certificate.Dispose();
        key.Dispose();
    }
}

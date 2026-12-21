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
/// A small TF.Net 1 server written from the spec for the tests: WebSocket sessions (hello, identify,
/// lobbies, queue, match start with agreement, relay tickets, results) over real TLS, and a UDP relay
/// (§8.2) on loopback. It checks identify signatures and agreements independently of the library.
/// </summary>
public sealed class LocalTfNetServer : IAsyncDisposable
{
    public static readonly JsonObject Input = new() { ["mode"] = "rollback", ["tick_hz"] = 60, ["input_bytes"] = 2, ["delay"] = 2, ["max_prediction"] = 8, ["state_every"] = 60 };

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
    int deviceCounter;

    public string ServerId { get; }
    public string Build { get; set; } = "b7c1e0";
    /// <summary>Messages every session received, in order (type only).</summary>
    public ConcurrentQueue<string> Received { get; } = new();
    /// <summary>Whether to answer HELLO on the relay.</summary>
    public bool RelayAnswersHello { get; set; } = true;
    /// <summary>When set, match.prepare carries rules that do not hash to rules_hash.</summary>
    public bool CorruptPrepareRules { get; set; }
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
        public string? Build { get; set; }
        public Lobby? Lobby { get; set; }
    }

    sealed class Lobby
    {
        public string Id { get; } = B64.Encode(RandomNumberGenerator.GetBytes(16));
        public uint Revision { get; set; } = 1;
        public string Host { get; set; } = "";
        public string Visibility { get; set; } = "public";
        public JsonNode Rules { get; set; } = new JsonObject();
        public List<JsonObject> Seats { get; } = [];
        public List<Conn> Members { get; } = [];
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
        ServerId = Convert.ToHexStringLower(SHA256.HashData([4, .. p.Q.X!, .. p.Q.Y!])[..16]);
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
            if (hello["type"]?.GetValue<string>() != "hello")
            {
                await SendAsync(conn, new JsonObject { ["type"] = "error", ["code"] = "bad_message" });
                return;
            }
            var versions = hello["tfnet"]?.AsArray().Select(v => v!.GetValue<int>()).ToList() ?? [];
            if (!versions.Contains(1))
            {
                await SendAsync(conn, new JsonObject { ["type"] = "error", ["code"] = "version_unsupported" });
                return;
            }
            if (hello["game"]?["id"]?.GetValue<string>() != "example-game")
            {
                await SendAsync(conn, new JsonObject { ["type"] = "error", ["code"] = "game_unsupported" });
                return;
            }
            conn.Build = hello["game"]?["build"]?.GetValue<string>();
            conn.Device = "d" + Interlocked.Increment(ref deviceCounter);
            var session = B64.Encode(RandomNumberGenerator.GetBytes(32));
            sessions[session] = conn;
            await SendAsync(conn, new JsonObject
            {
                ["type"] = "welcome", ["tfnet"] = 1, ["session"] = session, ["challenge"] = B64.Encode(conn.Challenge),
                ["heartbeat_s"] = 5, ["resume_s"] = 30, ["features"] = new JsonArray("lobbies", "relay"),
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
        uint? id = m["id"] is JsonValue v && v.TryGetValue<uint>(out var i) ? i : null;
        string? refusal = null;
        while (Injected.TryDequeue(out var raw)) await SendRawAsync(conn, raw);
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
                Lobby created;
                lock (gate)
                {
                    created = new Lobby { Host = conn.Device, Visibility = m["visibility"]!.GetValue<string>(), Rules = m["rules"]!.DeepClone() };
                    var seatCount = m["seats"]!.GetValue<int>();
                    for (int s = 0; s < seatCount; s++) created.Seats.Add(new JsonObject { ["seat"] = s, ["kind"] = "empty" });
                    lobbies.Add(created);
                    Seat(conn, created, m["players"]!.AsArray());
                }
                await Broadcast(created, id, conn);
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
                    else if (target.Seats.Count(s => s["kind"]!.GetValue<string>() == "empty") < players.Count) refusal = "lobby_full";
                    else Seat(conn, target, players);
                }
                if (refusal is not null) await Error(conn, id, refusal);
                else await Broadcast(target!, id, conn);
                return;
            case "lobby.update":
                var lobby = conn.Lobby;
                if (lobby is null || lobby.Host != conn.Device)
                {
                    await Error(conn, id, "not_allowed");
                    return;
                }
                lock (gate)
                {
                    if (m["revision"]!.GetValue<uint>() != lobby.Revision) refusal = "stale_revision";
                    else if (m["rules"] is { } rules)
                    {
                        lobby.Rules = rules.DeepClone();
                        foreach (var s in lobby.Seats) if (s["ready"] is not null) s["ready"] = false;
                        lobby.Revision++;
                    }
                }
                if (refusal is not null) await Error(conn, id, refusal);
                else await Broadcast(lobby, id, conn);
                return;
            case "seat.update":
                lobby = conn.Lobby;
                var seatNumber = m["seat"]!.GetValue<int>();
                var seat = lobby?.Seats.FirstOrDefault(s => s["seat"]!.GetValue<int>() == seatNumber);
                if (lobby is null || seat is null || seat["device"]?.GetValue<string>() != conn.Device)
                {
                    await Error(conn, id, "not_allowed");
                    return;
                }
                lock (gate)
                {
                    if (m["ready"] is { } ready) seat["ready"] = ready.GetValue<bool>();
                    if (m["choice"] is { } choice) seat["choice"] = choice.DeepClone();
                    lobby.Revision++;
                }
                await Broadcast(lobby, id, conn);
                return;
            case "queue.join":
                await SendAsync(conn, new JsonObject { ["type"] = "queue.status", ["re"] = id, ["queue"] = m["queue"]!.GetValue<string>(), ["waiting_s"] = 0, ["estimate_s"] = 30 });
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
                // Each device's agreement must equal what the server computes for that device's own build.
                var expected = lobby.Members.Select(c => ExpectedAgreement(lobby.Prepare!, c.Build ?? "")).ToList();
                var agreed = lobby.Members.Select(c => lobby.Ready[c.Device]).ToList();
                var ok = agreed.Distinct().Count() == 1 && agreed.SequenceEqual(expected);
                foreach (var member in lobby.Members.ToList())
                {
                    await SendAsync(member, ok
                        ? new JsonObject { ["type"] = "match.go", ["match"] = lobby.Match, ["report_token"] = B64.Encode(new byte[24]) }
                        : new JsonObject { ["type"] = "match.abort", ["match"] = lobby.Match, ["reason"] = "agreement" });
                }
                return;
            case "signal":
                lobby = conn.Lobby;
                var to = m["to"]!.GetValue<int>();
                var peers = lobby?.Prepare?["peers"]?.AsArray();
                var targetDevice = peers?.FirstOrDefault(p => p!["peer"]!.GetValue<int>() == to)?["device"]?.GetValue<string>();
                var fromPeer = peers?.FirstOrDefault(p => p!["device"]!.GetValue<string>() == conn.Device)?["peer"]?.GetValue<int>();
                var targetConn = lobby?.Members.FirstOrDefault(c => c.Device == targetDevice);
                if (targetConn is null || fromPeer is null)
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
            case "lobby.leave":
                Leave(conn);
                return;
            case "ping.unknown":
                return;
            default:
                await Error(conn, id, "unknown_type");
                return;
        }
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

    static string ExpectedAgreement(JsonObject prepare, string build)
    {
        var doc = new JsonObject
        {
            ["build"] = build, ["input"] = prepare["input"]!.DeepClone(), ["match"] = prepare["match"]!.DeepClone(),
            ["rules_hash"] = prepare["rules_hash"]!.DeepClone(), ["seats"] = prepare["seats"]!.DeepClone(), ["seed"] = prepare["seed"]!.DeepClone(),
        };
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
        lock (gate)
        {
            lobby.Match = B64.Encode(RandomNumberGenerator.GetBytes(16));
            lobby.Ready.Clear();
            var peers = new JsonArray();
            var peer = 0;
            foreach (var member in lobby.Members)
                peers.Add(new JsonObject { ["peer"] = peer++, ["device"] = member.Device, ["seats"] = new JsonArray(lobby.Seats.Where(s => s["device"]?.GetValue<string>() == member.Device).Select(s => (JsonNode)JsonValue.Create(s["seat"]!.GetValue<int>())).ToArray()) });
            var rulesHash = B64.Encode(SHA256.HashData(Encoding.UTF8.GetBytes(Jcs(lobby.Rules))));
            prepare = new JsonObject
            {
                ["type"] = "match.prepare", ["match"] = lobby.Match, ["seed"] = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8)).ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["rules"] = CorruptPrepareRules ? new JsonObject { ["other"] = true } : lobby.Rules.DeepClone(), ["rules_hash"] = rulesHash,
                ["seats"] = new JsonArray(lobby.Seats.Select(s => (JsonNode)s.DeepClone()).ToArray()), ["peers"] = peers,
                ["input"] = Input.DeepClone(), ["link"] = new JsonObject { ["relay"] = true, ["direct"] = false },
            };
            lobby.Prepare = prepare;
        }
        foreach (var member in lobby.Members.ToList())
        {
            var copy = (JsonObject)prepare.DeepClone();
            if (member == starter && id is not null) copy["re"] = id;
            await SendAsync(member, copy);
        }
    }

    void Seat(Conn conn, Lobby lobby, JsonArray players)
    {
        foreach (var player in players)
        {
            var free = lobby.Seats.First(s => s["kind"]!.GetValue<string>() == "empty");
            var local = player!["local"]!.GetValue<int>();
            free["kind"] = "human";
            free["device"] = conn.Device;
            if (player["player_id"] is { } pid && pid.GetValue<string>() == conn.PlayerId) free["player_id"] = conn.PlayerId;
            free["name"] = player["name"]?.GetValue<string>() ?? "P" + local;
            free["local"] = local;
            free["ready"] = false;
        }
        if (!lobby.Members.Contains(conn)) lobby.Members.Add(conn);
        conn.Lobby = lobby;
        lobby.Revision++;
    }

    void Leave(Conn conn)
    {
        lock (gate)
        {
            if (conn.Lobby is not { } lobby) return;
            lobby.Members.Remove(conn);
            foreach (var seat in lobby.Seats.Where(s => s["device"]?.GetValue<string>() == conn.Device).ToList())
            {
                seat.Clear();
                seat["seat"] = lobby.Seats.IndexOf(seat);
                seat["kind"] = "empty";
            }
            conn.Lobby = null;
        }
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
                ["code"] = null, ["rules"] = lobby.Rules.DeepClone(), ["rules_hash"] = B64.Encode(SHA256.HashData(Encoding.UTF8.GetBytes(Jcs(lobby.Rules)))),
                ["seats"] = new JsonArray(lobby.Seats.Select(s => (JsonNode)s.DeepClone()).ToArray()), ["spectators"] = 0,
            };
            members = lobby.Members.ToList();
        }
        foreach (var member in members)
        {
            var copy = (JsonObject)state.DeepClone();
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
                    if (RelayAnswersHello) await relay.SendAsync(new byte[] { 0x54, 0x4E, 1, 1 }, r.RemoteEndPoint);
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

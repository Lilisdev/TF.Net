using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using TfNet.Domain;
using TfNet.Session;
using TfNet.Peer;
using static TfNet.Application.LogExtensions;

namespace TfNet.Application;

/// <summary>Why a connection could not be opened.</summary>
internal enum ConnectFailure
{
    /// <summary>The TCP connection or the upgrade failed, or the server closed.</summary>
    Closed,
    /// <summary>Every address of the host is refused by the address policy.</summary>
    ForbiddenAddress,
    /// <summary>The TLS handshake failed.</summary>
    Tls,
}

/// <summary>Thrown by a channel adapter when it cannot connect, with the cause it found.</summary>
internal sealed class ChannelConnectException(ConnectFailure failure) : Exception("TF.Net connection failed: " + failure)
{
    public ConnectFailure Failure { get; } = failure;
}

/// <summary>Port: one message-oriented connection (a WebSocket of UTF-8 text frames).</summary>
internal interface IMessageChannel : IAsyncDisposable
{
    Task SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken);

    /// <summary>The next whole message, or null when the connection closed. Never throws for network faults.</summary>
    Task<byte[]?> ReceiveAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Use case: protocol.md §4–§10 over an <see cref="IMessageChannel"/>: hello/welcome, request ids, error
/// codes, server pushes as events, and the automatic <c>match.ready</c> on <c>match.prepare</c>.
/// </summary>
internal sealed class SessionCore : IAsyncDisposable
{
    /// <summary>A request waiting for its answer. With <see cref="AlsoType"/>, an <c>ok</c> answer is not final: the next message of that type is.</summary>
    sealed record Pending(TaskCompletionSource<JsonElement> Answer, string? AlsoType);

    /// <summary>The protocol version this library speaks (§14).</summary>
    public const int Version = 1;

    readonly IMessageChannel channel;
    readonly SessionSettings settings;
    readonly ITfNetLog log;
    readonly ConcurrentDictionary<uint, Pending> pending = new();
    readonly Channel<SessionEvent> events = Channel.CreateBounded<SessionEvent>(new BoundedChannelOptions(1024) { SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest });
    readonly SemaphoreSlim sendLock = new(1, 1);
    readonly CancellationTokenSource stop = new();
    Task? receiveLoop;
    int nextId;
    int closed;
    volatile string? ownDevice;
    volatile bool spectating;

    public SessionCore(IMessageChannel channel, SessionSettings settings, ITfNetLog log)
    {
        this.channel = channel;
        this.settings = settings;
        this.log = log;
    }

    public SessionWelcome? Welcome { get; private set; }
    public SessionSettings Settings => settings;
    public ChannelReader<SessionEvent> Events => events.Reader;
    public string? OwnDevice => ownDevice;

    public async Task<SessionWelcome> HelloAsync(CancellationToken cancellationToken)
    {
        using var activity = Telemetry.Source.StartActivity(TfNetDiagnostics.ConnectActivity);
        var id = unchecked((uint)Interlocked.Increment(ref nextId));
        var nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var hello = SessionMessages.Write("hello", id, w =>
        {
            w.WriteStartArray("tfnet");
            w.WriteNumberValue(Version);
            w.WriteEndArray();
            w.WriteStartObject("game");
            w.WriteString("id", settings.Game.Id);
            w.WriteString("version", settings.Game.Version);
            w.WriteString("build", settings.Game.Build);
            w.WriteEndObject();
            w.WriteStartArray("features");
            foreach (var f in settings.Features) w.WriteStringValue(f);
            w.WriteEndArray();
            w.WriteString("nonce", Base64Url.Encode(nonce));
            if (settings.Resume is null) w.WriteNull("resume");
            else w.WriteString("resume", settings.Resume);
        });
        await SendRawAsync(hello, "hello", cancellationToken).ConfigureAwait(false);
        var first = await channel.ReceiveAsync(cancellationToken).ConfigureAwait(false) ?? throw new TfNetSessionException(SessionErrorCode.ConnectionClosed);
        if (!JsonRead.TryParse(first, out var document)) throw new TfNetSessionException(SessionErrorCode.ConnectionClosed);
        using (document)
        {
            var m = document.RootElement;
            var type = SessionMessages.TypeOf(m);
            Count("in", type);
            if (type == "error") throw ErrorOf(m);
            if (type != "welcome" || !JsonRead.TryInt32(m, "tfnet", Version, Version, out _)) throw new TfNetSessionException(SessionErrorCode.ConnectionClosed);
            if (SessionMessages.ReOf(m) is { } re && re != id) throw new TfNetSessionException(SessionErrorCode.ConnectionClosed);
            if (!Base64Url.TryDecode(JsonRead.String(m, "challenge", 128), out var challenge) || challenge.Length != 32) throw new TfNetSessionException(SessionErrorCode.ConnectionClosed);
            var session = JsonRead.String(m, "session", 256);
            if (session is null) throw new TfNetSessionException(SessionErrorCode.ConnectionClosed);
            if (!Base64Url.TryDecode(JsonRead.String(m, "key", 128), out var key) || !P256.IsPublicKey(key)
                || !Base64Url.TryDecode(JsonRead.String(m, "proof", 128), out var proof) || proof.Length != P256.SignatureBytes)
                throw new TfNetSessionException(SessionErrorCode.ConnectionClosed);
            // §4.1: with a server_id from a card, the key must derive it and the proof must verify; otherwise the
            // server is unverified and its own key names it.
            var verified = false;
            if (settings.ExpectedServerId is { } expected)
            {
                if (!ServerProofRules.Verify(expected, key, nonce, settings.WebSocketUrl, proof)) throw new TfNetSessionException(SessionErrorCode.ServerNotVerified);
                verified = true;
            }
            Challenge = challenge;
            SessionSecret = session;
            Welcome = new SessionWelcome(verified ? settings.ExpectedServerId! : P256.IdOf(key), verified,
                JsonRead.TryInt32(m, "heartbeat_s", 1, 3600, out var hb) ? hb : 5,
                JsonRead.TryInt32(m, "resume_s", 0, 86400, out var rs) ? rs : 0,
                JsonRead.Strings(m, "features", 64, 64) ?? []);
        }
        receiveLoop = Task.Run(ReceiveLoopAsync, CancellationToken.None);
        log.Event(TfNetLogLevel.Information, "session.welcome", F("features", Welcome.Features.Count), F("verified", Welcome.ServerVerified));
        return Welcome;
    }

    public byte[] Challenge { get; private set; } = [];

    /// <summary>The <c>welcome.session</c> secret, for <c>hello{resume}</c>. Never logged.</summary>
    public string? SessionSecret { get; private set; }

    public async Task<string> IdentifyAsync(PlayerIdentity identity, string name, CancellationToken cancellationToken)
    {
        var signature = identity.SignIdentify(Welcome!.ServerId, Challenge);
        var answer = await RequestAsync("identify", w =>
        {
            w.WriteString("key", Base64Url.Encode(identity.PublicKey.Span));
            w.WriteString("name", name);
            w.WriteString("signature", Base64Url.Encode(signature));
        }, "identified", cancellationToken).ConfigureAwait(false);
        var playerId = JsonRead.String(answer, "player_id", 32);
        if (playerId != identity.PlayerId) throw new TfNetSessionException(SessionErrorCode.ConnectionClosed);
        return playerId;
    }

    public void MarkSpectating(bool value) => spectating = value;

    /// <summary>Sends a request with a fresh id and waits for the message carrying <c>re</c> = id (or, when <paramref name="alsoType"/> is set, the next message of that type).</summary>
    public async Task<JsonElement> RequestAsync(string type, Action<Utf8JsonWriter>? body, string expectedType, CancellationToken cancellationToken, string? alsoType = null)
    {
        ObjectDisposedException.ThrowIf(closed != 0, this);
        var id = unchecked((uint)Interlocked.Increment(ref nextId));
        var entry = new Pending(new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously), alsoType);
        pending[id] = entry;
        try
        {
            await SendRawAsync(SessionMessages.Write(type, id, body), type, cancellationToken).ConfigureAwait(false);
            var answer = await entry.Answer.Task.WaitAsync(settings.RequestTimeout, settings.TimeProvider, cancellationToken).ConfigureAwait(false);
            var answerType = SessionMessages.TypeOf(answer);
            if (answerType == "error") throw ErrorOf(answer);
            if (answerType != expectedType && answerType != alsoType) throw new TfNetSessionException(SessionErrorCode.BadMessage, id);
            return answer;
        }
        catch (TimeoutException)
        {
            throw new TfNetSessionException(SessionErrorCode.Timeout, id);
        }
        finally
        {
            pending.TryRemove(id, out _);
        }
    }

    public Task SendAsync(string type, Action<Utf8JsonWriter>? body, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(closed != 0, this);
        return SendRawAsync(SessionMessages.Write(type, null, body), type, cancellationToken);
    }

    async Task SendRawAsync(byte[] message, string type, CancellationToken cancellationToken)
    {
        if (message.Length > settings.MaxFrameBytes) throw new TfNetSessionException(SessionErrorCode.TooLarge);
        await sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await channel.SendAsync(message, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException and not TfNetSessionException)
        {
            throw new TfNetSessionException(SessionErrorCode.ConnectionClosed);
        }
        finally
        {
            sendLock.Release();
        }
        Count("out", type);
    }

    async Task ReceiveLoopAsync()
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var bytes = await channel.ReceiveAsync(stop.Token).ConfigureAwait(false);
                if (bytes is null) break;
                await HandleAsync(bytes).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            log.Event(TfNetLogLevel.Error, "session.receive.failed", F("error", e.GetType().Name));
        }
        finally
        {
            foreach (var p in pending.Values) p.Answer.TrySetException(new TfNetSessionException(SessionErrorCode.ConnectionClosed));
            events.Writer.TryComplete();
        }
    }

    async Task HandleAsync(byte[] bytes)
    {
        if (!JsonRead.TryParse(bytes, out var document))
        {
            log.Event(TfNetLogLevel.Warning, "session.message.dropped", F("reason", "malformed"));
            return;
        }
        using (document)
        {
            var m = document.RootElement;
            var type = SessionMessages.TypeOf(m);
            if (type is null)
            {
                log.Event(TfNetLogLevel.Warning, "session.message.dropped", F("reason", "no_type"));
                return;
            }
            Count("in", type);
            var copy = m.Clone();
            (Pending Waiting, JsonElement Message)? pendingAnswer = null;

            // An answer to a pending request.
            if (SessionMessages.ReOf(m) is { } re && pending.TryGetValue(re, out var waiting))
            {
                if (type == "error") Telemetry.SessionErrors.Add(1, new KeyValuePair<string, object?>("code", SessionMapping.Code(SessionMessages.CodeOf(m)).ToString()));
                if (type == "ok" && waiting.AlsoType is not null) return; // accepted; the final answer is the next message of AlsoType
                if (type is not ("lobby.state" or "match.prepare"))
                {
                    waiting.Answer.TrySetResult(copy);
                    return;
                }
                // A lobby.state answer is also a lobby change, and a match.prepare answer still needs match.ready:
                // handle both below, then complete the request.
                pendingAnswer = (waiting, copy);
            }

            SessionEvent? e = null;
            switch (type)
            {
                case "lobby.state":
                    var state = SessionMessages.ReadLobbyState(m);
                    if (state is null) break;
                    ownDevice = state.You;
                    e = new LobbyStateEvent(SessionMapping.ToPublic(state));
                    break;
                case "lobby.left":
                    var leftLobby = JsonRead.String(m, "lobby", 64);
                    if (leftLobby is null) break;
                    ownDevice = null;
                    e = new LobbyLeftEvent(leftLobby, SessionMapping.LeftReason(JsonRead.String(m, "reason", 16)));
                    break;
                case "queue.status":
                    var queue = JsonRead.String(m, "queue", 64);
                    if (queue is null || !JsonRead.TryUInt32(m, "waiting_s", out var waiting2)) break;
                    e = new QueueStatusEvent(queue, waiting2, JsonRead.TryUInt32(m, "estimate_s", out var est) ? est : null);
                    break;
                case "match.prepare":
                    var prepare = SessionMessages.ReadMatchPrepare(m, settings.Game, Version, out var preparedMatch);
                    if (prepare is null)
                    {
                        log.Event(TfNetLogLevel.Warning, "session.message.dropped", F("reason", "bad_match_prepare"));
                        if (preparedMatch is not null && !spectating) await SendRejectAsync(preparedMatch, RejectReason.Invalid, stop.Token).ConfigureAwait(false);
                        break;
                    }
                    if (prepare.Reject is { } reason)
                    {
                        log.Event(TfNetLogLevel.Warning, "session.match.rejected", F("reason", SessionMessages.RejectReasonName(reason)));
                        await SendRejectAsync(prepare.Match, reason, stop.Token).ConfigureAwait(false);
                    }
                    else if (prepare.Agreement is { } agreement)
                    {
                        await SendAsync("match.ready", w =>
                        {
                            w.WriteString("match", prepare.Match);
                            w.WriteString("agreement", agreement);
                        }, stop.Token).ConfigureAwait(false);
                    }
                    CompleteByType("match.prepare", copy);
                    e = new MatchPreparedEvent(SessionMapping.ToPublic(prepare));
                    break;
                case "match.go":
                    var go = JsonRead.String(m, "match", 64);
                    if (go is not null) e = new MatchGoEvent(go, JsonRead.String(m, "report_token", 256));
                    break;
                case "match.abort":
                    var aborted = JsonRead.String(m, "match", 64);
                    if (aborted is not null) e = new MatchAbortEvent(aborted, SessionMapping.AbortReason(JsonRead.String(m, "reason", 32)));
                    break;
                case "match.drop":
                    if (SessionMessages.ReadMatchDrop(m) is { } drop) e = SessionMapping.ToPublic(drop);
                    break;
                case "match.end":
                    var ended = JsonRead.String(m, "match", 64);
                    if (ended is null) break;
                    JsonElement? outcome = JsonRead.TryGet(m, "outcome", out var o) ? o.Clone() : null;
                    e = new MatchEndEvent(ended, outcome, SessionMapping.ToPublic(SessionMessages.ReadPlaces(m)),
                        JsonRead.TryBool(m, "rated", out var rated) && rated, JsonRead.TryBool(m, "disputed", out var disputed) && disputed);
                    break;
                case "signal":
                    var signalMatch = JsonRead.String(m, "match", 64);
                    if (signalMatch is not null && JsonRead.TryInt32(m, "from", 0, 255, out var from) && JsonRead.TryGet(m, "data", out var data))
                        e = new SignalEvent(signalMatch, (byte)from, data.Clone());
                    break;
                case "error":
                    var code = SessionMapping.Code(SessionMessages.CodeOf(m));
                    Telemetry.SessionErrors.Add(1, new KeyValuePair<string, object?>("code", code.ToString()));
                    e = new SessionErrorEvent(code, SessionMessages.ReOf(m), SessionMapping.Seconds(SessionMessages.RetryAfterOf(m)));
                    break;
                case "welcome" or "ok" or "identified" or "lobby.list.result" or "relay.ticket" or "turn.credentials" or "leaderboard" or "profile":
                    break; // answers whose request is gone (timed out or cancelled)
                default:
                    // §2: unknown types are answered with unknown_type and otherwise ignored.
                    await SendRawAsync(SessionMessages.Write("error", null, w =>
                    {
                        if (SessionMessages.ReOf(m) is null && JsonRead.TryUInt32(m, "id", out var id)) w.WriteNumber("re", id);
                        w.WriteString("code", "unknown_type");
                    }), "error", stop.Token).ConfigureAwait(false);
                    e = new UnknownMessageEvent(type, copy);
                    break;
            }
            if (e is not null) events.Writer.TryWrite(e); // never blocks the receive loop; a game that stops reading loses the oldest events
            pendingAnswer?.Waiting.Answer.TrySetResult(pendingAnswer.Value.Message);
        }
    }

    void CompleteByType(string type, JsonElement message)
    {
        foreach (var p in pending.Values)
        {
            if (p.AlsoType == type) p.Answer.TrySetResult(message);
        }
    }

    /// <summary>§7 step 3: refuses a <c>match.prepare</c> instead of agreeing; the server aborts the match at once.</summary>
    public Task SendRejectAsync(string match, RejectReason reason, CancellationToken cancellationToken) =>
        SendAsync("match.reject", w =>
        {
            w.WriteString("match", match);
            w.WriteString("reason", SessionMessages.RejectReasonName(reason));
        }, cancellationToken);

    static TfNetSessionException ErrorOf(JsonElement m) =>
        new(SessionMapping.Code(SessionMessages.CodeOf(m)), SessionMessages.ReOf(m), SessionMapping.Seconds(SessionMessages.RetryAfterOf(m)));

    static readonly HashSet<string> KnownTypes = new(StringComparer.Ordinal)
    {
        "hello", "welcome", "ok", "identify", "identified", "error", "lobby.create", "lobby.list", "lobby.list.result", "lobby.join", "lobby.spectate",
        "lobby.leave", "lobby.left", "lobby.update", "lobby.state", "seat.update", "seat.bot", "seat.clear", "seat.kick", "queue.join", "queue.leave", "queue.status",
        "match.start", "match.prepare", "match.ready", "match.reject", "match.go", "match.abort", "match.peer_silent", "match.drop", "match.desync", "match.result", "match.end",
        "signal", "relay.open", "relay.ticket", "turn.request", "turn.credentials", "leaderboard.get", "leaderboard", "profile.get", "profile",
    };

    // Only known type names become tags: a server-chosen string never reaches metrics.
    static void Count(string direction, string? type) =>
        Telemetry.SessionMessages.Add(1, new KeyValuePair<string, object?>("direction", direction), new KeyValuePair<string, object?>("type", type is not null && KnownTypes.Contains(type) ? type : "other"));

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        await stop.CancelAsync().ConfigureAwait(false);
        await channel.DisposeAsync().ConfigureAwait(false);
        if (receiveLoop is not null)
        {
            try { await receiveLoop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        events.Writer.TryComplete();
        stop.Dispose();
        sendLock.Dispose();
    }
}

/// <summary>What a session needs, resolved and validated by the facade.</summary>
// ExpectedServerId: the server_id from a card, or null; with it, welcome.proof must verify.
// WebSocketUrl: the ws URL as given, hashed into welcome.proof.
internal sealed record SessionSettings(string? ExpectedServerId, string WebSocketUrl, GameData Game, IReadOnlyList<string> Features, string? Resume, TimeSpan RequestTimeout, int MaxFrameBytes, TimeProvider TimeProvider);

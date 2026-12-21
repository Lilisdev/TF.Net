using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using TfNet.Domain;
using TfNet.Session;
using static TfNet.Application.LogExtensions;

namespace TfNet.Application;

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
    sealed record Pending(TaskCompletionSource<JsonElement> Answer, string? AlsoType);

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
    volatile string? identifiedPlayer;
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
        var hello = SessionMessages.Write("hello", null, w =>
        {
            w.WriteStartArray("tfnet");
            w.WriteNumberValue(1);
            w.WriteEndArray();
            w.WriteStartObject("game");
            w.WriteString("id", settings.Game.Id);
            w.WriteString("version", settings.Game.Version);
            w.WriteString("build", settings.Game.Build);
            w.WriteEndObject();
            w.WriteStartArray("features");
            foreach (var f in settings.Features) w.WriteStringValue(f);
            w.WriteEndArray();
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
            if (type != "welcome" || !JsonRead.TryInt32(m, "tfnet", 1, 1, out _)) throw new TfNetSessionException(SessionErrorCode.ConnectionClosed);
            if (!Base64Url.TryDecode(JsonRead.String(m, "challenge", 128), out var challenge) || challenge.Length != 32) throw new TfNetSessionException(SessionErrorCode.ConnectionClosed);
            var session = JsonRead.String(m, "session", 256);
            if (session is null) throw new TfNetSessionException(SessionErrorCode.ConnectionClosed);
            Challenge = challenge;
            SessionSecret = session;
            Welcome = new SessionWelcome(settings.ServerId,
                JsonRead.TryInt32(m, "heartbeat_s", 1, 3600, out var hb) ? hb : 5,
                JsonRead.TryInt32(m, "resume_s", 0, 86400, out var rs) ? rs : 0,
                JsonRead.Strings(m, "features", 64, 64) ?? []);
        }
        receiveLoop = Task.Run(ReceiveLoopAsync, CancellationToken.None);
        log.Event(TfNetLogLevel.Information, "session.welcome", F("features", Welcome.Features.Count));
        return Welcome;
    }

    public byte[] Challenge { get; private set; } = [];

    /// <summary>The <c>welcome.session</c> secret, for <c>hello{resume}</c>. Never logged.</summary>
    public string? SessionSecret { get; private set; }

    public async Task<string> IdentifyAsync(PlayerIdentity identity, string name, CancellationToken cancellationToken)
    {
        var signature = identity.SignIdentify(settings.ServerId, Challenge);
        var answer = await RequestAsync("identify", w =>
        {
            w.WriteString("key", Base64Url.Encode(identity.PublicKey.Span));
            w.WriteString("name", name);
            w.WriteString("signature", Base64Url.Encode(signature));
        }, "identified", cancellationToken).ConfigureAwait(false);
        var playerId = JsonRead.String(answer, "player_id", 32);
        if (playerId != identity.PlayerId) throw new TfNetSessionException(SessionErrorCode.ConnectionClosed);
        identifiedPlayer = playerId;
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
            throw new TfNetSessionException(SessionErrorCode.ConnectionClosed, id);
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
                if (type == "error") Telemetry.SessionErrors.Add(1, new KeyValuePair<string, object?>("code", SessionMessages.CodeOf(JsonRead.String(m, "code", 64)).ToString()));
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
                    LearnOwnDevice(state);
                    e = new LobbyStateEvent(state);
                    break;
                case "queue.status":
                    var queue = JsonRead.String(m, "queue", 64);
                    if (queue is null || !JsonRead.TryUInt32(m, "waiting_s", out var waiting2)) break;
                    e = new QueueStatusEvent(queue, waiting2, JsonRead.TryUInt32(m, "estimate_s", out var est) ? est : null);
                    break;
                case "match.prepare":
                    var prepare = SessionMessages.ReadMatchPrepare(m, settings.Game.Build, ownDevice);
                    if (prepare is null)
                    {
                        log.Event(TfNetLogLevel.Warning, "session.message.dropped", F("reason", "bad_match_prepare"));
                        break;
                    }
                    if (prepare.Agreement is { } agreement && !spectating)
                    {
                        await SendAsync("match.ready", w =>
                        {
                            w.WriteString("match", prepare.Match);
                            w.WriteString("agreement", agreement);
                        }, stop.Token).ConfigureAwait(false);
                    }
                    else if (prepare.Agreement is null)
                    {
                        log.Event(TfNetLogLevel.Warning, "session.match.no_agreement");
                    }
                    CompleteByType("match.prepare", copy);
                    e = new MatchPreparedEvent(prepare);
                    break;
                case "match.go":
                    var go = JsonRead.String(m, "match", 64);
                    if (go is not null) e = new MatchGoEvent(go, JsonRead.String(m, "report_token", 256));
                    break;
                case "match.abort":
                    var aborted = JsonRead.String(m, "match", 64);
                    if (aborted is not null) e = new MatchAbortEvent(aborted, JsonRead.String(m, "reason", 32) ?? "");
                    break;
                case "match.peer_lost":
                    var lostMatch = JsonRead.String(m, "match", 64);
                    if (lostMatch is not null && JsonRead.TryInt32(m, "peer", 0, 255, out var lost)) e = new PeerLostEvent(lostMatch, (byte)lost);
                    break;
                case "match.end":
                    var ended = JsonRead.String(m, "match", 64);
                    if (ended is null) break;
                    JsonElement? outcome = JsonRead.TryGet(m, "outcome", out var o) ? o.Clone() : null;
                    e = new MatchEndEvent(ended, outcome, SessionMessages.ReadScores(m),
                        JsonRead.TryBool(m, "rated", out var rated) && rated, JsonRead.TryBool(m, "disputed", out var disputed) && disputed);
                    break;
                case "signal":
                    var signalMatch = JsonRead.String(m, "match", 64);
                    if (signalMatch is not null && JsonRead.TryInt32(m, "from", 0, 255, out var from) && JsonRead.TryGet(m, "data", out var data))
                        e = new SignalEvent(signalMatch, (byte)from, data.Clone());
                    break;
                case "error":
                    var code = SessionMessages.CodeOf(JsonRead.String(m, "code", 64));
                    Telemetry.SessionErrors.Add(1, new KeyValuePair<string, object?>("code", code.ToString()));
                    e = new SessionErrorEvent(code, SessionMessages.ReOf(m));
                    break;
                case "welcome" or "identified" or "lobby.list.result" or "relay.ticket" or "turn.credentials" or "leaderboard" or "profile":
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

    /// <summary>
    /// The protocol never tells a device its own handle. It is learned from the host member after creating a
    /// lobby, from the seat of the identified player, or after a join from the one device whose seats are
    /// exactly the players this device asked for; when that is ambiguous it stays unknown.
    /// </summary>
    void LearnOwnDevice(LobbyState state)
    {
        if (identifiedPlayer is { } me && state.Seats.FirstOrDefault(s => s.PlayerId == me)?.Device is { } device) ownDevice = device;
        else if (ownDevice is null && requestedPlayers is { } players)
        {
            var candidates = state.Seats.Where(s => s.Kind == SeatKind.Human && s.Device is not null).GroupBy(s => s.Device!)
                .Where(g => g.Count() == players.Count && players.All(p => g.Any(s => s.Local == p.Local
                    && (p.PlayerId is null || s.PlayerId == p.PlayerId) && (p.Name is null || s.Name == p.Name))))
                .Select(g => g.Key).ToList();
            if (candidates.Count == 1) ownDevice = candidates[0];
        }
    }

    volatile IReadOnlyList<LocalPlayer>? requestedPlayers;

    /// <summary>The players of the last create or join, used to recognise this device's seats.</summary>
    public void ExpectSeats(IReadOnlyList<LocalPlayer> players)
    {
        requestedPlayers = players;
        ownDevice = null;
    }

    public void SetOwnDevice(string device) => ownDevice = device;

    static TfNetSessionException ErrorOf(JsonElement m) =>
        new(SessionMessages.CodeOf(JsonRead.String(m, "code", 64)), SessionMessages.ReOf(m));

    static readonly HashSet<string> KnownTypes = new(StringComparer.Ordinal)
    {
        "hello", "welcome", "identify", "identified", "error", "lobby.create", "lobby.list", "lobby.list.result", "lobby.join", "lobby.spectate",
        "lobby.leave", "lobby.update", "lobby.state", "seat.update", "seat.bot", "seat.kick", "queue.join", "queue.leave", "queue.status",
        "match.start", "match.prepare", "match.ready", "match.go", "match.abort", "match.peer_lost", "match.desync", "match.result", "match.end",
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
internal sealed record SessionSettings(string ServerId, GameInfo Game, IReadOnlyList<string> Features, string? Resume, TimeSpan RequestTimeout, int MaxFrameBytes, TimeProvider TimeProvider);

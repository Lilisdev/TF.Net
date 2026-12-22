using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using TfNet.Discovery;
using TfNet.Peer;
using TfNet.Session;
using Xunit;

namespace TfNet.Tests;

/// <summary>Collects every log event.</summary>
public sealed class RecordingLog : ITfNetLog
{
    public ConcurrentQueue<(TfNetLogLevel Level, string Event, IReadOnlyList<KeyValuePair<string, object?>> Fields)> Events { get; } = new();
    public bool IsEnabled(TfNetLogLevel level) => true;
    public void Write(TfNetLogLevel level, string eventName, IReadOnlyList<KeyValuePair<string, object?>> fields) => Events.Enqueue((level, eventName, fields.ToList()));
}

/// <summary>Telemetry listeners are process-wide, so these tests run alone and assert on what contains their own markers.</summary>
[CollectionDefinition(nameof(ObservabilityTests), DisableParallelization = true)]
public sealed class ObservabilityCollection;

[Collection(nameof(ObservabilityTests))]
public sealed class ObservabilityTests
{
    [Fact]
    public async Task Logs_traces_and_metrics_never_carry_hosts_addresses_secrets_or_names()
    {
        var activities = new ConcurrentQueue<Activity>();
        var measurements = new ConcurrentQueue<(string Instrument, string Tags)>();
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == TfNetDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Enqueue,
        };
        ActivitySource.AddActivityListener(activityListener);
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == TfNetDiagnostics.MeterName) l.EnableMeasurementEvents(instrument);
        };
        meterListener.SetMeasurementEventCallback<long>((i, _, tags, _) => measurements.Enqueue((i.Name, string.Join(";", tags.ToArray().Select(t => $"{t.Key}={t.Value}")))));
        meterListener.SetMeasurementEventCallback<double>((i, _, tags, _) => measurements.Enqueue((i.Name, string.Join(";", tags.ToArray().Select(t => $"{t.Key}={t.Value}")))));
        meterListener.Start();

        var log = new RecordingLog();
        await using var web = await LocalHttpsServer.StartAsync();
        using var op = new TestOperator(web, 1, "SECRETHOSTNAME");
        op.ServeCapabilities();
        var index = $"https://{web.Authority(0)}/i.json";
        web.Serve(index, JsonSerializer.SerializeToUtf8Bytes(new { tfnet = "index/1", servers = new[] { new { id = op.Id, card = op.PublishCard() }, new { id = new string('e', 32), card = $"https://{web.Authority(2)}/missing.json" } } }));
        await using var server = await LocalTfNetServer.StartAsync();
        string? secret;
        using (var client = new TfNetClient(new TfNetClientOptions
        {
            Log = log,
            AllowPrivateAddresses = true,
            RemoteCertificateValidation = (s, c, ch, e) => web.Trust(s, c, ch, e) || server.Trust(s, c, ch, e),
            TimeProvider = new FixedTime(new DateTimeOffset(2026, 12, 22, 0, 0, 0, TimeSpan.Zero)),
        }))
        {
            await client.DiscoverAsync([index, "https://10.1.2.3/x.json"]);
            await using var session = await client.ConnectAsync(new SessionOptions { WebSocket = server.WebSocketUrl, ExpectedServerId = server.ServerId, Game = new GameInfo("example-game", "1.4", "b") });
            secret = session.SessionSecret;
            using var identity = PlayerIdentity.Create();
            await session.IdentifyAsync(identity, "PLAYERNAME");
            var lobby = await session.CreateLobbyAsync(LobbyVisibility.Public, JsonDocument.Parse("{}").RootElement, SessionTests.Input, 1, [new LocalPlayer(0, Name: "GUESTNAME")]);
            var prepare = await session.StartMatchAsync(lobby.Revision);
            var ticket = await session.OpenRelayAsync(prepare.Match);
            using var relay = await client.OpenRelayAsync(ticket);
        }
        meterListener.RecordObservableInstruments();

        var forbidden = new List<string> { "127.0.0.1", "10.1.2.3", "localhost", "SECRETHOSTNAME", "PLAYERNAME", "GUESTNAME", secret!, web.Ports[0].ToString(System.Globalization.CultureInfo.InvariantCulture), server.RelayPort.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        var everything = new List<string>();
        everything.AddRange(log.Events.Select(e => e.Event + " " + string.Join(" ", e.Fields.Select(f => f.Key + "=" + f.Value))));
        everything.AddRange(activities.Select(a => a.OperationName + " " + a.DisplayName + " " + a.StatusDescription + " " + string.Join(" ", a.TagObjects.Select(t => t.Key + "=" + t.Value))));
        everything.AddRange(measurements.Select(m => m.Instrument + " " + m.Tags));
        foreach (var line in everything)
            foreach (var word in forbidden)
                Assert.False(line.Contains(word, StringComparison.Ordinal), $"'{word}' leaked in: {line}");

        Assert.Contains(log.Events, e => e.Event == "discovery.done");
        Assert.Contains(log.Events, e => e.Event == "session.welcome");
        Assert.Contains(log.Events, e => e.Event == "relay.bound");
        Assert.Contains(activities, a => a.OperationName == TfNetDiagnostics.DiscoverActivity);
        Assert.Contains(activities, a => a.OperationName == TfNetDiagnostics.FetchActivity && a.Status == ActivityStatusCode.Error);
        Assert.Contains(activities, a => a.OperationName == TfNetDiagnostics.ConnectActivity);
        Assert.Contains(measurements, m => m.Instrument == TfNetDiagnostics.FetchesMetric && m.Tags.Contains("outcome=ok", StringComparison.Ordinal));
        Assert.Contains(measurements, m => m.Instrument == TfNetDiagnostics.ServersMetric && m.Tags.Contains("outcome=verified", StringComparison.Ordinal));
        Assert.Contains(measurements, m => m.Instrument == TfNetDiagnostics.SessionMessagesMetric && m.Tags.Contains("type=identify", StringComparison.Ordinal));
        Assert.Contains(measurements, m => m.Instrument == TfNetDiagnostics.RelayDatagramsMetric && m.Tags.Contains("type=hello", StringComparison.Ordinal));
    }

    [Fact]
    public void Disabled_log_receives_nothing()
    {
        var log = new SilentLog();
        using var client = new TfNetClient(new TfNetClientOptions { Log = log });
        Assert.Equal(0, log.Writes);
    }

    sealed class SilentLog : ITfNetLog
    {
        public int Writes;
        public bool IsEnabled(TfNetLogLevel level) => false;
        public void Write(TfNetLogLevel level, string eventName, IReadOnlyList<KeyValuePair<string, object?>> fields) => Writes++;
    }

    sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}

using System.Diagnostics.Metrics;
using System.Reflection;

namespace TfNet.Peer.Application;

/// <summary>TfNet.Peer's own instruments; internal so no caller can record into them. Tags never hold a host, address, secret or name.</summary>
internal static class Telemetry
{
    static readonly string Version = typeof(Telemetry).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0";
    public static readonly Meter Meter = new(TfNetDiagnostics.MeterName, Version);
    public static readonly Counter<long> RelayDatagrams = Meter.CreateCounter<long>(TfNetDiagnostics.RelayDatagramsMetric, "{datagram}", "Relay datagrams, by direction and type");
}

/// <summary>Log helpers that skip all work when the level is off.</summary>
internal static class LogExtensions
{
    public static void Event(this ITfNetLog log, TfNetLogLevel level, string eventName, params KeyValuePair<string, object?>[] fields)
    {
        if (log.IsEnabled(level)) log.Write(level, eventName, fields);
    }

    public static KeyValuePair<string, object?> F(string name, object? value) => new(name, value);
}

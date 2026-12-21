using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;

namespace TfNet.Application;

/// <summary>TF.Net's own instruments; internal so no caller can record into them. Tags never hold a host, address, secret or name.</summary>
internal static class Telemetry
{
    static readonly string Version = typeof(Telemetry).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0";
    public static readonly ActivitySource Source = new(TfNetDiagnostics.ActivitySourceName, Version);
    public static readonly Meter Meter = new(TfNetDiagnostics.MeterName, Version);
    public static readonly Counter<long> Fetches = Meter.CreateCounter<long>(TfNetDiagnostics.FetchesMetric, "{fetch}", "Discovery documents fetched, by kind, source and outcome");
    public static readonly Histogram<double> FetchDuration = Meter.CreateHistogram<double>(TfNetDiagnostics.FetchDurationMetric, "s", "Discovery fetch time");
    public static readonly Counter<long> Servers = Meter.CreateCounter<long>(TfNetDiagnostics.ServersMetric, "{server}", "Servers discovered, by outcome");
    public static readonly Counter<long> SessionMessages = Meter.CreateCounter<long>(TfNetDiagnostics.SessionMessagesMetric, "{message}", "Session messages, by direction and type");
    public static readonly Counter<long> SessionErrors = Meter.CreateCounter<long>(TfNetDiagnostics.SessionErrorsMetric, "{error}", "Session errors received, by code");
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

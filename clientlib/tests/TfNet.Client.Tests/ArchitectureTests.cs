using TfNet.Peer;
using TfNet.Testing;
using Xunit;

namespace TfNet.Tests;

/// <summary>Rules over the built TfNet.Client.dll (and its reference to TfNet.Peer.dll), read with <see cref="MetadataScan"/>.</summary>
public sealed class ArchitectureTests
{
    static string LibraryPath => typeof(TfNetClient).Assembly.Location;
    static string PeerPath => typeof(InputExchange).Assembly.Location;

    static List<string> Scan(string ns, Func<string, bool> forbidden) => MetadataScan.Scan(LibraryPath, ns, forbidden);

    [Fact]
    public void Library_references_only_the_shared_framework_and_peer()
    {
        var frameworkDir = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
        var references = MetadataScan.References(LibraryPath);
        Assert.Contains(references, r => r.Name == "TfNet.Peer");
        foreach (var (name, token) in references)
        {
            if (name == "TfNet.Peer") continue;
            Assert.True(MetadataScan.FrameworkTokens.Contains(token), $"{name} has public key token '{token}', not a framework one");
            Assert.True(File.Exists(Path.Combine(frameworkDir, name + ".dll")), $"{name} is not in the shared framework");
        }
        Assert.DoesNotContain(MetadataScan.References(PeerPath), r => r.Name == "TfNet.Client");
        // No friend assembly: tests go through the public API only, and Client uses only Peer's public API.
        Assert.DoesNotContain("InternalsVisibleToAttribute", MetadataScan.AssemblyAttributes(LibraryPath));
        Assert.DoesNotContain("InternalsVisibleToAttribute", MetadataScan.AssemblyAttributes(PeerPath));
    }

    [Fact]
    public void Peer_contains_no_client_type_and_client_none_of_peer()
    {
        var clientNamespaces = MetadataScan.TypeNamespaces(LibraryPath).Where(ns => ns.StartsWith("TfNet", StringComparison.Ordinal)).ToHashSet();
        Assert.DoesNotContain(clientNamespaces, ns => ns == "TfNet.Peer" || ns.StartsWith("TfNet.Peer.", StringComparison.Ordinal));
        var peerNamespaces = MetadataScan.TypeNamespaces(PeerPath);
        Assert.Empty(peerNamespaces.Intersect(clientNamespaces));
        var clientTypes = MetadataScan.TypeNames(LibraryPath).Where(n => n.StartsWith("TfNet", StringComparison.Ordinal)).ToHashSet();
        Assert.Contains("TfNet.Session.TfNetSession", clientTypes);
        Assert.Empty(MetadataScan.TypeNames(PeerPath).Intersect(clientTypes));
    }

    /// <summary>The public feature namespaces, the root facade and TfNet.Peer's public API: the outer API, which wraps Domain and never the reverse.</summary>
    static bool IsPublicApi(string name) =>
        name.StartsWith("TfNet.Session.", StringComparison.Ordinal) || name.StartsWith("TfNet.Discovery.", StringComparison.Ordinal)
        || name.StartsWith("TfNet.Peer.", StringComparison.Ordinal)
        || (name.StartsWith("TfNet.", StringComparison.Ordinal) && name.IndexOf('.', "TfNet.".Length) < 0 && name.Length > "TfNet.".Length);

    [Fact]
    public void Domain_types_use_no_networking_types()
    {
        var offenders = Scan("TfNet.Domain", forbidden: n => n.StartsWith("System.Net.", StringComparison.Ordinal) || n.StartsWith("TfNet.Adapters", StringComparison.Ordinal) || n.StartsWith("TfNet.Application", StringComparison.Ordinal));
        Assert.True(offenders.Count == 0, "Domain uses: " + string.Join(", ", offenders));
        Assert.NotEmpty(MetadataScan.TypesIn(LibraryPath, "TfNet.Domain"));
    }

    [Fact]
    public void Domain_uses_no_public_api_types()
    {
        var offenders = Scan("TfNet.Domain", forbidden: IsPublicApi);
        Assert.True(offenders.Count == 0, "Domain uses the public API: " + string.Join(", ", offenders));
    }

    [Fact]
    public void Public_api_rule_sees_public_types_where_they_are()
    {
        // The Session namespace does use its own public records: if the rule missed them, the Domain rule would prove nothing.
        var found = Scan("TfNet.Session", forbidden: IsPublicApi);
        Assert.Contains(found, f => f.Contains("TfNet.Session.LobbyState", StringComparison.Ordinal));
        Assert.Contains(found, f => f.Contains("TfNet.Peer.PeerSilentReport", StringComparison.Ordinal));
        Assert.Contains(Scan("TfNet.Application", forbidden: IsPublicApi), f => f.Contains("TfNet.TfNetClientOptions", StringComparison.Ordinal));
        Assert.False(IsPublicApi("TfNet.Domain.CardData"));
    }

    [Fact]
    public void Application_uses_no_adapters()
    {
        var offenders = Scan("TfNet.Application", forbidden: n => n.StartsWith("TfNet.Adapters", StringComparison.Ordinal));
        Assert.True(offenders.Count == 0, "Application uses: " + string.Join(", ", offenders));
    }

    [Fact]
    public void Scanner_finds_networking_types_where_they_are()
    {
        // The adapters do use System.Net: if the scanner missed them, the Domain rule would prove nothing.
        var found = Scan("TfNet.Adapters", forbidden: n => n.StartsWith("System.Net.", StringComparison.Ordinal));
        Assert.Contains(found, f => f.Contains("System.Net.Sockets.Socket", StringComparison.Ordinal));
        Assert.Contains(found, f => f.Contains("System.Net.WebSockets.ClientWebSocket", StringComparison.Ordinal));
        Assert.Contains(found, f => f.Contains("local", StringComparison.Ordinal)); // locals are decoded
        Assert.Contains(found, f => f.Contains("IL", StringComparison.Ordinal));    // IL operands are decoded
    }

    [Fact]
    public void Public_api_is_grouped_by_feature_and_hides_layers_and_telemetry()
    {
        var allowed = new HashSet<string> { "TfNet", "TfNet.Discovery", "TfNet.Session" };
        var exported = typeof(TfNetClient).Assembly.GetExportedTypes();
        Assert.All(exported, t => Assert.Contains(t.Namespace!, allowed));
        Assert.DoesNotContain(exported, t => t.GetProperties().Any(p => p.PropertyType == typeof(System.Diagnostics.ActivitySource) || p.PropertyType == typeof(System.Diagnostics.Metrics.Meter))
            || t.GetFields().Any(f => f.FieldType == typeof(System.Diagnostics.ActivitySource) || f.FieldType == typeof(System.Diagnostics.Metrics.Meter) || f.FieldType.Name.StartsWith("Counter", StringComparison.Ordinal)));
        // Public records expose read-only lists, never List<T> or arrays.
        foreach (var type in exported)
        {
            foreach (var p in type.GetProperties())
            {
                Assert.False(p.PropertyType.IsArray || p.PropertyType.IsGenericType && p.PropertyType.GetGenericTypeDefinition() == typeof(List<>), $"{type.Name}.{p.Name} is mutable");
            }
        }
    }
}

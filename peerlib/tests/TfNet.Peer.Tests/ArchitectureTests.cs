using TfNet.Testing;
using Xunit;

namespace TfNet.Peer.Tests;

/// <summary>Rules over the built TfNet.Peer.dll, read with <see cref="MetadataScan"/>.</summary>
public sealed class ArchitectureTests
{
    static string LibraryPath => typeof(InputExchange).Assembly.Location;

    static List<string> Scan(string ns, Func<string, bool> forbidden) => MetadataScan.Scan(LibraryPath, ns, forbidden);

    [Fact]
    public void Library_references_only_the_shared_framework()
    {
        var frameworkDir = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
        var references = MetadataScan.References(LibraryPath);
        Assert.NotEmpty(references);
        foreach (var (name, token) in references)
        {
            Assert.True(MetadataScan.FrameworkTokens.Contains(token), $"{name} has public key token '{token}', not a framework one");
            Assert.True(File.Exists(Path.Combine(frameworkDir, name + ".dll")), $"{name} is not in the shared framework");
        }
        // No friend assembly: tests and TfNet.Client go through the public API only.
        Assert.DoesNotContain("InternalsVisibleToAttribute", MetadataScan.AssemblyAttributes(LibraryPath));
    }

    [Fact]
    public void Library_defines_types_only_in_its_own_namespaces()
    {
        // TfNet.Peer holds no type of TfNet.Client (namespace TfNet, TfNet.Session, TfNet.Discovery…): only TfNet.Peer.*
        // and compiler-embedded attributes.
        var foreign = MetadataScan.TypeNamespaces(LibraryPath).Where(ns => ns.StartsWith("TfNet", StringComparison.Ordinal) && ns != "TfNet.Peer" && !ns.StartsWith("TfNet.Peer.", StringComparison.Ordinal));
        Assert.Empty(foreign);
        Assert.Contains("TfNet.Peer.Domain", MetadataScan.TypeNamespaces(LibraryPath));
    }

    /// <summary>The public namespace: the outer API, which wraps Domain and never the reverse.</summary>
    static bool IsPublicApi(string name) =>
        name.StartsWith("TfNet.Peer.", StringComparison.Ordinal) && name.IndexOf('.', "TfNet.Peer.".Length) < 0 && name.Length > "TfNet.Peer.".Length;

    [Fact]
    public void Domain_types_use_no_networking_types()
    {
        var offenders = Scan("TfNet.Peer.Domain", forbidden: n => n.StartsWith("System.Net.", StringComparison.Ordinal) || n.StartsWith("TfNet.Peer.Adapters", StringComparison.Ordinal) || n.StartsWith("TfNet.Peer.Application", StringComparison.Ordinal));
        Assert.True(offenders.Count == 0, "Domain uses: " + string.Join(", ", offenders));
        Assert.NotEmpty(MetadataScan.TypesIn(LibraryPath, "TfNet.Peer.Domain"));
    }

    [Fact]
    public void Domain_uses_no_public_api_types()
    {
        var offenders = Scan("TfNet.Peer.Domain", forbidden: IsPublicApi);
        Assert.True(offenders.Count == 0, "Domain uses the public API: " + string.Join(", ", offenders));
    }

    [Fact]
    public void Public_api_rule_sees_public_types_where_they_are()
    {
        // Application does use public types: if the rule missed them, the Domain rule would prove nothing.
        var found = Scan("TfNet.Peer.Application", forbidden: IsPublicApi);
        Assert.Contains(found, f => f.Contains("TfNet.Peer.ITfNetLog", StringComparison.Ordinal));
        Assert.Contains(found, f => f.Contains("TfNet.Peer.RelayException", StringComparison.Ordinal));
        Assert.False(IsPublicApi("TfNet.Peer.Domain.InputLedger"));
    }

    [Fact]
    public void Application_uses_no_adapters()
    {
        var offenders = Scan("TfNet.Peer.Application", forbidden: n => n.StartsWith("TfNet.Peer.Adapters", StringComparison.Ordinal));
        Assert.True(offenders.Count == 0, "Application uses: " + string.Join(", ", offenders));
    }

    [Fact]
    public void Scanner_finds_networking_types_where_they_are()
    {
        // The UDP adapter does use System.Net: if the scanner missed it, the Domain rule would prove nothing.
        var found = Scan("TfNet.Peer.Adapters", forbidden: n => n.StartsWith("System.Net.", StringComparison.Ordinal));
        Assert.Contains(found, f => f.Contains("System.Net.Sockets.Socket", StringComparison.Ordinal));
        Assert.Contains(found, f => f.Contains("local", StringComparison.Ordinal)); // locals are decoded
        Assert.Contains(found, f => f.Contains("IL", StringComparison.Ordinal));    // IL operands are decoded
    }

    [Fact]
    public void Public_api_is_one_namespace_and_hides_layers_and_telemetry()
    {
        var exported = typeof(InputExchange).Assembly.GetExportedTypes();
        Assert.All(exported, t => Assert.Equal("TfNet.Peer", t.Namespace));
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

using System.Text.Json;
using System.Text.Json.Nodes;

namespace TF.Net.Tests;

/// <summary>Failure collection and JSON comparison shared by the test groups.</summary>
public sealed class Check
{
    private readonly List<string> failures = [];

    public int Passed { get; private set; }

    public IReadOnlyList<string> Failures => failures;

    public void That(bool ok, string message)
    {
        if (ok) Passed++;
        else failures.Add(message);
    }

    public void Equal<T>(T expected, T actual, string what) =>
        That(EqualityComparer<T>.Default.Equals(expected, actual), $"{what}: expected {expected}, got {actual}");

    public void Run(string what, Action test)
    {
        try
        {
            test();
        }
        catch (Exception e)
        {
            failures.Add($"{what}: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>Structural JSON difference (numbers compared by value), or null.</summary>
    public static string? Diff(JsonNode? a, JsonNode? b, string at)
    {
        if (a == null || b == null) return a == null && b == null ? null : $"{at}: {Show(a)} vs {Show(b)}";
        switch (a)
        {
            case JsonObject oa when b is JsonObject ob:
                foreach (var key in oa.Select(p => p.Key).Union(ob.Select(p => p.Key)))
                {
                    if (!oa.ContainsKey(key)) return $"{at}.{key}: added ({Show(ob[key])})";
                    if (!ob.ContainsKey(key)) return $"{at}.{key}: dropped";
                    var d = Diff(oa[key], ob[key], $"{at}.{key}");
                    if (d != null) return d;
                }

                return null;
            case JsonArray xa when b is JsonArray xb:
                if (xa.Count != xb.Count) return $"{at}: {xa.Count} items vs {xb.Count}";
                for (var i = 0; i < xa.Count; i++)
                {
                    var d = Diff(xa[i], xb[i], $"{at}[{i}]");
                    if (d != null) return d;
                }

                return null;
            case JsonValue va when b is JsonValue vb:
                var ea = JsonSerializer.SerializeToElement(va);
                var eb = JsonSerializer.SerializeToElement(vb);
                if (ea.ValueKind == JsonValueKind.Number && eb.ValueKind == JsonValueKind.Number)
                    return ea.GetDouble() == eb.GetDouble() ? null : $"{at}: {ea} vs {eb}";
                return ea.ToString() == eb.ToString() && ea.ValueKind == eb.ValueKind ? null : $"{at}: {Show(a)} vs {Show(b)}";
            default:
                return $"{at}: {Show(a)} vs {Show(b)}";
        }
    }

    public static string Show(JsonNode? node) => node?.ToJsonString() ?? "null";
}

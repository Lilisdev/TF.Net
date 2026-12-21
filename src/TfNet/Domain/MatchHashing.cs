using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TfNet.Domain;

/// <summary>The hashes of protocol.md §5.1 (<c>rules_hash</c>) and §7 (<c>agreement</c>).</summary>
internal static class MatchHashing
{
    static readonly byte[] AgreementPrefix = Encoding.UTF8.GetBytes("tfnet1/match\n");

    /// <summary>SHA-256 of the RFC 8785 canonical JSON of <paramref name="rules"/>.</summary>
    public static bool TryRulesHash(JsonElement rules, out byte[] hash)
    {
        hash = [];
        if (!CanonicalJson.TryEncode(rules, out var canonical)) return false;
        hash = SHA256.HashData(canonical);
        return true;
    }

    /// <summary>
    /// SHA-256("tfnet1/match\n" ‖ canonical({build, input, match, rules_hash, seats, seed})), where every
    /// member but <paramref name="build"/> is copied from <c>match.prepare</c>.
    /// </summary>
    public static bool TryAgreement(string build, JsonElement input, string match, string rulesHash, JsonElement seats, string seed, out byte[] hash)
    {
        hash = [];
        if (!TryAgreementDocument(build, input, match, rulesHash, seats, seed, out var canonical)) return false;
        var all = new byte[AgreementPrefix.Length + canonical.Length];
        AgreementPrefix.CopyTo(all, 0);
        canonical.CopyTo(all, AgreementPrefix.Length);
        hash = SHA256.HashData(all);
        return true;
    }

    public static bool TryAgreementDocument(string build, JsonElement input, string match, string rulesHash, JsonElement seats, string seed, out byte[] canonical)
    {
        canonical = [];
        var buffer = new ArrayBufferWriter<byte>();
        try
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("build", build);
                writer.WritePropertyName("input");
                input.WriteTo(writer);
                writer.WriteString("match", match);
                writer.WriteString("rules_hash", rulesHash);
                writer.WritePropertyName("seats");
                seats.WriteTo(writer);
                writer.WriteString("seed", seed);
                writer.WriteEndObject();
            }
            using var document = JsonDocument.Parse(buffer.WrittenMemory, JsonRead.Options);
            return CanonicalJson.TryEncode(document.RootElement, out canonical);
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }
}

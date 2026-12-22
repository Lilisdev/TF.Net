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
    /// SHA-256("tfnet1/match\n" ‖ canonical({game, input, match, peers, rules_hash, seats, seed, tfnet})), with
    /// <paramref name="tfnet"/> the session's version and every other member copied from <paramref name="prepare"/>
    /// (a <c>match.prepare</c> message). False when a member is missing or cannot be canonicalised.
    /// </summary>
    public static bool TryAgreement(JsonElement prepare, int tfnet, out byte[] hash)
    {
        hash = [];
        if (!TryAgreementDocument(prepare, tfnet, out var canonical)) return false;
        var all = new byte[AgreementPrefix.Length + canonical.Length];
        AgreementPrefix.CopyTo(all, 0);
        canonical.CopyTo(all, AgreementPrefix.Length);
        hash = SHA256.HashData(all);
        return true;
    }

    static readonly string[] CopiedMembers = ["game", "input", "match", "peers", "rules_hash", "seats", "seed"];

    public static bool TryAgreementDocument(JsonElement prepare, int tfnet, out byte[] canonical)
    {
        canonical = [];
        var buffer = new ArrayBufferWriter<byte>();
        try
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                foreach (var name in CopiedMembers)
                {
                    if (!JsonRead.TryGet(prepare, name, out var value)) return false;
                    writer.WritePropertyName(name);
                    value.WriteTo(writer);
                }
                writer.WriteNumber("tfnet", tfnet);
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

/// <summary>protocol.md §4.1: <c>welcome.proof</c> = ECDSA P-256 by <c>welcome.key</c> over <c>"tfnet1/server" ‖ nonce ‖ SHA-256(ws URL)</c>.</summary>
internal static class ServerProofRules
{
    public static byte[] SignedBytes(ReadOnlySpan<byte> nonce, string webSocketUrl) =>
        P256.Concat("tfnet1/server", nonce.ToArray(), SHA256.HashData(Encoding.UTF8.GetBytes(webSocketUrl)));

    /// <summary>True when <paramref name="key"/> derives <paramref name="serverId"/> and <paramref name="proof"/> verifies.</summary>
    public static bool Verify(string serverId, ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, string webSocketUrl, ReadOnlySpan<byte> proof) =>
        nonce.Length == 32 && P256.IsPublicKey(key) && P256.IdOf(key) == serverId && P256.Verify(key, SignedBytes(nonce, webSocketUrl), proof);
}

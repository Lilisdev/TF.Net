using System.Text.Json;
using TfNet.Domain;

namespace TfNet.Session;

/// <summary>The hashes a device computes before play (protocol.md §5.1, §7). Results are base64url without padding.</summary>
public static class MatchAgreement
{
    /// <summary>SHA-256 of the RFC 8785 canonical JSON of <paramref name="rules"/>; null when the rules are not hashable JSON (§2).</summary>
    public static string? RulesHash(JsonElement rules) =>
        MatchHashing.TryRulesHash(rules, out var hash) ? Base64Url.Encode(hash) : null;

    /// <summary>
    /// <c>SHA-256("tfnet1/match\n" ‖ canonical({game, input, match, peers, rules_hash, seats, seed, tfnet}))</c>,
    /// with <paramref name="tfnet"/> the session's version and the other members copied from
    /// <paramref name="matchPrepare"/> (other members of it are ignored). Null when a member is missing or not hashable.
    /// </summary>
    public static string? Compute(JsonElement matchPrepare, int tfnet = 1) =>
        MatchHashing.TryAgreement(matchPrepare, tfnet, out var hash) ? Base64Url.Encode(hash) : null;
}

/// <summary>The server's proof of its signing key (protocol.md §4.1, <c>welcome.proof</c>).</summary>
public static class ServerProof
{
    /// <summary>
    /// True when <paramref name="key"/> (65-byte point) derives <paramref name="serverId"/> and <paramref name="proof"/>
    /// signs <c>"tfnet1/server" ‖ nonce ‖ SHA-256(ws URL)</c>; false for any malformed input.
    /// </summary>
    public static bool Verify(string serverId, ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, string webSocketUrl, ReadOnlySpan<byte> proof)
    {
        ArgumentNullException.ThrowIfNull(serverId);
        ArgumentNullException.ThrowIfNull(webSocketUrl);
        return ServerProofRules.Verify(serverId, key, nonce, webSocketUrl, proof);
    }
}

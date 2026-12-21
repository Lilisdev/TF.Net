using System.Text.Json;
using TfNet.Domain;

namespace TfNet.Session;

/// <summary>The hashes a device computes before play (protocol.md §5.1, §7). Results are base64url without padding.</summary>
public static class MatchAgreement
{
    /// <summary>SHA-256 of the RFC 8785 canonical JSON of <paramref name="rules"/>; null when the rules cannot be canonicalised.</summary>
    public static string? RulesHash(JsonElement rules) =>
        MatchHashing.TryRulesHash(rules, out var hash) ? Base64Url.Encode(hash) : null;

    /// <summary>
    /// <c>SHA-256("tfnet1/match\n" ‖ canonical({build, input, match, rules_hash, seats, seed}))</c>, where
    /// <paramref name="build"/> is this device's own <c>game.build</c> and the rest is copied from
    /// <c>match.prepare</c>. Null when a member cannot be canonicalised.
    /// </summary>
    public static string? Compute(string build, JsonElement input, string match, string rulesHash, JsonElement seats, string seed)
    {
        ArgumentNullException.ThrowIfNull(build);
        ArgumentNullException.ThrowIfNull(match);
        ArgumentNullException.ThrowIfNull(rulesHash);
        ArgumentNullException.ThrowIfNull(seed);
        return MatchHashing.TryAgreement(build, input, match, rulesHash, seats, seed, out var hash) ? Base64Url.Encode(hash) : null;
    }
}

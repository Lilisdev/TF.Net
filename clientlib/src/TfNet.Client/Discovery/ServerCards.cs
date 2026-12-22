using System.Security.Cryptography;
using TfNet.Domain;

namespace TfNet.Discovery;

/// <summary>The outcome of checking one card: <see cref="Card"/> when accepted, otherwise <see cref="Problem"/>.</summary>
/// <param name="Card">The accepted card, or null.</param>
/// <param name="Problem">Why the card was refused, or null.</param>
/// <param name="SignedBy">The server ID whose signature verified (rule 1), even when a later rule refused the card; null when it did not verify.</param>
public sealed record CardCheck(ServerCard? Card, DiscoveryProblem? Problem, string? SignedBy);

/// <summary>Signing and checking server cards (discovery.md §2), for clients and operators.</summary>
public static class ServerCards
{
    /// <summary>The largest document a client reads (discovery.md §4).</summary>
    public const int MaxDocumentBytes = CardRules.MaxDocumentBytes;

    /// <summary>
    /// Checks an envelope against rules 1–5 at <paramref name="now"/>. The stored-sequence part of rule 4 and
    /// rule 6 (capabilities) are done by discovery, which owns the sequence store and the network.
    /// </summary>
    public static CardCheck Verify(ReadOnlyMemory<byte> envelope, DateTimeOffset now)
    {
        var card = CardRules.Check(envelope, now, out var problem, out var signedBy);
        return card is null ? new CardCheck(null, DiscoveryMapping.ToPublic(problem), signedBy) : new CardCheck(DiscoveryMapping.ToPublic(card), null, signedBy);
    }

    /// <summary>A signed envelope for <paramref name="draft"/>, signed by <paramref name="key"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="key"/> is not a P-256 key.</exception>
    public static byte[] Sign(ECDsa key, ServerCardDraft draft)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(draft);
        return CardRules.Sign(key, DiscoveryMapping.ToData(draft));
    }

    /// <summary>The <c>server_id</c> of a P-256 key.</summary>
    /// <exception cref="ArgumentException"><paramref name="key"/> is not a P-256 key.</exception>
    public static string ServerIdOf(ECDsa key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return P256.IdOf(P256.ExportPublicKey(key));
    }

    /// <summary>The 65-byte public point of <paramref name="key"/> in base64url, as cards carry it (e.g. for <c>successor</c>).</summary>
    public static string PublicKeyOf(ECDsa key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Base64Url.Encode(P256.ExportPublicKey(key));
    }
}

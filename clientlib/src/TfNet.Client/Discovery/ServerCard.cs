namespace TfNet.Discovery;

/// <summary>A server card whose signature and rules 1–5 of discovery.md §2 hold.</summary>
/// <param name="ServerId">The ID of <paramref name="Key"/>: 32 lowercase hex digits.</param>
/// <param name="Key">The signing key, a 65-byte uncompressed P-256 point in base64url.</param>
/// <param name="Sequence">Unix time of <paramref name="Issued"/> in seconds.</param>
/// <param name="Issued">When the card was issued.</param>
/// <param name="Expires">When the card stops being valid.</param>
/// <param name="Name">The display name, or null for a revocation.</param>
/// <param name="Capabilities">The capabilities URL (<c>https://host/.well-known/tfnet</c>).</param>
/// <param name="Region">ISO 3166-1 alpha-2 code, or null.</param>
/// <param name="Contact">An https contact URL, or null.</param>
/// <param name="Successor">The next key (base64url) when the operator moves to a new key, or null.</param>
public sealed record ServerCard(
    string ServerId,
    string Key,
    long Sequence,
    DateTimeOffset Issued,
    DateTimeOffset Expires,
    string? Name,
    Uri Capabilities,
    string? Region,
    string? Contact,
    string? Successor)
{
    /// <summary>A card with a successor and no name: the old ID is withdrawn (discovery.md §2.1).</summary>
    public bool IsRevocation => Name is null;

    /// <summary>The server ID of <see cref="Successor"/>, or null.</summary>
    public string? SuccessorId => Successor is null ? null : Domain.CardRules.IdOfKey(Successor);
}

/// <summary>What an operator puts in a card; <see cref="ServerCards.Sign"/> adds the key and sequence.</summary>
/// <param name="Issued">Issue time; the sequence is its Unix time in seconds.</param>
/// <param name="Expires">Expiry; at most 30 days after <paramref name="Issued"/>.</param>
/// <param name="Name">1 to 32 printable characters, or null for a revocation.</param>
/// <param name="Capabilities">The capabilities URL.</param>
/// <param name="Region">ISO 3166-1 alpha-2, or null.</param>
/// <param name="Contact">An https URL, or null.</param>
/// <param name="Successor">The new public key (65-byte point, base64url), or null.</param>
public sealed record ServerCardDraft(
    DateTimeOffset Issued,
    DateTimeOffset Expires,
    string? Name,
    Uri Capabilities,
    string? Region = null,
    string? Contact = null,
    string? Successor = null);

/// <summary>Why a discovered entry is not shown as verified. Branch on these, never on log text.</summary>
public enum DiscoveryProblem
{
    /// <summary>The document is not valid JSON or does not match its schema.</summary>
    Malformed = 1,
    /// <summary>The card signature does not verify with its key.</summary>
    BadSignature,
    /// <summary>The card's ID is not the one the index lists.</summary>
    WrongServerId,
    /// <summary>Rule 2: the capabilities URL is not <c>https://host/.well-known/tfnet</c>.</summary>
    BadCapabilitiesUrl,
    /// <summary>Rule 3: issued more than 10 minutes in the future.</summary>
    NotYetValid,
    /// <summary>Rule 3: expired.</summary>
    Expired,
    /// <summary>Rule 3: valid for more than 30 days.</summary>
    ValidityTooLong,
    /// <summary>Rule 4: the sequence is not the Unix time of <c>issued</c>.</summary>
    BadSequence,
    /// <summary>Rule 4: the sequence is lower than the one stored for this server.</summary>
    RolledBack,
    /// <summary>Rule 5: bad name.</summary>
    BadName,
    /// <summary>Rule 5: bad region.</summary>
    BadRegion,
    /// <summary>The server ID was revoked by its operator.</summary>
    Revoked,
    /// <summary>Rule 6: the capabilities document names another <c>server_id</c>.</summary>
    CapabilitiesMismatch,
    /// <summary>The capabilities document is not valid JSON or does not match its schema.</summary>
    CapabilitiesMalformed,
    /// <summary>The document location is not allowed (not https, credentials, bad IPFS path).</summary>
    BadLocation,
    /// <summary>The host resolved to a loopback, private or link-local address.</summary>
    ForbiddenAddress,
    /// <summary>The server answered with a redirect, which is never followed.</summary>
    Redirected,
    /// <summary>The document exceeds 64 KiB.</summary>
    TooLarge,
    /// <summary>The per-document time limit or the discovery deadline passed.</summary>
    Timeout,
    /// <summary>Connection or HTTP failure.</summary>
    Unreachable,
    /// <summary>The discovery limits (entries per index, cards per discovery) were reached.</summary>
    LimitReached,
}

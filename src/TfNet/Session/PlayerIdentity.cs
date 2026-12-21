using System.Security.Cryptography;
using TfNet.Domain;

namespace TfNet.Session;

/// <summary>
/// A player's proven identity (protocol.md §4.2): an ECDSA P-256 key pair. The game keeps the private
/// key; losing it loses the identity. The key is never logged or sent, only its public point.
/// </summary>
public sealed class PlayerIdentity : IDisposable
{
    readonly ECDsa key;

    PlayerIdentity(ECDsa key)
    {
        this.key = key;
        var publicKey = P256.ExportPublicKey(key);
        PublicKey = publicKey;
        PlayerId = P256.IdOf(publicKey);
    }

    /// <summary>The 65-byte uncompressed public point.</summary>
    public ReadOnlyMemory<byte> PublicKey { get; }

    /// <summary>First 16 bytes of SHA-256(public key), lowercase hex.</summary>
    public string PlayerId { get; }

    /// <summary>A new random identity.</summary>
    public static PlayerIdentity Create() => new(ECDsa.Create(ECCurve.NamedCurves.nistP256));

    /// <summary>An identity from a stored PKCS#8 private key.</summary>
    /// <exception cref="ArgumentException">The key is not a P-256 key.</exception>
    /// <exception cref="CryptographicException">The bytes are not a PKCS#8 key.</exception>
    public static PlayerIdentity FromPkcs8(ReadOnlySpan<byte> pkcs8)
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportPkcs8PrivateKey(pkcs8, out _);
            return new PlayerIdentity(key);
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    /// <summary>The private key as PKCS#8, for the game to store.</summary>
    public byte[] ExportPkcs8() => key.ExportPkcs8PrivateKey();

    /// <summary>The P1363 signature over <c>"tfnet1/identify" ‖ server_id (16 bytes) ‖ challenge</c>.</summary>
    /// <exception cref="ArgumentException"><paramref name="serverId"/> is not 32 lowercase hex digits.</exception>
    public byte[] SignIdentify(string serverId, ReadOnlySpan<byte> challenge)
    {
        if (!Hex.TryDecodeId128(serverId, out var id)) throw new ArgumentException("server_id must be 32 lowercase hex digits.", nameof(serverId));
        return P256.Sign(key, P256.Concat("tfnet1/identify", id, challenge.ToArray()));
    }

    /// <summary>Checks an identify signature as a server does; false for any malformed input.</summary>
    public static bool VerifyIdentify(ReadOnlySpan<byte> publicKey, string serverId, ReadOnlySpan<byte> challenge, ReadOnlySpan<byte> signature) =>
        Hex.TryDecodeId128(serverId, out var id) && P256.Verify(publicKey, P256.Concat("tfnet1/identify", id, challenge.ToArray()), signature);

    /// <summary>The <c>player_id</c> of a public key, or null when it is not a P-256 point.</summary>
    public static string? PlayerIdOf(ReadOnlySpan<byte> publicKey) => P256.IsPublicKey(publicKey) ? P256.IdOf(publicKey) : null;

    /// <inheritdoc />
    public void Dispose() => key.Dispose();
}

using System.Security.Cryptography;
using System.Text;

namespace TfNet.Domain;

/// <summary>base64url without padding (protocol.md §2). Decoding is strict and total.</summary>
internal static class Base64Url
{
    public static string Encode(ReadOnlySpan<byte> bytes) => System.Buffers.Text.Base64Url.EncodeToString(bytes);

    /// <summary>Only the base64url alphabet, no padding, no whitespace, canonical trailing bits.</summary>
    public static bool TryDecode(string? text, out byte[] bytes)
    {
        bytes = [];
        if (text is null || text.Length % 4 == 1 || text.Length > 1 << 20) return false;
        foreach (var c in text)
        {
            if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_')) return false;
        }
        var buffer = new byte[System.Buffers.Text.Base64Url.GetMaxDecodedLength(text.Length)];
        if (!System.Buffers.Text.Base64Url.TryDecodeFromChars(text, buffer, out var written)) return false;
        bytes = buffer.AsSpan(0, written).ToArray();
        // Refuse non-canonical forms (unused trailing bits set) so one value has one spelling.
        return Encode(bytes) == text;
    }
}

/// <summary>Lowercase hexadecimal, as used for <c>server_id</c> and <c>player_id</c>.</summary>
internal static class Hex
{
    public static string Lower(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(bytes);

    public static bool IsId128(string? text)
    {
        if (text is null || text.Length != 32) return false;
        foreach (var c in text)
        {
            if (!(c is >= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        }
        return true;
    }

    public static bool TryDecodeId128(string? text, out byte[] bytes)
    {
        bytes = [];
        if (!IsId128(text)) return false;
        bytes = Convert.FromHexString(text!);
        return true;
    }
}

/// <summary>ECDSA P-256 / SHA-256 with IEEE P1363 signatures; keys are 65-byte uncompressed points.</summary>
internal static class P256
{
    public const int PublicKeyBytes = 65;
    public const int SignatureBytes = 64;

    /// <summary>The ID of a key: the first 16 bytes of SHA-256(key), lowercase hex (discovery.md §1, protocol.md §4.2).</summary>
    public static string IdOf(ReadOnlySpan<byte> publicKey) => Hex.Lower(SHA256.HashData(publicKey)[..16]);

    public static bool IsPublicKey(ReadOnlySpan<byte> key)
    {
        if (key.Length != PublicKeyBytes || key[0] != 4) return false;
        try
        {
            using var ecdsa = ECDsa.Create(ToParameters(key));
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>True when <paramref name="signature"/> is a valid P1363 signature of <paramref name="data"/>; false on any bad input.</summary>
    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != PublicKeyBytes || publicKey[0] != 4 || signature.Length != SignatureBytes) return false;
        try
        {
            using var ecdsa = ECDsa.Create(ToParameters(publicKey));
            return ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public static byte[] Sign(ECDsa key, ReadOnlySpan<byte> data) =>
        key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    /// <summary>The 65-byte uncompressed point of a P-256 key; throws for any other curve.</summary>
    public static byte[] ExportPublicKey(ECDsa key)
    {
        var parameters = key.ExportParameters(includePrivateParameters: false);
        if (parameters.Curve.Oid?.Value != ECCurve.NamedCurves.nistP256.Oid.Value || parameters.Q.X is null || parameters.Q.Y is null)
            throw new ArgumentException("The key must be an ECDSA P-256 key.", nameof(key));
        var point = new byte[PublicKeyBytes];
        point[0] = 4;
        parameters.Q.X.CopyTo(point, 1);
        parameters.Q.Y.CopyTo(point, 33);
        return point;
    }

    static ECParameters ToParameters(ReadOnlySpan<byte> key) => new()
    {
        Curve = ECCurve.NamedCurves.nistP256,
        Q = new ECPoint { X = key[1..33].ToArray(), Y = key[33..65].ToArray() },
    };

    public static byte[] Concat(string prefix, params ReadOnlySpan<byte[]> parts)
    {
        var head = Encoding.UTF8.GetBytes(prefix);
        var total = head.Length;
        foreach (var part in parts) total += part.Length;
        var all = new byte[total];
        head.CopyTo(all, 0);
        var at = head.Length;
        foreach (var part in parts)
        {
            part.CopyTo(all, at);
            at += part.Length;
        }
        return all;
    }
}

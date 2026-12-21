using System.Text.Json;
using TfNet.Domain;

namespace TfNet;

/// <summary>RFC 8785 canonical JSON, the encoding TF.Net hashes (protocol.md §5.1, §7).</summary>
public static class Rfc8785
{
    /// <summary>The canonical UTF-8 bytes of <paramref name="value"/>; false when it cannot be encoded exactly
    /// (integer literal above 2^53, non-finite number, lone surrogate, duplicate member name, nesting over 64).</summary>
    public static bool TryCanonicalize(JsonElement value, out byte[] canonical) => CanonicalJson.TryEncode(value, out canonical);
}

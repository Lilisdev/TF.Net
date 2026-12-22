using System.Text.Json;
using TfNet.Domain;

namespace TfNet.Session;

/// <summary>RFC 8785 canonical JSON, the encoding TF.Net hashes (protocol.md §2, §5.1, §7).</summary>
public static class Rfc8785
{
    /// <summary>The canonical UTF-8 bytes of <paramref name="value"/>; false when it is not hashable JSON (protocol.md §2):
    /// an integer beyond ±(2^53 − 1), a non-finite number, a lone surrogate, a duplicate member name, or nesting over 64.</summary>
    public static bool TryCanonicalize(JsonElement value, out byte[] canonical) => CanonicalJson.TryEncode(value, out canonical);
}

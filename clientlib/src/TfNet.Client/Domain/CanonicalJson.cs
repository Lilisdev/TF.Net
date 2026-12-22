using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace TfNet.Domain;

/// <summary>
/// RFC 8785 (JCS) canonical JSON for the values TF.Net hashes (protocol.md §5.1, §7). Total: any value
/// it cannot encode exactly (a lone surrogate, a duplicate member name, an integer literal beyond
/// ±(2^53 − 1), a number that is not finite) gives <c>false</c>, never an exception (protocol.md §2).
/// </summary>
internal static class CanonicalJson
{
    const long MaxExactInteger = 9007199254740991; // 2^53 − 1, the largest integer every peer reads exactly
    static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static bool TryEncode(JsonElement value, out byte[] canonical)
    {
        var text = new StringBuilder();
        if (!TryWrite(value, text, depth: 0))
        {
            canonical = [];
            return false;
        }
        try
        {
            canonical = StrictUtf8.GetBytes(text.ToString());
            return true;
        }
        catch (EncoderFallbackException)
        {
            canonical = [];
            return false;
        }
    }

    static bool TryWrite(JsonElement value, StringBuilder text, int depth)
    {
        if (depth > 64) return false;
        switch (value.ValueKind)
        {
            case JsonValueKind.Null: text.Append("null"); return true;
            case JsonValueKind.True: text.Append("true"); return true;
            case JsonValueKind.False: text.Append("false"); return true;
            case JsonValueKind.Number: return TryWriteNumber(value.GetRawText(), text);
            case JsonValueKind.String: return TryWriteString(value, text);
            case JsonValueKind.Array:
                text.Append('[');
                var first = true;
                foreach (var item in value.EnumerateArray())
                {
                    if (!first) text.Append(',');
                    first = false;
                    if (!TryWrite(item, text, depth + 1)) return false;
                }
                text.Append(']');
                return true;
            case JsonValueKind.Object:
                var members = new List<(string Name, JsonElement Value)>();
                foreach (var member in value.EnumerateObject())
                {
                    string name;
                    try { name = member.Name; }
                    catch (InvalidOperationException) { return false; }
                    if (!IsWellFormed(name)) return false;
                    members.Add((name, member.Value));
                }
                // RFC 8785 §3.2.3: member names sorted by their UTF-16 code units.
                members.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
                text.Append('{');
                for (int i = 0; i < members.Count; i++)
                {
                    if (i > 0)
                    {
                        if (members[i].Name == members[i - 1].Name) return false;
                        text.Append(',');
                    }
                    AppendString(members[i].Name, text);
                    text.Append(':');
                    if (!TryWrite(members[i].Value, text, depth + 1)) return false;
                }
                text.Append('}');
                return true;
            default:
                return false;
        }
    }

    static bool TryWriteString(JsonElement value, StringBuilder text)
    {
        string s;
        try { s = value.GetString() ?? ""; }
        catch (InvalidOperationException) { return false; }
        if (!IsWellFormed(s)) return false;
        AppendString(s, text);
        return true;
    }

    static bool IsWellFormed(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]))
            {
                if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])) return false;
                i++;
            }
            else if (char.IsLowSurrogate(s[i])) return false;
        }
        return true;
    }

    static void AppendString(string s, StringBuilder text)
    {
        text.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': text.Append("\\\""); break;
                case '\\': text.Append("\\\\"); break;
                case '\b': text.Append("\\b"); break;
                case '\f': text.Append("\\f"); break;
                case '\n': text.Append("\\n"); break;
                case '\r': text.Append("\\r"); break;
                case '\t': text.Append("\\t"); break;
                default:
                    if (c < 0x20) text.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else text.Append(c);
                    break;
            }
        }
        text.Append('"');
    }

    static bool TryWriteNumber(string raw, StringBuilder text)
    {
        if (raw.AsSpan().IndexOfAny('.', 'e', 'E') < 0)
        {
            // An integer literal: exact, and only within ±(2^53 − 1) (larger values travel as strings, §2).
            if (!long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer)) return false;
            if (integer > MaxExactInteger || integer < -MaxExactInteger) return false;
            text.Append(integer.ToString(CultureInfo.InvariantCulture));
            return true;
        }
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) || !double.IsFinite(d)) return false;
        AppendEcmaScriptNumber(d, text);
        return true;
    }

    /// <summary>The ECMAScript Number::toString form (RFC 8785 §3.2.2.3).</summary>
    static void AppendEcmaScriptNumber(double d, StringBuilder text)
    {
        if (d == 0) { text.Append('0'); return; }
        if (d == Math.Floor(d) && Math.Abs(d) < 1e21)
        {
            text.Append(new BigInteger(d).ToString(CultureInfo.InvariantCulture));
            return;
        }
        if (d < 0) text.Append('-');
        // "R" is the shortest round-trip form; read its digits and decimal exponent.
        var shortest = Math.Abs(d).ToString("R", CultureInfo.InvariantCulture);
        var exponentAt = shortest.IndexOf('E');
        var mantissa = exponentAt < 0 ? shortest : shortest[..exponentAt];
        var exponent = exponentAt < 0 ? 0 : int.Parse(shortest.AsSpan(exponentAt + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var point = mantissa.IndexOf('.');
        var digits = point < 0 ? mantissa : mantissa.Remove(point, 1);
        var pointAt = point < 0 ? mantissa.Length : point;
        var leading = 0;
        while (leading < digits.Length - 1 && digits[leading] == '0') leading++;
        digits = digits[leading..].TrimEnd('0');
        if (digits.Length == 0) digits = "0";
        int k = digits.Length, n = pointAt - leading + exponent; // value = 0.digits × 10^n
        if (k <= n && n <= 21) text.Append(digits).Append('0', n - k);
        else if (0 < n && n <= 21) text.Append(digits, 0, n).Append('.').Append(digits, n, k - n);
        else if (-6 < n && n <= 0) text.Append("0.").Append('0', -n).Append(digits);
        else
        {
            var e = n - 1;
            text.Append(digits[0]);
            if (k > 1) text.Append('.').Append(digits, 1, k - 1);
            text.Append('e').Append(e < 0 ? '-' : '+').Append(Math.Abs(e).ToString(CultureInfo.InvariantCulture));
        }
    }
}

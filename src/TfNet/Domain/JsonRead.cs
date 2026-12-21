using System.Text.Json;

namespace TfNet.Domain;

/// <summary>
/// Total readers over untrusted JSON: every getter answers false (or null) for a missing member, a
/// null, a wrong type or an out-of-range value, and never throws.
/// </summary>
internal static class JsonRead
{
    public static readonly JsonDocumentOptions Options = new() { MaxDepth = 32, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false };

    /// <summary>Parses one JSON document; false for malformed UTF-8 or JSON.</summary>
    public static bool TryParse(ReadOnlyMemory<byte> utf8, out JsonDocument document)
    {
        try
        {
            document = JsonDocument.Parse(utf8, Options);
            return true;
        }
        catch (JsonException)
        {
            document = null!;
            return false;
        }
        catch (ArgumentException)
        {
            document = null!;
            return false;
        }
    }

    public static bool TryGet(JsonElement obj, string name, out JsonElement value)
    {
        value = default;
        if (obj.ValueKind != JsonValueKind.Object) return false;
        var found = false;
        foreach (var member in obj.EnumerateObject())
        {
            if (!member.NameEquals(name)) continue;
            if (found) return false; // a duplicate member is ambiguous: refuse it
            value = member.Value;
            found = true;
        }
        return found;
    }

    /// <summary>True when the member is absent or JSON null.</summary>
    public static bool IsAbsentOrNull(JsonElement obj, string name) =>
        !HasMember(obj, name) || (TryGet(obj, name, out var v) && v.ValueKind == JsonValueKind.Null);

    public static bool HasMember(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object) return false;
        foreach (var member in obj.EnumerateObject())
        {
            if (member.NameEquals(name)) return true;
        }
        return false;
    }

    public static string? String(JsonElement obj, string name, int maxLength = 4096)
    {
        if (!TryGet(obj, name, out var v) || v.ValueKind != JsonValueKind.String) return null;
        try
        {
            var s = v.GetString();
            return s is not null && s.Length <= maxLength ? s : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public static bool TryInt64(JsonElement obj, string name, out long value)
    {
        value = 0;
        return TryGet(obj, name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out value);
    }

    public static bool TryInt32(JsonElement obj, string name, int min, int max, out int value)
    {
        value = 0;
        if (!TryGet(obj, name, out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var n)) return false;
        if (n < min || n > max) return false;
        value = n;
        return true;
    }

    public static bool TryUInt32(JsonElement obj, string name, out uint value)
    {
        value = 0;
        return TryGet(obj, name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetUInt32(out value);
    }

    public static bool TryBool(JsonElement obj, string name, out bool value)
    {
        value = false;
        if (!TryGet(obj, name, out var v)) return false;
        if (v.ValueKind == JsonValueKind.True) { value = true; return true; }
        return v.ValueKind == JsonValueKind.False;
    }

    public static bool TryArray(JsonElement obj, string name, int maxItems, out JsonElement array)
    {
        array = default;
        if (!TryGet(obj, name, out var v) || v.ValueKind != JsonValueKind.Array || v.GetArrayLength() > maxItems) return false;
        array = v;
        return true;
    }

    public static bool TryObject(JsonElement obj, string name, out JsonElement value)
    {
        value = default;
        if (!TryGet(obj, name, out var v) || v.ValueKind != JsonValueKind.Object) return false;
        value = v;
        return true;
    }

    /// <summary>An array of strings; null when any item is not a string.</summary>
    public static IReadOnlyList<string>? Strings(JsonElement obj, string name, int maxItems = 256, int maxLength = 256)
    {
        if (!TryArray(obj, name, maxItems, out var array)) return null;
        var list = new List<string>(array.GetArrayLength());
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) return null;
            string? s;
            try { s = item.GetString(); }
            catch (InvalidOperationException) { return null; }
            if (s is null || s.Length > maxLength) return null;
            list.Add(s);
        }
        return list;
    }

    /// <summary>A standalone copy of an element that outlives its document.</summary>
    public static JsonElement Detach(JsonElement value) => value.Clone();
}

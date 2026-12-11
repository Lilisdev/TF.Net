using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace TF.Net.Json;

/// <summary>
/// The /ws message frame: a serde externally tagged enum, <c>{"Tag": body}</c> (docs/protocol.md §0.2).
/// A field-less message is <c>{}</c> or <c>[]</c>; both are accepted.
/// </summary>
public static class TfNetJson
{
    /// <summary>Same settings as the server's serde types: nulls are written unless a member says otherwise.</summary>
    public static JsonSerializerOptions Options => TfNetJsonContext.Default.Options;

    /// <exception cref="FormatException">The frame is not an object with exactly one member.</exception>
    public static (string Tag, JsonElement Body) ReadFrame(string frame)
    {
        using var document = JsonDocument.Parse(frame);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new FormatException("a message is a JSON object");
        using var members = root.EnumerateObject();
        if (!members.MoveNext()) throw new FormatException("a message has one member, its tag");
        var tag = members.Current.Name;
        var body = members.Current.Value.Clone();
        if (members.MoveNext()) throw new FormatException("a message has one member, its tag");
        return (tag, body);
    }

    public static T ReadBody<T>(JsonElement body)
    {
        var info = (JsonTypeInfo<T>)Options.GetTypeInfo(typeof(T));
        return body.Deserialize(info) ?? throw new FormatException($"null {typeof(T).Name}");
    }

    public static string WriteFrame<T>(string tag, T body)
    {
        var info = (JsonTypeInfo<T>)Options.GetTypeInfo(typeof(T));
        return "{" + JsonSerializer.Serialize(tag, TfNetJsonContext.Default.String) + ":" + JsonSerializer.Serialize(body, info) + "}";
    }

    public static string Write<T>(T value) => JsonSerializer.Serialize(value, (JsonTypeInfo<T>)Options.GetTypeInfo(typeof(T)));

    public static T Read<T>(string json) =>
        JsonSerializer.Deserialize(json, (JsonTypeInfo<T>)Options.GetTypeInfo(typeof(T))) ?? throw new FormatException($"null {typeof(T).Name}");

    public static JsonElement ToElement<T>(T value) =>
        JsonSerializer.SerializeToElement(value, (JsonTypeInfo<T>)Options.GetTypeInfo(typeof(T)));
}

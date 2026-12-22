using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
namespace TfNet.Domain;

/// <summary>Why a discovery document or card is refused (the Domain's codes; <c>TfNet.Discovery.DiscoveryProblem</c> names them for the public API).</summary>
internal enum CardProblem
{
    Malformed = 1,
    BadSignature,
    WrongServerId,
    BadCapabilitiesUrl,
    NotYetValid,
    Expired,
    ValidityTooLong,
    BadSequence,
    RolledBack,
    BadName,
    BadRegion,
    Revoked,
    CapabilitiesMismatch,
    CapabilitiesMalformed,
    BadLocation,
    ForbiddenAddress,
    Redirected,
    TooLarge,
    Timeout,
    Unreachable,
    LimitReached,
}

/// <summary>A card whose signature and rules 1–5 hold.</summary>
internal sealed record CardData(string ServerId, string Key, long Sequence, DateTimeOffset Issued, DateTimeOffset Expires, string? Name, Uri Capabilities,
    string? Region, string? Contact, string? Successor);

/// <summary>What an operator signs.</summary>
internal sealed record CardDraftData(DateTimeOffset Issued, DateTimeOffset Expires, string? Name, Uri Capabilities, string? Region, string? Contact, string? Successor);

/// <summary>Signed card envelopes and rules 1–5 of discovery.md §2. Total over hostile input.</summary>
internal static class CardRules
{
    public const int MaxDocumentBytes = 64 * 1024;
    static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(10);
    static readonly TimeSpan MaxValidity = TimeSpan.FromDays(30);
    static readonly string[] DateFormats = ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"];

    public static string? IdOfKey(string base64Key) =>
        Base64Url.TryDecode(base64Key, out var key) && P256.IsPublicKey(key) ? P256.IdOf(key) : null;

    /// <summary>Checks an envelope document; <paramref name="problem"/> is set when the result is null.</summary>
    public static CardData? Check(ReadOnlyMemory<byte> envelope, DateTimeOffset now, out CardProblem problem, out string? signedBy)
    {
        problem = CardProblem.Malformed;
        signedBy = null;
        if (envelope.Length > MaxDocumentBytes || !JsonRead.TryParse(envelope, out var document)) return null;
        using (document)
        {
            var root = document.RootElement;
            if (!Base64Url.TryDecode(JsonRead.String(root, "card", 2 * MaxDocumentBytes), out var cardBytes)) return null;
            if (!Base64Url.TryDecode(JsonRead.String(root, "signature", 128), out var signature)) return null;
            return CheckCard(cardBytes, signature, now, out problem, out signedBy);
        }
    }

    /// <summary><paramref name="signedBy"/> is the server ID whose signature verified, even when a later rule refuses the card.</summary>
    public static CardData? CheckCard(byte[] cardBytes, byte[] signature, DateTimeOffset now, out CardProblem problem, out string? signedBy)
    {
        problem = CardProblem.Malformed;
        signedBy = null;
        if (!JsonRead.TryParse(cardBytes, out var document)) return null;
        using (document)
        {
            var card = document.RootElement;
            if (card.ValueKind != JsonValueKind.Object || JsonRead.String(card, "tfnet") != "card/1") return null;
            var keyText = JsonRead.String(card, "key", 128);
            if (!Base64Url.TryDecode(keyText, out var key) || !P256.IsPublicKey(key)) return null;

            // Rule 1.
            if (!P256.Verify(key, P256.Concat("tfnet1/card", cardBytes), signature))
            {
                problem = CardProblem.BadSignature;
                return null;
            }
            signedBy = P256.IdOf(key);

            if (!JsonRead.TryInt64(card, "sequence", out var sequence) || sequence < 0) return null;
            if (!TryDate(JsonRead.String(card, "issued", 64), out var issued) || !TryDate(JsonRead.String(card, "expires", 64), out var expires)) return null;
            if (expires <= issued) return null;
            var capabilitiesText = JsonRead.String(card, "capabilities", 512);
            if (capabilitiesText is null) return null;

            string? successor = null;
            if (!JsonRead.IsAbsentOrNull(card, "successor"))
            {
                successor = JsonRead.String(card, "successor", 128);
                if (!Base64Url.TryDecode(successor, out var next) || !P256.IsPublicKey(next)) return null;
            }

            string? contact = null;
            if (JsonRead.HasMember(card, "contact"))
            {
                contact = JsonRead.String(card, "contact", 512);
                if (contact is null || !contact.StartsWith("https://", StringComparison.Ordinal)) return null;
            }

            // Rule 2.
            if (!TryCapabilitiesUrl(capabilitiesText, out var capabilities))
            {
                problem = CardProblem.BadCapabilitiesUrl;
                return null;
            }

            // Rule 3, compared without date arithmetic on untrusted values (no overflow).
            if (now < issued && issued - now > ClockSkew)
            {
                problem = CardProblem.NotYetValid;
                return null;
            }
            if (now >= expires)
            {
                problem = CardProblem.Expired;
                return null;
            }
            if (expires - issued > MaxValidity)
            {
                problem = CardProblem.ValidityTooLong;
                return null;
            }

            // Rule 4 (the stored-sequence half is checked by the caller, which owns the store).
            if (sequence != issued.ToUnixTimeSeconds())
            {
                problem = CardProblem.BadSequence;
                return null;
            }

            // Rule 5.
            string? name;
            if (JsonRead.TryGet(card, "name", out var nameValue) && nameValue.ValueKind == JsonValueKind.Null)
            {
                name = null;
                if (successor is null)
                {
                    problem = CardProblem.BadName;
                    return null;
                }
            }
            else
            {
                name = JsonRead.String(card, "name", 256);
                if (!IsName(name, 32))
                {
                    problem = CardProblem.BadName;
                    return null;
                }
            }

            string? region = null;
            if (JsonRead.HasMember(card, "region"))
            {
                region = JsonRead.String(card, "region", 8);
                if (region is null || region.Length != 2 || !char.IsAsciiLetterUpper(region[0]) || !char.IsAsciiLetterUpper(region[1]))
                {
                    problem = CardProblem.BadRegion;
                    return null;
                }
            }

            return new CardData(P256.IdOf(key), keyText!, sequence, issued, expires, name, capabilities, region, contact, successor);
        }
    }

    /// <summary>Encodes and signs a card the way discovery.md §2 describes; returns the envelope document.</summary>
    public static byte[] Sign(ECDsa key, CardDraftData draft)
    {
        var publicKey = P256.ExportPublicKey(key);
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("tfnet", "card/1");
            writer.WriteString("key", Base64Url.Encode(publicKey));
            writer.WriteNumber("sequence", draft.Issued.ToUnixTimeSeconds());
            writer.WriteString("issued", FormatDate(draft.Issued));
            writer.WriteString("expires", FormatDate(draft.Expires));
            if (draft.Name is null) writer.WriteNull("name");
            else writer.WriteString("name", draft.Name);
            writer.WriteString("capabilities", draft.Capabilities.OriginalString);
            if (draft.Region is not null) writer.WriteString("region", draft.Region);
            if (draft.Contact is not null) writer.WriteString("contact", draft.Contact);
            if (draft.Successor is null) writer.WriteNull("successor");
            else writer.WriteString("successor", draft.Successor);
            writer.WriteEndObject();
        }
        var cardBytes = buffer.WrittenSpan.ToArray();
        var signature = P256.Sign(key, P256.Concat("tfnet1/card", cardBytes));
        return Encoding.UTF8.GetBytes($"{{\"card\":\"{Base64Url.Encode(cardBytes)}\",\"signature\":\"{Base64Url.Encode(signature)}\"}}");
    }

    public static string FormatDate(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    static bool TryDate(string? text, out DateTimeOffset value)
    {
        value = default;
        return text is not null && DateTimeOffset.TryParseExact(text, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out value)
            && (text.EndsWith('Z') || text.Length > 6 && text[^6] is '+' or '-');
    }

    /// <summary>Rule 2: exactly <c>https://&lt;host&gt;/.well-known/tfnet</c>, no credentials, query or fragment.</summary>
    public static bool TryCapabilitiesUrl(string text, out Uri url)
    {
        url = null!;
        const string scheme = "https://", path = "/.well-known/tfnet";
        if (!text.StartsWith(scheme, StringComparison.Ordinal) || !text.EndsWith(path, StringComparison.Ordinal)) return false;
        var authority = text[scheme.Length..^path.Length];
        if (authority.Length == 0 || authority.AsSpan().IndexOfAny("/?#@\\ ") >= 0) return false;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeHttps) return false;
        if (parsed.UserInfo.Length > 0 || parsed.Query.Length > 0 || parsed.Fragment.Length > 0 || parsed.AbsolutePath != path) return false;
        url = parsed;
        return true;
    }

    /// <summary>1..max Unicode scalars, none a control, format, surrogate, private-use or unassigned character.</summary>
    public static bool IsPrintable(string? text, int min, int max)
    {
        if (text is null) return false;
        int count = 0;
        var at = 0;
        while (at < text.Length)
        {
            if (Rune.DecodeFromUtf16(text.AsSpan(at), out var rune, out var used) != System.Buffers.OperationStatus.Done) return false;
            switch (Rune.GetUnicodeCategory(rune))
            {
                case UnicodeCategory.Control:
                case UnicodeCategory.Format:
                case UnicodeCategory.Surrogate:
                case UnicodeCategory.PrivateUse:
                case UnicodeCategory.OtherNotAssigned:
                case UnicodeCategory.LineSeparator:
                case UnicodeCategory.ParagraphSeparator:
                    return false;
            }
            at += used;
            if (++count > max) return false;
        }
        return count >= min && text.Trim().Length > 0;
    }

    /// <summary>A display name (protocol.md §2): 1 to <paramref name="max"/> printable scalars, in NFC.</summary>
    public static bool IsName(string? text, int max) => IsPrintable(text, 1, max) && text!.IsNormalized(NormalizationForm.FormC);
}

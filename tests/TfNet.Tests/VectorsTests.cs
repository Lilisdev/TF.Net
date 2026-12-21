using System.Text.Json;
using TfNet.Discovery;
using TfNet.Input;
using TfNet.Session;
using Xunit;

namespace TfNet.Tests;

/// <summary>protocol/vectors/vectors.json: every value recomputed through the public API.</summary>
public sealed class VectorsTests
{
    static readonly JsonElement Vectors = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "vectors", "vectors.json"))).RootElement;
    static readonly DateTimeOffset CardTime = DateTimeOffset.Parse("2026-12-22T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    static string S(JsonElement e, string name) => e.GetProperty(name).GetString()!;

    [Fact]
    public void Identify_signature_verifies_and_player_id_matches()
    {
        var v = Vectors.GetProperty("identify");
        var key = B64.Decode(S(v, "key"));
        var challenge = B64.Decode(S(v, "challenge"));
        var signature = B64.Decode(S(v, "signature"));
        Assert.True(PlayerIdentity.VerifyIdentify(key, S(v, "server_id"), challenge, signature));
        Assert.Equal(S(v, "player_id"), PlayerIdentity.PlayerIdOf(key));

        // A changed challenge, server or signature byte must not verify.
        var bad = (byte[])signature.Clone();
        bad[10] ^= 1;
        Assert.False(PlayerIdentity.VerifyIdentify(key, S(v, "server_id"), challenge, bad));
        Assert.False(PlayerIdentity.VerifyIdentify(key, "00000000000000000000000000000000", challenge, signature));
    }

    [Fact]
    public void Identify_signature_from_a_new_identity_verifies()
    {
        using var identity = PlayerIdentity.Create();
        var challenge = new byte[32];
        var signature = identity.SignIdentify("c866801fa25611c867497e43c6b75182", challenge);
        Assert.True(PlayerIdentity.VerifyIdentify(identity.PublicKey.Span, "c866801fa25611c867497e43c6b75182", challenge, signature));
        Assert.Equal(identity.PlayerId, PlayerIdentity.PlayerIdOf(identity.PublicKey.Span));
        using var restored = PlayerIdentity.FromPkcs8(identity.ExportPkcs8());
        Assert.Equal(identity.PlayerId, restored.PlayerId);
    }

    [Fact]
    public void Card_verifies_and_server_id_matches()
    {
        var v = Vectors.GetProperty("card");
        var envelope = JsonSerializer.SerializeToUtf8Bytes(v.GetProperty("envelope"));
        var check = ServerCards.Verify(envelope, CardTime);
        // Rule 1: the signature verifies with the card's key, whose ID is the expected server_id.
        Assert.Equal(S(v, "server_id"), check.SignedBy);
        // Rules 2 to 5 hold too: the card is accepted as it is.
        Assert.Null(check.Problem);
    }

    [Fact]
    public void Card_signed_with_ServerCards_Sign_verifies()
    {
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var issued = DateTimeOffset.Parse("2026-12-21T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var envelope = ServerCards.Sign(key, new ServerCardDraft(issued, issued.AddDays(30), "EXAMPLE", new Uri("https://play.example/.well-known/tfnet"), "FR"));
        var check = ServerCards.Verify(envelope, CardTime);
        Assert.Null(check.Problem);
        Assert.Equal(ServerCards.ServerIdOf(key), check.Card!.ServerId);
        Assert.Equal(issued.ToUnixTimeSeconds(), check.Card.Sequence);
    }

    [Fact]
    public void Card_with_an_altered_byte_is_refused_as_bad_signature()
    {
        var env = Vectors.GetProperty("card").GetProperty("envelope");
        var cardBytes = B64.Decode(S(env, "card"));
        var text = System.Text.Encoding.UTF8.GetString(cardBytes).Replace("EXAMPLE", "EXAMPLF", StringComparison.Ordinal);
        var forged = JsonSerializer.SerializeToUtf8Bytes(new { card = B64.Encode(System.Text.Encoding.UTF8.GetBytes(text)), signature = S(env, "signature") });
        var check = ServerCards.Verify(forged, CardTime);
        Assert.Equal(DiscoveryProblem.BadSignature, check.Problem);
        Assert.Null(check.SignedBy);
    }

    [Fact]
    public void Rules_hash_matches()
    {
        var v = Vectors.GetProperty("rules_hash");
        Assert.True(Rfc8785.TryCanonicalize(v.GetProperty("rules"), out var canonical));
        Assert.Equal(S(v, "canonical"), System.Text.Encoding.UTF8.GetString(canonical));
        Assert.Equal(S(v, "rules_hash"), MatchAgreement.RulesHash(v.GetProperty("rules")));
    }

    [Fact]
    public void Agreement_matches()
    {
        var v = Vectors.GetProperty("agreement");
        var agreement = MatchAgreement.Compute(S(v, "build"), v.GetProperty("input"), S(v, "match"), S(v, "rules_hash"), v.GetProperty("seats"), S(v, "seed"));
        Assert.Equal(S(v, "agreement"), agreement);
        // Another build gives another agreement.
        Assert.NotEqual(agreement, MatchAgreement.Compute("other", v.GetProperty("input"), S(v, "match"), S(v, "rules_hash"), v.GetProperty("seats"), S(v, "seed")));
    }

    [Fact]
    public void Input_datagram_bytes_match()
    {
        var v = Vectors.GetProperty("datagram_input");
        var tag = MatchTag.Of(S(v, "match"));
        Assert.Equal(S(v, "match_tag"), tag.ToString());
        var ticks = v.GetProperty("inputs_hex").EnumerateArray().Select(t => (ReadOnlyMemory<byte>)Convert.FromHexString(t.GetString()!)).ToList();
        var datagram = new InputDatagram(tag, (byte)v.GetProperty("from").GetInt32(), v.GetProperty("first_tick").GetUInt32(), ticks);
        var bytes = PeerDatagrams.Write(datagram);
        Assert.Equal(S(v, "bytes_hex"), Convert.ToHexStringLower(bytes));

        Assert.True(PeerDatagrams.TryRead(bytes, tag, out var read));
        var input = Assert.IsType<InputDatagram>(read);
        Assert.Equal(120u, input.FirstTick);
        Assert.Equal(2, input.Ticks.Count);
        Assert.Equal("01000003", Convert.ToHexStringLower(input.Ticks[1].Span));
    }

    [Theory]
    [InlineData("{\"b\":1,\"a\":[true,false,null],\"\\u00e9\":\"x\\n\"}", "{\"a\":[true,false,null],\"b\":1,\"\u00e9\":\"x\\n\"}")]
    [InlineData("{\"n\":1.5e3,\"m\":0.000001,\"k\":1e-7,\"j\":-0.0,\"i\":1e21}", "{\"i\":1e+21,\"j\":0,\"k\":1e-7,\"m\":0.000001,\"n\":1500}")]
    [InlineData("{\"\\ud83d\\ude00\":1,\"\\uffff\":2}", "{\"\ud83d\ude00\":1,\"\uffff\":2}")]
    public void Canonical_json_follows_rfc8785(string input, string expected)
    {
        using var doc = JsonDocument.Parse(input);
        Assert.True(Rfc8785.TryCanonicalize(doc.RootElement, out var canonical));
        Assert.Equal(expected, System.Text.Encoding.UTF8.GetString(canonical));
    }

    [Theory]
    [InlineData("{\"a\":1,\"a\":2}")]
    [InlineData("{\"a\":9007199254740993}")]
    [InlineData("\"\\ud800\"")]
    public void Canonical_json_refuses_values_it_cannot_encode_exactly(string input)
    {
        using var doc = JsonDocument.Parse(input);
        Assert.False(Rfc8785.TryCanonicalize(doc.RootElement, out _));
    }
}

static class B64
{
    public static byte[] Decode(string s) => System.Buffers.Text.Base64Url.DecodeFromChars(s);
    public static string Encode(byte[] b) => System.Buffers.Text.Base64Url.EncodeToString(b);
}

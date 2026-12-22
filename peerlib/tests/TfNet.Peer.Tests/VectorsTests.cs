using System.Text.Json;
using Xunit;

namespace TfNet.Peer.Tests;

/// <summary>The §9.1 datagram vector of protocols/vectors/vectors.json, recomputed through the public API.</summary>
public sealed class VectorsTests
{
    static readonly JsonElement Vectors = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "vectors", "vectors.json"))).RootElement;

    static string S(JsonElement e, string name) => e.GetProperty(name).GetString()!;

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
}

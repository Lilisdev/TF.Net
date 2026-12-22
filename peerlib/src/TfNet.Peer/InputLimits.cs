namespace TfNet.Peer;

/// <summary>Size limits of the §9.1 input exchange that the session also checks on <c>match.prepare</c>.</summary>
public static class InputLimits
{
    /// <summary>An INPUT for one tick must fit a relayed datagram: 7 + 5 + seats × input_bytes + 21 ≤ 1200 (§9.1).</summary>
    public const int MaxInputBytesPerTick = 1200 - 7 - 5 - 21;
}

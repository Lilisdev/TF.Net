namespace TfNet.Peer;

/// <summary>Settings of <see cref="RelayClient.OpenAsync"/>.</summary>
public sealed record RelayClientOptions
{
    /// <summary>Allows loopback, private and link-local relay addresses (local tests only); refused by default (<see cref="AddressPolicy"/>).</summary>
    public bool AllowPrivateAddresses { get; init; }

    /// <summary>How long HELLO is repeated before <see cref="RelayProblem.NoAnswer"/>.</summary>
    public TimeSpan BindTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Clock for HELLO retries, keep-alives and the bind timeout.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Receives <c>relay.*</c> events.</summary>
    public ITfNetLog Log { get; init; } = NullTfNetLog.Instance;

    /// <summary>Throws when a setting is out of range.</summary>
    /// <exception cref="ArgumentException">A setting is invalid.</exception>
    public void Validate()
    {
        if (BindTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(BindTimeout), BindTimeout, "BindTimeout must be positive.");
        ArgumentNullException.ThrowIfNull(TimeProvider);
        ArgumentNullException.ThrowIfNull(Log);
    }
}

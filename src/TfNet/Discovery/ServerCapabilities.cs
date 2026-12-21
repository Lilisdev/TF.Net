namespace TfNet.Discovery;

/// <summary>A game and the versions a server accepts.</summary>
/// <param name="Id">The game ID.</param>
/// <param name="Versions">Accepted versions.</param>
public sealed record GameSupport(string Id, IReadOnlyList<string> Versions);

/// <summary>
/// What a server offers (protocol.md §3). A feature that is absent reads off (<c>false</c>, empty, 0).
/// </summary>
/// <param name="Lobbies">Lobbies.</param>
/// <param name="Queues">Queue names.</param>
/// <param name="Relay">The UDP relay (§8.2).</param>
/// <param name="Turn">TURN credentials (§8.3).</param>
/// <param name="Spectators">Spectators per lobby; 0 when off.</param>
/// <param name="ServerBots">Bots the server can run on a seat.</param>
/// <param name="Reports">Match reports.</param>
/// <param name="Leaderboard">Leaderboards and profiles.</param>
/// <param name="Rating">The rating system, or null.</param>
public sealed record ServerFeatures(
    bool Lobbies,
    IReadOnlyList<string> Queues,
    bool Relay,
    bool Turn,
    int Spectators,
    IReadOnlyList<string> ServerBots,
    bool Reports,
    bool Leaderboard,
    string? Rating);

/// <summary>A server's limits (protocol.md §12). An absent limit reads as the protocol minimum.</summary>
/// <param name="FrameBytes">Largest WebSocket frame (≥ 16384).</param>
/// <param name="MessagesPerSecond">Messages per second per session (≥ 10).</param>
/// <param name="LocalPlayers">Players per device.</param>
/// <param name="Seats">Seats per lobby.</param>
/// <param name="ReportBytes">Largest report body, or null.</param>
/// <param name="ReportDays">How long reports are kept, or null.</param>
public sealed record ServerLimits(int FrameBytes, int MessagesPerSecond, int LocalPlayers, int Seats, long? ReportBytes, int? ReportDays);

/// <summary>A server's capabilities document (<c>GET https://host/.well-known/tfnet</c>).</summary>
/// <param name="ServerId">The ID of the server's signing key.</param>
/// <param name="Name">Display name.</param>
/// <param name="WebSocket">The <c>wss://</c> session endpoint.</param>
/// <param name="Games">Supported games.</param>
/// <param name="Features">Offered features.</param>
/// <param name="Limits">Limits.</param>
public sealed record ServerCapabilities(string ServerId, string Name, Uri WebSocket, IReadOnlyList<GameSupport> Games, ServerFeatures Features, ServerLimits Limits);

/// <summary>A server found by discovery. <see cref="Verified"/> is true only when its card holds every rule of discovery.md §2, including rule 6.</summary>
/// <param name="Id">The <c>server_id</c> the index listed.</param>
/// <param name="Name">The card's name, or null when no card was accepted.</param>
/// <param name="Card">The accepted card, or null.</param>
/// <param name="Capabilities">The capabilities document, when it was read and matched.</param>
/// <param name="Verified">Every rule holds.</param>
/// <param name="Problem">Why it is not verified, or null.</param>
/// <param name="SuccessorId">The ID its card names as successor (discovery.md §2.1), or null.</param>
/// <param name="PreviousId">The ID this server succeeded (followed once), so a game can move a favourite; or null.</param>
public sealed record DiscoveredServer(
    string Id,
    string? Name,
    ServerCard? Card,
    ServerCapabilities? Capabilities,
    bool Verified,
    DiscoveryProblem? Problem,
    string? SuccessorId = null,
    string? PreviousId = null);

/// <summary>A discovery or capabilities failure, with a stable <see cref="Problem"/> code.</summary>
public sealed class DiscoveryException : Exception
{
    /// <summary>Creates the exception.</summary>
    public DiscoveryException(DiscoveryProblem problem) : base("TF.Net discovery: " + problem) => Problem = problem;

    /// <summary>Creates the exception.</summary>
    public DiscoveryException() : this(DiscoveryProblem.Malformed) { }

    /// <summary>Creates the exception.</summary>
    public DiscoveryException(string message) : base(message) => Problem = DiscoveryProblem.Malformed;

    /// <summary>Creates the exception.</summary>
    public DiscoveryException(string message, Exception innerException) : base(message, innerException) => Problem = DiscoveryProblem.Malformed;

    /// <summary>What went wrong; branch on this, never on <see cref="Exception.Message"/>.</summary>
    public DiscoveryProblem Problem { get; }
}

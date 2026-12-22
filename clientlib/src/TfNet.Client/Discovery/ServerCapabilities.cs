namespace TfNet.Discovery;

/// <summary>A game and the versions a server accepts.</summary>
/// <param name="Id">The game ID.</param>
/// <param name="Versions">Accepted versions.</param>
public sealed record GameSupport(string Id, IReadOnlyList<string> Versions);

/// <summary>One matchmaking queue of a server (protocol.md §3, §6).</summary>
/// <param name="Name">The name to give <c>queue.join</c>.</param>
/// <param name="Game">The game ID.</param>
/// <param name="Players">Seats filled before a match starts.</param>
/// <param name="Rated">Whether matches change ratings.</param>
/// <param name="Input">The input settings its matches use.</param>
public sealed record ServerQueue(string Name, string Game, int Players, bool Rated, Session.MatchInput Input);

/// <summary>
/// What a server offers (protocol.md §3). A feature that is absent reads off (<c>false</c>, empty, 0).
/// </summary>
/// <param name="Lobbies">Lobbies.</param>
/// <param name="Queues">Matchmaking queues.</param>
/// <param name="Relay">The UDP relay (§8.2).</param>
/// <param name="Turn">TURN credentials (§8.3).</param>
/// <param name="Direct">Direct WebRTC links (§8.1).</param>
/// <param name="Spectators">Spectators per lobby; 0 when off.</param>
/// <param name="ServerBots">Bots the server can run on a seat.</param>
/// <param name="Reports">Match reports.</param>
/// <param name="Leaderboard">Leaderboards and profiles.</param>
/// <param name="Rating">The rating system, or null.</param>
public sealed record ServerFeatures(
    bool Lobbies,
    IReadOnlyList<ServerQueue> Queues,
    bool Relay,
    bool Turn,
    bool Direct,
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
/// <param name="Versions">The protocol versions the server speaks (<c>tfnet</c>).</param>
/// <param name="ServerId">The ID of the server's signing key.</param>
/// <param name="Name">Display name.</param>
/// <param name="WebSocket">The <c>wss://</c> session endpoint.</param>
/// <param name="Games">Supported games.</param>
/// <param name="Features">Offered features.</param>
/// <param name="Limits">Limits.</param>
public sealed record ServerCapabilities(IReadOnlyList<int> Versions, string ServerId, string Name, Uri WebSocket, IReadOnlyList<GameSupport> Games, ServerFeatures Features, ServerLimits Limits);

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

/// <summary>Maps the Domain's discovery data to the public records.</summary>
internal static class DiscoveryMapping
{
    // The two enums share their names; parsing by name keeps them aligned even if one is reordered.
    public static DiscoveryProblem ToPublic(Domain.CardProblem problem) => Enum.Parse<DiscoveryProblem>(problem.ToString());

    public static DiscoveryProblem? ToPublic(Domain.CardProblem? problem) => problem is { } p ? ToPublic(p) : null;

    public static ServerCard ToPublic(Domain.CardData c) => new(c.ServerId, c.Key, c.Sequence, c.Issued, c.Expires, c.Name, c.Capabilities, c.Region, c.Contact, c.Successor);

    public static Domain.CardDraftData ToData(ServerCardDraft d) => new(d.Issued, d.Expires, d.Name, d.Capabilities, d.Region, d.Contact, d.Successor);

    public static ServerCapabilities ToPublic(Domain.CapabilitiesData c) => new(c.Versions, c.ServerId, c.Name, c.WebSocket,
        [.. c.Games.Select(g => new GameSupport(g.Id, g.Versions))],
        new ServerFeatures(c.Features.Lobbies, [.. c.Features.Queues.Select(q => new ServerQueue(q.Name, q.Game, q.Players, q.Rated, Session.SessionMapping.ToPublic(q.Input)))],
            c.Features.Relay, c.Features.Turn, c.Features.Direct, c.Features.Spectators, c.Features.ServerBots, c.Features.Reports, c.Features.Leaderboard, c.Features.Rating),
        new ServerLimits(c.Limits.FrameBytes, c.Limits.MessagesPerSecond, c.Limits.LocalPlayers, c.Limits.Seats, c.Limits.ReportBytes, c.Limits.ReportDays));
}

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

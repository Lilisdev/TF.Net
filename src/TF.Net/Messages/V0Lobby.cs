using System.Text.Json.Serialization;

namespace TF.Net.Messages.V0;

// The v0 lobby model (protocol/schema/v0/lobby.json, docs/protocol.md §3). PascalCase on the wire. Where
// servers and clients write different forms, the field accepts both: JoinCode null (server) or "" (client),
// EndGameChoice null (server) or [] (client). Members written by one side only are omitted when null.

public sealed record Lobby
{
    public string Name { get; init; } = "";
    public string RoomId { get; init; } = "";
    public int MaxPlayers { get; init; } = 2;
    public List<Player> Players { get; init; } = [];
    public List<Player> Spectators { get; init; } = [];
    public GameData GameData { get; init; } = new();

    /// <summary>Null from a server before the first match, [] from a client.</summary>
    public List<EndGameVote>? EndGameChoice { get; init; }

    public bool InGame { get; init; }
    public List<Player> MatchPlayers { get; init; } = [];
    public List<CustomMod> Mods { get; init; } = [];

    /// <summary>Standard, QuickPlay, Private or Ranked.</summary>
    public string Kind { get; init; } = "Standard";

    /// <summary>Null from a server without a code, "" from a client.</summary>
    public string? JoinCode { get; init; }

    public Series? Series { get; init; }
    public List<RankedSeat> RankedSeats { get; init; } = [];
    public List<List<string>> RelayedPairs { get; init; } = [];
    public bool IsCheckingConnections { get; init; }
    public bool IsReportEnabled { get; init; }
    public bool IsSpectatorHosted { get; init; }
    public bool HostEditing { get; init; }
    public List<int> ClosedSeats { get; init; } = [];

    /// <summary>Client only (computed on the client, written back, ignored by servers).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? MissingVariants { get; init; }
}

public sealed record Player
{
    public string Name { get; init; } = "";
    public int ArcherIndex { get; init; }
    public int ArcherAltIndex { get; init; }
    public bool Ready { get; init; }
    public string RoomPeerId { get; init; } = "";
    public bool IsHost { get; init; }
    public int Seat { get; init; }

    /// <summary>TowerFall.Allegiance; -1 = Neutral.</summary>
    public int Team { get; init; } = -1;

    public string CustomArcherId { get; init; } = "";
    public List<string> ArcherMods { get; init; } = [];
    public bool? StartsWithoutHat { get; init; }
    public List<string> CustomVariants { get; init; } = [];
    public bool UseInstantReplay { get; init; }
    public bool HaveModifiedGameFiles { get; init; }
    public string Platform { get; init; } = "";
    public int? InputDelay { get; init; }
    public int LocalIndex { get; init; }
}

public sealed record GameData
{
    public int MapId { get; init; } = -1;

    /// <summary>TowerFall.Modes (int).</summary>
    public int Mode { get; init; }

    /// <summary>TowerFall.MatchSettings.MatchLengths (int).</summary>
    public int MatchLength { get; init; }

    public List<string> Variants { get; init; } = [];
    public int Seed { get; init; }
    public int BestOf { get; init; }
}

/// <summary>A lobby mod entry. <c>Data["Version"]</c> carries the mod version (docs/protocol.md §9.1).</summary>
public sealed record CustomMod
{
    public const string VersionKey = "Version";

    public string Name { get; init; } = "";
    public Dictionary<string, string> Data { get; init; } = [];
}

public sealed record EndGameVote
{
    public string RoomPeerId { get; init; } = "";

    /// <summary>Rematch, Archer or Continue.</summary>
    public string Choice { get; init; } = "";
}

public sealed record RankedSeat
{
    public int Seat { get; init; }
    public int Rating { get; init; }
    public bool Provisional { get; init; }
    public int? Delta { get; init; }

    /// <summary>Extended servers only (docs/protocol.md §4); clients may drop it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Bot { get; init; }

    /// <summary>Client only (written as null); servers ignore it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FavoriteArcher? FavoriteArcher { get; init; }
}

public sealed record FavoriteArcher
{
    public int Archer { get; init; }
    public int ArcherAlt { get; init; }
    public string CustomArcherId { get; init; } = "";
}

public sealed record Series
{
    public int BestOf { get; init; }
    public List<List<int>> Sides { get; init; } = [];
    public List<SeriesGame> Games { get; init; } = [];

    /// <summary>InProgress, Finished or Aborted.</summary>
    public string Status { get; init; } = "InProgress";

    public int? WinnerSide { get; init; }
    public int? PickerSide { get; init; }
    public int? NextMapId { get; init; }
    public string? AbortReason { get; init; }
    public bool AwaitingResult { get; init; }
    public List<SeriesPick> Picks { get; init; } = [];
    public int? ForfeitSide { get; init; }
}

public sealed record SeriesGame
{
    public int MapId { get; init; }
    public int WinnerSide { get; init; }
    public List<int> Scores { get; init; } = [];
}

public sealed record SeriesPick
{
    public int Seat { get; init; }
    public int MapId { get; init; }
}

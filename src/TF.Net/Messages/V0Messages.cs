using System.Text.Json.Serialization;

namespace TF.Net.Messages.V0;

// v0 /ws message bodies that carry the lobby model (docs/protocol.md §3-4). The frame is
// {"Tag": body}: see TfNetJson.ReadFrame / WriteFrame and the Tag constants.

public static class Tags
{
    public const string CreateLobby = "CreateLobby";
    public const string UpdatePlayer = "UpdatePlayer";
    public const string UpdateLobbySettings = "UpdateLobbySettings";
    public const string MatchEnded = "MatchEnded";
    public const string GetLobbiesResponse = "GetLobbiesResponse";
    public const string CreateLobbyResponse = "CreateLobbyResponse";
    public const string JoinLobbyResponse = "JoinLobbyResponse";
    public const string PrivateJoinResult = "PrivateJoinResult";
    public const string LobbyUpdate = "LobbyUpdate";
    public const string QuickPlayMatchFound = "QuickPlayMatchFound";
    public const string RankedMatchFound = "RankedMatchFound";
    public const string StartLobby = "StartLobby";
}

public sealed record CreateLobby
{
    [JsonPropertyName("lobby")] public Lobby Lobby { get; init; } = new();
    [JsonPropertyName("local_players")] public int LocalPlayers { get; init; } = 1;
}

public sealed record UpdatePlayer
{
    [JsonPropertyName("player")] public Player Player { get; init; } = new();
}

public sealed record UpdateLobbySettings
{
    [JsonPropertyName("max_players")] public int MaxPlayers { get; init; }
    [JsonPropertyName("game_data")] public GameData GameData { get; init; } = new();
    [JsonPropertyName("mods")] public List<CustomMod> Mods { get; init; } = [];
}

public sealed record GetLobbiesResponse
{
    [JsonPropertyName("lobbies")] public List<Lobby> Lobbies { get; init; } = [];
}

/// <summary>Body of CreateLobbyResponse.</summary>
public sealed record LobbyResult
{
    [JsonPropertyName("success")] public bool Success { get; init; }
    [JsonPropertyName("message")] public string Message { get; init; } = "";
    [JsonPropertyName("lobby")] public Lobby? Lobby { get; init; }
}

/// <summary>Body of JoinLobbyResponse and PrivateJoinResult.</summary>
public sealed record JoinResult
{
    [JsonPropertyName("success")] public bool Success { get; init; }
    [JsonPropertyName("message")] public string Message { get; init; } = "";
    [JsonPropertyName("room_peer_id")] public string RoomPeerId { get; init; } = "";
    [JsonPropertyName("lobby")] public Lobby? Lobby { get; init; }
}

public sealed record LobbyUpdate
{
    [JsonPropertyName("lobby")] public Lobby Lobby { get; init; } = new();
}

/// <summary>Body of QuickPlayMatchFound and RankedMatchFound.</summary>
public sealed record MatchFound
{
    [JsonPropertyName("lobby")] public Lobby Lobby { get; init; } = new();
    [JsonPropertyName("room_peer_id")] public string RoomPeerId { get; init; } = "";
}

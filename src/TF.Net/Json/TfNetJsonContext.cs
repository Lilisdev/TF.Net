using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace TF.Net.Json;

/// <summary>Source-generated System.Text.Json metadata for every TF.Net v0 record (no reflection, AOT-safe).</summary>
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(Messages.V0.Lobby))]
[JsonSerializable(typeof(Messages.V0.Player))]
[JsonSerializable(typeof(Messages.V0.GameData))]
[JsonSerializable(typeof(Messages.V0.CustomMod))]
[JsonSerializable(typeof(Messages.V0.MatchEnded))]
[JsonSerializable(typeof(Messages.V0.CreateLobby))]
[JsonSerializable(typeof(Messages.V0.UpdatePlayer))]
[JsonSerializable(typeof(Messages.V0.UpdateLobbySettings))]
[JsonSerializable(typeof(Messages.V0.GetLobbiesResponse))]
[JsonSerializable(typeof(Messages.V0.LobbyResult))]
[JsonSerializable(typeof(Messages.V0.JoinResult))]
[JsonSerializable(typeof(Messages.V0.LobbyUpdate))]
[JsonSerializable(typeof(Messages.V0.MatchFound))]
public sealed partial class TfNetJsonContext : JsonSerializerContext;

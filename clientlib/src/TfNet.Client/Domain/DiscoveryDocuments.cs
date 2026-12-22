using System.Text.Json;

namespace TfNet.Domain;

internal sealed record GameSupportData(string Id, IReadOnlyList<string> Versions);

/// <summary>One of <c>features.queues</c> (protocol.md §3, §6).</summary>
internal sealed record QueueData(string Name, string Game, int Players, bool Rated, InputData Input);

internal sealed record FeaturesData(bool Lobbies, IReadOnlyList<QueueData> Queues, bool Relay, bool Turn, bool Direct, int Spectators, IReadOnlyList<string> ServerBots,
    bool Reports, bool Leaderboard, string? Rating);

internal sealed record LimitsData(int FrameBytes, int MessagesPerSecond, int LocalPlayers, int Seats, long? ReportBytes, int? ReportDays);

internal sealed record CapabilitiesData(IReadOnlyList<int> Versions, string ServerId, string Name, Uri WebSocket, IReadOnlyList<GameSupportData> Games, FeaturesData Features, LimitsData Limits);

/// <summary>One index entry (discovery.md §3).</summary>
internal readonly record struct IndexEntry(string Id, string Card);

/// <summary>Index and capabilities parsing. Total: a bad index gives null; a bad entry is skipped alone.</summary>
internal static class DiscoveryDocuments
{
    public const int MaxIndexEntries = 512;

    /// <summary>The entries of an index; null when the document itself is unusable. Bad entries are counted in <paramref name="skipped"/>.</summary>
    public static IReadOnlyList<IndexEntry>? ReadIndex(ReadOnlyMemory<byte> utf8, out int skipped)
    {
        skipped = 0;
        if (!JsonRead.TryParse(utf8, out var document)) return null;
        using (document)
        {
            var root = document.RootElement;
            if (JsonRead.String(root, "tfnet") != "index/1" || !JsonRead.TryGet(root, "servers", out var servers) || servers.ValueKind != JsonValueKind.Array) return null;
            var entries = new List<IndexEntry>();
            foreach (var item in servers.EnumerateArray())
            {
                if (entries.Count + skipped >= MaxIndexEntries)
                {
                    skipped++;
                    continue;
                }
                var id = JsonRead.String(item, "id", 32);
                var card = JsonRead.String(item, "card", DocumentLocation.MaxLength);
                if (!Hex.IsId128(id) || card is null || card.Length == 0)
                {
                    skipped++;
                    continue;
                }
                entries.Add(new IndexEntry(id!, card));
            }
            return entries;
        }
    }

    /// <summary>A capabilities document; null when malformed.</summary>
    public static CapabilitiesData? ReadCapabilities(ReadOnlyMemory<byte> utf8)
    {
        if (!JsonRead.TryParse(utf8, out var document)) return null;
        using (document)
        {
            var root = document.RootElement;
            // protocol.md §3: the versions the server speaks; this client needs 1.
            if (!JsonRead.TryArray(root, "tfnet", 16, out var versionArray)) return null;
            var versions = new List<int>();
            foreach (var v in versionArray.EnumerateArray())
            {
                if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var version) || version < 1) return null;
                versions.Add(version);
            }
            if (!versions.Contains(1)) return null;
            var serverId = JsonRead.String(root, "server_id", 32);
            var name = JsonRead.String(root, "name", 64);
            var ws = JsonRead.String(root, "ws", 512);
            if (!Hex.IsId128(serverId) || !CardRules.IsName(name, 32) || ws is null) return null;
            if (!ws.StartsWith("wss://", StringComparison.Ordinal) || !Uri.TryCreate(ws, UriKind.Absolute, out var wsUri)
                || wsUri.UserInfo.Length > 0 || wsUri.Query.Length > 0 || wsUri.Fragment.Length > 0) return null;

            if (!JsonRead.TryArray(root, "games", 256, out var gamesArray)) return null;
            var games = new List<GameSupportData>();
            foreach (var game in gamesArray.EnumerateArray())
            {
                var id = JsonRead.String(game, "id", 64);
                var gameVersions = JsonRead.Strings(game, "versions", 64, 32);
                if (id is null || gameVersions is null) return null;
                games.Add(new GameSupportData(id, gameVersions));
            }

            if (!JsonRead.TryObject(root, "features", out var f) || !JsonRead.TryObject(root, "limits", out var l)) return null;
            var features = new FeaturesData(
                Flag(f, "lobbies"),
                Queues(f),
                Flag(f, "relay"),
                Flag(f, "turn"),
                Flag(f, "direct"),
                JsonRead.TryInt32(f, "spectators", 0, 1_000_000, out var spectators) ? spectators : 0,
                OptionalStrings(f, "server_bots") ?? [],
                Flag(f, "reports"),
                Flag(f, "leaderboard"),
                JsonRead.String(f, "rating", 64));
            var limits = new LimitsData(
                JsonRead.TryInt32(l, "frame_bytes", 16384, 16 << 20, out var frame) ? frame : 16384,
                JsonRead.TryInt32(l, "messages_per_second", 10, 100_000, out var mps) ? mps : 10,
                JsonRead.TryInt32(l, "local_players", 1, 16, out var local) ? local : 1,
                JsonRead.TryInt32(l, "seats", 1, 64, out var seats) ? seats : 1,
                JsonRead.TryInt64(l, "report_bytes", out var reportBytes) && reportBytes >= 0 ? reportBytes : null,
                JsonRead.TryInt32(l, "report_days", 0, 100_000, out var days) ? days : null);
            return new CapabilitiesData(versions, serverId!, name!, wsUri, games, features, limits);
        }
    }

    // A feature reads off unless it is exactly true (protocol.md §3: off or failed reads false).
    static bool Flag(JsonElement obj, string name) => JsonRead.TryBool(obj, name, out var value) && value;

    static IReadOnlyList<string>? OptionalStrings(JsonElement obj, string name) => JsonRead.Strings(obj, name, 64, 64);

    /// <summary><c>features.queues</c>; a queue that is not well formed is left out (it costs only itself).</summary>
    static IReadOnlyList<QueueData> Queues(JsonElement features)
    {
        var queues = new List<QueueData>();
        if (!JsonRead.TryArray(features, "queues", 64, out var array)) return queues;
        foreach (var q in array.EnumerateArray())
        {
            var name = JsonRead.String(q, "name", 32);
            var game = JsonRead.String(q, "game", 64);
            if (name is null || name.Length == 0 || game is null || !JsonRead.TryInt32(q, "players", 2, 64, out var players) || !JsonRead.TryBool(q, "rated", out var rated)
                || !JsonRead.TryObject(q, "input", out var input) || SessionMessages.ReadInput(input) is not { } inputData) continue;
            queues.Add(new QueueData(name, game, players, rated, inputData));
        }
        return queues;
    }
}

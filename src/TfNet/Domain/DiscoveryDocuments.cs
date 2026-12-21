using System.Text.Json;
using TfNet.Discovery;

namespace TfNet.Domain;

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
    public static ServerCapabilities? ReadCapabilities(ReadOnlyMemory<byte> utf8)
    {
        if (!JsonRead.TryParse(utf8, out var document)) return null;
        using (document)
        {
            var root = document.RootElement;
            if (!JsonRead.TryInt32(root, "tfnet", 1, 1, out _)) return null;
            var serverId = JsonRead.String(root, "server_id", 32);
            var name = JsonRead.String(root, "name", 64);
            var ws = JsonRead.String(root, "ws", 512);
            if (!Hex.IsId128(serverId) || !CardRules.IsPrintable(name, 1, 32) || ws is null) return null;
            if (!ws.StartsWith("wss://", StringComparison.Ordinal) || !Uri.TryCreate(ws, UriKind.Absolute, out var wsUri)
                || wsUri.UserInfo.Length > 0 || wsUri.Query.Length > 0 || wsUri.Fragment.Length > 0) return null;

            if (!JsonRead.TryArray(root, "games", 256, out var gamesArray)) return null;
            var games = new List<GameSupport>();
            foreach (var game in gamesArray.EnumerateArray())
            {
                var id = JsonRead.String(game, "id", 64);
                var versions = JsonRead.Strings(game, "versions", 64, 32);
                if (id is null || versions is null) return null;
                games.Add(new GameSupport(id, versions));
            }

            if (!JsonRead.TryObject(root, "features", out var f) || !JsonRead.TryObject(root, "limits", out var l)) return null;
            var features = new ServerFeatures(
                Flag(f, "lobbies"),
                OptionalStrings(f, "queues") ?? [],
                Flag(f, "relay"),
                Flag(f, "turn"),
                JsonRead.TryInt32(f, "spectators", 0, 1_000_000, out var spectators) ? spectators : 0,
                OptionalStrings(f, "server_bots") ?? [],
                Flag(f, "reports"),
                Flag(f, "leaderboard"),
                JsonRead.String(f, "rating", 64));
            var limits = new ServerLimits(
                JsonRead.TryInt32(l, "frame_bytes", 16384, 16 << 20, out var frame) ? frame : 16384,
                JsonRead.TryInt32(l, "messages_per_second", 10, 100_000, out var mps) ? mps : 10,
                JsonRead.TryInt32(l, "local_players", 1, 64, out var local) ? local : 1,
                JsonRead.TryInt32(l, "seats", 1, 64, out var seats) ? seats : 1,
                JsonRead.TryInt64(l, "report_bytes", out var reportBytes) && reportBytes >= 0 ? reportBytes : null,
                JsonRead.TryInt32(l, "report_days", 0, 100_000, out var days) ? days : null);
            return new ServerCapabilities(serverId!, name!, wsUri, games, features, limits);
        }
    }

    // A feature reads off unless it is exactly true (protocol.md §3: off or failed reads false).
    static bool Flag(JsonElement obj, string name) => JsonRead.TryBool(obj, name, out var value) && value;

    static IReadOnlyList<string>? OptionalStrings(JsonElement obj, string name) => JsonRead.Strings(obj, name, 64, 64);
}

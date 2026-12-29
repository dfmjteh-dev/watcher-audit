using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Watcher.Server;

// Только счётчики записей: права, группы, конфиги и heartbeat читаются живыми.
internal sealed record InventoryFacts(int Segments = 0, long SegmentBytes = 0,
    int Terminal = 0, long TerminalBytes = 0, DateTime? LastTerminal = null, int RecentTerminal = 0);

public sealed partial class Db
{
    private readonly object _inventoryFactsLock = new();
    private readonly object _inventoryBuildLock = new();
    private readonly Dictionary<long, (DateTime At, IReadOnlyDictionary<string, InventoryFacts> Value)> _inventoryFacts = [];
    private long _inventoryFactsVersion;
    internal static readonly TimeSpan InventoryFactsMaxAge = TimeSpan.FromMinutes(1);

    internal void InvalidateInventoryFacts()
    {
        lock (_inventoryFactsLock)
        {
            _inventoryFactsVersion++;
            _inventoryFacts.Clear();
        }
    }

    internal IReadOnlyDictionary<string, InventoryFacts> PreparedInventoryFacts(DateTime? since, bool refresh = false)
    {
        long key = since?.ToUniversalTime().Ticks ?? 0;
        lock (_inventoryFactsLock)
            if (!refresh && _inventoryFacts.TryGetValue(key, out var cached) && DateTime.UtcNow - cached.At < InventoryFactsMaxAge)
                return cached.Value;
        // Подготовка идёт вне блокировки чтения: прежний срез доступен во время пересчёта.
        lock (_inventoryBuildLock)
        {
            while (true)
            {
                long version;
                lock (_inventoryFactsLock)
                {
                    if (!refresh && _inventoryFacts.TryGetValue(key, out var cached) && DateTime.UtcNow - cached.At < InventoryFactsMaxAge)
                        return cached.Value;
                    version = _inventoryFactsVersion;
                }
                var value = BuildInventoryFacts(since);
                lock (_inventoryFactsLock)
                {
                    if (version != _inventoryFactsVersion) continue;
                    if (!_inventoryFacts.ContainsKey(key) && _inventoryFacts.Count >= 8)
                        _inventoryFacts.Remove(_inventoryFacts.MinBy(p => p.Value.At).Key);
                    _inventoryFacts[key] = (DateTime.UtcNow, value);
                    return value;
                }
            }
        }
    }

    private IReadOnlyDictionary<string, InventoryFacts> BuildInventoryFacts(DateTime? since)
    {
        using var c = Open();
        using var tx = c.BeginTransaction(deferred: true);
        var cut = (since ?? DateTime.UtcNow.AddDays(-1)).ToUniversalTime().ToString("o");
        var values = new Dictionary<string, InventoryFacts>(StringComparer.Ordinal);
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            // GROUP BY иначе выбирал индекс host и перебирал всю историю видео.
            cmd.CommandText = @"SELECT host, COUNT(*), COALESCE(SUM(size_bytes),0)
FROM segments INDEXED BY ix_segments_started WHERE started_at >= $cut GROUP BY host";
            cmd.Parameters.AddWithValue("$cut", cut);
            using var r = cmd.ExecuteReader();
            while (r.Read()) values[r.GetString(0)] = new(r.GetInt32(1), r.GetInt64(2));
        }
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = @"SELECT host, COUNT(*), COALESCE(SUM(size_bytes),0), MAX(started_at),
SUM(CASE WHEN started_at >= $cut THEN 1 ELSE 0 END) FROM terminal_sessions GROUP BY host";
            cmd.Parameters.AddWithValue("$cut", cut);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string host = r.GetString(0);
                values[host] = (values.GetValueOrDefault(host) ?? new InventoryFacts()) with
                {
                    Terminal = r.GetInt32(1),
                    TerminalBytes = r.GetInt64(2),
                    LastTerminal = r.IsDBNull(3) ? null : DateTime.Parse(r.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    RecentTerminal = r.GetInt32(4),
                };
            }
        }
        tx.Commit();
        return values;
    }

    // Для страницы обновлений нужны только живые группы, а не вся статистика записей.
    public Dictionary<string, (long? GroupId, string? GroupName)> HostGroupsByName()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT h.name,h.group_id,g.name FROM hosts h LEFT JOIN host_groups g ON g.id=h.group_id";
        var values = new Dictionary<string, (long?, string?)>(StringComparer.Ordinal);
        using var r = cmd.ExecuteReader();
        while (r.Read()) values[r.GetString(0)] = (r.IsDBNull(1) ? null : r.GetInt64(1), r.IsDBNull(2) ? null : r.GetString(2));
        return values;
    }
}

using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text.Json;

namespace Watcher.Server;

internal enum BatchResult { Stored, Duplicate, Invalid, Collision, Expired, Denied }

public sealed partial class Db
{
    private static void SessionInputCounters(SqliteConnection c)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            ALTER TABLE activity_batches ADD COLUMN mouse_clicks INTEGER;
            ALTER TABLE activity_batches ADD COLUMN key_presses INTEGER;
            ALTER TABLE activity_batches ADD COLUMN mouse_move_ms INTEGER;
            """;
        cmd.ExecuteNonQuery();
    }

    private static void ActivityDetails(SqliteConnection c)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            ALTER TABLE activity_intervals ADD COLUMN page TEXT;
            ALTER TABLE activity_batches ADD COLUMN recent_ms INTEGER;
            ALTER TABLE activity_batches ADD COLUMN idle_ms INTEGER;
            ALTER TABLE activity_batches ADD COLUMN unknown_ms INTEGER;
            """;
        cmd.ExecuteNonQuery();
    }

    private static void ActivityTables(SqliteConnection c)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE activity_batches (
                id INTEGER PRIMARY KEY AUTOINCREMENT, host_id INTEGER NOT NULL, batch_id TEXT NOT NULL,
                session_id TEXT NOT NULL, session_user TEXT NOT NULL, revision INTEGER NOT NULL,
                started_at TEXT NOT NULL, ended_at TEXT NOT NULL, digest BLOB NOT NULL,
                UNIQUE(host_id, batch_id));
            CREATE INDEX ix_batches_session ON activity_batches(host_id, session_id, started_at);
            CREATE INDEX ix_batches_host ON activity_batches(host_id, started_at);
            CREATE INDEX ix_batches_age ON activity_batches(ended_at);
            CREATE TABLE activity_intervals (
                id INTEGER PRIMARY KEY AUTOINCREMENT, batch INTEGER NOT NULL,
                started_at TEXT NOT NULL, ended_at TEXT NOT NULL, process TEXT NOT NULL, title TEXT, site TEXT);
            CREATE INDEX ix_intervals_batch ON activity_intervals(batch, started_at);
            CREATE INDEX ix_intervals_time ON activity_intervals(started_at);
            CREATE TABLE activity_removed(host_id INTEGER NOT NULL, batch_id TEXT NOT NULL,
                expires TEXT NOT NULL, PRIMARY KEY(host_id, batch_id));
            CREATE INDEX ix_activity_removed_expires ON activity_removed(expires);
            CREATE TRIGGER activity_batch_delete AFTER DELETE ON activity_batches BEGIN
                DELETE FROM activity_intervals WHERE batch=OLD.id;
            END;
            CREATE TRIGGER activity_host_delete AFTER DELETE ON hosts BEGIN
                DELETE FROM activity_batches WHERE host_id=OLD.id;
                DELETE FROM activity_removed WHERE host_id=OLD.id;
            END;
            ALTER TABLE hosts ADD COLUMN activity_epoch INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE report_dirty ADD COLUMN generation INTEGER NOT NULL DEFAULT 0;
            """;
        cmd.ExecuteNonQuery();
    }

    internal BatchResult IngestActivity(AgentIdentity agent, ActivityBatch batch, DateTime now, int retentionDays)
    {
        if (!batch.Valid() || batch.EndUtc > now.AddMinutes(2)) return BatchResult.Invalid;
        if (batch.StartUtc < now.AddHours(-48)) return BatchResult.Expired;
        using var c = Open();
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT h.name, h.config_json, g.config_json, g.retention_days
            FROM hosts h JOIN agent_credentials a ON a.host_id=h.id
            LEFT JOIN host_groups g ON g.id=h.group_id
            WHERE h.id=$host AND a.id=$cred AND a.kind='video' AND a.revoked_at IS NULL
              AND h.policy_revision=$revision
            """;
        cmd.Parameters.AddWithValue("$host", agent.HostId);
        cmd.Parameters.AddWithValue("$cred", agent.CredentialId);
        cmd.Parameters.AddWithValue("$revision", batch.PolicyRevision);
        string host, json;
        using (var row = cmd.ExecuteReader())
        {
            if (!row.Read()) return BatchResult.Denied;
            host = row.GetString(0);
            json = MergeConfig(row.IsDBNull(2) ? null : row.GetString(2), row.IsDBNull(1) ? null : row.GetString(1));
            if (!row.IsDBNull(3)) retentionDays = row.GetInt32(3);
        }
        if (retentionDays > 0 && (now - batch.StartUtc).TotalDays > retentionDays) return BatchResult.Expired;
        using var doc = JsonDocument.Parse(json);
        var config = doc.RootElement;
        string? Value(string key) => config.TryGetProperty(key, out var value) ? value.GetString() : null;
        string[]? Users(string key) => config.TryGetProperty(key, out var value) ? value.Deserialize<string[]>() : null;
        string detail = Value("activity") ?? "full";
        if (Value("captureMode") != "activity" || detail is not ("full" or "process") ||
            !UserNames.IsAllowed(Users("allowUsers"), Users("excludeUsers"), batch.User) ||
            config.TryGetProperty("pauseVideo", out var pause) && pause.GetBoolean()) return BatchResult.Denied;

        // Не храним даже хэш отброшенных заголовков в режиме process.
        batch = batch.Minimize(detail);
        string? siteDetail = Value("siteDetail");
        if (batch.Counters is not null && (!config.TryGetProperty("inputCounters", out var counters) ||
            counters.ValueKind != JsonValueKind.True)) return BatchResult.Denied;
        if (batch.Input is not null && (!config.TryGetProperty("inputSummary", out var enabled) ||
            enabled.ValueKind != JsonValueKind.True)) return BatchResult.Denied;
        if (batch.Intervals.Any(i => !ActivityPage.Allowed(i.Site, i.Page, siteDetail))) return BatchResult.Denied;
        byte[] digest = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(batch, ActivityBatch.Json));
        cmd.Parameters.AddWithValue("$id", batch.BatchId.ToString("D"));
        cmd.CommandText = "SELECT digest FROM activity_batches WHERE host_id=$host AND batch_id=$id";
        if (cmd.ExecuteScalar() is byte[] saved)
            return saved.SequenceEqual(digest) ? BatchResult.Duplicate : BatchResult.Collision;
        cmd.CommandText = "SELECT 1 FROM activity_removed WHERE host_id=$host AND batch_id=$id";
        if (cmd.ExecuteScalar() is not null) return BatchResult.Expired;
        cmd.Parameters.AddWithValue("$session", batch.SessionId);
        cmd.Parameters.AddWithValue("$start", batch.StartUtc.ToString("o"));
        cmd.Parameters.AddWithValue("$end", batch.EndUtc.ToString("o"));
        cmd.CommandText = """
            SELECT 1 FROM activity_batches WHERE host_id=$host AND session_id=$session
            AND started_at >= $lower AND started_at < $end AND ended_at > $start LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$lower", batch.StartUtc.AddMinutes(-2).ToString("o"));
        if (cmd.ExecuteScalar() is not null) return BatchResult.Invalid;
        cmd.CommandText = """
            INSERT INTO activity_batches(host_id,batch_id,session_id,session_user,revision,started_at,ended_at,digest,recent_ms,idle_ms,unknown_ms,mouse_clicks,key_presses,mouse_move_ms)
            VALUES($host,$id,$session,$user,$revision,$start,$end,$digest,$recent,$idle,$unknown,$clicks,$keys,$move);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$user", batch.User);
        cmd.Parameters.AddWithValue("$digest", digest);
        cmd.Parameters.AddWithValue("$recent", (object?)batch.Input?.RecentMs ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$idle", (object?)batch.Input?.IdleMs ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$unknown", (object?)batch.Input?.UnknownMs ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$clicks", (object?)batch.Counters?.MouseClicks ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$keys", (object?)batch.Counters?.KeyPresses ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$move", (object?)batch.Counters?.MouseMoveMs ?? DBNull.Value);
        long key = (long)cmd.ExecuteScalar()!;
        cmd.Parameters.Clear();
        cmd.CommandText = """
            INSERT INTO activity_intervals(batch,started_at,ended_at,process,title,site,page)
            VALUES($key,$s,$e,$p,$t,$site,$page)
            """;
        cmd.Parameters.AddWithValue("$key", key);
        var start = cmd.Parameters.Add("$s", SqliteType.Text);
        var end = cmd.Parameters.Add("$e", SqliteType.Text);
        var process = cmd.Parameters.Add("$p", SqliteType.Text);
        var title = cmd.Parameters.Add("$t", SqliteType.Text);
        var site = cmd.Parameters.Add("$site", SqliteType.Text);
        var page = cmd.Parameters.Add("$page", SqliteType.Text);
        foreach (var i in batch.Intervals)
        {
            start.Value = i.StartUtc.ToString("o");
            end.Value = i.EndUtc.ToString("o");
            process.Value = i.Process;
            title.Value = (object?)i.Title ?? DBNull.Value;
            page.Value = (object?)i.Page ?? DBNull.Value;
            site.Value = (object?)i.Site ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
        MarkReportDirty(c, tx, host, batch.StartUtc, batch.EndUtc.AddTicks(-1));
        tx.Commit();
        return BatchResult.Stored;
    }

    internal bool DeleteActivity(long hostId, Guid batchId) =>
        RemoveActivity(hostId, batchId, DateTime.UtcNow, 0) > 0;

    private const int ActivityPageSize = 2000;

    // 300 станций присылают 18 000 пакетов за час между штатными проходами.
    // Отпускаем запись после каждой порции, ограничиваем работу при большом долге.
    internal int PruneActivity(DateTime now, int days, CancellationToken ct = default)
    {
        int total = 0;
        for (int page = 0; page < 32; page++)
        {
            ct.ThrowIfCancellationRequested();
            int removed = RemoveActivity(null, null, now, days);
            total += removed;
            if (removed < ActivityPageSize) break;

            // Если читатель удерживает старый снимок, оставляем остаток до следующего
            // прохода, чтобы очистка не накопила гигабайты неперенесённых страниц WAL.
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "PRAGMA wal_checkpoint(PASSIVE)";
            using var result = cmd.ExecuteReader();
            if (result.Read() && (result.GetInt64(0) != 0 ||
                result.GetInt64(1) - result.GetInt64(2) >= 16384)) break;
        }
        return total;
    }

    private int RemoveActivity(long? hostId, Guid? batchId, DateTime now, int days)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM activity_removed WHERE expires < $now";
        cmd.Parameters.AddWithValue("$now", now.ToString("o"));
        cmd.ExecuteNonQuery();
        cmd.CommandText = """
            SELECT b.id, h.name, b.started_at, b.ended_at FROM activity_batches b
            JOIN hosts h ON h.id=b.host_id LEFT JOIN host_groups g ON g.id=h.group_id
            WHERE (($host IS NOT NULL AND b.host_id=$host AND b.batch_id=$id)
               OR ($host IS NULL AND COALESCE(g.retention_days,$days)>0 AND
                   julianday(b.ended_at) < julianday($now)-COALESCE(g.retention_days,$days)))
              AND NOT EXISTS (SELECT 1 FROM legal_holds l WHERE l.host=h.name AND l.released_at IS NULL
                  AND (l.from_ts IS NULL OR b.ended_at>l.from_ts) AND (l.to_ts IS NULL OR b.started_at<l.to_ts))
            LIMIT $pageSize
            """;
        cmd.Parameters.AddWithValue("$pageSize", ActivityPageSize);
        cmd.Parameters.AddWithValue("$host", (object?)hostId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$id", (object?)batchId?.ToString("D") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$days", days);
        var rows = new List<(long Id, string Host, DateTime Start, DateTime End)>();
        using (var r = cmd.ExecuteReader())
            while (r.Read()) rows.Add((r.GetInt64(0), r.GetString(1), ParseUtc(r.GetString(2)), ParseUtc(r.GetString(3))));
        cmd.CommandText = """
            INSERT INTO activity_removed SELECT host_id,batch_id,$until FROM activity_batches WHERE id=$key;
            DELETE FROM activity_batches WHERE id=$key;
            """;
        var key = cmd.Parameters.Add("$key", SqliteType.Integer);
        cmd.Parameters.AddWithValue("$until", now.AddHours(49).ToString("o"));
        var dirty = new HashSet<(string Host, string Day)>();
        foreach (var row in rows)
        {
            key.Value = row.Id;
            cmd.ExecuteNonQuery();
            dirty.Add((row.Host, LocalDayOf(row.Start)));
            dirty.Add((row.Host, LocalDayOf(row.End.AddTicks(-1))));
        }
        // Обновляем область кэша браузера при следующем переходе между страницами.
        cmd.CommandText = "UPDATE hosts SET activity_epoch=activity_epoch+1 WHERE name=$affected";
        var affected = cmd.Parameters.Add("$affected", SqliteType.Text);
        foreach (var host in dirty.Select(d => d.Host).Distinct())
        {
            affected.Value = host;
            cmd.ExecuteNonQuery();
        }
        // Удалённые заголовки и пользователи не должны попасть в ответ даже
        // при исчерпанном бюджете синхронного пересчёта отчёта.
        cmd.CommandText = """
            DELETE FROM report_host_hour WHERE host=$name AND hour >= $day AND hour < $day || 'U';
            DELETE FROM report_user_hour WHERE host=$name AND hour >= $day AND hour < $day || 'U';
            DELETE FROM report_app_day WHERE host=$name AND day=$day;
            DELETE FROM report_subject_day WHERE host=$name AND day=$day;
            INSERT INTO report_dirty(host,day,generation) VALUES ($name,$day,random())
              ON CONFLICT(host,day) DO UPDATE SET generation=excluded.generation;
            """;
        var name = cmd.Parameters.Add("$name", SqliteType.Text);
        var day = cmd.Parameters.Add("$day", SqliteType.Text);
        foreach (var item in dirty)
        {
            name.Value = item.Host;
            day.Value = item.Day;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return rows.Count;
    }
}

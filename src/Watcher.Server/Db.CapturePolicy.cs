using Microsoft.Data.Sqlite;

namespace Watcher.Server;

public sealed partial class Db
{
    internal const string PolicyUnavailable = "activity capture unavailable: check Windows agent capabilities, applied revision and update target";

    private static void ActivityCapabilities(SqliteConnection c)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            ALTER TABLE agent_credentials ADD COLUMN activity_revision INTEGER;
            ALTER TABLE agent_credentials ADD COLUMN activity_until INTEGER;
            CREATE INDEX ix_activity_credentials ON agent_credentials(host_id,kind) WHERE revoked_at IS NULL;
            """;
        cmd.ExecuteNonQuery();
    }

    // Подтверждение относится к конкретной учётке, а не только к имени машины.
    // Отсутствие возможности в очередном heartbeat отменяет старое подтверждение.
    internal void ConfirmActivity(long credential, long? revision, DateTime? until)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            UPDATE agent_credentials SET activity_revision=$revision, activity_until=$until
            WHERE id=$id AND revoked_at IS NULL
            """;
        cmd.Parameters.AddWithValue("$id", credential);
        cmd.Parameters.AddWithValue("$revision", (object?)revision ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$until", (object?)until?.Ticks ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    internal static bool SupportsTarget(string? version) => version is null ||
        Version.TryParse(version, out var target) && target >= new Version(1, 1, 0);

    private static bool Activity(string? json) => json is not null &&
        System.Text.Json.Nodes.JsonNode.Parse(json)?["captureMode"]?.ToString() == "activity";

    // Не доверяем одной из нескольких учёток одной машины. После смены
    // политики подтверждение старой ревизии автоматически теряет силу.
    private const string ReadySql = """
        NOT EXISTS (SELECT 1 FROM agent_maintenance m WHERE m.host_id=h.id AND m.action='update'
                    AND m.status NOT IN ('completed','failed','rejected') AND m.expires_at > $utc)
        AND (SELECT COUNT(*) = 1 AND MIN(a.activity_revision = h.policy_revision AND a.activity_until > $now)
         FROM agent_credentials a WHERE a.host_id=h.id AND a.kind='video' AND a.revoked_at IS NULL)
        """;

    internal bool SupportsScreenMode(long id, bool group)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT NOT EXISTS(SELECT 1 FROM hosts WHERE
                (($group AND group_id=$id) OR (NOT $group AND id=$id))
                AND (agent_platform LIKE 'linux-%' OR agent_platform='android'))
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$group", group);
        return (long)cmd.ExecuteScalar()! != 0;
    }

    internal bool ActivityReady(long id, bool group)
    {
        using var c = Open();
        using var tx = c.BeginTransaction(deferred: true);
        return CanAssign(tx, id, group);
    }

    private static bool CanAssign(SqliteTransaction tx, long id, bool group)
    {
        using var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        const string groupQuery = $"""
                SELECT g.agent_target_version, MIN(CASE WHEN h.id IS NULL THEN 1 ELSE COALESCE({ReadySql},0) END)
                FROM host_groups g LEFT JOIN hosts h ON h.group_id=g.id WHERE g.id=$id GROUP BY g.id
                """;
        const string hostQuery = $"""
                SELECT g.agent_target_version, {ReadySql}
                FROM hosts h LEFT JOIN host_groups g ON g.id=h.group_id WHERE h.id=$id
                """;
        if (group) cmd.CommandText = groupQuery;
        else cmd.CommandText = hostQuery;
        cmd.Parameters.AddWithValue("$id", id);
        var now = DateTime.UtcNow;
        cmd.Parameters.AddWithValue("$now", now.Ticks);
        cmd.Parameters.AddWithValue("$utc", now.ToString("o"));
        using var r = cmd.ExecuteReader();
        return r.Read() && SupportsTarget(r.IsDBNull(0) ? null : r.GetString(0))
            && !r.IsDBNull(1) && r.GetBoolean(1);
    }

    private static bool HostHasActivity(SqliteTransaction tx, long id)
    {
        using var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT h.config_json,g.config_json FROM hosts h LEFT JOIN host_groups g ON g.id=h.group_id
            WHERE h.id=$id
            """;
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() && (Activity(r.IsDBNull(0) ? null : r.GetString(0)) ||
                            Activity(r.IsDBNull(1) ? null : r.GetString(1)));
    }

    private static bool GroupHasActivity(SqliteTransaction tx, long id)
    {
        using var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT config_json FROM host_groups WHERE id=$id
            UNION ALL SELECT config_json FROM hosts WHERE group_id=$id AND config_json IS NOT NULL
            """;
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        while (r.Read()) if (!r.IsDBNull(0) && Activity(r.GetString(0))) return true;
        return false;
    }

    internal bool GroupHasActivity(long id)
    {
        using var c = Open();
        using var tx = c.BeginTransaction(deferred: true);
        return GroupHasActivity(tx, id);
    }

    private static void CheckHostPolicy(SqliteTransaction tx, long id, string? json, bool moving = false, long? destination = null)
    {
        using var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"""
            SELECT h.config_json,g.config_json,g.agent_target_version,{ReadySql}
            FROM hosts h LEFT JOIN host_groups g ON g.id = CASE WHEN $moving THEN $dest ELSE h.group_id END
            WHERE h.id=$id
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$moving", moving);
        cmd.Parameters.AddWithValue("$dest", (object?)destination ?? DBNull.Value);
        var now = DateTime.UtcNow;
        cmd.Parameters.AddWithValue("$now", now.Ticks);
        cmd.Parameters.AddWithValue("$utc", now.ToString("o"));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return;
        string? Read(int i) => r.IsDBNull(i) ? null : r.GetString(i);
        var own = moving ? Read(0) : json;
        if ((moving && Activity(Read(1)) || Activity(MergeConfig(Read(1), own))) &&
            (!SupportsTarget(Read(2)) || r.IsDBNull(3) || !r.GetBoolean(3)))
            throw new ActivityConflictException();
    }

    // config_version сбрасывается при очистке и не упорядочивает перенос между группами.
    private static void CapturePolicyRevision(SqliteConnection c)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            ALTER TABLE hosts ADD COLUMN policy_revision INTEGER NOT NULL DEFAULT 1;
            CREATE TRIGGER host_policy_changed AFTER UPDATE OF config_json, group_id ON hosts
            WHEN OLD.config_json IS NOT NEW.config_json OR OLD.group_id IS NOT NEW.group_id
            BEGIN
                UPDATE hosts SET policy_revision = policy_revision + 1 WHERE id = NEW.id;
            END;
            CREATE TRIGGER group_policy_changed AFTER UPDATE OF config_json ON host_groups
            WHEN OLD.config_json IS NOT NEW.config_json
            BEGIN
                UPDATE hosts SET policy_revision = policy_revision + 1 WHERE group_id = NEW.id;
            END;
            """;
        cmd.ExecuteNonQuery();
    }
}

internal sealed class ActivityConflictException : Exception { }

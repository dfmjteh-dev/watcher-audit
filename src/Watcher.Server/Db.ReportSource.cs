using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Watcher.Server;

public sealed record ReportSourceRow(long Id, long? SegmentId, string Host, string? User, string? Process, DateTime StartUtc, DateTime EndUtc, double? VideoOffset,
    string? Site = null, string? Page = null, long? RecentMs = null, long? IdleMs = null, long? UnknownMs = null,
    long? MouseClicks = null, long? KeyPresses = null, long? MouseMoveMs = null);
public sealed record ReportSourcePage(List<ReportSourceRow> Rows, string? NextCursor);
public sealed partial class Db
{
    [SuppressMessage("Security", "CA2100", Justification = "SQL fragments and identifiers are fixed constants; filter values and cursor use parameters.")]
    public ReportSourcePage ReportSource(DateTime fromUtc, DateTime toUtc, bool windows, IReadOnlyCollection<long>? allowed, long? groupId,
        string? host, string? user, string? process, int limit, string? cursor, bool input = false)
    {
        limit = Math.Clamp(limit, 1, 100);
        using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandTimeout = 3;
        var where = new List<string> { "s.started_at >= $lo", "s.started_at < $to", "s.ended_at > $from" };
        cmd.Parameters.AddWithValue("$lo", fromUtc.AddDays(-1).ToString("o")); cmd.Parameters.AddWithValue("$to", toUtc.ToString("o")); cmd.Parameters.AddWithValue("$from", fromUtc.ToString("o"));
        if (allowed is not null) where.Add(allowed.Count == 0 ? "0" : "h.group_id IN (" + AddInParams(cmd, "ag", allowed) + ")");
        if (groupId is not null) { where.Add("h.group_id=$group"); cmd.Parameters.AddWithValue("$group", groupId.Value); }
        if (!string.IsNullOrEmpty(host)) { where.Add("s.host=$host"); cmd.Parameters.AddWithValue("$host", host); }
        if (!string.IsNullOrEmpty(user)) { where.Add("s.session_user=$user COLLATE NOCASE"); cmd.Parameters.AddWithValue("$user", user); }
        string ts = windows ? "a.ts" : "s.started_at", id = windows ? "a.id" : "s.id";
        if (cursor is not null)
        {
            string[] parts = cursor.Split('.');
            if (parts.Length != 2 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out long ticks) || ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks
                || !long.TryParse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long rowId) || rowId == 0) throw new ArgumentException("Invalid report cursor");
            where.Add($"({ts}>$cursorAt OR ({ts}=$cursorAt AND {id}>$cursorId))");
            cmd.Parameters.AddWithValue("$cursorAt", new DateTime(ticks, DateTimeKind.Utc).ToString("o")); cmd.Parameters.AddWithValue("$cursorId", rowId);
        }
        // Отрицательные id отделяют интервалы без видео от старых строк при пагинации.
        var intervalWhere = where.Select(x => x.Replace("a.ts", "s.started_at").Replace("a.id", "s.id")).ToList();
        if (windows && !string.IsNullOrEmpty(process)) intervalWhere.Add("s.process=$process COLLATE NOCASE");
        if (windows)
        {
            where.Add("a.ts >= $lo AND a.ts < $to AND a.process IS NOT NULL AND a.process<>''");
            if (!string.IsNullOrEmpty(process)) { where.Add("a.process=$process COLLATE NOCASE"); cmd.Parameters.AddWithValue("$process", process); }
        }
        string fields = windows ? @"a.id,s.id,s.host,s.session_user,a.process,a.ts,a.offset_sec,
COALESCE((SELECT n.offset_sec FROM segment_activity n WHERE n.segment_id=a.segment_id AND (n.offset_sec>a.offset_sec OR (n.offset_sec=a.offset_sec AND n.id>a.id)) ORDER BY n.offset_sec,n.id LIMIT 1),s.duration_sec)-a.offset_sec"
            : "s.id,s.id,s.host,s.session_user,NULL,s.started_at,0,s.ended_at";
        if (input)
        {
            // Отдельный источник по сеансу. Не размножаем сумму по числу окон.
            if (windows || !string.IsNullOrEmpty(process)) throw new ArgumentException("Input is session-wide");
            cmd.CommandText = $"""
                SELECT s.id,NULL,s.host,s.session_user,NULL,s.started_at,NULL,s.ended_at,NULL,NULL,
                       s.recent_ms,s.idle_ms,s.unknown_ms,s.mouse_clicks,s.key_presses,s.mouse_move_ms
                FROM (SELECT b.*,owner.name AS host FROM activity_batches b
                      JOIN hosts owner ON owner.id=b.host_id WHERE b.recent_ms IS NOT NULL OR b.mouse_clicks IS NOT NULL) s
                JOIN hosts h ON h.id=s.host_id WHERE {string.Join(" AND ", where)}
                ORDER BY 6,1 LIMIT $limit
                """;
        }
        else cmd.CommandText = $"""
            SELECT {fields},NULL,NULL FROM segments s {(windows ? "JOIN segment_activity a ON a.segment_id=s.id" : "")}
            LEFT JOIN hosts h ON h.name=s.host WHERE {string.Join(" AND ", where)}
            UNION ALL
            SELECT s.id,NULL,s.host,s.session_user,s.process,s.started_at,NULL,s.ended_at,s.site,s.page
            FROM (
                SELECT -i.id AS id,b.host_id,owner.name AS host,b.session_user,i.process,i.started_at,i.ended_at,i.site,i.page
                FROM activity_intervals i JOIN activity_batches b ON b.id=i.batch JOIN hosts owner ON owner.id=b.host_id
                WHERE b.started_at >= $lo AND b.started_at < $to AND b.ended_at > $from
            ) s JOIN hosts h ON h.id=s.host_id WHERE {string.Join(" AND ", intervalWhere)}
            ORDER BY 6,1 LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 100) + 1); var rows = new List<ReportSourceRow>();
        using var r = cmd.ExecuteReader(); while (r.Read())
        {
            DateTime start = ParseUtc(r.GetString(5)); double? offset = r.IsDBNull(6) ? null : r.GetDouble(6);
            DateTime end = windows && offset.HasValue ? start.AddSeconds(Math.Clamp(r.GetDouble(7), 0, 86400)) : ParseUtc(r.GetString(7));
            long? Metric(int index) => input && !r.IsDBNull(index) ? r.GetInt64(index) : null;
            rows.Add(new(r.GetInt64(0), r.IsDBNull(1) ? null : r.GetInt64(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), start, end, offset,
                r.IsDBNull(8) ? null : r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9),
                Metric(10), Metric(11), Metric(12), Metric(13), Metric(14), Metric(15)));
        }
        bool more = rows.Count > limit; if (more) rows.RemoveAt(rows.Count - 1);
        return new(rows, more ? rows[^1].StartUtc.Ticks.ToString(CultureInfo.InvariantCulture) + "." + rows[^1].Id.ToString(CultureInfo.InvariantCulture) : null);
    }
    [SuppressMessage("Security", "CA2100", Justification = "WHERE consists of fixed clauses and parameter names; all scope/filter values are parameters.")]
    public int ReportDirtyCount(string from, string to, IReadOnlyCollection<long>? allowed, long? groupId, string? host)
    {
        using var c = Open(); using var cmd = c.CreateCommand(); var where = new List<string> { "d.day >= $from", "d.day <= $to" };
        cmd.Parameters.AddWithValue("$from", from); cmd.Parameters.AddWithValue("$to", to);
        if (allowed is not null) where.Add(allowed.Count == 0 ? "0" : "h.group_id IN (" + AddInParams(cmd, "ag", allowed) + ")");
        if (groupId is not null) { where.Add("h.group_id=$group"); cmd.Parameters.AddWithValue("$group", groupId.Value); }
        if (host is not null) { where.Add("d.host=$host"); cmd.Parameters.AddWithValue("$host", host); }
        cmd.CommandText = "SELECT COUNT(*) FROM report_dirty d LEFT JOIN hosts h ON h.name=d.host WHERE " + string.Join(" AND ", where);
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
}

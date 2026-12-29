using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace Watcher.Server.Tests;

public partial class ReportFactsTests
{
    private async Task<(HttpClient Client, long Host, long Group, ActivityBatch Batch)> ActivityStation(string host, string detail = "full")
    {
        long group = _db.CreateGroup("group-" + host);
        (await _admin.PutAsJsonAsync($"/api/groups/{group}/config", new { config = new { captureMode = "activity", activity = detail } })).EnsureSuccessStatusCode();
        string secret = AgentAuth.NewAgentSecret();
        _db.InsertEnrollToken(host, host, group, DateTime.UtcNow.AddDays(1), 1, "admin");
        var cred = _db.Enroll(host, host, "video", AgentAuth.Hash(secret), null, DateTime.UtcNow, windowsActivity: true).Credential!;
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", secret);
        DateTime t = _noon.AddHours(-2);
        var batch = new ActivityBatch(1, Guid.NewGuid(), _db.GetEffectiveConfig(host)!.PolicyRevision,
            "session-1", "user-" + host, t, t.AddMinutes(1),
            [new(t, t.AddSeconds(20), "editor", "proposal"), new(t.AddSeconds(20), t.AddSeconds(45), "chrome", "news", "example.org")]);
        return (client, cred.HostId, group, batch);
    }

    [Fact]
    public async Task HourlyRetentionCanKeepUpWithThreeHundredStations()
    {
        var a = await ActivityStation("retention-rate");
        using var agent = a.Client;
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            WITH RECURSIVE seq(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM seq WHERE i<18000)
            INSERT INTO activity_batches(host_id,batch_id,session_id,session_user,revision,started_at,ended_at,digest)
            SELECT $host,printf('00000000-0000-0000-0000-%012d',i),'s','u',1,$start,$end,X'00' FROM seq
            """;
        cmd.Parameters.AddWithValue("$host", a.Host);
        cmd.Parameters.AddWithValue("$start", a.Batch.StartUtc.ToString("o"));
        cmd.Parameters.AddWithValue("$end", a.Batch.EndUtc.ToString("o"));
        cmd.ExecuteNonQuery();
        var now = DateTime.UtcNow.AddDays(2);
        Assert.Throws<OperationCanceledException>(() => _db.PruneActivity(now, 1, new CancellationToken(true)));
        Assert.Equal(18000, _db.PruneActivity(now, 1));
        Assert.Equal(0, _db.PruneActivity(now, 1));
    }

    [Fact]
    public async Task ParallelSessionsAndLateVideoPreserveCoverageAndStableCursor()
    {
        var a = await ActivityStation("parallel");
        using var agent = a.Client;
        var start = a.Batch.StartUtc;
        var end = start.AddMinutes(1);
        var one = a.Batch with { Intervals = [new(start, end, "chrome", "Проект", "example.org")] };
        var two = one with { User = "bob", BatchId = Guid.NewGuid(), SessionId = "second" };
        (await agent.PostAsJsonAsync("/api/activity", two)).EnsureSuccessStatusCode();
        _service.RunOnce();
        (await agent.PostAsJsonAsync("/api/activity", one)).EnsureSuccessStatusCode();
        _service.RunOnce();
        var report = await Report();
        var host = report.GetProperty("hosts")[0];
        Assert.Equal("activity", host.GetProperty("source").GetString());
        Assert.Equal(60, host.GetProperty("observedSec").GetDouble());
        Assert.Equal(120, host.GetProperty("windowSec").GetDouble());
        Assert.Equal(0, host.GetProperty("videoSec").GetDouble());
        Assert.Equal(2, report.GetProperty("accounts").GetArrayLength());
        foreach (var account in report.GetProperty("accounts").EnumerateArray())
        {
            Assert.Equal(60, account.GetProperty("activeSec").GetDouble());
            Assert.Equal(0, account.GetProperty("segments").GetInt32());
        }
        Assert.Equal(2, _db.SearchActivity(null, null, null, "проект", null, [a.Group], 10, 0).Count);
        Assert.Equal(120, Assert.Single(_db.HostApps("parallel", start)).Seconds);
        Assert.All(_db.HostUsers("parallel"), u => Assert.Equal(0, u.Segments));
        Assert.Contains("chrome", _db.KnownForHosts(["parallel"]).Processes);
        Assert.Contains("example.org", _db.KnownForHosts(["parallel"]).Sites);
        Assert.Contains(_db.TopProcesses(90, 50), x => x.Process == "chrome" && x.HasSite);

        long id = Segment("parallel", one.User, -2, -2 + 1.0 / 60, new ActivityEntry(0, "excel", null));
        _db.ResetReportFacts();
        _service.RunOnce();
        host = (await Report()).GetProperty("hosts")[0];
        Assert.Equal("mixed", host.GetProperty("source").GetString());
        Assert.Equal(60, host.GetProperty("observedSec").GetDouble(), 4);
        Assert.Equal(60, host.GetProperty("videoSec").GetDouble(), 4);
        Assert.Equal(60, host.GetProperty("activitySec").GetDouble(), 4);
        Assert.Equal(start, host.GetProperty("firstObserved").GetDateTime());
        var raw = _db.ReportSourceForHostDay("parallel", start, end);
        var direct = Reports.Build(raw.Segments, raw.Activity, new(start, end, ServerClock.OffsetMinutes(start), false));
        var directHost = Assert.Single(direct.Hosts);
        Assert.Equal(directHost.ActiveSec, host.GetProperty("observedSec").GetDouble(), 4);
        Assert.Equal(directHost.VideoSec, host.GetProperty("videoSec").GetDouble(), 4);
        Assert.Equal(direct.Apps.Sum(app => app.Seconds), host.GetProperty("windowSec").GetDouble(), 4);

        // Имитируем сохранённые факты в предыдущей зоне без смены TZ всего тестового процесса.
        var old = _service.LoadState()! with { Zone = "Previous/Zone" };
        _db.SetSetting(ReportFactsService.StateKey, JsonSerializer.Serialize(old), null);
        _db.DeleteReportFactsOfHost("parallel");
        _service.RunOnce();
        Assert.Equal(ServerClock.ZoneId, _service.LoadState()!.Zone);
        Assert.Equal(60, (await Report()).GetProperty("hosts")[0].GetProperty("observedSec").GetDouble(), 4);
        foreach (bool windows in new[] { false, true })
        {
            var rows = new List<ReportSourceRow>();
            string? cursor = null;
            do
            {
                var page = _db.ReportSource(start, end, windows, [a.Group], null, null, null, null, 1, cursor);
                rows.Add(Assert.Single(page.Rows));
                cursor = page.NextCursor;
                Assert.True(rows.Count <= 3);
            } while (cursor != null);
            Assert.Equal(3, rows.Select(r => r.Id).Distinct().Count());
            Assert.Equal(id, rows.Last().SegmentId);
        }
    }

    [Fact]
    public async Task MixedDayPreservesVideoAndCountsOnlyObservedTime()
    {
        var (client, host, group, batch) = await ActivityStation("pc");
        using var agent = client;
        long video = Segment("pc", batch.User, -2 - 1.0 / 60, -2);
        var replies = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => agent.PostAsJsonAsync("/api/activity", batch)));
        int duplicates = 0;
        foreach (var response in replies)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            if ((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("duplicate").GetBoolean()) duplicates++;
        }
        Assert.Equal(2, duplicates);
        var changed = batch with { Intervals = [batch.Intervals[0]] };
        Assert.Equal(HttpStatusCode.Conflict, (await agent.PostAsJsonAsync("/api/activity", changed)).StatusCode);
        var (segments, activity) = _db.ReportSourceForHostDay("pc", batch.StartUtc.AddHours(-1), batch.EndUtc);
        Assert.Single(segments);
        Assert.Equal(2, activity.Count);
        var facts = ReportFacts.Compute(segments, activity, batch.StartUtc.AddHours(-1), batch.StartUtc.AddHours(1), TimeSpan.Zero, AppKinds.Load(_db));
        var hour = facts.UserHours.Single(h => h.Hour == batch.StartUtc);
        Assert.Equal(45, hour.ActiveSec);
        Assert.Equal(0, hour.Segments);
        Assert.Equal(20, facts.Apps.Single(a => a.Process == "editor").Sec);
        Assert.Equal(25, facts.Apps.Single(a => a.Process == "chrome").Sec);
        Assert.Contains(facts.Subjects, s => s.Variant == "example.org");
        var page = _db.ReportSource(batch.StartUtc, batch.EndUtc, true, [group], null, null, null, null, 1, null);
        Assert.Null(Assert.Single(page.Rows).SegmentId);
        Assert.NotNull(page.NextCursor);
        var next = _db.ReportSource(batch.StartUtc, batch.EndUtc, true, [group], null, null, null, null, 1, page.NextCursor);
        Assert.Null(Assert.Single(next.Rows).VideoOffset);
        Assert.Equal("chrome", next.Rows[0].Process);
        _db.ResetReportFacts();
        _service.RunOnce();
        Assert.Equal(105, (await Report()).GetProperty("totalActiveSec").GetDouble(), 4);
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.DeleteAsync($"/api/fleet/{host}/activity/{batch.BatchId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Gone, (await agent.PostAsJsonAsync("/api/activity", batch)).StatusCode);
        _service.RunOnce();
        Assert.Empty(_db.ReportSourceForHostDay("pc", batch.StartUtc, batch.EndUtc).Activity);
        Assert.NotNull(_db.ById(video));
        Assert.Equal(60, (await Report()).GetProperty("totalActiveSec").GetDouble(), 4);
    }

    [Fact]
    public async Task BatchValidationAndPolicyAreEnforcedBeforeStorage()
    {
        var (client, id, group, batch) = await ActivityStation("pc", "process");
        using var agent = client;
        Assert.Equal(HttpStatusCode.Unauthorized, (await _admin.PostAsJsonAsync("/api/activity", batch)).StatusCode);
        var obj = JsonSerializer.SerializeToNode(batch, ActivityBatch.Json)!.AsObject();
        foreach (var field in new[] { "host", "url", "video", "keys" })
        {
            obj[field] = "forbidden";
            Assert.Equal(HttpStatusCode.BadRequest, (await agent.PostAsJsonAsync("/api/activity", obj)).StatusCode);
            obj.Remove(field);
        }
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await agent.PostAsJsonAsync("/api/activity", new string('x', ActivityBatch.MaxBytes))).StatusCode);
        foreach (var bad in new[] { batch with { Version = 2 }, batch with { Intervals = [] },
            batch with { Intervals = [batch.Intervals[0], batch.Intervals[0]] },
            batch with { Intervals = [batch.Intervals[0] with { Site = "https://example.org/a" }] },
            batch with { EndUtc = batch.StartUtc }, batch with { StartUtc = DateTime.SpecifyKind(batch.StartUtc, DateTimeKind.Unspecified) } })
            Assert.Equal(HttpStatusCode.BadRequest, (await agent.PostAsJsonAsync("/api/activity", bad)).StatusCode);
        (await agent.PostAsJsonAsync("/api/activity", batch)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await agent.PostAsJsonAsync("/api/activity", batch with { BatchId = Guid.NewGuid() })).StatusCode);
        Assert.All(_db.ReportSourceForHostDay("pc", batch.StartUtc, batch.EndUtc).Activity, i =>
        {
            Assert.Null(i.Title);
            Assert.Null(i.Site);
        });
        _db.SetHostGroup(id, null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await agent.PostAsJsonAsync("/api/activity", batch)).StatusCode);
        await Confirm("video");
        _db.SetHostGroup(id, group);
        await Confirm("activity");
        (await _admin.PutAsJsonAsync($"/api/groups/{group}/config", new { config = new { captureMode = "activity", activity = "off" } })).EnsureSuccessStatusCode();

        async Task Confirm(string captureMode)
        {
            var cfg = _db.GetEffectiveConfig("pc")!;
            string configHash = Db.ConfigHash(cfg.ConfigJson);
            var captures = new[] { new { user = "test", captureMode, policyRevision = cfg.PolicyRevision, configHash, at = DateTime.UtcNow } };
            (await agent.PostAsJsonAsync("/api/heartbeat", new { host = "pc", configHash, captures, capturePolicyVersion = 1, windowsActivityVersion = 1 })).EnsureSuccessStatusCode();
        }
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await agent.PostAsJsonAsync("/api/activity", batch with
        { PolicyRevision = _db.GetEffectiveConfig("pc")!.PolicyRevision })).StatusCode);
        Assert.Equal(RenameOutcome.Renamed, _db.RenameHost(id, "renamed"));
        Assert.Equal(2, _db.ReportSourceForHostDay("renamed", batch.StartUtc, batch.EndUtc).Activity.Count);
        _db.DeleteHost(id);
        Assert.Equal(HttpStatusCode.Gone, (await agent.PostAsJsonAsync("/api/activity", batch)).StatusCode);
        using var c = _db.Open();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT COUNT(*) FROM activity_intervals";
        Assert.Equal(0L, q.ExecuteScalar());
    }

    [Fact]
    public async Task ActivityFactsAndHintsRespectCurrentGroupsAndRetention()
    {
        var a = await ActivityStation("visible");
        var b = await ActivityStation("hidden");
        using var first = a.Client;
        using var second = b.Client;
        (await first.PostAsJsonAsync("/api/activity", a.Batch)).EnsureSuccessStatusCode();
        (await second.PostAsJsonAsync("/api/activity", b.Batch)).EnsureSuccessStatusCode();
        _service.RunOnce();
        Assert.Equal(["user-visible"], _db.ReportUsers(Day, Day, [a.Group], null, null));
        Assert.Empty(_db.ReportUsers(Day, Day, [], null, null));
        var source = _db.LoadReportFacts(Day, Day, [a.Group], null, null, null);
        Assert.Equal("visible", Assert.Single(source.HostHours).Host);
        Assert.Empty(_db.LoadReportFacts(Day, Day, [], null, null, null).Apps);
        long viewerId = _db.InsertUser("limited", UserAuth.HashPassword("password-123456"), "viewer");
        _db.SetUserGroups(viewerId, [a.Group]);
        using var viewer = _factory.CreateClient();
        viewer.DefaultRequestHeaders.Add("X-Requested-With", "XMLHttpRequest");
        (await viewer.PostAsJsonAsync("/api/login", new { username = "limited", password = "password-123456" })).EnsureSuccessStatusCode();
        string url = $"/api/reports/activity?from={Day}&to={Day}";
        string report = await viewer.GetStringAsync(url);
        Assert.Contains("user-visible", report);
        Assert.DoesNotContain("user-hidden", report);
        string detail = $"/api/reports/source?from={Day}&to={Day}&kind=windows";
        foreach (var endpoint in new[] { detail, "/api/activity?q=proposal" })
        {
            string body = await viewer.GetStringAsync(endpoint);
            Assert.Contains("user-visible", body);
            Assert.DoesNotContain("user-hidden", body);
        }
        _db.SetUserGroups(viewerId, []);
        Assert.DoesNotContain("user-visible", await viewer.GetStringAsync(detail));
        Assert.DoesNotContain("user-visible", await viewer.GetStringAsync("/api/activity?q=proposal"));
        Assert.DoesNotContain("user-visible", await viewer.GetStringAsync(url));
        var scope = _db.UiCacheScope(_db.UserById(viewerId)!);
        Assert.Equal(2, _db.PruneActivity(DateTime.UtcNow.AddDays(2), 1));
        Assert.NotEqual(scope, _db.UiCacheScope(_db.UserById(viewerId)!));
        Assert.Empty(_db.ReportUsers(Day, Day, null, null, null));
        _service.RunOnce();
        Assert.Empty(_db.ReportUsers(Day, Day, null, null, null));
        Assert.Empty(_db.LoadReportFacts(Day, Day, null, null, null, null).Apps);
    }

    [Fact]
    public async Task BackupRestoresActivityWithoutVideoFiles()
    {
        var a = await ActivityStation("restore-pc");
        using var agent = a.Client;
        (await agent.PostAsJsonAsync("/api/activity", a.Batch)).EnsureSuccessStatusCode();
        var cfg = new ServerConfig { DataDir = _dataDir, DbPath = Path.Combine(_dataDir, "watcher.db") };
        var backup = ServerBackup.Backup(cfg, Path.Combine(_dataDir, "copies"), false, _ => { });
        Assert.Empty(ServerBackup.ReadBlobList(backup));
        string dir = Path.Combine(_dataDir, "restored");
        Directory.CreateDirectory(dir);
        var restored = new ServerConfig { DataDir = dir, DbPath = Path.Combine(dir, "restored.db") };
        ServerBackup.Restore(restored, backup, _ => { });
        var db = new Db(restored.DbPath);
        var (videos, activity) = db.ReportSourceForHostDay("restore-pc", a.Batch.StartUtc, a.Batch.EndUtc);
        Assert.Empty(videos);
        Assert.Equal(45, activity.Sum(i => i.Seconds));
    }

    [Fact]
    public async Task MidnightBatchSplitsAcrossDaysAndExpiredReplayIsRejected()
    {
        var a = await ActivityStation("midnight");
        using var agent = a.Client;
        var midnight = DateTime.Today.ToUniversalTime();
        if (DateTime.UtcNow < midnight.AddMinutes(1)) midnight = DateTime.Today.AddDays(-1).ToUniversalTime();
        var start = midnight.AddSeconds(-20);
        var end = midnight.AddSeconds(25);
        var batch = a.Batch with { StartUtc = start, EndUtc = end, Intervals = [new(start, end, "editor")] };
        (await agent.PostAsJsonAsync("/api/activity", batch)).EnsureSuccessStatusCode();
        _service.RunOnce();
        var facts = _db.LoadReportFacts(Db.LocalDayOf(start), Db.LocalDayOf(end), null, null, null, null);
        Assert.Equal(new double[] { 20, 25 }, facts.Apps.OrderBy(a => a.Day).Select(a => a.Sec).ToArray());
        var old = start.AddDays(-3);
        var expired = batch with
        {
            BatchId = Guid.NewGuid(),
            StartUtc = old,
            EndUtc = old.AddSeconds(20),
            Intervals = [new(old, old.AddSeconds(20), "editor")]
        };
        Assert.Equal(HttpStatusCode.Gone, (await agent.PostAsJsonAsync("/api/activity", expired)).StatusCode);
    }
}

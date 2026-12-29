using Microsoft.Data.Sqlite;
using Xunit;

namespace Watcher.Server.Tests;

public sealed class PreparedStatisticsTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "watcher-prepared-" + Guid.NewGuid().ToString("N") + ".db");
    private readonly Db _db;
    private readonly DateTime _now = DateTime.UtcNow;
    public PreparedStatisticsTests() => _db = new Db(_path);
    private long Segment(string host, DateTime at, long bytes = 100) => _db.Insert(new Segment(
        0, host, Guid.NewGuid().ToString("N") + ".mp4", at, at.AddMinutes(1), 60, 10, 0, "scheduled", bytes, "hash", "blobs/x.mp4", _now));
    private void Terminal(string host, DateTime at, long bytes = 20) => _db.InsertTerminalSession(new TerminalSession(
        0, host, "operator", "ssh", null, at, at.AddMinutes(1), 60, 0, "whoami", null, null, bytes, null, Guid.NewGuid().ToString("N"), _now), "whoami");

    [Fact]
    public void PreparedCountersMatchFreshQueriesForBothTimeWindows()
    {
        _db.UpsertHeartbeat("pc", "10.0.0.1", "1.0.0");
        Segment("pc", _now.AddHours(-2), 100);
        Segment("pc", _now.AddMinutes(-20), 200);
        Terminal("pc", _now.AddHours(-2), 20);
        Terminal("pc", _now.AddMinutes(-20), 30);
        Segment("video-only", _now.AddMinutes(-10), 50);
        Terminal("terminal-only", _now.AddMinutes(-10));
        foreach (DateTime? since in new DateTime?[] { null, _now.AddHours(-1) })
        {
            var fresh = _db.Inventory(since: since);
            _db.PreparedInventoryFacts(since, refresh: true);
            var prepared = _db.Inventory(since: since, prepared: true);
            Assert.Equal(fresh, prepared);
        }
    }

    [Fact]
    public void PreparedCountersRefreshWithoutChangingFreshApiSemantics()
    {
        Segment("pc", _now.AddMinutes(-2));
        _db.PreparedInventoryFacts(null, refresh: true);
        Segment("pc", _now.AddMinutes(-1));
        Assert.Equal(1, _db.Inventory(prepared: true).Single().Segments24h);
        Assert.Equal(2, _db.Inventory().Single().Segments24h);
        _db.PreparedInventoryFacts(null, refresh: true);
        Assert.Equal(2, _db.Inventory(prepared: true).Single().Segments24h);
    }

    [Fact]
    public void WarmedCountersNeverAuthorizeAnOldHostGroup()
    {
        long allowed = _db.CreateGroup("allowed"), other = _db.CreateGroup("other");
        _db.UpsertHeartbeat("pc", null, "1.0.0");
        long id = _db.ListFleetHosts(null, 10, 0).Single().Id;
        _db.SetHostGroup(id, allowed);
        Segment("pc", _now.AddMinutes(-1));
        _db.PreparedInventoryFacts(null, refresh: true);
        Assert.Single(_db.Inventory([allowed], prepared: true));
        _db.SetHostGroup(id, other);
        Assert.Empty(_db.Inventory([allowed], prepared: true));
        Assert.Single(_db.Inventory([other], prepared: true));
    }

    [Fact]
    public void RecordDeletionInvalidatesPreparedCounters()
    {
        long id = Segment("pc", _now.AddMinutes(-1));
        _db.PreparedInventoryFacts(null, refresh: true);
        _db.DeleteRecords("pc", [id], []);
        Assert.Empty(_db.Inventory(prepared: true));
    }

    [Fact]
    public void DeletionClearsPreparedAndFallbackDailyBytes()
    {
        long id = Segment("pc", _now.AddMinutes(-2), 700);
        Assert.Equal(100, _db.CachedAvgDailyBytes());
        _db.PrepareOverviewTotals();
        Assert.Equal(100, _db.PreparedAvgDailyBytes());
        _db.DeleteRecords("pc", [id], []);
        Assert.Equal(0, _db.PreparedAvgDailyBytes());
        Assert.Equal(0, _db.CachedAvgDailyBytes());
    }

    [Fact]
    public void PreparedOverviewTotalsPreserveIncrementalNewVideo()
    {
        Segment("pc", _now.AddMinutes(-2), 100);
        _db.PrepareOverviewTotals();
        Segment("pc", _now.AddMinutes(-1), 200);
        var total = _db.SegmentTotalsByHost()["pc"];
        Assert.Equal(2, total.Count);
        Assert.Equal(300, total.Bytes);
    }

    [Fact]
    public void BrowserCacheScopeChangesWhenPermissionsOrHostGroupsChange()
    {
        long id = _db.InsertUser("viewer", UserAuth.HashPassword("password-123456"), "viewer");
        var user = _db.UserById(id)!;
        string initial = _db.UiCacheScope(user);
        Assert.Equal(initial, _db.UiCacheScope(user));
        long group = _db.CreateGroup("allowed");
        _db.SetUserGroups(id, [group]);
        string granted = _db.UiCacheScope(user);
        Assert.NotEqual(initial, granted);
        _db.UpsertHeartbeat("pc", null, "1.0.0");
        long hostId = _db.ListFleetHosts(null, 10, 0).Single().Id;
        string unassigned = _db.UiCacheScope(user);
        _db.SetHostGroup(hostId, group);
        Assert.NotEqual(unassigned, _db.UiCacheScope(user));
        Assert.NotEqual(_db.UiCacheScope(user), _db.UiCacheScope(user with { CanExport = true }));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (string suffix in new[] { "", "-wal", "-shm" }) File.Delete(_path + suffix);
    }
}

using Xunit;

namespace Watcher.Uploader.Tests;

public sealed class ActivityQueueTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("activity-").FullName;
    private readonly DateTime _now = DateTime.UtcNow;
    private ActivityBatch Batch() => new(1, Guid.NewGuid(), 3, "session", "alice", _now.AddMinutes(-1), _now,
        [new(_now.AddMinutes(-1), _now.AddSeconds(-10), "chrome", "private", "example.org")]);

    [Fact]
    public async Task ProcessModeMinimizesBeforeWritingAndRetriesSameId()
    {
        var batch = Batch();
        string file = ActivityQueue.Enqueue(_dir, batch, "process");
        Assert.DoesNotContain("private", File.ReadAllText(file));
        Assert.DoesNotContain("example.org", File.ReadAllText(file));
        Assert.Throws<InvalidDataException>(() => ActivityQueue.Enqueue(_dir, Batch(), "off"));
        var queue = new ActivityQueue(_dir, LossJournal.At(Path.Combine(_dir, "loss")));
        int calls = 0;
        Task<int> Send(ActivityBatch b, CancellationToken _)
        {
            Assert.Equal(batch.BatchId, b.BatchId);
            Assert.Null(b.Intervals[0].Site);
            return Task.FromResult(++calls == 1 ? 503 : 200);
        }
        await queue.DrainAsync(_now, true, Send, default);
        await queue.DrainAsync(_now.AddSeconds(1), true, Send, default);
        Assert.Equal(1, calls);
        Assert.True(File.Exists(file));
        await queue.DrainAsync(_now.AddSeconds(6), true, Send, default);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task DeniedStopsQueueAndCollisionIsLoggedWithoutBlockingNext()
    {
        var losses = LossJournal.At(Path.Combine(_dir, "loss"));
        var queue = new ActivityQueue(_dir, losses);
        var bad = Batch();
        string path = ActivityQueue.Enqueue(_dir, bad, "full");
        File.SetLastWriteTimeUtc(path, _now.AddMinutes(-1));
        string good = ActivityQueue.Enqueue(_dir, Batch(), "full");
        int calls = 0;
        await queue.DrainAsync(_now, true, (_, _) => Task.FromResult(403), default);
        Task<int> Send(ActivityBatch batch, CancellationToken _)
        {
            calls++;
            return Task.FromResult(batch.BatchId == bad.BatchId ? 409 : 200);
        }
        await queue.DrainAsync(_now.AddMinutes(1), true, Send, default);
        Assert.Equal(0, calls);
        queue.Authorized();
        await queue.DrainAsync(_now.AddMinutes(2), true, Send, default);
        Assert.Equal(2, calls);
        Assert.False(File.Exists(good));
        Assert.Equal(Path.GetFileName(path), Assert.Single(losses.Pending(10)).File);
    }

    [Fact]
    public async Task OfflineQuotaDoesNotTouchVideo()
    {
        string video = Path.Combine(_dir, "saved.mp4");
        File.WriteAllText(video, "keep");
        var losses = LossJournal.At(Path.Combine(_dir, "loss"));
        var queue = new ActivityQueue(_dir, losses, 1);
        ActivityQueue.Enqueue(_dir, Batch(), "full");
        await queue.DrainAsync(_now, false, (_, _) => throw new InvalidOperationException(), default);
        Assert.Equal(LossJournal.ReasonQuota, Assert.Single(losses.Pending(10)).Reason);
        Assert.True(File.Exists(video));
    }

    [Fact]
    public void MinuteWriterMergesAdjacentSamplesAndLeavesGaps()
    {
        var writer = new ActivityBatchWriter(_dir, 3, "session", "alice", "process");
        for (int i = 0; i < 60; i++)
        {
            if (i >= 20 && i < 35) continue;
            writer.Observe(_now.AddSeconds(i), _now.AddSeconds(i + 1), "editor", "window-" + i, "example.org");
        }
        string path = Assert.Single(Directory.GetFiles(_dir, "*.activity"));
        var batch = ActivityBatch.Parse(File.ReadAllBytes(path))!;
        Assert.Equal(2, batch.Intervals.Length);
        Assert.Equal(20, (batch.Intervals[0].EndUtc - batch.Intervals[0].StartUtc).TotalSeconds);
        Assert.Equal(25, (batch.Intervals[1].EndUtc - batch.Intervals[1].StartUtc).TotalSeconds);
        Assert.All(batch.Intervals, x => { Assert.Null(x.Title); Assert.Null(x.Site); });
        Assert.Throws<InvalidDataException>(() => writer.Observe(_now.AddMinutes(2), _now.AddMinutes(4), "editor", null, null));
        var disabled = new ActivityBatchWriter(_dir, 4, "session", "alice", "off");
        disabled.Observe(_now, _now.AddSeconds(1), "editor", null, null);
        disabled.Flush();
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task DefaultQuotaKeepsExactly128MiBAndDropsOldestFirst()
    {
        var losses = LossJournal.At(Path.Combine(_dir, "loss"));
        var queue = new ActivityQueue(_dir, losses);
        // Проверяем размеры файлов без чтения содержимого в автономном режиме.
        string AddFile(int index)
        {
            string path = Path.Combine(_dir, $"{Guid.NewGuid():N}.activity");
            using (var file = File.Create(path)) file.SetLength(256 * 1024);
            File.SetLastWriteTimeUtc(path, _now.AddSeconds(index - 600));
            return path;
        }
        string oldest = AddFile(0);
        for (int i = 1; i < 512; i++) AddFile(i);
        await queue.DrainAsync(_now, false, (_, _) => throw new InvalidOperationException(), default);
        Assert.Empty(losses.Pending(10));
        string newest = AddFile(512);
        await queue.DrainAsync(_now, false, (_, _) => throw new InvalidOperationException(), default);
        var loss = Assert.Single(losses.Pending(10));
        Assert.Equal(LossJournal.ReasonQuota, loss.Reason);
        Assert.Equal(Path.GetFileName(oldest), loss.File);
        Assert.False(File.Exists(oldest));
        Assert.True(File.Exists(newest));
        Assert.Equal(512, Directory.GetFiles(_dir, "*.activity").Length);
    }

    [Fact]
    public async Task ReplayOneDayAfterRestartInTwentyPacketPages()
    {
        var losses = LossJournal.At(Path.Combine(_dir, "loss"));
        var expected = new HashSet<Guid>();
        for (int i = 1; i <= 1440; i++)
        {
            var start = _now.AddMinutes(-i);
            var batch = new ActivityBatch(1, Guid.NewGuid(), 3, "session", "alice", start,
                start.AddMinutes(1), [new(start, start.AddSeconds(45), "editor")]);
            ActivityQueue.Enqueue(_dir, batch, "process");
            expected.Add(batch.BatchId);
        }
        var queue = new ActivityQueue(_dir, losses);
        await queue.DrainAsync(_now, false, (_, _) => throw new InvalidOperationException(), default);
        queue = new ActivityQueue(_dir, losses);
        for (int page = 1; page <= 72; page++)
        {
            await queue.DrainAsync(_now, true, (batch, _) =>
            {
                Assert.True(expected.Remove(batch.BatchId));
                return Task.FromResult(200);
            }, default);
            Assert.Equal(1440 - page * 20, expected.Count);
        }
        Assert.Empty(losses.Pending(10));
        Assert.Empty(Directory.GetFiles(_dir, "*.activity"));
    }

    [Fact]
    public void OptionalDetailsStayOutOfDefaultAndProcessQueues()
    {
        var plain = new ActivityBatchWriter(_dir, 1, "s", "user", "process");
        plain.Observe(_now, _now.AddSeconds(1), "chrome", "private", "youtube.com", "/watch", true);
        plain.Flush();
        string text = File.ReadAllText(Assert.Single(Directory.GetFiles(_dir)));
        foreach (var forbidden in new[] { "private", "youtube.com", "page", "/watch", "input" })
            Assert.DoesNotContain(forbidden, text);
    }

    [Fact]
    public void SummaryResetsAtMinuteBoundaryAndDoesNotSplitWindows()
    {
        var writer = new ActivityBatchWriter(_dir, 1, "s", "user", "full", true);
        for (int i = 0; i < 61; i++)
            writer.Observe(_now.AddSeconds(i), _now.AddSeconds(i + 1), "chrome", "Demo", "youtube.com", "/watch",
                i < 20 ? true : i < 60 ? false : null);
        writer.Flush();
        var rows = Directory.GetFiles(_dir).Select(f => ActivityBatch.Parse(File.ReadAllBytes(f))!)
            .OrderBy(b => b.StartUtc).ToArray();
        Assert.Equal(2, rows.Length);
        Assert.Single(rows[0].Intervals);
        Assert.Equal(new InputWindow(20000, 40000, 0), rows[0].Input);
        Assert.Equal(new InputWindow(0, 0, 1000), rows[1].Input);
    }

    public void Dispose() => Directory.Delete(_dir, true);
}

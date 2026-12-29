using System.Text.Json;
using Watcher.Uploader;
using Xunit;

namespace Watcher.Capture.Tests;

[Collection("Activity sampling")]
public sealed class ActivityDetailTests
{
    [Fact]
    public void CountsButtonDownAndKeyReleaseOnceAndBoundsMovement()
    {
        var input = new InputAccumulator();
        input.Mouse(0x155, true, 10);
        input.Mouse(0x2aa, true, 20);
        input.Mouse(0x400, true, 100);
        input.Keyboard(0);
        input.Keyboard(0);
        input.Keyboard(1);
        Assert.Equal(new InputCounters(5, 1, 200), input.Take(1000));
        Assert.Equal(new InputCounters(0, 0, 0), input.Take(1000));
        input.Mouse(1, false, 10);
        input.Mouse(2, false, 20);
        input.Mouse(1, false, 110);
        input.Mouse(2, false, 120);
        Assert.Equal(new InputCounters(2, 0, 0), input.Take(1000));
        input.Mouse(1, true, 1);
        Assert.Equal(new InputCounters(1, 0, 25), input.Take(25));
    }

    [Fact]
    public void AbsoluteMotionRequiresChangeOnSameDeviceWithinSample()
    {
        var input = new InputAccumulator();
        input.MousePacket(0, 1, 0, 120, 240, 0);
        input.MousePacket(0, 1, 1, 120, 240, 110);
        input.MousePacket(0, 3, 0, 121, 240, 210);
        input.MousePacket(0, 3, 0, 122, 240, 220);
        input.MousePacket(0, 3, 0, 122, 241, 310);
        input.MousePacket(1, 1, 0, 800, 700, 410);
        Assert.Equal(new InputCounters(1, 0, 200), input.Take(1000));
        input.MousePacket(1, 1, 0, 500, 300, 10);
        input.MousePacket(1, 0, 0, 1, 0, 110);
        input.MousePacket(1, 1, 0, 501, 300, 210);
        Assert.Equal(new InputCounters(0, 0, 100), input.Take(1000));
    }

    [Fact]
    public void WindowsCanRegisterAndReleaseCounters()
    {
        if (!OperatingSystem.IsWindows()) return;
        for (int i = 0; i < 2; i++)
        {
            using var source = new SessionCounters();
            Assert.True(SpinWait.SpinUntil(() =>
            {
                source.Begin();
                return source.Take(1000) != null;
            }, TimeSpan.FromSeconds(5)));
        }
    }

    [Fact]
    public void MissingSampleAndDisabledPolicyOmitCounters()
    {
        foreach (bool enabled in new[] { false, true })
        {
            using var temp = new TemporaryQueue();
            var writer = new ActivityBatchWriter(temp.Dir, 2, "s", "user", "process", inputCounters: enabled);
            var now = DateTime.UtcNow;
            writer.Observe(now, now.AddSeconds(1), "app", null, null, counters: new(1, 2, 300));
            writer.Observe(now.AddSeconds(1), now.AddSeconds(2), "app", null, null);
            writer.Flush();
            Assert.DoesNotContain("counters", File.ReadAllText(Assert.Single(Directory.GetFiles(temp.Dir))));
        }
    }

    [Fact]
    public void RecencyHandlesWrapAndRegressions()
    {
        var input = new SessionInput();
        Assert.True(input.Classify(100, uint.MaxValue - 50));
        Assert.True(input.Classify(60000, 1));
        Assert.False(input.Classify(60001, 1));
        Assert.Null(input.Classify(60002, 0));
        Assert.Null(input.Classify(3, 1000));
    }

    [Fact]
    public void WindowsSessionProvidesAnInputAge()
    {
        if (OperatingSystem.IsWindows()) Assert.NotNull(new SessionInput().Recent());
    }

    [Fact]
    public async Task ExcludedPeriodsDoNotCount()
    {
        using var temp = new TemporaryQueue();
        var writer = new ActivityBatchWriter(temp.Dir, 2, "s", "user", "full", true, true);
        const string address = "https://пример.рф:8443/crm/orders/SECRET?token=SECRET";
        string? site = ActivityLog.SiteFromAddress(address);
        var excluded = new RecordingPolicy(null, null, null, excludeSites: ["xn--e1afmkfd.xn--p1ai"]);
        Assert.Equal(PauseReason.ExcludedSite, excluded.Excluded(new("chrome", "Page", 1), site));
        var unicode = new RecordingPolicy(null, null, null, excludeSites: ["пример.рф"]);
        Assert.Equal(PauseReason.ExcludedSite, unicode.Excluded(new("chrome", "Page", 1), "xn--e1afmkfd.xn--p1ai."));
        int reads = 0, ticks = 0;
        var sampler = new ActivitySampler(writer, RecordingPolicy.RecordAlways, "full",
            () => true, () => new("chrome", "Page", 1), _ => true,
            _ => throw new InvalidOperationException(), _ => (true, site, ActivityPage.Classify(address, site, "path")),
            () => ++reads == 1 ? true : null, _ => new(++ticks, 1, 100));
        var now = DateTime.UtcNow;
        for (int i = 0; i < 5; i++) await sampler.TickAsync(now.AddSeconds(i), i != 2, default);
        writer.Flush();
        Assert.Equal(2, reads);
        var root = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Assert.Single(Directory.GetFiles(temp.Dir))));
        Assert.Equal(1000, root.GetProperty("input").GetProperty("recentMs").GetInt32());
        Assert.Equal(1000, root.GetProperty("input").GetProperty("unknownMs").GetInt32());
        Assert.Equal(7, root.GetProperty("counters").GetProperty("mouseClicks").GetInt32());
        Assert.Equal(2, root.GetProperty("counters").GetProperty("keyPresses").GetInt32());
        Assert.Equal(200, root.GetProperty("counters").GetProperty("mouseMoveMs").GetInt32());
        Assert.DoesNotContain("SECRET", root.GetRawText());
        var first = root.GetProperty("intervals")[0];
        Assert.Equal("xn--e1afmkfd.xn--p1ai", first.GetProperty("site").GetString());
        Assert.Equal("/crm/orders/{id}", first.GetProperty("page").GetString());
    }

    private sealed class TemporaryQueue : IDisposable
    {
        internal readonly string Dir = Directory.CreateTempSubdirectory().FullName;
        public void Dispose() => Directory.Delete(Dir, true);
    }
}

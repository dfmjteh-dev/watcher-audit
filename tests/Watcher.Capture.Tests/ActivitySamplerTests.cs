using System.Text.Json;
using Watcher.Uploader;
using Xunit;

namespace Watcher.Capture.Tests;

// Один тест намеренно задерживает ответ на 650 мс. Остальные проверяют
// соседние отсчёты с рабочим лимитом 500 мс и требуют свободного потока.
[CollectionDefinition("Activity sampling", DisableParallelization = true)]
public sealed class ActivitySamplingCollection { }

[Collection("Activity sampling")]
public sealed class ActivitySamplerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly DateTime _time = DateTime.UtcNow;
    private ActiveWindowInfo _window = new("chrome", "Inbox", 10);
    private string? _site = "mail.example";
    private bool _available = true;

    public void Dispose() => Directory.Delete(_dir, true);

    private JsonElement[] Batches() => Directory.GetFiles(_dir, "*.activity")
        .Select(path => JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(path))).ToArray();

    private ActivitySampler Create(ActivityBatchWriter writer, RecordingPolicy? rules = null,
        Func<ActiveWindowInfo, (bool, string?)>? lookup = null) =>
        new(writer, rules ?? RecordingPolicy.RecordAlways, "full", () => _available,
            () => _window, _ => true, lookup ?? (_ => (true, _site)));

    [Theory]
    [InlineData(2, 0, 1, true)]
    [InlineData(3, 0, 1, false)]
    [InlineData(2, 4, 1, false)]
    [InlineData(2, 0, 0, false)]
    [InlineData(2, 0, -1, false)]
    public void Only_active_unlocked_session_is_eligible(int session, int state, int flags, bool expected) =>
        Assert.Equal(expected, SessionDesktop.IsUnlocked(2, session, state, flags));

    [Fact]
    public async Task Activity_start_and_reload_never_construct_video()
    {
        for (int revision = 1; revision <= 2; revision++)
        {
            await CaptureRouter.RunAsync("activity", () => throw new InvalidOperationException(), async () =>
            {
                var writer = new ActivityBatchWriter(_dir, revision, "s1", "alice", "full");
                var sampler = Create(writer);
                await sampler.TickAsync(_time.AddSeconds(revision), true, default);
                await sampler.TickAsync(_time.AddSeconds(revision + 1), true, default);
                writer.Flush();
            });
        }
        var batches = Batches().OrderBy(b => b.GetProperty("policyRevision").GetInt64()).ToArray();
        Assert.Equal(2, batches.Length);
        Assert.Equal(batches[0].GetProperty("endUtc").GetDateTime(), batches[1].GetProperty("startUtc").GetDateTime());
        Assert.Empty(Directory.GetFiles(_dir, "*.mp4"));
    }

    [Fact]
    public async Task Disabled_or_outside_schedule_skips_probes()
    {
        foreach (var detail in new[] { "full", "off" })
        {
            var writer = new ActivityBatchWriter(_dir, 1, "s1", "alice", detail);
            var rules = new RecordingPolicy([new([1], "01:00", "02:00")], null, null);
            var sampler = new ActivitySampler(writer, rules, detail, () => throw new InvalidOperationException(),
                () => _window, _ => false, _ => default);
            var monday = new DateTime(2026, 1, 5, 1, 30, 0, DateTimeKind.Local).ToUniversalTime();
            await sampler.TickAsync(monday, detail == "off", default);
            await sampler.TickAsync(monday.AddHours(3), true, default);
        }
    }

    [Fact]
    public async Task Never_bridge_unknown_session_pause_or_exclusions()
    {
        var writer = new ActivityBatchWriter(_dir, 1, "s1", "alice", "full");
        var sampler = Create(writer, new(null, ["secret"], ["Private"], excludeSites: ["bank.example"]));
        int i = 0;
        Task Tick(bool allowed = true) => sampler.TickAsync(_time.AddSeconds(i++), allowed, default);
        await Tick();
        _available = false;
        await Tick();
        _available = true;
        await Tick();
        await Tick(false);
        await Tick();
        _site = null;
        await Tick();
        await Tick();
        _site = "online.bank.example";
        await Tick();
        await Tick();
        _site = "mail.example";
        _window = new("secret", "Inbox", 10);
        await Tick();
        await Tick();
        _window = new("chrome", "Private", 10);
        await Tick();
        await Tick();
        _window = new("chrome", "Inbox", 10);
        await Tick();
        writer.Flush();
        Assert.Empty(Batches());
        await Tick();
        writer.Flush();
        Assert.Single(Batches());
    }

    [Fact]
    public async Task Changed_window_or_locked_during_browser_probe_discards_sample()
    {
        var writer = new ActivityBatchWriter(_dir, 1, "s1", "alice", "full");
        int count = 0;
        var sampler = Create(writer, lookup: _ =>
        {
            count++;
            if (count == 2) _window = new("chrome", "Other", 10);
            if (count == 4) _available = false;
            return (true, _site);
        });
        for (int i = 0; i < 4; i++) await sampler.TickAsync(_time.AddSeconds(i), true, default);
        writer.Flush();
        Assert.Empty(Batches());
    }

    [Fact]
    public async Task Late_domain_is_never_reused_after_timeout()
    {
        var writer = new ActivityBatchWriter(_dir, 1, "s1", "alice", "full");
        int calls = 0;
        var sampler = Create(writer, lookup: _ =>
        {
            if (++calls > 1) return (true, "new.example");
            Thread.Sleep(650);
            return (true, "old.example");
        });
        await sampler.TickAsync(_time, true, default);
        await sampler.TickAsync(_time.AddSeconds(1), true, default);
        await Task.Delay(250);
        await sampler.TickAsync(_time.AddSeconds(2), true, default);
        await sampler.TickAsync(_time.AddSeconds(3), true, default);
        writer.Flush();
        var batch = Assert.Single(Batches());
        Assert.Equal(_time.AddSeconds(2), batch.GetProperty("startUtc").GetDateTime());
        Assert.Equal("new.example", batch.GetProperty("intervals")[0].GetProperty("site").GetString());
    }

    [Fact]
    public async Task Concurrent_users_write_separate_batches_and_session_status()
    {
        async Task Record(int session, string user)
        {
            var writer = new ActivityBatchWriter(_dir, 1, $"s{session}", user, "process");
            var sampler = new ActivitySampler(writer, RecordingPolicy.RecordAlways, "process", () => true,
                () => _window, _ => throw new InvalidOperationException(), _ => default);
            await sampler.TickAsync(_time, true, default);
            await sampler.TickAsync(_time.AddSeconds(1), true, default);
            writer.Flush();
            CaptureStatusFile.Write(_dir, user, null, false, 1, "activity", session);
        }
        await Task.WhenAll(Record(1, "alice"), Record(2, "bob"), Record(3, "alice"));
        Assert.Equal(3, Directory.GetFiles(_dir, "*.status").Length);
        var batches = Batches().OrderBy(b => b.GetProperty("sessionId").GetString()).ToArray();
        Assert.Equal(new[] { "alice", "bob", "alice" }, batches.Select(b => b.GetProperty("user").GetString()));
        Assert.All(batches, b => Assert.False(b.GetProperty("intervals")[0].TryGetProperty("title", out _)));
    }
}

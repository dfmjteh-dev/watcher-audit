using Xunit;

namespace Watcher.Server.Tests;

public sealed class AppCatalogCacheTests
{
    [Fact]
    public async Task ReadersAndOldCursorsRemainAvailableWhileRefreshBuilds()
    {
        var pending = new TaskCompletionSource<IReadOnlyList<AppCatalogCache.Item>>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var cache = new AppCatalogCache(_ => ++calls == 1
            ? Task.FromResult<IReadOnlyList<AppCatalogCache.Item>>([new("alpha", 2, false), new("beta", 1, true)])
            : pending.Task);
        var first = await cache.GetAsync(null, 1, null, default);
        var refresh = cache.RefreshAsync(default, force: true);
        try
        {
            var read = cache.GetAsync(null, 1, null, default);
            Assert.True(read.IsCompletedSuccessfully);
            Assert.Equal("alpha", (await read)!.Items.Single().Process);
            var next = cache.GetAsync(null, 1, first!.NextCursor, default);
            Assert.True(next.IsCompletedSuccessfully);
            Assert.Equal("beta", (await next)!.Items.Single().Process);
            Assert.Null(await cache.GetAsync("changed-filter", 1, first.NextCursor, default));
        }
        finally { pending.TrySetResult([new("gamma", 3, false)]); await refresh; }
        Assert.Equal("gamma", (await cache.GetAsync(null, 1, null, default))!.Items.Single().Process);
        Assert.Equal("beta", (await cache.GetAsync(null, 1, first!.NextCursor, default))!.Items.Single().Process);
    }

    [Fact]
    public async Task ColdRequestsAndWorkerShareOneBuild()
    {
        var pending = new TaskCompletionSource<IReadOnlyList<AppCatalogCache.Item>>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var cache = new AppCatalogCache(_ => { calls++; return pending.Task; });
        var first = cache.GetAsync(null, 10, null, default);
        var second = cache.GetAsync(null, 10, null, default);
        var worker = cache.RefreshAsync(default);
        Assert.Equal(1, calls);
        pending.SetResult([new("ready", 1, false)]);
        Assert.Equal("ready", (await first)!.Items.Single().Process);
        Assert.Equal("ready", (await second)!.Items.Single().Process);
        await worker;
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task FailedRefreshKeepsPreviousSnapshot()
    {
        int calls = 0;
        var cache = new AppCatalogCache(_ => ++calls == 1
            ? Task.FromResult<IReadOnlyList<AppCatalogCache.Item>>([new("ready", 1, false)])
            : Task.FromException<IReadOnlyList<AppCatalogCache.Item>>(new IOException("temporary")));
        await cache.RefreshAsync(default);
        await Assert.ThrowsAsync<IOException>(() => cache.RefreshAsync(default, force: true));
        Assert.Equal("ready", (await cache.GetAsync(null, 10, null, default))!.Items.Single().Process);
    }
}

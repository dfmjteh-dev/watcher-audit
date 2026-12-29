using System.Text.Json;
using Xunit;

namespace Watcher.Uploader.Tests;

public sealed class CapturePolicyTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"policy-{Guid.NewGuid():N}.json");
    private static JsonElement Config(string text) => JsonSerializer.Deserialize<JsonElement>(text);

    [Fact]
    public void StartupRequiresCompletePolicyEvenForDefaultVideo()
    {
        Assert.Throws<InvalidDataException>(() => CapturePolicy.Read("{}"));
        var config = Config("""{"activity":"off","excludeTitles":["Пример"]}""");
        var policy = CapturePolicy.Create(1, config);
        Assert.Equal("video", policy.Mode);
        Assert.Throws<InvalidDataException>(() => CapturePolicyCache.Store(_path, config, "hash", null));
        Assert.False(File.Exists(_path));
        CapturePolicyCache.Store(_path, config, "hash", policy);
        Assert.Equal(policy, CapturePolicy.Read(File.ReadAllText(_path)));
        Assert.Equal("hash", Uploader.CachedConfigHash(_path));
    }

    [Fact]
    public void PartialStaleAndConflictingRepliesCannotResumeVideo()
    {
        var config = Config("""{"captureMode":"activity","activity":"off"}""");
        var policy = CapturePolicy.Create(5, config);
        CapturePolicyCache.Store(_path, config, "hash", policy);
        string previous = File.ReadAllText(_path);
        var video = Config("{}");
        CapturePolicyCache.Store(_path, video, "old", CapturePolicy.Create(4, video));
        Assert.Throws<InvalidDataException>(() => CapturePolicyCache.Store(_path, video, "hash", policy));
        Assert.Throws<InvalidDataException>(() => CapturePolicyCache.Store(_path, video, "hash", CapturePolicy.Create(5, video)));
        Assert.Throws<InvalidDataException>(() => CapturePolicyCache.Store(_path, video, "hash", null));
        Assert.Equal(previous, File.ReadAllText(_path));
        Assert.Throws<InvalidDataException>(() => CapturePolicy.Read(previous.Replace("off", "full")));
        CapturePolicyCache.Store(_path, video, "new", CapturePolicy.Create(6, video));
        Assert.Equal("video", CapturePolicy.Read(File.ReadAllText(_path)).Mode);
    }

    [Fact]
    public void UnknownModeStopsCaptureWithoutDestroyingLastPolicy()
    {
        var config = Config("{}");
        CapturePolicyCache.Store(_path, config, "hash", CapturePolicy.Create(1, config));
        var unknown = Config("""{"captureMode":"future"}""");
        Assert.Throws<InvalidDataException>(() => CapturePolicyCache.Store(_path, unknown, "hash", null));
        Assert.True(File.Exists(_path + ".blocked"));
        Assert.Equal(1, CapturePolicy.Read(File.ReadAllText(_path)).Revision);
        CapturePolicyCache.Store(_path, config, "hash", CapturePolicy.Create(1, config));
        Assert.True(File.Exists(_path + ".blocked"));
        CapturePolicyCache.Store(_path, config, "hash", CapturePolicy.Create(3, config));
        Assert.False(File.Exists(_path + ".blocked"));
    }

    public void Dispose()
    {
        File.Delete(_path);
        File.Delete(_path + ".blocked");
        File.Delete(_path + ".tmp");
    }
}

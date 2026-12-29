using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Watcher.Uploader;

// Пакеты наследуют ACL существующей очереди. Расширение не совпадает с MP4 и его sidecar.
internal sealed class ActivityQueue(string directory, LossJournal losses, long maxBytes = 128L * 1024 * 1024)
{
    internal static string Enqueue(string directory, ActivityBatch batch, string detail)
    {
        batch = batch.Minimize(detail);
        if (!batch.Valid()) throw new InvalidDataException("invalid activity interval");
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(batch, ActivityBatch.Json);
        if (bytes.Length > ActivityBatch.MaxBytes) throw new InvalidDataException("activity batch too large");
        string path = Path.Combine(directory, $"{batch.BatchId:N}.activity");
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            File.Move(tmp, path);
            return path;
        }
        finally { File.Delete(tmp); }
    }

    private DateTime _next;
    private int _delay = 5;
    private bool _denied;

    internal void Authorized() => _denied = false;

    internal async Task DrainAsync(DateTime now, bool authenticated,
        Func<ActivityBatch, CancellationToken, Task<int>> send, CancellationToken ct)
    {
        var files = new DirectoryInfo(directory).EnumerateFiles("*.activity")
            .Where(f => !f.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                Guid.TryParseExact(Path.GetFileNameWithoutExtension(f.Name), "N", out _))
            .OrderBy(f => f.LastWriteTimeUtc).ToArray();
        long bytes = files.Sum(f => f.Length);
        int remaining = 20;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            void Drop(string reason)
            {
                if (!losses.TryAdd(file.Name, file.Length, reason, now)) return;
                bytes -= file.Length;
                file.Delete();
            }
            if (now - file.LastWriteTimeUtc > TimeSpan.FromHours(48)) { Drop(LossJournal.ReasonAge); continue; }
            if (file.Length > ActivityBatch.MaxBytes) { Drop(LossJournal.ReasonTooLarge); continue; }
            if (bytes > maxBytes) { Drop(LossJournal.ReasonQuota); continue; }
            if (_denied || !authenticated || now < _next || remaining-- <= 0) break;
            var batch = ActivityBatch.Parse(await File.ReadAllBytesAsync(file.FullName, ct));
            if (batch is null || !batch.Valid() || batch.BatchId.ToString("N") != Path.GetFileNameWithoutExtension(file.Name))
            {
                Drop(LossJournal.ReasonBroken);
                continue;
            }
            if (now - batch.StartUtc > TimeSpan.FromHours(48)) { Drop(LossJournal.ReasonAge); continue; }
            int result;
            try { result = await send(batch, ct); }
            catch (Exception ex) when (ex is HttpRequestException or JsonException || ex is OperationCanceledException && !ct.IsCancellationRequested)
            { result = 503; }
            if (result == 200) { file.Delete(); _delay = 5; continue; }
            if (result is 401 or 403) { _denied = true; break; }
            if (result is 400 or 409 or 410 or 413 or 422)
            {
                Drop(result == 410 ? LossJournal.ReasonAge : LossJournal.ReasonBroken);
                continue;
            }
            _next = now.AddSeconds(_delay);
            _delay = Math.Min(300, 2 * _delay);
            break;
        }
    }
}

public sealed partial class Uploader
{
    internal async Task<int> SendActivityAsync(ActivityBatch batch, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await SendAsync(HttpMethod.Post, _cfg.ServerUrl.TrimEnd('/') + "/api/activity",
            JsonContent.Create(batch, options: ActivityBatch.Json), timeout.Token);
        if (response.StatusCode != HttpStatusCode.OK) return (int)response.StatusCode;
        var ack = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: timeout.Token);
        return ack.ValueKind == JsonValueKind.Object && ack.TryGetProperty("batchId", out var id) &&
            id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var key) && key == batch.BatchId ? 200 : 503;
    }
}

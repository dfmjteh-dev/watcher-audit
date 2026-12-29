using System.Text.Json;

namespace Watcher.Uploader;

// Один экземпляр на сеанс и ревизию. Вызывающий передаёт только наблюдавшуюся
// часть секунды. Неизвестные периоды не продлевают предыдущее окно.
public sealed class ActivityBatchWriter(string queueDir, long revision, string sessionId, string user, string detail, bool inputSummary = false, bool inputCounters = false)
{
    private readonly List<ActivityInterval> _items = [];
    private DateTime _lastEnd;
    private Guid _id = Guid.NewGuid();
    private int _bytes;
    private InputCounters? _counts = new(0, 0, 0);
    private long _recentTicks, _idleTicks;

    public void Observe(DateTime startUtc, DateTime endUtc, string process, string? title, string? site,
        string? page = null, bool? recent = null, InputCounters? counters = null)
    {
        if (detail == "off") return;
        if (detail is not ("full" or "process") || startUtc < _lastEnd ||
            endUtc <= startUtc || endUtc - startUtc > TimeSpan.FromSeconds(1))
            throw new InvalidDataException("invalid activity sample");
        var item = new ActivityInterval(startUtc, endUtc, process,
            detail == "full" ? title : null, detail == "full" ? site : null, detail == "full" ? page : null);
        if (!new ActivityBatch(1, _id, revision, sessionId, user, startUtc, endUtc, [item]).Valid())
            throw new InvalidDataException("invalid activity sample");
        int size = JsonSerializer.SerializeToUtf8Bytes(item, ActivityBatch.Json).Length + 1;
        // Резерв под шапку с экранированными именами сеанса и пользователя.
        if (_items.Count > 0 && (endUtc - _items[0].StartUtc > TimeSpan.FromMinutes(1) ||
            _items.Count >= 120 || _bytes + size > ActivityBatch.MaxBytes - 4096))
            Flush();
        if (_items.Count > 0 && _items[^1] is var last && last.EndUtc == startUtc &&
            last.Process == process && last.Title == item.Title && last.Site == item.Site && last.Page == item.Page)
            _items[^1] = last with { EndUtc = endUtc };
        else
        {
            _items.Add(item);
            _bytes += size;
        }
        if (inputSummary && recent.HasValue)
        {
            if (recent.Value) _recentTicks += (endUtc - startUtc).Ticks;
            else _idleTicks += (endUtc - startUtc).Ticks;
        }
        // Пропуск измерения делает сумму всего пакета неизвестной.
        if (inputCounters && _counts is { } sum)
            _counts = counters is { MouseClicks: >= 0 and <= 1000, KeyPresses: >= 0 and <= 1000, MouseMoveMs: >= 0 } &&
                counters.MouseMoveMs <= (endUtc - startUtc).TotalMilliseconds &&
                sum.MouseClicks + counters.MouseClicks <= 60000 && sum.KeyPresses + counters.KeyPresses <= 60000
                ? new(sum.MouseClicks + counters.MouseClicks, sum.KeyPresses + counters.KeyPresses,
                    sum.MouseMoveMs + counters.MouseMoveMs) : null;
        _lastEnd = endUtc;
        if (endUtc - _items[0].StartUtc >= TimeSpan.FromMinutes(1)) Flush();
    }

    public void Flush()
    {
        if (_items.Count == 0) return;
        var batch = new ActivityBatch(1, _id, revision, sessionId, user, _items[0].StartUtc, _lastEnd, _items.ToArray());
        if (inputSummary)
        {
            long total = _items.Sum(i => (i.EndUtc - i.StartUtc).Ticks / TimeSpan.TicksPerMillisecond);
            long recent = Math.Min(total, _recentTicks / TimeSpan.TicksPerMillisecond);
            long idle = Math.Min(total - recent, _idleTicks / TimeSpan.TicksPerMillisecond);
            batch = batch with { Input = new(recent, idle, total - recent - idle) };
        }
        if (inputCounters) batch = batch with { Counters = _counts };
        ActivityQueue.Enqueue(queueDir, batch, detail);
        _counts = new(0, 0, 0);
        _items.Clear();
        _bytes = 0;
        _recentTicks = _idleTicks = 0;
        _id = Guid.NewGuid();
    }
}

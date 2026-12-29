using Watcher.Uploader;

namespace Watcher.Capture;

// В пакет попадает только подтверждённая часть интервала между двумя опросами.
internal sealed class ActivitySampler(ActivityBatchWriter writer, RecordingPolicy rules, string detail,
    Func<bool> available, Func<ActiveWindowInfo?> window, Func<string?, bool> browser,
    Func<ActiveWindowInfo, (bool Done, string? Site)> lookup,
    Func<ActiveWindowInfo, (bool Done, string? Site, string? Page)>? pageLookup = null,
    Func<bool?>? recentInput = null, Func<int, InputCounters?>? take = null, Action? begin = null)
{
    private sealed record Observation(ActiveWindowInfo Window, string? Site, string? Page);
    private Task<Observation?>? _pending;
    private Observation? _previous;
    private DateTime _at;

    private Observation? Probe()
    {
        if (!available() || window() is not { Process: { Length: > 0 } } w || w.Window == 0) return null;
        if (rules.Excluded(w) is PauseReason.ExcludedProcess or PauseReason.ExcludedTitle) return null;
        string? site = null, page = null;
        if ((detail == "full" || rules.HasSiteRules) && browser(w.Process))
        {
            bool done;
            if (detail == "full" && pageLookup is not null) (done, site, page) = pageLookup(w);
            else (done, site) = lookup(w);
            if (!done || (rules.HasSiteRules && site is null)) return null;
        }
        if (rules.Excluded(w, site) != PauseReason.None || !available() || window() != w) return null;
        // Правила исключений применены к исходному домену. Контракт очереди требует ASCII.
        if (site is not null && site.LastIndexOf(':') is > 0 and var colon &&
            site.IndexOf(':') == colon && site[(colon + 1)..].All(char.IsAsciiDigit))
            site = site[..colon];
        if (site is not null && !site.All(char.IsAscii))
        {
            try { site = new System.Globalization.IdnMapping().GetAscii(site).ToLowerInvariant(); }
            catch (ArgumentException) { return null; }
        }
        return new(w, site, page);
    }

    internal async Task TickAsync(DateTime utc, bool allowed, CancellationToken ct)
    {
        // Забираем до всех ранних выходов, чтобы пауза не попала в следующий интервал.
        var counts = take?.Invoke((int)Math.Clamp((utc - _at).TotalMilliseconds, 0, 1000));
        var previous = _previous;
        _previous = null;
        if (!allowed || detail is not ("full" or "process") || rules.InvalidScheduleEntries != 0 ||
            !rules.InSchedule(utc.ToLocalTime()) || _pending is { IsCompleted: false }) return;
        // Запоздалый результат не используем даже при совпадении заголовка новой вкладки.
        _pending = Task.Run(Probe, ct);
        Observation? current;
        try { current = await _pending.WaitAsync(TimeSpan.FromMilliseconds(500), ct); }
        catch (Exception ex) when (ex is TimeoutException or System.ComponentModel.Win32Exception) { return; }
        if (utc <= _at) return;
        if (current is null) return;
        if (previous == current && utc - _at <= TimeSpan.FromMilliseconds(1500))
        {
            var start = utc - _at > TimeSpan.FromSeconds(1) ? utc.AddSeconds(-1) : _at;
            string? title = detail == "full" ? current.Window.Title : null;
            if (title?.Contains("://", StringComparison.Ordinal) == true || title?.Any(char.IsControl) == true) title = null;
            // Некорректное имя процесса или домена не должно останавливать весь сеанс.
            try { writer.Observe(start, utc, current.Window.Process!, title, current.Site, current.Page, recentInput?.Invoke(), counts); }
            catch (InvalidDataException) { return; }
        }
        begin?.Invoke();
        _previous = current;
        _at = utc;
    }
}

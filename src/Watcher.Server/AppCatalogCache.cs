namespace Watcher.Server;

// Только общие счётчики процессов, доступные AdminOnly. Настройки и права не кэшируются.
public sealed class AppCatalogCache
{
    public sealed record Item(string Process, long Count, bool HasSite);
    private sealed record Snapshot(string Id, DateTime At, IReadOnlyList<Item> Items);
    private readonly SemaphoreSlim _build = new(1, 1);
    private readonly object _snapshotsLock = new();
    private readonly List<Snapshot> _snapshots = [];
    private readonly Func<CancellationToken, Task<IReadOnlyList<Item>>> _load;
    private Snapshot? _current;
    public sealed record Page(IReadOnlyList<Item> Items, string? NextCursor, DateTime AsOf, int SeenDays);

    public AppCatalogCache(Db db) : this(ct => Task.Run<IReadOnlyList<Item>>(() => db.TopProcesses(AppKindsEndpoints.SeenDays, 10000)
        .Select(p => new Item(p.Process, p.Count, p.HasSite)).ToArray(), ct))
    { }

    internal AppCatalogCache(Func<CancellationToken, Task<IReadOnlyList<Item>>> load) => _load = load;

    internal async Task RefreshAsync(CancellationToken ct, bool force = false)
    {
        await _build.WaitAsync(ct);
        try
        {
            var current = Volatile.Read(ref _current);
            if (!force && current is not null && DateTime.UtcNow - current.At < TimeSpan.FromSeconds(45)) return;
            var values = await _load(ct);
            ct.ThrowIfCancellationRequested();
            var snapshot = new Snapshot(Guid.NewGuid().ToString("N"), DateTime.UtcNow, values);
            lock (_snapshotsLock)
            {
                _snapshots.Add(snapshot);
                _snapshots.RemoveAll(s => DateTime.UtcNow - s.At > TimeSpan.FromMinutes(10));
                if (_snapshots.Count > 16) _snapshots.RemoveAt(0);
                Volatile.Write(ref _current, snapshot);
            }
        }
        finally { _build.Release(); }
    }

    public async Task<Page?> GetAsync(string? q, int limit, string? cursor, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string query = (q ?? "").Trim();
        string fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(query.ToUpperInvariant())))[..16];
        Snapshot? snapshot;
        int offset = 0;
        if (cursor is not null)
        {
            var parts = cursor.Split(':');
            if (parts.Length != 3 || parts[2] != fingerprint || !int.TryParse(parts[1], out offset) || offset < 0) return null;
            lock (_snapshotsLock)
                snapshot = _snapshots.FirstOrDefault(s => s.Id == parts[0] && DateTime.UtcNow - s.At < TimeSpan.FromMinutes(10));
            if (snapshot is null) return null;
        }
        else
        {
            snapshot = Volatile.Read(ref _current);
            // Пока фон обновляет каталог, готовый срез остаётся доступен читателям.
            // Холодный старт или длительный сбой подготовки — синхронный fallback.
            if (snapshot is null || DateTime.UtcNow - snapshot.At > TimeSpan.FromMinutes(10))
            {
                await RefreshAsync(ct);
                snapshot = Volatile.Read(ref _current)!;
            }
        }
        var matches = snapshot.Items.Where(i => query.Length == 0 || i.Process.Contains(query, StringComparison.OrdinalIgnoreCase));
        var items = matches.Skip(offset).Take(limit + 1).ToList();
        bool more = items.Count > limit;
        if (more) items.RemoveAt(items.Count - 1);
        return new(items, more ? snapshot.Id + ":" + (offset + limit) + ":" + fingerprint : null, snapshot.At, AppKindsEndpoints.SeenDays);
    }
}

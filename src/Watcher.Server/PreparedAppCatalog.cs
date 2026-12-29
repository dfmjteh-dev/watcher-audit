namespace Watcher.Server;

// Отдельный проход: долгий пересчёт процессов не задерживает сводки хостов.
public sealed class PreparedAppCatalog(AppCatalogCache catalog, ILogger<PreparedAppCatalog> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await catalog.RefreshAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e) { log.LogWarning(e, "Не удалось подготовить каталог программ; следующий проход повторит попытку"); }
            try { await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}

namespace Watcher.Server;

// Общие числовые сводки готовятся в фоне; HTTP по-прежнему проверяет текущие права.
public sealed class PreparedStatistics(Db db, ILogger<PreparedStatistics> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Run(() =>
                {
                    db.PreparedInventoryFacts(null, refresh: true);
                    stoppingToken.ThrowIfCancellationRequested();
                    var midnight = DateTime.Today.ToUniversalTime();
                    db.PreparedInventoryFacts(midnight, refresh: true);
                    stoppingToken.ThrowIfCancellationRequested();
                    db.PrepareOverviewTotals();
                }, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e) { log.LogWarning(e, "Не удалось подготовить сводки; следующий проход повторит попытку"); }
            try { await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}

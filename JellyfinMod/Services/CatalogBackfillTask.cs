using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services;

/// <summary>Jellyfin scheduled-task surface for full catalog backfill and repair.</summary>
public sealed class CatalogBackfillTask(IServiceScopeFactory scopeFactory) : IScheduledTask, IConfigurableScheduledTask
{
    /// <inheritdoc />
    public string Name => "Reconcile JellyfinMod catalog";

    /// <inheritdoc />
    public string Key => "JellyfinModCatalogReconciliation";

    /// <inheritdoc />
    public string Description => "Backfills movies and series and repairs their native Jellyfin bindings.";

    /// <inheritdoc />
    public string Category => "JellyfinMod";

    /// <inheritdoc />
    public bool IsHidden => false;

    /// <inheritdoc />
    public bool IsEnabled => true;

    /// <inheritdoc />
    public bool IsLogged => true;

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [];

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        await scope.ServiceProvider.GetRequiredService<CatalogBackfillRunner>()
            .RunAsync(progress, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Fills the catalog from the library a minute after every plugin start, so a plugin just installed or enabled (both restart
/// Jellyfin) has its catalog at once (the user, 2026-11-25: a fresh install on a copy of production showed the old page for every
/// title until Jellyfin's next library scan, up to 12 hours later). It runs before the first placeholder sync
/// (<see cref="Placeholders.PlaceholderBackfillStarter"/>, five minutes after start), queued through Jellyfin's task manager so it
/// shows and runs as the task; library scans keep the catalog current after that (<see cref="CatalogPostScanTask"/>).
/// </summary>
public sealed class CatalogBackfillStarter(ITaskManager taskManager, ILogger<CatalogBackfillStarter> logger) : IHostedService
{
    /// <summary>How long after start the first reconcile waits: past the start-up rush, before the first placeholder sync.</summary>
    public static readonly TimeSpan FirstRunDelay = TimeSpan.FromMinutes(1);

    private CancellationTokenSource? stopping;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        stopping = new CancellationTokenSource();
        var token = stopping.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(FirstRunDelay, token).ConfigureAwait(false);
                var worker = taskManager.ScheduledTasks.FirstOrDefault(task => task.ScheduledTask is CatalogBackfillTask);
                if (worker is null) return;
                logger.LogInformation("JellyfinMod fills its catalog from the library now rather than at the next library scan");
                taskManager.QueueIfNotRunning<CatalogBackfillTask>();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                logger.LogWarning("JellyfinMod could not start its first catalog reconcile; the next library scan fills the catalog: {Error}", error.Message);
            }
        }, CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        stopping?.Cancel();
        stopping?.Dispose();
        stopping = null;
        return Task.CompletedTask;
    }
}

using Jellyfin.Data.Events;
using JellyfinMod.Services.Placeholders;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services.Trakt;

/// <summary>
/// Keeps the plugin's placeholders out of everything the stock Trakt plugin sends (prod safety review 2, finding 1): its scheduled
/// export, its library events and its played marks all ask <c>TraktApi.CanSync</c> first, and the one part of that test a
/// placeholder can fail without losing what the rest of Jellyfin needs of it is the user's excluded locations, which the plugin
/// matches against the item's path. <see cref="PlaceholderItems.Scheme"/> is kept in that list for every Trakt user.
/// </summary>
/// <remarks>
/// <para>The plugin's settings page rewrites the list from its check boxes, and a newly connected user starts without one, so the
/// list is checked at startup, every <see cref="CheckInterval"/>, before either Trakt task runs and before every placeholder is
/// made. A queued library event waits ten seconds in the Trakt plugin and is tested again when it is sent, longer than the
/// interval. When the plugin runs but its settings cannot be read or saved, no placeholder is made.</para>
/// <para>What it loses: the stock plugin's import no longer marks missing episodes and movies watched; the real file is marked by
/// the import after it arrives.</para>
/// </remarks>
public sealed class TraktPlaceholderGuard(TraktPluginState trakt, ITaskManager tasks, ILogger<TraktPlaceholderGuard> logger) : IHostedService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);
    private CancellationTokenSource? stopping;
    private Task? running;
    private bool failed;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        Check();
        PlaceholderItems.MayCreate = Check;
        tasks.TaskExecuting += OnTaskExecuting;
        stopping = new CancellationTokenSource();
        running = RunAsync(stopping.Token);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        tasks.TaskExecuting -= OnTaskExecuting;
        if (stopping is null) return;
        await stopping.CancelAsync().ConfigureAwait(false);
        if (running is not null) await running.ConfigureAwait(false);
        stopping.Dispose();
        stopping = null;
    }

    // Raised before the task's own code reads its settings.
    private void OnTaskExecuting(object? sender, GenericEventArgs<IScheduledTaskWorker> eventArgs)
    {
        if (eventArgs.Argument.ScheduledTask?.Key is TraktPluginState.ExportTaskKey or TraktPluginState.SyncTaskKey) Check();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(CheckInterval);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false)) Check();
        }
        catch (OperationCanceledException)
        {
        }
    }

    private bool Check()
    {
        var ok = trakt.ExcludePlaceholders();
        if (!ok && !failed)
            logger.LogError("JellyfinMod could not exclude its placeholders from the Trakt plugin; no new placeholder is made until it can");
        failed = !ok;
        return ok;
    }
}

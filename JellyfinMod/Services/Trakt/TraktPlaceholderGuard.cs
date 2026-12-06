using Jellyfin.Data.Events;
using JellyfinMod.Services.Placeholders;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services.Trakt;

/// <summary>
/// Keeps the plugin's placeholders out of everything the stock Trakt plugin sends (prod safety review 2, finding 1; prod safety
/// fixes review, P1 4): its scheduled export, its library events and its played marks all ask <c>TraktApi.CanSync</c> first or
/// test the user's excluded locations when they send, and those locations are the one part of that test a placeholder can fail
/// without losing what the rest of Jellyfin needs of it. <see cref="PlaceholderItems.Scheme"/> is in that list for every Trakt user
/// in every settings object the plugin runs with, so no send can reach a placeholder.
/// </summary>
/// <remarks>
/// <para>The settings change in three ways, each covered where it happens: an administrator's save
/// (<c>POST /Plugins/{id}/Configuration</c>) has the scheme added to its body before Jellyfin reads it; a newly connected user
/// (the plugin's own <c>/Trakt</c> endpoints) gets it in place right after the request, before the user has a token to send
/// with; and the settings file read at startup gets it at startup (<c>Api/Filters/TraktExclusionFilter</c> and
/// <see cref="StartAsync"/>). It is checked again before either Trakt task runs and before every placeholder is made.</para>
/// <para>Fail closed: when the plugin is loaded and its settings cannot take the exclusion (another shape than v31 to v33), no
/// placeholder is made and the existing ones are removed (with their user data parked, as <i>Remove All Virtual Items</i> does),
/// so the plugin finds none to send. Left: removing them raises Jellyfin's item-removed event, which the Trakt plugin turns
/// into collection removals for a user who syncs collections; history is never touched by it.</para>
/// <para>What it loses: the stock plugin's import no longer marks missing episodes and movies watched; the real file is marked by
/// the import after it arrives.</para>
/// </remarks>
public sealed class TraktPlaceholderGuard(TraktStockPlugin trakt, ITaskManager tasks, ILibraryManager library,
    ReconciliationLibraryLock libraryLock, ILogger<TraktPlaceholderGuard> logger) : IHostedService
{
    private bool failed;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        Enforce();
        PlaceholderItems.MayCreate = Check;
        tasks.TaskExecuting += OnTaskExecuting;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        tasks.TaskExecuting -= OnTaskExecuting;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Puts the exclusion in place, or, when it cannot be, removes every placeholder; never call it holding a library lease. Returns
    /// whether the exclusion is in place.
    /// </summary>
    public bool Enforce()
    {
        if (Check()) return true;
        try
        {
            var removed = PlaceholderItems.RemoveEverywhereAsync(library, libraryLock, logger, CancellationToken.None).GetAwaiter().GetResult();
            if (removed > 0)
                logger.LogError("JellyfinMod removed its {Count} placeholders so the Trakt plugin, whose settings it cannot read, finds none to send", removed);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Never stops Jellyfin's start, a task or a request; no new placeholder is made meanwhile, and the next check tries again.
            logger.LogError(error, "JellyfinMod could not remove its placeholders while the Trakt plugin's settings cannot leave them out");
        }

        return false;
    }

    // Raised before the task's own code reads its settings, on the task's thread, so the task waits for this.
    private void OnTaskExecuting(object? sender, GenericEventArgs<IScheduledTaskWorker> eventArgs)
    {
        if (eventArgs.Argument.ScheduledTask?.Key is TraktStockPlugin.ExportTaskKey or TraktStockPlugin.SyncTaskKey) Enforce();
    }

    private bool Check()
    {
        var ok = trakt.ExcludePlaceholders();
        if (!ok && !failed)
            logger.LogError("JellyfinMod could not exclude its placeholders from the Trakt plugin; no placeholder is made until it can");
        failed = !ok;
        return ok;
    }
}

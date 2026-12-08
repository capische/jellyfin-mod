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
/// (the plugin's own <c>/Trakt</c> endpoints) gets it in memory right after the request, before the user has a token to send
/// with; and the settings file read at startup gets it at startup, the only time JellyfinMod saves that file
/// (<c>Api/Filters/TraktExclusionFilter</c> and <see cref="StartAsync"/>; Codex round 3 delta, #5). It is checked again, in memory,
/// before either Trakt task runs and before every placeholder is made.</para>
/// <para>Fail closed: when the plugin is loaded and its settings cannot take the exclusion (another shape than v31 to v33), no
/// placeholder is made and the existing ones are removed (with their user data parked, as <i>Remove All Virtual Items</i> does),
/// so the plugin finds none to send; what is left is counted, and while any is, its two tasks are cancelled before they start
/// (Codex round 3, P1 4). Left: removing them raises Jellyfin's item-removed event, which the Trakt plugin turns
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
        // The one point the exclusion is saved to the Trakt plugin's settings file: Jellyfin is starting, no task runs yet.
        Enforce(persist: true);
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
    /// Puts the exclusion in place, or, when it cannot be, removes every placeholder and counts what is left; never call it holding
    /// a library lease. Returns whether the Trakt plugin can find no placeholder to send: the exclusion is in place, or none is
    /// left (Codex round 3, P1 4: the removal of one can fail, and is then counted, not assumed).
    /// </summary>
    /// <param name="persist">Whether a changed exclusion is also saved to the Trakt plugin's settings file (Jellyfin's start only).</param>
    public bool Enforce(bool persist = false)
    {
        if (Check(persist)) return true;
        try
        {
            var removed = PlaceholderItems.RemoveEverywhereAsync(library, libraryLock, logger, CancellationToken.None).GetAwaiter().GetResult();
            var left = PlaceholderItems.CountEverywhere(library);
            if (removed > 0 && left == 0)
                logger.LogError("JellyfinMod removed its {Count} placeholders so the Trakt plugin, whose settings it cannot read, finds none to send", removed);
            if (left == 0) return true;
            logger.LogError("JellyfinMod could not remove {Count} of its placeholders while the Trakt plugin's settings cannot leave them out", left);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Never stops Jellyfin's start or a request; no new placeholder is made meanwhile, and the next check tries again.
            logger.LogError(error, "JellyfinMod could not remove its placeholders while the Trakt plugin's settings cannot leave them out");
        }

        return false;
    }

    // Raised on the task's thread after Jellyfin made the task's cancellation token and before the task's own code runs, so the task
    // waits for this. While a placeholder could reach it, the task is cancelled before it starts: it runs with a cancelled token.
    private void OnTaskExecuting(object? sender, GenericEventArgs<IScheduledTaskWorker> eventArgs)
    {
        if (eventArgs.Argument.ScheduledTask?.Key is not (TraktStockPlugin.ExportTaskKey or TraktStockPlugin.SyncTaskKey) || Enforce()) return;
        try
        {
            tasks.Cancel(eventArgs.Argument);
            logger.LogError("JellyfinMod cancelled the Trakt plugin's task {Task}: its settings cannot leave the placeholders out and not all of them could be removed",
                eventArgs.Argument.Name);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            logger.LogError(error, "JellyfinMod could not cancel the Trakt plugin's task {Task}", eventArgs.Argument.Name);
        }
    }

    private bool Check() => Check(false);

    private bool Check(bool persist)
    {
        var ok = trakt.ExcludePlaceholders(persist);
        if (!ok && !failed)
            logger.LogError("JellyfinMod could not exclude its placeholders from the Trakt plugin; no placeholder is made until it can");
        failed = !ok;
        return ok;
    }
}

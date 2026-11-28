using System.Diagnostics;
using JellyfinMod.Data;
using MediaBrowser.Controller.Library;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services;

/// <summary>
/// Loads every series' full TMDB season and episode list in the background after each catalog reconcile (a minute after start
/// and after every library scan), so a series page opens with its list, and the placeholder sync makes its missing episodes'
/// items with their stills before anyone opens it (the user, 2026-11-26: "Preload everything", replacing the first-open load of
/// p1-full-episode-list.md §2). A series whose list loads gets its placeholders at once, as on a first open, rather than at the
/// placeholder backfill's pace. Series still airing (an episode with no air date or one still to come) are refreshed again on each
/// pass. One series at a time, its TMDB requests one at a time, with a pause between series, through the same <see cref="SeriesMetadataRefresher"/> as the
/// first open; a library scan is waited out, and a busy library or a failed load waits for the next pass (Jellyfin's TMDb
/// connection reports a passing error as not found, so nothing is given up on).
/// </summary>
public sealed class EpisodeListPreloader(IServiceScopeFactory scopeFactory, ILibraryManager library, ILogger<EpisodeListPreloader> logger,
    Placeholders.PlaceholderSyncQueue? placeholders = null) : IHostedService
{
    /// <summary>The pause between two series, so the TMDB requests come a series at a time.</summary>
    public static readonly TimeSpan PauseBetweenSeries = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan ScanPoll = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim gate = new(1, 1);
    private CancellationTokenSource? stopping;
    private int again;

    /// <summary>Starts a pass in the background, or one more after the pass that runs now.</summary>
    public void Kick()
    {
        if (stopping is not { } source) return;
        Interlocked.Exchange(ref again, 1);
        _ = Task.Run(async () =>
        {
            if (!await gate.WaitAsync(0).ConfigureAwait(false)) return;
            try
            {
                while (Interlocked.Exchange(ref again, 0) == 1 && !source.IsCancellationRequested)
                    await PassAsync(source.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                logger.LogWarning("JellyfinMod could not preload the series' episode lists; the next catalog reconcile tries again: {Error}", error.Message);
            }
            finally
            {
                gate.Release();
            }

            // A kick that came after the loop's last check gets its pass.
            if (Volatile.Read(ref again) == 1 && !source.IsCancellationRequested) Kick();
        }, CancellationToken.None);
    }

    private async Task PassAsync(CancellationToken cancellationToken)
    {
        await WaitForScanAsync(cancellationToken).ConfigureAwait(false);
        var now = DateTime.UtcNow;
        List<(Guid Id, Guid? LibraryId, bool Listed)> due;
        using (var scope = scopeFactory.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<ModDbContext>();
            var access = scope.ServiceProvider.GetRequiredService<LibraryAccess>();
            var series = await database.Entries.AsNoTracking().Where(entry => entry.MediaType == "series" && entry.TargetLibraryId != null)
                .Select(entry => new
                {
                    entry.Id, entry.TargetLibraryId, entry.MetadataJson,
                    Listed = database.Episodes.Any(episode => episode.EntryId == entry.Id && episode.TmdbId > 0) ||
                        database.History.Any(record => record.EntryId == entry.Id && record.EventType == SeriesMetadataRefresher.EpisodeListEvent),
                    Airing = database.Episodes.Any(episode => episode.EntryId == entry.Id && episode.TmdbId > 0 && episode.SeasonNumber > 0 &&
                        (episode.AirDate == null || episode.AirDate > now))
                }).ToListAsync(cancellationToken).ConfigureAwait(false);
            // The ones never loaded first, then the ones still airing; the same test as the first open's (EpisodeListCurrentAsync).
            due = series.Where(row => access.IsLiveLibrary(row.TargetLibraryId))
                .Select(row => (row.Id, row.TargetLibraryId, Listed: row.Listed && SeriesMetadataRefresher.HasCurrentListMetadata(row.MetadataJson),
                    row.Airing))
                .Where(row => !row.Listed || row.Airing).OrderBy(row => row.Listed).Select(row => (row.Id, row.TargetLibraryId, row.Listed)).ToList();
        }

        if (due.Count == 0) return;
        var clock = Stopwatch.StartNew();
        int loaded = 0, refreshed = 0, busy = 0, failed = 0;
        logger.LogInformation("JellyfinMod preloads the episode lists of {Unloaded} series and refreshes {Airing} airing one(s)",
            due.Count(row => !row.Listed), due.Count(row => row.Listed));
        for (var index = 0; index < due.Count; index++)
        {
            if (index > 0) await Task.Delay(PauseBetweenSeries, cancellationToken).ConfigureAwait(false);
            await WaitForScanAsync(cancellationToken).ConfigureAwait(false);
            var (id, libraryId, listed) = due[index];
            try
            {
                using var scope = scopeFactory.CreateScope();
                if (scope.ServiceProvider.GetService<SeriesMetadataRefresher>() is not { } refresher) return;
                // One TMDB request at a time (the user, 2026-11-26): four seasons at once made 29 requests in one second. No cutoff
                // for the whole series: a long one (35 seasons at 2 s each) never finished inside a minute and started over on every
                // pass (review P2, 2026-11-28); each request keeps its own timeout, and stopping the host still cancels.
                switch (await refresher.RefreshAsync(id, cancellationToken, requestsAtOnce: 1).ConfigureAwait(false))
                {
                    case SeriesRefreshOutcome.Refreshed when listed: refreshed++; placeholders?.Enqueue(libraryId, id); break;
                    case SeriesRefreshOutcome.Refreshed: loaded++; placeholders?.Enqueue(libraryId, id); break;
                    case SeriesRefreshOutcome.LibraryBusy: busy++; break;
                }
            }
            catch (TmdbException error) when (error.Code == "not_configured")
            {
                // No TMDB connection at all: nothing else would load either.
                logger.LogInformation("JellyfinMod stopped preloading episode lists: {Error}", error.Message);
                return;
            }
            // One series that fails, for any reason, is skipped: an unlisted exception used to end the whole pass on every pass
            // (review P3-5). Only stopping the pass and running out of memory end it.
            catch (Exception error) when (error is not OutOfMemoryException && !(error is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                failed++;
                logger.LogInformation("JellyfinMod could not preload the episode list of series {Entry}; the next pass tries again: {Error}", id,
                    error.Message);
            }
        }

        logger.LogInformation("JellyfinMod preloaded the episode lists of {Loaded} series and refreshed {Refreshed} airing one(s) in {Seconds} s; {Busy} waited for a busy library, {Failed} failed",
            loaded, refreshed, (int)clock.Elapsed.TotalSeconds, busy, failed);
    }

    private async Task WaitForScanAsync(CancellationToken cancellationToken)
    {
        while (ScanRunning()) await Task.Delay(ScanPoll, cancellationToken).ConfigureAwait(false);
    }

    private bool ScanRunning()
    {
        try
        {
            return library.IsScanRunning;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            logger.LogDebug(error, "JellyfinMod could not read whether a library scan runs");
            return false;
        }
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        stopping = new CancellationTokenSource();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        var source = Interlocked.Exchange(ref stopping, null);
        source?.Cancel();
        source?.Dispose();
        return Task.CompletedTask;
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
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
/// pass, and every other series TMDB has not marked ended or canceled at most once a day (nr.t1), so a show between seasons gets its
/// next season when TMDB lists it (review P2, 2026-11-28: such a show never refreshed again). The day is the
/// <see cref="AutomationTargetState.MetadataRefreshedAt"/> mark automation's daily refresh writes (P6.M4), so neither repeats the
/// other. A pass runs after each catalog reconcile and at least every few hours. One series at a time, its TMDB requests one at a time, with a pause between series, through the same <see cref="SeriesMetadataRefresher"/> as the
/// first open; a library scan is waited out, and a busy library or a failed load waits for the next pass (Jellyfin's TMDb
/// connection reports a passing error as not found, so nothing is given up on). A series between seasons whose refresh fails waits a
/// day before the next try, remembered in memory and never as a refresh mark; one still airing or never loaded tries on every pass.
/// </summary>
public sealed class EpisodeListPreloader(IServiceScopeFactory scopeFactory, ILibraryManager library, ILogger<EpisodeListPreloader> logger,
    Placeholders.PlaceholderSyncQueue? placeholders = null) : IHostedService
{
    /// <summary>The pause between two series, so the TMDB requests come a series at a time.</summary>
    public static readonly TimeSpan PauseBetweenSeries = TimeSpan.FromSeconds(2);

    /// <summary>How long a series that has not ended waits between two refreshes when nothing of it is still to air (nr.t1).</summary>
    public static readonly TimeSpan ReturningRefreshInterval = TimeSpan.FromDays(1);

    /// <summary>A pass at least this often, so the daily refresh does not wait for a library scan.</summary>
    private static readonly TimeSpan PassInterval = TimeSpan.FromHours(6);

    private static readonly TimeSpan ScanPoll = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim gate = new(1, 1);

    /// <summary>
    /// When a series between seasons last failed to refresh, kept in memory only, so it waits a day like a refreshed one rather than
    /// asking TMDB again on every pass (review P3-9), without writing the refresh mark a failure has not earned (review P3, 2026-11-28).
    /// </summary>
    private readonly ConcurrentDictionary<Guid, DateTime> failedAt = new();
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
        List<(Guid Id, Guid? LibraryId, bool Listed, bool Returning)> due;
        int airing, returning;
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
                        (episode.AirDate == null || episode.AirDate > now)),
                    RefreshedAt = database.AutomationTargets.Where(row => row.TargetId == entry.Id).Select(row => row.MetadataRefreshedAt)
                        .FirstOrDefault()
                }).ToListAsync(cancellationToken).ConfigureAwait(false);
            // The ones never loaded first, then the ones still airing (the same test as the first open's, EpisodeListCurrentAsync),
            // then the ones that have not ended, refreshed a day ago or more.
            var rows = series.Where(row => access.IsLiveLibrary(row.TargetLibraryId))
                .Select(row => (row.Id, row.TargetLibraryId, Listed: row.Listed && SeriesMetadataRefresher.HasCurrentListMetadata(row.MetadataJson),
                    row.Airing, Returning: !row.Airing && !Ended(row.MetadataJson) &&
                        (row.RefreshedAt is not { } last || now - last >= ReturningRefreshInterval) &&
                        !(failedAt.TryGetValue(row.Id, out var failed) && now - failed < ReturningRefreshInterval)))
                .Where(row => !row.Listed || row.Airing || row.Returning)
                .OrderBy(row => row.Listed ? row.Airing ? 1 : 2 : 0).ToList();
            airing = rows.Count(row => row.Listed && row.Airing);
            returning = rows.Count(row => row.Listed && !row.Airing);
            due = rows.Select(row => (row.Id, row.TargetLibraryId, row.Listed, Returning: row.Listed && !row.Airing)).ToList();
        }

        if (due.Count == 0) return;
        var clock = Stopwatch.StartNew();
        int loaded = 0, refreshed = 0, busy = 0, failed = 0;
        logger.LogInformation("JellyfinMod preloads the episode lists of {Unloaded} series, refreshes {Airing} airing one(s) and {Returning} that have not ended",
            due.Count(row => !row.Listed), airing, returning);
        for (var index = 0; index < due.Count; index++)
        {
            if (index > 0) await Task.Delay(PauseBetweenSeries, cancellationToken).ConfigureAwait(false);
            await WaitForScanAsync(cancellationToken).ConfigureAwait(false);
            var (id, libraryId, listed, between) = due[index];
            try
            {
                using var scope = scopeFactory.CreateScope();
                if (scope.ServiceProvider.GetService<SeriesMetadataRefresher>() is not { } refresher) return;
                // One TMDB request at a time (the user, 2026-11-26): four seasons at once made 29 requests in one second. No cutoff
                // for the whole series: a long one (35 seasons at 2 s each) never finished inside a minute and started over on every
                // pass (review P2, 2026-11-28); each request keeps its own timeout, and stopping the host still cancels.
                var outcome = await refresher.RefreshAsync(id, cancellationToken, requestsAtOnce: 1).ConfigureAwait(false);
                switch (outcome)
                {
                    case SeriesRefreshOutcome.Refreshed when listed: refreshed++; placeholders?.Enqueue(libraryId, id); break;
                    case SeriesRefreshOutcome.Refreshed: loaded++; placeholders?.Enqueue(libraryId, id); break;
                    case SeriesRefreshOutcome.LibraryBusy: busy++; break;
                }

                // Only a refresh that happened starts the day: a busy library or a failure tries again on the next pass.
                if (outcome == SeriesRefreshOutcome.Refreshed)
                {
                    failedAt.TryRemove(id, out _);
                    await MarkRefreshedAsync(scope.ServiceProvider.GetRequiredService<ModDbContext>(), id, cancellationToken).ConfigureAwait(false);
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
                logger.LogInformation("JellyfinMod could not preload the episode list of series {Entry}; {When}: {Error}", id,
                    between ? "it is tried again in a day" : "the next pass tries again", error.Message);
                // A series between seasons that fails (a TMDB id that went away, an answer that cannot be read) waits a day, rather
                // than asking TMDB again on every pass (review P3-9). One still airing or never loaded keeps trying each pass.
                if (between) failedAt[id] = DateTime.UtcNow;
            }
        }

        logger.LogInformation("JellyfinMod preloaded the episode lists of {Loaded} series and refreshed {Refreshed} airing or continuing one(s) in {Seconds} s; {Busy} waited for a busy library, {Failed} failed",
            loaded, refreshed, (int)clock.Elapsed.TotalSeconds, busy, failed);
    }

    /// <summary>Whether a series' stored metadata says TMDB marked it ended or canceled; unreadable or older metadata does not.</summary>
    private static bool Ended(string? metadataJson)
    {
        if (metadataJson is null) return false;
        try
        {
            using var json = JsonDocument.Parse(metadataJson);
            return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("status", out var status) &&
                status.ValueKind == JsonValueKind.String && TmdbMetadata.IsEndedStatus(status.GetString());
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Records when a series was refreshed in its automation bookkeeping row (made as P6.M4 makes one: never due for a search,
    /// since a series' searches are its episodes' rows), the mark automation's daily refresh reads too.
    /// </summary>
    private static async Task MarkRefreshedAsync(ModDbContext database, Guid seriesId, CancellationToken cancellationToken)
    {
        database.ChangeTracker.Clear();
        var row = await database.AutomationTargets.SingleOrDefaultAsync(value => value.TargetId == seriesId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            row = new AutomationTargetState { TargetId = seriesId, EntryId = seriesId, NextSearchAt = DateTime.MaxValue };
            database.AutomationTargets.Add(row);
        }

        row.MetadataRefreshedAt = DateTime.UtcNow;
        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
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
        var source = new CancellationTokenSource();
        stopping = source;
        // A pass every few hours as well as after each reconcile, so a server whose library is never scanned still refreshes its
        // continuing series once a day (nr.t1).
        _ = Task.Run(async () =>
        {
            try
            {
                while (!source.IsCancellationRequested)
                {
                    await Task.Delay(PassInterval, source.Token).ConfigureAwait(false);
                    Kick();
                }
            }
            catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException)
            {
            }
        }, CancellationToken.None);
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

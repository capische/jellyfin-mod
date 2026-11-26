using System.Text.Json;
using JellyfinMod.Data;
using Microsoft.EntityFrameworkCore;

namespace JellyfinMod.Services;

/// <summary>What a metadata-only series refresh did.</summary>
public enum SeriesRefreshOutcome
{
    /// <summary>The episode list and metadata were refreshed.</summary>
    Refreshed,

    /// <summary>The entry no longer exists.</summary>
    NotFound,

    /// <summary>The library stayed locked by reconciliation for the whole write budget.</summary>
    LibraryBusy
}

/// <summary>
/// The metadata-only series Refresh (P3.T10), shared by the administrator's Refresh action and the automation's daily
/// refresh of airing series (P6.M4). It changes metadata only: availability, bindings and retention belong to
/// reconciliation and retention, so it serializes with both and never sets them.
/// </summary>
public sealed class SeriesMetadataRefresher(
    ModDbContext database,
    TmdbClient tmdb,
    ReconciliationLibraryLock libraryLock,
    RetentionExecutionGate retentionGate,
    JellyfinItemReconciliationRunner? reconciliation = null,
    LibraryWriteBudget? writeBudget = null,
    LibraryAccess? access = null)
{
    /// <summary>
    /// The History event of a series' first TMDB season and episode list (P1.FU). A series added through TMDB has its list
    /// from the start; one discovered in the library gets it from its first Refresh, and this event marks that it has.
    /// </summary>
    public const string EpisodeListEvent = "episodes_listed";

    /// <summary>
    /// Whether a series' stored metadata has its episode ratings and season overviews (P1.FU14) and its regular cast, with
    /// every episode's guest stars and crew beside it (P1.FU15): metadata stored before then has no <c>episodeRatings</c> or
    /// no <c>cast</c> at all, while a series TMDB rates no episode of, or names no cast for, has an empty set.
    /// </summary>
    public static bool HasCurrentListMetadata(string? metadataJson)
    {
        if (metadataJson is null) return false;
        try
        {
            using var json = JsonDocument.Parse(metadataJson);
            return json.RootElement.ValueKind == JsonValueKind.Object &&
                json.RootElement.TryGetProperty("episodeRatings", out var ratings) && ratings.ValueKind == JsonValueKind.Object &&
                json.RootElement.TryGetProperty("cast", out var cast) && cast.ValueKind == JsonValueKind.Array;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether a position-identity episode and the TMDB episode listed at its position are evidently the same episode:
    /// the same title ignoring case, punctuation and spacing, or the same air date within a day where no other listed
    /// episode airs that close (RET-R2, RET3-R5).
    /// </summary>
    private static bool SameEpisode(Episode positional, Episode remote, IReadOnlyCollection<DateTime?> listedAirDates) =>
        EpisodeIdentityEvidence.Agrees(positional.Title, positional.AirDate, remote.Title, remote.AirDate, listedAirDates);

    /// <summary>Whether grabs, imports or upgrades still name this episode, which therefore must not be folded away.</summary>
    private async Task<bool> HasAcquisitionWorkAsync(Guid episodeId, CancellationToken cancellationToken) =>
        await database.GrabOperations.AnyAsync(grab => grab.EpisodeId == episodeId && grab.ActiveTarget != null, cancellationToken) ||
        await database.ImportOperations.AnyAsync(operation => operation.EpisodeId == episodeId &&
            ImportStates.Open.Contains(operation.State), cancellationToken) ||
        await database.UpgradeOperations.AnyAsync(upgrade => upgrade.EpisodeId == episodeId && upgrade.OpenTargetKey != null,
            cancellationToken);

    /// <summary>
    /// Refreshes one series entry. TMDB failures surface as <see cref="TmdbException"/>. <paramref name="requestsAtOnce"/> is how
    /// many of its season requests run together (the background preload asks one at a time).
    /// </summary>
    public async Task<SeriesRefreshOutcome> RefreshAsync(Guid id, CancellationToken cancellationToken, int requestsAtOnce = 4)
    {
        var visible = await database.Entries.AsNoTracking().SingleOrDefaultAsync(e => e.Id == id, cancellationToken).ConfigureAwait(false);
        if (visible is null || visible.MediaType != "series" || visible.TargetLibraryId is not { } libraryId)
            return SeriesRefreshOutcome.NotFound;
        var libraryWait = (writeBudget ?? LibraryWriteBudget.Default).Wait;
        // Both remote snapshots are fully validated before any lock is taken or entity changed.
        var metadata = await tmdb.GetDetailsAsync(visible.MediaType, visible.TmdbId, cancellationToken);
        var snapshot = await tmdb.GetEpisodesAsync(metadata, cancellationToken, requestsAtOnce);

        // Refresh changes metadata only. Availability, bindings and retention state belong to
        // reconciliation and retention, so it serializes with both and never sets them (P3.T10).
        Guid? nativeSeriesId;
        await using (await retentionGate.AcquireAsync(cancellationToken))
        await using (var libraryLease = await libraryLock.TryAcquireAsync(libraryId, libraryWait, cancellationToken))
        {
            if (libraryLease is null) return SeriesRefreshOutcome.LibraryBusy;
            database.ChangeTracker.Clear();
            var entry = await database.Entries.SingleOrDefaultAsync(e => e.Id == id, cancellationToken);
            if (entry is null) return SeriesRefreshOutcome.NotFound;
            await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
            var existing = await database.Episodes.Where(episode => episode.EntryId == entry.Id).ToListAsync(cancellationToken);
            // A series discovered in the library has only the rows of its files until its TMDB list first loads (P1.FU).
            var firstList = !existing.Any(episode => !episode.IsPositionIdentity) &&
                !await database.History.AnyAsync(record => record.EntryId == entry.Id &&
                    record.EventType == EpisodeListEvent, cancellationToken);
            var byTmdbId = existing.Where(episode => !episode.IsPositionIdentity).ToDictionary(episode => episode.TmdbId);
            // TMDB is identity; a bound episode keeps Jellyfin's display numbering, so Refresh and
            // reconciliation stop overwriting each other (P2.R9). Unmatched episodes keep theirs too.
            var originalPositions = existing.ToDictionary(episode => episode.Id,
                episode => (episode.SeasonNumber, episode.EpisodeNumber));
            // An episode tracked by its position (P10.E1) takes the TMDB episode listed at that position, keeping its
            // identity, bindings, Keep and retention evidence, so the same file is never tracked twice.
            var byPosition = existing.Where(episode => episode.IsPositionIdentity)
                .ToDictionary(episode => originalPositions[episode.Id]);
            var listedAirDates = snapshot.Select(remote => remote.AirDate).ToArray();
            // The numbers the title's own bound files cover, Jellyfin 12's hidden versions and every number of a
            // multi-episode file included (RET3-R5): a row there without a file of its own is not searched for.
            var covered = access is null
                ? new Dictionary<(int Season, int Episode), HashSet<int>>()
                : await access.CoveredByBindingsAsync(database, entry.Id, cancellationToken);
            if (snapshot.Any(remote => byTmdbId.TryGetValue(remote.TmdbId, out var local) &&
                (local.SeasonNumber != remote.SeasonNumber || local.EpisodeNumber != remote.EpisodeNumber)))
            {
                // Free the unique display positions before applying swaps. Negative seasons
                // cannot come from TMDB, and the transaction hides these temporary positions.
                for (var index = 0; index < existing.Count; index++)
                {
                    existing[index].SeasonNumber = -1;
                    existing[index].EpisodeNumber = index + 1;
                }
                await database.SaveChangesAsync(cancellationToken);
            }

            foreach (var remote in snapshot)
            {
                if (byTmdbId.Remove(remote.TmdbId, out var local))
                {
                    // A file-less TMDB row never moves onto a position a position-identity row holds (PHASE10, whole-review
                    // chunk 2c, P2 5). With evidence that they are the same episode, the row with the file takes the TMDB
                    // identity and the file-less row's settings, unless that row still has acquisition work of its own;
                    // otherwise the TMDB row keeps its numbers.
                    var destination = (remote.SeasonNumber, remote.EpisodeNumber);
                    if (!local.JellyfinItemId.HasValue && destination != originalPositions[local.Id] &&
                        byPosition.TryGetValue(destination, out var occupant))
                    {
                        if (SameEpisode(occupant, remote, listedAirDates) &&
                            !await HasAcquisitionWorkAsync(local.Id, cancellationToken))
                        {
                            byPosition.Remove(destination);
                            // Its settings and retention protections carry over before its evaluation goes with the row
                            // (Codex round 2 P1): the grace of an un-Keep can never be lost to a fold.
                            await RetentionProtectionTransfer.CarryEpisodeAsync(database, entry, occupant, local,
                                DateTime.UtcNow, cancellationToken);
                            // Its finished grabs, imports and other records name the surviving row from now on.
                            await DuplicateRecordTransfer.MoveEpisodeAsync(database, local.Id, occupant.Id, cancellationToken);
                            database.Episodes.Remove(local);
                            // Its automation schedule goes with it; the surviving row is scheduled on its own.
                            database.AutomationTargets.RemoveRange(await database.AutomationTargets
                                .Where(row => row.TargetId == local.Id).ToListAsync(cancellationToken));
                            // The TMDB id is released before the position row takes it (one row per identity).
                            await database.SaveChangesAsync(cancellationToken);
                            occupant.TmdbId = remote.TmdbId;
                            (occupant.SeasonNumber, occupant.EpisodeNumber) = originalPositions[occupant.Id];
                            occupant.Title = remote.Title;
                            occupant.Overview = remote.Overview;
                            occupant.StillPath = remote.StillPath;
                            occupant.AirDate = remote.AirDate;
                            occupant.RuntimeMinutes = remote.RuntimeMinutes;
                            occupant.CreditsJson = remote.CreditsJson;
                            database.History.Add(new HistoryRecord
                            {
                                EntryId = entry.Id,
                                EventType = "episode_adopted",
                                Summary = $"S{occupant.SeasonNumber:00}E{occupant.EpisodeNumber:00} matched TMDB episode {remote.TmdbId}",
                                Data = JsonSerializer.Serialize(new { episodeId = occupant.Id, tmdbId = remote.TmdbId,
                                    occupant.SeasonNumber, occupant.EpisodeNumber, mergedEpisodeId = local.Id })
                            });
                            continue;
                        }

                        destination = originalPositions[local.Id];
                    }

                    (local.SeasonNumber, local.EpisodeNumber) = local.JellyfinItemId.HasValue
                        ? originalPositions[local.Id]
                        : destination;
                    local.Title = remote.Title;
                    local.Overview = remote.Overview;
                    local.StillPath = remote.StillPath;
                    local.AirDate = remote.AirDate;
                    local.RuntimeMinutes = remote.RuntimeMinutes;
                    local.CreditsJson = remote.CreditsJson;
                }
                else if (byPosition.TryGetValue((remote.SeasonNumber, remote.EpisodeNumber), out var positional))
                {
                    // A position row came from a library file whose numbering may not be TMDB's (RET-R2). It takes the
                    // TMDB episode listed at its position only with evidence that they are the same episode: the same
                    // air date, or the same title. Otherwise it stays as it is and no second row takes its position.
                    if (!SameEpisode(positional, remote, listedAirDates)) continue;
                    byPosition.Remove((remote.SeasonNumber, remote.EpisodeNumber));
                    positional.TmdbId = remote.TmdbId;
                    (positional.SeasonNumber, positional.EpisodeNumber) = originalPositions[positional.Id];
                    positional.Title = remote.Title;
                    positional.Overview = remote.Overview;
                    positional.StillPath = remote.StillPath;
                    positional.AirDate = remote.AirDate;
                    positional.RuntimeMinutes = remote.RuntimeMinutes;
                    positional.CreditsJson = remote.CreditsJson;
                    database.History.Add(new HistoryRecord
                    {
                        EntryId = entry.Id,
                        EventType = "episode_adopted",
                        Summary = $"S{positional.SeasonNumber:00}E{positional.EpisodeNumber:00} matched TMDB episode {remote.TmdbId}",
                        Data = JsonSerializer.Serialize(new { episodeId = positional.Id, tmdbId = remote.TmdbId,
                            positional.SeasonNumber, positional.EpisodeNumber })
                    });
                }
                else
                {
                    remote.EntryId = entry.Id;
                    // A new episode is monitored only when its series is (P1.FU): a series discovered in the library is
                    // not monitored, so its full TMDB list is never searched for by itself (PHASE10 S11).
                    if (!entry.Monitored ||
                        LibraryAccess.CoveredUnverified(covered, remote.SeasonNumber, remote.EpisodeNumber, remote.TmdbId))
                        remote.Monitored = false;
                    database.Episodes.Add(remote);
                }
            }

            // TMDB's series and season endpoints can briefly disagree for airing shows.
            // Preserve unmatched local episodes so a partial snapshot is never interpreted as deletion.
            foreach (var unmatched in byTmdbId.Values.Concat(byPosition.Values))
                (unmatched.SeasonNumber, unmatched.EpisodeNumber) = originalPositions[unmatched.Id];

            // A monitored row with no file of its own at a number a bound file already covers would be searched for, and
            // grabbed, again (RET3-R5): it stops being monitored, and History says so.
            var boundEpisodeIds = (await database.EpisodeBindings.AsNoTracking()
                .Where(binding => database.Episodes.Any(episode => episode.Id == binding.EpisodeId && episode.EntryId == entry.Id))
                .Select(binding => binding.EpisodeId).ToListAsync(cancellationToken)).ToHashSet();
            foreach (var row in existing.Where(row => row.Monitored && !boundEpisodeIds.Contains(row.Id) &&
                         LibraryAccess.CoveredUnverified(covered, row.SeasonNumber, row.EpisodeNumber, row.TmdbId)))
            {
                row.Monitored = false;
                database.History.Add(new HistoryRecord
                {
                    EntryId = entry.Id,
                    EventType = "episode_unmonitored",
                    Summary = $"Stopped monitoring S{row.SeasonNumber:00}E{row.EpisodeNumber:00}: a library file already covers it",
                    Data = JsonSerializer.Serialize(new { episodeId = row.Id, row.SeasonNumber, row.EpisodeNumber, reason = "covered" })
                });
            }
            if (firstList)
            {
                var seasons = snapshot.Select(remote => remote.SeasonNumber).Distinct().Count();
                database.History.Add(new HistoryRecord
                {
                    EntryId = entry.Id,
                    EventType = EpisodeListEvent,
                    Summary = $"Loaded {seasons} season{(seasons == 1 ? "" : "s")} and {snapshot.Count} episode" +
                        $"{(snapshot.Count == 1 ? "" : "s")} from TMDB",
                    Data = JsonSerializer.Serialize(new { seasons, episodes = snapshot.Count })
                });
            }

            entry.Title = metadata.Title;
            entry.Year = metadata.PremiereDate?.Year;
            entry.ImdbId = metadata.ImdbId;
            entry.Overview = metadata.Overview;
            entry.PosterPath = metadata.PosterPath;
            entry.MetadataJson = JsonSerializer.Serialize(metadata.WithEpisodeRatings(snapshot));
            await database.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            nativeSeriesId = entry.JellyfinItemId;
        }

        // New episodes bind through the one Phase 2 matcher, never a second one here.
        if (nativeSeriesId is { } seriesId && reconciliation is not null)
            await reconciliation.ReconcileAsync(seriesId, cancellationToken);
        return SeriesRefreshOutcome.Refreshed;
    }
}

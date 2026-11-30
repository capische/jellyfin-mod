using System.Collections.Concurrent;
using System.Text.Json;
using JellyfinMod.Data;
using MediaBrowser.Controller.Library;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace JellyfinMod.Services;

/// <summary>Reconciles verified native observations into the durable catalog.</summary>
public sealed class ReconciliationService(
    ModDbContext database,
    ReconciliationLibraryLock libraryLock,
    MediaStorageIdentity? mediaStorage = null,
    TimeProvider? clock = null,
    ILibraryManager? library = null,
    UnixFileInspector? files = null,
    Ratings.RatingsAutoFetch? ratingsFetch = null)
{
    private readonly MediaStorageIdentity _mediaStorage = mediaStorage ?? new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly UnixFileInspector _files = files ?? new();

    /// <summary>How long rehoming waits for an orphan's previous library while it holds the destination's lease.</summary>
    public static readonly TimeSpan OrphanLibraryWait = TimeSpan.FromSeconds(10);

    /// <summary>The file's fingerprint now, or null when it cannot be read (RET3-R3).</summary>
    private string? Fingerprint(string? path) =>
        !string.IsNullOrEmpty(path) && _files.TryInspect(path, out var observed) ? observed.FileFingerprint : null;

    /// <summary>
    /// Whether a bound file was replaced in place since reconciliation last saw it: same path, a different fingerprint
    /// (RET3-R3). Jellyfin 12 derives the item id from the path, so the replacement keeps the binding and its old play
    /// state; only the file itself tells them apart. A binding recorded before fingerprints existed is not a replacement.
    /// </summary>
    private static bool ReplacedInPlace(string? boundPath, string? boundFingerprint, string? observedPath, string? observed) =>
        string.Equals(boundPath, observedPath, StringComparison.Ordinal) && boundFingerprint is not null && observed is not null &&
        !string.Equals(boundFingerprint, observed, StringComparison.Ordinal);
    /// <summary>Reconciles one library-scoped native title observation.</summary>
    public async Task<ReconciliationResult> ReconcileAsync(NativeTitleSnapshot snapshot, CancellationToken cancellationToken)
    {
        await using var lease = await libraryLock.AcquireAsync(snapshot.TargetLibraryId, cancellationToken).ConfigureAwait(false);
        using var operation = SqliteWriteDiagnostics.Operation("reconciliation");
        return await ReconcileAsync(snapshot, true, cancellationToken).ConfigureAwait(false);
    }

    internal Task<ReconciliationResult> ReconcileUnderLeaseAsync(NativeTitleSnapshot snapshot,
        CancellationToken cancellationToken) => ReconcileAsync(snapshot, true, cancellationToken);

    /// <summary>
    /// Refreshes recorded storage identities in one library whose mount only changed device number or
    /// source (P2.R6), so a reboot does not block absence confirmation and retention indefinitely. The
    /// caller holds the library lease.
    /// </summary>
    internal async Task<int> RebaselineStorageUnderLeaseAsync(
        Guid libraryId,
        IReadOnlyList<string> libraryLocations,
        CancellationToken cancellationToken)
    {
        if (!LibraryStorageProbe.IsAvailable(libraryLocations, out _)) return 0;
        var mounts = _mediaStorage.ReadMountTable();
        var changed = 0;
        foreach (var binding in await database.EntryBindings.Where(binding => binding.TargetLibraryId == libraryId)
                     .ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!MediaStorageIdentity.IsWithin(binding.MediaPath, libraryLocations)) continue;
            if (_mediaStorage.Rebaseline(binding.MediaPath, binding.StorageIdentity, mounts) is not { } current) continue;
            binding.StorageIdentity = current;
            changed++;
        }

        foreach (var binding in await database.EpisodeBindings.Where(binding => binding.TargetLibraryId == libraryId)
                     .ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!MediaStorageIdentity.IsWithin(binding.MediaPath, libraryLocations)) continue;
            if (_mediaStorage.Rebaseline(binding.MediaPath, binding.StorageIdentity, mounts) is not { } current) continue;
            binding.StorageIdentity = current;
            changed++;
        }

        if (changed > 0) await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return changed;
    }

    /// <summary>Re-baselines every available library, taking each library lease in turn.</summary>
    internal async Task<int> RebaselineStorageAsync(
        IEnumerable<NativeLibraryStorage> libraries,
        CancellationToken cancellationToken)
    {
        var changed = 0;
        foreach (var storage in libraries)
        {
            await using var lease = await libraryLock.AcquireAsync(storage.LibraryId, cancellationToken).ConfigureAwait(false);
            changed += await RebaselineStorageUnderLeaseAsync(storage.LibraryId, storage.Locations, cancellationToken)
                .ConfigureAwait(false);
        }

        return changed;
    }

    /// <summary>
    /// Clears bindings absent from a complete observation while the caller holds the library lease. Titles
    /// that could not be observed, matched or verified are excluded one at a time (P2.R6); they keep their
    /// bindings and state and the rest of the library is still confirmed.
    /// </summary>
    internal async Task<AbsenceConfirmationResult> ConfirmAbsenceUnderLeaseAsync(
        ConfirmedLibrarySnapshot observation,
        CancellationToken cancellationToken)
    {
        using var operation = SqliteWriteDiagnostics.Operation("absence confirmation");
        await RebaselineStorageUnderLeaseAsync(observation.LibraryId, observation.LibraryLocations, cancellationToken)
            .ConfigureAwait(false);
        var entries = await database.Entries.Where(entry => entry.TargetLibraryId == observation.LibraryId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var entryIds = entries.Select(entry => entry.Id).ToHashSet();
        var bindings = await database.EntryBindings.Where(binding => entryIds.Contains(binding.EntryId))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var episodes = await database.Episodes.Where(episode => entryIds.Contains(episode.EntryId))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var episodeIds = episodes.Select(episode => episode.Id).ToHashSet();
        var episodeBindings = await database.EpisodeBindings.Where(binding => episodeIds.Contains(binding.EpisodeId))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var episodeOwners = episodes.ToDictionary(episode => episode.Id, episode => episode.EntryId);

        var excluded = entries.Where(entry => observation.ProtectedEntryIds.Contains(entry.Id) ||
                observation.ProtectedTmdbIds.Contains(entry.TmdbId) ||
                entry.JellyfinItemId is { } nativeId && observation.ProtectedNativeIds.Contains(nativeId))
            .Select(entry => entry.Id).ToHashSet();
        excluded.UnionWith(bindings.Where(binding => observation.ProtectedNativeIds.Contains(binding.JellyfinItemId))
            .Select(binding => binding.EntryId));
        excluded.UnionWith(episodeBindings.Where(binding => observation.ProtectedNativeIds.Contains(binding.SeriesItemId) ||
                observation.ProtectedNativeIds.Contains(binding.JellyfinItemId))
            .Select(binding => episodeOwners[binding.EpisodeId]));

        // A binding outside every current location of the library is dropped with the absent ones even when its file is still
        // there: the library no longer reads that folder (OutsideLibrary).
        var unverified = new List<ExcludedTitle>();
        foreach (var binding in bindings.Where(binding => !excluded.Contains(binding.EntryId) &&
                     !observation.TitleIds.Contains(binding.JellyfinItemId)))
        {
            if (OutsideLibrary(binding.MediaPath, observation.LibraryLocations)) continue;
            if (excluded.Contains(binding.EntryId) ||
                IsProvenAbsent(binding.MediaPath, binding.StorageIdentity, observation.LibraryLocations, out var detail))
                continue;
            excluded.Add(binding.EntryId);
            unverified.Add(new(binding.EntryId, entries.Single(entry => entry.Id == binding.EntryId).Title, detail));
        }

        foreach (var binding in episodeBindings.Where(binding => !observation.EpisodeIds.Contains(binding.JellyfinItemId)))
        {
            var ownerId = episodeOwners[binding.EpisodeId];
            if (OutsideLibrary(binding.MediaPath, observation.LibraryLocations)) continue;
            if (excluded.Contains(ownerId) ||
                IsProvenAbsent(binding.MediaPath, binding.StorageIdentity, observation.LibraryLocations, out var detail))
                continue;
            excluded.Add(ownerId);
            unverified.Add(new(ownerId, entries.Single(entry => entry.Id == ownerId).Title, detail));
        }

        entries = entries.Where(entry => !excluded.Contains(entry.Id)).ToList();
        bindings = bindings.Where(binding => !excluded.Contains(binding.EntryId)).ToList();
        episodes = episodes.Where(episode => !excluded.Contains(episode.EntryId)).ToList();
        episodeBindings = episodeBindings.Where(binding => !excluded.Contains(episodeOwners[binding.EpisodeId])).ToList();
        var absentBindings = bindings.Where(binding =>
            !observation.TitleIds.Contains(binding.JellyfinItemId)).ToArray();
        var absentEpisodeBindings = episodeBindings.Where(binding =>
            !observation.EpisodeIds.Contains(binding.JellyfinItemId)).ToArray();

        database.EntryBindings.RemoveRange(absentBindings);
        database.EpisodeBindings.RemoveRange(absentEpisodeBindings);

        // A movie or episode that lost its last representation must not keep a schedule or completion
        // evidence that a later re-acquired file would inherit.
        var now = _clock.GetUtcNow().UtcDateTime;
        foreach (var entryId in absentBindings.Select(binding => binding.EntryId).Distinct())
        {
            var entry = entries.Single(candidate => candidate.Id == entryId);
            if (entry.MediaType == "movie" && bindings.All(binding => binding.EntryId != entryId || absentBindings.Contains(binding)))
            {
                await RetentionTargetReset.ResetAsync(database, entryId, null, now, cancellationToken).ConfigureAwait(false);
                RecordRetentionReset(entryId, null, absentBindings.Where(binding => binding.EntryId == entryId).Select(binding => binding.MediaPath));
            }
        }

        foreach (var absent in absentBindings.Where(binding => bindings.Any(other => other.EntryId == binding.EntryId &&
                     !absentBindings.Contains(other))))
            await ForgetRepresentationEvidenceAsync(database, absent.EntryId, absent.JellyfinItemId, cancellationToken)
                .ConfigureAwait(false);
        foreach (var absent in absentEpisodeBindings.Where(binding => episodeBindings.Any(other =>
                     other.EpisodeId == binding.EpisodeId && !absentEpisodeBindings.Contains(other))))
            await ForgetRepresentationEvidenceAsync(database, absent.EpisodeId, absent.JellyfinItemId, cancellationToken)
                .ConfigureAwait(false);

        foreach (var episodeId in absentEpisodeBindings.Select(binding => binding.EpisodeId).Distinct())
        {
            if (episodeBindings.All(binding => binding.EpisodeId != episodeId || absentEpisodeBindings.Contains(binding)))
            {
                var ownerEntryId = episodes.Single(episode => episode.Id == episodeId).EntryId;
                await RetentionTargetReset.ResetAsync(database, ownerEntryId, episodeId, now, cancellationToken)
                    .ConfigureAwait(false);
                RecordRetentionReset(ownerEntryId, episodeId,
                    absentEpisodeBindings.Where(binding => binding.EpisodeId == episodeId).Select(binding => binding.MediaPath));
            }
        }

        var missingItems = 0;
        foreach (var entry in entries)
        {
            // Only a title can be opened; a further media source of one names its owner instead (P6.M6).
            var playableBindings = bindings.Where(binding => binding.EntryId == entry.Id &&
                    observation.PlayableTitleIds.Contains(binding.JellyfinItemId))
                .OrderBy(binding => binding.OwnerItemId is null ? 0 : 1)
                .ThenBy(binding => binding.JellyfinItemId == binding.VersionGroupId ? 0 : 1)
                .ThenBy(binding => binding.VersionGroupId).ThenBy(binding => binding.JellyfinItemId).ToArray();
            var selected = playableBindings.FirstOrDefault(binding =>
                    (binding.OwnerItemId ?? binding.JellyfinItemId) == entry.JellyfinItemId) ??
                playableBindings.FirstOrDefault();
            if (selected is not null)
            {
                entry.JellyfinItemId = selected.OwnerItemId ?? selected.JellyfinItemId;
                entry.State = FileState.OnDisk;
            }
            else
            {
                // Retention already recorded this loss as a reclamation; it is not an external removal.
                var becameMissing = entry.State != FileState.Reclaimed &&
                    (entry.State == FileState.OnDisk || entry.JellyfinItemId.HasValue);
                entry.JellyfinItemId = null;
                if (entry.State == FileState.OnDisk) entry.State = FileState.None;
                if (becameMissing)
                {
                    missingItems++;
                    database.History.Add(new HistoryRecord
                    {
                        EntryId = entry.Id,
                        EventType = "media_missing",
                        Summary = "Playable media is no longer present in Jellyfin"
                    });
                }
            }

            foreach (var episode in episodes.Where(episode => episode.EntryId == entry.Id))
            {
                var playableEpisodeBindings = episodeBindings.Where(binding => binding.EpisodeId == episode.Id &&
                        observation.PlayableEpisodeIds.Contains(binding.JellyfinItemId))
                    .OrderBy(binding => binding.JellyfinItemId).ToArray();
                var selectedEpisode = playableEpisodeBindings
                    .FirstOrDefault(binding => binding.JellyfinItemId == episode.JellyfinItemId) ??
                    playableEpisodeBindings.FirstOrDefault();
                // An episode covered by another episode's multi-episode file has no binding of its own (P2.R9).
                if (selectedEpisode is null && episode.JellyfinItemId is { } coveringId &&
                    observation.PlayableEpisodeIds.Contains(coveringId) &&
                    episodeBindings.All(binding => binding.EpisodeId != episode.Id))
                    continue;
                var becameMissing = selectedEpisode is null &&
                    (episode.State == FileState.OnDisk || episode.JellyfinItemId.HasValue);
                episode.JellyfinItemId = selectedEpisode?.JellyfinItemId;
                if (selectedEpisode is not null) episode.State = FileState.OnDisk;
                else if (episode.State == FileState.OnDisk) episode.State = FileState.None;
                if (becameMissing)
                {
                    missingItems++;
                    database.History.Add(new HistoryRecord
                    {
                        EntryId = entry.Id,
                        EventType = "episode_media_missing",
                        Summary = $"S{episode.SeasonNumber:00}E{episode.EpisodeNumber:00} is no longer present in Jellyfin",
                        Data = JsonSerializer.Serialize(new { episodeId = episode.Id, tmdbId = episode.TmdbId,
                            episode.SeasonNumber, episode.EpisodeNumber })
                    });
                }
            }
        }

        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await DetachOrphanVersionKeepsAsync(absentBindings.Select(binding => binding.EntryId)
            .Concat(absentEpisodeBindings.Select(binding => episodeOwners[binding.EpisodeId])).ToHashSet(), cancellationToken)
            .ConfigureAwait(false);
        return new(missingItems, true, null, excluded.Count, unverified);
    }

    /// <summary>
    /// Clears the bindings of what Jellyfin removed (P1.FU29 / P4.FU12) while the caller holds the library lease: only the bindings
    /// the scope names (by native item id, by path or by a folder the path lies under), each only when its file is provably gone
    /// on the very mount it was seen on. A binding whose file is still there is left alone, a binding that cannot be proved gone
    /// (the mount changed or cannot be read) keeps its whole title unchanged, and a title that keeps another copy stays on disk.
    /// Retention and history follow the library-wide absence confirmation (<see cref="ConfirmAbsenceUnderLeaseAsync"/>) exactly.
    /// Season and series deletions that Jellyfin reports for the root only clear every binding under it, once.
    /// </summary>
    public async Task<ScopeAbsenceResult> ConfirmAbsenceInScopeUnderLeaseAsync(
        Guid libraryId,
        IReadOnlyList<string> libraryLocations,
        RemovedScope scope,
        CancellationToken cancellationToken)
    {
        using var operation = SqliteWriteDiagnostics.Operation("scoped absence");
        var ids = scope.ItemIds.Distinct().ToList();
        var prefixes = scope.Paths.Where(path => !string.IsNullOrWhiteSpace(path)).Select(Path.TrimEndingDirectorySeparator)
            .Distinct(StringComparer.Ordinal).ToList();
        var entryBindings = new Dictionary<Guid, EntryBinding>();
        var episodeBindings = new Dictionary<Guid, EpisodeBinding>();
        foreach (var binding in await database.EntryBindings.Where(binding => binding.TargetLibraryId == libraryId &&
                         ids.Contains(binding.JellyfinItemId)).ToListAsync(cancellationToken).ConfigureAwait(false))
            entryBindings[binding.Id] = binding;
        foreach (var binding in await database.EpisodeBindings.Where(binding => binding.TargetLibraryId == libraryId &&
                         (ids.Contains(binding.JellyfinItemId) || ids.Contains(binding.SeriesItemId)))
                     .ToListAsync(cancellationToken).ConfigureAwait(false))
            episodeBindings[binding.Id] = binding;
        foreach (var prefix in prefixes)
        {
            var below = prefix + Path.DirectorySeparatorChar;
            foreach (var binding in await database.EntryBindings.Where(binding => binding.TargetLibraryId == libraryId &&
                             binding.MediaPath != null && (binding.MediaPath == prefix || binding.MediaPath.StartsWith(below)))
                         .ToListAsync(cancellationToken).ConfigureAwait(false))
                entryBindings[binding.Id] = binding;
            foreach (var binding in await database.EpisodeBindings.Where(binding => binding.TargetLibraryId == libraryId &&
                             binding.MediaPath != null && (binding.MediaPath == prefix || binding.MediaPath.StartsWith(below)))
                         .ToListAsync(cancellationToken).ConfigureAwait(false))
                episodeBindings[binding.Id] = binding;
        }

        if (entryBindings.Count == 0 && episodeBindings.Count == 0) return new(new HashSet<Guid>(), 0, 0, []);

        // Which of them are gone: the file is not there and the mount is the one it was seen on. A file that is still there is
        // simply not removed; one that cannot be proved gone leaves its whole title as it was.
        var entryIds = entryBindings.Values.Select(binding => binding.EntryId).ToHashSet();
        var episodeIds = episodeBindings.Values.Select(binding => binding.EpisodeId).ToList();
        var episodes = await database.Episodes.Where(episode => episodeIds.Contains(episode.Id)).ToDictionaryAsync(episode => episode.Id,
            cancellationToken).ConfigureAwait(false);
        entryIds.UnionWith(episodes.Values.Select(episode => episode.EntryId));
        var entries = await database.Entries.Where(entry => entryIds.Contains(entry.Id)).ToDictionaryAsync(entry => entry.Id, cancellationToken)
            .ConfigureAwait(false);
        var unverified = new List<ExcludedTitle>();
        var excluded = new HashSet<Guid>();
        var goneEntryBindings = new List<EntryBinding>();
        var goneEpisodeBindings = new List<EpisodeBinding>();
        foreach (var binding in entryBindings.Values)
        {
            if (PathIsThere(binding.MediaPath)) continue;
            if (IsProvenAbsent(binding.MediaPath, binding.StorageIdentity, libraryLocations, out var detail)) goneEntryBindings.Add(binding);
            else if (excluded.Add(binding.EntryId)) unverified.Add(new(binding.EntryId, entries[binding.EntryId].Title, detail));
        }

        foreach (var binding in episodeBindings.Values)
        {
            if (PathIsThere(binding.MediaPath)) continue;
            var ownerId = episodes[binding.EpisodeId].EntryId;
            if (IsProvenAbsent(binding.MediaPath, binding.StorageIdentity, libraryLocations, out var detail)) goneEpisodeBindings.Add(binding);
            else if (excluded.Add(ownerId)) unverified.Add(new(ownerId, entries[ownerId].Title, detail));
        }

        goneEntryBindings.RemoveAll(binding => excluded.Contains(binding.EntryId));
        goneEpisodeBindings.RemoveAll(binding => excluded.Contains(episodes[binding.EpisodeId].EntryId));
        if (goneEntryBindings.Count == 0 && goneEpisodeBindings.Count == 0) return new(new HashSet<Guid>(), 0, 0, unverified);

        var touched = goneEntryBindings.Select(binding => binding.EntryId)
            .Concat(goneEpisodeBindings.Select(binding => episodes[binding.EpisodeId].EntryId)).ToHashSet();
        var touchedList = touched.ToList();
        var allEpisodes = await database.Episodes.Where(episode => touchedList.Contains(episode.EntryId)).ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        foreach (var episode in allEpisodes) episodes.TryAdd(episode.Id, episode);
        var allEpisodeIds = allEpisodes.Select(episode => episode.Id).ToList();
        var titleEntryBindings = await database.EntryBindings.Where(binding => touchedList.Contains(binding.EntryId))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var titleEpisodeBindings = await database.EpisodeBindings.Where(binding => allEpisodeIds.Contains(binding.EpisodeId))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        // A touched title's bindings outside every current location of the library go with the removed ones, whatever their files
        // do: the library no longer reads them, so the title must not fall back to them (2026-10-24, Peep Show on beta).
        goneEntryBindings.AddRange(titleEntryBindings.Where(binding => OutsideLibrary(binding.MediaPath, libraryLocations) &&
            goneEntryBindings.All(gone => gone.Id != binding.Id)));
        goneEpisodeBindings.AddRange(titleEpisodeBindings.Where(binding => OutsideLibrary(binding.MediaPath, libraryLocations) &&
            goneEpisodeBindings.All(gone => gone.Id != binding.Id)));
        database.EntryBindings.RemoveRange(goneEntryBindings);
        database.EpisodeBindings.RemoveRange(goneEpisodeBindings);
        // What each touched title still holds, with the removed rows left out.
        var survivingEntryBindings = titleEntryBindings.Where(binding => goneEntryBindings.All(gone => gone.Id != binding.Id)).ToList();
        var survivingEpisodeBindings = titleEpisodeBindings.Where(binding => goneEpisodeBindings.All(gone => gone.Id != binding.Id)).ToList();
        // A copy whose item Jellyfin no longer has cannot be opened, so the title never falls back to it; its row stays for the
        // library-wide absence check, which drops it once its file is provably gone (a file still in the library comes back under
        // the same item id).
        var openableEntryBindings = survivingEntryBindings.Where(binding => !ItemIsGone(binding.OwnerItemId ?? binding.JellyfinItemId)).ToList();
        var openableEpisodeBindings = survivingEpisodeBindings.Where(binding => !ItemIsGone(binding.JellyfinItemId)).ToList();

        var now = _clock.GetUtcNow().UtcDateTime;
        foreach (var gone in goneEntryBindings.Where(gone => survivingEntryBindings.Any(other => other.EntryId == gone.EntryId)))
            await ForgetRepresentationEvidenceAsync(database, gone.EntryId, gone.JellyfinItemId, cancellationToken).ConfigureAwait(false);
        foreach (var gone in goneEpisodeBindings.Where(gone => survivingEpisodeBindings.Any(other => other.EpisodeId == gone.EpisodeId)))
            await ForgetRepresentationEvidenceAsync(database, gone.EpisodeId, gone.JellyfinItemId, cancellationToken).ConfigureAwait(false);
        foreach (var episodeId in goneEpisodeBindings.Select(binding => binding.EpisodeId).Distinct())
        {
            if (survivingEpisodeBindings.Any(binding => binding.EpisodeId == episodeId)) continue;
            var owner = episodes[episodeId].EntryId;
            await RetentionTargetReset.ResetAsync(database, owner, episodeId, now, cancellationToken).ConfigureAwait(false);
            RecordRetentionReset(owner, episodeId, goneEpisodeBindings.Where(binding => binding.EpisodeId == episodeId).Select(binding => binding.MediaPath));
        }

        var missingItems = 0;
        foreach (var entryId in touched)
        {
            var entry = entries[entryId];
            var held = survivingEntryBindings.Where(binding => binding.EntryId == entryId).ToArray();
            if (entry.MediaType == "movie" && held.Length == 0 && goneEntryBindings.Any(binding => binding.EntryId == entryId))
            {
                await RetentionTargetReset.ResetAsync(database, entryId, null, now, cancellationToken).ConfigureAwait(false);
                RecordRetentionReset(entryId, null, goneEntryBindings.Where(binding => binding.EntryId == entryId).Select(binding => binding.MediaPath));
            }

            // A movie copy is playable while its binding stands. A series copy is playable while one of its episodes has a file.
            var playable = openableEntryBindings.Where(binding => binding.EntryId == entryId && (entry.MediaType == "movie" ||
                    openableEpisodeBindings.Any(episodeBinding => episodeBinding.SeriesItemId == binding.JellyfinItemId)))
                .OrderBy(binding => binding.OwnerItemId is null ? 0 : 1)
                .ThenBy(binding => binding.JellyfinItemId == binding.VersionGroupId ? 0 : 1)
                .ThenBy(binding => binding.VersionGroupId).ThenBy(binding => binding.JellyfinItemId).ToArray();
            var selected = playable.FirstOrDefault(binding => (binding.OwnerItemId ?? binding.JellyfinItemId) == entry.JellyfinItemId) ??
                playable.FirstOrDefault();
            if (selected is not null)
            {
                entry.JellyfinItemId = selected.OwnerItemId ?? selected.JellyfinItemId;
                entry.State = FileState.OnDisk;
            }
            else
            {
                var becameMissing = entry.State != FileState.Reclaimed && (entry.State == FileState.OnDisk || entry.JellyfinItemId.HasValue);
                entry.JellyfinItemId = null;
                if (entry.State == FileState.OnDisk) entry.State = FileState.None;
                if (becameMissing)
                {
                    missingItems++;
                    database.History.Add(new HistoryRecord
                    {
                        EntryId = entry.Id, EventType = "media_missing", Summary = "Playable media is no longer present in Jellyfin"
                    });
                }
            }

            foreach (var episode in allEpisodes.Where(episode => episode.EntryId == entryId &&
                         goneEpisodeBindings.Any(gone => gone.EpisodeId == episode.Id)))
            {
                var left = openableEpisodeBindings.Where(binding => binding.EpisodeId == episode.Id).OrderBy(binding => binding.JellyfinItemId).ToArray();
                var chosen = left.FirstOrDefault(binding => binding.JellyfinItemId == episode.JellyfinItemId) ?? left.FirstOrDefault();
                var becameMissing = chosen is null && (episode.State == FileState.OnDisk || episode.JellyfinItemId.HasValue);
                episode.JellyfinItemId = chosen?.JellyfinItemId;
                if (chosen is not null) episode.State = FileState.OnDisk;
                else if (episode.State == FileState.OnDisk) episode.State = FileState.None;
                if (becameMissing)
                {
                    missingItems++;
                    database.History.Add(new HistoryRecord
                    {
                        EntryId = entry.Id,
                        EventType = "episode_media_missing",
                        Summary = $"S{episode.SeasonNumber:00}E{episode.EpisodeNumber:00} is no longer present in Jellyfin",
                        Data = JsonSerializer.Serialize(new { episodeId = episode.Id, tmdbId = episode.TmdbId,
                            episode.SeasonNumber, episode.EpisodeNumber })
                    });
                }
            }
        }

        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await DetachOrphanVersionKeepsAsync(touched, cancellationToken).ConfigureAwait(false);
        return new(touched, goneEntryBindings.Count + goneEpisodeBindings.Count, missingItems, unverified);
    }

    private static bool PathIsThere(string? path)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(path) && (File.Exists(path) || Directory.Exists(path));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// Removes a per-file Keep that no longer matches any file of its title, by path or by physical identity, once its file
    /// is provably gone or replaced at its path, and says so in History (RET3-R7, RET4-R6). Left in place it would keep protecting its old path forever, so a different file that lands
    /// there later would be kept without anyone having kept it. The file it kept went (a move to another filesystem, a
    /// copy-and-delete, a removal); the new file, if any, starts over and can be kept again.
    /// </summary>
    internal async Task<int> DetachOrphanVersionKeepsAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken cancellationToken)
    {
        if (entryIds.Count == 0) return 0;
        var ids = entryIds.ToArray();
        var keeps = await database.VersionKeeps.Where(keep => ids.Contains(keep.EntryId))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (keeps.Count == 0) return 0;
        var files = await database.EntryBindings.AsNoTracking().Where(binding => ids.Contains(binding.EntryId))
            .Select(binding => new { binding.EntryId, binding.MediaPath, binding.FileFingerprint })
            .Concat(database.EpisodeBindings.AsNoTracking()
                .Join(database.Episodes.AsNoTracking().Where(episode => ids.Contains(episode.EntryId)),
                    binding => binding.EpisodeId, episode => episode.Id,
                    (binding, episode) => new { episode.EntryId, binding.MediaPath, binding.FileFingerprint }))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var detached = 0;
        var moved = 0;
        foreach (var keep in keeps)
        {
            if (files.Any(file => file.EntryId == keep.EntryId && string.Equals(file.MediaPath, keep.MediaPath, StringComparison.Ordinal)))
                continue;
            var sameFile = keep.PhysicalIdentity is { Length: > 0 } identity
                ? files.FirstOrDefault(file => file.EntryId == keep.EntryId && file.FileFingerprint is { } fingerprint &&
                    fingerprint.StartsWith(identity + "|", StringComparison.Ordinal))
                : null;
            if (sameFile is not null)
            {
                // Renamed within its filesystem: the Keep follows its file, so it is judged at the file's path from now on.
                if (sameFile.MediaPath is { Length: > 0 } newPath &&
                    !keeps.Any(other => other.EntryId == keep.EntryId && string.Equals(other.MediaPath, newPath, StringComparison.Ordinal)))
                {
                    keep.MediaPath = newPath;
                    moved++;
                }
                continue;
            }
            // Jellyfin can stop listing a file that is still there (a merged copy hidden until the next scan): the
            // administrator's Keep stays while the kept file itself is on disk, and applies again when the file is bound
            // again (RET4-R6). It goes only when that file is provably gone, or when another file now sits at its path.
            string reason;
            if (_files.TryInspect(keep.MediaPath, out var present))
            {
                if (keep.PhysicalIdentity is not { Length: > 0 } kept || kept == present.PhysicalIdentity) continue;
                reason = "file_replaced";
            }
            else if (MediaStorageIdentity.IsProvablyAbsent(keep.MediaPath, out _))
                reason = "file_gone";
            else
                continue;

            database.VersionKeeps.Remove(keep);
            database.History.Add(new HistoryRecord
            {
                EntryId = keep.EntryId,
                EventType = "version_keep_detached",
                Summary = $"Stopped keeping {Path.GetFileName(keep.MediaPath)}: that file is no longer part of this title",
                Data = JsonSerializer.Serialize(new { episodeId = keep.EpisodeId, mediaPath = keep.MediaPath, reason })
            });
            detached++;
        }

        if (detached > 0 || moved > 0) await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return detached;
    }

    /// <summary>
    /// Records that a target's retention clock and evidence were reset because Jellyfin no longer reported its last
    /// file (Jellyfin 12 analysis C5): the reset is never silent, and History names the files that were not observed.
    /// </summary>
    private void RecordRetentionReset(Guid entryId, Guid? episodeId, IEnumerable<string?> paths)
    {
        var files = paths.Where(path => !string.IsNullOrEmpty(path)).Select(path => Path.GetFileName(path!)).ToArray();
        database.History.Add(new HistoryRecord
        {
            EntryId = entryId,
            EventType = "retention_reset",
            Summary = "Retention restarted: Jellyfin no longer reports " + (files.Length == 1 ? files[0] : $"{files.Length} files"),
            Data = JsonSerializer.Serialize(new { episodeId, reason = "binding_not_observed", files })
        });
    }

    /// <summary>
    /// A file arrived for a movie or episode that retention already tracks, beside copies it still has or after the ones it
    /// had went (RET2-R1). The new file must not inherit the target's completion or deadline: Jellyfin 12 gives a file
    /// re-added at its old path its old item id and reattaches its old play state, and a surviving sibling (kept, seeding)
    /// keeps the target's schedule running. As when the last file goes (P3.T7), the target starts over and needs a
    /// completion after now; History says why. This is the direction that deletes less: surviving siblings wait too.
    /// </summary>
    private async Task RestartForNewFileAsync(Guid entryId, Guid? episodeId, string? label, IEnumerable<string?> paths,
        CancellationToken cancellationToken, bool replacedInPlace = false)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        await RetentionTargetReset.ResetAsync(database, entryId, episodeId, now, cancellationToken).ConfigureAwait(false);
        var files = paths.Where(path => !string.IsNullOrEmpty(path)).Select(path => Path.GetFileName(path!)).Distinct().ToArray();
        database.History.Add(new HistoryRecord
        {
            EntryId = entryId,
            EventType = "retention_reset",
            Summary = (label is null ? string.Empty : label + ": ") +
                (replacedInPlace ? "Retention restarted: a file was replaced in place" : "Retention restarted: a new file arrived") +
                (files.Length == 1 ? " (" + files[0] + ")" : files.Length > 1 ? $" ({files.Length} files)" : string.Empty) +
                "; it counts down only after a new watch",
            Data = JsonSerializer.Serialize(new { episodeId, reason = replacedInPlace ? "replaced_in_place" : "new_file", files })
        });
    }

    /// <summary>
    /// Forgets completion evidence read through a file that is no longer bound while its siblings stay (RET2-R1): a file
    /// re-added later at the same path gets the same item id, which must not revive that evidence.
    /// </summary>
    /// <summary>
    /// Moves completion evidence read through a file that the plugin itself just removed on purpose (a reclaim, an upgrade's
    /// replacement, Remove this version) onto a version that stays, so the remaining copies keep the completion that
    /// scheduled them and expire together (decision 1, review P2-4). The removed file's item id is no longer referenced,
    /// so a file re-added later at that path, which gets the same id, does not revive it (RET2-R1).
    /// </summary>
    internal static async Task RepointRepresentationEvidenceAsync(ModDbContext database, Guid targetId, Guid removedItemId,
        Guid remainingItemId, CancellationToken cancellationToken)
    {
        // Every completion the target held while the removed version existed is carried, whichever version the last event
        // named: Jellyfin 12 fires events for the copies it marks played too (seen live on 28096, 2026-09-28).
        foreach (var observation in await database.CompletionObservations
                     .Where(observation => observation.TargetId == targetId)
                     .ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            if (observation.JellyfinItemId == removedItemId) observation.JellyfinItemId = remainingItemId;
            // Only a completion that stands: one revoked because the target was seen unwatched (possibly while this removal was
            // in flight) has no date left to carry and stays revoked (re-review P-1b).
            if (observation.CompletedAt.HasValue && observation.Played &&
                observation.SourceReason != RetentionCompletionService.UnwatchedReason)
                observation.SourceReason = RetentionCompletionService.CarriedReason;
        }
    }

    internal static async Task ForgetRepresentationEvidenceAsync(ModDbContext database, Guid targetId, Guid jellyfinItemId,
        CancellationToken cancellationToken)
    {
        foreach (var stale in await database.CompletionObservations
                     .Where(observation => observation.TargetId == targetId && observation.JellyfinItemId == jellyfinItemId)
                     .ToListAsync(cancellationToken).ConfigureAwait(false))
            database.CompletionObservations.Remove(stale);
    }

    /// <summary>
    /// Fills what an entry lacks from the library's item, never what it already has (2026-10-24). An entry made the moment
    /// Jellyfin found a file carries what Jellyfin knew then: the folder name as its title and no IMDb id or release date.
    /// Without them a release reporting the title's IMDb id was refused as another title, and a movie with no release date
    /// counted as unreleased, so deleting it never brought its placeholder back. The title is replaced only while it is still
    /// the name of the title's folder or file, or still carries a folder's provider tag (2026-10-26), and Jellyfin has since
    /// named it otherwise.
    /// </summary>
    private static void FillFromNative(Entry entry, NativeTitleSnapshot snapshot)
    {
        var rawNames = snapshot.Representations.Select(representation => representation.MediaPath)
            .OfType<string>().Select(Path.TrimEndingDirectorySeparator)
            .SelectMany(path => new[] { Path.GetFileName(path), Path.GetFileNameWithoutExtension(path),
                Path.GetFileName(Path.GetDirectoryName(path)) })
            .Where(name => !string.IsNullOrEmpty(name)).ToHashSet(StringComparer.Ordinal);
        // A provider tag in the title is a folder's name too, wherever the file now is (2026-10-26).
        var folderNamed = rawNames.Contains(entry.Title) || Import.ImportNaming.TitleOf(entry.Title) != entry.Title;
        var renamed = !string.IsNullOrWhiteSpace(snapshot.Title) && entry.Title != snapshot.Title &&
            folderNamed && !rawNames.Contains(snapshot.Title);
        if (renamed) entry.Title = snapshot.Title;
        entry.ImdbId ??= snapshot.ImdbId;
        entry.Year ??= snapshot.Year;
        entry.Overview ??= snapshot.Overview;
        if (snapshot.MetadataJson is not { } observedJson) return;
        if (entry.MetadataJson is not { } storedJson)
        {
            entry.MetadataJson = observedJson;
            return;
        }

        var stored = JsonSerializer.Deserialize<TmdbMetadata>(storedJson);
        var observed = JsonSerializer.Deserialize<TmdbMetadata>(observedJson);
        if (stored is null || observed is null) return;
        var filled = stored with
        {
            Title = renamed ? observed.Title : stored.Title,
            PremiereDate = stored.PremiereDate ?? observed.PremiereDate,
            Overview = stored.Overview ?? observed.Overview,
            ImdbId = stored.ImdbId ?? observed.ImdbId,
            TvdbId = stored.TvdbId ?? observed.TvdbId,
            RuntimeMinutes = stored.RuntimeMinutes ?? observed.RuntimeMinutes
        };
        if (filled != stored) entry.MetadataJson = JsonSerializer.Serialize(filled);
    }

    /// <summary>
    /// Whether a bound path lies outside every current location of its library (2026-10-24, Peep Show on beta: a root removed
    /// as a library path only, its files left on the mount). The library no longer reads that folder, so Jellyfin never lists the
    /// file there again and the file still being on disk proves nothing: the binding is dropped (only the row; the file is never
    /// touched) and the title never falls back to it. A path that is not recorded, or a library with no known location, says
    /// nothing.
    /// </summary>
    private static bool OutsideLibrary(string? path, IReadOnlyList<string> locations) =>
        !string.IsNullOrWhiteSpace(path) && locations.Any(location => !string.IsNullOrWhiteSpace(location)) &&
        !MediaStorageIdentity.IsWithin(path, locations);

    private bool IsProvenAbsent(string? path, string? identity, IReadOnlyList<string> locations, out string detail)
    {
        // A binding recorded before identities existed, or from a library location that was since removed,
        // has no mount to compare; prove the file itself is gone instead.
        if (string.IsNullOrWhiteSpace(identity) || !MediaStorageIdentity.IsWithin(path, locations))
            return MediaStorageIdentity.IsProvablyAbsent(path, out detail);
        // The mount must be the one the file was seen on, and the file itself must be gone: Jellyfin can stop reporting a
        // file that is still there (an extra version it re-identified, a hidden merged copy), and absence decided by the
        // observation alone deleted such bindings and reset their clocks (V1, analysis C5).
        return _mediaStorage.IsCurrent(path, identity, locations, out detail) &&
            MediaStorageIdentity.IsProvablyAbsent(path, out detail, mountVerified: true);
    }

    private async Task<ReconciliationResult> ReconcileAsync(
        NativeTitleSnapshot snapshot,
        bool retryUniqueConflict,
        CancellationToken cancellationToken)
    {
        if (snapshot.MediaType is not ("movie" or "series"))
            throw new ArgumentException("Media type must be movie or series.", nameof(snapshot));
        if (snapshot.TargetLibraryId == Guid.Empty)
            throw new ArgumentException("A target library is required.", nameof(snapshot));
        if (snapshot.TmdbId is not > 0)
            return new(ReconciliationOutcome.Unmatched, null, 0, "The native item has no usable TMDB identity.");
        if (snapshot.Representations.Count == 0)
            throw new ArgumentException("At least one native representation is required.", nameof(snapshot));

        var representationIds = snapshot.Representations.Select(item => item.JellyfinItemId).ToHashSet();
        if (representationIds.Contains(Guid.Empty) || representationIds.Count != snapshot.Representations.Count)
            throw new ArgumentException("Native representation identities must be non-empty and unique.", nameof(snapshot));
        if (snapshot.Representations.Any(representation => representation.TargetLibraryId != snapshot.TargetLibraryId ||
            representation.VersionGroupId == Guid.Empty ||
            representation.VersionGroupId.HasValue && !representationIds.Contains(representation.VersionGroupId.Value)))
            throw new ArgumentException("Every native representation must carry the observed library provenance.", nameof(snapshot));
        // A further media source must name an observed title that is itself a title, never another media source.
        var titleIds = snapshot.Representations.Where(representation => representation.OwnerItemId is null)
            .Select(representation => representation.JellyfinItemId).ToHashSet();
        if (snapshot.Representations.Any(representation => representation.OwnerItemId is { } ownerId &&
            (ownerId == representation.JellyfinItemId || !titleIds.Contains(ownerId))))
            throw new ArgumentException("Every further media source must belong to an observed native title.", nameof(snapshot));
        if (snapshot.MediaType == "movie" && snapshot.Episodes.Count > 0)
            throw new ArgumentException("Movie observations cannot contain episodes.", nameof(snapshot));
        if (snapshot.Episodes.Any(episode => episode.JellyfinItemId == Guid.Empty ||
            !representationIds.Contains(episode.SeriesItemId)))
            throw new ArgumentException("Every episode must have an identity and belong to an observed series representation.", nameof(snapshot));
        if (snapshot.Episodes.Select(episode => episode.JellyfinItemId).Distinct().Count() != snapshot.Episodes.Count)
            throw new ArgumentException("Native episode identities must be unique within an observation.", nameof(snapshot));

        // One disagreeing episode is skipped with a diagnostic; the rest of the series still reconciles (P2.R9).
        var skipped = new Dictionary<Guid, string>();
        var rebindable = new Dictionary<Guid, (Guid EpisodeId, NativeEpisodeSnapshot Observation)>();
        foreach (var (observation, detail) in FindObservationConflicts(snapshot.Episodes))
            skipped.TryAdd(observation.JellyfinItemId, detail);

        try
        {
            await RehomeOrphanedEntryAsync(snapshot, representationIds, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // The move rolled back; nothing it changed in memory may be saved by a later step.
            database.ChangeTracker.Clear();
            throw;
        }

        var conflictingEntry = await (from binding in database.EntryBindings.AsNoTracking()
            join boundEntry in database.Entries.AsNoTracking() on binding.EntryId equals boundEntry.Id
            where representationIds.Contains(binding.JellyfinItemId) &&
                  (boundEntry.MediaType != snapshot.MediaType || boundEntry.TmdbId != snapshot.TmdbId ||
                   boundEntry.TargetLibraryId != snapshot.TargetLibraryId)
            select boundEntry).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        conflictingEntry ??= await database.Entries.AsNoTracking().FirstOrDefaultAsync(entry =>
            entry.JellyfinItemId != null && representationIds.Contains(entry.JellyfinItemId.Value) &&
            (entry.MediaType != snapshot.MediaType || entry.TmdbId != snapshot.TmdbId || entry.TargetLibraryId != snapshot.TargetLibraryId),
            cancellationToken).ConfigureAwait(false);
        if (conflictingEntry is not null)
        {
            // Two libraries that share a path both list the same native item. The library whose name sorts
            // first owns the binding; the other reports the overlap instead of a conflict (P2.R7).
            if (conflictingEntry.MediaType == snapshot.MediaType && conflictingEntry.TmdbId == snapshot.TmdbId &&
                conflictingEntry.TargetLibraryId is { } ownerLibrary && IsLiveLibrary(ownerLibrary))
                return new(ReconciliationOutcome.Overlap, conflictingEntry.Id, 0,
                    "This title is owned by another library that shares its path.");
            return new(ReconciliationOutcome.Conflict, conflictingEntry.Id, 0,
                "A native representation is already bound to a different catalog identity.");
        }

        var episodeIds = snapshot.Episodes.Select(episode => episode.JellyfinItemId).ToHashSet();
        var boundEpisodes = await (from binding in database.EpisodeBindings.AsNoTracking()
            join episode in database.Episodes.AsNoTracking() on binding.EpisodeId equals episode.Id
            join owner in database.Entries.AsNoTracking() on episode.EntryId equals owner.Id
            where episodeIds.Contains(binding.JellyfinItemId)
            select new ExistingEpisodeBinding(binding.JellyfinItemId, binding.SeriesItemId, binding.TargetLibraryId,
                episode.TmdbId, episode.SeasonNumber, episode.EpisodeNumber, owner.Id, owner.MediaType,
                owner.TmdbId, owner.TargetLibraryId, episode.Id))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var canonicalEpisodes = await (from episode in database.Episodes.AsNoTracking()
            join owner in database.Entries.AsNoTracking() on episode.EntryId equals owner.Id
            where episode.JellyfinItemId != null && episodeIds.Contains(episode.JellyfinItemId.Value)
            select new ExistingEpisodeBinding(episode.JellyfinItemId.GetValueOrDefault(), Guid.Empty, Guid.Empty,
                episode.TmdbId, episode.SeasonNumber, episode.EpisodeNumber, owner.Id, owner.MediaType,
                owner.TmdbId, owner.TargetLibraryId, episode.Id))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        // A position-identity episode (P10.E1) whose native episode gained a TMDB id adopts it instead of conflicting,
        // unless another episode of the same entry already holds that TMDB id.
        var observedTmdbIds = snapshot.Episodes.Where(episode => episode.TmdbId is > 0)
            .Select(episode => episode.TmdbId!.Value).ToHashSet();
        var positionOwners = boundEpisodes.Concat(canonicalEpisodes).Where(binding => binding.EpisodeTmdbId == 0)
            .Select(binding => binding.EntryId).ToHashSet();
        var heldTmdbIds = positionOwners.Count == 0 || observedTmdbIds.Count == 0
            ? []
            : (await database.Episodes.AsNoTracking()
                .Where(episode => positionOwners.Contains(episode.EntryId) && observedTmdbIds.Contains(episode.TmdbId))
                .Select(episode => new { episode.EntryId, episode.TmdbId })
                .ToListAsync(cancellationToken).ConfigureAwait(false))
            .Select(held => (held.EntryId, held.TmdbId)).ToHashSet();
        foreach (var conflict in FindDurableEpisodeConflicts(snapshot, boundEpisodes.Concat(canonicalEpisodes), heldTmdbIds))
        {
            skipped.TryAdd(conflict.Observation.JellyfinItemId, conflict.Detail);
            if (conflict.RebindableEpisodeId is { } trackedId)
                rebindable.TryAdd(conflict.Observation.JellyfinItemId, (trackedId, conflict.Observation));
        }

        var entry = await database.Entries.SingleOrDefaultAsync(candidate => candidate.MediaType == snapshot.MediaType &&
            candidate.TmdbId == snapshot.TmdbId && candidate.TargetLibraryId == snapshot.TargetLibraryId,
            cancellationToken).ConfigureAwait(false);
        var created = entry is null;
        // A series made only of the plugin's placeholders whose entry is gone (removed from the catalog while Jellyfin still lists
        // its placeholders for a moment): it is not a title the library holds, so it is never backfilled as one (P1.FU26).
        if (entry is null && snapshot.MediaType == "series" && snapshot.PlaceholderEpisodes > 0 &&
            !snapshot.Representations.Any(representation => snapshot.HasPlayableEpisode(representation.JellyfinItemId)))
            return new(ReconciliationOutcome.Unchanged, null, 0, "Only JellyfinMod placeholders; not backfilled.");
        if (entry is null)
        {
            entry = new Entry
            {
                MediaType = snapshot.MediaType,
                TmdbId = snapshot.TmdbId.GetValueOrDefault(),
                TargetLibraryId = snapshot.TargetLibraryId,
                Title = snapshot.Title,
                Year = snapshot.Year,
                ImdbId = snapshot.ImdbId,
                Overview = snapshot.Overview,
                PosterPath = snapshot.PosterPath,
                MetadataJson = snapshot.MetadataJson,
                Monitored = false
            };
            // A backfilled title was added when Jellyfin first saw it, not when the plugin did (P3.T14).
            if (snapshot.DateCreated is { } nativeCreated && nativeCreated > DateTime.MinValue)
                entry.AddedAt = DateTime.SpecifyKind(nativeCreated, DateTimeKind.Utc);
            database.Entries.Add(entry);
        }
        else
        {
            FillFromNative(entry, snapshot);
        }

        // Remember what Jellyfin's own visibility rules saw, for when the file is gone (P3.T15).
        if (snapshot.NativeTags is { } nativeTags)
        {
            var tagsJson = JsonSerializer.Serialize(nativeTags.Order(StringComparer.Ordinal).ToArray());
            if (entry.NativeRating != snapshot.NativeRating || entry.NativeTagsJson != tagsJson)
            {
                entry.NativeRating = snapshot.NativeRating;
                entry.NativeTagsJson = tagsJson;
            }
        }

        var entryBindings = created
            ? []
            : await database.EntryBindings.Where(binding => binding.EntryId == entry.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        var knownRepresentations = entryBindings.ToDictionary(binding => binding.JellyfinItemId);
        var boundMoviePaths = entryBindings.Select(binding => binding.MediaPath).ToHashSet(StringComparer.Ordinal);
        // The same file under a new path and a new native id (a library that moved) is not a file that arrived (RET2-R1). It is the
        // same only if it is unchanged: a recorded fingerprint must match whole (a rewrite in place keeps the inode but not the
        // content stamp, and its new content needs a fresh watch); a binding recorded before fingerprints existed is judged by
        // the physical identity of the file it still points at.
        var boundMovieFingerprints = entryBindings.Where(binding => binding.FileFingerprint is { Length: > 0 })
            .Select(binding => binding.FileFingerprint!).ToHashSet(StringComparer.Ordinal);
        var boundMovieIdentities = entryBindings.Where(binding => binding.FileFingerprint is not { Length: > 0 } &&
                !string.IsNullOrEmpty(binding.MediaPath) && _files.TryInspect(binding.MediaPath, out _))
            .Select(binding => _files.TryInspect(binding.MediaPath!, out var inspected) ? inspected.PhysicalIdentity : null)
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        var arrivedMovieFiles = new List<string?>();
        var replacedMovieFiles = new List<string?>();
        var entryBindingChanges = 0;
        var addedEntryBindings = 0;
        foreach (var representation in snapshot.Representations)
        {
            var fingerprint = Fingerprint(representation.MediaPath);
            if (knownRepresentations.TryGetValue(representation.JellyfinItemId, out var binding))
            {
                if (ReplacedInPlace(binding.MediaPath, binding.FileFingerprint, representation.MediaPath, fingerprint))
                    replacedMovieFiles.Add(representation.MediaPath);
                if (fingerprint is not null) binding.FileFingerprint = fingerprint;
                var versionGroupId = representation.VersionGroupId ?? representation.JellyfinItemId;
                var structuralChange = binding.VersionGroupId != versionGroupId ||
                    binding.TargetLibraryId != representation.TargetLibraryId ||
                    binding.OwnerItemId != representation.OwnerItemId;
                if (structuralChange || binding.MediaPath != representation.MediaPath ||
                    binding.StorageIdentity != representation.StorageIdentity)
                {
                    binding.VersionGroupId = versionGroupId;
                    binding.TargetLibraryId = representation.TargetLibraryId;
                    binding.OwnerItemId = representation.OwnerItemId;
                    binding.MediaPath = representation.MediaPath;
                    binding.StorageIdentity = representation.StorageIdentity;
                    if (structuralChange) entryBindingChanges++;
                }

                continue;
            }

            // A file this movie did not have before (RET2-R1); the same file under a new native id is not one.
            if (!boundMoviePaths.Contains(representation.MediaPath) &&
                !(fingerprint is not null && (boundMovieFingerprints.Contains(fingerprint) ||
                    fingerprint.Split('|')[0] is { Length: > 0 } observedFile && boundMovieIdentities.Contains(observedFile))))
                arrivedMovieFiles.Add(representation.MediaPath);
            addedEntryBindings++;
            database.EntryBindings.Add(new EntryBinding
            {
                EntryId = entry.Id,
                JellyfinItemId = representation.JellyfinItemId,
                TargetLibraryId = representation.TargetLibraryId,
                VersionGroupId = representation.VersionGroupId ?? representation.JellyfinItemId,
                OwnerItemId = representation.OwnerItemId,
                MediaPath = representation.MediaPath,
                StorageIdentity = representation.StorageIdentity,
                FileFingerprint = fingerprint
            });
            entryBindingChanges++;
        }

        // A further media source has no existence of its own: when the title that owned it is gone from a
        // complete observation of this entry, the row is stale rather than absent media. Its file, if it is
        // still there, is named by one of the observed representations above (P6.M6).
        // A file still on disk keeps its row until absence confirmation proves it gone (V1, C5).
        foreach (var stale in entryBindings.Where(binding => binding.OwnerItemId is { } ownerId &&
                     !representationIds.Contains(ownerId) && !representationIds.Contains(binding.JellyfinItemId) &&
                     MediaStorageIdentity.IsProvablyAbsent(binding.MediaPath, out _)))
        {
            database.EntryBindings.Remove(stale);
            entryBindingChanges++;
        }

        // A marked stub of the stubs line that an earlier version bound as one of the title's versions (Codex review 5, P2 4): it is
        // no media, so its row goes, with its completion evidence. One whose marker cannot be read keeps its row.
        foreach (var stub in entryBindings.Where(binding => !representationIds.Contains(binding.JellyfinItemId) &&
                     database.Entry(binding).State != EntityState.Deleted && Placeholders.PlaceholderStubCleanup.IsStubFile(binding.MediaPath)).ToArray())
        {
            database.EntryBindings.Remove(stub);
            await ForgetRepresentationEvidenceAsync(database, entry.Id, stub.JellyfinItemId, cancellationToken).ConfigureAwait(false);
            entryBindingChanges++;
        }

        var deadBindingsRemoved = created ? 0 : await RemoveDeadBindingsAsync(entry.Id, entryBindings, snapshot,
            representationIds, cancellationToken).ConfigureAwait(false);

        // A movie's retention baseline is the moment it is first tracked, as an episode's is (PHASE10 decision 12): a first
        // watch right after that counts even when it, not a run, triggers the first evaluation (whole-review chunk 1, P2 7).
        if (snapshot.MediaType == "movie" && entryBindings.Count == 0 && addedEntryBindings > 0 &&
            !await database.RetentionEvaluations.AnyAsync(evaluation => evaluation.TargetId == entry.Id, cancellationToken)
                .ConfigureAwait(false))
            database.RetentionEvaluations.Add(new RetentionEvaluation
            {
                EntryId = entry.Id,
                TargetId = entry.Id,
                State = RetentionEvaluationStates.Waiting,
                Reason = RetentionEvaluationReasons.WaitingForCompletion,
                BaselineAt = _clock.GetUtcNow().UtcDateTime,
                RequiresFreshCompletion = true
            });

        var playableRepresentations = snapshot.MediaType == "series"
            ? snapshot.Representations.Where(representation => snapshot.HasPlayableEpisode(representation.JellyfinItemId))
                .ToArray()
            : snapshot.Representations.Where(representation => representation.IsPlayable).ToArray();
        var selected = SelectRepresentation(entry.JellyfinItemId, playableRepresentations);

        var entryChanged = false;
        var episodeChanges = 0;
        if (selected is not null)
        {
            entryChanged = entry.JellyfinItemId != selected.NavigableItemId || entry.State != FileState.OnDisk;
            entry.JellyfinItemId = selected.NavigableItemId;
            entry.State = FileState.OnDisk;
        }

        if (snapshot.MediaType == "series")
        {
            var episodes = created
                ? []
                : await database.Episodes.Where(episode => episode.EntryId == entry.Id)
                    .ToListAsync(cancellationToken).ConfigureAwait(false);
            var trackedEpisodeIds = episodes.Select(episode => episode.Id).ToHashSet();
            var episodeBindings = created
                ? []
                : await database.EpisodeBindings.Where(binding => trackedEpisodeIds.Contains(binding.EpisodeId))
                    .ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var (observation, trackedId) in FindEpisodeConflicts(episodes, snapshot.Episodes))
            {
                skipped.TryAdd(observation.JellyfinItemId,
                    "A native episode is already bound to a different provider identity.");
                rebindable.TryAdd(observation.JellyfinItemId, (trackedId, observation));
            }

            var usable = snapshot.Episodes.Where(observation => !skipped.ContainsKey(observation.JellyfinItemId)).ToArray();
            var evaluatedEpisodes = created
                ? []
                : (await database.RetentionEvaluations.AsNoTracking()
                    .Where(evaluation => evaluation.EntryId == entry.Id && evaluation.EpisodeId != null)
                    .Select(evaluation => evaluation.TargetId).ToListAsync(cancellationToken).ConfigureAwait(false))
                .ToHashSet();
            var arrivals = new List<(Guid EpisodeId, string? MediaPath, bool InPlace)>();
            // The same for an episode's versions: a marked stub an earlier version bound to an episode loses its row.
            var stubBindings = 0;
            foreach (var stub in episodeBindings.Where(binding => !episodeIds.Contains(binding.JellyfinItemId) &&
                         Placeholders.PlaceholderStubCleanup.IsStubFile(binding.MediaPath)).ToArray())
            {
                database.EpisodeBindings.Remove(stub);
                episodeBindings.Remove(stub);
                await ForgetRepresentationEvidenceAsync(database, stub.EpisodeId, stub.JellyfinItemId, cancellationToken).ConfigureAwait(false);
                stubBindings++;
            }

            episodeChanges = stubBindings + ReconcileEpisodes(entry.Id, snapshot.TargetLibraryId, episodes, episodeBindings,
                usable, created, evaluatedEpisodes, arrivals);
            foreach (var arrived in arrivals.GroupBy(item => item.EpisodeId))
            {
                var episode = episodes.Single(candidate => candidate.Id == arrived.Key);
                await RestartForNewFileAsync(entry.Id, episode.Id,
                    $"S{episode.SeasonNumber:00}E{episode.EpisodeNumber:00}", arrived.Select(item => item.MediaPath), cancellationToken,
                    arrived.All(item => item.InPlace)).ConfigureAwait(false);
            }
            await RecordEpisodeConflictsAsync(entry.Id, usable, rebindable, skipped, cancellationToken)
                .ConfigureAwait(false);
        }

        if (!created && snapshot.MediaType == "movie" && arrivedMovieFiles.Count + replacedMovieFiles.Count > 0 &&
            await database.RetentionEvaluations.AnyAsync(evaluation => evaluation.TargetId == entry.Id, cancellationToken)
                .ConfigureAwait(false))
            await RestartForNewFileAsync(entry.Id, null, null, arrivedMovieFiles.Concat(replacedMovieFiles), cancellationToken,
                arrivedMovieFiles.Count == 0).ConfigureAwait(false);

        if (created)
        {
            database.History.Add(new HistoryRecord
            {
                EntryId = entry.Id,
                EventType = "backfilled",
                Summary = "Discovered in Jellyfin library"
            });
        }
        else if (entryChanged)
        {
            database.History.Add(new HistoryRecord
            {
                EntryId = entry.Id,
                EventType = "media_available",
                Summary = "Matched playable media in Jellyfin",
                Data = JsonSerializer.Serialize(new { jellyfinItemId = entry.JellyfinItemId })
            });
        }
        else if (entryBindingChanges > 0)
        {
            database.History.Add(new HistoryRecord
            {
                EntryId = entry.Id,
                EventType = "representations_reconciled",
                // A change that added none (a stub's or a stale row dropped, a row's structure updated) is no addition.
                Summary = addedEntryBindings > 0 ? "Recorded additional native media representations" : "Updated native media representations",
                Data = JsonSerializer.Serialize(new { addedRepresentations = addedEntryBindings, changedRepresentations = entryBindingChanges })
            });
        }
        else if (episodeChanges > 0)
        {
            database.History.Add(new HistoryRecord
            {
                EntryId = entry.Id,
                EventType = "episodes_reconciled",
                Summary = "Updated native episode bindings",
                Data = JsonSerializer.Serialize(new { changedEpisodes = episodeChanges })
            });
        }

        // A file newly bound to an episode (a scan or an import found a new episode of a known series) is an arrival too
        // (user decision 8; review 2026-10-08, P2 1): counted before the save, which turns every added binding unchanged.
        var addedEpisodeBindings = database.ChangeTracker.Entries<EpisodeBinding>().Count(binding => binding.State == EntityState.Added);
        try
        {
            await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException error) when (error.InnerException is SqliteException { SqliteErrorCode: 19 } && retryUniqueConflict)
        {
            database.ChangeTracker.Clear();
            return await ReconcileAsync(snapshot, false, cancellationToken).ConfigureAwait(false);
        }

        if (!created) await DetachOrphanVersionKeepsAsync([entry.Id], cancellationToken).ConfigureAwait(false);
        // A title new to the catalog, or a file of it newly bound — the title's own, or an episode's (a scan, an import): its
        // ratings are fetched within seconds when they are due (user decision 8). This only wakes the background fetcher.
        if (created || addedEntryBindings > 0 || addedEpisodeBindings > 0) ratingsFetch?.Arrived(entry.Id);

        return new(created ? ReconciliationOutcome.Created : entryChanged || entryBindingChanges > 0 || episodeChanges > 0 || deadBindingsRemoved > 0
            ? ReconciliationOutcome.Updated : ReconciliationOutcome.Unchanged, entry.Id, episodeChanges, null)
        {
            EpisodeDiagnostics = snapshot.Episodes.Where(observation => skipped.ContainsKey(observation.JellyfinItemId))
                .Select(observation => $"S{observation.SeasonNumber:00}E{observation.EpisodeNumber:00}: " +
                    skipped[observation.JellyfinItemId]).ToArray()
        };
    }

    /// <summary>
    /// Drops a binding whose Jellyfin item no longer exists when its file is the very file (device, inode and birth time) that an
    /// observed live representation of the same title already holds, and says so in History. Jellyfin 12 derives an item's id from
    /// its path, so moving a library (a new mount point for the same folder) makes new items and leaves the plugin's old rows
    /// pointing at ids Jellyfin answers 404 for. Because the file still exists, absence confirmation can never clear such a row, and
    /// it excluded the whole title from confirmation, counted as an extra version and offered a second Keep of one file. A row
    /// whose file is gone is left to absence confirmation, which proves it on the library's mounts, and a file that exists and
    /// matches no live representation stays: it may be the one Jellyfin has not reported yet. No file is touched, and no retention
    /// clock starts, moves or is reset: completion evidence read through the dead item moves to the live one, so the title keeps the
    /// schedule it had (the evaluator only counts evidence of bound items, and forgetting it would clear a running window).
    /// </summary>
    private async Task<int> RemoveDeadBindingsAsync(Guid entryId, IReadOnlyList<EntryBinding> entryBindings,
        NativeTitleSnapshot snapshot, IReadOnlySet<Guid> observedIds, CancellationToken cancellationToken)
    {
        if (library is null) return 0;
        var candidates = entryBindings.Where(binding => !observedIds.Contains(binding.JellyfinItemId) &&
            !string.IsNullOrEmpty(binding.MediaPath) && database.Entry(binding).State != EntityState.Deleted &&
            ItemIsGone(binding.JellyfinItemId)).ToArray();
        if (candidates.Length == 0) return 0;

        var liveFiles = new Dictionary<string, (Guid ItemId, string Fingerprint)>(StringComparer.Ordinal);
        foreach (var representation in snapshot.Representations)
            if (!string.IsNullOrEmpty(representation.MediaPath) && _files.TryInspect(representation.MediaPath, out var live))
                liveFiles.TryAdd(live.PhysicalIdentity, (representation.JellyfinItemId, live.FileFingerprint));

        var removed = 0;
        foreach (var dead in candidates)
        {
            if (!_files.TryInspect(dead.MediaPath!, out var present) ||
                !liveFiles.TryGetValue(present.PhysicalIdentity, out var heir)) continue;
            // A file rewritten in place since the row recorded it is the same inode with other content: its evidence is not the
            // new content's, so the row stays and the new file goes through the replacement path.
            if (dead.FileFingerprint is { Length: > 0 } recorded && !string.Equals(recorded, heir.Fingerprint, StringComparison.Ordinal))
                continue;
            var successor = heir.ItemId;
            database.EntryBindings.Remove(dead);
            await RepointRepresentationEvidenceAsync(database, entryId, dead.JellyfinItemId, successor, cancellationToken)
                .ConfigureAwait(false);
            database.History.Add(new HistoryRecord
            {
                EntryId = entryId,
                EventType = "dead_binding_removed",
                Summary = $"Forgot {Path.GetFileName(dead.MediaPath)}: Jellyfin no longer has the item it was recorded under, and the same file is bound again",
                Data = JsonSerializer.Serialize(new { jellyfinItemId = dead.JellyfinItemId, mediaPath = dead.MediaPath,
                    reason = "same_file_as_live_binding" })
            });
            removed++;
        }

        return removed;
    }

    /// <summary>Whether Jellyfin has no item with this id; a failed read, or no library to ask, says nothing, so it is not gone.</summary>
    private bool ItemIsGone(Guid itemId)
    {
        try
        {
            return library is not null && library.GetItemById(itemId) is null;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return false;
        }
    }

    /// <summary>
    /// Keeps one durable row per bound native episode whose provider identity disagrees with its tracked
    /// episode, so an administrator can rebind or keep it (P2.R9). A kept identity stops being reported
    /// until Jellyfin reports yet another identity; an agreeing observation resolves the row.
    /// </summary>
    private async Task RecordEpisodeConflictsAsync(
        Guid entryId,
        IReadOnlyList<NativeEpisodeSnapshot> usable,
        IReadOnlyDictionary<Guid, (Guid EpisodeId, NativeEpisodeSnapshot Observation)> rebindable,
        IDictionary<Guid, string> skipped,
        CancellationToken cancellationToken)
    {
        var nativeIds = usable.Select(observation => observation.JellyfinItemId).Concat(rebindable.Keys).ToHashSet();
        var existing = await database.EpisodeConflicts.Where(conflict => nativeIds.Contains(conflict.JellyfinItemId))
            .ToDictionaryAsync(conflict => conflict.JellyfinItemId, cancellationToken).ConfigureAwait(false);
        foreach (var observation in usable)
            if (existing.Remove(observation.JellyfinItemId, out var resolved))
                database.EpisodeConflicts.Remove(resolved);
        foreach (var (nativeId, (trackedId, observation)) in rebindable)
        {
            var observedTmdbId = observation.TmdbId.GetValueOrDefault();
            if (existing.TryGetValue(nativeId, out var row))
            {
                if (row.State == EpisodeConflictStates.Kept && row.ObservedTmdbId == observedTmdbId &&
                    row.EpisodeId == trackedId)
                {
                    // The administrator kept this identity; the binding stays and nothing is reported.
                    skipped[nativeId] = "kept";
                    continue;
                }

                row.EntryId = entryId;
                row.EpisodeId = trackedId;
                row.ObservedTmdbId = observedTmdbId;
                row.ObservedSeasonNumber = observation.SeasonNumber;
                row.ObservedEpisodeNumber = observation.EpisodeNumber;
                row.State = EpisodeConflictStates.Open;
                continue;
            }

            database.EpisodeConflicts.Add(new EpisodeConflict
            {
                EntryId = entryId,
                EpisodeId = trackedId,
                JellyfinItemId = nativeId,
                ObservedTmdbId = observedTmdbId,
                ObservedSeasonNumber = observation.SeasonNumber,
                ObservedEpisodeNumber = observation.EpisodeNumber,
                DetectedAt = _clock.GetUtcNow().UtcDateTime
            });
        }

        foreach (var kept in skipped.Where(pair => pair.Value == "kept").Select(pair => pair.Key).ToArray())
            skipped.Remove(kept);
    }

    /// <summary>
    /// Moves an entry whose library was re-created or renamed to the library where its native media now
    /// appears (P2.R7), keeping Keep, monitoring, retention state and history. A file-less entry for the
    /// same title in the new library is merged into it.
    /// </summary>
    private async Task RehomeOrphanedEntryAsync(
        NativeTitleSnapshot snapshot,
        IReadOnlySet<Guid> representationIds,
        CancellationToken cancellationToken)
    {
        var episodeIds = snapshot.Episodes.Select(episode => episode.JellyfinItemId).ToHashSet();
        var candidates = await database.Entries.AsNoTracking().Where(entry =>
                entry.MediaType == snapshot.MediaType && entry.TmdbId == snapshot.TmdbId &&
                entry.TargetLibraryId != snapshot.TargetLibraryId &&
                (entry.JellyfinItemId != null && representationIds.Contains(entry.JellyfinItemId.Value) ||
                 database.EntryBindings.Any(binding => binding.EntryId == entry.Id &&
                     representationIds.Contains(binding.JellyfinItemId)) ||
                 database.Episodes.Any(episode => episode.EntryId == entry.Id &&
                     database.EpisodeBindings.Any(binding => binding.EpisodeId == episode.Id &&
                         episodeIds.Contains(binding.JellyfinItemId)))))
            .Select(entry => new { entry.Id, entry.TargetLibraryId })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var orphan = candidates.FirstOrDefault(candidate =>
            candidate.TargetLibraryId is not { } libraryId || !IsLiveLibrary(libraryId));
        if (orphan is null) return;

        // The destination library's lease is already held, so the orphan's library is taken out of order: only with a bounded
        // wait. A writer holding that library and waiting for the destination (retention recovery takes libraries in order)
        // would otherwise deadlock with this; when the wait runs out the move is left for the next reconciliation (final
        // review, finding 2).
        IAsyncDisposable? oldLease = null;
        if (orphan.TargetLibraryId is { } oldLibrary && oldLibrary != snapshot.TargetLibraryId)
        {
            oldLease = await libraryLock.TryAcquireAsync(oldLibrary, OrphanLibraryWait, cancellationToken).ConfigureAwait(false);
            if (oldLease is null) return;
        }

        await using var heldOldLease = oldLease;
        // The whole move is one transaction: the merged policy, the moved and merged episodes, their records, the fresh grace
        // and the wanted entry's removal commit together or not at all, so an interrupted move is simply done again from
        // the start and a grace restart can never be lost between two saves (Codex delta review 3, P1).
        await using var transaction = database.Database.CurrentTransaction is null
            ? await database.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false)
            : null;
        var entry = await database.Entries.SingleOrDefaultAsync(candidate => candidate.Id == orphan.Id, cancellationToken)
            .ConfigureAwait(false);
        if (entry is null || entry.TargetLibraryId == snapshot.TargetLibraryId) return;
        var previousLibrary = entry.TargetLibraryId;

        var existing = await database.Entries.SingleOrDefaultAsync(candidate => candidate.MediaType == snapshot.MediaType &&
            candidate.TmdbId == snapshot.TmdbId && candidate.TargetLibraryId == snapshot.TargetLibraryId,
            cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            // Only a file-less wanted entry can be merged; one with its own media stays a conflict.
            if (await database.EntryBindings.AnyAsync(binding => binding.EntryId == existing.Id, cancellationToken)
                    .ConfigureAwait(false) ||
                await database.Episodes.AnyAsync(episode => episode.EntryId == existing.Id &&
                    database.EpisodeBindings.Any(binding => binding.EpisodeId == episode.Id), cancellationToken)
                    .ConfigureAwait(false))
                return;
            // The wanted entry's settings and retention protections carry over conservatively before it goes, its evaluations
            // with it (P3.T13, PHASE10 Q4; Codex re-review P1-b, P2-d).
            var mergedAt = _clock.GetUtcNow().UtcDateTime;
            var seriesWindowGrew = await RetentionProtectionTransfer.CarryEntryAsync(database, entry, existing, mergedAt, cancellationToken)
                .ConfigureAwait(false);
            var trackedEpisodes = await database.Episodes.Where(episode => episode.EntryId == entry.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            var moved = new List<Guid>();
            foreach (var wanted in await database.Episodes.Where(episode => episode.EntryId == existing.Id)
                         .ToListAsync(cancellationToken).ConfigureAwait(false))
            {
                // A TMDB episode matches its TMDB id; a position-identity row (TMDB id 0) matches its season and number only,
                // never every other position row (whole-review P1 3).
                var survivor = trackedEpisodes.FirstOrDefault(tracked => wanted.TmdbId > 0
                    ? tracked.TmdbId == wanted.TmdbId
                    : tracked.TmdbId == 0 && tracked.SeasonNumber == wanted.SeasonNumber &&
                      tracked.EpisodeNumber == wanted.EpisodeNumber);
                if (survivor is null)
                {
                    wanted.EntryId = entry.Id;
                    moved.Add(wanted.Id);
                    continue;
                }

                await RetentionProtectionTransfer.CarryEpisodeAsync(database, entry, survivor, wanted, mergedAt, cancellationToken)
                    .ConfigureAwait(false);
                await DuplicateRecordTransfer.MoveEpisodeAsync(database, wanted.Id, survivor.Id, cancellationToken).ConfigureAwait(false);
                database.Episodes.Remove(wanted);
            }

            // A moved episode's evaluation moves with it; left on the wanted entry it would go with that entry's removal.
            foreach (var evaluation in await database.RetentionEvaluations.Where(evaluation => evaluation.EpisodeId != null &&
                             moved.Contains(evaluation.EpisodeId.Value))
                         .ToListAsync(cancellationToken).ConfigureAwait(false))
                evaluation.EntryId = entry.Id;
            await DuplicateRecordTransfer.MoveEntryAsync(database, existing.Id, entry.Id, cancellationToken).ConfigureAwait(false);
            foreach (var record in await database.History.Where(history => history.EntryId == existing.Id)
                         .ToListAsync(cancellationToken).ConfigureAwait(false))
                record.EntryId = entry.Id;
            // The wanted entry's rows move first so its removal cannot cascade them away.
            await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            // A longer series window taken from the wanted entry gives every episode that follows it a fresh grace, moved
            // episodes and episodes without a file of their own included (Codex delta review 1, P1).
            if (seriesWindowGrew)
            {
                await RetentionProtectionTransfer.RestartFollowingEpisodesAsync(database, entry, mergedAt, cancellationToken)
                    .ConfigureAwait(false);
                await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            database.Entries.Remove(existing);
        }

        entry.TargetLibraryId = snapshot.TargetLibraryId;
        foreach (var binding in await database.EntryBindings.Where(binding => binding.EntryId == entry.Id)
                     .ToListAsync(cancellationToken).ConfigureAwait(false))
            binding.TargetLibraryId = snapshot.TargetLibraryId;
        foreach (var binding in await (from episodeBinding in database.EpisodeBindings
                     join episode in database.Episodes on episodeBinding.EpisodeId equals episode.Id
                     where episode.EntryId == entry.Id
                     select episodeBinding).ToListAsync(cancellationToken).ConfigureAwait(false))
            binding.TargetLibraryId = snapshot.TargetLibraryId;
        database.History.Add(new HistoryRecord
        {
            EntryId = entry.Id,
            EventType = "library_moved",
            Summary = "Moved to the library where its media now appears",
            Data = JsonSerializer.Serialize(new { fromLibraryId = previousLibrary, toLibraryId = snapshot.TargetLibraryId,
                mergedEntryId = existing?.Id })
        });
        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        database.ChangeTracker.Clear();
    }

    private HashSet<Guid>? _liveLibraries;

    /// <summary>Checks the configured movie and TV libraries, read only when an ownership question arises.</summary>
    private bool IsLiveLibrary(Guid libraryId)
    {
        if (library is null) return true;
        _liveLibraries ??= library.GetVirtualFolders()
            .Select(folder => Guid.TryParse(folder.ItemId, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty).ToHashSet();
        return _liveLibraries.Contains(libraryId);
    }

    /// <summary>
    /// Chooses the native item the entry points at. Only a title can be opened, so a further media source of one
    /// (P6.M6) is represented here by the title that owns it, never by its own identity.
    /// </summary>
    private static NativeRepresentation? SelectRepresentation(Guid? currentId, IReadOnlyList<NativeRepresentation> candidates)
    {
        var titles = candidates.Where(candidate => candidate.OwnerItemId is null).ToArray();
        return titles.FirstOrDefault(candidate => candidate.JellyfinItemId == currentId) ??
            titles.OrderBy(candidate => candidate.JellyfinItemId == candidate.VersionGroupId ? 0 : 1)
                .ThenBy(candidate => candidate.VersionGroupId ?? candidate.JellyfinItemId)
                .ThenBy(candidate => candidate.JellyfinItemId).FirstOrDefault() ??
            // A title whose only playable media is a further media source still opens through that title.
            candidates.FirstOrDefault(candidate => candidate.NavigableItemId == currentId) ??
            candidates.OrderBy(candidate => candidate.VersionGroupId ?? candidate.JellyfinItemId)
                .ThenBy(candidate => candidate.JellyfinItemId).FirstOrDefault();
    }

    private static IEnumerable<(NativeEpisodeSnapshot Observation, string Detail)> FindObservationConflicts(
        IReadOnlyList<NativeEpisodeSnapshot> observations)
    {
        foreach (var group in observations.Where(observation => observation.TmdbId is > 0)
                     .GroupBy(observation => (observation.SeasonNumber, observation.EpisodeNumber))
                     .Where(group => group.Select(observation => observation.TmdbId).Distinct().Skip(1).Any()))
            foreach (var observation in group)
                yield return (observation,
                    "Explicit episode provider identities conflict at the same season and episode position.");
        foreach (var group in observations.Where(observation => observation.TmdbId is > 0)
                     .GroupBy(observation => observation.TmdbId)
                     .Where(group => group.Select(observation => (observation.SeasonNumber, observation.EpisodeNumber))
                         .Distinct().Skip(1).Any()))
            foreach (var observation in group)
                yield return (observation,
                    "Copies of one episode provider identity disagree about its season and episode position.");
    }

    private static IEnumerable<DurableEpisodeConflict> FindDurableEpisodeConflicts(
        NativeTitleSnapshot snapshot,
        IEnumerable<ExistingEpisodeBinding> bindings,
        IReadOnlySet<(Guid EntryId, int TmdbId)> heldTmdbIds)
    {
        var byNativeId = bindings.GroupBy(binding => binding.JellyfinItemId).ToDictionary(group => group.Key, group => group.First());
        foreach (var observation in snapshot.Episodes)
        {
            if (!byNativeId.TryGetValue(observation.JellyfinItemId, out var binding))
                continue;
            if (binding.MediaType != snapshot.MediaType || binding.EntryTmdbId != snapshot.TmdbId ||
                binding.EntryLibraryId != snapshot.TargetLibraryId ||
                binding.BindingLibraryId != Guid.Empty && binding.BindingLibraryId != snapshot.TargetLibraryId ||
                binding.SeriesItemId != Guid.Empty && binding.SeriesItemId != observation.SeriesItemId)
            {
                yield return new(observation, "A native episode is already bound to a different catalog identity.", null);
                continue;
            }

            // A position-identity episode at the same position adopts a TMDB id its native episode gained (P10.E1).
            if (IsAdoptable(binding.EpisodeTmdbId, binding.SeasonNumber, binding.EpisodeNumber, observation) &&
                !heldTmdbIds.Contains((binding.EntryId, observation.TmdbId!.Value)))
                continue;

            // TMDB is identity: a changed position with the same provider id is renumbering, not a conflict.
            if (observation.TmdbId is > 0 && binding.EpisodeTmdbId != observation.TmdbId)
                yield return new(observation, "A native episode is already bound to a different provider identity.",
                    binding.EpisodeId);
            else if (observation.TmdbId is not > 0 &&
                     (binding.SeasonNumber != observation.SeasonNumber || binding.EpisodeNumber != observation.EpisodeNumber))
                yield return new(observation, "A native episode without a provider identity changed position.", null);
        }
    }

    private static IEnumerable<(NativeEpisodeSnapshot Observation, Guid TrackedEpisodeId)> FindEpisodeConflicts(
        IReadOnlyList<Episode> episodes, IReadOnlyList<NativeEpisodeSnapshot> observations)
    {
        var trackedByNativeId = episodes.Where(episode => episode.JellyfinItemId.HasValue)
            .GroupBy(episode => episode.JellyfinItemId!.Value).ToDictionary(group => group.Key, group => group.First());
        var trackedTmdbIds = episodes.Where(episode => !episode.IsPositionIdentity).Select(episode => episode.TmdbId).ToHashSet();
        foreach (var observation in observations.Where(observation => observation.TmdbId is > 0))
            if (trackedByNativeId.TryGetValue(observation.JellyfinItemId, out var bound) && bound.TmdbId != observation.TmdbId &&
                !(IsAdoptable(bound.TmdbId, bound.SeasonNumber, bound.EpisodeNumber, observation) &&
                  !trackedTmdbIds.Contains(observation.TmdbId!.Value)))
                yield return (observation, bound.Id);
    }

    /// <summary>
    /// Whether a position-identity episode (TMDB id zero, P10.E1) may take the TMDB id its native episode now reports:
    /// only at the very same season and episode, so a renumbered native episode is never folded into another one.
    /// </summary>
    private static bool IsAdoptable(int trackedTmdbId, int seasonNumber, int episodeNumber, NativeEpisodeSnapshot observation) =>
        trackedTmdbId <= 0 && observation.TmdbId is > 0 &&
        observation.SeasonNumber == seasonNumber && observation.EpisodeNumber == episodeNumber;

    private int ReconcileEpisodes(
        Guid entryId,
        Guid targetLibraryId,
        IReadOnlyList<Episode> episodes,
        IReadOnlyList<EpisodeBinding> episodeBindings,
        IReadOnlyList<NativeEpisodeSnapshot> observations,
        bool backfilled,
        IReadOnlySet<Guid> evaluatedEpisodes,
        ICollection<(Guid EpisodeId, string? MediaPath, bool InPlace)> arrivals)
    {
        var changedEpisodeIds = new HashSet<Guid>();
        // The air dates of the TMDB episodes the series lists, to tell a daily show's neighbours apart (RET3-R5).
        var listedAirDates = episodes.Where(episode => !episode.IsPositionIdentity).Select(episode => episode.AirDate).ToArray();
        var boundBefore = episodeBindings.Select(binding => binding.EpisodeId).ToHashSet();
        var pathsBefore = episodeBindings.GroupBy(binding => binding.EpisodeId).ToDictionary(group => group.Key,
            group => group.Select(binding => binding.MediaPath).ToHashSet(StringComparer.Ordinal));
        var knownBindings = episodeBindings.ToDictionary(binding => binding.JellyfinItemId);

        // A native episode that gained a TMDB id (the library switched scraper) keeps its position-identity row, which
        // takes the id, rather than leaving the row behind and tracking the same file twice (P10.E1).
        var heldTmdbIds = episodes.Where(episode => !episode.IsPositionIdentity).Select(episode => episode.TmdbId).ToHashSet();
        foreach (var episode in episodes.Where(episode => episode.IsPositionIdentity))
        {
            var gained = observations.Where(observation => knownBindings.TryGetValue(observation.JellyfinItemId, out var bound) &&
                    bound.EpisodeId == episode.Id && IsAdoptable(episode.TmdbId, episode.SeasonNumber, episode.EpisodeNumber, observation))
                .Select(observation => observation.TmdbId!.Value).Distinct().ToArray();
            if (gained.Length != 1 || !heldTmdbIds.Add(gained[0])) continue;
            episode.TmdbId = gained[0];
            changedEpisodeIds.Add(episode.Id);
        }

        foreach (var episode in episodes)
        {
            var allCandidates = observations.Where(observation => observation.TmdbId == episode.TmdbId).ToArray();
            if (allCandidates.Length == 0)
            {
                allCandidates = observations.Where(observation => observation.TmdbId is null &&
                    observation.SeasonNumber == episode.SeasonNumber && observation.EpisodeNumber == episode.EpisodeNumber).ToArray();
            }

            // One native episode belongs to one tracked episode: a copy another row already binds is never claimed by
            // position here as well (P10.E1).
            allCandidates = allCandidates.Where(candidate => !knownBindings.TryGetValue(candidate.JellyfinItemId, out var owner) ||
                owner.EpisodeId == episode.Id).ToArray();
            foreach (var candidate in allCandidates)
            {
                // A TMDB-identified episode that takes a file by its number only has not verified that the file is that
                // episode (RET2-R3); the native episode's own TMDB id, or its title or air date, confirms it.
                var unverified = !episode.IsPositionIdentity && candidate.TmdbId != episode.TmdbId &&
                    !EpisodeIdentityEvidence.Agrees(candidate.Title, candidate.AirDate, episode.Title, episode.AirDate, listedAirDates);
                var fingerprint = Fingerprint(candidate.MediaPath);
                if (knownBindings.TryGetValue(candidate.JellyfinItemId, out var existingBinding))
                {
                    existingBinding.IdentityUnverified = unverified;
                    // The same path now holds other bytes: a new file for retention, like any arrival (RET3-R3).
                    if (existingBinding.EpisodeId == episode.Id &&
                        ReplacedInPlace(existingBinding.MediaPath, existingBinding.FileFingerprint, candidate.MediaPath, fingerprint))
                        arrivals.Add((episode.Id, candidate.MediaPath, true));
                    if (fingerprint is not null) existingBinding.FileFingerprint = fingerprint;
                    // A version that became the main episode, or the reverse, keeps its binding and clock (V1, C6).
                    var structuralChange = existingBinding.SeriesItemId != candidate.SeriesItemId ||
                        existingBinding.TargetLibraryId != targetLibraryId || existingBinding.OwnerItemId != candidate.OwnerItemId;
                    if (structuralChange ||
                        existingBinding.MediaPath != candidate.MediaPath ||
                        existingBinding.StorageIdentity != candidate.StorageIdentity)
                    {
                        existingBinding.SeriesItemId = candidate.SeriesItemId;
                        existingBinding.OwnerItemId = candidate.OwnerItemId;
                        existingBinding.TargetLibraryId = targetLibraryId;
                        existingBinding.MediaPath = candidate.MediaPath;
                        existingBinding.StorageIdentity = candidate.StorageIdentity;
                        if (structuralChange) changedEpisodeIds.Add(episode.Id);
                    }

                    continue;
                }

                var newBinding = new EpisodeBinding
                {
                    EpisodeId = episode.Id,
                    JellyfinItemId = candidate.JellyfinItemId,
                    SeriesItemId = candidate.SeriesItemId,
                    OwnerItemId = candidate.OwnerItemId,
                    TargetLibraryId = targetLibraryId,
                    MediaPath = candidate.MediaPath,
                    StorageIdentity = candidate.StorageIdentity,
                    IdentityUnverified = unverified,
                    FileFingerprint = fingerprint
                };
                database.EpisodeBindings.Add(newBinding);
                knownBindings.Add(candidate.JellyfinItemId, newBinding);
                changedEpisodeIds.Add(episode.Id);
                // A file an episode that retention already tracks did not have before (RET2-R1).
                if ((boundBefore.Contains(episode.Id) || evaluatedEpisodes.Contains(episode.Id)) &&
                    !(pathsBefore.TryGetValue(episode.Id, out var paths) && paths.Contains(candidate.MediaPath)))
                    arrivals.Add((episode.Id, candidate.MediaPath, false));
            }

            // The episode points at the item a user opens: a main episode, never one of its further versions (V1).
            var candidates = allCandidates.Where(observation => observation.IsPlayable).ToArray();
            if (candidates.Any(candidate => candidate.OwnerItemId is null))
                candidates = candidates.Where(candidate => candidate.OwnerItemId is null).ToArray();
            if (candidates.Length > 0)
            {
                var selected = candidates.FirstOrDefault(candidate => candidate.JellyfinItemId == episode.JellyfinItemId) ??
                    candidates.OrderBy(candidate => candidate.JellyfinItemId).First();
                var becameAvailable = episode.State != FileState.OnDisk || !episode.JellyfinItemId.HasValue;
                if (episode.JellyfinItemId != selected.JellyfinItemId || episode.State != FileState.OnDisk)
                {
                    episode.JellyfinItemId = selected.JellyfinItemId;
                    episode.State = FileState.OnDisk;
                    changedEpisodeIds.Add(episode.Id);
                    if (!backfilled && becameAvailable)
                    {
                        database.History.Add(new HistoryRecord
                        {
                            EntryId = entryId,
                            EventType = "episode_media_available",
                            Summary = $"S{episode.SeasonNumber:00}E{episode.EpisodeNumber:00} matched playable media in Jellyfin",
                            Data = JsonSerializer.Serialize(new { episodeId = episode.Id, tmdbId = episode.TmdbId,
                                episode.SeasonNumber, episode.EpisodeNumber,
                                jellyfinItemId = selected.JellyfinItemId })
                        });
                    }
                }
            }

            // A position-identity episode takes its display metadata from the native episodes at its position (P10.E1).
            var providerCandidate = allCandidates.Where(candidate => candidate.TmdbId is > 0 || episode.IsPositionIdentity)
                .OrderBy(candidate => candidate.JellyfinItemId).FirstOrDefault();
            if (providerCandidate is not null && UpdateEpisodeMetadata(episode, providerCandidate))
                changedEpisodeIds.Add(episode.Id);
        }

        // An S01E01-E02 file also makes the following tracked episodes available. They have no binding of
        // their own, because one native item binds one episode; retention blocks such files (P3.T16).
        foreach (var observation in observations.Where(observation => observation.IsPlayable &&
                     observation.EpisodeNumberEnd > observation.EpisodeNumber))
        {
            for (var number = observation.EpisodeNumber + 1; number <= observation.EpisodeNumberEnd; number++)
            {
                var covered = episodes.FirstOrDefault(episode => episode.SeasonNumber == observation.SeasonNumber &&
                    episode.EpisodeNumber == number);
                if (covered is null || covered.JellyfinItemId == observation.JellyfinItemId ||
                    knownBindings.Values.Any(binding => binding.EpisodeId == covered.Id)) continue;
                var becameAvailable = covered.State != FileState.OnDisk || !covered.JellyfinItemId.HasValue;
                covered.JellyfinItemId = observation.JellyfinItemId;
                covered.State = FileState.OnDisk;
                changedEpisodeIds.Add(covered.Id);
                if (!backfilled && becameAvailable)
                    database.History.Add(new HistoryRecord
                    {
                        EntryId = entryId,
                        EventType = "episode_media_available",
                        Summary = $"S{covered.SeasonNumber:00}E{covered.EpisodeNumber:00} is part of a multi-episode file in Jellyfin",
                        Data = JsonSerializer.Serialize(new { episodeId = covered.Id, tmdbId = covered.TmdbId,
                            covered.SeasonNumber, covered.EpisodeNumber, jellyfinItemId = observation.JellyfinItemId })
                    });
            }
        }

        var trackedProviderIds = episodes.Select(episode => episode.TmdbId).ToHashSet();
        var createdProviderPositions = new List<(int SeasonNumber, int EpisodeNumber)>();
        foreach (var providerGroup in observations.Where(observation => observation.TmdbId is > 0 &&
                     !trackedProviderIds.Contains(observation.TmdbId.Value)).GroupBy(observation => observation.TmdbId!.Value))
        {
            var representative = providerGroup.OrderBy(observation => observation.JellyfinItemId).First();
            // A position-identity episode already holds this position (P10.E1). Another copy there is not folded into
            // it, and a second row cannot take the position (older databases keep that index unique): the copy stays
            // untracked until the position row adopts the TMDB id through its own native episode or a Refresh.
            if (episodes.Any(episode => episode.IsPositionIdentity && episode.SeasonNumber == representative.SeasonNumber &&
                    episode.EpisodeNumber == representative.EpisodeNumber))
                continue;
            var playable = providerGroup.Where(observation => observation.IsPlayable)
                .OrderBy(observation => observation.OwnerItemId is null ? 0 : 1).ThenBy(observation => observation.JellyfinItemId)
                .FirstOrDefault();
            var newEpisode = new Episode
            {
                EntryId = entryId,
                TmdbId = providerGroup.Key,
                SeasonNumber = representative.SeasonNumber,
                EpisodeNumber = representative.EpisodeNumber,
                Title = representative.Title ?? string.Empty,
                Overview = representative.Overview,
                StillPath = representative.StillPath,
                AirDate = representative.AirDate,
                RuntimeMinutes = representative.RuntimeMinutes,
                Monitored = !backfilled,
                JellyfinItemId = playable?.JellyfinItemId,
                State = playable is null ? FileState.None : FileState.OnDisk
            };
            database.Episodes.Add(newEpisode);
            foreach (var observation in providerGroup)
            {
                var binding = new EpisodeBinding
                {
                    EpisodeId = newEpisode.Id,
                    JellyfinItemId = observation.JellyfinItemId,
                    SeriesItemId = observation.SeriesItemId,
                    OwnerItemId = observation.OwnerItemId,
                    TargetLibraryId = targetLibraryId,
                    MediaPath = observation.MediaPath,
                    StorageIdentity = observation.StorageIdentity,
                    FileFingerprint = Fingerprint(observation.MediaPath)
                };
                database.EpisodeBindings.Add(binding);
                knownBindings.Add(observation.JellyfinItemId, binding);
            }

            changedEpisodeIds.Add(newEpisode.Id);
            createdProviderPositions.Add((newEpisode.SeasonNumber, newEpisode.EpisodeNumber));
        }

        // A numbered native episode without a TMDB id is tracked by its position (P10.E1). Libraries scraped from TVDB
        // carry no TMDB episode ids at all, and without this row the episode could have no retention, Keep or detail of
        // its own. A row is created only where no tracked episode of this entry holds that position already, so an
        // unclaimed copy is never folded into an episode that might differ; every copy at a new position becomes a
        // version of the one row. Discovered, not wanted: the row is not monitored.
        var trackedPositions = episodes.Select(episode => (episode.SeasonNumber, episode.EpisodeNumber))
            .Concat(createdProviderPositions).ToHashSet();
        foreach (var positionGroup in observations.Where(observation => observation.TmdbId is null &&
                         !knownBindings.ContainsKey(observation.JellyfinItemId))
                     .GroupBy(observation => (observation.SeasonNumber, observation.EpisodeNumber))
                     .Where(group => !trackedPositions.Contains(group.Key)))
        {
            var representative = positionGroup.OrderBy(observation => observation.JellyfinItemId).First();
            var playable = positionGroup.Where(observation => observation.IsPlayable)
                .OrderBy(observation => observation.OwnerItemId is null ? 0 : 1).ThenBy(observation => observation.JellyfinItemId)
                .FirstOrDefault();
            var positionEpisode = new Episode
            {
                EntryId = entryId,
                TmdbId = 0,
                SeasonNumber = positionGroup.Key.SeasonNumber,
                EpisodeNumber = positionGroup.Key.EpisodeNumber,
                Title = representative.Title ?? string.Empty,
                Overview = representative.Overview,
                AirDate = representative.AirDate,
                RuntimeMinutes = representative.RuntimeMinutes,
                Monitored = false,
                JellyfinItemId = playable?.JellyfinItemId,
                State = playable is null ? FileState.None : FileState.OnDisk
            };
            database.Episodes.Add(positionEpisode);
            foreach (var observation in positionGroup)
            {
                var binding = new EpisodeBinding
                {
                    EpisodeId = positionEpisode.Id,
                    JellyfinItemId = observation.JellyfinItemId,
                    SeriesItemId = observation.SeriesItemId,
                    OwnerItemId = observation.OwnerItemId,
                    TargetLibraryId = targetLibraryId,
                    MediaPath = observation.MediaPath,
                    StorageIdentity = observation.StorageIdentity,
                    FileFingerprint = Fingerprint(observation.MediaPath)
                };
                database.EpisodeBindings.Add(binding);
                knownBindings.Add(observation.JellyfinItemId, binding);
            }

            trackedPositions.Add(positionGroup.Key);
            changedEpisodeIds.Add(positionEpisode.Id);
        }

        // A position-tracked file holding several episodes (S01E07-E08) also gets a row for each episode it covers that no
        // row holds yet (RET2-R7): without one the covered episode has no page, Keep or window of its own, and a later Add
        // would create a monitored TMDB row there. The row points at the covering file and has no binding of its own, like
        // the covered rows above; the file stays one unit that retention reclaims only when every covered episode is due.
        foreach (var observation in observations.Where(observation => observation.IsPlayable && observation.TmdbId is null &&
                     observation.EpisodeNumberEnd > observation.EpisodeNumber &&
                     knownBindings.ContainsKey(observation.JellyfinItemId)))
        {
            for (var number = observation.EpisodeNumber + 1; number <= observation.EpisodeNumberEnd; number++)
            {
                if (!trackedPositions.Add((observation.SeasonNumber, number))) continue;
                var covered = new Episode
                {
                    EntryId = entryId,
                    TmdbId = 0,
                    SeasonNumber = observation.SeasonNumber,
                    EpisodeNumber = number,
                    Title = observation.Title ?? string.Empty,
                    Monitored = false,
                    JellyfinItemId = observation.JellyfinItemId,
                    State = FileState.OnDisk
                };
                database.Episodes.Add(covered);
                changedEpisodeIds.Add(covered.Id);
            }
        }

        // An episode's retention baseline is the moment it gains its first representation (P10.E1): only a completion
        // after it counts, whether the user plays the episode or just marks it played, and a watched state Jellyfin
        // already held for the file does not. Episodes evaluated before keep their evaluation untouched.
        var now = _clock.GetUtcNow().UtcDateTime;
        foreach (var episodeId in knownBindings.Values.Select(binding => binding.EpisodeId).Distinct()
                     .Where(episodeId => !boundBefore.Contains(episodeId) && !evaluatedEpisodes.Contains(episodeId)))
        {
            database.RetentionEvaluations.Add(new RetentionEvaluation
            {
                EntryId = entryId,
                EpisodeId = episodeId,
                TargetId = episodeId,
                State = RetentionEvaluationStates.Waiting,
                Reason = RetentionEvaluationReasons.WaitingForCompletion,
                BaselineAt = now,
                RequiresFreshCompletion = true
            });
        }

        return changedEpisodeIds.Count;
    }

    private static bool UpdateEpisodeMetadata(Episode episode, NativeEpisodeSnapshot observation)
    {
        var changed = false;
        if (episode.SeasonNumber != observation.SeasonNumber)
        {
            episode.SeasonNumber = observation.SeasonNumber;
            changed = true;
        }

        if (episode.EpisodeNumber != observation.EpisodeNumber)
        {
            episode.EpisodeNumber = observation.EpisodeNumber;
            changed = true;
        }

        changed |= AssignIfPresent(observation.Title, episode.Title, value => episode.Title = value);
        changed |= AssignIfPresent(observation.Overview, episode.Overview, value => episode.Overview = value);
        changed |= AssignIfPresent(observation.StillPath, episode.StillPath, value => episode.StillPath = value);
        if (observation.AirDate.HasValue && episode.AirDate != observation.AirDate)
        {
            episode.AirDate = observation.AirDate;
            changed = true;
        }

        if (observation.RuntimeMinutes.HasValue && episode.RuntimeMinutes != observation.RuntimeMinutes)
        {
            episode.RuntimeMinutes = observation.RuntimeMinutes;
            changed = true;
        }

        return changed;
    }

    private static bool AssignIfPresent(string? value, string? current, Action<string> assign)
    {
        if (value is null || value == current)
            return false;
        assign(value);
        return true;
    }
}

/// <summary>A complete positive observation of one native title and its known copies.</summary>
public sealed record NativeTitleSnapshot(string MediaType, int? TmdbId, Guid TargetLibraryId, string Title,
    int? Year, string? ImdbId, string? Overview, string? PosterPath, string? MetadataJson,
    IReadOnlyList<NativeRepresentation> Representations, IReadOnlyList<NativeEpisodeSnapshot> Episodes,
    DateTime? DateCreated = null)
{
    /// <summary>The effective native parental rating of the representative item (P3.T15).</summary>
    public string? NativeRating { get; init; }

    /// <summary>The native tags of the representative item (P3.T15).</summary>
    public IReadOnlyList<string>? NativeTags { get; init; }

    /// <summary>Native episodes left out of matching because they have no season and episode number (P2.R6).</summary>
    public IReadOnlyList<SkippedNativeEpisode> SkippedEpisodes { get; init; } = [];

    /// <summary>How many of the series' episodes are the plugin's placeholders, which are never matched (P1.FU24, P1.FU26).</summary>
    public int PlaceholderEpisodes { get; init; }

    /// <summary>Returns true when a series copy has at least one playable episode, numbered or not.</summary>
    public bool HasPlayableEpisode(Guid seriesItemId) =>
        Episodes.Any(episode => episode.SeriesItemId == seriesItemId && episode.IsPlayable) ||
        SkippedEpisodes.Any(episode => episode.SeriesItemId == seriesItemId && episode.IsPlayable);
}

/// <summary>One native movie or series representation: a title, or one further media source of one.</summary>
/// <param name="JellyfinItemId">The native item behind this media source.</param>
/// <param name="TargetLibraryId">The library the observation came from.</param>
/// <param name="IsPlayable">Whether the representation has media.</param>
/// <param name="VersionGroupId">Jellyfin's primary version identity for the group this belongs to.</param>
/// <param name="MediaPath">The file this media source plays.</param>
/// <param name="StorageIdentity">The mount identity observed for that file.</param>
/// <param name="OwnerItemId">
/// The navigable title this is a further media source of, or null when the representation is that title itself (P6.M6).
/// </param>
public sealed record NativeRepresentation(Guid JellyfinItemId, Guid TargetLibraryId, bool IsPlayable,
    Guid? VersionGroupId = null, string? MediaPath = null, string? StorageIdentity = null, Guid? OwnerItemId = null)
{
    /// <summary>The native item a user opens to play this representation.</summary>
    public Guid NavigableItemId => OwnerItemId ?? JellyfinItemId;
}

/// <summary>One playable or unavailable native episode observation.</summary>
/// <remarks>
/// <see cref="OwnerItemId"/> names the main episode when this is one of its further versions (V1): Jellyfin 12 groups the
/// files of one episode in one folder, plays them from the main episode and hides the others from queries.
/// </remarks>
public sealed record NativeEpisodeSnapshot(Guid JellyfinItemId, Guid SeriesItemId, int? TmdbId,
    int SeasonNumber, int EpisodeNumber, bool IsPlayable, string? Title = null, string? Overview = null,
    string? StillPath = null, DateTime? AirDate = null, int? RuntimeMinutes = null,
    string? MediaPath = null, string? StorageIdentity = null, int? EpisodeNumberEnd = null, Guid? OwnerItemId = null);

/// <summary>A complete successful observation used to remove stale native bindings for one available library.</summary>
/// <remarks>Protected identities belong to titles that failed, conflicted or lost their provider identity.</remarks>
internal sealed record ConfirmedLibrarySnapshot(Guid LibraryId, IReadOnlyList<string> LibraryLocations,
    IReadOnlySet<Guid> TitleIds, IReadOnlySet<Guid> PlayableTitleIds, IReadOnlySet<Guid> EpisodeIds,
    IReadOnlySet<Guid> PlayableEpisodeIds, IReadOnlySet<Guid> ProtectedNativeIds,
    IReadOnlySet<int> ProtectedTmdbIds, IReadOnlySet<Guid> ProtectedEntryIds);

internal sealed record AbsenceConfirmationResult(int MissingItems, bool IsComplete, string? Detail,
    int ExcludedTitles = 0, IReadOnlyList<ExcludedTitle>? UnverifiedTitles = null);

/// <summary>
/// What Jellyfin removed, as the plugin captured it when the removal was announced: native item ids (a movie, a series, an
/// episode) and paths (a file, or a season or series folder whose every binding below it is meant). The ids and the paths
/// name bindings; the files decide.
/// </summary>
public sealed record RemovedScope(IReadOnlyList<Guid> ItemIds, IReadOnlyList<string> Paths);

/// <summary>The titles a scoped absence confirmation changed, how many bindings it cleared and titles it could not prove.</summary>
public sealed record ScopeAbsenceResult(IReadOnlySet<Guid> EntryIds, int RemovedBindings, int MissingItems,
    IReadOnlyList<ExcludedTitle> Unverified);

/// <summary>A title whose absent media could not be proven gone, so it kept its bindings and state.</summary>
public sealed record ExcludedTitle(Guid EntryId, string Title, string Detail);

/// <summary>The durable effect of one reconciliation operation.</summary>
public sealed record ReconciliationResult(ReconciliationOutcome Outcome, Guid? EntryId, int ChangedEpisodes, string? Detail)
{
    /// <summary>Episodes skipped because their identity disagrees, one line each (P2.R9).</summary>
    public IReadOnlyList<string> EpisodeDiagnostics { get; init; } = [];
}

/// <summary>Stable reconciliation outcomes used by backfill progress reporting.</summary>
public enum ReconciliationOutcome
{
    /// <summary>A new catalog row was backfilled.</summary>
    Created,
    /// <summary>An existing row or episode binding changed.</summary>
    Updated,
    /// <summary>The observation already matched durable state.</summary>
    Unchanged,
    /// <summary>No provider identity was available.</summary>
    Unmatched,
    /// <summary>The observation conflicts with durable provider identity.</summary>
    Conflict,
    /// <summary>Another library that shares the path owns this title (P2.R7).</summary>
    Overlap
}

internal sealed record ExistingEpisodeBinding(Guid JellyfinItemId, Guid SeriesItemId, Guid BindingLibraryId,
    int EpisodeTmdbId, int SeasonNumber, int EpisodeNumber, Guid EntryId, string MediaType, int EntryTmdbId,
    Guid? EntryLibraryId, Guid EpisodeId);

internal sealed record DurableEpisodeConflict(NativeEpisodeSnapshot Observation, string Detail, Guid? RebindableEpisodeId);

/// <summary>How long an Add or Refresh waits for a library that reconciliation is checking (P2.R8).</summary>
public sealed record LibraryWriteBudget(TimeSpan Wait)
{
    /// <summary>The production budget, well inside the request's 60-second TMDB budget.</summary>
    public static LibraryWriteBudget Default { get; } = new(TimeSpan.FromSeconds(20));
}

/// <summary>Serializes overlapping catalog writes for one target library within the host process.</summary>
public sealed class ReconciliationLibraryLock
{
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();

    /// <summary>Creates the host's lock; the plugin's uninstall hook, which has no services, finds it as <see cref="Current"/>.</summary>
    public ReconciliationLibraryLock() => Current = this;

    /// <summary>The host's lock (its one singleton), for <c>Plugin.OnUninstalling</c>; null before the services are built.</summary>
    public static ReconciliationLibraryLock? Current { get; private set; }

    /// <summary>Acquires exclusive reconciliation access for a library.</summary>
    public async ValueTask<IAsyncDisposable> AcquireAsync(Guid libraryId, CancellationToken cancellationToken)
    {
        var gate = _locks.GetOrAdd(libraryId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Lease(gate);
    }

    /// <summary>
    /// Waits at most <paramref name="wait"/> for the library, so a request can report "library busy"
    /// instead of spending its whole budget behind a long absence confirmation (P2.R8).
    /// </summary>
    public async ValueTask<IAsyncDisposable?> TryAcquireAsync(Guid libraryId, TimeSpan wait,
        CancellationToken cancellationToken)
    {
        var gate = _locks.GetOrAdd(libraryId, static _ => new SemaphoreSlim(1, 1));
        return await gate.WaitAsync(wait, cancellationToken).ConfigureAwait(false) ? new Lease(gate) : null;
    }

    private sealed class Lease(SemaphoreSlim gate) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            gate.Release();
            return ValueTask.CompletedTask;
        }
    }
}

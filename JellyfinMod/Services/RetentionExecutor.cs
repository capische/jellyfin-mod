using System.Text.Json;
using JellyfinMod.Api.Contracts;
using JellyfinMod.Data;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services;

/// <summary>Reclaims one verified media representation and recovers interrupted operations.</summary>
public sealed class RetentionExecutor(
    ModDbContext database,
    RetentionPreviewService preview,
    RetentionPolicyService policyService,
    RetentionConfigurationSource configuration,
    RetentionExecutionGate executionGate,
    ReconciliationLibraryLock libraryLock,
    ILibraryManager library,
    MediaStorageIdentity storage,
    UnixFileInspector files,
    TimeProvider clock,
    ILogger<RetentionExecutor> logger,
    RetentionLiveCheck liveCheck,
    LibraryNotifications? notifications = null,
    MediaBrowser.Controller.Library.IMediaSourceManager? mediaSources = null,
    IUserDataManager? userData = null,
    IUserManager? users = null)
{
    /// <summary>Revalidates and reclaims one binding selected by the shared retention preview.</summary>
    public async Task<RetentionExecutionResult> ReclaimAsync(Guid bindingId, CancellationToken cancellationToken)
    {
        await using var executionLease = await executionGate.AcquireAsync(cancellationToken).ConfigureAwait(false);

        // An interrupted operation is recovered before any preview: once its file is unlinked the preview
        // can no longer report the binding as due, and the operation would stay open forever (P3.T9).
        var existing = await database.RetentionOperations
            .Where(operation => operation.BindingId == bindingId &&
                (operation.State == RetentionOperationStates.Prepared ||
                 operation.State == RetentionOperationStates.Unlinked))
            .OrderByDescending(operation => operation.PreparedAt)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            var interrupted = await LoadOpenActionAsync(existing.ActionId, cancellationToken).ConfigureAwait(false);
            await using var recoveryLease = await AcquireLibrariesAsync(
                interrupted.Select(operation => operation.TargetLibraryId)
                    .Concat(LibrariesContaining(interrupted[0].MediaPath)), cancellationToken).ConfigureAwait(false);
            return await RecoverUnderLeaseAsync(interrupted, bindingId, cancellationToken).ConfigureAwait(false);
        }

        await policyService.SyncAsync(configuration.Current, cancellationToken).ConfigureAwait(false);
        // Only the targets this action can touch are re-evaluated; the run evaluated every title once before it started
        // (RET3-R6, RET4-R5).
        var targetIds = await TargetsOfBindingsAsync([bindingId], cancellationToken).ConfigureAwait(false);
        var initialPreview = await preview.PreviewAsync(cancellationToken, null, targetIds).ConfigureAwait(false);
        var initial = Find(initialPreview, bindingId);
        if (initial is null)
            return RetentionExecutionResult.NotStarted(bindingId, RetentionExecutionReasons.BindingUnavailable);
        if (initial.State != RetentionPreviewStates.Due)
            return RetentionExecutionResult.NotStarted(bindingId, initial.Reason);

        var initialGroup = SamePathGroup(initialPreview, initial);
        var lockedLibraryIds = initialGroup.Select(candidate => candidate.TargetLibraryId).ToHashSet();
        lockedLibraryIds.UnionWith(LibrariesContaining(initial.CanonicalPath));
        await using var libraryLease = await AcquireLibrariesAsync(
            lockedLibraryIds, cancellationToken).ConfigureAwait(false);
        var groupTargets = initialGroup.Select(item => item.EpisodeId ?? item.EntryId).Concat(targetIds)
            .Concat(await TargetsOfBindingsAsync([.. await CurrentBindingSetAsync(initial.CanonicalPath!, cancellationToken)
                .ConfigureAwait(false)], cancellationToken).ConfigureAwait(false)).ToHashSet();
        var currentPreview = await preview.PreviewAsync(cancellationToken, null, groupTargets).ConfigureAwait(false);
        var candidate = Find(currentPreview, bindingId);
        if (candidate is null || candidate.State != RetentionPreviewStates.Due)
            return RetentionExecutionResult.NotStarted(bindingId,
                candidate?.Reason ?? RetentionExecutionReasons.BindingUnavailable);
        var candidates = SamePathGroup(currentPreview, candidate);
        if (candidates.Any(item => item.State != RetentionPreviewStates.Due))
            return RetentionExecutionResult.NotStarted(bindingId, RetentionPreviewReasons.SharedPathNotAllEligible);
        if (candidates.Any(item => !lockedLibraryIds.Contains(item.TargetLibraryId)))
            return RetentionExecutionResult.NotStarted(bindingId, RetentionExecutionReasons.BindingSetChanged);

        var operations = new List<RetentionOperation>(candidates.Length);
        var actionId = Guid.NewGuid();
        var preparedAt = clock.GetUtcNow().UtcDateTime;
        foreach (var item in candidates)
        {
            if (!TryInspect(item, out var observed, out var inspectionReason))
                return RetentionExecutionResult.NotStarted(bindingId, inspectionReason);
            // Still the very file the binding recorded (whole-review P1 1), read again just before it is prepared.
            if (await FingerprintReasonAsync(item, observed, cancellationToken).ConfigureAwait(false) is { } fingerprintReason)
                return RetentionExecutionResult.NotStarted(bindingId, fingerprintReason);
            // A read-only mount or directory would fail every run; never prepare an operation for it.
            if (!files.CanUnlink(observed.CanonicalPath))
                return RetentionExecutionResult.NotStarted(bindingId, RetentionExecutionReasons.MediaNotWritable);
            var evidence = await LoadEvidenceAsync(item, cancellationToken).ConfigureAwait(false);
            if (!evidence.Valid) return RetentionExecutionResult.NotStarted(bindingId, evidence.Reason);
            var storageIdentity = await LoadStorageIdentityAsync(item, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(storageIdentity))
                return RetentionExecutionResult.NotStarted(bindingId, RetentionPreviewReasons.StorageUnavailable);
            operations.Add(new RetentionOperation
            {
                ActionId = actionId,
                BindingId = item.BindingId,
                EntryId = item.EntryId,
                EpisodeId = item.EpisodeId,
                JellyfinItemId = item.JellyfinItemId,
                TargetLibraryId = item.TargetLibraryId,
                PolicyVersion = evidence.PolicyVersion,
                MediaPath = observed.CanonicalPath,
                StorageIdentity = storageIdentity,
                PhysicalIdentity = observed.PhysicalIdentity,
                LogicalBytes = checked((long)observed.LogicalBytes),
                HardlinkCountBefore = observed.HardlinkCount,
                Reason = RetentionPreviewReasons.Eligible,
                PreparedAt = preparedAt
            });
        }

        database.RetentionOperations.AddRange(operations);
        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return await ExecutePreparedUnderLeaseAsync(operations, bindingId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Replaces the superseded version of a completed upgrade (P6.M5) through the same executor, locks and checks as a
    /// reclaim, except that the watched rule and the window do not apply (PHASE10 Q10): a per-file Keep, storage identity, the shared-inode group, active sessions,
    /// resume, favourites, Keep and seeding all still protect the file. The operation's provenance is
    /// <c>upgrade_replaced</c>, so reconciliation attributes the disappearance to the plugin.
    /// </summary>
    public async Task<RetentionExecutionResult> ReplaceAsync(Guid bindingId, Guid upgradeOperationId, CancellationToken cancellationToken)
    {
        await using var executionLease = await executionGate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        var existing = await database.RetentionOperations
            .Where(operation => operation.BindingId == bindingId &&
                (operation.State == RetentionOperationStates.Prepared ||
                 operation.State == RetentionOperationStates.Unlinked))
            .OrderByDescending(operation => operation.PreparedAt)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            var interrupted = await LoadOpenActionAsync(existing.ActionId, cancellationToken).ConfigureAwait(false);
            await using var recoveryLease = await AcquireLibrariesAsync(
                interrupted.Select(operation => operation.TargetLibraryId)
                    .Concat(LibrariesContaining(interrupted[0].MediaPath)), cancellationToken).ConfigureAwait(false);
            return await RecoverUnderLeaseAsync(interrupted, bindingId, cancellationToken).ConfigureAwait(false);
        }

        // A deliberately disabled retention also stops replacements: turning it off must stop every deletion.
        var policy = await policyService.SyncAsync(configuration.Current, cancellationToken).ConfigureAwait(false);
        if (!policy.Enabled)
            return RetentionExecutionResult.NotStarted(bindingId, RetentionEvaluationReasons.RetentionDisabled);
        // A file bound to its episode by number only was never shown to be that episode; replacing it could remove the
        // right file for a wrong-numbered release (RET2-R3). It stays until reconciliation verifies it.
        if (await IdentityUnverifiedAsync(bindingId, cancellationToken).ConfigureAwait(false))
            return RetentionExecutionResult.NotStarted(bindingId, RetentionExecutionReasons.IdentityUnverified);
        var replacement = new HashSet<Guid> { bindingId };
        var replacedTargets = await TargetsOfBindingsAsync([bindingId], cancellationToken).ConfigureAwait(false);
        var initialPreview = await preview.PreviewAsync(cancellationToken, replacement, replacedTargets).ConfigureAwait(false);
        var initial = Find(initialPreview, bindingId);
        if (initial is null)
            return RetentionExecutionResult.NotStarted(bindingId, RetentionExecutionReasons.BindingUnavailable);
        if (initial.State != RetentionPreviewStates.Due)
            return RetentionExecutionResult.NotStarted(bindingId, initial.Reason);

        var lockedLibraryIds = SamePathGroup(initialPreview, initial).Select(candidate => candidate.TargetLibraryId).ToHashSet();
        lockedLibraryIds.UnionWith(LibrariesContaining(initial.CanonicalPath));
        await using var libraryLease = await AcquireLibrariesAsync(lockedLibraryIds, cancellationToken).ConfigureAwait(false);
        var currentPreview = await preview.PreviewAsync(cancellationToken, replacement,
            SamePathGroup(initialPreview, initial).Select(item => item.EpisodeId ?? item.EntryId).Concat(replacedTargets).ToHashSet())
            .ConfigureAwait(false);
        var candidate = Find(currentPreview, bindingId);
        if (candidate is null || candidate.State != RetentionPreviewStates.Due)
            return RetentionExecutionResult.NotStarted(bindingId, candidate?.Reason ?? RetentionExecutionReasons.BindingUnavailable);
        // A file shared with another binding is replaced only when that binding may lose it too; it never can here.
        if (SamePathGroup(currentPreview, candidate).Length != 1)
            return RetentionExecutionResult.NotStarted(bindingId, RetentionPreviewReasons.SharedPathNotAllEligible);
        if (!TryInspect(candidate, out var observed, out var inspectionReason))
            return RetentionExecutionResult.NotStarted(bindingId, inspectionReason);
        if (await FingerprintReasonAsync(candidate, observed, cancellationToken).ConfigureAwait(false) is { } fingerprintReason)
            return RetentionExecutionResult.NotStarted(bindingId, fingerprintReason);
        if (!files.CanUnlink(observed.CanonicalPath))
            return RetentionExecutionResult.NotStarted(bindingId, RetentionExecutionReasons.MediaNotWritable);
        if (await IdentityUnverifiedAsync(bindingId, cancellationToken).ConfigureAwait(false))
            return RetentionExecutionResult.NotStarted(bindingId, RetentionExecutionReasons.IdentityUnverified);
        var storageIdentity = await LoadStorageIdentityAsync(candidate, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(storageIdentity))
            return RetentionExecutionResult.NotStarted(bindingId, RetentionPreviewReasons.StorageUnavailable);
        var operation = new RetentionOperation
        {
            ActionId = Guid.NewGuid(), BindingId = candidate.BindingId, EntryId = candidate.EntryId, EpisodeId = candidate.EpisodeId,
            JellyfinItemId = candidate.JellyfinItemId, TargetLibraryId = candidate.TargetLibraryId, PolicyVersion = policy.Version,
            MediaPath = observed.CanonicalPath, StorageIdentity = storageIdentity, PhysicalIdentity = observed.PhysicalIdentity,
            LogicalBytes = checked((long)observed.LogicalBytes), HardlinkCountBefore = observed.HardlinkCount,
            Reason = RetentionPreviewReasons.Eligible, PreparedAt = clock.GetUtcNow().UtcDateTime,
            Provenance = RetentionProvenances.UpgradeReplaced, UpgradeOperationId = upgradeOperationId
        };
        database.RetentionOperations.Add(operation);
        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return await ExecutePreparedUnderLeaseAsync([operation], bindingId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes exactly one version's file at an administrator's request (V1 decision 3): the file is unlinked by path and
    /// physical identity, the native item is removed with file deletion off, and nothing else is touched. The folder, its
    /// sidecars and every other version stay. It is an explicit act, so neither retention being off, the title's Keep, the
    /// schedule nor seeding stops it (the seeding copy keeps its own link); a per-file Keep does, and so does the file
    /// playing, a multi-part file, unwritable media, changed storage or a file another binding shares. Removing a title's
    /// last file leaves it Not downloaded and unmonitored (user, 2026-09-28).
    /// The file is held in the quarantine for a week. With <paramref name="confirmed"/> (<see cref="RemovalConfirmation"/>, the Free Up Space
    /// page; user, 2026-12-22) it must still be the very file the administrator was shown, since a binding keeps its id when its file is
    /// replaced in place, and the entry this removal just made in the quarantine, and only that one, is deleted at once: unless something
    /// plays the file by then, or that cannot be told, or Jellyfin did not let go of its item. Then the removal stands and the file waits
    /// for the ordinary purge. <see cref="RetentionExecutionResult.Deleted"/> says which.
    /// </summary>
    private async Task<RetentionExecutionResult> RemoveVersionAsync(Guid entryId, Guid bindingId, RemovalConfirmation? confirmed,
        IReadOnlySet<Guid>? batch, RetentionPreviewService.SharedOwners? shared, Jellyfin.Database.Implementations.Entities.User? watchedBy,
        CancellationToken cancellationToken)
    {
        await using var executionLease = await executionGate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        var target = await LoadVersionAsync(entryId, bindingId, cancellationToken).ConfigureAwait(false);
        if (target is null) return RetentionExecutionResult.NotStarted(bindingId, RetentionExecutionReasons.BindingUnavailable);
        if (await database.RetentionOperations.AsNoTracking().AnyAsync(operation => operation.BindingId == bindingId &&
                (operation.State == RetentionOperationStates.Prepared || operation.State == RetentionOperationStates.Unlinked),
                cancellationToken).ConfigureAwait(false))
            return RetentionExecutionResult.NotStarted(bindingId, RetentionExecutionReasons.OperationOpen);
        var libraries = LibrariesContaining(target.Path).Append(target.LibraryId).ToHashSet();
        await using var libraryLease = await AcquireLibrariesAsync(libraries, cancellationToken).ConfigureAwait(false);
        // Read again under the locks: nothing below may act on a binding another writer changed meanwhile.
        target = await LoadVersionAsync(entryId, bindingId, cancellationToken).ConfigureAwait(false);
        if (target is null) return RetentionExecutionResult.NotStarted(bindingId, RetentionExecutionReasons.BindingUnavailable);
        if (confirmed is not null && confirmed.File != RemovalConfirmation.FileOf(target.Path, target.Fingerprint, target.EpisodeId))
            return RetentionExecutionResult.NotStarted(bindingId, RetentionPreviewReasons.MediaIdentityChanged);
        // Whether another copy stays is what the question said (Codex review 2026-12-23, web P1 1).
        if (confirmed is not null && confirmed.LastCopy == await OtherCopyAsync(target, batch!, cancellationToken).ConfigureAwait(false))
            return RetentionExecutionResult.NotStarted(bindingId, RetentionExecutionReasons.ConfirmationChanged);
        var (reason, observed) = await CheckRemovableAsync(target, cancellationToken, shared).ConfigureAwait(false);
        if (reason is not null) return RetentionExecutionResult.NotStarted(bindingId, reason);
        // Only what this user has watched was asked for: what the page read may not be so any more (Astra review of ip.48, P1 2).
        if (watchedBy is not null && !await liveCheck.IsWatchedAsync(watchedBy, bindingId, cancellationToken).ConfigureAwait(false))
            return RetentionExecutionResult.NotStarted(bindingId, RetentionExecutionReasons.ConfirmationChanged);
        var policy = await database.RetentionPolicySnapshots.AsNoTracking()
            .SingleOrDefaultAsync(snapshot => snapshot.Id == RetentionPolicyService.PolicyId, cancellationToken).ConfigureAwait(false);
        var operation = new RetentionOperation
        {
            ActionId = Guid.NewGuid(), BindingId = bindingId, EntryId = target.EntryId, EpisodeId = target.EpisodeId,
            JellyfinItemId = target.ItemId, TargetLibraryId = target.LibraryId, PolicyVersion = policy?.Version ?? 0,
            MediaPath = observed.CanonicalPath, StorageIdentity = target.StorageIdentity!, PhysicalIdentity = observed.PhysicalIdentity,
            LogicalBytes = checked((long)observed.LogicalBytes), HardlinkCountBefore = observed.HardlinkCount,
            Reason = RetentionProvenances.VersionRemoved, PreparedAt = clock.GetUtcNow().UtcDateTime,
            Provenance = RetentionProvenances.VersionRemoved, QuarantineEntryId = UnixFileInspector.NewQuarantineEntryId()
        };
        // Only once every check has passed, so a refused removal changes nothing; and nothing is removed unless every user's
        // data is on the copies that stay (D279).
        if (!await KeepVersionUserDataAsync(operation).ConfigureAwait(false))
            return RetentionExecutionResult.NotStarted(bindingId, RetentionExecutionReasons.UserDataNotKept);
        // Playback needs no library lease, so a session that started during the copy is read again here.
        if (PlayingReason(target.ItemId) is { } playing) return RetentionExecutionResult.NotStarted(bindingId, playing);
        database.RetentionOperations.Add(operation);
        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        // The last point at which cancellation is honoured; everything after the move into the quarantine must finish.
        cancellationToken.ThrowIfCancellationRequested();
        // Playback that started while the operation was saved is seen here, right before the move (Astra review of disk space, P1 2).
        if (PlayingReason(target.ItemId) is { } started)
            return await FinishAsync([operation], bindingId, RetentionOperationStates.Blocked, started, null, cancellationToken).ConfigureAwait(false);
        if (watchedBy is not null && !await liveCheck.IsWatchedAsync(watchedBy, bindingId, cancellationToken).ConfigureAwait(false))
            return await FinishAsync([operation], bindingId, RetentionOperationStates.Blocked, RetentionExecutionReasons.ConfirmationChanged, null,
                cancellationToken).ConfigureAwait(false);
        var unlink = Quarantine(operation.MediaPath, observed.WriteStamp, operation.QuarantineEntryId!);
        if (!unlink.Removed)
            return await FinishAsync([operation], bindingId,
                unlink.IsReplacement ? RetentionOperationStates.Blocked : RetentionOperationStates.Failed,
                unlink.IsReplacement ? RetentionPreviewReasons.MediaIdentityChanged : RetentionExecutionReasons.UnlinkFailed,
                new IOException(unlink.Detail), cancellationToken).ConfigureAwait(false);
        operation.State = RetentionOperationStates.Unlinked;
        operation.Reason = RetentionExecutionReasons.Unlinked;
        operation.UnlinkedAt = clock.GetUtcNow().UtcDateTime;
        operation.PhysicalBytesReleased = operation.HardlinkCountBefore > 1 ? 0 : null;
        await SaveAfterUnlinkAsync([operation]).ConfigureAwait(false);
        var released = await TryRemoveNativeAsync(operation).ConfigureAwait(false);
        // Only after the move is recorded, so an interruption leaves an entry the ordinary purge knows as this server's own. Playback is
        // read once more: a file somebody plays, or may play, is never deleted under them.
        var deleted = confirmed is not null && released && PlayingReason(target.ItemId) is null && DeleteFromQuarantine(operation);
        return await CompleteUnderLeaseAsync([operation], bindingId, CancellationToken.None).ConfigureAwait(false) with { Deleted = deleted };
    }

    /// <summary>Removes one version's file and holds it in the quarantine for a week.</summary>
    public Task<RetentionExecutionResult> RemoveVersionAsync(Guid entryId, Guid bindingId, CancellationToken cancellationToken) =>
        RemoveVersionAsync(entryId, bindingId, null, null, null, null, cancellationToken);

    /// <summary>
    /// Deletes the files of one title an administrator confirmed (the Free Up Space page), one after another, each with every check, lock
    /// and record of its own. It ends at the first that was not removed, or whose item Jellyfin did not let go of. Only the two readings
    /// of the whole library are shared by the batch (Astra review of disk space, P2 11): the items' paths
    /// (<see cref="Import.LibraryExposure.ShareItemPaths"/>, which looks again at whatever may show a file) and the tracked titles' merges
    /// (<see cref="RetentionPreviewService.SharedOwners"/>, beside which Jellyfin's own list of merges is read for every file).
    /// With <paramref name="watchedBy"/> a file goes only while its episode is one that user has watched (<see cref="RetentionLiveCheck.IsWatchedAsync"/>).
    /// </summary>
    public async Task<IReadOnlyList<RetentionExecutionResult>> DeleteVersionsAsync(Guid entryId,
        IReadOnlyList<(Guid BindingId, string Confirmed)> versions, CancellationToken cancellationToken,
        Jellyfin.Database.Implementations.Entities.User? watchedBy = null)
    {
        using var sharedPaths = Import.LibraryExposure.ShareItemPaths();
        var shared = new RetentionPreviewService.SharedOwners();
        var batch = versions.Select(version => version.BindingId).ToHashSet();
        var results = new List<RetentionExecutionResult>();
        var titles = await database.EpisodeBindings.AsNoTracking().Where(binding => batch.Contains(binding.Id))
            .ToDictionaryAsync(binding => binding.Id, binding => binding.EpisodeId, cancellationToken).ConfigureAwait(false);
        var removed = new HashSet<Guid>();
        foreach (var (bindingId, confirmed) in versions)
        {
            // Another version of what went before it: Jellyfin may have made it the main one, so who is merged into whom is read again
            // (Astra review of ip.50, P2 7).
            var title = titles.GetValueOrDefault(bindingId, entryId);
            if (!removed.Add(title)) shared.ByPath = null;
            RetentionExecutionResult result;
            try
            {
                result = RemovalConfirmation.Parse(confirmed) is not { } shown
                    ? RetentionExecutionResult.NotStarted(bindingId, RetentionExecutionReasons.ConfirmationChanged)
                    : await RemoveVersionAsync(entryId, bindingId, shown, batch, shared, watchedBy, cancellationToken).ConfigureAwait(false);
            }
            // The caller left after a file went: the rest stays, and what went is still answered, so its torrent can be ended (ds.t31).
            catch (OperationCanceledException) when (results.Count > 0)
            {
                break;
            }

            results.Add(result);
            if (result.State != RetentionOperationStates.Completed || result.Reason != RetentionExecutionReasons.Reclaimed) break;
        }

        return results;
    }

    /// <summary>Whether the movie, or the episode's season, keeps a copy that is not part of the batch, counted as the page counts them.</summary>
    private Task<bool> OtherCopyAsync(RemovableVersion target, IReadOnlySet<Guid> batch, CancellationToken cancellationToken) => target.EpisodeId is { } episodeId
        ? database.EpisodeBindings.AsNoTracking().Where(binding => !batch.Contains(binding.Id))
            .Join(database.Episodes, binding => binding.EpisodeId, episode => episode.Id, (_, episode) => episode)
            .AnyAsync(episode => episode.EntryId == target.EntryId && episode.SeasonNumber == database.Episodes.Where(own => own.Id == episodeId)
                .Select(own => own.SeasonNumber).FirstOrDefault(), cancellationToken)
        : database.EntryBindings.AsNoTracking().AnyAsync(binding => binding.EntryId == target.EntryId && !batch.Contains(binding.Id), cancellationToken);

    /// <summary>
    /// Replaces one version of an episode with the file a pack's <c>replace</c> grab imported for that same episode (season and
    /// series packs; Codex review of the pack plugin, findings 1 and 2), or one version of a movie with the file its
    /// <c>replace</c> grab imported for that same movie (user, 2026-10-28). It is the administrator's explicit Replace, confirmed in
    /// the picker, so, as with Remove this version, neither retention being off nor its schedule stops it. Everything that
    /// protects this one file still does: a per-file Keep, the file playing, a multi-part file, unwritable media, changed
    /// storage or contents, a file another binding shares, a library path that is a download JellyfinMod keeps on disk, and a
    /// file bound to its episode by its number only, which may be another episode (RET2-R3). Nothing is removed unless the
    /// successor is, under the same locks and right before the unlink, still bound to the same episode, still the very file the
    /// import linked and the file Jellyfin plays for its item, is not named as a sample in the broad reading (Astra re-review 5,
    /// P1 1), and lasts at least half as long as the old file by their probed lengths (Astra re-review 4, P1 1), so the old file
    /// is never the last valid copy. An operation interrupted before its unlink is never resumed: the next attempt checks
    /// everything again.
    /// Codex re-review of the pack plugin: Keep on the title or the episode is read again under the locks, after every other
    /// check and right before the unlink, as retention reads it (finding 1); and the binding must still be the very file the
    /// replacement fixed when it was decided, at <paramref name="expectedPath"/> with <paramref name="expectedFingerprint"/>,
    /// so a version added since then is never removed (finding 2).
    /// </summary>
    public async Task<RetentionExecutionResult> ReplaceVersionAsync(Guid entryId, Guid bindingId, Guid successorImportId,
        string expectedPath, string? expectedFingerprint, CancellationToken cancellationToken)
    {
        await using var executionLease = await executionGate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        var target = await LoadVersionAsync(entryId, bindingId, cancellationToken).ConfigureAwait(false);
        if (target is null) return RetentionExecutionResult.NotStarted(bindingId, RetentionExecutionReasons.BindingUnavailable);
        if (await database.RetentionOperations.AsNoTracking().AnyAsync(operation => operation.BindingId == bindingId &&
                (operation.State == RetentionOperationStates.Prepared || operation.State == RetentionOperationStates.Unlinked),
                cancellationToken).ConfigureAwait(false))
            return RetentionExecutionResult.NotStarted(bindingId, RetentionExecutionReasons.OperationOpen);
        // The movie or episode the old file belongs to; the successor must be the import of that same one.
        var targetEpisodeId = target.EpisodeId;
        var successorPath = await database.ImportOperations.AsNoTracking().Where(value => value.Id == successorImportId)
            .Select(value => value.DestinationPath).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        // Both files' libraries are locked: the successor is read under the same locks as the file it replaces.
        var libraries = LibrariesContaining(target.Path).Concat(LibrariesContaining(successorPath)).Append(target.LibraryId).ToHashSet();
        await using var libraryLease = await AcquireLibrariesAsync(libraries, cancellationToken).ConfigureAwait(false);
        target = await LoadVersionAsync(entryId, bindingId, cancellationToken).ConfigureAwait(false);
        if (target is null || target.EpisodeId != targetEpisodeId)
            return RetentionExecutionResult.NotStarted(bindingId, RetentionExecutionReasons.BindingUnavailable);
        var episodeId = target.EpisodeId;
        // Only a file the replacement chose when it was decided, and only while it is still that file.
        if (!string.Equals(target.Path, expectedPath, StringComparison.Ordinal) || string.IsNullOrEmpty(expectedFingerprint) ||
            !string.Equals(target.Fingerprint, expectedFingerprint, StringComparison.Ordinal))
            return RetentionExecutionResult.NotStarted(bindingId, RetentionPreviewReasons.MediaIdentityChanged);
        if (await IdentityUnverifiedAsync(bindingId, cancellationToken).ConfigureAwait(false))
            return RetentionExecutionResult.NotStarted(bindingId, RetentionExecutionReasons.IdentityUnverified);
        var (reason, observed) = await CheckRemovableAsync(target, cancellationToken).ConfigureAwait(false);
        if (reason is not null) return RetentionExecutionResult.NotStarted(bindingId, reason);
        // A file that holds several episodes is never replaced, as an upgrade never replaces one (Astra re-review, P1 3): the
        // successor is one episode's file, and an episode the old file also holds may have no other file or binding of its own.
        // Read here, under the locks, by Jellyfin's ending number and by the file's own name.
        if (episodeId is not null && RetentionLiveCheck.HoldsSeveralEpisodes(library, target.ItemId, target.Path))
            return RetentionExecutionResult.NotStarted(bindingId, RetentionPreviewReasons.MultiEpisodeUnsupported);
        if (!await ImportedFilePresentAsync(successorImportId, entryId, episodeId, cancellationToken).ConfigureAwait(false) ||
            await SuccessorIsTargetAsync(successorImportId, bindingId, observed, cancellationToken).ConfigureAwait(false))
            return RetentionExecutionResult.NotStarted(bindingId, RetentionExecutionReasons.SuccessorUnavailable);
        if (await SuccessorReasonAsync(successorImportId, target.ItemId, cancellationToken).ConfigureAwait(false) is { } successorReason)
            return RetentionExecutionResult.NotStarted(bindingId, successorReason);
        if (await Import.RetainedDownloads.ProtectionAsync(database, files, observed.CanonicalPath, cancellationToken)
                .ConfigureAwait(false) is not null)
            return RetentionExecutionResult.NotStarted(bindingId, RetentionExecutionReasons.RetainedDownload);
        // Replace needs its switch at the removal too: turned off while a replacement waits, nothing more is removed (Codex review
        // of the movie Replace, P1 3).
        if (!(await Acquisition.AcquisitionConfiguration.GetSettingsAsync(database, cancellationToken).ConfigureAwait(false)).EpisodeUpgradesEnabled)
            return RetentionExecutionResult.NotStarted(bindingId, RetentionExecutionReasons.ReplaceDisabled);
        // Keep on the title or the episode, read last: Keep is set under these same locks, so a Keep that returned before
        // this point is seen here and nothing it protects is unlinked (Codex re-review of the pack plugin, finding 1).
        if (await database.Entries.AsNoTracking().AnyAsync(entry => entry.Id == entryId && entry.RetentionPolicy == RetentionPolicy.Never,
                cancellationToken).ConfigureAwait(false) ||
            episodeId is not null && await database.Episodes.AsNoTracking().AnyAsync(episode => episode.Id == episodeId &&
                episode.RetentionPolicy == RetentionPolicy.Never, cancellationToken).ConfigureAwait(false))
            return RetentionExecutionResult.NotStarted(bindingId, RetentionLiveReasons.Kept);
        var policy = await database.RetentionPolicySnapshots.AsNoTracking()
            .SingleOrDefaultAsync(snapshot => snapshot.Id == RetentionPolicyService.PolicyId, cancellationToken).ConfigureAwait(false);
        var operation = new RetentionOperation
        {
            ActionId = Guid.NewGuid(), BindingId = bindingId, EntryId = target.EntryId, EpisodeId = target.EpisodeId,
            JellyfinItemId = target.ItemId, TargetLibraryId = target.LibraryId, PolicyVersion = policy?.Version ?? 0,
            MediaPath = observed.CanonicalPath, StorageIdentity = target.StorageIdentity!, PhysicalIdentity = observed.PhysicalIdentity,
            LogicalBytes = checked((long)observed.LogicalBytes), HardlinkCountBefore = observed.HardlinkCount,
            Reason = RetentionProvenances.PackReplaced, PreparedAt = clock.GetUtcNow().UtcDateTime,
            Provenance = RetentionProvenances.PackReplaced, QuarantineEntryId = UnixFileInspector.NewQuarantineEntryId()
        };
        // Only once every check has passed, so a refused replacement changes nothing; and nothing is removed unless every
        // user's data is on the copies that stay (D279).
        if (!await KeepVersionUserDataAsync(operation).ConfigureAwait(false))
            return RetentionExecutionResult.NotStarted(bindingId, RetentionExecutionReasons.UserDataNotKept);
        // Playback needs no library lease, so a session that started during the copy is read again here.
        if (PlayingReason(target.ItemId) is { } playing) return RetentionExecutionResult.NotStarted(bindingId, playing);
        database.RetentionOperations.Add(operation);
        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        // The last point at which cancellation is honoured; everything after the move into the quarantine must finish.
        cancellationToken.ThrowIfCancellationRequested();
        var unlink = Quarantine(operation.MediaPath, observed.WriteStamp, operation.QuarantineEntryId!);
        if (!unlink.Removed)
            return await FinishAsync([operation], bindingId,
                unlink.IsReplacement ? RetentionOperationStates.Blocked : RetentionOperationStates.Failed,
                unlink.IsReplacement ? RetentionPreviewReasons.MediaIdentityChanged : RetentionExecutionReasons.UnlinkFailed,
                new IOException(unlink.Detail), cancellationToken).ConfigureAwait(false);
        operation.State = RetentionOperationStates.Unlinked;
        operation.Reason = RetentionExecutionReasons.Unlinked;
        operation.UnlinkedAt = clock.GetUtcNow().UtcDateTime;
        operation.PhysicalBytesReleased = operation.HardlinkCountBefore > 1 ? 0 : null;
        await SaveAfterUnlinkAsync([operation]).ConfigureAwait(false);
        await TryRemoveNativeAsync(operation).ConfigureAwait(false);
        return await CompleteUnderLeaseAsync([operation], bindingId, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Why the successor cannot replace the old file, or null when it can, read with one lookup of its import and one of its item
    /// (Astra re-review 5, P3 2).
    /// Its own name, as the download named it, must not carry <c>sample</c> as a whole word anywhere (Astra re-review 5, P1 1;
    /// <see cref="Acquisition.ReleaseParser.NamesSample"/>): Jellyfin's length is the container's, which a short extract can
    /// report as the full episode's, so a name that may mean a sample never replaces a file, though it may fill a missing
    /// episode. Unknown keeps the file: an import with no recorded source name is not shown not to be a sample.
    /// It must play (Codex review of the movie Replace, P1 4): its own item is refreshed, no placeholder, and its probe found a
    /// video stream. The import's readiness lets a file without one through after a grace or a timeout; a replacement does not,
    /// so a broken new file never costs the good ones. Unknown is not playable.
    /// It must be as long as a version of the file it replaces can be (Astra re-review 4, P1 1), by the lengths Jellyfin's probe
    /// measured for both files: at least half as long as the old one. Another cut of the same episode or movie keeps most of it
    /// (a PAL speed-up, trimmed credits or a recap, a theatrical against an extended cut), so under half the old file's length the
    /// new one cannot hold the same work, and the old file may be its only full copy. A video's length is only ever the probe's
    /// (Jellyfin's metadata never writes it for a video), so it is the file's own. An old file Jellyfin never measured cannot be
    /// compared, so it stays, as every other unknown here keeps the file; a new file not measured yet is waited for, as an
    /// unprobed one is.
    /// </summary>
    private async Task<string?> SuccessorReasonAsync(Guid successorImportId, Guid heldItemId, CancellationToken cancellationToken)
    {
        var import = await database.ImportOperations.AsNoTracking().Where(value => value.Id == successorImportId)
            .Select(value => new { value.NativeItemId, value.SourceClientPath, value.SourceLocalPath })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (import is null) return RetentionExecutionReasons.SuccessorUnavailable;
        if (string.IsNullOrWhiteSpace(import.SourceClientPath) && string.IsNullOrWhiteSpace(import.SourceLocalPath) ||
            Acquisition.ReleaseParser.NamesSample(import.SourceClientPath) || Acquisition.ReleaseParser.NamesSample(import.SourceLocalPath))
            return RetentionExecutionReasons.SuccessorSampleNamed;
        if (import.NativeItemId is not { } id || mediaSources is null) return RetentionExecutionReasons.SuccessorUnavailable;
        long? held, successor;
        try
        {
            if (library.GetItemById(id) is not Video { IsPlaceHolder: false } item || item.DateLastRefreshed == DateTime.MinValue ||
                !mediaSources.GetMediaStreams(id).Any(stream => stream.Type == MediaBrowser.Model.Entities.MediaStreamType.Video))
                return RetentionExecutionReasons.SuccessorUnavailable;
            successor = item.RunTimeTicks;
            held = library.GetItemById(heldItemId)?.RunTimeTicks;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return RetentionExecutionReasons.SuccessorUnavailable;
        }

        if (held is not > 0) return RetentionExecutionReasons.LengthUnknown;
        if (successor is not > 0) return RetentionExecutionReasons.SuccessorUnavailable;
        return successor.Value < held.Value / 2 ? RetentionExecutionReasons.SuccessorShorter : null;
    }

    /// <summary>Whether the successor is the very file to be removed: its binding, or the same path.</summary>
    private async Task<bool> SuccessorIsTargetAsync(Guid successorImportId, Guid bindingId, UnixFileSnapshot observed,
        CancellationToken cancellationToken)
    {
        var import = await database.ImportOperations.AsNoTracking().SingleOrDefaultAsync(value => value.Id == successorImportId,
            cancellationToken).ConfigureAwait(false);
        return import is null || import.BindingId == bindingId || import.DestinationPath is not { } destination ||
            !files.TryCanonicalize(destination, out var canonical) || string.Equals(canonical, observed.CanonicalPath, StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether an upgrade's new version is still there: bound to the same target, on disk, playable (review P1-3), and still
    /// the very file the import linked (review P1-9). A file put at its path since then, or the same file rewritten in place,
    /// is not the successor, and the old version may be the last valid copy.
    /// </summary>
    private async Task<bool> SuccessorPresentAsync(Guid upgradeOperationId, CancellationToken cancellationToken)
    {
        var upgrade = await database.UpgradeOperations.AsNoTracking().SingleOrDefaultAsync(value => value.Id == upgradeOperationId,
            cancellationToken).ConfigureAwait(false);
        return upgrade?.NewImportOperationId is { } importId &&
            await ImportedFilePresentAsync(importId, upgrade.EntryId, upgrade.EpisodeId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the file an import completed with is still there: its binding still on the import's own movie or episode and
    /// still the item it bound, the file at that path the inode the import linked with the size it linked and the content
    /// reconciliation recorded, and the file Jellyfin plays for that item.
    /// </summary>
    private async Task<bool> ImportedFilePresentAsync(Guid importId, Guid entryId, Guid? episodeId, CancellationToken cancellationToken)
    {
        var import = await database.ImportOperations.AsNoTracking().SingleOrDefaultAsync(value => value.Id == importId, cancellationToken)
            .ConfigureAwait(false);
        if (import?.BindingId is not { } bindingId || import.NativeItemId is not { } nativeId || import.State != ImportStates.Completed ||
            import.EntryId != entryId || import.EpisodeId != episodeId ||
            string.IsNullOrEmpty(import.DestinationPath) || string.IsNullOrEmpty(import.DestinationPhysicalIdentity))
            return false;
        var binding = episodeId is { } boundEpisode
            ? await database.EpisodeBindings.AsNoTracking().Where(value => value.Id == bindingId && value.EpisodeId == boundEpisode)
                .Select(value => new { value.JellyfinItemId, value.MediaPath, value.FileFingerprint })
                .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false)
            : await database.EntryBindings.AsNoTracking().Where(value => value.Id == bindingId && value.EntryId == entryId)
                .Select(value => new { value.JellyfinItemId, value.MediaPath, value.FileFingerprint })
                .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        // The binding the import completed with, still on the import's own movie or episode and still the item it bound.
        if (binding is null || binding.JellyfinItemId != nativeId || string.IsNullOrEmpty(binding.MediaPath) ||
            string.IsNullOrEmpty(binding.FileFingerprint))
            return false;
        // Existence is not identity: the file at the binding's path must be the inode the import linked, with the size it
        // linked, and the content reconciliation last recorded for the binding.
        if (!files.TryInspect(binding.MediaPath, out var observed) ||
            !files.TryCanonicalize(import.DestinationPath, out var destination) ||
            !string.Equals(observed.CanonicalPath, destination, StringComparison.Ordinal) ||
            !string.Equals(observed.PhysicalIdentity, import.DestinationPhysicalIdentity, StringComparison.Ordinal) ||
            import.SourceLogicalBytes is { } linkedBytes && (ulong)linkedBytes != observed.LogicalBytes ||
            !string.Equals(observed.FileFingerprint, binding.FileFingerprint, StringComparison.Ordinal))
            return false;
        try
        {
            // What Jellyfin plays for that item is the same file.
            return library.GetItemById(nativeId) is { Path.Length: > 0 } native &&
                string.Equals(native.Path, binding.MediaPath, StringComparison.Ordinal);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return false;
        }
    }

    private sealed record RemovableVersion(Guid EntryId, Guid? EpisodeId, Guid ItemId, Guid LibraryId, string? Path, string? StorageIdentity,
        string? Fingerprint);

    private async Task<RemovableVersion?> LoadVersionAsync(Guid entryId, Guid bindingId, CancellationToken cancellationToken)
    {
        database.ChangeTracker.Clear();
        var movie = await database.EntryBindings.AsNoTracking().Where(binding => binding.Id == bindingId && binding.EntryId == entryId)
            .Select(binding => new RemovableVersion(binding.EntryId, null, binding.JellyfinItemId, binding.TargetLibraryId,
                binding.MediaPath, binding.StorageIdentity, binding.FileFingerprint))
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (movie is not null) return movie;
        return await database.EpisodeBindings.AsNoTracking().Where(binding => binding.Id == bindingId)
            .Join(database.Episodes.AsNoTracking().Where(episode => episode.EntryId == entryId), binding => binding.EpisodeId,
                episode => episode.Id, (binding, episode) => new RemovableVersion(episode.EntryId, episode.Id, binding.JellyfinItemId,
                    binding.TargetLibraryId, binding.MediaPath, binding.StorageIdentity, binding.FileFingerprint))
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Why this one file cannot be removed now, or null with the file as it is on disk.</summary>
    private async Task<(string? Reason, UnixFileSnapshot File)> CheckRemovableAsync(RemovableVersion target,
        CancellationToken cancellationToken, RetentionPreviewService.SharedOwners? shared = null)
    {
        if (string.IsNullOrWhiteSpace(target.Path)) return (RetentionPreviewReasons.MediaPathUnavailable, default);
        IReadOnlyList<string> roots;
        try
        {
            roots = library.GetVirtualFolders()
                .FirstOrDefault(folder => Guid.TryParse(folder.ItemId, out var id) && id == target.LibraryId)?.Locations ?? [];
        }
        catch
        {
            roots = [];
        }

        if (roots.Count == 0) return (RetentionPreviewReasons.LibraryRootMissing, default);
        try
        {
            if (!storage.IsCurrent(target.Path, target.StorageIdentity, roots, out _))
                return (RetentionPreviewReasons.StorageUnavailable, default);
        }
        catch
        {
            return (RetentionPreviewReasons.StorageUnavailable, default);
        }

        BaseItem? native;
        try
        {
            native = library.GetItemById(target.ItemId);
        }
        catch
        {
            return (RetentionPreviewReasons.NativeBindingUnavailable, default);
        }

        if (native is null || string.IsNullOrWhiteSpace(native.Path) ||
            !string.Equals(native.Path, target.Path, StringComparison.Ordinal))
            return (RetentionPreviewReasons.NativeBindingMissing, default);
        if (native is Video { AdditionalParts.Length: > 0 }) return (RetentionPreviewReasons.MultiPartUnsupported, default);
        try
        {
            if (new FileInfo(native.Path).LinkTarget is not null) return (RetentionPreviewReasons.SymlinkRepresentation, default);
        }
        catch
        {
            return (RetentionPreviewReasons.MediaPathUnavailable, default);
        }

        if (!files.TryInspect(native.Path, out var observed)) return (RetentionPreviewReasons.MediaPathUnavailable, default);
        if (!roots.Select(root => files.TryCanonicalize(root, out var canonical) ? canonical : null).OfType<string>()
                .Any(root => string.Equals(Path.TrimEndingDirectorySeparator(root), observed.CanonicalPath, StringComparison.Ordinal) ||
                    observed.CanonicalPath.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar,
                        StringComparison.Ordinal)))
            return (RetentionPreviewReasons.SymlinkEscape, observed);
        if (string.IsNullOrWhiteSpace(target.StorageIdentity)) return (RetentionPreviewReasons.StorageUnavailable, observed);
        // Exactly the file reconciliation bound: another file put at its path since then is not the version the
        // administrator chose, and a binding without a recorded identity cannot show it is (review P1-2).
        if (string.IsNullOrEmpty(target.Fingerprint)) return (RetentionExecutionReasons.MediaIdentityUnverified, observed);
        if (!string.Equals(target.Fingerprint, observed.FileFingerprint, StringComparison.Ordinal))
            return (RetentionPreviewReasons.MediaIdentityChanged, observed);
        // The versions Jellyfin groups with it must be one title, the file must not be played as part of another title,
        // and every other copy Jellyfin plays must be bound, or "last copy" could not be told (review P1-1, P2-8).
        if (native is Video video)
        {
            var boundPaths = await database.EntryBindings.AsNoTracking().Where(binding => binding.MediaPath != null)
                .Select(binding => binding.MediaPath!)
                .Concat(database.EpisodeBindings.AsNoTracking().Where(binding => binding.MediaPath != null).Select(binding => binding.MediaPath!))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            var trackedItems = await database.EntryBindings.AsNoTracking().Select(binding => binding.JellyfinItemId)
                .Concat(database.EpisodeBindings.AsNoTracking().Select(binding => binding.JellyfinItemId))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            if (preview.RemovalGuard(video, target.LibraryId, boundPaths.ToHashSet(StringComparer.Ordinal), trackedItems, shared) is { } guard)
                return (guard, observed);
        }

        // Kept by path or by physical identity, exactly as the preview reads a per-file Keep (PHASE10 Q3).
        if (await database.VersionKeeps.AsNoTracking().AnyAsync(keep => keep.EntryId == target.EntryId &&
                (keep.MediaPath == target.Path || keep.MediaPath == observed.CanonicalPath || keep.PhysicalIdentity == observed.PhysicalIdentity),
                cancellationToken).ConfigureAwait(false))
            return (RetentionPreviewReasons.VersionKept, observed);
        if (!files.CanUnlink(observed.CanonicalPath)) return (RetentionExecutionReasons.MediaNotWritable, observed);
        // A file another binding shares (an overlapping library, a hardlinked copy bound elsewhere) is not this version alone.
        var sharing = await CurrentBindingSetAsync(observed.CanonicalPath, cancellationToken).ConfigureAwait(false);
        if (sharing.Count != 1) return (RetentionPreviewReasons.SharedPathNotAllEligible, observed);
        if (ExposureReason(observed.CanonicalPath, new HashSet<Guid> { target.LibraryId }, new HashSet<Guid> { target.ItemId }) is { } exposed)
            return (exposed, observed);
        if (PlayingReason(target.ItemId) is { } playing) return (playing, observed);

        return (null, observed);
    }

    /// <summary>Why a file that is playing, or may be, cannot be removed now; null when no session plays it.</summary>
    private string? PlayingReason(Guid itemId) => liveCheck.IsFilePlaying(itemId) switch
    {
        null => RetentionPreviewReasons.ActiveSessionUnknown,
        true => RetentionPreviewReasons.ActiveSession,
        false => null
    };

    /// <summary>Inspects and resolves operations left prepared or unlinked by an interrupted process.</summary>
    public async Task<IReadOnlyList<RetentionExecutionResult>> RecoverAsync(CancellationToken cancellationToken)
    {
        await using var executionLease = await executionGate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        var actionIds = await database.RetentionOperations.AsNoTracking()
            .Where(operation => operation.State == RetentionOperationStates.Prepared ||
                operation.State == RetentionOperationStates.Unlinked)
            .OrderBy(operation => operation.PreparedAt).Select(operation => operation.ActionId).Distinct()
            .ToArrayAsync(cancellationToken).ConfigureAwait(false);
        var results = new List<RetentionExecutionResult>();
        foreach (var actionId in actionIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var operations = await LoadOpenActionAsync(actionId, cancellationToken).ConfigureAwait(false);
            await using var libraryLease = await AcquireLibrariesAsync(
                operations.Select(operation => operation.TargetLibraryId)
                    .Concat(LibrariesContaining(operations[0].MediaPath)), cancellationToken).ConfigureAwait(false);
            await RecoverUnderLeaseAsync(operations, null, cancellationToken).ConfigureAwait(false);
            results.AddRange(operations.Select(RetentionExecutionResult.From));
        }

        return results;
    }

    private async Task<RetentionExecutionResult> RecoverUnderLeaseAsync(
        IReadOnlyList<RetentionOperation> operations,
        Guid? requestedBindingId,
        CancellationToken cancellationToken)
    {
        var selected = operations.SingleOrDefault(operation => operation.BindingId == requestedBindingId) ??
            operations[0];
        if (operations.Any(operation => operation.State == RetentionOperationStates.Unlinked))
        {
            // The file was already unlinked by this plugin; only the catalog bookkeeping remains. It is
            // finished outside the caller's cancellation, and left open while storage cannot be checked.
            var unlinkedPresence = files.Probe(selected.MediaPath);
            if (unlinkedPresence == PathPresence.Unknown || operations.Any(operation => !IsStorageCurrent(operation)))
                return RetentionExecutionResult.From(selected);
            if (unlinkedPresence == PathPresence.Present)
                return await FinishAsync(operations, selected.BindingId, RetentionOperationStates.Failed,
                    RetentionExecutionReasons.MediaReappeared, null, CancellationToken.None).ConfigureAwait(false);
            // The process stopped between the unlink and the native cleanup: clean up now, or leave a retryable failure on
            // the operation, so a stale item never stays behind unnoticed (whole-review chunk 1, P2 5).
            foreach (var operation in operations) await TryRemoveNativeAsync(operation).ConfigureAwait(false);
            return await CompleteUnderLeaseAsync(operations, selected.BindingId, CancellationToken.None).ConfigureAwait(false);
        }

        if (operations.Any(operation => !IsStorageCurrent(operation)))
            return await FinishAsync(operations, selected.BindingId, RetentionOperationStates.Failed,
                RetentionPreviewReasons.StorageUnavailable, null, cancellationToken).ConfigureAwait(false);
        if (operations.Select(operation => operation.MediaPath).Distinct(StringComparer.Ordinal).Count() != 1)
            return await FinishAsync(operations, selected.BindingId, RetentionOperationStates.Failed,
                RetentionExecutionReasons.ActionPathMismatch, null, cancellationToken).ConfigureAwait(false);

        var preparedPresence = files.Probe(selected.MediaPath);
        if (preparedPresence == PathPresence.Unknown) return RetentionExecutionResult.From(selected);
        if (preparedPresence == PathPresence.Absent)
        {
            // Nothing proves this plugin removed the file, so it is not a reclamation: no history and no
            // bytes. Reconciliation will record the loss like any other external removal.
            return await FinishAsync(operations, selected.BindingId, RetentionOperationStates.Vanished,
                RetentionExecutionReasons.MediaVanished, null, cancellationToken).ConfigureAwait(false);
        }

        if (!files.TryInspect(selected.MediaPath, out var observed) ||
            operations.Any(operation => !SameFile(operation, observed)))
            return await FinishAsync(operations, selected.BindingId, RetentionOperationStates.Failed,
                RetentionPreviewReasons.MediaIdentityChanged, null, cancellationToken).ConfigureAwait(false);
        // A pack replacement stopped before its unlink is not resumed on checks made before the stop: its successor may have
        // gone since. It ends here, and the replacement prepares a new one with every check made again (Codex review of the
        // pack plugin, finding 1).
        if (operations.Any(operation => operation.Provenance == RetentionProvenances.PackReplaced))
            return await FinishAsync(operations, selected.BindingId, RetentionOperationStates.Blocked,
                RetentionExecutionReasons.ReplacementInterrupted, null, cancellationToken).ConfigureAwait(false);
        return await ExecutePreparedUnderLeaseAsync(operations, selected.BindingId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<RetentionExecutionResult> ExecutePreparedUnderLeaseAsync(
        IReadOnlyList<RetentionOperation> operations,
        Guid requestedBindingId,
        CancellationToken cancellationToken)
    {
        // An upgrade replacement skips the watched rule and the window (P6.M5, PHASE10 Q10); every physical check below
        // still runs.
        var replacement = operations.All(operation => operation.Provenance == RetentionProvenances.UpgradeReplaced);
        // The action's targets, and every target with a binding at the file now (one added since prepare included), are
        // evaluated afresh: the same set a full evaluation would have refreshed for this file.
        var bindingsAtFile = await CurrentBindingSetAsync(operations[0].MediaPath, cancellationToken).ConfigureAwait(false);
        var actionTargets = (await TargetsOfBindingsAsync(operations.Select(operation => operation.BindingId).Concat(bindingsAtFile)
            .ToArray(), cancellationToken).ConfigureAwait(false)).Concat(operations
            .Where(operation => (operation.EpisodeId ?? operation.EntryId).HasValue)
            .Select(operation => (operation.EpisodeId ?? operation.EntryId)!.Value)).ToHashSet();
        var currentPreview = await preview.PreviewAsync(cancellationToken,
            replacement ? operations.Select(operation => operation.BindingId).ToHashSet() : null, actionTargets).ConfigureAwait(false);
        // The content fingerprint every binding recorded, checked here; its write state (with the status change time) is checked
        // again at the move itself (prod safety review 2, finding 6): a rewrite in place keeps the device, inode and birth time,
        // and only the fingerprint tells it apart.
        string? expectedFingerprint = null;
        foreach (var operation in operations)
        {
            var candidate = Find(currentPreview, operation.BindingId);
            if (candidate is null || candidate.State != RetentionPreviewStates.Due)
                return await FinishAsync(operations, requestedBindingId, RetentionOperationStates.Blocked,
                    candidate?.Reason ?? RetentionExecutionReasons.BindingUnavailable, null, cancellationToken)
                    .ConfigureAwait(false);
            var evidence = replacement
                ? new RetentionEvidence(true, operation.PolicyVersion, RetentionPreviewReasons.Eligible)
                : await LoadEvidenceAsync(candidate, cancellationToken).ConfigureAwait(false);
            if (!evidence.Valid || evidence.PolicyVersion != operation.PolicyVersion)
                return await FinishAsync(operations, requestedBindingId, RetentionOperationStates.Blocked,
                    evidence.Valid ? RetentionExecutionReasons.PolicyChanged : evidence.Reason, null, cancellationToken)
                    .ConfigureAwait(false);
            if (!TryInspect(candidate, out var observed, out var inspectionReason) || !SameFile(operation, observed))
                return await FinishAsync(operations, requestedBindingId, RetentionOperationStates.Blocked,
                    inspectionReason == RetentionPreviewReasons.Eligible
                        ? RetentionPreviewReasons.MediaIdentityChanged
                        : inspectionReason,
                    null, cancellationToken).ConfigureAwait(false);
            if (await FingerprintReasonAsync(candidate, observed, cancellationToken).ConfigureAwait(false) is { } fingerprintReason)
                return await FinishAsync(operations, requestedBindingId, RetentionOperationStates.Blocked, fingerprintReason, null,
                    cancellationToken).ConfigureAwait(false);
            expectedFingerprint ??= observed.WriteStamp;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var livePolicy = await policyService.SyncAsync(configuration.Current, cancellationToken).ConfigureAwait(false);
        if (!livePolicy.Enabled)
            return await FinishAsync(operations, requestedBindingId, RetentionOperationStates.Blocked,
                RetentionEvaluationReasons.RetentionDisabled, null, cancellationToken).ConfigureAwait(false);
        if (operations.Any(operation => operation.PolicyVersion != livePolicy.Version))
            return await FinishAsync(operations, requestedBindingId, RetentionOperationStates.Blocked,
                RetentionExecutionReasons.PolicyChanged, null, cancellationToken).ConfigureAwait(false);

        if (replacement)
            foreach (var operation in operations)
                if (await IdentityUnverifiedAsync(operation.BindingId, cancellationToken).ConfigureAwait(false))
                    return await FinishAsync(operations, requestedBindingId, RetentionOperationStates.Blocked,
                        RetentionExecutionReasons.IdentityUnverified, null, cancellationToken).ConfigureAwait(false);

        // Stored observations can miss a favourite, unwatched or resume event, and a session can be
        // playing another version. Re-read live Jellyfin state for every affected target, here and again right before the unlink.
        async Task<string?> LiveBlockAsync()
        {
            foreach (var operation in operations)
                if (await liveCheck.BlockReasonAsync(operation, livePolicy, cancellationToken, requireCompletion: !replacement)
                        .ConfigureAwait(false) is { } liveReason)
                    return liveReason;
            return null;
        }

        if (await LiveBlockAsync().ConfigureAwait(false) is { } blocked)
            return await FinishAsync(operations, requestedBindingId, RetentionOperationStates.Blocked,
                blocked, null, cancellationToken).ConfigureAwait(false);

        // An upgrade replaces the old version only while its successor is still there: bound, on disk and playable.
        // Remove this version or anything else may have taken it since the upgrade checked (review P1-3).
        foreach (var operation in operations.Where(operation => operation.UpgradeOperationId.HasValue))
            if (!await SuccessorPresentAsync(operation.UpgradeOperationId!.Value, cancellationToken).ConfigureAwait(false))
                return await FinishAsync(operations, requestedBindingId, RetentionOperationStates.Blocked,
                    RetentionExecutionReasons.SuccessorUnavailable, null, cancellationToken).ConfigureAwait(false);

        // A binding added since prepare (for example from an overlapping library) shares the file but was
        // never checked; the whole action stops rather than unlinking media it protects (P3.T12).
        if (!(await CurrentBindingSetAsync(operations[0].MediaPath, cancellationToken).ConfigureAwait(false))
                .SetEquals(operations.Select(operation => operation.BindingId)))
            return await FinishAsync(operations, requestedBindingId, RetentionOperationStates.Blocked,
                RetentionExecutionReasons.BindingSetChanged, null, cancellationToken).ConfigureAwait(false);

        // A download JellyfinMod keeps on disk is never unlinked automatically, also when the library path
        // is another name for its directory entry through a bind mount or an aliased folder (Codex delta reviews 7, P1 2 and
        // 9, P1 2).
        if (await Import.RetainedDownloads.ProtectionAsync(database, files, operations[0].MediaPath,
                cancellationToken).ConfigureAwait(false) is { } retained)
            return await FinishAsync(operations, requestedBindingId, RetentionOperationStates.Blocked,
                RetentionExecutionReasons.RetainedDownload, new IOException(retained), cancellationToken).ConfigureAwait(false);

        // Every library that shows the file must be one whose binding is removed here, at this very path (prod safety review 2,
        // finding 5): a library over an overlapping folder or a bind mount may show it to users whose watching nothing here read.
        if (ExposureReason(operations[0].MediaPath, operations.Select(operation => operation.TargetLibraryId).ToHashSet(),
                operations.Select(operation => operation.JellyfinItemId).ToHashSet()) is { } exposed)
            return await FinishAsync(operations, requestedBindingId, RetentionOperationStates.Blocked, exposed, null, cancellationToken)
                .ConfigureAwait(false);

        // After every safeguard, so a blocked action changes nothing; and the file stays unless every user's data is on the
        // copies that stay (D279).
        foreach (var operation in operations)
            if (!await KeepVersionUserDataAsync(operation).ConfigureAwait(false))
                return await FinishAsync(operations, requestedBindingId, RetentionOperationStates.Blocked,
                    RetentionExecutionReasons.UserDataNotKept, null, cancellationToken).ConfigureAwait(false);
        // The quarantine entry the move will make is named and recorded first, a new one for every attempt, so the purge can
        // tell it from any other entry of the same file (Astra re-review, P1 4). It is written before the last live check, so no
        // database write stands between that check and the move (Astra re-review 3, P2 7); an action that check blocks made no
        // entry, and the purge only reads the id of an operation that was unlinked.
        var entryId = UnixFileInspector.NewQuarantineEntryId();
        foreach (var operation in operations) operation.QuarantineEntryId = entryId;
        await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);

        // Playback, a favourite or a resume point need no library lease, so one that began during the copy is read again here.
        if (await LiveBlockAsync().ConfigureAwait(false) is { } blockedLate)
            return await FinishAsync(operations, requestedBindingId, RetentionOperationStates.Blocked,
                blockedLate, null, cancellationToken).ConfigureAwait(false);

        // The last point at which cancellation is honoured; everything after the move into the quarantine must finish.
        cancellationToken.ThrowIfCancellationRequested();
        var unlink = Quarantine(operations[0].MediaPath, expectedFingerprint!, entryId);
        if (!unlink.Removed)
            return await FinishAsync(operations, requestedBindingId,
                unlink.IsReplacement ? RetentionOperationStates.Blocked : RetentionOperationStates.Failed,
                unlink.IsReplacement ? RetentionPreviewReasons.MediaIdentityChanged : RetentionExecutionReasons.UnlinkFailed,
                new IOException(unlink.Detail), cancellationToken).ConfigureAwait(false);

        var unlinkedAt = clock.GetUtcNow().UtcDateTime;
        foreach (var operation in operations)
        {
            operation.State = RetentionOperationStates.Unlinked;
            operation.Reason = RetentionExecutionReasons.Unlinked;
            operation.UnlinkedAt = unlinkedAt;
            operation.PhysicalBytesReleased = operation.HardlinkCountBefore > 1 ? 0 : null;
        }
        await SaveAfterUnlinkAsync(operations).ConfigureAwait(false);
        foreach (var operation in operations) await TryRemoveNativeAsync(operation).ConfigureAwait(false);
        return await CompleteUnderLeaseAsync(operations, requestedBindingId, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<RetentionExecutionResult> CompleteUnderLeaseAsync(
        IReadOnlyList<RetentionOperation> operations,
        Guid requestedBindingId,
        CancellationToken cancellationToken)
    {
        RetentionExecutionResult? requested = null;
        foreach (var operation in operations)
        {
            var result = await CompleteOneUnderLeaseAsync(operation, cancellationToken).ConfigureAwait(false);
            if (operation.BindingId == requestedBindingId) requested = result;
        }

        return requested ?? RetentionExecutionResult.From(operations[0]);
    }

    private async Task<RetentionExecutionResult> CompleteOneUnderLeaseAsync(
        RetentionOperation operation,
        CancellationToken cancellationToken)
    {
        // BEGIN IMMEDIATE waits for the write lock and may give up on a busy database; nothing has changed yet, so it
        // is retried (RET3-R6). A failure after it leaves the operation unlinked, and the next run completes it.
        await using var transaction = await SqliteBusy.RetryAsync(
            () => database.Database.BeginTransactionAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
        if (operation.EntryId is not { } entryId)
        {
            // Removal is refused while an operation is open, so this only happens to legacy rows.
            operation.State = RetentionOperationStates.Completed;
            operation.Reason = RetentionExecutionReasons.Reclaimed;
            operation.CompletedAt = clock.GetUtcNow().UtcDateTime;
            await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return RetentionExecutionResult.From(operation);
        }

        // The episodes this reclaim leaves without any file, for the placeholders written once it is recorded (P1.FU25).
        var leftWithoutFile = new List<Placeholders.PlaceholderService.ReclaimedEpisode>();
        // A movie this reclaim leaves without any file, for its placeholder written once the reclaim is recorded (P1.FU26).
        (string Title, int? Year, int TmdbId)? movieLeft = null;
        if (operation.EpisodeId.HasValue)
        {
            var binding = await database.EpisodeBindings.SingleOrDefaultAsync(
                candidate => candidate.Id == operation.BindingId, cancellationToken).ConfigureAwait(false);
            if (binding is not null) database.EpisodeBindings.Remove(binding);
            var remaining = await database.EpisodeBindings.AsNoTracking()
                .Where(candidate => candidate.EpisodeId == operation.EpisodeId && candidate.Id != operation.BindingId)
                .OrderBy(candidate => candidate.JellyfinItemId).ToArrayAsync(cancellationToken).ConfigureAwait(false);
            var episode = await database.Episodes.SingleAsync(
                candidate => candidate.Id == operation.EpisodeId, cancellationToken).ConfigureAwait(false);
            episode.JellyfinItemId = remaining
                .FirstOrDefault(candidate => candidate.JellyfinItemId == episode.JellyfinItemId)?.JellyfinItemId ??
                remaining.FirstOrDefault()?.JellyfinItemId;
            var removed = operation.Provenance == RetentionProvenances.VersionRemoved;
            // An administrator's removal of the last copy leaves the episode Not downloaded and unmonitored, so automation does
            // not fetch it again (V1, user, 2026-09-28); retention's leaves it reclaimed.
            episode.State = remaining.Length > 0 ? FileState.OnDisk : removed ? FileState.None : FileState.Reclaimed;
            if (removed && remaining.Length == 0) episode.Monitored = false;
            var reclaim = operation.Provenance == RetentionProvenances.Retention && remaining.Length == 0;
            if (reclaim) leftWithoutFile.Add(new(episode.SeasonNumber, episode.EpisodeNumber, episode.Title));
            // Episodes a multi-episode file covered without files of their own went with it (PHASE10 Q5).
            foreach (var covered in await database.Episodes.Where(candidate => candidate.EntryId == entryId &&
                         candidate.Id != episode.Id && candidate.JellyfinItemId == operation.JellyfinItemId &&
                         !database.EpisodeBindings.Any(binding => binding.EpisodeId == candidate.Id))
                         .ToListAsync(cancellationToken).ConfigureAwait(false))
            {
                if (reclaim) leftWithoutFile.Add(new(covered.SeasonNumber, covered.EpisodeNumber, covered.Title));
                covered.JellyfinItemId = null;
                covered.State = removed ? FileState.None : FileState.Reclaimed;
                // Every episode that loses its last copy with an administrator's removal stops being monitored (review P2-7).
                if (removed) covered.Monitored = false;
            }

            // A file re-added at this path gets this item id again; its old evidence must not come back with it (RET2-R1).
            if (remaining.Length > 0)
                await ReconciliationService.RepointRepresentationEvidenceAsync(database, episode.Id, operation.JellyfinItemId,
                    remaining[0].JellyfinItemId, cancellationToken).ConfigureAwait(false);
            if (remaining.Length == 0)
            {
                await RetentionTargetReset.ResetAsync(database, entryId, episode.Id,
                    clock.GetUtcNow().UtcDateTime, cancellationToken).ConfigureAwait(false);
                // The series itself is reclaimed once no episode of it has media left (P3.T14).
                var seriesEpisodeIds = await database.Episodes.AsNoTracking().Where(candidate => candidate.EntryId == entryId)
                    .Select(candidate => candidate.Id).ToArrayAsync(cancellationToken).ConfigureAwait(false);
                if (!await database.EpisodeBindings.AnyAsync(candidate => seriesEpisodeIds.Contains(candidate.EpisodeId) &&
                        candidate.Id != operation.BindingId, cancellationToken).ConfigureAwait(false))
                    (await database.Entries.SingleAsync(candidate => candidate.Id == entryId, cancellationToken)
                        .ConfigureAwait(false)).State = removed ? FileState.None : FileState.Reclaimed;
            }

        }
        else
        {
            var binding = await database.EntryBindings.SingleOrDefaultAsync(
                candidate => candidate.Id == operation.BindingId, cancellationToken).ConfigureAwait(false);
            if (binding is not null) database.EntryBindings.Remove(binding);
            // A further media source is not navigable; the title that owns it is the one an entry points at (P6.M6).
            var remaining = await database.EntryBindings.AsNoTracking()
                .Where(candidate => candidate.EntryId == operation.EntryId && candidate.Id != operation.BindingId)
                .OrderBy(candidate => candidate.OwnerItemId == null ? 0 : 1)
                .ThenBy(candidate => candidate.JellyfinItemId == candidate.VersionGroupId ? 0 : 1)
                .ThenBy(candidate => candidate.VersionGroupId).ThenBy(candidate => candidate.JellyfinItemId)
                .ToArrayAsync(cancellationToken).ConfigureAwait(false);
            var entry = await database.Entries.SingleAsync(candidate => candidate.Id == operation.EntryId,
                cancellationToken).ConfigureAwait(false);
            entry.JellyfinItemId = entry.JellyfinItemId is { } current &&
                remaining.Any(candidate => (candidate.OwnerItemId ?? candidate.JellyfinItemId) == current)
                    ? current
                    : remaining.FirstOrDefault() is { } next ? next.OwnerItemId ?? next.JellyfinItemId : null;
            var removedMovie = operation.Provenance == RetentionProvenances.VersionRemoved;
            entry.State = remaining.Length > 0 ? FileState.OnDisk : removedMovie ? FileState.None : FileState.Reclaimed;
            if (removedMovie && remaining.Length == 0) entry.Monitored = false;
            if (operation.Provenance == RetentionProvenances.Retention && remaining.Length == 0) movieLeft = (entry.Title, entry.Year, entry.TmdbId);
            if (remaining.Length > 0)
                await ReconciliationService.RepointRepresentationEvidenceAsync(database, entry.Id, operation.JellyfinItemId,
                    remaining[0].JellyfinItemId, cancellationToken).ConfigureAwait(false);
            if (remaining.Length == 0)
                await RetentionTargetReset.ResetAsync(database, entry.Id, null,
                    clock.GetUtcNow().UtcDateTime, cancellationToken).ConfigureAwait(false);
        }

        var actionEntryLeaderId = await database.RetentionOperations.AsNoTracking()
            .Where(candidate => candidate.ActionId == operation.ActionId && candidate.EntryId == operation.EntryId)
            .OrderBy(candidate => candidate.Id).Select(candidate => candidate.Id)
            .FirstAsync(cancellationToken).ConfigureAwait(false);
        if (operation.Id == actionEntryLeaderId &&
            !await database.History.AnyAsync(history => history.Id == operation.Id, cancellationToken)
                .ConfigureAwait(false))
        {
            var replaced = operation.Provenance == RetentionProvenances.UpgradeReplaced;
            var packReplaced = operation.Provenance == RetentionProvenances.PackReplaced;
            var versionRemoved = operation.Provenance == RetentionProvenances.VersionRemoved;
            var lastRemoved = versionRemoved && !(operation.EpisodeId.HasValue
                ? await database.EpisodeBindings.AnyAsync(candidate => candidate.EpisodeId == operation.EpisodeId &&
                    candidate.Id != operation.BindingId, cancellationToken).ConfigureAwait(false)
                : await database.EntryBindings.AnyAsync(candidate => candidate.EntryId == operation.EntryId &&
                    candidate.Id != operation.BindingId, cancellationToken).ConfigureAwait(false));
            database.History.Add(new HistoryRecord
            {
                Id = operation.Id,
                EntryId = entryId,
                EventType = replaced ? "upgrade_replaced" : packReplaced ? "version_replaced" : versionRemoved ? "version_removed" : "reclaimed",
                BindingId = operation.BindingId == Guid.Empty ? null : operation.BindingId,
                Summary = packReplaced
                    ? $"Replaced the version {Path.GetFileName(operation.MediaPath)} with the " +
                        (operation.EpisodeId.HasValue ? "file from the pack" : "new file")
                    : versionRemoved
                    ? $"Removed the version {Path.GetFileName(operation.MediaPath)}; the folder and its other files stay" +
                        (lastRemoved ? ". It was the last copy, so this is no longer monitored" : string.Empty)
                    : replaced
                    ? operation.EpisodeId.HasValue ? "Replaced the episode's older version after an upgrade"
                        : "Replaced the older version after an upgrade"
                    : operation.EpisodeId.HasValue
                        ? "Episode media reclaimed after its retention window"
                        : "Media reclaimed after its retention window",
                Data = JsonSerializer.Serialize(new
                {
                    operationId = operation.Id,
                    operation.ActionId,
                    operation.BindingId,
                    operation.EpisodeId,
                    operation.JellyfinItemId,
                    logicalBytesUnlinked = operation.LogicalBytes,
                    physicalBytesReleased = operation.PhysicalBytesReleased,
                    provenance = operation.Provenance,
                    operation.UpgradeOperationId
                }),
                CreatedAt = operation.UnlinkedAt ?? clock.GetUtcNow().UtcDateTime
            });
        }

        operation.State = RetentionOperationStates.Completed;
        operation.Reason = string.IsNullOrWhiteSpace(operation.Error)
            ? RetentionExecutionReasons.Reclaimed
            : RetentionExecutionReasons.ReclaimedNativeCleanupFailed;
        operation.CompletedAt = clock.GetUtcNow().UtcDateTime;
        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (leftWithoutFile.Count > 0)
            await LeavePlaceholdersAsync(operation, actionEntryLeaderId, leftWithoutFile).ConfigureAwait(false);
        if (movieLeft is { } movie &&
            await Placeholders.PlaceholderItems.LeaveAfterMovieReclaimAsync(library, operation.TargetLibraryId, movie.TmdbId, movie.Title,
                movie.Year, logger).ConfigureAwait(false))
            await NotePlaceholderAsync(operation, actionEntryLeaderId, MoviePlaceholderLeft).ConfigureAwait(false);
        return RetentionExecutionResult.From(operation);
    }

    /// <summary>
    /// After a reclaim is unlinked and recorded (P1.FU25, P1.FU30): makes a placeholder item for each episode the file held, where
    /// the library shows missing episodes, so the episode stays in Jellyfin with its user data (re-attached by key) instead of
    /// disappearing. Only ever makes items; never deletes. The reclaim's history says a placeholder was left. A failure here
    /// leaves the reclaim as it is (the next placeholder sync can still make it).
    /// </summary>
    private async Task LeavePlaceholdersAsync(RetentionOperation operation, Guid historyId,
        IReadOnlyList<Placeholders.PlaceholderService.ReclaimedEpisode> episodes)
    {
        var tmdbId = await database.Entries.AsNoTracking().Where(entry => entry.Id == operation.EntryId).Select(entry => entry.TmdbId)
            .SingleOrDefaultAsync(CancellationToken.None).ConfigureAwait(false);
        if (await Placeholders.PlaceholderItems.LeaveAfterReclaimAsync(library, operation.TargetLibraryId, operation.MediaPath, tmdbId, episodes,
                logger).ConfigureAwait(false) > 0)
            await NotePlaceholderAsync(operation, historyId, PlaceholderLeft).ConfigureAwait(false);
    }

    /// <summary>Appends to the reclaim's history that it left a placeholder; a failure only logs.</summary>
    private async Task NotePlaceholderAsync(RetentionOperation operation, Guid historyId, string note)
    {
        try
        {
            var history = await database.History.SingleOrDefaultAsync(record => record.Id == historyId, CancellationToken.None)
                .ConfigureAwait(false);
            if (history is null || history.Summary.Contains(note, StringComparison.Ordinal)) return;
            history.Summary += note;
            await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            logger.LogWarning("JellyfinMod left a placeholder for reclaimed {Path} but could not say so in its history: {Error}",
                operation.MediaPath, error.Message);
        }
    }

    /// <summary>What a reclaim's history adds when it left a placeholder (P1.FU25).</summary>
    public const string PlaceholderLeft = "; a placeholder keeps the episode in Jellyfin";

    /// <summary>What a movie reclaim's history adds when it left a placeholder (P1.FU26).</summary>
    public const string MoviePlaceholderLeft = "; a placeholder keeps the movie in Jellyfin";

    /// <summary>
    /// Records that the file is gone. The unlink already happened, so this save must not be lost to a busy database: it is
    /// retried for about two minutes (RET3-R6), and a final failure is logged as an error. The operation then stays
    /// prepared with its file absent, which the next run records as vanished; nothing else is deleted either way.
    /// </summary>
    private async Task SaveAfterUnlinkAsync(IReadOnlyList<RetentionOperation> operations)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
                return;
            }
            catch (Exception error) when (SqliteBusy.IsBusy(error) && attempt < 8)
            {
                logger.LogWarning("JellyfinMod unlinked {Path} but the database was busy; recording it again (attempt {Attempt})",
                    operations[0].MediaPath, attempt);
                await Task.Delay(TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                logger.LogError(error, "JellyfinMod unlinked {Path} for retention operation {ActionId} but could not record it; " +
                    "the next run will find the operation prepared with its file gone", operations[0].MediaPath, operations[0].ActionId);
                throw;
            }
        }
    }

    /// <summary>The entries that own these movie or episode bindings.</summary>
    /// <summary>The retention targets of these bindings: a movie binding's entry, an episode binding's episode.</summary>
    private async Task<HashSet<Guid>> TargetsOfBindingsAsync(IReadOnlyCollection<Guid> bindingIds, CancellationToken cancellationToken)
    {
        var movies = await database.EntryBindings.AsNoTracking().Where(binding => bindingIds.Contains(binding.Id))
            .Select(binding => binding.EntryId).ToListAsync(cancellationToken).ConfigureAwait(false);
        var episodes = await database.EpisodeBindings.AsNoTracking().Where(binding => bindingIds.Contains(binding.Id))
            .Select(binding => binding.EpisodeId).ToListAsync(cancellationToken).ConfigureAwait(false);
        return movies.Concat(episodes).ToHashSet();
    }

    /// <summary>Retries native item removal for reclaimed media whose cleanup failed earlier (P3.T14).</summary>
    public async Task<int> RetryNativeCleanupAsync(CancellationToken cancellationToken)
    {
        await using var executionLease = await executionGate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        // Read as stored now: an operation this context tracked from an earlier step would keep its old values.
        database.ChangeTracker.Clear();
        var pending = await database.RetentionOperations
            .Where(operation => operation.State == RetentionOperationStates.Completed &&
                operation.Reason == RetentionExecutionReasons.ReclaimedNativeCleanupFailed)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var cleaned = 0;
        foreach (var operation in pending)
        {
            // Under the locks reconciliation takes, so the title cannot be re-bound between the check and the removal.
            await using var libraryLease = await AcquireLibrariesAsync(
                LibrariesContaining(operation.MediaPath).Append(operation.TargetLibraryId), cancellationToken).ConfigureAwait(false);
            if (!await TryRemoveNativeAsync(operation).ConfigureAwait(false)) continue;
            operation.Reason = RetentionExecutionReasons.Reclaimed;
            operation.Error = null;
            cleaned++;
            await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return cleaned;
    }

    /// <summary>
    /// Copies to every surviving file of this movie or episode, including the item Jellyfin may promote (D279). False when any
    /// user's data could not be put on a survivor: the caller then removes nothing, so the data stays on the version (or the
    /// native item) that holds it, and a later attempt copies it again.
    /// </summary>
    private async Task<bool> KeepVersionUserDataAsync(RetentionOperation operation)
    {
        try
        {
            // A copy bound by number only may be another episode: its data is not passed on (the removal itself goes ahead).
            if (operation.EpisodeId.HasValue && await database.EpisodeBindings.AsNoTracking().AnyAsync(binding =>
                    binding.Id == operation.BindingId && binding.IdentityUnverified, CancellationToken.None).ConfigureAwait(false))
            {
                logger.LogWarning("JellyfinMod did not keep user data from item {Item}: its episode identity is unverified",
                    operation.JellyfinItemId);
                return true;
            }
            var siblings = operation.EpisodeId is { } episodeId
                ? await database.EpisodeBindings.AsNoTracking().Where(binding => binding.EpisodeId == episodeId &&
                        binding.Id != operation.BindingId && binding.MediaPath != null && binding.MediaPath != operation.MediaPath)
                    .Select(binding => new { ItemId = binding.JellyfinItemId, Path = binding.MediaPath!,
                        SeriesId = binding.SeriesItemId, binding.IdentityUnverified })
                    .ToArrayAsync(CancellationToken.None).ConfigureAwait(false)
                : await database.EntryBindings.AsNoTracking().Where(binding => binding.EntryId == operation.EntryId &&
                        binding.Id != operation.BindingId && binding.MediaPath != null && binding.MediaPath != operation.MediaPath)
                    .Select(binding => new { ItemId = binding.JellyfinItemId, Path = binding.MediaPath!,
                        SeriesId = Guid.Empty, IdentityUnverified = false })
                    .ToArrayAsync(CancellationToken.None).ConfigureAwait(false);
            if (siblings.Length == 0) return true;
            if (userData is null || users is null)
                throw new InvalidOperationException("Jellyfin user data services are unavailable.");
            var source = library.RetrieveItem(operation.JellyfinItemId);
            if (source?.Path is not { Length: > 0 } sourcePath ||
                !files.TryResolveForDeletion(sourcePath, out var sourceCanonical) ||
                !string.Equals(sourceCanonical, operation.MediaPath, StringComparison.Ordinal))
                throw new InvalidOperationException("The removed item's stored user data is unavailable or its path changed.");
            var owners = users.GetUsers().ToArray();
            var kept = true;
            foreach (var sibling in siblings)
            {
                try
                {
                    // A survivor bound by number only may be another episode: nothing is copied to it, as from such a copy.
                    if (sibling.IdentityUnverified || sibling.ItemId == source.Id) continue;
                    // A survivor proven gone is none; one that cannot be read may still be, so it fails the copy.
                    var presence = files.Probe(sibling.Path);
                    if (presence == PathPresence.Absent) continue;
                    if (presence != PathPresence.Present || !files.TryInspect(sibling.Path, out var observed))
                        throw new InvalidOperationException("The survivor's file cannot be read.");
                    if (string.Equals(observed.CanonicalPath, operation.MediaPath, StringComparison.Ordinal)) continue;
                    var remaining = library.RetrieveItem(sibling.ItemId);
                    if (remaining is not Video { IsPlaceHolder: false } ||
                        !string.Equals(remaining.Path, sibling.Path, StringComparison.Ordinal))
                        throw new InvalidOperationException("The survivor is no longer a non-placeholder video at its recorded path.");
                    // Reconciliation verified the binding: local movie alternates need not carry provider ids,
                    // and a verified episode's native numbering need not match the tracked display position.
                    var matches = operation.EpisodeId.HasValue
                        ? remaining is MediaBrowser.Controller.Entities.TV.Episode nativeEpisode &&
                            sibling.SeriesId != Guid.Empty && nativeEpisode.SeriesId == sibling.SeriesId
                        : remaining is MediaBrowser.Controller.Entities.Movies.Movie;
                    if (!matches) throw new InvalidOperationException("The survivor no longer matches the tracked movie or episode.");
                    kept &= Placeholders.PlaceholderUserData.CopyTo(userData, owners, library, source, remaining,
                        observed.PhysicalIdentity == operation.PhysicalIdentity, logger);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    kept = false;
                    logger.LogWarning("JellyfinMod could not keep user data from item {OldItem} on {RemainingItem}: {Error}",
                        source.Id, sibling.ItemId, error.Message);
                }
            }

            return kept;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            logger.LogWarning("JellyfinMod could not keep user data before removing item {Item}: {Error}",
                operation.JellyfinItemId, error.Message);
            return false;
        }
    }

    /// <summary>
    /// Removes the native item of an unlinked file, file deletion off. True when nothing is left to do: the item is gone,
    /// or the cleanup is obsolete because the file is back at its path or another binding owns the item (a title reacquired
    /// there can get the same item id, and its new item must not be removed; whole-review chunk 1, P2 6). False leaves a
    /// retryable failure on the operation.
    /// </summary>
    private async Task<bool> TryRemoveNativeAsync(RetentionOperation operation)
    {
        try
        {
            switch (files.Probe(operation.MediaPath))
            {
                case PathPresence.Present:
                    logger.LogInformation("Native cleanup of {ItemId} retired: its file is back at its path", operation.JellyfinItemId);
                    return true;
                case PathPresence.Unknown:
                    operation.Error = Bound("The media path cannot be read, so the native item is left until it can.");
                    return false;
            }

            if (await database.EntryBindings.AsNoTracking().AnyAsync(binding => binding.JellyfinItemId == operation.JellyfinItemId &&
                    binding.Id != operation.BindingId, CancellationToken.None).ConfigureAwait(false) ||
                await database.EpisodeBindings.AsNoTracking().AnyAsync(binding => binding.JellyfinItemId == operation.JellyfinItemId &&
                    binding.Id != operation.BindingId, CancellationToken.None).ConfigureAwait(false))
            {
                logger.LogInformation("Native cleanup of {ItemId} retired: another binding owns the item", operation.JellyfinItemId);
                return true;
            }

            var native = library.GetItemById(operation.JellyfinItemId);
            if (native is null) return true;
            switch (string.IsNullOrEmpty(native.Path) ? PathPresence.Absent : files.Probe(native.Path))
            {
                case PathPresence.Present:
                    logger.LogInformation("Native cleanup of {ItemId} retired: the item now names a file that is there", operation.JellyfinItemId);
                    return true;
                case PathPresence.Unknown:
                    operation.Error = Bound("The item's media path cannot be read, so the native item is left until it can.");
                    return false;
            }

            var (rating, tags) = (native.CustomRating ?? native.OfficialRating, native.Tags);
            var parentId = native.ParentId;
            // Also covers recovery after an unlink. The native item holds the user data still: it stays, and the operation keeps a
            // retryable failure, until every user's data is on the copies that stay (D279).
            if (!await KeepVersionUserDataAsync(operation).ConfigureAwait(false))
            {
                operation.Error = Bound("Not every user's data could be kept on the copy that stays, so the native item that holds it is left until it can.");
                return false;
            }

            library.DeleteItem(native, new DeleteOptions
            {
                DeleteFileLocation = false,
                DeleteFromExternalProvider = false
            }, notifyParentItem: true);
            // The clients are told at once that the item is gone (P4.FU12), not with Jellyfin's 30 s batch.
            notifications?.Notify(new(operation.TargetLibraryId, notifications.IsMovieLibrary(operation.TargetLibraryId), [], [native.Id],
                parentId == Guid.Empty ? [operation.TargetLibraryId] : [operation.TargetLibraryId, parentId], rating, tags));
            return true;
        }
        catch (Exception error)
        {
            operation.Error = Bound(error.Message);
            logger.LogWarning(error, "Media was unlinked but native item {ItemId} could not be removed", operation.JellyfinItemId);
            return false;
        }
    }

    private async Task<RetentionExecutionResult> FinishAsync(
        IReadOnlyList<RetentionOperation> operations,
        Guid requestedBindingId,
        string state,
        string reason,
        Exception? error,
        CancellationToken cancellationToken)
    {
        var completedAt = clock.GetUtcNow().UtcDateTime;
        foreach (var operation in operations)
        {
            operation.State = state;
            operation.Reason = reason;
            operation.Error = error is null ? operation.Error : Bound(error.Message);
            operation.CompletedAt = completedAt;
        }

        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return RetentionExecutionResult.From(
            operations.SingleOrDefault(operation => operation.BindingId == requestedBindingId) ?? operations[0]);
    }

    private async Task<RetentionOperation[]> LoadOpenActionAsync(Guid actionId, CancellationToken cancellationToken) =>
        await database.RetentionOperations.Where(operation => operation.ActionId == actionId &&
                (operation.State == RetentionOperationStates.Prepared ||
                 operation.State == RetentionOperationStates.Unlinked))
            .OrderBy(operation => operation.Id).ToArrayAsync(cancellationToken).ConfigureAwait(false);

    private async Task<RetentionEvidence> LoadEvidenceAsync(
        RetentionRepresentationDto candidate,
        CancellationToken cancellationToken)
    {
        var targetId = candidate.EpisodeId ?? candidate.EntryId;
        var policy = await database.RetentionPolicySnapshots.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == RetentionPolicyService.PolicyId, cancellationToken).ConfigureAwait(false);
        if (policy is null || !policy.Enabled)
            return new(false, policy?.Version ?? 0, RetentionEvaluationReasons.RetentionDisabled);
        var evaluation = await database.RetentionEvaluations.AsNoTracking().SingleOrDefaultAsync(
            item => item.TargetId == targetId, cancellationToken).ConfigureAwait(false);
        if (evaluation is null || evaluation.State != RetentionEvaluationStates.Scheduled)
            return new(false, evaluation?.PolicyVersion ?? policy.Version,
                evaluation?.Reason ?? RetentionPreviewReasons.EvaluationMissing);
        if (evaluation.PolicyVersion != policy.Version)
            return new(false, evaluation.PolicyVersion, RetentionExecutionReasons.PolicyChanged);
        return new(true, policy.Version, RetentionPreviewReasons.Eligible);
    }

    /// <summary>Whether an episode binding was made by number only and never verified (RET2-R3); a movie binding never is.</summary>
    private Task<bool> IdentityUnverifiedAsync(Guid bindingId, CancellationToken cancellationToken) =>
        database.EpisodeBindings.AsNoTracking().AnyAsync(binding => binding.Id == bindingId && binding.IdentityUnverified,
            cancellationToken);

    private async Task<string?> LoadStorageIdentityAsync(
        RetentionRepresentationDto candidate,
        CancellationToken cancellationToken)
    {
        if (candidate.EpisodeId.HasValue)
            return await database.EpisodeBindings.AsNoTracking().Where(binding => binding.Id == candidate.BindingId)
                .Select(binding => binding.StorageIdentity).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return await database.EntryBindings.AsNoTracking().Where(binding => binding.Id == candidate.BindingId)
            .Select(binding => binding.StorageIdentity).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Why the file on disk is not the one the binding recorded, or null when it is (whole-review P1 1): a replacement at
    /// the bound path keeps the item and its watched state, and only the stored fingerprint tells it apart.
    /// </summary>
    private async Task<string?> FingerprintReasonAsync(RetentionRepresentationDto candidate, UnixFileSnapshot observed,
        CancellationToken cancellationToken)
    {
        var stored = candidate.EpisodeId.HasValue
            ? await database.EpisodeBindings.AsNoTracking().Where(binding => binding.Id == candidate.BindingId)
                .Select(binding => binding.FileFingerprint).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false)
            : await database.EntryBindings.AsNoTracking().Where(binding => binding.Id == candidate.BindingId)
                .Select(binding => binding.FileFingerprint).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(stored)) return RetentionExecutionReasons.MediaIdentityUnverified;
        return string.Equals(stored, observed.FileFingerprint, StringComparison.Ordinal)
            ? null
            : RetentionPreviewReasons.MediaIdentityChanged;
    }

    private bool IsStorageCurrent(RetentionOperation operation)
    {
        try
        {
            var roots = library.GetVirtualFolders()
                .FirstOrDefault(folder => Guid.TryParse(folder.ItemId, out var id) && id == operation.TargetLibraryId)
                ?.Locations ?? [];
            return storage.IsCurrent(operation.MediaPath, operation.StorageIdentity, roots, out _);
        }
        catch
        {
            return false;
        }
    }

    private bool TryInspect(
        RetentionRepresentationDto candidate,
        out UnixFileSnapshot observed,
        out string reason)
    {
        observed = default;
        reason = RetentionPreviewReasons.MediaPathUnavailable;
        if (string.IsNullOrWhiteSpace(candidate.CanonicalPath) ||
            !files.TryInspect(candidate.CanonicalPath, out observed)) return false;
        if (candidate.LogicalBytes != observed.LogicalBytes || candidate.HardlinkCount != observed.HardlinkCount)
        {
            reason = RetentionPreviewReasons.MediaIdentityChanged;
            return false;
        }

        reason = RetentionPreviewReasons.Eligible;
        return true;
    }

    private static bool SameFile(RetentionOperation operation, UnixFileSnapshot observed) =>
        string.Equals(operation.MediaPath, observed.CanonicalPath, StringComparison.Ordinal) &&
        string.Equals(operation.PhysicalIdentity, observed.PhysicalIdentity, StringComparison.Ordinal) &&
        operation.LogicalBytes == checked((long)observed.LogicalBytes) &&
        operation.HardlinkCountBefore == observed.HardlinkCount;

    private static RetentionRepresentationDto? Find(RetentionPreviewDto result, Guid bindingId) =>
        result.Items.SingleOrDefault(candidate => candidate.BindingId == bindingId);

    private static RetentionRepresentationDto[] SamePathGroup(
        RetentionPreviewDto result,
        RetentionRepresentationDto selected) =>
        result.Items.Where(candidate => string.Equals(candidate.CanonicalPath, selected.CanonicalPath,
                StringComparison.Ordinal))
            .OrderBy(candidate => candidate.BindingId).ToArray();

    /// <summary>Every movie or episode binding whose configured media path resolves to this canonical file.</summary>
    private async Task<HashSet<Guid>> CurrentBindingSetAsync(string canonicalPath, CancellationToken cancellationToken)
    {
        var fileName = Path.GetFileName(canonicalPath);
        var candidates = await database.EntryBindings.AsNoTracking()
            .Where(binding => binding.MediaPath != null && binding.MediaPath.EndsWith(fileName))
            .Select(binding => new { binding.Id, binding.MediaPath })
            .Concat(database.EpisodeBindings.AsNoTracking()
                .Where(binding => binding.MediaPath != null && binding.MediaPath.EndsWith(fileName))
                .Select(binding => new { binding.Id, binding.MediaPath }))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return candidates.Where(candidate => string.Equals(candidate.MediaPath, canonicalPath, StringComparison.Ordinal) ||
                files.TryCanonicalize(candidate.MediaPath!, out var resolved) &&
                string.Equals(resolved, canonicalPath, StringComparison.Ordinal))
            .Select(candidate => candidate.Id).ToHashSet();
    }

    /// <summary>
    /// Why a file must not be unlinked although its bindings allow it, or null. Every library that shows it counts (prod safety
    /// review 2, finding 5): one that shows it under another name (a bind mount or another name for a folder above it) refuses,
    /// and so does any other library, of whatever type, unless it lists the very location a library whose bindings are removed
    /// here lists (prod safety fixes review, P1 2): Jellyfin's collection folders of an item name every library over its root
    /// folder but not one over a folder above or below it, so only a library at the same location is seen by the item check that
    /// follows. That check then needs every item Jellyfin holds at the path to be one being removed here, shown only by those
    /// libraries: an item with no usable identity has no binding, and one item can be in two libraries with a binding in one. Last,
    /// no other item may reach the entry through a link or a bind mount (<see cref="Import.LibraryExposure.OtherItemShowsEntry"/>).
    /// What cannot be read refuses.
    /// </summary>
    private string? ExposureReason(string canonicalPath, IReadOnlySet<Guid> libraries, IReadOnlySet<Guid> itemIds)
    {
        try
        {
            if (Import.LibraryExposure.Find(library, files, canonicalPath) is not { } hits) return RetentionExecutionReasons.SharedExposure;
            var removedLocations = hits.Where(hit => hit.LibraryId is { } id && libraries.Contains(id))
                .Select(hit => hit.Location).ToHashSet(StringComparer.Ordinal);
            foreach (var hit in hits)
            {
                if (hit.Relation != Import.ExposureRelation.SamePath) return RetentionExecutionReasons.SharedExposure;
                if (!removedLocations.Contains(hit.Location)) return RetentionExecutionReasons.SharedExposure;
            }

            if (!library.GetItemList(new InternalItemsQuery
                    {
                        Path = canonicalPath, GroupByPresentationUniqueKey = false, IncludeAlternateVersions = true, IncludeOwnedItems = true
                    })
                    .All(item => itemIds.Contains(item.Id) && library.GetCollectionFolders(item).All(folder => libraries.Contains(folder.Id))))
                return RetentionExecutionReasons.SharedExposure;
            // An item of any library that reaches this entry through a link under another name, a folder link or a bind mount
            // (Astra review, finding 4): neither its location nor its path names the file. An independent hardlink keeps its own entry.
            return Import.LibraryExposure.OtherItemShowsEntry(library, files, canonicalPath, itemIds) ? RetentionExecutionReasons.SharedExposure : null;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return RetentionExecutionReasons.SharedExposure;
        }
    }

    /// <summary>
    /// Takes the file out of the library by moving it into the quarantine folder of the deepest library location that holds it
    /// (prod safety fixes review, P1 5), checked just before against <paramref name="writeStamp"/>; it is deleted only by
    /// <see cref="PurgeQuarantineAsync"/>, a week later. A file no library location holds by its canonical path is not moved.
    /// </summary>
    private PinnedUnlinkResult Quarantine(string mediaPath, string writeStamp, string entryId) =>
        QuarantineRoot(mediaPath) is { } root
            ? files.QuarantinePinned(mediaPath, root, writeStamp, entryId)
            : PinnedUnlinkResult.Failed("No library folder holds the file by its canonical path, so it has no quarantine; nothing was moved.");

    /// <summary>The deepest library location that holds the file, whose quarantine it goes to.</summary>
    private string? QuarantineRoot(string mediaPath) =>
        QuarantineRoots().Where(root => MediaStorageIdentity.Contains(root, mediaPath) && root != mediaPath).MaxBy(root => root.Length);

    /// <summary>
    /// Deletes the quarantine entry this operation's own move made, and records what that freed. False when it is still there; what
    /// goes wrong here never undoes the removal.
    /// </summary>
    private bool DeleteFromQuarantine(RetentionOperation operation)
    {
        try
        {
            if (QuarantineRoot(operation.MediaPath) is { } root && files.PurgeQuarantineEntry(root, operation.QuarantineEntryId!,
                    (entryId, identity, name) => entryId == operation.QuarantineEntryId &&
                        Moved(operation.PhysicalIdentity, operation.MediaPath, root, identity, name)) is { } links)
            {
                operation.PhysicalBytesReleased = links > 1 ? 0 : operation.LogicalBytes;
                return true;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            logger.LogWarning(error, "JellyfinMod could not delete {Path} from the quarantine", operation.MediaPath);
        }

        logger.LogWarning("JellyfinMod removed {Path} but could not delete it at once; it stays in the quarantine for {Days} days",
            operation.MediaPath, UnixFileInspector.QuarantineDays.Days);
        return false;
    }

    /// <summary>Whether a quarantine entry is the file an operation moved: its identity, its own name and the location that holds its path.</summary>
    private static bool Moved(string movedIdentity, string movedPath, string root, string identity, string name) =>
        string.Equals(movedIdentity, identity, StringComparison.Ordinal) && MediaStorageIdentity.Contains(root, movedPath) &&
        string.Equals(UnixFileInspector.QuarantinedName(Path.GetFileName(movedPath)), name, StringComparison.Ordinal);

    /// <summary>
    /// Deletes what the quarantine folders of the library locations received more than <see cref="UnixFileInspector.QuarantineDays"/>
    /// ago, but only what this installation's own database recorded moving there (Astra review, finding 3): a removal whose
    /// retention operation reached the move (retention, Remove this version, Replace and upgrades all record one), matched by the
    /// unique entry id the operation recorded before its move (Astra re-review, P1 4), and with it the file's identity, its own name
    /// and the location that holds its path. A later entry of the same file (moved again after a re-import from a surviving
    /// hardlink, by this server or another sharing the media) is never taken for an earlier removal's. An entry nobody here
    /// recorded (another server's, an old placeholder stub, a file a removal stopped before recording its move, or one moved by a
    /// build that recorded no entry id) is kept and counted as left. Only files inside a quarantine folder are deleted.
    /// </summary>
    public async Task<QuarantinePurge> PurgeQuarantineAsync(CancellationToken cancellationToken)
    {
        var before = clock.GetUtcNow().UtcDateTime - UnixFileInspector.QuarantineDays;
        var moved = (await database.RetentionOperations.AsNoTracking()
                .Where(operation => operation.UnlinkedAt != null && operation.QuarantineEntryId != null)
                .Select(operation => new { operation.QuarantineEntryId, operation.PhysicalIdentity, operation.MediaPath })
                .ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToLookup(operation => operation.QuarantineEntryId!, StringComparer.Ordinal);
        var total = default(QuarantinePurge);
        foreach (var root in QuarantineRoots())
        {
            var result = files.PurgeQuarantine(root, before, (entryId, identity, name) => moved[entryId].Any(operation =>
                Moved(operation.PhysicalIdentity, operation.MediaPath, root, identity, name)));
            if (result.Purged > 0)
                logger.LogInformation("JellyfinMod deleted {Count} files kept for {Days} days in the quarantine of {Location}", result.Purged,
                    UnixFileInspector.QuarantineDays.Days, root);
            if (result.Left > 0)
                logger.LogInformation("JellyfinMod left {Count} entries in the quarantine of {Location}: it has no record of moving them there unchanged; remove them by hand if nobody needs them",
                    result.Left, root);
            if (result.Failed > 0)
                logger.LogWarning("JellyfinMod could not delete {Count} files in the quarantine of {Location}; it tries again at the next run", result.Failed, root);
            total += result;
        }

        return total;
    }

    /// <summary>The canonical paths of every library location, the folders a quarantine is made in.</summary>
    private IEnumerable<string> QuarantineRoots() => (library.GetVirtualFolders() ?? [])
        .SelectMany(folder => folder.Locations ?? [])
        .Select(location => files.TryCanonicalize(location, out var canonical) ? canonical : null)
        .OfType<string>().Distinct(StringComparer.Ordinal);

    /// <summary>Libraries whose configured roots contain the path, which must all be locked around its unlink.</summary>
    private IEnumerable<Guid> LibrariesContaining(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) yield break;
        foreach (var folder in library.GetVirtualFolders() ?? [])
            if (Guid.TryParse(folder.ItemId, out var id) && MediaStorageIdentity.IsWithin(path, folder.Locations ?? []))
                yield return id;
    }

    private async ValueTask<IAsyncDisposable> AcquireLibrariesAsync(
        IEnumerable<Guid> libraryIds,
        CancellationToken cancellationToken)
    {
        var leases = new List<IAsyncDisposable>();
        try
        {
            foreach (var libraryId in libraryIds.Distinct().Order())
                leases.Add(await libraryLock.AcquireAsync(libraryId, cancellationToken).ConfigureAwait(false));
            return new CombinedLease(leases);
        }
        catch
        {
            for (var index = leases.Count - 1; index >= 0; index--)
                await leases[index].DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static string Bound(string value) => value.Length <= 1024 ? value : value[..1024];

    private readonly record struct RetentionEvidence(bool Valid, long PolicyVersion, string Reason);

    private sealed class CombinedLease(IReadOnlyList<IAsyncDisposable> leases) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            for (var index = leases.Count - 1; index >= 0; index--)
                await leases[index].DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>Serializes retention operations within one plugin process.</summary>
public sealed class RetentionExecutionGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Acquires exclusive retention execution access.</summary>
    public async ValueTask<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Lease(_gate);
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

/// <summary>One reclamation attempt result.</summary>
public sealed record RetentionExecutionResult(
    Guid BindingId,
    Guid? OperationId,
    string State,
    string Reason,
    long LogicalBytesUnlinked,
    long? PhysicalBytesReleased)
{
    /// <summary>Gets whether the file itself was deleted, and does not wait in the quarantine.</summary>
    public bool Deleted { get; init; }

    internal static RetentionExecutionResult NotStarted(Guid bindingId, string reason) =>
        new(bindingId, null, RetentionOperationStates.Blocked, reason, 0, null);

    internal static RetentionExecutionResult From(RetentionOperation operation) =>
        new(operation.BindingId, operation.Id, operation.State, operation.Reason ?? string.Empty,
            operation.UnlinkedAt.HasValue ? operation.LogicalBytes : 0, operation.PhysicalBytesReleased);
}

internal static class RetentionExecutionReasons
{
    /// <summary>Replace was turned off while the replacement waited; nothing more is removed.</summary>
    public const string ReplaceDisabled = "replace_disabled";

    /// <summary>The file at a replacement's target path is bound again since the replacement was decided: another version.</summary>
    public const string BindingChanged = "binding_changed";

    /// <summary>Removing the file would not do what the administrator confirmed any more: another last copy, or another download.</summary>
    public const string ConfirmationChanged = "confirmation_changed";

    /// <summary>The library path is a download JellyfinMod keeps on disk, or another name for one.</summary>
    public const string RetainedDownload = "retained_download";

    /// <summary>The file is one of JellyfinMod's placeholders, which is not media and is never reclaimed (P1.FU25).</summary>
    public const string Placeholder = RetentionPreviewReasons.Placeholder;

    public const string BindingUnavailable = "binding_unavailable";
    public const string PolicyChanged = "policy_changed";
    public const string ActionPathMismatch = "action_path_mismatch";
    public const string BindingSetChanged = "binding_set_changed";
    public const string MediaReappeared = "media_reappeared";
    public const string UnlinkFailed = "unlink_failed";
    public const string MediaNotWritable = "media_not_writable";
    public const string IdentityUnverified = "identity_unverified";
    public const string MediaVanished = "media_vanished";
    public const string MediaStateUnknown = "media_state_unknown";
    public const string Unlinked = "unlinked";
    public const string Reclaimed = "reclaimed";
    public const string ReclaimedNativeCleanupFailed = "reclaimed_native_cleanup_failed";
    public const string OperationOpen = "operation_open";
    public const string MediaIdentityUnverified = "media_identity_unverified";
    public const string SuccessorUnavailable = "successor_unavailable";

    /// <summary>
    /// The new file is under half as long as the file it would replace, by their probed lengths: it cannot be a version of the
    /// same work (a sample, a trailer, a cut-off download), so the old file stays (Astra re-review 4, P1 1).
    /// </summary>
    public const string SuccessorShorter = "successor_shorter";

    /// <summary>
    /// The new file's own name carries the word sample, or was never recorded, so it may be a sample whatever length Jellyfin
    /// reads from its container; it never replaces a file, and the old file stays (Astra re-review 5, P1 1).
    /// </summary>
    public const string SuccessorSampleNamed = "successor_sample_named";

    /// <summary>
    /// Jellyfin never measured the length of the file a replacement would remove, so the new file cannot be shown to be a version
    /// of it; the old file stays (Astra re-review 4, P1 1).
    /// </summary>
    public const string LengthUnknown = "length_unknown";

    /// <summary>Not every user's data could be put on the copies that stay (D279); nothing was removed.</summary>
    public const string UserDataNotKept = "user_data_not_kept";

    /// <summary>A pack replacement was stopped before its unlink; it is prepared again with every check.</summary>
    public const string ReplacementInterrupted = "replacement_interrupted";

    /// <summary>
    /// A library shows the file where no binding being removed does (another library over an overlapping folder or a bind
    /// mount, of any type), or that could not be established; the file stays (prod safety review 2, finding 5).
    /// </summary>
    public const string SharedExposure = "shared_exposure_unaccounted";
}

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JellyfinMod.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services.Acquisition;

/// <summary>Stable grab intents (P6.M6).</summary>
public static class GrabIntents
{
    /// <summary>Acquire a title that has no file, or replace one through an upgrade.</summary>
    public const string Acquire = "acquire";

    /// <summary>Add another version beside a playable one.</summary>
    public const string AddVersion = "addVersion";
}

/// <summary>A stable grab failure mapped to an HTTP status by the API.</summary>
public sealed class GrabException(int status, string code, string message, Guid? operationId = null) : Exception(message)
{
    /// <summary>Gets the HTTP status.</summary>
    public int Status { get; } = status;

    /// <summary>Gets the stable code.</summary>
    public string Code { get; } = code;

    /// <summary>Gets the operation that already owns the target or hash, when one does.</summary>
    public Guid? OperationId { get; } = operationId;

    /// <summary>Gets what the refusal adds to its answer, such as the files a changed Replace would remove now.</summary>
    public IReadOnlyDictionary<string, object>? Details { get; init; }
}

/// <summary>
/// Torrent metadata fetched for a held grab. Kept in memory only: it can embed a tracker passkey, and a restart
/// during the hold fails the operation instead of persisting a credential (user decisions 2 and 3).
/// </summary>
public sealed class GrabPayloadVault
{
    private readonly ConcurrentDictionary<Guid, TorrentLocator> _payloads = new();

    /// <summary>Stores a payload.</summary>
    public void Put(Guid operationId, TorrentLocator locator) => _payloads[operationId] = locator;

    /// <summary>Returns a payload without removing it.</summary>
    public TorrentLocator? Get(Guid operationId) => _payloads.GetValueOrDefault(operationId);

    /// <summary>Discards a payload.</summary>
    public void Remove(Guid operationId) => _payloads.TryRemove(operationId, out _);
}

/// <summary>Serializes transitions of one operation, so Cancel and the hold's end can never both win.</summary>
public sealed class GrabLocks
{
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();

    /// <summary>Acquires exclusive access to one operation.</summary>
    public async Task<IDisposable> AcquireAsync(Guid operationId, CancellationToken cancellationToken)
    {
        var gate = _locks.GetOrAdd(operationId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Lease(gate);
    }

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }
}

/// <summary>The request after API validation.</summary>
/// <param name="SearchId">The search the release came from.</param>
/// <param name="ReleaseId">The release within that search.</param>
/// <param name="IdempotencyKey">The caller's idempotency key.</param>
/// <param name="Automatic">Whether automation makes the grab (P6.M3).</param>
/// <param name="UpgradeOperationId">The upgrade the grab belongs to (P6.M5).</param>
/// <param name="Mode">
/// <c>fill</c>, <c>add</c> or <c>replace</c> (season and series packs, 2026-10-08); null takes the default: fill where nothing is
/// held, add where something is.
/// </param>
/// <param name="AcceptRejected">
/// The person chose to grab a rejected release (user, 2026-10-10). Honoured for a person's grab only, never for automation,
/// and never for a release with no download link.
/// </param>
/// <param name="ReplaceTargets">
/// For a movie's or an episode's Replace: the name (<see cref="Import.PackReplaceService.Token"/>) of the files the person was
/// told it removes. A Replace whose files have changed since is refused (<see cref="ReplaceTargetsCheck"/>); absent,
/// the files held at the grab are taken, as before.
/// </param>
public sealed record GrabRequest(Guid SearchId, string ReleaseId, string IdempotencyKey, bool Automatic = false,
    Guid? UpgradeOperationId = null, string? Mode = null, bool AcceptRejected = false, string? ReplaceTargets = null);

/// <summary>
/// Refuses a Replace whose files are not the ones the person confirmed (Astra re-review of the web, P1 2): a version was added or
/// removed meanwhile. The 409 <c>replace_targets_changed</c> carries the files held now (<c>heldFiles</c>, <c>replaceTargets</c>),
/// so the picker asks again with the true number.
/// </summary>
public static class ReplaceTargetsCheck
{
    /// <summary>The refusal's stable code.</summary>
    public const string Changed = "replace_targets_changed";

    /// <summary>Throws when the person confirmed another set of files than <paramref name="targetsJson"/>.</summary>
    public static void ThrowIfChanged(string? confirmed, string targetsJson)
    {
        if (confirmed is null) return;
        var targets = Import.PackReplaceService.ReadTargets(targetsJson);
        var now = Import.PackReplaceService.Token(targets);
        if (string.Equals(now, confirmed, StringComparison.Ordinal)) return;
        throw new GrabException(409, Changed, "The files of this title changed since you confirmed; nothing was grabbed.")
        {
            Details = new Dictionary<string, object> { ["heldFiles"] = targets.Count, ["replaceTargets"] = now }
        };
    }
}

/// <summary>
/// The client-agnostic acquisition engine (P4.A5): persist intent, hold, submit once through the configured
/// driver, verify by identity lookup, and recover uncertain outcomes without blind resubmission.
/// </summary>
public sealed class GrabService(
    ModDbContext database,
    AcquisitionConfiguration configuration,
    DownloadClientDrivers drivers,
    ReleaseSearchCache searches,
    TorznabClient torznab,
    DownloadDestinationValidator destinations,
    GrabPayloadVault vault,
    GrabLocks locks,
    GrabHoldOptions hold,
    ReconciliationLibraryLock libraryLock,
    TimeProvider time,
    ILogger<GrabService> logger,
    Import.ImportMonitor? importMonitor = null,
    Import.ImportTickGate? importGate = null,
    MediaBrowser.Controller.Library.ILibraryManager? library = null)
{
    /// <summary>How long after submission an absent torrent still counts as possibly in flight.</summary>
    public static readonly TimeSpan AbsentGrace = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan SubmitTimeout = TimeSpan.FromSeconds(30);

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>Creates, or idempotently returns, a held grab. Access to the target is checked by the caller.</summary>
    /// <returns>The operation and whether this call created it.</returns>
    public async Task<(GrabOperation Operation, bool Created)> CreateAsync(Guid userId, GrabRequest request,
        Func<Entry, Episode?, bool> canAccess, CancellationToken cancellationToken,
        Func<CancellationToken, Task<string?>>? admit = null)
    {
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            request.SearchId.ToString("N") + "\n" + request.ReleaseId)));
        if (await KeyedAsync(userId, request.IdempotencyKey, fingerprint, canAccess, cancellationToken).ConfigureAwait(false) is { } replay)
            return (replay, false);

        var (snapshot, expired) = searches.Find(request.SearchId, userId);
        if (snapshot is null) throw new GrabException(404, "search_not_found", "This search is not available. Search again.");
        if (expired) throw new GrabException(410, "search_expired", "This search has expired. Search again.");
        var candidate = snapshot.Candidates.SingleOrDefault(value => value.ReleaseId == request.ReleaseId)
            ?? throw new GrabException(404, "release_not_found", "This release is not part of the search.");
        if (!candidate.Evaluation.Eligible)
        {
            // A rejection is soft (user, 2026-10-10): a person may still grab the release, and automation never does. A release
            // with no download link has nothing to grab, so that rejection stays hard.
            if (candidate.Evaluation.Rejections.Any(rejection => rejection.Code == "no_download_locator"))
                throw new GrabException(409, "release_rejected", "This release has no torrent or magnet link, so it cannot be grabbed.");
            if (!request.AcceptRejected || request.Automatic)
                throw new GrabException(409, "release_rejected", "This release was rejected; choose to add it anyway to grab it.");
            logger.LogInformation("Grab of {Release} accepted by choice despite rejections {Rejections}", request.ReleaseId,
                string.Join(", ", candidate.Evaluation.Rejections.Select(rejection => rejection.Code)));
        }
        var addVersion = snapshot.Intent == GrabIntents.AddVersion;
        // Add takes any release the person picks, a quality already held included: another profile's file or another file of
        // the same quality (user, 2026-10-29: "if I want to download 3 different profiles or the same quality profile but
        // different files - i should be able to do so"). Only Replace compares with what is held (P6.M6).
        if (addVersion && request.Mode == GrabModes.Replace && candidate.Parsed.Quality is { } quality && snapshot.HeldQualities.Contains(quality))
            throw new GrabException(409, "held_quality", "This quality is already in the library.");

        var target = snapshot.Target;
        if (request.Mode is not (null or GrabModes.Fill or GrabModes.Add or GrabModes.Replace))
            throw new GrabException(400, "invalid_mode", "The mode must be fill, add or replace.");
        var pack = ReleaseScopes.IsPack(target.Scope);
        if (!pack && request.Mode is { } asked && asked != (addVersion ? GrabModes.Add : GrabModes.Fill) &&
            !(addVersion && asked == GrabModes.Replace))
            throw new GrabException(400, "invalid_mode", addVersion
                ? "Another version is added or replaces what is held."
                : "This grab fills a title without a file.");
        var entry = await database.Entries.AsNoTracking().SingleOrDefaultAsync(value => value.Id == target.EntryId, cancellationToken)
            .ConfigureAwait(false);
        var episode = target.EpisodeId is { } episodeId
            ? await database.Episodes.AsNoTracking().SingleOrDefaultAsync(value => value.Id == episodeId && value.EntryId == target.EntryId,
                cancellationToken).ConfigureAwait(false)
            : null;
        // Access is rechecked at commit, even though the search was authorized earlier (P4.A1).
        if (entry is null || target.EpisodeId.HasValue && episode is null || !canAccess(entry, episode))
            throw new GrabException(404, "target_not_found", "The title is not available.");

        var state = await configuration.GetStateAsync(database, cancellationToken).ConfigureAwait(false);
        // Adding another version by hand never needs the switch; replacing what is held does, for a movie too (user, 2026-10-09
        // and 2026-10-28).
        if (request.Mode == GrabModes.Replace && !state.Settings.EpisodeUpgradesEnabled)
            throw new GrabException(409, ReplaceDisabled, ReplaceDisabledMessage);
        // A pack claims the episodes it will write: the missing ones to fill, every covered one to add or replace.
        var mode = pack ? GrabModes.Fill : addVersion ? request.Mode ?? GrabModes.Add : GrabModes.Fill;
        List<(Episode Episode, bool Held)> claimed = [];
        if (pack)
            (mode, claimed) = await PackClaimsAsync(entry, target, candidate, request.Mode, canAccess,
                request.Automatic, cancellationToken).ConfigureAwait(false);
        else if (episode is not null)
        {
            // Another version of an episode needs the file it was searched for; refused before the torrent is fetched, and
            // again under the library lease right before the claim is saved (RefreshClaimsAsync).
            if (addVersion && episode.State != FileState.OnDisk)
                throw new GrabException(409, "search_stale", "The episode no longer has the file this version was searched for. Search again.");
            claimed.Add((episode, episode.State == FileState.OnDisk));
        }
        if (!state.Ready)
            throw new GrabException(409, "acquisition_not_ready", "Acquisition is not ready: " + string.Join(", ", state.Blockers) + ".");
        await EnsureCurrentAsync(snapshot, candidate, state, cancellationToken).ConfigureAwait(false);
        var client = state.Client!;
        if (entry.TargetLibraryId is not { } libraryId || !destinations.Supports(client.LocalDirectory, libraryId))
            throw new GrabException(409, "destination_not_same_filesystem",
                "The download folder does not share a filesystem with this title's library.");

        var claimKeys = claimed.Select(item => ClaimKey(item.Episode.Id, ClaimsVersion(pack, addVersion, item.Held, mode))).ToArray();
        if (await ClaimConflictAsync(claimKeys, cancellationToken).ConfigureAwait(false) is { } claimedElsewhere)
            throw claimedElsewhere;

        TorrentLocator locator;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(SubmitTimeout);
            try
            {
                locator = await torznab.ResolveAsync(candidate.DownloadUrl, candidate.MagnetUrl, candidate.AllowedHosts, timeout.Token)
                    .ConfigureAwait(false);
            }
            catch (TorznabException error)
            {
                throw new GrabException(502, error.Code, error.Message);
            }
            catch (HttpRequestException)
            {
                throw new GrabException(502, "download_failed", "The torrent could not be downloaded from the indexer.");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new GrabException(504, "download_timeout", "The indexer did not deliver the torrent in time.");
            }
        }

        if (candidate.InfoHash is { } advertised && advertised != locator.InfoHash)
            throw new GrabException(409, "hash_mismatch", "The torrent does not match the infohash the indexer advertised.");
        // The search could not see a hash the indexer did not advertise, and a blocklist action can postdate the search:
        // the current blocklist is read again with the resolved hash (whole-review chunk 2a, P2 5).
        if (await BlocklistedAsync(locator.InfoHash, candidate.IndexerId, candidate.SourceGuid, cancellationToken).ConfigureAwait(false))
            throw new GrabException(409, "release_blocklisted", "An administrator blocked this release; it is not grabbed again.");
        // The torrent this plugin still seeds for this title, whose library file was deleted since, is imported again from the
        // seeding copy instead of being downloaded twice (user, 2026-10-28), as another version too: Add keeps the files held and
        // Replace removes them once it is bound, as a downloaded one would (user, 2026-10-28).
        if (!pack && !request.Automatic &&
            await ReimportAsync(userId, request, fingerprint, entry, episode, libraryId, client.Id, locator.InfoHash, canAccess,
                addVersion ? mode : null, cancellationToken).ConfigureAwait(false) is { } reimported)
            return (reimported, false);

        var now = Now;
        var operation = new GrabOperation
        {
            RequestedBy = userId, IdempotencyKey = request.IdempotencyKey, RequestFingerprint = fingerprint,
            EntryId = entry.Id, EpisodeId = episode?.Id,
            // An added version relaxes the one-active-grab rule for its own snapshot only: it owns a separate key. A pack owns
            // one key per scope, so one pack per season (or per series) is active at a time.
            ActiveTarget = pack
                ? PackKey(entry.Id, target.Scope == ReleaseScopes.Season ? target.SeasonNumber : null)
                : TargetKey(entry.Id, episode?.Id) + (addVersion ? "+add" : string.Empty),
            Scope = target.Scope, SeasonNumber = pack ? target.SeasonNumber : null, Mode = mode,
            Intent = snapshot.Intent, Automatic = request.Automatic, UpgradeOperationId = request.UpgradeOperationId,
            ActiveHash = HashKey(client.Id, locator.InfoHash), SearchId = snapshot.SearchId, ReleaseId = candidate.ReleaseId,
            IndexerId = candidate.IndexerId, IndexerName = candidate.IndexerName, SourceGuid = candidate.SourceGuid,
            RawTitle = candidate.RawTitle, ParsedJson = JsonSerializer.Serialize(candidate.Parsed), Size = candidate.Size ?? locator.Size,
            ProfileId = snapshot.Profile.Id, ProfileRevision = snapshot.Profile.Revision, ScoringVersion = ReleaseEvaluator.Version,
            Score = candidate.Evaluation.Score, DownloadClientId = client.Id, DownloadClientRevision = client.Revision,
            InfoHash = locator.InfoHash, Label = client.Label,
            SeedRatio = candidate.SeedRatio, SeedMinutes = candidate.SeedMinutes, State = GrabStates.Pending,
            CreatedAt = now, UpdatedAt = now, HoldUntil = now + hold.Hold
        };
        // Every grab downloads into a new folder of its own under the configured one (prod safety review 2, finding 3): a torrent
        // whose file names match an older download's never writes into that file, which may be hardlinked into a library. The
        // folder must not exist yet; the client creates it.
        operation.DownloadDirectory = GrabFolder(client.DownloadDirectory, operation.Id);
        if (Path.Exists(GrabFolder(client.LocalDirectory, operation.Id)))
            throw new GrabException(409, "download_folder_exists", "The grab's own download folder already exists; nothing was sent.");
        // The library lease makes the insert atomic with entry removal, which checks for active grabs under it.
        // Admission is one step with the insert (Codex round 2 P2): the target is read and checked again here, after the
        // torrent was fetched, under the library lease that changes to its monitoring take too, and every grab is inserted
        // under one process-wide gate, so a limit checked by the caller's admission still holds when the row is saved.
        await using (await libraryLock.AcquireAsync(libraryId, cancellationToken).ConfigureAwait(false))
        {
            await AdmissionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var current = await database.Entries.AsNoTracking().SingleOrDefaultAsync(value => value.Id == entry.Id, cancellationToken)
                    .ConfigureAwait(false);
                var currentEpisode = episode is null ? null
                    : await database.Episodes.AsNoTracking().SingleOrDefaultAsync(value => value.Id == episode.Id, cancellationToken)
                        .ConfigureAwait(false);
                if (current is null || episode is not null && currentEpisode is null || !canAccess(current, currentEpisode))
                    throw new GrabException(404, "target_not_found", "The title is not available.");
                if (admit is not null && await admit(cancellationToken).ConfigureAwait(false) is { } refusal)
                    throw new GrabException(409, refusal, "The grab was not admitted: " + refusal + ".");
                // Whether each claimed episode holds a file is read again here, under the library lease and the admission
                // gate, right before the claims are saved: a file removed (or imported) while the torrent was fetched changes
                // the episode's key and the import's intent, so a missing episode is claimed under its own key and no other
                // grab can acquire it at the same time (Codex re-review of the pack plugin, finding 3).
                claimed = await RefreshClaimsAsync(claimed, pack, addVersion, mode, cancellationToken).ConfigureAwait(false);
                claimKeys = claimed.Select(item => ClaimKey(item.Episode.Id, ClaimsVersion(pack, addVersion, item.Held, mode))).ToArray();
                // A movie's or an episode's Replace removes what it holds now, at the grab, not what it holds when the file arrives
                // (Codex review of the movie Replace, P1 1); fixed under the library lease the version writers take.
                operation.ReplaceTargets = !pack && mode == GrabModes.Replace
                    ? await Import.PackReplaceService.SnapshotTargetsAsync(database, entry.Id, episode?.Id, Guid.Empty, null, cancellationToken)
                        .ConfigureAwait(false)
                    : null;
                // The key is read again in both of its stores right before it is written, under the gate every grab and
                // re-import writes under (Codex re-review of P4.FU29).
                if (await KeyedAsync(userId, request.IdempotencyKey, fingerprint, canAccess, cancellationToken).ConfigureAwait(false) is { } keyed)
                    return (keyed, false);
                // Only the files the person was told about: a version added or removed since the search refuses the Replace, and
                // the picker asks again (Astra re-review of the web, P1 2).
                if (operation.ReplaceTargets is { } fixedTargets) ReplaceTargetsCheck.ThrowIfChanged(request.ReplaceTargets, fixedTargets);
                database.GrabOperations.Add(operation);
                foreach (var (claimedEpisode, held) in claimed)
                    database.GrabClaims.Add(new GrabClaim
                    {
                        GrabId = operation.Id, EpisodeId = claimedEpisode.Id, Held = held, CreatedAt = now,
                        ActiveKey = ClaimKey(claimedEpisode.Id, ClaimsVersion(pack, addVersion, held, mode))
                    });
                try
                {
                    await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (DbUpdateException error) when (error.InnerException is SqliteException { SqliteErrorCode: 19 })
                {
                    database.ChangeTracker.Clear();
                    if (await KeyedAsync(userId, request.IdempotencyKey, fingerprint, canAccess, cancellationToken).ConfigureAwait(false) is { } concurrent)
                        return (concurrent, false);
                    var owner = await database.GrabOperations.AsNoTracking()
                        .FirstOrDefaultAsync(value => value.ActiveTarget == operation.ActiveTarget, cancellationToken).ConfigureAwait(false);
                    if (owner is not null)
                        throw new GrabException(409, "grab_active", "Another grab for this title is still active.", owner.Id);
                    if (await ClaimConflictAsync(claimKeys, cancellationToken).ConfigureAwait(false) is { } conflict)
                        throw conflict;
                    owner = await database.GrabOperations.AsNoTracking()
                        .FirstOrDefaultAsync(value => value.ActiveHash == operation.ActiveHash, cancellationToken).ConfigureAwait(false);
                    throw new GrabException(409, "duplicate_hash", "This torrent is already owned by another grab.", owner?.Id);
                }
            }
            finally
            {
                AdmissionGate.Release();
            }
        }

        vault.Put(operation.Id, locator);
        logger.LogInformation("Held grab {Operation} for {Entry} until {HoldUntil}", operation.Id, entry.Id, operation.HoldUntil);
        // A title with a grab on its way is no longer Available in the notifications bar: deleted by its key once the grab is
        // saved, never in the grab's own save, so the row already gone (pruned meanwhile) or any failure here cannot undo the
        // admitted grab (Codex review of nb, P2 1).
        try
        {
            await NotificationStore.DropAvailableAsync(database, entry.Id, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            logger.LogWarning("JellyfinMod could not drop the Available notification of {Entry}: {Error}", entry.Id, error.Message);
        }

        return (operation, true);
    }

    /// <summary>
    /// Imports a release again from the copy the client still seeds (user, 2026-10-28): a grab of a torrent that an earlier grab
    /// of the same title still owns in the client (its hash still held), whose import completed and none is open, starts a new
    /// import of that earlier grab instead of a second download, which the client would refuse as a duplicate anyway. The
    /// earlier grab holds the title again while the import runs (and an episode's claim, so no pack takes it meanwhile), so the
    /// picker follows it as its added row, and the finished import's seed release is closed, so the queue shows the one new row
    /// and the new import's seed release takes over. A grab already importing the copy is returned as it is. The request's key
    /// is saved with what it started, so a replay gets the same grab back. Null when the torrent is not such a copy (another
    /// title, a pack, a seed release under way, nothing imported yet): the grab goes on as before. With <paramref name="versionMode"/>
    /// (Get Another Quality: add or replace) the copy is imported as another version in that mode; a copy whose file is still
    /// bound in the library is refused as already there.
    /// </summary>
    /// <remarks>
    /// Runs under the import tick gate, taken before the library lease as the monitor takes them (Codex review of P4.FU29,
    /// finding 1): a seed release tick that read the old seed release finishes first, and everything is read again after it.
    /// </remarks>
    private async Task<GrabOperation?> ReimportAsync(Guid userId, GrabRequest request, string fingerprint, Entry entry, Episode? episode,
        Guid libraryId, Guid clientId, string infoHash, Func<Entry, Episode?, bool> canAccess, string? versionMode,
        CancellationToken cancellationToken)
    {
        var addVersion = versionMode is not null;
        var hashKey = HashKey(clientId, infoHash);
        var targetKey = TargetKey(entry.Id, episode?.Id) + (addVersion ? "+add" : string.Empty);
        var claimKey = episode is null ? null : ClaimKey(episode.Id, addVersion);
        if (!await database.GrabOperations.AsNoTracking().AnyAsync(value => value.ActiveHash == hashKey, cancellationToken).ConfigureAwait(false))
            return null;
        GrabOperation owner;
        ImportOperation import;
        await using (importGate is null ? null : await importGate.AcquireAsync(cancellationToken).ConfigureAwait(false))
        await using (await libraryLock.AcquireAsync(libraryId, cancellationToken).ConfigureAwait(false))
        {
            await AdmissionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                database.ChangeTracker.Clear();
                // The same request again while the first was waiting for the gates.
                if (await KeyedAsync(userId, request.IdempotencyKey, fingerprint, canAccess, cancellationToken).ConfigureAwait(false) is { } answered)
                    return answered;
                var found = await database.GrabOperations.SingleOrDefaultAsync(value => value.ActiveHash == hashKey, cancellationToken)
                    .ConfigureAwait(false);
                if (found is null || found.State != GrabStates.Accepted || ReleaseScopes.IsPack(found.Scope) || found.EntryId != entry.Id ||
                    found.EpisodeId != episode?.Id)
                    return null;
                owner = found;
                var now = Now;
                var key = new GrabRequestKey
                {
                    RequestedBy = userId, IdempotencyKey = request.IdempotencyKey, RequestFingerprint = fingerprint, GrabId = owner.Id,
                    CreatedAt = now
                };
                var imports = await database.ImportOperations.Where(value => value.GrabId == owner.Id).ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (imports.Any(value => ImportStates.Open.Contains(value.State)))
                {
                    database.GrabRequestKeys.Add(key);
                    await SaveAnswerAsync(cancellationToken).ConfigureAwait(false);
                    return owner;
                }

                if (owner.ActiveTarget is not null || !imports.Any(value => value.State == ImportStates.Completed)) return null;
                // The copy's own file still in the library: there is nothing to import again.
                var bound = imports.Where(value => value.BindingId.HasValue).Select(value => value.BindingId!.Value).ToList();
                if (await database.EntryBindings.AnyAsync(value => bound.Contains(value.Id), cancellationToken).ConfigureAwait(false) ||
                    await database.EpisodeBindings.AnyAsync(value => bound.Contains(value.Id), cancellationToken).ConfigureAwait(false))
                    throw new GrabException(409, "duplicate_hash", "This release is already in your library.", owner.Id);
                var seeds = await database.SeedReleaseOperations
                    .Where(value => value.GrabId == owner.Id && SeedReleaseStates.Open.Contains(value.State)).ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                // A seeding copy being released may be gone from the client any moment: never imported from.
                if (seeds.Any(value => value.State == SeedReleaseStates.Removing)) return null;
                // Nor one that was emptied, or is being (ip.53): there is no episode in it any more.
                if (await database.SeedReleaseOperations.AnyAsync(value => value.GrabId == owner.Id && (value.Reason == SeedReleaseReasons.Emptied ||
                        value.Reason == SeedReleaseReasons.Emptying), cancellationToken).ConfigureAwait(false))
                    return null;
                // A Replace from the seeding copy removes what the title holds now, as a new Replace grab does (P1 1), and only the
                // files the person confirmed (Astra re-review of the web, P1 2); checked before anything is written.
                var replaceTargets = versionMode == GrabModes.Replace
                    ? await Import.PackReplaceService.SnapshotTargetsAsync(database, entry.Id, episode?.Id, Guid.Empty, null, cancellationToken)
                        .ConfigureAwait(false)
                    : null;
                if (replaceTargets is not null) ReplaceTargetsCheck.ThrowIfChanged(request.ReplaceTargets, replaceTargets);
                import = await Import.ImportService.CreateForGrabAsync(database, owner, now, cancellationToken).ConfigureAwait(false)
                    ?? throw new GrabException(404, "target_not_found", "The title is not available.");
                import.Intent = addVersion ? GrabIntents.AddVersion : GrabIntents.Acquire;
                // The import reads its grab's mode: Replace takes the files held when it completes, as a downloaded one does.
                owner.Mode = versionMode ?? GrabModes.Fill;
                owner.ReplaceTargets = replaceTargets;
                owner.ActiveTarget = targetKey;
                owner.UpdatedAt = now;
                // The episode is claimed again under its acquire key, so a pack covering it is refused while it imports (Codex
                // review of P4.FU29, finding 2); releasing the target clears the claim again (the GrabClaimRelease trigger).
                if (episode is not null)
                {
                    var claim = await database.GrabClaims.SingleOrDefaultAsync(value => value.GrabId == owner.Id && value.EpisodeId == episode.Id,
                        cancellationToken).ConfigureAwait(false);
                    if (claim is null)
                        database.GrabClaims.Add(claim = new GrabClaim { GrabId = owner.Id, EpisodeId = episode.Id, CreatedAt = now });
                    claim.ActiveKey = claimKey;
                    claim.Held = addVersion;
                }

                foreach (var seed in seeds)
                {
                    seed.State = SeedReleaseStates.Cancelled;
                    seed.Reason = SeedReleaseReasons.Reimported;
                    seed.CompletedAt = seed.UpdatedAt = now;
                }

                // Saved with the import it starts (Codex review of P4.FU29, finding 3).
                database.GrabRequestKeys.Add(key);
                await SaveAnswerAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                AdmissionGate.Release();
            }
        }

        logger.LogInformation("Grab {Operation} imports {Entry} again from its seeding copy (import {Import})", owner.Id, entry.Id, import.Id);
        importMonitor?.Wake();
        return owner;

        async Task SaveAnswerAsync(CancellationToken token)
        {
            try
            {
                await database.SaveChangesAsync(token).ConfigureAwait(false);
            }
            catch (DbUpdateException error) when (error.InnerException is SqliteException { SqliteErrorCode: 19 })
            {
                database.ChangeTracker.Clear();
                var holder = await database.GrabOperations.AsNoTracking()
                    .FirstOrDefaultAsync(value => value.ActiveTarget == targetKey, token).ConfigureAwait(false);
                var claimHolder = claimKey is null ? null : await database.GrabClaims.AsNoTracking()
                    .FirstOrDefaultAsync(value => value.ActiveKey == claimKey, token).ConfigureAwait(false);
                throw new GrabException(409, "grab_active", "Another grab for this title is still active.", holder?.Id ?? claimHolder?.GrabId);
            }
        }
    }

    /// <summary>
    /// The grab a request with this key already got, from either store: a grab made with it, or one that answered it by importing
    /// again (P4.FU29). A key used for another release is refused, and the grab answers only for a target the requester may
    /// still read. Null when the key is new.
    /// </summary>
    private async Task<GrabOperation?> KeyedAsync(Guid userId, string key, string fingerprint, Func<Entry, Episode?, bool> canAccess,
        CancellationToken cancellationToken)
    {
        if (await FindByKeyAsync(userId, key, cancellationToken).ConfigureAwait(false) is { } made)
        {
            await AuthorizeReplayAsync(made, canAccess, cancellationToken).ConfigureAwait(false);
            return Replay(made, fingerprint);
        }

        var answered = await database.GrabRequestKeys.AsNoTracking()
            .SingleOrDefaultAsync(value => value.RequestedBy == userId && value.IdempotencyKey == key, cancellationToken).ConfigureAwait(false);
        if (answered is null) return null;
        var grab = await database.GrabOperations.AsNoTracking().SingleAsync(value => value.Id == answered.GrabId, cancellationToken)
            .ConfigureAwait(false);
        await AuthorizeReplayAsync(grab, canAccess, cancellationToken).ConfigureAwait(false);
        return answered.RequestFingerprint == fingerprint
            ? grab
            : throw new GrabException(409, "idempotency_conflict", "This idempotency key was used for a different release.", grab.Id);
    }

    /// <summary>
    /// The claims as they stand when they are saved: each episode's file state read again. A pack keeps its episodes and takes
    /// each one's key from what it holds now; a fill pack none of whose episodes is still without a file is refused. Another
    /// version of one episode needs the file it was searched for: an episode without it is refused whatever an earlier read saw,
    /// so the grab cannot add a version beside nothing while another grab acquires the episode.
    /// </summary>
    private async Task<List<(Episode Episode, bool Held)>> RefreshClaimsAsync(List<(Episode Episode, bool Held)> claimed, bool pack,
        bool addVersion, string mode, CancellationToken cancellationToken)
    {
        if (claimed.Count == 0) return claimed;
        var claimedIds = claimed.Select(item => item.Episode.Id).ToArray();
        var states = await database.Episodes.AsNoTracking().Where(value => claimedIds.Contains(value.Id))
            .ToDictionaryAsync(value => value.Id, value => value.State, cancellationToken).ConfigureAwait(false);
        var refreshed = claimed.Where(item => states.ContainsKey(item.Episode.Id))
            .Select(item => (Episode: item.Episode, Held: states[item.Episode.Id] == FileState.OnDisk)).ToList();
        if (refreshed.Count != claimed.Count) throw new GrabException(404, "target_not_found", "The title is not available.");
        if (pack && mode == GrabModes.Fill && refreshed.All(item => item.Held))
            throw new GrabException(409, "nothing_to_fill", "Every episode this pack covers already has a file.");
        // Whatever an earlier read saw (Codex pack re-review 2, P2 2): a cached search can predate the file's removal, so the
        // grab's first read already sees the episode missing, and a "+add" claim beside nothing would let another grab acquire it.
        if (!pack && addVersion && refreshed.Any(item => !item.Held))
            throw new GrabException(409, "search_stale", "The episode no longer has the file this version was searched for. Search again.");
        return refreshed;
    }

    /// <summary>
    /// The mode and the claims of a pack grab, read again from the current episodes: <c>fill</c> claims the covered episodes
    /// without a file, <c>add</c> and <c>replace</c> every covered episode. The default is fill where nothing is held, add where
    /// something is. Adding beside a held episode's file never needs episode upgrades; replacing it does, and is refused before
    /// this is reached (user, 2026-10-09).
    /// </summary>
    private async Task<(string Mode, List<(Episode Episode, bool Held)> Claims)> PackClaimsAsync(Entry entry, ReleaseTarget target,
        ReleaseCandidate candidate, string? requested, Func<Entry, Episode?, bool> canAccess,
        bool automatic, CancellationToken cancellationToken)
    {
        // A partial pack claims only the episodes it holds (prefer-packs answer 2, 2026-11-29; Get a Release, 2026-12-13).
        var ids = ReleaseTargets.Holds(target, candidate.Parsed).Select(covered => covered.Id).ToArray();
        var episodes = await database.Episodes.AsNoTracking().Where(value => value.EntryId == entry.Id && ids.Contains(value.Id))
            .OrderBy(value => value.SeasonNumber).ThenBy(value => value.EpisodeNumber).ToListAsync(cancellationToken).ConfigureAwait(false);
        // Automation fills only what it wants (monitored, without a file), or adds a copy for phones beside episodes that hold
        // files (Phase 12 M36, "Also get a 1080p copy for phones"); it never replaces.
        if (automatic)
        {
            if (requested is not (null or GrabModes.Fill or GrabModes.Add))
                throw new GrabException(400, "invalid_mode", "Automation only fills episodes without a file or adds a copy for phones.");
            var adds = requested == GrabModes.Add;
            episodes = episodes.Where(value => (adds ? value.State == FileState.OnDisk : value.State != FileState.OnDisk) && canAccess(entry, value))
                .ToList();
        }
        else if (episodes.Any(value => !canAccess(entry, value)))
        {
            throw new GrabException(404, "target_not_found", "The title is not available.");
        }

        var anyHeld = episodes.Any(value => value.State == FileState.OnDisk);
        var mode = requested ?? (anyHeld ? GrabModes.Add : GrabModes.Fill);
        var claims = episodes.Where(value => mode != GrabModes.Fill || value.State != FileState.OnDisk)
            .Select(value => (value, value.State == FileState.OnDisk)).ToList();
        if (claims.Count == 0)
            throw new GrabException(409, "nothing_to_fill", "Every episode this pack covers already has a file.");
        return (mode, claims);
    }

    /// <summary>
    /// The <c>grab_active</c> refusal naming the episodes another grab already claims under the same keys, or null when none
    /// is claimed.
    /// </summary>
    private async Task<GrabException?> ClaimConflictAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken)
    {
        if (keys.Count == 0) return null;
        var taken = await database.GrabClaims.AsNoTracking().Where(claim => claim.ActiveKey != null && keys.Contains(claim.ActiveKey))
            .Join(database.Episodes.AsNoTracking(), claim => claim.EpisodeId, episode => episode.Id,
                (claim, episode) => new { claim.GrabId, episode.SeasonNumber, episode.EpisodeNumber })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (taken.Count == 0) return null;
        var names = string.Join(", ", taken.OrderBy(item => item.SeasonNumber).ThenBy(item => item.EpisodeNumber)
            .Select(item => $"S{item.SeasonNumber:00}E{item.EpisodeNumber:00}"));
        return new GrabException(409, "grab_active", "Another grab is still active for " + names + ".", taken[0].GrabId);
    }

    /// <summary>
    /// Whether an operation is automation's copy for phones (Phase 12 M36): an automatic Add that no upgrade made. Automation
    /// adds a version only for that, or for an upgrade in add mode, which carries its upgrade operation.
    /// </summary>
    public static bool IsPhoneCopyAdd(GrabOperation operation) =>
        operation.Automatic && operation.Mode == GrabModes.Add && operation.UpgradeOperationId is null;

    /// <summary>
    /// Why automation would no longer make this automatic grab, or null while it still would: automation on, the target
    /// monitored and still without a file (or still holding the one an upgrade replaces), and the switch for its kind of grab
    /// still on: episode upgrades for an episode upgrade or extra version, reacquisition for a reclaimed title (final review 2,
    /// finding 1). A copy for phones is still wanted while its switch is on and the title (any claimed episode, for a pack)
    /// holds files and still none at 1080p or below (Codex review of Phase 12, P1); it never needs the episode upgrades switch,
    /// since it replaces nothing.
    /// </summary>
    private async Task<string?> AutomaticBlockAsync(GrabOperation operation, Entry entry, AcquisitionSettings settings,
        CancellationToken cancellationToken)
    {
        if (!settings.AutomationEnabled) return "automation_disabled";
        if (!entry.Monitored) return "no_longer_wanted";
        if (IsPhoneCopyAdd(operation))
        {
            if (!settings.FetchPhoneCopies) return "phone_copies_disabled";
            var targets = ReleaseScopes.IsPack(operation.Scope)
                ? await database.GrabClaims.AsNoTracking().Where(claim => claim.GrabId == operation.Id)
                    .Join(database.Episodes.AsNoTracking(), claim => claim.EpisodeId, value => value.Id, (claim, value) => value)
                    .ToListAsync(cancellationToken).ConfigureAwait(false)
                : operation.EpisodeId is { } phoneEpisodeId
                    ? await database.Episodes.AsNoTracking().Where(value => value.Id == phoneEpisodeId).ToListAsync(cancellationToken).ConfigureAwait(false)
                    : null;
            if (targets is null)
                return entry.State == FileState.OnDisk &&
                    await JellyfinMod.Services.Automation.PhoneCopies.MissingAsync(database, entry.Id, null, library, cancellationToken).ConfigureAwait(false)
                    ? null : "no_longer_wanted";
            foreach (var target in targets)
                if (await WantsPhoneCopyAsync(entry.Id, target, cancellationToken).ConfigureAwait(false))
                    return null;
            return "no_longer_wanted";
        }
        if (ReleaseScopes.IsPack(operation.Scope))
        {
            // A pack is still wanted while one of the episodes it claimed is monitored and still without a file.
            var claimedIds = await database.GrabClaims.AsNoTracking().Where(claim => claim.GrabId == operation.Id)
                .Select(claim => claim.EpisodeId).ToListAsync(cancellationToken).ConfigureAwait(false);
            var wanted = await database.Episodes.AsNoTracking().Where(value => claimedIds.Contains(value.Id))
                .Select(value => new { value.Monitored, value.State }).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (!wanted.Any(value => value.Monitored && value.State != FileState.OnDisk)) return "no_longer_wanted";
            return wanted.Where(value => value.Monitored && value.State != FileState.OnDisk).All(value => value.State == FileState.Reclaimed) &&
                !settings.ReacquireReclaimed ? "reacquire_disabled" : null;
        }
        var episode = operation.EpisodeId is { } episodeId
            ? await database.Episodes.AsNoTracking().SingleOrDefaultAsync(value => value.Id == episodeId, cancellationToken).ConfigureAwait(false)
            : null;
        if (operation.EpisodeId.HasValue && episode is not { Monitored: true }) return "no_longer_wanted";
        var state = episode?.State ?? entry.State;
        var upgrade = operation.UpgradeOperationId.HasValue;
        if (upgrade ? state != FileState.OnDisk : state == FileState.OnDisk) return "no_longer_wanted";
        if (episode is not null && (upgrade || operation.Intent == GrabIntents.AddVersion) && !settings.EpisodeUpgradesEnabled)
            return "episode_upgrades_disabled";
        return state == FileState.Reclaimed && !settings.ReacquireReclaimed ? "reacquire_disabled" : null;
    }

    /// <summary>Whether an episode still wants automation's copy for phones: monitored, holding files, and none at 1080p or below.</summary>
    private async Task<bool> WantsPhoneCopyAsync(Guid entryId, Episode episode, CancellationToken cancellationToken) =>
        episode.Monitored && episode.State == FileState.OnDisk &&
        await JellyfinMod.Services.Automation.PhoneCopies.MissingAsync(database, entryId, episode.Id, library, cancellationToken)
            .ConfigureAwait(false);

    /// <summary>
    /// Drops the claims of a pack for phones whose episode stopped wanting the copy during the hold (unmonitored, its file gone,
    /// or a copy for phones held by now), so no import is made for them; the episodes still wanting it go ahead (Codex re-review
    /// of Phase 12, P2). Saved with the caller's changes.
    /// </summary>
    private async Task DropUnwantedPhoneClaimsAsync(GrabOperation operation, Guid entryId, CancellationToken cancellationToken)
    {
        if (!IsPhoneCopyAdd(operation) || !ReleaseScopes.IsPack(operation.Scope)) return;
        var claims = await database.GrabClaims.Where(claim => claim.GrabId == operation.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = claims.Select(claim => claim.EpisodeId).ToList();
        var episodes = await database.Episodes.AsNoTracking().Where(value => ids.Contains(value.Id))
            .ToDictionaryAsync(value => value.Id, cancellationToken).ConfigureAwait(false);
        foreach (var claim in claims)
            if (!episodes.TryGetValue(claim.EpisodeId, out var episode) ||
                !await WantsPhoneCopyAsync(entryId, episode, cancellationToken).ConfigureAwait(false))
                database.GrabClaims.Remove(claim);
    }

    /// <summary>Serializes every grab's final admission and insert in this process (Codex round 2 P2).</summary>
    private static readonly SemaphoreSlim AdmissionGate = new(1, 1);

    /// <summary>Cancels a held grab; repeating it returns the same cancelled operation without another event.</summary>
    public async Task<GrabOperation> CancelAsync(Guid operationId, Guid userId, CancellationToken cancellationToken)
    {
        using var lease = await locks.AcquireAsync(operationId, cancellationToken).ConfigureAwait(false);
        database.ChangeTracker.Clear();
        var operation = await database.GrabOperations.SingleOrDefaultAsync(value => value.Id == operationId, cancellationToken)
            .ConfigureAwait(false) ?? throw new GrabException(404, "grab_not_found", "The grab does not exist.");
        if (operation.State == GrabStates.Cancelled) return operation;
        if (operation.State != GrabStates.Pending)
            throw new GrabException(409, "grab_not_cancellable", "The grab was already sent to the download client.", operation.Id);
        operation.State = GrabStates.Cancelled;
        operation.CancelledAt = operation.UpdatedAt = Now;
        operation.CancelledBy = userId;
        Release(operation);
        AddHistory(operation, "grab_cancelled", "Cancelled grab of " + Describe(operation) + " before it was sent");
        await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        vault.Remove(operation.Id);
        return operation;
    }

    /// <summary>Submits a grab whose hold has ended. Anything but a held operation is left alone.</summary>
    public async Task DispatchAsync(Guid operationId, CancellationToken cancellationToken)
    {
        using var lease = await locks.AcquireAsync(operationId, cancellationToken).ConfigureAwait(false);
        database.ChangeTracker.Clear();
        var operation = await database.GrabOperations.SingleOrDefaultAsync(value => value.Id == operationId, cancellationToken)
            .ConfigureAwait(false);
        if (operation is null || operation.State != GrabStates.Pending) return;
        if (vault.Get(operationId) is not { } locator)
        {
            await FailAsync(operation, "interrupted_before_submit", false).ConfigureAwait(false);
            return;
        }

        // Nothing below trusts the request: configuration, destination and target are validated again at submission.
        var state = await configuration.GetStateAsync(database, cancellationToken).ConfigureAwait(false);
        var entry = operation.EntryId is { } entryId
            ? await database.Entries.AsNoTracking().SingleOrDefaultAsync(value => value.Id == entryId, cancellationToken).ConfigureAwait(false)
            : null;
        // Turning automation off stops its held grabs too; the hold is for a person to cancel, not an exemption
        // (whole-review chunk 2a, P2 2).
        var failure = !state.Ready ? "acquisition_not_ready"
            : state.Client!.Id != operation.DownloadClientId || state.Client.Revision != operation.DownloadClientRevision ? "configuration_changed"
            : entry?.TargetLibraryId is not { } libraryId ? "target_not_found"
            : !destinations.Supports(state.Client.LocalDirectory, libraryId) ? "destination_not_same_filesystem"
            : null;
        // An automatic grab is sent only while its target is still one automation would grab: monitored, and still without
        // a file (or still holding the one an upgrade replaces). The hold is the window to change that (Codex round 2 P2).
        if (failure is null && operation.Automatic)
            failure = await AutomaticBlockAsync(operation, entry!, state.Settings, cancellationToken).ConfigureAwait(false);
        if (failure is null && operation.InfoHash is { } hash &&
            await BlocklistedAsync(hash, operation.IndexerId, operation.SourceGuid, cancellationToken).ConfigureAwait(false))
            failure = "release_blocklisted";
        if (failure is not null)
        {
            await FailAsync(operation, failure, false).ConfigureAwait(false);
            return;
        }

        var driver = drivers.Get(state.Client!.Kind)!;
        DownloadClientConnection connection;
        try
        {
            connection = await configuration.ConnectAsync(state.Client, cancellationToken).ConfigureAwait(false);
            // A matching torrent that exists before this operation sends anything belongs to someone else.
            if (await driver.FindAsync(connection, operation.InfoHash!, cancellationToken).ConfigureAwait(false) is not null)
            {
                await FailAsync(operation, "client_torrent_exists", false).ConfigureAwait(false);
                return;
            }
        }
        catch (Exception error) when (error is DownloadClientRejectedException or DownloadClientUnavailableException or
            HttpRequestException or TaskCanceledException)
        {
            await FailAsync(operation, error switch
            {
                DownloadClientRejectedException rejected => rejected.Code,
                DownloadClientUnavailableException unavailable => unavailable.Code,
                _ => "client_unreachable"
            }, false).ConfigureAwait(false);
            return;
        }

        // The target is checked once more, and the grab committed to submitting, under the library lease a change to its
        // monitoring saves under: a title unmonitored while the client was asked is not sent (Codex delta review 2).
        // The switches and the client are read once more under the settings gate every settings change saves under: grabbing or
        // automation turned off, or the client changed, while the client was asked, stops the grab (final review, finding 3).
        // The settings gate is taken before the library lease, in the one order every holder of both keeps: settings, then the
        // retention execution gate, then the library locks (Codex re-review of the movie Replace: a switch-off waiting for a
        // removal that waited for this library while this waited for the settings gate was a deadlock).
        await using (await JellyfinMod.Api.SettingsMutationGate.AcquireAsync(cancellationToken).ConfigureAwait(false))
        await using (await libraryLock.AcquireAsync(entry!.TargetLibraryId!.Value, cancellationToken).ConfigureAwait(false))
        {
            var current = await database.Entries.AsNoTracking().SingleOrDefaultAsync(value => value.Id == entry.Id, cancellationToken)
                .ConfigureAwait(false);
            var settings = await database.AcquisitionSettings.AsNoTracking()
                .SingleOrDefaultAsync(value => value.Id == AcquisitionSettings.SingletonId, cancellationToken).ConfigureAwait(false);
            var client = await database.AcquisitionDownloadClients.AsNoTracking()
                .SingleOrDefaultAsync(value => value.Id == operation.DownloadClientId, cancellationToken).ConfigureAwait(false);
            var changed = settings is null ? "configuration_changed"
                : current is null ? "target_not_found"
                : settings.DownloadClientId != operation.DownloadClientId || client is null || !client.Enabled ||
                  client.Revision != operation.DownloadClientRevision ? "configuration_changed"
                : null;
            // Every switch that applies to an automatic grab is read here too, under the gate its change saves under.
            if (changed is null && operation.Automatic)
                changed = await AutomaticBlockAsync(operation, current!, settings!, cancellationToken).ConfigureAwait(false);
            if (changed is not null)
            {
                await FailAsync(operation, changed, false).ConfigureAwait(false);
                return;
            }

            await DropUnwantedPhoneClaimsAsync(operation, current!.Id, cancellationToken).ConfigureAwait(false);
            operation.State = GrabStates.Submitting;
            operation.SubmittedAt = operation.UpdatedAt = Now;
            await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        }

        vault.Remove(operationId);

        var submission = new DownloadSubmission(operation.Id, operation.InfoHash!, locator.Metainfo, locator.MagnetUri,
            [operation.Label, OwnerLabel(operation.Id)], operation.DownloadDirectory);
        SubmissionResult result;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(SubmitTimeout);
            try
            {
                result = await driver.SubmitAsync(connection, submission, timeout.Token).ConfigureAwait(false);
            }
            catch (DownloadClientRejectedException rejected)
            {
                await FailAsync(operation, rejected.Code, true).ConfigureAwait(false);
                return;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // The request may have reached the client: never resubmit, resolve by identity lookup instead.
                logger.LogWarning("Grab {Operation} submission outcome is unknown: {Error}", operation.Id, error.GetType().Name);
                await MarkUnknownAsync(operation, "client_unconfirmed").ConfigureAwait(false);
                return;
            }
        }

        if (result == SubmissionResult.Duplicate)
        {
            // An unrelated torrent appeared between the check and the add; it is never claimed.
            await FailAsync(operation, "client_torrent_exists", true).ConfigureAwait(false);
            return;
        }

        await VerifyAsync(operation, driver, connection, allowSettingsRepair: true, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves an operation by client identity lookup: after a restart, a lost response or an administrator's
    /// explicit recheck. Held operations whose payload was lost fail without anything having been sent.
    /// </summary>
    public async Task<GrabOperation?> RecheckAsync(Guid operationId, bool startup, CancellationToken cancellationToken)
    {
        using var lease = await locks.AcquireAsync(operationId, cancellationToken).ConfigureAwait(false);
        database.ChangeTracker.Clear();
        var operation = await database.GrabOperations.SingleOrDefaultAsync(value => value.Id == operationId, cancellationToken)
            .ConfigureAwait(false);
        if (operation is null) return null;
        if (operation.State == GrabStates.Pending)
        {
            if (vault.Get(operation.Id) is null) await FailAsync(operation, "interrupted_before_submit", false).ConfigureAwait(false);
            return operation;
        }

        if (operation.State is not (GrabStates.Submitting or GrabStates.Unknown or GrabStates.Accepted) || operation.ActiveHash is null)
            return operation;
        var client = await database.AcquisitionDownloadClients.AsNoTracking()
            .SingleOrDefaultAsync(value => value.Id == operation.DownloadClientId, cancellationToken).ConfigureAwait(false);
        if (client is null || drivers.Get(client.Kind) is not { } driver) return operation;
        DownloadClientConnection connection;
        try
        {
            connection = await configuration.ConnectAsync(client, cancellationToken).ConfigureAwait(false);
        }
        catch (DownloadClientRejectedException)
        {
            return operation;
        }

        if (operation.State == GrabStates.Accepted)
        {
            try
            {
                if (await driver.FindAsync(connection, operation.InfoHash!, cancellationToken).ConfigureAwait(false) is null)
                {
                    // The administrator removed it in the client; the history stays, the target is free again.
                    Release(operation);
                    operation.UpdatedAt = Now;
                    await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception error) when (error is DownloadClientRejectedException or DownloadClientUnavailableException or
                HttpRequestException or TaskCanceledException)
            {
                // Unknown client state keeps the ownership.
            }

            return operation;
        }

        if (operation.State == GrabStates.Submitting && !startup && operation.SubmittedAt > Now - AbsentGrace)
            return operation;
        await VerifyAsync(operation, driver, connection, allowSettingsRepair: true, cancellationToken,
            absentIsFailure: startup || operation.SubmittedAt <= Now - AbsentGrace).ConfigureAwait(false);
        return operation;
    }

    /// <summary>Lists operations that still need resolution.</summary>
    public Task<List<Guid>> UnresolvedAsync(CancellationToken cancellationToken) => database.GrabOperations.AsNoTracking()
        .Where(value => value.State == GrabStates.Pending || value.State == GrabStates.Submitting || value.State == GrabStates.Unknown)
        .Select(value => value.Id).ToListAsync(cancellationToken);

    private async Task VerifyAsync(GrabOperation operation, IDownloadClientDriver driver, DownloadClientConnection connection,
        bool allowSettingsRepair, CancellationToken cancellationToken, bool absentIsFailure = false)
    {
        DownloadClientTorrent? torrent;
        try
        {
            torrent = await driver.FindAsync(connection, operation.InfoHash!, cancellationToken).ConfigureAwait(false);
            if (torrent is not null && IsOwned(operation, torrent) && !torrent.SeedLimitsUnlimited && allowSettingsRepair)
            {
                // Only a torrent carrying this operation's own label is ever changed.
                await driver.ApplySeedSettingsAsync(connection, operation.InfoHash!, cancellationToken).ConfigureAwait(false);
                torrent = await driver.FindAsync(connection, operation.InfoHash!, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is DownloadClientRejectedException or DownloadClientUnavailableException or
            HttpRequestException or TaskCanceledException)
        {
            await MarkUnknownAsync(operation, "client_unconfirmed").ConfigureAwait(false);
            return;
        }

        if (torrent is null)
        {
            if (absentIsFailure) await FailAsync(operation, "client_absent", true).ConfigureAwait(false);
            else await MarkUnknownAsync(operation, "client_unconfirmed").ConfigureAwait(false);
            return;
        }

        if (!IsOwned(operation, torrent))
        {
            await FailAsync(operation, "client_torrent_exists", true).ConfigureAwait(false);
            return;
        }

        if (!torrent.Labels.Contains(operation.Label, StringComparer.Ordinal) || !SameDirectory(torrent.DownloadDirectory, operation.DownloadDirectory) ||
            !torrent.SeedLimitsUnlimited)
        {
            await MarkUnknownAsync(operation, "client_settings_mismatch").ConfigureAwait(false);
            return;
        }

        operation.State = GrabStates.Accepted;
        operation.FailureCode = null;
        operation.AcceptedAt = operation.UpdatedAt = Now;
        var grabbedSummary = (operation.Automatic ? "Automatically grabbed " : "Grabbed ") + Describe(operation) + " from " +
            operation.IndexerName + (operation.Size is > 0 ? " · " + FormatSize(operation.Size.Value) : string.Empty);
        if (ReleaseScopes.IsPack(operation.Scope))
        {
            // One event per claimed episode, so each episode's (and later each file's) history starts with the pack.
            var claimedIds = await database.GrabClaims.AsNoTracking().Where(claim => claim.GrabId == operation.Id)
                .Select(claim => claim.EpisodeId).ToListAsync(CancellationToken.None).ConfigureAwait(false);
            foreach (var claimedId in claimedIds)
                AddHistory(operation, operation.Automatic ? "auto_grabbed" : "grabbed", grabbedSummary, claimedId);
        }
        else
        {
            AddHistory(operation, operation.Automatic ? "auto_grabbed" : "grabbed", grabbedSummary);
        }
        // Phase 5 owns the download from acceptance on; its import operation is created in the same commit (P5.I3).
        if (!await database.ImportOperations.AnyAsync(value => value.GrabId == operation.Id, CancellationToken.None).ConfigureAwait(false))
            await Import.ImportService.CreateForGrabAsync(database, operation, Now, CancellationToken.None).ConfigureAwait(false);
        await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        logger.LogInformation("Grab {Operation} accepted by the download client", operation.Id);
        importMonitor?.Wake();
    }

    private async Task FailAsync(GrabOperation operation, string code, bool attempted)
    {
        operation.State = GrabStates.Failed;
        operation.FailureCode = code;
        operation.UpdatedAt = Now;
        Release(operation);
        // A held grab that never reached the client is not an acquisition attempt worth a history line.
        if (attempted) AddHistory(operation, "grab_failed", "Could not hand " + Describe(operation) + " to the download client");
        await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        vault.Remove(operation.Id);
        logger.LogInformation("Grab {Operation} failed: {Code}", operation.Id, code);
    }

    private async Task MarkUnknownAsync(GrabOperation operation, string code)
    {
        operation.State = GrabStates.Unknown;
        operation.FailureCode = code;
        operation.UpdatedAt = Now;
        await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private void AddHistory(GrabOperation operation, string eventType, string summary, Guid? episodeId = null)
    {
        if (operation.EntryId is not { } entryId) return;
        var parsed = ReleaseScopes.IsPack(operation.Scope) ? JsonSerializer.Deserialize<ParsedRelease>(operation.ParsedJson) : null;
        database.History.Add(new HistoryRecord
        {
            EntryId = entryId, EventType = eventType, Summary = summary.Length > 1024 ? summary[..1024] : summary,
            CreatedAt = Now,
            Data = JsonSerializer.Serialize(new
            {
                operationId = operation.Id, episodeId = episodeId ?? operation.EpisodeId, infoHash = operation.InfoHash,
                indexer = operation.IndexerName, state = operation.State, failureCode = operation.FailureCode,
                scope = operation.Scope, mode = operation.Mode,
                coverage = parsed is null ? null : new { seasons = parsed.PackSeasons(), complete = parsed.SeriesPack && parsed.SeasonNumber is null }
            })
        });
    }

    private async Task<GrabOperation?> FindByKeyAsync(Guid userId, string key, CancellationToken cancellationToken) =>
        await database.GrabOperations.AsNoTracking().SingleOrDefaultAsync(
            value => value.RequestedBy == userId && value.IdempotencyKey == key, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// A replayed request answers only for a target the requester may still read: a stored operation is no exemption from
    /// the access the original request needed (whole-review chunk 2a, P2 3). Otherwise the same concealed 404 as a GET.
    /// </summary>
    private async Task AuthorizeReplayAsync(GrabOperation existing, Func<Entry, Episode?, bool> canAccess, CancellationToken cancellationToken)
    {
        var entry = existing.EntryId is { } entryId
            ? await database.Entries.AsNoTracking().SingleOrDefaultAsync(value => value.Id == entryId, cancellationToken).ConfigureAwait(false)
            : null;
        var episode = existing.EpisodeId is { } episodeId
            ? await database.Episodes.AsNoTracking().SingleOrDefaultAsync(value => value.Id == episodeId, cancellationToken).ConfigureAwait(false)
            : null;
        if (entry is null || existing.EpisodeId.HasValue && episode is null || !canAccess(entry, episode))
            throw new GrabException(404, "target_not_found", "The title is not available.");
        if (ReleaseScopes.IsPack(existing.Scope))
        {
            var claimedIds = await database.GrabClaims.AsNoTracking().Where(claim => claim.GrabId == existing.Id)
                .Select(claim => claim.EpisodeId).ToListAsync(cancellationToken).ConfigureAwait(false);
            var claimedEpisodes = await database.Episodes.AsNoTracking().Where(value => claimedIds.Contains(value.Id))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            if (claimedEpisodes.Any(value => !canAccess(entry, value)))
                throw new GrabException(404, "target_not_found", "The title is not available.");
        }
    }

    /// <summary>Whether an administrator blocked this torrent or this indexer's release.</summary>
    private async Task<bool> BlocklistedAsync(string infoHash, Guid indexerId, string? sourceGuid, CancellationToken cancellationToken) =>
        await database.ReleaseBlocklist.AsNoTracking().AnyAsync(blocked => blocked.InfoHash == infoHash ||
            sourceGuid != null && blocked.IndexerId == indexerId && blocked.SourceGuid == sourceGuid, cancellationToken).ConfigureAwait(false);

    private static GrabOperation Replay(GrabOperation existing, string fingerprint) => existing.RequestFingerprint == fingerprint
        ? existing
        : throw new GrabException(409, "idempotency_conflict", "This idempotency key was used for a different release.", existing.Id);

    private async Task EnsureCurrentAsync(ReleaseSearchSnapshot snapshot, ReleaseCandidate candidate, AcquisitionState state,
        CancellationToken cancellationToken)
    {
        var profile = await database.AcquisitionQualityProfiles.AsNoTracking()
            .SingleOrDefaultAsync(value => value.Id == snapshot.Profile.Id, cancellationToken).ConfigureAwait(false);
        var indexer = await database.AcquisitionIndexers.AsNoTracking()
            .SingleOrDefaultAsync(value => value.Id == candidate.IndexerId, cancellationToken).ConfigureAwait(false);
        if (state.Settings.Revision != snapshot.SettingsRevision || profile?.Revision != snapshot.Profile.Revision ||
            indexer is not { Enabled: true } || indexer.Revision != candidate.IndexerRevision)
            throw new GrabException(409, "search_stale", "Settings changed after this search. Search again.");
    }

    private static bool IsOwned(GrabOperation operation, DownloadClientTorrent torrent) =>
        torrent.Labels.Contains(OwnerLabel(operation.Id), StringComparer.Ordinal);

    /// <summary>The folder of one grab's download under a configured download folder (as the client or as this server sees it).</summary>
    internal static string GrabFolder(string downloadDirectory, Guid operationId) =>
        downloadDirectory.TrimEnd('/') + "/jellyfinmod-" + operationId.ToString("N", System.Globalization.CultureInfo.InvariantCulture);

    private static bool SameDirectory(string? observed, string expected) =>
        observed is not null && observed.TrimEnd('/') == expected.TrimEnd('/');

    private static void Release(GrabOperation operation)
    {
        operation.ActiveTarget = null;
        operation.ActiveHash = null;
    }

    private static string Describe(GrabOperation operation)
    {
        var parsed = JsonSerializer.Deserialize<ParsedRelease>(operation.ParsedJson);
        var quality = parsed?.Quality ?? "unknown quality";
        if (ReleaseScopes.IsPack(operation.Scope)) return PackLabel(parsed) + " " + quality;
        var episode = parsed is { SeasonNumber: { } season, EpisodeNumbers: [var number] } ? $"S{season:00}E{number:00} " : string.Empty;
        return episode + quality;
    }

    /// <summary>
    /// A release size as the web formats it (`783 MB`, `24.1 GB`), for the grab event the detail page's file history shows
    /// (0.1.0.0 detail page design fix, 2026-10-07).
    /// </summary>
    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1_000_000_000_000 => (bytes / 1e12).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + " TB",
        >= 1_000_000_000 => (bytes / 1e9).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " GB",
        >= 1_000_000 => Math.Round(bytes / 1e6).ToString(System.Globalization.CultureInfo.InvariantCulture) + " MB",
        >= 1_000 => Math.Round(bytes / 1e3).ToString(System.Globalization.CultureInfo.InvariantCulture) + " kB",
        _ => bytes.ToString(System.Globalization.CultureInfo.InvariantCulture) + " B"
    };

    /// <summary>The per-operation client label that proves ownership during recovery.</summary>
    public static string OwnerLabel(Guid operationId) => "jfmod-" + operationId.ToString("N");

    /// <summary>The durable target ownership key.</summary>
    public static string TargetKey(Guid entryId, Guid? episodeId) => (episodeId ?? entryId).ToString("N");

    /// <summary>The target key of a pack: one pack per season, or one per series for All Seasons (season and series packs).</summary>
    public static string PackKey(Guid entryId, int? seasonNumber) =>
        "pack:" + entryId.ToString("N") + ":" +
        (seasonNumber is { } season ? season.ToString(System.Globalization.CultureInfo.InvariantCulture) : "all");

    /// <summary>
    /// The key an episode is claimed under: its target key to acquire it, <c>+add</c> to add or replace a version of a held
    /// one, the same keys a single-episode grab owns, so the two can never take the same episode twice. A missing episode is
    /// acquired whatever the pack's mode, so an add or replace pack and a single-episode grab cannot both fill it (Codex
    /// review of the pack plugin, finding 4).
    /// </summary>
    public static string ClaimKey(Guid episodeId, bool version) => episodeId.ToString("N") + (version ? "+add" : string.Empty);

    /// <summary>
    /// Whether a claim takes the episode's version key: a single-episode grab of another version, or a pack that adds or
    /// replaces an episode it holds.
    /// </summary>
    private static bool ClaimsVersion(bool pack, bool addVersion, bool held, string mode) =>
        pack ? held && mode != GrabModes.Fill : addVersion;

    /// <summary>A pack's name in history and the queue: "Season 2 pack", "Seasons 1–3 pack" or "Complete pack".</summary>
    public static string PackLabel(ParsedRelease? parsed)
    {
        var seasons = parsed?.PackSeasons() ?? [];
        return seasons.Count switch
        {
            0 => "Complete pack",
            1 => $"Season {seasons[0]} pack",
            _ => $"Seasons {seasons[0]}–{seasons[^1]} pack"
        };
    }

    /// <summary>
    /// The refusal of a replace grab while the "Upgrade episodes and allow Replace" switch (<c>episodeUpgradesEnabled</c>) is
    /// off (user, 2026-10-09; a movie's Replace too, 2026-10-28). The code keeps its old name for older web clients.
    /// </summary>
    public const string ReplaceDisabled = "episode_replace_disabled";

    private const string ReplaceDisabledMessage =
        "Replace needs \"Upgrade episodes and allow Replace\" turned on in the plugin settings. Add keeps both files.";

    /// <summary>
    /// The grab modes a search's rows may offer (user, 2026-10-09): a pack fills, adds and, while the switch is on, replaces;
    /// another version of an episode or a movie (user, 2026-10-28) is added and, while the switch is on, replaces; everything
    /// else fills. Adding by hand never needs the switch.
    /// </summary>
    public static IReadOnlyList<string> ModesFor(bool pack, bool addVersion, bool episodeUpgradesEnabled)
    {
        if (pack)
            return episodeUpgradesEnabled ? [GrabModes.Fill, GrabModes.Add, GrabModes.Replace] : [GrabModes.Fill, GrabModes.Add];
        if (!addVersion) return [GrabModes.Fill];
        return episodeUpgradesEnabled ? [GrabModes.Add, GrabModes.Replace] : [GrabModes.Add];
    }

    /// <summary>The system identity automatic grabs are made under; it is never a Jellyfin user.</summary>
    public static readonly Guid AutomationUserId = Guid.Parse("00000000-0000-4000-8000-00000000a07a");

    private static string HashKey(Guid clientId, string infoHash) => clientId.ToString("N") + ":" + infoHash;
}

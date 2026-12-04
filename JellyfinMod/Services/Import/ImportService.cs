using System.Text.Json;
using JellyfinMod.Data;
using JellyfinMod.Services.Acquisition;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services.Import;

/// <summary>Serializes import ticks, recovery and queue actions within the plugin process.</summary>
public sealed class ImportTickGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Acquires exclusive import access.</summary>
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

/// <summary>What one tick did, for the repair task and the logs.</summary>
public sealed record ImportTickResult(int OpenImports, int OpenSeedReleases, int ClientReads, bool ClientReachable);

/// <summary>
/// The import pipeline (P5.I3–I5): watches accepted grabs in the client, identifies the file, hardlinks it into the
/// library without ever copying, requests a targeted scan and attributes reconciliation's binding to the operation.
/// </summary>
/// <remarks>
/// Every physical fact is recorded before it is acted on, and no database transaction is held across the hardlink or
/// an HTTP call. The only binding writer stays the Phase 2 reconciliation service; this service reads bindings.
/// </remarks>
public sealed class ImportService(
    ModDbContext database,
    ClientSnapshotCache snapshots,
    ClientSnapshotReader reader,
    UnixFileInspector files,
    MediaStorageIdentity mounts,
    ILibraryManager library,
    ILibraryMonitor libraryMonitor,
    IServerConfigurationManager serverConfiguration,
    ReconciliationLibraryLock libraryLock,
    SeedReleaseService seedReleases,
    ImportHostSession session,
    TimeProvider time,
    ILogger<ImportService> logger,
    IMediaDiscovery? discovery = null,
    MediaBrowser.Controller.Library.IMediaSourceManager? mediaSources = null,
    LibraryNotifications? notifications = null,
    Ratings.RatingsAutoFetch? ratingsFetch = null)
{
    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>Advances every open import and seed release once, reading each client at most once.</summary>
    public async Task<ImportTickResult> TickAsync(CancellationToken cancellationToken)
    {
        database.ChangeTracker.Clear();
        var settings = await AcquisitionConfiguration.GetSettingsAsync(database, cancellationToken).ConfigureAwait(false);
        await EnsureOperationsAsync(cancellationToken).ConfigureAwait(false);
        var operations = await database.ImportOperations.Where(operation => ImportStates.Open.Contains(operation.State))
            .OrderBy(operation => operation.CreatedAt).ToListAsync(cancellationToken).ConfigureAwait(false);
        var seeds = await database.SeedReleaseOperations.Where(operation => SeedReleaseStates.Open.Contains(operation.State))
            .OrderBy(operation => operation.PreparedAt).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (operations.Count == 0 && seeds.Count == 0) return new(0, 0, 0, true);

        var reads = snapshots.Reads;
        var clientIds = operations.Select(operation => operation.DownloadClientId)
            .Concat(seeds.Select(operation => operation.DownloadClientId)).Distinct().ToArray();
        var clientSnapshots = new Dictionary<Guid, ClientSnapshot>();
        // Every tick reads the client once; queue polls between ticks share that read for the freshness window.
        foreach (var clientId in clientIds)
            clientSnapshots[clientId] = await SnapshotAsync(clientId, TimeSpan.Zero, cancellationToken).ConfigureAwait(false);

        foreach (var operation in operations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await AdvanceAsync(operation.Id, clientSnapshots[operation.DownloadClientId], settings, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogError(error, "Import {Operation} could not advance; it is retried on the next tick", operation.Id);
            }
        }

        // Seed releases created by imports completed in this tick are evaluated on the next one.
        foreach (var seed in seeds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await seedReleases.EvaluateAsync(seed.Id, clientSnapshots[seed.DownloadClientId], settings, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogError(error, "Seed release {Operation} could not advance; it is retried on the next tick", seed.Id);
            }
        }

        return new(operations.Count, seeds.Count, (int)(snapshots.Reads - reads), clientSnapshots.Values.All(value => value.Reachable));
    }

    /// <summary>
    /// A local pass (P4.FU12): advances only the imports that wait for Jellyfin to bind and ready the file they linked, from the
    /// plugin's own database and Jellyfin's library. It never reads a download client, so a burst of bindings (a pack's episodes)
    /// costs the client nothing. Returns how many imports it looked at.
    /// </summary>
    public async Task<int> ObserveBindingsAsync(CancellationToken cancellationToken)
    {
        database.ChangeTracker.Clear();
        var ids = await database.ImportOperations.AsNoTracking().Where(operation => operation.State == ImportStates.Scanning ||
                operation.State == ImportStates.Blocked && (operation.Reason == ImportReasons.BindingNotObserved || operation.Reason == ImportReasons.ScanTimeout))
            .OrderBy(operation => operation.CreatedAt).Select(operation => new { operation.Id, operation.DownloadClientId }).ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (ids.Count == 0) return 0;
        var settings = await AcquisitionConfiguration.GetSettingsAsync(database, cancellationToken).ConfigureAwait(false);
        foreach (var operation in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // Nothing a binding wait reads comes from the client: an empty reading stands in for it.
                await AdvanceAsync(operation.Id, new ClientSnapshot(operation.DownloadClientId, true, Now, null, new Dictionary<string, ClientTorrentStatus>()),
                    settings, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogError(error, "Import {Operation} could not advance; it is retried on the next pass", operation.Id);
            }
        }

        return ids.Count;
    }

    /// <summary>
    /// Whether the local pass has work: an import waiting for Jellyfin to bind and ready its file, or a replacement or upgrade whose
    /// new version is imported and waits only for the old one to go (P4.FU12, so it goes when the new one plays, not at the next poll).
    /// An import Blocked after its scans timed out is not counted: it waits for a later scan, which may never bind it, so it is looked
    /// at when a binding changes (<see cref="ImportMonitor.WakeLocal"/>) and on the monitor's full ticks, never every second.
    /// </summary>
    public async Task<bool> HasBindingWorkAsync(CancellationToken cancellationToken) =>
        await database.ImportOperations.AnyAsync(operation => operation.State == ImportStates.Scanning, cancellationToken).ConfigureAwait(false) ||
        await PackReplaceService.AnyPendingAsync(database, cancellationToken).ConfigureAwait(false) ||
        await database.UpgradeOperations.AnyAsync(upgrade => upgrade.State == UpgradeStates.Imported || upgrade.State == UpgradeStates.Replacing,
            cancellationToken).ConfigureAwait(false);

    /// <summary>Whether any import awaits its download (the monitor then reads the client every few seconds, not every poll).</summary>
    public async Task<bool> HasWaitingDownloadAsync(CancellationToken cancellationToken) =>
        await database.ImportOperations.AnyAsync(operation => operation.State == ImportStates.Waiting, cancellationToken).ConfigureAwait(false) ||
        await database.GrabOperations.AnyAsync(grab => grab.State == GrabStates.Accepted && grab.ActiveTarget != null &&
            !database.ImportOperations.Any(operation => operation.GrabId == grab.Id), cancellationToken).ConfigureAwait(false);

    /// <summary>Returns whether any import or seed release is open, so an idle monitor never reads the client.</summary>
    public async Task<bool> HasOpenWorkAsync(CancellationToken cancellationToken) =>
        await database.ImportOperations.AnyAsync(operation => ImportStates.Open.Contains(operation.State), cancellationToken)
            .ConfigureAwait(false) ||
        await database.SeedReleaseOperations.AnyAsync(operation => SeedReleaseStates.Open.Contains(operation.State), cancellationToken)
            .ConfigureAwait(false) ||
        await database.GrabOperations.AnyAsync(grab => grab.State == GrabStates.Accepted && grab.ActiveTarget != null &&
            !database.ImportOperations.Any(operation => operation.GrabId == grab.Id), cancellationToken).ConfigureAwait(false) ||
        await database.UpgradeOperations.AnyAsync(upgrade => UpgradeStates.Open.Contains(upgrade.State), cancellationToken)
            .ConfigureAwait(false) ||
        await PackReplaceService.AnyPendingAsync(database, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Reads one client for every hash the plugin tracks there, and <paramref name="alsoHash"/> when given (a row that is no
    /// longer open, such as a failed one being removed), through the shared cache.
    /// </summary>
    public async Task<ClientSnapshot> SnapshotAsync(Guid clientId, TimeSpan maxAge, CancellationToken cancellationToken,
        string? alsoHash = null)
    {
        var hashes = await ClientSnapshotReader.TrackedHashesAsync(database, clientId, cancellationToken).ConfigureAwait(false);
        if (alsoHash is not null && !hashes.Contains(alsoHash, StringComparer.Ordinal)) hashes = [.. hashes, alsoHash];
        var client = await database.AcquisitionDownloadClients.AsNoTracking()
            .SingleOrDefaultAsync(value => value.Id == clientId, cancellationToken).ConfigureAwait(false);
        return await snapshots.GetAsync(clientId, hashes, maxAge,
            (wanted, token) => reader.ReadAsync(client, clientId, wanted, token), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates the import operation for an accepted grab that has none, so every accepted grab is tracked.</summary>
    public static async Task<ImportOperation?> CreateForGrabAsync(ModDbContext database, GrabOperation grab, DateTime now,
        CancellationToken cancellationToken)
    {
        if (grab.EntryId is not { } entryId || grab.InfoHash is null) return null;
        var entry = await database.Entries.AsNoTracking().SingleOrDefaultAsync(value => value.Id == entryId, cancellationToken)
            .ConfigureAwait(false);
        if (entry?.TargetLibraryId is not { } libraryId) return null;
        if (ReleaseScopes.IsPack(grab.Scope))
        {
            // A pack owns one import per claimed episode (season and series packs, 2026-10-08), created when the grab is
            // accepted; an episode that already has a completed or an open import of this grab gets none. A failed episode is
            // retried on its own (RetryPackEpisodeAsync).
            var claims = await database.GrabClaims.AsNoTracking().Where(claim => claim.GrabId == grab.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            var taken = (await database.ImportOperations.AsNoTracking().Where(value => value.GrabId == grab.Id &&
                    value.EpisodeId != null && (value.State == ImportStates.Completed || ImportStates.Open.Contains(value.State)))
                .Select(value => value.EpisodeId!.Value).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
            ImportOperation? first = null;
            foreach (var claim in claims.Where(claim => !taken.Contains(claim.EpisodeId)))
            {
                var child = new ImportOperation
                {
                    GrabId = grab.Id, OpenGrabKey = PackOpenKey(grab.Id, claim.EpisodeId), EntryId = entryId, EpisodeId = claim.EpisodeId,
                    TargetLibraryId = libraryId, DownloadClientId = grab.DownloadClientId, InfoHash = grab.InfoHash,
                    ReleaseTitle = grab.RawTitle,
                    // A held episode takes the pack's file as another version, beside what it holds or replacing it.
                    Intent = claim.Held && grab.Mode != GrabModes.Fill ? GrabIntents.AddVersion : GrabIntents.Acquire,
                    State = ImportStates.Waiting, CreatedAt = now, UpdatedAt = now
                };
                database.ImportOperations.Add(child);
                first ??= child;
            }

            return first;
        }

        var operation = new ImportOperation
        {
            GrabId = grab.Id, OpenGrabKey = grab.Id.ToString("N"), EntryId = entryId, EpisodeId = grab.EpisodeId,
            TargetLibraryId = libraryId, DownloadClientId = grab.DownloadClientId, InfoHash = grab.InfoHash,
            ReleaseTitle = grab.RawTitle, Intent = grab.Intent, State = ImportStates.Waiting, CreatedAt = now, UpdatedAt = now
        };
        database.ImportOperations.Add(operation);
        return operation;
    }

    /// <summary>The open key of a pack's import of one episode: one open import per grab and episode.</summary>
    public static string PackOpenKey(Guid grabId, Guid episodeId) => grabId.ToString("N") + ":" + episodeId.ToString("N");

    /// <summary>
    /// Retries the failed import of one episode of a pack (Codex review of the pack plugin, finding 5): a new import of that
    /// episode alone, with the failed one's intent and as its retry, while the pack holds no other open import of it. The pack's
    /// ownership comes back with it: the pack's own target key and this episode's claim are taken again in the same save, and
    /// both are unique, so a grab that took the episode or the season meanwhile makes the save fail instead of two grabs
    /// importing the same episode. Returns the new import, or the refusal's code.
    /// </summary>
    public static async Task<(ImportOperation? Operation, string? Refusal)> RetryPackEpisodeAsync(ModDbContext database,
        GrabOperation grab, ImportOperation failed, DateTime now, CancellationToken cancellationToken)
    {
        if (failed.EpisodeId is not { } episodeId || grab.EntryId is not { } entryId || grab.InfoHash is null)
            return (null, "grab_missing");
        var entry = await database.Entries.AsNoTracking().SingleOrDefaultAsync(value => value.Id == entryId, cancellationToken)
            .ConfigureAwait(false);
        if (entry?.TargetLibraryId is not { } libraryId) return (null, "grab_missing");
        if (await database.ImportOperations.AnyAsync(value => value.GrabId == grab.Id && value.EpisodeId == episodeId &&
                ImportStates.Open.Contains(value.State), cancellationToken).ConfigureAwait(false))
            return (null, "import_open");
        var claim = await database.GrabClaims.SingleOrDefaultAsync(value => value.GrabId == grab.Id && value.EpisodeId == episodeId,
            cancellationToken).ConfigureAwait(false);
        if (claim is null) return (null, "grab_missing");
        grab.ActiveTarget ??= GrabService.PackKey(entryId, grab.Scope == ReleaseScopes.Season ? grab.SeasonNumber : null);
        grab.UpdatedAt = now;
        claim.ActiveKey ??= GrabService.ClaimKey(episodeId, claim.Held && grab.Mode != GrabModes.Fill);
        var child = new ImportOperation
        {
            GrabId = grab.Id, OpenGrabKey = PackOpenKey(grab.Id, episodeId), EntryId = entryId, EpisodeId = episodeId,
            TargetLibraryId = libraryId, DownloadClientId = grab.DownloadClientId, InfoHash = grab.InfoHash, ReleaseTitle = grab.RawTitle,
            Intent = failed.Intent, RetryOfId = failed.Id, State = ImportStates.Waiting, CreatedAt = now, UpdatedAt = now
        };
        database.ImportOperations.Add(child);
        return (child, null);
    }

    /// <summary>
    /// Releases a pack's claim on one episode once its import needs nothing more of the pack: imported, skipped, or failed for
    /// a reason no retry can change (the pack holds no file for it, or the episode left the catalog). A failure that can be
    /// retried keeps the claim, as a failed single-episode import keeps its grab's target, until it is retried or removed.
    /// Saved with the caller's changes.
    /// </summary>
    private async Task ReleasePackClaimAsync(ImportOperation operation, CancellationToken cancellationToken)
    {
        if (operation.EpisodeId is not { } episodeId) return;
        var claim = await database.GrabClaims.SingleOrDefaultAsync(value => value.GrabId == operation.GrabId &&
            value.EpisodeId == episodeId && value.ActiveKey != null, cancellationToken).ConfigureAwait(false);
        if (claim is not null) claim.ActiveKey = null;
    }

    /// <summary>
    /// Whether a pack holds nothing any more once this import is final: no other open import, and no claim still held but this
    /// episode's.
    /// </summary>
    private async Task<bool> PackSettledAsync(Guid grabId, Guid operationId, Guid? episodeId, CancellationToken cancellationToken) =>
        !await database.ImportOperations.AnyAsync(value => value.GrabId == grabId && value.Id != operationId &&
            ImportStates.Open.Contains(value.State), cancellationToken).ConfigureAwait(false) &&
        !await database.GrabClaims.AnyAsync(value => value.GrabId == grabId && value.EpisodeId != episodeId && value.ActiveKey != null,
            cancellationToken).ConfigureAwait(false);

    private async Task EnsureOperationsAsync(CancellationToken cancellationToken)
    {
        var orphans = await database.GrabOperations.Where(grab => grab.State == GrabStates.Accepted && grab.ActiveTarget != null &&
                !database.ImportOperations.Any(operation => operation.GrabId == grab.Id))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (orphans.Count == 0) return;
        foreach (var grab in orphans) await CreateForGrabAsync(database, grab, Now, cancellationToken).ConfigureAwait(false);
        try
        {
            await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException error) when (error.InnerException is SqliteException { SqliteErrorCode: 19 })
        {
            // A concurrent acceptance created it first.
            database.ChangeTracker.Clear();
        }
    }

    private async Task AdvanceAsync(Guid operationId, ClientSnapshot snapshot, AcquisitionSettings settings,
        CancellationToken cancellationToken)
    {
        database.ChangeTracker.Clear();
        var operation = await database.ImportOperations.SingleAsync(value => value.Id == operationId, cancellationToken)
            .ConfigureAwait(false);
        if (!ImportStates.Open.Contains(operation.State)) return;
        var entry = operation.EntryId is { } entryId
            ? await database.Entries.AsNoTracking().SingleOrDefaultAsync(value => value.Id == entryId, cancellationToken)
                .ConfigureAwait(false)
            : null;
        var episode = operation.EpisodeId is { } episodeId
            ? await database.Episodes.AsNoTracking().SingleOrDefaultAsync(value => value.Id == episodeId, cancellationToken)
                .ConfigureAwait(false)
            : null;
        if (entry is null || operation.EpisodeId.HasValue && episode is null)
        {
            await FailAsync(operation, ImportReasons.TargetMissing, "The catalog title of this grab no longer exists.")
                .ConfigureAwait(false);
            return;
        }

        switch (operation.State)
        {
            case ImportStates.Waiting:
            case ImportStates.Blocked when operation.Reason is ImportReasons.TorrentMissing or ImportReasons.ImportDisabled:
                await WatchAsync(operation, snapshot, settings, entry, episode, cancellationToken).ConfigureAwait(false);
                return;
            case ImportStates.Identifying:
                await IdentifyAsync(operation, snapshot, settings, entry, episode, cancellationToken).ConfigureAwait(false);
                return;
            case ImportStates.Linking:
                // Found in `linking` by a later tick: the process stopped before the hardlink was made or recorded. Unless the
                // recorded destination already is the identified file, identify again against this client snapshot, so a
                // download the client now reports incomplete (a recheck after the restart) is never linked (whole-review
                // chunk 2b, P2 4). Identification links straight away when completion and size still hold.
                if (!(operation.DestinationPath is { } recorded && operation.SourcePhysicalIdentity is { } identified &&
                      files.TryInspect(recorded, out var existing) && existing.PhysicalIdentity == identified))
                {
                    operation.State = ImportStates.Identifying;
                    operation.UpdatedAt = Now;
                    await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
                    await IdentifyAsync(operation, snapshot, settings, entry, episode, cancellationToken).ConfigureAwait(false);
                    return;
                }

                await LinkAsync(operation.Id, operation.TargetLibraryId, entry, episode, cancellationToken).ConfigureAwait(false);
                return;
            case ImportStates.Linked:
                await RecoverLinkedAsync(operation, entry, episode, cancellationToken).ConfigureAwait(false);
                return;
            case ImportStates.Scanning:
            case ImportStates.Blocked when operation.Reason is ImportReasons.BindingNotObserved or ImportReasons.ScanTimeout:
                await ObserveBindingAsync(operation, settings, cancellationToken).ConfigureAwait(false);
                return;
        }
    }

    /// <summary>Tracks a download, projecting its progress without writing the entry, until the client reports it complete.</summary>
    private async Task WatchAsync(ImportOperation operation, ClientSnapshot snapshot, AcquisitionSettings settings, Entry entry,
        Episode? episode, CancellationToken cancellationToken)
    {
        // An unreachable client leaves the operation and its last observation untouched (P5.I3).
        if (!snapshot.Reachable) return;
        var torrent = snapshot.Find(operation.InfoHash);
        if (torrent is null)
        {
            // Removed in the client, perhaps by an administrator: blocked, never failed, so a re-add resumes it.
            if (operation.State != ImportStates.Blocked || operation.Reason != ImportReasons.TorrentMissing)
                await BlockAsync(operation, ImportReasons.TorrentMissing, "The download client no longer holds this torrent.")
                    .ConfigureAwait(false);
            return;
        }

        var changed = Observe(operation, torrent, settings);
        if (operation.State == ImportStates.Blocked)
        {
            // Back in the client: a later stop for the same reason is a new event with its own History record and date (nm review P2).
            // Only a missing torrent is resolved here; import turned off blocks again on this pass and keeps its one record (P5.I3).
            if (operation.Reason == ImportReasons.TorrentMissing) operation.HistoryReason = null;
            operation.State = ImportStates.Waiting;
            operation.Reason = null;
            operation.Error = null;
            operation.UpdatedAt = Now;
            changed = true;
        }

        // A pack episode's own file is known as soon as the client lists the torrent's files, so it can download first
        // (next-up priority, P5.FU1). A mapping that finds nothing changes nothing: completion decides as before.
        var pack = episode is not null && await IsPackAsync(operation.GrabId, cancellationToken).ConfigureAwait(false);
        if (pack && torrent.Files.Count > 0 && ImportPaths.FileIndex(torrent, operation.SourceClientPath) < 0 &&
            (await MapPackAsync(operation, torrent, settings, cancellationToken).ConfigureAwait(false)).Files
                .TryGetValue((episode!.SeasonNumber, episode.EpisodeNumber), out var own) &&
            ImportPaths.ClientPath(torrent, own) is { } ownPath)
        {
            operation.SourceClientPath = ownPath;
            changed = true;
        }

        // A pack episode imports as soon as its own file is complete, while the rest of the torrent downloads (P5.FU2).
        if (!torrent.Complete && !(pack && await OwnFileReadyAsync(operation, torrent, cancellationToken).ConfigureAwait(false)))
        {
            if (changed) await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            return;
        }

        operation.CompletedDownloadAt ??= Now;
        if (!settings.ImportEnabled)
        {
            await BlockAsync(operation, ImportReasons.ImportDisabled, "Importing is turned off in the plugin settings.")
                .ConfigureAwait(false);
            return;
        }

        operation.State = ImportStates.Identifying;
        operation.UpdatedAt = Now;
        await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        await IdentifyAsync(operation, snapshot, settings, entry, episode, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes the client columns only when something a user can see changed (P5.I3 write-volume rule).</summary>
    private bool Observe(ImportOperation operation, ClientTorrentStatus torrent, AcquisitionSettings settings)
    {
        var now = Now;
        var progress = Math.Round(Math.Clamp(torrent.PercentDone, 0, 1), 4);
        var downloaded = Math.Max(0, torrent.SizeWhenDone - torrent.LeftUntilDone);
        var changed = operation.Progress != progress || operation.DownloadRateBytes != torrent.RateDownload ||
            operation.ClientStatus != torrent.Status || operation.SizeBytes != torrent.SizeWhenDone ||
            operation.EtaSeconds != torrent.EtaSeconds;
        if (operation.Progress is null || progress > operation.Progress) operation.LastProgressAt = now;
        var stalled = progress < 1 && operation.LastProgressAt is { } last &&
            now - last >= TimeSpan.FromHours(Math.Max(1, settings.StalledAfterHours));
        if (stalled && operation.StalledSince is null)
        {
            operation.StalledSince = now;
            changed = true;
        }
        else if (!stalled && operation.StalledSince is not null)
        {
            operation.StalledSince = null;
            changed = true;
        }

        if (!changed) return false;
        operation.Progress = progress;
        operation.SizeBytes = torrent.SizeWhenDone;
        operation.DownloadedBytes = downloaded;
        operation.DownloadRateBytes = torrent.RateDownload;
        operation.EtaSeconds = torrent.EtaSeconds;
        operation.ClientStatus = torrent.Status;
        operation.ObservedAt = now;
        return true;
    }

    /// <summary>How long after the client reports completion a missing or short file is still expected to appear.</summary>
    private static readonly TimeSpan SourceSettleGrace = TimeSpan.FromMinutes(10);

    /// <summary>Identifies the one file that belongs to the grab and records its physical identity (P5.I3).</summary>
    private async Task IdentifyAsync(ImportOperation operation, ClientSnapshot snapshot, AcquisitionSettings settings, Entry entry,
        Episode? episode, CancellationToken cancellationToken)
    {
        if (!snapshot.Reachable) return;
        var torrent = snapshot.Find(operation.InfoHash);
        if (torrent is null)
        {
            await BlockAsync(operation, ImportReasons.TorrentMissing, "The download client no longer holds this torrent.")
                .ConfigureAwait(false);
            return;
        }

        var grabScope = await database.GrabOperations.AsNoTracking().Where(value => value.Id == operation.GrabId)
            .Select(value => value.Scope).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        // Completion is required on every identifying attempt, not only on entry: a client recheck can find missing pieces
        // after it first reported completion, and a preallocated file already has its full length (review P2-o). The
        // operation then goes back to watching the download, and a later completion starts a fresh settling grace. A pack
        // episode's completion is its own file's (next-up priority, P5.FU2).
        if (!torrent.Complete && !(ReleaseScopes.IsPack(grabScope) && episode is not null &&
                await OwnFileReadyAsync(operation, torrent, cancellationToken).ConfigureAwait(false)))
        {
            operation.State = ImportStates.Waiting;
            operation.CompletedDownloadAt = null;
            operation.Error = null;
            operation.UpdatedAt = Now;
            await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            logger.LogInformation("Import {Operation} went back to watching: the client no longer reports the download complete",
                operation.Id);
            return;
        }

        ImportFileChoice choice;
        if (ReleaseScopes.IsPack(grabScope) && episode is not null)
        {
            var mapping = await MapPackAsync(operation, torrent, settings, cancellationToken).ConfigureAwait(false);
            await RecordPackSkipsAsync(operation, mapping, cancellationToken).ConfigureAwait(false);
            if (mapping.Files.Count == 0 && mapping.Reason is { } packReason)
            {
                await BlockAsync(operation, packReason, mapping.Detail).ConfigureAwait(false);
                return;
            }

            if (!mapping.Files.TryGetValue((episode.SeasonNumber, episode.EpisodeNumber), out var mapped))
            {
                await FailAsync(operation, ImportReasons.PackEpisodeMissing,
                    $"The pack holds no file numbered S{episode.SeasonNumber:00}E{episode.EpisodeNumber:00}.").ConfigureAwait(false);
                return;
            }

            choice = new ImportFileChoice(mapped, null, null);
        }
        else
        {
            choice = ImportFileSelector.Choose(torrent, settings.VideoExtensions, episode);
        }

        if (choice.File is not { } file)
        {
            await BlockAsync(operation, choice.Reason!, choice.Detail).ConfigureAwait(false);
            return;
        }

        var clientPath = ImportPaths.ClientPath(torrent, file);
        var client = await database.AcquisitionDownloadClients.AsNoTracking()
            .SingleOrDefaultAsync(value => value.Id == operation.DownloadClientId, cancellationToken).ConfigureAwait(false);
        if (client is null)
        {
            await BlockAsync(operation, ImportReasons.ClientMissing, "The download client is no longer configured.").ConfigureAwait(false);
            return;
        }

        var mappings = await database.DownloadClientPathMappings.AsNoTracking()
            .Where(mapping => mapping.DownloadClientId == client.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var localPath = clientPath is null ? null : ImportPaths.Map(clientPath, mappings, client);
        operation.SourceClientPath = clientPath;
        if (localPath is null)
        {
            await BlockAsync(operation, ImportReasons.PathUnmapped,
                "No verified path mapping turns the client's download path into a path Jellyfin can open.").ConfigureAwait(false);
            return;
        }

        var found = files.TryInspect(localPath, out var source);
        if (!found || (long)source.LogicalBytes != file.Length)
        {
            // Transmission reports a torrent complete before it has moved the files out of its incomplete folder, so the
            // file can be absent, or still growing, for a moment after completion (seen live, 2026-09-26: blocked as
            // source_missing, then present with the right size). Both are required for completion (P5.I3), so the import
            // keeps identifying for a grace period after the client reported completion, and only then blocks.
            if (operation.CompletedDownloadAt is { } completed && Now - completed < SourceSettleGrace)
            {
                const string settling = "Waiting for the download client to put the finished file in place.";
                if (operation.Error != settling)
                {
                    operation.Error = settling;
                    operation.UpdatedAt = Now;
                    await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
                }

                return;
            }

            if (!found)
                await BlockAsync(operation, ImportReasons.SourceMissing, "The downloaded file cannot be found at its mapped path.")
                    .ConfigureAwait(false);
            else
                await BlockAsync(operation, ImportReasons.SourceSizeMismatch,
                    $"The file has {source.LogicalBytes} bytes but the client reports {file.Length}.").ConfigureAwait(false);
            return;
        }

        operation.Error = null;

        operation.SourceLocalPath = source.CanonicalPath;
        operation.SourcePhysicalIdentity = source.PhysicalIdentity;
        operation.SourceLogicalBytes = (long)source.LogicalBytes;
        operation.SourceMountIdentity = mounts.Capture(source.CanonicalPath);
        operation.State = ImportStates.Linking;
        operation.Reason = null;
        operation.Error = null;
        operation.UpdatedAt = Now;
        await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        await LinkAsync(operation.Id, operation.TargetLibraryId, entry, episode, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether a pack episode's own file is downloaded while its torrent still downloads (next-up priority, P5.FU2): the client
    /// reports the mapped file wanted and complete, and it lies under its final name at its mapped local path with that length.
    /// A file the client keeps in its incomplete folder, or still names <c>.part</c>, is not there, so the episode waits for
    /// the whole torrent as before: no settle grace, no <c>source_missing</c>.
    /// </summary>
    private async Task<bool> OwnFileReadyAsync(ImportOperation operation, ClientTorrentStatus torrent, CancellationToken cancellationToken)
    {
        var index = ImportPaths.FileIndex(torrent, operation.SourceClientPath);
        if (index < 0 || torrent.Files[index] is not { Wanted: true, Length: > 0 } file || file.BytesCompleted < file.Length) return false;
        var client = await database.AcquisitionDownloadClients.AsNoTracking()
            .SingleOrDefaultAsync(value => value.Id == operation.DownloadClientId, cancellationToken).ConfigureAwait(false);
        if (client is null) return false;
        var mappings = await database.DownloadClientPathMappings.AsNoTracking()
            .Where(mapping => mapping.DownloadClientId == client.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        return ImportPaths.Map(operation.SourceClientPath!, mappings, client) is { } localPath && files.TryInspect(localPath, out var source) &&
            (long)source.LogicalBytes == file.Length;
    }

    /// <summary>A pack's files mapped to the episodes it claimed, by their names (season and series packs, 2026-10-08).</summary>
    private async Task<PackMapping> MapPackAsync(ImportOperation operation, ClientTorrentStatus torrent, AcquisitionSettings settings,
        CancellationToken cancellationToken)
    {
        var claimed = await database.GrabClaims.AsNoTracking().Where(claim => claim.GrabId == operation.GrabId)
            .Join(database.Episodes.AsNoTracking(), claim => claim.EpisodeId, value => value.Id,
                (claim, value) => new { value.SeasonNumber, value.EpisodeNumber })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return ImportFileSelector.MapPack(torrent, settings.VideoExtensions,
            claimed.Select(value => (value.SeasonNumber, value.EpisodeNumber)).ToHashSet());
    }

    /// <summary>
    /// Hardlinks the source into the library under the target library's reconciliation lock (P5.I4). Never copies and
    /// never moves: any failure blocks with a stable reason and leaves the library untouched.
    /// </summary>
    private async Task LinkAsync(Guid operationId, Guid libraryId, Entry entry, Episode? episode, CancellationToken cancellationToken)
    {
        ImportOperation operation;
        await using (await libraryLock.AcquireAsync(libraryId, cancellationToken).ConfigureAwait(false))
        {
            database.ChangeTracker.Clear();
            operation = await database.ImportOperations.SingleAsync(value => value.Id == operationId, cancellationToken)
                .ConfigureAwait(false);
            if (operation.State != ImportStates.Linking) return;
            if (operation.SourceLocalPath is null || !files.TryInspect(operation.SourceLocalPath, out var source) ||
                source.PhysicalIdentity != operation.SourcePhysicalIdentity)
            {
                // A crash between identifying and linking, or a source that changed underneath: identify again.
                if (operation.DestinationPath is { } recorded && files.TryInspect(recorded, out var existing) &&
                    existing.PhysicalIdentity == operation.SourcePhysicalIdentity)
                {
                    await MarkLinkedAsync(operation, existing).ConfigureAwait(false);
                    SwapPlaceholders(operation, episode);
                }
                else
                {
                    operation.State = ImportStates.Identifying;
                    operation.DestinationPath = null;
                    operation.UpdatedAt = Now;
                    await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
                }

                return;
            }

            // Recovery: a destination recorded by an interrupted attempt that already shares the source inode is done.
            if (operation.DestinationPath is { } previous && files.TryInspect(previous, out var linkedBefore) &&
                linkedBefore.PhysicalIdentity == source.PhysicalIdentity)
            {
                await MarkLinkedAsync(operation, linkedBefore).ConfigureAwait(false);
                SwapPlaceholders(operation, episode);
            }
            else
            {
                var plan = await PlanDestinationAsync(operation, entry, episode, source, cancellationToken).ConfigureAwait(false);
                if (plan.Reason == ImportReasons.TargetExists && await IsPackAsync(operation.GrabId, cancellationToken).ConfigureAwait(false))
                {
                    // A pack fills only what is missing: an episode that gained a file meanwhile is skipped, not an error.
                    await SkipAsync(operation, ImportReasons.TargetExists, "The episode gained a file before the pack finished.")
                        .ConfigureAwait(false);
                    await FinishPackGrabAsync(operation.GrabId, cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (plan.Reason is { } reason)
                {
                    await BlockAsync(operation, reason, plan.Detail).ConfigureAwait(false);
                    return;
                }

                // The destination is durable before the filesystem changes, so recovery knows where to look.
                operation.DestinationPath = plan.Path;
                operation.DestinationRoot = plan.Root;
                operation.VersionLabel = plan.Label;
                operation.UpdatedAt = Now;
                await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);

                // Only a folder this attempt provably made (mkdir succeeded here) is ever removed again; one another process
                // made meanwhile is used and kept (prod safety review 2, finding 8).
                var created = new List<(string Path, string Identity)>();
                try
                {
                    foreach (var directory in plan.MissingDirectories)
                    {
                        if (files.CreateOwnDirectory(directory, out var existed) is { } identity) created.Add((directory, identity));
                        else if (!existed && !Directory.Exists(directory))
                            throw new IOException("The folder " + directory + " could not be created.");
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    RemoveCreated(created);
                    await BlockAsync(operation, ImportReasons.DestinationNotWritable, "The library folder cannot be written.")
                        .ConfigureAwait(false);
                    return;
                }

                var result = files.Link(source.CanonicalPath, plan.Path!);
                if (!result.Linked)
                {
                    RemoveCreated(created);
                    var (linkReason, linkDetail) = result.CrossDevice
                        ? (ImportReasons.CrossFilesystem, "The download and the library are on different mounts; nothing was copied.")
                        : result.Exists
                            ? (ImportReasons.DestinationCollision, "A different file appeared at the destination; it was left untouched.")
                            : (ImportReasons.DestinationNotWritable, $"The hardlink could not be created (errno {result.Errno}).");
                    await BlockAsync(operation, linkReason, linkDetail).ConfigureAwait(false);
                    return;
                }

                if (!files.TryInspect(plan.Path!, out var linked) || linked.PhysicalIdentity != source.PhysicalIdentity ||
                    linked.HardlinkCount < 2 || linked.LogicalBytes != source.LogicalBytes)
                {
                    await BlockAsync(operation, ImportReasons.DestinationCollision,
                        "The destination did not verify as a hardlink of the download.").ConfigureAwait(false);
                    return;
                }

                // The host's watcher reports the topmost folder this link created; its refresher groups this import
                // under that folder, or under the file when the folders already existed (P5.I5 scan wait).
                operation.RefreshAnchorPath = created.Count > 0 ? created[0].Path : plan.Path;
                await MarkLinkedAsync(operation, linked).ConfigureAwait(false);
                SwapPlaceholders(operation, episode);
                logger.LogInformation("Import {Operation} hardlinked the download into library {Library}", operation.Id,
                    operation.TargetLibraryId);
            }
        }

        await RequestScanAsync(operation).ConfigureAwait(false);
    }

    /// <summary>
    /// The import's half of the placeholder swap (P1.FU25, P1.FU30), under the library lock, after the real file is linked,
    /// verified and recorded and before the scan is requested: the plugin's placeholder items of the episode or movie go first,
    /// so the new item takes their parked user data by key on its first refresh. A failure here never fails the import (the
    /// sync removes a leftover placeholder once the real item is there).
    /// </summary>
    private void SwapPlaceholders(ImportOperation operation, Episode? episode)
    {
        if (operation.DestinationPath is null) return;
        var tmdbId = database.Entries.AsNoTracking().Where(entry => entry.Id == operation.EntryId)
            .Select(entry => entry.TmdbId).SingleOrDefault();
        Placeholders.PlaceholderItems.SwapForImport(library, operation.TargetLibraryId, tmdbId, episode?.SeasonNumber, episode?.EpisodeNumber,
            logger);
    }

    private async Task MarkLinkedAsync(ImportOperation operation, UnixFileSnapshot linked)
    {
        operation.State = ImportStates.Linked;
        operation.DestinationPath = linked.CanonicalPath;
        operation.DestinationPhysicalIdentity = linked.PhysicalIdentity;
        operation.DestinationFingerprint = linked.FileFingerprint;
        operation.HardlinkCountAfter = linked.HardlinkCount;
        operation.LinkedAt ??= Now;
        operation.Reason = null;
        operation.Error = null;
        operation.UpdatedAt = Now;
        await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private void RemoveCreated(List<(string Path, string Identity)> created)
    {
        // Only folders this attempt created, deepest first, and only while they are still the same folder and empty.
        for (var index = created.Count - 1; index >= 0; index--) files.RemoveOwnDirectory(created[index].Path, created[index].Identity);
    }

    /// <summary>
    /// A <c>linked</c> operation found at the start of a tick was interrupted before its scan: re-verify the link, then scan.
    /// </summary>
    private async Task RecoverLinkedAsync(ImportOperation operation, Entry entry, Episode? episode,
        CancellationToken cancellationToken)
    {
        if (operation.DestinationPath is { } destination && files.TryInspect(destination, out var linked) &&
            linked.PhysicalIdentity == operation.DestinationPhysicalIdentity)
        {
            // Interrupted between the link and the scan: the swap may not have run (P1.FU25).
            await using (await libraryLock.AcquireAsync(operation.TargetLibraryId, cancellationToken).ConfigureAwait(false))
                SwapPlaceholders(operation, episode);
            await RequestScanAsync(operation).ConfigureAwait(false);
            return;
        }

        if (operation.SourceLocalPath is { } sourcePath && files.TryInspect(sourcePath, out var source) &&
            source.PhysicalIdentity == operation.SourcePhysicalIdentity)
        {
            // The library link vanished before binding but the download survives: link again.
            operation.State = ImportStates.Linking;
            operation.DestinationPath = null;
            operation.UpdatedAt = Now;
            await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            await LinkAsync(operation.Id, operation.TargetLibraryId, entry, episode, cancellationToken).ConfigureAwait(false);
            return;
        }

        await BlockAsync(operation, ImportReasons.SourceMissing, "Both the library link and the download are gone.")
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Asks Jellyfin to refresh the folder that received the file (P5.I5). A reported change is enough when the
    /// host acts on it, but on the deployed host a brand-new folder stayed unindexed until a library scan ran,
    /// so the second attempt escalates to one rather than repeating a call that already did nothing (P5.I5).
    /// </summary>
    private async Task RequestScanAsync(ImportOperation operation, bool repeat = false)
    {
        try
        {
            libraryMonitor.ReportFileSystemChanged(operation.DestinationPath!);
            // The second request is the escalation to a library scan; a repeat after a restart asks for what was lost.
            if (operation.ScanAttempts >= (repeat ? 2 : 1)) library.QueueLibraryScan();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // The link stays; the next tick asks again.
            operation.Error = Bound("The targeted scan could not be requested: " + error.Message);
            operation.UpdatedAt = Now;
            await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            return;
        }

        operation.State = ImportStates.Scanning;
        if (!repeat) operation.ScanAttempts++;
        operation.ScanRequestedAt = Now;
        operation.Reason = null;
        operation.UpdatedAt = Now;
        await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        DiscoverNow(operation);
    }

    /// <summary>
    /// Makes Jellyfin hold the imported file now (P4.FU11, P4.FU12): one discovery request per file, which Jellyfin's folder
    /// validation takes together with the other files of the same moment (a pack is one look at its season). The reported change
    /// stays: if this finds nothing or fails, the monitor and the scan escalation still apply. Nothing waits for it.
    /// </summary>
    private void DiscoverNow(ImportOperation operation)
    {
        if (discovery is null || operation.DestinationPath is not { } destination) return;
        _ = discovery.DiscoverAsync(operation.TargetLibraryId, [destination]);
    }

    /// <summary>
    /// Tells the clients at once that the imported file's item is there (P4.FU12), after the import is committed: the item, and the
    /// folders it is in. Sent only to who may see the item (<see cref="LibraryNotifications"/>); never throws.
    /// </summary>
    private void TellClients(ImportOperation operation, Guid nativeItemId)
    {
        if (notifications is null) return;
        try
        {
            var item = library.GetItemById(nativeItemId);
            var folders = new List<Guid> { operation.TargetLibraryId };
            if (item is not null && item.ParentId != Guid.Empty) folders.Add(item.ParentId);
            if (item is MediaBrowser.Controller.Entities.TV.Episode { SeriesId: var seriesId } && seriesId != Guid.Empty) folders.Add(seriesId);
            notifications.Notify(new(operation.TargetLibraryId, operation.EpisodeId is null, [nativeItemId], [], folders.Distinct().ToArray()));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            logger.LogDebug(error, "Import {Operation} could not tell the clients; Jellyfin's own message still follows", operation.Id);
        }
    }

    /// <summary>
    /// Attributes reconciliation's binding of the destination to this operation and completes it (P5.I5). The binding is
    /// found by its media path; this service never creates one.
    /// </summary>
    private async Task ObserveBindingAsync(ImportOperation operation, AcquisitionSettings settings, CancellationToken cancellationToken)
    {
        var binding = await FindBindingAsync(operation, cancellationToken).ConfigureAwait(false);
        if (binding is not null)
        {
            // The import is complete when Jellyfin can play the file, not when it only lists it (P4.FU12): the item is no placeholder,
            // has been refreshed and shows a video stream (a probe that finds none stops being waited for, as does a refresh that
            // does not happen within the scan timeout). The link stays; the next local pass looks again.
            var waited = operation.ScanRequestedAt is { } requestedAt ? Now - requestedAt : TimeSpan.Zero;
            if (!NativeReadiness.IsReady(library, mediaSources, binding.Value.NativeItemId, binding.Value.OwnerItemId, Now, out var why) &&
                waited < TimeSpan.FromMinutes(Math.Max(1, settings.ScanTimeoutMinutes)))
            {
                logger.LogDebug("Import {Operation} is bound but Jellyfin cannot play the file yet: {Why}", operation.Id, why);
                return;
            }

            await CompleteAsync(operation.Id, binding.Value.BindingId, binding.Value.NativeItemId, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (operation.State != ImportStates.Scanning || operation.ScanRequestedAt is not { } requested) return;
        if (requested < session.StartedAt)
        {
            // Requested before this process started: the host's pending refresh (and any queued library scan) went with the
            // previous process, so waiting would only end in a full scan or a timeout (live finding 12). Repeat the same
            // request once; it counts as no new attempt, and the waits start again from it.
            logger.LogInformation("Import {Operation} repeats its scan request after a restart", operation.Id);
            await RequestScanAsync(operation, repeat: true).ConfigureAwait(false);
            return;
        }

        if (operation.ScanAttempts >= 2)
        {
            // After the escalation, the operation gives up only once the configured scan timeout has passed (P5.I5).
            if (Now - requested < TimeSpan.FromMinutes(Math.Max(1, settings.ScanTimeoutMinutes))) return;
        }
        else
        {
            // The reported change is cheap and usually enough, but the host acts on it only once its library monitor delay
            // has passed since the last related change, and every related change restarts that delay (v12.0
            // LibraryMonitor.CreateRefresher and FileRefresher.RestartTimer). Firing at the delay itself turned every import
            // into a full scan (seen live, 2026-09-25). So the escalation to a library scan waits for the delay plus a
            // margin, at least a minute, counted from the latest scan request on a related path: the same path, a parent
            // or child, or a sibling in the same folder, as upstream groups them. Requests count whatever the state of the
            // import that made them now is (a cancelled or finished import's report still restarted the host's timer), and
            // they are read from SQLite, so a restart keeps them. The deferral is bounded: three of those waits after this
            // import's own request the escalation happens regardless, so a busy folder cannot starve it. The scan timeout
            // is not applied here: a short timeout must not bring the escalation forward.
            var monitorDelay = Math.Max(0, serverConfiguration.Configuration.LibraryMonitorDelay);
            var firstWait = TimeSpan.FromSeconds(Math.Max(60, monitorDelay + 30));
            var cap = requested + firstWait * 3;
            if (Now < cap && (operation.RefreshAnchorPath ?? operation.DestinationPath) is { } anchor)
            {
                var windowStart = requested - firstWait;
                var recent = await database.ImportOperations.AsNoTracking()
                    .Where(other => other.Id != operation.Id && other.TargetLibraryId == operation.TargetLibraryId &&
                        other.ScanRequestedAt != null && other.ScanRequestedAt >= windowStart && other.DestinationPath != null)
                    .Select(other => new { other.ScanRequestedAt, Anchor = other.RefreshAnchorPath ?? other.DestinationPath })
                    .ToListAsync(cancellationToken).ConfigureAwait(false);
                var root = operation.DestinationRoot;
                var reference = recent.Where(other => RelatedRefreshPaths(anchor, other.Anchor!, root))
                    .Select(other => other.ScanRequestedAt!.Value).Append(requested).Max();
                var now = Now;
                if (now - reference < firstWait)
                {
                    // Past its own first wait and still unbound: without the related request this would escalate now.
                    // The line lets a live run see that decision for this operation (P5.I5 review P2-x).
                    if (now - requested >= firstWait)
                        logger.LogDebug(
                            "Import {Operation} defers its library scan {Elapsed:F0} s after its request: a related scan request came {Quiet:F0} s ago (wait {Wait:F0} s, cap {Cap:F0} s)",
                            operation.Id, (now - requested).TotalSeconds, (now - reference).TotalSeconds, firstWait.TotalSeconds,
                            (firstWait * 3).TotalSeconds);
                    return;
                }
            }
            else if (Now - requested < firstWait)
            {
                return;
            }
        }

        if (operation.ScanAttempts < 2)
        {
            await RequestScanAsync(operation).ConfigureAwait(false);
            return;
        }

        // The hardlink stays; a later full scan still binds it and completes the operation.
        await BlockAsync(operation, ImportReasons.BindingNotObserved,
            "Jellyfin did not bind the imported file after two targeted scans.").ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the host's library monitor can fold two imports' changes into one refresher, restarting its timer (v12.0
    /// <c>LibraryMonitor.CreateRefresher</c>): the same path, one inside the other, or siblings in one folder, compared
    /// on each import's refresh anchor (the topmost folder its link created, else its file). Siblings rebase a refresher to
    /// their parent, so a path inside either anchor's parent folder is related too; that parent is never taken above the
    /// library root. Two new series or title folders are therefore related, while episodes of existing series in different
    /// series folders are not.
    /// </summary>
    private static bool RelatedRefreshPaths(string first, string second, string? libraryRoot)
    {
        static string Normal(string path) => Path.TrimEndingDirectorySeparator(path);
        static bool Contains(string parent, string child) => child.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        var a = Normal(first);
        var b = Normal(second);
        if (string.Equals(a, b, StringComparison.Ordinal) || Contains(a, b) || Contains(b, a)) return true;
        var root = libraryRoot is null ? null : Normal(libraryRoot);
        string? Parent(string path)
        {
            var parent = Path.GetDirectoryName(path);
            return parent is null || root is not null && !string.Equals(parent, root, StringComparison.Ordinal) && !Contains(root, parent)
                ? null : parent;
        }

        var parentA = Parent(a);
        var parentB = Parent(b);
        if (parentA is null || parentB is null) return false;
        return string.Equals(parentA, parentB, StringComparison.Ordinal) || Contains(parentA, b) || Contains(parentB, a);
    }

    private async Task<(Guid BindingId, Guid NativeItemId, Guid? OwnerItemId)?> FindBindingAsync(ImportOperation operation, CancellationToken cancellationToken)
    {
        if (operation.DestinationPath is not { } destination) return null;
        if (operation.EpisodeId is { } episodeId)
        {
            var bindings = await database.EpisodeBindings.AsNoTracking().Where(binding => binding.EpisodeId == episodeId)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            return bindings.Where(binding => SamePath(binding.MediaPath, destination))
                .Select(binding => ((Guid, Guid, Guid?)?)(binding.Id, binding.JellyfinItemId, binding.OwnerItemId)).FirstOrDefault();
        }

        var movieBindings = await database.EntryBindings.AsNoTracking().Where(binding => binding.EntryId == operation.EntryId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return movieBindings.Where(binding => SamePath(binding.MediaPath, destination))
            .Select(binding => ((Guid, Guid, Guid?)?)(binding.Id, binding.JellyfinItemId, binding.OwnerItemId)).FirstOrDefault();
    }

    private bool SamePath(string? mediaPath, string destination) =>
        mediaPath is not null && (string.Equals(mediaPath, destination, StringComparison.Ordinal) ||
            files.TryCanonicalize(mediaPath, out var canonical) && string.Equals(canonical, destination, StringComparison.Ordinal));

    /// <summary>
    /// A grab is recorded before any file exists. Once its import has a binding, the grab's event names that file too, so a
    /// file's own history starts with the grab that brought it (0.1.0.0 detail page design fix, 2026-10-07). Saved with the
    /// import's own changes.
    /// </summary>
    private async Task StampGrabHistoryAsync(Guid entryId, Guid grabId, Guid bindingId, CancellationToken cancellationToken,
        Guid? packEpisodeId = null)
    {
        if (grabId == Guid.Empty || bindingId == Guid.Empty) return;
        var marker = "\"operationId\":\"" + grabId.ToString("D") + "\"";
        // A pack wrote one grab event per episode; each file's history takes only its own episode's.
        var episodeMarker = packEpisodeId is { } packEpisode ? "\"episodeId\":\"" + packEpisode.ToString("D") + "\"" : null;
        var grabs = await database.History.Where(history => history.EntryId == entryId && history.BindingId == null &&
                (history.EventType == "grabbed" || history.EventType == "auto_grabbed") && history.Data != null &&
                history.Data.Contains(marker) && (episodeMarker == null || history.Data.Contains(episodeMarker)))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var grab in grabs) grab.BindingId = bindingId;
    }

    /// <summary>
    /// Completes the import in one transaction: one <c>imported</c> event keyed by the operation, a fresh retention
    /// baseline (P3.T7) and a waiting seed release. The grab's target is released; its hash stays owned until the seed
    /// release ends.
    /// </summary>
    private async Task CompleteAsync(Guid operationId, Guid bindingId, Guid nativeItemId, CancellationToken cancellationToken)
    {
        var entryLibrary = await database.ImportOperations.AsNoTracking().Where(value => value.Id == operationId)
            .Select(value => value.TargetLibraryId).SingleAsync(cancellationToken).ConfigureAwait(false);
        await using var lease = await libraryLock.AcquireAsync(entryLibrary, cancellationToken).ConfigureAwait(false);
        database.ChangeTracker.Clear();
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var operation = await database.ImportOperations.SingleAsync(value => value.Id == operationId, cancellationToken)
            .ConfigureAwait(false);
        if (operation.State == ImportStates.Completed) return;
        var now = Now;
        operation.State = ImportStates.Completed;
        operation.Reason = null;
        operation.Error = null;
        operation.BindingId = bindingId;
        operation.NativeItemId = nativeItemId;
        operation.BoundAt = now;
        operation.CompletedAt = now;
        operation.UpdatedAt = now;
        operation.OpenGrabKey = null;
        var grab = await database.GrabOperations.SingleOrDefaultAsync(value => value.Id == operation.GrabId, cancellationToken)
            .ConfigureAwait(false);
        var pack = grab is not null && ReleaseScopes.IsPack(grab.Scope);
        // A pack releases each episode's claim as its import completes, and its own target once it holds nothing more (season
        // and series packs; Codex review of the pack plugin, finding 5).
        if (pack) await ReleasePackClaimAsync(operation, cancellationToken).ConfigureAwait(false);
        if (grab is not null && (!pack || await PackSettledAsync(grab.Id, operation.Id, operation.EpisodeId, cancellationToken)
                .ConfigureAwait(false)))
        {
            grab.ActiveTarget = null;
            grab.UpdatedAt = now;
        }

        // A replace grab removes the episode's or the movie's other files once this one is bound, through the version removal
        // and its guards. A movie's or an episode's Replace removes the files it held when the grab was admitted (user,
        // 2026-10-28; Codex review of the movie Replace, P1 1); a pack's, the files each episode holds now, fixed here under the
        // library lock (Codex re-review of the pack plugin, finding 2). Either way a version added later is never one of them.
        // The switch is read again here for every scope: turned off since the grab, nothing is removed and both stay (P1 3).
        if (grab?.Mode == GrabModes.Replace && operation.Intent == GrabIntents.AddVersion && operation.EntryId is { } replacedEntry)
        {
            if (!(await AcquisitionConfiguration.GetSettingsAsync(database, cancellationToken).ConfigureAwait(false)).EpisodeUpgradesEnabled)
            {
                operation.ReplaceState = ReplaceStates.Refused;
                operation.ReplaceDetail = "Replace was turned off before the new file arrived; it was added beside the files you have.";
            }
            else if (pack)
            {
                operation.ReplaceState = ReplaceStates.Pending;
                operation.ReplaceTargets = await PackReplaceService.SnapshotTargetsAsync(database, replacedEntry, operation.EpisodeId,
                    bindingId, operation.DestinationPath, cancellationToken).ConfigureAwait(false);
            }
            else if (grab.ReplaceTargets is null)
            {
                // A Replace grabbed before its files were recorded at the grab: nothing is known to be safe to remove.
                operation.ReplaceState = ReplaceStates.Refused;
                operation.ReplaceDetail = "This Replace was grabbed before its files were recorded; it was added beside the files you have.";
            }
            else
            {
                operation.ReplaceState = ReplaceStates.Pending;
                operation.ReplaceTargets = PackReplaceService.Without(grab.ReplaceTargets, bindingId, operation.DestinationPath);
            }
        }

        if (operation.EntryId is { } entryId)
        {
            // The imported representation starts retention from now; old completions and deadlines are ignored (P3.T7).
            await RetentionTargetReset.ResetAsync(database, entryId, operation.EpisodeId, now, cancellationToken).ConfigureAwait(false);
            if (!await database.History.AnyAsync(history => history.Id == operation.Id, cancellationToken).ConfigureAwait(false))
            {
                var episode = operation.EpisodeId is { } episodeId
                    ? await database.Episodes.AsNoTracking().SingleOrDefaultAsync(value => value.Id == episodeId, cancellationToken)
                        .ConfigureAwait(false)
                    : null;
                database.History.Add(new HistoryRecord
                {
                    Id = operation.Id, EntryId = entryId, EventType = "imported", CreatedAt = now, BindingId = bindingId,
                    Summary = Bound((episode is null ? "Imported " : $"Imported S{episode.SeasonNumber:00}E{episode.EpisodeNumber:00} ") +
                        (operation.VersionLabel is { } label ? label + " from " : "from ") + operation.ReleaseTitle),
                    Data = JsonSerializer.Serialize(new
                    {
                        operationId = operation.Id, operation.GrabId, operation.EpisodeId, releaseTitle = operation.ReleaseTitle,
                        versionLabel = operation.VersionLabel, logicalBytes = operation.SourceLogicalBytes,
                        bindingId, jellyfinItemId = nativeItemId, intent = operation.Intent
                    })
                });
            }

            await StampGrabHistoryAsync(entryId, operation.GrabId, bindingId, cancellationToken,
                pack ? operation.EpisodeId : null).ConfigureAwait(false);
        }

        if (!await database.SeedReleaseOperations.AnyAsync(value => value.ImportOperationId == operation.Id, cancellationToken)
                .ConfigureAwait(false))
            database.SeedReleaseOperations.Add(new SeedReleaseOperation
            {
                ImportOperationId = operation.Id, GrabId = operation.GrabId, EntryId = operation.EntryId, EpisodeId = operation.EpisodeId, Pack = pack,
                InfoHash = operation.InfoHash, DownloadClientId = operation.DownloadClientId, State = SeedReleaseStates.Waiting,
                Reason = SeedReleaseReasons.GoalUnmet, IndexerRatio = grab?.SeedRatio,
                IndexerSeconds = grab?.SeedMinutes is { } minutes ? minutes * 60L : null,
                SeedingPath = operation.SourceLocalPath ?? string.Empty, SeedingPhysicalIdentity = operation.SourcePhysicalIdentity ?? string.Empty,
                LibraryPath = operation.DestinationPath ?? string.Empty, SourceLogicalBytes = operation.SourceLogicalBytes ?? 0,
                PreparedAt = now, UpdatedAt = now
            });
        await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        logger.LogInformation("Import {Operation} completed: bound as native item {Item}", operation.Id, nativeItemId);
        // The notifications bar's Ready to Watch, once the import is committed (it never throws); before the clients are told, so
        // the list they read again holds it.
        await NotificationStore.ReadyAsync(database, operation, nativeItemId, logger).ConfigureAwait(false);
        TellClients(operation, nativeItemId);
        // The imported title's ratings are fetched within seconds when they are due (user decision 8); this only wakes the
        // background fetcher, after the import's own transaction has committed.
        if (operation.EntryId is { } imported) ratingsFetch?.Arrived(imported);
    }

    private sealed record DestinationPlan(string? Path, string? Root, string? Label, IReadOnlyList<string> MissingDirectories,
        string? Reason, string? Detail)
    {
        public static DestinationPlan Blocked(string reason, string detail) => new(null, null, null, [], reason, detail);
    }

    /// <summary>
    /// Chooses the destination: the bound native folder when one exists, otherwise a new folder under the first library
    /// root on the source's mount. Nothing existing is renamed and nothing is overwritten.
    /// </summary>
    private async Task<DestinationPlan> PlanDestinationAsync(ImportOperation operation, Entry entry, Episode? episode,
        UnixFileSnapshot source, CancellationToken cancellationToken)
    {
        var roots = LibraryRoots(operation.TargetLibraryId);
        if (roots.Count == 0)
            return DestinationPlan.Blocked(ImportReasons.LibraryRootMissing, "The target library has no readable folder.");
        var sourceMount = mounts.ReadMountTable();
        var sourceIdentity = sourceMount.Capture(source.CanonicalPath);
        var sameMountRoots = roots.Where(root => SameMount(sourceMount, sourceIdentity, root, source)).ToArray();
        var extension = ImportFileSelector.Extension(source.CanonicalPath);
        if (extension.Length == 0) extension = "mkv";

        if (episode is not null)
        {
            var settings = await AcquisitionConfiguration.GetSettingsAsync(database, cancellationToken).ConfigureAwait(false);
            var episodeGrab = await database.GrabOperations.AsNoTracking()
                .SingleOrDefaultAsync(value => value.Id == operation.GrabId, cancellationToken).ConfigureAwait(false);
            // Another version added by hand never needs episode upgrades; an automatic one and a replacement still do, as when
            // they were grabbed (user, 2026-10-09).
            // Automation's copy for phones replaces nothing either, so it never needs the switch (Codex review of Phase 12, P1).
            var manualAdd = episodeGrab is { Automatic: false } && episodeGrab.Mode != GrabModes.Replace ||
                episodeGrab is not null && GrabService.IsPhoneCopyAdd(episodeGrab);
            var addEpisodeVersion = operation.Intent == GrabIntents.AddVersion && (settings.EpisodeUpgradesEnabled || manualAdd);
            if (await database.EpisodeBindings.AsNoTracking().AnyAsync(binding => binding.EpisodeId == episode.Id, cancellationToken)
                    .ConfigureAwait(false) && !addEpisodeVersion)
                return DestinationPlan.Blocked(ImportReasons.TargetExists, operation.Intent == GrabIntents.AddVersion
                    ? "This episode already has a file; automatic versions and replacements are imported only when episode upgrades are enabled."
                    : "This episode already has a file.");
            var seriesFolder = await BoundSeriesFolderAsync(entry, roots, cancellationToken).ConfigureAwait(false);
            if (seriesFolder is not null && !SameMount(sourceMount, sourceIdentity, seriesFolder, source))
                return DestinationPlan.Blocked(ImportReasons.CrossFilesystem,
                    "The series folder is on a different mount from the download; nothing was copied.");
            string root;
            if (seriesFolder is null)
            {
                if (sameMountRoots.Length == 0) return CrossMount();
                root = sameMountRoots[0];
                seriesFolder = Path.Combine(root, ImportNaming.TitleFolder(entry.Title, entry.Year, entry.TmdbId));
            }
            else
            {
                var bound = seriesFolder;
                root = roots.First(candidate => MediaStorageIdentity.Contains(candidate, bound));
            }

            var seasonFolder = ExistingSeasonFolder(seriesFolder, episode.SeasonNumber) ??
                Path.Combine(seriesFolder, ImportNaming.SeasonFolder(episode.SeasonNumber));
            string? episodeLabel = null;
            if (addEpisodeVersion)
            {
                // Jellyfin 12 groups an episode's files only within one folder and only when they parse to the same season
                // and episode (V1, analysis C14): the new version goes beside the held file, which must parse as this
                // episode alone.
                var held = await database.EpisodeBindings.AsNoTracking()
                    .Where(binding => binding.EpisodeId == episode.Id && binding.MediaPath != null)
                    .OrderBy(binding => binding.OwnerItemId == null ? 0 : 1).Select(binding => binding.MediaPath!)
                    .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
                string? mainStem = null;
                if (held is not null)
                {
                    if (!ImportNaming.IsSingleEpisodeFile(held, episode.SeasonNumber, episode.EpisodeNumber))
                        return DestinationPlan.Blocked(ImportReasons.VersionsNotGrouped,
                            $"{Path.GetFileName(held)} does not read as S{episode.SeasonNumber:00}E{episode.EpisodeNumber:00} alone, so Jellyfin would not group a new version with it.");
                    if (Path.GetDirectoryName(held) is { } heldFolder && MediaStorageIdentity.Contains(root, heldFolder))
                    {
                        seasonFolder = heldFolder;
                        mainStem = Path.GetFileNameWithoutExtension(held);
                    }
                }

                var release = episodeGrab is null ? null : JsonSerializer.Deserialize<ParsedRelease>(episodeGrab.ParsedJson);
                episodeLabel = ImportNaming.VersionLabel(release);
                // Jellyfin 12 makes the file whose name carries a resolution (`720p`) the episode's main version, ahead of one
                // without, whatever either really is, and among files without one the first by name (v12.0 VideoListResolver).
                // The new file names its resolution only when it is higher than every version held, so a lower or equal one never
                // becomes the default (user, 2026-10-09). Its version label still names the resolution in the plugin's rows and
                // history; held files are never renamed. Every name is checked against Jellyfin's own grouping of the folder
                // before anything is linked (Codex review of the user fixes, findings 1 and 2).
                var ranked = await RanksAboveHeldAsync(entry.Id, episode.Id, release?.Resolution, cancellationToken).ConfigureAwait(false);
                var fileLabel = ranked ? episodeLabel : ImportNaming.UnrankedVersionLabel(release);
                IReadOnlyList<string> stems = ranked ? [] : ImportNaming.UnrankedStems(mainStem);
                var seasonItem = mainStem is null ? null : NativeFolder(seasonFolder);
                var colliding = false;
                for (var attempt = 1; attempt <= 9; attempt++)
                {
                    var label = attempt == 1 ? fileLabel : fileLabel + " v" + attempt;
                    var names = stems.Select(stem => ImportNaming.VersionBeside(stem, label, extension))
                        .Append(ImportNaming.EpisodeFile(Path.GetFileName(seriesFolder), episode.SeasonNumber, episode.EpisodeNumber, extension, label));
                    foreach (var name in names)
                    {
                        var candidate = Path.Combine(seasonFolder, name);
                        if (!ImportNaming.FitsFileName(name) || !ImportNaming.IsSingleEpisodeFile(candidate, episode.SeasonNumber, episode.EpisodeNumber) ||
                            !ranked && ImportNaming.NamesResolution(Path.GetFileNameWithoutExtension(name)))
                            continue;
                        if (files.Probe(candidate) != PathPresence.Absent)
                        {
                            colliding = true;
                            continue;
                        }

                        // Beside the episode's main file: grouped with it, and, for a lower version, never ahead of it.
                        var grouping = mainStem is null ? null
                            : JellyfinGrouping.MainOf(seasonFolder, candidate, root, path => IgnoredByHost(path, seasonItem));
                        if (mainStem is not null && (grouping is null || !grouping.Value.Members.Contains(held, StringComparer.Ordinal) ||
                                !ranked && !string.Equals(grouping.Value.Main, held, StringComparison.Ordinal)))
                            continue;
                        return new(candidate, root, episodeLabel, Missing(seriesFolder, seasonFolder), null, null);
                    }
                }

                return colliding
                    ? DestinationPlan.Blocked(ImportReasons.DestinationCollision, "Every version label for this episode is already used.")
                    : DestinationPlan.Blocked(ImportReasons.VersionsNotGrouped,
                        "No name for the new version would keep the higher-resolution file the episode's default in Jellyfin; nothing was linked.");
            }

            var path = Path.Combine(seasonFolder, ImportNaming.EpisodeFile(Path.GetFileName(seriesFolder), episode.SeasonNumber,
                episode.EpisodeNumber, extension, episodeLabel));
            if (files.Probe(path) != PathPresence.Absent)
                return DestinationPlan.Blocked(ImportReasons.DestinationCollision, "A file already has the episode's destination name.");
            return new(path, root, episodeLabel, Missing(seriesFolder, seasonFolder), null, null);
        }

        var (movieFolder, heldUngrouped) = await BoundMovieFolderAsync(entry, roots, cancellationToken).ConfigureAwait(false);
        // Another version of a title whose only files lie directly in a library root: a new file in a folder of its own would
        // be a separate movie to Jellyfin, never a version of it (V1 S2). An upgrade replaces the held file instead.
        if (movieFolder is null && heldUngrouped && operation.Intent == GrabIntents.AddVersion)
            return DestinationPlan.Blocked(ImportReasons.VersionsNotGrouped,
                "The title's file lies directly in the library folder, so Jellyfin would not group a new version with it.");
        if (movieFolder is not null && !SameMount(sourceMount, sourceIdentity, movieFolder, source))
            return DestinationPlan.Blocked(ImportReasons.CrossFilesystem,
                "The movie's folder is on a different mount from the download; nothing was copied.");
        string movieRoot;
        // The title folder already there for the movie (its placeholder's, P1.FU26), when it is on the download's mount: the file
        // joins the placeholder, which the swap then removes.
        if (movieFolder is null && SeriesFolders.TitleFolderByTmdbId(files, sameMountRoots, entry.TmdbId) is { } titled)
            movieFolder = titled;
        if (movieFolder is null)
        {
            if (sameMountRoots.Length == 0) return CrossMount();
            movieRoot = sameMountRoots[0];
            movieFolder = Path.Combine(movieRoot, ImportNaming.TitleFolder(entry.Title, entry.Year, entry.TmdbId));
        }
        else
        {
            var bound = movieFolder;
            movieRoot = roots.First(candidate => MediaStorageIdentity.Contains(candidate, bound));
        }

        var folderName = Path.GetFileName(movieFolder);
        // A second version lands beside the title's file only where Jellyfin 12 will group them; otherwise the new file would
        // become a movie of its own and change what stock Delete removes (V1, analysis C14). Existing files are never renamed.
        if (ImportNaming.NonGroupingVideo(movieFolder, folderName) is { } loose)
            return DestinationPlan.Blocked(ImportReasons.VersionsNotGrouped,
                $"{loose} is not named after its folder, so Jellyfin would not group a new version with it.");
        var grab = await database.GrabOperations.AsNoTracking().SingleOrDefaultAsync(value => value.Id == operation.GrabId, cancellationToken)
            .ConfigureAwait(false);
        var parsed = grab is null ? null : JsonSerializer.Deserialize<ParsedRelease>(grab.ParsedJson);
        var baseLabel = ImportNaming.VersionLabel(parsed);
        // The label must not collide with a sibling; a later version gets a numbered label rather than an overwrite.
        for (var attempt = 1; attempt <= 9; attempt++)
        {
            var label = attempt == 1 ? baseLabel : baseLabel + " v" + attempt;
            var path = Path.Combine(movieFolder, ImportNaming.MovieFile(folderName, label, extension));
            if (files.Probe(path) == PathPresence.Absent && !SiblingUsesLabel(movieFolder, folderName, label))
                return new(path, movieRoot, label, Missing(movieFolder), null, null);
        }

        return DestinationPlan.Blocked(ImportReasons.DestinationCollision, "Every version label for this movie is already used.");

        DestinationPlan CrossMount() => DestinationPlan.Blocked(ImportReasons.CrossFilesystem,
            "No folder of the target library is on the download's mount; nothing was copied.");
    }

    /// <summary>The library's own item for a folder, the parent its ignore rules are asked with; null when it has none.</summary>
    private MediaBrowser.Controller.Entities.BaseItem? NativeFolder(string folder)
    {
        try
        {
            return library.FindByPath(folder, true);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether the host's scan leaves a file out, by its own ignore patterns and configured rules (ILibraryManager.IgnoreFile).
    /// A rule that cannot answer counts as not ignoring, so the file still takes part in the grouping check.
    /// </summary>
    private bool IgnoredByHost(string path, MediaBrowser.Controller.Entities.BaseItem? parent)
    {
        try
        {
            return library.IgnoreFile(new MediaBrowser.Model.IO.FileSystemMetadata
            {
                FullName = path, Name = Path.GetFileName(path), Extension = Path.GetExtension(path), IsDirectory = false, Exists = true
            }, parent!);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether a new version of <paramref name="resolution"/> is known to be higher than every version the episode holds: each
    /// held version's resolution read from its name or the release it was imported from, else from the size Jellyfin probed,
    /// classified like the versions row (<see cref="Automation.VersionQuality.NativeResolution"/>). A held version whose
    /// resolution cannot be read is never assumed lower, so the new file does not displace it.
    /// </summary>
    private async Task<bool> RanksAboveHeldAsync(Guid entryId, Guid episodeId, string? resolution, CancellationToken cancellationToken)
    {
        var rank = Automation.VersionQuality.OrderOf(resolution);
        if (rank == 0) return false;
        var held = await Automation.VersionQuality.HeldAsync(database, entryId, episodeId, cancellationToken, library).ConfigureAwait(false);
        foreach (var version in held)
        {
            var heldRank = Automation.VersionQuality.OrderOf(version.Resolution);
            if (heldRank == 0)
            {
                try
                {
                    if (library.GetItemById(version.JellyfinItemId) is MediaBrowser.Controller.Entities.Video video)
                        heldRank = Automation.VersionQuality.OrderOf(video.Width, video.Height);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    heldRank = 0;
                }
            }

            if (heldRank == 0 || heldRank >= rank) return false;
        }

        return true;
    }

    private static bool SiblingUsesLabel(string folder, string folderName, string label)
    {
        try
        {
            if (!Directory.Exists(folder)) return false;
            var prefix = folderName + " - " + label + ".";
            return Directory.EnumerateFiles(folder).Any(file => Path.GetFileName(file).StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static IReadOnlyList<string> Missing(params string[] directories) =>
        directories.Where(directory => !Directory.Exists(directory)).ToArray();

    private static string? ExistingSeasonFolder(string seriesFolder, int season) => SeriesFolders.ExistingSeasonFolder(seriesFolder, season);

    /// <summary>
    /// The folder of a file the movie already holds, where a new version is grouped with it; null with
    /// <c>HeldUngrouped</c> false when the movie holds no file, or true when it holds files but none in a folder of its own
    /// (directly in a library root), where no new version can join them (whole-review chunk 2b, P2 5).
    /// </summary>
    private async Task<(string? Folder, bool HeldUngrouped)> BoundMovieFolderAsync(Entry entry, IReadOnlyList<string> roots,
        CancellationToken cancellationToken)
    {
        var bindings = await database.EntryBindings.AsNoTracking().Where(binding => binding.EntryId == entry.Id && binding.MediaPath != null)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var heldUngrouped = false;
        foreach (var binding in bindings.OrderBy(binding => binding.JellyfinItemId == binding.VersionGroupId ? 0 : 1)
                     .ThenBy(binding => binding.JellyfinItemId))
        {
            if (!files.TryCanonicalize(binding.MediaPath!, out var media)) continue;
            var folder = Path.GetDirectoryName(media);
            // A movie file directly in a library root has no folder of its own to group versions in.
            if (folder is null || roots.Any(root => string.Equals(Path.TrimEndingDirectorySeparator(root), folder, StringComparison.Ordinal)))
            {
                heldUngrouped = true;
                continue;
            }

            if (roots.Any(root => MediaStorageIdentity.Contains(root, folder))) return (folder, false);
        }

        return (null, heldUngrouped);
    }

    private Task<string?> BoundSeriesFolderAsync(Entry entry, IReadOnlyList<string> roots, CancellationToken cancellationToken) =>
        SeriesFolders.BoundSeriesFolderAsync(database, library, files, entry.Id, roots, cancellationToken);

    private IReadOnlyList<string> LibraryRoots(Guid libraryId) => SeriesFolders.LibraryRoots(library, files, libraryId);

    /// <summary>
    /// Returns true when <paramref name="target"/> (or its nearest existing ancestor) is on the source's mount and
    /// device. Two bind mounts of one filesystem share a device but still refuse <c>link(2)</c>, so both are compared.
    /// </summary>
    private bool SameMount(MountTable table, string? sourceMount, string target, UnixFileSnapshot source)
    {
        var existing = target;
        while (!Directory.Exists(existing))
        {
            var parent = Path.GetDirectoryName(existing);
            if (parent is null || parent == existing) return false;
            existing = parent;
        }

        if (!files.TryGetDirectoryDevice(existing, out var canonical, out var device)) return false;
        var sourceDevice = source.PhysicalIdentity.Length >= 17 ? source.PhysicalIdentity[..17] : string.Empty;
        return sourceMount is not null && table.Capture(canonical) == sourceMount && device == sourceDevice;
    }

    private async Task<bool> IsPackAsync(Guid grabId, CancellationToken cancellationToken) =>
        ReleaseScopes.IsPack(await database.GrabOperations.AsNoTracking().Where(value => value.Id == grabId)
            .Select(value => value.Scope).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false));

    /// <summary>Ends a pack's import of one episode without an error: the episode needs nothing from the pack.</summary>
    private async Task SkipAsync(ImportOperation operation, string reason, string detail)
    {
        var now = Now;
        operation.State = ImportStates.Cancelled;
        operation.Reason = reason;
        operation.Error = Bound(detail);
        operation.CompletedAt = operation.UpdatedAt = now;
        operation.OpenGrabKey = null;
        await ReleasePackClaimAsync(operation, CancellationToken.None).ConfigureAwait(false);
        if (operation.EntryId is { } entryId)
            database.History.Add(new HistoryRecord
            {
                EntryId = entryId, EventType = "pack_episode_skipped", CreatedAt = now, Summary = Bound("Skipped in the pack: " + detail),
                Data = JsonSerializer.Serialize(new { operationId = operation.Id, operation.GrabId, operation.EpisodeId, reason })
            });
        await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Finishes a pack once every one of its imports is final (season and series packs, 2026-10-08): its target and claims are
    /// released, and a pack where no file was imported fails with <c>pack_no_files</c>. Its hash stays owned while the client
    /// holds the torrent, as for any import, until a seed release or a queue removal gives it back.
    /// </summary>
    private async Task FinishPackGrabAsync(Guid grabId, CancellationToken cancellationToken)
    {
        var grab = await database.GrabOperations.SingleOrDefaultAsync(value => value.Id == grabId, cancellationToken).ConfigureAwait(false);
        if (grab is null || !ReleaseScopes.IsPack(grab.Scope) || grab.ActiveTarget is null) return;
        var children = await database.ImportOperations.AsNoTracking().Where(value => value.GrabId == grabId)
            .Select(value => new { value.State, value.Reason }).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (children.Any(child => ImportStates.Open.Contains(child.State))) return;
        // An episode whose failed import can still be retried keeps its claim, and the pack its target, until it is retried or
        // removed from the queue.
        if (await database.GrabClaims.AnyAsync(claim => claim.GrabId == grabId && claim.ActiveKey != null, cancellationToken)
                .ConfigureAwait(false))
            return;
        var now = Now;
        grab.ActiveTarget = null;
        grab.UpdatedAt = now;
        if (!children.Any(child => child.State == ImportStates.Completed) &&
            children.All(child => child.Reason == ImportReasons.PackEpisodeMissing))
        {
            grab.State = GrabStates.Failed;
            grab.FailureCode = ImportReasons.PackNoFiles;
            if (grab.EntryId is { } entryId)
                database.History.Add(new HistoryRecord
                {
                    EntryId = entryId, EventType = "import_failed", CreatedAt = now,
                    Summary = Bound("Import failed: " + ImportMessages.For(ImportReasons.PackNoFiles)),
                    Data = JsonSerializer.Serialize(new { grabId, reason = ImportReasons.PackNoFiles })
                });
        }

        await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        logger.LogInformation("Pack grab {Grab} finished: every import is final", grabId);
    }

    /// <summary>
    /// Names, once per pack, the files it holds that no claimed episode takes: specials, other seasons, multi-episode files
    /// and files without numbering (season and series packs, 2026-10-08).
    /// </summary>
    private async Task RecordPackSkipsAsync(ImportOperation operation, PackMapping mapping, CancellationToken cancellationToken)
    {
        if (mapping.Skipped.Count == 0 || operation.EntryId is not { } entryId) return;
        var marker = "\"grabId\":\"" + operation.GrabId.ToString("D") + "\"";
        if (await database.History.AnyAsync(history => history.EntryId == entryId && history.EventType == "pack_file_skipped" &&
                history.Data != null && history.Data.Contains(marker), cancellationToken).ConfigureAwait(false))
            return;
        var now = Now;
        foreach (var (name, reason) in mapping.Skipped)
            database.History.Add(new HistoryRecord
            {
                EntryId = entryId, EventType = "pack_file_skipped", CreatedAt = now,
                Summary = Bound("Skipped " + Path.GetFileName(name) + " in the pack: " + PackMapping.Describe(reason)),
                Data = JsonSerializer.Serialize(new { grabId = operation.GrabId, file = name, reason })
            });
    }

    private async Task BlockAsync(ImportOperation operation, string reason, string? detail)
    {
        var now = Now;
        operation.State = ImportStates.Blocked;
        operation.Reason = reason;
        operation.Error = detail is null ? null : Bound(detail);
        operation.UpdatedAt = now;
        // One history event per reason change, never one per tick (P5.I3).
        if (operation.HistoryReason != reason && operation.EntryId is { } entryId)
        {
            operation.HistoryReason = reason;
            database.History.Add(new HistoryRecord
            {
                EntryId = entryId, EventType = "import_blocked", CreatedAt = now,
                Summary = Bound("Import stopped: " + ImportMessages.For(reason)),
                Data = JsonSerializer.Serialize(new { operationId = operation.Id, operation.EpisodeId, reason })
            });
        }

        await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        logger.LogInformation("Import {Operation} blocked: {Reason}", operation.Id, reason);
    }

    private async Task FailAsync(ImportOperation operation, string reason, string detail)
    {
        var now = Now;
        operation.State = ImportStates.Failed;
        operation.Reason = reason;
        operation.Error = Bound(detail);
        operation.UpdatedAt = now;
        operation.CompletedAt = now;
        operation.OpenGrabKey = null;
        if (reason is ImportReasons.PackEpisodeMissing or ImportReasons.TargetMissing &&
            await IsPackAsync(operation.GrabId, CancellationToken.None).ConfigureAwait(false))
            await ReleasePackClaimAsync(operation, CancellationToken.None).ConfigureAwait(false);
        if (operation.EntryId is { } entryId && await database.Entries.AnyAsync(entry => entry.Id == entryId).ConfigureAwait(false))
            database.History.Add(new HistoryRecord
            {
                EntryId = entryId, EventType = "import_failed", CreatedAt = now, Summary = Bound("Import failed: " + ImportMessages.For(reason)),
                Data = JsonSerializer.Serialize(new { operationId = operation.Id, operation.EpisodeId, reason })
            });
        await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        await FinishPackGrabAsync(operation.GrabId, CancellationToken.None).ConfigureAwait(false);
    }

    internal static string Bound(string value) => value.Length <= 1024 ? value : value[..1024];
}

/// <summary>User-facing sentences for stable import reasons; the web keeps the same table in its constants module.</summary>
public static class ImportMessages
{
    /// <summary>Returns the sentence for a reason code.</summary>
    public static string For(string? reason) => reason switch
    {
        ImportReasons.PathUnmapped => "the download's path is not mapped to a folder Jellyfin can open.",
        ImportReasons.SourceMissing => "the downloaded file could not be found.",
        ImportReasons.SourceSizeMismatch => "the downloaded file's size does not match the torrent.",
        ImportReasons.NoVideoFile => "the torrent contains no video file.",
        ImportReasons.AmbiguousFiles => "the torrent contains several files that could be the title.",
        ImportReasons.ArchiveUnsupported => "the release is packed in an archive, which is never extracted.",
        ImportReasons.EpisodeMismatch => "the file is a different episode from the one grabbed.",
        ImportReasons.TargetExists => "this episode already has a file.",
        ImportReasons.CrossFilesystem => "the download and the library are on different mounts; nothing was copied.",
        ImportReasons.DestinationNotWritable => "the library folder cannot be written.",
        ImportReasons.DestinationCollision => "another file already has the destination name.",
        ImportReasons.VersionsNotGrouped => "Jellyfin would not group the new file with the title's existing file, so it would become a separate title; nothing was linked.",
        ImportReasons.LibraryRootMissing => "the library has no usable folder.",
        ImportReasons.ScanTimeout => "Jellyfin did not scan the new file in time.",
        ImportReasons.BindingNotObserved => "Jellyfin did not add the new file to the library.",
        ImportReasons.ClientUnreachable => "the download client cannot be reached.",
        ImportReasons.TorrentMissing => "the download client no longer has this torrent.",
        ImportReasons.ImportDisabled => "importing is turned off.",
        ImportReasons.Cancelled => "it was removed from the queue.",
        ImportReasons.TargetMissing => "the title was removed from the catalog.",
        ImportReasons.ClientMissing => "the download client is no longer configured.",
        ImportReasons.PackEpisodeMissing => "the pack holds no file for this episode.",
        ImportReasons.PackNoFiles => "no file of the pack matched an episode it was grabbed for.",
        _ => "an unexpected problem occurred."
    };
}

using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using JellyfinMod.Api.Contracts;
using JellyfinMod.Data;
using JellyfinMod.Services;
using JellyfinMod.Services.Acquisition;
using JellyfinMod.Services.Import;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace JellyfinMod.Api;

/// <summary>
/// The download queue (P5.I7): a monitor of downloads, imports and seeding copies, not a torrent client. Remove and Open
/// in client are its only actions. Rows are filtered by library access; ordinary users see them only when the
/// administrator allows it, and every write requires elevation.
/// </summary>
[ApiController, Authorize, Route("JellyfinMod")]
public sealed class QueueController(
    ModDbContext database,
    DatabaseInitializer readiness,
    LibraryAccess access,
    QueueReader reader,
    ImportService imports,
    ImportMonitor monitor,
    ImportTickGate gate,
    ClientSnapshotCache snapshots,
    AcquisitionConfiguration configuration,
    DownloadClientDrivers drivers,
    UnixFileInspector files,
    ILibraryManager library,
    TimeProvider time,
    IAuthorizationService authorization) : ControllerBase
{
    /// <summary>Lists open downloads, imports and seeding copies the caller may see.</summary>
    [HttpGet("Queue")]
    public async Task<ActionResult<QueueResultDto>> Queue([FromQuery(Name = "state")] string[]? states, [FromQuery] Guid? entryId,
        CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        var result = await reader.ReadAsync(user, await IsAdministratorAsync(), states, entryId, ClientSnapshotCache.QueueFreshness,
            cancellationToken);
        return result is null ? Refuse(403, "queue_admin_only", "The download queue is available to administrators.") : result;
    }

    /// <summary>Gets one import operation; inaccessible targets answer with the concealed 404.</summary>
    [HttpGet("Imports/{id:guid}")]
    public async Task<ActionResult<ImportOperationDto>> Get(Guid id, CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        var administrator = await IsAdministratorAsync();
        var settings = await AcquisitionConfiguration.GetSettingsAsync(database, cancellationToken);
        var operation = await database.ImportOperations.AsNoTracking().SingleOrDefaultAsync(value => value.Id == id, cancellationToken);
        if (operation is null || !await CanSeeAsync(user, administrator, operation, cancellationToken)) return NotFound();
        if (!administrator && !settings.QueueVisibleToUsers)
            return Refuse(403, "queue_admin_only", "The download queue is available to administrators.");
        return QueueReadModel.Operation(operation, administrator);
    }

    /// <summary>
    /// Retries an import. A blocked operation resumes itself after its cause was fixed; a failed one is replaced by a new
    /// operation for the same grab, refused while another operation for that grab is open.
    /// </summary>
    [HttpPost("Imports/{id:guid}/Retry"), Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<ImportOperationDto>> Retry(Guid id, CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        ImportOperation result;
        await using (await gate.AcquireAsync(cancellationToken))
        {
            database.ChangeTracker.Clear();
            var operation = await database.ImportOperations.SingleOrDefaultAsync(value => value.Id == id, cancellationToken);
            if (operation is null || !await CanSeeAsync(user, true, operation, cancellationToken)) return NotFound();
            var now = time.GetUtcNow().UtcDateTime;
            var packGrab = await PackOfAsync(operation, cancellationToken);
            // A pack is acted on only by someone who may read every episode it claimed (Codex review of the pack plugin,
            // finding 10).
            if (packGrab is not null && !await CanSeePackAsync(user, true, packGrab, cancellationToken)) return NotFound();
            if (operation.State == ImportStates.Blocked)
            {
                // Everything is re-inspected from the start; nothing recorded is trusted blindly.
                operation.State = operation.LinkedAt is not null && operation.DestinationPath is not null
                    ? ImportStates.Linked
                    : ImportStates.Waiting;
                if (operation.State == ImportStates.Waiting) operation.DestinationPath = null;
                operation.Reason = null;
                operation.Error = null;
                operation.HistoryReason = null;
                operation.ScanAttempts = 0;
                operation.UpdatedAt = now;
                await database.SaveChangesAsync(cancellationToken);
                result = operation;
            }
            else if (packGrab is not null)
            {
                // A failed episode of a pack is retried alone, with its own intent and ancestry; a retry on the pack's row
                // (any other episode of it) retries every failed episode of the pack (Codex review of the pack plugin,
                // finding 5).
                var failed = operation.State == ImportStates.Failed
                    ? [operation]
                    : await database.ImportOperations.Where(value => value.GrabId == packGrab.Id && value.State == ImportStates.Failed &&
                            !database.ImportOperations.Any(retry => retry.RetryOfId == value.Id))
                        .OrderBy(value => value.CreatedAt).ToListAsync(cancellationToken);
                if (failed.Count == 0) return Refuse(409, "import_not_retryable", "Only blocked or failed imports can be retried.");
                ImportOperation? first = null;
                foreach (var child in failed)
                {
                    var (retried, refusal) = await ImportService.RetryPackEpisodeAsync(database, packGrab, child, now, cancellationToken);
                    if (refusal is not null)
                        return refusal == "import_open"
                            ? Refuse(409, "import_open", "Another import of this episode is still open.")
                            : Refuse(409, "grab_missing", "The grab of this import no longer exists.");
                    first ??= retried;
                }

                try
                {
                    await database.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateException error) when (error.InnerException is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 })
                {
                    return Refuse(409, "grab_active", "Another grab now holds this episode or this pack's season; the pack is not imported again.");
                }

                result = first!;
            }
            else if (operation.State == ImportStates.Failed)
            {
                if (await database.ImportOperations.AnyAsync(value => value.GrabId == operation.GrabId &&
                        ImportStates.Open.Contains(value.State), cancellationToken))
                    return Refuse(409, "import_open", "Another import of this grab is still open.");
                var grab = await database.GrabOperations.SingleOrDefaultAsync(value => value.Id == operation.GrabId, cancellationToken);
                if (grab is null) return Refuse(409, "grab_missing", "The grab of this import no longer exists.");
                result = await ImportService.CreateForGrabAsync(database, grab, now, cancellationToken) ??
                    throw new InvalidOperationException("The grab has no target.");
                result.RetryOfId = operation.Id;
                result.Intent = operation.Intent;
                await database.SaveChangesAsync(cancellationToken);
            }
            else
            {
                return Refuse(409, "import_not_retryable", "Only blocked or failed imports can be retried.");
            }
        }

        monitor.Wake();
        return StatusCode(202, QueueReadModel.Operation(result, true));
    }

    /// <summary>
    /// Removes a row. Never touches a library file. With <c>removeFromClient</c>, has the client forget the torrent, only when
    /// this plugin added it, and keeps its files for the manual cleanup; with <c>deleteFiles</c> as well, the client deletes
    /// what the torrent downloaded instead, only while no file of it was ever imported (user, 2026-10-26), and otherwise the
    /// removal is refused with nothing changed; with <c>blocklist</c>, Phase 4 scoring rejects the release afterwards.
    /// </summary>
    [HttpDelete("Queue/{id:guid}"), Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<ImportOperationDto>> Remove(Guid id, [FromBody] QueueRemoveRequest? request,
        CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        request ??= new QueueRemoveRequest();
        await using var lease = await gate.AcquireAsync(cancellationToken);
        database.ChangeTracker.Clear();
        var operation = await database.ImportOperations.SingleOrDefaultAsync(value => value.Id == id, cancellationToken);
        if (operation is null || !await CanSeeAsync(user, true, operation, cancellationToken)) return NotFound();
        var grab = await database.GrabOperations.SingleOrDefaultAsync(value => value.Id == operation.GrabId, cancellationToken);
        var pack = grab is not null && ReleaseScopes.IsPack(grab.Scope);
        // A pack is removed whole, so only by someone who may read every episode it claimed (Codex review of the pack plugin,
        // finding 10); every import of it still in the queue, open or failed, and every seed release of it go with it
        // (finding 9).
        if (pack && !await CanSeePackAsync(user, true, grab!, cancellationToken)) return NotFound();
        var removed = pack
            ? await database.ImportOperations.Where(value => value.GrabId == grab!.Id && (ImportStates.Open.Contains(value.State) ||
                value.State == ImportStates.Failed && !database.ImportOperations.Any(retry => retry.RetryOfId == value.Id)))
                .ToListAsync(cancellationToken)
            : ImportStates.Open.Contains(operation.State) || operation.State == ImportStates.Failed ? [operation] : [];
        var removedSeeds = pack
            ? await database.SeedReleaseOperations.Where(value => value.GrabId == grab!.Id && SeedReleaseStates.Open.Contains(value.State))
                .ToListAsync(cancellationToken)
            : await database.SeedReleaseOperations.Where(value => value.ImportOperationId == id && SeedReleaseStates.Open.Contains(value.State))
                .ToListAsync(cancellationToken);
        if (removed.Count == 0 && removedSeeds.Count == 0) return Refuse(409, "not_in_queue", "This import is no longer in the queue.");
        // A seeding copy being released waits for that release; a deleting removal asks the client first, so a release that
        // removed the torrent and then timed out does not hold it up, and one whose torrent is still there is refused below as
        // delete_not_allowed (Codex review of the P2 fixes, 2026-10-27).
        if (!request.DeleteFiles && removedSeeds.Any(value => value.State == SeedReleaseStates.Removing))
            return Refuse(409, "seed_release_in_progress", "The seeding copy is being released; try again shortly.");
        // Deleting the downloaded files (user, 2026-10-26; Transmission's own delete-local-data, user, 2026-10-27) is the client's
        // delete-with-data, so it needs the client removal.
        if (request.DeleteFiles && !request.RemoveFromClient)
            return Refuse(409, DeleteNotAllowed, "Deleting the downloaded files also removes the torrent from the client.");

        var removedFromClient = false;
        var deletedFiles = false;
        if (request.RemoveFromClient)
        {
            var client = await database.AcquisitionDownloadClients.AsNoTracking()
                .SingleOrDefaultAsync(value => value.Id == operation.DownloadClientId, cancellationToken);
            if (client is null || drivers.Get(client.Kind) is not { } driver)
                return Refuse(409, ImportReasons.ClientMissing, "The download client is no longer configured.");
            // The removed row's own torrent is always asked for: a failed row is not among the tracked hashes, and leaving it
            // out would read as the client no longer having it (Codex review 2026-10-26, P2 6).
            var snapshot = await imports.SnapshotAsync(client.Id, TimeSpan.Zero, cancellationToken, operation.InfoHash);
            if (!snapshot.Reachable)
                return Refuse(503, ImportReasons.ClientUnreachable, "The download client cannot be reached; nothing was changed.");
            // A torrent the client no longer has is not deleted, so the row goes with nothing refused (Codex review 2026-10-26,
            // P2 7); every check below applies only to a torrent the client still holds.
            if (snapshot.Find(operation.InfoHash) is { } torrent)
            {
                // Its files are deleted only while none of them reached the library: no import of this grab or of this torrent
                // linked, bound or has a file at its recorded destination, and no seed release exists for either (for a pack, none
                // of its episodes; AnyImportedAsync). Refused, never quietly downgraded to keeping the files.
                if (request.DeleteFiles && (removedSeeds.Count > 0 || await AnyImportedAsync(operation, cancellationToken)))
                    return Refuse(409, DeleteNotAllowed,
                        "Part of this download is already in your library, so its files cannot be deleted; remove it without deleting them.");
                // Only a torrent this plugin added, and never one whose data lies in a library folder. A removal that would
                // delete files is refused as delete_not_allowed (review P3 9).
                if (grab is null || !torrent.Labels.Contains(GrabService.OwnerLabel(grab.Id), StringComparer.Ordinal))
                    return Refuse(409, request.DeleteFiles ? DeleteNotAllowed : SeedReleaseReasons.NotOwned,
                        "JellyfinMod did not add this torrent; remove it in the client.");
                var mappings = await database.DownloadClientPathMappings.AsNoTracking()
                    .Where(mapping => mapping.DownloadClientId == client.Id).ToListAsync(cancellationToken);
                // Every path the removal deletes, resolved through every symbolic link: an alias in the download folder that
                // points into a library must not let the client delete library media (whole-review P1 9).
                var dataPaths = ImportPaths.ResolveTorrentData(torrent, mappings, client, files, deleting: request.DeleteFiles);
                var verified = dataPaths is null ? null : TorrentDataRemoval.Inspect(dataPaths, files);
                if (dataPaths is null || verified is null || dataPaths.Any(data => InsideLibrary(data.Path)) || verified.Any(file => InsideLibrary(file.Path)))
                    return Refuse(409, request.DeleteFiles ? DeleteNotAllowed : SeedReleaseReasons.SeedingInsideLibrary,
                        "The torrent's data is not in a mapped download folder outside every library; remove it in the client.");
                // A downloaded file with a second name somewhere (a hardlink the records do not know of) is never deleted.
                if (request.DeleteFiles && verified.Any(file => !files.TryInspect(file.Path, out var current) || current.HardlinkCount > 1))
                    return Refuse(409, DeleteNotAllowed,
                        "A downloaded file is also linked elsewhere, so its files cannot be deleted; remove it without deleting them.");
                // Nor one a Jellyfin item's file resolves to (a library folder that links into the download folder; Codex round 3,
                // P1 2).
                if (request.DeleteFiles && LibraryExposure.ItemReaches(library, files, verified))
                    return Refuse(409, DeleteNotAllowed,
                        "A library item uses this download's files through a link, so they cannot be deleted; remove it without deleting them.");
                // Without deleteFiles the client only forgets the torrent and nothing is deleted: the checked files are recorded
                // on the operation first, so a restart keeps them, and stay on disk for the administrator to remove (Codex delta
                // reviews 1 and 5; user decisions 2026-10-02). With it, the same record names what the client was asked to delete.
                operation.CleanupManifest = TorrentDataRemoval.Serialize(verified);
                await database.SaveChangesAsync(CancellationToken.None);
                try
                {
                    var connection = await configuration.ConnectAsync(client, cancellationToken);
                    await driver.RemoveAsync(connection, operation.InfoHash, deleteData: request.DeleteFiles, cancellationToken);
                    removedFromClient = true;
                    deletedFiles = request.DeleteFiles;
                }
                catch (Exception error) when (error is DownloadClientRejectedException or DownloadClientUnavailableException or
                    HttpRequestException)
                {
                    return Refuse(503, ImportReasons.ClientUnreachable, "The download client did not confirm the removal; check it in the client.");
                }
            }
        }

        var now = time.GetUtcNow().UtcDateTime;
        foreach (var child in removed)
        {
            child.State = ImportStates.Cancelled;
            child.Reason = ImportReasons.Cancelled;
            child.OpenGrabKey = null;
            child.CancelledBy = user.Id;
            child.CompletedAt = child.UpdatedAt = now;
        }

        foreach (var removedSeed in removedSeeds)
        {
            removedSeed.State = SeedReleaseStates.Cancelled;
            removedSeed.Reason = SeedReleaseReasons.Cancelled;
            removedSeed.CompletedAt = removedSeed.UpdatedAt = now;
        }

        if (grab is not null)
        {
            grab.ActiveTarget = null;
            grab.ActiveHash = null;
            grab.UpdatedAt = now;
        }

        if (operation.EntryId is { } entryId && await database.Entries.AnyAsync(entry => entry.Id == entryId, cancellationToken))
        {
            database.History.Add(new HistoryRecord
            {
                EntryId = entryId, EventType = "queue_removed", CreatedAt = now,
                Summary = ImportService.Bound("Removed from the queue" + (deletedFiles
                        ? " and from the download client, and its downloaded files were deleted: "
                        : removedFromClient ? " and from the download client; its files are kept on disk: "
                        : request.DeleteFiles ? "; the download client no longer had the torrent, so nothing was deleted: " : ": ") +
                    operation.ReleaseTitle),
                Data = JsonSerializer.Serialize(new
                {
                    operationId = operation.Id, operation.EpisodeId, removeFromClient = removedFromClient, deleteFiles = deletedFiles, request.Blocklist,
                    grabId = pack ? grab!.Id : (Guid?)null, removedImports = removed.Select(child => child.Id).ToArray()
                })
            });
            if (request.Blocklist)
            {
                database.ReleaseBlocklist.Add(new ReleaseBlocklistEntry
                {
                    InfoHash = operation.InfoHash, IndexerId = grab?.IndexerId, SourceGuid = grab?.SourceGuid,
                    RawTitle = operation.ReleaseTitle, EntryId = entryId, EpisodeId = operation.EpisodeId, Reason = "queue_removed",
                    CreatedAt = now, CreatedByUserId = user.Id
                });
                database.History.Add(new HistoryRecord
                {
                    EntryId = entryId, EventType = "blocklisted", CreatedAt = now,
                    Summary = ImportService.Bound("Blocklisted " + operation.ReleaseTitle),
                    Data = JsonSerializer.Serialize(new { operationId = operation.Id, operation.EpisodeId, operation.InfoHash })
                });
            }
        }

        await database.SaveChangesAsync(CancellationToken.None);
        return QueueReadModel.Operation(operation, true);
    }

    /// <summary>Lists open seed releases with their goals: where disk will be freed and why it is not yet.</summary>
    [HttpGet("Seeding"), Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<IReadOnlyList<SeedingDto>>> Seeding(CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        var settings = await AcquisitionConfiguration.GetSettingsAsync(database, cancellationToken);
        var seeds = await database.SeedReleaseOperations.AsNoTracking().Where(seed => SeedReleaseStates.Open.Contains(seed.State))
            .OrderBy(seed => seed.PreparedAt).ToListAsync(cancellationToken);
        // The same target visibility as the queue: an administrator limited to some libraries sees no seed, hash or path of
        // another library's download (whole-review chunk 3a, P2 5).
        var entryIds = seeds.Where(seed => seed.EntryId.HasValue).Select(seed => seed.EntryId!.Value).Distinct().ToArray();
        var episodeIds = seeds.Where(seed => seed.EpisodeId.HasValue).Select(seed => seed.EpisodeId!.Value).Distinct().ToArray();
        var entries = await database.Entries.AsNoTracking().Where(entry => entryIds.Contains(entry.Id))
            .ToDictionaryAsync(entry => entry.Id, cancellationToken);
        var episodes = await database.Episodes.AsNoTracking().Where(episode => episodeIds.Contains(episode.Id))
            .ToDictionaryAsync(episode => episode.Id, cancellationToken);
        var result = new List<SeedingDto>();
        foreach (var seed in seeds)
        {
            var entry = seed.EntryId is { } entryId ? entries.GetValueOrDefault(entryId) : null;
            var episode = seed.EpisodeId is { } episodeId ? episodes.GetValueOrDefault(episodeId) : null;
            if (!reader.CanSee(user, true, entry, episode)) continue;
            var torrent = snapshots.Latest(seed.DownloadClientId)?.Find(seed.InfoHash);
            var goal = torrent is null ? null : SeedReleaseService.Evaluate(torrent, seed.IndexerRatio, seed.IndexerSeconds, settings);
            result.Add(new SeedingDto(seed.Id, seed.ImportOperationId, seed.EntryId, seed.EpisodeId, seed.InfoHash, seed.State, seed.Reason,
                goal?.Ratio ?? seed.GoalRatio, goal?.RatioSource ?? seed.GoalRatioSource, goal?.Seconds ?? seed.GoalSeconds,
                goal?.SecondsSource ?? seed.GoalSecondsSource, torrent?.UploadRatio ?? seed.ObservedRatio,
                torrent?.SecondsSeeding ?? seed.ObservedSeedingSeconds, QueueReadModel.Utc(seed.GoalMetAt), goal?.WaitingFor ?? [],
                seed.SourceLogicalBytes, reader.LibraryLinkPresent(seed), seed.SeedingPath, seed.LibraryPath));
        }

        return result;
    }

    /// <summary>
    /// Whether any library shows the path, under its own name or another (a bind mount or another name of a folder above it), or
    /// whether that cannot be established (prod safety review 2, finding 4): either way the client never deletes it.
    /// </summary>
    private bool InsideLibrary(string path) => LibraryExposure.ShownByAnyLibrary(library, files, path);

    private async Task<bool> CanSeeAsync(User user, bool administrator, ImportOperation operation, CancellationToken cancellationToken)
    {
        var entry = operation.EntryId is { } entryId
            ? await database.Entries.AsNoTracking().SingleOrDefaultAsync(value => value.Id == entryId, cancellationToken)
            : null;
        var episode = operation.EpisodeId is { } episodeId
            ? await database.Episodes.AsNoTracking().SingleOrDefaultAsync(value => value.Id == episodeId, cancellationToken)
            : null;
        return reader.CanSee(user, administrator, entry, episode);
    }

    /// <summary>The pack grab an import belongs to, or null for a single-episode or movie import.</summary>
    private async Task<GrabOperation?> PackOfAsync(ImportOperation operation, CancellationToken cancellationToken)
    {
        var grab = await database.GrabOperations.SingleOrDefaultAsync(value => value.Id == operation.GrabId, cancellationToken);
        return grab is not null && ReleaseScopes.IsPack(grab.Scope) ? grab : null;
    }

    /// <summary>Whether the user may see the pack's title and every episode it claimed, as the queue lists it.</summary>
    private async Task<bool> CanSeePackAsync(User user, bool administrator, GrabOperation grab, CancellationToken cancellationToken)
    {
        var entry = grab.EntryId is { } entryId
            ? await database.Entries.AsNoTracking().SingleOrDefaultAsync(value => value.Id == entryId, cancellationToken)
            : null;
        if (!reader.CanSee(user, administrator, entry, null)) return false;
        var claimed = await database.GrabClaims.AsNoTracking().Where(claim => claim.GrabId == grab.Id)
            .Join(database.Episodes.AsNoTracking(), claim => claim.EpisodeId, value => value.Id, (_, value) => value)
            .ToListAsync(cancellationToken);
        return claimed.All(value => reader.CanSee(user, administrator, entry, value));
    }

    private async Task<bool> IsAdministratorAsync() => (await authorization.AuthorizeAsync(User, Policies.RequiresElevation)).Succeeded;

    /// <summary>Why a removal that would delete the downloaded files was refused, with nothing changed.</summary>
    private const string DeleteNotAllowed = "delete_not_allowed";

    /// <summary>
    /// Whether any file of this download may be in a library, the one test both the removal's delete and the queue's
    /// <c>canDeleteFiles</c> use: an import of its grab or of its torrent that linked, bound or reached a linking state, or
    /// whose recorded destination is there (the destination is recorded before the link is made, so a link that failed leaves
    /// it with nothing at that path; any file there, the download's or not, or a path that cannot be read, counts; user,
    /// 2026-10-29), or a seed release of either.
    /// </summary>
    private async Task<bool> AnyImportedAsync(ImportOperation operation, CancellationToken cancellationToken)
    {
        var related = await database.ImportOperations.AsNoTracking()
            .Where(value => value.GrabId == operation.GrabId || value.InfoHash == operation.InfoHash).ToListAsync(cancellationToken);
        return QueueReader.Imported(related, files) ||
            await database.SeedReleaseOperations.AnyAsync(value => value.GrabId == operation.GrabId || value.InfoHash == operation.InfoHash,
                cancellationToken);
    }

    private ObjectResult Refuse(int status, string code, string title) =>
        StatusCode(status, new ProblemDetails { Status = status, Type = code, Title = title });
}

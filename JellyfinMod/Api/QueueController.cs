using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using JellyfinMod.Api.Contracts;
using JellyfinMod.Data;
using JellyfinMod.Services;
using JellyfinMod.Services.Acquisition;
using JellyfinMod.Services.Import;
using MediaBrowser.Common.Api;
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
    DownloadRemoval removal,
    ImportMonitor monitor,
    ImportTickGate gate,
    ClientSnapshotCache snapshots,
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
        if (operation is null || !await reader.CanSeeAsync(user, administrator, operation, cancellationToken)) return NotFound();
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
            if (operation is null || !await reader.CanSeeAsync(user, true, operation, cancellationToken)) return NotFound();
            var now = time.GetUtcNow().UtcDateTime;
            var packGrab = await PackOfAsync(operation, cancellationToken);
            // A pack is acted on only by someone who may read every episode it claimed (Codex review of the pack plugin,
            // finding 10).
            if (packGrab is not null && !await reader.CanSeePackAsync(user, true, packGrab, cancellationToken)) return NotFound();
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
    /// what the torrent downloaded instead, only while the library uses no file of it: none was imported (user, 2026-10-26), or
    /// what was is gone from it (user, 2026-12-23). Otherwise the removal is refused with nothing changed (<see cref="DownloadRemoval"/>); with <c>blocklist</c>, Phase 4 scoring rejects the release afterwards.
    /// </summary>
    [HttpDelete("Queue/{id:guid}"), Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<ImportOperationDto>> Remove(Guid id, [FromBody] QueueRemoveRequest? request,
        CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        var result = await removal.RemoveAsync(user, id, request ?? new QueueRemoveRequest(), cancellationToken);
        if (result.Refusal is { } refusal) return Refuse(refusal.Status, refusal.Code, refusal.Title);
        return result.Operation is { } operation ? QueueReadModel.Operation(operation, true) : NotFound();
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

    /// <summary>The pack grab an import belongs to, or null for a single-episode or movie import.</summary>
    private async Task<GrabOperation?> PackOfAsync(ImportOperation operation, CancellationToken cancellationToken)
    {
        var grab = await database.GrabOperations.SingleOrDefaultAsync(value => value.Id == operation.GrabId, cancellationToken);
        return grab is not null && ReleaseScopes.IsPack(grab.Scope) ? grab : null;
    }

    private async Task<bool> IsAdministratorAsync() => (await authorization.AuthorizeAsync(User, Policies.RequiresElevation)).Succeeded;

    private ObjectResult Refuse(int status, string code, string title) =>
        StatusCode(status, new ProblemDetails { Status = status, Type = code, Title = title });
}

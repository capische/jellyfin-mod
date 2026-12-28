using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using JellyfinMod.Api.Contracts;
using JellyfinMod.Data;
using JellyfinMod.Services.Acquisition;
using MediaBrowser.Controller.Library;
using Microsoft.EntityFrameworkCore;

namespace JellyfinMod.Services.Import;

/// <summary>Why a removal was refused, with nothing changed.</summary>
public sealed record RemovalRefusal(int Status, string Code, string Title);

/// <summary>What a removal did: the row's import, or why it was refused; neither for one the user may not see.</summary>
/// <param name="Operation">The row's import.</param>
/// <param name="Refusal">Why it was refused.</param>
/// <param name="Deleted">The files the client confirmed it deleted, checked right before it was asked; null when it was not asked, or no
/// longer had the torrent.</param>
/// <param name="Left">Whether one of them is still there.</param>
public sealed record RemovalResult(ImportOperation? Operation, RemovalRefusal? Refusal, IReadOnlyList<VerifiedTorrentFile>? Deleted = null, bool Left = false);

/// <summary>What removing library files does to one torrent that seeds them (ds.t31).</summary>
/// <param name="ImportId">The import whose row the torrent is removed as.</param>
/// <param name="InfoHash">The torrent.</param>
/// <param name="Identities">The library files it seeds that are about to go, by physical identity.</param>
/// <param name="Verdict"><see cref="Ends"/>, <see cref="Used"/> or <see cref="Stays"/>.</param>
/// <param name="BeforeGoal">Whether its seeding goal is not met yet; null when the client did not answer.</param>
/// <param name="Reachable">Whether the client could be asked.</param>
/// <param name="Data">The torrent's checked files, which go with it.</param>
public sealed record SeedingTorrent(Guid ImportId, string InfoHash, IReadOnlySet<string> Identities, string Verdict, bool? BeforeGoal, bool Reachable,
    IReadOnlyList<VerifiedTorrentFile> Data)
{
    /// <summary>Nothing else uses it: it is deleted with its copy.</summary>
    public const string Ends = "ends";

    /// <summary>The library still uses, or waits for, another file of it: the whole torrent seeds on.</summary>
    public const string Used = "used";

    /// <summary>It is not JellyfinMod's to delete, or one of the checks refuses.</summary>
    public const string Stays = "stays";
}

/// <summary>
/// Removes a download from the queue and, when asked, from the client with its data: the one place that decides whether a client may
/// delete what it downloaded, for the Queue's Remove and for the Free Up Space page (user, 2026-12-23: seeding does not keep an
/// administrator from removing a file). Retention, upgrades, Replace and Remove this version never come here; they respect the seed goals.
/// </summary>
public sealed class DownloadRemoval(
    ModDbContext database,
    QueueReader reader,
    ImportService imports,
    ImportTickGate gate,
    ClientSnapshotReader clientReader,
    AcquisitionConfiguration configuration,
    DownloadClientDrivers drivers,
    UnixFileInspector files,
    ILibraryManager library,
    TimeProvider time)
{
    /// <summary>Why a removal that would delete the downloaded files was refused, with nothing changed.</summary>
    public const string DeleteNotAllowed = "delete_not_allowed";

    /// <summary>The client removed the torrent and left a file of it on the disk.</summary>
    public const string CopyLeft = "copy_left";

    /// <summary>A library file of the torrent was removed but still waits in the quarantine, so the torrent was not touched.</summary>
    public const string LibraryFileWaits = "library_file_waits";

    /// <summary>The client no longer had the torrent, so nothing was deleted there.</summary>
    public const string TorrentGone = "torrent_gone";

    // Another client may have been pointed at the same files, whatever its records say of where they were, so while it has the torrent too
    // the files are not deleted (Codex review 2026-12-23, fifth round, P1 1).
    private const string OnAnotherClient = "Another download client has this torrent too, so its files cannot be deleted; remove it without deleting them.";

    // The clients' torrents as read for a list of titles, which asks for one title after another (this service lives for one request).
    private readonly Dictionary<Guid, IReadOnlyList<ClientTorrentStatus>?> listed = [];

    // How long a client that confirmed a delete may still be deleting.
    private static readonly TimeSpan DeleteWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Removes a row, never touching a library file: from the queue, with <c>removeFromClient</c> from the client too, and with
    /// <c>deleteFiles</c> with what it downloaded.
    /// </summary>
    public Task<RemovalResult> RemoveAsync(User user, Guid id, QueueRemoveRequest request, CancellationToken cancellationToken) =>
        RemoveAsync(user, id, request, null, cancellationToken);

    // With `ending`, the torrent an administrator confirmed on the Free Up Space page: only that very download goes, and only while no
    // import waits for it.
    private async Task<RemovalResult> RemoveAsync(User user, Guid id, QueueRemoveRequest request, SeedingTorrent? ending, CancellationToken cancellationToken)
    {
        var (result, observed) = await RemoveUnderGateAsync(user, id, request, ending, cancellationToken);
        if (result.Deleted is not { } deleted) return result;
        // What is said to be deleted is what is gone, not what was asked for. Only the files are waited for here: the queue is saved and
        // free for everybody else, and the caller may have left (Codex review 2026-12-23, second round, P2 4 and 5).
        bool There() => deleted.Any(file => files.Probe(file.Path) != PathPresence.Absent);
        var started = time.GetTimestamp();
        while (There() && time.GetElapsedTime(started) < DeleteWait) await Task.Delay(TimeSpan.FromMilliseconds(100), CancellationToken.None);
        var left = There();
        if (observed is not null) await observed(left);
        return result with { Left = left };
    }

    // The checks, the client's removal and everything the queue records of it; and, when the client was asked to delete files, what writes
    // into the history whether they went.
    private async Task<(RemovalResult Result, Func<bool, Task>? Observed)> RemoveUnderGateAsync(User user, Guid id, QueueRemoveRequest request,
        SeedingTorrent? ending, CancellationToken cancellationToken)
    {
        await using var lease = await gate.AcquireAsync(cancellationToken);
        database.ChangeTracker.Clear();
        var operation = await database.ImportOperations.SingleOrDefaultAsync(value => value.Id == id, cancellationToken);
        if (operation is null) return (new(null, null), null);
        var grab = await database.GrabOperations.SingleOrDefaultAsync(value => value.Id == operation.GrabId, cancellationToken);
        var pack = grab is not null && ReleaseScopes.IsPack(grab.Scope);
        // A pack is removed whole, so only by someone who may read every episode it claimed (Codex review of the pack plugin,
        // finding 10); every import of it still in the queue, open or failed, and every seed release of it go with it
        // (finding 9).
        if (!await VisibleAsync(user, operation, grab, cancellationToken)) return (new(null, null), null);
        // An episode retried since the page's checks opened an import this would cancel (Codex review 2026-12-23, P1 3). The queue's own
        // Remove cancels it on purpose.
        if (ending is not null && await ImportOpenAsync(operation, cancellationToken))
            return Refuse(409, DeleteNotAllowed, "An import of this download started meanwhile, so it stays.");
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
        IReadOnlyList<VerifiedTorrentFile>? deleted = null;
        if (request.RemoveFromClient)
        {
            var client = await database.AcquisitionDownloadClients.AsNoTracking()
                .SingleOrDefaultAsync(value => value.Id == operation.DownloadClientId, cancellationToken);
            if (client is null || drivers.Get(client.Kind) is not { } driver)
                return Refuse(409, ImportReasons.ClientMissing, "The download client is no longer configured.");
            // The removed row's own torrent is always asked for: a failed row is not among the tracked hashes, and leaving it
            // out would read as the client no longer having it (Codex review 2026-10-26, P2 6).
            // One of a page's torrents is read live by itself, not with every other one again (P2 7).
            var snapshot = ending is null ? await imports.SnapshotAsync(client.Id, TimeSpan.Zero, cancellationToken, operation.InfoHash)
                : await clientReader.ReadAsync(client, client.Id, [operation.InfoHash], cancellationToken);
            if (!snapshot.Reachable)
                return Refuse(503, ImportReasons.ClientUnreachable, "The download client cannot be reached; nothing was changed.");
            // A torrent the client no longer has is not deleted, so the row goes with nothing refused (Codex review 2026-10-26,
            // P2 7); every check below applies only to a torrent the client still holds.
            if (snapshot.Find(operation.InfoHash) is { } torrent)
            {
                // Its files are deleted only while the library uses none of them: nothing of this grab or of this torrent was imported, or
                // what was is gone from the library (LibraryUses; for a pack, every one of its episodes). Refused, never quietly
                // downgraded to keeping the files.
                if (request.DeleteFiles && await LibraryUsesAsync(operation, null, cancellationToken))
                    return Refuse(409, DeleteNotAllowed,
                        "Part of this download is already in your library, so its files cannot be deleted; remove it without deleting them.");
                // The seeds of another client are refused in CheckAsync; an import it still has open will want the files as well.
                if (request.DeleteFiles && await database.ImportOperations.AnyAsync(value => value.InfoHash == operation.InfoHash &&
                        value.DownloadClientId != client.Id && ImportStates.Open.Contains(value.State), cancellationToken))
                    return Refuse(409, DeleteNotAllowed, OnAnotherClient);
                var seeds = await OpenSeedsAsync(operation, cancellationToken);
                var (verified, refused) = await CheckAsync(torrent, grab, client, seeds, request.DeleteFiles, [], true, cancellationToken);
                if (refused is not null) return (new(null, refused), null);
                // The page's torrent deletes the very files it was confirmed with, one replaced or moved since stays (P1 1), and never before a
                // goal that was shown as met (second round, P2 2). One that was met meanwhile was confirmed for less.
                if (ending is not null && RemovalConfirmation.TorrentOf(ending with
                    {
                        Data = verified,
                        BeforeGoal = ending.BeforeGoal is true ||
                            BeforeGoal(torrent, seeds, await AcquisitionConfiguration.GetSettingsAsync(database, cancellationToken))
                    }) != RemovalConfirmation.TorrentOf(ending))
                    return Refuse(409, RetentionExecutionReasons.ConfirmationChanged, "The downloaded files are not the ones that were confirmed.");
                // Without deleteFiles the client only forgets the torrent and nothing is deleted: the checked files are recorded
                // on the operation first, so a restart keeps them, and stay on disk for the administrator to remove (Codex delta
                // reviews 1 and 5; user decisions 2026-10-02). With it, the same record names what the client was asked to delete.
                operation.CleanupManifest = TorrentDataRemoval.Serialize(verified);
                await database.SaveChangesAsync(CancellationToken.None);
                try
                {
                    // From here on nothing is given up because the caller left: what the client did is recorded.
                    var connection = await configuration.ConnectAsync(client, CancellationToken.None);
                    await driver.RemoveAsync(connection, operation.InfoHash, deleteData: request.DeleteFiles, CancellationToken.None);
                    removedFromClient = true;
                    if (request.DeleteFiles) deleted = verified;
                }
                catch (Exception error) when (error is DownloadClientRejectedException or DownloadClientUnavailableException or
                    HttpRequestException or TaskCanceledException)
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

        Func<bool, Task>? observed = null;
        if (operation.EntryId is { } entryId && await database.Entries.AnyAsync(entry => entry.Id == entryId, CancellationToken.None))
        {
            string Summary(string how) => ImportService.Bound("Removed from the queue" + how + operation.ReleaseTitle);
            string Data(bool deletedFiles) => JsonSerializer.Serialize(new
            {
                operationId = operation.Id, operation.EpisodeId, removeFromClient = removedFromClient, deleteFiles = deletedFiles, request.Blocklist,
                grabId = pack ? grab!.Id : (Guid?)null, removedImports = removed.Select(child => child.Id).ToArray()
            });
            var record = new HistoryRecord
            {
                EntryId = entryId, EventType = "queue_removed", CreatedAt = now, Data = Data(false),
                // Nothing is claimed of files nobody has seen go yet, also when the server stops before that.
                Summary = Summary(deleted is not null ? " and from the download client, which was asked to delete its downloaded files: "
                    : removedFromClient ? " and from the download client; its files are kept on disk: "
                    : request.DeleteFiles ? "; the download client no longer had the torrent, so nothing was deleted: " : ": ")
            };
            database.History.Add(record);
            if (deleted is not null)
                observed = left => database.History.Where(history => history.Id == record.Id).ExecuteUpdateAsync(set => set
                    .SetProperty(history => history.Data, Data(!left)).SetProperty(history => history.Summary, Summary(left
                        ? " and from the download client, which left downloaded files on the disk: "
                        : " and from the download client, and its downloaded files were deleted: ")), CancellationToken.None);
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
        return (new(operation, null, deleted), observed);

        static (RemovalResult, Func<bool, Task>?) Refuse(int status, string code, string title) => (new(null, new(status, code, title)), null);
    }

    /// <summary>
    /// The releases still open of the torrent an import belongs to, those whose library file has gone included, and those of the same torrent
    /// on another client, which <see cref="CheckAsync"/> refuses.
    /// </summary>
    private Task<List<SeedReleaseOperation>> OpenSeedsAsync(ImportOperation operation, CancellationToken cancellationToken) =>
        database.SeedReleaseOperations.AsNoTracking().Where(seed => (seed.GrabId == operation.GrabId || seed.InfoHash == operation.InfoHash) &&
            SeedReleaseStates.Open.Contains(seed.State)).ToListAsync(cancellationToken);

    private static bool BeforeGoal(ClientTorrentStatus torrent, IEnumerable<SeedReleaseOperation> seeds, AcquisitionSettings settings) =>
        seeds.Any(seed => !SeedReleaseService.Evaluate(torrent, seed.IndexerRatio, seed.IndexerSeconds, settings).Met);

    private Task<bool> ImportOpenAsync(ImportOperation operation, CancellationToken cancellationToken) =>
        database.ImportOperations.AnyAsync(value => (value.GrabId == operation.GrabId || value.InfoHash == operation.InfoHash) &&
            ImportStates.Open.Contains(value.State), cancellationToken);

    /// <summary>
    /// What removing these library files would do to the torrents that seed them. The torrent is judged as if the files had gone already:
    /// each may keep one more name of a downloaded file, and nothing else may. Reads the client no older than
    /// <paramref name="freshness"/>. <paramref name="items"/> also asks whether a Jellyfin item reaches the data through a link, which reads
    /// the whole library, so a list leaves it to the press.
    /// </summary>
    public async Task<IReadOnlyList<SeedingTorrent>> JudgeAsync(User user, IReadOnlyCollection<UnixFileSnapshot> leaving, TimeSpan freshness,
        bool items, CancellationToken cancellationToken)
    {
        var identities = leaving.Select(file => file.PhysicalIdentity).Distinct().ToArray();
        var seeds = await database.SeedReleaseOperations.AsNoTracking()
            .Where(seed => SeedReleaseStates.Open.Contains(seed.State) && identities.Contains(seed.SeedingPhysicalIdentity))
            .OrderBy(seed => seed.PreparedAt).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (seeds.Count == 0) return [];
        var settings = await AcquisitionConfiguration.GetSettingsAsync(database, cancellationToken).ConfigureAwait(false);
        var result = new List<SeedingTorrent>();
        var snapshots = new Dictionary<Guid, ClientSnapshot>();
        // Every torrent of each client: one whose files another uses too is known to stay, before anything goes and before it is offered. Read once
        // for a whole list of titles, and anew for each press.
        var lists = freshness > TimeSpan.Zero ? listed : new Dictionary<Guid, IReadOnlyList<ClientTorrentStatus>?>();
        foreach (var torrentSeeds in seeds.GroupBy(seed => (seed.DownloadClientId, seed.InfoHash)))
        {
            var seed = torrentSeeds.First();
            var going = torrentSeeds.Select(value => value.SeedingPhysicalIdentity).ToHashSet(StringComparer.Ordinal);
            SeedingTorrent Verdict(string verdict, bool? beforeGoal = false, bool reachable = true, IReadOnlyList<VerifiedTorrentFile>? data = null) =>
                new(seed.ImportOperationId, seed.InfoHash, going, verdict, beforeGoal, reachable, data ?? []);

            var operation = await database.ImportOperations.AsNoTracking().SingleAsync(value => value.Id == seed.ImportOperationId, cancellationToken)
                .ConfigureAwait(false);
            var grab = await database.GrabOperations.AsNoTracking().SingleOrDefaultAsync(value => value.Id == seed.GrabId, cancellationToken)
                .ConfigureAwait(false);
            var client = await database.AcquisitionDownloadClients.AsNoTracking()
                .SingleOrDefaultAsync(value => value.Id == seed.DownloadClientId, cancellationToken).ConfigureAwait(false);
            if (client is null || !await VisibleAsync(user, operation, grab, cancellationToken).ConfigureAwait(false))
            {
                result.Add(Verdict(SeedingTorrent.Stays));
                continue;
            }

            // An episode still to come from the same pack is one the library waits for.
            if (await LibraryUsesAsync(operation, going, cancellationToken).ConfigureAwait(false) ||
                await ImportOpenAsync(operation, cancellationToken).ConfigureAwait(false))
            {
                result.Add(Verdict(SeedingTorrent.Used));
                continue;
            }

            // One read of a client for all of them: it holds every torrent an open release seeds.
            if (!snapshots.TryGetValue(client.Id, out var snapshot))
                snapshots[client.Id] = snapshot = await imports.SnapshotAsync(client.Id, freshness, cancellationToken, seed.InfoHash).ConfigureAwait(false);
            if (!snapshot.Reachable)
            {
                result.Add(Verdict(SeedingTorrent.Ends, null, false));
                continue;
            }

            if (snapshot.Find(seed.InfoHash) is not { } torrent) continue;
            var held = await OpenSeedsAsync(operation, cancellationToken).ConfigureAwait(false);
            var (data, refusal) = await CheckAsync(torrent, grab, client, held, true, leaving, false, cancellationToken).ConfigureAwait(false);
            if (refusal is null)
            {
                if (!lists.TryGetValue(client.Id, out var all)) lists[client.Id] = all = await clientReader.ListAsync(client, cancellationToken).ConfigureAwait(false);
                var mappings = await database.DownloadClientPathMappings.AsNoTracking().Where(mapping => mapping.DownloadClientId == client.Id)
                    .ToListAsync(cancellationToken).ConfigureAwait(false);
                if (SharedWithAnother(torrent, client, mappings, data, all))
                {
                    result.Add(Verdict(SeedingTorrent.Stays));
                    continue;
                }
            }

            result.Add(refusal is not null ? Verdict(SeedingTorrent.Stays) : Verdict(SeedingTorrent.Ends, BeforeGoal(torrent, held, settings), data: data));
        }

        // One walk of the library for all of them; which one it reaches is asked only when it reaches any.
        var gone = leaving.Select(file => file.CanonicalPath).ToHashSet(StringComparer.Ordinal);
        if (items && LibraryExposure.ItemReaches(library, files, result.SelectMany(torrent => torrent.Data).ToArray(), gone))
            return result.Select(torrent => LibraryExposure.ItemReaches(library, files, torrent.Data, gone)
                ? torrent with { Verdict = SeedingTorrent.Stays, Data = [] } : torrent).ToArray();
        return result;
    }

    /// <summary>
    /// Deletes a torrent whose library files have just gone, with its data, through the queue's own removal and every check of it, while it
    /// is still what was confirmed. What it freed is counted only once the client confirmed and the files are really not there.
    /// </summary>
    /// <returns>The bytes freed, and why a copy is still there or null.</returns>
    public async Task<(long Released, string? Reason)> EndAsync(User user, SeedingTorrent torrent)
    {
        var result = await RemoveAsync(user, torrent.ImportId, new QueueRemoveRequest { RemoveFromClient = true, DeleteFiles = true }, torrent,
            CancellationToken.None).ConfigureAwait(false);
        if (result.Refusal is { } refusal) return (0, refusal.Code);
        if (result.Operation is null) return (0, DeleteNotAllowed);
        if (result.Deleted is not { } deleted) return (0, TorrentGone);
        return (deleted.Where(file => files.Probe(file.Path) == PathPresence.Absent).DistinctBy(file => file.PhysicalIdentity).Sum(file => file.Size ?? 0),
            result.Left ? CopyLeft : null);
    }

    /// <summary>
    /// Whether the library uses a file of this download: a seed release's library file that is still the file it seeds, or an import
    /// without one that linked, bound or has something at its destination (<see cref="QueueReader.Imported"/>). What cannot be read counts.
    /// A file in <paramref name="leaving"/>, by identity, is about to go and does not.
    /// </summary>
    public static bool LibraryUses(IEnumerable<ImportOperation> related, IReadOnlyCollection<SeedReleaseOperation> seeds, UnixFileInspector files,
        IReadOnlySet<string>? leaving = null)
    {
        bool Uses(SeedReleaseOperation seed) => files.Probe(seed.LibraryPath) switch
        {
            PathPresence.Absent => false,
            PathPresence.Unknown => true,
            _ => !files.TryInspect(seed.LibraryPath, out var file) ||
                file.PhysicalIdentity == seed.SeedingPhysicalIdentity && leaving?.Contains(file.PhysicalIdentity) != true
        };

        var seeded = seeds.Select(seed => seed.ImportOperationId).ToHashSet();
        return seeds.Any(Uses) || QueueReader.Imported(related.Where(import => !seeded.Contains(import.Id)), files);
    }

    private async Task<bool> LibraryUsesAsync(ImportOperation operation, IReadOnlySet<string>? leaving, CancellationToken cancellationToken)
    {
        var related = await database.ImportOperations.AsNoTracking()
            .Where(value => value.GrabId == operation.GrabId || value.InfoHash == operation.InfoHash).ToListAsync(cancellationToken).ConfigureAwait(false);
        var seeds = await database.SeedReleaseOperations.AsNoTracking()
            .Where(value => value.GrabId == operation.GrabId || value.InfoHash == operation.InfoHash).ToListAsync(cancellationToken).ConfigureAwait(false);
        return LibraryUses(related, seeds, files, leaving);
    }

    private async Task<bool> VisibleAsync(User user, ImportOperation operation, GrabOperation? grab, CancellationToken cancellationToken) =>
        await reader.CanSeeAsync(user, true, operation, cancellationToken).ConfigureAwait(false) &&
        (grab is null || !ReleaseScopes.IsPack(grab.Scope) || await reader.CanSeePackAsync(user, true, grab, cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// Whether the client may remove this torrent, and with <paramref name="deleting"/> what it downloaded: the files it would delete, each
    /// checked where the client keeps it now, or why it may not. Library files in <paramref name="leaving"/> may still hold one more name of
    /// a downloaded file each. Every file one of its open releases (<paramref name="seeds"/>) names must still be among them, so also that of
    /// an episode whose library file went before, and hold as many bytes as were imported: another file in its place, or written over it, is not
    /// the download that was imported (P1 1; third round, P1 1). A release that recorded no size cannot be told, so it refuses too.
    /// </summary>
    private async Task<(IReadOnlyList<VerifiedTorrentFile> Data, RemovalRefusal? Refusal)> CheckAsync(ClientTorrentStatus torrent, GrabOperation? grab,
        AcquisitionDownloadClient client, IReadOnlyList<SeedReleaseOperation> seeds, bool deleting, IReadOnlyCollection<UnixFileSnapshot> leaving, bool items, CancellationToken cancellationToken)
    {
        static (IReadOnlyList<VerifiedTorrentFile>, RemovalRefusal?) Refused(int status, string code, string title) => ([], new(status, code, title));
        // Only a torrent this plugin added, and never one whose data lies in a library folder. A removal that would
        // delete files is refused as delete_not_allowed (review P3 9).
        if (grab is null || !torrent.Labels.Contains(GrabService.OwnerLabel(grab.Id), StringComparer.Ordinal))
            return Refused(409, deleting ? DeleteNotAllowed : SeedReleaseReasons.NotOwned,
                "JellyfinMod did not add this torrent; remove it in the client.");
        if (deleting && seeds.Any(seed => seed.DownloadClientId != client.Id)) return Refused(409, DeleteNotAllowed, OnAnotherClient);
        var mappings = await database.DownloadClientPathMappings.AsNoTracking()
            .Where(mapping => mapping.DownloadClientId == client.Id).ToListAsync(cancellationToken);
        // Every path the removal deletes, resolved through every symbolic link: an alias in the download folder that
        // points into a library must not let the client delete library media (whole-review P1 9).
        var dataPaths = ImportPaths.ResolveTorrentData(torrent, mappings, client, files, deleting: deleting);
        var verified = dataPaths is null ? null : TorrentDataRemoval.Inspect(dataPaths, files);
        if (dataPaths is null || verified is null || dataPaths.Any(data => InsideLibrary(data.Path)) || verified.Any(file => InsideLibrary(file.Path)))
            return Refused(409, deleting ? DeleteNotAllowed : SeedReleaseReasons.SeedingInsideLibrary,
                "The torrent's data is not in a mapped download folder outside every library, or a file of it is in two places; remove it in the client.");
        var held = verified.Select(file => (file.PhysicalIdentity, file.Size)).ToHashSet();
        if (deleting && !seeds.All(seed => seed.SourceLogicalBytes > 0 && held.Contains((seed.SeedingPhysicalIdentity, seed.SourceLogicalBytes))))
            return Refused(409, DeleteNotAllowed,
                "A file this download seeds is gone or is another one now, so its files cannot be deleted; remove it without deleting them.");
        // A downloaded file with a second name somewhere (a hardlink the records do not know of) is never deleted.
        if (deleting && verified.Any(file => !files.TryInspect(file.Path, out var current) ||
                current.HardlinkCount > 1 + leaving.Count(going => going.PhysicalIdentity == file.PhysicalIdentity)))
            return Refused(409, DeleteNotAllowed,
                "A downloaded file is also linked elsewhere, so its files cannot be deleted; remove it without deleting them.");
        // Nor one a Jellyfin item's file resolves to (a library folder that links into the download folder; Codex round 3,
        // P1 2).
        if (deleting && items && LibraryExposure.ItemReaches(library, files, verified,
                leaving.Select(file => file.CanonicalPath).ToHashSet(StringComparer.Ordinal)))
            return Refused(409, DeleteNotAllowed,
                "A library item uses this download's files through a link, so they cannot be deleted; remove it without deleting them.");
        // Nor one that another torrent of the client keeps its data in too, which nothing on the disk tells: it is one file under one name
        // (Astra review of ip.48, P1 6). Read as `items`, at the press.
        if (deleting && items && SharedWithAnother(torrent, client, mappings, verified, await clientReader.ListAsync(client, cancellationToken)))
            return Refused(409, DeleteNotAllowed,
                "Another torrent in the download client uses these files, or its torrents could not be read, so they cannot be deleted; remove it without deleting them.");
        return (verified, null);
    }

    // Whether another of the client's torrents (`all`, null when they cannot be read) may keep its data in one of these files, under any name:
    // what cannot be told counts, but a place where nothing lies does not.
    private bool SharedWithAnother(ClientTorrentStatus torrent, AcquisitionDownloadClient client, IReadOnlyCollection<DownloadClientPathMapping> mappings,
        IReadOnlyList<VerifiedTorrentFile> data, IReadOnlyList<ClientTorrentStatus>? all)
    {
        if (all is null) return true;
        string? Local(string location) => ImportPaths.Normalize(location) is { } place ? ImportPaths.Map(place, mappings, client) : null;
        // The files as they are, and as the client names them where one lies: two torrents of one name can expect different sizes of it.
        var paths = data.Select(file => file.Path).Concat(torrent.Files.SelectMany(torrent.DataLocations).Select(Local).OfType<string>()
            .Where(path => files.Probe(path) != PathPresence.Absent)).ToHashSet(StringComparer.Ordinal);
        var identities = data.Select(file => file.PhysicalIdentity).ToHashSet(StringComparer.Ordinal);
        var lengths = torrent.Files.Select(file => file.Length).ToHashSet();
        var largest = torrent.Files.Select(file => file.Length).DefaultIfEmpty().Max();
        foreach (var other in all.Where(other => !string.Equals(other.InfoHash, torrent.InfoHash, StringComparison.OrdinalIgnoreCase)))
            foreach (var file in other.Files)
                foreach (var location in other.DataLocations(file))
                {
                    var local = Local(location);
                    if (local is not null && paths.Contains(local)) return true;
                    // Only a file of the same size can be one of these under another name, so nothing else is looked at.
                    if (!lengths.Contains(file.Length)) continue;
                    // At a place this server cannot see, one as large as the torrent's own main file may be that file; the small ones that many
                    // torrents share say nothing.
                    if (local is null)
                    {
                        if (file.Length == largest) return true;
                        continue;
                    }

                    if (files.Probe(local) == PathPresence.Absent && new FileInfo(local).LinkTarget is null) continue;
                    if (!files.TryResolveForDeletion(local, out var resolved) || paths.Contains(resolved) ||
                        !files.TryInspect(resolved, out var found) || identities.Contains(found.PhysicalIdentity))
                        return true;
                }

        return false;
    }

    /// <summary>
    /// Whether any library shows the path, under its own name or another (a bind mount or another name of a folder above it), or
    /// whether that cannot be established (prod safety review 2, finding 4): either way the client never deletes it.
    /// </summary>
    private bool InsideLibrary(string path) => LibraryExposure.ShownByAnyLibrary(library, files, path);
}

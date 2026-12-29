using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using JellyfinMod.Api.Contracts;
using JellyfinMod.Data;
using JellyfinMod.Services.Acquisition;
using MediaBrowser.Controller.Library;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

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
/// <param name="Whole">Whether the files about to go are all it holds: every one the client wants or has whole.</param>
public sealed record SeedingTorrent(Guid ImportId, string InfoHash, IReadOnlySet<string> Identities, string Verdict, bool? BeforeGoal, bool Reachable,
    IReadOnlyList<VerifiedTorrentFile> Data, bool Whole = false)
{
    /// <summary>Nothing else uses it: it is deleted with its copy.</summary>
    public const string Ends = "ends";

    /// <summary>The library still uses, or waits for, another file of it: the whole torrent seeds on.</summary>
    public const string Used = "used";

    /// <summary>It is not JellyfinMod's to delete, or one of the checks refuses.</summary>
    public const string Stays = "stays";

    /// <summary>Of a watched episode: its copy is emptied and left out of the torrent, which seeds its other files on (<see cref="SeedingTrim"/>).</summary>
    public const string Trims = "trims";
}

/// <summary>
/// One downloaded file whose library file goes while the library keeps others of its torrent (user, 2026-12-28): the client leaves it out, so it is
/// not downloaded again, and its space is given back except for what it shares with its neighbours in the torrent's pieces.
/// </summary>
/// <param name="SeedId">Its seed release.</param>
/// <param name="ClientId">The client.</param>
/// <param name="InfoHash">The torrent.</param>
/// <param name="Index">The file's place in the torrent.</param>
/// <param name="File">The file as checked.</param>
/// <param name="Head">The bytes at its start that lie in a piece of the file before it.</param>
/// <param name="Tail">The bytes at its end that lie in a piece of the file after it.</param>
/// <param name="Root">The client's folder, whose quarantine it goes through.</param>
public sealed record SeedingTrim(Guid SeedId, Guid ClientId, string InfoHash, int Index, VerifiedTorrentFile File, long Head, long Tail, string Root);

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
    ILogger<DownloadRemoval> logger, TimeProvider time)
{
    /// <summary>Why a removal that would delete the downloaded files was refused, with nothing changed.</summary>
    public const string DeleteNotAllowed = "delete_not_allowed";

    /// <summary>The client removed the torrent and left a file of it on the disk.</summary>
    public const string CopyLeft = "copy_left";

    /// <summary>A library file of the torrent was removed but still waits in the quarantine, so the torrent was not touched.</summary>
    public const string LibraryFileWaits = "library_file_waits";

    /// <summary>The client no longer had the torrent, so nothing was deleted there.</summary>
    public const string TorrentGone = "torrent_gone";

    /// <summary>The library file went and its copy in the download folder could not be emptied.</summary>
    public const string CopyNotEmptied = "copy_not_emptied";

    /// <summary>The copy was emptied and the client could not be asked to check the torrent; it is asked again until it answers.</summary>
    public const string RecheckFailed = "recheck_failed";

    // Another client may have been pointed at the same files, whatever its records say of where they were, so while it has the torrent too
    // the files are not deleted (Codex review 2026-12-23, fifth round, P1 1).
    private const string OnAnotherClient = "Another download client has this torrent too, so its files cannot be deleted; remove it without deleting them.";

    // Whose files are whose at each client, as read for a list of titles, which asks for one title after another (this service lives for one request).
    private readonly Dictionary<Guid, Owners?> listed = [];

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
        if (!request.DeleteFiles && removedSeeds.Any(value => value.State == SeedReleaseStates.Removing) ||
            removedSeeds.Any(value => value.Reason == SeedReleaseReasons.Emptying))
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
                var mappings = await database.DownloadClientPathMappings.AsNoTracking().Where(mapping => mapping.DownloadClientId == client.Id)
                    .ToListAsync(cancellationToken).ConfigureAwait(false);
                if (SharedWithAnother(torrent.InfoHash, torrent.Files, data, Named(torrent, mappings, client), await OwnersAsync(client, mappings, freshness, cancellationToken).ConfigureAwait(false)))
                {
                    result.Add(Verdict(SeedingTorrent.Stays));
                    continue;
                }
            }

            // Every file of it that is on the disk is one of these: anything else, an episode that was never imported or is half downloaded for one, would go
            // with it. The removal compares the same files again (RemovalConfirmation.TorrentOf).
            var whole = data.Count > 0 && data.All(file => going.Contains(file.PhysicalIdentity));
            result.Add(refusal is not null ? Verdict(SeedingTorrent.Stays)
                : Verdict(SeedingTorrent.Ends, BeforeGoal(torrent, held, settings), data: data) with { Whole = whole });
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
        // What each takes: a copy that was emptied before gave most of its space back then.
        var taken = torrent.Data.DistinctBy(file => file.Path).ToDictionary(file => file.Path, file => files.AllocatedBytes(file.Path));
        var result = await RemoveAsync(user, torrent.ImportId, new QueueRemoveRequest { RemoveFromClient = true, DeleteFiles = true }, torrent,
            CancellationToken.None).ConfigureAwait(false);
        if (result.Refusal is { } refusal) return (0, refusal.Code);
        if (result.Operation is null) return (0, DeleteNotAllowed);
        if (result.Deleted is not { } deleted) return (0, TorrentGone);
        return (deleted.Where(file => files.Probe(file.Path) == PathPresence.Absent).DistinctBy(file => file.PhysicalIdentity)
                .Sum(file => Math.Min(file.Size ?? 0, taken.GetValueOrDefault(file.Path) ?? file.Size ?? 0)),
            result.Left ? CopyLeft : null);
    }

    /// <summary>
    /// Which of these library files' copies in the download folder can be emptied while their torrents seed on, each checked by itself as a deleted
    /// download is as a whole: a finished torrent of this plugin with no import open, one place for the file, outside every library, the very file that was
    /// imported, still at its own place in the torrent, with no name but the library's, and no other torrent on it. With <paramref name="gone"/> the library files have been deleted, so not even
    /// theirs. <paramref name="items"/> as for <see cref="JudgeAsync"/>.
    /// </summary>
    public async Task<IReadOnlyList<SeedingTrim>> TrimsAsync(User user, IReadOnlyCollection<UnixFileSnapshot> leaving, TimeSpan freshness, bool items, bool gone,
        CancellationToken cancellationToken)
    {
        var identities = leaving.Select(file => file.PhysicalIdentity).Distinct().ToArray();
        var seeds = await database.SeedReleaseOperations.AsNoTracking()
            .Where(seed => SeedReleaseStates.Open.Contains(seed.State) && identities.Contains(seed.SeedingPhysicalIdentity)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<SeedingTrim>();
        foreach (var group in seeds.GroupBy(seed => (seed.DownloadClientId, seed.InfoHash)))
        {
            var operation = await database.ImportOperations.AsNoTracking().SingleAsync(value => value.Id == group.First().ImportOperationId, cancellationToken).ConfigureAwait(false);
            var grab = await database.GrabOperations.AsNoTracking().SingleOrDefaultAsync(value => value.Id == operation.GrabId, cancellationToken).ConfigureAwait(false);
            var client = await database.AcquisitionDownloadClients.AsNoTracking().SingleOrDefaultAsync(value => value.Id == group.Key.DownloadClientId, cancellationToken)
                .ConfigureAwait(false);
            if (client is null || grab is null || !await VisibleAsync(user, operation, grab, cancellationToken).ConfigureAwait(false) ||
                await ImportOpenAsync(operation, cancellationToken).ConfigureAwait(false) ||
                (await OpenSeedsAsync(operation, cancellationToken).ConfigureAwait(false)).Any(seed => seed.DownloadClientId != client.Id || seed.State == SeedReleaseStates.Removing))
                continue;
            var snapshot = freshness > TimeSpan.Zero ? await imports.SnapshotAsync(client.Id, freshness, cancellationToken, operation.InfoHash).ConfigureAwait(false)
                : await clientReader.ReadAsync(client, client.Id, [operation.InfoHash], cancellationToken).ConfigureAwait(false);
            if (!snapshot.Reachable || snapshot.Find(operation.InfoHash) is not { Complete: true, PieceSize: { } piece } torrent ||
                !torrent.Labels.Contains(GrabService.OwnerLabel(grab.Id), StringComparer.Ordinal))
                continue;
            var mappings = await database.DownloadClientPathMappings.AsNoTracking().Where(mapping => mapping.DownloadClientId == client.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (client.LocalDirectory is null || !files.TryGetDirectoryDevice(client.LocalDirectory, out var root, out _)) continue;
            var places = new List<(int Index, long Offset, VerifiedTorrentFile File)>();
            var (offset, known) = (0L, true);
            for (var index = 0; index < torrent.Files.Count; offset += torrent.Files[index++].Length)
            {
                var paths = ImportPaths.ResolveTorrentData(torrent with { Files = [torrent.Files[index]] }, mappings, client, files, deleting: true);
                if (paths is null || TorrentDataRemoval.Inspect(paths, files) is not { } found) known = false;
                else places.AddRange(found.Select(file => (index, offset, file)));
            }

            // A file of it that cannot be looked at may be one of these under another name.
            if (!known) continue;
            var owners = await OwnersAsync(client, mappings, freshness, cancellationToken).ConfigureAwait(false);
            var importIds = group.Select(seed => seed.ImportOperationId).ToArray();
            var sources = await database.ImportOperations.AsNoTracking().Where(value => importIds.Contains(value.Id)).ToDictionaryAsync(value => value.Id, value => value.SourceClientPath, cancellationToken)
                .ConfigureAwait(false);
            foreach (var seed in group)
            {
                var names = leaving.Where(file => file.PhysicalIdentity == seed.SeedingPhysicalIdentity).Select(file => file.CanonicalPath).ToHashSet(StringComparer.Ordinal);
                if (places.Where(place => place.File.PhysicalIdentity == seed.SeedingPhysicalIdentity).ToArray() is not [var place] ||
                    seed.SourceLogicalBytes <= 0 || place.File.Size != seed.SourceLogicalBytes || torrent.Files[place.Index].Length != seed.SourceLogicalBytes ||
                    // The entry it was imported from, not one its file was moved to since, nor a link to where it lies now (Astra reviews of ip.53).
                    sources[seed.ImportOperationId] is not { } source || source != ImportPaths.ClientPath(torrent, torrent.Files[place.Index]) ||
                    // The recorded path led through no link, so one that a folder of it has become since leads elsewhere.
                    place.File.Path != seed.SeedingPath ||
                    ImportPaths.Map(source, mappings, client) is not { } named || !files.TryInspect(named, out var entry) || entry.CanonicalPath != place.File.Path ||
                    !place.File.Path.StartsWith(root.TrimEnd('/') + "/", StringComparison.Ordinal) || InsideLibrary(place.File.Path) ||
                    group.Count(other => other.SeedingPhysicalIdentity == seed.SeedingPhysicalIdentity) != 1 ||
                    !files.TryInspect(place.File.Path, out var current) || current.HardlinkCount > 1 + (gone ? 0 : names.Count) ||
                    gone && files.Probe(seed.LibraryPath) != PathPresence.Absent ||
                    items && LibraryExposure.ItemReaches(library, files, [place.File], names) ||
                    SharedWithAnother(torrent.InfoHash, [torrent.Files[place.Index]], [place.File], [source], owners))
                    continue;
                var trim = new SeedingTrim(seed.Id, client.Id, seed.InfoHash, place.Index, place.File, (piece - place.Offset % piece) % piece,
                    (place.Offset + seed.SourceLogicalBytes) % piece, root);
                // One that lies within its neighbours' pieces has nothing of its own to give back.
                if (trim.Head + trim.Tail < seed.SourceLogicalBytes) result.Add(trim);
            }
        }

        return result;
    }

    /// <summary>
    /// Empties the confirmed copies of library files that have just been deleted, one torrent after another: each checked again, left out of its torrent and
    /// then emptied; at the end the client checks the torrent, so that it offers nobody what is gone. The release of an emptied file ends while the
    /// torrent has others; the last ones stay in the Queue, which removes the torrent.
    /// </summary>
    /// <returns>The bytes the disk got back, and why something was not done or null.</returns>
    public async Task<(long Released, string? Reason)> TrimAsync(User user, IReadOnlyCollection<UnixFileSnapshot> left, IReadOnlyCollection<SeedingTrim> confirmed)
    {
        // The library files are gone for good, so this is finished whether the caller waits or not.
        await using var lease = await gate.AcquireAsync(CancellationToken.None).ConfigureAwait(false);
        database.ChangeTracker.Clear();
        var now = await TrimsAsync(user, left, TimeSpan.Zero, true, true, CancellationToken.None).ConfigureAwait(false);
        // One replaced, written or moved since it was shown stays.
        var trims = now.Where(trim => confirmed.Any(shown => shown.SeedId == trim.SeedId && shown.Index == trim.Index &&
            RemovalConfirmation.TrimOf(shown.File) == RemovalConfirmation.TrimOf(trim.File))).ToArray();
        var (released, reason, owed) = (0L, trims.Length == confirmed.Count ? null : CopyNotEmptied, false);
        foreach (var group in trims.GroupBy(trim => (trim.ClientId, trim.InfoHash)))
        {
            var client = await database.AcquisitionDownloadClients.AsNoTracking().SingleAsync(value => value.Id == group.Key.ClientId, CancellationToken.None).ConfigureAwait(false);
            var ids = group.Select(trim => trim.SeedId).ToArray();
            var seeds = await database.SeedReleaseOperations.Where(seed => ids.Contains(seed.Id)).ToListAsync(CancellationToken.None).ConfigureAwait(false);
            // Recorded before the first change, with where each copy is moved, so a stop from here on is finished by the next tick (ResumeTrimsAsync).
            foreach (var seed in seeds) (seed.Reason, seed.CleanupManifest) = (SeedReleaseReasons.Emptying, UnixFileInspector.NewQuarantineEntryId());
            await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            var (emptied, pending) = (new List<SeedReleaseOperation>(), false);
            try
            {
                var driver = drivers.Get(client.Kind)!;
                var connection = await configuration.ConnectAsync(client, CancellationToken.None).ConfigureAwait(false);
                await driver.LeaveOutAsync(connection, group.Key.InfoHash, group.Select(trim => trim.Index).ToArray(), CancellationToken.None).ConfigureAwait(false);
                foreach (var trim in group)
                {
                    var seed = seeds.Single(seed => seed.Id == trim.SeedId);
                    var (done, freed) = await EmptyAsync(seed, trim).ConfigureAwait(false);
                    switch (done)
                    {
                        case true:
                            released += freed;
                            emptied.Add(seed);
                            break;
                        case false:
                            reason ??= CopyNotEmptied;
                            break;
                        default:
                            pending = true;
                            break;
                    }
                }

                if (emptied.Count > 0 || pending) await driver.RecheckAsync(connection, group.Key.InfoHash, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) when (error is DownloadClientRejectedException or DownloadClientUnavailableException or HttpRequestException or TaskCanceledException)
            {
                // Before anything was emptied nothing is owed; after it, the check is asked for again with every tick until the client answers.
                if (emptied.Count > 0 || pending)
                {
                    owed = true;
                    continue;
                }

                reason ??= ImportReasons.ClientUnreachable;
            }

            // One whose old file could not be deleted yet is finished by a later tick as well.
            if (pending) owed = true;
            else await EndTrimmedAsync(group.Key.ClientId, group.Key.InfoHash, seeds, emptied).ConfigureAwait(false);
        }

        // What is still to be done is said first, whatever else went wrong.
        return (released, owed ? RecheckFailed : reason);
    }

    // Moves the copy out of the way as a removed library file is, puts a file with only the shared bytes in its place, and deletes the copy: true, with what the disk
    // got back. False when it was not touched, null when it was moved and could not be deleted yet.
    private async Task<(bool? Done, long Freed)> EmptyAsync(SeedReleaseOperation seed, SeedingTrim trim)
    {
        if (!files.TryInspect(trim.File.Path, out var file) || file.CanonicalPath != trim.File.Path || file.PhysicalIdentity != trim.File.PhysicalIdentity || file.ContentStamp != trim.File.ContentStamp) return (false, 0);
        var (size, head, tail) = ((long)file.LogicalBytes, new byte[trim.Head], new byte[trim.Tail]);
        int mode;
        try
        {
            using var copy = File.OpenHandle(file.CanonicalPath);
            if (RandomAccess.Read(copy, head, 0) != head.Length || RandomAccess.Read(copy, tail, size - tail.Length) != tail.Length || !OperatingSystem.IsLinux()) return (false, 0);
            mode = (int)File.GetUnixFileMode(copy);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return (false, 0);
        }

        var taken = files.AllocatedBytes(file.CanonicalPath) ?? 0;
        // Refused, with everything as it was, when it is not that very file, unwritten since it was read, at that moment.
        if (!files.QuarantinePinned(file.CanonicalPath, trim.Root, file.WriteStamp, seed.CleanupManifest).Removed) return (false, 0);
        // A name taken meanwhile is somebody else's file now. Without the shared bytes the client fetches that piece again.
        var made = UnixFileInspector.TryMakeThin(file.CanonicalPath, size, head, tail, mode);
        if (made is not null) taken -= files.AllocatedBytes(file.CanonicalPath) ?? 0;
        await MovedAsync(seed, made).ConfigureAwait(false);
        return DeleteMoved(seed, trim.Root) is { } links ? (true, links == 1 ? Math.Max(0, taken) : 0) : (null, 0);
    }

    // What an emptying release records in CleanupManifest: the quarantine entry its copy goes to and, once it went, which file was made in its place, if any.
    private static (string Entry, bool Moved, string? Made) Emptying(SeedReleaseOperation seed) =>
        seed.CleanupManifest?.Split(' ') is [var entry, .. var rest] ? (entry, rest.Length > 0, rest is [{ Length: > 0 } made] ? made : null) : (string.Empty, false, null);

    private async Task MovedAsync(SeedReleaseOperation seed, string? made)
    {
        seed.CleanupManifest = Emptying(seed).Entry + " " + made;
        await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private uint? DeleteMoved(SeedReleaseOperation seed, string root) =>
        files.PurgeQuarantineEntry(root, Emptying(seed).Entry, (entryId, identity, _) => entryId == Emptying(seed).Entry && identity == seed.SeedingPhysicalIdentity);

    /// <summary>
    /// Finishes what a stop, or a client that did not answer, left of <see cref="TrimAsync"/>: deletes the copies that were moved, has the client check the
    /// torrent, and ends the releases of the files that were emptied. Called under the import gate, before the releases are looked at.
    /// </summary>
    public async Task ResumeTrimsAsync(CancellationToken cancellationToken)
    {
        var owed = await database.SeedReleaseOperations.Where(seed => SeedReleaseStates.Open.Contains(seed.State) && seed.Reason == SeedReleaseReasons.Emptying)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var group in owed.GroupBy(seed => (seed.DownloadClientId, seed.InfoHash)))
        {
            var client = await database.AcquisitionDownloadClients.AsNoTracking().SingleOrDefaultAsync(value => value.Id == group.Key.DownloadClientId, cancellationToken).ConfigureAwait(false);
            var readable = true;
            if (client is not null)
            {
                // The folder is not there now, a disk that is not mounted for one: asked again with the next tick.
                if (client.LocalDirectory is not { } local || !files.TryGetDirectoryDevice(local, out var root, out _)) continue;
                foreach (var seed in group)
                {
                    var (entry, moved, _) = Emptying(seed);
                    if (!moved) UnixFileInspector.RestoreUnchecked(root, entry, seed.SeedingPath);
                    if (UnixFileInspector.HoldsQuarantineEntry(root, entry) is not { } held)
                    {
                        readable = false;
                        break;
                    }

                    if (!held) continue;
                    // Recorded before it is deleted, which leaves nothing that would say so.
                    if (!moved) await MovedAsync(seed, null).ConfigureAwait(false);
                    if (DeleteMoved(seed, root) is null)
                        logger.LogWarning("JellyfinMod emptied {Path} but could not delete the old file; it stays in the quarantine folder of {Folder} as {Entry}", seed.SeedingPath, root, entry);
                }
            }

            if (!readable) continue;
            // The others were not come to: their copies are as they were.
            var emptied = group.Where(seed => Emptying(seed).Moved).ToArray();
            if (client is not null && emptied.Length > 0)
            {
                var snapshot = await clientReader.ReadAsync(client, client.Id, [group.Key.InfoHash], cancellationToken).ConfigureAwait(false);
                if (!snapshot.Reachable) continue;
                // Only this plugin's own torrent, and not one it is checking already.
                var label = GrabService.OwnerLabel(group.First().GrabId);
                if (snapshot.Find(group.Key.InfoHash) is { Status: not ("checking" or "check_wait") } torrent && torrent.Labels.Contains(label, StringComparer.Ordinal))
                    try
                    {
                        await drivers.Get(client.Kind)!.RecheckAsync(await configuration.ConnectAsync(client, cancellationToken).ConfigureAwait(false), group.Key.InfoHash, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception error) when (error is DownloadClientRejectedException or DownloadClientUnavailableException or HttpRequestException or TaskCanceledException &&
                        !cancellationToken.IsCancellationRequested)
                    {
                        continue;
                    }
            }

            await EndTrimmedAsync(group.Key.DownloadClientId, group.Key.InfoHash, group.ToArray(), emptied).ConfigureAwait(false);
        }
    }

    // Ends the releases of the emptied files and gives the others of these back to the seed release's own evaluation.
    private async Task EndTrimmedAsync(Guid clientId, string infoHash, IReadOnlyCollection<SeedReleaseOperation> trimmed, IReadOnlyCollection<SeedReleaseOperation> emptied)
    {
        var now = time.GetUtcNow().UtcDateTime;
        foreach (var seed in trimmed)
        {
            // What the Queue may remove later is the file that was made, never another that has its name.
            seed.SeedingPhysicalIdentity = Emptying(seed).Made ?? seed.SeedingPhysicalIdentity;
            (seed.Reason, seed.CleanupManifest) = (null, null);
        }

        var ids = emptied.Select(seed => seed.Id).ToArray();
        // With no other file of it in the library the row stays, held back, so that the Queue can remove what is left of the torrent.
        var others = await database.SeedReleaseOperations.AnyAsync(seed => seed.InfoHash == infoHash && seed.DownloadClientId == clientId &&
            SeedReleaseStates.Open.Contains(seed.State) && !ids.Contains(seed.Id), CancellationToken.None).ConfigureAwait(false);
        foreach (var seed in emptied)
        {
            seed.Reason = SeedReleaseReasons.Emptied;
            seed.State = others ? SeedReleaseStates.Cancelled : SeedReleaseStates.Blocked;
            seed.CompletedAt = others ? now : null;
            seed.UpdatedAt = now;
        }

        if (emptied.FirstOrDefault()?.EntryId is { } entryId && await database.Entries.AnyAsync(entry => entry.Id == entryId, CancellationToken.None).ConfigureAwait(false))
            database.History.Add(new HistoryRecord
            {
                EntryId = entryId, EventType = "seeding_released", CreatedAt = now,
                Summary = ImportService.Bound($"Emptied the downloaded copy of {emptied.Count} watched episode{(emptied.Count == 1 ? "" : "s")}; the rest of the torrent keeps seeding"),
                Data = JsonSerializer.Serialize(new { infoHash, seedReleaseIds = ids, episodeIds = emptied.Select(seed => seed.EpisodeId).OfType<Guid>() })
            });
        await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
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

    // Whether each file of the torrent that was emptied, its release ended or not, is the one that was made in its place or is gone altogether. Asked at that file's own
    // place in the torrent, so another file there is never taken for it; one the client has under another name since cannot be told.
    private async Task<bool> EmptiedAsAreAsync(ClientTorrentStatus torrent, GrabOperation grab, IReadOnlyCollection<DownloadClientPathMapping> mappings,
        AcquisitionDownloadClient client, CancellationToken cancellationToken)
    {
        var emptied = await database.SeedReleaseOperations.AsNoTracking().Where(seed => seed.GrabId == grab.Id && seed.Reason == SeedReleaseReasons.Emptied)
            .Join(database.ImportOperations, seed => seed.ImportOperationId, import => import.Id, (seed, import) => new { seed.SeedingPhysicalIdentity, seed.SourceLogicalBytes, import.SourceClientPath })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return emptied.All(file => ImportPaths.FileIndex(torrent, file.SourceClientPath) is >= 0 and var index &&
            // Another file of the torrent the client gave this one's old name is not it.
            torrent.Files[index].Length == file.SourceLogicalBytes &&
            ImportPaths.ResolveTorrentData(torrent with { Files = [torrent.Files[index]] }, mappings, client, files, deleting: true) is { } paths &&
            TorrentDataRemoval.Inspect(paths, files) is { } found && found.All(there => there.PhysicalIdentity == file.SeedingPhysicalIdentity && there.Size == file.SourceLogicalBytes));
    }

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
        if (deleting && (!seeds.Where(seed => seed.Reason != SeedReleaseReasons.Emptied).All(seed => seed.SourceLogicalBytes > 0 && held.Contains((seed.SeedingPhysicalIdentity, seed.SourceLogicalBytes))) ||
                !await EmptiedAsAreAsync(torrent, grab, mappings, client, cancellationToken).ConfigureAwait(false)))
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
        if (deleting && items && SharedWithAnother(torrent.InfoHash, torrent.Files, verified, Named(torrent, mappings, client),
                await OwnersAsync(client, mappings, TimeSpan.Zero, cancellationToken)))
            return Refused(409, DeleteNotAllowed,
                "Another torrent in the download client uses these files, or its torrents could not be read, so they cannot be deleted; remove it without deleting them.");
        return (verified, null);
    }

    // Where every torrent of a client keeps its data, by its name here, by where that leads and by which file it is; and what cannot be told of whom.
    private sealed class Owners
    {
        public Dictionary<string, HashSet<string>> Of { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Unreadable { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<long, HashSet<string>> Unmapped { get; } = [];
    }

    // Reads them once for a whole list of titles, and anew for each check of a press; null when the client does not answer.
    private async Task<Owners?> OwnersAsync(AcquisitionDownloadClient client, IReadOnlyCollection<DownloadClientPathMapping> mappings, TimeSpan freshness, CancellationToken cancellationToken)
    {
        if (freshness > TimeSpan.Zero && listed.TryGetValue(client.Id, out var known)) return known;
        if (await clientReader.ListAsync(client, cancellationToken).ConfigureAwait(false) is not { } all)
        {
            if (freshness > TimeSpan.Zero) listed[client.Id] = null;
            return null;
        }

        var owners = new Owners();
        foreach (var torrent in all)
            foreach (var file in torrent.Files)
                foreach (var location in torrent.DataLocations(file))
                {
                    void Add(string name) => (owners.Of.TryGetValue(name, out var hashes) ? hashes : owners.Of[name] = new(StringComparer.OrdinalIgnoreCase)).Add(torrent.InfoHash);
                    if (Local(location, mappings, client) is not { } local)
                    {
                        (owners.Unmapped.TryGetValue(file.Length, out var hashes) ? hashes : owners.Unmapped[file.Length] = new(StringComparer.OrdinalIgnoreCase)).Add(torrent.InfoHash);
                        continue;
                    }

                    Add(local);
                    if (files.TryInspect(local, out var found) || files.TryResolveForDeletion(local, out var resolved) && files.TryInspect(resolved, out found))
                    {
                        Add(found.CanonicalPath);
                        Add(found.PhysicalIdentity);
                    }
                    else if (files.Probe(local) != PathPresence.Absent || new FileInfo(local).LinkTarget is not null) owners.Unreadable.Add(torrent.InfoHash);
                }

        if (freshness > TimeSpan.Zero) listed[client.Id] = owners;
        return owners;
    }

    private static string? Local(string location, IReadOnlyCollection<DownloadClientPathMapping> mappings, AcquisitionDownloadClient client) =>
        ImportPaths.Normalize(location) is { } place ? ImportPaths.Map(place, mappings, client) : null;

    // Whether another torrent of the client may keep its data in one of these files, under any name and whatever size it expects of it: what cannot be
    // read counts. `named` is where the client names them, two torrents of one name included.
    private static bool SharedWithAnother(string infoHash, IReadOnlyCollection<ClientTorrentFile> torrentFiles, IReadOnlyCollection<VerifiedTorrentFile> data, IEnumerable<string> named,
        Owners? owners)
    {
        bool Other(IEnumerable<string>? hashes) => hashes?.Any(hash => !string.Equals(hash, infoHash, StringComparison.OrdinalIgnoreCase)) == true;
        // At a place this server cannot see, one as large as the main file may be that file; the small ones that many torrents share say nothing.
        return owners is null || Other(owners.Unreadable) || Other(owners.Unmapped.GetValueOrDefault(torrentFiles.Select(file => file.Length).DefaultIfEmpty().Max())) ||
            data.SelectMany(file => new[] { file.Path, file.PhysicalIdentity }).Concat(named).Any(name => Other(owners.Of.GetValueOrDefault(name)));
    }

    // Where the client names a torrent's files, as this server reaches them, where one lies: two torrents of one name can expect different sizes of it.
    private IEnumerable<string> Named(ClientTorrentStatus torrent, IReadOnlyCollection<DownloadClientPathMapping> mappings, AcquisitionDownloadClient client) =>
        torrent.Files.SelectMany(torrent.DataLocations).Select(location => Local(location, mappings, client)).OfType<string>().Where(path => files.Probe(path) != PathPresence.Absent);

    /// <summary>
    /// Whether any library shows the path, under its own name or another (a bind mount or another name of a folder above it), or
    /// whether that cannot be established (prod safety review 2, finding 4): either way the client never deletes it.
    /// </summary>
    private bool InsideLibrary(string path) => LibraryExposure.ShownByAnyLibrary(library, files, path);
}

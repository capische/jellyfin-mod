using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using JellyfinMod.Data;
using JellyfinMod.Services;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Remove from Queue can delete the downloaded files (user, 2026-10-26), through the same real host, HTTP, SQLite, Torznab and
/// Transmission boundaries and real files as the rest of Phase 5: <c>deleteFiles</c> without the client removal is refused; a
/// download with a file linked elsewhere is refused; a download not yet imported is deleted by the client's delete-with-data
/// and nothing else moves; an imported download is refused with every file and link count as it was. The pack case (one
/// episode imported early) is in <see cref="NextUpScenarios"/>.
/// </summary>
internal static partial class Phase5
{
    private static async Task RemoveDeleteAsync(Func<Task> tick, HttpClient admin, World world, string dbPath, Dictionary<string, Guid> ids,
        TorznabBoundary torznab, TransmissionBoundary transmission, UnixFileInspector inspector)
    {
        await using (var database = new ModDbContext(dbPath))
        {
            AddEntry(database, ids, "movieDel", "movie", 131, "Delete Movie", 2021, "tt0000131", null, world.Movies.Id);
            AddEntry(database, ids, "movieKeep", "movie", 132, "Keep Movie", 2021, "tt0000132", null, world.Movies.Id);
            AddEntry(database, ids, "movieFail", "movie", 133, "Failed Movie", 2021, "tt0000133", null, world.Movies.Id);
            AddEntry(database, ids, "movieGone", "movie", 134, "Gone Movie", 2021, "tt0000134", null, world.Movies.Id);
            AddEntry(database, ids, "movieBlk", "movie", 139, "Blocked Movie", 2021, "tt0000139", null, world.Movies.Id);
            AddEntry(database, ids, "movieInc", "movie", 140, "Incomplete Movie", 2021, "tt0000140", null, world.Movies.Id);
            await database.SaveChangesAsync();
        }

        TorrentFixture Fixture(string key, string title, string imdb)
        {
            var fixture = TorrentFixture.Single(title + ".mkv", Size);
            torznab.Torrents[key] = fixture.Bytes;
            transmission.Register(fixture);
            lock (torznab.MovieItems)
                torznab.MovieItems.Add(new(title, "guid-" + key, torznab.Download(key), Size, 25, new() { ["imdbid"] = imdb }));
            return fixture;
        }

        HttpRequestMessage Remove(Guid id, object body) =>
            new(HttpMethod.Delete, $"/JellyfinMod/Queue/{id}") { Content = JsonContent.Create(body) };

        string DataPath(string hash, TorrentFixture fixture) => transmission.Local(transmission.Torrents[hash].DownloadDir + "/" + fixture.Name);

        uint Links(string path) => inspector.TryInspect(path, out var file) ? file.HardlinkCount : 0;

        // ---------------- A download not yet imported: refused without the client removal and while a file has a second
        // name, then deleted by the client with nothing else touched.
        var fixtureDel = Fixture("movieDel", "Delete.Movie.2021.1080p.WEB-DL-GRP", "0000131");
        var (grabDel, hashDel) = await GrabAsync(admin, ids["movieDel"], null, fixtureDel);
        transmission.Progress(hashDel, 0.4);
        var waitingDel = await WaitAsync(async () =>
        {
            await tick();
            var operation = await ImportFor(dbPath, grabDel);
            return operation.State == ImportStates.Waiting && operation.Progress is > 0 and < 1 ? operation : null;
        }, "Delete Movie is downloading");
        var partial = DataPath(hashDel, fixtureDel);
        var libraryBefore = LibraryFiles(world);
        Assert(CanDelete(Row(Json.Parse(await admin.GetStringAsync("/JellyfinMod/Queue")), waitingDel.Id)) == true,
            "A download not yet imported may have its files deleted (canDeleteFiles)");
        Assert(File.Exists(partial) && new FileInfo(partial).Length > 0, "The partial download is on disk: " + partial);

        await ExpectAsync(admin.SendAsync(Remove(waitingDel.Id, new { removeFromClient = false, deleteFiles = true })), 409, "delete_not_allowed",
            "Deleting the files without removing the torrent from the client is refused");
        Assert(transmission.Torrents.ContainsKey(hashDel) && File.Exists(partial) && (await ImportFor(dbPath, grabDel)).State == ImportStates.Waiting,
            "The refused removal changed nothing");

        // Every file of this suite is as large as every other: a torrent an earlier scenario left where the server cannot look would pass for this one.
        foreach (var unseen in transmission.Torrents.Values.Where(torrent => torrent.DownloadDir.StartsWith("/unmapped", StringComparison.Ordinal)))
            for (var index = 0; index < unseen.Files.Count; index++)
                unseen.Files[index] = new HeldFile { Name = unseen.Files[index].Name, Length = unseen.Files[index].Length + 1, Completed = unseen.Files[index].Completed + 1 };

        // A second name for the partial file, as a person's own hardlink outside every library: its data is never deleted.
        var second = Path.Combine(Path.GetDirectoryName(partial)!, "..", "delete-movie-second-name.mkv");
        using (var link = Process.Start("ln", [partial, second])!)
        {
            await link.WaitForExitAsync();
            Assert(link.ExitCode == 0 && Links(partial) == 2, "The partial file has a second name");
        }

        await ExpectAsync(admin.SendAsync(Remove(waitingDel.Id, new { removeFromClient = true, deleteFiles = true })), 409, "delete_not_allowed",
            "A download with a file linked elsewhere is never deleted");
        Assert(transmission.Torrents.ContainsKey(hashDel) && File.Exists(partial) && File.Exists(second),
            "The refused removal kept the torrent and both names");
        File.Delete(second);

        // Codex round 3 delta: library items that are links to unrelated files (one there, one whose target is gone) do not block
        // the delete; each is judged by its resolved target.
        var unrelated = Path.Combine(world.Folder, "unrelated-links");
        Directory.CreateDirectory(Path.Combine(unrelated, "archive"));
        await File.WriteAllBytesAsync(Path.Combine(unrelated, "archive", "Archived Film (2019).mkv"), new byte[64]);
        Directory.CreateDirectory(Path.Combine(unrelated, "Archived Film (2019)"));
        Directory.CreateDirectory(Path.Combine(unrelated, "Gone Film (2018)"));
        var linkedFilm = Path.Combine(unrelated, "Archived Film (2019)", "Archived Film (2019).mkv");
        var danglingFilm = Path.Combine(unrelated, "Gone Film (2018)", "Gone Film (2018).mkv");
        File.CreateSymbolicLink(linkedFilm, Path.Combine(unrelated, "archive", "Archived Film (2019).mkv"));
        File.CreateSymbolicLink(danglingFilm, Path.Combine(unrelated, "archive", "missing.mkv"));
        var unrelatedItems = new[] { world.Native.AddMovie(world.Movies, linkedFilm), world.Native.AddMovie(world.Movies, danglingFilm) };

        var deleteRequestsBefore = transmission.RemoveDeletedData.Count;
        var removedDel = await ReadAsync(await admin.SendAsync(Remove(waitingDel.Id, new { removeFromClient = true, blocklist = false, deleteFiles = true })),
            200, "Remove a download not yet imported and delete its files");
        Assert(removedDel.GetProperty("state").GetString() == "cancelled" && !transmission.Torrents.ContainsKey(hashDel) && !File.Exists(partial) &&
            transmission.RemoveDeletedData.Skip(deleteRequestsBefore).SequenceEqual([true]) && LibraryFiles(world).SequenceEqual(libraryBefore),
            $"The client forgot the torrent and deleted its partial file, and the library is as it was: torrent {transmission.Torrents.ContainsKey(hashDel)}, " +
            $"file {File.Exists(partial)}, delete-data [{string.Join(",", transmission.RemoveDeletedData.Skip(deleteRequestsBefore))}]");
        foreach (var item in unrelatedItems) world.Native.Forget(item);
        Directory.Delete(unrelated, true);
        await using (var database = new ModDbContext(dbPath))
        {
            var history = await database.History.AsNoTracking().SingleAsync(value => value.EntryId == ids["movieDel"] && value.EventType == "queue_removed");
            Assert(history.Summary!.StartsWith("Removed from the queue and from the download client, and its downloaded files were deleted: ",
                    StringComparison.Ordinal) && history.Data!.Contains("\"deleteFiles\":true", StringComparison.Ordinal),
                "The history says the downloaded files were deleted: " + history.Summary);
        }

        // ---------------- A failed row whose torrent is still in the client: its own hash is read although no open import
        // tracks it, so its files are deleted (Codex review 2026-10-26, P2 6). The failure is written as FailAsync writes it.
        var fixtureFail = Fixture("movieFail", "Failed.Movie.2021.1080p.WEB-DL-GRP", "0000133");
        var (grabFail, hashFail) = await GrabAsync(admin, ids["movieFail"], null, fixtureFail);
        transmission.Progress(hashFail, 0.4);
        var waitingFail = await WaitAsync(async () =>
        {
            await tick();
            var operation = await ImportFor(dbPath, grabFail);
            return operation.State == ImportStates.Waiting && operation.Progress is > 0 and < 1 ? operation : null;
        }, "Failed Movie is downloading");
        var partialFail = DataPath(hashFail, fixtureFail);
        Assert(File.Exists(partialFail), "The failed row's partial download is on disk: " + partialFail);
        await using (var database = new ModDbContext(dbPath))
            await database.ImportOperations.Where(value => value.Id == waitingFail.Id).ExecuteUpdateAsync(set => set
                .SetProperty(value => value.State, ImportStates.Failed).SetProperty(value => value.Reason, ImportReasons.TargetMissing)
                .SetProperty(value => value.OpenGrabKey, (string?)null).SetProperty(value => value.CompletedAt, DateTime.UtcNow));
        var failDeletesBefore = transmission.RemoveDeletedData.Count;
        var removedFail = await ReadAsync(await admin.SendAsync(Remove(waitingFail.Id, new { removeFromClient = true, deleteFiles = true })),
            200, "Remove a failed row not yet imported and delete its files");
        Assert(removedFail.GetProperty("state").GetString() == "cancelled" && !transmission.Torrents.ContainsKey(hashFail) && !File.Exists(partialFail) &&
            transmission.RemoveDeletedData.Skip(failDeletesBefore).SequenceEqual([true]),
            $"The client forgot the failed row's torrent and deleted its partial file: torrent {transmission.Torrents.ContainsKey(hashFail)}, " +
            $"file {File.Exists(partialFail)}, delete-data [{string.Join(",", transmission.RemoveDeletedData.Skip(failDeletesBefore))}]");

        // ---------------- A link that failed (queue Remove dialog, user 2026-10-29): the import records its destination before it
        // makes the hardlink and keeps it when the link fails, as BlockAsync leaves a cross-filesystem link. Nothing at that path
        // is not in a library, so its files may be deleted; the download's own hardlink there, or any other file there, still
        // counts as imported and refuses the delete with nothing changed.
        var fixtureBlk = Fixture("movieBlk", "Blocked.Movie.2021.1080p.WEB-DL-GRP", "0000139");
        var (grabBlk, hashBlk) = await GrabAsync(admin, ids["movieBlk"], null, fixtureBlk);
        transmission.Progress(hashBlk, 0.4);
        var waitingBlk = await WaitAsync(async () =>
        {
            await tick();
            var operation = await ImportFor(dbPath, grabBlk);
            return operation.State == ImportStates.Waiting && operation.Progress is > 0 and < 1 ? operation : null;
        }, "Blocked Movie is downloading");
        var partialBlk = DataPath(hashBlk, fixtureBlk);
        Assert(inspector.TryInspect(partialBlk, out var sourceBlk), "The blocked movie's download is on disk: " + partialBlk);
        var plannedFolder = Path.Combine(world.Movies.Location, "Blocked Movie (2021) [tmdbid-139]");
        var planned = Path.Combine(plannedFolder, "Blocked Movie (2021) [tmdbid-139].mkv");
        await using (var database = new ModDbContext(dbPath))
            await database.ImportOperations.Where(value => value.Id == waitingBlk.Id).ExecuteUpdateAsync(set => set
                .SetProperty(value => value.State, ImportStates.Blocked).SetProperty(value => value.Reason, ImportReasons.CrossFilesystem)
                .SetProperty(value => value.SourceLocalPath, sourceBlk.CanonicalPath)
                .SetProperty(value => value.SourcePhysicalIdentity, sourceBlk.PhysicalIdentity)
                .SetProperty(value => value.DestinationPath, planned));
        var blockedRow = Row(Json.Parse(await admin.GetStringAsync("/JellyfinMod/Queue")), waitingBlk.Id);
        Assert(blockedRow.GetProperty("state").GetString() == "blocked", "The failed link is a blocked row: " + blockedRow);

        async Task RefusedAsImportedAsync(string message)
        {
            Assert(CanDelete(Row(Json.Parse(await admin.GetStringAsync("/JellyfinMod/Queue")), waitingBlk.Id)) == false,
                message + ": canDeleteFiles is false");
            using var refused = await admin.SendAsync(Remove(waitingBlk.Id, new { removeFromClient = true, deleteFiles = true }));
            var body = await refused.Content.ReadAsStringAsync();
            Assert((int)refused.StatusCode == 409 && body.Contains("\"delete_not_allowed\"", StringComparison.Ordinal) &&
                body.Contains("already in your library", StringComparison.Ordinal), $"{message}: refused as imported, {(int)refused.StatusCode} {body}");
            Assert(transmission.Torrents.ContainsKey(hashBlk) && File.Exists(partialBlk) && File.Exists(planned) &&
                (await ImportFor(dbPath, grabBlk)).State == ImportStates.Blocked, message + ": the refused removal changed nothing");
        }

        // The download's own hardlink at the recorded destination, as a link made before a crash could leave it.
        Directory.CreateDirectory(plannedFolder);
        using (var link = Process.Start("ln", [partialBlk, planned])!)
        {
            await link.WaitForExitAsync();
            Assert(link.ExitCode == 0 && Links(planned) == 2, "The download is hardlinked at its recorded destination");
        }

        await RefusedAsImportedAsync("The download's own file at its recorded destination");
        Assert(Links(partialBlk) == 2, "The refused removal kept both names of the download");
        File.Delete(planned);

        // A different file at the recorded destination.
        await File.WriteAllBytesAsync(planned, new byte[4096]);
        await RefusedAsImportedAsync("A different file at the recorded destination");
        Assert(new FileInfo(planned).Length == 4096, "The different file is untouched");
        File.Delete(planned);
        Directory.Delete(plannedFolder);

        // Nothing at the recorded destination: the delete goes through and only the download goes.
        Assert(CanDelete(Row(Json.Parse(await admin.GetStringAsync("/JellyfinMod/Queue")), waitingBlk.Id)) == true,
            "A link that failed leaves the files deletable (canDeleteFiles)");
        var blkLibraryBefore = LibraryFiles(world);
        var blkDeletesBefore = transmission.RemoveDeletedData.Count;
        var removedBlk = await ReadAsync(await admin.SendAsync(Remove(waitingBlk.Id, new { removeFromClient = true, deleteFiles = true })),
            200, "Remove a blocked row whose link failed and delete its files");
        Assert(removedBlk.GetProperty("state").GetString() == "cancelled" && !transmission.Torrents.ContainsKey(hashBlk) && !File.Exists(partialBlk) &&
            transmission.RemoveDeletedData.Skip(blkDeletesBefore).SequenceEqual([true]) && LibraryFiles(world).SequenceEqual(blkLibraryBefore),
            $"The client forgot the blocked row's torrent and deleted its file, and the library is as it was: torrent {transmission.Torrents.ContainsKey(hashBlk)}, " +
            $"file {File.Exists(partialBlk)}, delete-data [{string.Join(",", transmission.RemoveDeletedData.Skip(blkDeletesBefore))}]");

        // ---------------- An imported, seeding download whose torrent was removed outside the plugin: deleting is asked for, and
        // the row goes with nothing deleted and nothing refused (Codex review 2026-10-26, P2 7).
        var fixtureGone = Fixture("movieGone", "Gone.Movie.2021.1080p.WEB-DL-GRP", "0000134");
        var (grabGone, hashGone) = await GrabAsync(admin, ids["movieGone"], null, fixtureGone);
        transmission.Progress(hashGone, 1.0);
        var completedGone = await CompleteAsync(dbPath, grabGone, tick);
        var seedingGone = completedGone.SourceLocalPath!;
        var libraryGone = completedGone.DestinationPath!;
        var goneLinks = Links(libraryGone);
        Assert(goneLinks == 2, $"The gone movie's import is a hardlink: {goneLinks}");
        Assert(Row(Json.Parse(await admin.GetStringAsync("/JellyfinMod/Queue")), completedGone.Id).GetProperty("state").GetString() == "seeding",
            "The gone movie is seeding in the queue");
        // As a seed release leaves it when its torrent-remove went through and then timed out: removing, the torrent gone.
        Assert(transmission.Torrents.TryRemove(hashGone, out _), "The torrent is removed in the client");
        await using (var database = new ModDbContext(dbPath))
        {
            var seed = await database.SeedReleaseOperations.SingleAsync(value => value.ImportOperationId == completedGone.Id);
            seed.State = SeedReleaseStates.Removing;
            seed.Reason = null;
            seed.RemovingAt = DateTime.UtcNow;
            await database.SaveChangesAsync();
        }

        await ExpectAsync(admin.SendAsync(Remove(completedGone.Id, new { removeFromClient = true, deleteFiles = false })), 409,
            "seed_release_in_progress", "A removal that deletes nothing still waits for the seeding copy's release");
        var goneRemovalsBefore = transmission.RemoveCalls;
        var removedGone = await admin.SendAsync(Remove(completedGone.Id, new { removeFromClient = true, deleteFiles = true }));
        var removedGoneBody = await removedGone.Content.ReadAsStringAsync();
        Assert((int)removedGone.StatusCode == 200 && transmission.RemoveCalls == goneRemovalsBefore && File.Exists(seedingGone) &&
            File.Exists(libraryGone) && Links(libraryGone) == goneLinks,
            $"A torrent the client no longer has is not refused and nothing is deleted: {(int)removedGone.StatusCode} {removedGoneBody}, " +
            $"remove calls {transmission.RemoveCalls - goneRemovalsBefore}, links {Links(libraryGone)}");
        Assert(!Json.Parse(await admin.GetStringAsync("/JellyfinMod/Queue")).GetProperty("items").EnumerateArray()
                .Any(row => row.GetProperty("id").AsGuid() == completedGone.Id),
            "The gone movie's row left the queue");
        await using (var database = new ModDbContext(dbPath))
        {
            var history = await database.History.AsNoTracking().SingleAsync(value => value.EntryId == ids["movieGone"] && value.EventType == "queue_removed");
            Assert(history.Summary!.StartsWith("Removed from the queue; the download client no longer had the torrent, so nothing was deleted: ",
                    StringComparison.Ordinal) && history.Data!.Contains("\"deleteFiles\":false", StringComparison.Ordinal),
                "The history says nothing was deleted: " + history.Summary);
        }

        // ---------------- An imported download: refused, with the library file, the seeding file and their link count unchanged.
        var fixtureKeep = Fixture("movieKeep", "Keep.Movie.2021.1080p.WEB-DL-GRP", "0000132");
        var (grabKeep, hashKeep) = await GrabAsync(admin, ids["movieKeep"], null, fixtureKeep);
        transmission.Progress(hashKeep, 1.0);
        var completedKeep = await CompleteAsync(dbPath, grabKeep, tick);
        var seedingKeep = completedKeep.SourceLocalPath!;
        var libraryKeep = completedKeep.DestinationPath!;
        var linksBefore = Links(seedingKeep);
        Assert(linksBefore == 2 && Links(libraryKeep) == 2, $"The import is a hardlink: {linksBefore}");
        var removalsBefore = transmission.RemoveCalls;
        await ExpectAsync(admin.SendAsync(Remove(completedKeep.Id, new { removeFromClient = true, deleteFiles = true })), 409, "delete_not_allowed",
            "An imported download's files are never deleted");

        // The same while its seeding copy is being released and the client still has the torrent: delete_not_allowed, nothing
        // changed; the release is then put back as it was.
        string keepState;
        string? keepReason;
        DateTime? keepRemovingAt;
        await using (var database = new ModDbContext(dbPath))
        {
            var seed = await database.SeedReleaseOperations.SingleAsync(value => value.ImportOperationId == completedKeep.Id);
            (keepState, keepReason, keepRemovingAt) = (seed.State, seed.Reason, seed.RemovingAt);
            seed.State = SeedReleaseStates.Removing;
            seed.Reason = null;
            seed.RemovingAt = DateTime.UtcNow;
            await database.SaveChangesAsync();
        }

        await ExpectAsync(admin.SendAsync(Remove(completedKeep.Id, new { removeFromClient = true, deleteFiles = true })), 409, "delete_not_allowed",
            "A download whose seeding copy is being released, its torrent still in the client, is never deleted");
        await using (var database = new ModDbContext(dbPath))
        {
            var seed = await database.SeedReleaseOperations.SingleAsync(value => value.ImportOperationId == completedKeep.Id);
            Assert(seed.State == SeedReleaseStates.Removing, "The refused removal left the release as it was: " + seed.State);
            (seed.State, seed.Reason, seed.RemovingAt) = (keepState, keepReason, keepRemovingAt);
            await database.SaveChangesAsync();
        }

        Assert(transmission.Torrents.ContainsKey(hashKeep) && transmission.RemoveCalls == removalsBefore && File.Exists(seedingKeep) &&
            File.Exists(libraryKeep) && Links(seedingKeep) == linksBefore && Links(libraryKeep) == linksBefore,
            $"The refused removal kept the torrent, the seeding file and the library file, still {Links(seedingKeep)} links");
        var queue = Json.Parse(await admin.GetStringAsync("/JellyfinMod/Queue"));
        Assert(Row(queue, completedKeep.Id).GetProperty("state").GetString() == "seeding", "The seeding row stays in the queue");
        Assert(CanDelete(Row(queue, completedKeep.Id)) == false, "A seeding row's files may not be deleted (canDeleteFiles)");

        // The same removal without deleting: the client forgets the torrent and both files stay.
        await ReadAsync(await admin.SendAsync(Remove(completedKeep.Id, new { removeFromClient = true, deleteFiles = false })), 200,
            "Remove the imported download from the client, keeping its files");
        Assert(!transmission.Torrents.ContainsKey(hashKeep) && transmission.RemoveDeletedData.Last() == false && File.Exists(seedingKeep) &&
            File.Exists(libraryKeep) && Links(libraryKeep) == linksBefore, "Without deleteFiles nothing is deleted");

        // ---------------- Hard-coded audit, finding 1: the client keeps an unfinished torrent in its incomplete folder under the
        // partial name, so nothing is at the final path. The checks follow the data where the client says it is: a second name of
        // the partial file refuses the delete, and so does an incomplete folder this server cannot map. Before, the absent final
        // path was skipped and the client was asked to delete the partial file unchecked.
        transmission.SessionIncompleteDir = "/data/torrents/jfmod/.incomplete";
        transmission.RenamePartialFiles = true;
        var fixtureInc = Fixture("movieInc", "Incomplete.Movie.2021.1080p.WEB-DL-GRP", "0000140");
        var (grabInc, hashInc) = await GrabAsync(admin, ids["movieInc"], null, fixtureInc);
        transmission.Progress(hashInc, 0.4);
        var waitingInc = await WaitAsync(async () =>
        {
            await tick();
            var operation = await ImportFor(dbPath, grabInc);
            return operation.State == ImportStates.Waiting && operation.Progress is > 0 and < 1 ? operation : null;
        }, "Incomplete Movie is downloading");
        var heldInc = transmission.Torrents[hashInc];
        var partInc = transmission.DataPath(heldInc, heldInc.Files[0]);
        Assert(partInc.EndsWith(".part", StringComparison.Ordinal) && File.Exists(partInc) && !File.Exists(DataPath(hashInc, fixtureInc)),
            "The unfinished file is in the incomplete folder under its partial name, and nothing is at its final path: " + partInc);

        var secondInc = Path.Combine(world.Folder, "media", "downloads", "incomplete-movie-second-name.mkv");
        using (var link = Process.Start("ln", [partInc, secondInc])!)
        {
            await link.WaitForExitAsync();
            Assert(link.ExitCode == 0 && Links(partInc) == 2, "The partial file in the incomplete folder has a second name");
        }

        var incDeletesBefore = transmission.RemoveDeletedData.Count;
        await ExpectAsync(admin.SendAsync(Remove(waitingInc.Id, new { removeFromClient = true, deleteFiles = true })), 409, "delete_not_allowed",
            "A partial file in the incomplete folder with a second name is never deleted");
        Assert(transmission.Torrents.ContainsKey(hashInc) && File.Exists(partInc) && File.Exists(secondInc) &&
            transmission.RemoveDeletedData.Count == incDeletesBefore, "The refused removal kept the torrent, the partial file and its second name");
        File.Delete(secondInc);

        // The client's incomplete folder moves where this server has no mapping for it: where the data is cannot be checked.
        var unmappedInc = transmission.Local("/unmapped/incomplete/" + Path.GetFileName(partInc));
        Directory.CreateDirectory(Path.GetDirectoryName(unmappedInc)!);
        File.Move(partInc, unmappedInc);
        transmission.SessionIncompleteDir = "/unmapped/incomplete";
        await ExpectAsync(admin.SendAsync(Remove(waitingInc.Id, new { removeFromClient = true, deleteFiles = true })), 409, "delete_not_allowed",
            "A partial file in an incomplete folder this server cannot map is never deleted");
        Assert(transmission.Torrents.ContainsKey(hashInc) && File.Exists(unmappedInc) && transmission.RemoveDeletedData.Count == incDeletesBefore,
            "The refused removal kept the torrent and the partial file in the unmapped folder");

        // Astra re-review, P1 1: a file of the same name at the final path, unrelated to the download, does not stand for the data
        // in the folder this server cannot map. Before, finding it let the client delete the unchecked partial file.
        var decoyInc = DataPath(hashInc, fixtureInc);
        Directory.CreateDirectory(Path.GetDirectoryName(decoyInc)!);
        await File.WriteAllBytesAsync(decoyInc, new byte[4096]);
        Assert(Links(decoyInc) == 1, "An unrelated single-linked file has the download's name at its final path");
        await ExpectAsync(admin.SendAsync(Remove(waitingInc.Id, new { removeFromClient = true, deleteFiles = true })), 409, "delete_not_allowed",
            "A same-named file at the final path does not let a partial file in an unmapped incomplete folder be deleted");
        Assert(transmission.Torrents.ContainsKey(hashInc) && File.Exists(unmappedInc) && File.Exists(decoyInc) &&
            transmission.RemoveDeletedData.Count == incDeletesBefore,
            "The refused removal kept the torrent, the partial file in the unmapped folder and the unrelated file");

        // Astra re-review 3, P1 1: Transmission reports a torrent complete before it has moved its files out of the incomplete
        // folder. Finished but not yet moved, the file is still in the folder this server cannot map, under its own name, and the
        // unrelated file is at the final path. Before, completion was taken to mean the data had left the incomplete folder, and
        // the client was asked to delete the unchecked file.
        var heldFileInc = heldInc.Files[0];
        var partialBytesInc = heldFileInc.Completed;
        heldFileInc.Completed = heldFileInc.Length;
        var finishedInc = transmission.DataPath(heldInc, heldFileInc);
        File.Move(unmappedInc, finishedInc);
        Assert(finishedInc != unmappedInc && finishedInc.StartsWith(Path.GetDirectoryName(unmappedInc)! + "/", StringComparison.Ordinal),
            "The finished file is still in the unmapped incomplete folder, under its own name: " + finishedInc);
        await ExpectAsync(admin.SendAsync(Remove(waitingInc.Id, new { removeFromClient = true, deleteFiles = true })), 409, "delete_not_allowed",
            "A finished torrent whose incomplete folder this server cannot map is never deleted");
        Assert(transmission.Torrents.ContainsKey(hashInc) && File.Exists(finishedInc) && File.Exists(decoyInc) &&
            transmission.RemoveDeletedData.Count == incDeletesBefore,
            "The refused removal kept the torrent, the finished file in the unmapped folder and the unrelated file");
        File.Move(finishedInc, unmappedInc);
        heldFileInc.Completed = partialBytesInc;
        File.Delete(decoyInc);

        // Back in the mapped incomplete folder with no other name, the client deletes the partial file where it is.
        File.Move(unmappedInc, partInc);
        transmission.SessionIncompleteDir = "/data/torrents/jfmod/.incomplete";
        var removedInc = await ReadAsync(await admin.SendAsync(Remove(waitingInc.Id, new { removeFromClient = true, deleteFiles = true })),
            200, "Remove a download kept in the incomplete folder and delete its files");
        Assert(removedInc.GetProperty("state").GetString() == "cancelled" && !transmission.Torrents.ContainsKey(hashInc) && !File.Exists(partInc) &&
            transmission.RemoveDeletedData.Skip(incDeletesBefore).SequenceEqual([true]),
            $"The client forgot the torrent and deleted its partial file in the incomplete folder: torrent {transmission.Torrents.ContainsKey(hashInc)}, " +
            $"file {File.Exists(partInc)}");
        await using (var database = new ModDbContext(dbPath))
        {
            var operation = await database.ImportOperations.AsNoTracking().SingleAsync(value => value.Id == waitingInc.Id);
            Assert(operation.CleanupManifest?.Contains(".incomplete/", StringComparison.Ordinal) == true &&
                operation.CleanupManifest.Contains(".part", StringComparison.Ordinal),
                "The removal recorded the partial file in the incomplete folder as what the client was asked to delete: " + operation.CleanupManifest);
        }

        transmission.SessionIncompleteDir = null;
        transmission.RenamePartialFiles = false;
    }

    /// <summary>A queue row's <c>canDeleteFiles</c>; null when the row has none.</summary>
    internal static bool? CanDelete(JsonElement row) =>
        row.TryGetProperty("canDeleteFiles", out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;
}

using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JellyfinMod.Data;
using JellyfinMod.Services;
using JellyfinMod.Services.Import;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// An administrator may remove what still seeds (ds.t31; user, 2026-12-23), through the real host, SQLite, files with hardlinks and
/// the Transmission boundary: the Free Up Space page's delete ends the torrent with its copy, only when nothing else uses it and
/// it was confirmed, and the Queue may delete a seeding row's download once the library has none of it.
/// </summary>
internal static partial class Phase5
{
    private static async Task SeedingRemovalAsync(Func<Task> tick, HttpClient admin, World world, string dbPath, Dictionary<string, Guid> ids,
        TorznabBoundary torznab, TransmissionBoundary transmission, UnixFileInspector inspector, PluginHost host)
    {
        uint Links(string path) => inspector.TryInspect(path, out var file) ? file.HardlinkCount : 0;
        async Task<int> LnAsync(params string[] arguments)
        {
            using var link = Process.Start("ln", arguments)!;
            await link.WaitForExitAsync();
            return link.ExitCode;
        }

        // A movie imported from its own torrent, seeding: the binding, the seeding copy and the torrent.
        async Task<(Guid EntryId, EntryBinding Binding, ImportOperation Import, string Hash)> MovieAsync(string key, int number)
        {
            var title = $"Seeding {key} Movie";
            await using (var database = new ModDbContext(dbPath))
            {
                AddEntry(database, ids, "seed" + key, "movie", number, title, 2021, $"tt0000{number}", null, world.Movies.Id);
                await database.SaveChangesAsync();
            }

            var release = title.Replace(' ', '.') + ".2021.1080p.WEB-DL-GRP";
            var fixture = TorrentFixture.Single(release + ".mkv", Size);
            torznab.Torrents["seed" + key] = fixture.Bytes;
            transmission.Register(fixture);
            lock (torznab.MovieItems)
                torznab.MovieItems.Add(new(release, "guid-seed" + key, torznab.Download("seed" + key), Size, 25, new() { ["imdbid"] = $"0000{number}" }));
            var (grab, hash) = await GrabAsync(admin, ids["seed" + key], null, fixture);
            transmission.Progress(hash, 1.0);
            var import = await CompleteAsync(dbPath, grab, tick);
            await using var bound = new ModDbContext(dbPath);
            var binding = await bound.EntryBindings.AsNoTracking().SingleAsync(value => value.Id == import.BindingId);
            Assert(Links(binding.MediaPath!) == 2 && Links(import.SourceLocalPath!) == 2, $"{title} is one file under two names");
            return (ids["seed" + key], binding, import, hash);
        }

        // As GET /DiskSpace/Titles names what was shown, which this host cannot answer (it has no Jellyfin database): the file, whether no
        // other copy stays, and the torrent that goes with it: its files, their content and what was known of its goal.
        static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        string Torrent(string goal, params string?[] data) => Hash(goal + string.Concat(data.Where(path => path is not null && File.Exists(path))
            .Select(path => inspector.TryInspect(path!, out var file) ? "\n" + file.CanonicalPath + "\0" + file.PhysicalIdentity + "\0" + file.ContentStamp : "").Order(StringComparer.Ordinal)));
        var watchedOnly = false;
        async Task<(int Status, JsonElement Body)> DeleteAsync(Guid entryId, bool endsSeeding, bool last, params (Guid Id, string? Path, string? Fingerprint, string? Torrent)[] files)
        {
            var bindingIds = files.Select(file => file.Id).ToArray();
            await using var bound = new ModDbContext(dbPath);
            var episodeOf = await bound.EpisodeBindings.AsNoTracking().Where(value => bindingIds.Contains(value.Id)).ToDictionaryAsync(value => value.Id, value => "\0" + value.EpisodeId.ToString("N"));
            using var response = await admin.PostAsJsonAsync($"/JellyfinMod/Entries/{entryId}/Versions/Delete",
                new
                {
                    watchedOnly,
                    files = files.Select(file => new
                    {
                        bindingId = file.Id, confirm = $"{Hash(file.Path + "\0" + file.Fingerprint + episodeOf.GetValueOrDefault(file.Id))}.{(last ? "last" : "more")}.{file.Torrent}", endsSeeding
                    })
                });
            return ((int)response.StatusCode, Json.Parse(await response.Content.ReadAsStringAsync()));
        }

        Task<(int Status, JsonElement Body)> DeleteMovieAsync((Guid EntryId, EntryBinding Binding, ImportOperation Import, string Hash) movie, bool endsSeeding,
            string? torrent = null, bool last = true) => DeleteAsync(movie.EntryId, endsSeeding, last, (movie.Binding.Id, movie.Binding.MediaPath, movie.Binding.FileFingerprint,
                torrent ?? Torrent("before", movie.Import.SourceLocalPath)));
        static string? Reason(JsonElement body, string name = "reason") => body.GetProperty(name).GetString();
        void Untouched((Guid EntryId, EntryBinding Binding, ImportOperation Import, string Hash) movie, string when) =>
            Assert(File.Exists(movie.Binding.MediaPath) && File.Exists(movie.Import.SourceLocalPath) && transmission.Torrents.ContainsKey(movie.Hash), when + ": nothing changed");
        async Task<HttpResponseMessage> QueueRemoveAsync(Guid importId) => await admin.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/JellyfinMod/Queue/{importId}")
            { Content = JsonContent.Create(new { removeFromClient = true, deleteFiles = true }) });
        async Task<JsonElement> QueueRowAsync(Guid importId) => Row(Json.Parse(await admin.GetStringAsync("/JellyfinMod/Queue")), importId);

        // ---------------- Confirmed, the torrent goes with its copy, long before its seeding goal.
        var ended = await MovieAsync("Ended", 151);
        var (status, body) = await DeleteMovieAsync(ended, true);
        Assert(status == 200 && !File.Exists(ended.Binding.MediaPath) && !File.Exists(ended.Import.SourceLocalPath) && !transmission.Torrents.ContainsKey(ended.Hash) &&
            transmission.RemoveDeletedData.Last() && body.GetProperty("seedingBytesReleased").GetInt64() == Size && Reason(body, "seedingReason") is null,
            $"The library file, its torrent and its copy are gone, and what that freed is said: {status} {body}");
        await using (var database = new ModDbContext(dbPath))
        {
            var seed = await database.SeedReleaseOperations.AsNoTracking().SingleAsync(value => value.ImportOperationId == ended.Import.Id);
            var import = await database.ImportOperations.AsNoTracking().SingleAsync(value => value.Id == ended.Import.Id);
            Assert(seed.State == SeedReleaseStates.Cancelled && import.CleanupManifest?.Contains(Path.GetFileName(ended.Import.SourceLocalPath!), StringComparison.Ordinal) == true &&
                await database.History.AnyAsync(value => value.EntryId == ended.EntryId && value.EventType == "queue_removed"),
                $"The release ended, what the client was asked to delete is recorded, and the history says it: {seed.State} {import.CleanupManifest}");
        }

        // ---------------- Not confirmed, the copy stays and seeds on; that is also what a stop between the library's delete and the
        // client's leaves. Then the Queue may delete it, since the library has none of it.
        var left = await MovieAsync("Left", 152);
        using (var refused = await QueueRemoveAsync(left.Import.Id))
        {
            var why = await refused.Content.ReadAsStringAsync();
            Assert((int)refused.StatusCode == 409 && why.Contains("delete_not_allowed", StringComparison.Ordinal) &&
                why.Contains("already in your library", StringComparison.Ordinal), "The Queue deletes nothing the library uses, and says that is why: " + why);
        }

        Assert(CanDelete(await QueueRowAsync(left.Import.Id)) == false, "The row says so while the library uses it");
        (status, body) = await DeleteMovieAsync(left, false);
        Assert(status == 200 && !File.Exists(left.Binding.MediaPath) && File.Exists(left.Import.SourceLocalPath) && transmission.Torrents.ContainsKey(left.Hash) &&
            body.GetProperty("seedingBytesReleased").GetInt64() == 0, $"Without the word the torrent and its copy are left alone: {status} {body}");
        var row = await QueueRowAsync(left.Import.Id);
        Assert(row.GetProperty("state").GetString() == "seeding" && CanDelete(row) == true, "The seeding row without a library file may be deleted: " + row);
        await ReadAsync(await QueueRemoveAsync(left.Import.Id), 200, "The Queue deletes a seeding download whose library file is gone");
        Assert(!File.Exists(left.Import.SourceLocalPath) && !transmission.Torrents.ContainsKey(left.Hash), "Its copy is gone from the disk and the client");

        // ---------------- The client does not answer: refused before anything goes. It stops answering later: the library file is gone,
        // the copy is said to be there, and the Queue removes it when the client is back.
        var down = await MovieAsync("Down", 153);
        transmission.Offline = true;
        (status, body) = await DeleteMovieAsync(down, true);
        transmission.Offline = false;
        Assert(status == 409 && Reason(body) == "client_unreachable", $"A client that is down refuses: {status} {body}");
        Untouched(down, "The client was down");
        transmission.FailRemoves = 1;
        (status, body) = await DeleteMovieAsync(down, true);
        Assert(status == 200 && Reason(body, "seedingReason") == "client_unreachable" && body.GetProperty("seedingBytesReleased").GetInt64() == 0 &&
            !File.Exists(down.Binding.MediaPath) && File.Exists(down.Import.SourceLocalPath) && transmission.Torrents.ContainsKey(down.Hash),
            $"A client that fails after the library file went leaves its copy, and that is said: {status} {body}");
        await ReadAsync(await QueueRemoveAsync(down.Import.Id), 200, "The Queue finishes it");
        Assert(!File.Exists(down.Import.SourceLocalPath), "The copy is gone then");

        // ---------------- What may not be deleted refuses first, and goes on seeding when only the library file is removed.
        var guarded = await MovieAsync("Guarded", 154);
        var labels = transmission.Torrents[guarded.Hash].Labels.ToArray();
        transmission.Torrents[guarded.Hash].Labels.Clear();
        (status, body) = await DeleteMovieAsync(guarded, true);
        Assert(status == 409 && Reason(body) == "seeding_copy_stays", $"A torrent without JellyfinMod's label is not ours: {status} {body}");
        Untouched(guarded, "Not ours");
        transmission.Torrents[guarded.Hash].Labels.AddRange(labels);

        var second = Path.Combine(world.Folder, "seeding-second-name.mkv");
        Assert(await LnAsync(guarded.Import.SourceLocalPath!, second) == 0 && Links(second) == 3, "The copy has a third name");
        (status, body) = await DeleteMovieAsync(guarded, true);
        Assert(status == 409 && Reason(body) == "seeding_copy_stays", $"A copy with another name elsewhere stays: {status} {body}");
        Untouched(guarded, "Another hardlink");
        File.Delete(second);

        // Another torrent of the client keeps its data in the same file: one name on the disk, so nothing there tells (Astra review of ip.48, P1 6).
        var ours = transmission.Torrents[guarded.Hash];
        var cross = new string('c', 40);
        transmission.Torrents[cross] = new HeldTorrent { Hash = cross, Name = ours.Name, DownloadDir = ours.DownloadDir, Labels = [],
            Files = ours.Files.Select(file => new HeldFile { Name = file.Name, Length = file.Length }).ToList() };
        (status, body) = await DeleteMovieAsync(guarded, true);
        Assert(status == 409 && Reason(body) == "seeding_copy_stays", $"A copy another torrent seeds stays: {status} {body}");
        Untouched(guarded, "Another torrent seeds the same file");
        transmission.Torrents.TryRemove(cross, out _);

        // The other torrent's file is a link to this one, under a name of its own (Astra review of ip.50, P1 3).
        var root = Path.GetDirectoryName(guarded.Import.SourceLocalPath!)!;
        var alias = Path.Combine(root, "seeding-alias.mkv");
        File.CreateSymbolicLink(alias, guarded.Import.SourceLocalPath!);
        var length = ours.Files.Max(file => file.Length);
        void Other(string directory, string name) => transmission.Torrents[cross] = new HeldTorrent { Hash = cross, Name = name, DownloadDir = directory, Labels = [],
            Files = [new HeldFile { Name = name, Length = length, Completed = length }] };
        Other(ours.DownloadDir, Path.GetRelativePath(transmission.Local(ours.DownloadDir), alias));
        (status, body) = await DeleteMovieAsync(guarded, true);
        Assert(status == 409 && Reason(body) == "seeding_copy_stays", $"A copy another torrent reaches through a link stays: {status} {body}");
        Untouched(guarded, "Another torrent links to it");
        File.Delete(alias);
        // Both name the same file through a folder that is a link, and expect different sizes of it (Astra's last review of ip.50, P1 1).
        Assert(inspector.TryInspect(guarded.Binding.MediaPath!, out var library), "The library file is read");
        async Task<string> VerdictAsync() => (await host.Service<JellyfinMod.Services.Import.DownloadRemoval>()
            .JudgeAsync(world.Admin, [library], TimeSpan.Zero, true, CancellationToken.None)).Single().Verdict;
        var (kept, linkedFolder) = (ours.DownloadDir, transmission.Local(ours.DownloadDir) + "-linked");
        Directory.CreateSymbolicLink(linkedFolder, transmission.Local(kept));
        ours.DownloadDir = kept + "-linked";
        transmission.Torrents.TryRemove(cross, out _);
        var single = await VerdictAsync();
        length++;
        Other(ours.DownloadDir, ours.Files.MaxBy(file => file.Length)!.Name);
        var together = await VerdictAsync();
        Assert(single == "ends" && together == "stays", $"A file two torrents name with different sizes stays: {single} {together}");
        length--;
        ours.DownloadDir = kept;
        Directory.Delete(linkedFolder);
        // A small file many torrents have says nothing at a place nobody can look at; one of the main file's size may be this one.
        length--;
        Other("/somewhere/not/mapped", "unseen.txt");
        Assert(await VerdictAsync() == "ends", "Another torrent's unseen file of another size keeps nothing");
        length++;
        Other("/somewhere/not/mapped", "unseen.mkv");
        (status, body) = await DeleteMovieAsync(guarded, true);
        Assert(status == 409 && Reason(body) == "seeding_copy_stays", $"A copy that may be another torrent's stays: {status} {body}");
        Untouched(guarded, "Another torrent's file cannot be looked at");
        transmission.Torrents.TryRemove(cross, out _);

        // A Jellyfin item that is a link to the copy, and a copy that is itself a link into the library.
        var linkFolder = Path.Combine(world.Folder, "seeding-links", "Linked Film (2018)");
        Directory.CreateDirectory(linkFolder);
        var linked = Path.Combine(linkFolder, "Linked Film (2018).mkv");
        File.CreateSymbolicLink(linked, guarded.Import.SourceLocalPath!);
        var item = world.Native.AddMovie(world.Movies, linked);
        (status, body) = await DeleteMovieAsync(guarded, true);
        Assert(status == 409 && Reason(body) == "seeding_copy_stays", $"A copy a library item reaches through a link stays: {status} {body}");
        Untouched(guarded, "A library item links to it");
        world.Native.Forget(item);
        Directory.Delete(Path.Combine(world.Folder, "seeding-links"), true);

        var inside = Path.Combine(world.Movies.Location, "seeding-inside.mkv");
        File.Move(guarded.Import.SourceLocalPath!, inside);
        File.CreateSymbolicLink(guarded.Import.SourceLocalPath!, inside);
        (status, body) = await DeleteMovieAsync(guarded, true);
        Assert(status == 409 && Reason(body) == "seeding_copy_stays" && File.Exists(inside), $"A copy that is a link into a library stays: {status} {body}");
        File.Delete(guarded.Import.SourceLocalPath!);
        File.Move(inside, guarded.Import.SourceLocalPath!);
        Untouched(guarded, "Its copy was a link into a library");

        // ---------------- Playing now: refused, and the torrent with it.
        world.Native.Playing[guarded.Binding.JellyfinItemId] = true;
        (status, body) = await DeleteMovieAsync(guarded, true);
        world.Native.Playing.TryRemove(guarded.Binding.JellyfinItemId, out _);
        Assert(status == 409 && Reason(body) == "active_session", $"A film that plays stays: {status} {body}");
        Untouched(guarded, "Playing");

        // ---------------- Something links to the copy between the library's delete and the client's: checked again, it stays.
        transmission.AfterGet = hashes =>
        {
            if (File.Exists(guarded.Binding.MediaPath) || File.Exists(second)) return Task.CompletedTask;
            return LnAsync(guarded.Import.SourceLocalPath!, second);
        };
        (status, body) = await DeleteMovieAsync(guarded, true);
        transmission.AfterGet = null;
        Assert(status == 200 && Reason(body, "seedingReason") == "delete_not_allowed" && File.Exists(second) && File.Exists(guarded.Import.SourceLocalPath) &&
            transmission.Torrents.ContainsKey(guarded.Hash), $"The checks are made again before the client is asked: {status} {body}");
        File.Delete(second);
        await ReadAsync(await QueueRemoveAsync(guarded.Import.Id), 200, "The Queue removes it then");

        // ---------------- The same torrent on another client, pointed at these very files before it imported them: its release names the same
        // file, and neither way in deletes what it still seeds, nor what an import of it waits for (fifth review, P1 1).
        var twice = await MovieAsync("Twice", 163);
        var (elsewhere, otherClient) = (Guid.NewGuid(), Guid.NewGuid());
        await using (var database = new ModDbContext(dbPath))
        {
            var seed = await database.SeedReleaseOperations.AsNoTracking().SingleAsync(value => value.ImportOperationId == twice.Import.Id);
            database.ImportOperations.Add(new ImportOperation { Id = elsewhere, GrabId = guarded.Import.GrabId, EntryId = twice.EntryId, TargetLibraryId = world.Movies.Id,
                DownloadClientId = otherClient, InfoHash = twice.Hash, ReleaseTitle = twice.Import.ReleaseTitle, Intent = "acquire", State = ImportStates.Completed,
                CreatedAt = seed.PreparedAt, UpdatedAt = seed.PreparedAt });
            database.SeedReleaseOperations.Add(new SeedReleaseOperation { ImportOperationId = elsewhere, GrabId = guarded.Import.GrabId, EntryId = twice.EntryId,
                InfoHash = twice.Hash, DownloadClientId = otherClient, State = SeedReleaseStates.Waiting, SeedingPath = seed.SeedingPath,
                LibraryPath = seed.LibraryPath + ".removed", SeedingPhysicalIdentity = seed.SeedingPhysicalIdentity, SourceLogicalBytes = seed.SourceLogicalBytes,
                PreparedAt = seed.PreparedAt, UpdatedAt = seed.PreparedAt });
            await database.SaveChangesAsync();
        }

        (status, body) = await DeleteMovieAsync(twice, true);
        Assert(status == 409 && Reason(body) == "seeding_copy_stays", $"C5: a download another client seeds too stays: {status} {body}");
        Untouched(twice, "C5: another client seeds it");
        (status, body) = await DeleteMovieAsync(twice, false);
        Assert(status == 200 && File.Exists(twice.Import.SourceLocalPath), $"C5: its library file alone goes: {status} {body}");
        async Task QueueRefusesAsync(string when)
        {
            using var refused = await QueueRemoveAsync(twice.Import.Id);
            var why = await refused.Content.ReadAsStringAsync();
            Assert((int)refused.StatusCode == 409 && why.Contains("delete_not_allowed", StringComparison.Ordinal) && why.Contains("Another download client", StringComparison.Ordinal) &&
                File.Exists(twice.Import.SourceLocalPath) && transmission.Torrents.ContainsKey(twice.Hash), $"C5: the Queue keeps it while {when}: {(int)refused.StatusCode} {why}");
        }

        await QueueRefusesAsync("another client seeds it");
        await using (var database = new ModDbContext(dbPath))
        {
            await database.SeedReleaseOperations.Where(value => value.ImportOperationId == elsewhere).ExecuteDeleteAsync();
            await database.ImportOperations.Where(value => value.Id == elsewhere).ExecuteUpdateAsync(set => set.SetProperty(value => value.State, ImportStates.Waiting));
        }

        await QueueRefusesAsync("another client still imports it");
        await ReadAsync(await admin.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/JellyfinMod/Queue/{twice.Import.Id}")
            { Content = JsonContent.Create(new { removeFromClient = true }) }), 200, "C5: it is removed with its files kept");
        Assert(File.Exists(twice.Import.SourceLocalPath) && !transmission.Torrents.ContainsKey(twice.Hash), "C5: and they are");
        await using (var database = new ModDbContext(dbPath)) await database.ImportOperations.Where(value => value.Id == elsewhere).ExecuteDeleteAsync();
        File.Delete(twice.Import.SourceLocalPath!);

        // ---------------- The client confirms and leaves the file (its folder is not its own to write): nothing is said to be freed.
        var stuck = await MovieAsync("Stuck", 155);
        var folder = transmission.Torrents[stuck.Hash].DownloadDir;
        transmission.OnRemove = _ =>
        {
            transmission.Torrents[stuck.Hash].DownloadDir = folder + "-elsewhere";
            return Task.CompletedTask;
        };
        (status, body) = await DeleteMovieAsync(stuck, true);
        transmission.OnRemove = null;
        Assert(status == 200 && !transmission.Torrents.ContainsKey(stuck.Hash) && File.Exists(stuck.Import.SourceLocalPath) &&
            body.GetProperty("seedingBytesReleased").GetInt64() == 0 && Reason(body, "seedingReason") == "copy_left",
            $"A copy the client left behind is not counted as freed, and is said: {status} {body}");
        await using (var database = new ModDbContext(dbPath))
            Assert((await database.History.AsNoTracking().SingleAsync(value => value.EntryId == stuck.EntryId && value.EventType == "queue_removed")).Summary!
                .StartsWith("Removed from the queue and from the download client, which left downloaded files on the disk: ", StringComparison.Ordinal), "The history says they were left");
        File.Delete(stuck.Import.SourceLocalPath!);

        // ---------------- The library file is removed but not deleted yet, since Jellyfin keeps its item: the torrent is not touched.
        var held = await MovieAsync("Held", 156);
        world.Native.Undeletable.Add(held.Binding.JellyfinItemId);
        (status, body) = await DeleteMovieAsync(held, true);
        world.Native.Undeletable.Remove(held.Binding.JellyfinItemId);
        Assert(status == 409 && Reason(body) == "reclaimed_native_cleanup_failed" && Reason(body, "seedingReason") == "library_file_waits" &&
            transmission.Torrents.ContainsKey(held.Hash) && File.Exists(held.Import.SourceLocalPath), $"A file that waits in the quarantine keeps its torrent: {status} {body}");

        // ---------------- A season whose episodes each came from their own torrent stops at one that plays: the ones before it ended.
        await using (var database = new ModDbContext(dbPath))
        {
            AddEntry(database, ids, "seedSingles", "series", 252, "Singles Show", 2023, null, 352, world.Tv.Id);
            for (var number = 1; number <= 3; number++)
            {
                var episode = new Episode { EntryId = ids["seedSingles"], TmdbId = 25200 + number, SeasonNumber = 1, EpisodeNumber = number, Title = "Episode " + number,
                    RuntimeMinutes = 45, AirDate = new DateTime(2023, 1, number, 0, 0, 0, DateTimeKind.Utc) };
                database.Episodes.Add(episode);
                ids["seedSingles" + number] = episode.Id;
            }

            await database.SaveChangesAsync();
        }

        var singles = new List<(EpisodeBinding Binding, ImportOperation Import, string Hash)>();
        for (var number = 1; number <= 3; number++)
        {
            var key = "seedSingles" + number;
            var release = $"Singles.Show.S01E0{number}.1080p.WEB-DL-GRP";
            var fixture = TorrentFixture.Single(release + ".mkv", Size);
            torznab.Torrents[key] = fixture.Bytes;
            transmission.Register(fixture);
            lock (torznab.TvItems)
                torznab.TvItems.Add(new(release, "guid-" + key, torznab.Download(key), Size, 25, new() { ["tvdbid"] = "352" }));
            var (grab, hash) = await GrabAsync(admin, ids["seedSingles"], ids[key], fixture);
            transmission.Progress(hash, 1.0);
            var import = await CompleteAsync(dbPath, grab, tick);
            await using var bound = new ModDbContext(dbPath);
            singles.Add((await bound.EpisodeBindings.AsNoTracking().SingleAsync(value => value.Id == import.BindingId), import, hash));
        }

        world.Native.Playing[singles[2].Binding.JellyfinItemId] = true;
        // Only the final checks ask for one torrent alone; the monitor asks for all it follows.
        var (walks, alone) = (world.Native.WholeReads, 0);
        transmission.AfterGet = hashes =>
        {
            if (hashes?.Count == 1 && singles.Any(single => hashes.Contains(single.Hash))) alone++;
            return Task.CompletedTask;
        };
        (status, body) = await DeleteAsync(ids["seedSingles"], true, true, singles.Select(single => (single.Binding.Id, single.Binding.MediaPath, single.Binding.FileFingerprint,
            (string?)Torrent("before", single.Import.SourceLocalPath))).ToArray());
        world.Native.Playing.TryRemove(singles[2].Binding.JellyfinItemId, out _);
        transmission.AfterGet = null;
        Assert(world.Native.WholeReads - walks == 1 && alone == 2, $"7: one walk of the library for the whole removal, and each torrent read live before it goes: {world.Native.WholeReads - walks} {alone}");
        Assert(status == 409 && Reason(body) == "active_session" && body.GetProperty("seedingBytesReleased").GetInt64() == 2 * Size && Reason(body, "seedingReason") is null &&
            singles.Take(2).All(single => !transmission.Torrents.ContainsKey(single.Hash) && !File.Exists(single.Import.SourceLocalPath) && !File.Exists(single.Binding.MediaPath)) &&
            transmission.Torrents.ContainsKey(singles[2].Hash) && File.Exists(singles[2].Import.SourceLocalPath) && File.Exists(singles[2].Binding.MediaPath),
            $"Each finished episode's torrent goes, and the one that plays seeds on: {status} {body}");

        // Remove Watched Episodes ends a torrent that holds nothing else (user, 2026-12-28), as confirmed.
        await using (var database = new ModDbContext(dbPath))
            await database.EpisodeBindings.Where(value => value.Id == singles[2].Binding.Id).ExecuteUpdateAsync(set => set.SetProperty(value => value.IdentityUnverified, false));
        var seenKey = (world.Admin.Id, singles[2].Binding.JellyfinItemId);
        world.Native.UserData[seenKey] = new MediaBrowser.Controller.Entities.UserItemData { Key = singles[2].Binding.JellyfinItemId.ToString("N"), Played = true };
        watchedOnly = true;
        (status, body) = await DeleteAsync(ids["seedSingles"], true, true, (singles[2].Binding.Id, singles[2].Binding.MediaPath, singles[2].Binding.FileFingerprint,
            Torrent("before", singles[2].Import.SourceLocalPath)));
        watchedOnly = false;
        world.Native.UserData.TryRemove(seenKey, out _);
        Assert(status == 200 && !File.Exists(singles[2].Binding.MediaPath) && !transmission.Torrents.ContainsKey(singles[2].Hash) && !File.Exists(singles[2].Import.SourceLocalPath) &&
            body.GetProperty("seedingBytesReleased").GetInt64() == Size, $"The watched episode's own torrent goes with it: {status} {body}");

        await ConfirmedRemovalAsync();
        await WatchedPackAsync(tick, admin, world, dbPath, ids, torznab, transmission, inspector, host);
        await SeedingPackAsync(tick, admin, world, dbPath, ids, torznab, transmission, DeleteAsync, data => Torrent("before", data), QueueRemoveAsync, QueueRowAsync);
        SeedingRemovalPassed();
        return;

        // The Codex review of 2026-12-23: only what was confirmed goes, checked again before each step that cannot be undone.
        async Task ConfirmedRemovalAsync()
        {
            // Acts once at the first reading of the sessions after `when` holds: inside the removal of the library files.
            async Task<(int Status, JsonElement Body)> DuringAsync(Func<bool> when, Action act, Func<Task<(int Status, JsonElement Body)>> request)
            {
                var acted = false;
                world.Native.SessionsRead = () =>
                {
                    if (acted || !Environment.StackTrace.Contains(nameof(RetentionExecutor.DeleteVersionsAsync), StringComparison.Ordinal) || !when()) return;
                    acted = true;
                    act();
                };
                try
                {
                    var answer = await request();
                    Assert(acted, "The change came while the files were being removed");
                    return answer;
                }
                finally
                {
                    world.Native.SessionsRead = null;
                }
            }

            void Swap(string path)
            {
                File.WriteAllText(path + ".new", "another file, never shown");
                File.Move(path + ".new", path, true);
            }

            // ---------------- The download was replaced after it was shown (finding 1): nothing goes. Replaced after the library file went:
            // the new file stays, and that is said.
            var swapped = await MovieAsync("Swapped", 157);
            var source = swapped.Import.SourceLocalPath!;
            var shown = Torrent("before", source);
            File.Move(source, source + ".kept");
            File.WriteAllText(source, "another file, never shown");
            var (state, answer) = await DeleteMovieAsync(swapped, true, shown);
            Assert(state == 409 && File.Exists(source) && File.Exists(swapped.Binding.MediaPath) && transmission.Torrents.ContainsKey(swapped.Hash),
                $"1: a download replaced after it was shown stays, and nothing goes: {state} {answer}");
            File.Delete(source);
            File.Move(source + ".kept", source);
            (state, answer) = await DuringAsync(() => !File.Exists(swapped.Binding.MediaPath), () => Swap(source), () => DeleteMovieAsync(swapped, true, shown));
            Assert(state == 200 && File.Exists(source) && transmission.Torrents.ContainsKey(swapped.Hash) && Reason(answer, "seedingReason") == "delete_not_allowed" &&
                answer.GetProperty("seedingBytesReleased").GetInt64() == 0, $"1: one replaced while the library file went stays too: {state} {answer}");
            // Nor does the Queue delete it: the torrent no longer holds the file its release seeds (second review, P1 1).
            using (var other = await QueueRemoveAsync(swapped.Import.Id))
                Assert((int)other.StatusCode == 409 && File.Exists(source) && transmission.Torrents.ContainsKey(swapped.Hash), $"R1: the Queue keeps a download whose file is another one: {(int)other.StatusCode}");
            await ReadAsync(await admin.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/JellyfinMod/Queue/{swapped.Import.Id}")
                { Content = JsonContent.Create(new { removeFromClient = true }) }), 200, "It lets go of the torrent and keeps its files");
            File.Delete(source);

            // ---------------- The goal was met when shown and when pressed, and the client asks for more while the library file goes (second
            // review, P2 2). Nothing else releases it meanwhile.
            var raised = await MovieAsync("Raised", 161);
            bool releasing;
            await using (var database = new ModDbContext(dbPath))
            {
                var settings = await database.AcquisitionSettings.SingleAsync();
                (releasing, settings.SeedReleaseEnabled) = (settings.SeedReleaseEnabled, false);
                await database.SaveChangesAsync();
            }

            transmission.Torrents[raised.Hash].UploadRatio = 5;
            (state, answer) = await DuringAsync(() => !File.Exists(raised.Binding.MediaPath), () => (transmission.Torrents[raised.Hash].SeedRatioMode, transmission.Torrents[raised.Hash].SeedRatioLimit) = (1, 10),
                () => DeleteMovieAsync(raised, true, Torrent("met", raised.Import.SourceLocalPath)));
            Assert(state == 200 && Reason(answer, "seedingReason") == "confirmation_changed" && File.Exists(raised.Import.SourceLocalPath) && transmission.Torrents.ContainsKey(raised.Hash),
                $"R2: a goal raised meanwhile keeps the torrent: {state} {answer}");
            await using (var database = new ModDbContext(dbPath))
                await database.AcquisitionSettings.ExecuteUpdateAsync(set => set.SetProperty(value => value.SeedReleaseEnabled, releasing));

            // ---------------- The client confirms and leaves the file, and the caller leaves meanwhile (second review, P2 4 and 5): the queue is
            // changed at once and nothing else waits, the history claims nothing yet, and then says what was seen.
            transmission.OnRemove = _ =>
            {
                transmission.Torrents[raised.Hash].DownloadDir += "-elsewhere";
                return Task.CompletedTask;
            };
            using (var leaving = new CancellationTokenSource())
            {
                var asked = admin.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/JellyfinMod/Queue/{raised.Import.Id}")
                    { Content = JsonContent.Create(new { removeFromClient = true, deleteFiles = true, blocklist = true }) }, leaving.Token);
                await WaitAsync(async () => await Task.FromResult(!transmission.Torrents.ContainsKey(raised.Hash) ? true : (bool?)null), "The client let go of the torrent");
                transmission.OnRemove = null;
                await Task.Delay(1000);
                var free = Stopwatch.StartNew();
                await ExpectAsync(QueueRemoveAsync(swapped.Import.Id), 409, "not_in_queue", "Another Queue action is answered");
                Assert(free.Elapsed < TimeSpan.FromSeconds(4), $"R4: nothing else waits for the client's files to go: {free.Elapsed.TotalSeconds:F1} s");
                await using (var database = new ModDbContext(dbPath))
                    Assert((await database.History.AsNoTracking().SingleAsync(value => value.EntryId == raised.EntryId && value.EventType == "queue_removed")) is { } meanwhile &&
                        meanwhile.Summary!.Contains("which was asked to delete its downloaded files", StringComparison.Ordinal) && meanwhile.Data!.Contains("\"deleteFiles\":false", StringComparison.Ordinal) &&
                        await database.ReleaseBlocklist.AnyAsync(value => value.InfoHash == raised.Hash) &&
                        (await database.SeedReleaseOperations.AsNoTracking().SingleAsync(value => value.ImportOperationId == raised.Import.Id)).State == SeedReleaseStates.Cancelled,
                        "R5: the queue, the blocklist and what was asked are saved before the wait");
                await leaving.CancelAsync();
                await ThrowsAsync(asked);
            }

            await WaitAsync(async () =>
            {
                await using var database = new ModDbContext(dbPath);
                return (await database.History.AsNoTracking().SingleAsync(value => value.EntryId == raised.EntryId && value.EventType == "queue_removed")).Summary!
                    .Contains("which left downloaded files on the disk", StringComparison.Ordinal) ? true : (bool?)null;
            }, "R5: what was seen is recorded although the caller left");
            File.Delete(raised.Import.SourceLocalPath!);
            static async Task ThrowsAsync(Task<HttpResponseMessage> request)
            {
                try
                {
                    (await request).Dispose();
                }
                catch (OperationCanceledException)
                {
                }
            }

            // ---------------- Shown while the client did not answer, or as past its goal, and it is not (finding 5): asked again.
            var goal = await MovieAsync("Goal", 158);
            foreach (var word in new[] { "unknown", "met" })
            {
                (state, answer) = await DeleteMovieAsync(goal, true, word == "met" ? Torrent("met", goal.Import.SourceLocalPath) : Torrent("unknown"));
                Assert(state == 409 && Reason(answer) == "confirmation_changed", $"5: a goal shown as {word} that is not met refuses: {state} {answer}");
                Untouched(goal, "5: the goal was shown as " + word);
            }

            // ---------------- The torrent left the client and its data moved while the library file went (finding 4): nothing is counted.
            var moved = goal.Import.SourceLocalPath + ".moved";
            (state, answer) = await DuringAsync(() => !File.Exists(goal.Binding.MediaPath), () =>
            {
                transmission.Torrents.TryRemove(goal.Hash, out _);
                File.Move(goal.Import.SourceLocalPath!, moved);
            }, () => DeleteMovieAsync(goal, true));
            Assert(state == 200 && File.Exists(moved) && answer.GetProperty("seedingBytesReleased").GetInt64() == 0 && Reason(answer, "seedingReason") == "torrent_gone",
                $"4: data somebody moved is not counted as freed: {state} {answer}");
            File.Delete(moved);

            // ---------------- A library item that is a link to the download appears while the library file goes: the removal's one reading of the
            // library sees the new item, and the download stays (finding 7).
            var shared = await MovieAsync("Shared", 160);
            var links = Path.Combine(world.Folder, "late-links", "Late Film (2018)");
            Directory.CreateDirectory(links);
            var late = Path.Combine(links, "Late Film (2018).mkv");
            MediaBrowser.Controller.Entities.BaseItem? lateItem = null;
            (state, answer) = await DuringAsync(() => !File.Exists(shared.Binding.MediaPath), () =>
            {
                File.CreateSymbolicLink(late, shared.Import.SourceLocalPath!);
                lateItem = world.Native.AddMovie(world.Movies, late);
            }, () => DeleteMovieAsync(shared, true));
            Assert(state == 200 && Reason(answer, "seedingReason") == "delete_not_allowed" && File.Exists(shared.Import.SourceLocalPath) && transmission.Torrents.ContainsKey(shared.Hash),
                $"7: a download a new library item reaches stays: {state} {answer}");
            world.Native.Forget(lateItem!);
            Directory.Delete(Path.GetDirectoryName(links)!, true);
            await ReadAsync(await QueueRemoveAsync(shared.Import.Id), 200, "The Queue removes it once nothing reaches it");

            // ---------------- The other copy the question counted on is gone (web finding 1), before the press and right before this one goes.
            var twin = await MovieAsync("Twin", 159);
            (state, answer) = await DeleteMovieAsync(twin, true, last: false);
            Assert(state == 409 && Reason(answer) == "confirmation_changed" && answer.GetProperty("files").GetArrayLength() == 0, $"W1: the last copy, shown as one of several, stays: {state} {answer}");
            Untouched(twin, "W1: the last copy");
            var further = Path.Combine(Path.GetDirectoryName(twin.Binding.MediaPath)!, "Seeding Twin Movie (2021) - second.mkv");
            File.WriteAllText(further, "a second copy");
            world.Native.AddMovie(world.Movies, further);
            var second = await WaitAsync(async () =>
            {
                await tick();
                await using var database = new ModDbContext(dbPath);
                return await database.EntryBindings.AsNoTracking().SingleOrDefaultAsync(value => value.EntryId == twin.EntryId && value.MediaPath == further && value.FileFingerprint != null);
            }, "The second copy is bound");
            (state, answer) = await DeleteMovieAsync(twin, true);
            Assert(state == 409 && Reason(answer) == "confirmation_changed", $"W1: a copy shown as the last one that is not refuses as well: {state} {answer}");
            Untouched(twin, "W1: two copies");
            (state, answer) = await DeleteAsync(twin.EntryId, false, false, (second.Id, second.MediaPath, second.FileFingerprint, null));
            Assert(state == 200 && !File.Exists(further) && File.Exists(twin.Binding.MediaPath), $"Shown as one of two, it goes: {state} {answer}");
            (state, answer) = await DeleteMovieAsync(twin, true);
            Assert(state == 200 && !transmission.Torrents.ContainsKey(twin.Hash), $"Shown as the last one, the other goes with its torrent: {state} {answer}");

            // ---------------- One of the season's episodes failed to import and is retried while the library files go (finding 3).
            await using (var database = new ModDbContext(dbPath))
            {
                AddEntry(database, ids, "seedRetry", "series", 253, "Retry Show", 2023, null, 353, world.Tv.Id);
                for (var number = 1; number <= 3; number++)
                {
                    var episode = new Episode { EntryId = ids["seedRetry"], TmdbId = 25300 + number, SeasonNumber = 1, EpisodeNumber = number, Title = "Episode " + number,
                        RuntimeMinutes = 45, AirDate = new DateTime(2023, 1, number, 0, 0, 0, DateTimeKind.Utc) };
                    database.Episodes.Add(episode);
                    ids["seedRetry" + number] = episode.Id;
                }

                await database.SaveChangesAsync();
            }

            const string RetryRelease = "Retry.Show.S01.1080p.WEB-DL-GRP";
            var pack = TorrentFixture.Multi(RetryRelease, ("Retry.Show.S01E01.1080p.WEB-DL-GRP.mkv", Size), ("Retry.Show.S01E02.1080p.WEB-DL-GRP.mkv", Size), ("Retry.Show.S01E03.1080p.WEB-DL-GRP.mkv", 2 * Size));
            torznab.Torrents["seedRetry"] = pack.Bytes;
            transmission.Register(pack);
            lock (torznab.TvItems)
                torznab.TvItems.Add(new(RetryRelease, "guid-seedRetry", torznab.Download("seedRetry"), pack.Files.Sum(file => file.Length), 25, new() { ["tvdbid"] = "353", ["season"] = "1" }));
            var search = Json.Parse(await admin.GetStringAsync($"/JellyfinMod/Releases?entryId={ids["seedRetry"]}&scope=season&seasonNumber=1"));
            var retryGrab = (await ReadAsync(await admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab", new
            {
                searchId = search.GetProperty("searchId").AsGuid(), idempotencyKey = "p5-" + Guid.NewGuid().ToString("N"), mode = "fill",
                releaseId = search.GetProperty("candidates").EnumerateArray().Single(value => value.GetProperty("rawTitle").GetString() == RetryRelease).GetProperty("releaseId").GetString()
            }), 202, "Administrator grabs the season")).GetProperty("id").AsGuid();
            await WaitAsync(async () => transmission.Torrents.ContainsKey(pack.InfoHash) ? true : await Task.FromResult((bool?)null), "The client has the season");
            async Task<List<ImportOperation>> ChildrenAsync()
            {
                await using var database = new ModDbContext(dbPath);
                return await database.ImportOperations.AsNoTracking().Where(value => value.GrabId == retryGrab).ToListAsync();
            }

            // Two episodes are in the library while the third still downloads, and its import failed.
            transmission.ProgressFile(pack.InfoHash, 0, 1.0);
            transmission.ProgressFile(pack.InfoHash, 1, 1.0);
            transmission.ProgressFile(pack.InfoHash, 2, 0.25);
            var children = await WaitAsync(async () =>
            {
                await tick();
                var all = await ChildrenAsync();
                return all.Count == 3 && all.Count(child => child.State == ImportStates.Completed) == 2 ? all : null;
            }, "Two of the season's episodes are imported");
            var failed = children.Single(child => child.State != ImportStates.Completed);
            async Task<long> ToDownloadAsync() =>
                Json.Parse(await admin.GetStringAsync("/JellyfinMod/Queue")).GetProperty("disk").GetProperty("toDownloadBytes").GetInt64();
            var fetching = await ToDownloadAsync();
            await using (var database = new ModDbContext(dbPath))
            {
                await database.ImportOperations.Where(value => value.Id == failed.Id).ExecuteUpdateAsync(set => set.SetProperty(value => value.State, ImportStates.Failed)
                    .SetProperty(value => value.Reason, ImportReasons.TargetMissing).SetProperty(value => value.OpenGrabKey, (string?)null).SetProperty(value => value.CompletedAt, DateTime.UtcNow));
                await database.GrabClaims.Where(claim => claim.GrabId == retryGrab).ExecuteUpdateAsync(set => set.SetProperty(claim => claim.ActiveKey, (string?)null));
                await database.GrabOperations.Where(value => value.Id == retryGrab).ExecuteUpdateAsync(set => set.SetProperty(value => value.ActiveTarget, (string?)null));
            }

            await tick();
            var after = await ToDownloadAsync();
            Assert(fetching == transmission.Torrents[pack.InfoHash].Left && after == fetching && after == 2 * Size - Size / 2,
                $"6: what a torrent still fetches counts once none of its imports waits for it: {fetching} then {after}");

            var completed = children.Where(child => child.State == ImportStates.Completed).ToArray();
            EpisodeBinding[] episodes;
            await using (var database = new ModDbContext(dbPath))
                episodes = await database.EpisodeBindings.AsNoTracking().Where(value => completed.Select(child => child.BindingId).Contains(value.Id)).OrderBy(value => value.MediaPath).ToArrayAsync();
            var data = Directory.GetFiles(Path.GetDirectoryName(completed[0].SourceLocalPath!)!);
            (state, answer) = await DuringAsync(() => !File.Exists(episodes[0].MediaPath), () =>
            {
                using var retry = admin.PostAsync($"/JellyfinMod/Imports/{failed.Id}/Retry", null).GetAwaiter().GetResult();
                Assert(retry.IsSuccessStatusCode, "The failed episode is retried: " + (int)retry.StatusCode);
            }, () => DeleteAsync(ids["seedRetry"], true, true, episodes.Select(file => (file.Id, file.MediaPath, file.FileFingerprint, (string?)Torrent("before", data))).ToArray()));
            children = await ChildrenAsync();
            Assert(state == 200 && transmission.Torrents.ContainsKey(pack.InfoHash) && data.All(File.Exists) && Reason(answer, "seedingReason") == "delete_not_allowed" &&
                children.Any(child => child.RetryOfId == failed.Id && child.State != ImportStates.Cancelled),
                $"3: an episode retried meanwhile keeps its download and its import: {state} {answer} {string.Join(",", children.Select(child => child.State))}");
            var retried = children.Single(child => child.RetryOfId == failed.Id);
            await ReadAsync(await QueueRemoveAsync(retried.Id), 200, "The Queue still cancels an open import with its download");
            Assert(!transmission.Torrents.ContainsKey(pack.InfoHash), "And that takes the download");
            Console.WriteLine("PASS: only what was confirmed goes: the download that was shown, its goal, the last copy, and no import started meanwhile (review 2026-12-23)");
        }
    }

    /// <summary>The scenario's last line.</summary>
    private static void SeedingRemovalPassed()
    {
        Console.WriteLine("PASS: seeding does not keep an administrator from removing: the torrent and its copy go with the library files, only when confirmed, " +
            "ours, reachable, linked nowhere else and used by nothing that stays; the Queue deletes a seeding row the library has nothing of (ds.t31)");
    }

    /// <summary>Remove Watched Episodes of a pack that seeds on (user, 2026-12-28): their copies are left out of the torrent and emptied, never the others'.</summary>
    private static async Task WatchedPackAsync(Func<Task> tick, HttpClient admin, World world, string dbPath, Dictionary<string, Guid> ids, TorznabBoundary torznab,
        TransmissionBoundary transmission, UnixFileInspector inspector, PluginHost host)
    {
        const string Release = "Watched.Show.S01.1080p.WEB-DL-GRP";
        await using (var database = new ModDbContext(dbPath))
        {
            AddEntry(database, ids, "watchedShow", "series", 254, "Watched Show", 2023, null, 354, world.Tv.Id);
            for (var number = 1; number <= 4; number++)
                database.Episodes.Add(new Episode { EntryId = ids["watchedShow"], TmdbId = 25400 + number, SeasonNumber = 1, EpisodeNumber = number, Title = "Episode " + number,
                    RuntimeMinutes = 45, AirDate = new DateTime(2023, 1, number, 0, 0, 0, DateTimeKind.Utc) });
            await database.SaveChangesAsync();
        }

        var pack = TorrentFixture.Multi(Release, [.. Enumerable.Range(1, 4).Select(number => ($"Watched.Show.S01E0{number}.1080p.WEB-DL-GRP.mkv", Size))]);
        torznab.Torrents["watchedShow"] = pack.Bytes;
        transmission.Register(pack);
        lock (torznab.TvItems)
            torznab.TvItems.Add(new(Release, "guid-watchedShow", torznab.Download("watchedShow"), pack.Files.Sum(file => file.Length), 25, new() { ["tvdbid"] = "354", ["season"] = "1" }));
        var search = Json.Parse(await admin.GetStringAsync($"/JellyfinMod/Releases?entryId={ids["watchedShow"]}&scope=season&seasonNumber=1"));
        var candidate = search.GetProperty("candidates").EnumerateArray().Single(value => value.GetProperty("rawTitle").GetString() == Release);
        var grabId = (await ReadAsync(await admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab", new
        {
            searchId = search.GetProperty("searchId").AsGuid(), releaseId = candidate.GetProperty("releaseId").GetString(), idempotencyKey = "p5-" + Guid.NewGuid().ToString("N"), mode = "fill"
        }), 202, "Administrator grabs the season")).GetProperty("id").AsGuid();
        await WaitAsync(async () => transmission.Torrents.ContainsKey(pack.InfoHash) ? true : await Task.FromResult((bool?)null), "The client has the season");
        transmission.Progress(pack.InfoHash, 1.0);
        var imports = await WaitAsync(async () =>
        {
            await tick();
            await using var database = new ModDbContext(dbPath);
            var children = await database.ImportOperations.AsNoTracking().Where(value => value.GrabId == grabId).ToListAsync();
            return children.Count == 4 && children.All(child => child.State == ImportStates.Completed) ? children : null;
        }, "The season is imported");
        EpisodeBinding[] files;
        var bindingIds = imports.Select(import => import.BindingId!.Value).ToArray();
        await using (var database = new ModDbContext(dbPath))
        {
            await database.EpisodeBindings.Where(value => bindingIds.Contains(value.Id)).ExecuteUpdateAsync(set => set.SetProperty(value => value.IdentityUnverified, false));
            files = await database.EpisodeBindings.AsNoTracking().Where(value => bindingIds.Contains(value.Id)).OrderBy(value => value.MediaPath).ToArrayAsync();
        }

        var copies = files.Select(file => imports.Single(import => import.BindingId == file.Id).SourceLocalPath!).ToArray();
        var before = copies.Select(File.ReadAllBytes).ToArray();
        foreach (var file in files) world.Native.UserData[(world.Admin.Id, file.JellyfinItemId)] = new MediaBrowser.Controller.Entities.UserItemData { Key = file.Id.ToString("N"), Played = true };
        static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        string Trim(string path) => inspector.TryInspect(path, out var copy) ? Hash("trim\n" + copy.CanonicalPath + "\0" + copy.PhysicalIdentity + "\0" + copy.ContentStamp) : "none";
        async Task<(int Status, JsonElement Body)> RemoveAsync(bool trims, params int[] which)
        {
            using var response = await admin.PostAsJsonAsync($"/JellyfinMod/Entries/{ids["watchedShow"]}/Versions/Delete", new
            {
                watchedOnly = true,
                files = which.Select(index => new
                {
                    bindingId = files[index].Id, trims,
                    confirm = Hash(files[index].MediaPath + "\0" + files[index].FileFingerprint + "\0" + files[index].EpisodeId.ToString("N")) + (which is [3] ? ".last." : ".more.") + (trims ? Trim(copies[index]) : "")
                })
            });
            return ((int)response.StatusCode, Json.Parse(await response.Content.ReadAsStringAsync()));
        }

        string? Why(JsonElement body, string name = "reason") => body.GetProperty(name).GetString();
        bool Same(int index) => File.ReadAllBytes(copies[index]).SequenceEqual(before[index]);

        // The first two copies changed names outside the client: which place in the torrent is whose is not known any more.
        void Swap()
        {
            File.Move(copies[0], copies[0] + ".swap");
            File.Move(copies[1], copies[0]);
            File.Move(copies[0] + ".swap", copies[1]);
        }

        Swap();
        var (swapped, why) = await RemoveAsync(true, 0);
        Swap();
        Assert(swapped == 409 && Why(why) == "seeding_copy_stays" && File.Exists(files[0].MediaPath) && Same(0) && Same(1), $"Files that changed places are not emptied: {swapped} {why}");

        // Another torrent reaches the same file through a folder that is a link, and expects another size of it.
        var held = transmission.Torrents[pack.InfoHash];
        var linked = transmission.Local(held.DownloadDir) + "-watched";
        Directory.CreateSymbolicLink(linked, transmission.Local(held.DownloadDir));
        var cross = new string('d', 40);
        transmission.Torrents[cross] = new HeldTorrent { Hash = cross, Name = held.Name, DownloadDir = held.DownloadDir + "-watched", Labels = [],
            Files = [new HeldFile { Name = held.Files[0].Name, Length = Size + 5, Completed = 10 }] };
        var (crossed, reason) = await RemoveAsync(true, 0);
        transmission.Torrents.TryRemove(cross, out _);
        Directory.Delete(linked);
        Assert(crossed == 409 && Why(reason) == "seeding_copy_stays" && Same(0), $"A file another torrent downloads into is not emptied: {crossed} {reason}");

        // A torrent with a file nobody asked about, never imported and half there, does not count as the watched episodes' own.
        var extra = Path.Combine(Path.GetDirectoryName(copies[0])!, "Watched.Show.S01E05.mkv");
        File.WriteAllText(extra, "half an episode");
        held.Files.Add(new HeldFile { Name = Path.GetDirectoryName(held.Files[0].Name) + "/Watched.Show.S01E05.mkv", Length = 500, Completed = 15, Wanted = false });
        var snapshots = files.Select(file => inspector.TryInspect(file.MediaPath!, out var read) ? read : throw new InvalidOperationException("No library file")).ToArray();
        async Task<SeedingTorrent> JudgeAsync() => (await host.Service<DownloadRemoval>().JudgeAsync(world.Admin, snapshots, TimeSpan.Zero, true, CancellationToken.None)).Single();
        var partly = await JudgeAsync();
        held.Files.RemoveAt(held.Files.Count - 1);
        File.Delete(extra);
        var wholly = await JudgeAsync();
        Assert(partly is { Verdict: SeedingTorrent.Ends, Whole: false } && wholly is { Verdict: SeedingTorrent.Ends, Whole: true }, $"Only what is all of it is whole: {partly.Verdict} {partly.Whole} {wholly.Verdict} {wholly.Whole}");

        // The copy lies elsewhere now, and its name in the download folder is a link to it: what it was moved to is not touched.
        var archive = Path.Combine(world.Folder, "watched-archive.mkv");
        File.Move(copies[0], archive);
        File.CreateSymbolicLink(copies[0], archive);
        var (away, whyAway) = await RemoveAsync(true, 0);
        File.Delete(copies[0]);
        File.Move(archive, copies[0]);
        Assert(away == 409 && Why(whyAway) == "seeding_copy_stays" && File.Exists(files[0].MediaPath) && Same(0), $"A copy that was moved away stays where it is: {away} {whyAway}");

        // Or its whole folder does, still inside the client's own.
        var home = Path.GetDirectoryName(copies[0])!;
        Directory.Move(home, home + "-archive");
        Directory.CreateSymbolicLink(home, home + "-archive");
        (away, whyAway) = await RemoveAsync(true, 0);
        Directory.Delete(home);
        Directory.Move(home + "-archive", home);
        Assert(away == 409 && Why(whyAway) == "seeding_copy_stays" && File.Exists(files[0].MediaPath) && Same(0), $"A folder that was moved away stays as it is: {away} {whyAway}");

        // Another name of the copy, made before the press or while the library file goes: that copy is not touched.
        var third = Path.Combine(world.Folder, "watched-third-name.mkv");
        async Task LinkAsync()
        {
            using var link = Process.Start("ln", [copies[0], third])!;
            await link.WaitForExitAsync();
        }

        await LinkAsync();
        var (status, body) = await RemoveAsync(true, 0);
        Assert(status == 409 && Why(body) == "seeding_copy_stays" && File.Exists(files[0].MediaPath) && Same(0), $"A copy with another name is not emptied, and nothing goes: {status} {body}");
        File.Delete(third);
        transmission.AfterGet = _ => File.Exists(files[0].MediaPath) || File.Exists(third) ? Task.CompletedTask : LinkAsync();
        (status, body) = await RemoveAsync(true, 0);
        transmission.AfterGet = null;
        Assert(status == 200 && !File.Exists(files[0].MediaPath) && Same(0) && Why(body, "seedingReason") == "copy_not_emptied" && body.GetProperty("seedingBytesReleased").GetInt64() == 0,
            $"One linked while the library file went keeps its bytes under both names: {status} {body}");
        File.Delete(third);

        // The client refuses to leave the file out: it would download it again, so it is not emptied.
        transmission.RefuseUnwanted = true;
        (status, body) = await RemoveAsync(true, 1);
        transmission.RefuseUnwanted = false;
        Assert(status == 200 && Same(1) && Why(body, "seedingReason") == "client_unreachable" && transmission.Torrents[pack.InfoHash].Files.All(file => file.Wanted), $"Not left out, not emptied: {status} {body}");

        // The client is not there to check the torrent once the third is emptied: that is owed, and the next tick has it done.
        transmission.RefuseVerify = true;
        // The third episode: left out, emptied but for what it shares with its neighbours' pieces, then checked; its release ends and the rest seeds on.
        (status, body) = await RemoveAsync(true, 2);
        const long Piece = TransmissionBoundary.PieceSize;
        var (offset, now) = (held.Files.Take(held.Files.FindIndex(file => file.Name.Contains("S01E03", StringComparison.Ordinal))).Sum(file => file.Length), File.ReadAllBytes(copies[2]));
        var (head, tail) = ((int)((Piece - offset % Piece) % Piece), (int)((offset + Size) % Piece));
        Assert(status == 200 && Why(body, "seedingReason") == "recheck_failed" && body.GetProperty("seedingBytesReleased").GetInt64() is > 0 and var freed && freed < Size,
            $"What the disk got back is said: {status} {body}");
        Assert(now.Length == Size && now.Take(head).SequenceEqual(before[2].Take(head)) && now.TakeLast(tail).SequenceEqual(before[2].TakeLast(tail)) &&
            now.Skip(head).Take((int)Size - head - tail).All(value => value == 0) && Same(0) && Same(1) && Same(3) && File.Exists(files[3].MediaPath),
            $"Only its own bytes are gone, {head} and {tail} shared ones stay, and no other file changed");
        Assert(held.Files.Where(file => !file.Wanted).Select(file => file.Name).Single().Contains("S01E03", StringComparison.Ordinal) &&
            transmission.Writes.Where(write => write.Arguments["ids"]!.AsArray().Any(id => id!.GetValue<string>() == pack.InfoHash)).TakeLast(2).Select(write => write.Method).SequenceEqual(["torrent-set", "torrent-verify"]),
            "It alone is left out, before the client is asked to check the torrent");
        await using (var database = new ModDbContext(dbPath))
            Assert(await database.SeedReleaseOperations.CountAsync(seed => seed.GrabId == grabId && seed.Reason == SeedReleaseReasons.Emptying && SeedReleaseStates.Open.Contains(seed.State)) == 1,
                "The check is owed");
        transmission.RefuseVerify = false;
        await tick();
        Assert(held.Files.Single(file => !file.Wanted).Completed == 1, "The next tick has the client check it");
        await using (var database = new ModDbContext(dbPath))
        {
            var seeds = await database.SeedReleaseOperations.AsNoTracking().Where(seed => seed.GrabId == grabId).ToListAsync();
            Assert(seeds.Where(seed => seed.Reason == SeedReleaseReasons.Emptied).Select(seed => seed.EpisodeId).SequenceEqual([files[2].EpisodeId]) &&
                seeds.Count(seed => SeedReleaseStates.Open.Contains(seed.State)) == 3, "Its release ended, the others' did not");
        }

        // A stop after the copy was moved out of the way and before anything else: the next tick deletes it, has the client check, and ends its release. One it had
        // not come to keeps its copy and its release.
        string Entry() => UnixFileInspector.NewQuarantineEntryId();
        var (moved, untouched) = (Entry(), Entry());
        string folder;
        await using (var database = new ModDbContext(dbPath)) folder = (await database.AcquisitionDownloadClients.AsNoTracking().SingleAsync(client => client.Id == imports[0].DownloadClientId)).LocalDirectory!;
        Assert(inspector.TryGetDirectoryDevice(folder, out var root, out _) && inspector.TryInspect(copies[0], out var first) &&
            inspector.QuarantinePinned(first.CanonicalPath, root, first.WriteStamp, moved).Removed && !File.Exists(copies[0]), "The first copy was moved");
        await using (var database = new ModDbContext(dbPath))
        {
            foreach (var (index, entry) in new[] { (0, moved), (1, untouched) })
                await database.SeedReleaseOperations.Where(seed => seed.GrabId == grabId && seed.EpisodeId == files[index].EpisodeId).ExecuteUpdateAsync(set => set
                    .SetProperty(seed => seed.Reason, SeedReleaseReasons.Emptying).SetProperty(seed => seed.CleanupManifest, entry));
        }

        held.Files.Single(file => file.Name.Contains("S01E01", StringComparison.Ordinal)).Wanted = false;
        using (var early = await admin.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/JellyfinMod/Queue/{imports[0].Id}") { Content = JsonContent.Create(new { removeFromClient = false }) }))
            Assert((int)early.StatusCode == 409, $"Its row stays until that is finished: {(int)early.StatusCode}");
        await tick();
        await using (var database = new ModDbContext(dbPath))
        {
            var seeds = await database.SeedReleaseOperations.AsNoTracking().Where(seed => seed.GrabId == grabId).ToListAsync();
            Assert(UnixFileInspector.HoldsQuarantineEntry(root, moved) == false && Same(1) && seeds.Single(seed => seed.EpisodeId == files[0].EpisodeId).Reason == SeedReleaseReasons.Emptied &&
                seeds.Single(seed => seed.EpisodeId == files[1].EpisodeId) is { Reason: not SeedReleaseReasons.Emptied, CleanupManifest: null } open && SeedReleaseStates.Open.Contains(open.State),
                "The moved copy is gone, the other is as it was");
        }

        // Without the word a page from before this sends nothing of it, and the copy stays.
        (status, body) = await RemoveAsync(false, 3);
        Assert(status == 200 && Same(3) && held.Files.Count(file => !file.Wanted) == 2, $"Not confirmed, its copy seeds on: {status} {body}");
        foreach (var file in files) world.Native.UserData.TryRemove((world.Admin.Id, file.JellyfinItemId), out _);
        // Stops inside the move and inside the delete. One cut off before it was checked goes back; one left in the purge's own folder is deleted from there.
        async Task<string> MoveAsync(int index, bool started, bool staged)
        {
            var entry = Entry();
            Assert(inspector.TryInspect(copies[index], out var copy) && inspector.QuarantinePinned(copy.CanonicalPath, root, copy.WriteStamp, entry).Removed, "The copy was moved");
            var path = Directory.GetFiles(Path.Combine(root, ".jellyfinmod-quarantine"), entry + "*").Single();
            if (started) File.Move(path, Path.Combine(Path.GetDirectoryName(path)!, entry + "-" + Path.GetFileName(copies[index])));
            if (staged) File.Move(path, Path.Combine(Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!, ".purging")).FullName, Path.GetFileName(path)));
            held.Files.Single(file => file.Name.Contains($"S01E0{index + 1}", StringComparison.Ordinal)).Wanted = false;
            await using var database = new ModDbContext(dbPath);
            await database.SeedReleaseOperations.Where(seed => seed.GrabId == grabId && seed.EpisodeId == files[index].EpisodeId).ExecuteUpdateAsync(set => set
                .SetProperty(seed => seed.Reason, SeedReleaseReasons.Emptying).SetProperty(seed => seed.CleanupManifest, entry));
            return entry;
        }

        var cut = await MoveAsync(1, true, false);
        await tick();
        await using (var database = new ModDbContext(dbPath))
            Assert(Same(1) && UnixFileInspector.HoldsQuarantineEntry(root, cut) == false && await database.SeedReleaseOperations.AsNoTracking().SingleAsync(seed => seed.GrabId == grabId &&
                seed.EpisodeId == files[1].EpisodeId) is { Reason: not (SeedReleaseReasons.Emptying or SeedReleaseReasons.Emptied) } back && SeedReleaseStates.Open.Contains(back.State),
                "A move that was cut off is undone");
        var last = new[] { await MoveAsync(1, false, false), await MoveAsync(3, false, true) };
        await tick();
        await using (var database = new ModDbContext(dbPath))
            Assert(last.All(entry => UnixFileInspector.HoldsQuarantineEntry(root, entry) == false) && !File.Exists(copies[1]) && !File.Exists(copies[3]) &&
                await database.SeedReleaseOperations.CountAsync(seed => seed.GrabId == grabId && seed.State == SeedReleaseStates.Blocked && seed.Reason == SeedReleaseReasons.Emptied) == 2,
                "The last ones are emptied and stay for the Queue");

        // Another file of that size has the name of one now: the Queue does not delete it, and does delete the rest once it is not there.
        // So for one whose release ended long before (the first), and for one the client has under another name.
        async Task RefusedAsync(string what)
        {
            using var other = await admin.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/JellyfinMod/Queue/{imports[0].Id}") { Content = JsonContent.Create(new { removeFromClient = true, deleteFiles = true }) });
            Assert((int)other.StatusCode == 409 && transmission.Torrents.ContainsKey(pack.InfoHash) && File.Exists(copies[2]), $"{what}: {(int)other.StatusCode}");
        }

        foreach (var index in new[] { 3, 0 })
        {
            File.WriteAllBytes(copies[index], before[index]);
            await RefusedAsync("A file that took an emptied one's name is not deleted");
            Assert(Same(index), "It is as it was");
            File.Delete(copies[index]);
        }

        var renamed = held.Files.Single(file => file.Name.Contains("S01E04", StringComparison.Ordinal));
        var (named, elsewhere) = (renamed.Name, copies[3] + ".renamed.mkv");
        renamed.Name = named + ".renamed.mkv";
        File.WriteAllBytes(elsewhere, before[3]);
        await RefusedAsync("A file under a name the client gave it since is not deleted");
        Assert(File.ReadAllBytes(elsewhere).SequenceEqual(before[3]), "It is as it was");
        renamed.Name = named;
        File.Delete(elsewhere);
        using var row = await admin.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/JellyfinMod/Queue/{imports[0].Id}") { Content = JsonContent.Create(new { removeFromClient = true, deleteFiles = true }) });
        Assert(row.IsSuccessStatusCode && !copies.Any(File.Exists), "The Queue deletes what is left of it, the emptied file too: " + await row.Content.ReadAsStringAsync());
    }

    /// <summary>A season pack: whole, with a file that stays, with one still to import, and shared with another title.</summary>
    private static async Task SeedingPackAsync(Func<Task> tick, HttpClient admin, World world, string dbPath, Dictionary<string, Guid> ids,
        TorznabBoundary torznab, TransmissionBoundary transmission,
        Func<Guid, bool, bool, (Guid Id, string? Path, string? Fingerprint, string? Torrent)[], Task<(int Status, JsonElement Body)>> delete, Func<string?[], string> torrent,
        Func<Guid, Task<HttpResponseMessage>> queueRemove, Func<Guid, Task<JsonElement>> queueRow)
    {
        const string Release = "Seeding.Show.S01.1080p.WEB-DL-GRP";
        await using (var database = new ModDbContext(dbPath))
        {
            AddEntry(database, ids, "seedShow", "series", 251, "Seeding Show", 2023, null, 351, world.Tv.Id);
            for (var number = 1; number <= 3; number++)
            {
                var episode = new Episode { EntryId = ids["seedShow"], TmdbId = 25100 + number, SeasonNumber = 1, EpisodeNumber = number, Title = "Episode " + number,
                    RuntimeMinutes = 45, AirDate = new DateTime(2023, 1, number, 0, 0, 0, DateTimeKind.Utc) };
                database.Episodes.Add(episode);
                ids["seedShow" + number] = episode.Id;
            }

            await database.SaveChangesAsync();
        }

        var pack = TorrentFixture.Multi(Release, [.. Enumerable.Range(1, 3).Select(number => ($"Seeding.Show.S01E0{number}.1080p.WEB-DL-GRP.mkv", Size)), ("info.nfo", 100L)]);
        torznab.Torrents["seedShow"] = pack.Bytes;
        transmission.Register(pack);
        lock (torznab.TvItems)
            torznab.TvItems.Add(new(Release, "guid-seedShow", torznab.Download("seedShow"), pack.Files.Sum(file => file.Length), 25, new() { ["tvdbid"] = "351", ["season"] = "1" }));
        var search = Json.Parse(await admin.GetStringAsync($"/JellyfinMod/Releases?entryId={ids["seedShow"]}&scope=season&seasonNumber=1"));
        var candidate = search.GetProperty("candidates").EnumerateArray().Single(value => value.GetProperty("rawTitle").GetString() == Release);
        var grabId = (await ReadAsync(await admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab", new
        {
            searchId = search.GetProperty("searchId").AsGuid(), releaseId = candidate.GetProperty("releaseId").GetString(),
            idempotencyKey = "p5-" + Guid.NewGuid().ToString("N"), mode = "fill"
        }), 202, "Administrator grabs the season")).GetProperty("id").AsGuid();
        await WaitAsync(async () => transmission.Torrents.ContainsKey(pack.InfoHash) ? true : await Task.FromResult((bool?)null), "The client has the season");
        transmission.Progress(pack.InfoHash, 1.0);
        var imports = await WaitAsync(async () =>
        {
            await tick();
            await using var database = new ModDbContext(dbPath);
            var children = await database.ImportOperations.AsNoTracking().Where(value => value.GrabId == grabId).ToListAsync();
            return children.Count == 3 && children.All(child => child.State == ImportStates.Completed) ? children : null;
        }, "The season is imported");
        (Guid Id, string? Path, string? Fingerprint, string? Torrent)[] files;
        await using (var database = new ModDbContext(dbPath))
        {
            var bindingIds = imports.Select(import => import.BindingId!.Value).ToArray();
            files = (await database.EpisodeBindings.AsNoTracking().Where(value => bindingIds.Contains(value.Id)).OrderBy(value => value.MediaPath).ToListAsync())
                .Select(value => (value.Id, value.MediaPath, value.FileFingerprint, (string?)torrent(Directory.GetFiles(Path.GetDirectoryName(imports[0].SourceLocalPath!)!)))).ToArray();
        }

        var folder = Path.GetDirectoryName(imports[0].SourceLocalPath!)!;
        bool Whole() => transmission.Torrents.ContainsKey(pack.InfoHash) && Directory.GetFiles(folder).Length == 4;

        // One file stays (kept, or not chosen): the whole torrent stays, whatever was confirmed.
        var (status, body) = await delete(ids["seedShow"], true, false, files[..2]);
        Assert(status == 409 && body.GetProperty("reason").GetString() == "seeding_copy_stays" && files.All(file => File.Exists(file.Path)) && Whole(),
            $"A season with a file that stays keeps its torrent, and nothing goes: {status} {body}");
        // An episode still to import holds it as well.
        await using (var database = new ModDbContext(dbPath))
            await database.ImportOperations.Where(value => value.Id == imports[0].Id).ExecuteUpdateAsync(set => set.SetProperty(value => value.State, ImportStates.Blocked));
        (status, body) = await delete(ids["seedShow"], true, true, files);
        Assert(status == 409 && body.GetProperty("reason").GetString() == "seeding_copy_stays" && files.All(file => File.Exists(file.Path)) && Whole(),
            $"A season with an episode still importing keeps its torrent: {status} {body}");
        await using (var database = new ModDbContext(dbPath))
            await database.ImportOperations.Where(value => value.Id == imports[0].Id).ExecuteUpdateAsync(set => set.SetProperty(value => value.State, ImportStates.Completed));

        // Another title's library file that is the same torrent's: its own import and release, by the torrent's hash alone, on another client
        // too, which may have been pointed at the same files since (fourth review, P1 2).
        var otherPath = Path.Combine(world.Movies.Location, "Seeding Other (2020).nfo.mkv");
        File.Copy(Path.Combine(folder, "info.nfo"), otherPath);
        var (otherId, otherClient) = (Guid.NewGuid(), Guid.NewGuid());
        await using (var database = new ModDbContext(dbPath))
        {
            var seed = await database.SeedReleaseOperations.AsNoTracking().FirstAsync(value => value.GrabId == grabId);
            Assert(new UnixFileInspector().TryInspect(otherPath, out var other), "The other title's file is there");
            var grab = await database.GrabOperations.AsNoTracking().FirstAsync(value => value.Id != grabId);
            database.ImportOperations.Add(new ImportOperation { Id = otherId, GrabId = grab.Id, EntryId = ids["movieA"], TargetLibraryId = world.Movies.Id,
                DownloadClientId = otherClient, InfoHash = seed.InfoHash, ReleaseTitle = Release, Intent = "acquire", State = ImportStates.Completed,
                CreatedAt = seed.PreparedAt, UpdatedAt = seed.PreparedAt });
            database.SeedReleaseOperations.Add(new SeedReleaseOperation { ImportOperationId = otherId, GrabId = grab.Id, EntryId = ids["movieA"], InfoHash = seed.InfoHash,
                DownloadClientId = otherClient, State = SeedReleaseStates.Waiting, SeedingPath = seed.SeedingPath, LibraryPath = otherPath,
                SeedingPhysicalIdentity = other.PhysicalIdentity, SourceLogicalBytes = (long)other.LogicalBytes, PreparedAt = seed.PreparedAt, UpdatedAt = seed.PreparedAt });
            await database.SaveChangesAsync();
        }

        (status, body) = await delete(ids["seedShow"], true, true, files);
        Assert(status == 409 && body.GetProperty("reason").GetString() == "seeding_copy_stays" && files.All(file => File.Exists(file.Path)) && Whole(),
            $"A torrent another title uses stays: {status} {body}");
        File.Delete(otherPath);
        (status, body) = await delete(ids["seedShow"], true, true, files);
        Assert(status == 409 && body.GetProperty("reason").GetString() == "seeding_copy_stays" && files.All(file => File.Exists(file.Path)) && Whole(),
            $"And while another client only seeds it: {status} {body}");
        await using (var database = new ModDbContext(dbPath))
        {
            await database.SeedReleaseOperations.Where(value => value.ImportOperationId == otherId).ExecuteDeleteAsync();
            await database.ImportOperations.Where(value => value.Id == otherId).ExecuteDeleteAsync();
        }

        // One episode alone, its copy left; the Queue still refuses, since the library has the others.
        (status, body) = await delete(ids["seedShow"], false, false, files[..1]);
        Assert(status == 200 && !File.Exists(files[0].Path) && Whole(), $"One episode goes and the season seeds on: {status} {body}");
        await ExpectAsync(queueRemove(imports[0].Id), 409, "delete_not_allowed", "The Queue deletes nothing of a season the library uses");

        // The episode removed before was the pack's too: with another file in its copy's place, the rest leaves the torrent alone (second
        // review, P1 1).
        var earlier = imports.Single(import => import.BindingId == files[0].Id).SourceLocalPath!;
        File.Move(earlier, earlier + ".kept");
        File.WriteAllText(earlier, "another file, never shown");
        File.Move(earlier + ".kept", folder + "-kept.mkv");
        // The rest of the season, with its torrent as it is at that moment.
        (Guid Id, string? Path, string? Fingerprint, string? Torrent)[] Shown() => files[1..].Select(file => file with { Torrent = torrent(Directory.GetFiles(folder)) }).ToArray();
        (status, body) = await delete(ids["seedShow"], true, true, Shown());
        Assert(status == 409 && body.GetProperty("reason").GetString() == "seeding_copy_stays" && File.Exists(earlier) && files[1..].All(file => File.Exists(file.Path)) && Whole(),
            $"R1: a season whose earlier episode's copy is another file keeps its torrent: {status} {body}");
        File.Move(folder + "-kept.mkv", earlier, true);
        // The same with its copy written over in place, which keeps the file's identity (third review, P1 1): another size than was imported
        // is another file, and one of the same size, written after the question was shown, is not what was confirmed.
        var content = File.ReadAllBytes(earlier);
        Assert(new UnixFileInspector().TryInspect(earlier, out var imported), "The earlier episode's copy is there");
        File.WriteAllText(earlier, "another file in the same place");
        Assert(new UnixFileInspector().TryInspect(earlier, out var over) && over.PhysicalIdentity == imported.PhysicalIdentity, "Written over, it is the same file by its identity");
        (status, body) = await delete(ids["seedShow"], true, true, Shown());
        Assert(status == 409 && body.GetProperty("reason").GetString() == "seeding_copy_stays" && File.Exists(earlier) && files[1..].All(file => File.Exists(file.Path)) && Whole(),
            $"R1: an earlier episode's copy written over with another size keeps the torrent: {status} {body}");
        File.WriteAllBytes(earlier, content);
        var asked = Shown();
        File.WriteAllBytes(earlier, [.. content.Reverse()]);
        (status, body) = await delete(ids["seedShow"], true, true, asked);
        Assert(status == 409 && body.GetProperty("reason").GetString() == "confirmation_changed" && File.Exists(earlier) && files[1..].All(file => File.Exists(file.Path)) && Whole(),
            $"R1: one written over with the same size after it was shown refuses: {status} {body}");
        File.WriteAllBytes(earlier, content);
        files = [files[0], .. Shown()];
        // The copy renamed to the client's partial name and another file at its own: both are places the client may keep it, so both would
        // go (fourth review, P1 1). A file of the torrent that was never downloaded does not make up for the one too many.
        var (partial, aside, skipped) = (earlier + ".part", folder + "-kept.nfo", transmission.Torrents[pack.InfoHash].Files[3]);
        File.Move(earlier, partial);
        File.WriteAllText(earlier, "another file at the download's own name");
        File.Move(Path.Combine(folder, "info.nfo"), aside);
        (transmission.RenamePartialFiles, skipped.Wanted, skipped.Completed) = (true, false, 0);
        (status, body) = await delete(ids["seedShow"], true, true, Shown());
        Assert(status == 409 && body.GetProperty("reason").GetString() == "seeding_copy_stays" && File.Exists(earlier) && File.Exists(partial) &&
            files[1..].All(file => File.Exists(file.Path)) && Whole(), $"R1: a download file found in two places keeps the torrent: {status} {body}");
        (transmission.RenamePartialFiles, skipped.Wanted, skipped.Completed) = (false, true, skipped.Length);
        File.Move(aside, Path.Combine(folder, "info.nfo"));
        File.Move(partial, earlier, true);
        // A file of the download no release seeds counts as shown as well.
        var note = Path.Combine(folder, "info.nfo");
        File.Move(note, folder + "-kept.nfo");
        File.WriteAllText(note, "another note, never shown");
        (status, body) = await delete(ids["seedShow"], true, true, files[1..]);
        Assert(status == 409 && body.GetProperty("reason").GetString() == "confirmation_changed" && File.Exists(note) && files[1..].All(file => File.Exists(file.Path)) && Whole(),
            $"R1: a file of the download replaced after it was shown refuses: {status} {body}");
        File.Move(folder + "-kept.nfo", note, true);

        // It stops at an episode that plays: the torrent is not touched, and nothing is said about it.
        Guid playing;
        await using (var database = new ModDbContext(dbPath))
            playing = (await database.EpisodeBindings.AsNoTracking().SingleAsync(value => value.Id == files[2].Id)).JellyfinItemId;
        world.Native.Playing[playing] = true;
        (status, body) = await delete(ids["seedShow"], true, true, files[1..]);
        world.Native.Playing.TryRemove(playing, out _);
        Assert(status == 409 && body.GetProperty("reason").GetString() == "active_session" && !File.Exists(files[1].Path) && File.Exists(files[2].Path) && Whole() &&
            body.GetProperty("seedingReason").ValueKind == JsonValueKind.Null, $"A season that stops half way keeps its torrent, with no word of a failure: {status} {body}");

        // The rest: now nothing uses it, and the whole torrent goes, the episodes removed before and what was never imported included.
        (status, body) = await delete(ids["seedShow"], true, true, files[2..]);
        Assert(status == 200 && !files.Any(file => File.Exists(file.Path)) && !transmission.Torrents.ContainsKey(pack.InfoHash) &&
            (!Directory.Exists(folder) || Directory.GetFiles(folder).Length == 0) && body.GetProperty("seedingBytesReleased").GetInt64() == pack.Files.Sum(file => file.Length),
            $"The last of a season takes the whole torrent with it: {status} {body}");
    }
}

using System.Text.Json;
using JellyfinMod.Data;
using JellyfinMod.Services;
using JellyfinMod.Services.Placeholders;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using Episode = JellyfinMod.Data.Episode;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// The catalog side of the placeholders as Jellyfin items (P1.FU30), restored after the stub scenarios went (review 2026-10-22),
/// through the same real host, SQLite and real files as the rest of Phase 5:
/// <list type="bullet">
///   <item>the one-time clean-up of the stubs line's files (review P1-1): before it, a marked <c>.disc</c> movie is never taken
///   for the title's file nor due for retention; it removes exactly the marked stubs and the season and title folders they
///   left empty, never a <c>.disc</c> without the marker or a real file;</item>
///   <item>Jellyfin's Delete media of a season, with its episodes announced or the season alone: each binding the removal names
///   is cleared once, with its history once, the series stays on disk through its other season, and the early
///   <c>LibraryChanged</c> goes only to a user who sees the library.</item>
/// </list>
/// The placeholder items themselves are made by a real Jellyfin: the live runner placeholder-items.mjs proves them.
/// </summary>
internal static class PlaceholderItemsScenarios
{
    public static async Task RunAsync(PluginHost host, HttpClient admin, World world, string dbPath)
    {
        await StubCleanupAsync(host, admin, world, dbPath);
        await DeleteRepairAsync(world, dbPath);
    }

    private static async Task StubCleanupAsync(PluginHost host, HttpClient admin, World world, string dbPath)
    {
        Guid filmId;
        await using (var database = new ModDbContext(dbPath))
        {
            var film = new Entry
            {
                MediaType = "movie", TmdbId = 771, Title = "Old Film", Year = 2020, TargetLibraryId = world.Movies.Id,
                MetadataJson = JsonSerializer.Serialize(new TmdbMetadata("movie", 771, "Old Film", new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    null, null, null, null, 871, false, null, 100, [], [], []))
            };
            database.Entries.Add(film);
            filmId = film.Id;
            await database.SaveChangesAsync();
        }

        var stubBody = PlaceholderStubCleanup.Marker + "\n<discstub><message>Not downloaded yet.</message></discstub>\n";
        var filmFolder = Path.Combine(world.Movies.Location, "Old Film (2020) [tmdbid-771]");
        var filmStub = Path.Combine(filmFolder, "Old Film (2020) [tmdbid-771].disc");
        var seriesFolder = Path.Combine(world.Tv.Location, "Old Stubs [tmdbid-770]");
        var seasonOne = Path.Combine(seriesFolder, "Season 01");
        var seasonTwo = Path.Combine(seriesFolder, "Season 02");
        Directory.CreateDirectory(filmFolder);
        Directory.CreateDirectory(seasonOne);
        Directory.CreateDirectory(seasonTwo);
        var real = Path.Combine(seasonOne, "Old Stubs S01E01.mkv");
        var mine = Path.Combine(seasonOne, "Old Stubs S01E03 - my disc.disc");
        var stubs = new[] { filmStub, Path.Combine(seasonOne, "Old Stubs S01E02.disc"), Path.Combine(seasonTwo, "Old Stubs S02E01.disc"),
            Path.Combine(seasonTwo, "Old Stubs S02E02.disc") };
        await File.WriteAllBytesAsync(real, new byte[4096]);
        await File.WriteAllTextAsync(mine, "<discstub><message>mine</message></discstub>");
        foreach (var stub in stubs) await File.WriteAllTextAsync(stub, stubBody);
        world.Native.Scan(filmFolder);
        world.Native.Scan(seriesFolder);

        // Before the clean-up: the marked stub movie is not the title's file, so it is not on disk and nothing of it is due.
        await host.Service<JellyfinItemReconciliationRunner>().ReconcileAsync(world.Native.Items.Single(item => item.Path == filmStub).Id, CancellationToken.None);
        await using (var database = new ModDbContext(dbPath))
        {
            var film = await database.Entries.AsNoTracking().SingleAsync(entry => entry.Id == filmId);
            Assert(film.State != FileState.OnDisk && film.JellyfinItemId is null &&
                !await database.EntryBindings.AnyAsync(binding => binding.EntryId == filmId),
                $"A marked stub the stubs line left is never taken for the movie's file [state {film.State}, item {film.JellyfinItemId}]");
        }

        var preview = await admin.GetStringAsync("/JellyfinMod/Retention/Preview");
        Assert(!preview.Contains("Old Film (2020) [tmdbid-771].disc", StringComparison.Ordinal), "Retention never lists a marked stub");

        // The user's own empty folders, which no stub was ever in (the production copy, 2026-11-25: two empty "Season N" folders of
        // a real series): an empty season folder of a series with stubs, one of a series without, and an empty title folder named
        // like the stubs line's.
        var userSeason = Path.Combine(seriesFolder, "Season 03");
        var userSeries = Path.Combine(world.Tv.Location, "Delhi Crime");
        var userSeriesSeasons = new[] { Path.Combine(userSeries, "Season 1"), Path.Combine(userSeries, "Season 2") };
        var userFilm = Path.Combine(world.Movies.Location, "User Film (2021) [tmdbid-999]");
        foreach (var empty in userSeriesSeasons.Append(userSeason).Append(userFilm)) Directory.CreateDirectory(empty);

        var (removed, failed) = host.Service<PlaceholderStubCleanup>().Run();
        Assert(Directory.Exists(userSeason) && userSeriesSeasons.All(Directory.Exists) && Directory.Exists(userFilm),
            "It never removes an empty folder it did not empty itself: the user's empty season folders and an empty title folder stay [missing: " +
            string.Join(", ", userSeriesSeasons.Append(userSeason).Append(userFilm).Where(path => !Directory.Exists(path))) + "]");
        Assert(removed == 4 && failed == 0 && stubs.All(stub => !File.Exists(stub)),
            $"The clean-up removes the four marked stubs [removed {removed}, failed {failed}]");
        Assert(File.Exists(real) && File.Exists(mine) && Directory.Exists(seasonOne),
            "It leaves the real file, a .disc without the marker and the season folder they are in");
        Assert(!Directory.Exists(seasonTwo) && !Directory.Exists(filmFolder) && Directory.Exists(seriesFolder),
            "It removes the season folder and the movie's title folder the stubs left empty, and keeps the series folder");
        Assert(!world.Native.Items.Any(item => item.Path is { } path && stubs.Contains(path)),
            "Jellyfin's items of the removed stubs go with them");
        Assert(host.Service<PlaceholderStubCleanup>().Run() == (0, 0), "A second run finds nothing more to remove");
        Directory.Delete(userSeries, true);
        Directory.Delete(userSeason);
        Directory.Delete(userFilm);

        // Overlapping library locations (review P1, 2026-11-28): a title folder the movies library walks that is also another
        // library's own location, and a season folder that is one. Their last stubs go; neither folder is ever dropped, while an
        // ordinary season folder beside them still is.
        var media = Path.GetDirectoryName(world.Movies.Location)!;
        var overlapFilm = Path.Combine(world.Movies.Location, "Overlap Film (2022) [tmdbid-772]");
        var overlapSeries = Path.Combine(world.Tv.Location, "Overlap Show [tmdbid-773]");
        var overlapSeason = Path.Combine(overlapSeries, "Season 01");
        var plainSeason = Path.Combine(overlapSeries, "Season 02");
        // And one reached through a link (review P1 of the delta, 2026-11-28): a library whose location is a link to a title folder
        // the movies library walks; the strings differ, the folder is the same.
        var aliasFilm = Path.Combine(world.Movies.Location, "Alias Film (2023) [tmdbid-774]");
        var aliasLink = Path.Combine(media, "kids-alias");
        // Two more names for a folder that is another library's location (review P1, third round, 2026-11-28), which the clean-up tells
        // apart by filesystem identity, not by path: a title folder that one library walks through the first of two bind mounts of
        // one folder while another library has it as its location through the second; and a location written through a link
        // followed by "..", which the kernel resolves from the link's target (Movies) where the written path names another folder.
        var bindRoot = "p5-stubs-" + Guid.NewGuid().ToString("N")[..8];
        var bindMovies = Path.Combine(Environment.GetEnvironmentVariable("JFMOD_ALIAS_A")!, bindRoot);
        var bindFilm = Path.Combine(bindMovies, "Bind Film (2024) [tmdbid-775]");
        var bindLocation = Path.Combine(Environment.GetEnvironmentVariable("JFMOD_ALIAS_B")!, bindRoot, "Bind Film (2024) [tmdbid-775]");
        var dotFilm = Path.Combine(world.Movies.Location, "Dot Film (2024) [tmdbid-776]");
        var dotLink = Path.Combine(media, "dot-link");
        var dotLocation = dotLink + "/../" + Path.GetFileName(dotFilm);
        // And a walked library root written through a link followed by ".." where both of its readings exist (Codex review of the
        // identity fix, P1 1): the kernel reads twin/media/link/../Movies as twin/alt/Movies, .NET lists and deletes in
        // twin/media/Movies, whose title folder is another library's location. Checked under one name and deleted under the other,
        // that location would go.
        var twin = Path.Combine(media, "twin-" + Guid.NewGuid().ToString("N")[..8]);
        var twinWalk = Path.Combine(twin, "media", "link") + "/../Movies";
        var twinFilm = Path.Combine(twin, "media", "Movies", "Twin Film (2024) [tmdbid-778]");
        var twinOther = Path.Combine(twin, "alt", "Movies", "Twin Film (2024) [tmdbid-778]");
        var overlapStubs = new[] { Path.Combine(overlapFilm, "Overlap Film (2022) [tmdbid-772].disc"), Path.Combine(overlapSeason, "Overlap Show S01E01.disc"),
            Path.Combine(plainSeason, "Overlap Show S02E01.disc"), Path.Combine(aliasFilm, "Alias Film (2023) [tmdbid-774].disc"),
            Path.Combine(bindFilm, "Bind Film (2024) [tmdbid-775].disc"), Path.Combine(dotFilm, "Dot Film (2024) [tmdbid-776].disc"),
            Path.Combine(twinFilm, "Twin Film (2024) [tmdbid-778].disc") };
        world.Native.VirtualFoldersHook = folders => folders.Concat(new[]
        {
            new VirtualFolderInfo { ItemId = Guid.NewGuid().ToString(), Name = "Film Root", Locations = [overlapFilm], CollectionType = CollectionTypeOptions.movies },
            new VirtualFolderInfo { ItemId = Guid.NewGuid().ToString(), Name = "Season Root", Locations = [overlapSeason], CollectionType = CollectionTypeOptions.tvshows },
            new VirtualFolderInfo { ItemId = Guid.NewGuid().ToString(), Name = "Kids", Locations = [aliasLink], CollectionType = CollectionTypeOptions.movies },
            new VirtualFolderInfo { ItemId = Guid.NewGuid().ToString(), Name = "Bind Movies", Locations = [bindMovies], CollectionType = CollectionTypeOptions.movies },
            new VirtualFolderInfo { ItemId = Guid.NewGuid().ToString(), Name = "Bind Root", Locations = [bindLocation], CollectionType = CollectionTypeOptions.movies },
            new VirtualFolderInfo { ItemId = Guid.NewGuid().ToString(), Name = "Dot Root", Locations = [dotLocation], CollectionType = CollectionTypeOptions.movies },
            new VirtualFolderInfo { ItemId = Guid.NewGuid().ToString(), Name = "Twin Movies", Locations = [twinWalk], CollectionType = CollectionTypeOptions.movies },
            new VirtualFolderInfo { ItemId = Guid.NewGuid().ToString(), Name = "Twin Root", Locations = [twinFilm], CollectionType = CollectionTypeOptions.movies }
        }).ToList();
        bool bindKept, dotKept, twinKept;
        // The host has no plugin instance, so the clean-up's done flag is never set here and it runs again. Every fixture is made
        // inside the try, so a failed check still takes them all away.
        try
        {
            foreach (var folder in new[] { overlapFilm, overlapSeason, plainSeason, aliasFilm, bindFilm, dotFilm, twinFilm, twinOther,
                         Path.Combine(twin, "alt", "anchor") })
                Directory.CreateDirectory(folder);
            Directory.CreateSymbolicLink(aliasLink, aliasFilm);
            Directory.CreateSymbolicLink(dotLink, aliasFilm);
            Directory.CreateSymbolicLink(Path.Combine(twin, "media", "link"), Path.Combine(twin, "alt", "anchor"));
            foreach (var stub in overlapStubs) await File.WriteAllTextAsync(stub, stubBody);
            // .NET collapses ".." before it looks (Directory.Exists too), so the kernel's answer is read through the same device and inode.
            var inspector = host.Service<UnixFileInspector>();
            string SameFolder(string path) => inspector.TryGetDirectoryId(path, out var id) ? id : "unidentified " + path;
            Assert(SameFolder(bindLocation) == SameFolder(bindFilm) && SameFolder(dotLocation) == SameFolder(dotFilm) &&
                !Directory.Exists(Path.GetFullPath(dotLocation)) &&
                SameFolder(twinWalk) == SameFolder(Path.Combine(twin, "alt", "Movies")) && Directory.Exists(Path.GetFullPath(twinWalk)),
                "The bind-mount and link-then-\"..\" locations name the title folders, the \"..\" one names another path as written, and " +
                "the twin walk's two readings both exist");

            var (overlapRemoved, overlapFailed) = host.Service<PlaceholderStubCleanup>().Run();
            Assert(overlapRemoved == 7 && overlapFailed == 0 && overlapStubs.All(stub => !File.Exists(stub)),
                $"With overlapping library locations the clean-up still removes the seven marked stubs [removed {overlapRemoved}, failed {overlapFailed}]");
            Assert(Directory.Exists(overlapFilm) && Directory.Exists(overlapSeason),
                "It never removes a folder that is a library location, though the walk of another library reaches it as a title or a season");
            Assert(Directory.Exists(aliasFilm) && Directory.Exists(aliasLink),
                "It never removes a title folder that another library's location reaches through a link");
            Assert(!Directory.Exists(plainSeason) && Directory.Exists(overlapSeries),
                "It still removes an ordinary season folder it emptied, and keeps the series folder that holds a library location");
            bindKept = Directory.Exists(bindFilm);
            dotKept = Directory.Exists(dotFilm);
            twinKept = Directory.Exists(twinFilm) && Directory.Exists(twinOther);
        }
        finally
        {
            world.Native.VirtualFoldersHook = null;
            foreach (var path in new[] { aliasLink, dotLink, overlapFilm, overlapSeries, aliasFilm, dotFilm, bindMovies, twin }) RemoveFixture(path);
        }

        // A library location that cannot be identified, each in a run of its own: a link to a folder that is gone, a regular file and
        // a blank entry. The run still removes the marked stubs, but drops no folder at all, since the folder it would drop might be
        // that location under another name.
        var unidentified = new List<string>();
        foreach (var (kind, makeLocation) in new (string, Func<string>)[]
        {
            ("a link to a folder that is gone", () =>
            {
                var link = Path.Combine(media, "gone-link");
                Directory.CreateSymbolicLink(link, Path.Combine(media, "gone-" + Guid.NewGuid().ToString("N")[..8]));
                return link;
            }),
            ("a regular file", () =>
            {
                var file = Path.Combine(media, "not-a-folder");
                File.WriteAllText(file, "a file");
                return file;
            }),
            ("a blank entry", () => string.Empty)
        })
        {
            var keptFilm = Path.Combine(world.Movies.Location, "Kept Film (2025) [tmdbid-777]");
            var keptStub = Path.Combine(keptFilm, "Kept Film (2025) [tmdbid-777].disc");
            string? location = null;
            try
            {
                Directory.CreateDirectory(keptFilm);
                await File.WriteAllTextAsync(keptStub, stubBody);
                location = makeLocation();
                world.Native.VirtualFoldersHook = folders => folders.Append(new VirtualFolderInfo
                {
                    ItemId = Guid.NewGuid().ToString(), Name = "Unidentified Root", Locations = [location], CollectionType = CollectionTypeOptions.movies
                }).ToList();
                var (goneRemoved, goneFailed) = host.Service<PlaceholderStubCleanup>().Run();
                Assert(goneRemoved == 1 && goneFailed == 0 && !File.Exists(keptStub),
                    $"With a library location that is {kind} the clean-up still removes the marked stub [removed {goneRemoved}, failed {goneFailed}]");
                if (!Directory.Exists(keptFilm)) unidentified.Add(kind);
            }
            finally
            {
                world.Native.VirtualFoldersHook = null;
                if (!string.IsNullOrEmpty(location)) RemoveFixture(location);
                RemoveFixture(keptFilm);
            }
        }

        var dropped = new[]
        {
            (bindKept, "a title folder another library has as its location through a second bind mount"),
            (dotKept, "a title folder another library has as its location through a link followed by \"..\""),
            (twinKept, "a title folder another library has as its location, walked through a root whose \"..\" reads two ways")
        }.Where(check => !check.Item1).Select(check => check.Item2)
            .Concat(unidentified.Select(kind => $"the folder it emptied in a run with a library location that is {kind}")).ToArray();
        Assert(dropped.Length == 0, "It never removes a folder that is, or may be, a library location under another name [removed: " +
            string.Join("; ", dropped) + "]");

        // The real episode beside the stubs is a title the library holds, so the catalog backfills Old Stubs with it; waiting for
        // that keeps the clean-up below the same on every run.
        async Task<Entry?> OldStubsAsync()
        {
            await using var database = new ModDbContext(dbPath);
            return await database.Entries.AsNoTracking().SingleOrDefaultAsync(entry => entry.MediaType == "series" && entry.TmdbId == 770 &&
                entry.TargetLibraryId == world.Tv.Id);
        }

        await WaitAsync(async () => await OldStubsAsync() is { State: FileState.OnDisk } ? true : null,
            "Old Stubs' real episode is backfilled as a title on disk");

        // The scenario's own fixtures go: removing the series from Jellyfin records its media_missing, as any Delete media does, so
        // once the delete repair has cleared its bindings the backfilled entry and that history go from SQLite.
        Directory.Delete(seriesFolder, true);
        foreach (var item in world.Native.Items.Where(item => item.Path is { } path && path.StartsWith(seriesFolder, StringComparison.Ordinal)).ToArray())
            world.Native.Remove(item);
        var oldStubsId = (await OldStubsAsync())!.Id;
        await WaitAsync(async () =>
        {
            await using var database = new ModDbContext(dbPath);
            return !await database.EntryBindings.AnyAsync(binding => binding.EntryId == oldStubsId) &&
                await database.History.AnyAsync(history => history.EntryId == oldStubsId && history.EventType == "media_missing") ? true : null;
        }, "The delete repair clears Old Stubs' bindings and records it leaving the disk");
        await using (var database = new ModDbContext(dbPath))
        {
            database.History.RemoveRange(database.History.Where(history => history.EntryId == oldStubsId));
            database.Entries.Remove(await database.Entries.SingleAsync(entry => entry.Id == oldStubsId));
            database.Entries.Remove(await database.Entries.SingleAsync(entry => entry.Id == filmId));
            await database.SaveChangesAsync();
        }
    }

    /// <summary>Removes a test fixture if it is there: a link (to a folder or dangling) or a file by unlinking it, a folder with its contents.</summary>
    private static void RemoveFixture(string path)
    {
        if (new FileInfo(path).LinkTarget is not null || File.Exists(path)) File.Delete(path);
        else if (Directory.Exists(path)) Directory.Delete(path, true);
    }

    private static async Task DeleteRepairAsync(World world, string dbPath)
    {
        Guid entryId;
        await using (var database = new ModDbContext(dbPath))
        {
            var entry = new Entry
            {
                MediaType = "series", TmdbId = 660, Title = "Gone Show", Year = 2022, TargetLibraryId = world.Tv.Id,
                MetadataJson = JsonSerializer.Serialize(new TmdbMetadata("series", 660, "Gone Show", new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    null, null, null, null, 760, false, null, 100, [], [],
                    [new TmdbSeason(1, "Season 1", 2, null, null), new TmdbSeason(2, "Season 2", 2, null, null)]))
            };
            database.Entries.Add(entry);
            entryId = entry.Id;
            foreach (var (season, number) in new[] { (1, 1), (1, 2), (2, 3), (2, 4) })
                database.Episodes.Add(new Episode
                {
                    EntryId = entry.Id, TmdbId = 66000 + season * 10 + number, SeasonNumber = season, EpisodeNumber = number,
                    Title = $"Gone {season}x{number}", RuntimeMinutes = 30, AirDate = new DateTime(2022, season + 2, number, 0, 0, 0, DateTimeKind.Utc)
                });
            await database.SaveChangesAsync();
        }

        var seriesFolder = Path.Combine(world.Tv.Location, "Gone Show [tmdbid-660]");
        var seasonOne = Path.Combine(seriesFolder, "Season 01");
        var seasonTwo = Path.Combine(seriesFolder, "Season 02");
        Directory.CreateDirectory(seasonOne);
        Directory.CreateDirectory(seasonTwo);
        foreach (var (folder, season, number) in new[] { (seasonOne, 1, 1), (seasonOne, 1, 2), (seasonTwo, 2, 3), (seasonTwo, 2, 4) })
            await File.WriteAllBytesAsync(Path.Combine(folder, $"Gone Show S{season:00}E{number:00}.mkv"), new byte[4096]);
        world.Native.Scan(seriesFolder);

        async Task<Entry> EntryAsync()
        {
            await using var database = new ModDbContext(dbPath);
            return await database.Entries.AsNoTracking().SingleAsync(value => value.Id == entryId);
        }

        async Task<int> OnDiskAsync()
        {
            await using var database = new ModDbContext(dbPath);
            return await database.Episodes.CountAsync(episode => episode.EntryId == entryId && episode.State == FileState.OnDisk);
        }

        async Task<int> HistoryAsync(string type)
        {
            await using var database = new ModDbContext(dbPath);
            return await database.History.CountAsync(history => history.EntryId == entryId && history.EventType == type);
        }

        await WaitAsync(async () => await OnDiskAsync() == 4 && (await EntryAsync()).State == FileState.OnDisk ? true : null, "Gone Show's four files are bound");
        TestSeries SeriesItem() => world.Native.Items.OfType<TestSeries>().Single(item => item.Path == seriesFolder);
        MediaBrowser.Controller.Entities.TV.Episode[] Real(int season) => world.Native.Items.OfType<MediaBrowser.Controller.Entities.TV.Episode>()
            .Where(item => item.Path is not null && item.Path.StartsWith(seriesFolder + "/", StringComparison.Ordinal) && item.ParentIndexNumber == season)
            .OrderBy(item => item.IndexNumber).ToArray();
        void DeleteSeason(int season, string folder, bool withEpisodes)
        {
            var seasonItem = new Season { Id = Guid.NewGuid(), Name = $"Season {season}", Path = folder, SeriesId = SeriesItem().Id };
            var episodes = Real(season);
            Directory.Delete(folder, true);
            foreach (var episode in episodes)
                if (withEpisodes) world.Native.Remove(episode);
                else world.Native.Forget(episode);
            world.Native.Announce(seasonItem);
        }

        world.Native.Connected[world.Admin.Id] = 0;
        world.Native.Connected[world.MoviesOnly.Id] = 0;
        var removedIds = Real(1).Select(item => item.Id.ToString("N")).ToArray();

        // 1. A season deleted with its episodes announced first and itself last.
        DeleteSeason(1, seasonOne, withEpisodes: true);
        await WaitAsync(async () => await HistoryAsync("episode_media_missing") == 2 ? true : null, "Season 1's two removals are recorded");
        await using (var database = new ModDbContext(dbPath))
        {
            var rows = await database.Episodes.AsNoTracking().Where(episode => episode.EntryId == entryId && episode.SeasonNumber == 1).ToListAsync();
            var rowIds = rows.Select(episode => episode.Id).ToArray();
            Assert(rows.All(episode => episode.State == FileState.None && episode.JellyfinItemId is null) &&
                !await database.EpisodeBindings.AnyAsync(binding => rowIds.Contains(binding.EpisodeId)) &&
                (await EntryAsync()).State == FileState.OnDisk,
                "Deleting Season 1 clears its two bindings once each and leaves the series on disk through Season 2");
        }

        await WaitAsync(() => Task.FromResult(world.Native.SessionMessages.Any(message => message.Users.Contains(world.Admin.Id) &&
            message.Data is LibraryUpdateInfo info && removedIds.All(info.ItemsRemoved.Contains)) ? true : (bool?)null),
            "The administrator is told at once that Season 1's episodes went", 10);
        var heardByMoviesOnly = world.Native.SessionMessages.Where(message => message.Users.Contains(world.MoviesOnly.Id) && message.Data is LibraryUpdateInfo)
            .SelectMany(message => ((LibraryUpdateInfo)message.Data).ItemsRemoved).ToArray();
        Assert(!removedIds.Any(heardByMoviesOnly.Contains), "A user without the TV library hears nothing of the removal");

        // 2. The other season announced alone (its episodes only forgotten): its folder path names every binding under it.
        DeleteSeason(2, seasonTwo, withEpisodes: false);
        await WaitAsync(async () => await OnDiskAsync() == 0 && (await EntryAsync()).State == FileState.None ? true : null,
            "Season 2 announced alone clears the bindings under its folder");
        Assert(await HistoryAsync("episode_media_missing") == 4 && await HistoryAsync("media_missing") == 1 && (await EntryAsync()).JellyfinItemId is null,
            "Each removal is recorded once, and the series once as it leaves the disk " +
            $"[episodes {await HistoryAsync("episode_media_missing")}, series {await HistoryAsync("media_missing")}]");

        // The scenario's own fixtures go: its native items, its entry (the series item, still in its emptied folder, keeps the
        // entry's binding, so it goes from SQLite) and its history.
        if (Directory.Exists(seriesFolder)) Directory.Delete(seriesFolder, true);
        world.Native.Forget(SeriesItem());
        await using (var database = new ModDbContext(dbPath))
        {
            database.History.RemoveRange(database.History.Where(history => history.EntryId == entryId));
            database.Entries.Remove(await database.Entries.SingleAsync(entry => entry.Id == entryId));
            await database.SaveChangesAsync();
        }
    }

    private static void Assert(bool condition, string message) => Phase5.Assert(condition, message);

    private static Task<bool> WaitAsync(Func<Task<bool?>> probe, string message, int seconds = 30) => Phase5.WaitAsync(probe, message, seconds);
}

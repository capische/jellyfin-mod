using System.Text.Json;
using JellyfinMod.Data;
using JellyfinMod.Services;
using JellyfinMod.Services.Placeholders;
using JellyfinMod.Services.Trakt;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using Episode = JellyfinMod.Data.Episode;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// The catalog side of the placeholders as Jellyfin items (P1.FU30), restored after the stub scenarios went (review 2026-10-22),
/// through the same real host, SQLite and real files as the rest of Phase 5:
/// <list type="bullet">
///   <item>the one-time clean-up of the stubs line's files (review P1-1): before it, a marked <c>.disc</c> movie is never taken
///   for the title's file nor due for retention; it removes exactly the marked stubs, never a folder (not even one it emptied),
///   a <c>.disc</c> without the marker or a real file;</item>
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
        CacheRefresh(host, world);
        TraktGuard(host, world);
    }

    /// <summary>
    /// Prod safety fixes review, P1 4 and P2 6: the stock Trakt plugin's settings get the placeholder exclusion on the object it runs
    /// with, saved by the plugin's own save, never by putting back a copy; and when its settings cannot take it (another shape),
    /// the placeholders are removed so it finds none to send, real items kept. The stock plugin is a stand-in of its settings'
    /// shape (v33: <c>TraktUsers[].LocationsExcluded</c>); the live save path is checked against the real plugin on an environment.
    /// </summary>
    private static void TraktGuard(PluginHost host, World world)
    {
        // A real series with a placeholder episode under it, as the placeholder sync makes one for a missing episode.
        var real = new MediaBrowser.Controller.Entities.TV.Series
        {
            Id = Guid.NewGuid(), Name = "Guard Show", Path = Path.Combine(world.Tv.Location, "Guard Show [tmdbid-99001]")
        };
        var placeholder = new MediaBrowser.Controller.Entities.TV.Episode
        {
            Id = Guid.NewGuid(), Name = "Guard Missing", Path = PlaceholderItems.EpisodePath(real.Id, 1, 1), IsPlaceHolder = true,
            SeriesId = real.Id, ParentIndexNumber = 1, IndexNumber = 1
        };
        world.Native.Add(world.Tv, real);
        world.Native.Add(world.Tv, placeholder);
        var library = host.Service<MediaBrowser.Controller.Library.ILibraryManager>();
        try
        {
            var user = new StandInTraktUser { LocationsExcluded = ["/media/other"], PostUnwatchedHistory = true };
            var settings = new StandInTraktSettings { TraktUsers = [user] };
            var stock = new StandInTrakt(settings);
            var guard = GuardFor(stock);
            Assert(guard.Enforce() && ReferenceEquals(stock.Configuration, settings) &&
                user.LocationsExcluded.SequenceEqual(["/media/other", PlaceholderItems.Scheme]) && user.PostUnwatchedHistory &&
                stock.Saves == 1 && stock.Updates == 0 && library.GetItemById(placeholder.Id) is not null,
                $"The exclusion is added to the settings the Trakt plugin runs with and saved by its own save, no copy put back: saves {stock.Saves}, " +
                $"replacements {stock.Updates}, excluded [{string.Join(", ", user.LocationsExcluded)}]");
            Assert(guard.Enforce() && stock.Saves == 1, "With the exclusion in place nothing is saved again");

            var wrong = new StandInTrakt(new MediaBrowser.Model.Plugins.BasePluginConfiguration());
            var enforced = GuardFor(wrong).Enforce();
            Assert(enforced && library.GetItemById(placeholder.Id) is null && library.GetItemById(real.Id) is not null &&
                wrong.Saves == 0 && wrong.Updates == 0,
                "Settings of another shape fail closed: the placeholders are removed (none is left, so the Trakt plugin is safe), real items " +
                "kept, the Trakt plugin's settings untouched " +
                $"[enforced {enforced}, placeholder kept {library.GetItemById(placeholder.Id) is not null}, real kept {library.GetItemById(real.Id) is not null}]");

            // Codex round 3, P2 5: settings an administrator installs while the exclusion's save runs (BasePlugin's save reads the
            // object before its lock, so it writes the older one) are saved again, with the exclusion, and end up on disk.
            var replacedUser = new StandInTraktUser { LocationsExcluded = ["/media/b"] };
            var replacement = new StandInTraktSettings { TraktUsers = [replacedUser] };
            var racing = new StandInTrakt(new StandInTraktSettings { TraktUsers = [new StandInTraktUser()] });
            racing.DuringSave = () => { if (racing.Saves == 1) racing.Replace(replacement); };
            Assert(GuardFor(racing).Enforce() && racing.Saves == 2 && ReferenceEquals(racing.Configuration, replacement) &&
                ReferenceEquals(racing.LastWritten, replacement) && replacedUser.LocationsExcluded.SequenceEqual(["/media/b", PlaceholderItems.Scheme]),
                $"Settings replaced during the exclusion's save are saved again and are what is written last: saves {racing.Saves}, " +
                $"last written is the replacement {ReferenceEquals(racing.LastWritten, replacement)}");

            // Codex round 3, P1 4: when the exclusion fails and a placeholder cannot be removed, what is left is counted and the
            // Trakt plugin's tasks are cancelled before they start; another task runs; once it is removed, the tasks run again.
            var stuck = new MediaBrowser.Controller.Entities.TV.Episode
            {
                Id = Guid.NewGuid(), Name = "Guard Stuck", Path = PlaceholderItems.EpisodePath(real.Id, 1, 2), IsPlaceHolder = true,
                SeriesId = real.Id, ParentIndexNumber = 1, IndexNumber = 2
            };
            world.Native.Add(world.Tv, stuck);
            world.Native.Undeletable.Add(stuck.Id);
            EventHandler<Jellyfin.Data.Events.GenericEventArgs<MediaBrowser.Model.Tasks.IScheduledTaskWorker>>? executing = null;
            var cancelled = new List<string>();
            var taskManager = Stub<MediaBrowser.Model.Tasks.ITaskManager>.Create((method, arguments) =>
            {
                var handler = arguments is { Length: 1 } ? arguments[0] as EventHandler<Jellyfin.Data.Events.GenericEventArgs<MediaBrowser.Model.Tasks.IScheduledTaskWorker>> : null;
                if (method.Name == "add_TaskExecuting") executing += handler;
                else if (method.Name == "remove_TaskExecuting") executing -= handler;
                else if (method.Name == "Cancel") cancelled.Add(((MediaBrowser.Model.Tasks.IScheduledTaskWorker)arguments![0]!).Name);
                return null;
            });
            var failing = GuardFor(new StandInTrakt(new MediaBrowser.Model.Plugins.BasePluginConfiguration()), taskManager);
            failing.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
            try
            {
                Assert(!failing.Enforce() && library.GetItemById(stuck.Id) is not null,
                    "A placeholder that cannot be removed is counted: the guard does not report the Trakt plugin safe");
                foreach (var key in new[] { TraktStockPlugin.ExportTaskKey, TraktStockPlugin.SyncTaskKey, "RefreshLibrary" })
                    executing!(taskManager, new(Worker(key)));
                Assert(cancelled.SequenceEqual([TraktStockPlugin.ExportTaskKey, TraktStockPlugin.SyncTaskKey]),
                    $"Both Trakt tasks are cancelled before they start while a placeholder is left, another task is not: [{string.Join(", ", cancelled)}]");
                world.Native.Undeletable.Remove(stuck.Id);
                executing!(taskManager, new(Worker(TraktStockPlugin.ExportTaskKey)));
                Assert(cancelled.Count == 2 && library.GetItemById(stuck.Id) is null,
                    "Once the placeholder can be removed it is, and the Trakt task runs");
            }
            finally
            {
                failing.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
                world.Native.Undeletable.Remove(stuck.Id);
                if (library.GetItemById(stuck.Id) is not null) world.Native.Forget(stuck);
                // The guard set the placeholder gate to its own check; a guard with no Trakt plugin puts back one that always allows.
                var restore = GuardFor(null);
                restore.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
                restore.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
            }
        }
        finally
        {
            world.Native.Forget(placeholder);
            world.Native.Forget(real);
        }

        static MediaBrowser.Model.Tasks.IScheduledTaskWorker Worker(string key)
        {
            var task = Stub<MediaBrowser.Model.Tasks.IScheduledTask>.Create((method, _) => method.Name == "get_Key" ? key : null);
            return Stub<MediaBrowser.Model.Tasks.IScheduledTaskWorker>.Create((method, _) => method.Name switch
            {
                "get_ScheduledTask" => task, "get_Name" => key, _ => null
            });
        }

        TraktPlaceholderGuard GuardFor(StandInTrakt? stock, MediaBrowser.Model.Tasks.ITaskManager? tasks = null)
        {
            var local = new MediaBrowser.Common.Plugins.LocalPlugin(world.Folder, true, new MediaBrowser.Common.Plugins.PluginManifest
            {
                Id = TraktStockPlugin.PluginId, Name = "Trakt", Version = "33.0.0.0", Status = MediaBrowser.Model.Plugins.PluginStatus.Active
            }) { Instance = stock };
            var plugins = Stub<MediaBrowser.Common.Plugins.IPluginManager>.Create((method, _) =>
                method.Name == "get_Plugins" ? (stock is null ? Array.Empty<MediaBrowser.Common.Plugins.LocalPlugin>() : new[] { local }) : null);
            return new TraktPlaceholderGuard(new TraktStockPlugin(plugins, Microsoft.Extensions.Logging.Abstractions.NullLogger<TraktStockPlugin>.Instance),
                tasks ?? Stub<MediaBrowser.Model.Tasks.ITaskManager>.Create((_, _) => null), library, host.Service<ReconciliationLibraryLock>(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<TraktPlaceholderGuard>.Instance);
        }
    }

    /// <summary>The stock Trakt plugin as JellyfinMod sees it: its id, and settings it saves with its own save.</summary>
    private sealed class StandInTrakt(MediaBrowser.Model.Plugins.BasePluginConfiguration configuration)
        : MediaBrowser.Common.Plugins.IPlugin, MediaBrowser.Common.Plugins.IHasPluginConfiguration
    {
        /// <summary>Gets or sets what happens between the save reading its settings and writing them (another save, a replacement).</summary>
        public Action? DuringSave { get; set; }

        /// <summary>Gets the settings object the last save wrote.</summary>
        public MediaBrowser.Model.Plugins.BasePluginConfiguration? LastWritten { get; private set; }

        /// <summary>Replaces the settings in memory, as BasePlugin's UpdateConfiguration does before its own save.</summary>
        public void Replace(MediaBrowser.Model.Plugins.BasePluginConfiguration replacement) => configuration = replacement;

        public int Saves { get; private set; }

        public int Updates { get; private set; }

        public string Name => "Trakt";

        public string Description => "Stand-in";

        public Guid Id => TraktStockPlugin.PluginId;

        public Version Version => new(33, 0, 0, 0);

        public string AssemblyFilePath => string.Empty;

        public bool CanUninstall => false;

        public string DataFolderPath => string.Empty;

        public Type ConfigurationType => configuration.GetType();

        public MediaBrowser.Model.Plugins.BasePluginConfiguration Configuration => configuration;

        public MediaBrowser.Model.Plugins.PluginInfo GetPluginInfo() => null!;

        public void OnUninstalling()
        {
        }

        public void UpdateConfiguration(MediaBrowser.Model.Plugins.BasePluginConfiguration replacement) => Updates++;

        public void SaveConfiguration()
        {
            // BasePlugin.SaveConfiguration(): reads the object, then takes its lock and writes what it read.
            var read = configuration;
            Saves++;
            DuringSave?.Invoke();
            LastWritten = read;
        }
    }

    private sealed class StandInTraktSettings : MediaBrowser.Model.Plugins.BasePluginConfiguration
    {
        public StandInTraktUser[] TraktUsers { get; set; } = [];
    }

    private sealed class StandInTraktUser
    {
        public string[] LocationsExcluded { get; set; } = [];

        public bool PostUnwatchedHistory { get; set; }
    }

    /// <summary>
    /// Prod safety fixes review, P1 3: a new item's stale cached user data is corrected in the cache alone. Nothing is saved, so a
    /// play saved by someone else between the plugin's read and its correction is never overwritten. The cache is modelled on
    /// Jellyfin 12.4's <c>UserDataManager</c> (its source, not a running server).
    /// </summary>
    private static void CacheRefresh(PluginHost host, World world)
    {
        var user = world.Admin;
        var movie = new MediaBrowser.Controller.Entities.Movies.Movie
        {
            Id = Guid.NewGuid(), Name = "Cache Check", Path = Path.Combine(world.Movies.Location, "Cache Check (2020)", "Cache Check (2020).mkv")
        };
        movie.UserData = [new Jellyfin.Database.Implementations.Entities.UserData
        {
            ItemId = movie.Id, UserId = user.Id, CustomDataKey = "cache-check", Played = true, Item = null!, User = null!
        }];
        var key = (user.Id, movie.Id);
        var played = new DateTime(2026, 11, 1, 20, 0, 0, DateTimeKind.Utc);
        world.Native.UserData[key] = new UserItemData { Key = "cache-check", Played = true, PlayCount = 2, LastPlayedDate = played, IsFavorite = true };
        var stale = new UserItemData { Key = "cache-check" };
        world.Native.UserDataCache[key] = stale;
        world.Native.Add(world.Movies, movie);
        var savesBefore = world.Native.SavedUserData.Count;
        var userData = host.Service<MediaBrowser.Controller.Library.IUserDataManager>();
        var users = host.Service<MediaBrowser.Controller.Library.IUserManager>();
        var library = host.Service<MediaBrowser.Controller.Library.ILibraryManager>();
        try
        {
            var refreshed = PlaceholderUserData.RefreshCache(userData, users, library, movie.Id, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            Assert(refreshed == 1 && ReferenceEquals(world.Native.UserDataCache[key], stale) && stale.Played && stale.PlayCount == 2 &&
                stale.LastPlayedDate == played && stale.IsFavorite && world.Native.SavedUserData.Count == savesBefore,
                $"A stale cached record is corrected in place and nothing is saved (prod safety fixes P1 3): refreshed {refreshed}, " +
                $"played {stale.Played}, saves {world.Native.SavedUserData.Count - savesBefore}");

            // Another writer saves a resume point right after the plugin read the stored rows: its save stays, and the cache holds it.
            var staleAgain = new UserItemData { Key = "cache-check" };
            world.Native.UserDataCache[key] = staleAgain;
            var newer = new UserItemData { Key = "cache-check", Played = false, PlaybackPositionTicks = 12_345, LastPlayedDate = played.AddDays(1) };
            var read = world.Native.UserData[key];
            world.Native.UserDataReading = (_, item) =>
            {
                if (item.Id != movie.Id) return null;
                world.Native.UserDataReading = null;
                world.Native.UserData[key] = newer;
                world.Native.UserDataCache[key] = newer;
                return read;
            };
            refreshed = PlaceholderUserData.RefreshCache(userData, users, library, movie.Id, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            Assert(ReferenceEquals(world.Native.UserData[key], newer) && ReferenceEquals(world.Native.UserDataCache[key], newer) &&
                newer.PlaybackPositionTicks == 12_345 && !newer.Played && world.Native.SavedUserData.Count == savesBefore,
                $"A save made between the plugin's read and its correction is never overwritten (prod safety fixes P1 3): refreshed {refreshed}, " +
                $"stored position {world.Native.UserData[key].PlaybackPositionTicks}, saves {world.Native.SavedUserData.Count - savesBefore}");
        }
        finally
        {
            world.Native.UserDataReading = null;
            world.Native.Forget(movie);
            world.Native.UserData.TryRemove(key, out _);
            world.Native.UserDataCache.TryRemove(key, out _);
        }
    }

    private static async Task StubCleanupAsync(PluginHost host, HttpClient admin, World world, string dbPath)
    {
        var inUse = FillEmptyLibraries(world);
        try
        {
            await StubCleanupCoreAsync(host, admin, world, dbPath);
        }
        finally
        {
            foreach (var path in inUse) RemoveFixture(path);
            foreach (var location in world.Native.Libraries.Select(library => library.Location).Distinct())
                RemoveFixture(Path.Combine(location, UnixFileInspector.QuarantineFolderName));
        }
    }

    /// <summary>
    /// The fixture libraries as libraries in use: one with nothing in it (the far library of the cross-filesystem checks) gets a dot
    /// file, which no scan takes for media, so the clean-up does not read it as a mount point without its disk. Returns what to
    /// remove afterwards, files first.
    /// </summary>
    private static List<string> FillEmptyLibraries(World world)
    {
        var made = new List<string>();
        foreach (var location in world.Native.Libraries.Select(library => library.Location).Distinct())
        {
            if (!Directory.Exists(location))
            {
                Directory.CreateDirectory(location);
                made.Add(location);
            }
            else if (Directory.EnumerateFileSystemEntries(location).Any())
            {
                continue;
            }

            var keep = Path.Combine(location, ".jfmod-p5-in-use");
            File.WriteAllText(keep, string.Empty);
            made.Insert(0, keep);
        }

        return made;
    }

    private static async Task StubCleanupCoreAsync(PluginHost host, HttpClient admin, World world, string dbPath)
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
        try
        {
            foreach (var empty in userSeriesSeasons.Append(userSeason).Append(userFilm)) Directory.CreateDirectory(empty);

            var filmItem = world.Native.Items.Single(item => item.Path == filmStub).Id;
            var (removed, failed, complete) = host.Service<PlaceholderStubCleanup>().Run();
            // Until Jellyfin's scan drops it, the removed stub's item is still there with no file: it is not the movie's file either.
            await host.Service<JellyfinItemReconciliationRunner>().ReconcileAsync(filmItem, CancellationToken.None);
            await using (var database = new ModDbContext(dbPath))
            {
                var film = await database.Entries.AsNoTracking().SingleAsync(entry => entry.Id == filmId);
                Assert(film.State != FileState.OnDisk && !await database.EntryBindings.AnyAsync(binding => binding.EntryId == filmId),
                    $"A removed stub's item that Jellyfin still lists is never taken for the movie's file [state {film.State}]");
            }

            Assert(removed == 4 && failed == 0 && complete && stubs.All(stub => !File.Exists(stub)),
                $"The clean-up removes the four marked stubs and walks every location [removed {removed}, failed {failed}, complete {complete}]");
            Assert(File.Exists(real) && File.Exists(mine), "It leaves the real file and a .disc without the marker");
            // Nothing is unlinked (prod safety fixes review, P1 5): each stub is moved, bytes intact, into the quarantine of the
            // library location it was in, which Jellyfin's scan skips as a dot folder.
            var quarantined = stubs.Select(stub => (Stub: stub, Held: Directory.GetFiles(
                Path.Combine(stub == filmStub ? world.Movies.Location : world.Tv.Location, UnixFileInspector.QuarantineFolderName),
                "*-" + Path.GetFileName(stub)))).ToArray();
            Assert(quarantined.All(item => item.Held.Length == 1 && File.ReadAllText(item.Held[0]) == stubBody),
                "Each removed stub is in its library location's quarantine with its bytes intact [missing: " +
                string.Join(", ", quarantined.Where(item => item.Held.Length != 1).Select(item => Path.GetFileName(item.Stub))) + "]");
            // Only stub files are ever deleted (user, 2026-11-29: "never delete folders, only delete stub files (for now)"): the
            // season and title folders the removal emptied, the user's own empty folders and the library locations all stay.
            var kept = new[] { seasonOne, seasonTwo, seriesFolder, filmFolder, userSeason, userFilm, world.Movies.Location, world.Tv.Location }
                .Concat(userSeriesSeasons).ToArray();
            Assert(kept.All(Directory.Exists),
                "It removes no folder: the season and title folders it emptied, the user's empty folders and the library locations stay [missing: " +
                string.Join(", ", kept.Where(path => !Directory.Exists(path))) + "]");
            // The clean-up removes no Jellyfin item itself: it reports each folder it removed a stub from, and Jellyfin's scan of
            // it (as the test host's, which deletes an item's trickplay folder as Jellyfin does) drops the stubs' items.
            var reported = new[] { filmFolder, seasonOne, seasonTwo };
            Assert(reported.All(folder => world.Native.ScanRequests.Contains(folder)),
                "Each folder the clean-up removed a stub from is reported to Jellyfin's library monitor");
            foreach (var folder in reported) world.Native.Scan(folder);
            Assert(!world.Native.Items.Any(item => item.Path is { } path && stubs.Contains(path)),
                "Jellyfin's scan of those folders drops the removed stubs' items");
            Assert(host.Service<PlaceholderStubCleanup>().Run() == (0, 0, true), "A second run finds nothing more to remove");
        }
        finally
        {
            foreach (var path in new[] { userSeries, userSeason, userFilm, filmFolder }) RemoveFixture(path);
        }

        // A library location that another library's walk reaches as a title folder, and one it reaches as a season folder (review
        // P1, 2026-11-28): their last stubs go, and the folders stay like every other.
        var overlapFilm = Path.Combine(world.Movies.Location, "Overlap Film (2022) [tmdbid-772]");
        var overlapSeries = Path.Combine(world.Tv.Location, "Overlap Show [tmdbid-773]");
        var overlapSeason = Path.Combine(overlapSeries, "Season 01");
        var overlapStubs = new[] { Path.Combine(overlapFilm, "Overlap Film (2022) [tmdbid-772].disc"), Path.Combine(overlapSeason, "Overlap Show S01E01.disc") };
        world.Native.VirtualFoldersHook = folders => folders.Concat(new[]
        {
            Library("Film Root", CollectionTypeOptions.movies, overlapFilm),
            Library("Season Root", CollectionTypeOptions.tvshows, overlapSeason)
        }).ToList();
        // The host has no plugin instance, so the clean-up's done flag is never set here and it runs again. Every fixture is made
        // inside the try, so a failed check still takes them all away.
        try
        {
            foreach (var folder in new[] { overlapFilm, overlapSeason }) Directory.CreateDirectory(folder);
            foreach (var stub in overlapStubs) await File.WriteAllTextAsync(stub, stubBody);
            var (overlapRemoved, overlapFailed, _) = host.Service<PlaceholderStubCleanup>().Run();
            Assert(overlapRemoved == 2 && overlapFailed == 0 && overlapStubs.All(stub => !File.Exists(stub)),
                $"With overlapping library locations the clean-up removes the two marked stubs [removed {overlapRemoved}, failed {overlapFailed}]");
            Assert(Directory.Exists(overlapFilm) && Directory.Exists(overlapSeason) && Directory.Exists(overlapSeries),
                "It leaves the emptied folders that are library locations, and the series folder, in place");
        }
        finally
        {
            world.Native.VirtualFoldersHook = null;
            foreach (var path in new[] { overlapFilm, overlapSeries }) RemoveFixture(path);
        }

        // What the clean-up keeps (Codex review of 61534e1): a stub with a trickplay folder named like it beside it, which Jellyfin's
        // removal of the stub's item would delete (the test host's DeleteItem does so too), stays with its item; so do a marked file
        // with a second hardlink and a file that starts with the marker but not with the marker line. A library location that is
        // not there, or a configured path missing from the resolved locations though their count matches (two shortcuts naming one
        // folder), may be another name of a stub's folder: the run removes nothing and is not recorded as done (Codex review 5).
        var media = Path.GetDirectoryName(world.Movies.Location)!;
        var tag = Guid.NewGuid().ToString("N")[..8];
        var keepFolder = Path.Combine(world.Movies.Location, "Keep Film (2020) [tmdbid-781]");
        var trickStub = Path.Combine(keepFolder, "Keep Film (2020) [tmdbid-781].disc");
        var trickplay = Path.Combine(keepFolder, "Keep Film (2020) [tmdbid-781].trickplay");
        var trickImage = Path.Combine(trickplay, "320 - 10x10", "0.jpg");
        var linkedStub = Path.Combine(keepFolder, "Keep Film linked.disc");
        var linkedOther = Path.Combine(media, "keep-linked-" + tag + ".disc");
        var prefixed = Path.Combine(keepFolder, "Keep Film prefixed.disc");
        var goneFolder = Path.Combine(world.Movies.Location, "Gone Film (2020) [tmdbid-782]");
        var goneStub = Path.Combine(goneFolder, "Gone Film (2020) [tmdbid-782].disc");
        var missingLocation = Path.Combine(media, "unmounted-" + tag);
        var goneLink = Path.Combine(world.Movies.Location, "Gone Film link " + tag);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(trickImage)!);
            Directory.CreateDirectory(goneFolder);
            await File.WriteAllBytesAsync(trickImage, new byte[16]);
            await File.WriteAllTextAsync(trickStub, stubBody);
            await File.WriteAllTextAsync(linkedStub, stubBody);
            Assert(new UnixFileInspector().Link(linkedStub, linkedOther).Linked, "The marked file gets a second hardlink for the test");
            await File.WriteAllTextAsync(prefixed, PlaceholderStubCleanup.Marker + "<discstub><message>mine</message></discstub>\n");
            await File.WriteAllTextAsync(goneStub, stubBody);
            world.Native.Scan(trickStub);
            world.Native.Scan(goneStub);
            Assert(world.Native.Items.Any(item => item.Path == trickStub) && world.Native.Items.Any(item => item.Path == goneStub),
                "The stub beside the trickplay folder and the ordinary stub have their Jellyfin items");

            var marked = new[] { trickStub, linkedStub, prefixed, goneStub };
            world.Native.VirtualFoldersHook = folders => folders.Append(Library("Unmounted", CollectionTypeOptions.movies, missingLocation)).ToList();
            var unmounted = host.Service<PlaceholderStubCleanup>().Run();
            Assert(unmounted == (0, 0, false) && marked.All(File.Exists),
                $"With a library location that is not there the clean-up removes nothing and is not done [{unmounted}]");
            // Any library counts, whatever its type, though only movie and TV libraries have their stubs removed (Codex review 8, P2 3).
            world.Native.VirtualFoldersHook = folders => folders.Append(Library("Music", CollectionTypeOptions.music, missingLocation)).ToList();
            var music = host.Service<PlaceholderStubCleanup>().Run();
            Assert(music == (0, 0, false) && marked.All(File.Exists),
                $"With a music library's location not there the clean-up removes nothing and is not done [{music}]");
            // A library whose configured paths cannot be read (Jellyfin answers an unreadable options.xml with empty ones) may hide a
            // location missing from the resolved ones (Codex review 8, P2 2).
            world.Native.VirtualFoldersHook = folders => folders.Select(folder => folder.ItemId == world.Movies.Id.ToString()
                ? new VirtualFolderInfo { ItemId = folder.ItemId, Name = folder.Name, Locations = folder.Locations, CollectionType = folder.CollectionType,
                    LibraryOptions = new MediaBrowser.Model.Configuration.LibraryOptions() }
                : folder).ToList();
            var noOptions = host.Service<PlaceholderStubCleanup>().Run();
            Assert(noOptions == (0, 0, false) && marked.All(File.Exists),
                $"With a library's configured paths unreadable the clean-up removes nothing and is not done [{noOptions}]");
            world.Native.VirtualFoldersHook = folders => folders.Append(new VirtualFolderInfo
            {
                ItemId = Guid.NewGuid().ToString(), Name = "Two Shortcuts", Locations = [world.Movies.Location, world.Movies.Location],
                CollectionType = CollectionTypeOptions.movies,
                LibraryOptions = new MediaBrowser.Model.Configuration.LibraryOptions
                {
                    PathInfos = [new MediaBrowser.Model.Configuration.MediaPathInfo(world.Movies.Location + "/"),
                        new MediaBrowser.Model.Configuration.MediaPathInfo(missingLocation)]
                }
            }).ToList();
            var shortcuts = host.Service<PlaceholderStubCleanup>().Run();
            Assert(shortcuts == (0, 0, false) && marked.All(File.Exists),
                $"With a configured path missing from as many resolved locations the clean-up removes nothing and is not done [{shortcuts}]");
            world.Native.VirtualFoldersHook = null;

            // A folder link Jellyfin's scan follows names the stub's folder in a way the walk does not take, so a version group kept
            // under that name could not be looked up: the stub stays, counted as not removed, and the run is not done (Codex review 8,
            // P2 1). The link itself is left alone.
            Directory.CreateSymbolicLink(goneLink, goneFolder);
            var linkedRun = host.Service<PlaceholderStubCleanup>().Run();
            Assert(linkedRun == (0, 1, true) && marked.All(File.Exists) && new FileInfo(goneLink).LinkTarget is not null,
                $"With a folder link leading to a stub's folder the clean-up keeps that stub and counts it as not removed [{linkedRun}]");
            File.Delete(goneLink);

            var (keepRemoved, keepFailed, keepComplete) = host.Service<PlaceholderStubCleanup>().Run();
            Assert(keepRemoved == 1 && keepFailed == 0 && !File.Exists(goneStub) && world.Native.ScanRequests.Contains(goneFolder),
                $"With every location back the clean-up removes the ordinary marked stub and reports its folder [removed {keepRemoved}, failed {keepFailed}]");
            world.Native.Scan(goneFolder);
            Assert(!world.Native.Items.Any(item => item.Path == goneStub), "Jellyfin's scan drops the removed stub's item");
            Assert(!world.Native.ScanRequests.Contains(keepFolder),
                "Nothing was removed from the folder of the kept files, so Jellyfin is asked to scan nothing there");
            Assert(Directory.Exists(trickplay) && File.Exists(trickImage),
                "The trickplay folder named like a stub survives: the stub's Jellyfin item, whose removal would delete it, is not removed");
            Assert(File.Exists(trickStub) && world.Native.Items.Any(item => item.Path == trickStub),
                "The stub beside that trickplay folder stays, with its item");
            Assert(File.Exists(linkedStub) && File.Exists(linkedOther), "A marked file with a second hardlink is kept, both names");
            Assert(File.Exists(prefixed), "A file that starts with the marker but not with the marker line is kept");
            Assert(Directory.Exists(goneFolder) && Directory.Exists(keepFolder), "Their folders stay");
            Assert(keepComplete, "That run walks every location and folder");

            // A folder a link leads to keeps its stubs on every name the walk reaches them by, not only below the link's target
            // (Codex review 9, P2): a link in one library's location leads to another TV library's location, and a third library's
            // location is a series folder in it through the second mount of the same folder, so the series' season is a title folder
            // there with no link above it, under another path. Jellyfin may keep the episode stub's version group under the link's
            // name; the stub stays on both walks, counted twice as not removed.
            var linkedTv = Path.Combine(Environment.GetEnvironmentVariable("JFMOD_ALIAS_A")!, "linked-tv-" + tag);
            var linkedSeries = Path.Combine(linkedTv, "tv", "Linked Show [tmdbid-784]");
            var mountedSeries = Path.Combine(Environment.GetEnvironmentVariable("JFMOD_ALIAS_B")!, "linked-tv-" + tag, "tv", "Linked Show [tmdbid-784]");
            var linkedEpisode = Path.Combine(linkedSeries, "Season 01", "Linked Show S01E01.disc");
            var curatedLink = Path.Combine(linkedTv, "curated", "Linked TV");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(linkedEpisode)!);
                Directory.CreateDirectory(Path.GetDirectoryName(curatedLink)!);
                await File.WriteAllTextAsync(linkedEpisode, stubBody);
                Directory.CreateSymbolicLink(curatedLink, Path.Combine(linkedTv, "tv"));
                world.Native.VirtualFoldersHook = folders => folders.Concat(new[]
                {
                    Library("Linked TV", CollectionTypeOptions.tvshows, Path.Combine(linkedTv, "tv")),
                    Library("Curated", CollectionTypeOptions.tvshows, Path.Combine(linkedTv, "curated")),
                    Library("Series Root", CollectionTypeOptions.tvshows, mountedSeries)
                }).ToList();
                var everyName = host.Service<PlaceholderStubCleanup>().Run();
                Assert(Directory.Exists(mountedSeries), "The second mount shows the series folder");
                Assert(everyName == (0, 2, true) && File.Exists(linkedEpisode) && new FileInfo(curatedLink).LinkTarget is not null && marked.Where(stub => stub != goneStub).All(File.Exists),
                    $"A stub below a folder a link leads to stays on every walk that reaches it, also where no link is above it [{everyName}]");
            }
            finally
            {
                world.Native.VirtualFoldersHook = null;
                RemoveFixture(curatedLink);
                RemoveFixture(linkedTv);
            }
        }
        finally
        {
            world.Native.VirtualFoldersHook = null;
            foreach (var item in world.Native.Items.Where(item => item.Path is { } path &&
                         (path.StartsWith(keepFolder + "/", StringComparison.Ordinal) || path.StartsWith(goneFolder + "/", StringComparison.Ordinal))).ToArray())
                world.Native.Remove(item);
            foreach (var path in new[] { goneLink, keepFolder, goneFolder, linkedOther }) RemoveFixture(path);
        }

        // A stub in a version group stays, with its item, since Jellyfin's removal of it would promote or delete the other version
        // (Codex re-review of 000ff42); reconciliation binds the group's real file and never the stub as a version (round 4).
        var groupFolder = Path.Combine(world.Movies.Location, "Group Film (2021) [tmdbid-783]");
        // The real file sorts first, so it is the main item and the stub its alternate.
        var groupStub = Path.Combine(groupFolder, "Group Film (2021) [tmdbid-783] - zz.disc");
        var groupFile = Path.Combine(groupFolder, "Group Film (2021) [tmdbid-783] - 1080p.mkv");
        async Task<Entry?> GroupEntryAsync()
        {
            await using var database = new ModDbContext(dbPath);
            return await database.Entries.AsNoTracking().SingleOrDefaultAsync(entry => entry.MediaType == "movie" && entry.TmdbId == 783 &&
                entry.TargetLibraryId == world.Movies.Id);
        }

        try
        {
            Directory.CreateDirectory(groupFolder);
            await File.WriteAllTextAsync(groupStub, stubBody);
            await File.WriteAllBytesAsync(groupFile, new byte[4096]);
            world.Native.Scan(groupFolder);
            var main = world.Native.Items.OfType<MediaBrowser.Controller.Entities.Movies.Movie>().Single(item => item.Path == groupFile);
            Assert(main.LocalAlternateVersions.Contains(groupStub), "The marked stub is an alternate version of the real file");
            var (groupRemoved, groupFailed, groupComplete) = host.Service<PlaceholderStubCleanup>().Run();
            Assert(groupRemoved == 0 && groupFailed == 0 && groupComplete && File.Exists(groupStub) && world.Native.Items.Any(item => item.Path == groupStub),
                $"A marked stub in a version group stays, with its item, in a run that walked everything [removed {groupRemoved}, failed {groupFailed}, complete {groupComplete}]");
            // The library configured as ".../media/./movies": Jellyfin keeps the shortcut's spelling, but stores its items under the
            // full path (FileSystemInfo.FullName), so the group is still found (Codex review 5, P2 3).
            var dotted = Path.Combine(Path.GetDirectoryName(world.Movies.Location)!, ".", Path.GetFileName(world.Movies.Location));
            world.Native.VirtualFoldersHook = folders => folders.Select(folder => folder.ItemId == world.Movies.Id.ToString()
                ? new VirtualFolderInfo { ItemId = folder.ItemId, Name = folder.Name, Locations = [dotted], CollectionType = folder.CollectionType,
                    LibraryOptions = new MediaBrowser.Model.Configuration.LibraryOptions { PathInfos = [new MediaBrowser.Model.Configuration.MediaPathInfo(dotted)] } }
                : folder).ToList();
            var (dottedRemoved, dottedFailed, dottedComplete) = host.Service<PlaceholderStubCleanup>().Run();
            world.Native.VirtualFoldersHook = null;
            Assert(dottedRemoved == 0 && dottedFailed == 0 && dottedComplete && File.Exists(groupStub),
                $"Through a location spelled with \"./\" the stub in a version group stays too, in a run that walked everything [removed {dottedRemoved}, failed {dottedFailed}, complete {dottedComplete}]");
            await host.Service<JellyfinItemReconciliationRunner>().ReconcileAsync(main.Id, CancellationToken.None);
            await WaitAsync(async () =>
            {
                if (await GroupEntryAsync() is not { State: FileState.OnDisk } entry) return null;
                await using var database = new ModDbContext(dbPath);
                var paths = await database.EntryBindings.Where(binding => binding.EntryId == entry.Id).Select(binding => binding.MediaPath).ToListAsync();
                return paths.Contains(groupFile) && !paths.Contains(groupStub) ? true : null;
            }, "Reconciliation binds the real file of a group with a kept stub, and never the stub as a version");

            // A server upgraded from the stubs line, where reconciliation had already bound the marked stub as the group's second
            // version (Codex review 5, P2 4): while its marker cannot be read the row stays; once it reads as marked, reconciliation
            // drops it and keeps the real file's.
            var stubItem = world.Native.Items.Single(item => item.Path == groupStub).Id;
            var groupId = (await GroupEntryAsync())!.Id;
            await using (var database = new ModDbContext(dbPath))
            {
                database.EntryBindings.Add(new EntryBinding
                {
                    EntryId = groupId, JellyfinItemId = stubItem, TargetLibraryId = world.Movies.Id, VersionGroupId = main.Id,
                    OwnerItemId = main.Id, MediaPath = groupStub
                });
                await database.SaveChangesAsync();
            }

            async Task<bool> StubBoundAsync()
            {
                await using var database = new ModDbContext(dbPath);
                return await database.EntryBindings.AnyAsync(binding => binding.EntryId == groupId && binding.JellyfinItemId == stubItem);
            }

            if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Phase 5 runs on Linux");
            File.SetUnixFileMode(groupStub, UnixFileMode.None);
            try
            {
                Assert(PlaceholderStubCleanup.MayBeStubFile(groupStub) && !PlaceholderStubCleanup.IsStubFile(groupStub),
                    "Precondition: the stub's marker cannot be read (this case needs a test process that is not root)");
                await host.Service<JellyfinItemReconciliationRunner>().ReconcileAsync(main.Id, CancellationToken.None);
                Assert(await StubBoundAsync(), "A binding recorded for a stub whose marker cannot be read stays");
            }
            finally
            {
                File.SetUnixFileMode(groupStub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            }

            await host.Service<JellyfinItemReconciliationRunner>().ReconcileAsync(main.Id, CancellationToken.None);
            await WaitAsync(async () =>
            {
                await using var database = new ModDbContext(dbPath);
                var paths = await database.EntryBindings.Where(binding => binding.EntryId == groupId).Select(binding => binding.MediaPath).ToListAsync();
                return paths.Contains(groupFile) && !await StubBoundAsync() ? true : null;
            }, "Reconciliation drops the binding an earlier version recorded for the marked stub, and keeps the real file's");
            await using (var database = new ModDbContext(dbPath))
                Assert(await database.History.AnyAsync(history => history.EntryId == groupId && history.EventType == "representations_reconciled" &&
                        history.Summary == "Updated native media representations" && history.Data != null && history.Data.Contains("\"addedRepresentations\":0")),
                    "History records that drop as an update that added nothing, not as an addition (Codex review 8, P3)");
        }
        finally
        {
            foreach (var item in world.Native.Items.Where(item => item.Path is { } path && path.StartsWith(groupFolder + "/", StringComparison.Ordinal))
                         .OrderBy(item => item.Path == groupStub ? 0 : 1).ToArray())
                world.Native.Remove(item);
            RemoveFixture(groupFolder);
        }

        if (await GroupEntryAsync() is { } groupEntry)
        {
            await WaitAsync(async () =>
            {
                await using var database = new ModDbContext(dbPath);
                return !await database.EntryBindings.AnyAsync(binding => binding.EntryId == groupEntry.Id) &&
                    await database.History.AnyAsync(history => history.EntryId == groupEntry.Id && history.EventType == "media_missing") ? true : null;
            }, "The delete repair clears Group Film's bindings and records it leaving the disk");
            await using var database = new ModDbContext(dbPath);
            database.History.RemoveRange(database.History.Where(history => history.EntryId == groupEntry.Id));
            database.Entries.Remove(await database.Entries.SingleAsync(entry => entry.Id == groupEntry.Id));
            await database.SaveChangesAsync();
        }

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

    /// <summary>
    /// The clean-up's done flag through a real plugin configuration saved to disk (Codex re-review P3): a run with a library location
    /// that holds nothing leaves it unset across a restart; the next start, with the location back and a marked stub in it, removes
    /// the stub and records the flag, which the start after that reads and so does not run again. Run last: it makes a plugin
    /// instance, which stays for the rest of the process.
    /// </summary>
    public static async Task PersistedFlagAsync(PluginHost host, World world)
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var root = Path.Combine(Path.GetTempPath(), "jfmod-p5-flag-" + tag);
        var location = Path.Combine(Path.GetDirectoryName(world.Movies.Location)!, "remount-" + tag);
        var stub = Path.Combine(location, "Back Film (2020) [tmdbid-784]", "Back Film (2020) [tmdbid-784].disc");
        var paths = Stub<MediaBrowser.Common.Configuration.IApplicationPaths>.Create((method, _) =>
            method.Name is "get_DataPath" or "get_PluginsPath" or "get_PluginConfigurationsPath" ? root : null);
        var serializer = Stub<MediaBrowser.Model.Serialization.IXmlSerializer>.Create((method, arguments) =>
        {
            switch (method.Name)
            {
                case "DeserializeFromFile":
                    var file = (string)arguments![1]!;
                    if (!File.Exists(file)) return new JellyfinMod.PluginConfiguration();
                    using (var read = File.OpenRead(file))
                        return new System.Xml.Serialization.XmlSerializer((Type)arguments[0]!).Deserialize(read);
                case "SerializeToFile":
                    var target = (string)arguments![1]!;
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    using (var write = File.Create(target))
                        new System.Xml.Serialization.XmlSerializer(arguments[0]!.GetType()).Serialize(write, arguments[0]);
                    return null;
                default:
                    return null;
            }
        });
        world.Native.VirtualFoldersHook = folders => folders.Append(Library("Remounted", CollectionTypeOptions.movies, location)).ToList();
        var inUse = FillEmptyLibraries(world);
        try
        {
            Directory.CreateDirectory(root);
            // A mount point without its disk: the folder is there, with nothing in it.
            Directory.CreateDirectory(location);
            JellyfinMod.Plugin Start() => new(paths, serializer);
            var cleanup = host.Service<PlaceholderStubCleanup>();
            Start();
            var (_, firstFailed, firstComplete) = cleanup.Run();
            Assert(!firstComplete && firstFailed == 0 && !Start().Configuration.PlaceholderStubsRemoved,
                "A run with a library location that holds nothing (a mount point without its disk) is not recorded as done: the saved configuration says so after a restart");
            Directory.CreateDirectory(Path.GetDirectoryName(stub)!);
            await File.WriteAllTextAsync(stub, PlaceholderStubCleanup.Marker + "\n<discstub><message>Not downloaded yet.</message></discstub>\n");
            var (removed, failed, complete) = cleanup.Run();
            Assert(removed == 1 && failed == 0 && complete && !File.Exists(stub),
                $"With the location back, the next start removes its marked stub [removed {removed}, failed {failed}, complete {complete}]");
            // A stub that turns up after that (one the user wrote, say) proves the start after it reads the saved flag and stops.
            var later = Path.Combine(location, "Later Film (2020) [tmdbid-785]", "Later Film (2020) [tmdbid-785].disc");
            Directory.CreateDirectory(Path.GetDirectoryName(later)!);
            await File.WriteAllTextAsync(later, PlaceholderStubCleanup.Marker + "\n<discstub><message>Not downloaded yet.</message></discstub>\n");
            Assert(Start().Configuration.PlaceholderStubsRemoved && cleanup.Run() == (0, 0, true) && File.Exists(later),
                "That complete run is recorded in the saved configuration, and the start after it does not run again: a later stub stays");
        }
        finally
        {
            world.Native.VirtualFoldersHook = null;
            RemoveFixture(location);
            foreach (var path in inUse) RemoveFixture(path);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    /// <summary>A library as Jellyfin lists it, its configured paths those it resolved.</summary>
    private static VirtualFolderInfo Library(string name, CollectionTypeOptions type, params string[] locations) => new()
    {
        ItemId = Guid.NewGuid().ToString(), Name = name, Locations = locations, CollectionType = type,
        LibraryOptions = new MediaBrowser.Model.Configuration.LibraryOptions
        {
            PathInfos = [.. locations.Select(location => new MediaBrowser.Model.Configuration.MediaPathInfo(location))]
        }
    };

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

using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using JellyfinMod;
using JellyfinMod.Api;
using JellyfinMod.Data;
using JellyfinMod.Services;
using JellyfinMod.Services.Placeholders;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using JellyfinEpisode = MediaBrowser.Controller.Entities.TV.Episode;
using ModEpisode = JellyfinMod.Data.Episode;

/// <summary>
/// New Releases (NEW-RELEASES.md, nr.t1 and nr.t2) over a real Kestrel host: production MVC, authentication, serialization and
/// SQLite migrations, the plugin's real preloader, refresher and TMDB client against a TMDB boundary server on the same host. The
/// native library (items, played state, access) is the fixture boundary; no running Jellyfin is contacted.
/// </summary>
internal static class NewReleasesScenarios
{
    public static async Task RunAsync(string folder)
    {
        var viewer = new User("viewer", "auth", "reset") { Id = Guid.NewGuid() };
        var other = new User("other", "auth", "reset") { Id = Guid.NewGuid() };
        var blocked = new User("blocked", "auth", "reset") { Id = Guid.NewGuid() };
        // Reads the library, but a later episode of a show it watches carries a tag it may not see (review P1, 2026-11-28).
        var tagged = new User("tagged", "auth", "reset") { Id = Guid.NewGuid() };
        // Watches only the show whose new season has seven episodes out (the user, 2026-11-29: a card opens the first unwatched one).
        var follower = new User("follower", "auth", "reset") { Id = Guid.NewGuid() };
        // Watched two shows up to an earlier season and skipped the seasons since (the user, 2026-11-29: name every missed season).
        var skipper = new User("skipper", "auth", "reset") { Id = Guid.NewGuid() };
        var tv = new Library { Id = Guid.NewGuid(), CollectionType = CollectionType.tvshows };
        // A second TV library, holding another copy of a show the viewer watches in the first (review P2, 2026-11-28).
        var tvB = new Library { Id = Guid.NewGuid(), CollectionType = CollectionType.tvshows };
        // A third, private TV library no fixture user can read, holding a third copy (review P2: seriesIds must not name it).
        var tvC = new Library { Id = Guid.NewGuid(), CollectionType = CollectionType.tvshows };
        // A fourth, readable TV library a catalog entry still names after Jellyfin moved its series to the private one.
        var tvD = new Library { Id = Guid.NewGuid(), CollectionType = CollectionType.tvshows };
        // A movie library, for the notifications bar's movie row.
        var movies = new Library { Id = Guid.NewGuid(), CollectionType = CollectionType.movies };
        var root = new Root(blocked.Id, [tv, tvB, tvD, movies]);
        var items = new Dictionary<Guid, BaseItem>();
        // Which library each series is in; a user's blocked tags hide a series or an episode from that user's queries, as in Jellyfin.
        var seriesLibrary = new Dictionary<Guid, Guid>();
        bool Shown(BaseItem item, InternalItemsQuery query) =>
            query.User is not { } user || !item.Tags.Intersect(user.GetPreference(PreferenceKind.BlockedTags)).Any();
        // The server groups shows into collections, as production does (EnableGroupingShowsIntoCollections): Jellyfin 12's library
        // listing (Folder.QueryRecursive) then answers a box set in place of each series in it, unless the query says not to, and
        // its repository collapses an ids-only query only when asked (BaseItemRepository.ApplyBoxSetCollapsing).
        BaseItem Collapsed(BaseItem item, bool collapse) =>
            collapse && InBoxSet.TryGetValue(item.Id, out var set) ? new MediaBrowser.Controller.Entities.Movies.BoxSet { Id = set, Name = "Box set" } : item;
        foreach (var shelf in new[] { tv, tvB, tvC, tvD })
            shelf.Query = query => items.Values.OfType<Series>()
                .Where(series => seriesLibrary.GetValueOrDefault(series.Id) == shelf.Id && Shown(series, query))
                .Select(series => Collapsed(series, !query.ForceDirect && (query.CollapseBoxSetItems ?? true))).DistinctBy(item => item.Id).ToList();
        NrSeries.Episodes = (series, query) => items.Values.OfType<JellyfinEpisode>()
            .Where(episode => episode.SeriesId == series.Id && Shown(episode, query)).Cast<BaseItem>().ToList();
        var played = new Dictionary<Guid, List<JellyfinEpisode>>();
        // Jellyfin's own notices, as the cache hears them: a rename, a user's data saved.
        var notices = new Notices();
        var library = Stub<ILibraryManager>.Create((method, args) => method.Name switch
        {
            "GetUserRootFolder" => root,
            "GetItemById" when args?[0] is Guid id => items.GetValueOrDefault(id),
            "GetNewItemId" => ItemId((string)args![0]!, (Type)args[1]!),
            // A notice can come while a build is running: after the plays are read, before the answer is kept.
            "GetItemList" when args?[0] is InternalItemsQuery { IsPlayed: true } query => notices.WhileBuilding(
                played.GetValueOrDefault(query.User!.Id)?.Cast<BaseItem>().ToList() ?? []),
            // The unplayed episodes of some series as the user may see them (NewReleasesBuilder.FirstUnwatched).
            "GetItemList" when args?[0] is InternalItemsQuery { IsPlayed: false, AncestorIds.Length: > 0 } unplayed => items.Values.OfType<JellyfinEpisode>()
                .Where(episode => unplayed.AncestorIds.Contains(episode.SeriesId) && Shown(episode, unplayed) &&
                    !(played.GetValueOrDefault(unplayed.User!.Id)?.Contains(episode) ?? false)).Cast<BaseItem>().ToList(),
            // As Jellyfin's own query does for a user: an item carrying one of the user's blocked tags is left out.
            "GetItemList" when args?[0] is InternalItemsQuery { ItemIds.Length: > 0 } byIds =>
                byIds.ItemIds.Select(id => items.GetValueOrDefault(id)).OfType<BaseItem>()
                    .Where(item => byIds.User is not { } user || !item.Tags.Intersect(user.GetPreference(PreferenceKind.BlockedTags)).Any()).ToList(),
            "GetItemIds" when args?[0] is InternalItemsQuery { ItemIds.Length: > 0 } byIds =>
                byIds.ItemIds.Select(id => items.GetValueOrDefault(id)).OfType<BaseItem>()
                    .Where(item => (byIds.IncludeItemTypes.Length == 0 || item is Series) && Shown(item, byIds)).Select(item => item.Id).ToList(),
            // An ids-only library listing (LibraryAccess.GetNativeItemIds) answers what that library's own listing answers.
            "GetItemIds" when args?[0] is InternalItemsQuery idsQuery => new[] { tv, tvB, tvC, tvD }
                .Where(folder => idsQuery.AncestorIds.Contains(folder.Id) || idsQuery.TopParentIds.Contains(folder.Id))
                .SelectMany(folder => folder.Query(new InternalItemsQuery(idsQuery.User) { IncludeItemTypes = idsQuery.IncludeItemTypes, ForceDirect = true }))
                .Select(item => Collapsed(item, idsQuery.CollapseBoxSetItems == true).Id).Distinct().ToList(),
            "GetItemList" when args?[0] is InternalItemsQuery { ParentId: var parent } && parent != Guid.Empty =>
                items.Values.OfType<Season>().Where(season => season.SeriesId == parent).Cast<BaseItem>().ToList(),
            "GetItemList" => new List<BaseItem>(),
            "GetVirtualFolders" => new List<VirtualFolderInfo>
            {
                new() { ItemId = tv.Id.ToString(), Name = "Shows" }, new() { ItemId = tvB.Id.ToString(), Name = "Shows B" },
                new() { ItemId = tvC.Id.ToString(), Name = "Shows C" }, new() { ItemId = tvD.Id.ToString(), Name = "Shows D" }
            },
            "GetCollectionFolders" when args?[0] is BaseItem item => new[] { tv, tvB, tvC, tvD, movies }
                .Where(folder => seriesLibrary.GetValueOrDefault(item is JellyfinEpisode episode ? episode.SeriesId : item.Id) == folder.Id)
                .Cast<Folder>().ToList(),
            "get_IsScanRunning" => false,
            _ => null
        });
        var users = Stub<IUserManager>.Create((method, args) => method.Name switch
        {
            "GetUserById" => new[] { viewer, other, blocked, tagged, follower, skipper }.FirstOrDefault(user => user.Id == (Guid)args![0]!),
            "add_OnUserUpdated" => notices.UserUpdated += (EventHandler<Jellyfin.Data.Events.GenericEventArgs<User>>)args![0]!,
            _ => null
        });
        var userData = Stub<IUserDataManager>.Create((method, args) => method.Name switch
        {
            "add_UserDataSaved" => notices.UserDataSaved += (EventHandler<UserDataSaveEventArgs>)args![0]!,
            _ => null
        });
        var localization = Stub<ILocalizationManager>.Create((_, _) => null);
        var tmdbRequests = new ConcurrentQueue<string>();
        var dbPath = Path.Combine(folder, "new-releases.db");
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { ContentRootPath = folder, ApplicationName = typeof(HomeController).Assembly.FullName });
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders().AddConsole().SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddControllers().AddApplicationPart(typeof(HomeController).Assembly).AddJsonOptions(options =>
        {
            var defaults = Jellyfin.Extensions.Json.JsonDefaults.PascalCaseOptions;
            options.JsonSerializerOptions.PropertyNamingPolicy = defaults.PropertyNamingPolicy;
            options.JsonSerializerOptions.DefaultIgnoreCondition = defaults.DefaultIgnoreCondition;
            foreach (var converter in defaults.Converters) options.JsonSerializerOptions.Converters.Add(converter);
        });
        builder.Services.AddAuthentication("Smoke").AddScheme<AuthenticationSchemeOptions, SmokeAuthentication>("Smoke", null);
        builder.Services.AddAuthorization(options => options.AddPolicy(Policies.RequiresElevation, policy => policy.RequireRole("admin")));
        builder.Services.AddScoped(_ => new ModDbContext(dbPath));
        builder.Services.AddSingleton<DatabaseInitializer>();
        builder.Services.AddSingleton<ReconciliationLibraryLock>();
        builder.Services.AddSingleton(new LibraryWriteBudget(TimeSpan.FromMilliseconds(500)));
        builder.Services.AddSingleton<RetentionExecutionGate>();
        builder.Services.AddSingleton(library);
        builder.Services.AddSingleton(users);
        builder.Services.AddSingleton(userData);
        builder.Services.AddSingleton<TimeProvider>(notices.Time);
        builder.Services.AddTransient<NewReleasesBuilder>();
        builder.Services.AddSingleton<HomeRowsCache>();
        builder.Services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(provider => provider.GetRequiredService<HomeRowsCache>());
        builder.Services.AddTransient(_ => new LibraryAccess(users, library, localization));
        builder.Services.AddSingleton<NotificationChecks>();
        // The notifications bar's restart condition (nm) reads the host's pending-restart flag.
        builder.Services.AddSingleton(Stub<MediaBrowser.Controller.IServerApplicationHost>.Create((method, _) =>
            method.Name == "get_HasPendingRestart" ? NotificationsScenarios.PendingRestart : null));
        builder.Services.AddSingleton(Stub<IDtoService>.Create((method, args) => method.Name switch
        {
            "GetBaseItemDto" => new BaseItemDto { Id = ((BaseItem)args![0]!).Id, Name = ((BaseItem)args[0]!).Name },
            "GetBaseItemDtos" => ((IReadOnlyList<BaseItem>)args![0]!).Select(item => new BaseItemDto { Id = item.Id, Name = item.Name }).ToList(),
            _ => null
        }));
        var http = new BoundaryHttpFactory();
        var configuration = new PluginConfiguration { TmdbReadAccessToken = "private-test-token" };
        builder.Services.AddTransient(_ => new TmdbClient(http, () => configuration, NullLogger<TmdbClient>.Instance));
        builder.Services.AddTransient(provider => new SeriesMetadataRefresher(provider.GetRequiredService<ModDbContext>(),
            provider.GetRequiredService<TmdbClient>(), provider.GetRequiredService<ReconciliationLibraryLock>(),
            provider.GetRequiredService<RetentionExecutionGate>(), null, provider.GetRequiredService<LibraryWriteBudget>(),
            provider.GetRequiredService<LibraryAccess>()));
        builder.Services.AddSingleton(provider => new EpisodeListPreloader(provider.GetRequiredService<IServiceScopeFactory>(), library,
            NullLogger<EpisodeListPreloader>.Instance));
        await using var app = builder.Build();
        NotificationsScenarios.Checks = app.Services.GetRequiredService<NotificationChecks>();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        var today = DateTime.UtcNow.Date;
        // TMDB's boundary: a series' details with every season appended, whatever it was asked for.
        var remote = new Dictionary<int, (string Status, int[][] Seasons)>
        {
            [9101] = ("Returning Series", [[-60, -53], [-20, -13]]),
            [9103] = ("Ended", [[-90]])
        };
        app.MapGet("/3/tv/{id:int}", (int id) =>
        {
            tmdbRequests.Enqueue("tv/" + id);
            if (!remote.TryGetValue(id, out var series)) return Results.NotFound();
            var body = new JsonObject
            {
                ["id"] = id, ["name"] = "JellyfinMod NR " + id, ["first_air_date"] = Day(today.AddDays(series.Seasons[0][0])),
                ["status"] = series.Status, ["credits"] = new JsonObject { ["cast"] = new JsonArray() },
                ["seasons"] = new JsonArray(series.Seasons.Select((offsets, index) => (JsonNode)new JsonObject
                {
                    ["season_number"] = index + 1, ["name"] = $"Season {index + 1}", ["episode_count"] = offsets.Length,
                    ["air_date"] = Day(today.AddDays(offsets[0]))
                }).ToArray())
            };
            for (var season = 1; season <= series.Seasons.Length; season++)
                body["season/" + season] = new JsonObject
                {
                    ["season_number"] = season,
                    ["episodes"] = new JsonArray(series.Seasons[season - 1].Select((offset, index) => (JsonNode)new JsonObject
                    {
                        ["id"] = id * 100 + season * 10 + index + 1, ["season_number"] = season, ["episode_number"] = index + 1,
                        ["name"] = $"Episode {index + 1}", ["air_date"] = Day(today.AddDays(offset))
                    }).ToArray())
                };
            return Results.Text(body.ToJsonString(), "application/json");
        });
        await app.Services.GetRequiredService<DatabaseInitializer>().StartAsync(default);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        http.BaseAddress = new Uri(address);

        await PreloadAsync(app.Services, dbPath, tv.Id, today, tmdbRequests);
        await EndpointAsync(address, dbPath, tv.Id, tvB.Id, tvC.Id, tvD.Id, movies.Id, today, viewer, other, blocked, tagged, follower, skipper, items, played, seriesLibrary, notices);
    }

    /// <summary>nr.t1, checks 1–2: a series that has not ended is refreshed once a day, an ended one never, an old one once.</summary>
    private static async Task PreloadAsync(IServiceProvider services, string dbPath, Guid libraryId, DateTime today, ConcurrentQueue<string> requests)
    {
        Guid returning = Guid.NewGuid(), ended = Guid.NewGuid(), unknown = Guid.NewGuid(), gone = Guid.NewGuid();
        await using (var database = new ModDbContext(dbPath))
        {
            // 9105 is a series TMDB no longer answers for (its refresh fails).
            foreach (var (id, tmdb, status) in new[] { (returning, 9101, "Returning Series"), (ended, 9102, "Ended"), (unknown, 9103, (string?)null),
                         (gone, 9105, "Returning Series") })
            {
                database.Entries.Add(new Entry
                {
                    Id = id, MediaType = "series", TmdbId = tmdb, Title = "JellyfinMod NR " + tmdb, TargetLibraryId = libraryId, Monitored = false,
                    MetadataJson = JsonSerializer.Serialize(new TmdbMetadata("series", tmdb, "JellyfinMod NR " + tmdb, null, null, null, null, null,
                        null, false, null, null, [], [], [new TmdbSeason(1, "Season 1", 2, Day(today.AddDays(-60)), null)],
                        EpisodeRatings: new Dictionary<int, double>(), Cast: [], Status: status))
                });
                // Every episode it knows has aired, so it is not "airing" and was never refreshed again before nr.t1.
                for (var number = 1; number <= 2; number++)
                    database.Episodes.Add(new ModEpisode
                    {
                        EntryId = id, TmdbId = tmdb * 100 + 10 + number, SeasonNumber = 1, EpisodeNumber = number, Title = $"Episode {number}",
                        AirDate = today.AddDays(number == 1 ? -60 : -53), Monitored = false
                    });
            }
            await database.SaveChangesAsync();
        }

        var preloader = services.GetRequiredService<EpisodeListPreloader>();
        await preloader.StartAsync(default);
        try
        {
            preloader.Kick();
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (true)
            {
                await using var database = new ModDbContext(dbPath);
                var marked = await database.AutomationTargets.AsNoTracking().Where(row => row.MetadataRefreshedAt != null)
                    .Select(row => row.TargetId).ToListAsync();
                if (marked.Contains(returning) && marked.Contains(unknown) && requests.Contains("tv/9105")) break;
                if (DateTime.UtcNow > deadline) throw new InvalidOperationException("The preload pass did not refresh the continuing series within 60 s");
                await Task.Delay(250);
            }

            await using (var database = new ModDbContext(dbPath))
            {
                var seasonTwo = await database.Episodes.AsNoTracking().CountAsync(episode => episode.EntryId == returning && episode.SeasonNumber == 2);
                Assert(seasonTwo == 2, $"A returning series whose known episodes have all aired gets its new season from one preload pass: {seasonTwo} of 2");
                var unknownEntry = await database.Entries.AsNoTracking().SingleAsync(entry => entry.Id == unknown);
                Assert(JsonSerializer.Deserialize<TmdbMetadata>(unknownEntry.MetadataJson!)!.Status == "Ended",
                    "A series stored before its status was kept is refreshed once, which stores its status");
                Assert(!await database.AutomationTargets.AnyAsync(row => row.TargetId == ended) && !requests.Contains("tv/9102"),
                    "A series TMDB marked ended is not refreshed by the pass");
                var row = await database.AutomationTargets.AsNoTracking().SingleAsync(value => value.TargetId == returning);
                Assert(row.EntryId == returning && row.NextSearchAt == DateTime.MaxValue,
                    "The daily mark is a series bookkeeping row that is never due for a search");
            }

            // The failed one has its request; let its pass finish before counting.
            await Task.Delay(EpisodeListPreloader.PauseBetweenSeries * 2);
            await using (var database = new ModDbContext(dbPath))
                Assert(!await database.AutomationTargets.AnyAsync(row => row.TargetId == gone && row.MetadataRefreshedAt != null),
                    "A failed refresh does not stamp the daily refresh mark");
            var before = requests.Count;
            preloader.Kick();
            await Task.Delay(TimeSpan.FromSeconds(4));
            Assert(requests.Count == before, $"A second pass within a day asks TMDB for nothing, not even for the series whose refresh failed: {requests.Count - before} request(s)");
        }
        finally
        {
            await preloader.StopAsync(default);
        }

        Console.WriteLine("PASS: New Releases preload (nr.t1): a returning series gets its new season once a day, an ended one is left, an old one stores its status, a failed one waits a day");
    }

    /// <summary>nr.t2: the endpoint over authenticated HTTP.</summary>
    private static async Task EndpointAsync(string address, string dbPath, Guid libraryId, Guid libraryB, Guid libraryC, Guid libraryD, Guid movieLibrary, DateTime today, User viewer, User other, User blocked, User tagged,
        User follower, User skipper, Dictionary<Guid, BaseItem> items, Dictionary<Guid, List<JellyfinEpisode>> played, Dictionary<Guid, Guid> seriesLibrary, Notices notices)
    {
        var seriesIds = new List<Guid>();
        Series MakeSeries(string name, Guid? inLibrary = null)
        {
            var series = new NrSeries { Id = Guid.NewGuid(), Name = name };
            seriesLibrary[series.Id] = inLibrary ?? libraryId;
            items[series.Id] = series;
            seriesIds.Add(series.Id);
            return series;
        }

        JellyfinEpisode Native(Series series, int season, int number, bool placeholder)
        {
            var episode = new JellyfinEpisode
            {
                Id = placeholder ? ItemId(PlaceholderItems.EpisodePath(series.Id, season, number), typeof(JellyfinEpisode)) : Guid.NewGuid(),
                Name = $"Episode {number}", SeriesId = series.Id, SeriesName = series.Name, ParentIndexNumber = season, IndexNumber = number,
                IsPlaceHolder = placeholder, Path = placeholder ? PlaceholderItems.EpisodePath(series.Id, season, number) : $"/media/{series.Name}/S{season}E{number}.mkv"
            };
            items[episode.Id] = episode;
            return episode;
        }

        void PlaceholderSeason(Series series, int number)
        {
            var season = new Season
            {
                Id = ItemId(PlaceholderItems.SeasonPath(series.Id, number), typeof(Season)), IndexNumber = number, Name = $"Season {number}",
                SeriesId = series.Id, Path = PlaceholderItems.SeasonPath(series.Id, number)
            };
            items[season.Id] = season;
        }

        var full = MakeSeries("JellyfinMod NR Full");
        var weekly = MakeSeries("JellyfinMod NR Weekly");
        var unwatched = MakeSeries("JellyfinMod NR Unwatched");
        var caughtUp = MakeSeries("JellyfinMod NR Caught Up");
        var renumbered = MakeSeries("JellyfinMod NR Renumbered");
        // In a collection, with the server grouping shows into collections: still a show the viewer may read (review, 2026-11-28).
        InBoxSet[renumbered.Id] = Guid.NewGuid();
        var restricted = MakeSeries("JellyfinMod NR Restricted");
        var seven = MakeSeries("JellyfinMod NR Seven");
        var skipped = MakeSeries("JellyfinMod NR Skipped");
        var skippedWeekly = MakeSeries("JellyfinMod NR Skipped Weekly");
        // (series, tmdb, season, episode, air date offset, on disk). Full: season 1 on disk and watched, seasons 2 and 3 out in full,
        // the third with no season date at TMDB. Weekly: season 2 airing, episode 3 today, 4 and 5 to come, a special yesterday.
        // Unwatched: aired, nothing played. Caught up: every aired episode played (Trakt marks placeholders played).
        var rows = new List<(Series Series, int Tmdb, int Season, int Episode, int Offset, bool OnDisk)>
        {
            (full, 9201, 1, 1, -400, true), (full, 9201, 1, 2, -393, true), (full, 9201, 1, 3, -386, true),
            (full, 9201, 2, 1, -60, false), (full, 9201, 2, 2, -53, false), (full, 9201, 2, 3, -46, false), (full, 9201, 2, 4, -39, false),
            (full, 9201, 3, 1, -20, false), (full, 9201, 3, 2, -6, false),
            (weekly, 9202, 1, 1, -100, true), (weekly, 9202, 1, 2, -93, true), (weekly, 9202, 0, 1, -1, false),
            (weekly, 9202, 2, 1, -14, false), (weekly, 9202, 2, 2, -7, false), (weekly, 9202, 2, 3, 0, false),
            (weekly, 9202, 2, 4, 7, false), (weekly, 9202, 2, 5, 14, false),
            (unwatched, 9203, 1, 1, -30, false), (unwatched, 9203, 1, 2, -23, false),
            (caughtUp, 9204, 1, 1, -30, false), (caughtUp, 9204, 1, 2, -23, false),
            // Renumbered: season 2 holds three aired rows while TMDB counts two (a leftover after a renumbering): not out in full.
            (renumbered, 9206, 1, 1, -200, true), (renumbered, 9206, 2, 1, -50, false), (renumbered, 9206, 2, 2, -45, false),
            (renumbered, 9206, 2, 3, -40, false),
            // Restricted: an allowed pilot on disk, and an aired second episode with a tag the tagged user may not see.
            (restricted, 9207, 1, 1, -20, true), (restricted, 9207, 1, 2, -10, false),
            // ... and a third, still to air, whose file is already in the library with the same tag (review P1: the Calendar).
            (restricted, 9207, 1, 3, 5, true),
            // Seven: season 1 on disk, season 2's first seven episodes aired with no file, its eighth still to air.
            (seven, 9209, 1, 1, -120, true), (seven, 9209, 2, 1, -49, false), (seven, 9209, 2, 2, -42, false), (seven, 9209, 2, 3, -35, false),
            (seven, 9209, 2, 4, -28, false), (seven, 9209, 2, 5, -21, false), (seven, 9209, 2, 6, -14, false), (seven, 9209, 2, 7, -7, false),
            (seven, 9209, 2, 8, 7, false),
            // Skipped: watched to the end of season 2; season 3 aired, its first episode on disk but not watched; season 4 out in full
            // with no file. Skipped Weekly: watched season 1; season 2 aired with no file; season 3 airing, its first episode out.
            (skipped, 9210, 1, 1, -700, true), (skipped, 9210, 2, 1, -400, true), (skipped, 9210, 2, 2, -393, true),
            (skipped, 9210, 3, 1, -100, true), (skipped, 9210, 3, 2, -93, false),
            (skipped, 9210, 4, 1, -30, false), (skipped, 9210, 4, 2, -23, false),
            (skippedWeekly, 9211, 1, 1, -500, true), (skippedWeekly, 9211, 2, 1, -200, false), (skippedWeekly, 9211, 2, 2, -193, false),
            (skippedWeekly, 9211, 3, 1, -3, false), (skippedWeekly, 9211, 3, 2, 4, false)
        };
        // The weekly show's copy in the second library: no plays at all (in Continue Watching it would have only a resume point).
        var weeklyB = MakeSeries("JellyfinMod NR Weekly", libraryB);
        var weeklyC = MakeSeries("JellyfinMod NR Weekly", libraryC);
        // A fourth copy whose entry still names the readable library, though Jellyfin now files it in the private one (review P2:
        // a series folder moved to a private library keeps its id).
        var weeklyD = MakeSeries("JellyfinMod NR Weekly", libraryC);
        // An entry whose selected series carries a tag the tagged user blocks, played on its other, untagged bound copy, with an
        // episode still to air and no file (review P1: the entry's own visibility decides its coming episodes).
        var selectedHidden = MakeSeries("JellyfinMod NR Selected Hidden");
        selectedHidden.Tags = ["jfmod-nr-hidden"];
        var boundOpen = MakeSeries("JellyfinMod NR Bound Open");
        await using (var database = new ModDbContext(dbPath))
        {
            foreach (var group in rows.GroupBy(row => row.Series))
            {
                var tmdb = group.First().Tmdb;
                var seasons = group.Where(row => row.Season > 0).GroupBy(row => row.Season).Select(season => new TmdbSeason(season.Key, $"Season {season.Key}",
                    group.Key == renumbered && season.Key == 2 ? season.Count() - 1 : season.Count(),
                    group.Key == full && season.Key == 3 ? null : Day(today.AddDays(season.Min(row => row.Offset))), null)).ToArray();
                // The weekly series is found through its binding alone, as most library series are (no selected copy of their own).
                var bindingOnly = group.Key == weekly;
                var entry = new Entry
                {
                    MediaType = "series", TmdbId = tmdb, Title = group.Key.Name, TargetLibraryId = libraryId,
                    JellyfinItemId = bindingOnly ? null : group.Key.Id,
                    MetadataJson = JsonSerializer.Serialize(new TmdbMetadata("series", tmdb, group.Key.Name, null, null, null, null, null, null, false,
                        null, null, [], [], seasons, EpisodeRatings: new Dictionary<int, double>(), Cast: [], Status: "Ended"))
                };
                database.Entries.Add(entry);
                if (bindingOnly)
                    database.EntryBindings.Add(new EntryBinding
                    {
                        EntryId = entry.Id, JellyfinItemId = group.Key.Id, TargetLibraryId = libraryId, VersionGroupId = Guid.NewGuid()
                    });
                foreach (var row in group)
                {
                    var native = Native(row.Series, row.Season, row.Episode, !row.OnDisk);
                    // A placeholder exists only for an aired episode, as the placeholder sync makes them.
                    if (!row.OnDisk && row.Offset > 0) items.Remove(native.Id);
                    database.Episodes.Add(new ModEpisode
                    {
                        EntryId = entry.Id, TmdbId = tmdb * 1000 + row.Season * 100 + row.Episode, SeasonNumber = row.Season, EpisodeNumber = row.Episode,
                        Title = $"Episode {row.Episode}", AirDate = today.AddDays(row.Offset), State = row.OnDisk ? FileState.OnDisk : FileState.None,
                        JellyfinItemId = row.OnDisk ? native.Id : null
                    });
                }
            }
            database.Entries.Add(new Entry
            {
                MediaType = "series", TmdbId = 9202, Title = weeklyB.Name, TargetLibraryId = libraryB, JellyfinItemId = weeklyB.Id
            });
            database.Entries.Add(new Entry
            {
                MediaType = "series", TmdbId = 9202, Title = weeklyC.Name, TargetLibraryId = libraryC, JellyfinItemId = weeklyC.Id
            });
            var split = new Entry
            {
                MediaType = "series", TmdbId = 9208, Title = boundOpen.Name, TargetLibraryId = libraryId, JellyfinItemId = selectedHidden.Id,
                MetadataJson = JsonSerializer.Serialize(new TmdbMetadata("series", 9208, boundOpen.Name, null, null, null, null, null, null, false,
                    null, null, [], [], [new TmdbSeason(1, "Season 1", 2, Day(today.AddDays(-30)), null)], EpisodeRatings: new Dictionary<int, double>(),
                    Cast: [], Status: "Returning Series"))
            };
            database.Entries.Add(split);
            database.EntryBindings.Add(new EntryBinding
            {
                EntryId = split.Id, JellyfinItemId = boundOpen.Id, TargetLibraryId = libraryId, VersionGroupId = Guid.NewGuid()
            });
            var pilot = Native(boundOpen, 1, 1, false);
            database.Episodes.Add(new ModEpisode
            {
                EntryId = split.Id, TmdbId = 920801, SeasonNumber = 1, EpisodeNumber = 1, Title = "Episode 1", AirDate = today.AddDays(-30),
                State = FileState.OnDisk, JellyfinItemId = pilot.Id
            });
            database.Episodes.Add(new ModEpisode
            {
                EntryId = split.Id, TmdbId = 920802, SeasonNumber = 1, EpisodeNumber = 2, Title = "Split Coming", AirDate = today.AddDays(6)
            });
            // A reclaimed row in the full third season with only a position and no TMDB episode: neither "out in full" nor the
            // count it shows takes it in (review P2, 2026-11-28).
            database.Entries.Add(new Entry
            {
                MediaType = "series", TmdbId = 9202, Title = weeklyD.Name, TargetLibraryId = libraryD, JellyfinItemId = weeklyD.Id
            });
            // The weekly show's entry has no selected series (binding only): its sixth episode, still to air, is in the library
            // already and the viewer may see it, so it is in the Calendar (review P2: a binding-only series).
            var weeklyEntry = database.Entries.Local.Single(entry => entry.TmdbId == 9202 && entry.TargetLibraryId == libraryId && entry.JellyfinItemId is null);
            var sixth = Native(weekly, 2, 6, false);
            database.Episodes.Add(new ModEpisode
            {
                EntryId = weeklyEntry.Id, TmdbId = 920206, SeasonNumber = 2, EpisodeNumber = 6, Title = "Weekly Six", AirDate = today.AddDays(21),
                State = FileState.OnDisk, JellyfinItemId = sixth.Id
            });
            // The restricted show's fourth episode, still to air, has no selected item but an episode binding to a file carrying the
            // tag the tagged user blocks (review P2: a binding alone can restrict an episode).
            var restrictedEntry = database.Entries.Local.Single(entry => entry.TmdbId == 9207);
            var fourth = Native(restricted, 1, 4, false);
            fourth.Tags = ["jfmod-nr-hidden"];
            var boundRow = new ModEpisode
            {
                EntryId = restrictedEntry.Id, TmdbId = 920704, SeasonNumber = 1, EpisodeNumber = 4, Title = "Bound Hidden", AirDate = today.AddDays(8)
            };
            database.Episodes.Add(boundRow);
            database.EpisodeBindings.Add(new EpisodeBinding
            {
                EpisodeId = boundRow.Id, JellyfinItemId = fourth.Id, SeriesItemId = restricted.Id, TargetLibraryId = libraryId
            });
            // Its fifth and sixth, still to air, are each a further version of the allowed pilot (grouped under it, as a multi-episode
            // file is) carrying the blocked tag: the fifth only through a binding, the sixth as its selected item. Jellyfin's queries
            // list the pilot alone, so the version's own tag decides (review P2, 2026-11-29: an alternate never shows through its main).
            var pilotItem = items.Values.OfType<JellyfinEpisode>().Single(episode => episode.SeriesId == restricted.Id && episode.ParentIndexNumber == 1 &&
                episode.IndexNumber == 1);
            JellyfinEpisode Version(int number)
            {
                var version = new JellyfinEpisode
                {
                    Id = Guid.NewGuid(), Name = $"Episode {number}", ParentIndexNumber = 1, IndexNumber = number, PrimaryVersionId = pilotItem.Id,
                    Tags = ["jfmod-nr-hidden"], Path = $"/media/{restricted.Name}/S1E1-E{number}.mkv"
                };
                items[version.Id] = version;
                return version;
            }

            var fifthVersion = Version(5);
            var sixthVersion = Version(6);
            var alternateRow = new ModEpisode
            {
                EntryId = restrictedEntry.Id, TmdbId = 920705, SeasonNumber = 1, EpisodeNumber = 5, Title = "Alternate Hidden", AirDate = today.AddDays(9)
            };
            database.Episodes.Add(alternateRow);
            database.EpisodeBindings.Add(new EpisodeBinding
            {
                EpisodeId = alternateRow.Id, JellyfinItemId = fifthVersion.Id, OwnerItemId = pilotItem.Id, SeriesItemId = restricted.Id,
                TargetLibraryId = libraryId
            });
            database.Episodes.Add(new ModEpisode
            {
                EntryId = restrictedEntry.Id, TmdbId = 920706, SeasonNumber = 1, EpisodeNumber = 6, Title = "Selected Alternate", AirDate = today.AddDays(10),
                State = FileState.OnDisk, JellyfinItemId = sixthVersion.Id
            });
            // Its seventh, still to air, was a further version of the pilot until an administrator split the group: Jellyfin cleared
            // its main version and lists it as an episode of its own, while the binding still names the pilot as its owner until
            // reconciliation runs. Its own tag decides, not the pilot's (review P2, 2026-11-29: a split version group).
            var splitVersion = Native(restricted, 1, 7, false);
            splitVersion.Tags = ["jfmod-nr-hidden"];
            var ungroupedRow = new ModEpisode
            {
                EntryId = restrictedEntry.Id, TmdbId = 920707, SeasonNumber = 1, EpisodeNumber = 7, Title = "Ungrouped Hidden", AirDate = today.AddDays(11)
            };
            database.Episodes.Add(ungroupedRow);
            database.EpisodeBindings.Add(new EpisodeBinding
            {
                EpisodeId = ungroupedRow.Id, JellyfinItemId = splitVersion.Id, OwnerItemId = pilotItem.Id, SeriesItemId = restricted.Id,
                TargetLibraryId = libraryId
            });
            var fullEntry = database.Entries.Local.Single(entry => entry.TmdbId == 9201);
            database.Episodes.Add(new ModEpisode
            {
                EntryId = fullEntry.Id, TmdbId = 0, SeasonNumber = 3, EpisodeNumber = 3, Title = "", AirDate = today.AddDays(-10),
                State = FileState.Reclaimed
            });
            await database.SaveChangesAsync();
        }
        PlaceholderSeason(full, 2);
        PlaceholderSeason(full, 3);
        PlaceholderSeason(skipped, 4);
        JellyfinEpisode Find(Series series, int season, int number) => items.Values.OfType<JellyfinEpisode>()
            .Single(episode => episode.SeriesId == series.Id && episode.ParentIndexNumber == season && episode.IndexNumber == number);
        played[viewer.Id] = [Find(full, 1, 1), Find(full, 1, 3), Find(weekly, 1, 1), Find(weekly, 1, 2), Find(caughtUp, 1, 1), Find(caughtUp, 1, 2)];
        played[blocked.Id] = [Find(weekly, 1, 2)];
        played[viewer.Id].Add(Find(renumbered, 1, 1));
        played[tagged.Id] = [Find(restricted, 1, 1), Find(boundOpen, 1, 1)];
        played[follower.Id] = [Find(seven, 1, 1)];
        played[skipper.Id] = [Find(skipped, 1, 1), Find(skipped, 2, 1), Find(skipped, 2, 2), Find(skippedWeekly, 1, 1)];

        using var anonymous = new HttpClient { BaseAddress = new Uri(address) };
        using (var refused = await anonymous.GetAsync("/JellyfinMod/Home/NewReleases"))
            Assert(refused.StatusCode == HttpStatusCode.Unauthorized, "An anonymous request gets 401");

        async Task<JsonElement> Read(User user, string query)
        {
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            client.DefaultRequestHeaders.Add("X-Smoke-User", user.Id.ToString());
            using var response = await client.GetAsync("/JellyfinMod/Home/NewReleases" + query);
            var body = await response.Content.ReadAsStringAsync();
            notices.LastTiming = string.Join(", ", response.Headers.GetValues("Server-Timing"));
            Assert(response.StatusCode == HttpStatusCode.OK, $"New Releases answers {query}: {(int)response.StatusCode} {body}");
            return JsonDocument.Parse(body).RootElement.Clone();
        }

        var answer = await Read(viewer, "");
        var cards = answer.GetProperty("items").EnumerateArray().ToArray();
        Assert(answer.GetProperty("total").GetInt32() == 3 && cards.Length == 3,
            $"The viewer gets one card for each watched show with something new, and none for the unwatched or caught-up show: {answer}");
        var first = cards[0];
        Assert(first.GetProperty("seriesId").Id() == weekly.Id && first.GetProperty("kind").GetString() == "episode" &&
            first.GetProperty("seasonNumber").GetInt32() == 2 && first.GetProperty("episodeNumber").GetInt32() == 3 &&
            first.GetProperty("airDate").GetString() == Day(today) && first.GetProperty("itemId").Id() == Find(weekly, 2, 3).Id &&
            first.GetProperty("item").GetProperty("Id").Id() == Find(weekly, 2, 3).Id && first.GetProperty("openItemId").Id() == Find(weekly, 2, 1).Id &&
            first.GetProperty("seriesIds").EnumerateArray().Select(value => value.Id()).Order().SequenceEqual(new[] { weekly.Id, weeklyB.Id }.Order()),
            $"A weekly series gives its latest aired episode not on disk, aired today, as an episode card drawn from its placeholder, newest first, that opens its season's first episode: {first}");
        var second = cards[1];
        var seasonThree = ItemId(PlaceholderItems.SeasonPath(full.Id, 3), typeof(Season));
        Assert(second.GetProperty("seriesId").Id() == full.Id && second.GetProperty("kind").GetString() == "season" &&
            second.GetProperty("seasonNumber").GetInt32() == 3 && !second.TryGetProperty("episodeNumber", out _) &&
            second.GetProperty("itemId").Id() == seasonThree && second.GetProperty("episodeCount").GetInt32() == 2 &&
            second.GetProperty("firstSeasonNumber").GetInt32() == 2 && second.GetProperty("openItemId").Id() == Find(full, 2, 1).Id,
            $"A played series with full new seasons gives one season card, for the newest season, naming the missed season before it and opening its first episode: {second}");
        Assert(second.GetProperty("airDate").GetString() == Day(today.AddDays(-20)) && second.GetProperty("sortDate").GetString() == Day(today.AddDays(-6)),
            $"With no season date at TMDB the card is dated by its first episode, and ordered by its last: {second}");
        Assert(!answer.TryGetProperty("upcoming", out _), "Upcoming episodes are left out unless asked for");
        var third = cards[2];
        Assert(third.GetProperty("seriesId").Id() == renumbered.Id && third.GetProperty("kind").GetString() == "episode" &&
            third.GetProperty("seasonNumber").GetInt32() == 2 && third.GetProperty("episodeNumber").GetInt32() == 3 &&
            !third.TryGetProperty("firstSeasonNumber", out _) && !first.TryGetProperty("firstSeasonNumber", out _),
            $"A season whose listed episodes outnumber TMDB's count is not out in full: its latest aired episode is the card: {third}");

        // The notifications bar (nb.1) on this host, while the viewer has releases of the last 30 days: an episode file the viewer may see, and one in a library no fixture user reads.
        // Placeholders of an episode and a movie with no file, the episode's with a still.
        var nbSeries = MakeSeries("JellyfinMod NB Shown");
        var nbShown = Native(nbSeries, 2, 4, false);
        var nbHidden = Native(MakeSeries("JellyfinMod NB Hidden", libraryC), 2, 4, false);
        var nbMissing = Native(nbSeries, 2, 5, true);
        nbMissing.ImageInfos = [new ItemImageInfo { Type = ImageType.Primary, Path = "/still.jpg" }];
        var moviePath = PlaceholderItems.MoviePath(movieLibrary, 9804);
        var nbMovie = new MediaBrowser.Controller.Entities.Movies.Movie
        {
            Id = ItemId(moviePath, typeof(MediaBrowser.Controller.Entities.Movies.Movie)), Name = "JellyfinMod NB Movie", IsPlaceHolder = true, Path = moviePath
        };
        items[nbMovie.Id] = nbMovie;
        seriesLibrary[nbMovie.Id] = movieLibrary;
        await NotificationsScenarios.RunAsync(address, dbPath, libraryId, movieLibrary, libraryC, viewer, blocked, other, nbShown, nbHidden, nbMissing, nbMovie,
            items, seriesLibrary);
        items.Remove(nbMissing.Id);
        items.Remove(nbMovie.Id);

        var calendar = await Read(viewer, "?limit=0&upcoming=true");
        var soon = calendar.GetProperty("upcoming").EnumerateArray().ToArray();
        Assert(calendar.GetProperty("items").GetArrayLength() == 3 && soon.Length == 3 &&
            soon.All(item => item.GetProperty("seriesId").Id() == weekly.Id && item.GetProperty("seasonNumber").GetInt32() == 2) &&
            soon[0].GetProperty("episodeNumber").GetInt32() == 4 && soon[0].GetProperty("airDate").GetString() == Day(today.AddDays(7)) &&
            soon[1].GetProperty("episodeNumber").GetInt32() == 5 && soon[2].GetProperty("title").GetString() == "Weekly Six",
            $"Upcoming episodes appear only with upcoming=true, oldest first, and never as cards: {calendar}");

        var capped = await Read(viewer, "?limit=1");
        Assert(capped.GetProperty("total").GetInt32() == 3 && capped.GetProperty("items").GetArrayLength() == 1,
            "limit caps the cards and total still counts them all");

        // A card opens its season's first episode the user has not watched (the user, 2026-11-29: "open first unwatched episode,
        // usually it will be Episode 1"); with every one before it watched, the card's own episode.
        async Task<JsonElement> SevenCard()
        {
            notices.Played(follower);
            var card = (await Read(follower, "")).GetProperty("items").EnumerateArray().Single();
            Assert(card.GetProperty("seriesId").Id() == seven.Id && card.GetProperty("kind").GetString() == "episode" &&
                card.GetProperty("seasonNumber").GetInt32() == 2 && card.GetProperty("episodeNumber").GetInt32() == 7 &&
                card.GetProperty("itemId").Id() == Find(seven, 2, 7).Id, $"The new season's card is its seventh episode, the newest aired: {card}");
            return card;
        }

        var sevenNew = await SevenCard();
        Assert(sevenNew.GetProperty("openItemId").Id() == Find(seven, 2, 1).Id,
            $"A new season with seven episodes out, none watched, opens its first episode, not the seventh: {sevenNew}");
        played[follower.Id].AddRange([Find(seven, 2, 1), Find(seven, 2, 3)]);
        var sevenGap = await SevenCard();
        Assert(sevenGap.GetProperty("openItemId").Id() == Find(seven, 2, 2).Id,
            $"With the first and third watched, the card opens the second, the first not watched: {sevenGap}");
        played[follower.Id].AddRange([Find(seven, 2, 2), Find(seven, 2, 4), Find(seven, 2, 5), Find(seven, 2, 6)]);
        var sevenCaughtUp = await SevenCard();
        Assert(sevenCaughtUp.GetProperty("openItemId").Id() == Find(seven, 2, 7).Id,
            $"With every episode before the card's watched, the card opens its own episode: {sevenCaughtUp}");

        // Missed seasons (the user, 2026-11-29): a show watched to season 2 with seasons 3 and 4 out gives a season card for season 4
        // that names season 3 as the first missed, whatever its file state, and opens season 3's first episode, though it is on disk;
        // a show watched to season 1 with season 3 airing gives an episode card naming season 2, opening season 2's first episode.
        var skipperCards = (await Read(skipper, "")).GetProperty("items").EnumerateArray().ToArray();
        var skippedCard = skipperCards.Single(card => card.GetProperty("seriesId").Id() == skipped.Id);
        Assert(skippedCard.GetProperty("kind").GetString() == "season" && skippedCard.GetProperty("seasonNumber").GetInt32() == 4 &&
            skippedCard.GetProperty("firstSeasonNumber").GetInt32() == 3 && skippedCard.GetProperty("openItemId").Id() == Find(skipped, 3, 1).Id,
            $"A show watched to S2 with S3 and S4 aired: a season 4 card whose first missed season is 3, opening S3E1 (on disk, not watched): {skippedCard}");
        var skippedWeeklyCard = skipperCards.Single(card => card.GetProperty("seriesId").Id() == skippedWeekly.Id);
        Assert(skippedWeeklyCard.GetProperty("kind").GetString() == "episode" && skippedWeeklyCard.GetProperty("seasonNumber").GetInt32() == 3 &&
            skippedWeeklyCard.GetProperty("episodeNumber").GetInt32() == 1 && skippedWeeklyCard.GetProperty("firstSeasonNumber").GetInt32() == 2 &&
            skippedWeeklyCard.GetProperty("openItemId").Id() == Find(skippedWeekly, 2, 1).Id,
            $"A show watched to S1 with S2 aired and S3 airing: an S3E1 card whose first missed season is 2, opening S2E1: {skippedWeeklyCard}");
        // Watching S3E1 of the first leaves season 3 still missed (its second episode), so the card opens S3E2.
        played[skipper.Id].Add(Find(skipped, 3, 1));
        notices.Played(skipper);
        var afterFirst = (await Read(skipper, "")).GetProperty("items").EnumerateArray().Single(card => card.GetProperty("seriesId").Id() == skipped.Id);
        Assert(afterFirst.GetProperty("firstSeasonNumber").GetInt32() == 3 && afterFirst.GetProperty("openItemId").Id() == Find(skipped, 3, 2).Id,
            $"With S3E1 watched the card still names season 3 and opens S3E2: {afterFirst}");
        // With season 3 watched, the season card names its own season alone and opens that season as before (no openItemId).
        played[skipper.Id].Add(Find(skipped, 3, 2));
        notices.Played(skipper);
        var caughtUpTo4 = (await Read(skipper, "")).GetProperty("items").EnumerateArray().Single(card => card.GetProperty("seriesId").Id() == skipped.Id);
        Assert(caughtUpTo4.GetProperty("kind").GetString() == "season" && !caughtUpTo4.TryGetProperty("firstSeasonNumber", out _) &&
            !caughtUpTo4.TryGetProperty("openItemId", out _),
            $"With only the release season missed, the season card has no first season and no open item: {caughtUpTo4}");

        // Playing S3E1 starts the newest season: it becomes an episode card for its latest aired episode not on disk.
        // The answer is kept: the same request is now a hit. A play drops it at once (the cache hears UserDataSaved), so the next
        // request is built again and the card follows the play (the user, 2026-11-28: cache per user).
        await Read(viewer, "");
        Assert(notices.LastTiming.Contains("cache;desc=hit", StringComparison.Ordinal), $"A second read is a hit: {notices.LastTiming}");
        played[viewer.Id].Add(Find(full, 3, 1));
        notices.Played(viewer);
        var started = (await Read(viewer, "")).GetProperty("items").EnumerateArray().Single(card => card.GetProperty("seriesId").Id() == full.Id);
        Assert(started.GetProperty("kind").GetString() == "episode" && started.GetProperty("seasonNumber").GetInt32() == 3 &&
            started.GetProperty("episodeNumber").GetInt32() == 2 && started.GetProperty("openItemId").Id() == Find(full, 3, 2).Id &&
            !started.TryGetProperty("firstSeasonNumber", out _),
            $"A season the user has started gives its latest aired episode not on disk, never a season card, which opens it: {started}");
        played[viewer.Id].Add(Find(full, 3, 2));
        notices.Played(viewer);
        Assert((await Read(viewer, "")).GetProperty("items").EnumerateArray().All(card => card.GetProperty("seriesId").Id() != full.Id),
            "Nothing at or before the furthest played episode ever shows");

        Assert((await Read(other, "")).GetProperty("total").GetInt32() == 0, "Another user's answer reflects their own plays: none");
        Assert((await Read(blocked, "")).GetProperty("total").GetInt32() == 0,
            "A user without access to the library gets no card from it, even with a play in it");

        // An allowed pilot reveals no later episode the user may not see (review P1): with the tag the card is there, once the user
        // blocks the tag it is gone, and the episode's title is nowhere in the answer.
        Find(restricted, 1, 2).Tags = ["jfmod-nr-hidden"];
        Find(restricted, 1, 3).Tags = ["jfmod-nr-hidden"];
        var open = await Read(tagged, "?limit=0&upcoming=true");
        Assert(open.GetProperty("items").EnumerateArray().Any(card => card.GetProperty("seriesId").Id() == restricted.Id) &&
            open.GetProperty("upcoming").EnumerateArray().Any(item => item.GetProperty("episodeNumber").GetInt32() == 3) &&
            open.ToString().Contains("Split Coming", StringComparison.Ordinal) && open.ToString().Contains("Bound Hidden", StringComparison.Ordinal) &&
            open.ToString().Contains("Alternate Hidden", StringComparison.Ordinal) && open.ToString().Contains("Selected Alternate", StringComparison.Ordinal) &&
            open.ToString().Contains("Ungrouped Hidden", StringComparison.Ordinal),
            $"With nothing blocked, the restricted show's second episode is a card and its third is coming: {open}");
        await Read(tagged, "?limit=0&upcoming=true");
        Assert(notices.LastTiming.Contains("cache;desc=hit", StringComparison.Ordinal), $"The tagged user's answer is kept: {notices.LastTiming}");
        // Blocking the tag is a policy save, which Jellyfin 12 announces to no one (UserManager.UpdatePolicyAsync raises no event): the
        // kept answer was built for the user as they were, so it is never served once more.
        tagged.SetPreference(PreferenceKind.BlockedTags, ["jfmod-nr-hidden"]);
        var hidden = await Read(tagged, "?limit=0&upcoming=true");
        Assert(hidden.GetProperty("total").GetInt32() == 0 && hidden.GetProperty("upcoming").GetArrayLength() == 0 &&
            !hidden.ToString().Contains("Episode 2", StringComparison.Ordinal) && !hidden.ToString().Contains("Episode 3", StringComparison.Ordinal) &&
            !hidden.ToString().Contains("Split Coming", StringComparison.Ordinal) && !hidden.ToString().Contains("Bound Hidden", StringComparison.Ordinal) &&
            !hidden.ToString().Contains("Alternate Hidden", StringComparison.Ordinal) && !hidden.ToString().Contains("Selected Alternate", StringComparison.Ordinal) &&
            !hidden.ToString().Contains("Ungrouped Hidden", StringComparison.Ordinal),
            $"A later episode, or one still to air already in the library (also as a further version of the allowed pilot, bound or selected, or one split from it whose binding still names the pilot), that the user may not see gives no card, no title and no date, though the pilot in the same library is allowed: {hidden}");

        // A notice during a build (review, 2026-11-28): the viewer plays the weekly show's newest episode after the build read the
        // plays and before it kept its answer. That answer is never kept: the next read holds the play.
        await Read(viewer, "");
        notices.DuringBuild = () =>
        {
            played[viewer.Id].Add(Find(weekly, 2, 3));
            notices.Played(viewer);
        };
        played[viewer.Id].Add(Find(full, 1, 2));
        notices.Played(viewer);
        await Read(viewer, "");
        var afterRace = await Read(viewer, "");
        Assert(notices.DuringBuild is null && notices.LastTiming.Contains("cache;desc=hit", StringComparison.Ordinal) &&
            afterRace.GetProperty("items").EnumerateArray().All(card => card.GetProperty("seriesId").Id() != weekly.Id),
            $"An answer built before a play that came during its build is never kept: the kept one holds the play: {afterRace} ({notices.LastTiming})");

        // A show in a collection, with the server grouping shows into collections, is still the viewer's show: Jellyfin's listing
        // answers its box set in its place only when grouping is asked for, and the access helpers never ask (review, 2026-11-28).
        Assert(afterRace.GetProperty("items").EnumerateArray().Any(card => card.GetProperty("seriesId").Id() == renumbered.Id),
            $"A readable show in a box set keeps its card: {afterRace}");

        // Events during every build (review P2, 2026-11-29: a library scan's stream of events, then a play): the request is not answered
        // with the last build, which the cache knows an event made old, but with 503 and Retry-After; the next read is built again and
        // holds the play. Each build reads the plays before its event, as a build overlapping the event would.
        await Read(viewer, "");
        var storm = 0;
        void Storm()
        {
            if (++storm == 3) played[viewer.Id].Add(Find(renumbered, 2, 3));
            notices.Played(viewer);
            if (storm < 3) notices.DuringBuild = Storm;
        }

        notices.DuringBuild = Storm;
        notices.Played(viewer);
        using (var client = new HttpClient { BaseAddress = new Uri(address) })
        {
            client.DefaultRequestHeaders.Add("X-Smoke-User", viewer.Id.ToString());
            using var busy = await client.GetAsync("/JellyfinMod/Home/NewReleases");
            var busyBody = await busy.Content.ReadAsStringAsync();
            Assert(storm == 3 && busy.StatusCode == HttpStatusCode.ServiceUnavailable && busy.Headers.RetryAfter?.Delta == TimeSpan.FromSeconds(1) &&
                !busyBody.Contains(renumbered.Id.ToString(), StringComparison.OrdinalIgnoreCase),
                $"With every build made old during it, the answer is 503 with Retry-After 1, not the last build: {(int)busy.StatusCode} {busyBody} (events {storm})");
        }

        var afterStorm = await Read(viewer, "");
        Assert(notices.LastTiming.Contains("cache;desc=miss", StringComparison.Ordinal) &&
            afterStorm.GetProperty("items").EnumerateArray().All(card => card.GetProperty("seriesId").Id() != renumbered.Id),
            $"The read after it is built again and holds the play the last event brought: {afterStorm} ({notices.LastTiming})");
        played[viewer.Id].Remove(Find(renumbered, 2, 3));
        notices.Played(viewer);

        // A save in a transaction (reconciliation, an import, a metadata refresh) tells the cache at the save, while other readers
        // still see the old rows, and again at the commit: an answer built in between is not kept past the commit.
        await using (var database = new ModDbContext(dbPath))
        {
            await using var transaction = await database.Database.BeginTransactionAsync();
            var thirdRow = await database.Episodes.SingleAsync(episode => episode.TmdbId == 9206203);
            thirdRow.State = FileState.OnDisk;
            await database.SaveChangesAsync();
            var during = (await Read(viewer, "")).GetProperty("items").EnumerateArray().Single(card => card.GetProperty("seriesId").Id() == renumbered.Id);
            Assert(during.GetProperty("episodeNumber").GetInt32() == 3, $"Before the commit a build still reads the old rows: {during}");
            await transaction.CommitAsync();
        }

        var committed = (await Read(viewer, "")).GetProperty("items").EnumerateArray().Single(card => card.GetProperty("seriesId").Id() == renumbered.Id);
        Assert(notices.LastTiming.Contains("cache;desc=miss", StringComparison.Ordinal) && committed.GetProperty("episodeNumber").GetInt32() == 2,
            $"After the commit the answer is built again from the committed rows: {committed} ({notices.LastTiming})");
        await using (var database = new ModDbContext(dbPath))
        {
            (await database.Episodes.SingleAsync(episode => episode.TmdbId == 9206203)).State = FileState.None;
            await database.SaveChangesAsync();
        }

        // A progress report is no play, unless it went past the resume limit, when Jellyfin marks the episode played in it and a
        // client that is closed sends nothing more: the renumbered show's newest episode, played that way, ends its card at once.
        await Read(viewer, "");
        notices.Progress(viewer, played: false);
        await Read(viewer, "");
        Assert(notices.LastTiming.Contains("cache;desc=hit", StringComparison.Ordinal), $"A position alone keeps the answer: {notices.LastTiming}");
        played[viewer.Id].Add(Find(renumbered, 2, 3));
        notices.Progress(viewer, played: true);
        var finished = await Read(viewer, "");
        Assert(finished.GetProperty("items").EnumerateArray().All(card => card.GetProperty("seriesId").Id() != renumbered.Id),
            $"A progress report that played the episode drops the answer: {finished} ({notices.LastTiming})");
        played[viewer.Id].Remove(Find(renumbered, 2, 3));
        notices.Played(viewer);

        // A library the viewer no longer sees (removed, or taken out of their policy), with no notice of it: no card from it is
        // served once more.
        await Read(viewer, "");
        await Read(viewer, "");
        Assert(notices.LastTiming.Contains("cache;desc=hit", StringComparison.Ordinal), $"The viewer's answer is kept: {notices.LastTiming}");
        Root.Gone.Add((viewer.Id, libraryId));
        var withoutLibrary = await Read(viewer, "");
        Assert(notices.LastTiming.Contains("cache;desc=miss", StringComparison.Ordinal) && withoutLibrary.GetProperty("total").GetInt32() == 0,
            $"Once the viewer cannot see the library, its cards are gone at once: {withoutLibrary} ({notices.LastTiming})");
        Root.Gone.Clear();
        await Read(viewer, "");

        // A kept answer ends at midnight: a week on, the weekly show's fourth episode has aired and is its card. Its placeholder item
        // is there already (the sync makes one as an episode airs), so only the day decides.
        Native(weekly, 2, 4, true);
        await Read(viewer, "");
        Assert(notices.LastTiming.Contains("cache;desc=hit", StringComparison.Ordinal), $"The viewer's answer is kept: {notices.LastTiming}");
        notices.Time.Shift = TimeSpan.FromDays(7);
        var later = (await Read(viewer, "")).GetProperty("items").EnumerateArray().Single(card => card.GetProperty("seriesId").Id() == weekly.Id);
        Assert(notices.LastTiming.Contains("cache;desc=miss", StringComparison.Ordinal) && later.GetProperty("episodeNumber").GetInt32() == 4,
            $"An episode that has aired since the answer was kept is its show's card once its day comes: {later} ({notices.LastTiming})");
        notices.Time.Shift = TimeSpan.Zero;

        Console.WriteLine("PASS: New Releases endpoint (nr.t2) over authenticated HTTP: season and episode cards, the episode a card opens, missed seasons, order, limit, upcoming, plays, library and item access, and its per-user cache (hits, plays, a play during a build, events during every build, a progress that plays, a blocked tag with no notice (a further version's own tag included), a library gone with no notice, a show in a box set, a transaction's commit, an episode's air day)");
    }

    private static Guid Id(this JsonElement value) => Guid.Parse(value.GetString()!);

    private static string Day(DateTime date) => date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Jellyfin's own id scheme for an item made from a path (<c>LibraryManager.GetNewItemId</c>): MD5 of the type and the key.</summary>
    private static Guid ItemId(string key, Type type) =>
        new(MD5.HashData(Encoding.Unicode.GetBytes(type.FullName + key.ToLowerInvariant())));

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    /// <summary>Series the server groups into a box set (fixture), by series id.</summary>
    private static readonly Dictionary<Guid, Guid> InBoxSet = new();

    private sealed class Root(Guid blockedUser, CollectionFolder[] libraries) : Folder
    {
        /// <summary>Libraries a user no longer sees (a removed library, a changed policy), with no notice of it.</summary>
        public static HashSet<(Guid User, Guid Library)> Gone { get; } = [];

        public override IReadOnlyList<BaseItem> GetChildren(User user, bool includeLinkedChildren, InternalItemsQuery? query = null) =>
            user.Id == blockedUser ? [] : libraries.Where(library => !Gone.Contains((user.Id, library.Id))).ToArray();
    }

    /// <summary>Raises the notices Jellyfin would, and moves the clock.</summary>
    private sealed class Notices
    {
        public EventHandler<Jellyfin.Data.Events.GenericEventArgs<User>>? UserUpdated;
        public EventHandler<UserDataSaveEventArgs>? UserDataSaved;
        public ShiftedTime Time { get; } = new();
        public string LastTiming { get; set; } = "";

        /// <summary>Runs once, in the next build, after it has read the plays and before it keeps its answer.</summary>
        public Action? DuringBuild { get; set; }

        public List<BaseItem> WhileBuilding(List<BaseItem> read)
        {
            var during = DuringBuild;
            DuringBuild = null;
            during?.Invoke();
            return read;
        }

        public void Played(User user) => UserDataSaved?.Invoke(this, new UserDataSaveEventArgs
        {
            UserId = user.Id, SaveReason = UserDataSaveReason.TogglePlayed
        });

        /// <summary>A progress report; past the resume limit Jellyfin has marked the item played in it.</summary>
        public void Progress(User user, bool played) => UserDataSaved?.Invoke(this, new UserDataSaveEventArgs
        {
            UserId = user.Id, SaveReason = UserDataSaveReason.PlaybackProgress, UserData = new UserItemData { Key = "progress", Played = played }
        });
    }

    /// <summary>The system clock, moved on by <see cref="Shift"/>.</summary>
    private sealed class ShiftedTime : TimeProvider
    {
        public TimeSpan Shift { get; set; }

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Shift;
    }

    private sealed class Library : CollectionFolder
    {
        public Func<InternalItemsQuery, IReadOnlyList<BaseItem>> Query { get; set; } = _ => [];

        protected override MediaBrowser.Model.Querying.QueryResult<BaseItem> GetItemsInternal(InternalItemsQuery query)
        {
            var found = Query(query);
            return new() { Items = found, TotalRecordCount = found.Count };
        }
    }

    /// <summary>A series whose episode query answers from the fixture's items, as Jellyfin's would for the user.</summary>
    private sealed class NrSeries : Series
    {
        public static Func<Series, InternalItemsQuery, IReadOnlyList<BaseItem>> Episodes { get; set; } = (_, _) => [];

        public override string GetClientTypeName() => nameof(Series);

        protected override MediaBrowser.Model.Querying.QueryResult<BaseItem> GetItemsInternal(InternalItemsQuery query)
        {
            var found = Episodes(this, query);
            return new() { Items = found, TotalRecordCount = found.Count };
        }
    }
}

using System.Net;
using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using JellyfinMod;
using JellyfinMod.Api;
using JellyfinMod.Data;
using JellyfinMod.Services;
using JellyfinMod.Services.Ratings;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.System;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Episode = MediaBrowser.Controller.Entities.TV.Episode;
using UserDataSaveReason = MediaBrowser.Model.Entities.UserDataSaveReason;

/// <summary>
/// Home's Continue Watching and Start Watching on the server (nr.t5) over a real Kestrel host: production MVC, authentication,
/// serialization, the plugin's real builder and per-user cache. The native library (items, user data, Next Up, Latest, access) is
/// the fixture boundary; no running Jellyfin is contacted.
/// </summary>
internal static class HomeRowsScenarios
{
    public static async Task RunAsync(string folder)
    {
        var viewer = new User("home-viewer", "auth", "reset") { Id = Guid.NewGuid() };
        var movies = new Library { Id = Guid.NewGuid(), CollectionType = CollectionType.movies };
        var shows = new Library { Id = Guid.NewGuid(), CollectionType = CollectionType.tvshows };
        // A library the viewer cannot read: Start Watching never reads it, whatever the browser asks.
        var hidden = new Library { Id = Guid.NewGuid(), CollectionType = CollectionType.movies };
        var root = new Root([movies, shows]);
        var items = new Dictionary<Guid, BaseItem>();
        var libraryOf = new Dictionary<Guid, Guid>();
        var data = new Dictionary<(Guid User, Guid Item), UserItemData>();
        var nextUp = new List<BaseItem>();
        var now = DateTime.UtcNow;
        bool Visible(BaseItem item, User? user) => user is null || !item.Tags.Intersect(user.GetPreference(PreferenceKind.BlockedTags)).Any();
        UserItemData DataOf(User user, BaseItem item) =>
            data.TryGetValue((user.Id, item.Id), out var found) ? found : new UserItemData { Key = item.Id.ToString("N") };
        var notices = new Notices();
        var library = Stub<ILibraryManager>.Create((method, args) => method.Name switch
        {
            "GetUserRootFolder" => root,
            "GetItemById" when args?[0] is Guid id => items.GetValueOrDefault(id),
            "GetCollectionFolders" => new List<Folder>(),
            "add_ItemAdded" => notices.ItemAdded += (EventHandler<ItemChangeEventArgs>)args![0]!,
            // Resume: the user's items with a position, newest played first, as the user may see them.
            "GetItemsResult" when args?[0] is InternalItemsQuery { IsResumable: true } query => new QueryResult<BaseItem>(items.Values
                .Where(item => Visible(item, query.User) && DataOf(query.User!, item).PlaybackPositionTicks > 0)
                .OrderByDescending(item => DataOf(query.User!, item).LastPlayedDate).Take(query.Limit ?? int.MaxValue).ToList()),
            // The user's most recently played episodes.
            "GetItemList" when args?[0] is InternalItemsQuery { IncludeItemTypes: [BaseItemKind.Episode] } query => items.Values.OfType<Episode>()
                .Where(item => Visible(item, query.User) && DataOf(query.User!, item).LastPlayedDate is not null)
                .OrderByDescending(item => DataOf(query.User!, item).LastPlayedDate).Take(query.Limit ?? int.MaxValue).Cast<BaseItem>().ToList(),
            // Whether a series holds an episode file: its episodes that are not placeholders.
            "GetItemIds" when args?[0] is InternalItemsQuery { AncestorIds.Length: 1 } query => items.Values.OfType<Episode>()
                .Where(item => item.SeriesId == query.AncestorIds[0] && !item.IsPlaceHolder && Visible(item, query.User)).Select(item => item.Id)
                .Take(query.Limit ?? int.MaxValue).ToList(),
            _ => null
        });
        // An item's own visibility reads its inherited tags through it.
        var libraryBefore = BaseItem.LibraryManager;
        BaseItem.LibraryManager = library;
        // Next Up in its own order, paged as Jellyfin pages it, each read noted.
        var nextUpReads = new List<(int Start, int? Limit)>();
        var nextUpTakes = TimeSpan.Zero;
        // Jellyfin 12.4 picks a show's preferred version without asking whether the user may see it.
        var preferred = new HashSet<Guid>();
        QueryResult<BaseItem> ReadNextUp(NextUpQuery query)
        {
            Thread.Sleep(nextUpTakes);
            nextUpReads.Add((query.StartIndex ?? 0, query.Limit));
            return new QueryResult<BaseItem>(nextUp.Where(item => preferred.Contains(item.Id) || Visible(item, query.User)).Skip(query.StartIndex ?? 0)
                .Take(query.Limit ?? int.MaxValue).ToList());
        }

        var tv = Stub<ITVSeriesManager>.Create((method, args) => method.Name == "GetNextUp" && args?[0] is NextUpQuery query
            ? ReadNextUp(query)
            : null);
        // Latest: the library's items, newest added first, as the user may see them; one item per group.
        // The user groups the movie library into a Movies view (Jellyfin's GroupedFolders): /UserViews lists the view, whose Latest
        // reads the libraries in it.
        var grouped = new UserView { Id = Guid.NewGuid(), Name = "Movies" };
        var views = Stub<IUserViewManager>.Create((method, args) => method.Name == "GetUserViews"
            ? new Folder[] { grouped, shows }
            : method.Name == "GetLatestItems" && args?[0] is LatestItemsQuery query
            ? items.Values.Where(item => (query.ParentId == grouped.Id ? movies.Id : query.ParentId) == libraryOf.GetValueOrDefault(item.Id) && Visible(item, query.User))
                .OrderByDescending(item => item.DateCreated).Take(query.Limit ?? int.MaxValue)
                .Select(item => new Tuple<BaseItem, List<BaseItem>>(null!, [item])).ToList()
            : null);
        var users = Stub<IUserManager>.Create((method, args) => method.Name switch
        {
            "GetUserById" => (Guid)args![0]! == viewer.Id ? viewer : null,
            "GetUserDto" => new UserDto { Id = ((User)args![0]!).Id, Name = ((User)args[0]!).Username },
            _ => null
        });
        var userData = Stub<IUserDataManager>.Create((method, args) => method.Name switch
        {
            "add_UserDataSaved" => notices.UserDataSaved += (EventHandler<UserDataSaveEventArgs>)args![0]!,
            "GetUserData" when args?[0] is User user && args[1] is BaseItem item => DataOf(user, item),
            _ => null
        });
        BaseItemDto Dto(BaseItem item, User? user) => new()
        {
            Id = item.Id, Name = item.Name, Type = item.GetBaseItemKind(), DateCreated = item.DateCreated, ProviderIds = item.ProviderIds,
            SeriesId = (item as Episode)?.SeriesId, IsPlaceHolder = (item as Video)?.IsPlaceHolder,
            UserData = user is null ? null : new UserItemDataDto
            {
                Key = item.Id.ToString("N"), ItemId = item.Id, PlaybackPositionTicks = DataOf(user, item).PlaybackPositionTicks,
                LastPlayedDate = DataOf(user, item).LastPlayedDate, Played = DataOf(user, item).Played
            }
        };
        var dto = Stub<IDtoService>.Create((method, args) => method.Name switch
        {
            "GetBaseItemDto" => new BaseItemDto { Id = ((BaseItem)args![0]!).Id, Name = ((BaseItem)args[0]!).Name },
            "GetBaseItemDtos" => ((IReadOnlyList<BaseItem>)args![0]!).Where(item => Visible(item, args[2] as User)).Select(item => Dto(item, args[2] as User)).ToList(),
            _ => null
        });
        var localization = Stub<ILocalizationManager>.Create((_, _) => null);
        var dbPath = Path.Combine(folder, "home-rows.db");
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
        builder.Services.AddSingleton(library);
        builder.Services.AddSingleton(users);
        builder.Services.AddSingleton(userData);
        builder.Services.AddSingleton(tv);
        builder.Services.AddSingleton(views);
        builder.Services.AddSingleton(dto);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddTransient(_ => new LibraryAccess(users, library, localization));
        builder.Services.AddTransient<HomeRowsBuilder>();
        builder.Services.AddSingleton<HomeRowsCache>();
        builder.Services.AddSingleton(Stub<ISystemManager>.Create((method, _) => method.Name == "GetSystemInfo"
            ? new SystemInfo { ServerName = "home", Version = "12.4.0" }
            : new PublicSystemInfo { ServerName = "home", Version = "12.4.0" }));
        builder.Services.AddTransient<HostRatingsReader>();
        builder.Services.AddTransient(provider => new RatingsStore(provider.GetRequiredService<ModDbContext>(), provider.GetRequiredService<HostRatingsReader>(), TimeProvider.System));
        builder.Services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(provider => provider.GetRequiredService<HomeRowsCache>());
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.Services.GetRequiredService<DatabaseInitializer>().StartAsync(default);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

        Movie MakeMovie(string name, Guid inLibrary, int addedHoursAgo, int tmdb)
        {
            var movie = new Movie { Id = Guid.NewGuid(), Name = name, DateCreated = now.AddHours(-addedHoursAgo), Path = $"/media/{name}.mkv" };
            movie.ProviderIds["Tmdb"] = tmdb.ToString(System.Globalization.CultureInfo.InvariantCulture);
            items[movie.Id] = movie;
            libraryOf[movie.Id] = inLibrary;
            return movie;
        }

        var show = new Series { Id = Guid.NewGuid(), Name = "JellyfinMod Home Show", DateCreated = now.AddDays(-30) };
        items[show.Id] = show;
        Episode MakeEpisode(int number, int addedHoursAgo)
        {
            var episode = new Episode
            {
                Id = Guid.NewGuid(), Name = $"Episode {number}", SeriesId = show.Id, ParentIndexNumber = 1, IndexNumber = number,
                DateCreated = now.AddHours(-addedHoursAgo), Path = $"/media/show/S01E0{number}.mkv"
            };
            items[episode.Id] = episode;
            libraryOf[episode.Id] = shows.Id;
            return episode;
        }

        var resumed = MakeMovie("JellyfinMod Home Resumed", movies.Id, 72, 9301);
        var older = MakeMovie("JellyfinMod Home Older", movies.Id, 48, 9302);
        var private_ = MakeMovie("JellyfinMod Home Private", hidden.Id, 1, 9303);
        var first = MakeEpisode(1, 40);
        var second = MakeEpisode(2, 30);
        // Resumed two hours ago; the show's first episode played an hour ago, so its Next Up episode comes first.
        data[(viewer.Id, resumed.Id)] = new UserItemData { Key = "r", PlaybackPositionTicks = 100, LastPlayedDate = now.AddHours(-2) };
        data[(viewer.Id, first.Id)] = new UserItemData { Key = "f", Played = true, LastPlayedDate = now.AddHours(-1) };
        nextUp.Add(second);

        string timing = "";
        async Task<JsonElement[]> Read(string path)
        {
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            client.DefaultRequestHeaders.Add("X-Smoke-User", viewer.Id.ToString());
            using var response = await client.GetAsync(path);
            var body = await response.Content.ReadAsStringAsync();
            Assert(response.StatusCode == HttpStatusCode.OK, $"{path} answers: {(int)response.StatusCode} {body}");
            timing = string.Join(", ", response.Headers.GetValues("Server-Timing"));
            return JsonDocument.Parse(body).RootElement.GetProperty("Items").EnumerateArray().Select(item => item.Clone()).ToArray();
        }

        Guid IdOf(JsonElement item) => Guid.Parse(item.GetProperty("Id").GetString()!);
        var continuePath = "/JellyfinMod/Home/ContinueWatching?resume=true&nextUp=true&nextUpDateCutoff=" + now.AddDays(-365).ToString("yyyy-MM-dd") +
            "&rewatching=false";
        var startPath = $"/JellyfinMod/Home/StartWatching?libraryIds={movies.Id:N},{shows.Id:N},{hidden.Id:N}";

        using (var anonymous = new HttpClient { BaseAddress = new Uri(address) })
        using (var refused = await anonymous.GetAsync("/JellyfinMod/Home/ContinueWatching"))
            Assert(refused.StatusCode == HttpStatusCode.Unauthorized, "An anonymous Continue Watching request gets 401");

        var watching = await Read(continuePath);
        Assert(timing.Contains("cache;desc=miss", StringComparison.Ordinal) && watching.Select(IdOf).SequenceEqual([second.Id, resumed.Id]),
            $"Continue Watching merges Next Up and resume points, newest first, a Next Up episode dated by its show's last play: {string.Join(",", watching.Select(IdOf))} ({timing})");
        await Read(continuePath);
        Assert(timing.Contains("cache;desc=hit", StringComparison.Ordinal), $"A second read is a hit: {timing}");

        // A play moves Continue Watching at once: a progress report (no rebuild ahead) gives the movie its new position and puts it first.
        data[(viewer.Id, resumed.Id)] = new UserItemData { Key = "r", PlaybackPositionTicks = 500, LastPlayedDate = DateTime.UtcNow };
        notices.Progress(viewer, resumed);
        watching = await Read(continuePath);
        Assert(timing.Contains("cache;desc=miss", StringComparison.Ordinal) && IdOf(watching[0]) == resumed.Id &&
            watching[0].GetProperty("UserData").GetProperty("PlaybackPositionTicks").GetInt64() == 500,
            $"A progress report is in Continue Watching on the next read, with its position: {watching[0]} ({timing})");

        var starting = await Read(startPath);
        Assert(timing.Contains("cache;desc=miss", StringComparison.Ordinal) &&
            starting.Select(IdOf).SequenceEqual([second.Id, older.Id, resumed.Id]) && !starting.Select(IdOf).Contains(private_.Id),
            $"Start Watching lists the readable libraries' Latest, newest added first, one card per series, never a library the user cannot read: {string.Join(",", starting.Select(IdOf))} ({timing})");
        await Read(startPath);
        Assert(timing.Contains("cache;desc=hit", StringComparison.Ordinal), $"Start Watching is kept: {timing}");

        // A new file: Jellyfin adds the movie and says so; it is first in Start Watching on the next read.
        var added = MakeMovie("JellyfinMod Home Added", movies.Id, 0, 9304);
        notices.Added(added);
        starting = await Read(startPath);
        Assert(timing.Contains("cache;desc=miss", StringComparison.Ordinal) && IdOf(starting[0]) == added.Id,
            $"A new file is in Start Watching on the next read: {string.Join(",", starting.Select(IdOf))} ({timing})");
        await Read(continuePath);
        await Read(continuePath);
        Assert(timing.Contains("cache;desc=hit", StringComparison.Ordinal), $"Continue Watching is kept: {timing}");

        // A blocked tag, saved with no notice (Jellyfin 12 announces no policy save): the movie leaves both rows at once.
        resumed.Tags = ["jfmod-home-hidden"];
        added.Tags = ["jfmod-home-hidden"];
        viewer.SetPreference(PreferenceKind.BlockedTags, ["jfmod-home-hidden"]);
        watching = await Read(continuePath);
        Assert(watching.Select(IdOf).SequenceEqual([second.Id]), $"A blocked movie leaves Continue Watching at once: {string.Join(",", watching.Select(IdOf))} ({timing})");
        starting = await Read(startPath);
        Assert(!starting.Select(IdOf).Contains(added.Id) && !starting.Select(IdOf).Contains(resumed.Id),
            $"A blocked movie leaves Start Watching at once: {string.Join(",", starting.Select(IdOf))} ({timing})");

        // A series with nothing but placeholders is no file: it never shows in Start Watching.
        second.IsPlaceHolder = true;
        first.IsPlaceHolder = true;
        notices.Added(second);
        starting = await Read(startPath);
        Assert(starting.Select(IdOf).SequenceEqual([older.Id]), $"Only what has a file is in Start Watching: {string.Join(",", starting.Select(IdOf))}");
        // A grouped view is the user's own: Start Watching reads it as the web's Latest read did.
        starting = await Read($"/JellyfinMod/Home/StartWatching?libraryIds={grouped.Id:N}");
        Assert(starting.Select(IdOf).SequenceEqual([older.Id]), $"A library grouped into a view keeps its titles in Start Watching: {string.Join(",", starting.Select(IdOf))}");

        // More titles in progress than the row holds: the 24 played last are its cards, newest first, and the show's placeholder next
        // episode, played later than all of them, is there without taking a card's place (the user, 2026-12-10).
        var inProgress = Enumerable.Range(0, 30).Select(index => MakeMovie($"JellyfinMod Home Progress {index}", movies.Id, 100, 9400 + index)).ToList();
        foreach (var (movie, index) in inProgress.Select((movie, index) => (movie, index)))
            data[(viewer.Id, movie.Id)] = new UserItemData { Key = "p" + index, PlaybackPositionTicks = 100, LastPlayedDate = now.AddHours(-10 - index) };
        notices.Progress(viewer, inProgress[0]);
        watching = await Read(continuePath);
        Assert(watching.Select(IdOf).SequenceEqual(inProgress.Take(24).Select(movie => movie.Id).Prepend(second.Id)),
            $"Continue Watching is the 24 titles played last, a placeholder beside them: {watching.Length} cards");

        // Placeholder next episodes past what the first Next Up read leaves room for: 25 of the first 48 shows have no file, and the
        // 24th show with one is the 49th. The row still has its 24 cards with a file, and the placeholders of the first read.
        foreach (var movie in inProgress) data.Remove((viewer.Id, movie.Id));
        nextUp.Clear();
        List<Episode> NextShows(int from, int count, bool placeholder) => Enumerable.Range(from, count).Select(index =>
        {
            var series = new Series { Id = Guid.NewGuid(), Name = $"JellyfinMod Home Next {index}", DateCreated = now.AddDays(-40) };
            var watched = new Episode { Id = Guid.NewGuid(), Name = "Watched", SeriesId = series.Id, ParentIndexNumber = 1, IndexNumber = 1, Path = $"/media/next{index}/S01E01.mkv" };
            var next = new Episode { Id = Guid.NewGuid(), Name = "Next", SeriesId = series.Id, ParentIndexNumber = 1, IndexNumber = 2, IsPlaceHolder = placeholder, Path = $"/media/next{index}/S01E02.mkv" };
            foreach (var item in new BaseItem[] { series, watched, next }) items[item.Id] = item;
            data[(viewer.Id, watched.Id)] = new UserItemData { Key = "n" + index, Played = true, LastPlayedDate = now.AddMinutes(-index) };
            nextUp.Add(next);
            return next;
        }).ToList();
        async Task<Guid[]> ReadRow()
        {
            nextUpReads.Clear();
            notices.Progress(viewer, inProgress[0]);
            return (await Read(continuePath)).Select(IdOf).ToArray();
        }

        var withoutFile = NextShows(0, 25, true);
        var withFile = NextShows(25, 24, false);
        // More shows with no file after that one: the rest is read only for shows with one.
        NextShows(49, 10, true);
        var row = await ReadRow();
        Assert(row.SequenceEqual(withoutFile.Concat(withFile).Select(item => item.Id)) && nextUpReads.SequenceEqual([(0, 48), (48, null)]),
            $"The 24th show with a file, the 49th of Next Up, is in Continue Watching: {row.Length} cards, reads {string.Join(" ", nextUpReads)}");
        // One placeholder less leaves room for 24: one read, as ever; and one read when the feed has no more.
        nextUp.Remove(withoutFile[0]);
        row = await ReadRow();
        Assert(row.Count(id => withFile.Any(item => item.Id == id)) == 24 && nextUpReads.SequenceEqual([(0, 48)]),
            $"A first read that holds 24 shows with a file is the only one: {row.Length} cards, reads {string.Join(" ", nextUpReads)}");
        nextUp.RemoveRange(30, nextUp.Count - 30);
        row = await ReadRow();
        Assert(row.Length == 30 && nextUpReads.SequenceEqual([(0, 48)]), $"A feed that ends in the first read is read once: {row.Length} cards, reads {string.Join(" ", nextUpReads)}");

        // The first screen (ip.23): each row in it is what its own request answers, from the same kept answer; a library the user cannot
        // read and a blocked title stay out of it; a row that is not ready is left out, and its own request then finds it built.
        async Task<(HttpStatusCode Status, JsonElement Body, string Timing)> ReadFirst(string query, bool signedIn = true)
        {
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            if (signedIn) client.DefaultRequestHeaders.Add("X-Smoke-User", viewer.Id.ToString());
            using var response = await client.GetAsync("/JellyfinMod/Home/FirstScreen?" + query);
            var body = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, response.IsSuccessStatusCode ? JsonDocument.Parse(body).RootElement.Clone() : default,
                response.Headers.TryGetValues("Server-Timing", out var values) ? string.Join(", ", values) : "");
        }

        var firstQuery = continuePath[(continuePath.IndexOf('?') + 1)..] + $"&latest=true&libraryIds={movies.Id:N},{shows.Id:N},{hidden.Id:N}";
        notices.Added(older);
        var screen = await ReadFirst(firstQuery);
        Assert(screen.Status == HttpStatusCode.OK && screen.Timing.Contains("continue;desc=miss", StringComparison.Ordinal), $"The first screen builds a dropped row: {screen.Status} {screen.Timing}");
        watching = await Read(continuePath);
        Assert(timing.Contains("cache;desc=hit", StringComparison.Ordinal) &&
            screen.Body.GetProperty("continueWatching").GetProperty("Items").EnumerateArray().Select(item => item.GetRawText()).SequenceEqual(watching.Select(item => item.GetRawText())),
            $"The first screen's Continue Watching is the row's own answer, kept for it: {timing}");
        starting = await Read(startPath);
        var startingFirst = screen.Body.GetProperty("startWatching").GetProperty("Items").EnumerateArray().ToArray();
        Assert(timing.Contains("cache;desc=hit", StringComparison.Ordinal) && startingFirst.Select(item => item.GetRawText()).SequenceEqual(starting.Select(item => item.GetRawText())) &&
            !startingFirst.Select(IdOf).Any(id => id == private_.Id || id == added.Id || id == resumed.Id),
            $"The first screen's Start Watching is the row's own answer, without what the user may not see: {string.Join(",", startingFirst.Select(IdOf))} ({timing})");
        Assert(IdOf(screen.Body.GetProperty("user")) == viewer.Id &&
            screen.Body.GetProperty("views").GetProperty("Items").EnumerateArray().Select(IdOf).SequenceEqual([grouped.Id, shows.Id]) &&
            screen.Body.GetProperty("publicInfo").GetProperty("ServerName").GetString() == "home" && screen.Body.GetProperty("ratingsDefaults").GetProperty("enabled").ValueKind is JsonValueKind.True or JsonValueKind.False,
            $"The first screen holds the caller, their views, the server and the ratings defaults: {screen.Body}");
        screen = await ReadFirst(firstQuery);
        Assert(screen.Timing.Contains("continue;desc=hit", StringComparison.Ordinal) && screen.Timing.Contains("start;desc=hit", StringComparison.Ordinal), $"A second first screen reads both rows from memory: {screen.Timing}");
        screen = await ReadFirst(firstQuery.Replace("latest=true", "latest=false", StringComparison.Ordinal));
        Assert(!screen.Body.TryGetProperty("startWatching", out _) && !screen.Body.TryGetProperty("newReleases", out _), $"Without the Latest section its rows are not read: {screen.Body}");
        nextUpTakes = TimeSpan.FromSeconds(1);
        nextUpReads.Clear();
        notices.Progress(viewer, inProgress[0]);
        var slow = System.Diagnostics.Stopwatch.StartNew();
        screen = await ReadFirst(firstQuery);
        Assert(screen.Status == HttpStatusCode.OK && slow.ElapsedMilliseconds < 1000 && !screen.Body.TryGetProperty("continueWatching", out _) && screen.Body.TryGetProperty("startWatching", out _),
            $"A row that is not ready is left out and the rest answers in time: {slow.ElapsedMilliseconds} ms, {screen.Timing}");
        await Read(continuePath);
        Assert(timing.Contains("cache;desc=hit", StringComparison.Ordinal) && nextUpReads.SequenceEqual([(0, 48)]), $"The row left out was still built, once, for its own request: {timing}");
        Assert((await ReadFirst(firstQuery, false)).Status == HttpStatusCode.Unauthorized, "An anonymous first screen gets 401");
        Assert((await ReadFirst("nextUpDateCutoff=yesterday")).Status == HttpStatusCode.BadRequest && (await ReadFirst("libraryIds=x")).Status == HttpStatusCode.BadRequest, "A cutoff or library id that is not one gets 400");
        nextUpTakes = TimeSpan.Zero;

        // The fourth of 25 shows with a file is a version hidden from this user: the 25th takes its place (Codex review 2026-12-23, P3 8).
        nextUp.Clear();
        var known = NextShows(60, 25, false);
        known[3].Tags = ["jfmod-home-hidden"];
        preferred.Add(known[3].Id);
        row = await ReadRow();
        Assert(row.SequenceEqual(known.Where(item => item != known[3]).Select(item => item.Id)), $"A hidden version takes no card's place: {row.Length} cards");
        // Within the first read, one that is hidden is made up for from the rest.
        nextUp.Remove(known[24]);
        withoutFile = NextShows(85, 24, true);
        var last = NextShows(109, 2, false);
        row = await ReadRow();
        Assert(row.Count(id => known.Concat(last).Any(item => item.Id == id)) == 24 && row.Contains(last[0].Id), $"Nor in a feed read on past its placeholders: {row.Length} cards, reads {string.Join(" ", nextUpReads)}");
        await app.StopAsync();
        BaseItem.LibraryManager = libraryBefore;
        Console.WriteLine("PASS: Home Continue Watching and Start Watching (nr.t5) over authenticated HTTP: merge and order, readable libraries only, files only, one per series, and the per-user cache (hits, a progress report, a new file, a blocked tag with no notice), grouped library views, Next Up read on past its placeholders, and the first screen's one answer (ip.23)");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Notices
    {
        public EventHandler<ItemChangeEventArgs>? ItemAdded;
        public EventHandler<UserDataSaveEventArgs>? UserDataSaved;

        public void Added(BaseItem item) => ItemAdded?.Invoke(this, new ItemChangeEventArgs { Item = item });

        public void Progress(User user, BaseItem item) => UserDataSaved?.Invoke(this, new UserDataSaveEventArgs
        {
            UserId = user.Id, Item = item, SaveReason = UserDataSaveReason.PlaybackProgress, UserData = new UserItemData { Key = "p" }
        });
    }

    private sealed class Root(CollectionFolder[] libraries) : Folder
    {
        public override IReadOnlyList<BaseItem> GetChildren(User user, bool includeLinkedChildren, InternalItemsQuery? query = null) => libraries;
    }

    private sealed class Library : CollectionFolder;
}

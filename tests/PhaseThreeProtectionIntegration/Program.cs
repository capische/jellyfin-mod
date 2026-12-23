using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Encodings.Web;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using JellyfinMod;
using JellyfinMod.Api;
using JellyfinMod.Data;
using JellyfinMod.Services;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.Tasks;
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
using Microsoft.Extensions.Options;

var folder = Path.Combine(Path.GetTempPath(), "jfmod-phase-three-protection-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(folder);
var downloads = Path.Combine(folder, "downloads");
var library = Path.Combine(folder, "library");
Directory.CreateDirectory(downloads);
Directory.CreateDirectory(library);
var source = Path.Combine(downloads, "fixture.mkv");
var media = Path.Combine(library, "fixture.mkv");
await File.WriteAllBytesAsync(source, new byte[4096]);
if (NativeTestMethods.Link(source, media) != 0) throw new IOException("Could not create the hardlink fixture.");

var builder = WebApplication.CreateSlimBuilder();
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Logging.ClearProviders();
var app = builder.Build();
var ratio = 2.5;
var completed = 4096UL;
var seedScenario = SeedScenario.Ratio;
var sawSessionToken = false;
// P3.T17: an optional second, still-downloading multi-file torrent using the incomplete dir.
var multiFile = false;
var incomplete = Path.Combine(folder, "incomplete");
// Codex delta review 1: a TMDB stand-in for the series refresh, answering what TmdbFixtures holds.
app.MapGet("/3/{**path}", async context =>
{
    var path = (string)context.Request.RouteValues["path"]!;
    if (!TmdbFixtures.Responses.TryGetValue(path, out var json))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    // P1.FU4: TMDB appends each requested season/N to the series response as a property of that name.
    var appended = context.Request.Query["append_to_response"].ToString().Split(',')
        .Where(item => item.StartsWith("season/", StringComparison.Ordinal)).ToArray();
    if (appended.Length > 0)
    {
        var series = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        foreach (var item in appended)
            if (TmdbFixtures.Responses.TryGetValue(path + "/" + item, out var season))
                series[item] = System.Text.Json.Nodes.JsonNode.Parse(season);
        json = series.ToJsonString();
    }

    context.Response.ContentType = "application/json";
    await context.Response.WriteAsync(json);
});
app.MapPost("/transmission/rpc", async context =>
{
    if (context.Request.Headers["X-Transmission-Session-Id"] != "fixture-session")
    {
        context.Response.StatusCode = StatusCodes.Status409Conflict;
        context.Response.Headers["X-Transmission-Session-Id"] = "fixture-session";
        return;
    }

    sawSessionToken = true;
    using var request = await JsonDocument.ParseAsync(context.Request.Body);
    var method = request.RootElement.GetProperty("method").GetString();
    context.Response.ContentType = "application/json";
    if (method == "session-get")
    {
        await context.Response.WriteAsJsonAsync(new
        {
            result = "success",
            arguments = new Dictionary<string, object>
            {
                ["version"] = "4.0.5",
                ["seedRatioLimited"] = true,
                ["seedRatioLimit"] = 2.0,
                ["idle-seeding-limit-enabled"] = false,
                ["idle-seeding-limit"] = 1440,
                ["incomplete-dir-enabled"] = multiFile,
                ["incomplete-dir"] = incomplete,
                ["rename-partial-files"] = true
            }
        });
        return;
    }

    await context.Response.WriteAsJsonAsync(new
    {
        result = "success",
        arguments = new
        {
            torrents = new object[]
            {
                new
                {
                    id = 1,
                    hashString = "fixture",
                    downloadDir = downloads,
                    files = new[] { new { name = "fixture.mkv", length = 4096UL, bytesCompleted = completed } },
                    leftUntilDone = 4096UL - completed,
                    percentDone = completed / 4096d,
                    status = seedScenario == SeedScenario.IdlePending ? 0 : completed == 4096 ? 6 : 4,
                    uploadRatio = ratio,
                    secondsSeeding = 3600,
                    seedRatioMode = seedScenario == SeedScenario.Ratio ? 0 : 2,
                    seedRatioLimit = 1.0,
                    seedIdleMode = seedScenario is SeedScenario.IdlePending or SeedScenario.IdleSatisfied ? 1 : 2,
                    seedIdleLimit = 30,
                    etaIdle = seedScenario == SeedScenario.IdleSatisfied ? 0 : 600,
                    isFinished = seedScenario == SeedScenario.IdleSatisfied ||
                        seedScenario == SeedScenario.Ratio && ratio >= 2
                }
            }.Concat(multiFile
                ? new object[]
                {
                    new
                    {
                        id = 2,
                        hashString = "multi",
                        downloadDir = downloads,
                        files = new[]
                        {
                            new { name = "multi/done.mkv", length = 1024UL, bytesCompleted = 1024UL },
                            new { name = "multi/partial.mkv", length = 2048UL, bytesCompleted = 512UL },
                            new { name = "multi/unwanted.mkv", length = 4096UL, bytesCompleted = 0UL }
                        },
                        fileStats = new[] { new { wanted = true }, new { wanted = true }, new { wanted = false } },
                        leftUntilDone = 1536UL,
                        percentDone = 0.25,
                        status = 4,
                        uploadRatio = 3.0,
                        secondsSeeding = 0,
                        seedRatioMode = 1,
                        seedRatioLimit = 1.0,
                        seedIdleMode = 2,
                        seedIdleLimit = 30,
                        etaIdle = -1,
                        isFinished = false
                    }
                }
                : []).ToArray()
        }
    });
});

await app.StartAsync();
try
{
    var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    var settings = new PluginConfiguration
    {
        TransmissionRpcUrl = address + "/transmission/rpc",
        RetentionEnabled = true,
        ReclaimAfterDays = 1,
        RetentionWatchedUserMode = WatchedUserMode.AllUsers,
        ExemptFavourites = true
    };
    var inspector = new UnixFileInspector();
    var client = new TransmissionSeedClient(new PlainHttpClientFactory(), () => settings, inspector,
        NullLogger<TransmissionSeedClient>.Instance);

    Assert(inspector.TryInspect(media, out var mediaFile) && mediaFile.HardlinkCount == 2 && mediaFile.LogicalBytes == 4096,
        "Linux file inspection returns inode, hardlink count and logical bytes");
    var snapshot = await client.GetSnapshotAsync(default);
    Assert(sawSessionToken && snapshot.Available && snapshot.CompleteFileIndex,
        "Transmission snapshot retries the real HTTP 409 session handshake and indexes every file");
    var seeded = snapshot.FilesByPhysicalIdentity[mediaFile.PhysicalIdentity].Single();
    Assert(seeded.FileComplete && seeded.HasFiniteSeedGoal && seeded.SeedGoalSatisfied && seeded.RatioGoal == 2 &&
        seeded.UploadRatio == ratio, "A hardlinked library path inherits its completed Transmission ratio goal");

    // P3.T17: normal downloading must not make the index incomplete. The finished file of an unfinished
    // torrent stays protected even though its ratio already meets the goal.
    Directory.CreateDirectory(Path.Combine(downloads, "multi"));
    Directory.CreateDirectory(Path.Combine(incomplete, "multi"));
    var done = Path.Combine(downloads, "multi", "done.mkv");
    await File.WriteAllBytesAsync(done, new byte[1024]);
    var partial = Path.Combine(incomplete, "multi", "partial.mkv.part");
    await File.WriteAllBytesAsync(partial, new byte[512]);
    multiFile = true;
    var downloading = await client.GetSnapshotAsync(default);
    Assert(inspector.TryInspect(done, out var doneFile) && downloading.CompleteFileIndex && downloading.UnresolvedFiles == 0 &&
        !downloading.FilesByPhysicalIdentity[doneFile.PhysicalIdentity].Single().FileComplete,
        "A .part file in the incomplete dir and an unwanted missing file keep the index complete, and a finished file of an unfinished torrent is not complete");
    File.Delete(partial);
    var lost = await client.GetSnapshotAsync(default);
    Assert(!lost.CompleteFileIndex && lost.UnresolvedFiles == 1,
        "A wanted, partly downloaded file that cannot be found makes the index incomplete with a count");
    multiFile = false;

    ratio = 1.5;
    seeded = (await client.GetSnapshotAsync(default)).FilesByPhysicalIdentity[mediaFile.PhysicalIdentity].Single();
    Assert(!seeded.SeedGoalSatisfied, "A torrent below its effective global ratio remains protected");

    completed = 2048;
    seeded = (await client.GetSnapshotAsync(default)).FilesByPhysicalIdentity[mediaFile.PhysicalIdentity].Single();
    Assert(!seeded.FileComplete, "A partially downloaded torrent file remains protected");

    var link = Path.Combine(library, "escape.mkv");
    File.CreateSymbolicLink(link, source);
    Assert(!inspector.TryInspect(link, out _), "A symbolic-link representation is never accepted as a deletion target");

    settings.TransmissionRpcUrl = string.Empty;
    Assert((await client.GetSnapshotAsync(default)).UnavailableReason == "transmission_unconfigured",
        "Missing Transmission configuration produces a stable deletion-blocking reason");
    settings.TransmissionRpcUrl = address + "/transmission/rpc";
    ratio = 2.5;
    completed = 4096;
    await VerifyPreviewHttpAsync(folder, library, media, settings, (newRatio, newCompleted, newScenario) =>
    {
        ratio = newRatio;
        completed = newCompleted;
        seedScenario = newScenario;
    });
    Console.WriteLine("PASS: real Linux hardlinks and Transmission HTTP seed protection");
}
finally
{
    await app.StopAsync();
    Directory.Delete(folder, true);
}

static async Task VerifyPreviewHttpAsync(
    string folder,
    string libraryPath,
    string mediaPath,
    PluginConfiguration settings,
    Action<double, ulong, SeedScenario> setTorrent)
{
    var transmissionUrl = settings.TransmissionRpcUrl;
    var databasePath = Path.Combine(folder, "preview.db");
    var now = new DateTime(2026, 9, 16, 12, 0, 0, DateTimeKind.Utc);
    var clock = new FixedTimeProvider(now);
    var user = new User("admin", "auth", "reset") { Id = Guid.NewGuid() };
    var libraryFolder = new FixtureLibrary { Id = Guid.NewGuid(), CollectionType = CollectionType.movies };
    var sharedLibraryFolder = new FixtureLibrary { Id = Guid.NewGuid(), CollectionType = CollectionType.movies };
    var tvLibraryFolder = new FixtureLibrary { Id = Guid.NewGuid(), CollectionType = CollectionType.tvshows };
    var root = new FixtureRoot(user.Id, [libraryFolder, sharedLibraryFolder, tvLibraryFolder]);
    var downloadsPath = Path.Combine(folder, "downloads");
    var secondSource = Path.Combine(downloadsPath, "version2.mkv");
    var secondMedia = Path.Combine(libraryPath, "version2.mkv");
    await File.WriteAllBytesAsync(secondSource, new byte[2048]);
    if (NativeTestMethods.Link(secondSource, secondMedia) != 0) throw new IOException("Could not create version hardlink.");
    var episodeSource = Path.Combine(downloadsPath, "episode.mkv");
    var episodeMedia = Path.Combine(libraryPath, "episode.mkv");
    await File.WriteAllBytesAsync(episodeSource, new byte[1024]);
    if (NativeTestMethods.Link(episodeSource, episodeMedia) != 0) throw new IOException("Could not create episode hardlink.");
    var escapeSource = Path.Combine(downloadsPath, "escape-source.mkv");
    await File.WriteAllBytesAsync(escapeSource, new byte[512]);
    var escapeParent = Path.Combine(libraryPath, "escape-parent");
    Directory.CreateSymbolicLink(escapeParent, downloadsPath);
    var escapeMedia = Path.Combine(escapeParent, "escape-source.mkv");
    var movie = new Movie { Id = Guid.NewGuid(), Name = "Retention fixture", Path = mediaPath };
    var secondVersion = new Movie { Id = Guid.NewGuid(), Name = "Retention fixture 2", Path = secondMedia };
    var escapedVersion = new Movie { Id = Guid.NewGuid(), Name = "Escaped fixture", Path = escapeMedia };
    var series = new FixtureSeries { Id = Guid.NewGuid(), Name = "Favorite series" };
    var nativeEpisode = new MediaBrowser.Controller.Entities.TV.Episode
    {
        Id = Guid.NewGuid(), Name = "Favorite episode", Path = episodeMedia, SeriesId = series.Id,
        ParentIndexNumber = 1, IndexNumber = 1
    };
    libraryFolder.Items.AddRange([movie, secondVersion, escapedVersion]);
    tvLibraryFolder.Items.Add(series);
    series.Items.Add(nativeEpisode);
    var items = new Dictionary<Guid, BaseItem>
    {
        [movie.Id] = movie,
        [secondVersion.Id] = secondVersion,
        [escapedVersion.Id] = escapedVersion,
        [series.Id] = series,
        [nativeEpisode.Id] = nativeEpisode,
        [libraryFolder.Id] = libraryFolder,
        [sharedLibraryFolder.Id] = sharedLibraryFolder,
        [tvLibraryFolder.Id] = tvLibraryFolder
    };
    var virtualFolders = new List<VirtualFolderInfo>
    {
        new()
        {
            Name = "Retention fixtures",
            ItemId = libraryFolder.Id.ToString(),
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        },
        new()
        {
            Name = "Shared retention fixtures",
            ItemId = sharedLibraryFolder.Id.ToString(),
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        },
        new()
        {
            Name = "TV retention fixtures",
            ItemId = tvLibraryFolder.Id.ToString(),
            CollectionType = CollectionTypeOptions.tvshows,
            Locations = [libraryPath]
        }
    };
    // Jellyfin 12's item cache (Q16 review P2-2): GetItemById returns the library manager's cached instance, whose loaded
    // user data rows GetUserData reads; RetrieveItem loads the item from the database as a new instance. A scenario puts
    // the state the cached instance still holds in cachedInstanceStates and the stored item in storedCopies.
    var cachedInstanceStates = new Dictionary<BaseItem, UserItemData>(ReferenceEqualityComparer.Instance);
    var storedCopies = new Dictionary<Guid, BaseItem>();
    // Items whose database read fails, with how many more reads fail (review P2-1, P3-1).
    var retrieveFailures = new Dictionary<Guid, int>();
    object? Retrieve(Guid id)
    {
        if (retrieveFailures.TryGetValue(id, out var left) && left > 0)
        {
            retrieveFailures[id] = left - 1;
            throw new InvalidOperationException("injected: the item could not be read");
        }

        return storedCopies.GetValueOrDefault(id) ?? items.GetValueOrDefault(id);
    }

    // Versions of a main item, as Jellyfin 12's library manager lists them (V1): file versions by id, merged versions.
    var localVersionIds = new Dictionary<Guid, Guid[]>();
    var linkedVersions = new Dictionary<Guid, MediaBrowser.Controller.Entities.Video[]>();
    var library = Stub<ILibraryManager>.Create((method, arguments) => method.Name switch
    {
        "GetLocalAlternateVersionIds" when arguments?[0] is BaseItem owner => localVersionIds.GetValueOrDefault(owner.Id) ?? Array.Empty<Guid>(),
        "GetLinkedAlternateVersions" when arguments?[0] is BaseItem owner =>
            linkedVersions.GetValueOrDefault(owner.Id) ?? Array.Empty<MediaBrowser.Controller.Entities.Video>(),
        "GetUserRootFolder" => root,
        "GetVirtualFolders" => virtualFolders,
        "GetItemList" when arguments?[0] is InternalItemsQuery { Path: { } queried } =>
            items.Values.Where(item => item.Path == queried).ToList(),
        // The library's files, as retention reads them to find an item that reaches a file through a link (Astra review, finding 4).
        "GetItemList" when arguments?[0] is InternalItemsQuery { IsFolder: false } => items.Values.Where(item => !item.IsFolder).ToList(),
        // A series' presentation key reads its library's options (Series.CreatePresentationUniqueKey).
        "GetLibraryOptions" => new MediaBrowser.Model.Configuration.LibraryOptions { EnableAutomaticSeriesGrouping = false },
        // A series' episode ids by its presentation key (LibraryAccess.GetEpisodeIds, P5.FU9).
        "GetItemIds" when arguments?[0] is InternalItemsQuery { SeriesPresentationUniqueKey: { } seriesKey } => items.Values
            .OfType<MediaBrowser.Controller.Entities.TV.Episode>()
            .Where(episode => items.GetValueOrDefault(episode.SeriesId)?.GetPresentationUniqueKey() == seriesKey)
            .Select(episode => episode.Id).ToList(),
        "GetCollectionFolders" when arguments?[0] is BaseItem shown => new[] { libraryFolder, sharedLibraryFolder, tvLibraryFolder }
            .Where(folder => folder.Items.Any(item => item.Id == shown.Id)).Cast<Folder>().ToList(),
        "GetItemById" when arguments?[0] is Guid id => items.GetValueOrDefault(id),
        "RetrieveItem" when arguments?[0] is Guid id => Retrieve(id),
        "DeleteItem" when arguments?[0] is BaseItem item => items.Remove(item.Id),
        _ => null
    });
    // A series' presentation key reads its library's options through the item's own library manager, as in Jellyfin.
    BaseItem.LibraryManager = library;
    var users = Stub<IUserManager>.Create((method, arguments) => method.Name switch
    {
        "GetUsers" => new[] { user },
        "GetUserById" when arguments?[0] is Guid id && id == user.Id => user,
        _ => null
    });
    var localization = Stub<ILocalizationManager>.Create((_, _) => null);
    // Real Jellyfin never returns null user data; items default to the fixtures' played state, and
    // liveStates overrides individual items for the P3.T8 live-revalidation scenarios.
    var liveStates = new Dictionary<Guid, UserItemData>();
    // Called with each item whose live user data is read (RET3-R6 uses it to hold the database just before an unlink).
    Action<Guid>? userDataRead = null;
    var userData = Stub<IUserDataManager>.Create((method, arguments) =>
        method.Name != "GetUserData" || arguments?[1] is not BaseItem item ? null
        : cachedInstanceStates.TryGetValue(item, out var cachedState) ? cachedState
        : Observe(userDataRead, item.Id) && liveStates.TryGetValue(item.Id, out var live) ? live
        : item.Id == series.Id ? new UserItemData { Key = "favorite-series", IsFavorite = true }
        : new UserItemData { Key = item.Id.ToString("N"), Played = true,
            // A watch an hour ago, so the last check before an unlink sees a completion after every fixture's floor
            // (decision 12 and RET3-R4 count only a watch dated at or after it).
            LastPlayedDate = clock.GetUtcNow().UtcDateTime.AddHours(-1) });
    // The folders the plugin asks Jellyfin to look at (P1.FU25: where a reclaim left a placeholder).
    var monitorReports = new System.Collections.Concurrent.ConcurrentQueue<string>();
    var libraryMonitor = Stub<ILibraryMonitor>.Create((method, arguments) =>
    {
        if (method.Name == "ReportFileSystemChanged") monitorReports.Enqueue((string)arguments![0]!);
        return null;
    });
    var sessionRows = new List<SessionInfo>();
    var sessionManager = Stub<ISessionManager>.Create((method, _) => method.Name == "get_Sessions"
        ? sessionRows.ToArray()
        : null);

    // POST /Retention/Run queues the native task (P3.T9); this stands in for Jellyfin's task manager
    // and runs the real batch on its own uncancellable task.
    IServiceProvider? hostServices = null;
    var taskManager = Stub<ITaskManager>.Create((method, arguments) =>
    {
        if (method.Name == "QueueScheduledTask")
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    // The real scheduled-task entry point, as Jellyfin's task manager invokes it (P3.T18).
                    await new RetentionReclamationTask(hostServices!.GetRequiredService<IServiceScopeFactory>())
                        .ExecuteAsync(new Progress<double>(), CancellationToken.None);
                }
                catch (RetentionRunAlreadyActiveException)
                {
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine("Queued retention run failed: " + error);
                }
            });
        }

        return null;
    });

    var apiBuilder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
    {
        ContentRootPath = folder,
        ApplicationName = typeof(RetentionController).Assembly.FullName
    });
    apiBuilder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
    apiBuilder.Logging.ClearProviders();
    apiBuilder.Services.AddControllers().AddApplicationPart(typeof(RetentionController).Assembly);
    apiBuilder.Services.AddAuthentication("Preview")
        .AddScheme<AuthenticationSchemeOptions, PreviewAuthentication>("Preview", null);
    apiBuilder.Services.AddAuthorization(options =>
        options.AddPolicy(Policies.RequiresElevation, policy => policy.RequireRole("admin")));
    apiBuilder.Services.AddTransient(_ => new ModDbContext(databasePath));
    apiBuilder.Services.AddSingleton<DatabaseInitializer>();
    apiBuilder.Services.AddSingleton(users);
    apiBuilder.Services.AddSingleton(library);
    apiBuilder.Services.AddSingleton(userData);
    apiBuilder.Services.AddSingleton(sessionManager);
    apiBuilder.Services.AddSingleton(libraryMonitor);
    apiBuilder.Services.AddSingleton(taskManager);
    apiBuilder.Services.AddSingleton(localization);
    // EntriesController needs the sort-name service since the P1.P7 carry-forward of fba11e3.
    var serverConfiguration = Stub<MediaBrowser.Controller.Configuration.IServerConfigurationManager>.Create((method, _) =>
        method.Name == "get_Configuration"
            ? new MediaBrowser.Model.Configuration.ServerConfiguration
            {
                SortRemoveWords = ["the", "a"], SortRemoveCharacters = [], SortReplaceCharacters = []
            }
            : null);
    apiBuilder.Services.AddTransient(_ => new CatalogSortName(serverConfiguration));
    apiBuilder.Services.AddSingleton<TimeProvider>(clock);
    apiBuilder.Services.AddSingleton<MediaStorageIdentity>();
    apiBuilder.Services.AddSingleton<UnixFileInspector>();
    apiBuilder.Services.AddSingleton<ReconciliationLibraryLock>();
    // The retention runner re-baselines storage identity through reconciliation before its preview (P2.R6).
    apiBuilder.Services.AddTransient<ReconciliationService>();
    apiBuilder.Services.AddTransient<JellyfinNativeTitleSource>();
    apiBuilder.Services.AddSingleton<RetentionExecutionGate>();
    apiBuilder.Services.AddSingleton<RetentionRunGate>();
    apiBuilder.Services.AddSingleton<IHttpClientFactory, PlainHttpClientFactory>();
    apiBuilder.Services.AddTransient<LibraryAccess>();
    apiBuilder.Services.AddTransient<RetentionPolicyService>();
    apiBuilder.Services.AddSingleton(new RetentionConfigurationSource(() => settings));
    apiBuilder.Services.AddTransient<RetentionEvaluator>();
    apiBuilder.Services.AddTransient(provider => new TransmissionSeedClient(
        provider.GetRequiredService<IHttpClientFactory>(), () => settings,
        provider.GetRequiredService<UnixFileInspector>(), NullLogger<TransmissionSeedClient>.Instance));
    apiBuilder.Services.AddTransient<RetentionPreviewService>();
    apiBuilder.Services.AddTransient<RetentionCompletionService>();
    apiBuilder.Services.AddTransient<RetentionLiveCheck>();
    apiBuilder.Services.AddTransient<RetentionExecutor>();
    apiBuilder.Services.AddTransient<RetentionRunner>();
    apiBuilder.Services.AddTransient(provider => new TmdbClient(
        provider.GetRequiredService<IHttpClientFactory>(), () => settings,
        NullLogger<TmdbClient>.Instance,
        endpoint: new TmdbEndpoint(new Uri(new Uri(transmissionUrl).GetLeftPart(UriPartial.Authority) + "/"))));
    await using var api = apiBuilder.Build();
    hostServices = api.Services;
    api.UseAuthentication();
    api.UseAuthorization();
    api.MapControllers();
    await api.Services.GetRequiredService<DatabaseInitializer>().StartAsync(default);

    var storage = api.Services.GetRequiredService<MediaStorageIdentity>();
    var entry = new Entry
    {
        Id = Guid.NewGuid(), MediaType = "movie", TmdbId = 900001, Title = "Retention fixture",
        State = FileState.OnDisk, TargetLibraryId = libraryFolder.Id, JellyfinItemId = movie.Id
    };
    var seriesEntry = new Entry
    {
        Id = Guid.NewGuid(), MediaType = "series", TmdbId = 900002, Title = "Favorite series",
        State = FileState.OnDisk, TargetLibraryId = tvLibraryFolder.Id, JellyfinItemId = series.Id
    };
    var episode = new JellyfinMod.Data.Episode
    {
        Id = Guid.NewGuid(), EntryId = seriesEntry.Id, TmdbId = 900003, SeasonNumber = 1, EpisodeNumber = 1,
        Title = "Favorite episode", State = FileState.OnDisk, JellyfinItemId = nativeEpisode.Id
    };
    await using (var database = new ModDbContext(databasePath))
    {
        database.Entries.AddRange(entry, seriesEntry);
        database.Episodes.Add(episode);
        database.EntryBindings.AddRange(
            new EntryBinding
            {
                EntryId = entry.Id, JellyfinItemId = movie.Id, TargetLibraryId = libraryFolder.Id,
                VersionGroupId = movie.Id, MediaPath = mediaPath, StorageIdentity = storage.Capture(mediaPath),
                FileFingerprint = StoredFingerprint(mediaPath)
            },
            new EntryBinding
            {
                EntryId = entry.Id, JellyfinItemId = secondVersion.Id, TargetLibraryId = libraryFolder.Id,
                VersionGroupId = movie.Id, MediaPath = secondMedia, StorageIdentity = storage.Capture(secondMedia),
                FileFingerprint = StoredFingerprint(secondMedia)
            },
            new EntryBinding
            {
                EntryId = entry.Id, JellyfinItemId = escapedVersion.Id, TargetLibraryId = libraryFolder.Id,
                VersionGroupId = movie.Id, MediaPath = escapeMedia, StorageIdentity = storage.Capture(escapeMedia),
                FileFingerprint = StoredFingerprint(escapeMedia)
            });
        database.EpisodeBindings.Add(new EpisodeBinding
        {
            EpisodeId = episode.Id, JellyfinItemId = nativeEpisode.Id, SeriesItemId = series.Id,
            TargetLibraryId = tvLibraryFolder.Id, MediaPath = episodeMedia, StorageIdentity = storage.Capture(episodeMedia),
            FileFingerprint = StoredFingerprint(episodeMedia)
        });
        database.RetentionPolicySnapshots.Add(new RetentionPolicySnapshot
        {
            Id = RetentionPolicyService.PolicyId,
            Version = 1,
            Enabled = true,
            WatchedUserMode = WatchedUserMode.AllUsers,
            ReclaimAfterDays = 1,
            ExemptFavourites = true,
            EnabledAt = now.AddDays(-3),
            FirstEnabledAt = now.AddDays(-3),
            UpdatedAt = now.AddDays(-3)
        });
        database.CompletionObservations.Add(new CompletionObservation
        {
            EntryId = entry.Id,
            TargetId = entry.Id,
            UserId = user.Id,
            JellyfinItemId = movie.Id,
            EvidenceAvailable = true,
            Played = true,
            CompletedAt = now.AddDays(-3),
            LastPlayedAt = now.AddDays(-3),
            ObservedAt = now.AddDays(-3)
        });
        database.CompletionObservations.Add(new CompletionObservation
        {
            EntryId = seriesEntry.Id,
            EpisodeId = episode.Id,
            TargetId = episode.Id,
            UserId = user.Id,
            JellyfinItemId = nativeEpisode.Id,
            EvidenceAvailable = true,
            Played = true,
            CompletedAt = now.AddDays(-3),
            LastPlayedAt = now.AddDays(-3),
            ObservedAt = now.AddDays(-3)
        });
        // Both targets were already tracked when retention was enabled three days ago (P3.T7 grace
        // floors at a target's first evaluation), and the watch then was scheduled and announced while retention was on:
        // the window ran out two days ago. (A window never announced before would start at the next switch-on instead,
        // decision 13.)
        RetentionEvaluation Announced(Guid entryId, Guid? episodeId) => new()
        {
            EntryId = entryId, EpisodeId = episodeId, TargetId = episodeId ?? entryId, State = "scheduled",
            Reason = "completion_policy_satisfied", PolicyVersion = 1, EvaluatedAt = now.AddDays(-3), BaselineAt = now.AddDays(-3),
            CompletionBasisAt = now.AddDays(-3), EligibleAt = now.AddDays(-3), Deadline = now.AddDays(-2),
            AnnouncedDeadline = now.AddDays(-2)
        };
        database.RetentionEvaluations.AddRange(Announced(entry.Id, null), Announced(seriesEntry.Id, episode.Id));
        await database.SaveChangesAsync();
    }

    await api.StartAsync();
    try
    {
        var apiAddress = api.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var http = new HttpClient { BaseAddress = new Uri(apiAddress), Timeout = TimeSpan.FromSeconds(60) };
        Assert((await http.GetAsync("/JellyfinMod/Retention/Preview")).StatusCode == HttpStatusCode.Unauthorized,
            "Anonymous retention preview is rejected by real authentication middleware");
        http.DefaultRequestHeaders.Add("X-Preview-User", user.Id.ToString());
        Assert((await http.GetAsync("/JellyfinMod/Retention/Preview")).StatusCode == HttpStatusCode.Forbidden,
            "Ordinary users cannot read physical retention paths or activity diagnostics");
        Assert((await http.PostAsync($"/JellyfinMod/Entries/{seriesEntry.Id}/Keep", null)).StatusCode ==
            HttpStatusCode.Forbidden, "Ordinary users cannot write Keep through the real authorization policy");
        Assert((await http.PostAsync($"/JellyfinMod/Entries/{seriesEntry.Id}/Episodes/{episode.Id}/Keep", null)).StatusCode ==
            HttpStatusCode.Forbidden, "Ordinary users cannot keep an episode through the real authorization policy (P10.E2)");
        http.DefaultRequestHeaders.Add("X-Preview-Role", "admin");
        using var response = await http.GetAsync("/JellyfinMod/Retention/Preview");
        var body = await response.Content.ReadAsStringAsync();
        Assert(response.IsSuccessStatusCode, "Admin preview succeeds through HTTP: " + body);
        using var json = JsonDocument.Parse(body);
        var preview = json.RootElement;
        var row = FindRow(preview, movie.Id);
        var secondRow = FindRow(preview, secondVersion.Id);
        var escapedRow = FindRow(preview, escapedVersion.Id);
        var episodeRow = FindRow(preview, nativeEpisode.Id);
        Assert(preview.GetProperty("due").GetInt32() == 2 && row.GetProperty("state").GetString() == "due" &&
            row.GetProperty("reason").GetString() == "eligible" && row.GetProperty("torrentManaged").GetBoolean() &&
            row.GetProperty("hardlinkCount").GetUInt32() == 2 && row.GetProperty("path").GetString() == mediaPath,
            "Admin HTTP preview exposes a deterministic due representation with seed and hardlink evidence: " + body);
        Assert(secondRow.GetProperty("state").GetString() == "due" &&
            !secondRow.GetProperty("torrentManaged").GetBoolean(),
            "Each movie version is evaluated separately and a complete RPC index verifies a non-torrent copy");
        Assert(escapedRow.GetProperty("reason").GetString() == "symlink_escape",
            "A parent symlink that resolves outside its library root is blocked");

        // A read-only mount is the case the executor already refused; the preview must say so too, or an
        // administrator reads "due" for media that can never be deleted (P3.T18).
        var readOnlyDirectory = Path.Combine(libraryPath, "readonly");
        Directory.CreateDirectory(readOnlyDirectory);
        var readOnlyMedia = Path.Combine(readOnlyDirectory, "version2.mkv");
        File.Move(secondMedia, readOnlyMedia);
        secondVersion.Path = readOnlyMedia;
        await using (var repoint = new ModDbContext(databasePath))
        {
            var binding = await repoint.EntryBindings.SingleAsync(candidate =>
                candidate.JellyfinItemId == secondVersion.Id);
            binding.MediaPath = readOnlyMedia;
            await repoint.SaveChangesAsync();
        }

        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(readOnlyDirectory,
                UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        // root ignores directory permissions, so only an unprivileged run can observe this. Jellyfin runs as an
        // ordinary user, and the Pi suites run unprivileged for the same reason.
        var writableAnyway = true;
        try
        {
            var probe = Path.Combine(readOnlyDirectory, "probe.tmp");
            File.WriteAllText(probe, "probe");
            File.Delete(probe);
        }
        catch (UnauthorizedAccessException)
        {
            writableAnyway = false;
        }

        try
        {
            if (writableAnyway)
            {
                Console.WriteLine(
                    "SKIP: read-only preview reason needs an unprivileged run (this process can write anyway)");
            }
            else
            {
                using var readOnlyPreview = await http.GetFromJsonAsync<JsonDocument>("/JellyfinMod/Retention/Preview");
                var readOnlyRow = FindRow(readOnlyPreview!.RootElement, secondVersion.Id);
                Assert(readOnlyRow.GetProperty("state").GetString() == "blocked" &&
                    readOnlyRow.GetProperty("reason").GetString() == "media_not_writable",
                    "Media in a directory this process cannot write is reported as blocked, not due: " +
                    readOnlyRow.GetRawText());
                Assert(File.Exists(readOnlyMedia), "The read-only representation is still on disk after the preview");
            }
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(readOnlyDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                    UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
            File.Move(readOnlyMedia, secondMedia);
            secondVersion.Path = secondMedia;
            await using var restore = new ModDbContext(databasePath);
            var binding = await restore.EntryBindings.SingleAsync(candidate =>
                candidate.JellyfinItemId == secondVersion.Id);
            binding.MediaPath = secondMedia;
            await restore.SaveChangesAsync();
            Directory.Delete(readOnlyDirectory, true);
        }
        Assert(episodeRow.GetProperty("reason").GetString() == "favorite_series",
            "A favorite series protects its otherwise eligible episode representation");

        // P10.E2: an administrator keeps one episode; repeating it is idempotent and writes one history event that
        // names the episode (P10.E3).
        using (var anonymous = new HttpClient { BaseAddress = http.BaseAddress })
            Assert((await anonymous.PostAsync($"/JellyfinMod/Entries/{seriesEntry.Id}/Episodes/{episode.Id}/Keep", null))
                .StatusCode == HttpStatusCode.Unauthorized, "Anonymous episode Keep is rejected");
        using var episodeKept = await http.PostAsync($"/JellyfinMod/Entries/{seriesEntry.Id}/Episodes/{episode.Id}/Keep", null);
        var episodeKeptBody = await episodeKept.Content.ReadAsStringAsync();
        Assert(episodeKept.IsSuccessStatusCode && episodeKeptBody.Contains("\"retentionPolicy\":\"never\"") &&
            episodeKeptBody.Contains("\"reason\":\"kept\""),
            "An administrator can keep one episode: " + episodeKept.StatusCode + " " + episodeKeptBody);
        Assert((await http.PostAsync($"/JellyfinMod/Entries/{seriesEntry.Id}/Episodes/{episode.Id}/Keep", null)).IsSuccessStatusCode,
            "Keeping an already-kept episode is idempotent");
        using (var episodeDetail = await http.GetFromJsonAsync<JsonDocument>($"/JellyfinMod/Entries/{seriesEntry.Id}"))
        {
            var keptEpisode = episodeDetail!.RootElement.GetProperty("episodes")[0];
            var keptEvents = episodeDetail.RootElement.GetProperty("history").EnumerateArray()
                .Where(item => item.GetProperty("eventType").GetString() == "episode_kept").ToArray();
            Assert(keptEpisode.GetProperty("retentionPolicy").GetString() == "never" &&
                keptEpisode.GetProperty("retention").GetProperty("reason").GetString() == "kept" &&
                episodeDetail.RootElement.GetProperty("entry").GetProperty("retentionPolicy").GetString() == "inherit" &&
                keptEvents.Length == 1 && keptEvents[0].GetProperty("episodeId").GetGuid() == episode.Id,
                "Episode Keep protects only that episode, is recorded once and names the episode: " +
                episodeDetail.RootElement.GetRawText());
        }
        using (var keptPreview = await http.GetFromJsonAsync<JsonDocument>("/JellyfinMod/Retention/Preview"))
            Assert(FindRow(keptPreview!.RootElement, nativeEpisode.Id).GetProperty("state").GetString() == "blocked",
                "A kept episode's representation is never due");

        // RET2-R8: un-Keep, the episode window editor and per-file Keep through the real authorization policy: anonymous
        // 401, ordinary user 403, administrator 200.
        Guid episodeBindingId;
        await using (var bindingDatabase = new ModDbContext(databasePath))
            episodeBindingId = await bindingDatabase.EpisodeBindings.Where(binding => binding.EpisodeId == episode.Id)
                .Select(binding => binding.Id).SingleAsync();
        var episodeBase = $"/JellyfinMod/Entries/{seriesEntry.Id}/Episodes/{episode.Id}";
        var versionBase = $"/JellyfinMod/Entries/{seriesEntry.Id}/Versions/{episodeBindingId}/Keep";
        HttpRequestMessage[] Writes() =>
        [
            new(HttpMethod.Delete, episodeBase + "/Keep"),
            new(HttpMethod.Put, episodeBase + "/Retention") { Content = JsonContent.Create(new { policy = "days", reclaimAfterDays = 3 }) },
            new(HttpMethod.Post, versionBase),
            new(HttpMethod.Delete, versionBase)
        ];
        using (var anonymous = new HttpClient { BaseAddress = http.BaseAddress })
            foreach (var request in Writes())
                Assert((await anonymous.SendAsync(request)).StatusCode == HttpStatusCode.Unauthorized,
                    $"Anonymous {request.Method} {request.RequestUri} is rejected");
        using (var ordinaryHttp = new HttpClient { BaseAddress = http.BaseAddress })
        {
            ordinaryHttp.DefaultRequestHeaders.Add("X-Preview-User", user.Id.ToString());
            foreach (var request in Writes())
                Assert((await ordinaryHttp.SendAsync(request)).StatusCode == HttpStatusCode.Forbidden,
                    $"An ordinary user cannot {request.Method} {request.RequestUri}");
            // RET2-R10: an ordinary user's warning, where there is one, never names files.
            using var ordinaryResponse = await ordinaryHttp.GetAsync($"/JellyfinMod/Entries/{entry.Id}");
            using var ordinaryDetail = JsonDocument.Parse(ordinaryResponse.IsSuccessStatusCode
                ? await ordinaryResponse.Content.ReadAsStringAsync() : "{}");
            if (ordinaryDetail.RootElement.TryGetProperty("retentionWarning", out var ordinaryWarning) &&
                ordinaryWarning.ValueKind == JsonValueKind.Object)
                Assert(ordinaryWarning.GetProperty("files").GetArrayLength() == 0,
                    "An ordinary user's retention warning shows the date and cause but no file names: " + ordinaryWarning.GetRawText());
        }

        using (var unkept = await http.DeleteAsync(episodeBase + "/Keep"))
        {
            var unkeptBody = await unkept.Content.ReadAsStringAsync();
            Assert(unkept.IsSuccessStatusCode && unkeptBody.Contains("\"retentionPolicy\":\"inherit\""),
                "An administrator can stop keeping an episode: " + unkept.StatusCode + " " + unkeptBody);
        }
        using (var windowed = await http.PutAsJsonAsync(episodeBase + "/Retention", new { policy = "days", reclaimAfterDays = 3 }))
        {
            var windowedBody = await windowed.Content.ReadAsStringAsync();
            Assert(windowed.IsSuccessStatusCode && windowedBody.Contains("\"retentionPolicy\":\"days\"") &&
                windowedBody.Contains("\"reclaimAfterDays\":3"),
                "An administrator can give an episode its own window: " + windowed.StatusCode + " " + windowedBody);
        }
        Assert((await http.PutAsJsonAsync(episodeBase + "/Retention", new { policy = "days", reclaimAfterDays = 0 })).StatusCode ==
            HttpStatusCode.BadRequest, "A window outside 1 to 3650 days is refused");
        Assert((await http.PostAsync(versionBase, null)).IsSuccessStatusCode, "An administrator can keep one file");
        Assert((await http.PostAsync(versionBase, null)).IsSuccessStatusCode, "Keeping a kept file again is idempotent");
        await using (var graceDatabase = new ModDbContext(databasePath))
        {
            var before = await graceDatabase.RetentionEvaluations.SingleAsync(evaluation => evaluation.TargetId == episode.Id);
            before.GraceNotBefore = null;
            await graceDatabase.SaveChangesAsync();
        }
        Assert((await http.DeleteAsync(versionBase)).IsSuccessStatusCode, "An administrator can stop keeping one file");
        await using (var graceDatabase = new ModDbContext(databasePath))
        {
            Assert(await graceDatabase.History.CountAsync(history => history.EntryId == seriesEntry.Id && history.EventType == "version_kept") == 1 &&
                await graceDatabase.History.CountAsync(history => history.EntryId == seriesEntry.Id && history.EventType == "version_unkept") == 1 &&
                !await graceDatabase.VersionKeeps.AnyAsync(),
                "A file's Keep is recorded once and removed on un-Keep");
            // RET2-R2: stopping a file's Keep restarts its target's grace from now, as un-keeping an episode does.
            Assert((await graceDatabase.RetentionEvaluations.SingleAsync(evaluation => evaluation.TargetId == episode.Id))
                .GraceNotBefore == clock.GetUtcNow().UtcDateTime, "Stopping a file's Keep restarts the episode's grace");
        }

        // RET2-R3: an upgrade never replaces a file bound to its episode by number only. The executor refuses before any
        // preview or prepare, with a stable reason, and the file stays.
        await using (var identityDatabase = new ModDbContext(databasePath))
        {
            (await identityDatabase.EpisodeBindings.SingleAsync(binding => binding.Id == episodeBindingId)).IdentityUnverified = true;
            await identityDatabase.SaveChangesAsync();
        }
        var episodeBytes = await File.ReadAllBytesAsync(episodeMedia);
        var refused = await api.Services.GetRequiredService<RetentionExecutor>().ReplaceAsync(episodeBindingId, Guid.NewGuid(), default);
        Assert(refused.Reason == "identity_unverified" && refused.OperationId is null && File.Exists(episodeMedia) &&
            (await File.ReadAllBytesAsync(episodeMedia)).SequenceEqual(episodeBytes),
            $"A replacement of a file whose episode identity is unverified is refused and the file is untouched ({refused.Reason})");
        await using (var identityDatabase = new ModDbContext(databasePath))
        {
            Assert(!await identityDatabase.RetentionOperations.AnyAsync(operation => operation.BindingId == episodeBindingId),
                "No retention operation is prepared for an unverified replacement");
            (await identityDatabase.EpisodeBindings.SingleAsync(binding => binding.Id == episodeBindingId)).IdentityUnverified = false;
            await identityDatabase.SaveChangesAsync();
        }
        Assert((await http.PostAsync(episodeBase + "/Keep", null)).IsSuccessStatusCode, "Keep the episode again");
        var verified = await api.Services.GetRequiredService<RetentionExecutor>().ReplaceAsync(episodeBindingId, Guid.NewGuid(), default);
        Assert(verified.Reason == "kept" && File.Exists(episodeMedia),
            $"A verified file passes the identity check and meets the next protection, its episode Keep ({verified.Reason})");

        // RET2-R9: a per-file Keep follows its file within one filesystem and is lost when the file moves to another. The
        // Linux runner mounts a second filesystem at JFMOD_XFS (a tmpfs); the binding and native path follow each move as
        // reconciliation records them.
        var otherFilesystem = Environment.GetEnvironmentVariable("JFMOD_XFS");
        if (string.IsNullOrEmpty(otherFilesystem) || !Directory.Exists(otherFilesystem))
        {
            Console.WriteLine("SKIP: per-file Keep across filesystems needs JFMOD_XFS, a directory on a second filesystem");
        }
        else
        {
            async Task MoveEpisodeAsync(string target)
            {
                File.Move(nativeEpisode.Path!, target);
                nativeEpisode.Path = target;
                await using var moveDatabase = new ModDbContext(databasePath);
                var binding = await moveDatabase.EpisodeBindings.SingleAsync(candidate => candidate.Id == episodeBindingId);
                binding.MediaPath = target;
                await moveDatabase.SaveChangesAsync();
            }

            async Task<bool?> EpisodeFileKeptAsync()
            {
                using var keptDetail = await http.GetFromJsonAsync<JsonDocument>($"/JellyfinMod/Entries/{seriesEntry.Id}");
                var versions = keptDetail!.RootElement.GetProperty("episodes")[0].GetProperty("versions");
                return versions.GetArrayLength() == 1 && versions[0].TryGetProperty("kept", out var value) ? value.GetBoolean() : null;
            }

            Assert((await http.PostAsync(versionBase, null)).IsSuccessStatusCode, "Keep the episode's file by itself");
            Assert(await EpisodeFileKeptAsync() == true, "The kept file reads as kept");
            var renamed = Path.Combine(Path.GetDirectoryName(episodeMedia)!, "episode renamed.mkv");
            await MoveEpisodeAsync(renamed);
            Assert(await EpisodeFileKeptAsync() == true, "Renamed within one filesystem, the file is still kept (same device and inode)");
            await MoveEpisodeAsync(Path.Combine(otherFilesystem, "episode.mkv"));
            Assert(await EpisodeFileKeptAsync() == false, "Moved to another filesystem, the file is no longer kept (RET2-R9)");
            await MoveEpisodeAsync(episodeMedia);
            Assert(await EpisodeFileKeptAsync() == true, "A file back at the kept path is kept by its path");
            Assert((await http.DeleteAsync(versionBase)).IsSuccessStatusCode, "Stop keeping the file again");
        }

        using var kept = await http.PostAsync($"/JellyfinMod/Entries/{seriesEntry.Id}/Keep", null);
        var keptBody = await kept.Content.ReadAsStringAsync();
        Assert(kept.IsSuccessStatusCode, "An administrator can keep a series: " +
            kept.StatusCode + " " + keptBody);
        using var keptAgain = await http.PostAsync($"/JellyfinMod/Entries/{seriesEntry.Id}/Keep", null);
        Assert(keptAgain.IsSuccessStatusCode, "Keeping an already-kept series is idempotent");
        using var keptDetail = await http.GetFromJsonAsync<JsonDocument>($"/JellyfinMod/Entries/{seriesEntry.Id}");
        Assert(keptDetail!.RootElement.GetProperty("retention").GetProperty("reason").GetString() == "kept" &&
            keptDetail.RootElement.GetProperty("episodes")[0].GetProperty("retention")
                .GetProperty("reason").GetString() == "kept",
            "Series detail reports that Keep protects the series and every child episode");
        await using (var keptDatabase = new ModDbContext(databasePath))
        {
            Assert(await keptDatabase.History.CountAsync(history => history.EntryId == seriesEntry.Id &&
                history.EventType == "retention_kept") == 1,
                "Repeated Keep writes exactly one durable history event");
        }

        sessionRows.Add(new SessionInfo(sessionManager, NullLogger.Instance)
        {
            FullNowPlayingItem = movie
        });
        using var active = await http.GetFromJsonAsync<JsonDocument>("/JellyfinMod/Retention/Preview");
        Assert(FindRow(active!.RootElement, movie.Id).GetProperty("reason").GetString() == "active_session",
            "An active native playback blocks the same physical representation");
        sessionRows.Clear();

        setTorrent(1.5, 4096, SeedScenario.Ratio);
        using var belowRatio = await http.GetFromJsonAsync<JsonDocument>("/JellyfinMod/Retention/Preview");
        Assert(FindRow(belowRatio!.RootElement, movie.Id).GetProperty("reason").GetString() == "seed_goal_unmet",
            "A due hardlink remains blocked while Transmission is below its effective ratio goal");

        setTorrent(2.5, 2048, SeedScenario.Ratio);
        using var incomplete = await http.GetFromJsonAsync<JsonDocument>("/JellyfinMod/Retention/Preview");
        Assert(FindRow(incomplete!.RootElement, movie.Id).GetProperty("reason").GetString() == "seeding_incomplete",
            "A due hardlink remains blocked while its torrent file is incomplete");

        setTorrent(2.5, 4096, SeedScenario.IdlePending);
        using var idlePending = await http.GetFromJsonAsync<JsonDocument>("/JellyfinMod/Retention/Preview");
        Assert(FindRow(idlePending!.RootElement, movie.Id).GetProperty("reason").GetString() == "seed_goal_unmet",
            "A paused torrent below its finite idle goal remains protected");

        setTorrent(2.5, 4096, SeedScenario.IdleSatisfied);
        using var idleSatisfied = await http.GetFromJsonAsync<JsonDocument>("/JellyfinMod/Retention/Preview");
        Assert(FindRow(idleSatisfied!.RootElement, movie.Id).GetProperty("state").GetString() == "due",
            "A completed torrent whose finite idle goal is satisfied can become due");

        setTorrent(2.5, 4096, SeedScenario.Unbounded);
        using var unbounded = await http.GetFromJsonAsync<JsonDocument>("/JellyfinMod/Retention/Preview");
        Assert(FindRow(unbounded!.RootElement, movie.Id).GetProperty("reason").GetString() == "seed_goal_unbounded",
            "A torrent with no finite ratio or idle goal remains protected");

        setTorrent(2.5, 4096, SeedScenario.Ratio);
        settings.TransmissionRpcUrl = string.Empty;
        using var unknownSeed = await http.GetFromJsonAsync<JsonDocument>("/JellyfinMod/Retention/Preview");
        Assert(FindRow(unknownSeed!.RootElement, movie.Id).GetProperty("reason").GetString() ==
            "transmission_unconfigured", "Missing client configuration never proves that a due file is non-torrent");

        settings.TransmissionRpcUrl = transmissionUrl.Replace("/transmission/rpc", "/unreachable", StringComparison.Ordinal);
        using var unreachableSeed = await http.GetFromJsonAsync<JsonDocument>("/JellyfinMod/Retention/Preview");
        Assert(FindRow(unreachableSeed!.RootElement, movie.Id).GetProperty("reason").GetString() ==
            "transmission_unreachable", "An unreachable configured client blocks due media");

        settings.TransmissionRpcUrl = transmissionUrl;
        await using (var database = new ModDbContext(databasePath))
        {
            var binding = await database.EntryBindings.SingleAsync(candidate =>
                candidate.JellyfinItemId == secondVersion.Id);
            binding.StorageIdentity = "changed-storage";
            await database.SaveChangesAsync();
        }
        using var changedStorage = await http.GetFromJsonAsync<JsonDocument>("/JellyfinMod/Retention/Preview");
        Assert(FindRow(changedStorage!.RootElement, secondVersion.Id).GetProperty("reason").GetString() ==
            "storage_unavailable", "A representation whose persisted storage identity changed is blocked");

        var sharedMovie = new Movie { Id = Guid.NewGuid(), Name = "Shared physical fixture", Path = mediaPath };
        items[sharedMovie.Id] = sharedMovie;
        sharedLibraryFolder.Items.Add(sharedMovie);
        var sharedEntry = new Entry
        {
            Id = Guid.NewGuid(), MediaType = "movie", TmdbId = 900004, Title = "Shared physical fixture",
            State = FileState.OnDisk, TargetLibraryId = sharedLibraryFolder.Id, JellyfinItemId = sharedMovie.Id
        };
        await using (var database = new ModDbContext(databasePath))
        {
            database.Entries.Add(sharedEntry);
            database.EntryBindings.Add(new EntryBinding
            {
                EntryId = sharedEntry.Id, JellyfinItemId = sharedMovie.Id,
                TargetLibraryId = sharedLibraryFolder.Id, VersionGroupId = sharedMovie.Id,
                MediaPath = mediaPath, StorageIdentity = storage.Capture(mediaPath), FileFingerprint = StoredFingerprint(mediaPath)
            });
            database.CompletionObservations.Add(new CompletionObservation
            {
                EntryId = sharedEntry.Id,
                TargetId = sharedEntry.Id,
                UserId = user.Id,
                JellyfinItemId = sharedMovie.Id,
                EvidenceAvailable = true,
                Played = false,
                ObservedAt = now
            });
            await database.SaveChangesAsync();
        }
        using var sharedPath = await http.GetFromJsonAsync<JsonDocument>("/JellyfinMod/Retention/Preview");
        Assert(FindRow(sharedPath!.RootElement, sharedMovie.Id).GetProperty("reason").GetString() ==
            "waiting_for_completion", "An ineligible cross-library reference to a shared file stays waiting");
        Assert(FindRow(sharedPath.RootElement, movie.Id).GetProperty("reason").GetString() ==
            "shared_path_not_all_eligible", "A due representation is blocked while another library reference is ineligible");
        Assert(sharedPath.RootElement.GetProperty("inspected").GetInt32() ==
            sharedPath.RootElement.GetProperty("due").GetInt32() +
            sharedPath.RootElement.GetProperty("blocked").GetInt32() +
            sharedPath.RootElement.GetProperty("scheduled").GetInt32() +
            sharedPath.RootElement.GetProperty("waiting").GetInt32() +
            sharedPath.RootElement.GetProperty("disabled").GetInt32(),
            "Preview summary accounts for every representation state");

        await VerifyReclamationAsync(api.Services, http, databasePath, libraryPath, storage, clock, settings,
            entry, movie, secondVersion, sharedEntry, sharedMovie, user.Id, libraryFolder.Id, items);
        await VerifyLiveStateRevalidationAsync(api.Services, databasePath, libraryPath, storage, clock, settings, items,
            user.Id, libraryFolder.Id, liveStates, sessionRows, sessionManager, cachedInstanceStates, storedCopies, retrieveFailures);
        await VerifyHonestRecoveryAsync(api.Services, databasePath, libraryPath, storage, clock, items,
            user.Id, libraryFolder.Id);
        await VerifyRemoveGuardsAsync(api.Services, http, databasePath, libraryPath, storage, clock, items,
            user.Id, libraryFolder.Id, entry.Id);
        await VerifyPinnedExecutionAsync(api.Services, databasePath, libraryPath, storage, clock, settings, items,
            user.Id, libraryFolder.Id);
        await VerifyFileIdentityAsync(api.Services, http, databasePath, libraryPath, storage, tvLibraryFolder, items);
        await VerifyMultiEpisodeUnkeepAsync(api.Services, http, databasePath, libraryPath, storage, clock, tvLibraryFolder, items,
            liveStates);
        await VerifyMovieBaselineAsync(api.Services, databasePath, libraryPath, storage, clock, libraryFolder, items, liveStates, user.Id);
        await VerifyUnlinkSurvivesBusyDatabaseAsync(api.Services, databasePath, libraryPath, storage, clock, settings, items,
            user.Id, libraryFolder.Id, hook => userDataRead = hook);
        await VerifyInPlaceRewriteAsync(api.Services, databasePath, libraryPath, storage, clock, settings, items,
            user.Id, libraryFolder.Id, hook => userDataRead = hook);
        await VerifyVersionRemovalAsync(api.Services, databasePath, libraryPath, storage, clock, settings, items, user.Id,
            libraryFolder.Id, localVersionIds, linkedVersions, liveStates, retrieveFailures);
        await VerifyDuplicateGraceAsync(api.Services, http, databasePath, libraryPath, storage, clock, settings, tvLibraryFolder, items,
            liveStates);
        await VerifyReclaimLeavesPlaceholderAsync(api.Services, http, databasePath, libraryPath, storage, clock, settings, tvLibraryFolder,
            items, liveStates, monitorReports);
        await VerifyMovieReclaimLeavesPlaceholderAsync(api.Services, http, databasePath, libraryPath, storage, clock, settings, libraryFolder,
            items, liveStates, monitorReports);
    }
    finally
    {
        await api.StopAsync();
    }
}

// Codex round 2 P1 and delta review 1 (P1 2, P2 4): a duplicate row's retention protection survives the row, through the
// real refresh and reconciliation and real reclamation. A file-less TMDB episode un-kept an hour ago folds into the position
// row holding a file watched forty days ago; a wanted series with a longer window merges into a re-homed one whose
// multi-episode file covers an episode without a file of its own. Each file survives retention while its fresh grace runs
// and is reclaimed once it has.
static async Task VerifyDuplicateGraceAsync(
    IServiceProvider services,
    HttpClient http,
    string databasePath,
    string libraryPath,
    MediaStorageIdentity storage,
    FixedTimeProvider clock,
    PluginConfiguration settings,
    FixtureLibrary tvLibrary,
    IDictionary<Guid, BaseItem> nativeItems,
    IDictionary<Guid, UserItemData> liveStates)
{
    RetentionPolicySnapshot original;
    await using (var database = new ModDbContext(databasePath))
    {
        var snapshot = await database.RetentionPolicySnapshots.SingleAsync(item => item.Id == RetentionPolicyService.PolicyId);
        original = new RetentionPolicySnapshot { Enabled = snapshot.Enabled, FirstEnabledAt = snapshot.FirstEnabledAt,
            EnabledAt = snapshot.EnabledAt, ReclaimAfterDays = snapshot.ReclaimAfterDays, TestWindowMinutes = snapshot.TestWindowMinutes,
            WatchedUserMode = snapshot.WatchedUserMode };
        var start = clock.GetUtcNow().UtcDateTime;
        snapshot.Enabled = true;
        (snapshot.FirstEnabledAt, snapshot.EnabledAt) = (start.AddDays(-90), start.AddDays(-90));
        snapshot.ReclaimAfterDays = 14;
        snapshot.TestWindowMinutes = 0;
        snapshot.WatchedUserMode = WatchedUserMode.AllUsers;
        await database.SaveChangesAsync();
    }

    // The policy follows the plugin configuration whenever it is evaluated: retention is switched on there too.
    var originalSettings = (settings.RetentionEnabled, settings.ReclaimAfterDays, settings.RetentionWatchedUserMode, settings.ExemptFavourites);
    (settings.RetentionEnabled, settings.ReclaimAfterDays, settings.RetentionWatchedUserMode, settings.ExemptFavourites) =
        (true, 14, WatchedUserMode.AllUsers, false);
    var cleanup = new List<(Guid Entry, string Path, Guid[] Natives, FixtureSeries Series)>();
    async Task<JellyfinMod.Api.Contracts.RetentionRepresentationDto> RowAsync(Guid bindingId) =>
        (await services.GetRequiredService<RetentionPreviewService>().PreviewAsync(default, null, Array.Empty<Guid>())).Items
            .Single(item => item.BindingId == bindingId);
    async Task EvaluateAsync(Guid entryId) =>
        await services.GetRequiredService<RetentionEvaluator>().EvaluateEntriesAsync([entryId], default);
    try
    {
        // ---- The refresh fold.
        var now = clock.GetUtcNow().UtcDateTime;
        var foldFolder = Path.Combine(libraryPath, "fold-series");
        Directory.CreateDirectory(foldFolder);
        var foldPath = Path.Combine(foldFolder, "Fold S01E04.mkv");
        await File.WriteAllBytesAsync(foldPath, Enumerable.Repeat((byte)7, 2048).ToArray());
        var foldSeries = new FixtureSeries { Id = Guid.NewGuid(), Name = "Fold series" };
        var foldNative = new MediaBrowser.Controller.Entities.TV.Episode
        {
            Id = Guid.NewGuid(), Name = "Fourth", Path = foldPath, SeriesId = foldSeries.Id, ParentIndexNumber = 1, IndexNumber = 4
        };
        foldSeries.Items.Add(foldNative);
        tvLibrary.Items.Add(foldSeries);
        nativeItems[foldSeries.Id] = foldSeries;
        nativeItems[foldNative.Id] = foldNative;
        liveStates[foldNative.Id] = new UserItemData { Key = foldNative.Id.ToString("N"), Played = true, LastPlayedDate = now.AddDays(-40) };
        var foldEntry = new Entry
        {
            Id = Guid.NewGuid(), MediaType = "series", TmdbId = 900601, Title = "Fold series", State = FileState.OnDisk,
            TargetLibraryId = tvLibrary.Id, JellyfinItemId = foldSeries.Id
        };
        cleanup.Add((foldEntry.Id, foldPath, [foldNative.Id], foldSeries));
        var airDate = new DateTime(2020, 1, 23, 0, 0, 0, DateTimeKind.Utc);
        var positionRow = new JellyfinMod.Data.Episode
        {
            Id = Guid.NewGuid(), EntryId = foldEntry.Id, TmdbId = 0, SeasonNumber = 1, EpisodeNumber = 4, Title = "Fourth",
            AirDate = airDate, State = FileState.OnDisk, JellyfinItemId = foldNative.Id
        };
        var tmdbRow = new JellyfinMod.Data.Episode
        {
            Id = Guid.NewGuid(), EntryId = foldEntry.Id, TmdbId = 900613, SeasonNumber = 1, EpisodeNumber = 3, Title = "Fourth",
            AirDate = airDate
        };
        var foldBinding = new EpisodeBinding
        {
            EpisodeId = positionRow.Id, JellyfinItemId = foldNative.Id, SeriesItemId = foldSeries.Id, TargetLibraryId = tvLibrary.Id,
            MediaPath = foldPath, StorageIdentity = storage.Capture(foldPath), FileFingerprint = StoredFingerprint(foldPath)
        };
        await using (var database = new ModDbContext(databasePath))
        {
            database.Entries.Add(foldEntry);
            database.Episodes.AddRange(positionRow, tmdbRow);
            database.EpisodeBindings.Add(foldBinding);
            database.RetentionEvaluations.AddRange(
                new RetentionEvaluation
                {
                    EntryId = foldEntry.Id, EpisodeId = positionRow.Id, TargetId = positionRow.Id, State = "scheduled",
                    Reason = "completion_policy_satisfied", BaselineAt = now.AddDays(-60), CompletionBasisAt = now.AddDays(-40),
                    EligibleAt = now.AddDays(-40), Deadline = now.AddDays(-26), EvaluatedAt = now, RequiresFreshCompletion = true
                },
                new RetentionEvaluation
                {
                    EntryId = foldEntry.Id, EpisodeId = tmdbRow.Id, TargetId = tmdbRow.Id, State = "waiting",
                    Reason = "waiting_for_completion", BaselineAt = now.AddDays(-60), GraceNotBefore = now.AddHours(-1), EvaluatedAt = now
                });
            await database.SaveChangesAsync();
        }

        var beforeFold = await RowAsync(foldBinding.Id);
        Assert(beforeFold.State == "due", $"Without the folded row's grace the watched file would be due: {beforeFold.State}/{beforeFold.Reason}");
        TmdbFixtures.Responses["tv/900601"] =
            """{"id":900601,"name":"Fold series","seasons":[{"season_number":1,"name":"Season 1","episode_count":1}]}""";
        TmdbFixtures.Responses["tv/900601/season/1"] =
            """{"season_number":1,"episodes":[{"id":900613,"season_number":1,"episode_number":4,"name":"Fourth","air_date":"2020-01-23"}]}""";
        settings.TmdbReadAccessToken = "p3-fold-fixture";
        using (var refreshed = await http.PostAsync($"/JellyfinMod/Entries/{foldEntry.Id}/Refresh", null))
            Assert(refreshed.IsSuccessStatusCode, "The series refresh answers: " + refreshed.StatusCode);
        await using (var database = new ModDbContext(databasePath))
            Assert(await database.Episodes.CountAsync(row => row.EntryId == foldEntry.Id) == 1 &&
                await database.Episodes.AnyAsync(row => row.Id == positionRow.Id && row.TmdbId == 900613),
                "The refresh folds the TMDB row into the position row that holds the file");
        await EvaluateAsync(foldEntry.Id);
        var foldResult = await services.GetRequiredService<RetentionExecutor>().ReclaimAsync(foldBinding.Id, default);
        Assert(foldResult.State != "completed" && File.Exists(foldPath),
            $"Retention leaves the file while the folded row's grace runs (Codex round 2 P1): {foldResult.State}/{foldResult.Reason}");
        clock.Advance(TimeSpan.FromDays(15));
        await EvaluateAsync(foldEntry.Id);
        var foldLater = await services.GetRequiredService<RetentionExecutor>().ReclaimAsync(foldBinding.Id, default);
        Assert(foldLater.State == "completed" && !File.Exists(foldPath),
            $"Once that grace has run, retention reclaims the file: {foldLater.State}/{foldLater.Reason}");

        // ---- The re-homing merge with a longer series window.
        now = clock.GetUtcNow().UtcDateTime;
        var deadLibrary = Guid.NewGuid();
        var rehomeFolder = Path.Combine(libraryPath, "rehome-series");
        Directory.CreateDirectory(rehomeFolder);
        var rehomePath = Path.Combine(rehomeFolder, "Rehome S01E01-E02.mkv");
        await File.WriteAllBytesAsync(rehomePath, Enumerable.Repeat((byte)8, 2048).ToArray());
        var rehomeSeries = new FixtureSeries { Id = Guid.NewGuid(), Name = "Rehome series" };
        var rehomeNative = new MediaBrowser.Controller.Entities.TV.Episode
        {
            Id = Guid.NewGuid(), Name = "Rehome", Path = rehomePath, SeriesId = rehomeSeries.Id, ParentIndexNumber = 1, IndexNumber = 1,
            IndexNumberEnd = 2
        };
        rehomeSeries.Items.Add(rehomeNative);
        tvLibrary.Items.Add(rehomeSeries);
        nativeItems[rehomeSeries.Id] = rehomeSeries;
        nativeItems[rehomeNative.Id] = rehomeNative;
        liveStates[rehomeNative.Id] = new UserItemData { Key = rehomeNative.Id.ToString("N"), Played = true, LastPlayedDate = now.AddDays(-40) };
        var orphan = new Entry
        {
            Id = Guid.NewGuid(), MediaType = "series", TmdbId = 900701, Title = "Rehome series", State = FileState.OnDisk,
            TargetLibraryId = deadLibrary, JellyfinItemId = rehomeSeries.Id
        };
        var wanted = new Entry
        {
            Id = Guid.NewGuid(), MediaType = "series", TmdbId = 900701, Title = "Rehome series", TargetLibraryId = tvLibrary.Id,
            RetentionPolicy = RetentionPolicy.Days, ReclaimAfterDays = 30
        };
        cleanup.Add((orphan.Id, rehomePath, [rehomeNative.Id], rehomeSeries));
        cleanup.Add((wanted.Id, string.Empty, [], rehomeSeries));
        // E01 has a day of its own; E02, held only in E01's file, follows its series.
        var first = new JellyfinMod.Data.Episode
        {
            Id = Guid.NewGuid(), EntryId = orphan.Id, TmdbId = 900702, SeasonNumber = 1, EpisodeNumber = 1, Title = "Rehome",
            State = FileState.OnDisk, JellyfinItemId = rehomeNative.Id, RetentionPolicy = RetentionPolicy.Days, ReclaimAfterDays = 1
        };
        var covered = new JellyfinMod.Data.Episode
        {
            Id = Guid.NewGuid(), EntryId = orphan.Id, TmdbId = 900703, SeasonNumber = 1, EpisodeNumber = 2, Title = "Covered",
            State = FileState.OnDisk
        };
        var rehomeBinding = new EpisodeBinding
        {
            EpisodeId = first.Id, JellyfinItemId = rehomeNative.Id, SeriesItemId = rehomeSeries.Id, TargetLibraryId = deadLibrary,
            MediaPath = rehomePath, StorageIdentity = storage.Capture(rehomePath), FileFingerprint = StoredFingerprint(rehomePath)
        };
        await using (var database = new ModDbContext(databasePath))
        {
            database.Entries.AddRange(orphan, wanted);
            database.Episodes.AddRange(first, covered);
            database.EpisodeBindings.Add(rehomeBinding);
            database.RetentionEvaluations.Add(new RetentionEvaluation
            {
                EntryId = orphan.Id, EpisodeId = first.Id, TargetId = first.Id, State = "scheduled",
                Reason = "completion_policy_satisfied", BaselineAt = now.AddDays(-60), CompletionBasisAt = now.AddDays(-40),
                EligibleAt = now.AddDays(-40), Deadline = now.AddDays(-39), EvaluatedAt = now, RequiresFreshCompletion = true
            });
            await database.SaveChangesAsync();
        }

        var rehomeSnapshot = new NativeTitleSnapshot(
            "series", 900701, tvLibrary.Id, "Rehome series", 2020, null, null, null, null,
            [new(rehomeSeries.Id, tvLibrary.Id, true, rehomeSeries.Id)],
            [new(rehomeNative.Id, rehomeSeries.Id, 900702, 1, 1, true, "Rehome", MediaPath: rehomePath,
                StorageIdentity: storage.Capture(rehomePath), EpisodeNumberEnd: 2)]);
        // Final review, finding 2: another writer holds the orphan's old library and waits for the destination (as retention
        // recovery takes libraries in order) while reconciliation holds the destination and wants the old one. Neither waits
        // forever: reconciliation gives the old library up after its bounded wait and leaves the move for later, and the other
        // writer then gets the destination.
        var locks = services.GetRequiredService<ReconciliationLibraryLock>();
        var holdingOld = await locks.AcquireAsync(deadLibrary, default);
        var otherWriterDone = false;
        var otherWriter = Task.Run(async () =>
        {
            await Task.Delay(500);
            await using (await locks.AcquireAsync(tvLibrary.Id, default)) otherWriterDone = true;
            await holdingOld.DisposeAsync();
        });
        var started = System.Diagnostics.Stopwatch.StartNew();
        using (var scope = services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<ReconciliationService>().ReconcileAsync(rehomeSnapshot, default);
        var finished = await Task.WhenAny(otherWriter, Task.Delay(TimeSpan.FromSeconds(60))) == otherWriter;
        await using (var database = new ModDbContext(databasePath))
            Assert(finished && otherWriterDone && started.Elapsed < TimeSpan.FromSeconds(60) &&
                (await database.Entries.AsNoTracking().SingleAsync(row => row.Id == orphan.Id)).TargetLibraryId == deadLibrary,
                $"Rehoming and a writer holding the old library never deadlock; the move waits for a later pass (final review, finding 2): " +
                $"finished {finished}, {started.Elapsed.TotalSeconds:F1} s");

        // Codex delta review 3, P1: the first move is interrupted after the merged window is written and before the fresh
        // grace is: the database refuses the grace row, as a crash would leave it unwritten. Done again in a new scope, the
        // move must still give the covered episode its grace.
        await using (var database = new ModDbContext(databasePath))
            await database.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER jfmod_interrupt_grace BEFORE INSERT ON RetentionEvaluations WHEN NEW.Reason = 'representation_reset' " +
                "BEGIN SELECT RAISE(ABORT, 'interrupted'); END;");
        var interrupted = false;
        try
        {
            using var scope = services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ReconciliationService>().ReconcileAsync(rehomeSnapshot, default);
        }
        catch (DbUpdateException)
        {
            interrupted = true;
        }
        finally
        {
            await using var database = new ModDbContext(databasePath);
            await database.Database.ExecuteSqlRawAsync("DROP TRIGGER IF EXISTS jfmod_interrupt_grace;");
        }

        Assert(interrupted, "The first move is interrupted before its grace is written");
        using (var scope = services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<ReconciliationService>().ReconcileAsync(rehomeSnapshot, default);
        await using (var database = new ModDbContext(databasePath))
        {
            var merged = await database.Entries.AsNoTracking().SingleOrDefaultAsync(row => row.Id == orphan.Id);
            Assert(merged is { RetentionPolicy: RetentionPolicy.Days, ReclaimAfterDays: 30 } && merged.TargetLibraryId == tvLibrary.Id &&
                !await database.Entries.AnyAsync(row => row.Id == wanted.Id),
                $"Re-homing merges the wanted series and takes its longer window: {merged?.RetentionPolicy}/{merged?.ReclaimAfterDays}");
        }

        await EvaluateAsync(orphan.Id);
        var rehomeResult = await services.GetRequiredService<RetentionExecutor>().ReclaimAsync(rehomeBinding.Id, default);
        Assert(rehomeResult.State != "completed" && File.Exists(rehomePath),
            $"A longer series window taken in a merge gives the episodes that follow it a fresh grace, the one held only in another " +
            $"episode's file included (Codex delta review 1, P1): {rehomeResult.State}/{rehomeResult.Reason}");
        clock.Advance(TimeSpan.FromDays(31));
        await EvaluateAsync(orphan.Id);
        var rehomeLater = await services.GetRequiredService<RetentionExecutor>().ReclaimAsync(rehomeBinding.Id, default);
        Assert(rehomeLater.State == "completed" && !File.Exists(rehomePath),
            $"Once the longer window has run, retention reclaims the file: {rehomeLater.State}/{rehomeLater.Reason}");
    }
    finally
    {
        settings.TmdbReadAccessToken = string.Empty;
        (settings.RetentionEnabled, settings.ReclaimAfterDays, settings.RetentionWatchedUserMode, settings.ExemptFavourites) = originalSettings;
        TmdbFixtures.Responses.Clear();
        await using var database = new ModDbContext(databasePath);
        foreach (var (entryId, path, natives, series) in cleanup)
        {
            foreach (var native in natives)
            {
                liveStates.Remove(native);
                nativeItems.Remove(native);
            }

            tvLibrary.Items.Remove(series);
            nativeItems.Remove(series.Id);
            await database.CompletionObservations.Where(item => item.EntryId == entryId).ExecuteDeleteAsync();
            await database.RetentionOperations.Where(item => item.EntryId == entryId).ExecuteDeleteAsync();
            await database.RetentionEvaluations.Where(item => item.EntryId == entryId).ExecuteDeleteAsync();
            await database.EpisodeBindings.Where(item => database.Episodes.Any(row => row.Id == item.EpisodeId && row.EntryId == entryId))
                .ExecuteDeleteAsync();
            await database.Episodes.Where(item => item.EntryId == entryId).ExecuteDeleteAsync();
            await database.History.Where(item => item.EntryId == entryId).ExecuteDeleteAsync();
            await database.Entries.Where(item => item.Id == entryId).ExecuteDeleteAsync();
            if (path.Length > 0 && File.Exists(path)) File.Delete(path);
        }

        var snapshot = await database.RetentionPolicySnapshots.SingleAsync(item => item.Id == RetentionPolicyService.PolicyId);
        (snapshot.Enabled, snapshot.FirstEnabledAt, snapshot.EnabledAt, snapshot.ReclaimAfterDays, snapshot.TestWindowMinutes,
                snapshot.WatchedUserMode) = (original.Enabled, original.FirstEnabledAt, original.EnabledAt, original.ReclaimAfterDays,
            original.TestWindowMinutes, original.WatchedUserMode);
        await database.SaveChangesAsync();
    }
}

// P1.FU25, P1.FU30: a reclaim leaves a placeholder item, never a file. A watched episode's file and a multi-episode file are
// reclaimed through the real executor; the preview says each leaves a placeholder, and nothing is written to the folder (the
// placeholder is a Jellyfin item with no file, made on a real Jellyfin; this host's library is a fixture, so the live runner
// placeholder-items.mjs proves the item itself).
static async Task VerifyReclaimLeavesPlaceholderAsync(
    IServiceProvider services,
    HttpClient http,
    string databasePath,
    string libraryPath,
    MediaStorageIdentity storage,
    FixedTimeProvider clock,
    PluginConfiguration settings,
    FixtureLibrary tvLibrary,
    IDictionary<Guid, BaseItem> nativeItems,
    IDictionary<Guid, UserItemData> liveStates,
    System.Collections.Concurrent.ConcurrentQueue<string> reported)
{
    RetentionPolicySnapshot original;
    await using (var database = new ModDbContext(databasePath))
    {
        var snapshot = await database.RetentionPolicySnapshots.SingleAsync(item => item.Id == RetentionPolicyService.PolicyId);
        original = new RetentionPolicySnapshot { Enabled = snapshot.Enabled, FirstEnabledAt = snapshot.FirstEnabledAt,
            EnabledAt = snapshot.EnabledAt, ReclaimAfterDays = snapshot.ReclaimAfterDays, TestWindowMinutes = snapshot.TestWindowMinutes,
            WatchedUserMode = snapshot.WatchedUserMode };
        var start = clock.GetUtcNow().UtcDateTime;
        snapshot.Enabled = true;
        (snapshot.FirstEnabledAt, snapshot.EnabledAt) = (start.AddDays(-90), start.AddDays(-90));
        snapshot.ReclaimAfterDays = 14;
        snapshot.TestWindowMinutes = 0;
        snapshot.WatchedUserMode = WatchedUserMode.AllUsers;
        await database.SaveChangesAsync();
    }

    var originalSettings = (settings.RetentionEnabled, settings.ReclaimAfterDays, settings.RetentionWatchedUserMode, settings.ExemptFavourites);
    (settings.RetentionEnabled, settings.ReclaimAfterDays, settings.RetentionWatchedUserMode, settings.ExemptFavourites) =
        (true, 14, WatchedUserMode.AllUsers, false);
    var now = clock.GetUtcNow().UtcDateTime;
    var seriesFolder = Path.Combine(libraryPath, "Stub Series (2020) [tmdbid-900801]");
    var season = Path.Combine(seriesFolder, "Season 01");
    Directory.CreateDirectory(season);
    var series = new FixtureSeries { Id = Guid.NewGuid(), Name = "Stub Series", Path = seriesFolder };
    tvLibrary.Items.Add(series);
    nativeItems[series.Id] = series;
    var entry = new Entry
    {
        Id = Guid.NewGuid(), MediaType = "series", TmdbId = 900801, Title = "Stub Series", State = FileState.OnDisk,
        TargetLibraryId = tvLibrary.Id, JellyfinItemId = series.Id
    };
    var episodes = new List<JellyfinMod.Data.Episode>();
    var bindings = new Dictionary<int, EpisodeBinding>();
    var natives = new List<Guid>();
    // S01E02 a file of its own; S01E04-E05 one multi-episode file.
    var fileE2 = Path.Combine(season, "Stub Series S01E02.mkv");
    var fileE45 = Path.Combine(season, "Stub Series S01E04-E05.mkv");
    await File.WriteAllBytesAsync(fileE2, Enumerable.Repeat((byte)9, 2048).ToArray());
    await File.WriteAllBytesAsync(fileE45, Enumerable.Repeat((byte)10, 2048).ToArray());
    foreach (var (number, path, end) in new[] { (2, fileE2, (int?)null), (4, fileE45, 5) })
    {
        var native = new MediaBrowser.Controller.Entities.TV.Episode
        {
            Id = Guid.NewGuid(), Name = "Stub " + number, Path = path, SeriesId = series.Id, ParentIndexNumber = 1, IndexNumber = number,
            IndexNumberEnd = end
        };
        series.Items.Add(native);
        nativeItems[native.Id] = native;
        natives.Add(native.Id);
        liveStates[native.Id] = new UserItemData { Key = native.Id.ToString("N"), Played = true, LastPlayedDate = now.AddDays(-40) };
        foreach (var episodeNumber in end is { } last ? Enumerable.Range(number, last - number + 1) : [number])
        {
            var row = new JellyfinMod.Data.Episode
            {
                Id = Guid.NewGuid(), EntryId = entry.Id, TmdbId = 900810 + episodeNumber, SeasonNumber = 1, EpisodeNumber = episodeNumber,
                Title = "Stub " + episodeNumber, AirDate = new DateTime(2020, 2, episodeNumber, 0, 0, 0, DateTimeKind.Utc), State = FileState.OnDisk,
                JellyfinItemId = native.Id
            };
            episodes.Add(row);
            if (episodeNumber == number)
                bindings[number] = new EpisodeBinding
                {
                    EpisodeId = row.Id, JellyfinItemId = native.Id, SeriesItemId = series.Id, TargetLibraryId = tvLibrary.Id, MediaPath = path,
                    StorageIdentity = storage.Capture(path), FileFingerprint = StoredFingerprint(path)
                };
        }
    }

    await using (var database = new ModDbContext(databasePath))
    {
        database.Entries.Add(entry);
        database.Episodes.AddRange(episodes);
        database.EpisodeBindings.AddRange(bindings.Values);
        database.RetentionEvaluations.AddRange(episodes.Select(row => new RetentionEvaluation
        {
            EntryId = entry.Id, EpisodeId = row.Id, TargetId = row.Id, State = "scheduled", Reason = "completion_policy_satisfied",
            BaselineAt = now.AddDays(-60), CompletionBasisAt = now.AddDays(-40), EligibleAt = now.AddDays(-40), Deadline = now.AddDays(-26),
            EvaluatedAt = now
        }));
        await database.SaveChangesAsync();
    }

    try
    {
        await services.GetRequiredService<RetentionEvaluator>().EvaluateEntriesAsync([entry.Id], default);
        using (var preview = await http.GetFromJsonAsync<JsonDocument>("/JellyfinMod/Retention/Preview"))
        {
            JsonElement Row(int number) => preview!.RootElement.GetProperty("items").EnumerateArray()
                .Single(item => item.GetProperty("bindingId").GetGuid() == bindings[number].Id);
            Assert(Row(2).GetProperty("state").GetString() == "due" && Row(2).GetProperty("leavesPlaceholder").GetBoolean() &&
                Row(4).GetProperty("state").GetString() == "due" && Row(4).GetProperty("leavesPlaceholder").GetBoolean() &&
                preview!.RootElement.GetProperty("placeholders").GetInt32() >= 2,
                "The preview says which due episode files leave a placeholder: " + Row(2) + " " + Row(4));
        }

        var reclaimed = await services.GetRequiredService<RetentionExecutor>().ReclaimAsync(bindings[2].Id, default);
        Assert(reclaimed.State == "completed" && !File.Exists(fileE2), $"A watched episode's file is reclaimed: {reclaimed.State}/{reclaimed.Reason}");
        var multi = await services.GetRequiredService<RetentionExecutor>().ReclaimAsync(bindings[4].Id, default);
        Assert(multi.State == "completed" && !File.Exists(fileE45), $"A multi-episode file is reclaimed: {multi.State}/{multi.Reason}");
        Assert(!Directory.EnumerateFiles(season).Any(), "Only the reclaimed files went, and no file was written in their place");
        await using (var database = new ModDbContext(databasePath))
        {
            var history = await database.History.AsNoTracking().Where(item => item.EntryId == entry.Id).ToListAsync();
            var states = await database.Episodes.AsNoTracking().Where(row => row.EntryId == entry.Id)
                .Select(row => new { row.State, row.JellyfinItemId }).ToListAsync();
            Assert(history.Count == 2 && history.All(item => item.EventType == "reclaimed") &&
                states.All(row => row.State == FileState.Reclaimed && row.JellyfinItemId is null) &&
                !nativeItems.ContainsKey(natives[0]) && !nativeItems.ContainsKey(natives[1]),
                "Each reclaim is recorded; the episodes are reclaimed and their old items removed: " +
                string.Join(" | ", history.Select(item => item.EventType + ": " + item.Summary)));
        }

    }
    finally
    {
        (settings.RetentionEnabled, settings.ReclaimAfterDays, settings.RetentionWatchedUserMode, settings.ExemptFavourites) = originalSettings;
        await using var database = new ModDbContext(databasePath);
        foreach (var native in natives)
        {
            liveStates.Remove(native);
            nativeItems.Remove(native);
        }

        tvLibrary.Items.Remove(series);
        nativeItems.Remove(series.Id);
        await database.CompletionObservations.Where(item => item.EntryId == entry.Id).ExecuteDeleteAsync();
        await database.RetentionOperations.Where(item => item.EntryId == entry.Id).ExecuteDeleteAsync();
        await database.RetentionEvaluations.Where(item => item.EntryId == entry.Id).ExecuteDeleteAsync();
        await database.EpisodeBindings.Where(item => database.Episodes.Any(row => row.Id == item.EpisodeId && row.EntryId == entry.Id))
            .ExecuteDeleteAsync();
        await database.Episodes.Where(item => item.EntryId == entry.Id).ExecuteDeleteAsync();
        await database.History.Where(item => item.EntryId == entry.Id).ExecuteDeleteAsync();
        await database.Entries.Where(item => item.Id == entry.Id).ExecuteDeleteAsync();
        Directory.Delete(seriesFolder, true);
        var snapshot = await database.RetentionPolicySnapshots.SingleAsync(item => item.Id == RetentionPolicyService.PolicyId);
        (snapshot.Enabled, snapshot.FirstEnabledAt, snapshot.EnabledAt, snapshot.ReclaimAfterDays, snapshot.TestWindowMinutes,
                snapshot.WatchedUserMode) = (original.Enabled, original.FirstEnabledAt, original.EnabledAt, original.ReclaimAfterDays,
            original.TestWindowMinutes, original.WatchedUserMode);
        await database.SaveChangesAsync();
    }
}

// P1.FU26, P1.FU30: a reclaim of a movie's last file says in the preview that it leaves a placeholder (an item with no file) and
// writes nothing to the folder; the sidecar stays.
static async Task VerifyMovieReclaimLeavesPlaceholderAsync(
    IServiceProvider services,
    HttpClient http,
    string databasePath,
    string libraryPath,
    MediaStorageIdentity storage,
    FixedTimeProvider clock,
    PluginConfiguration settings,
    FixtureLibrary movieLibrary,
    IDictionary<Guid, BaseItem> nativeItems,
    IDictionary<Guid, UserItemData> liveStates,
    System.Collections.Concurrent.ConcurrentQueue<string> reported)
{
    RetentionPolicySnapshot original;
    await using (var database = new ModDbContext(databasePath))
    {
        var snapshot = await database.RetentionPolicySnapshots.SingleAsync(item => item.Id == RetentionPolicyService.PolicyId);
        original = new RetentionPolicySnapshot { Enabled = snapshot.Enabled, FirstEnabledAt = snapshot.FirstEnabledAt,
            EnabledAt = snapshot.EnabledAt, ReclaimAfterDays = snapshot.ReclaimAfterDays, TestWindowMinutes = snapshot.TestWindowMinutes,
            WatchedUserMode = snapshot.WatchedUserMode };
        var start = clock.GetUtcNow().UtcDateTime;
        snapshot.Enabled = true;
        (snapshot.FirstEnabledAt, snapshot.EnabledAt) = (start.AddDays(-90), start.AddDays(-90));
        snapshot.ReclaimAfterDays = 14;
        snapshot.TestWindowMinutes = 0;
        snapshot.WatchedUserMode = WatchedUserMode.AllUsers;
        await database.SaveChangesAsync();
    }

    var originalSettings = (settings.RetentionEnabled, settings.ReclaimAfterDays, settings.RetentionWatchedUserMode, settings.ExemptFavourites);
    (settings.RetentionEnabled, settings.ReclaimAfterDays, settings.RetentionWatchedUserMode, settings.ExemptFavourites) =
        (true, 14, WatchedUserMode.AllUsers, false);
    var now = clock.GetUtcNow().UtcDateTime;
    var folder = Path.Combine(libraryPath, "Stub Film (2019) [tmdbid-900901]");
    Directory.CreateDirectory(folder);
    var file = Path.Combine(folder, "Stub Film (2019) [tmdbid-900901] - 1080p.mkv");
    var sidecar = Path.Combine(folder, "movie.nfo");
    await File.WriteAllBytesAsync(file, Enumerable.Repeat((byte)11, 2048).ToArray());
    await File.WriteAllTextAsync(sidecar, "sidecar stays");
    var native = new Movie { Id = Guid.NewGuid(), Name = "Stub Film", Path = file };
    movieLibrary.Items.Add(native);
    nativeItems[native.Id] = native;
    liveStates[native.Id] = new UserItemData { Key = native.Id.ToString("N"), Played = true, LastPlayedDate = now.AddDays(-40) };
    var entry = new Entry
    {
        Id = Guid.NewGuid(), MediaType = "movie", TmdbId = 900901, Title = "Stub Film", Year = 2019, State = FileState.OnDisk,
        TargetLibraryId = movieLibrary.Id, JellyfinItemId = native.Id
    };
    var binding = new EntryBinding
    {
        Id = Guid.NewGuid(), EntryId = entry.Id, JellyfinItemId = native.Id, TargetLibraryId = movieLibrary.Id, VersionGroupId = native.Id,
        MediaPath = file, StorageIdentity = storage.Capture(file), FileFingerprint = StoredFingerprint(file)
    };
    await using (var database = new ModDbContext(databasePath))
    {
        database.Entries.Add(entry);
        database.EntryBindings.Add(binding);
        database.RetentionEvaluations.Add(new RetentionEvaluation
        {
            EntryId = entry.Id, TargetId = entry.Id, State = "scheduled", Reason = "completion_policy_satisfied",
            BaselineAt = now.AddDays(-60), CompletionBasisAt = now.AddDays(-40), EligibleAt = now.AddDays(-40), Deadline = now.AddDays(-26),
            EvaluatedAt = now
        });
        await database.SaveChangesAsync();
    }

    try
    {
        await services.GetRequiredService<RetentionEvaluator>().EvaluateEntriesAsync([entry.Id], default);
        using (var preview = await http.GetFromJsonAsync<JsonDocument>("/JellyfinMod/Retention/Preview"))
        {
            var row = preview!.RootElement.GetProperty("items").EnumerateArray().Single(item => item.GetProperty("bindingId").GetGuid() == binding.Id);
            Assert(row.GetProperty("state").GetString() == "due" && row.GetProperty("leavesPlaceholder").GetBoolean(),
                "The preview says the due movie's reclaim leaves a placeholder: " + row);
        }

        var reclaimed = await services.GetRequiredService<RetentionExecutor>().ReclaimAsync(binding.Id, default);
        Assert(reclaimed.State == "completed" && !File.Exists(file), $"The movie's file is reclaimed: {reclaimed.State}/{reclaimed.Reason}");
        Assert(Directory.EnumerateFiles(folder).Select(Path.GetFileName).SequenceEqual(["movie.nfo"]) && await File.ReadAllTextAsync(sidecar) == "sidecar stays",
            "Only the movie's file went and nothing was written in its place; the sidecar stays");
        await using var database = new ModDbContext(databasePath);
        var history = await database.History.AsNoTracking().Where(item => item.EntryId == entry.Id).ToListAsync();
        var state = (await database.Entries.AsNoTracking().SingleAsync(item => item.Id == entry.Id)).State;
        Assert(history.Count == 1 && history[0].EventType == "reclaimed" && state == FileState.Reclaimed && !nativeItems.ContainsKey(native.Id),
            "The movie's reclaim is recorded; the movie is reclaimed and its old item removed: " +
            string.Join(" | ", history.Select(item => item.EventType + ": " + item.Summary)));
    }
    finally
    {
        (settings.RetentionEnabled, settings.ReclaimAfterDays, settings.RetentionWatchedUserMode, settings.ExemptFavourites) = originalSettings;
        liveStates.Remove(native.Id);
        nativeItems.Remove(native.Id);
        movieLibrary.Items.Remove(native);
        await using var database = new ModDbContext(databasePath);
        await database.CompletionObservations.Where(item => item.EntryId == entry.Id).ExecuteDeleteAsync();
        await database.RetentionOperations.Where(item => item.EntryId == entry.Id).ExecuteDeleteAsync();
        await database.RetentionEvaluations.Where(item => item.EntryId == entry.Id).ExecuteDeleteAsync();
        await database.EntryBindings.Where(item => item.EntryId == entry.Id).ExecuteDeleteAsync();
        await database.History.Where(item => item.EntryId == entry.Id).ExecuteDeleteAsync();
        await database.Entries.Where(item => item.Id == entry.Id).ExecuteDeleteAsync();
        Directory.Delete(folder, true);
        var snapshot = await database.RetentionPolicySnapshots.SingleAsync(item => item.Id == RetentionPolicyService.PolicyId);
        (snapshot.Enabled, snapshot.FirstEnabledAt, snapshot.EnabledAt, snapshot.ReclaimAfterDays, snapshot.TestWindowMinutes,
                snapshot.WatchedUserMode) = (original.Enabled, original.FirstEnabledAt, original.EnabledAt, original.ReclaimAfterDays,
            original.TestWindowMinutes, original.WatchedUserMode);
        await database.SaveChangesAsync();
    }
}

// Whole-review chunk 1, P2 7: a movie reconciliation discovers is tracked from that moment (decision 12). Its first watch,
// a little later, triggers its first evaluation; that watch must count, not be dated before a baseline set by the event.
static async Task VerifyMovieBaselineAsync(
    IServiceProvider services,
    string databasePath,
    string libraryPath,
    MediaStorageIdentity storage,
    FixedTimeProvider clock,
    FixtureLibrary movieLibrary,
    IDictionary<Guid, BaseItem> nativeItems,
    IDictionary<Guid, UserItemData> liveStates,
    Guid userId)
{
    var path = Path.Combine(libraryPath, "Baseline movie.mkv");
    await File.WriteAllBytesAsync(path, Enumerable.Repeat((byte)6, 2048).ToArray());
    var movie = new Movie { Id = Guid.NewGuid(), Name = "Baseline movie", Path = path };
    movieLibrary.Items.Add(movie);
    nativeItems[movie.Id] = movie;
    liveStates[movie.Id] = new UserItemData { Key = movie.Id.ToString("N"), Played = false };
    RetentionPolicySnapshot original;
    await using (var database = new ModDbContext(databasePath))
    {
        var snapshot = await database.RetentionPolicySnapshots.SingleAsync(item => item.Id == RetentionPolicyService.PolicyId);
        original = new RetentionPolicySnapshot { Enabled = snapshot.Enabled, FirstEnabledAt = snapshot.FirstEnabledAt, EnabledAt = snapshot.EnabledAt };
        snapshot.Enabled = true;
        (snapshot.FirstEnabledAt, snapshot.EnabledAt) = (clock.GetUtcNow().UtcDateTime.AddDays(-20), clock.GetUtcNow().UtcDateTime.AddDays(-20));
        await database.SaveChangesAsync();
    }

    Guid entryId = Guid.Empty;
    try
    {
        var trackedAt = clock.GetUtcNow().UtcDateTime;
        using (var scope = services.CreateScope())
        {
            var result = await scope.ServiceProvider.GetRequiredService<ReconciliationService>().ReconcileAsync(new NativeTitleSnapshot(
                "movie", 900501, movieLibrary.Id, "Baseline movie", 2020, null, null, null, null,
                [new(movie.Id, movieLibrary.Id, true, movie.Id, path, storage.Capture(path))], []), default);
            Assert(result.Outcome == ReconciliationOutcome.Created, "Reconciliation tracks the new movie");
            entryId = result.EntryId!.Value;
        }

        // Watched an hour later; the playback event a minute after that is the first thing to evaluate the movie.
        clock.Advance(TimeSpan.FromHours(1));
        liveStates[movie.Id] = new UserItemData
        {
            Key = movie.Id.ToString("N"), Played = true, LastPlayedDate = clock.GetUtcNow().UtcDateTime
        };
        clock.Advance(TimeSpan.FromMinutes(1));
        using (var scope = services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<RetentionCompletionService>().RefreshAsync(userId, movie.Id, "PlaybackFinished", default);
            await scope.ServiceProvider.GetRequiredService<RetentionEvaluator>().EvaluateNativeItemAsync(movie.Id, default);
        }

        await using var check = new ModDbContext(databasePath);
        var evaluation = await check.RetentionEvaluations.AsNoTracking().SingleAsync(item => item.TargetId == entryId);
        Assert(evaluation.BaselineAt == trackedAt && evaluation.State == "scheduled",
            $"A new movie's first watch after it was tracked starts its retention (whole-review c1f7): baseline {evaluation.BaselineAt:O} " +
            $"(tracked {trackedAt:O}), {evaluation.State}/{evaluation.Reason}");
    }
    finally
    {
        liveStates.Remove(movie.Id);
        movieLibrary.Items.Remove(movie);
        nativeItems.Remove(movie.Id);
        await using var database = new ModDbContext(databasePath);
        await database.CompletionObservations.Where(item => item.EntryId == entryId).ExecuteDeleteAsync();
        await database.RetentionEvaluations.Where(item => item.EntryId == entryId).ExecuteDeleteAsync();
        await database.EntryBindings.Where(item => item.EntryId == entryId).ExecuteDeleteAsync();
        await database.History.Where(item => item.EntryId == entryId).ExecuteDeleteAsync();
        await database.Entries.Where(item => item.Id == entryId).ExecuteDeleteAsync();
        var snapshot = await database.RetentionPolicySnapshots.SingleAsync(item => item.Id == RetentionPolicyService.PolicyId);
        (snapshot.Enabled, snapshot.FirstEnabledAt, snapshot.EnabledAt) = (original.Enabled, original.FirstEnabledAt, original.EnabledAt);
        await database.SaveChangesAsync();
        File.Delete(path);
    }
}

// Whole-review P1 2: a file holding S01E01-E02 is bound to E01 only. Un-keeping E02, which has no file of its own, must
// give the file a fresh window (PHASE10 Q4), even though E02 has no evaluation of its own and the watch is long past.
static async Task VerifyMultiEpisodeUnkeepAsync(
    IServiceProvider services,
    HttpClient http,
    string databasePath,
    string libraryPath,
    MediaStorageIdentity storage,
    FixedTimeProvider clock,
    FixtureLibrary tvLibrary,
    IDictionary<Guid, BaseItem> nativeItems,
    IDictionary<Guid, UserItemData> liveStates)
{
    var folder = Path.Combine(libraryPath, "multi-series");
    Directory.CreateDirectory(folder);
    var path = Path.Combine(folder, "Multi S01E01-E02.mkv");
    await File.WriteAllBytesAsync(path, Enumerable.Repeat((byte)5, 2048).ToArray());
    var series = new FixtureSeries { Id = Guid.NewGuid(), Name = "Multi series" };
    var native = new MediaBrowser.Controller.Entities.TV.Episode
    {
        Id = Guid.NewGuid(), Name = "Multi episode", Path = path, SeriesId = series.Id, ParentIndexNumber = 1, IndexNumber = 1,
        IndexNumberEnd = 2
    };
    series.Items.Add(native);
    tvLibrary.Items.Add(series);
    nativeItems[series.Id] = series;
    nativeItems[native.Id] = native;
    var now = clock.GetUtcNow().UtcDateTime;
    // Every user finished the file five days ago: long past a one-day window.
    liveStates[native.Id] = new UserItemData { Key = native.Id.ToString("N"), Played = true, LastPlayedDate = now.AddDays(-5) };
    var entry = new Entry
    {
        Id = Guid.NewGuid(), MediaType = "series", TmdbId = 900401, Title = "Multi series", State = FileState.OnDisk,
        TargetLibraryId = tvLibrary.Id, JellyfinItemId = series.Id
    };
    var first = new JellyfinMod.Data.Episode
    {
        Id = Guid.NewGuid(), EntryId = entry.Id, TmdbId = 900402, SeasonNumber = 1, EpisodeNumber = 1, Title = "First",
        State = FileState.OnDisk, JellyfinItemId = native.Id
    };
    var second = new JellyfinMod.Data.Episode
    {
        Id = Guid.NewGuid(), EntryId = entry.Id, TmdbId = 900403, SeasonNumber = 1, EpisodeNumber = 2, Title = "Second",
        State = FileState.OnDisk, RetentionPolicy = RetentionPolicy.Never
    };
    Guid bindingId;
    RetentionPolicySnapshot original;
    await using (var database = new ModDbContext(databasePath))
    {
        database.Entries.Add(entry);
        database.Episodes.AddRange(first, second);
        var binding = new EpisodeBinding
        {
            EpisodeId = first.Id, JellyfinItemId = native.Id, SeriesItemId = series.Id, TargetLibraryId = tvLibrary.Id,
            MediaPath = path, StorageIdentity = storage.Capture(path), FileFingerprint = StoredFingerprint(path)
        };
        bindingId = binding.Id;
        database.EpisodeBindings.Add(binding);
        database.RetentionEvaluations.Add(new RetentionEvaluation
        {
            EntryId = entry.Id, EpisodeId = first.Id, TargetId = first.Id, State = "scheduled",
            Reason = "completion_policy_satisfied", BaselineAt = now.AddDays(-10), CompletionBasisAt = now.AddDays(-5),
            EligibleAt = now.AddDays(-5), Deadline = now.AddDays(-4), EvaluatedAt = now
        });
        var snapshot = await database.RetentionPolicySnapshots.SingleAsync(item => item.Id == RetentionPolicyService.PolicyId);
        original = new RetentionPolicySnapshot { Enabled = snapshot.Enabled, FirstEnabledAt = snapshot.FirstEnabledAt,
            EnabledAt = snapshot.EnabledAt, ReclaimAfterDays = snapshot.ReclaimAfterDays, TestWindowMinutes = snapshot.TestWindowMinutes,
            WatchedUserMode = snapshot.WatchedUserMode };
        snapshot.Enabled = true;
        (snapshot.FirstEnabledAt, snapshot.EnabledAt) = (now.AddDays(-20), now.AddDays(-20));
        snapshot.ReclaimAfterDays = 1;
        snapshot.TestWindowMinutes = 0;
        snapshot.WatchedUserMode = WatchedUserMode.AllUsers;
        await database.SaveChangesAsync();
    }

    var preview = services.GetRequiredService<RetentionPreviewService>();
    async Task<JellyfinMod.Api.Contracts.RetentionRepresentationDto> RowAsync() =>
        (await preview.PreviewAsync(default, null, Array.Empty<Guid>())).Items.Single(item => item.BindingId == bindingId);
    try
    {
        var whileKept = await RowAsync();
        Assert(whileKept is { State: "blocked", Reason: "multi_episode_not_all_due" },
            $"A kept episode the file also holds keeps the whole file: {whileKept.State}/{whileKept.Reason}");
        using (var unkeep = await http.DeleteAsync($"/JellyfinMod/Entries/{entry.Id}/Episodes/{second.Id}/Keep"))
            Assert(unkeep.IsSuccessStatusCode, "An administrator stops keeping the covered episode: " + unkeep.StatusCode);
        var afterUnkeep = await RowAsync();
        Assert(afterUnkeep is { State: "blocked", Reason: "multi_episode_not_all_due" },
            $"Un-keeping an episode held only in another episode's file starts the file's window again rather than letting " +
            $"the old watch delete it at once (whole-review P1 2): {afterUnkeep.State}/{afterUnkeep.Reason}");
        clock.Advance(TimeSpan.FromDays(2));
        var afterWindow = await RowAsync();
        Assert(afterWindow is { State: "due" },
            $"Once the fresh window has run, the file is due: {afterWindow.State}/{afterWindow.Reason}");
    }
    finally
    {
        liveStates.Remove(native.Id);
        tvLibrary.Items.Remove(series);
        nativeItems.Remove(native.Id);
        nativeItems.Remove(series.Id);
        await using var database = new ModDbContext(databasePath);
        await database.RetentionEvaluations.Where(item => item.EntryId == entry.Id).ExecuteDeleteAsync();
        await database.EpisodeBindings.Where(item => item.Id == bindingId).ExecuteDeleteAsync();
        await database.Episodes.Where(item => item.EntryId == entry.Id).ExecuteDeleteAsync();
        await database.History.Where(item => item.EntryId == entry.Id).ExecuteDeleteAsync();
        await database.Entries.Where(item => item.Id == entry.Id).ExecuteDeleteAsync();
        var snapshot = await database.RetentionPolicySnapshots.SingleAsync(item => item.Id == RetentionPolicyService.PolicyId);
        (snapshot.Enabled, snapshot.FirstEnabledAt, snapshot.EnabledAt, snapshot.ReclaimAfterDays, snapshot.TestWindowMinutes,
                snapshot.WatchedUserMode) = (original.Enabled, original.FirstEnabledAt, original.EnabledAt, original.ReclaimAfterDays,
            original.TestWindowMinutes, original.WatchedUserMode);
        await database.SaveChangesAsync();
        File.Delete(path);
    }
}

// RET3-R3 and RET3-R7, through real reconciliation, the real Keep endpoint and real files.
static async Task VerifyFileIdentityAsync(
    IServiceProvider services,
    HttpClient http,
    string databasePath,
    string libraryPath,
    MediaStorageIdentity storage,
    FixtureLibrary tvLibrary,
    IDictionary<Guid, BaseItem> nativeItems)
{
    var folder = Path.Combine(libraryPath, "identity-series");
    Directory.CreateDirectory(folder);
    var path = Path.Combine(folder, "Identity S01E01.mkv");
    await File.WriteAllBytesAsync(path, Enumerable.Repeat((byte)1, 2048).ToArray());
    var series = new FixtureSeries { Id = Guid.NewGuid(), Name = "Identity series" };
    var native = new MediaBrowser.Controller.Entities.TV.Episode
    {
        Id = Guid.NewGuid(), Name = "Identity episode", Path = path, SeriesId = series.Id, ParentIndexNumber = 1, IndexNumber = 1
    };
    series.Items.Add(native);
    tvLibrary.Items.Add(series);
    nativeItems[series.Id] = series;
    nativeItems[native.Id] = native;

    async Task<ReconciliationResult> ReconcileAsync(Guid itemId, string mediaPath)
    {
        using var scope = services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ReconciliationService>().ReconcileAsync(new NativeTitleSnapshot(
            "series", 900301, tvLibrary.Id, "Identity series", 2020, null, null, null, null,
            [new(series.Id, tvLibrary.Id, true, series.Id)],
            [new(itemId, series.Id, 900302, 1, 1, true, "Identity episode", MediaPath: mediaPath,
                StorageIdentity: storage.Capture(mediaPath))]), default);
    }

    var created = await ReconcileAsync(native.Id, path);
    Assert(created.Outcome == ReconciliationOutcome.Created, "The identity fixture series is tracked");
    Guid entryId = created.EntryId!.Value, episodeId, bindingId;
    await using (var database = new ModDbContext(databasePath))
    {
        var binding = await database.EpisodeBindings.SingleAsync(candidate => candidate.JellyfinItemId == native.Id);
        (episodeId, bindingId) = (binding.EpisodeId, binding.Id);
        Assert(!string.IsNullOrEmpty(binding.FileFingerprint), "Reconciliation records the bound file's fingerprint (RET3-R3)");
    }

    async Task ScheduleAsync()
    {
        await using var database = new ModDbContext(databasePath);
        var evaluation = await database.RetentionEvaluations.SingleOrDefaultAsync(candidate => candidate.TargetId == episodeId);
        if (evaluation is null)
        {
            evaluation = new RetentionEvaluation { EntryId = entryId, EpisodeId = episodeId, TargetId = episodeId };
            database.RetentionEvaluations.Add(evaluation);
        }

        evaluation.State = "scheduled";
        evaluation.Reason = "completion_policy_satisfied";
        evaluation.BaselineAt = DateTime.UtcNow.AddDays(-10);
        evaluation.CompletionBasisAt = DateTime.UtcNow.AddDays(-5);
        evaluation.EligibleAt = DateTime.UtcNow.AddDays(-5);
        evaluation.Deadline = DateTime.UtcNow.AddDays(-1);
        await database.SaveChangesAsync();
    }

    async Task<(string State, string Reason, int Resets, string? LastReason)> ReadAsync()
    {
        await using var database = new ModDbContext(databasePath);
        var evaluation = await database.RetentionEvaluations.AsNoTracking().SingleAsync(candidate => candidate.TargetId == episodeId);
        var resets = await database.History.AsNoTracking().Where(history => history.EntryId == entryId &&
            history.EventType == "retention_reset").OrderBy(history => history.CreatedAt).ToListAsync();
        var last = resets.LastOrDefault()?.Data is { } data ? JsonDocument.Parse(data).RootElement.GetProperty("reason").GetString() : null;
        return (evaluation.State, evaluation.Reason, resets.Count, last);
    }

    // Same bytes, reconciled again: nothing happens.
    await ScheduleAsync();
    await ReconcileAsync(native.Id, path);
    var unchanged = await ReadAsync();
    Assert(unchanged is { State: "scheduled", Resets: 0 }, $"An unchanged file keeps its schedule: {unchanged}");

    // Rewritten in place (the same inode, other bytes): a new file for retention.
    await File.WriteAllBytesAsync(path, Enumerable.Repeat((byte)2, 3072).ToArray());
    await ReconcileAsync(native.Id, path);
    var rewritten = await ReadAsync();
    Assert(rewritten is { State: "waiting", Reason: "representation_reset", Resets: 1, LastReason: "replaced_in_place" },
        $"A file rewritten in place at the same path starts over and History says it was replaced (RET3-R3): {rewritten}");

    // Deleted and written again under the same name (a new inode, the same size): a new file too.
    await ScheduleAsync();
    var replacement = path + ".part";
    await File.WriteAllBytesAsync(replacement, Enumerable.Repeat((byte)3, 3072).ToArray());
    File.Move(replacement, path, overwrite: true);
    await ReconcileAsync(native.Id, path);
    var recreated = await ReadAsync();
    Assert(recreated is { State: "waiting", Reason: "representation_reset", Resets: 2, LastReason: "replaced_in_place" },
        $"A file deleted and written again at the same path starts over (RET3-R3): {recreated}");
    await using (var database = new ModDbContext(databasePath))
    {
        var summary = (await database.History.AsNoTracking().Where(history => history.EntryId == entryId &&
            history.EventType == "retention_reset").OrderByDescending(history => history.CreatedAt).FirstAsync()).Summary;
        Assert(summary.Contains("replaced in place", StringComparison.Ordinal), "History says the file was replaced: " + summary);
    }

    // Whole-review P1 1: an overdue file replaced at the same path before reconciliation sees it. Jellyfin keeps the item and
    // its watched state, and the preview's two inspections both read the replacement; only the binding's stored
    // fingerprint tells it apart. The stored evaluation is read as it is (no re-evaluation), exactly as a run that started
    // before the replacement would read it.
    await ScheduleAsync();
    await using (var database = new ModDbContext(databasePath))
    {
        // Overdue on the plugin's own (fixed) clock, whatever the real date.
        var evaluation = await database.RetentionEvaluations.SingleAsync(candidate => candidate.TargetId == episodeId);
        evaluation.Deadline = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await database.SaveChangesAsync();
    }

    var identityPreview = services.GetRequiredService<RetentionPreviewService>();
    async Task<JellyfinMod.Api.Contracts.RetentionRepresentationDto> PreviewRowAsync() =>
        (await identityPreview.PreviewAsync(default, null, Array.Empty<Guid>())).Items.Single(item => item.BindingId == bindingId);
    var overdue = await PreviewRowAsync();
    Assert(overdue is { State: "due" }, $"The overdue identity fixture is due while it is the bound file: {overdue.State}/{overdue.Reason}");
    var swapped = path + ".swap";
    await File.WriteAllBytesAsync(swapped, Enumerable.Repeat((byte)4, 3072).ToArray());
    File.Move(swapped, path, overwrite: true);
    var afterSwap = await PreviewRowAsync();
    Assert(afterSwap is { State: "blocked", Reason: "media_identity_changed" },
        $"A file put at an overdue binding's path before reconciliation is not due (whole-review P1 1): {afterSwap.State}/{afterSwap.Reason}");
    var swapResult = await services.GetRequiredService<RetentionExecutor>().ReclaimAsync(bindingId, default);
    Assert(swapResult.State != "completed" && File.Exists(path),
        $"Retention does not reclaim the replacement under the old deadline: {swapResult.State}/{swapResult.Reason}");
    await ReconcileAsync(native.Id, path);
    Assert((await ReadAsync()) is { State: "waiting", Reason: "representation_reset" },
        "Reconciliation then resets the replaced file's retention");

    // RET3-R7: keep the file by itself, then move it by copy and delete (a new inode at a new path). The Keep matches no
    // file of the title any more: it is removed with one History event, and a new file at the old path is not kept.
    var versionKeep = $"/JellyfinMod/Entries/{entryId}/Versions/{bindingId}/Keep";
    Assert((await http.PostAsync(versionKeep, null)).IsSuccessStatusCode, "An administrator keeps the file by itself");
    async Task<bool?> KeptAsync()
    {
        using var detail = await http.GetFromJsonAsync<JsonDocument>($"/JellyfinMod/Entries/{entryId}");
        var versions = detail!.RootElement.GetProperty("episodes")[0].GetProperty("versions");
        return versions.GetArrayLength() == 1 && versions[0].TryGetProperty("kept", out var value) ? value.GetBoolean() : null;
    }

    Assert(await KeptAsync() == true, "The kept file reads as kept");
    var copied = Path.Combine(folder, "Identity S01E01 copied.mkv");
    File.Copy(path, copied);
    File.Delete(path);
    native.Path = copied;
    await ReconcileAsync(native.Id, copied);
    await using (var database = new ModDbContext(databasePath))
    {
        Assert(!await database.VersionKeeps.AnyAsync(keep => keep.EntryId == entryId) &&
            await database.History.CountAsync(history => history.EntryId == entryId && history.EventType == "version_keep_detached") == 1,
            "A per-file Keep whose file went is removed, with one version_keep_detached event (RET3-R7)");
    }

    Assert(await KeptAsync() == false, "The copied file is not kept: the Keep was for the file that went");
    await File.WriteAllBytesAsync(path, Enumerable.Repeat((byte)4, 1024).ToArray());
    File.Delete(copied);
    native.Path = path;
    await ReconcileAsync(native.Id, path);
    Assert(await KeptAsync() == false, "A new file at the old kept path is not kept (RET3-R7)");

    // A rename within one filesystem keeps a per-file Keep (same inode, RET2-R9), through reconciliation too.
    Assert((await http.PostAsync(versionKeep, null)).IsSuccessStatusCode, "Keep the new file");
    var renamed = Path.Combine(folder, "Identity S01E01 renamed.mkv");
    File.Move(path, renamed);
    native.Path = renamed;
    await ReconcileAsync(native.Id, renamed);
    Assert(await KeptAsync() == true, "A renamed file is still kept (same device and inode)");
    await using (var database = new ModDbContext(databasePath))
        Assert(await database.VersionKeeps.AnyAsync(keep => keep.EntryId == entryId && keep.MediaPath == renamed),
            "The Keep follows its renamed file to its new path");

    // RET4-R6: Jellyfin stops listing the kept file while it is still on disk (here it lists another copy instead, as a
    // merged copy hidden until the next scan leaves it). The administrator's Keep stays, and applies again when the file is
    // listed again; nothing is detached.
    var otherCopy = Path.Combine(folder, "Identity S01E01 other copy.mkv");
    File.Copy(renamed, otherCopy);
    native.Path = otherCopy;
    await ReconcileAsync(native.Id, otherCopy);
    Assert(await KeptAsync() == false, "The other copy Jellyfin lists now is not kept: nobody kept it");
    await using (var database = new ModDbContext(databasePath))
        Assert(await database.VersionKeeps.AnyAsync(keep => keep.EntryId == entryId && keep.MediaPath == renamed),
            "A Keep whose file is still on disk survives while Jellyfin does not list that file (RET4-R6)");
    native.Path = renamed;
    await ReconcileAsync(native.Id, renamed);
    Assert(await KeptAsync() == true, "Listed again, the kept file is kept again (RET4-R6)");
    File.Delete(otherCopy);
    await using (var database = new ModDbContext(databasePath))
    {
        Assert(await database.History.CountAsync(history => history.EntryId == entryId && history.EventType == "version_keep_detached") == 1,
            "A rename, or a kept file Jellyfin stopped listing while it stayed on disk, detaches nothing");
        database.Entries.Remove(await database.Entries.SingleAsync(candidate => candidate.Id == entryId));
        await database.SaveChangesAsync();
    }

    tvLibrary.Items.Remove(series);
    nativeItems.Remove(series.Id);
    nativeItems.Remove(native.Id);
    Directory.Delete(folder, true);
}

static bool Observe(Action<Guid>? read, Guid itemId)
{
    read?.Invoke(itemId);
    return true;
}

// RET3-R6: the save that records an unlink must not be lost to a busy database. Another connection takes SQLite's write
// lock when the executor reads live state, the last step before the unlink, and holds it past the busy timeout; the
// file is unlinked, the first save gives up with `database is locked`, and the retry records the reclamation.
static async Task VerifyUnlinkSurvivesBusyDatabaseAsync(
    IServiceProvider services,
    string databasePath,
    string libraryPath,
    MediaStorageIdentity storage,
    FixedTimeProvider clock,
    PluginConfiguration settings,
    IDictionary<Guid, BaseItem> nativeItems,
    Guid userId,
    Guid libraryId,
    Action<Action<Guid>?> setUserDataRead)
{
    settings.RetentionEnabled = true;
    var policy = await services.GetRequiredService<RetentionPolicyService>().SyncAsync(settings, default);
    var fixture = await SeedRecoveryFixtureAsync(databasePath, libraryPath, storage, clock, nativeItems, userId, libraryId,
        900401, "ret3-r6-busy", RetentionOperationStatesForTest.Prepared, keep: false);
    Guid itemId, entryId;
    await using (var database = new ModDbContext(databasePath))
    {
        var operation = await database.RetentionOperations.SingleAsync(candidate => candidate.Id == fixture.OperationId);
        operation.PolicyVersion = policy.Version;
        (await database.RetentionEvaluations.SingleAsync(candidate => candidate.TargetId == operation.EntryId)).PolicyVersion = policy.Version;
        await database.SaveChangesAsync();
        (itemId, entryId) = (operation.JellyfinItemId, operation.EntryId!.Value);
    }

    var holder = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={databasePath}");
    await holder.OpenAsync();
    Task? released = null;
    var held = TimeSpan.FromSeconds(40);
    setUserDataRead(id =>
    {
        if (id != itemId || released is not null) return;
        using (var begin = holder.CreateCommand())
        {
            begin.CommandText = "BEGIN IMMEDIATE;";
            begin.ExecuteNonQuery();
        }

        released = Task.Run(async () =>
        {
            await Task.Delay(held);
            using var commit = holder.CreateCommand();
            commit.CommandText = "COMMIT;";
            commit.ExecuteNonQuery();
        });
    });
    var started = DateTime.UtcNow;
    var result = (await services.GetRequiredService<RetentionExecutor>().RecoverAsync(default))
        .Single(candidate => candidate.OperationId == fixture.OperationId);
    setUserDataRead(null);
    Assert(released is not null, "The database was held from the moment live state was read before the unlink");
    await released!;
    await holder.DisposeAsync();
    Assert(DateTime.UtcNow - started >= held,
        "The executor waited out the held database rather than finishing before it was released");
    Assert(result.State == "completed" && result.Reason == "reclaimed" && !File.Exists(fixture.MediaPath) &&
        File.Exists(fixture.SidecarPath),
        $"An unlink whose first save met a busy database is still recorded as reclaimed (RET3-R6): {result.State}/{result.Reason}");
    var reclaimedQuarantine = Path.Combine(Path.GetDirectoryName(fixture.MediaPath)!, UnixFileInspector.QuarantineFolderName);
    Assert(Directory.Exists(reclaimedQuarantine) &&
        Directory.GetFiles(reclaimedQuarantine, "*-" + Path.GetFileName(fixture.MediaPath)).Length == 1,
        "A reclaimed file is moved into the library location's quarantine, not unlinked (prod safety fixes review, P1 5)");
    await using (var database = new ModDbContext(databasePath))
    {
        var operation = await database.RetentionOperations.AsNoTracking().SingleAsync(candidate => candidate.Id == fixture.OperationId);
        Assert(operation.State == "completed" && operation.UnlinkedAt is not null &&
            await database.History.CountAsync(history => history.Id == fixture.OperationId && history.EventType == "reclaimed") == 1 &&
            !await database.EntryBindings.AnyAsync(binding => binding.EntryId == entryId),
            "The operation, its history and the binding removal are all recorded once");
        database.Entries.Remove(await database.Entries.SingleAsync(candidate => candidate.Id == entryId));
        await database.SaveChangesAsync();
    }

    File.Delete(fixture.SidecarPath);
    settings.RetentionEnabled = false;
    await services.GetRequiredService<RetentionPolicyService>().SyncAsync(settings, default);
}

// Prod safety review 2, finding 6: a conversion rewrites the due file in place (same device, inode and birth time, same size)
// after the checks and before the unlink. The unlink itself reads the whole fingerprint again, so the new contents stay.
static async Task VerifyInPlaceRewriteAsync(
    IServiceProvider services,
    string databasePath,
    string libraryPath,
    MediaStorageIdentity storage,
    FixedTimeProvider clock,
    PluginConfiguration settings,
    IDictionary<Guid, BaseItem> nativeItems,
    Guid userId,
    Guid libraryId,
    Action<Action<Guid>?> setUserDataRead)
{
    settings.RetentionEnabled = true;
    var policy = await services.GetRequiredService<RetentionPolicyService>().SyncAsync(settings, default);
    var fixture = await SeedRecoveryFixtureAsync(databasePath, libraryPath, storage, clock, nativeItems, userId, libraryId,
        900404, "ps6-rewrite", RetentionOperationStatesForTest.Prepared, keep: false);
    Guid itemId, entryId;
    await using (var database = new ModDbContext(databasePath))
    {
        var operation = await database.RetentionOperations.SingleAsync(candidate => candidate.Id == fixture.OperationId);
        operation.PolicyVersion = policy.Version;
        (await database.RetentionEvaluations.SingleAsync(candidate => candidate.TargetId == operation.EntryId)).PolicyVersion = policy.Version;
        await database.SaveChangesAsync();
        (itemId, entryId) = (operation.JellyfinItemId, operation.EntryId!.Value);
    }

    var inspector = new UnixFileInspector();
    Assert(inspector.TryInspect(fixture.MediaPath, out var before), "The in-place fixture is read");
    var replacement = Enumerable.Repeat((byte)7, checked((int)before.LogicalBytes)).ToArray();
    var rewritten = false;
    setUserDataRead(id =>
    {
        if (id != itemId || rewritten) return;
        rewritten = true;
        using var stream = new FileStream(fixture.MediaPath, FileMode.Open, FileAccess.Write);
        stream.Write(replacement);
        stream.Flush(true);
    });
    var result = (await services.GetRequiredService<RetentionExecutor>().RecoverAsync(default))
        .Single(candidate => candidate.OperationId == fixture.OperationId);
    setUserDataRead(null);
    Assert(rewritten && inspector.TryInspect(fixture.MediaPath, out var after) && after.PhysicalIdentity == before.PhysicalIdentity &&
        after.LogicalBytes == before.LogicalBytes && after.FileFingerprint != before.FileFingerprint,
        "Precondition: the file was rewritten in place after the checks, keeping its identity and size");
    Assert(result.State == "blocked" && result.Reason == "media_identity_changed" &&
        File.ReadAllBytes(fixture.MediaPath).AsSpan().SequenceEqual(replacement),
        $"A file rewritten in place between the checks and the unlink is kept (prod safety 6): {result.State}/{result.Reason}");
    await using (var database = new ModDbContext(databasePath))
    {
        database.Entries.Remove(await database.Entries.SingleAsync(candidate => candidate.Id == entryId));
        await database.SaveChangesAsync();
    }

    File.Delete(fixture.MediaPath);
    File.Delete(fixture.SidecarPath);
    settings.RetentionEnabled = false;
    await services.GetRequiredService<RetentionPolicyService>().SyncAsync(settings, default);
}

static JsonElement FindRow(JsonElement preview, Guid jellyfinItemId) =>
    preview.GetProperty("items").EnumerateArray()
        .Single(item => Guid.Parse(item.GetProperty("jellyfinItemId").GetString()!) == jellyfinItemId)
        .Clone();

static async Task VerifyReclamationAsync(
    IServiceProvider services,
    HttpClient http,
    string databasePath,
    string libraryPath,
    MediaStorageIdentity storage,
    FixedTimeProvider clock,
    PluginConfiguration settings,
    Entry entry,
    Movie primaryMovie,
    Movie secondVersion,
    Entry sharedEntry,
    Movie sharedMovie,
    Guid userId,
    Guid libraryId,
    IDictionary<Guid, BaseItem> nativeItems)
{
    settings.TransmissionRpcUrl = settings.TransmissionRpcUrl.Replace("/unreachable", "/transmission/rpc",
        StringComparison.Ordinal);
    Guid secondBindingId;
    await using (var database = new ModDbContext(databasePath))
    {
        var binding = await database.EntryBindings.SingleAsync(candidate =>
            candidate.JellyfinItemId == secondVersion.Id);
        binding.StorageIdentity = storage.Capture(secondVersion.Path);
        secondBindingId = binding.Id;
        await database.SaveChangesAsync();
    }

    var secondSidecar = Path.ChangeExtension(secondVersion.Path, ".srt");
    await File.WriteAllTextAsync(secondSidecar, "sidecar survives");
    await using (var heldRun = await services.GetRequiredService<RetentionRunGate>().TryAcquireAsync(default))
    {
        Assert(heldRun is not null, "The retention run gate can be acquired for the overlap fixture");
        var rejected = false;
        try
        {
            await services.GetRequiredService<RetentionRunner>().RunAsync(new Progress<double>(), default);
        }
        catch (RetentionRunAlreadyActiveException)
        {
            rejected = true;
        }

        Assert(rejected, "A concurrent retention batch is rejected without overlapping");
    }

    // The fixture clock is frozen; each run needs a later StartedAt for Runs/Latest to find it.
    clock.Advance(TimeSpan.FromSeconds(1));
    var previousRunId = await LatestRunIdAsync(http);
    using var runResponse = await http.PostAsync("/JellyfinMod/Retention/Run", null);
    var runBody = await runResponse.Content.ReadAsStringAsync();
    Assert(runResponse.StatusCode == HttpStatusCode.Accepted && runBody.Contains("\"queued\"", StringComparison.Ordinal),
        "Admin manual retention run is queued on the native task through HTTP: " + runBody);
    using var runJson = await WaitForRunAsync(http, previousRunId);
    Assert(runJson.RootElement.GetProperty("status").GetString() == "completed" &&
        runJson.RootElement.GetProperty("reclaimed").GetInt32() == 1 &&
        runJson.RootElement.GetProperty("logicalBytesUnlinked").GetInt64() == 2048 &&
        runJson.RootElement.GetProperty("physicalBytesReleased").GetInt64() == 0,
        "The bounded runner reports one physical hardlink action and separate logical/physical space: " + runJson.RootElement.GetRawText());
    using var latestRun = await http.GetFromJsonAsync<JsonDocument>("/JellyfinMod/Retention/Runs/Latest");
    Assert(latestRun!.RootElement.GetProperty("id").GetGuid() == runJson.RootElement.GetProperty("id").GetGuid(),
        "The latest-run endpoint returns the durable manual run summary");
    RetentionOperation savedOperation;
    await using (var operationDatabase = new ModDbContext(databasePath))
    {
        savedOperation = await operationDatabase.RetentionOperations.SingleAsync(operation =>
            operation.BindingId == secondBindingId);
    }
    var source = Path.Combine(Path.GetDirectoryName(libraryPath)!, "downloads", "version2.mkv");
    Assert(savedOperation.State == "completed" && savedOperation.Reason == "reclaimed" &&
        savedOperation.LogicalBytes == 2048 && savedOperation.PhysicalBytesReleased == 0 &&
        !File.Exists(secondVersion.Path) && File.Exists(source) && File.Exists(secondSidecar),
        "Exact-file reclamation preserves its source hardlink and sidecar and claims zero physical bytes");
    await using (var database = new ModDbContext(databasePath))
    {
        var saved = await database.Entries.SingleAsync(candidate => candidate.Id == entry.Id);
        Assert(saved.State == FileState.OnDisk && saved.JellyfinItemId == primaryMovie.Id &&
            await database.EntryBindings.CountAsync(candidate => candidate.EntryId == entry.Id) == 2 &&
            await database.History.CountAsync(history => history.Id == savedOperation.Id) == 1 &&
            (await database.RetentionOperations.SingleAsync(operation => operation.Id == savedOperation.Id)).State ==
                "completed",
            "A reclaimed alternate version leaves surviving bindings playable and records one durable history event");
    }

    Guid primaryBindingId;
    var primarySidecar = Path.ChangeExtension(primaryMovie.Path, ".nfo");
    await File.WriteAllTextAsync(primarySidecar, "shared sidecar survives");
    await using (var database = new ModDbContext(databasePath))
    {
        primaryBindingId = await database.EntryBindings.Where(candidate => candidate.JellyfinItemId == primaryMovie.Id)
            .Select(candidate => candidate.Id).SingleAsync();
        var completion = await database.CompletionObservations.SingleAsync(candidate =>
            candidate.TargetId == sharedEntry.Id);
        completion.Played = true;
        // A new watch now: under decision 12 only a watch after a movie's floor counts.
        completion.CompletedAt = clock.GetUtcNow().UtcDateTime;
        completion.LastPlayedAt = completion.CompletedAt;
        completion.ObservedAt = clock.GetUtcNow().UtcDateTime;
        await database.SaveChangesAsync();
    }

    _ = await services.GetRequiredService<RetentionPreviewService>().PreviewAsync(default);
    clock.Advance(TimeSpan.FromDays(2));
    var sharedPreview = await services.GetRequiredService<RetentionPreviewService>().PreviewAsync(default);
    var sharedRows = sharedPreview.Items.Where(candidate =>
        candidate.JellyfinItemId == primaryMovie.Id || candidate.JellyfinItemId == sharedMovie.Id).ToArray();
    Assert(sharedRows.All(candidate => candidate.State == "due"),
        "Every exact-path binding becomes due after the fresh grace period: " +
        string.Join(", ", sharedRows.Select(candidate => candidate.JellyfinItemId + "=" +
            candidate.State + "/" + candidate.Reason + "/" + candidate.Deadline)));

    var executor = services.GetRequiredService<RetentionExecutor>();
    var sharedResult = await executor.ReclaimAsync(primaryBindingId, default);
    Assert(sharedResult.State == "completed" && !File.Exists(primaryMovie.Path) &&
        File.Exists(Path.Combine(Path.GetDirectoryName(libraryPath)!, "downloads", "fixture.mkv")) &&
        File.Exists(primarySidecar),
        $"One exact unlink safely resolves every eligible catalog binding to the same canonical path: " +
        $"state={sharedResult.State} reason={sharedResult.Reason} media={File.Exists(primaryMovie.Path)} " +
        $"source={File.Exists(Path.Combine(Path.GetDirectoryName(libraryPath)!, "downloads", "fixture.mkv"))} " +
        $"sidecar={File.Exists(primarySidecar)}");
    await using (var database = new ModDbContext(databasePath))
    {
        var selectedOperation = await database.RetentionOperations.SingleAsync(operation =>
            operation.Id == sharedResult.OperationId);
        var groupedOperations = await database.RetentionOperations.Where(operation =>
            operation.ActionId == selectedOperation.ActionId).ToArrayAsync();
        var savedShared = await database.Entries.SingleAsync(candidate => candidate.Id == sharedEntry.Id);
        Assert(groupedOperations.Length == 2 && groupedOperations.All(operation => operation.State == "completed") &&
            groupedOperations.Select(operation => operation.BindingId).Distinct().Count() == 2 &&
            await database.History.CountAsync(history => groupedOperations.Select(operation => operation.Id)
                .Contains(history.Id)) == 2 && savedShared.State == FileState.Reclaimed &&
            !savedShared.JellyfinItemId.HasValue && !nativeItems.ContainsKey(sharedMovie.Id),
            "Shared-path reclamation persists one physical action with per-entry bindings and history");
    }

    await VerifyReacquiredMediaStartsFreshAsync(services, databasePath, clock, sharedEntry, userId, libraryId, nativeItems);

    var before = await SeedRecoveryFixtureAsync(databasePath, libraryPath, storage, clock, nativeItems,
        userId, libraryId, 900101, "before-unlink", RetentionOperationStatesForTest.Prepared, keep: false);
    var beforeResult = (await executor.RecoverAsync(default)).Single(result => result.OperationId == before.OperationId);
    Assert(beforeResult.State == "completed" && !File.Exists(before.MediaPath) && File.Exists(before.SidecarPath),
        "Restart recovery revalidates and completes an operation interrupted before unlink");

    var after = await SeedRecoveryFixtureAsync(databasePath, libraryPath, storage, clock, nativeItems,
        userId, libraryId, 900102, "after-unlink", RetentionOperationStatesForTest.Unlinked, keep: false);
    File.Delete(after.MediaPath);
    Guid afterItemId;
    await using (var database = new ModDbContext(databasePath))
        afterItemId = (await database.RetentionOperations.AsNoTracking().SingleAsync(operation => operation.Id == after.OperationId)).JellyfinItemId;
    var afterItem = nativeItems[afterItemId];
    var afterResult = (await executor.RecoverAsync(default)).Single(result => result.OperationId == after.OperationId);
    Assert(afterResult.State == "completed" && File.Exists(after.SidecarPath),
        "Restart recovery completes catalog state when the exact file was already unlinked");
    Assert(!nativeItems.ContainsKey(afterItemId) && afterResult.Reason == "reclaimed",
        $"Recovery after the unlink also removes the stale native item (whole-review c1f5): present={nativeItems.ContainsKey(afterItemId)}, " +
        $"reason={afterResult.Reason}");

    // Whole-review c1f6: a native cleanup left to retry, then the title is reacquired at its old path and Jellyfin gives it
    // the same item id. The retry must not remove the new item; the obsolete cleanup is retired.
    await File.WriteAllBytesAsync(after.MediaPath, new byte[1536]);
    nativeItems[afterItemId] = afterItem;
    Guid reacquiredBinding;
    await using (var database = new ModDbContext(databasePath))
    {
        var operation = await database.RetentionOperations.SingleAsync(candidate => candidate.Id == after.OperationId);
        operation.Reason = "reclaimed_native_cleanup_failed";
        operation.Error = "fixture: Jellyfin was busy";
        var binding = new EntryBinding
        {
            EntryId = operation.EntryId!.Value, JellyfinItemId = afterItemId, TargetLibraryId = operation.TargetLibraryId,
            VersionGroupId = afterItemId, MediaPath = after.MediaPath, StorageIdentity = storage.Capture(after.MediaPath),
            FileFingerprint = StoredFingerprint(after.MediaPath)
        };
        reacquiredBinding = binding.Id;
        database.EntryBindings.Add(binding);
        await database.SaveChangesAsync();
    }

    await executor.RetryNativeCleanupAsync(default);
    await using (var database = new ModDbContext(databasePath))
    {
        var operation = await database.RetentionOperations.AsNoTracking().SingleAsync(candidate => candidate.Id == after.OperationId);
        Assert(nativeItems.ContainsKey(afterItemId) && operation.Reason == "reclaimed",
            $"A delayed native cleanup never removes a reacquired item and is retired (whole-review c1f6): present={nativeItems.ContainsKey(afterItemId)}, " +
            $"reason={operation.Reason}");
        await database.EntryBindings.Where(binding => binding.Id == reacquiredBinding).ExecuteDeleteAsync();
    }

    nativeItems.Remove(afterItemId);
    File.Delete(after.MediaPath);

    Assert((await executor.RecoverAsync(default)).Count == 0,
        "Completed recovery is idempotent and leaves no interrupted operation");
    await using (var database = new ModDbContext(databasePath))
    {
        Assert(await database.History.CountAsync(history =>
                history.Id == before.OperationId || history.Id == after.OperationId) == 2,
            "Repeated recovery writes exactly one reclaimed history event per operation");
    }

    var cancellationFirst = await SeedRecoveryFixtureAsync(databasePath, libraryPath, storage, clock, nativeItems,
        userId, libraryId, 900106, "cancel-first", RetentionOperationStatesForTest.Prepared, keep: false);
    var cancellationSecond = await SeedRecoveryFixtureAsync(databasePath, libraryPath, storage, clock, nativeItems,
        userId, libraryId, 900107, "cancel-second", RetentionOperationStatesForTest.Prepared, keep: false);
    using (var cancellation = new CancellationTokenSource())
    {
        var cancelled = false;
        try
        {
            await services.GetRequiredService<RetentionRunner>().RunAsync(
                new InlineProgress(value =>
                {
                    if (value > 0) cancellation.Cancel();
                }), cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        Assert(cancelled && File.Exists(cancellationFirst.MediaPath) != File.Exists(cancellationSecond.MediaPath),
            "Cancellation is honored between exact physical operations and leaves the next file untouched");
    }
    await using (var database = new ModDbContext(databasePath))
    {
        var cancelledRun = await database.RetentionRuns.OrderByDescending(run => run.StartedAt)
            .ThenByDescending(run => run.Id).FirstAsync();
        Assert(cancelledRun.Status == "cancelled" && cancelledRun.Interrupted == 1,
            "The interrupted batch persists its cancellation and completed recovery count");
    }
    var cancellationRecovery = await executor.RecoverAsync(default);
    Assert(cancellationRecovery.Count(result => result.OperationId == cancellationFirst.OperationId ||
        result.OperationId == cancellationSecond.OperationId) == 1,
        "Restart recovery finishes only the physical operation left by cancellation");

    var replaced = await SeedRecoveryFixtureAsync(databasePath, libraryPath, storage, clock, nativeItems,
        userId, libraryId, 900103, "replaced", RetentionOperationStatesForTest.Prepared, keep: false);
    var replacement = replaced.MediaPath + ".replacement";
    await File.WriteAllBytesAsync(replacement, new byte[1536]);
    File.Delete(replaced.MediaPath);
    File.Move(replacement, replaced.MediaPath);
    var replacedResult = (await executor.RecoverAsync(default)).Single(result => result.OperationId == replaced.OperationId);
    Assert(replacedResult.State == "failed" && replacedResult.Reason == "media_identity_changed" &&
        File.Exists(replaced.MediaPath),
        "Recovery never unlinks a path whose inode changed after intent was persisted");

    var kept = await SeedRecoveryFixtureAsync(databasePath, libraryPath, storage, clock, nativeItems,
        userId, libraryId, 900104, "kept", RetentionOperationStatesForTest.Prepared, keep: true);
    var keptResult = (await executor.RecoverAsync(default)).Single(result => result.OperationId == kept.OperationId);
    Assert(keptResult.State == "blocked" && keptResult.Reason == "kept" && File.Exists(kept.MediaPath),
        "Keep received before unlink wins during recovery revalidation");

    var disabled = await SeedRecoveryFixtureAsync(databasePath, libraryPath, storage, clock, nativeItems,
        userId, libraryId, 900105, "disabled", RetentionOperationStatesForTest.Prepared, keep: false);
    settings.RetentionEnabled = false;
    clock.Advance(TimeSpan.FromSeconds(1));
    var beforeDisabledRunId = await LatestRunIdAsync(http);
    using var disabledRun = await http.PostAsync("/JellyfinMod/Retention/Run", null);
    using var disabledRunJson = await WaitForRunAsync(http, beforeDisabledRunId);
    Assert(disabledRun.StatusCode == HttpStatusCode.Accepted &&
        disabledRunJson.RootElement.GetProperty("status").GetString() == "disabled" &&
        File.Exists(disabled.MediaPath),
        "A disabled manual run records its status and changes no media");

    // The disabled batch still recovers open operations first; revalidation blocks the prepared one.
    await using (var database = new ModDbContext(databasePath))
    {
        var disabledOperation = await database.RetentionOperations.SingleAsync(operation => operation.Id == disabled.OperationId);
        Assert(disabledOperation.State == "blocked" && disabledOperation.Reason == "retention_disabled" &&
            File.Exists(disabled.MediaPath), "Disabling retention before unlink wins during recovery revalidation");
    }
    Console.WriteLine("PASS: recoverable exact-file reclamation, history and physical-space accounting");
}

static async Task<RecoveryFixture> SeedRecoveryFixtureAsync(
    string databasePath,
    string libraryPath,
    MediaStorageIdentity storage,
    FixedTimeProvider clock,
    IDictionary<Guid, BaseItem> nativeItems,
    Guid userId,
    Guid libraryId,
    int tmdbId,
    string name,
    string state,
    bool keep)
{
    var mediaPath = Path.Combine(libraryPath, name + ".mkv");
    var sidecarPath = Path.Combine(libraryPath, name + ".nfo");
    await File.WriteAllBytesAsync(mediaPath, new byte[1536]);
    await File.WriteAllTextAsync(sidecarPath, "sidecar survives");
    var inspector = new UnixFileInspector();
    Assert(inspector.TryInspect(mediaPath, out var observed), "Recovery fixture has Linux inode evidence");
    var movie = new Movie { Id = Guid.NewGuid(), Name = name, Path = mediaPath };
    nativeItems[movie.Id] = movie;
    var entry = new Entry
    {
        Id = Guid.NewGuid(), MediaType = "movie", TmdbId = tmdbId, Title = name,
        State = FileState.OnDisk, TargetLibraryId = libraryId,
        JellyfinItemId = movie.Id, RetentionPolicy = keep ? RetentionPolicy.Never : RetentionPolicy.Inherit
    };
    var binding = new EntryBinding
    {
        Id = Guid.NewGuid(), EntryId = entry.Id, JellyfinItemId = movie.Id,
        TargetLibraryId = entry.TargetLibraryId!.Value, VersionGroupId = movie.Id, MediaPath = mediaPath,
        StorageIdentity = storage.Capture(mediaPath), FileFingerprint = StoredFingerprint(mediaPath)
    };
    var operationId = Guid.NewGuid();
    var operation = new RetentionOperation
    {
        Id = operationId, ActionId = operationId, BindingId = binding.Id, EntryId = entry.Id, JellyfinItemId = movie.Id,
        TargetLibraryId = binding.TargetLibraryId, PolicyVersion = 1, MediaPath = observed.CanonicalPath,
        StorageIdentity = binding.StorageIdentity!, PhysicalIdentity = observed.PhysicalIdentity,
        LogicalBytes = checked((long)observed.LogicalBytes), HardlinkCountBefore = observed.HardlinkCount,
        State = state, Reason = state == RetentionOperationStatesForTest.Unlinked ? "unlinked" : "eligible",
        PreparedAt = clock.GetUtcNow().UtcDateTime.AddMinutes(-1),
        UnlinkedAt = state == RetentionOperationStatesForTest.Unlinked
            ? clock.GetUtcNow().UtcDateTime.AddSeconds(-1)
            : null
    };
    await using var database = new ModDbContext(databasePath);
    database.Entries.Add(entry);
    database.EntryBindings.Add(binding);
    database.CompletionObservations.Add(new CompletionObservation
    {
        EntryId = entry.Id, TargetId = entry.Id, UserId = userId,
        JellyfinItemId = movie.Id, EvidenceAvailable = true, Played = true,
        CompletedAt = clock.GetUtcNow().UtcDateTime.AddDays(-3),
        LastPlayedAt = clock.GetUtcNow().UtcDateTime.AddDays(-3),
        ObservedAt = clock.GetUtcNow().UtcDateTime.AddDays(-3)
    });
    // A prepared operation implies the target was already tracked and due (P3.T7 floors grace at the
    // target's first evaluation): record that earlier evaluation, scheduled and announced under the operation's policy.
    var seededAt = clock.GetUtcNow().UtcDateTime;
    database.RetentionEvaluations.Add(new RetentionEvaluation
    {
        EntryId = entry.Id, TargetId = entry.Id, State = "scheduled", Reason = "completion_policy_satisfied",
        PolicyVersion = operation.PolicyVersion, EvaluatedAt = seededAt.AddDays(-3), BaselineAt = seededAt.AddDays(-3),
        CompletionBasisAt = seededAt.AddDays(-3), EligibleAt = seededAt.AddDays(-3), Deadline = seededAt.AddDays(-2),
        AnnouncedDeadline = seededAt.AddDays(-2)
    });
    database.RetentionOperations.Add(operation);
    await database.SaveChangesAsync();
    return new(operation.Id, mediaPath, sidecarPath);
}

// V1 (review of 9c10b63): Remove this version deletes exactly the file the administrator chose, never a replacement at its
// path, a member of a group that is not one title, or a copy while Jellyfin plays another the plugin has not bound; and a
// copy reclaimed first leaves its sibling the completion that scheduled them both (decision 1).
static async Task VerifyVersionRemovalAsync(
    IServiceProvider services,
    string databasePath,
    string libraryPath,
    MediaStorageIdentity storage,
    FixedTimeProvider clock,
    PluginConfiguration settings,
    IDictionary<Guid, BaseItem> nativeItems,
    Guid userId,
    Guid libraryId,
    Dictionary<Guid, Guid[]> localVersionIds,
    Dictionary<Guid, MediaBrowser.Controller.Entities.Video[]> linkedVersions,
    Dictionary<Guid, UserItemData> liveStates,
    Dictionary<Guid, int> retrieveFailures)
{
    settings.RetentionEnabled = true;
    var policy = await services.GetRequiredService<RetentionPolicyService>().SyncAsync(settings, default);
    clock.Advance(TimeSpan.FromDays(2));
    var inspector = new UnixFileInspector();

    // A movie folder of files; the first is the main item, the rest are its file versions. `bound` says which are bound.
    async Task<(Guid EntryId, Movie[] Items, Guid?[] Bindings)> TitleAsync(string name, int tmdbId, params bool[] bound)
    {
        var entryId = Guid.NewGuid();
        var movies = new Movie[bound.Length];
        for (var index = 0; index < bound.Length; index++)
        {
            var path = Path.Combine(libraryPath, $"{name} - {index + 1}.mkv");
            await File.WriteAllBytesAsync(path, new byte[2048 + index]);
            movies[index] = new Movie { Id = Guid.NewGuid(), Name = name, Path = path };
            movies[index].ProviderIds["Tmdb"] = tmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            nativeItems[movies[index].Id] = movies[index];
        }

        movies[0].LocalAlternateVersions = movies.Skip(1).Select(movie => movie.Path).ToArray();
        localVersionIds[movies[0].Id] = movies.Skip(1).Select(movie => movie.Id).ToArray();
        foreach (var extra in movies.Skip(1)) extra.PrimaryVersionId = movies[0].Id;
        var bindings = new Guid?[bound.Length];
        await using var database = new ModDbContext(databasePath);
        database.Entries.Add(new Entry
        {
            Id = entryId, MediaType = "movie", TmdbId = tmdbId, Title = name, State = FileState.OnDisk, TargetLibraryId = libraryId,
            JellyfinItemId = movies[0].Id, Monitored = true
        });
        for (var index = 0; index < bound.Length; index++)
        {
            if (!bound[index]) continue;
            Assert(inspector.TryInspect(movies[index].Path, out var observed), "Version fixture has Linux inode evidence");
            var binding = new EntryBinding
            {
                EntryId = entryId, JellyfinItemId = movies[index].Id, TargetLibraryId = libraryId, VersionGroupId = movies[0].Id,
                OwnerItemId = index == 0 ? null : movies[0].Id, MediaPath = movies[index].Path,
                StorageIdentity = storage.Capture(movies[index].Path), FileFingerprint = observed.FileFingerprint
            };
            database.EntryBindings.Add(binding);
            bindings[index] = binding.Id;
        }

        await database.SaveChangesAsync();
        return (entryId, movies, bindings);
    }

    var executor = services.GetRequiredService<RetentionExecutor>();

    // P1-2: another file was put at the bound path since reconciliation: it is not the version that was chosen.
    var replaced = await TitleAsync("v1-replaced", 900301, true, true);
    File.Delete(replaced.Items[1].Path);
    await File.WriteAllBytesAsync(replaced.Items[1].Path, new byte[4096]);
    var replacedBytes = await File.ReadAllBytesAsync(replaced.Items[1].Path);
    var replacedResult = await executor.RemoveVersionAsync(replaced.EntryId, replaced.Bindings[1]!.Value, default);
    Assert(replacedResult.State != "completed" && replacedResult.Reason == "media_identity_changed" &&
        (await File.ReadAllBytesAsync(replaced.Items[1].Path)).SequenceEqual(replacedBytes),
        $"Remove refuses a file that replaced the bound version at its path: {replacedResult.State}/{replacedResult.Reason}");

    // P1-1: a merged version with another TMDB id is not this title; the group is refused as a whole.
    var conflict = await TitleAsync("v1-conflict", 900302, true);
    var foreign = new Movie { Id = Guid.NewGuid(), Name = "v1-foreign", Path = Path.Combine(libraryPath, "v1-foreign.mkv"),
        PrimaryVersionId = conflict.Items[0].Id };
    foreign.ProviderIds["Tmdb"] = "900399";
    await File.WriteAllBytesAsync(foreign.Path, new byte[3000]);
    nativeItems[foreign.Id] = foreign;
    linkedVersions[conflict.Items[0].Id] = [foreign];
    Guid foreignBinding;
    await using (var database = new ModDbContext(databasePath))
    {
        Assert(inspector.TryInspect(foreign.Path, out var observed), "Merged fixture has Linux inode evidence");
        var binding = new EntryBinding
        {
            EntryId = conflict.EntryId, JellyfinItemId = foreign.Id, TargetLibraryId = libraryId, VersionGroupId = conflict.Items[0].Id,
            OwnerItemId = conflict.Items[0].Id, MediaPath = foreign.Path, StorageIdentity = storage.Capture(foreign.Path),
            FileFingerprint = observed.FileFingerprint
        };
        database.EntryBindings.Add(binding);
        await database.SaveChangesAsync();
        foreignBinding = binding.Id;
    }

    var conflictResult = await executor.RemoveVersionAsync(conflict.EntryId, foreignBinding, default);
    Assert(conflictResult.State != "completed" && conflictResult.Reason == "version_identity_conflict" && File.Exists(foreign.Path),
        $"Remove refuses a member of a group that is not one title: {conflictResult.State}/{conflictResult.Reason}");

    // P2-8: Jellyfin plays a copy the plugin has not bound, so this bound copy is not known to be the last one.
    var untracked = await TitleAsync("v1-untracked", 900303, true, false);
    var untrackedResult = await executor.RemoveVersionAsync(untracked.EntryId, untracked.Bindings[0]!.Value, default);
    Assert(untrackedResult.State != "completed" && untrackedResult.Reason == "versions_untracked" &&
        File.Exists(untracked.Items[0].Path) && File.Exists(untracked.Items[1].Path),
        $"Remove waits while a copy Jellyfin plays is not bound: {untrackedResult.State}/{untrackedResult.Reason}");

    // Decision 3: exactly one file goes; the other version stays and the title stays on disk and monitored.
    var removable = await TitleAsync("v1-removable", 900304, true, true);
    var removed = await executor.RemoveVersionAsync(removable.EntryId, removable.Bindings[1]!.Value, default);
    await using (var database = new ModDbContext(databasePath))
    {
        var entry = await database.Entries.AsNoTracking().SingleAsync(value => value.Id == removable.EntryId);
        Assert(removed.State == "completed" && !File.Exists(removable.Items[1].Path) && File.Exists(removable.Items[0].Path) &&
            entry.State == FileState.OnDisk && entry.Monitored &&
            await database.History.AnyAsync(value => value.EntryId == removable.EntryId && value.EventType == "version_removed"),
            $"Remove this version deletes exactly one file and keeps the title: {removed.State}/{removed.Reason}");
    }

    // Astra review, finding 3: a version an administrator removed is this server's own quarantine entry, so the purge deletes it
    // a week later. The quarantine stamps are real time and this clock is not, so it moves past them for the purge and back.
    var removedEntry = Directory.GetFiles(Path.Combine(Path.GetDirectoryName(removable.Items[1].Path)!, UnixFileInspector.QuarantineFolderName),
        "*-" + Path.GetFileName(removable.Items[1].Path)).Single();
    var clockBefore = clock.GetUtcNow().UtcDateTime;
    clock.Advance(DateTime.UtcNow - clockBefore + TimeSpan.FromDays(8));
    var removedPurge = await executor.PurgeQuarantineAsync(default);
    clock.Advance(clockBefore - clock.GetUtcNow().UtcDateTime);
    Assert(removedPurge.Purged >= 1 && removedPurge.Failed == 0 && !File.Exists(removedEntry),
        $"A removed version's quarantine entry is purged a week later as this server's own: {removedPurge}");

    // Astra re-review, P1 4: the purge deletes only the very entry a removal recorded. A second entry of the same file, with the
    // same name in the same library's quarantine (the file re-imported from a surviving seeding hardlink and removed again, here or
    // by another server sharing the media), is another move, which this removal never made. Before, it matched by identity, name
    // and location alone and was deleted too.
    var shared = await TitleAsync("v1-shared-entry", 900391, true, true);
    var sharedRemoved = await executor.RemoveVersionAsync(shared.EntryId, shared.Bindings[1]!.Value, default);
    Assert(sharedRemoved.State == "completed", $"The version is removed into the quarantine: {sharedRemoved.State}/{sharedRemoved.Reason}");
    var quarantineFolder = Path.Combine(Path.GetDirectoryName(shared.Items[1].Path)!, UnixFileInspector.QuarantineFolderName);
    var ownEntry = Directory.GetFiles(quarantineFolder, "*-" + Path.GetFileName(shared.Items[1].Path)).Single();
    var ownName = Path.GetFileName(ownEntry);
    // The same sealed name with another unique part (the 12 hex digits after the time), as another move of the same file names it.
    var otherEntry = Path.Combine(quarantineFolder, ownName[..17] + (ownName[17] == '0' ? "1" : "0") + new string('0', 11) + ownName[29..]);
    Assert(NativeTestMethods.Link(ownEntry, otherEntry) == 0, "A second quarantine entry of the same file is made");
    // An entry a removal recorded before entry ids existed is never claimed: left and reported, not purged.
    var legacy = await TitleAsync("v1-legacy-entry", 900392, true, true);
    var legacyRemoved = await executor.RemoveVersionAsync(legacy.EntryId, legacy.Bindings[1]!.Value, default);
    Assert(legacyRemoved.State == "completed", $"The legacy version is removed into the quarantine: {legacyRemoved.State}/{legacyRemoved.Reason}");
    var legacyEntry = Directory.GetFiles(quarantineFolder, "*-" + Path.GetFileName(legacy.Items[1].Path)).Single();
    // Held outside the quarantine while the first purge runs, which checks the second entry before anything needs the new column.
    var legacyHeld = Path.Combine(libraryPath, ".legacy-entry-held");
    File.Move(legacyEntry, legacyHeld);
    var clockBeforeShared = clock.GetUtcNow().UtcDateTime;
    clock.Advance(DateTime.UtcNow - clockBeforeShared + TimeSpan.FromDays(8));
    QuarantinePurge sharedPurge;
    try
    {
        var otherPurge = await executor.PurgeQuarantineAsync(default);
        Assert(File.Exists(otherEntry) && !File.Exists(ownEntry) && otherPurge.Left >= 1,
            $"Only the entry the removal recorded is purged; the second entry of the same file stays: {otherPurge}");
        await using (var database = new ModDbContext(databasePath))
            Assert(await database.Database.ExecuteSqlRawAsync("UPDATE RetentionOperations SET QuarantineEntryId = NULL WHERE upper(BindingId) = upper({0})",
                legacy.Bindings[1]!.Value.ToString()) == 1, "The legacy removal's operation is made one recorded before entry ids");
        File.Move(legacyHeld, legacyEntry);
        sharedPurge = await executor.PurgeQuarantineAsync(default);
    }
    finally
    {
        clock.Advance(clockBeforeShared - clock.GetUtcNow().UtcDateTime);
    }

    Assert(File.Exists(legacyEntry) && File.Exists(otherEntry) && sharedPurge.Left >= 2 && sharedPurge.Failed == 0,
        $"An entry whose removal recorded no entry id is left and reported, as is the other server's: {sharedPurge}");
    File.Delete(otherEntry);
    File.Delete(legacyEntry);

    // Names the file as the page listed it: its bound path and recorded content, and whether another copy stays.
    async Task<RetentionExecutionResult> DeleteNowAsync(Guid entryId, Guid bindingId)
    {
        await using var database = new ModDbContext(databasePath);
        var listed = await database.EntryBindings.AsNoTracking().SingleAsync(value => value.Id == bindingId);
        var last = await database.EntryBindings.CountAsync(value => value.EntryId == entryId) == 1;
        var confirmed = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(listed.MediaPath + "\0" + listed.FileFingerprint))) + (last ? ".last." : ".more.");
        return (await executor.DeleteVersionsAsync(entryId, [(bindingId, confirmed)], default)).Single();
    }

    // The Free Up Space page deletes at once (user, 2026-12-22): the same guarded removal, then only the entry it just made. An older
    // entry of a file with the very same name, another title's held entry and the sidecars beside the file are not touched.
    var sameName = Path.Combine(libraryPath, "v1-now - 2.mkv");
    await File.WriteAllBytesAsync(sameName, new byte[1500]);
    Assert(inspector.TryInspect(sameName, out var sameNameSeen) &&
        inspector.QuarantinePinned(sameNameSeen.CanonicalPath, Path.GetDirectoryName(sameNameSeen.CanonicalPath)!, sameNameSeen.WriteStamp).Removed,
        "An older file of the same name is quarantined");
    var heldTitle = await TitleAsync("v1-now-held", 900394, true, true);
    var heldResult = await executor.RemoveVersionAsync(heldTitle.EntryId, heldTitle.Bindings[1]!.Value, default);
    var olderEntries = Directory.GetFiles(quarantineFolder);
    Assert(heldResult is { State: "completed", Deleted: false, PhysicalBytesReleased: null } &&
        olderEntries.Any(entry => entry.EndsWith("-" + Path.GetFileName(heldTitle.Items[1].Path), StringComparison.Ordinal)),
        $"Without the flag the file still waits in the quarantine: {heldResult}");
    var atOnce = await TitleAsync("v1-now", 900393, true, true, true, true);
    var sidecars = new[] { ".nfo", "-poster.jpg", ".en.srt" }.Select(suffix => Path.Combine(libraryPath, "v1-now - 2" + suffix)).ToArray();
    foreach (var sidecar in sidecars) await File.WriteAllTextAsync(sidecar, "kept " + sidecar);
    var nowResult = await DeleteNowAsync(atOnce.EntryId, atOnce.Bindings[1]!.Value);
    await using (var database = new ModDbContext(databasePath))
    {
        var recorded = await database.RetentionOperations.AsNoTracking().SingleAsync(value => value.Id == nowResult.OperationId);
        var history = await database.History.AsNoTracking().SingleAsync(value => value.Id == nowResult.OperationId);
        Assert(nowResult is { State: "completed", Deleted: true, PhysicalBytesReleased: 2049 } && !File.Exists(atOnce.Items[1].Path) &&
            recorded.PhysicalBytesReleased == 2049 && history.Data!.Contains("\"physicalBytesReleased\":2049", StringComparison.Ordinal) &&
            Directory.GetFiles(quarantineFolder).Order(StringComparer.Ordinal).SequenceEqual(olderEntries.Order(StringComparer.Ordinal)) &&
            Directory.GetFileSystemEntries(Path.Combine(quarantineFolder, ".purging")).Length == 0,
            $"Deleting at once deletes exactly the entry the removal made and records what it freed: {nowResult}");
        Assert(sidecars.All(sidecar => File.ReadAllText(sidecar) == "kept " + sidecar) && File.Exists(atOnce.Items[0].Path) && File.Exists(atOnce.Items[2].Path),
            "The sidecars and the other versions stay");
    }

    // A file with another hardlink frees nothing, and that link stays.
    var seedingLink = Path.Combine(libraryPath, ".v1-now-seeding");
    Assert(NativeTestMethods.Link(atOnce.Items[2].Path, seedingLink) == 0, "The third version gets a second hardlink");
    var linkedResult = await DeleteNowAsync(atOnce.EntryId, atOnce.Bindings[2]!.Value);
    Assert(linkedResult is { State: "completed", Deleted: true, PhysicalBytesReleased: 0 } && !File.Exists(atOnce.Items[2].Path) &&
        new FileInfo(seedingLink).Length == 2050 && Directory.GetFiles(quarantineFolder).Length == olderEntries.Length,
        $"Deleting a hardlinked file at once frees nothing and keeps its other link: {linkedResult}");
    File.Delete(seedingLink);

    // A refusal is the same with the flag: nothing is moved or deleted.
    var refusedNow = await DeleteNowAsync(conflict.EntryId, foreignBinding);
    Assert(refusedNow is { State: not "completed", Deleted: false } && File.Exists(foreign.Path),
        $"The flag loosens no check: {refusedNow.State}/{refusedNow.Reason}");

    // The delete fails after the move (a file stands where the private purge folder goes): the removal stands, the file waits like any
    // other, and the weekly purge deletes it.
    Directory.Delete(Path.Combine(quarantineFolder, ".purging"));
    await File.WriteAllTextAsync(Path.Combine(quarantineFolder, ".purging"), "in the way");
    var fallback = await DeleteNowAsync(atOnce.EntryId, atOnce.Bindings[3]!.Value);
    var waiting = Directory.GetFiles(quarantineFolder, "*-" + Path.GetFileName(atOnce.Items[3].Path)).SingleOrDefault();
    Assert(fallback is { State: "completed", Deleted: false, PhysicalBytesReleased: null } && !File.Exists(atOnce.Items[3].Path) &&
        waiting is not null && new FileInfo(waiting).Length == 2051, $"A delete that fails leaves the file in the quarantine and says so: {fallback}");
    File.Delete(Path.Combine(quarantineFolder, ".purging"));
    // An entry that its owner check does not claim, and an id nobody recorded, are left where they are.
    var waitingId = Path.GetFileName(waiting!)[..29];
    var canonicalLibrary = Path.GetDirectoryName(sameNameSeen.CanonicalPath)!;
    Assert(inspector.PurgeQuarantineEntry(canonicalLibrary, waitingId, (_, _, _) => false) is null &&
        inspector.PurgeQuarantineEntry(canonicalLibrary, UnixFileInspector.NewQuarantineEntryId(), (_, _, _) => true) is null &&
        inspector.PurgeQuarantineEntry(canonicalLibrary, "..", (_, _, _) => true) is null && File.Exists(waiting),
        "An unclaimed entry goes back to the quarantine and an unknown id deletes nothing");
    var clockBeforeNow = clock.GetUtcNow().UtcDateTime;
    clock.Advance(DateTime.UtcNow - clockBeforeNow + TimeSpan.FromDays(8));
    var laterPurge = await executor.PurgeQuarantineAsync(default);
    clock.Advance(clockBeforeNow - clock.GetUtcNow().UtcDateTime);
    var older = Directory.GetFiles(quarantineFolder);
    Assert(!File.Exists(waiting) && laterPurge.Failed == 0 && older.Length == 1 && new FileInfo(older[0]).Length == 1500,
        $"The weekly purge deletes the file that could not be deleted at once, and leaves the entry nobody recorded: {laterPurge}");
    File.Delete(older[0]);
    foreach (var sidecar in sidecars) File.Delete(sidecar);

    // P2-4: the watched 720p is reclaimed first; the 1080p, whose played flag Jellyfin copied without a date, keeps the
    // completion that scheduled both and goes with it.
    var together = await TitleAsync("v1-together", 900305, true, true);
    var completedAt = clock.GetUtcNow().UtcDateTime.AddHours(-25);
    await using (var database = new ModDbContext(databasePath))
    {
        database.CompletionObservations.Add(new CompletionObservation
        {
            // As seen live: Jellyfin 12's event for the copy it marked played is the last one read, so the observation names
            // the 1080p, not the 720p that was actually finished.
            EntryId = together.EntryId, TargetId = together.EntryId, UserId = userId, JellyfinItemId = together.Items[0].Id,
            EvidenceAvailable = true, Played = true, CompletedAt = completedAt, LastPlayedAt = completedAt, ObservedAt = completedAt,
            SourceReason = "TogglePlayed"
        });
        var seededAt = clock.GetUtcNow().UtcDateTime;
        database.RetentionEvaluations.Add(new RetentionEvaluation
        {
            EntryId = together.EntryId, TargetId = together.EntryId, State = "scheduled", Reason = "completion_policy_satisfied",
            PolicyVersion = policy.Version, EvaluatedAt = seededAt.AddDays(-3), BaselineAt = seededAt.AddDays(-3),
            CompletionBasisAt = completedAt, EligibleAt = completedAt, Deadline = completedAt, AnnouncedDeadline = completedAt
        });
        await database.SaveChangesAsync();
    }

    liveStates[together.Items[1].Id] = new UserItemData { Key = "v1-720", Played = true, LastPlayedDate = completedAt };
    liveStates[together.Items[0].Id] = new UserItemData { Key = "v1-1080", Played = true };
    var first = await executor.ReclaimAsync(together.Bindings[1]!.Value, default);
    Assert(first.State == "completed" && !File.Exists(together.Items[1].Path), $"The watched 720p is reclaimed: {first.State}/{first.Reason}");
    var second = await executor.ReclaimAsync(together.Bindings[0]!.Value, default);
    Assert(second.State == "completed" && !File.Exists(together.Items[0].Path),
        $"The 1080p keeps the completion that scheduled both and goes with it: {second.State}/{second.Reason}");

    // A two-copy title finished by this user, scheduled and due: the 720p played to the end and dated, the 1080p marked played
    // by Jellyfin without a date. `completedAt` is the stored start of the completed state, `lastPlayedAt` Jellyfin's date.
    async Task ScheduleAsync((Guid EntryId, Movie[] Items, Guid?[] Bindings) title, DateTime completedAt, DateTime lastPlayedAt,
        DateTime baselineAt)
    {
        await using var database = new ModDbContext(databasePath);
        database.CompletionObservations.Add(new CompletionObservation
        {
            EntryId = title.EntryId, TargetId = title.EntryId, UserId = userId, JellyfinItemId = title.Items[0].Id,
            EvidenceAvailable = true, Played = true, CompletedAt = completedAt, LastPlayedAt = lastPlayedAt, ObservedAt = lastPlayedAt,
            SourceReason = "PlaybackFinished"
        });
        var basis = completedAt >= baselineAt ? completedAt : lastPlayedAt;
        database.RetentionEvaluations.Add(new RetentionEvaluation
        {
            EntryId = title.EntryId, TargetId = title.EntryId, State = "scheduled", Reason = "completion_policy_satisfied",
            PolicyVersion = policy.Version, EvaluatedAt = baselineAt, BaselineAt = baselineAt,
            CompletionBasisAt = basis, EligibleAt = basis, Deadline = basis, AnnouncedDeadline = basis
        });
        await database.SaveChangesAsync();
        liveStates[title.Items[1].Id] = new UserItemData { Key = title.Items[1].Id.ToString("N"), Played = true, LastPlayedDate = lastPlayedAt };
        liveStates[title.Items[0].Id] = new UserItemData { Key = title.Items[0].Id.ToString("N"), Played = true };
    }

    // Review P2-11: the completion's stored start predates the target's floor, but Jellyfin's last-played date is after it, so
    // the evaluator counts the watch (from that date). Carried to the 1080p after the 720p goes, the last check counts it the
    // same way, and the copies still expire together.
    var fresher = await TitleAsync("v1-fresher", 900306, true, true);
    var now = clock.GetUtcNow().UtcDateTime;
    await ScheduleAsync(fresher, now.AddHours(-50), now.AddHours(-30), now.AddHours(-40));
    var fresherFirst = await executor.ReclaimAsync(fresher.Bindings[1]!.Value, default);
    var fresherSecond = await executor.ReclaimAsync(fresher.Bindings[0]!.Value, default);
    Assert(fresherFirst.State == "completed" && fresherSecond.State == "completed" && !File.Exists(fresher.Items[0].Path),
        $"A carried completion counts at the last check exactly as the evaluator counts it, by a last-played date after the floor: " +
        $"{fresherFirst.State}/{fresherFirst.Reason}, then {fresherSecond.State}/{fresherSecond.Reason}");

    // Review P1-10: after the 720p goes, the 1080p is marked unwatched and its event is late. The last check sees it unwatched
    // and refuses; it must also end the carried completion, so that an NFO or Trakt import marking it played without a date,
    // read when the late events are, does not bring back the old completion and its deadline.
    var revoked = await TitleAsync("v1-revoked", 900307, true, true);
    await ScheduleAsync(revoked, now.AddHours(-25), now.AddHours(-25), now.AddDays(-3));
    var revokedFirst = await executor.ReclaimAsync(revoked.Bindings[1]!.Value, default);
    Assert(revokedFirst.State == "completed", $"The watched 720p is reclaimed: {revokedFirst.State}/{revokedFirst.Reason}");
    liveStates[revoked.Items[0].Id] = new UserItemData { Key = "v1-revoked-unwatched", Played = false };
    var whileUnwatched = await executor.ReclaimAsync(revoked.Bindings[0]!.Value, default);
    Assert(whileUnwatched.State != "completed" && File.Exists(revoked.Items[0].Path),
        $"The 1080p marked unwatched is not reclaimed: {whileUnwatched.State}/{whileUnwatched.Reason}");
    liveStates[revoked.Items[0].Id] = new UserItemData { Key = "v1-revoked-imported", Played = true };
    await services.GetRequiredService<RetentionCompletionService>().RefreshAsync(userId, revoked.Items[0].Id, "Import", default);
    await services.GetRequiredService<RetentionEvaluator>().EvaluateNativeItemAsync(revoked.Items[0].Id, default);
    var afterImport = await executor.ReclaimAsync(revoked.Bindings[0]!.Value, default);
    await using (var database = new ModDbContext(databasePath))
    {
        var observation = await database.CompletionObservations.AsNoTracking().SingleAsync(value => value.TargetId == revoked.EntryId);
        var evaluation = await database.RetentionEvaluations.AsNoTracking().SingleAsync(value => value.TargetId == revoked.EntryId);
        Assert(afterImport.State != "completed" && File.Exists(revoked.Items[0].Path) &&
            observation.SourceReason != "CarriedFromRemovedVersion" && evaluation.State != "scheduled",
            $"An undated played flag after an observed unwatched state does not restore the carried completion: " +
            $"{afterImport.State}/{afterImport.Reason}; observation {observation.SourceReason} completed {observation.CompletedAt:o}; " +
            $"evaluation {evaluation.State}/{evaluation.Reason} deadline {evaluation.Deadline:o}");
    }

    // Re-review P-1b: the title is marked unwatched while Remove this version is about to carry its ordinary completion to the
    // remaining copy, and the read behind that unwatched event fails. The carry must not bring the old date back: after an
    // import marks the remaining copy played without a date, it is not reclaimed on the old completion.
    var interleaved = await TitleAsync("v1-interleaved", 900308, true, true);
    await ScheduleAsync(interleaved, now.AddHours(-25), now.AddHours(-25), now.AddDays(-3));
    liveStates[interleaved.Items[0].Id] = new UserItemData { Key = "v1-interleaved-unwatched-1080", Played = false };
    liveStates[interleaved.Items[1].Id] = new UserItemData { Key = "v1-interleaved-unwatched-720", Played = false };
    retrieveFailures[interleaved.Items[0].Id] = 1;
    retrieveFailures[interleaved.Items[1].Id] = 1;
    try
    {
        await services.GetRequiredService<RetentionCompletionService>().RefreshAsync(userId, interleaved.Items[0].Id, "TogglePlayed", true,
            default);
    }
    catch (InvalidOperationException)
    {
        // The read failed, as injected; the listener logs this and moves on.
    }

    retrieveFailures.Remove(interleaved.Items[0].Id);
    retrieveFailures.Remove(interleaved.Items[1].Id);
    var interleavedRemove = await executor.RemoveVersionAsync(interleaved.EntryId, interleaved.Bindings[1]!.Value, default);
    liveStates[interleaved.Items[0].Id] = new UserItemData { Key = "v1-interleaved-imported", Played = true };
    await services.GetRequiredService<RetentionCompletionService>().RefreshAsync(userId, interleaved.Items[0].Id, "Import", default);
    await services.GetRequiredService<RetentionEvaluator>().EvaluateNativeItemAsync(interleaved.Items[0].Id, default);
    var interleavedReclaim = await executor.ReclaimAsync(interleaved.Bindings[0]!.Value, default);
    await using (var database = new ModDbContext(databasePath))
    {
        var observation = await database.CompletionObservations.AsNoTracking().SingleAsync(value => value.TargetId == interleaved.EntryId);
        var evaluation = await database.RetentionEvaluations.AsNoTracking().SingleAsync(value => value.TargetId == interleaved.EntryId);
        Assert(interleavedRemove.State == "completed" && interleavedReclaim.State != "completed" && File.Exists(interleaved.Items[0].Path) &&
            observation.SourceReason != "CarriedFromRemovedVersion" && evaluation.State != "scheduled",
            $"An unwatched event seen before a removal carries the completion keeps it revoked: remove {interleavedRemove.State}/" +
            $"{interleavedRemove.Reason}, reclaim {interleavedReclaim.State}/{interleavedReclaim.Reason}; observation " +
            $"{observation.SourceReason} completed {observation.CompletedAt:o}; evaluation {evaluation.State}/{evaluation.Reason}");
    }

    settings.RetentionEnabled = false;
    await services.GetRequiredService<RetentionPolicyService>().SyncAsync(settings, default);
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

// The fingerprint reconciliation records for a bound file (RET3-R3), for fixtures that seed bindings directly.
static string? StoredFingerprint(string path) =>
    new UnixFileInspector().TryInspect(path, out var observed) ? observed.FileFingerprint : null;

// P3.T10: removing an entry can never race an unlink, erase the reclaim audit, or drop Keep.
static async Task VerifyRemoveGuardsAsync(
    IServiceProvider services,
    HttpClient http,
    string databasePath,
    string libraryPath,
    MediaStorageIdentity storage,
    FixedTimeProvider clock,
    IDictionary<Guid, BaseItem> nativeItems,
    Guid userId,
    Guid libraryId,
    Guid boundEntryId)
{
    // Still bound to native media: reconciliation would recreate it without its settings.
    using (var bound = await http.DeleteAsync($"/JellyfinMod/Entries/{boundEntryId}"))
        Assert(bound.StatusCode == HttpStatusCode.Conflict,
            $"Removing an entry whose media is still bound is refused: {bound.StatusCode}");

    // An open retention operation on the same entry is reported before the binding check.
    var openOperation = new RetentionOperation
    {
        ActionId = Guid.NewGuid(), BindingId = Guid.NewGuid(), EntryId = boundEntryId, JellyfinItemId = Guid.NewGuid(),
        TargetLibraryId = libraryId, PolicyVersion = 1, MediaPath = "/fixture/t10-open.mkv", StorageIdentity = "fixture",
        PhysicalIdentity = "fixture", LogicalBytes = 1, HardlinkCountBefore = 1,
        State = RetentionOperationStatesForTest.Prepared, Reason = "eligible", PreparedAt = clock.GetUtcNow().UtcDateTime
    };
    await using (var database = new ModDbContext(databasePath))
    {
        database.RetentionOperations.Add(openOperation);
        await database.SaveChangesAsync();
    }

    using (var inProgress = await http.DeleteAsync($"/JellyfinMod/Entries/{boundEntryId}"))
    {
        var body = await inProgress.Content.ReadAsStringAsync();
        Assert(inProgress.StatusCode == HttpStatusCode.Conflict && body.Contains("in progress", StringComparison.Ordinal),
            $"Removing an entry with an open retention operation is refused: {inProgress.StatusCode} {body}");
    }

    await using (var database = new ModDbContext(databasePath))
    {
        database.RetentionOperations.Remove(await database.RetentionOperations.SingleAsync(operation => operation.Id == openOperation.Id));
        await database.SaveChangesAsync();
    }

    // Fully reclaimed: removal is allowed and the reclaim audit survives with a detached entry.
    var reclaimed = await SeedRecoveryFixtureAsync(databasePath, libraryPath, storage, clock, nativeItems,
        userId, libraryId, 900402, "t10-reclaimed", RetentionOperationStatesForTest.Unlinked, keep: false);
    File.Delete(reclaimed.MediaPath);
    var result = (await services.GetRequiredService<RetentionExecutor>().RecoverAsync(default))
        .Single(candidate => candidate.OperationId == reclaimed.OperationId);
    Guid reclaimedEntryId;
    await using (var database = new ModDbContext(databasePath))
    {
        reclaimedEntryId = (await database.RetentionOperations.SingleAsync(operation => operation.Id == reclaimed.OperationId)).EntryId!.Value;
        // A real entry always carries its TMDB snapshot, which is what file-less visibility is checked against.
        (await database.Entries.SingleAsync(entry => entry.Id == reclaimedEntryId)).MetadataJson = JsonSerializer.Serialize(
            new TmdbMetadata("movie", 900402, "t10-reclaimed", null, null, null, null, null, null, false, null, null, [], [], []));
        await database.SaveChangesAsync();
    }
    using (var removed = await http.DeleteAsync($"/JellyfinMod/Entries/{reclaimedEntryId}"))
        Assert(result.State == "completed" && removed.StatusCode == HttpStatusCode.NoContent,
            $"A fully reclaimed entry can be removed: {result.State} {removed.StatusCode}");
    await using (var database = new ModDbContext(databasePath))
    {
        var audit = await database.RetentionOperations.SingleAsync(operation => operation.Id == reclaimed.OperationId);
        Assert(audit.EntryId is null && audit.State == "completed" && audit.LogicalBytes > 0 &&
            !await database.Entries.AnyAsync(entry => entry.Id == reclaimedEntryId),
            "Removing an entry detaches its reclaim operations instead of cascading the audit away");

    }

    File.Delete(reclaimed.SidecarPath);
}

// P3.T9: the runner recovers interrupted work first and records only what it can prove.
static async Task VerifyHonestRecoveryAsync(
    IServiceProvider services,
    string databasePath,
    string libraryPath,
    MediaStorageIdentity storage,
    FixedTimeProvider clock,
    IDictionary<Guid, BaseItem> nativeItems,
    Guid userId,
    Guid libraryId)
{
    Guid deadRunId;
    await using (var database = new ModDbContext(databasePath))
    {
        var dead = new RetentionRun { StartedAt = clock.GetUtcNow().UtcDateTime.AddHours(-1) };
        database.RetentionRuns.Add(dead);
        await database.SaveChangesAsync();
        deadRunId = dead.Id;
    }

    // Unlinked by this plugin before a crash: the preview can no longer call it due, but the run finishes it.
    var unlinked = await SeedRecoveryFixtureAsync(databasePath, libraryPath, storage, clock, nativeItems,
        userId, libraryId, 900301, "t9-unlinked", RetentionOperationStatesForTest.Unlinked, keep: false);
    File.Delete(unlinked.MediaPath);

    // Prepared, then removed by something else: not a reclamation.
    var vanished = await SeedRecoveryFixtureAsync(databasePath, libraryPath, storage, clock, nativeItems,
        userId, libraryId, 900302, "t9-vanished", RetentionOperationStatesForTest.Prepared, keep: false);
    File.Delete(vanished.MediaPath);

    var run = await services.GetRequiredService<RetentionRunner>().RunAsync(new Progress<double>(), default);
    await using (var database = new ModDbContext(databasePath))
    {
        var dead = await database.RetentionRuns.SingleAsync(candidate => candidate.Id == deadRunId);
        Assert(dead.Status == "interrupted" && dead.CompletedAt is not null,
            $"A run left 'running' by a stopped process is marked interrupted: {dead.Status}");

        var completed = await database.RetentionOperations.SingleAsync(operation => operation.Id == unlinked.OperationId);
        var completedEntry = await database.Entries.SingleAsync(entry => entry.Id == completed.EntryId);
        Assert(completed.State == "completed" && completedEntry.State == FileState.Reclaimed &&
            await database.History.CountAsync(history => history.Id == completed.Id && history.EventType == "reclaimed") == 1 &&
            !await database.History.AnyAsync(history => history.EntryId == completed.EntryId && history.EventType == "media_missing"),
            $"The runner completes an unlinked operation with one reclaimed event: {completed.State}/{completedEntry.State}");

        var gone = await database.RetentionOperations.SingleAsync(operation => operation.Id == vanished.OperationId);
        Assert(gone.State == "vanished" && gone.Reason == "media_vanished" && gone.UnlinkedAt is null &&
            !await database.History.AnyAsync(history => history.Id == gone.Id),
            $"A prepared file removed by something else ends vanished, with no reclaimed history: {gone.State}/{gone.Reason}");

        Assert(run.Interrupted == 2 && run.Reclaimed == 1 && run.LogicalBytesUnlinked == completed.LogicalBytes,
            $"Interrupted counts resolved actions and only the proven unlink counts as reclaimed: " +
            $"{run.Interrupted}/{run.Reclaimed}/{run.LogicalBytesUnlinked}");

        foreach (var entryId in new[] { completed.EntryId, gone.EntryId })
            database.Entries.Remove(await database.Entries.SingleAsync(entry => entry.Id == entryId));
        await database.SaveChangesAsync();
    }

    File.Delete(unlinked.SidecarPath);
    File.Delete(vanished.SidecarPath);
}

// P3.T12: the unlink is pinned to the verified file, and a binding added after prepare stops the action.
static async Task VerifyPinnedExecutionAsync(
    IServiceProvider services,
    string databasePath,
    string libraryPath,
    MediaStorageIdentity storage,
    FixedTimeProvider clock,
    PluginConfiguration settings,
    IDictionary<Guid, BaseItem> nativeItems,
    Guid userId,
    Guid libraryId)
{
    // Re-enabling starts a fresh grace period, so let it elapse (as the live-state scenario does).
    settings.RetentionEnabled = true;
    var policy = await services.GetRequiredService<RetentionPolicyService>().SyncAsync(settings, default);
    clock.Advance(TimeSpan.FromDays(2));
    var prepared = await SeedRecoveryFixtureAsync(databasePath, libraryPath, storage, clock, nativeItems,
        userId, libraryId, 900401, "t12-binding-set", RetentionOperationStatesForTest.Prepared, keep: false);
    // An overlapping library now lists the same file, and its binding is due as well.
    var overlap = new Movie { Id = Guid.NewGuid(), Name = "t12-overlap", Path = prepared.MediaPath };
    nativeItems[overlap.Id] = overlap;
    var overlapEntry = new Entry
    {
        MediaType = "movie", TmdbId = 900402, Title = "t12-overlap", State = FileState.OnDisk,
        TargetLibraryId = libraryId, JellyfinItemId = overlap.Id
    };
    await using (var database = new ModDbContext(databasePath))
    {
        database.Entries.Add(overlapEntry);
        database.EntryBindings.Add(new EntryBinding
        {
            EntryId = overlapEntry.Id, JellyfinItemId = overlap.Id, TargetLibraryId = libraryId,
            VersionGroupId = overlap.Id, MediaPath = prepared.MediaPath, StorageIdentity = storage.Capture(prepared.MediaPath),
            FileFingerprint = StoredFingerprint(prepared.MediaPath)
        });
        database.CompletionObservations.Add(new CompletionObservation
        {
            EntryId = overlapEntry.Id, TargetId = overlapEntry.Id, UserId = userId, JellyfinItemId = overlap.Id,
            EvidenceAvailable = true, Played = true, CompletedAt = clock.GetUtcNow().UtcDateTime.AddDays(-3),
            LastPlayedAt = clock.GetUtcNow().UtcDateTime.AddDays(-3), ObservedAt = clock.GetUtcNow().UtcDateTime.AddDays(-3)
        });
        var overlapAt = clock.GetUtcNow().UtcDateTime;
        database.RetentionEvaluations.Add(new RetentionEvaluation
        {
            EntryId = overlapEntry.Id, TargetId = overlapEntry.Id, State = "scheduled", Reason = "completion_policy_satisfied",
            PolicyVersion = policy.Version, EvaluatedAt = overlapAt.AddDays(-3), BaselineAt = overlapAt.AddDays(-3),
            CompletionBasisAt = overlapAt.AddDays(-3), EligibleAt = overlapAt.AddDays(-3), Deadline = overlapAt.AddDays(-2),
            AnnouncedDeadline = overlapAt.AddDays(-2)
        });
        var preparedOperation = await database.RetentionOperations.SingleAsync(candidate => candidate.Id == prepared.OperationId);
        preparedOperation.PolicyVersion = policy.Version;
        (await database.RetentionEvaluations.SingleAsync(candidate => candidate.TargetId == preparedOperation.EntryId))
            .PolicyVersion = policy.Version;
        await database.SaveChangesAsync();
    }

    await services.GetRequiredService<RetentionExecutor>().RecoverAsync(default);
    await using (var database = new ModDbContext(databasePath))
    {
        var operation = await database.RetentionOperations.SingleAsync(candidate => candidate.Id == prepared.OperationId);
        Assert(operation.State == "blocked" && operation.Reason == "binding_set_changed" && File.Exists(prepared.MediaPath),
            $"A binding added after prepare blocks the action with binding_set_changed: {operation.State}/{operation.Reason}");
        settings.RetentionEnabled = false;
        foreach (var entryId in new[] { operation.EntryId, overlapEntry.Id })
            database.Entries.Remove(await database.Entries.SingleAsync(entry => entry.Id == entryId));
        await database.SaveChangesAsync();
    }

    File.Delete(prepared.MediaPath);
    File.Delete(prepared.SidecarPath);

    // A parent directory swapped for a symlink after the check cannot redirect the move into the quarantine (P3.T12; prod
    // safety fixes review, P1 5: a removed file is moved into the library location's quarantine, never unlinked).
    var inspector = new UnixFileInspector();
    Assert(inspector.TryCanonicalize(libraryPath, out var libraryRoot), "The library folder has a canonical path");
    var quarantine = Path.Combine(libraryRoot, UnixFileInspector.QuarantineFolderName);
    var season = Path.Combine(libraryPath, "t12-show", "season");
    var decoy = Path.Combine(libraryPath, "t12-decoy");
    Directory.CreateDirectory(season);
    Directory.CreateDirectory(decoy);
    var episode = Path.Combine(season, "episode.mkv");
    await File.WriteAllBytesAsync(episode, new byte[512]);
    await File.WriteAllBytesAsync(Path.Combine(decoy, "episode.mkv"), new byte[512]);
    Assert(inspector.TryInspect(episode, out var verified), "The pinned-move fixture has inode evidence");
    Directory.Move(season, season + ".moved");
    Directory.CreateSymbolicLink(season, decoy);
    var swapped = inspector.QuarantinePinned(verified.CanonicalPath, libraryRoot, verified.WriteStamp);
    Assert(!swapped.Removed && swapped.IsReplacement && File.Exists(Path.Combine(decoy, "episode.mkv")) &&
        File.Exists(Path.Combine(season + ".moved", "episode.mkv")),
        $"A parent directory swapped for a symlink cannot redirect the move: {swapped.Detail}");
    File.Delete(season);
    Directory.Move(season + ".moved", season);

    // A same-name replacement is a different inode and is not moved.
    File.Delete(episode);
    await File.WriteAllBytesAsync(episode, new byte[512]);
    var replaced = inspector.QuarantinePinned(verified.CanonicalPath, libraryRoot, verified.WriteStamp);
    Assert(!replaced.Removed && replaced.IsReplacement && File.Exists(episode),
        $"A same-name replacement is detected by inode and kept: {replaced.Detail}");

    // A write after the check, keeping the inode, the size and even the modification time, still keeps the file: the status
    // change time it moved is part of the state checked at the move.
    Assert(inspector.TryInspect(episode, out var beforeWrite), "The rewrite fixture has inode evidence");
    var keptTime = File.GetLastWriteTimeUtc(episode);
    await using (var stream = new FileStream(episode, FileMode.Open, FileAccess.Write)) stream.Write(new byte[] { 7 });
    File.SetLastWriteTimeUtc(episode, keptTime);
    var rewritten = inspector.QuarantinePinned(beforeWrite.CanonicalPath, libraryRoot, beforeWrite.WriteStamp);
    Assert(!rewritten.Removed && rewritten.IsReplacement && File.Exists(episode),
        $"A file written in place after the check is kept: {rewritten.Detail}");

    // The verified file leaves the library into the quarantine with its bytes intact, and nothing else moves with it: the real
    // file beside it and the empty folder beside it stay.
    var content = Enumerable.Range(0, 2048).Select(index => (byte)(index * 31)).ToArray();
    await File.WriteAllBytesAsync(episode, content);
    var neighbour = Path.Combine(season, "other.mkv");
    await File.WriteAllBytesAsync(neighbour, new byte[333]);
    var emptyFolder = Path.Combine(season, "Extras");
    Directory.CreateDirectory(emptyFolder);
    Assert(inspector.TryInspect(episode, out var current), "The move fixture has inode evidence");
    var moved = inspector.QuarantinePinned(current.CanonicalPath, libraryRoot, current.WriteStamp);
    var held = Directory.Exists(quarantine) ? Directory.GetFiles(quarantine, "*-episode.mkv") : [];
    Assert(moved.Removed && !File.Exists(episode) && held.Length == 1 && File.ReadAllBytes(held[0]).AsSpan().SequenceEqual(content) &&
        File.Exists(neighbour) && Directory.Exists(emptyFolder) && Directory.Exists(season),
        $"The pinned move puts exactly the verified file into the quarantine, bytes intact, and leaves its neighbours: {moved.Detail}");

    Assert(Path.GetFileName(held[0])[29] == '=', $"A verified move seals its quarantine entry: {Path.GetFileName(held[0])}");

    // The purge deletes only sealed entries past their cut-off whose file is still the one sealed (Codex round 3, P1 1): a file
    // a rejected move could not put back keeps its unsealed name, and a sealed entry replaced since no longer matches its seal.
    var foreign = Path.Combine(quarantine, "not-ours.txt");
    await File.WriteAllTextAsync(foreign, "kept");
    var unrestored = Path.Combine(quarantine, DateTime.UtcNow.AddDays(-30).ToString("yyyyMMdd'T'HHmmss'Z'") + "-0123456789ab-rejected.mkv");
    await File.WriteAllBytesAsync(unrestored, new byte[64]);
    var second = Path.Combine(season, "round3-sealed.mkv");
    await File.WriteAllBytesAsync(second, new byte[777]);
    Assert(inspector.TryInspect(second, out var secondCurrent), "The second move fixture has inode evidence");
    Assert(inspector.QuarantinePinned(secondCurrent.CanonicalPath, libraryRoot, secondCurrent.WriteStamp).Removed, "The second file is quarantined");
    var swappedSealed = Directory.GetFiles(quarantine, "*-round3-sealed.mkv").Single();
    File.Delete(swappedSealed);
    await File.WriteAllBytesAsync(swappedSealed, new byte[777]);
    // A sealed entry the owner check does not claim (another server's removal; Astra review, finding 3) is kept like any other.
    var notOwned = Path.Combine(season, "other-server.mkv");
    await File.WriteAllBytesAsync(notOwned, new byte[555]);
    Assert(inspector.TryInspect(notOwned, out var notOwnedCurrent), "The other server's fixture has inode evidence");
    Assert(inspector.QuarantinePinned(notOwnedCurrent.CanonicalPath, libraryRoot, notOwnedCurrent.WriteStamp).Removed, "The other server's file is quarantined");
    var notOwnedEntry = Directory.GetFiles(quarantine, "*-other-server.mkv").Single();
    Func<string, string, string, bool> owned = (_, identity, name) => identity != notOwnedCurrent.PhysicalIdentity;
    Assert(inspector.PurgeQuarantine(libraryRoot, DateTime.UtcNow.AddDays(-7), owned).Purged == 0 && File.Exists(held[0]),
        "The purge keeps a file the quarantine received within the last week");
    // The retention runs above moved their reclaimed files into this quarantine too.
    var purge = inspector.PurgeQuarantine(libraryRoot, DateTime.UtcNow.AddMinutes(1), owned);
    Assert(purge.Purged >= 1 && purge.Left == 4 && !File.Exists(held[0]) &&
        Directory.GetFiles(quarantine).Order(StringComparer.Ordinal).SequenceEqual(new[] { foreign, unrestored, swappedSealed, notOwnedEntry }.Order(StringComparer.Ordinal)) &&
        File.Exists(neighbour) && Directory.Exists(emptyFolder) && Directory.GetFileSystemEntries(Path.Combine(quarantine, ".purging")).Length == 0,
        "The purge deletes a sealed file past its time and keeps, and counts, an unsealed (unrestored) file, a replaced sealed entry, a " +
        $"name it did not make and a sealed entry it does not own, and the real file and empty folder in the library; its private purge folder is left empty: {purge}");

    // An interrupted purge left a sealed entry in the private purge folder (Astra review, finding 13; TVR12): the next purge deletes
    // it there when it is still the file sealed and owned, and puts back one it does not own.
    var stranded = Path.Combine(season, "stranded.mkv");
    await File.WriteAllBytesAsync(stranded, new byte[321]);
    Assert(inspector.TryInspect(stranded, out var strandedCurrent) &&
        inspector.QuarantinePinned(strandedCurrent.CanonicalPath, libraryRoot, strandedCurrent.WriteStamp).Removed, "The stranded file is quarantined");
    var strandedEntry = Directory.GetFiles(quarantine, "*-stranded.mkv").Single();
    var stagedStranded = Path.Combine(quarantine, ".purging", Path.GetFileName(strandedEntry));
    var stagedForeign = Path.Combine(quarantine, ".purging", Path.GetFileName(notOwnedEntry));
    File.Move(strandedEntry, stagedStranded);
    File.Move(notOwnedEntry, stagedForeign);
    var recovered = inspector.PurgeQuarantine(libraryRoot, DateTime.UtcNow.AddMinutes(1), owned);
    // Left counts each entry once (Astra re-review, P3 12): the three kept in the quarantine and the one put back, not that one again.
    Assert(recovered.Purged == 1 && recovered.Left == 4 && !File.Exists(stagedStranded) && !File.Exists(stagedForeign) && File.Exists(notOwnedEntry) &&
        Directory.GetFileSystemEntries(Path.Combine(quarantine, ".purging")).Length == 0,
        $"The purge finishes what an interrupted one staged and puts back a staged entry it does not own, counting each once: {recovered}");
    Directory.Delete(quarantine, true);
    Directory.Delete(Path.Combine(libraryPath, "t12-show"), true);
    Directory.Delete(decoy, true);

    // P3.T18: an unreadable library root (here a dropped mount leaving an empty directory) blocks the unlink.
    settings.RetentionEnabled = true;
    var offlinePolicy = await services.GetRequiredService<RetentionPolicyService>().SyncAsync(settings, default);
    var offline = await SeedRecoveryFixtureAsync(databasePath, libraryPath, storage, clock, nativeItems,
        userId, libraryId, 900403, "t18-offline-root", RetentionOperationStatesForTest.Prepared, keep: false);
    await using (var database = new ModDbContext(databasePath))
    {
        var operation = await database.RetentionOperations.SingleAsync(candidate => candidate.Id == offline.OperationId);
        operation.PolicyVersion = offlinePolicy.Version;
        (await database.RetentionEvaluations.SingleAsync(candidate => candidate.TargetId == operation.EntryId))
            .PolicyVersion = offlinePolicy.Version;
        await database.SaveChangesAsync();
    }

    var parked = libraryPath + ".offline";
    Directory.Move(libraryPath, parked);
    Directory.CreateDirectory(libraryPath);
    try
    {
        await services.GetRequiredService<RetentionExecutor>().RecoverAsync(default);
    }
    finally
    {
        Directory.Delete(libraryPath);
        Directory.Move(parked, libraryPath);
        settings.RetentionEnabled = false;
    }

    await using (var database = new ModDbContext(databasePath))
    {
        var operation = await database.RetentionOperations.SingleAsync(candidate => candidate.Id == offline.OperationId);
        Assert(operation.State != "completed" && operation.UnlinkedAt is null && File.Exists(offline.MediaPath),
            $"An unavailable library root never lets retention unlink: {operation.State}/{operation.Reason}");
        database.Entries.Remove(await database.Entries.SingleAsync(entry => entry.Id == operation.EntryId));
        await database.SaveChangesAsync();
    }

    File.Delete(offline.MediaPath);
    File.Delete(offline.SidecarPath);
}

static async Task<Guid?> LatestRunIdAsync(HttpClient http)
{
    using var response = await http.GetAsync("/JellyfinMod/Retention/Runs/Latest");
    if (response.StatusCode == HttpStatusCode.NotFound) return null;
    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    return json.RootElement.GetProperty("id").GetGuid();
}

static async Task<JsonDocument> WaitForRunAsync(HttpClient http, Guid? previousRunId)
{
    for (var attempt = 0; attempt < 1200; attempt++)
    {
        using var response = await http.GetAsync("/JellyfinMod/Retention/Runs/Latest");
        if (response.IsSuccessStatusCode)
        {
            var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = json.RootElement;
            if (root.GetProperty("id").GetGuid() != previousRunId && root.GetProperty("status").GetString() != "running")
                return json;
            json.Dispose();
        }

        await Task.Delay(50);
    }

    throw new InvalidOperationException("The queued retention run did not finish");
}

// P3.T8: the executor re-reads live Jellyfin state immediately before unlinking.
static async Task VerifyLiveStateRevalidationAsync(
    IServiceProvider services,
    string databasePath,
    string libraryPath,
    MediaStorageIdentity storage,
    FixedTimeProvider clock,
    PluginConfiguration settings,
    IDictionary<Guid, BaseItem> nativeItems,
    Guid userId,
    Guid libraryId,
    Dictionary<Guid, UserItemData> liveStates,
    List<SessionInfo> sessionRows,
    ISessionManager sessionManager,
    Dictionary<BaseItem, UserItemData> cachedInstanceStates,
    Dictionary<Guid, BaseItem> storedCopies,
    Dictionary<Guid, int> retrieveFailures)
{
    var executor = services.GetRequiredService<RetentionExecutor>();
    var fixtures = new List<RecoveryFixture>();

    // The previous scenario disabled retention. Re-enabling starts a fresh grace period, so let it elapse.
    settings.RetentionEnabled = true;
    var policy = await services.GetRequiredService<RetentionPolicyService>().SyncAsync(settings, default);
    clock.Advance(TimeSpan.FromDays(2));

    async Task<(RecoveryFixture Fixture, Guid ItemId, Guid EntryId)> SeedAsync(int tmdbId, string name)
    {
        var fixture = await SeedRecoveryFixtureAsync(databasePath, libraryPath, storage, clock, nativeItems,
            userId, libraryId, tmdbId, name, RetentionOperationStatesForTest.Prepared, keep: false);
        fixtures.Add(fixture);
        await using var database = new ModDbContext(databasePath);
        var operation = await database.RetentionOperations.SingleAsync(candidate => candidate.Id == fixture.OperationId);
        operation.PolicyVersion = policy.Version;
        (await database.RetentionEvaluations.SingleAsync(candidate => candidate.TargetId == operation.EntryId))
            .PolicyVersion = policy.Version;
        await database.SaveChangesAsync();
        return (fixture, operation.JellyfinItemId, operation.EntryId!.Value);
    }

    async Task<RetentionExecutionResult> RecoverAsync(RecoveryFixture fixture) =>
        (await executor.RecoverAsync(default)).Single(result => result.OperationId == fixture.OperationId);

    // A favourite that the stored observation missed blocks the unlink.
    var favorite = await SeedAsync(900201, "live-favorite");
    liveStates[favorite.ItemId] = new UserItemData { Key = "live-favorite", Played = true, IsFavorite = true };
    var favoriteResult = await RecoverAsync(favorite.Fixture);
    Assert(favoriteResult.State == "blocked" && favoriteResult.Reason == "live_favorite" &&
        File.Exists(favorite.Fixture.MediaPath),
        $"A live favourite missed by stored evidence blocks the unlink: {favoriteResult.State}/{favoriteResult.Reason}");

    // Marking the title unwatched after the stored completion blocks the unlink.
    var unwatched = await SeedAsync(900202, "live-unwatched");
    liveStates[unwatched.ItemId] = new UserItemData { Key = "live-unwatched", Played = false };
    var unwatchedResult = await RecoverAsync(unwatched.Fixture);
    Assert(unwatchedResult.State == "blocked" && unwatchedResult.Reason == "live_not_completed" &&
        File.Exists(unwatched.Fixture.MediaPath),
        $"A live unwatched state blocks the unlink: {unwatchedResult.State}/{unwatchedResult.Reason}");

    // Q16 review P2-2: the Trakt plugin's history sync (and the NFO importer) saves user data through a fresh instance of
    // the item, so the instance Jellyfin caches keeps the old state. Trakt marks the title unwatched: the cached instance
    // still says played an hour ago, the stored item says unwatched. The last check reads the stored state and refuses.
    var importedUnwatched = await SeedAsync(900213, "p2-2-trakt-unwatched");
    var cachedItem = nativeItems[importedUnwatched.ItemId];
    cachedInstanceStates[cachedItem] = new UserItemData
    {
        Key = "p2-2-cached", Played = true, LastPlayedDate = clock.GetUtcNow().UtcDateTime.AddHours(-1)
    };
    storedCopies[cachedItem.Id] = new Movie { Id = cachedItem.Id, Name = cachedItem.Name, Path = cachedItem.Path };
    liveStates[importedUnwatched.ItemId] = new UserItemData { Key = "p2-2-stored", Played = false };
    var importedBytes = await File.ReadAllBytesAsync(importedUnwatched.Fixture.MediaPath);
    var importedResult = await RecoverAsync(importedUnwatched.Fixture);
    Assert(importedResult.State == "blocked" && importedResult.Reason == "live_not_completed" &&
        (await File.ReadAllBytesAsync(importedUnwatched.Fixture.MediaPath)).SequenceEqual(importedBytes),
        $"A title an import marked unwatched is refused although Jellyfin's cached item still says played, and the file " +
        $"is byte-identical (Q16 review P2-2): {importedResult.State}/{importedResult.Reason}");

    // The other direction: Trakt imports a watch. The cached instance still says unwatched; the evidence the listener
    // records for the Import is the stored one, played with the imported date, with no restart.
    var importedWatch = await SeedAsync(900214, "p2-2-trakt-watched");
    var cachedWatchItem = nativeItems[importedWatch.ItemId];
    cachedInstanceStates[cachedWatchItem] = new UserItemData { Key = "p2-2-cached-unwatched", Played = false };
    storedCopies[cachedWatchItem.Id] = new Movie { Id = cachedWatchItem.Id, Name = cachedWatchItem.Name, Path = cachedWatchItem.Path };
    await using (var database = new ModDbContext(databasePath))
    {
        // Before the import the title was recorded as not watched.
        var before = await database.CompletionObservations.SingleAsync(candidate =>
            candidate.TargetId == importedWatch.EntryId && candidate.UserId == userId);
        before.Played = false;
        before.LastPlayedAt = null;
        before.CompletedAt = null;
        await database.SaveChangesAsync();
    }

    var importedAt = clock.GetUtcNow().UtcDateTime.AddMinutes(-30);
    liveStates[importedWatch.ItemId] = new UserItemData { Key = "p2-2-stored-watched", Played = true, PlayCount = 1, LastPlayedDate = importedAt };
    await services.GetRequiredService<RetentionCompletionService>().RefreshAsync(userId, importedWatch.ItemId, "Import", default);
    await using (var database = new ModDbContext(databasePath))
    {
        var observation = await database.CompletionObservations.AsNoTracking().SingleAsync(candidate =>
            candidate.TargetId == importedWatch.EntryId && candidate.UserId == userId);
        Assert(observation is { Played: true, SourceReason: "Import", PlaybackPositionTicks: 0 } &&
            observation.LastPlayedAt is { } recorded && Math.Abs((recorded - importedAt).TotalSeconds) < 1 &&
            observation.CompletedAt is { } completed && Math.Abs((completed - importedAt).TotalSeconds) < 1,
            $"An imported watch is recorded as played with its date although Jellyfin's cached item still says unwatched " +
            $"(Q16 review P2-2): played {observation.Played}, last played {observation.LastPlayedAt:o}, completed " +
            $"{observation.CompletedAt:o}, imported {importedAt:o}");
    }

    cachedInstanceStates.Clear();
    storedCopies.Clear();

    // Review P2-1: one of two bound versions cannot be read at the last check, while the other reads played after the
    // floor. The unreadable version might hold a resume or a favourite the stored evidence has not seen yet, so its
    // state is unknown, not absent: nothing is unlinked.
    var unreadable = await SeedAsync(900215, "p2-1-version-unreadable");
    var unreadableB = new Movie { Id = Guid.NewGuid(), Name = "p2-1-version-b", Path = Path.Combine(libraryPath, "p2-1-version-b.mkv") };
    await File.WriteAllBytesAsync(unreadableB.Path, new byte[256]);
    nativeItems[unreadableB.Id] = unreadableB;
    await using (var database = new ModDbContext(databasePath))
    {
        database.EntryBindings.Add(new EntryBinding
        {
            EntryId = unreadable.EntryId, JellyfinItemId = unreadableB.Id, TargetLibraryId = libraryId,
            VersionGroupId = unreadable.ItemId, MediaPath = unreadableB.Path
        });
        await database.SaveChangesAsync();
    }

    retrieveFailures[unreadableB.Id] = int.MaxValue;
    var unreadableBytes = await File.ReadAllBytesAsync(unreadable.Fixture.MediaPath);
    var unreadableResult = await RecoverAsync(unreadable.Fixture);
    retrieveFailures.Clear();
    Assert(unreadableResult.State == "blocked" && unreadableResult.Reason == "live_state_unavailable" &&
        (await File.ReadAllBytesAsync(unreadable.Fixture.MediaPath)).SequenceEqual(unreadableBytes),
        $"A version whose state cannot be read blocks the unlink and the file is byte-identical (review P2-1): " +
        $"{unreadableResult.State}/{unreadableResult.Reason}");
    File.Delete(unreadableB.Path);

    // Review P3-1: a read error while recording evidence leaves the recorded evidence and the schedule as they were.
    var transient = await SeedAsync(900216, "p3-1-transient-read");
    var evaluator = services.GetRequiredService<RetentionEvaluator>();
    await evaluator.EvaluateAllAsync(default);
    (bool Played, DateTime? LastPlayed, DateTime? Completed, bool Available, DateTime Observed, string State, DateTime? Deadline)
        Snapshot()
    {
        using var database = new ModDbContext(databasePath);
        var observation = database.CompletionObservations.AsNoTracking().Single(candidate =>
            candidate.TargetId == transient.EntryId && candidate.UserId == userId);
        var evaluation = database.RetentionEvaluations.AsNoTracking().Single(candidate => candidate.TargetId == transient.EntryId);
        return (observation.Played, observation.LastPlayedAt, observation.CompletedAt, observation.EvidenceAvailable,
            observation.ObservedAt, evaluation.State, evaluation.Deadline);
    }

    var settled = Snapshot();
    retrieveFailures[transient.ItemId] = 1;
    Exception? refreshError = null;
    try
    {
        await services.GetRequiredService<RetentionCompletionService>().RefreshAsync(userId, transient.ItemId, "Import", default);
    }
    catch (Exception error)
    {
        refreshError = error;
    }

    await evaluator.EvaluateAllAsync(default);
    var afterError = Snapshot();
    Assert(refreshError is not null && retrieveFailures[transient.ItemId] == 0 && afterError == settled &&
        settled.State == "scheduled" && settled.Deadline is not null,
        $"A read error while recording evidence throws and leaves the observation and the deadline as they were " +
        $"(review P3-1): {settled} -> {afterError}, error {refreshError?.GetType().Name}");
    retrieveFailures.Clear();

    // Another version of the same title playing, reported only through its media source, protects every version.
    var grouped = await SeedAsync(900203, "live-version");
    var versionB = new Movie { Id = Guid.NewGuid(), Name = "live-version-b", Path = Path.Combine(libraryPath, "live-version-b.mkv") };
    nativeItems[versionB.Id] = versionB;
    await using (var database = new ModDbContext(databasePath))
    {
        database.EntryBindings.Add(new EntryBinding
        {
            EntryId = grouped.EntryId, JellyfinItemId = versionB.Id, TargetLibraryId = libraryId,
            VersionGroupId = grouped.ItemId, MediaPath = versionB.Path
        });
        await database.SaveChangesAsync();
    }

    sessionRows.Add(new SessionInfo(sessionManager, NullLogger.Instance)
    {
        PlayState = new MediaBrowser.Model.Session.PlayerStateInfo { MediaSourceId = versionB.Id.ToString("N") }
    });
    var groupedResult = await RecoverAsync(grouped.Fixture);
    sessionRows.Clear();
    Assert(groupedResult.State == "blocked" && groupedResult.Reason is "active_session" or "live_active_session" &&
        File.Exists(grouped.Fixture.MediaPath),
        $"Playing another version protects the whole version group: {groupedResult.State}/{groupedResult.Reason}");

    // Conflicting per-version user data aggregates to protected: a resume on version B protects version A.
    liveStates[grouped.ItemId] = new UserItemData { Key = "version-a", Played = true, LastPlayedDate = clock.GetUtcNow().UtcDateTime };
    liveStates[versionB.Id] = new UserItemData { Key = "version-b", PlaybackPositionTicks = 5000 };
    await services.GetRequiredService<RetentionCompletionService>().RefreshAsync(userId, grouped.ItemId, "Repair", default);
    await services.GetRequiredService<RetentionEvaluator>().EvaluateAllAsync(default);
    await using (var database = new ModDbContext(databasePath))
    {
        var observation = await database.CompletionObservations.SingleAsync(candidate =>
            candidate.TargetId == grouped.EntryId && candidate.UserId == userId);
        var evaluation = await database.RetentionEvaluations.SingleAsync(candidate => candidate.TargetId == grouped.EntryId);
        Assert(observation.PlaybackPositionTicks == 5000 && observation.CompletedAt is null &&
            evaluation.State == "blocked" && evaluation.Reason == "active_resume",
            $"A resume on any version protects the title: {observation.PlaybackPositionTicks}/{evaluation.State}/{evaluation.Reason}");
    }

    // A user with no stored observation is read live instead of blocking until a manual repair.
    var missing = await SeedAsync(900204, "live-missing");
    await using (var database = new ModDbContext(databasePath))
    {
        database.CompletionObservations.RemoveRange(database.CompletionObservations.Where(candidate =>
            candidate.TargetId == missing.EntryId));
        database.RetentionOperations.RemoveRange(database.RetentionOperations.Where(candidate =>
            candidate.Id == missing.Fixture.OperationId));
        await database.SaveChangesAsync();
    }

    await services.GetRequiredService<RetentionEvaluator>().EvaluateAllAsync(default);
    await using (var database = new ModDbContext(databasePath))
    {
        var observation = await database.CompletionObservations.SingleOrDefaultAsync(candidate =>
            candidate.TargetId == missing.EntryId && candidate.UserId == userId);
        var evaluation = await database.RetentionEvaluations.SingleAsync(candidate => candidate.TargetId == missing.EntryId);
        Assert(observation is { EvidenceAvailable: true, SourceReason: "Evaluate" } &&
            evaluation.Reason != "completion_evidence_missing",
            $"Missing evidence is read live without a repair run: {observation?.SourceReason}/{evaluation.State}/{evaluation.Reason}");
    }

    // RET3-R4: the last check before the unlink counts a watch only at or after the target's floor, as the evaluator does.
    // The stored observation says the movie was finished after its baseline, so the evaluation is scheduled and past its
    // deadline; Jellyfin's live state, read just before the unlink, holds only a watch from before that baseline (an old
    // play state reattached to a re-acquired file). The unlink is refused and the file is byte-identical.
    var stale = await SeedAsync(900206, "ret3-r4-stale");
    var staleNow = clock.GetUtcNow().UtcDateTime;
    await using (var database = new ModDbContext(databasePath))
    {
        var evaluation = await database.RetentionEvaluations.SingleAsync(candidate => candidate.TargetId == stale.EntryId);
        evaluation.BaselineAt = staleNow.AddDays(-2);
        var observation = await database.CompletionObservations.SingleAsync(candidate => candidate.TargetId == stale.EntryId);
        observation.LastPlayedAt = staleNow.AddDays(-1.5);
        observation.CompletedAt = staleNow.AddDays(-1.5);
        await database.SaveChangesAsync();
    }

    liveStates[stale.ItemId] = new UserItemData { Key = "ret3-r4", Played = true, LastPlayedDate = staleNow.AddDays(-3) };
    var staleBytes = await File.ReadAllBytesAsync(stale.Fixture.MediaPath);
    var staleResult = await RecoverAsync(stale.Fixture);
    await using (var database = new ModDbContext(databasePath))
    {
        var evaluation = await database.RetentionEvaluations.AsNoTracking().SingleAsync(candidate => candidate.TargetId == stale.EntryId);
        Assert(evaluation.State == "scheduled" && evaluation.Deadline < staleNow,
            $"The stored evidence schedules the movie and its deadline passed: {evaluation.State} {evaluation.Deadline:o}");
    }

    Assert(staleResult.State == "blocked" && staleResult.Reason == "live_not_completed" && File.Exists(stale.Fixture.MediaPath) &&
        (await File.ReadAllBytesAsync(stale.Fixture.MediaPath)).SequenceEqual(staleBytes),
        $"A live played state dated before the floor does not complete the target and the file is byte-identical (RET3-R4): " +
        $"{staleResult.State}/{staleResult.Reason}");
    var undated = await SeedAsync(900207, "ret3-r4-undated");
    await using (var database = new ModDbContext(databasePath))
    {
        var evaluation = await database.RetentionEvaluations.SingleAsync(candidate => candidate.TargetId == undated.EntryId);
        evaluation.BaselineAt = staleNow.AddDays(-2);
        var observation = await database.CompletionObservations.SingleAsync(candidate => candidate.TargetId == undated.EntryId);
        observation.LastPlayedAt = staleNow.AddDays(-1.5);
        observation.CompletedAt = staleNow.AddDays(-1.5);
        await database.SaveChangesAsync();
    }

    liveStates[undated.ItemId] = new UserItemData { Key = "ret3-r4-undated", Played = true };
    var undatedResult = (Result: await RecoverAsync(undated.Fixture), undated.Fixture.MediaPath);
    Assert(undatedResult.Result.State == "blocked" && undatedResult.Result.Reason == "live_not_completed" &&
        File.Exists(undatedResult.MediaPath),
        $"A live played flag without a date (Jellyfin 12's propagated version flag) is not a completion either: " +
        $"{undatedResult.Result.State}/{undatedResult.Result.Reason}");

    // C2, found live on 18096: Jellyfin 12 records a merge ("Group versions") only on the main item, so the file merged
    // into another tracked title still looks like a title of its own. Due and watched, it is blocked all the same, because
    // that other title plays it as one of its versions; the file stays.
    var mergedAway = await SeedAsync(900208, "c2-merged-away");
    var mainTitle = new Movie { Id = Guid.NewGuid(), Name = "c2-main", Path = Path.Combine(libraryPath, "c2-main.mkv") };
    mainTitle.LinkedAlternateVersions = [new LinkedChild { ItemId = mergedAway.ItemId, Type = MediaBrowser.Controller.Entities.LinkedChildType.LinkedAlternateVersion }];
    nativeItems[mainTitle.Id] = mainTitle;
    var mainEntryId = Guid.NewGuid();
    await using (var database = new ModDbContext(databasePath))
    {
        database.Entries.Add(new Entry
        {
            Id = mainEntryId, MediaType = "movie", TmdbId = 900209, Title = "c2-main", State = FileState.OnDisk,
            TargetLibraryId = libraryId, JellyfinItemId = mainTitle.Id
        });
        database.EntryBindings.Add(new EntryBinding
        {
            EntryId = mainEntryId, JellyfinItemId = mainTitle.Id, TargetLibraryId = libraryId, VersionGroupId = mainTitle.Id,
            MediaPath = mainTitle.Path
        });
        await database.SaveChangesAsync();
    }

    var mergedBytes = await File.ReadAllBytesAsync(mergedAway.Fixture.MediaPath);
    var mergedResult = await RecoverAsync(mergedAway.Fixture);
    Assert(mergedResult.State == "blocked" && mergedResult.Reason == "versions_untracked" &&
        (await File.ReadAllBytesAsync(mergedAway.Fixture.MediaPath)).SequenceEqual(mergedBytes),
        $"A file another tracked title plays as a merged version is blocked and byte-identical (C2): {mergedResult.State}/{mergedResult.Reason}");
    nativeItems.Remove(mainTitle.Id);
    await using (var database = new ModDbContext(databasePath))
    {
        database.Entries.Remove(await database.Entries.SingleAsync(candidate => candidate.Id == mainEntryId));
        database.Entries.Remove(await database.Entries.SingleAsync(candidate => candidate.Id == mergedAway.EntryId));
        await database.SaveChangesAsync();
    }

    // RET4-R2 (a): a tracked title plays a copy merged in from another library whose folder holds two files, L and its
    // local alternate A. Jellyfin plays A as one of the main title's versions too, although only L is listed by it. A's
    // own entry tracks both of its files; due and watched, A is blocked and byte-identical all the same.
    var alternate = await SeedAsync(900210, "ret4-r2-alternate");
    var linkedCopy = new Movie { Id = Guid.NewGuid(), Name = "ret4-r2-linked", Path = Path.Combine(libraryPath, "ret4-r2-linked.mkv") };
    await File.WriteAllBytesAsync(linkedCopy.Path, new byte[512]);
    linkedCopy.LocalAlternateVersions = [alternate.Fixture.MediaPath];
    nativeItems[linkedCopy.Id] = linkedCopy;
    var linkingTitle = new Movie { Id = Guid.NewGuid(), Name = "ret4-r2-main", Path = Path.Combine(libraryPath, "ret4-r2-main.mkv") };
    linkingTitle.LinkedAlternateVersions = [new LinkedChild { ItemId = linkedCopy.Id, Type = MediaBrowser.Controller.Entities.LinkedChildType.LinkedAlternateVersion }];
    nativeItems[linkingTitle.Id] = linkingTitle;
    var linkingEntryId = Guid.NewGuid();
    await using (var database = new ModDbContext(databasePath))
    {
        database.EntryBindings.Add(new EntryBinding
        {
            EntryId = alternate.EntryId, JellyfinItemId = linkedCopy.Id, TargetLibraryId = libraryId, VersionGroupId = linkedCopy.Id,
            MediaPath = linkedCopy.Path
        });
        database.Entries.Add(new Entry
        {
            Id = linkingEntryId, MediaType = "movie", TmdbId = 900211, Title = "ret4-r2-main", State = FileState.OnDisk,
            TargetLibraryId = libraryId, JellyfinItemId = linkingTitle.Id
        });
        database.EntryBindings.Add(new EntryBinding
        {
            EntryId = linkingEntryId, JellyfinItemId = linkingTitle.Id, TargetLibraryId = libraryId, VersionGroupId = linkingTitle.Id,
            MediaPath = linkingTitle.Path
        });
        await database.SaveChangesAsync();
    }

    var alternateBytes = await File.ReadAllBytesAsync(alternate.Fixture.MediaPath);
    var alternateResult = await RecoverAsync(alternate.Fixture);
    Assert(alternateResult.State == "blocked" && alternateResult.Reason == "versions_untracked" &&
        (await File.ReadAllBytesAsync(alternate.Fixture.MediaPath)).SequenceEqual(alternateBytes),
        $"A local alternate of a copy merged into another tracked title is blocked and byte-identical (RET4-R2): " +
        $"{alternateResult.State}/{alternateResult.Reason}");
    nativeItems.Remove(linkingTitle.Id);
    nativeItems.Remove(linkedCopy.Id);
    File.Delete(linkedCopy.Path);
    await using (var database = new ModDbContext(databasePath))
    {
        database.Entries.Remove(await database.Entries.SingleAsync(candidate => candidate.Id == linkingEntryId));
        database.Entries.Remove(await database.Entries.SingleAsync(candidate => candidate.Id == alternate.EntryId));
        await database.SaveChangesAsync();
    }

    // RET4-R2 (b): the main title of a merge is not tracked (its library is not bound); the merged copy, tracked, records
    // the merge in its own PrimaryVersionId, as Jellyfin's MergeVersions sets it. Due and watched, it is blocked.
    var mergedIntoUnbound = await SeedAsync(900212, "ret4-r2-unbound-main");
    var unboundMain = new Movie { Id = Guid.NewGuid(), Name = "ret4-r2-unbound", Path = Path.Combine(libraryPath, "ret4-r2-unbound.mkv") };
    unboundMain.LinkedAlternateVersions = [new LinkedChild { ItemId = mergedIntoUnbound.ItemId, Type = MediaBrowser.Controller.Entities.LinkedChildType.LinkedAlternateVersion }];
    nativeItems[unboundMain.Id] = unboundMain;
    ((Movie)nativeItems[mergedIntoUnbound.ItemId]).PrimaryVersionId = unboundMain.Id;
    var unboundBytes = await File.ReadAllBytesAsync(mergedIntoUnbound.Fixture.MediaPath);
    var unboundResult = await RecoverAsync(mergedIntoUnbound.Fixture);
    // This fixture's main item does not list the copy among its versions, so V1 reports the copy as no longer one of its
    // main item's versions (versions_unverified); a main that lists it, as Jellyfin's does, reports versions_untracked.
    Assert(unboundResult.State == "blocked" && unboundResult.Reason is "versions_untracked" or "versions_unverified" &&
        (await File.ReadAllBytesAsync(mergedIntoUnbound.Fixture.MediaPath)).SequenceEqual(unboundBytes),
        $"A copy merged into a title the plugin does not track is blocked through its own primary and byte-identical " +
        $"(RET4-R2): {unboundResult.State}/{unboundResult.Reason}");
    nativeItems.Remove(unboundMain.Id);
    await using (var database = new ModDbContext(databasePath))
    {
        database.Entries.Remove(await database.Entries.SingleAsync(candidate => candidate.Id == mergedIntoUnbound.EntryId));
        await database.SaveChangesAsync();
    }

    // P3.T16: a stacked multi-part movie is never reclaimed; unlinking one part would strand the rest.
    var multiPart = await SeedAsync(900205, "t16-multipart");
    var secondPart = Path.Combine(libraryPath, "t16-multipart-cd2.mkv");
    await File.WriteAllBytesAsync(secondPart, new byte[512]);
    ((Movie)nativeItems[multiPart.ItemId]).AdditionalParts = [secondPart];
    var multiPartResult = await RecoverAsync(multiPart.Fixture);
    Assert(multiPartResult.State == "blocked" && multiPartResult.Reason == "multi_part_unsupported" &&
        File.Exists(multiPart.Fixture.MediaPath) && File.Exists(secondPart),
        $"A stacked multi-part movie is blocked and both parts survive: {multiPartResult.State}/{multiPartResult.Reason}");
    File.Delete(secondPart);

    // Leave the suite's later state unchanged.
    settings.RetentionEnabled = false;
    await services.GetRequiredService<RetentionPolicyService>().SyncAsync(settings, default);
    liveStates.Clear();
    nativeItems.Remove(versionB.Id);
    await using (var database = new ModDbContext(databasePath))
    {
        foreach (var entryId in new[] { favorite.EntryId, unwatched.EntryId, grouped.EntryId, missing.EntryId, multiPart.EntryId,
                     stale.EntryId })
            database.Entries.Remove(await database.Entries.SingleAsync(candidate => candidate.Id == entryId));
        database.Entries.Remove(await database.Entries.SingleAsync(candidate => candidate.Id == undated.EntryId));
        await database.SaveChangesAsync();
    }

    foreach (var fixture in fixtures)
    {
        File.Delete(fixture.MediaPath);
        File.Delete(fixture.SidecarPath);
    }
}

// P3.T7: a fully reclaimed target must not hand its old schedule or completion to re-acquired media.
static async Task VerifyReacquiredMediaStartsFreshAsync(
    IServiceProvider services,
    string databasePath,
    FixedTimeProvider clock,
    Entry sharedEntry,
    Guid userId,
    Guid libraryId,
    IDictionary<Guid, BaseItem> nativeItems)
{
    DateTime resetAt;
    await using (var database = new ModDbContext(databasePath))
    {
        var reset = await database.RetentionEvaluations.SingleAsync(evaluation => evaluation.TargetId == sharedEntry.Id);
        Assert(reset.State == "waiting" && reset.Reason == "representation_reset" && reset.Deadline is null &&
            reset.RequiresFreshCompletion && reset.BaselineAt == clock.GetUtcNow().UtcDateTime,
            "Reclaiming the last representation resets the target's schedule and requires a fresh completion");
        resetAt = reset.BaselineAt;
    }

    // Re-acquire: a new native item is bound and Jellyfin reattaches the old played state to it.
    clock.Advance(TimeSpan.FromHours(6));
    var reacquired = new Movie { Id = Guid.NewGuid(), Name = "Reacquired", Path = "/fixture/reacquired.mkv" };
    nativeItems[reacquired.Id] = reacquired;
    var oldCompletion = resetAt.AddDays(-5);
    await using (var database = new ModDbContext(databasePath))
    {
        var entry = await database.Entries.SingleAsync(candidate => candidate.Id == sharedEntry.Id);
        entry.State = FileState.OnDisk;
        entry.JellyfinItemId = reacquired.Id;
        database.EntryBindings.Add(new EntryBinding
        {
            EntryId = sharedEntry.Id, JellyfinItemId = reacquired.Id, TargetLibraryId = libraryId,
            VersionGroupId = reacquired.Id, MediaPath = reacquired.Path
        });
        var observation = await database.CompletionObservations.SingleAsync(candidate =>
            candidate.TargetId == sharedEntry.Id && candidate.UserId == userId);
        observation.JellyfinItemId = reacquired.Id;
        observation.EvidenceAvailable = true;
        observation.Played = true;
        observation.PlaybackPositionTicks = 0;
        observation.CompletedAt = oldCompletion;
        observation.LastPlayedAt = oldCompletion;
        observation.ObservedAt = clock.GetUtcNow().UtcDateTime;
        await database.SaveChangesAsync();
    }

    await services.GetRequiredService<RetentionEvaluator>().EvaluateAllAsync(default);
    await using (var database = new ModDbContext(databasePath))
    {
        var stale = await database.RetentionEvaluations.SingleAsync(evaluation => evaluation.TargetId == sharedEntry.Id);
        Assert(stale.State == "waiting" && stale.Reason == "waiting_for_completion" && stale.Deadline is null,
            $"Re-acquired media with only reattached old completion is not scheduled: {stale.State}/{stale.Reason}/{stale.Deadline}");
    }

    // The user genuinely finishes it again after it came back.
    clock.Advance(TimeSpan.FromHours(1));
    var rewatched = clock.GetUtcNow().UtcDateTime;
    await using (var database = new ModDbContext(databasePath))
    {
        var observation = await database.CompletionObservations.SingleAsync(candidate =>
            candidate.TargetId == sharedEntry.Id && candidate.UserId == userId);
        observation.LastPlayedAt = rewatched;
        observation.ObservedAt = rewatched;
        await database.SaveChangesAsync();
    }

    await services.GetRequiredService<RetentionEvaluator>().EvaluateAllAsync(default);
    await using (var database = new ModDbContext(databasePath))
    {
        var fresh = await database.RetentionEvaluations.SingleAsync(evaluation => evaluation.TargetId == sharedEntry.Id);
        Assert(fresh.State == "scheduled" && fresh.CompletionBasisAt == rewatched && fresh.Deadline >= rewatched.AddDays(1) &&
            fresh.Deadline > clock.GetUtcNow().UtcDateTime,
            $"A completion after re-acquisition schedules a full window from the rewatch: {fresh.State}/{fresh.CompletionBasisAt}/{fresh.Deadline}");

        // Leave the fixture unbound again so later scenarios see the same catalog state as before.
        database.EntryBindings.RemoveRange(database.EntryBindings.Where(binding => binding.JellyfinItemId == reacquired.Id));
        var entry = await database.Entries.SingleAsync(candidate => candidate.Id == sharedEntry.Id);
        entry.State = FileState.Reclaimed;
        entry.JellyfinItemId = null;
        fresh.State = "waiting";
        fresh.Reason = "representation_reset";
        fresh.CompletionBasisAt = null;
        fresh.EligibleAt = null;
        fresh.Deadline = null;
        fresh.BaselineAt = clock.GetUtcNow().UtcDateTime;
        fresh.RequiresFreshCompletion = true;
        await database.SaveChangesAsync();
    }

    nativeItems.Remove(reacquired.Id);

    // A title bound only now, whose native last-played date predates the retention baseline, is not scheduled at all:
    // under decision 12 (2026-09-24) movies follow the episode rule and only a watch after the floor counts. Before it,
    // the Phase 3 rule gave such a movie a full window from its first evaluation.
    var newlyBound = new Movie { Id = Guid.NewGuid(), Name = "Newly bound", Path = "/fixture/newly-bound.mkv" };
    var newEntryId = Guid.NewGuid();
    await using (var database = new ModDbContext(databasePath))
    {
        var enabledAt = (await database.RetentionPolicySnapshots.SingleAsync()).EnabledAt!.Value;
        database.Entries.Add(new Entry
        {
            Id = newEntryId, MediaType = "movie", TmdbId = 990001, Title = "Newly bound", State = FileState.OnDisk,
            TargetLibraryId = libraryId, JellyfinItemId = newlyBound.Id
        });
        database.EntryBindings.Add(new EntryBinding
        {
            EntryId = newEntryId, JellyfinItemId = newlyBound.Id, TargetLibraryId = libraryId,
            VersionGroupId = newlyBound.Id, MediaPath = newlyBound.Path
        });
        database.CompletionObservations.Add(new CompletionObservation
        {
            EntryId = newEntryId, TargetId = newEntryId, UserId = userId, JellyfinItemId = newlyBound.Id,
            EvidenceAvailable = true, Played = true, CompletedAt = enabledAt.AddDays(-30),
            LastPlayedAt = enabledAt.AddDays(-30), ObservedAt = clock.GetUtcNow().UtcDateTime, SourceReason = "Repair"
        });
        await database.SaveChangesAsync();
    }

    var firstEvaluatedAt = clock.GetUtcNow().UtcDateTime;
    await services.GetRequiredService<RetentionEvaluator>().EvaluateAllAsync(default);
    await using (var database = new ModDbContext(databasePath))
    {
        var evaluation = await database.RetentionEvaluations.SingleAsync(candidate => candidate.TargetId == newEntryId);
        Assert(evaluation.State == "waiting" && evaluation.Reason == "waiting_for_completion" &&
            evaluation.BaselineAt == firstEvaluatedAt && evaluation.RequiresFreshCompletion && evaluation.Deadline is null,
            $"A newly bound movie watched before it was tracked waits for a new watch (decision 12): {evaluation.State}/{evaluation.Reason}/{evaluation.Deadline}");
        database.Entries.Remove(await database.Entries.SingleAsync(candidate => candidate.Id == newEntryId));
        await database.SaveChangesAsync();
    }
}

file sealed record RecoveryFixture(Guid OperationId, string MediaPath, string SidecarPath);

file sealed class InlineProgress(Action<double> report) : IProgress<double>
{
    public void Report(double value) => report(value);
}

file static class RetentionOperationStatesForTest
{
    public const string Prepared = "prepared";
    public const string Unlinked = "unlinked";
}

file sealed class PlainHttpClientFactory : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new() { Timeout = TimeSpan.FromSeconds(5) };
}

internal sealed class PreviewAuthentication(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Guid.TryParse(Request.Headers["X-Preview-User"], out var userId))
            return Task.FromResult(AuthenticateResult.NoResult());
        var claims = new List<Claim> { new("Jellyfin-UserId", userId.ToString()) };
        if (Request.Headers["X-Preview-Role"] == "admin") claims.Add(new(ClaimTypes.Role, "admin"));
        var identity = new ClaimsIdentity(claims, "Preview");
        return Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(identity), "Preview")));
    }
}

internal sealed class FixedTimeProvider(DateTime value) : TimeProvider
{
    private DateTime value = value;

    public override DateTimeOffset GetUtcNow() => new(value);

    public void Advance(TimeSpan duration) => value = value.Add(duration);
}

internal enum SeedScenario
{
    Ratio,
    IdlePending,
    IdleSatisfied,
    Unbounded
}

internal sealed class FixtureRoot(Guid userId, IReadOnlyList<BaseItem> libraries) : Folder
{
    public override IReadOnlyList<BaseItem> GetChildren(
        User user,
        bool includeLinkedChildren,
        InternalItemsQuery? query = null) => user.Id == userId ? libraries : [];
}

internal sealed class FixtureLibrary : CollectionFolder
{
    public List<BaseItem> Items { get; } = [];

    protected override MediaBrowser.Model.Querying.QueryResult<BaseItem> GetItemsInternal(InternalItemsQuery query) =>
        new() { Items = Items.ToArray(), TotalRecordCount = Items.Count };
}

internal sealed class FixtureSeries : MediaBrowser.Controller.Entities.TV.Series
{
    public List<BaseItem> Items { get; } = [];

    protected override MediaBrowser.Model.Querying.QueryResult<BaseItem> GetItemsInternal(InternalItemsQuery query) =>
        new() { Items = Items.ToArray(), TotalRecordCount = Items.Count };
}

internal class Stub<T> : DispatchProxy where T : class
{
    private Func<System.Reflection.MethodInfo, object?[]?, object?> callback = null!;

    public static T Create(Func<System.Reflection.MethodInfo, object?[]?, object?> callback)
    {
        var instance = Create<T, Stub<T>>();
        ((Stub<T>)(object)instance).callback = callback;
        return instance;
    }

    protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? arguments) =>
        callback(targetMethod!, arguments);
}

internal static partial class NativeTestMethods
{
    [LibraryImport("libc", EntryPoint = "link", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    internal static partial int Link(string existingPath, string newPath);
}

/// <summary>What the TMDB stand-in answers, by request path below <c>/3/</c>.</summary>
internal static class TmdbFixtures
{
    public static System.Collections.Concurrent.ConcurrentDictionary<string, string> Responses { get; } = new(StringComparer.Ordinal);
}

global using TestLibrary = PhaseFiveFixtures.CollectionFolder;
global using TestSeries = PhaseFiveFixtures.Series;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using JellyfinMod;
using JellyfinMod.Api;
using JellyfinMod.Data;
using JellyfinMod.Services;
using JellyfinMod.Services.Acquisition;
using JellyfinMod.Services.Import;
using JellyfinMod.Services.Placeholders;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.Session;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

/// <summary>A test time source: the system clock plus an adjustable offset. Timers still run on real time.</summary>
internal sealed class ShiftedTimeProvider : TimeProvider
{
    public TimeSpan Offset { get; set; }
    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
}

/// <summary>
/// The one simulated discovery: when the world lets it (<see cref="NativeWorld.Discovery"/>, else as the watcher does:
/// <see cref="NativeWorld.AutoScan"/>), the library looks at each path the plugin asks about, as a folder validation would.
/// Every request is kept, so a test can say what was asked and how often (P4.FU12).
/// </summary>
internal sealed class SimulatedDiscovery(NativeWorld world) : IMediaDiscovery
{
    // The simulated discovery is done when it returns.
    public Task IdleAsync(Guid libraryId) => Task.CompletedTask;

    public Task DiscoverAsync(Guid libraryId, IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default)
    {
        foreach (var path in paths)
        {
            world.DiscoveryRequests.Enqueue(path);
            if (world.Discovery ?? world.AutoScan) world.Scan(path);
        }

        return Task.CompletedTask;
    }
}

/// <summary>Collects every formatted log line so tests can prove secrets never reach logs.</summary>
internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<string> Lines { get; } = new();
    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
    public void Dispose() { }

    private sealed class Logger(CapturingLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner.Lines.Enqueue($"{logLevel} {category}: {formatter(state, exception)} {exception}");
    }
}


internal sealed class TestRoot(Func<Guid, BaseItem[]> byUser) : Folder
{
    public override IReadOnlyList<BaseItem> GetChildren(User user, bool includeLinkedChildren, InternalItemsQuery? query = null) =>
        byUser(user.Id);
}

/// <summary>
/// The Jellyfin library as the plugin sees it. The pinned host cannot run inside the SDK container, so its library
/// manager and library monitor are the one simulated boundary here, as in the Phase 2 and 3 suites: a targeted scan
/// request creates a native item for every new file under the reported path and raises ItemAdded, which the real
/// LibraryEventListener, native title source and ReconciliationService then process.
/// </summary>
internal sealed partial class NativeWorld
{
    private readonly ConcurrentDictionary<Guid, BaseItem> _items = new();
    private EventHandler<ItemChangeEventArgs>? _added;
    private EventHandler<ItemChangeEventArgs>? _updated;
    private EventHandler<ItemChangeEventArgs>? _removed;

    public required IReadOnlyList<TestLibrary> Libraries { get; init; }
    /// <summary>Rewrites what Jellyfin reports as its libraries, for a root that changes while it is read.</summary>
    public Func<List<VirtualFolderInfo>, List<VirtualFolderInfo>>? VirtualFoldersHook { get; set; }
    public required Func<Guid, BaseItem[]> UserLibraries { get; init; }
    public ConcurrentQueue<string> ScanRequests { get; } = new();
    public bool AutoScan { get; set; } = true;

    /// <summary>The users with a session open, as Jellyfin lists them (the early LibraryChanged goes only to these, P4.FU12).</summary>
    public ConcurrentDictionary<Guid, byte> Connected { get; } = new();

    /// <summary>Every message the plugin sent to user sessions: who, which kind and what.</summary>
    public ConcurrentQueue<(Guid[] Users, SessionMessageType Type, object Data)> SessionMessages { get; } = new();

    /// <summary>Every path the plugin asked Jellyfin to pick up now (P4.FU12), in order.</summary>
    public ConcurrentQueue<string> DiscoveryRequests { get; } = new();

    /// <summary>Whether a discovery request looks at the path: null follows <see cref="AutoScan"/> (the watcher and the discovery act together).</summary>
    public bool? Discovery { get; set; }

    /// <summary>Whether Jellyfin reports a library scan running (<c>ILibraryManager.IsScanRunning</c>; the backfill gives way, P1.FU27).</summary>
    public bool ScanRunning { get; set; }

    /// <summary>Every user data save through the user data manager: user, item, and the data saved (the watched restore, P1.FU27).</summary>
    public ConcurrentQueue<(Guid UserId, Guid ItemId, UserItemData Data)> SavedUserData { get; } = new();

    /// <summary>Per-user records for scenarios that need distinct native state; other items keep the completed fixture default.</summary>
    public ConcurrentDictionary<(Guid UserId, Guid ItemId), UserItemData> UserData { get; } = new();

    /// <summary>
    /// Jellyfin's per-user data cache (<c>UserDataManager</c>'s LRU, 12.4): <c>GetUserDataBatch</c> answers with the cached record
    /// itself on a hit and caches what is stored on a miss; <c>SaveUserData</c> puts the saved record in.
    /// </summary>
    public ConcurrentDictionary<(Guid UserId, Guid ItemId), UserItemData> UserDataCache { get; } = new();

    /// <summary>Observes or fails a user data save before it is stored.</summary>
    public Action<Guid, Guid>? UserDataSaving { get; set; }

    /// <summary>Models stored item snapshots separately from Jellyfin's cached item instance.</summary>
    public Func<BaseItem, BaseItem>? ItemRetrieved { get; set; }

    /// <summary>Models user data loaded on a particular item snapshot.</summary>
    public Func<Guid, BaseItem, UserItemData?>? UserDataReading { get; set; }

    /// <summary>
    /// The TMDB id Jellyfin's metadata gives a scanned episode file, or null for one it only numbers (season and series packs:
    /// a file bound by its number alone is not verified as that episode).
    /// </summary>
    public Func<string, int?>? EpisodeTmdbId { get; set; }

    /// <summary>The last episode Jellyfin reads a scanned episode file to hold (its <c>IndexNumberEnd</c>), or null for one episode.</summary>
    public Func<string, int?>? EpisodeLastNumber { get; set; }

    /// <summary>
    /// The length Jellyfin's probe measures for a scanned video file (its <c>RunTimeTicks</c>), or null for one it never measured.
    /// Unless a scenario says otherwise every file lasts <see cref="DefaultRuntime"/>, as copies of one title last alike.
    /// </summary>
    public Func<string, TimeSpan?> Runtime { get; set; } = DefaultRuntime;

    /// <summary>The length every scanned file has unless a scenario sets another.</summary>
    public static readonly Func<string, TimeSpan?> DefaultRuntime = _ => TimeSpan.FromMinutes(45);

    /// <summary>
    /// Each user's played items, as Jellyfin's user data holds them, for item queries that ask for played items (the download
    /// order reads each viewer's furthest played episode). Item reads through the user data manager are unaffected.
    /// </summary>
    public ConcurrentDictionary<(Guid UserId, Guid ItemId), bool> Played { get; } = new();

    /// <summary>The native items a session is playing now, by item id.</summary>
    public ConcurrentDictionary<Guid, bool> Playing { get; } = new();

    /// <summary>Runs whenever the plugin reads the sessions, before they are returned; a run uses it to act at that moment.</summary>
    public Action? SessionsRead { get; set; }

    /// <summary>How often every file item of every library was listed.</summary>
    public int WholeReads;

    /// <summary>Items whose read fails while this says so, as an unreadable database row would (V1 re-review P-3).</summary>
    public Func<Guid, bool>? FailingRead { get; set; }
    public int Scans;

    public IEnumerable<BaseItem> Items => _items.Values;

    private ILibraryManager? _library;
    private ILibraryMonitor? _monitor;

    public ILibraryManager Library => _library ??= Stub<ILibraryManager>.Create(LibraryCall);

    /// <summary>The media streams Jellyfin's probe recorded for an item; an item without any reads as unprobed.</summary>
    public ConcurrentDictionary<Guid, MediaStream[]> Streams { get; } = new();

    /// <summary>Records a video stream for the item at the path, as Jellyfin's probe of a playable file does; false when none is there.</summary>
    public bool Probe(string path)
    {
        var item = _items.Values.FirstOrDefault(value => value is Video && value.Path == path);
        if (item is null) return false;
        Streams[item.Id] = [new MediaStream { Type = MediaStreamType.Video, Index = 0, Codec = "h264" }];
        return true;
    }

    private IMediaSourceManager? _mediaSources;

    public IMediaSourceManager MediaSources => _mediaSources ??= Stub<IMediaSourceManager>.Create((method, arguments) =>
        method.Name == "GetMediaStreams" && arguments is [Guid itemId]
            ? Streams.TryGetValue(itemId, out var streams) ? streams.ToList() : new List<MediaStream>()
            : null);
    public ILibraryMonitor Monitor => _monitor ??= Stub<ILibraryMonitor>.Create((method, arguments) =>
    {
        if (method.Name == "ReportFileSystemChanged")
        {
            var path = (string)arguments![0]!;
            ScanRequests.Enqueue(path);
            if (AutoScan)
                _ = Task.Run(async () =>
                {
                    await Task.Delay(50);
                    try
                    {
                        Scan(path);
                    }
                    catch (Exception error)
                    {
                        Console.Error.WriteLine("Simulated scan failed: " + error);
                    }
                });
        }

        return null;
    });

    /// <summary>
    /// While set, an item Jellyfin lists is not refreshed or probed yet (P4.FU12: an import is complete when its file is playable,
    /// not when it is listed). <see cref="RefreshAll"/> refreshes what was listed meanwhile, as Jellyfin does a moment later.
    /// </summary>
    public bool HoldRefresh { get; set; }

    private DateTime RefreshedAt(string file) =>
        HoldRefresh || file.EndsWith(".disc", StringComparison.OrdinalIgnoreCase) ? DateTime.MinValue : DateTime.UtcNow.AddMinutes(-1);

    /// <summary>Every listed item that is not refreshed yet has been refreshed and probed now.</summary>
    public void RefreshAll()
    {
        foreach (var item in _items.Values.Where(item => item is Video && item.DateLastRefreshed == DateTime.MinValue &&
                     item.Path is { } path && !path.EndsWith(".disc", StringComparison.OrdinalIgnoreCase)))
            item.DateLastRefreshed = DateTime.UtcNow.AddMinutes(-1);
    }

    /// <summary>
    /// Adds a native item for every file under <paramref name="path"/> that Jellyfin does not know yet. A placeholder item whose
    /// file is gone from the refreshed folder (a reported file refreshes its folder) is dropped, as Jellyfin's refresh drops a
    /// missing child; the fixtures rely on that only for placeholders (P1.FU25), so other items keep their earlier behaviour.
    /// </summary>
    public void Scan(string path)
    {
        Interlocked.Increment(ref Scans);
        var scope = File.Exists(path) ? Path.GetDirectoryName(path)! : path;
        foreach (var gone in _items.Values.OfType<Video>().Where(item => item.IsPlaceHolder && item.Path is { } itemPath &&
                     itemPath.StartsWith(scope + "/", StringComparison.Ordinal) && !File.Exists(itemPath)).ToArray())
            Delete(gone);
        var files = File.Exists(path) ? [path] : Directory.Exists(path) ? Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).ToArray() : [];
        foreach (var file in files.Where(file => !Path.GetFileName(file).StartsWith('.')).Order(StringComparer.Ordinal))
        {
            if (_items.Values.Any(item => item.Path == file)) continue;
            var library = Libraries.FirstOrDefault(value => file.StartsWith(value.Location + "/", StringComparison.Ordinal));
            if (library is null) continue;
            if (library.CollectionType == CollectionType.movies) AddMovie(library, file);
            else AddEpisode(library, file);
        }
    }

    /// <summary>
    /// Jellyfin's item identity for a path, as <c>ILibraryManager.GetNewItemId</c> derives it: the same file always
    /// resolves to the same identity, and the local alternate versions of a video are found through it.
    /// </summary>
    public static Guid NewItemId(string key, Type type) =>
        new(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.Unicode.GetBytes(type.FullName + key)));

    /// <summary>
    /// Adds the native item Jellyfin's movie resolver would produce for a file. A movie folder that already has a
    /// video resolves to ONE movie whose further files become its local alternate versions: each is its own native
    /// item with its own path, but the folder still holds a single Movie in every item query (12.0.0).
    /// </summary>
    public Movie AddMovie(TestLibrary library, string file, int? tmdbId = null)
    {
        var folder = Path.GetDirectoryName(file)!;
        var sibling = _items.Values.OfType<Movie>().Where(movie => Path.GetDirectoryName(movie.Path) == folder && folder != library.Location)
            .OrderBy(movie => movie.DateCreated).FirstOrDefault();
        if (sibling is not null)
        {
            AddAlternateVersion(sibling, file);
            return sibling;
        }

        var folderMatch = TmdbPattern().Match(Path.GetFileName(folder));
        var tmdb = tmdbId?.ToString(CultureInfo.InvariantCulture) ?? (folderMatch.Success ? folderMatch.Groups[1].Value : null);
        var movie = new Movie
        {
            Id = NewItemId(file, typeof(Movie)), Name = TitlePattern().Match(Path.GetFileName(folder)).Groups[1].Value.Trim(),
            Path = file, DateCreated = DateTime.UtcNow, DateLastRefreshed = RefreshedAt(file),
            // A media stub (.disc) is a placeholder movie, as Jellyfin 12 resolves it (P1.FU26).
            IsPlaceHolder = file.EndsWith(".disc", StringComparison.OrdinalIgnoreCase), RunTimeTicks = Runtime(file)?.Ticks
        };
        if (tmdb is not null) movie.ProviderIds["Tmdb"] = tmdb;
        Add(library, movie);
        return movie;
    }

    /// <summary>
    /// Attaches one more file of the same folder as a further media source of an existing movie. Jellyfin 12 types
    /// an extra version like its main item, derives its id from that type and its path, and points its owner and
    /// primary version at the main item (LibraryManager.CreateItems, 12.0.0); 10.11 typed it as a plain Video.
    /// </summary>
    private void AddAlternateVersion(Movie owner, string file)
    {
        var source = new Movie
        {
            Id = NewItemId(file, owner.GetType()), Name = Path.GetFileNameWithoutExtension(file), Path = file,
            DateCreated = DateTime.UtcNow, DateLastRefreshed = RefreshedAt(file), OwnerId = owner.Id, PrimaryVersionId = owner.Id,
            RunTimeTicks = Runtime(file)?.Ticks
        };
        // MovieResolver resolves the alternate as a file in a mixed folder and reads its own filename's id tag.
        if (TmdbPattern().Match(Path.GetFileName(file)) is { Success: true } match) source.ProviderIds["Tmdb"] = match.Groups[1].Value;
        owner.LocalAlternateVersions = [.. owner.LocalAlternateVersions, file];
        _items[source.Id] = source;
        // The owning item is what Jellyfin saves and reports; the media source has no place of its own in a library.
        _updated?.Invoke(this, new ItemChangeEventArgs { Item = owner });
    }

    /// <summary>
    /// Attaches a further file of the same season folder as a version of an existing episode, as Jellyfin 12 groups an
    /// episode's files that parse to the same season and first episode: typed like the main episode, its id derived from
    /// that type and its path, its owner and primary version the main episode (V1).
    /// </summary>
    public MediaBrowser.Controller.Entities.TV.Episode AddEpisodeVersion(MediaBrowser.Controller.Entities.TV.Episode main, string file)
    {
        var version = new MediaBrowser.Controller.Entities.TV.Episode
        {
            Id = NewItemId(file, main.GetType()), Name = Path.GetFileNameWithoutExtension(file), Path = file, SeriesId = main.SeriesId,
            ParentIndexNumber = main.ParentIndexNumber, IndexNumber = main.IndexNumber, DateCreated = DateTime.UtcNow,
            DateLastRefreshed = RefreshedAt(file), OwnerId = main.Id, PrimaryVersionId = main.Id, RunTimeTicks = Runtime(file)?.Ticks
        };
        main.LocalAlternateVersions = [.. main.LocalAlternateVersions, file];
        _items[version.Id] = version;
        _updated?.Invoke(this, new ItemChangeEventArgs { Item = main });
        return version;
    }

    private void AddEpisode(TestLibrary library, string file)
    {
        var parent = Path.GetDirectoryName(file)!;
        var parentName = Path.GetFileName(parent);
        var seriesFolder = parentName.StartsWith("Season ", StringComparison.OrdinalIgnoreCase) || parentName == "Specials"
            ? Path.GetDirectoryName(parent)! : parent;
        var series = _items.Values.OfType<TestSeries>().FirstOrDefault(value => value.Path == seriesFolder);
        if (series is null)
        {
            series = new TestSeries { Id = Guid.NewGuid(), Name = TitlePattern().Match(Path.GetFileName(seriesFolder)).Groups[1].Value.Trim(), Path = seriesFolder };
            series.PresentationUniqueKey = series.Id.ToString("N");
            if (TmdbPattern().Match(Path.GetFileName(seriesFolder)) is { Success: true } match) series.ProviderIds["Tmdb"] = match.Groups[1].Value;
            Add(library, series);
        }

        var numbering = EpisodePattern().Match(Path.GetFileName(file));
        var episode = new MediaBrowser.Controller.Entities.TV.Episode
        {
            Id = Guid.NewGuid(), Name = Path.GetFileNameWithoutExtension(file), Path = file, SeriesId = series.Id,
            // A media stub (.disc) is a placeholder episode, as Jellyfin 12 resolves it (P1.FU24).
            IsPlaceHolder = file.EndsWith(".disc", StringComparison.OrdinalIgnoreCase),
            SeriesPresentationUniqueKey = series.PresentationUniqueKey, ParentIndexNumber = numbering.Success ? int.Parse(numbering.Groups[1].Value, CultureInfo.InvariantCulture) : null,
            IndexNumber = numbering.Success ? int.Parse(numbering.Groups[2].Value, CultureInfo.InvariantCulture) : null,
            DateCreated = DateTime.UtcNow, DateLastRefreshed = RefreshedAt(file), RunTimeTicks = Runtime(file)?.Ticks
        };
        if (EpisodeTmdbId?.Invoke(file) is { } tmdb) episode.ProviderIds["Tmdb"] = tmdb.ToString(CultureInfo.InvariantCulture);
        episode.IndexNumberEnd = EpisodeLastNumber?.Invoke(file);
        lock (series.Items) series.Items.Add(episode);
        _items[episode.Id] = episode;
        _added?.Invoke(this, new ItemChangeEventArgs { Item = episode });
    }

    /// <summary>Items whose removal fails, as a database or clean-up failure in Jellyfin's DeleteItem would (Codex round 3, P1 4).</summary>
    public HashSet<Guid> Undeletable { get; } = [];

    public void Add(TestLibrary library, BaseItem item)
    {
        // Jellyfin stores every saved series' presentation key; a series made by a scenario gets its own here, as the host's do.
        if (item is MediaBrowser.Controller.Entities.TV.Series { PresentationUniqueKey: null } series) series.PresentationUniqueKey = series.Id.ToString("N");
        lock (library.Items) library.Items.Add(item);
        _items[item.Id] = item;
        _added?.Invoke(this, new ItemChangeEventArgs { Item = item });
    }

    /// <summary>Raises Jellyfin's removal event for an item the fixtures do not keep (a season), as the host announces it.</summary>
    public void Announce(BaseItem item) => _removed?.Invoke(this, new ItemChangeEventArgs { Item = item });

    /// <summary>The files under a folder, gone from disk and from the library, as Jellyfin's Delete media leaves them (no event).</summary>
    public void Forget(BaseItem item)
    {
        _items.TryRemove(item.Id, out _);
        foreach (var library in Libraries) lock (library.Items) library.Items.Remove(item);
        foreach (var series in _items.Values.OfType<TestSeries>()) lock (series.Items) series.Items.Remove(item);
    }

    /// <summary>
    /// Jellyfin's DeleteItem, as its scan calls it for a file that is gone too (Folder.ValidateChildren, 12.2): whatever its options,
    /// the item's extracted data goes with it, the trickplay folder named like its file beside it included
    /// (PathManager.GetExtractedDataPaths, ExternalDataManager.DeleteExternalItemFiles).
    /// </summary>
    public void Delete(BaseItem item)
    {
        if (item.Path is { Length: > 0 } path && Path.GetDirectoryName(path) is { } folder &&
            Path.Combine(folder, Path.ChangeExtension(Path.GetFileName(path), ".trickplay")) is var trickplay && Directory.Exists(trickplay))
            Directory.Delete(trickplay, true);
        Remove(item);
    }

    public void Remove(BaseItem item)
    {
        _items.TryRemove(item.Id, out _);
        // Removing the main item of merged versions (other items pointing at it, with no owner) promotes the oldest
        // remaining one.
        var orphans = _items.Values.OfType<Video>().Where(movie => movie.PrimaryVersionId == item.Id && movie.OwnerId.Equals(Guid.Empty))
            .OrderBy(movie => movie.DateCreated).ToArray();
        if (orphans.Length > 0)
        {
            orphans[0].PrimaryVersionId = null;
            foreach (var alternate in orphans.Skip(1)) alternate.PrimaryVersionId = orphans[0].Id;
        }

        // A removed media source leaves its owner; a removed owner lets the folder resolve afresh, so the first
        // remaining file becomes the movie and takes an identity of its own, as Jellyfin's resolver would.
        var owner = _items.Values.OfType<Video>().FirstOrDefault(candidate => item.Path is not null &&
            candidate.LocalAlternateVersions.Contains(item.Path, StringComparer.Ordinal));
        if (owner is not null)
        {
            owner.LocalAlternateVersions = owner.LocalAlternateVersions.Where(path =>
                !string.Equals(path, item.Path, StringComparison.Ordinal)).ToArray();
            _updated?.Invoke(this, new ItemChangeEventArgs { Item = owner });
        }

        // Removing a main item promotes its first remaining file version, which keeps its own item and id; the
        // other versions move to it (LibraryManager.DeleteItem, 12.0.0).
        (Movie Item, TestLibrary Home)? promoted = null;
        if (item is Movie { LocalAlternateVersions: { Length: > 0 } remaining } main && LibraryOf(item) is { } home &&
            remaining.Select(path => _items.GetValueOrDefault(NewItemId(path, main.GetType()))).OfType<Movie>().ToArray() is
                { Length: > 0 } versions)
        {
            var movie = versions[0];
            movie.PrimaryVersionId = null;
            movie.OwnerId = Guid.Empty;
            movie.Name = item.Name;
            movie.LocalAlternateVersions = remaining.Where(path => !string.Equals(path, movie.Path, StringComparison.Ordinal)).ToArray();
            foreach (var (key, value) in item.ProviderIds) movie.ProviderIds[key] = value;
            foreach (var version in versions.Skip(1)) version.PrimaryVersionId = version.OwnerId = movie.Id;
            promoted = (movie, home);
        }

        foreach (var library in Libraries) lock (library.Items) library.Items.Remove(item);
        foreach (var series in _items.Values.OfType<TestSeries>()) lock (series.Items) series.Items.Remove(item);
        _removed?.Invoke(this, new ItemChangeEventArgs { Item = item });
        if (promoted is { } resolved) Add(resolved.Home, resolved.Item);
    }

    private TestLibrary? LibraryOf(BaseItem item)
    {
        var path = item is MediaBrowser.Controller.Entities.TV.Episode episode && _items.GetValueOrDefault(episode.SeriesId) is { } series
            ? series.Path : item.Path;
        return Libraries.FirstOrDefault(library => path is not null && path.StartsWith(library.Location + "/", StringComparison.Ordinal));
    }

    private IReadOnlyList<BaseItem> Query(InternalItemsQuery query)
    {
        // Jellyfin 12 leaves every version but the main one out of item queries (BaseItemRepository, 12.0.0).
        IEnumerable<BaseItem> items = query.IncludeAlternateVersions || query.IncludeOwnedItems ? _items.Values
            : _items.Values.Where(item => item is not Video { PrimaryVersionId: not null });
        if (query.Path is { Length: > 0 } exact) items = items.Where(item => string.Equals(item.Path, exact, StringComparison.Ordinal));
        if (!query.ParentId.Equals(Guid.Empty)) items = items.Where(item => LibraryOf(item)?.Id == query.ParentId);
        if (query.IncludeItemTypes.Length > 0)
            items = items.Where(item => query.IncludeItemTypes.Contains(item switch
            {
                Movie => BaseItemKind.Movie,
                Series => BaseItemKind.Series,
                MediaBrowser.Controller.Entities.TV.Episode => BaseItemKind.Episode,
                _ => BaseItemKind.Folder
            }));
        if (query.AncestorIds.Length > 0)
            items = items.OfType<MediaBrowser.Controller.Entities.TV.Episode>().Where(episode => query.AncestorIds.Contains(episode.SeriesId));
        if (query.ItemIds.Length > 0) items = items.Where(item => query.ItemIds.Contains(item.Id));
        if (query.HasAnyProviderId is { Count: > 0 } providers)
            items = items.Where(item => providers.Any(provider => item.ProviderIds.GetValueOrDefault(provider.Key) == provider.Value));
        if (query.SeriesPresentationUniqueKey is { } seriesKey)
            items = items.OfType<MediaBrowser.Controller.Entities.TV.Episode>().Where(episode => episode.SeriesPresentationUniqueKey == seriesKey);
        if (query.IsPlayed == true && query.User is { } viewer) items = items.Where(item => Played.ContainsKey((viewer.Id, item.Id)));
        if (query.PresentationUniqueKey is { } group)
            items = items.OfType<Movie>().Where(movie => (movie.PrimaryVersionId ?? movie.Id).ToString("N") == group);
        return items.OrderBy(item => item.Name, StringComparer.Ordinal).ThenBy(item => item.Id)
            .Skip(query.StartIndex ?? 0).Take(query.Limit ?? int.MaxValue).ToArray();
    }

    private object? LibraryCall(MethodInfo method, object?[]? arguments)
    {
        switch (method.Name)
        {
            // A file's item, as Jellyfin's index answers by path (P4.FU12); the fixtures keep no folder items for seasons.
            case "FindByPath": return arguments![1] is true ? null : _items.Values.FirstOrDefault(item => string.Equals(item.Path, (string)arguments![0]!, StringComparison.Ordinal));
            case "GetUserRootFolder": return new TestRoot(UserLibraries);
            case "get_IsScanRunning": return ScanRunning;
            case "GetVirtualFolders":
                var folders = Libraries.Select(folder => new VirtualFolderInfo
                {
                    ItemId = folder.Id.ToString(), Name = folder.Name, Locations = [folder.Location],
                    CollectionType = folder.CollectionType == CollectionType.tvshows ? CollectionTypeOptions.tvshows
                        : folder.CollectionType == CollectionType.homevideos ? CollectionTypeOptions.homevideos : CollectionTypeOptions.movies,
                    // Jellyfin answers with the library's configured paths too (its options.xml).
                    LibraryOptions = new MediaBrowser.Model.Configuration.LibraryOptions { PathInfos = [new MediaBrowser.Model.Configuration.MediaPathInfo(folder.Location)] }
                }).ToList();
                return VirtualFoldersHook is { } hook ? hook(folders) : folders;
            case "GetNewItemId": return NewItemId((string)arguments![0]!, (Type)arguments[1]!);
            case "GetLocalAlternateVersionIds":
                // The file versions Jellyfin has linked to a video: an item exists for each of its extra paths.
                var video = (Video)arguments![0]!;
                return video.LocalAlternateVersions.Select(path => NewItemId(path, video.GetType()))
                    .Where(versionId => _items.ContainsKey(versionId)).ToArray();
            case "GetLinkedAlternateVersions": return Array.Empty<Video>();
            // The host's scan exclusions as far as these fixtures use them: Jellyfin's IgnorePatterns leave out every dot file
            // ("**/.*"), macOS "._" sidecars included.
            case "IgnoreFile": return ((MediaBrowser.Model.IO.FileSystemMetadata)arguments![0]!).Name.StartsWith('.');
            case "GetItemById":
            // The stored item: these fixtures keep one instance per item, so it is the same one (Q16 review P2-2).
            case "RetrieveItem":
                var id = (Guid)arguments![0]!;
                if (FailingRead?.Invoke(id) == true) throw new InvalidOperationException("injected: the item could not be read");
                var found = Libraries.FirstOrDefault(library => library.Id == id) as BaseItem ?? _items.GetValueOrDefault(id);
                return method.Name == "RetrieveItem" && found is not null && ItemRetrieved is { } retrieve ? retrieve(found) : found;
            case "GetItemList":
                if (arguments![0] is InternalItemsQuery { IsFolder: false, IncludeOwnedItems: true, ParentId: var under } && under == Guid.Empty) Interlocked.Increment(ref WholeReads);
                return Query((InternalItemsQuery)arguments![0]!);
            // An ids-only library listing (LibraryAccess.GetNativeItemIds) answers what that library's own listing answers.
            case "GetItemIds":
                var idsQuery = (InternalItemsQuery)arguments![0]!;
                var shelf = Libraries.FirstOrDefault(value => idsQuery.AncestorIds.Contains(value.Id) || idsQuery.TopParentIds.Contains(value.Id));
                if (shelf is null)
                {
                    // Jellyfin's GetItemIds applies the user's restrictions (AddUserToQuery): blocked tags hide an item, as the
                    // series' own listing does (a series' episode ids, LibraryAccess.GetEpisodeIds).
                    var hidden = idsQuery.User?.GetPreference(Jellyfin.Database.Implementations.Enums.PreferenceKind.BlockedTags) ?? [];
                    return Query(idsQuery).Where(item => !(item.Tags ?? []).Intersect(hidden, StringComparer.OrdinalIgnoreCase).Any())
                        .Select(item => item.Id).ToList();
                }

                return shelf.GetItemList(new InternalItemsQuery(idsQuery.User)
                {
                    IncludeItemTypes = idsQuery.IncludeItemTypes, Recursive = true, IsVirtualItem = false
                }).Select(item => item.Id).ToList();
            case "GetCount": return Query((InternalItemsQuery)arguments![0]!).Count;
            case "GetCollectionFolders":
            {
                // As Jellyfin 12.4 answers (LibraryManager.GetCollectionFolders): the item's top physical folder is matched against
                // each library's own folders, so a library over the same folder is listed and one over a folder above it is not.
                var shown = (BaseItem)arguments![0]!;
                var owner = LibraryOf(shown);
                return Libraries.Where(folder => folder == owner || owner is not null && folder.Location == owner.Location)
                    .Cast<Folder>().ToList();
            }
            case "DeleteItem":
                if (Undeletable.Contains(((BaseItem)arguments![0]!).Id)) throw new IOException("Injected item removal failure");
                Delete((BaseItem)arguments![0]!);
                return null;
            // Jellyfin saving an item (the placeholder sync stamps a stub's date and runtime, P1.FU24): the fixtures keep the
            // one instance, so there is nothing more to store.
            case "UpdateItemAsync": return Task.CompletedTask;
            case "add_ItemAdded": _added += (EventHandler<ItemChangeEventArgs>)arguments![0]!; return null;
            case "remove_ItemAdded": _added -= (EventHandler<ItemChangeEventArgs>)arguments![0]!; return null;
            case "add_ItemUpdated": _updated += (EventHandler<ItemChangeEventArgs>)arguments![0]!; return null;
            case "remove_ItemUpdated": _updated -= (EventHandler<ItemChangeEventArgs>)arguments![0]!; return null;
            case "add_ItemRemoved": _removed += (EventHandler<ItemChangeEventArgs>)arguments![0]!; return null;
            case "remove_ItemRemoved": _removed -= (EventHandler<ItemChangeEventArgs>)arguments![0]!; return null;
            default: return null;
        }
    }

    [GeneratedRegex(@"\[tmdbid-(\d+)\]")]
    private static partial Regex TmdbPattern();

    [GeneratedRegex(@"^([^\[(]+)")]
    private static partial Regex TitlePattern();

    [GeneratedRegex(@"S(\d{1,2})E(\d{1,3})", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodePattern();
}

/// <summary>The users and libraries the plugin host sees.</summary>
internal sealed class World
{
    public required User Admin { get; init; }
    public required User RestrictedAdmin { get; init; }
    public required User Ordinary { get; init; }
    public required User MoviesOnly { get; init; }
    public required TestLibrary Movies { get; init; }
    public required TestLibrary Tv { get; init; }
    public required TestLibrary Far { get; init; }
    public required string Folder { get; init; }
    public required NativeWorld Native { get; init; }

    public IEnumerable<User> Users => [Admin, RestrictedAdmin, Ordinary, MoviesOnly];
}

/// <summary>One running plugin host over real Kestrel, authentication, authorization, MVC, EF migrations and SQLite.</summary>
internal sealed class PluginHost : IAsyncDisposable
{
    public required WebApplication App { get; init; }
    public required Uri Address { get; init; }

    public HttpClient Client(User? user, bool admin)
    {
        var client = new HttpClient { BaseAddress = Address, Timeout = TimeSpan.FromSeconds(60) };
        if (user is not null) client.DefaultRequestHeaders.Add("X-Test-User", user.Id.ToString());
        if (admin) client.DefaultRequestHeaders.Add("X-Test-Role", "admin");
        return client;
    }

    public T Service<T>() where T : notnull => App.Services.GetRequiredService<T>();

    public static async Task<PluginHost> StartAsync(World world, string dbPath, ShiftedTimeProvider time, CapturingLoggerProvider logs,
        PluginConfiguration configuration, Func<IServiceProvider, ITaskManager>? taskManager = null)
    {
        var users = Stub<IUserManager>.Create((method, args) => method.Name switch
        {
            "GetUserById" => world.Users.SingleOrDefault(user => user.Id == (Guid)args![0]!),
            "GetUsers" => world.Users.ToArray(),
            _ => null
        });
        var localization = Stub<ILocalizationManager>.Create((_, _) => null);
        var serverConfiguration = Stub<IServerConfigurationManager>.Create((method, _) => method.Name == "get_Configuration"
            ? new ServerConfiguration { SortRemoveWords = ["the", "a"], SortRemoveCharacters = [], SortReplaceCharacters = [] } : null);
        // Every native item reads as finished by every user: completion evidence exists as soon as an item is bound.
        var userData = Stub<IUserDataManager>.Create((method, args) =>
        {
            if (method.Name == "GetUserData" && args?[1] is BaseItem item)
                return world.Native.UserDataReading?.Invoke(((User)args[0]!).Id, item) ??
                    (world.Native.UserData.TryGetValue((((User)args[0]!).Id, item.Id), out var stored) ? stored
                    : new UserItemData { Key = item.Id.ToString("N"), Played = true, LastPlayedDate = time.GetUtcNow().UtcDateTime });
            if (method.Name == "GetUserDataBatch" && args is [IReadOnlyList<BaseItem> listed, User reader])
                return listed.ToDictionary(item => item.Id, item => world.Native.UserDataCache.GetOrAdd((reader.Id, item.Id), _ =>
                    world.Native.UserData.TryGetValue((reader.Id, item.Id), out var stored) ? stored
                    : new UserItemData { Key = item.Id.ToString("N"), Played = true, LastPlayedDate = time.GetUtcNow().UtcDateTime }));
            // A save is recorded and stored on the item, as Jellyfin stores a user data row for it (the watched restore, P1.FU27).
            if (method.Name == "SaveUserData" && args is [User saver, BaseItem saved, UserItemData data, ..])
            {
                world.Native.UserDataSaving?.Invoke(saver.Id, saved.Id);
                world.Native.UserDataCache[(saver.Id, saved.Id)] = data;
                if (world.Native.UserData.ContainsKey((saver.Id, saved.Id))) world.Native.UserData[(saver.Id, saved.Id)] = data;
                world.Native.SavedUserData.Enqueue((saver.Id, saved.Id, data));
                saved.UserData = [.. saved.UserData ?? [], new UserData { ItemId = saved.Id, UserId = saver.Id, CustomDataKey = data.Key ?? saved.Id.ToString("N"),
                    Played = data.Played, LastPlayedDate = data.LastPlayedDate, Item = null!, User = null! }];
            }

            return null;
        });
        // A session plays an item while the run says so: its media source names the item, as a client's play state does.
        ISessionManager? sessionManager = null;
        var sessions = sessionManager = Stub<ISessionManager>.Create((method, args) =>
        {
            if (method.Name == "get_Sessions") return ReadSessions();
            // The early LibraryChanged message (P4.FU12) is kept, with who it went to.
            if (method.Name == "SendMessageToUserSessions" && args is [List<Guid> recipients, SessionMessageType type, object data, ..])
            {
                world.Native.SessionMessages.Enqueue((recipients.ToArray(), type, data));
                return Task.CompletedTask;
            }

            return null;
        });
        SessionInfo[] ReadSessions()
        {
            world.Native.SessionsRead?.Invoke();
            var playing = world.Native.Playing.Keys.Select(id => new SessionInfo(sessionManager!, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)
            {
                PlayState = new MediaBrowser.Model.Session.PlayerStateInfo { MediaSourceId = id.ToString("N") }
            });
            var connected = world.Native.Connected.Keys.Select(user => new SessionInfo(sessionManager!, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)
            {
                UserId = user
            });
            return playing.Concat(connected).ToArray();
        }

        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            ContentRootPath = world.Folder, ApplicationName = typeof(QueueController).Assembly.FullName
        });
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders().AddProvider(logs).SetMinimumLevel(LogLevel.Debug);
        builder.Services.AddControllers().AddApplicationPart(typeof(QueueController).Assembly).AddJsonOptions(options =>
        {
            // Match the pinned Jellyfin host's serializer defaults; plugin DTOs name their own properties.
            var defaults = Jellyfin.Extensions.Json.JsonDefaults.PascalCaseOptions;
            options.JsonSerializerOptions.PropertyNamingPolicy = defaults.PropertyNamingPolicy;
            options.JsonSerializerOptions.DefaultIgnoreCondition = defaults.DefaultIgnoreCondition;
            foreach (var converter in defaults.Converters) options.JsonSerializerOptions.Converters.Add(converter);
        });
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuthentication>("Test", null);
        builder.Services.AddAuthorization(options => options.AddPolicy(Policies.RequiresElevation, policy => policy.RequireRole("admin")));
        builder.Services.AddHttpClient();
        builder.Services.AddTransient(_ => new ModDbContext(dbPath));
        builder.Services.AddSingleton<DatabaseInitializer>();
        builder.Services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<DatabaseInitializer>());
        builder.Services.AddSingleton<ReconciliationLibraryLock>();
        builder.Services.AddSingleton<ReconciliationRunGate>();
        builder.Services.AddSingleton(new LibraryWriteBudget(TimeSpan.FromSeconds(2)));
        builder.Services.AddSingleton<RetentionExecutionGate>();
        builder.Services.AddSingleton<RetentionRunGate>();
        builder.Services.AddSingleton<MediaStorageIdentity>();
        builder.Services.AddSingleton<UnixFileInspector>();
        builder.Services.AddSingleton(users);
        builder.Services.AddSingleton(world.Native.Library);
        builder.Services.AddSingleton(world.Native.Monitor);
        // The discovery Jellyfin is made to do after the plugin writes files: the simulated library looks at the folders (P4.FU12).
        builder.Services.AddSingleton<IMediaDiscovery>(_ => new SimulatedDiscovery(world.Native));
        builder.Services.AddSingleton<LibraryNotifications>();
        builder.Services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<LibraryNotifications>());
        // The suite runs its placeholder syncs itself (Sync Now, the entry's sync); start-up does not add one.
        DeleteRepair.SyncAtStart = false;
        builder.Services.AddSingleton<IHostedService, DeleteRepair>();
        builder.Services.AddSingleton(world.Native.MediaSources);
        builder.Services.AddSingleton(userData);
        builder.Services.AddSingleton(sessions);
        builder.Services.AddSingleton(localization);
        builder.Services.AddTransient(_ => new LibraryAccess(users, world.Native.Library, localization));
        builder.Services.AddTransient(_ => new CatalogSortName(serverConfiguration));
        // The importer reads the host's library monitor delay to time its scan escalation (P5.I5).
        builder.Services.AddSingleton(serverConfiguration);
        builder.Services.AddTransient(provider => new TmdbClient(provider.GetRequiredService<IHttpClientFactory>(),
            () => configuration, provider.GetRequiredService<ILogger<TmdbClient>>()));
        builder.Services.AddSingleton(new RetentionConfigurationSource(() => configuration));
        builder.Services.AddSingleton<TimeProvider>(time);
        // The production Phase 2 and 3 services that import relies on: the one matcher, retention and its gates.
        builder.Services.AddTransient<ReconciliationService>();
        builder.Services.AddTransient<JellyfinNativeTitleSource>();
        builder.Services.AddTransient<JellyfinItemReconciliationRunner>();
        builder.Services.AddTransient<RetentionPolicyService>();
        builder.Services.AddTransient<RetentionCompletionService>();
        builder.Services.AddTransient<RetentionEvaluator>();
        // As production registers it: with the secret store, so a client chosen in the settings is read with its saved password.
        builder.Services.AddTransient(provider => new TransmissionSeedClient(provider.GetRequiredService<IHttpClientFactory>(),
            () => configuration, provider.GetRequiredService<UnixFileInspector>(),
            provider.GetRequiredService<ILogger<TransmissionSeedClient>>(), provider.GetRequiredService<AcquisitionSecretStore>()));
        builder.Services.AddTransient<RetentionPreviewService>();
        builder.Services.AddTransient<DiskSpaceReader>();
        builder.Services.AddTransient<DiskSpaceTitles>();
        builder.Services.AddTransient<RetentionLiveCheck>();
        builder.Services.AddTransient<RetentionExecutor>();
        builder.Services.AddTransient<JellyfinMod.Services.Placeholders.PlaceholderService>();
        // The stubs line's files go once at start, before any placeholder item is made (review P1-1); the suite also runs it itself.
        builder.Services.AddSingleton<JellyfinMod.Services.Placeholders.PlaceholderStubCleanup>();
        builder.Services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<JellyfinMod.Services.Placeholders.PlaceholderStubCleanup>());
        builder.Services.AddTransient<JellyfinMod.Services.Placeholders.PlaceholderWatchedRestore>();
        builder.Services.AddTransient<RetentionRunner>();
        if (taskManager is not null) builder.Services.AddSingleton(taskManager);
        else builder.Services.AddSingleton(Stub<ITaskManager>.Create((_, _) => null));
        builder.Services.AddSingleton(provider => new LibraryEventListener(world.Native.Library,
            provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<ILogger<LibraryEventListener>>(),
            TimeSpan.FromMilliseconds(100), provider.GetRequiredService<DatabaseInitializer>()));
        builder.Services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<LibraryEventListener>());
        // The production acquisition and import registrations, then only the documented bounds the test shortens.
        AcquisitionServices.Add(builder.Services, () => world.Folder);
        AcquisitionServices.AddHostedServices(builder.Services);
        ImportServices.Add(builder.Services);
        ImportServices.AddHostedServices(builder.Services);
        JellyfinMod.Services.Automation.AutomationServices.Add(builder.Services);
        builder.Services.AddSingleton(new GrabHoldOptions(TimeSpan.FromMilliseconds(300)));
        builder.Services.AddSingleton(new TorznabOptions(TimeSpan.FromSeconds(5), 3, 4));

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        for (var attempt = 0; !app.Services.GetRequiredService<DatabaseInitializer>().IsReady; attempt++)
        {
            if (attempt > 200) throw new InvalidOperationException("Database did not become ready");
            await Task.Delay(50);
        }

        var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        return new PluginHost { App = app, Address = address };
    }

    public async ValueTask DisposeAsync()
    {
        // The listener is stopped once by hand and again by the host, as a failed start followed by shutdown would.
        await App.Services.GetRequiredService<LibraryEventListener>().StopAsync(CancellationToken.None);
        await App.StopAsync();
        await App.DisposeAsync();
    }
}

/// <summary>Loopback-only test authentication; never part of the plugin assembly.</summary>
public sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    /// <inheritdoc />
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Guid.TryParse(Request.Headers["X-Test-User"], out var userId)) return Task.FromResult(AuthenticateResult.NoResult());
        var identity = new ClaimsIdentity([new Claim("Jellyfin-UserId", userId.ToString()),
            new Claim(ClaimTypes.Role, Request.Headers["X-Test-Role"].ToString())], "Test");
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "Test")));
    }
}

/// <summary>Minimal host interface test double for Jellyfin services the plugin reads.</summary>
public class Stub<T> : DispatchProxy where T : class
{
    private Func<MethodInfo, object?[]?, object?> _callback = null!;

    /// <summary>Creates a test double.</summary>
    public static T Create(Func<MethodInfo, object?[]?, object?> callback)
    {
        var instance = DispatchProxy.Create<T, Stub<T>>();
        ((Stub<T>)(object)instance)._callback = callback;
        return instance;
    }

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => _callback(targetMethod!, args);
}

namespace PhaseFiveFixtures
{
    // Jellyfin derives an item's kind from its type name (BaseItem.GetBaseItemKind), so the fixtures keep the names of
    // the host types they extend.

    /// <summary>A real movie/TV library folder backed by a real directory on disk.</summary>
    internal sealed class CollectionFolder : MediaBrowser.Controller.Entities.CollectionFolder
    {
        public string Location { get; init; } = string.Empty;
        public List<BaseItem> Items { get; } = [];

        protected override MediaBrowser.Model.Querying.QueryResult<BaseItem> GetItemsInternal(InternalItemsQuery query)
        {
            BaseItem[] items;
            lock (Items) items = Items.ToArray();
            return new() { Items = items, TotalRecordCount = items.Length };
        }
    }

    /// <summary>A native series whose episodes the fixture adds as the scan finds them.</summary>
    internal sealed class Series : MediaBrowser.Controller.Entities.TV.Series
    {
        public List<BaseItem> Items { get; } = [];

        // Like Jellyfin, a user's blocked tags hide an episode from that user's queries.
        protected override MediaBrowser.Model.Querying.QueryResult<BaseItem> GetItemsInternal(InternalItemsQuery query)
        {
            BaseItem[] items;
            lock (Items) items = Items.ToArray();
            var blocked = query.User?.GetPreference(Jellyfin.Database.Implementations.Enums.PreferenceKind.BlockedTags) ?? [];
            if (blocked.Length > 0)
                items = items.Where(item => !(item.Tags ?? []).Intersect(blocked, StringComparer.OrdinalIgnoreCase).Any()).ToArray();
            return new() { Items = items, TotalRecordCount = items.Length };
        }
    }
}

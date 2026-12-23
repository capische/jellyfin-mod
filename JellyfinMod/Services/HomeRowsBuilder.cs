using System.Globalization;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using JellyfinMod.Services.Placeholders;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Library;
using MediaBrowser.Model.Querying;
using User = Jellyfin.Database.Implementations.Entities.User;

namespace JellyfinMod.Services;

/// <summary>
/// Builds Home's Continue Watching and Start Watching rows on the server (nr.t5), as the browser built them before from Jellyfin's
/// own feeds (<c>useContinueWatching.ts</c>, <c>HomeMergedRow.tsx</c>'s Start Watching): the same reads, order, filters,
/// de-duplication and limits, with what the stock controllers and the plugin's <c>PlaceholderFilter</c> add to those feeds. Kept per
/// user by <see cref="HomeRowsCache"/>. Read-only.
/// </summary>
public sealed class HomeRowsBuilder(ILibraryManager library, ITVSeriesManager tv, IUserViewManager views, IDtoService dto,
    IUserDataManager userData, LibraryAccess access, LeanItemQueries? lean = null)
{
    /// <summary>How many of the user's most recently played episodes one read takes to date every Next Up show (as the web did).</summary>
    private const int RecentEpisodes = 100;

    /// <summary>
    /// Continue Watching's cards: the 24 most recent of the user's watch activity (the user, 2026-12-10). Each feed is read this deep,
    /// so the cap drops the oldest activity rather than a whole feed's tail: before, Resume was read 12 deep, and a 13th in-progress
    /// title never reached the merge however recently it was played.
    /// </summary>
    private const int ContinueCards = 24;

    private static readonly ImageType[] ImageTypes = [ImageType.Primary, ImageType.Backdrop, ImageType.Thumb];

    /// <summary>
    /// Resume (24, video, newest played first, placeholders left out) and Next Up (48, and on when placeholders took too many places;
    /// the user's Next Up cutoff and rewatching, placeholders kept), merged: a resumed item wins, then newest first by the user's
    /// latest watch activity (the user, 2026-12-10: finish episode 5 and episode 6 comes first), a resumed item by when it was last played, a Next Up episode by when the user last
    /// played any episode of its show, each falling back to when the item was added; the first 24 cards with a file. A placeholder
    /// next episode is kept where it sorts but not counted, since the row leaves out a show's placeholder when New Releases shows that
    /// show (D284 narrowed, 2026-11-28), and one it keeps is drawn beside the 24.
    /// </summary>
    public HomeAnswer ContinueWatching(User user, bool resume, bool nextUp, DateTime? nextUpDateCutoff, bool rewatching)
    {
        var timing = new Timing();
        var options = new DtoOptions
        {
            Fields = [ItemFields.PrimaryImageAspectRatio, ItemFields.DateCreated, ItemFields.Overview],
            EnableImages = true, ImageTypeLimit = 1, ImageTypes = ImageTypes
        };
        // Resume and Next Up are independent reads: they run side by side (each step's own time in Server-Timing).
        var resumeRead = Task.Run(() => Timed(() => Resume(user, resume, options)));
        var nextRead = Task.Run(() => Timed(() => NextUp(user, nextUp, nextUpDateCutoff, rewatching, options)));
        Task.WaitAll(resumeRead, nextRead);
        var (resumed, resumeMs) = resumeRead.Result;
        var (next, nextMs) = nextRead.Result;
        timing.Add("resume", resumeMs);
        timing.Add("nextup", nextMs);
        timing.Mark("feeds");
        // When the user last played each show, from their most recently played episodes; a show cut off from a batch full of dated
        // plays is read on its own.
        var showPlayed = new Dictionary<Guid, DateTime>();
        if (next.Count > 0 && lean is { Available: true })
        {
            // The same dates in one query: the latest play of the user's episodes under each Next Up show (what the batch and the
            // reads per show found: the newest dated episode of the show).
            showPlayed = lean.LastPlayedBySeries(user, next.OfType<MediaBrowser.Controller.Entities.TV.Episode>().Select(episode => episode.SeriesId)
                .Where(id => id != Guid.Empty).Distinct().ToList());
        }
        else if (next.Count > 0)
        {
            var recent = library.GetItemList(new InternalItemsQuery(user)
            {
                Recursive = true, IncludeItemTypes = [BaseItemKind.Episode], OrderBy = [(ItemSortBy.DatePlayed, SortOrder.Descending)],
                Limit = RecentEpisodes, DtoOptions = new DtoOptions(false) { EnableImages = false }
            });
            DateTime? lastDate = null;
            foreach (var episode in recent)
            {
                lastDate = LastPlayed(user, episode);
                if (episode is MediaBrowser.Controller.Entities.TV.Episode { SeriesId: var seriesId } && seriesId != Guid.Empty &&
                    lastDate is { } played && !showPlayed.ContainsKey(seriesId))
                    showPlayed[seriesId] = played;
            }

            var complete = recent.Count < RecentEpisodes || lastDate is null;
            if (!complete)
            {
                foreach (var seriesId in next.OfType<MediaBrowser.Controller.Entities.TV.Episode>().Select(episode => episode.SeriesId)
                             .Where(id => id != Guid.Empty && !showPlayed.ContainsKey(id)).Distinct().ToList())
                {
                    var latest = library.GetItemList(new InternalItemsQuery(user)
                    {
                        AncestorIds = [seriesId], Recursive = true, IncludeItemTypes = [BaseItemKind.Episode],
                        OrderBy = [(ItemSortBy.DatePlayed, SortOrder.Descending)], Limit = 1,
                        DtoOptions = new DtoOptions(false) { EnableImages = false }
                    }).FirstOrDefault();
                    if (latest is not null && LastPlayed(user, latest) is { } date) showPlayed[seriesId] = date;
                }
            }
        }

        timing.Mark("dates");
        var byId = new Dictionary<Guid, BaseItem>();
        var order = new List<BaseItem>();
        var resumedIds = new HashSet<Guid>();
        foreach (var item in resumed)
            if (byId.TryAdd(item.Id, item))
            {
                order.Add(item);
                resumedIds.Add(item.Id);
            }

        foreach (var item in next)
            if (byId.TryAdd(item.Id, item)) order.Add(item);
        DateTime? SortKey(BaseItem item)
        {
            var played = LastPlayed(user, item);
            if (resumedIds.Contains(item.Id)) return played ?? Created(item);
            DateTime? show = item is MediaBrowser.Controller.Entities.TV.Episode episode && showPlayed.TryGetValue(episode.SeriesId, out var date)
                ? date
                : null;
            return Later(show, played) ?? Created(item);
        }

        // Stable, newest first, a missing date last (the web's sort). Placeholders ride along uncounted (see above).
        var kept = new List<BaseItem>();
        var cards = 0;
        foreach (var item in order.Select(item => (Item: item, Key: SortKey(item))).OrderByDescending(pair => pair.Key ?? DateTime.MinValue)
                     .Select(pair => pair.Item))
        {
            if (cards == ContinueCards) break;
            // Jellyfin leaves a card this user may not see out of its answer, so it takes no other's place (Codex review 2026-12-23, P3 8).
            if (!Shown(user, item)) continue;
            kept.Add(item);
            if (IsOnDisk(item)) cards++;
        }

        var items = dto.GetBaseItemDtos(kept, options, user);
        timing.Mark("cards");
        return new HomeAnswer(new QueryResult<BaseItemDto>(items), timing.Header());
    }

    /// <summary>
    /// Each asked library's Latest (16, grouped, played left out when the user hides them, placeholders left out), only what has a
    /// file (a series or season with nothing but placeholder episodes, or none, is left out), newest added first, one card per title
    /// and per series, the first 24. Only the user's own views and libraries are asked.
    /// </summary>
    public HomeAnswer StartWatching(User user, IReadOnlyList<Guid> libraryIds)
    {
        var timing = new Timing();
        // The user's views as /UserViews lists them (a library grouped into a Movies or Shows view is that view: Latest reads every
        // library in it, as the web's Latest read did), and the user's movie and TV libraries themselves.
        var readable = access.GetLibraries(user, "movie").Concat(access.GetLibraries(user, "series")).Select(folder => folder.Id)
            .Concat((views.GetUserViews(new UserViewQuery { User = user, IncludeExternalContent = true }) ?? []).Select(view => view.Id)).ToHashSet();
        var options = new DtoOptions
        {
            Fields = [ItemFields.PrimaryImageAspectRatio, ItemFields.DateCreated, ItemFields.ProviderIds],
            EnableImages = true, ImageTypeLimit = 1, ImageTypes = ImageTypes
        };
        // Each library's Latest is its own read: they run side by side, and their cards are kept in the asked order.
        var known = new System.Collections.Concurrent.ConcurrentDictionary<Guid, bool>();
        var reads = libraryIds.Where(readable.Contains).Distinct().Select(libraryId => Task.Run(() => Latest(user, libraryId, options, known)))
            .ToArray();
        Task.WaitAll(reads);
        var found = reads.SelectMany(read => read.Result).ToList();
        timing.Mark("latest");
        var withFile = lean is { Available: true } ? WithFile(user, found.Where(item => !known.ContainsKey(item.Id)).ToList(), lean) : null;
        withFile?.UnionWith(known.Keys);
        var onDisk = found.Where(item => item.IsPlaceHolder != true && (item.Type is not (BaseItemKind.Series or BaseItemKind.Season) ||
                (withFile?.Contains(item.Id) ?? HasFile(user, item.Id))))
            .ToList()
            .OrderByDescending(item => item.DateCreated ?? DateTime.MinValue).ThenBy(item => item.Id.ToString("N"), StringComparer.Ordinal);
        timing.Mark("files");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var kept = new List<BaseItemDto>();
        foreach (var item in onDisk)
        {
            var keys = (item.ProviderIds ?? new Dictionary<string, string>())
                .Where(pair => !string.IsNullOrEmpty(pair.Value) && pair.Key.ToLowerInvariant() is "tmdb" or "tvdb" or "imdb")
                .Select(pair => $"{item.Type}:{pair.Key.ToLowerInvariant()}:{pair.Value}").ToList();
            if (keys.Count == 0) keys.Add("native:" + item.Id.ToString("N"));
            // Latest lists new episodes and seasons, each drawn as its series' card: one card per series, the newest.
            var series = item.Type == BaseItemKind.Series ? item.Id : item.SeriesId;
            if (series is { } seriesId && seriesId != Guid.Empty) keys.Add("series:" + seriesId.ToString("N"));
            var duplicate = keys.Any(seen.Contains);
            seen.UnionWith(keys);
            if (!duplicate) kept.Add(item);
            if (kept.Count == 24) break;
        }

        timing.Mark("cards");
        return new HomeAnswer(new QueryResult<BaseItemDto>(kept), timing.Header());
    }

    /// <summary>Whether Jellyfin holds an episode file of this series or season the user may see (not a placeholder, not virtual).</summary>
    private bool HasFile(User user, Guid folderId) => library.GetItemIds(new InternalItemsQuery(user)
    {
        AncestorIds = [folderId], Recursive = true, IncludeItemTypes = [BaseItemKind.Episode], IsVirtualItem = false, IsPlaceHolder = false,
        Limit = 1
    }).Count > 0;

    /// <summary>
    /// <see cref="HasFile"/> for every series and season card in one query: the series and seasons that hold an episode file the
    /// user may see.
    /// </summary>
    private static HashSet<Guid> WithFile(User user, IReadOnlyList<BaseItemDto> items, LeanItemQueries queries)
    {
        var folders = items.Where(item => item.Type is BaseItemKind.Series or BaseItemKind.Season).Select(item => item.Id).Distinct().ToArray();
        if (folders.Length == 0) return [];
        var rows = queries.Query(user, new InternalItemsQuery(user)
        {
            AncestorIds = folders, Recursive = true, IncludeItemTypes = [BaseItemKind.Episode], IsVirtualItem = false, IsPlaceHolder = false,
            GroupByPresentationUniqueKey = false
        }, (episodes, _) => episodes.Select(episode => new { episode.SeriesId, episode.SeasonId }).Distinct());
        return rows.SelectMany(row => new[] { row.SeriesId, row.SeasonId }).OfType<Guid>().Where(folders.Contains).ToHashSet();
    }

    /// <summary>One library's Latest as UserLibraryController.GetLatestMedia answers it, placeholders left out.</summary>
    /// <remarks>A group whose new items include an episode file the user may see holds a file: it goes into <paramref name="withFile"/>,
    /// so the file check need not ask for it.</remarks>
    private List<BaseItemDto> Latest(User user, Guid libraryId, DtoOptions options, System.Collections.Concurrent.ConcurrentDictionary<Guid, bool> withFile)
    {
        var found = new List<BaseItemDto>();
        // UserLibraryController.GetLatestMedia: a group of more than one item is drawn as its parent, with the count.
        var latest = views.GetLatestItems(new LatestItemsQuery
        {
            GroupItems = true, Limit = 16, ParentId = libraryId, User = user, IsPlayed = user.HidePlayedInLatest ? false : null,
            IncludeItemTypes = []
        }, options);
        var resolved = new BaseItem[latest.Count];
        var counts = new int[latest.Count];
        for (var index = 0; index < latest.Count; index++)
        {
            var (parent, children) = (latest[index].Item1, latest[index].Item2);
            resolved[index] = children[0];
            if (parent is not null && (children.Count > 1 || parent is MediaBrowser.Controller.Entities.Audio.MusicAlbum))
            {
                resolved[index] = parent;
                counts[index] = children.Count;
                if (children.Any(child => child is MediaBrowser.Controller.Entities.TV.Episode { IsPlaceHolder: false, IsVirtualItem: false }))
                    withFile[parent.Id] = true;
            }
        }

        var dtos = dto.GetBaseItemDtos(resolved, options, user, skipVisibilityCheck: true);
        for (var index = 0; index < dtos.Count; index++)
        {
            if (counts[index] > 0) dtos[index].ChildCount = counts[index];
            // PlaceholderFilter's Latest shape: a placeholder is not newly added media.
            if (resolved[index] is not Video { IsPlaceHolder: true } video || !PlaceholderItems.IsOwn(video.Path)) found.Add(dtos[index]);
        }

        return found;
    }

    /// <summary>ItemsController.GetResumeItems, then PlaceholderFilter's Resume shape (a placeholder cannot be resumed).</summary>
    private IReadOnlyList<BaseItem> Resume(User user, bool resume, DtoOptions options)
    {
        if (!resume) return [];
        var excluded = user.GetPreferenceValues<Guid>(PreferenceKind.LatestItemExcludes);
        var ancestors = excluded.Length == 0 ? [] : library.GetUserRootFolder().GetChildren(user, true)
            .Where(item => item is Folder && !excluded.Contains(item.Id)).Select(item => item.Id).ToArray();
        return library.GetItemsResult(new InternalItemsQuery(user)
        {
            OrderBy = [(ItemSortBy.DatePlayed, SortOrder.Descending)], IsResumable = true, Limit = ContinueCards, Recursive = true,
            DtoOptions = options, MediaTypes = [MediaType.Video], IsVirtualItem = false, CollapseBoxSetItems = false,
            IncludeOwnedItems = true, EnableTotalRecordCount = false, AncestorIds = ancestors
        }).Items.Where(item => !IsPlaceholder(item)).ToList();
    }

    /// <summary>
    /// TvShowsController.GetNextUp as jfmodPlaceholders=true asks it: placeholders kept for display. Read twice the row's depth, so
    /// placeholder next episodes the row may leave out do not take the places of shows with a file. Only when they still took too many
    /// and the feed has more, the rest is read once, for its shows with a file (the web's <c>readNextUp</c>).
    /// </summary>
    private IReadOnlyList<BaseItem> NextUp(User user, bool nextUp, DateTime? cutoff, bool rewatching, DtoOptions options)
    {
        if (!nextUp) return [];
        const int Depth = ContinueCards * 2;
        IReadOnlyList<BaseItem> Read(int startIndex, int? limit) => tv.GetNextUp(new NextUpQuery
        {
            User = user, StartIndex = startIndex, Limit = limit, EnableTotalRecordCount = false, NextUpDateCutoff = cutoff ?? DateTime.MinValue,
            EnableResumable = false, EnableRewatching = rewatching
        }, options).Items;
        var first = Read(0, Depth);
        var left = ContinueCards - first.Count(item => IsOnDisk(item) && Shown(user, item));
        return first.Count < Depth || left <= 0 ? first : [.. first, .. Read(Depth, null).Where(item => IsOnDisk(item) && Shown(user, item)).Take(left)];
    }

    /// <summary>The web leaves out any placeholder card it is told to (IsPlaceHolder), so any one takes no card's place.</summary>
    private static bool IsOnDisk(BaseItem item) => item is not Video { IsPlaceHolder: true };

    /// <summary>Whether this user may see the item: Next Up picks a preferred version without asking. Only a restricted user can have one hidden.</summary>
    private static bool Shown(User user, BaseItem item) => !LibraryAccess.HasContentRestrictions(user) || item.IsVisible(user);

    /// <summary>The value and how long it took, in milliseconds.</summary>
    private static (T Value, long Milliseconds) Timed<T>(Func<T> read)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var value = read();
        return (value, clock.ElapsedMilliseconds);
    }

    private static bool IsPlaceholder(BaseItem item) => item is Video { IsPlaceHolder: true } video && PlaceholderItems.IsOwn(video.Path);

    private DateTime? LastPlayed(User user, BaseItem item) => userData.GetUserData(user, item)?.LastPlayedDate;

    private static DateTime? Created(BaseItem item) => item.DateCreated == default ? null : item.DateCreated;

    private static DateTime? Later(DateTime? left, DateTime? right) =>
        left is null ? right : right is null ? left : left >= right ? left : right;

    /// <summary>Milliseconds per step, as a Server-Timing header value.</summary>
    private sealed class Timing
    {
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private readonly List<string> _steps = [];
        private long _last;

        /// <summary>A step that ran beside others, with its own time.</summary>
        public void Add(string step, long milliseconds) =>
            _steps.Add(string.Create(CultureInfo.InvariantCulture, $"{step};dur={milliseconds}"));

        public void Mark(string step)
        {
            var now = _clock.ElapsedMilliseconds;
            _steps.Add(string.Create(CultureInfo.InvariantCulture, $"{step};dur={now - _last}"));
            _last = now;
        }

        public string Header() => string.Join(", ", _steps.Append(string.Create(CultureInfo.InvariantCulture, $"total;dur={_clock.ElapsedMilliseconds}")));
    }
}

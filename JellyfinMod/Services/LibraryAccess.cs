using System.Security.Claims;
using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Database.Implementations.Entities;
using JellyfinMod.Data;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.Entities;
using Microsoft.EntityFrameworkCore;

namespace JellyfinMod.Services;

/// <summary>Enforces the signed-in user's native library and content visibility.</summary>
public sealed class LibraryAccess(IUserManager users, ILibraryManager library, ILocalizationManager localization)
{
    private readonly Dictionary<(Guid UserId, string MediaType), IReadOnlyList<CollectionFolder>> _libraries = new();

    /// <summary>Resolves only the authenticated Jellyfin user claim; request IDs are never trusted.</summary>
    /// <remarks>An API key carries no user (an empty id), so user-scoped endpoints answer 401 (P1.P11).</remarks>
    public User? GetUser(ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirst("Jellyfin-UserId")?.Value, out var id) && id != Guid.Empty
            ? users.GetUserById(id)
            : null;

    /// <summary>Gets accessible real movie/TV libraries compatible with the requested media type.</summary>
    public IReadOnlyList<CollectionFolder> GetLibraries(User user, string mediaType)
    {
        if (mediaType is not ("movie" or "series"))
            throw new ArgumentException("Media type must be movie or series.", nameof(mediaType));
        var key = (user.Id, mediaType);
        if (_libraries.TryGetValue(key, out var cached)) return cached;
        var folders = library.GetUserRootFolder().GetChildren(user, true).OfType<CollectionFolder>()
            .Where(folder => folder.CollectionType == (mediaType == "movie" ? CollectionType.movies : CollectionType.tvshows)).ToArray();
        _libraries[key] = folders;
        return folders;
    }

    /// <summary>Checks access to a supplied destination, including type and native library visibility.</summary>
    public bool CanUseLibrary(User user, string mediaType, Guid? id) =>
        id.HasValue && GetLibraries(user, mediaType).Any(folder => folder.Id == id);

    /// <summary>
    /// Whether Jellyfin files this item, today, in a library of this type the user can read: for an item found by id, which a
    /// query by explicit ids does not check (review P2, 2026-11-28: a series moved to a private library keeps its id).
    /// </summary>
    public bool InReadableLibrary(User user, string mediaType, Guid itemId) =>
        library.GetItemById(itemId) is { } item &&
        (library.GetCollectionFolders(item) ?? []).Any(folder => GetLibraries(user, mediaType).Any(readable => readable.Id == folder.Id));

    /// <summary>Checks access to a supplied destination when the caller did not filter by media type.</summary>
    public bool CanUseLibrary(User user, Guid id) =>
        GetLibraries(user, "movie").Concat(GetLibraries(user, "series")).Any(folder => folder.Id == id);

    /// <summary>Checks access to a durable entry without leaking its native binding or metadata.</summary>
    public bool CanRead(User user, Entry entry)
    {
        if (entry.MediaType is not ("movie" or "series")) return false;
        var nativeIds = entry.JellyfinItemId is { } nativeId && NativeItem(user, entry.MediaType, entry.TargetLibraryId, nativeId) is not null
            ? new HashSet<Guid> { nativeId }
            : [];
        return CanRead(user, entry, nativeIds);
    }

    /// <summary>Checks access using native IDs already enumerated for this request.</summary>
    public bool CanRead(User user, Entry entry, IReadOnlySet<Guid> nativeIds)
    {
        if (entry.MediaType is not ("movie" or "series") || !CanUseLibrary(user, entry.MediaType, entry.TargetLibraryId)) return false;
        if (entry.JellyfinItemId is { } nativeId)
        {
            if (nativeIds.Contains(nativeId)) return true;
            // A binding to an item that was deleted, moved to another library or dropped by a monitor is
            // stale, not a restriction; the entry falls back to the unbound rule (P2.R7).
            if (!IsStaleBinding(nativeId, entry.TargetLibraryId)) return false;
        }

        // A title Jellyfin once served keeps Jellyfin's own rating and tag rules after its file is gone (P3.T15).
        if (entry.NativeTagsJson is { } tagsJson)
            return CanReadNativeSnapshot(user, entry.MediaType, entry.NativeRating,
                JsonSerializer.Deserialize<string[]>(tagsJson) ?? []);
        return entry.MetadataJson is { } json && CanReadMetadata(user, JsonSerializer.Deserialize<TmdbMetadata>(json)!);
    }

    /// <summary>Applies BlockedTags, AllowedTags and the parental rating to a recorded native snapshot.</summary>
    public bool CanReadNativeSnapshot(User user, string mediaType, string? rating, IReadOnlyList<string> tags)
    {
        var blocked = user.GetPreference(PreferenceKind.BlockedTags);
        if (tags.Any(tag => blocked.Contains(tag, StringComparer.OrdinalIgnoreCase))) return false;
        var allowed = user.GetPreference(PreferenceKind.AllowedTags);
        if (allowed.Length > 0 && !tags.Any(tag => allowed.Contains(tag, StringComparer.OrdinalIgnoreCase))) return false;
        var score = string.IsNullOrWhiteSpace(rating) ? null : localization.GetRatingScore(rating);
        // Like Jellyfin, an unrated item is hidden only when unrated items of its type are blocked.
        if (score is null)
            return !user.GetPreferenceValues<UnratedItem>(PreferenceKind.BlockUnratedItems)
                .Contains(mediaType == "movie" ? UnratedItem.Movie : UnratedItem.Series);

        if (!user.MaxParentalRatingScore.HasValue) return true;
        return score.Score < user.MaxParentalRatingScore.Value ||
            score.Score == user.MaxParentalRatingScore.Value && (!user.MaxParentalRatingSubScore.HasValue ||
                (score.SubScore ?? 0) <= user.MaxParentalRatingSubScore.Value);
    }

    /// <summary>
    /// Lets an administrator manage an entry that ordinary access hides only because its library was removed
    /// or its native item is gone (P2.R7). Callers must already require elevation.
    /// </summary>
    public bool CanManage(User user, Entry entry) =>
        CanRead(user, entry) || !IsLiveLibrary(entry.TargetLibraryId);

    /// <summary>Returns true when the id belongs to a configured movie or TV library.</summary>
    public bool IsLiveLibrary(Guid? libraryId)
    {
        _liveLibraries ??= (library.GetVirtualFolders() ?? [])
            .Select(folder => Guid.TryParse(folder.ItemId, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty).ToHashSet();
        return libraryId.HasValue && _liveLibraries.Contains(libraryId.Value);
    }

    private HashSet<Guid>? _liveLibraries;

    private bool IsStaleBinding(Guid nativeId, Guid? libraryId)
    {
        var item = library.GetItemById(nativeId);
        return item is null || !(library.GetCollectionFolders(item) ?? []).Any(folder => folder.Id == libraryId);
    }

    /// <summary>Checks ratings and tag allowlists for metadata with no native item.</summary>
    public bool CanReadMetadata(User user, TmdbMetadata metadata)
    {
        // TMDB discovery excludes adult titles; direct-create requests must apply the same boundary.
        if (metadata.Adult) return false;
        // A wanted title has no administrator-assigned allowlist tags. Never assume it qualifies.
        if (user.GetPreference(PreferenceKind.AllowedTags).Length > 0) return false;
        var scores = metadata.Certifications.Select(cert => localization.GetRatingScore(cert.Rating, cert.Country))
            .OfType<ParentalRatingScore>().ToArray();
        var blockUnrated = user.GetPreferenceValues<UnratedItem>(PreferenceKind.BlockUnratedItems)
            .Contains(metadata.MediaType == "movie" ? UnratedItem.Movie : UnratedItem.Series);
        if (scores.Length == 0) return !blockUnrated && !metadata.Adult && !user.MaxParentalRatingScore.HasValue;
        if (!user.MaxParentalRatingScore.HasValue) return true;
        return !metadata.Adult && scores.All(score => score.Score < user.MaxParentalRatingScore.Value ||
            (score.Score == user.MaxParentalRatingScore.Value && (!user.MaxParentalRatingSubScore.HasValue ||
                (score.SubScore ?? 0) <= user.MaxParentalRatingSubScore.Value)));
    }

    /// <summary>
    /// Gets accessible native items in a validated library using Jellyfin's own restrictions. Never grouped into collections: with
    /// the server's "group shows/movies into collections" on, Jellyfin 12's listing answers a box set in place of each title in
    /// it (<c>Folder.QueryRecursive</c>), which would make every readable title in a collection look hidden (nr.t2, 2026-11-28).
    /// A caller that draws the library as Jellyfin does (Browse) asks for the server's grouping again in <paramref name="configure"/>.
    /// </summary>
    public IReadOnlyList<BaseItem> GetNativeItems(User user, string mediaType, Guid? libraryId = null, Action<InternalItemsQuery>? configure = null)
    {
        return GetLibraries(user, mediaType).Where(folder => !libraryId.HasValue || folder.Id == libraryId)
            .SelectMany(folder =>
            {
                var query = new InternalItemsQuery(user)
                {
                    IncludeItemTypes = [mediaType == "movie" ? BaseItemKind.Movie : BaseItemKind.Series],
                    Recursive = true,
                    IsVirtualItem = false,
                    CollapseBoxSetItems = false
                };
                configure?.Invoke(query);
                return folder.GetItemList(query);
            }).DistinctBy(item => item.Id).ToArray();
    }

    /// <summary>
    /// The ids of <see cref="GetNativeItems"/>, without building an item for each (New Releases speed, 2026-11-28): the same
    /// query, with the library's top folders <c>LibraryManager.GetItemsResult</c> adds to it, passed to
    /// <see cref="ILibraryManager.GetItemIds"/>, which adds the user's own restrictions as every user query does. Not grouped into
    /// collections, as <see cref="GetNativeItems"/> (a series in a box set is still its own id).
    /// </summary>
    public IReadOnlyList<Guid> GetNativeItemIds(User user, string mediaType, Guid? libraryId = null)
    {
        var kind = mediaType == "movie" ? BaseItemKind.Movie : BaseItemKind.Series;
        return GetLibraries(user, mediaType).Where(folder => !libraryId.HasValue || folder.Id == libraryId)
            .SelectMany(folder =>
            {
                var query = new InternalItemsQuery(user) { IncludeItemTypes = [kind], Recursive = true, IsVirtualItem = false };
                // LibraryManager.SetTopParentIdsOrAncestors for a library folder.
                if (folder.PhysicalFolderIds.Length > 0) query.TopParentIds = folder.PhysicalFolderIds;
                else query.AncestorIds = folder.GetIdsForAncestorQuery().ToArray();
                return library.GetItemIds(query);
            }).Distinct().ToArray();
    }

    /// <summary>
    /// The one item of <see cref="GetNativeItems"/> with this id, or null, without reading the whole library: the same query
    /// narrowed to the item's presentation key. A listing shows one item per presentation key, so when the key holds more than
    /// one item here (or the item has none) the whole listing decides, as it always did.
    /// </summary>
    public BaseItem? NativeItem(User user, string mediaType, Guid? libraryId, Guid itemId)
    {
        if (_nativeItems is null) return ReadNativeItem(user, mediaType, libraryId, itemId);
        // Every library (none given) and one library are different questions, each kept under its own key.
        var key = (user.Id, mediaType, libraryId, itemId);
        if (!_nativeItems.TryGetValue(key, out var item)) _nativeItems[key] = item = ReadNativeItem(user, mediaType, libraryId, itemId);
        return item;
    }

    private Dictionary<(Guid User, string MediaType, Guid? Library, Guid Item), BaseItem?>? _nativeItems;

    /// <summary>
    /// Keeps every <see cref="NativeItem"/> answer of this instance from now on, for one read request that asks for the same title
    /// more than once. Never for a request that changes something, whose check after its lock must read Jellyfin again, nor for an
    /// instance that outlives a request.
    /// </summary>
    public void RememberNativeItems() => _nativeItems ??= new();

    private BaseItem? ReadNativeItem(User user, string mediaType, Guid? libraryId, Guid itemId)
    {
        var key = library.GetItemById(itemId)?.PresentationUniqueKey;
        if (!string.IsNullOrWhiteSpace(key))
        {
            var group = GetNativeItems(user, mediaType, libraryId, query => query.PresentationUniqueKey = key)
                .Where(item => item.PresentationUniqueKey == key).ToArray();
            if (group.Length <= 1) return group.FirstOrDefault(item => item.Id == itemId);
        }

        return GetNativeItems(user, mediaType, libraryId).FirstOrDefault(item => item.Id == itemId);
    }

    /// <summary>
    /// The entries of a set this user may read, enumerating each library's native items once rather than once per entry,
    /// for lists that must apply the same visibility as a single read (whole-review chunk 3a P2 5, 3b P2 5).
    /// </summary>
    public HashSet<Guid> ReadableEntryIds(User user, IEnumerable<Entry> entries)
    {
        var readable = new HashSet<Guid>();
        foreach (var group in entries.GroupBy(entry => (entry.MediaType, entry.TargetLibraryId)))
        {
            if (group.Key.MediaType is not ("movie" or "series")) continue;
            var nativeIds = group.Any(entry => entry.JellyfinItemId.HasValue)
                ? GetNativeItemIds(user, group.Key.MediaType, group.Key.TargetLibraryId).ToHashSet()
                : [];
            readable.UnionWith(group.Where(entry => CanRead(user, entry, nativeIds)).Select(entry => entry.Id));
        }

        return readable;
    }

    /// <summary>
    /// The episodes of a set this user may read, with the rule of <see cref="CanReadEpisode(User, Episode, Dictionary{Guid, HashSet{Guid}})"/>, applied to every
    /// live item that stands for the episode: its selected item and each of its episode bindings (a further version's included),
    /// each only while Jellyfin still has it (review P2/P3, 2026-11-28). A further version is found among its series' episodes
    /// through its main episode, which is what the user's queries list, and its own tags and rating decide whether the user may
    /// see it (<see cref="CanSeeVersion(User, Guid)"/>; review P2, 2026-11-29): a blocked further version reveals nothing through a
    /// main episode the user may see, and a separately readable binding of the episode still makes it readable. An episode with
    /// no live item (unbound, or a stale id Jellyfin no longer has) follows its series; one with live items is readable when the
    /// user may see one of them among its own series' episodes, the series being the one Jellyfin files the item under (a
    /// binding-only series included). Each series is enumerated once.
    /// </summary>
    public async Task<HashSet<Guid>> ReadableEpisodeIdsAsync(ModDbContext database, User user, IReadOnlyCollection<Entry> entries,
        IReadOnlyCollection<Episode> episodes, CancellationToken cancellationToken)
    {
        var ids = episodes.Select(episode => episode.Id).ToArray();
        var bindings = (await database.EpisodeBindings.AsNoTracking().Where(binding => ids.Contains(binding.EpisodeId))
                .Select(binding => new { binding.EpisodeId, binding.JellyfinItemId, binding.SeriesItemId, binding.OwnerItemId })
                .ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToLookup(binding => binding.EpisodeId);
        var seriesEpisodes = new Dictionary<(Guid? Library, Guid Series), HashSet<Guid>>();
        HashSet<Guid> EpisodesOf(Guid? libraryId, Guid seriesId)
        {
            if (!seriesEpisodes.TryGetValue((libraryId, seriesId), out var found))
                seriesEpisodes[(libraryId, seriesId)] = found = NativeItem(user, "series", libraryId, seriesId) is { } series
                    ? GetEpisodes(user, series).Select(item => item.Id).ToHashSet()
                    : [];
            return found;
        }

        var readable = new HashSet<Guid>();
        foreach (var episode in episodes)
        {
            var entry = entries.FirstOrDefault(candidate => candidate.Id == episode.EntryId);
            // Listed: the item the user's queries list (a further version's main episode); Version: the item itself.
            // The main episode is read from the item as Jellyfin has it now, never from a binding's stored owner: after an
            // administrator splits a version group the former further version stands alone until reconciliation catches up, and
            // it must be found among the series' episodes itself (review P2, 2026-11-29).
            // The main version is read once and the same reading decides both checks, so a split in between cannot pass the
            // former main's membership while skipping the version's own visibility (review P2, 2026-11-29).
            var live = new List<(Guid Listed, bool Visible, Guid? Series)>();
            void AddLive(Guid versionId, Guid? storedSeries)
            {
                if (library.GetItemById(versionId) is not { } item) return;
                var owner = item is MediaBrowser.Controller.Entities.Video video ? JellyfinNativeTitleSource.PrimaryVersionId(video) : null;
                var main = owner is { } ownerId && library.GetItemById(ownerId) is { } ownerItem ? ownerItem : item;
                bool visible;
                try
                {
                    visible = main.Id == item.Id || item.IsVisible(user);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    visible = false;
                }

                live.Add((main.Id, visible, storedSeries ?? (main as MediaBrowser.Controller.Entities.TV.Episode)?.SeriesId));
            }

            if (episode.JellyfinItemId is { } selected) AddLive(selected, null);
            foreach (var binding in bindings[episode.Id]) AddLive(binding.JellyfinItemId, binding.SeriesItemId);
            if (live.Count == 0 || live.Any(candidate =>
                    (candidate.Series is { } series && series != Guid.Empty ? series : entry?.JellyfinItemId) is { } seriesId &&
                    candidate.Visible && EpisodesOf(entry?.TargetLibraryId, seriesId).Contains(candidate.Listed)))
                readable.Add(episode.Id);
        }

        return readable;
    }

    /// <summary>
    /// Whether Jellyfin may hide single items from this user inside a library they can use: a maximum parental rating,
    /// blocked or allowed tags, or blocked unrated items. Without any of them every episode of a visible series is visible.
    /// </summary>
    public static bool HasContentRestrictions(User user) =>
        user.MaxParentalRatingScore.HasValue || user.GetPreference(PreferenceKind.BlockedTags).Length > 0 ||
        user.GetPreference(PreferenceKind.AllowedTags).Length > 0 || user.GetPreferenceValues<UnratedItem>(PreferenceKind.BlockUnratedItems).Length > 0;

    /// <summary>Gets the latest played descendant date for a native series, using the pinned presentation-key relationship.</summary>
    public DateTime? GetSeriesDatePlayed(User user, BaseItem series, IUserDataManager userData)
    {
        if (string.IsNullOrEmpty(series.PresentationUniqueKey)) return null;
        return library.GetItemList(new InternalItemsQuery(user)
        {
            SeriesPresentationUniqueKey = series.PresentationUniqueKey,
            IsPlayed = true,
            GroupByPresentationUniqueKey = false
        }).Select(item => userData.GetUserData(user, item)).OfType<UserItemData>().Where(data => data.Played).Select(data => data.LastPlayedDate).DefaultIfEmpty().Max();
    }

    /// <summary>
    /// The furthest episode a user has played of a native series, specials left out (next-up priority, P4.FU3): the highest
    /// season, then episode, the last number of a multi-episode file included. Read from Jellyfin's own played state with the
    /// same presentation-key query as <see cref="GetSeriesDatePlayed"/>; null when the user has played none.
    /// </summary>
    public (int Season, int Episode)? LastPlayedEpisode(User user, BaseItem series)
    {
        if (string.IsNullOrEmpty(series.PresentationUniqueKey)) return null;
        return library.GetItemList(new InternalItemsQuery(user)
            {
                SeriesPresentationUniqueKey = series.PresentationUniqueKey,
                IncludeItemTypes = [BaseItemKind.Episode],
                IsPlayed = true,
                GroupByPresentationUniqueKey = false
            }).OfType<MediaBrowser.Controller.Entities.TV.Episode>()
            .Where(episode => episode.ParentIndexNumber is > 0 && episode.IndexNumber is not null)
            .Select(episode => ((int Season, int Episode)?)(episode.ParentIndexNumber!.Value,
                Math.Max(episode.IndexNumber!.Value, episode.IndexNumberEnd ?? 0)))
            .Max();
    }

    /// <summary>Gets playable descendant episodes visible to the requesting user.</summary>
    public IReadOnlyList<BaseItem> GetEpisodes(User user, BaseItem series) => series is Folder folder
        ? folder.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Episode], Recursive = true, IsVirtualItem = false
        })
        : [];

    /// <summary>
    /// The ids of <see cref="GetEpisodes"/>, without building an item for each (P5.FU10): the query Jellyfin's
    /// <c>Series.GetItemsInternal</c> makes for a recursive episode list (the series' presentation key, no virtual items) with the
    /// user's own restrictions, which <see cref="ILibraryManager.GetItemIds"/> adds as <c>GetItemsResult</c> does.
    /// </summary>
    public HashSet<Guid> GetEpisodeIds(User user, BaseItem series) => series is MediaBrowser.Controller.Entities.TV.Series
        ? library.GetItemIds(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Episode], Recursive = true, IsVirtualItem = false,
            SeriesPresentationUniqueKey = series.GetPresentationUniqueKey()
        }).ToHashSet()
        : GetEpisodes(user, series).Select(item => item.Id).ToHashSet();

    /// <summary>Binds individual episode availability within a verified native series.</summary>
    public void BindEpisodes(User user, BaseItem? series, IReadOnlyList<Episode> episodes)
    {
        if (series is not Folder) return;
        var nativeEpisodes = GetEpisodes(user, series);
        // An Add does not monitor a row at a number a file already covers unless that file carries the row's TMDB id
        // (RET2-R3): the file's numbering may not be TMDB's. Every number after the first of a multi-episode file counts.
        var covered = CoveredPositions(nativeEpisodes);
        foreach (var episode in episodes)
        {
            if (CoveredUnverified(covered, episode.SeasonNumber, episode.EpisodeNumber, episode.TmdbId)) episode.Monitored = false;
            var tmdbId = episode.TmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var matches = nativeEpisodes.Where(item => ProviderId(item, "Tmdb") == tmdbId).ToArray();
            if (matches.Length == 0)
                matches = nativeEpisodes.Where(item => item.ParentIndexNumber == episode.SeasonNumber && item.IndexNumber == episode.EpisodeNumber
                    && ProviderId(item, "Tmdb") is null).ToArray();
            if (matches.Length != 1) continue;
            episode.JellyfinItemId = matches[0].Id;
            episode.State = FileState.OnDisk;
        }
    }

    /// <summary>
    /// The season and episode numbers the native files of these series copies cover, every number of a multi-episode file
    /// included, each with the TMDB episode ids those files carry for it (RET2-R3). A number covered by a file that does
    /// not carry a row's TMDB id holds a file whose identity for that row is unverified.
    /// </summary>
    public Dictionary<(int Season, int Episode), HashSet<int>> CoveredPositions(User user, IEnumerable<BaseItem> seriesCopies) =>
        CoveredPositions(seriesCopies.SelectMany(series => GetEpisodes(user, series)));

    /// <summary>
    /// The numbers the title's own bound episode files cover (RET3-R5), read from the plugin's bindings rather than from
    /// what one user can see: each bound native episode, the versions Jellyfin 12 groups under it (a double-episode file is
    /// hidden as a version of the single episode it starts with), and every number of a multi-episode file.
    /// </summary>
    public async Task<Dictionary<(int Season, int Episode), HashSet<int>>> CoveredByBindingsAsync(Data.ModDbContext database,
        Guid entryId, CancellationToken cancellationToken)
    {
        var itemIds = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
            database.EpisodeBindings.Where(binding => database.Episodes.Any(episode => episode.Id == binding.EpisodeId &&
                episode.EntryId == entryId)).Select(binding => binding.JellyfinItemId).Distinct(), cancellationToken).ConfigureAwait(false);
        var natives = new List<BaseItem>();
        foreach (var itemId in itemIds)
        {
            try
            {
                if (library.GetItemById(itemId) is not MediaBrowser.Controller.Entities.Video video) continue;
                natives.Add(video);
                natives.AddRange(library.GetLocalAlternateVersionIds(video).Select(id => library.GetItemById(id)).OfType<BaseItem>());
                natives.AddRange(library.GetLinkedAlternateVersions(video).OfType<BaseItem>());
            }
            catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
            {
                // An item that cannot be read covers nothing more than its row already holds.
            }
        }

        return CoveredPositions(natives);
    }

    /// <summary>Whether a file covers this number without carrying this TMDB episode id (RET2-R3).</summary>
    public static bool CoveredUnverified(IReadOnlyDictionary<(int Season, int Episode), HashSet<int>> covered, int season,
        int episode, int tmdbId) =>
        covered.TryGetValue((season, episode), out var ids) && !ids.Contains(tmdbId);

    private static Dictionary<(int Season, int Episode), HashSet<int>> CoveredPositions(IEnumerable<BaseItem> nativeEpisodes)
    {
        var covered = new Dictionary<(int Season, int Episode), HashSet<int>>();
        foreach (var native in nativeEpisodes)
        {
            if (native is not MediaBrowser.Controller.Entities.TV.Episode { ParentIndexNumber: { } season, IndexNumber: { } first } episode)
                continue;
            var last = episode.IndexNumberEnd is { } end && end > first ? end : first;
            var tmdbId = int.TryParse(ProviderId(native, "Tmdb"), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
            for (var number = first; number <= last; number++)
            {
                if (!covered.TryGetValue((season, number), out var ids)) covered[(season, number)] = ids = [];
                // A multi-episode file names its first episode only; for the numbers after it, it verifies nothing.
                if (number == first && tmdbId > 0) ids.Add(tmdbId);
            }
        }

        return covered;
    }

    /// <summary>Checks a bound episode's own restrictions before returning its metadata.</summary>
    public bool CanReadEpisode(User user, Episode episode, Dictionary<Guid, HashSet<Guid>>? seriesEpisodes = null)
    {
        if (episode.JellyfinItemId is not { } id) return true;
        // A binding to an item Jellyfin no longer has is stale, not a restriction: the episode follows its series, as an entry
        // does (P2.R7). A delete can leave one behind when the file stays on a path no library reads.
        if (library.GetItemById(id) is null) return true;
        // An episode can point at a further version of another episode (S01E02 covered by S01E01-E02, grouped under
        // S01E01): Jellyfin's queries list only the main episode, so the version is readable through it (V1, review P2-6).
        var main = MainVersionOf(id);
        var listed = main ?? id;
        // Its own series first: listing every series of the library took the queue about a second per pack episode (P5.FU9).
        // The whole listing still decides when the episode is not found there.
        if (library.GetItemById(listed) is MediaBrowser.Controller.Entities.TV.Episode { SeriesId: var seriesId } && seriesId != Guid.Empty)
        {
            if (seriesEpisodes is null || !seriesEpisodes.TryGetValue(seriesId, out var own))
            {
                own = NativeItem(user, "series", null, seriesId) is { } series ? GetEpisodeIds(user, series) : [];
                seriesEpisodes?.Add(seriesId, own);
            }

            if (own.Contains(id) || own.Contains(listed)) return CanSeeVersion(user, id);
        }

        // Read once per caller's read and kept under the empty id (Astra review, finding 7): an episode the user may not see is not
        // in its series' list either, and without this every such episode listed the whole library again.
        if (seriesEpisodes is null || !seriesEpisodes.TryGetValue(Guid.Empty, out var all))
        {
            all = GetNativeItems(user, "series").SelectMany(series => GetEpisodes(user, series)).Select(native => native.Id).ToHashSet();
            seriesEpisodes?.Add(Guid.Empty, all);
        }

        return (all.Contains(id) || main is { } owner && all.Contains(owner)) && CanSeeVersion(user, id);
    }

    /// <summary>
    /// Whether the user may see this version itself (V1, review P2-12). Jellyfin's queries list only a title's main item, so
    /// reading the main one says nothing about a further version with its own tags or parental rating: that version is
    /// checked with Jellyfin's own per-user rule (<see cref="BaseItem.IsVisible(User, bool)"/>). A main item, or an item
    /// Jellyfin no longer has, is left to the caller's own checks; a version that cannot be read is not visible.
    /// </summary>
    public bool CanSeeVersion(User user, Guid itemId)
    {
        BaseItem? item;
        try
        {
            item = library.GetItemById(itemId);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return false;
        }

        return CanSeeVersion(user, item);
    }

    /// <summary>
    /// Whether the user may see the item of this one file, whichever item Jellyfin files it under: a second file of a title can be a main
    /// item of its own, which reading the title through its first one says nothing about (Codex review 2026-12-23, P1 2).
    /// </summary>
    public bool CanSeeFile(User user, Guid itemId)
    {
        try
        {
            return library.GetItemById(itemId) is not { } item || item.IsVisible(user);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return false;
        }
    }

    /// <summary>The same rule for a version already read.</summary>
    public static bool CanSeeVersion(User user, BaseItem? item)
    {
        if (item is not MediaBrowser.Controller.Entities.Video video || JellyfinNativeTitleSource.PrimaryVersionId(video) is null)
            return true;
        try
        {
            return video.IsVisible(user);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return false;
        }
    }

    /// <summary>The main item of a native version, or null when the item is its own main item or cannot be read (V1).</summary>
    public Guid? MainVersionOf(Guid itemId)
    {
        try
        {
            return library.GetItemById(itemId) is MediaBrowser.Controller.Entities.Video video
                ? JellyfinNativeTitleSource.PrimaryVersionId(video)
                : null;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>Checks a bound episode using native episode IDs already enumerated for this request.</summary>
    public static bool CanReadEpisode(Episode episode, IReadOnlySet<Guid> nativeEpisodeIds) =>
        episode.JellyfinItemId is not { } id || nativeEpisodeIds.Contains(id);

    /// <summary>Finds an owned match only within the authorized destination library.</summary>
    public BaseItem? FindOwned(User user, TmdbMetadata metadata, Guid libraryId)
    {
        var native = GetNativeItems(user, metadata.MediaType, libraryId);
        var tmdbId = metadata.TmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return native.FirstOrDefault(item => ProviderId(item, "Tmdb") == tmdbId) ??
            (metadata.MediaType == "series" && metadata.TvdbId is { } tvdbId
                ? native.FirstOrDefault(item => ProviderId(item, "Tvdb") == tvdbId.ToString(System.Globalization.CultureInfo.InvariantCulture))
                : null);
    }

    private static string? ProviderId(BaseItem item, string provider) => item.ProviderIds
        .FirstOrDefault(value => value.Key.Equals(provider, StringComparison.OrdinalIgnoreCase)).Value;
}

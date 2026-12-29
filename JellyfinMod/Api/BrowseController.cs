using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using JellyfinMod.Api.Contracts;
using JellyfinMod.Data;
using JellyfinMod.Services;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace JellyfinMod.Api;

/// <summary>Interleaves authorized native and catalog candidates before any pagination.</summary>
[ApiController, Authorize, Route("JellyfinMod/Browse")]
public sealed class BrowseController(ModDbContext database, DatabaseInitializer readiness, LibraryAccess access,
    CatalogSortName sortNames, IDtoService dto, IUserDataManager userData, IMediaSourceManager mediaSources,
    IAuthorizationService? authorization = null, JellyfinMod.Services.Import.ClientSnapshotCache? snapshots = null,
    ILibraryManager? library = null,
    JellyfinMod.Services.Ratings.RatingsStore? ratings = null, JellyfinMod.Services.Ratings.HostRatingsReader? hostRatings = null) : ControllerBase
{
    private static readonly HashSet<string> SupportedSorts = ["SortName", "DateCreated", "ProductionYear", "PremiereDate", "CommunityRating", "CriticRating", "Runtime", "DateLastContentAdded", "OfficialRating", "DatePlayed", "PlayCount", "Random", "SeriesDatePlayed"];

    /// <summary>Returns one combined page. Unsupported sort/filter contracts fail explicitly.</summary>
    [HttpPost]
    public async Task<ActionResult<BrowseResult>> Browse(BrowseRequest request, CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        if (request.TargetLibraryId.HasValue && !access.CanUseLibrary(user, request.MediaType, request.TargetLibraryId)) return NotFound();
        if (request.SortBy is null || request.State is null || request.SortBy.Length is < 1 or > 3 || request.SortBy.Any(field => !SupportedSorts.Contains(field)) ||
            request.State.Any(value => !Enum.GetValues<FileState>().Any(state => FileStates.ToWire(state) == value)) ||
            (request.SortBy.Contains("Random") && string.IsNullOrWhiteSpace(request.RandomSeed)) ||
            request.RatingSource is not null && !JellyfinMod.Services.Ratings.RatingSources.IsKnown(request.RatingSource)) return BadRequest();
        var filters = request.Filters;
        if (filters is null || new object?[] { filters.Genres, filters.Years, filters.OfficialRatings, filters.Tags, filters.StudioIds, filters.Status,
            filters.SeriesStatus, filters.Features, filters.VideoBasicFilter, filters.VideoTypes, filters.AudioLanguages, filters.SubtitleLanguages }.Any(value => value is null)) return BadRequest();
        if (filters.Status.Any(value => value is not ("IsPlayed" or "IsUnplayed" or "IsFavorite" or "IsResumable")) ||
            filters.SeriesStatus.Any(value => !Enum.TryParse<SeriesStatus>(value, out _)) || filters.VideoTypes.Any(value => !Enum.TryParse<VideoType>(value, out _)) ||
            filters.Features.Any(value => value is not ("HasSubtitles" or "HasTrailer" or "HasSpecialFeature" or "HasThemeSong" or "HasThemeVideo")) ||
            filters.VideoBasicFilter.Any(value => value is not ("IsSD" or "IsHD" or "Is4K" or "Is3D"))) return BadRequest();
        var query = database.Entries.AsNoTracking().Where(entry => entry.MediaType == request.MediaType);
        if (request.TargetLibraryId.HasValue) query = query.Where(entry => entry.TargetLibraryId == request.TargetLibraryId);
        // The grid draws the library as Jellyfin does: with the server's grouping into collections (LibraryAccess.GetNativeItems).
        var native = access.GetNativeItems(user, request.MediaType, request.TargetLibraryId, query => query.CollapseBoxSetItems = null);
        var nativeIds = native.Select(item => item.Id).ToHashSet();
        var entries = (await query.ToListAsync(cancellationToken)).Where(entry => access.CanRead(user, entry, nativeIds)).ToArray();
        // The due filter and the state filter look at every title; without them only the page's titles are read, after paging.
        var evaluations = request.DueWithinDays.HasValue
            ? await EvaluationsAsync(user, request.MediaType, native, entries, cancellationToken).ConfigureAwait(false)
            : null;
        var retentionPolicy = await database.RetentionPolicySnapshots.AsNoTracking().SingleOrDefaultAsync(
            policy => policy.Id == RetentionPolicyService.PolicyId, cancellationToken).ConfigureAwait(false);
        // A series is played when all its episodes are; only the native query applies Jellyfin's episode-based
        // semantics, so series Played/Unplayed go there instead of to the series row's own user data (P1.P10).
        var seriesPlayed = request.MediaType == "series"
            ? filters.Status.Where(value => value is "IsPlayed" or "IsUnplayed").ToArray()
            : [];
        var hasNativeQueryFilters = new Array[] { filters.Genres, filters.Years, filters.OfficialRatings, filters.Tags,
            filters.StudioIds, filters.SeriesStatus, filters.VideoTypes, filters.Features, filters.VideoBasicFilter,
            seriesPlayed }.Any(values => values.Length > 0);
        var nativeMatches = (hasNativeQueryFilters ? access.GetNativeItems(user, request.MediaType, request.TargetLibraryId, query =>
        {
            query.CollapseBoxSetItems = null;
            query.Genres = filters.Genres;
            query.Years = filters.Years;
            query.OfficialRatings = filters.OfficialRatings;
            query.Tags = filters.Tags;
            query.StudioIds = filters.StudioIds;
            query.SeriesStatuses = filters.SeriesStatus.Select(Enum.Parse<SeriesStatus>).ToArray();
            query.VideoTypes = filters.VideoTypes.Select(Enum.Parse<VideoType>).ToArray();
            foreach (var value in filters.Features.Concat(filters.VideoBasicFilter.Where(value => value != "IsHD" || !filters.VideoBasicFilter.Contains("IsSD")))) ApplyFeature(query, value);
            if (seriesPlayed.Length == 1) query.IsPlayed = seriesPlayed[0] == "IsPlayed";
        }) : native).Select(item => item.Id).ToHashSet();
        // Played and Unplayed together match nothing, as in the native filter.
        if (seriesPlayed.Length > 1) nativeMatches.Clear();
        var rowStatus = filters.Status.Except(seriesPlayed).ToArray();
        if (filters.AudioLanguages.Length > 0 || filters.SubtitleLanguages.Length > 0)
        {
            var nativeById = native.ToDictionary(item => item.Id);
            nativeMatches.RemoveWhere(id =>
            {
                var mediaItems = request.MediaType == "series" ? access.GetEpisodes(user, nativeById[id]) : [nativeById[id]];
                var streams = mediaItems.SelectMany(item => mediaSources.GetMediaStreams(item.Id));
                return filters.AudioLanguages.Length > 0 && !streams.Any(stream => stream.Type == MediaStreamType.Audio && filters.AudioLanguages.Contains(stream.Language, StringComparer.OrdinalIgnoreCase)) ||
                    filters.SubtitleLanguages.Length > 0 && !streams.Any(stream => stream.Type == MediaStreamType.Subtitle && filters.SubtitleLanguages.Contains(stream.Language, StringComparer.OrdinalIgnoreCase));
            });
        }
        var boundEntries = entries.Where(entry => entry.JellyfinItemId.HasValue && nativeIds.Contains(entry.JellyfinItemId.Value))
            .GroupBy(entry => entry.JellyfinItemId!.Value).ToDictionary(group => group.Key, group => group.OrderBy(entry => entry.Id).First());
        // A title with no file that Jellyfin shows through the plugin's placeholders (P1.FU26): the placeholder movie, or the series
        // its placeholders make, is the title's one row and carries the entry; no separate file-less row is drawn for it.
        var placeholderEntries = PlaceholderEntries(native, boundEntries, entries, nativeIds);
        var attached = placeholderEntries.Values.Select(entry => entry.Id).ToHashSet();
        // A row's user data decides only a status filter and the DatePlayed and PlayCount sorts; the rows returned get theirs from
        // their DTO. Without those, it is not read for every title of the library before paging.
        var needsUserData = rowStatus.Length > 0 || request.SortBy.Any(field => field is "DatePlayed" or "PlayCount");
        var candidates = native.Select(item => new Candidate(item, boundEntries.GetValueOrDefault(item.Id) ?? placeholderEntries.GetValueOrDefault(item.Id), null,
                item.SortName, needsUserData ? userData.GetUserData(user, item) : null,
                request.MediaType == "series" && request.SortBy.Contains("SeriesDatePlayed") ? access.GetSeriesDatePlayed(user, item, userData) : null))
            .Concat(entries.Where(entry => (!entry.JellyfinItemId.HasValue || !nativeIds.Contains(entry.JellyfinItemId.Value)) && !attached.Contains(entry.Id))
                .Select(entry => new Candidate(null, entry, entry.MetadataJson is null ? null : JsonSerializer.Deserialize<TmdbMetadata>(entry.MetadataJson), sortNames.GetKey(entry.Title), null, null)));
        candidates = candidates.Where(row => row.Native is null ? MatchesMetadata(row, filters) : nativeMatches.Contains(row.Native.Id) && MatchesStatus(row.UserData, rowStatus));
        if (!string.IsNullOrEmpty(request.Alphabet)) candidates = candidates.Where(row => request.Alphabet == "#"
            ? StringComparer.Ordinal.Compare(row.SortName, "a") < 0 : row.SortName.StartsWith(request.Alphabet, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(request.Query))
        {
            var search = sortNames.GetSearchKey(request.Query);
            candidates = candidates.Where(row => row.SearchValues.Any(value => sortNames.GetSearchKey(value).Contains(search, StringComparison.Ordinal)));
        }
        var projections = request.State.Length > 0
            ? await JellyfinMod.Services.Import.QueueReadModel.ProjectAsync(database, snapshots, entries.Select(entry => entry.Id).ToArray(), cancellationToken)
            : null;
        // A placeholder row is in the entry's state (not downloaded, downloading), never on disk.
        if (projections is { } states) candidates = candidates.Where(row => request.State.Contains(row.Native is null || row.IsPlaceholder
            ? new EntryDto(row.Entry!, states.GetValueOrDefault(row.Entry!.Id)).State : "onDisk"));
        if (evaluations is not null)
        {
            var deadline = DateTime.UtcNow.AddDays(request.DueWithinDays!.Value);
            var dueEntryIds = evaluations.SelectMany(group => group).Where(evaluation => evaluation.State == RetentionEvaluationStates.Scheduled &&
                    evaluation.Deadline.HasValue && evaluation.Deadline.Value <= deadline)
                .Select(evaluation => evaluation.EntryId).ToHashSet();
            candidates = candidates.Where(row => row.Entry is { State: FileState.OnDisk } &&
                dueEntryIds.Contains(row.Entry.Id));
        }
        // One row per title, always: the native copy that carries the bound entry (and its retention summary)
        // wins (P1.P10, PHASE1 "never see duplicates of accessible owned titles").
        //
        // This used to run only when browsing across libraries, on the assumption that a single library cannot
        // hold the same title twice. It can: an unbound catalog entry and the native item for the same TMDB id
        // both name the same title, and the grid then showed every such show twice — 105 series became 162 rows
        // on the acceptance library, 55 of them duplicates (P7.S6). Binding is what should have collapsed them,
        // but a missing binding is a reconciliation lag, not a licence to show the user the same show twice, so
        // the display rule holds on its own.
        candidates = candidates.GroupBy(row => row.TitleIdentity).Select(group => group
            .OrderBy(row => row.Native is null).ThenBy(row => row.Entry is null)
            .ThenBy(row => row.Identity, StringComparer.Ordinal).First());
        var filtered = candidates.ToArray();
        Array.Sort(filtered, (left, right) => Compare(left, right, request));
        var page = filtered.Skip(request.StartIndex);
        if (request.Limit.HasValue) page = page.Take(request.Limit.Value);
        var isAdmin = authorization is not null &&
            (await authorization.AuthorizeAsync(User, MediaBrowser.Common.Api.Policies.RequiresElevation)).Succeeded;
        var options = new DtoOptions { Fields = [ItemFields.PrimaryImageAspectRatio, ItemFields.MediaSourceCount, ItemFields.DateCreated] };
        var pageRows = page.ToArray();
        page = pageRows;
        var pageEntries = pageRows.Where(row => row.Entry is not null).Select(row => row.Entry!).ToArray();
        evaluations ??= await EvaluationsAsync(user, request.MediaType, native, pageEntries, cancellationToken).ConfigureAwait(false);
        projections ??= await JellyfinMod.Services.Import.QueueReadModel.ProjectAsync(database, snapshots, pageEntries.Select(entry => entry.Id).ToArray(),
            cancellationToken);
        var cardRatings = await CardRatingsAsync(request.RatingSource, pageRows, cancellationToken).ConfigureAwait(false);
        // Built together: Jellyfin reads the page's user data and counts once, not once per title. All were read for this user above.
        // A collection is built on its own: counted together, Jellyfin leaves out what a collection inside it holds.
        var shown = pageRows.Where(row => row.Native is not null).Select(row => row.Native!).ToLookup(item => item is BoxSet);
        var natives = dto.GetBaseItemDtos(shown[false].ToList(), options, user, skipVisibilityCheck: true)
            .Concat(shown[true].Select(item => dto.GetBaseItemDto(item, options, user))).ToDictionary(item => item.Id);
        var rows = page.Select(row => new BrowseRow(row.Native is null ? "entry" : "native",
            row.Native is null ? null : natives[row.Native.Id], row.Entry is null ? null : new EntryDto(row.Entry, projections.GetValueOrDefault(row.Entry.Id), card: true)
            {
                PlaceholderItemId = row.IsPlaceholder ? row.Native!.Id : null
            },
            row.Entry is null ? null : RetentionSummaries.ForViewer(
                RetentionSummaries.ForEntry(row.Entry, retentionPolicy, evaluations[row.Entry.Id]), isAdmin))
        {
            Rating = cardRatings?.GetValueOrDefault(row.Identity)
        }).ToArray();
        return new BrowseResult(rows, filtered.Length, entries.Length > 0);
    }

    /// <summary>
    /// The grid's cast line (D260): the first two actors of each native title, keyed by its id. The same answer as Jellyfin's
    /// <c>/Items?ids=…&amp;fields=People</c> filtered to actors, without building whole items: Jellyfin's own order (sort order,
    /// then its list order), only people with a person item this user may see, the titles' people read in one query.
    /// </summary>
    [HttpPost("Cast")]
    public ActionResult<Dictionary<string, string>> Cast(BrowseCastRequest request)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        if (request.Ids is not { Length: <= MaxCastIds } ids || library is null) return BadRequest();
        var cast = new Dictionary<string, string>(StringComparer.Ordinal);
        if (ids.Length == 0) return cast;
        // Jellyfin's own visibility for one item by id, as its /Items/{id} applies it: the item's ratings and tags, its parents' and
        // the user's library access (IsVisibleStandalone). An ids query skips the user's library filter, so IsVisible alone let a
        // user limited to some libraries read the cast of a title in another (review P1, 2026-11-28).
        var items = library.GetItemList(new InternalItemsQuery(user) { ItemIds = ids.Distinct().ToArray() })
            .Where(item => item.IsVisibleStandalone(user)).ToArray();
        var people = library.GetPeopleByItems(items.Where(item => item.SupportsPeople).Select(item => item.Id).ToArray());
        IEnumerable<PersonInfo> Actors(BaseItem item) => (people.GetValueOrDefault(item.Id) ?? [])
            .Where(person => person.Type == Jellyfin.Data.Enums.PersonKind.Actor)
            .OrderBy(person => person.SortOrder ?? int.MaxValue);
        // The person items of each title's first two actors, the ones nearly every line shows, read in one query by the ids
        // Jellyfin's GetPerson reads them by; a name past them (after a person with no item, or one this user may not see) is
        // looked up on its own, as before.
        var personIds = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var name in items.SelectMany(item => Actors(item).Take(2)).Select(person => person.Name).Distinct(StringComparer.Ordinal))
        {
            try
            {
                personIds[name] = library.GetPersonId(name);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // Looked up on its own below, which answers no person for it.
            }
        }

        var prefetched = personIds.Count == 0 ? new Dictionary<Guid, Person>()
            : library.GetItemList(new InternalItemsQuery { ItemIds = personIds.Values.Distinct().ToArray(), GroupByPresentationUniqueKey = false })
                .OfType<Person>().GroupBy(person => person.Id).ToDictionary(group => group.Key, group => group.First());
        var shown = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool Shown(string name)
        {
            if (shown.TryGetValue(name, out var known)) return known;
            Person? person;
            try
            {
                person = personIds.TryGetValue(name, out var id) ? prefetched.GetValueOrDefault(id) : library.GetPerson(name);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                person = null;
            }

            return shown[name] = person is not null && person.IsVisible(user);
        }

        foreach (var item in items)
            cast[item.Id.ToString("N")] = string.Join(", ", Actors(item).Where(person => Shown(person.Name)).Take(2).Select(person => person.Name));
        return cast;
    }

    private const int MaxCastIds = 1000;

    /// <summary>
    /// The one source a card may show, per row of this page (P9.R5, R7): only when the request names it, from SQLite and the
    /// host's in-memory items, never from a provider.
    /// </summary>
    private async Task<Dictionary<string, RatingDto>?> CardRatingsAsync(string? source, IReadOnlyList<Candidate> rows, CancellationToken cancellationToken)
    {
        if (source is null || ratings is null) return null;
        var settings = await ratings.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        if (!settings.Enabled) return null;
        var byEntry = await ratings.ForEntriesAsync(rows.Where(row => row.Entry is not null).Select(row => row.Entry!).ToArray(), settings,
            cancellationToken).ConfigureAwait(false);
        var result = new Dictionary<string, RatingDto>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var values = row.Entry is not null ? byEntry.GetValueOrDefault(row.Entry.Id)
                : row.Native is not null && hostRatings is not null ? ratings.Project(null, [], hostRatings.Read(row.Native), settings) : null;
            if (values?.FirstOrDefault(rating => rating.Source == source) is { } chosen) result[row.Identity] = chosen;
        }

        return result;
    }

    /// <summary>
    /// The retention evaluations of these titles, by title. A series summary and the due filter read only episodes this requester may
    /// see: an episode hidden by a tag or a rating must not make its series look due or narrow its deadline (whole-review chunk 3b,
    /// P2 4; P3.T15). Only a user with content restrictions can be denied a single episode of a series they can see.
    /// </summary>
    private async Task<ILookup<Guid, RetentionEvaluation>> EvaluationsAsync(Jellyfin.Database.Implementations.Entities.User user, string mediaType,
        IReadOnlyList<BaseItem> native, IReadOnlyList<Entry> entries, CancellationToken cancellationToken)
    {
        var entryIds = entries.Select(entry => entry.Id).ToArray();
        var evaluations = await database.RetentionEvaluations.AsNoTracking()
            .Where(evaluation => entryIds.Contains(evaluation.EntryId))
            .ToArrayAsync(cancellationToken).ConfigureAwait(false);
        if (mediaType == "series" && LibraryAccess.HasContentRestrictions(user) && evaluations.Any(evaluation => evaluation.EpisodeId.HasValue))
            evaluations = await ReadableEpisodeEvaluationsAsync(user, native, entries, evaluations, cancellationToken).ConfigureAwait(false);
        return evaluations.ToLookup(evaluation => evaluation.EntryId);
    }

    /// <summary>The evaluations of movies, series and of the episodes this user may read, as the detail page reads them.</summary>
    private async Task<RetentionEvaluation[]> ReadableEpisodeEvaluationsAsync(Jellyfin.Database.Implementations.Entities.User user,
        IReadOnlyList<BaseItem> native, IReadOnlyList<Entry> entries, RetentionEvaluation[] evaluations, CancellationToken cancellationToken)
    {
        var episodeIds = evaluations.Where(evaluation => evaluation.EpisodeId.HasValue).Select(evaluation => evaluation.EpisodeId!.Value)
            .Distinct().ToArray();
        var episodes = await database.Episodes.AsNoTracking().Where(episode => episodeIds.Contains(episode.Id))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var nativeById = native.ToDictionary(item => item.Id);
        var readable = new HashSet<Guid>();
        foreach (var group in episodes.GroupBy(episode => episode.EntryId))
        {
            var entry = entries.FirstOrDefault(candidate => candidate.Id == group.Key);
            var visible = new HashSet<Guid>();
            if (entry?.JellyfinItemId is { } seriesId && nativeById.TryGetValue(seriesId, out var series))
                visible.UnionWith(access.GetEpisodeIds(user, series));
            // Further versions of readable episodes, which Jellyfin's queries leave out, when the user may see them (V1).
            var mains = visible.ToArray();
            visible.UnionWith((await database.EpisodeBindings.AsNoTracking()
                    .Where(binding => binding.OwnerItemId != null && mains.Contains(binding.OwnerItemId.Value))
                    .Select(binding => binding.JellyfinItemId).ToListAsync(cancellationToken).ConfigureAwait(false))
                .Where(itemId => access.CanSeeVersion(user, itemId)));
            readable.UnionWith(group.Where(episode => LibraryAccess.CanReadEpisode(episode, visible)).Select(episode => episode.Id));
        }

        return evaluations.Where(evaluation => evaluation.EpisodeId is not { } episodeId || readable.Contains(episodeId)).ToArray();
    }

    private static bool MatchesMetadata(Candidate row, BrowseFilters filters) =>
        filters.Status.Length == 0 && filters.Tags.Length == 0 && filters.StudioIds.Length == 0 && filters.OfficialRatings.Length == 0 &&
        filters.Features.Length == 0 && filters.VideoBasicFilter.Length == 0 && filters.VideoTypes.Length == 0 && filters.SeriesStatus.Length == 0 &&
        filters.AudioLanguages.Length == 0 && filters.SubtitleLanguages.Length == 0 &&
        (filters.Genres.Length == 0 || row.Metadata?.Genres.Any(genre => filters.Genres.Contains(genre, StringComparer.OrdinalIgnoreCase)) == true) &&
        (filters.Years.Length == 0 || row.Entry!.Year.HasValue && filters.Years.Contains(row.Entry.Year.Value));

    private static bool MatchesStatus(UserItemData? data, string[] values) => values.Length == 0 || data is not null && values.All(value => value switch
    {
        "IsPlayed" => data.Played,
        "IsUnplayed" => !data.Played,
        "IsFavorite" => data.IsFavorite,
        "IsResumable" => data.PlaybackPositionTicks > 0,
        _ => false
    });

    private static void ApplyFeature(InternalItemsQuery query, string value)
    {
        switch (value)
        {
            case "HasSubtitles": query.HasSubtitles = true; break;
            case "HasTrailer": query.HasTrailer = true; break;
            case "HasSpecialFeature": query.HasSpecialFeature = true; break;
            case "HasThemeSong": query.HasThemeSong = true; break;
            case "HasThemeVideo": query.HasThemeVideo = true; break;
            case "IsSD": query.IsHD = false; break;
            case "IsHD": query.IsHD = true; break;
            case "Is4K": query.Is4K = true; break;
            case "Is3D": query.Is3D = true; break;
        }
    }

    private static int Compare(Candidate left, Candidate right, BrowseRequest request)
    {
        foreach (var field in request.SortBy)
        {
            var result = CompareValue(left.Key(field, request.RandomSeed), right.Key(field, request.RandomSeed));
            if (result == 0 && field == "SortName") result = StringComparer.Ordinal.Compare(left.Title, right.Title);
            if (result != 0) return request.SortOrder == "Descending" ? -result : result;
        }
        // Stabilize equal keys so titles cannot repeat or disappear between pages.
        var providerOrder = StringComparer.Ordinal.Compare(left.TitleIdentity, right.TitleIdentity);
        return providerOrder == 0 ? StringComparer.Ordinal.Compare(left.Identity, right.Identity) : providerOrder;
    }

    private static int CompareValue(IComparable? left, IComparable? right) => left is null ? (right is null ? 0 : -1) :
        right is null ? 1 : left is string text ? StringComparer.Ordinal.Compare(text, (string)right) : left.CompareTo(right);

    /// <summary>
    /// The entries of titles with no file whose Jellyfin item is a placeholder (P1.FU26), by that item: a placeholder movie of the
    /// plugin's, or a series item, for an entry of the same TMDB id in the item's library that is not on disk and not bound to
    /// another item listed here.
    /// </summary>
    private Dictionary<Guid, Entry> PlaceholderEntries(IReadOnlyList<BaseItem> native, Dictionary<Guid, Entry> boundEntries, IReadOnlyList<Entry> entries,
        HashSet<Guid> nativeIds)
    {
        var result = new Dictionary<Guid, Entry>();
        var waiting = entries.Where(entry => entry.State != FileState.OnDisk && (!entry.JellyfinItemId.HasValue || !nativeIds.Contains(entry.JellyfinItemId.Value)))
            .GroupBy(entry => entry.TmdbId).ToDictionary(group => group.Key, group => group.ToArray());
        if (waiting.Count == 0) return result;
        foreach (var item in native)
        {
            if (boundEntries.ContainsKey(item.Id) ||
                !(item is MediaBrowser.Controller.Entities.Movies.Movie { IsPlaceHolder: true } movie && JellyfinMod.Services.Placeholders.PlaceholderItems.IsOwn(movie.Path) ||
                  item is MediaBrowser.Controller.Entities.TV.Series)) continue;
            if (!item.ProviderIds.TryGetValue("Tmdb", out var raw) || !int.TryParse(raw, out var tmdbId) ||
                !waiting.TryGetValue(tmdbId, out var candidates)) continue;
            Guid[] libraries;
            try
            {
                libraries = library?.GetCollectionFolders(item).Select(folder => folder.Id).ToArray() ?? [];
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                libraries = [];
            }

            var entry = candidates.FirstOrDefault(candidate => candidate.TargetLibraryId is { } id && libraries.Contains(id) &&
                !result.ContainsValue(candidate));
            if (entry is not null) result[item.Id] = entry;
        }

        return result;
    }

    private sealed record Candidate(BaseItem? Native, Entry? Entry, TmdbMetadata? Metadata, string SortName, UserItemData? UserData, DateTime? SeriesDatePlayed)
    {
        /// <summary>A native row that stands for an entry it is not bound to: the title's placeholder item (P1.FU26).</summary>
        public bool IsPlaceholder => Native is not null && Entry is not null && Entry.JellyfinItemId != Native.Id;
        public string Title => Native?.Name ?? Entry!.Title;
        public IEnumerable<string> SearchValues => new[] { Title, Native?.OriginalTitle, Native?.SortName, Metadata?.OriginalTitle }.OfType<string>();
        public string Identity => Native is null ? "entry:" + Entry!.Id : "native:" + Native.Id;
        public string TitleIdentity => Entry is not null ? "tmdb:" + Entry.TmdbId :
            Native!.ProviderIds.TryGetValue("Tmdb", out var id) ? "tmdb:" + id : Identity;
        public IComparable? Key(string field, string? seed) => field switch
        {
            "SortName" => SortName,
            "DateCreated" => Native?.DateCreated ?? Entry!.AddedAt,
            "ProductionYear" => Native?.ProductionYear ?? (Native is null ? Entry!.Year : null),
            "PremiereDate" => Native is null ? Metadata?.PremiereDate ?? YearDate(Entry!.Year) : Native.PremiereDate ?? YearDate(Native.ProductionYear),
            "CommunityRating" => Native is null ? Metadata?.CommunityRating : (double?)Native.CommunityRating,
            "CriticRating" => (double?)Native?.CriticRating,
            "Runtime" => Native is null ? (long?)Metadata?.RuntimeMinutes * TimeSpan.TicksPerMinute : Native.RunTimeTicks,
            "DateLastContentAdded" => (Native as Folder)?.DateLastMediaAdded,
            "OfficialRating" => Native?.InheritedParentalRatingValue,
            "DatePlayed" => UserData?.LastPlayedDate,
            "SeriesDatePlayed" => SeriesDatePlayed,
            "PlayCount" => UserData?.PlayCount,
            "Random" => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed + ":" + TitleIdentity))),
            _ => null
        };

        private static DateTime? YearDate(int? year) => year is >= 1 and <= 9999 ? new DateTime(year.Value, 1, 1) : null;
    }
}

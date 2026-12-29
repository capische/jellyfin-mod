using System.Text.Json;
using JellyfinMod.Api.Contracts;
using JellyfinMod.Data;
using JellyfinMod.Services;
using JellyfinMod.Services.Import;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace JellyfinMod.Api;

/// <summary>Authorized durable entries; no Phase 1 operation deletes media.</summary>
[ApiController, Authorize, Route("JellyfinMod/Entries")]
public sealed class EntriesController(
    ModDbContext database,
    DatabaseInitializer readiness,
    LibraryAccess access,
    TmdbClient tmdb,
    ReconciliationLibraryLock libraryLock,
    RetentionExecutionGate retentionGate,
    RetentionEvaluator retentionEvaluator,
    CatalogSortName sortNames,
    JellyfinItemReconciliationRunner? reconciliation = null,
    IAuthorizationService? authorization = null,
    LibraryWriteBudget? writeBudget = null,
    JellyfinMod.Services.Import.ClientSnapshotCache? snapshots = null,
    MediaBrowser.Controller.Library.IMediaSourceManager? mediaSources = null,
    UnixFileInspector? files = null,
    TimeProvider? clock = null,
    MediaBrowser.Controller.Library.ILibraryManager? library = null,
    MediaBrowser.Controller.Library.IUserDataManager? userData = null,
    JellyfinMod.Services.Placeholders.PlaceholderSyncQueue? placeholderQueue = null,
    JellyfinMod.Services.Placeholders.PlaceholderService? placeholderService = null,
    JellyfinMod.Services.Ratings.RatingsStore? ratings = null,
    JellyfinMod.Services.Ratings.RatingsAutoFetch? ratingsFetch = null,
    LeanItemQueries? lean = null) : ControllerBase
{
    /// <summary>
    /// The catalog entries a placeholder movie or series of the plugin's stands for (P1.FU26, P1.FU30): a placeholder is never
    /// bound, so a lookup by its id finds the movie or series entry of its TMDB id in its library. A file-less series is the
    /// plugin's own series item (and is made again with a new id after a delete in Jellyfin), so its cards, seasons and
    /// episodes find their entry through it. A placeholder's ratings find their entry the same way (P9.R5).
    /// </summary>
    private Task<Guid[]> PlaceholderTitleEntriesAsync(Guid itemId, CancellationToken cancellationToken) =>
        PlaceholderTitleEntriesAsync(library, database, itemId, cancellationToken);

    internal static async Task<Guid[]> PlaceholderTitleEntriesAsync(MediaBrowser.Controller.Library.ILibraryManager? library,
        ModDbContext database, Guid itemId, CancellationToken cancellationToken)
    {
        try
        {
            var stub = library?.GetItemById(itemId);
            var mediaType = stub switch
            {
                MediaBrowser.Controller.Entities.Movies.Movie { IsPlaceHolder: true } => "movie",
                MediaBrowser.Controller.Entities.TV.Series => "series",
                _ => null
            };
            if (mediaType is null || !JellyfinMod.Services.Placeholders.PlaceholderItems.IsOwn(stub!.Path) ||
                JellyfinMod.Services.Placeholders.PlaceholderItems.TmdbIdOfPath(stub.Path) is not { } tmdbId)
                return [];
            var libraries = library!.GetCollectionFolders(stub).Select(folder => (Guid?)folder.Id).ToArray();
            return await database.Entries.AsNoTracking()
                .Where(entry => entry.MediaType == mediaType && entry.TmdbId == tmdbId && libraries.Contains(entry.TargetLibraryId))
                .Select(entry => entry.Id).ToArrayAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException and not OperationCanceledException)
        {
            return [];
        }
    }

    /// <summary>The entries whose selected item, or any other bound copy of the title, is one of these items.</summary>
    internal static IQueryable<Guid> TitleEntries(ModDbContext database, Guid[] itemIds) =>
        database.Entries.Where(entry => entry.JellyfinItemId != null && itemIds.Contains(entry.JellyfinItemId.Value)).Select(entry => entry.Id)
            .Concat(database.EntryBindings.Where(binding => itemIds.Contains(binding.JellyfinItemId)).Select(binding => binding.EntryId));

    /// <summary>The main item of a native version, or null when the item is its own main item or cannot be read (V1).</summary>
    private Guid? MainVersionOf(Guid itemId)
    {
        try
        {
            return library?.GetItemById(itemId) is MediaBrowser.Controller.Entities.Video video
                ? JellyfinNativeTitleSource.PrimaryVersionId(video)
                : null;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// The series of a placeholder episode of the plugin's (P1.FU24), or null: a placeholder is bound to nothing, so a lookup by
    /// its id finds the series' entry through its series.
    /// </summary>
    private Guid? PlaceholderSeriesOf(Guid itemId)
    {
        try
        {
            return library?.GetItemById(itemId) is MediaBrowser.Controller.Entities.TV.Episode { IsPlaceHolder: true } stub &&
                JellyfinMod.Services.Placeholders.PlaceholderItems.IsOwn(stub.Path) && stub.SeriesId != Guid.Empty
                ? stub.SeriesId
                : null;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>Lists accessible entries with exact totals after filters.</summary>
    [HttpGet]
    public async Task<ActionResult<EntriesResult>> List([FromQuery] string? mediaType, [FromQuery] Guid? targetLibraryId, [FromQuery] Guid? jellyfinItemId,
        [FromQuery] string? query, [FromQuery] string[]? state, [FromQuery] int startIndex = 0, [FromQuery] int limit = 100,
        [FromQuery] string sortBy = "SortName", [FromQuery] string sortOrder = "Ascending", CancellationToken cancellationToken = default)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        if (mediaType is not (null or "movie" or "series") || startIndex < 0 || limit is < 1 or > 200 || query?.Length > 200 ||
            sortBy is not ("SortName" or "DateCreated" or "ProductionYear") || sortOrder is not ("Ascending" or "Descending") ||
            state?.Any(value => !Enum.GetValues<FileState>().Any(s => FileStates.ToWire(s) == value)) == true) return BadRequest();
        if (targetLibraryId is { } libraryId && (mediaType is { } type
                ? !access.CanUseLibrary(user, type, libraryId)
                : !access.CanUseLibrary(user, libraryId))) return NotFound();
        var candidates = database.Entries.AsNoTracking().AsQueryable();
        if (mediaType is not null) candidates = candidates.Where(entry => entry.MediaType == mediaType);
        if (targetLibraryId.HasValue) candidates = candidates.Where(entry => entry.TargetLibraryId == targetLibraryId);
        var visible = await VisibleAsync(user, candidates, targetLibraryId, jellyfinItemId, cancellationToken);
        if (!string.IsNullOrWhiteSpace(query))
        {
            var search = sortNames.GetSearchKey(query);
            visible = visible.Where(entry => sortNames.GetSearchKey(entry.Title).Contains(search, StringComparison.Ordinal));
        }
        var visibleRows = visible.ToArray();
        var projections = await JellyfinMod.Services.Import.QueueReadModel.ProjectAsync(database, snapshots,
            visibleRows.Select(entry => entry.Id).ToArray(), cancellationToken);
        // The File filter follows the projected state, so a downloading title is found under Downloading (PHASE4 A6 (d)).
        var rows = visibleRows.Select(entry => new EntryDto(entry, projections.GetValueOrDefault(entry.Id)))
            .Where(dto => state is not { Length: > 0 } || state.Contains(dto.State)).ToArray();
        Func<EntryDto, object?> key = sortBy switch { "DateCreated" => entry => entry.AddedAt, "ProductionYear" => entry => entry.Year, _ => entry => entry.Title };
        var ordered = sortOrder == "Descending" ? rows.OrderByDescending(key) : rows.OrderBy(key);
        return new EntriesResult(ordered.ThenBy(entry => entry.Id).Skip(startIndex).Take(limit).ToArray(), rows.Length);
    }

    /// <summary>The candidates the user may read: with an item, only the entries it belongs to.</summary>
    private async Task<IEnumerable<Entry>> VisibleAsync(Jellyfin.Database.Implementations.Entities.User user, IQueryable<Entry> candidates, Guid? targetLibraryId, Guid? jellyfinItemId,
        CancellationToken cancellationToken)
    {
        // Any bound native copy finds its entry, not only the selected one (P1.P11); a native episode finds its
        // series, and a reclaimed native item finds the entry it belonged to through the reclaim audit (P3.T14).
        // An extra version of a movie or episode (Continue Watching lists the version being resumed) also finds the title
        // of its main item, whether or not the version itself is bound yet (V1, analysis C13).
        if (jellyfinItemId is { } itemId)
        {
            var titleId = PlaceholderSeriesOf(itemId) ?? itemId;
            var ids = new[] { itemId, MainVersionOf(itemId) ?? itemId, titleId }.Distinct().ToArray();
            // Each way to an entry is its own lookup by the item's id, so each uses its index: one condition with them all read the
            // whole catalog, its episodes and their bindings for one item.
            var entryIds = await TitleEntries(database, ids)
                .Concat(database.Episodes.Where(episode => episode.JellyfinItemId != null && ids.Contains(episode.JellyfinItemId.Value))
                    .Select(episode => episode.EntryId))
                .Concat(database.EpisodeBindings.Where(binding => ids.Contains(binding.JellyfinItemId))
                    .Join(database.Episodes, binding => binding.EpisodeId, episode => episode.Id, (_, episode) => episode.EntryId))
                .Concat(database.RetentionOperations.Where(operation => operation.JellyfinItemId == itemId && operation.EntryId != null &&
                    operation.State == RetentionOperationStates.Completed).Select(operation => operation.EntryId!.Value))
                .ToListAsync(cancellationToken);
            entryIds.AddRange(await PlaceholderTitleEntriesAsync(titleId, cancellationToken));
            candidates = candidates.Where(entry => entryIds.Contains(entry.Id));
        }
        var candidateRows = await candidates.ToListAsync(cancellationToken);
        // A lookup by item checks its few candidates one by one; a list reads each library's items once.
        var nativeIds = candidateRows.Where(entry => entry.JellyfinItemId.HasValue).GroupBy(entry => entry.MediaType)
            .ToDictionary(group => group.Key, group => (IReadOnlySet<Guid>)(jellyfinItemId.HasValue
                ? group.Select(entry => entry.JellyfinItemId!.Value).Distinct()
                    .Where(id => access.NativeItem(user, group.Key, targetLibraryId, id) is not null).ToHashSet()
                : access.GetNativeItems(user, group.Key, targetLibraryId).Select(item => item.Id).ToHashSet()));
        return candidateRows.Where(entry => access.CanRead(user, entry, nativeIds.GetValueOrDefault(entry.MediaType) ?? new HashSet<Guid>()));
    }

    /// <summary>Creates a title and episode snapshot atomically, or returns its unchanged existing entry.</summary>
    [HttpPost]
    public async Task<ActionResult<CreateEntryResult>> Create(CreateEntryRequest request, CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        if (!access.CanUseLibrary(user, request.MediaType, request.TargetLibraryId)) return NotFound();
        var existing = await FindExisting(request, cancellationToken);
        if (existing is not null && access.CanRead(user, existing)) return new CreateEntryResult(new EntryDto(existing), false);
        // A hidden existing title answers exactly like a metadata-restricted one, after the same TMDB call, so
        // neither the body nor the timing reveals that it is held (P1.P11).
        var hiddenExisting = existing is not null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            var metadata = await tmdb.GetDetailsAsync(request.MediaType, request.TmdbId, timeout.Token);
            var episodes = await tmdb.GetEpisodesAsync(metadata, timeout.Token);
            if (hiddenExisting) return NotFound();
            await using var lease = await libraryLock.TryAcquireAsync(request.TargetLibraryId, LibraryWait, timeout.Token);
            if (lease is null) return LibraryBusy();
            var owned = access.FindOwned(user, metadata, request.TargetLibraryId);
            if (owned is null && !access.CanReadMetadata(user, metadata)) return NotFound();
            existing = await FindExisting(request, timeout.Token);
            if (existing is not null)
                return await CompleteConcurrentAdd(existing, episodes, user, timeout.Token);
            var entry = new Entry
            {
                MediaType = request.MediaType, TmdbId = request.TmdbId, TargetLibraryId = request.TargetLibraryId,
                Title = metadata.Title, Year = metadata.PremiereDate?.Year, ImdbId = metadata.ImdbId,
                Overview = metadata.Overview, PosterPath = metadata.PosterPath,
                MetadataJson = JsonSerializer.Serialize(request.MediaType == "series" ? metadata.WithEpisodeRatings(episodes) : metadata),
                JellyfinItemId = owned?.Id, State = owned is null ? FileState.None : FileState.OnDisk,
                NativeRating = owned is null ? null : owned.CustomRating ?? owned.OfficialRating,
                NativeTagsJson = owned is null ? null
                    : JsonSerializer.Serialize((owned.Tags ?? []).Order(StringComparer.Ordinal).ToArray())
            };
            database.Entries.Add(entry);
            foreach (var episode in episodes) episode.EntryId = entry.Id;
            access.BindEpisodes(user, owned, episodes);
            database.Episodes.AddRange(episodes);
            // Who added it (nm): the person a stopped download of the title is shown to, beside administrators.
            database.History.Add(new HistoryRecord
            {
                EntryId = entry.Id, EventType = "added", Summary = "Added to library",
                Data = JsonSerializer.Serialize(new { userId = user.Id })
            });
            try
            {
                // EF commits entries, episodes and history in the same transaction.
                await database.SaveChangesAsync(timeout.Token);
            }
            catch (DbUpdateException error) when (error.InnerException is SqliteException { SqliteErrorCode: 19 })
            {
                database.ChangeTracker.Clear();
                existing = await FindExisting(request, cancellationToken);
                if (existing is null) throw;
                return await CompleteConcurrentAdd(existing, episodes, user, cancellationToken);
            }

            // A title added with no file becomes a Jellyfin placeholder item within seconds (P1.FU26).
            placeholderQueue?.Enqueue(entry.TargetLibraryId, entry.Id);
            // Its ratings are fetched within seconds in the background, not at 04:00 (user decision 8).
            ratingsFetch?.Arrived(entry.Id);
            return new CreateEntryResult(new EntryDto(entry), true);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Problem(statusCode: 504, title: "TMDB metadata timed out. Please try again.");
        }
        catch (TmdbException error)
        {
            return Problem(statusCode: (int)error.StatusCode, title: error.Message);
        }
    }

    /// <summary>Refreshes a series metadata snapshot atomically while preserving durable local episode identity and settings.</summary>
    [HttpPost("{id:guid}/Refresh"), Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<EntryDetail>> Refresh(Guid id, CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        var visible = await database.Entries.AsNoTracking().SingleOrDefaultAsync(e => e.Id == id, cancellationToken);
        if (visible is null || !access.CanManage(user, visible)) return NotFound();
        if (visible.MediaType != "series" || visible.TargetLibraryId is not { } libraryId) return BadRequest();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            var outcome = await new SeriesMetadataRefresher(database, tmdb, libraryLock, retentionGate, reconciliation, writeBudget, access)
                .RefreshAsync(id, timeout.Token);
            if (outcome == SeriesRefreshOutcome.LibraryBusy) return LibraryBusy();
            if (outcome == SeriesRefreshOutcome.NotFound) return NotFound();
            placeholderQueue?.Enqueue(visible.TargetLibraryId, id);
            database.ChangeTracker.Clear();
            var refreshed = await database.Entries.AsNoTracking().SingleAsync(e => e.Id == id, cancellationToken);
            return await BuildDetail(refreshed, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Problem(statusCode: 504, title: "TMDB metadata timed out. Please try again.");
        }
        catch (TmdbException error)
        {
            return Problem(statusCode: (int)error.StatusCode, title: error.Message);
        }
    }

    /// <summary>One TMDB episode-list load per entry at a time; a concurrent caller shares its result (P1.FU9).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, Task<ListLoadFailure?>> EpisodeListLoads = new();

    /// <summary>Why a series' first episode-list load failed, as the Refresh answers it.</summary>
    private sealed record ListLoadFailure(int Status, string? Title, string? Type = null);

    /// <summary>
    /// Loads a series' full TMDB season and episode list the first time anyone who may see the entry opens it (P1.FU9),
    /// and once more for a list loaded before the series' metadata kept season overviews and episode ratings (P1.FU14) or
    /// its cast and the episodes' guest stars and crew (P1.FU15).
    /// Once the list is loaded, or for a movie, it answers the detail unchanged without asking TMDB. Since 2026-11-26 the
    /// <see cref="EpisodeListPreloader"/> loads every series' list in the background and refreshes the ones still airing, so
    /// this load runs only for a series opened before the preload reached it.
    /// </summary>
    [HttpPost("{id:guid}/EpisodeList")]
    public async Task<ActionResult<EntryDetail>> EpisodeList(Guid id, CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        var entry = await database.Entries.AsNoTracking().SingleOrDefaultAsync(e => e.Id == id, cancellationToken);
        // Exactly who may read the entry detail (GET Entries/{id}).
        if (entry is null || !await CanOpenAsync(user, entry)) return NotFound();
        if (entry.MediaType != "series" || entry.TargetLibraryId is null || await EpisodeListCurrentAsync(id, cancellationToken))
            return await BuildDetail(entry, cancellationToken);

        var load = new TaskCompletionSource<ListLoadFailure?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var shared = EpisodeListLoads.GetOrAdd(id, load.Task);
        if (shared == load.Task)
        {
            // This request runs the load and waits for it whatever its caller does, so its database context outlives the
            // load and the callers sharing it get its result; the load has its own 60-second limit.
            try
            {
                load.SetResult(await LoadEpisodeListAsync(id));
            }
            catch (Exception error)
            {
                load.SetException(error);
            }
            finally
            {
                EpisodeListLoads.TryRemove(new KeyValuePair<Guid, Task<ListLoadFailure?>>(id, load.Task));
            }
        }

        var failure = await shared.WaitAsync(cancellationToken);
        if (failure is not null)
        {
            if (failure.Type == "library_busy") return LibraryBusy();
            return failure.Status == 404 && failure.Title is null ? NotFound() : Problem(statusCode: failure.Status, title: failure.Title);
        }
        // The episodes just listed get their placeholders now (P1.FU26), a series with no file its own folder.
        if (shared == load.Task) placeholderQueue?.Enqueue(entry.TargetLibraryId, id);
        database.ChangeTracker.Clear();
        var loaded = await database.Entries.AsNoTracking().SingleOrDefaultAsync(e => e.Id == id, cancellationToken);
        return loaded is null ? NotFound() : await BuildDetail(loaded, cancellationToken);
    }

    /// <summary>Whether a series has its TMDB list: a TMDB episode row, or the record of its first load (P1.FU).</summary>
    private async Task<bool> EpisodeListLoadedAsync(Guid id, CancellationToken cancellationToken) =>
        await database.Episodes.AnyAsync(episode => episode.EntryId == id && episode.TmdbId > 0, cancellationToken) ||
        await database.History.AnyAsync(record => record.EntryId == id &&
            record.EventType == SeriesMetadataRefresher.EpisodeListEvent, cancellationToken);

    /// <summary>
    /// Whether a series' list is loaded and its stored metadata has the episode ratings (P1.FU14) and the regular cast
    /// (P1.FU15): a list loaded before either is loaded once more, which also brings the season overviews and every
    /// episode's guest stars and crew.
    /// </summary>
    private async Task<bool> EpisodeListCurrentAsync(Guid id, CancellationToken cancellationToken) =>
        await EpisodeListLoadedAsync(id, cancellationToken) && SeriesMetadataRefresher.HasCurrentListMetadata(await database.Entries
            .AsNoTracking().Where(entry => entry.Id == id).Select(entry => entry.MetadataJson).SingleOrDefaultAsync(cancellationToken));

    /// <summary>Runs the Refresh's own load once, unless a load that just finished already did it.</summary>
    private async Task<ListLoadFailure?> LoadEpisodeListAsync(Guid id)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            if (await EpisodeListCurrentAsync(id, timeout.Token)) return null;
            var outcome = await new SeriesMetadataRefresher(database, tmdb, libraryLock, retentionGate, reconciliation, writeBudget, access)
                .RefreshAsync(id, timeout.Token);
            return outcome switch
            {
                SeriesRefreshOutcome.LibraryBusy => new ListLoadFailure(503, null, "library_busy"),
                SeriesRefreshOutcome.NotFound => new ListLoadFailure(404, null),
                _ => null
            };
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return new ListLoadFailure(504, "TMDB metadata timed out. Please try again.");
        }
        catch (TmdbException error)
        {
            return new ListLoadFailure((int)error.StatusCode, error.Message);
        }
    }

    /// <summary>Gets an entry, history and tracked episodes without native IDs for inaccessible media.</summary>
    [HttpGet("{id:guid}")]
    public async Task<ActionResult<EntryDetail>> Detail(Guid id, CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        access.RememberNativeItems();
        var entry = await database.Entries.AsNoTracking().SingleOrDefaultAsync(e => e.Id == id, cancellationToken);
        if (entry is null || !await CanOpenAsync(user, entry)) return NotFound();
        return await BuildDetail(entry, cancellationToken);
    }

    /// <summary>
    /// Who may read an entry's detail, by its own library: a list, which looks in every library, can hold an entry whose item has moved
    /// to another. Administrators can open an entry whose library was removed, so they can Refresh or Remove it (P2.R7).
    /// </summary>
    private async Task<bool> CanOpenAsync(Jellyfin.Database.Implementations.Entities.User user, Entry entry) =>
        access.CanRead(user, entry) || !access.IsLiveLibrary(entry.TargetLibraryId) && await IsAdministratorAsync();

    /// <summary>
    /// The plugin's part of a Jellyfin title's page in one answer (ip.23): the entry of the item, as <c>Entries?jellyfinItemId=</c>
    /// finds it, and its detail, as <c>Entries/{id}</c> answers it, which a page used to ask one after the other. A title the user may
    /// not see, one that is not there and one without an entry answer alike: no entry. The episodes Jellyfin has come without their
    /// overview and credits, over half of a long show's answer, which its page reads from Jellyfin (ip.30).
    /// </summary>
    [HttpGet("/JellyfinMod/Title/{itemId:guid}")]
    public async Task<ActionResult<TitleResult>> Title(Guid itemId, CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        access.RememberNativeItems();
        // The list's own lookup and order, without its rows' queue state, which the detail reads itself.
        var visible = await VisibleAsync(user, database.Entries.AsNoTracking(), null, itemId, cancellationToken);
        var entry = visible.OrderBy(found => found.Title).ThenBy(found => found.Id).FirstOrDefault();
        return new TitleResult(entry is null || !await CanOpenAsync(user, entry) ? null : await BuildDetail(entry, cancellationToken, forTitle: true));
    }

    /// <summary>Updates admin-controlled future monitoring; unsupported settings are rejected.</summary>
    [HttpPatch("{id:guid}"), Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<EntryDto>> Patch(Guid id, PatchEntryRequest request, CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        var entry = await database.Entries.SingleOrDefaultAsync(e => e.Id == id, cancellationToken);
        if (entry is null || !access.CanRead(user, entry)) return NotFound();
        if (!request.Monitored.HasValue && !request.QualityProfileIdSpecified && request.SearchNow != true) return BadRequest();
        if (request.QualityProfileId is { } profileId &&
            !await database.AcquisitionQualityProfiles.AnyAsync(profile => profile.Id == profileId, cancellationToken))
            return BadRequest(new ProblemDetails { Status = 400, Type = "invalid_quality_profile", Title = "The quality profile does not exist." });
        // Monitoring again, or searching with another profile, starts the automatic searches afresh (whole-review chunk
        // 2c, P2 7): two profiles can share a revision number, so the switch itself is the change.
        if (request.Monitored is true && !entry.Monitored ||
            request.QualityProfileIdSpecified && request.QualityProfileId != entry.QualityProfileId)
            await ResetBackoffAsync(entry.Id, null, cancellationToken);
        if (request.Monitored.HasValue) entry.Monitored = request.Monitored.Value;
        // Saving a profile is a separate administrator action; searches never change it (P4.A1).
        if (request.QualityProfileIdSpecified) entry.QualityProfileId = request.QualityProfileId;
        if (request.SearchNow == true)
        {
            // A series asks for each of its episodes that still lacks a file.
            List<(Guid TargetId, Guid? EpisodeId)> targets = entry.MediaType == "movie"
                ? [(entry.Id, null)]
                : (await database.Episodes.AsNoTracking().Where(episode => episode.EntryId == entry.Id && episode.State != FileState.OnDisk)
                    .Select(episode => episode.Id).ToListAsync(cancellationToken)).Select(episodeId => (episodeId, (Guid?)episodeId)).ToList();
            foreach (var (targetId, episodeId) in targets)
                await RequestSearchAsync(entry.Id, targetId, episodeId, cancellationToken);
        }

        await SaveMonitoringAsync(request.Monitored, entry.TargetLibraryId, cancellationToken);
        return new EntryDto(entry);
    }

    /// <summary>
    /// Saves a monitoring change. Stopping monitoring saves under the library lease a grab's admission takes, so a grab is
    /// either admitted before it (and its dispatch checks again) or sees it (Codex round 2 P2).
    /// </summary>
    private async Task SaveMonitoringAsync(bool? monitored, Guid? libraryId, CancellationToken cancellationToken)
    {
        if (monitored != false || libraryId is not { } library)
        {
            await database.SaveChangesAsync(cancellationToken);
            return;
        }

        await using var lease = await libraryLock.AcquireAsync(library, cancellationToken);
        await database.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Resets a target's backoff and asks the next automation run to search it (P6.M3).</summary>
    private async Task RequestSearchAsync(Guid entryId, Guid targetId, Guid? episodeId, CancellationToken cancellationToken)
    {
        var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        var row = await database.AutomationTargets.SingleOrDefaultAsync(value => value.TargetId == targetId, cancellationToken);
        if (row is null)
        {
            row = new AutomationTargetState { TargetId = targetId, EntryId = entryId, EpisodeId = episodeId };
            database.AutomationTargets.Add(row);
        }

        row.SearchNowRequestedAt = now;
        row.NextSearchAt = now;
        row.ConsecutiveEmpty = 0;
    }

    /// <summary>Exempts an entry, including every episode in a series, from automatic retention.</summary>
    [HttpPost("{id:guid}/Keep"), Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<EntryDto>> Keep(Guid id, CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        var visible = await database.Entries.AsNoTracking().SingleOrDefaultAsync(
            entry => entry.Id == id, cancellationToken).ConfigureAwait(false);
        if (visible is null || !access.CanManage(user, visible)) return NotFound();
        if (!visible.TargetLibraryId.HasValue) return BadRequest();

        await using var executionLease = await retentionGate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        await using var libraryLease = await libraryLock.AcquireAsync(
            visible.TargetLibraryId.Value, cancellationToken).ConfigureAwait(false);
        database.ChangeTracker.Clear();
        var entry = await database.Entries.SingleOrDefaultAsync(
            candidate => candidate.Id == id, cancellationToken).ConfigureAwait(false);
        if (entry is null || !access.CanRead(user, entry)) return NotFound();
        if (entry.RetentionPolicy == RetentionPolicy.Never) return new EntryDto(entry);

        entry.RetentionPolicy = RetentionPolicy.Never;
        database.History.Add(new HistoryRecord
        {
            EntryId = entry.Id,
            EventType = "retention_kept",
            Summary = entry.MediaType == "series"
                ? "Kept series and all episodes indefinitely"
                : "Kept media indefinitely"
        });
        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        // Only this title's targets can change; re-evaluating every title would hold the write lock for minutes on a slow
        // disk (RET3-R6).
        await retentionEvaluator.EvaluateEntriesAsync([entry.Id], cancellationToken).ConfigureAwait(false);
        return new EntryDto(entry);
    }

    /// <summary>
    /// Exempts one episode, every version of it, from automatic retention (P10.E2). Administrators only; one action, no
    /// confirmation, idempotent, one history event on change. Keep on the series already covers every episode.
    /// </summary>
    [HttpPost("{id:guid}/Episodes/{episodeId:guid}/Keep"), Authorize(Policy = Policies.RequiresElevation)]
    public Task<ActionResult<EpisodeDto>> KeepEpisode(Guid id, Guid episodeId, CancellationToken cancellationToken) =>
        ChangeEpisodeRetentionAsync(id, episodeId, RetentionPolicy.Never, null, cancellationToken);

    /// <summary>
    /// Stops keeping one episode (PHASE10 Q4, answered 2026-09-24). Its own window, if it has one, applies again, else its
    /// series'; its grace restarts now rather than reusing an old deadline. A kept series still keeps the episode.
    /// </summary>
    [HttpDelete("{id:guid}/Episodes/{episodeId:guid}/Keep"), Authorize(Policy = Policies.RequiresElevation)]
    public Task<ActionResult<EpisodeDto>> UnkeepEpisode(Guid id, Guid episodeId, CancellationToken cancellationToken) =>
        ChangeEpisodeRetentionAsync(id, episodeId, null, null, cancellationToken);

    /// <summary>
    /// Sets one episode's own retention: inherit its series' window, its own number of days, or never (PHASE10 Q4). The
    /// episode's grace restarts now. Series Keep wins over any episode window (PHASE10 Q2).
    /// </summary>
    [HttpPut("{id:guid}/Episodes/{episodeId:guid}/Retention"), Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<EpisodeDto>> SetEpisodeRetention(Guid id, Guid episodeId, EpisodeRetentionRequest request,
        CancellationToken cancellationToken)
    {
        RetentionPolicy? policy = request.Policy switch
        {
            "inherit" => RetentionPolicy.Inherit,
            "days" => RetentionPolicy.Days,
            "never" => RetentionPolicy.Never,
            _ => null
        };
        if (policy is null || policy == RetentionPolicy.Days && request.ReclaimAfterDays is not (>= 1 and <= 3650) ||
            policy != RetentionPolicy.Days && request.ReclaimAfterDays is not null)
            return BadRequest(new ProblemDetails { Status = 400, Type = "invalid_retention",
                Title = "Choose inherit, never, or a number of days from 1 to 3650." });
        return await ChangeEpisodeRetentionAsync(id, episodeId, policy, request.ReclaimAfterDays, cancellationToken);
    }

    /// <summary>
    /// Applies an administrator's episode retention change under the retention gate and the library lock, so a change that
    /// returns has won any race with an unlink of this episode. <paramref name="policy"/> null means un-Keep.
    /// </summary>
    private async Task<ActionResult<EpisodeDto>> ChangeEpisodeRetentionAsync(Guid id, Guid episodeId, RetentionPolicy? policy,
        int? days, CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        var visible = await database.Entries.AsNoTracking().SingleOrDefaultAsync(
            entry => entry.Id == id, cancellationToken).ConfigureAwait(false);
        if (visible is null || !access.CanManage(user, visible) || visible.MediaType != "series") return NotFound();
        if (!visible.TargetLibraryId.HasValue) return BadRequest();

        await using var executionLease = await retentionGate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        await using var libraryLease = await libraryLock.AcquireAsync(
            visible.TargetLibraryId.Value, cancellationToken).ConfigureAwait(false);
        database.ChangeTracker.Clear();
        var entry = await database.Entries.SingleOrDefaultAsync(candidate => candidate.Id == id, cancellationToken)
            .ConfigureAwait(false);
        if (entry is null || !access.CanRead(user, entry)) return NotFound();
        var episode = await database.Episodes.SingleOrDefaultAsync(candidate => candidate.EntryId == id &&
            candidate.Id == episodeId, cancellationToken).ConfigureAwait(false);
        if (episode is null || !access.CanReadEpisode(user, episode)) return NotFound();

        var keeping = policy == RetentionPolicy.Never && days is null;
        var targetPolicy = policy ?? (episode.ReclaimAfterDays is > 0 ? RetentionPolicy.Days : RetentionPolicy.Inherit);
        if (policy is null && episode.RetentionPolicy != RetentionPolicy.Never) targetPolicy = episode.RetentionPolicy;
        var targetDays = policy == RetentionPolicy.Days ? days : policy is null ? episode.ReclaimAfterDays
            : policy == RetentionPolicy.Never ? episode.ReclaimAfterDays : null;
        if (episode.RetentionPolicy != targetPolicy || episode.ReclaimAfterDays != targetDays)
        {
            var label = $"S{episode.SeasonNumber:00}E{episode.EpisodeNumber:00}";
            var (eventType, summary) = targetPolicy switch
            {
                RetentionPolicy.Never => ("episode_kept", $"Kept {label} indefinitely"),
                _ when episode.RetentionPolicy == RetentionPolicy.Never && policy is null =>
                    ("episode_unkept", $"Stopped keeping {label}"),
                RetentionPolicy.Days => ("episode_retention_changed", $"{label} is removed {targetDays} days after watching"),
                _ => ("episode_retention_changed", $"{label} follows its series' retention")
            };
            episode.RetentionPolicy = targetPolicy;
            episode.ReclaimAfterDays = targetDays;
            database.History.Add(new HistoryRecord
            {
                EntryId = entry.Id,
                EventType = eventType,
                Summary = summary,
                Data = JsonSerializer.Serialize(new { episodeId = episode.Id, episode.SeasonNumber, episode.EpisodeNumber,
                    policy = RetentionPolicies.ToWire(targetPolicy), reclaimAfterDays = targetDays })
            });
            // Anything but a Keep restarts the episode's grace now: a changed window never reuses a deadline computed
            // under the old one, so shortening it cannot make the episode due at once (P3.T13). Under the target's
            // evaluation gate, so no evaluation in flight saves over the restart (RET3-R4).
            using (await RetentionEvaluator.HoldTargetAsync(episode.Id, cancellationToken).ConfigureAwait(false))
            {
                if (!keeping) await RestartGraceAsync(episode.Id, cancellationToken, entry.Id).ConfigureAwait(false);
                await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await retentionEvaluator.EvaluateEpisodeAsync(episode.Id, cancellationToken).ConfigureAwait(false);
        var snapshot = await database.RetentionPolicySnapshots.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == RetentionPolicyService.PolicyId, cancellationToken).ConfigureAwait(false);
        var current = await database.RetentionEvaluations.AsNoTracking().SingleOrDefaultAsync(
            item => item.TargetId == episode.Id, cancellationToken).ConfigureAwait(false);
        return new EpisodeDto(episode, RetentionSummaries.ForTarget(entry, snapshot, current, episode));
    }

    /// <summary>
    /// Keeps one file of a movie or an episode while its other versions may go (PHASE10 Q3, answered 2026-09-24).
    /// Administrators only; idempotent, one history event on change. The Keep follows the file's path and identity.
    /// </summary>
    [HttpPost("{id:guid}/Versions/{bindingId:guid}/Keep"), Authorize(Policy = Policies.RequiresElevation)]
    public Task<ActionResult<VersionKeepResult>> KeepVersion(Guid id, Guid bindingId, CancellationToken cancellationToken) =>
        ChangeVersionKeepAsync(id, bindingId, true, cancellationToken);

    /// <summary>
    /// Removes exactly one version's file (V1 decision 3, answered 2026-09-28). Administrators only. The folder, its sidecars
    /// and every other version stay; removing the last copy leaves the title (or episode) Not downloaded and unmonitored.
    /// A refusal is a 409 whose <c>reason</c> names why: <c>version_kept</c>, <c>active_session</c>,
    /// <c>multi_part_unsupported</c>, <c>media_not_writable</c>, <c>shared_path_not_all_eligible</c>, and the storage and
    /// identity reasons of the retention preview. The file waits a week in the quarantine.
    /// </summary>
    [HttpPost("{id:guid}/Versions/{bindingId:guid}/Remove"), Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<VersionRemoveResult>> RemoveVersion(Guid id, Guid bindingId, [FromServices] RetentionExecutor executor,
        CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        var entry = await database.Entries.AsNoTracking().SingleOrDefaultAsync(candidate => candidate.Id == id, cancellationToken)
            .ConfigureAwait(false);
        if (entry is null || !access.CanManage(user, entry) || !access.CanRead(user, entry) ||
            !await CanSeeVersionAsync(user, entry, bindingId, [], cancellationToken).ConfigureAwait(false)) return NotFound();

        var result = await executor.RemoveVersionAsync(id, bindingId, cancellationToken).ConfigureAwait(false);
        if (result.Reason == RetentionExecutionReasons.BindingUnavailable && result.OperationId is null) return NotFound();
        if (result.State != RetentionOperationStates.Completed)
            return Conflict(new ProblemDetails
            {
                Status = 409,
                Title = "This version was not removed.",
                Extensions = { ["reason"] = result.Reason }
            });
        return await RemovedAsync(id, result, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes files of one title for good, at once (the Free Up Space page; user, 2026-12-22). Administrators only. Each is removed as
    /// Remove this version removes it, with the same refusals, and then deleted from the quarantine. A file must still be the one the
    /// page showed (<c>confirm</c>), and every one must be visible to the user before the first goes. It stops at the first that is not
    /// removed: a 409 with the files removed before it and the <c>reason</c>. A torrent that seeds only files of this request, and was
    /// confirmed to go (<c>endsSeeding</c>), is deleted from the client with its copy once they are gone (user, 2026-12-23;
    /// <see cref="DownloadRemoval"/>): whether it may is checked before the first file goes, and again before the client is asked. What the
    /// page said removing them does (<see cref="RemovalConfirmation"/>) must still be so at each of those steps.
    /// </summary>
    [HttpPost("{id:guid}/Versions/Delete"), Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<VersionsDeleteResult>> DeleteVersions(Guid id, [FromBody] VersionsDeleteRequest request,
        [FromServices] RetentionExecutor executor, [FromServices] DiskSpaceReader disk, [FromServices] DownloadRemoval downloads, [FromServices] UnixFileInspector inspector,
        [FromServices] RetentionLiveCheck liveCheck,
        CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        if (request.WatchedOnly is not { } watchedOnly || request.Files is not { Count: > 0 } files ||
            files.Any(file => string.IsNullOrEmpty(file?.Confirmed) || file.Trims && (!watchedOnly || file.EndsSeeding))) return BadRequest();
        var entry = await database.Entries.AsNoTracking().SingleOrDefaultAsync(candidate => candidate.Id == id, cancellationToken)
            .ConfigureAwait(false);
        if (entry is null || !access.CanManage(user, entry) || !access.CanRead(user, entry)) return NotFound();
        var seriesEpisodes = new Dictionary<Guid, HashSet<Guid>>();
        foreach (var file in files)
            if (!await CanSeeVersionAsync(user, entry, file.BindingId, seriesEpisodes, cancellationToken).ConfigureAwait(false)) return NotFound();

        // One reading of the library's items for the whole removal: the torrents' checks before it, each file's, and each torrent's after it.
        using var sharedPaths = LibraryExposure.ShareItemPaths();
        // All of them before the first goes; the executor asks again for each.
        if (watchedOnly)
            foreach (var file in files)
                if (!await liveCheck.IsWatchedAsync(user, file.BindingId, cancellationToken).ConfigureAwait(false))
                    return Conflict(new VersionsDeleteResult([], RetentionExecutionReasons.ConfirmationChanged, 0, null, await ReadDiskAsync(disk).ConfigureAwait(false)));
        var (torrents, refusal) = await TorrentsToEndAsync(user, entry, files, watchedOnly, downloads, inspector, cancellationToken).ConfigureAwait(false);
        var trims = new Dictionary<Guid, (UnixFileSnapshot Library, SeedingTrim Trim)>();
        if (refusal is null && files.Any(file => file.Trims))
            (trims, refusal) = await CopiesToEmptyAsync(user, files.Where(file => file.Trims).ToArray(), downloads, inspector, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
            return Conflict(new VersionsDeleteResult([], refusal, 0, null, await ReadDiskAsync(disk).ConfigureAwait(false)));
        var results = await executor.DeleteVersionsAsync(id, files.Select(file => (file.BindingId, file.Confirmed!)).ToArray(), cancellationToken,
                watchedOnly ? user : null)
            .ConfigureAwait(false);
        var removed = new List<VersionRemoveResult>();
        foreach (var result in results.Where(result => result.State == RetentionOperationStates.Completed))
            removed.Add(await RemovedAsync(id, result, CancellationToken.None).ConfigureAwait(false));
        // The library files are gone for good; what follows is finished whether the caller still waits or not.
        var (released, seedingReason) = (0L, (string?)null);
        var gone = removed.Select(file => file.BindingId).ToHashSet();
        var waiting = removed.Where(file => !file.Deleted).Select(file => file.BindingId).ToHashSet();
        foreach (var (torrent, bindings) in torrents.Where(torrent => torrent.Bindings.All(gone.Contains)))
        {
            if (bindings.Any(waiting.Contains))
            {
                seedingReason ??= DownloadRemoval.LibraryFileWaits;
                continue;
            }

            var ended = await downloads.EndAsync(user, torrent).ConfigureAwait(false);
            released += ended.Released;
            seedingReason ??= ended.Reason;
        }

        // One that waits in the quarantine is another name of its copy.
        if (trims.Keys.Any(waiting.Contains)) seedingReason ??= DownloadRemoval.LibraryFileWaits;
        if (trims.Where(trim => gone.Contains(trim.Key) && !waiting.Contains(trim.Key)).Select(trim => trim.Value).ToArray() is { Length: > 0 } emptying)
        {
            var emptied = await downloads.TrimAsync(user, emptying.Select(trim => trim.Library).ToArray(), emptying.Select(trim => trim.Trim).ToArray()).ConfigureAwait(false);
            released += emptied.Released;
            // What is still owed is said whatever else went wrong.
            seedingReason = emptied.Reason == DownloadRemoval.RecheckFailed ? emptied.Reason : seedingReason ?? emptied.Reason;
        }

        var answer = new VersionsDeleteResult(removed, results[^1].Reason is var reason && reason != RetentionExecutionReasons.Reclaimed ? reason : null,
            released, seedingReason, await ReadDiskAsync(disk).ConfigureAwait(false));
        return answer.Reason is null ? answer : Conflict(answer);
    }

    /// <summary>
    /// The torrents that go with these files, each with the bindings it seeds, or why one that was confirmed to go may not: then nothing is
    /// removed. A torrent that was not confirmed is left alone.
    /// </summary>
    private async Task<(IReadOnlyList<(SeedingTorrent Torrent, IReadOnlyList<Guid> Bindings)> Torrents, string? Refusal)> TorrentsToEndAsync(
        Jellyfin.Database.Implementations.Entities.User user, Entry entry, IReadOnlyList<VersionToDelete> requested, bool watchedOnly, DownloadRemoval downloads,
        UnixFileInspector inspector, CancellationToken cancellationToken)
    {
        if (!requested.Any(file => file.EndsSeeding)) return ([], null);
        var ids = requested.Select(file => file.BindingId).ToArray();
        var paths = entry.MediaType == "series"
            ? await database.EpisodeBindings.AsNoTracking().Where(binding => ids.Contains(binding.Id))
                .ToDictionaryAsync(binding => binding.Id, binding => binding.MediaPath, cancellationToken).ConfigureAwait(false)
            : await database.EntryBindings.AsNoTracking().Where(binding => ids.Contains(binding.Id))
                .ToDictionaryAsync(binding => binding.Id, binding => binding.MediaPath, cancellationToken).ConfigureAwait(false);
        var leaving = new Dictionary<Guid, UnixFileSnapshot>();
        foreach (var file in requested)
            if (paths.GetValueOrDefault(file.BindingId) is { } path && inspector.TryInspect(path, out var found)) leaving[file.BindingId] = found;
        var torrents = await downloads.JudgeAsync(user, leaving.Values, TimeSpan.Zero, true, cancellationToken).ConfigureAwait(false);
        var ending = new List<(SeedingTorrent, IReadOnlyList<Guid>)>();
        foreach (var file in requested.Where(file => file.EndsSeeding && leaving.ContainsKey(file.BindingId)))
        {
            var torrent = torrents.FirstOrDefault(torrent => torrent.Identities.Contains(leaving[file.BindingId].PhysicalIdentity));
            // It stopped seeding since it was shown: with its copy gone too there is nothing left to end.
            if (torrent is null && leaving[file.BindingId].HardlinkCount == 1) continue;
            if (torrent is { Reachable: false }) return ([], ImportReasons.ClientUnreachable);
            // Watched episodes end a torrent only when it holds nothing else (Astra reviews of ip.48 and ip.50).
            if (torrent?.Verdict != SeedingTorrent.Ends || watchedOnly && !torrent.Whole) return ([], "seeding_copy_stays");
            // What goes with it, and whether that is before its goal, is what was shown (Codex review 2026-12-23, P1 1 and P2 5).
            if (RemovalConfirmation.Parse(file.Confirmed)?.Torrent != RemovalConfirmation.TorrentOf(torrent)) return ([], RetentionExecutionReasons.ConfirmationChanged);
            if (ending.All(value => value.Item1 != torrent))
                ending.Add((torrent, leaving.Where(value => torrent.Identities.Contains(value.Value.PhysicalIdentity)).Select(value => value.Key).ToArray()));
        }

        return (ending, null);
    }

    /// <summary>
    /// The copies in the download folder to empty once these library files are deleted, or why one that was confirmed may not be: then nothing is removed.
    /// </summary>
    private async Task<(Dictionary<Guid, (UnixFileSnapshot Library, SeedingTrim Trim)> Trims, string? Refusal)> CopiesToEmptyAsync(
        Jellyfin.Database.Implementations.Entities.User user, IReadOnlyList<VersionToDelete> requested, DownloadRemoval downloads, UnixFileInspector inspector,
        CancellationToken cancellationToken)
    {
        var ids = requested.Select(file => file.BindingId).ToArray();
        var paths = await database.EpisodeBindings.AsNoTracking().Where(binding => ids.Contains(binding.Id))
            .ToDictionaryAsync(binding => binding.Id, binding => binding.MediaPath, cancellationToken).ConfigureAwait(false);
        var library = new Dictionary<Guid, UnixFileSnapshot>();
        foreach (var id in ids)
            if (paths.GetValueOrDefault(id) is { } path && inspector.TryInspect(path, out var found)) library[id] = found;
        var able = await downloads.TrimsAsync(user, library.Values, TimeSpan.Zero, true, false, cancellationToken).ConfigureAwait(false);
        var result = new Dictionary<Guid, (UnixFileSnapshot, SeedingTrim)>();
        foreach (var file in requested)
        {
            if (!library.TryGetValue(file.BindingId, out var held) || able.FirstOrDefault(trim => trim.File.PhysicalIdentity == held.PhysicalIdentity) is not { } trim)
                return ([], "seeding_copy_stays");
            if (RemovalConfirmation.Parse(file.Confirmed)?.Torrent != RemovalConfirmation.TrimOf(trim.File)) return ([], RetentionExecutionReasons.ConfirmationChanged);
            result[file.BindingId] = (held, trim);
        }

        // Asked before anything goes, or the episode would be lost and nothing freed.
        return result.Values.Select(value => (Folder: Path.GetDirectoryName(value.Item2.File.Path)!, value.Item2.Root)).Distinct().All(value => inspector.CanEmpty(value.Folder, value.Root)) ? (result, null) : ([], "seeding_copy_stays");
    }

    private async Task<VersionRemoveResult> RemovedAsync(Guid id, RetentionExecutionResult result, CancellationToken cancellationToken)
    {
        var entry = await database.Entries.AsNoTracking().SingleAsync(candidate => candidate.Id == id, cancellationToken).ConfigureAwait(false);
        return new VersionRemoveResult(result.BindingId, result.LogicalBytesUnlinked, result.PhysicalBytesReleased,
            FileStates.ToWire(entry.State), entry.Monitored, result.Deleted);
    }

    /// <summary>Whether this version of the title is one the user may see: one that is not answers as one that does not exist.</summary>
    private async Task<bool> CanSeeVersionAsync(Jellyfin.Database.Implementations.Entities.User user, Entry entry, Guid bindingId,
        Dictionary<Guid, HashSet<Guid>> seriesEpisodes, CancellationToken cancellationToken)
    {
        var id = entry.Id;
        // A series' version belongs to one episode, which this user must be able to read as well (review P2-5).
        if (entry.MediaType == "series")
        {
            var episode = await database.EpisodeBindings.AsNoTracking().Where(binding => binding.Id == bindingId)
                .Join(database.Episodes.AsNoTracking().Where(candidate => candidate.EntryId == id), binding => binding.EpisodeId,
                    candidate => candidate.Id, (_, candidate) => candidate)
                .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (episode is null || !access.CanReadEpisode(user, episode, seriesEpisodes)) return false;
        }

        // The version itself must be one this user may see: reading its main item does not show a further version hidden by
        // its own tags or parental rating (review P2-12).
        var versionItemId = entry.MediaType == "series"
            ? await database.EpisodeBindings.AsNoTracking().Where(binding => binding.Id == bindingId)
                .Select(binding => (Guid?)binding.JellyfinItemId).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false)
            : await database.EntryBindings.AsNoTracking().Where(binding => binding.Id == bindingId && binding.EntryId == id)
                .Select(binding => (Guid?)binding.JellyfinItemId).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return versionItemId is not { } versionItem || access.CanSeeFile(user, versionItem);
    }

    /// <summary>The disk after a removal; the removal is done, so a read that fails is only left out of the answer.</summary>
    private static async Task<DiskSpaceDto?> ReadDiskAsync(DiskSpaceReader disk)
    {
        try
        {
            return (await disk.ReadAsync(CancellationToken.None).ConfigureAwait(false))?.Space;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>Stops keeping one file; it follows its title's retention again (PHASE10 Q3, Q4).</summary>
    [HttpDelete("{id:guid}/Versions/{bindingId:guid}/Keep"), Authorize(Policy = Policies.RequiresElevation)]
    public Task<ActionResult<VersionKeepResult>> UnkeepVersion(Guid id, Guid bindingId, CancellationToken cancellationToken) =>
        ChangeVersionKeepAsync(id, bindingId, false, cancellationToken);

    private async Task<ActionResult<VersionKeepResult>> ChangeVersionKeepAsync(Guid id, Guid bindingId, bool keep,
        CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        var visible = await database.Entries.AsNoTracking().SingleOrDefaultAsync(
            entry => entry.Id == id, cancellationToken).ConfigureAwait(false);
        if (visible is null || !access.CanManage(user, visible)) return NotFound();
        if (!visible.TargetLibraryId.HasValue) return BadRequest();

        await using var executionLease = await retentionGate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        await using var libraryLease = await libraryLock.AcquireAsync(
            visible.TargetLibraryId.Value, cancellationToken).ConfigureAwait(false);
        database.ChangeTracker.Clear();
        var entry = await database.Entries.SingleOrDefaultAsync(candidate => candidate.Id == id, cancellationToken)
            .ConfigureAwait(false);
        if (entry is null || !access.CanRead(user, entry)) return NotFound();
        string? path;
        Episode? episode = null;
        if (entry.MediaType == "movie")
        {
            var binding = await database.EntryBindings.AsNoTracking().SingleOrDefaultAsync(
                candidate => candidate.Id == bindingId && candidate.EntryId == id, cancellationToken).ConfigureAwait(false);
            // A version hidden from this user by its own tags or rating is not theirs to keep (review P2-12).
            path = binding is not null && access.CanSeeVersion(user, binding.JellyfinItemId) ? binding.MediaPath : null;
        }
        else
        {
            var binding = await database.EpisodeBindings.AsNoTracking().SingleOrDefaultAsync(
                candidate => candidate.Id == bindingId, cancellationToken).ConfigureAwait(false);
            episode = binding is null ? null : await database.Episodes.AsNoTracking().SingleOrDefaultAsync(
                candidate => candidate.Id == binding.EpisodeId && candidate.EntryId == id, cancellationToken).ConfigureAwait(false);
            if (episode is not null && (!access.CanReadEpisode(user, episode) || !access.CanSeeVersion(user, binding!.JellyfinItemId)))
                episode = null;
            path = episode is null ? null : binding!.MediaPath;
        }

        if (string.IsNullOrEmpty(path)) return NotFound();
        var inspector = files ?? new UnixFileInspector();
        var identity = inspector.TryInspect(path, out var observed) ? observed.PhysicalIdentity : null;
        var existing = await database.VersionKeeps.Where(candidate => candidate.EntryId == id && (candidate.MediaPath == path ||
                identity != null && candidate.PhysicalIdentity == identity)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var name = Path.GetFileName(path);
        if (keep && existing.Count == 0)
        {
            database.VersionKeeps.Add(new VersionKeep { EntryId = id, EpisodeId = episode?.Id, MediaPath = path,
                PhysicalIdentity = identity, CreatedAt = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime });
            database.History.Add(new HistoryRecord { EntryId = id, EventType = "version_kept", Summary = $"Kept {name} indefinitely",
                BindingId = bindingId, Data = JsonSerializer.Serialize(new { episodeId = episode?.Id, bindingId }) });
            await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (!keep && existing.Count > 0)
        {
            database.VersionKeeps.RemoveRange(existing);
            database.History.Add(new HistoryRecord { EntryId = id, EventType = "version_unkept", Summary = $"Stopped keeping {name}",
                BindingId = bindingId, Data = JsonSerializer.Serialize(new { episodeId = episode?.Id, bindingId }) });
            // The file follows its title's retention again with a window of its own from now, never an old deadline that
            // already passed while it was kept (RET2-R2), exactly as un-keeping an episode restarts its grace (Q4).
            using (await RetentionEvaluator.HoldTargetAsync(episode?.Id ?? id, cancellationToken).ConfigureAwait(false))
            {
                await RestartGraceAsync(episode?.Id ?? id, cancellationToken).ConfigureAwait(false);
                await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        if (episode is not null) await retentionEvaluator.EvaluateEpisodeAsync(episode.Id, cancellationToken).ConfigureAwait(false);
        else await retentionEvaluator.EvaluateMovieAsync(id, cancellationToken).ConfigureAwait(false);
        return new VersionKeepResult(bindingId, keep);
    }

    /// <summary>
    /// Restarts a target's grace now (PHASE10 Q4, RET2-R2): a running schedule goes back to waiting and the next evaluation
    /// counts the window from this moment, so a change never makes the target due at once. The caller saves.
    /// </summary>
    /// <remarks>
    /// An episode with no file of its own can still be held in another episode's multi-episode file (S01E01-E02), whose
    /// schedule reads every episode it covers. Its restart is persisted on a row of its own (with
    /// <paramref name="seriesEntryId"/>), which no evaluation of a bound target overwrites and which no series aggregate
    /// reads, so un-keeping it gives the file a fresh window too (whole-review P1 2, PHASE10 Q4).
    /// </remarks>
    private async Task RestartGraceAsync(Guid targetId, CancellationToken cancellationToken, Guid? seriesEntryId = null)
    {
        var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        var evaluation = await database.RetentionEvaluations.SingleOrDefaultAsync(
            item => item.TargetId == targetId, cancellationToken).ConfigureAwait(false);
        if (evaluation is null)
        {
            if (seriesEntryId is not { } entryId) return;
            database.RetentionEvaluations.Add(new RetentionEvaluation
            {
                EntryId = entryId, EpisodeId = targetId, TargetId = targetId, State = RetentionEvaluationStates.Waiting,
                Reason = RetentionEvaluationReasons.RepresentationReset, EvaluatedAt = now, BaselineAt = now,
                GraceNotBefore = now, RequiresFreshCompletion = true
            });
            return;
        }

        evaluation.GraceNotBefore = now;
        if (evaluation.State != RetentionEvaluationStates.Scheduled) return;
        evaluation.State = RetentionEvaluationStates.Waiting;
        evaluation.Reason = RetentionEvaluationReasons.WaitingForCompletion;
        evaluation.Deadline = null;
        evaluation.EligibleAt = null;
        evaluation.CompletionBasisAt = null;
    }

    /// <summary>
    /// Monitoring a target again starts its automatic searches afresh, as PHASE6 documents: an old empty-search backoff of up
    /// to a week does not carry over (whole-review chunk 2c, P2 7). A series resets every one of its episodes. The caller saves.
    /// </summary>
    private async Task ResetBackoffAsync(Guid entryId, Guid? episodeId, CancellationToken cancellationToken)
    {
        var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        foreach (var row in await database.AutomationTargets.Where(row => episodeId == null ? row.EntryId == entryId : row.TargetId == episodeId)
                     .ToListAsync(cancellationToken))
        {
            row.ConsecutiveEmpty = 0;
            row.NextSearchAt = now;
        }
    }

    /// <summary>Updates an individual episode's future monitoring, restricted to administrators.</summary>
    [HttpPatch("{id:guid}/Episodes/{episodeId:guid}"), Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<EpisodeDto>> PatchEpisode(Guid id, Guid episodeId, PatchEntryRequest request, CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        var entry = await database.Entries.SingleOrDefaultAsync(e => e.Id == id, cancellationToken);
        if (entry is null || !access.CanRead(user, entry)) return NotFound();
        var episode = await database.Episodes.SingleOrDefaultAsync(e => e.EntryId == id && e.Id == episodeId, cancellationToken);
        if (episode is null || !access.CanReadEpisode(user, episode)) return NotFound();
        // Episodes inherit their series profile; monitoring and a search request are the episode settings.
        if (!request.Monitored.HasValue && request.SearchNow != true || request.QualityProfileIdSpecified) return BadRequest();
        if (request.Monitored is true && !episode.Monitored) await ResetBackoffAsync(id, episode.Id, cancellationToken);
        if (request.Monitored.HasValue) episode.Monitored = request.Monitored.Value;
        if (request.SearchNow == true) await RequestSearchAsync(id, episode.Id, episode.Id, cancellationToken);
        await SaveMonitoringAsync(request.Monitored, entry.TargetLibraryId, cancellationToken);
        return new EpisodeDto(episode);
    }

    /// <summary>
    /// Removes only a catalog entry and its dependent records. File deletion is unavailable. Removal is
    /// refused while a retention operation is open or native media is still bound, because reconciliation
    /// would recreate the entry without its Keep or retention settings (P3.T10).
    /// </summary>
    [HttpDelete("{id:guid}"), Authorize(Policy = Policies.RequiresElevation)]
    public async Task<IActionResult> Remove(Guid id, [FromQuery] bool deleteFiles = false, CancellationToken cancellationToken = default)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        if (deleteFiles) return BadRequest("File deletion is not available in Phase 1.");
        var visible = await database.Entries.AsNoTracking().SingleOrDefaultAsync(e => e.Id == id, cancellationToken);
        if (visible is null || !access.CanManage(user, visible) || visible.TargetLibraryId is not { } libraryId) return NotFound();

        // Serialized with retention and reconciliation, so a Remove can never race an unlink.
        await using var executionLease = await retentionGate.AcquireAsync(cancellationToken);
        await using var libraryLease = await libraryLock.AcquireAsync(libraryId, cancellationToken);
        database.ChangeTracker.Clear();
        var entry = await database.Entries.SingleOrDefaultAsync(e => e.Id == id, cancellationToken);
        if (entry is null) return NotFound();
        if (await database.RetentionOperations.AnyAsync(operation => operation.EntryId == id &&
                (operation.State == RetentionOperationStates.Prepared || operation.State == RetentionOperationStates.Unlinked),
                cancellationToken))
            return Conflict(new ProblemDetails
            {
                Status = 409, Title = "Automatic removal of this title's media is still in progress. Try again later."
            });
        // A grab still owning a client torrent keeps its title: removal would orphan the client association (P4.A6).
        if (await database.GrabOperations.AnyAsync(operation => operation.EntryId == id && operation.ActiveTarget != null,
                cancellationToken))
            return Conflict(new ProblemDetails
            {
                Status = 409, Type = "grab_active",
                Title = "A grab for this title is still active. Resolve it in the download client, then recheck it."
            });
        // An open import or seeding copy keeps its title: removal would orphan the library link or the torrent (P5.I7).
        if (await database.ImportOperations.AnyAsync(operation => operation.EntryId == id &&
                JellyfinMod.Data.ImportStates.Open.Contains(operation.State), cancellationToken) ||
            await database.SeedReleaseOperations.AnyAsync(operation => operation.EntryId == id &&
                JellyfinMod.Data.SeedReleaseStates.Open.Contains(operation.State), cancellationToken))
            return Conflict(new ProblemDetails
            {
                Status = 409, Type = "import_active",
                Title = "This title is still downloading, importing or seeding. Remove it from the queue first."
            });
        var episodeIds = await database.Episodes.Where(episode => episode.EntryId == id).Select(episode => episode.Id)
            .ToArrayAsync(cancellationToken);
        var entryBindings = await database.EntryBindings.Where(binding => binding.EntryId == id).ToListAsync(cancellationToken);
        // A series with no file whose only Jellyfin item is the series its placeholders make (P1.FU26) has no media: its binding
        // goes with it, and so do its placeholders.
        var placeholderOnly = entry.State != FileState.OnDisk && entry.MediaType == "series" && entryBindings.Count > 0 &&
            !await database.EpisodeBindings.AnyAsync(binding => episodeIds.Contains(binding.EpisodeId), cancellationToken) &&
            entryBindings.All(binding => IsPlaceholderSeries(binding.JellyfinItemId));
        if (!placeholderOnly && (entryBindings.Count > 0 ||
            await database.EpisodeBindings.AnyAsync(binding => episodeIds.Contains(binding.EpisodeId), cancellationToken)))
            return Conflict(new ProblemDetails
            {
                Status = 409,
                Title = "This title still has media in the library. It would be added back without its settings, " +
                    "so it cannot be removed while the media exists."
            });

        // Its placeholder items go first, under the library lock held here, so no sync makes them again meanwhile.
        if (placeholderService is not null) await placeholderService.RemoveForEntryAsync(entry, cancellationToken);
        if (placeholderOnly) database.EntryBindings.RemoveRange(entryBindings);
        database.Entries.Remove(entry);
        database.History.RemoveRange(database.History.Where(h => h.EntryId == id));
        await database.SaveChangesAsync(cancellationToken);
        return NoContent();
    }

    /// <summary>
    /// Whether a series item holds nothing but the plugin's placeholders: at least one, and no episode that is a file. An item
    /// Jellyfin no longer holds counts as one, as there is no media behind it.
    /// </summary>
    private bool IsPlaceholderSeries(Guid itemId)
    {
        try
        {
            if (library?.GetItemById(itemId) is not { } item) return true;
            if (item is not MediaBrowser.Controller.Entities.TV.Series series) return false;
            var episodes = library.GetItemList(new MediaBrowser.Controller.Entities.InternalItemsQuery
            {
                AncestorIds = [series.Id],
                IncludeItemTypes = [Jellyfin.Data.Enums.BaseItemKind.Episode],
                IsVirtualItem = false
            });
            // At least one placeholder and no file: a series folder the user made empty (no episode at all) is theirs, not ours.
            return episodes.Count > 0 && episodes.All(episode => episode is MediaBrowser.Controller.Entities.Video { IsPlaceHolder: true } video &&
                JellyfinMod.Services.Placeholders.PlaceholderItems.IsOwn(video.Path));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return false;
        }
    }

    private async Task<ActionResult<CreateEntryResult>> CompleteConcurrentAdd(Entry existing,
        IReadOnlyList<Episode> snapshot, Jellyfin.Database.Implementations.Entities.User user,
        CancellationToken cancellationToken)
    {
        if (!access.CanRead(user, existing)) return NotFound();
        var tracked = await database.Episodes.Where(episode => episode.EntryId == existing.Id).ToListAsync(cancellationToken);
        var episodes = tracked.Where(episode => !episode.IsPositionIdentity).ToDictionary(episode => episode.TmdbId);
        // An episode tracked by its position (P10.E1) came from a library file whose numbering may not be TMDB's. An Add
        // is no evidence that the TMDB episode listed at that position is that file, and adding an existing title is no
        // wish to search for it (RET-R2): the position row is left exactly as it is, and no second row is created there.
        var heldPositions = tracked.Where(episode => episode.IsPositionIdentity)
            .Select(episode => (episode.SeasonNumber, episode.EpisodeNumber)).ToHashSet();
        // A row at a number a library file covers without carrying the row's TMDB id is not monitored by an Add (RET2-R3):
        // the file's numbering may not be TMDB's, so the row may be searched for, and later upgraded, as the wrong episode.
        var seriesCopies = await database.EntryBindings.AsNoTracking().Where(binding => binding.EntryId == existing.Id)
            .Select(binding => binding.JellyfinItemId).ToListAsync(cancellationToken);
        var covered = existing.TargetLibraryId is { } libraryId
            ? access.CoveredPositions(user, access.GetNativeItems(user, "series", libraryId)
                .Where(item => seriesCopies.Contains(item.Id) || item.Id == existing.JellyfinItemId))
            : new Dictionary<(int Season, int Episode), HashSet<int>>();
        // What the title's own bound files cover counts too, whatever this user can see (RET3-R5).
        foreach (var (position, ids) in await access.CoveredByBindingsAsync(database, existing.Id, cancellationToken))
        {
            if (!covered.TryGetValue(position, out var known)) covered[position] = known = [];
            known.UnionWith(ids);
        }
        // Only the request which observed no entry initially completes its requested episode set.
        // A later duplicate request still returns early without changing administrator settings.
        foreach (var remote in snapshot)
        {
            if (episodes.TryGetValue(remote.TmdbId, out var local))
            {
                if (!LibraryAccess.CoveredUnverified(covered, local.SeasonNumber, local.EpisodeNumber, local.TmdbId)) local.Monitored = true;
            }
            else if (!heldPositions.Contains((remote.SeasonNumber, remote.EpisodeNumber)))
            {
                if (LibraryAccess.CoveredUnverified(covered, remote.SeasonNumber, remote.EpisodeNumber, remote.TmdbId)) remote.Monitored = false;
                remote.EntryId = existing.Id;
                database.Episodes.Add(remote);
            }
        }

        if (!existing.Monitored)
        {
            existing.Monitored = true;
            database.History.Add(new HistoryRecord
            {
                EntryId = existing.Id,
                EventType = "monitoring_enabled",
                Summary = "Enabled monitoring when added by user"
            });
        }

        await database.SaveChangesAsync(cancellationToken);
        return new CreateEntryResult(new EntryDto(existing), false);
    }

    private Task<Entry?> FindExisting(CreateEntryRequest request, CancellationToken cancellationToken) => database.Entries.SingleOrDefaultAsync(entry =>
        entry.MediaType == request.MediaType && entry.TmdbId == request.TmdbId && entry.TargetLibraryId == request.TargetLibraryId, cancellationToken);

    private TimeSpan LibraryWait => (writeBudget ?? LibraryWriteBudget.Default).Wait;

    /// <summary>
    /// A documented 503 with Retry-After when the library stays locked by reconciliation, so a slow check is
    /// never reported as a TMDB timeout (P2.R8).
    /// </summary>
    private ObjectResult LibraryBusy()
    {
        Response.Headers.RetryAfter = "30";
        return Problem(statusCode: 503, title: "The library is busy being checked. Try again in a moment.",
            type: "library_busy");
    }

    private async Task<bool> IsAdministratorAsync() => authorization is not null &&
        (await authorization.AuthorizeAsync(User, Policies.RequiresElevation)).Succeeded;

    /// <summary>
    /// The running retention windows of a title's movie or episodes (PHASE10 Q8): a scheduled evaluation whose target is not
    /// kept, with the cause the window-start event recorded and the files that will go, which leaves out kept files. Every
    /// viewer gets the date (PHASE10 Q11 overrides the T15 date hiding for this warning only).
    /// </summary>
    private async Task<Dictionary<Guid, RetentionWarningDto>> RetentionWarningsAsync(Entry entry, IReadOnlyList<Episode> episodes,
        TitleBindings bindings, RetentionPolicySnapshot? policy, IReadOnlyDictionary<Guid, RetentionEvaluation> evaluations, IReadOnlyList<HistoryRecord> history,
        bool isAdmin, CancellationToken cancellationToken)
    {
        var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        var result = new Dictionary<Guid, RetentionWarningDto>();
        if (policy?.Enabled != true) return result;
        var running = evaluations.Values.Where(evaluation => evaluation.State == RetentionEvaluationStates.Scheduled &&
            evaluation.Deadline.HasValue).ToArray();
        if (running.Length == 0) return result;
        var kept = (await database.VersionKeeps.AsNoTracking().Where(keep => keep.EntryId == entry.Id)
            .Select(keep => keep.MediaPath).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        foreach (var evaluation in running)
        {
            var episode = episodes.FirstOrDefault(candidate => candidate.Id == evaluation.TargetId);
            if (evaluation.TargetId != entry.Id && episode is null) continue;
            if (RetentionOverrides.IsKept(entry, episode)) continue;
            var paths = entry.MediaType == "movie"
                ? bindings.Movie.Where(binding => binding.EntryId == evaluation.TargetId).Select(binding => binding.MediaPath)
                : bindings.Episodes[evaluation.TargetId].Select(binding => binding.MediaPath);
            var files = RetentionFileNames.Distinct(paths.OfType<string>().Where(path => !kept.Contains(path)));
            if (files.Length == 0) continue;
            var started = history.Where(record => record.EventType == "retention_started" &&
                    HistoryDto.EpisodeOf(record.Data) == episode?.Id)
                .OrderByDescending(record => record.CreatedAt).FirstOrDefault();
            result[evaluation.TargetId] = new RetentionWarningDto(DateTime.SpecifyKind(evaluation.Deadline!.Value, DateTimeKind.Utc),
                CauseOf(started?.Data) ?? "watched", isAdmin ? files : [], evaluation.Deadline!.Value <= now);
        }

        return result;
    }

    private static string? CauseOf(string? data)
    {
        if (string.IsNullOrWhiteSpace(data)) return null;
        try
        {
            using var document = JsonDocument.Parse(data);
            return document.RootElement.TryGetProperty("cause", out var cause) && cause.ValueKind == JsonValueKind.String
                ? cause.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The title's history as this requester may read it (whole-review chunk 3a, P2 2): an event about an episode the
    /// requester cannot read is left out, and so is an event about a version Jellyfin hides from them (its own tags or
    /// parental rating). When a restricted requester's event names an episode or version that no longer exists, so its
    /// visibility cannot be established, the event stays with a summary that names nothing.
    /// </summary>
    private async Task<HistoryDto[]> ReadableHistoryAsync(Jellyfin.Database.Implementations.Entities.User user, IReadOnlyList<HistoryRecord> history,
        IReadOnlyList<Episode> episodes, IReadOnlyList<Episode> readableEpisodes, bool series, CancellationToken cancellationToken)
    {
        var known = episodes.Select(episode => episode.Id).ToHashSet();
        var readable = readableEpisodes.Select(episode => episode.Id).ToHashSet();
        var restricted = LibraryAccess.HasContentRestrictions(user);
        var bindingIds = history.Select(record => record.BindingId ?? HistoryDto.GuidOf(record.Data, "bindingId")).OfType<Guid>()
            .Distinct().ToArray();
        var bindingItems = new Dictionary<Guid, Guid>();
        if (restricted && bindingIds.Length > 0)
        {
            foreach (var row in await database.EntryBindings.AsNoTracking().Where(binding => bindingIds.Contains(binding.Id))
                         .Select(binding => new { binding.Id, binding.JellyfinItemId }).ToListAsync(cancellationToken).ConfigureAwait(false))
                bindingItems[row.Id] = row.JellyfinItemId;
            foreach (var row in await database.EpisodeBindings.AsNoTracking().Where(binding => bindingIds.Contains(binding.Id))
                         .Select(binding => new { binding.Id, binding.JellyfinItemId }).ToListAsync(cancellationToken).ConfigureAwait(false))
                bindingItems[row.Id] = row.JellyfinItemId;
        }

        // An event that names only its grab or import operation (a queue blocklisting, Codex round 2 P2) is about that
        // operation's episode. Where some episodes are hidden from the requester and the operation is gone, the event cannot
        // be placed, so it names nothing.
        var partial = restricted || readable.Count < known.Count;
        var operationEpisodes = new Dictionary<Guid, Guid?>();
        var operationIds = partial
            ? history.Where(record => HistoryDto.EpisodeOf(record.Data) is null)
                .Select(record => HistoryDto.GuidOf(record.Data, "operationId")).OfType<Guid>().Distinct().ToArray()
            : [];
        if (operationIds.Length > 0)
        {
            foreach (var row in await database.ImportOperations.AsNoTracking().Where(operation => operationIds.Contains(operation.Id))
                         .Select(operation => new { operation.Id, operation.EpisodeId }).ToListAsync(cancellationToken).ConfigureAwait(false))
                operationEpisodes[row.Id] = row.EpisodeId;
            foreach (var row in await database.GrabOperations.AsNoTracking().Where(operation => operationIds.Contains(operation.Id))
                         .Select(operation => new { operation.Id, operation.EpisodeId }).ToListAsync(cancellationToken).ConfigureAwait(false))
                operationEpisodes[row.Id] = row.EpisodeId;
            foreach (var row in await database.RetentionOperations.AsNoTracking().Where(operation => operationIds.Contains(operation.Id))
                         .Select(operation => new { operation.Id, operation.EpisodeId }).ToListAsync(cancellationToken).ConfigureAwait(false))
                operationEpisodes[row.Id] = row.EpisodeId;
        }

        var result = new List<HistoryDto>();
        foreach (var record in history)
        {
            var episodeId = HistoryDto.EpisodeOf(record.Data);
            var summary = record.Summary;
            if (episodeId is null && partial && HistoryDto.GuidOf(record.Data, "operationId") is { } operationId)
            {
                // A series' grabs and imports are per episode: one that names no episode was detached from a row since
                // deleted, so which episode it was about is unknown (Codex delta review 2).
                if (!operationEpisodes.TryGetValue(operationId, out var operationEpisode) || operationEpisode is null && series)
                    summary = Unattributed(record.EventType);
                else if (operationEpisode is { } owned && known.Contains(owned) && !readable.Contains(owned)) continue;
            }

            if (episodeId is { } episode)
            {
                if (known.Contains(episode) && !readable.Contains(episode)) continue;
                if (!known.Contains(episode) && restricted) summary = Unattributed(record.EventType);
            }

            if (restricted)
            {
                var bindingId = record.BindingId ?? HistoryDto.GuidOf(record.Data, "bindingId");
                var itemId = HistoryDto.GuidOf(record.Data, "jellyfinItemId") ??
                    (bindingId is { } binding && bindingItems.TryGetValue(binding, out var bound) ? bound : null);
                if (itemId is { } item)
                {
                    MediaBrowser.Controller.Entities.BaseItem? native;
                    try
                    {
                        native = library?.GetItemById(item);
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        native = null;
                    }

                    if (native is null) summary = Unattributed(record.EventType);
                    else if (!LibraryAccess.CanSeeVersion(user, native)) continue;
                }
                else if (bindingId is not null) summary = Unattributed(record.EventType);
            }

            result.Add(new HistoryDto(record.Id, record.EntryId, record.EventType, summary,
                DateTime.SpecifyKind(record.CreatedAt, DateTimeKind.Utc)) { EpisodeId = episodeId, BindingId = record.BindingId });
        }

        return result.ToArray();
    }

    private static string Unattributed(string eventType) => eventType switch
    {
        "version_kept" => "Kept a version indefinitely",
        "version_unkept" => "Stopped keeping a version",
        "version_removed" => "Removed a version",
        "version_replaced" => "Replaced a version",
        "imported" => "Imported a download",
        "blocklisted" => "Blocklisted a release",
        _ => "Updated this title"
    };

    /// <summary>
    /// The Jellyfin item that plays each readable episode's file, and the movie's, by target id (P4.FU12): the navigable item of
    /// the binding whose file Jellyfin can play now (<see cref="NativeReadiness"/>). A stale binding, a placeholder, an item not
    /// refreshed yet or a further version without a real owner is not listed.
    /// </summary>
    private Dictionary<Guid, Guid> PlayableItems(Entry entry, IReadOnlyList<Episode> readableEpisodes, TitleBindings bindings,
        JellyfinMod.Services.Automation.VersionReader versions)
    {
        var result = new Dictionary<Guid, Guid>();
        if (library is null) return result;
        var now = DateTime.UtcNow;
        bool IsReady(Guid itemId, Guid? ownerId) =>
            NativeReadiness.IsReady(library, mediaSources is null ? null : versions.Streams, itemId, ownerId, now, out _);
        if (entry.MediaType == "movie")
        {
            if (entry.State != FileState.OnDisk) return result;
            foreach (var binding in bindings.Movie.OrderBy(value => value.OwnerItemId == null ? 0 : 1).ThenBy(value => value.JellyfinItemId))
                if (IsReady(binding.JellyfinItemId, binding.OwnerItemId))
                {
                    result[entry.Id] = binding.OwnerItemId ?? binding.JellyfinItemId;
                    break;
                }

            return result;
        }

        foreach (var episode in readableEpisodes.Where(episode => episode.State == FileState.OnDisk))
            foreach (var binding in bindings.Episodes[episode.Id].OrderBy(value => value.OwnerItemId == null ? 0 : 1).ThenBy(value => value.JellyfinItemId))
                if (IsReady(binding.JellyfinItemId, binding.OwnerItemId))
                {
                    result[episode.Id] = binding.OwnerItemId ?? binding.JellyfinItemId;
                    break;
                }

        return result;
    }

    /// <summary>The files the plugin has bound to one title: a movie's, or a series' by episode; read once per detail.</summary>
    private sealed record TitleBindings(IReadOnlyList<EntryBinding> Movie, ILookup<Guid, EpisodeBinding> Episodes);

    private async Task<TitleBindings> BindingsAsync(Entry entry, CancellationToken cancellationToken) => entry.MediaType == "movie"
        ? new TitleBindings(await database.EntryBindings.AsNoTracking().Where(binding => binding.EntryId == entry.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false), Array.Empty<EpisodeBinding>().ToLookup(binding => binding.EpisodeId))
        : new TitleBindings([], (await database.Episodes.AsNoTracking().Where(episode => episode.EntryId == entry.Id)
            .Join(database.EpisodeBindings.AsNoTracking(), episode => episode.Id, binding => binding.EpisodeId, (_, binding) => binding)
            .ToListAsync(cancellationToken).ConfigureAwait(false)).ToLookup(binding => binding.EpisodeId));

    /// <summary>The series' episodes the user may see, read as rows: an item built for each took most of a long show's answer.</summary>
    private IReadOnlyList<ListedEpisode> ListedEpisodes(Jellyfin.Database.Implementations.Entities.User user, MediaBrowser.Controller.Entities.BaseItem series) =>
        lean is { Available: true }
            ? lean.EpisodesOf(user, series, access.GetEpisodeIds(user, series))
            : access.GetEpisodes(user, series).OfType<MediaBrowser.Controller.Entities.TV.Episode>()
                .Select(item => new ListedEpisode(item.Id, item.Path, item.ParentIndexNumber, item.IndexNumber)).ToList();

    private async Task<EntryDetail> BuildDetail(Entry entry, CancellationToken cancellationToken, bool forTitle = false)
    {
        var user = access.GetUser(User)!;
        var history = await database.History.AsNoTracking().Where(h => h.EntryId == entry.Id).OrderByDescending(h => h.CreatedAt).ThenBy(h => h.Id).ToListAsync(cancellationToken);
        var episodes = await database.Episodes.AsNoTracking().Where(e => e.EntryId == entry.Id).OrderBy(e => e.SeasonNumber).ThenBy(e => e.EpisodeNumber).ToListAsync(cancellationToken);
        var targetIds = episodes.Select(episode => episode.Id).Append(entry.Id).ToArray();
        var evaluations = await database.RetentionEvaluations.AsNoTracking()
            .Where(evaluation => targetIds.Contains(evaluation.TargetId))
            .ToDictionaryAsync(evaluation => evaluation.TargetId, cancellationToken).ConfigureAwait(false);
        var policy = await database.RetentionPolicySnapshots.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == RetentionPolicyService.PolicyId, cancellationToken).ConfigureAwait(false);
        var visibleEpisodeIds = new HashSet<Guid>();
        IReadOnlyList<ListedEpisode> visibleItems = [];
        // A title with no file shows through its placeholder item (P1.FU26): a series' placeholders are its episodes' items.
        var titleItem = placeholderService is null ? null : await placeholderService.TitleItemIdAsync(entry, cancellationToken).ConfigureAwait(false);
        if (entry.MediaType == "series" && (entry.JellyfinItemId ?? titleItem) is { } nativeId &&
            access.NativeItem(user, "series", entry.TargetLibraryId, nativeId) is { } series)
        {
            visibleItems = ListedEpisodes(user, series);
            visibleEpisodeIds.UnionWith(visibleItems.Select(item => item.Id));
        }
        // Further versions of readable episodes are readable too: an episode covered by S01E01-E02 grouped under S01E01
        // points at that version, which Jellyfin's queries leave out (V1, review P2-6).
        if (visibleEpisodeIds.Count > 0)
        {
            // Only a version this user may see itself: its own tags or parental rating can hide it (review P2-12).
            var mains = visibleEpisodeIds.ToArray();
            visibleEpisodeIds.UnionWith((await database.EpisodeBindings.AsNoTracking()
                    .Where(binding => binding.OwnerItemId != null && mains.Contains(binding.OwnerItemId.Value))
                    .Select(binding => binding.JellyfinItemId).ToListAsync(cancellationToken).ConfigureAwait(false))
                .Where(itemId => access.CanSeeVersion(user, itemId)));
        }
        var isAdmin = await IsAdministratorAsync();
        var readableEpisodes = episodes.Where(e => LibraryAccess.CanReadEpisode(e, visibleEpisodeIds)).ToArray();
        // The placeholder Jellyfin holds for a missing episode, by season and episode (P1.FU24): the item its card, row and page
        // stand for, so the web finds the episode (and its download) from it.
        var placeholders = new Dictionary<(int Season, int Episode), Guid>();
        foreach (var item in visibleItems)
            if (item is { Season: { } season, Number: { } number } && JellyfinMod.Services.Placeholders.PlaceholderItems.IsOwn(item.Path))
                placeholders.TryAdd((season, number), item.Id);
        // Only an episode that is its own item there, under its own number: one a combined file covers takes its words from here.
        var native = !forTitle ? [] : visibleItems.DistinctBy(item => item.Id).ToDictionary(item => item.Id, item => (item.Season, item.Number));
        bool WordsInJellyfin(Episode episode) =>
            (episode.State == FileState.OnDisk ? episode.JellyfinItemId
                : placeholders.TryGetValue((episode.SeasonNumber, episode.EpisodeNumber), out var held) ? held : null) is { } itemId &&
            native.TryGetValue(itemId, out var number) && number == (episode.SeasonNumber, episode.EpisodeNumber);
        // The newest grab per target supplies the acquisition summary; file availability stays separate (P4.A6).
        var grabs = await database.GrabOperations.AsNoTracking().Where(operation => operation.EntryId == entry.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        // A pack stands for each episode it claimed, never for the series (season and series packs, 2026-10-08).
        var packIds = grabs.Where(operation => JellyfinMod.Services.Acquisition.ReleaseScopes.IsPack(operation.Scope))
            .Select(operation => operation.Id).ToArray();
        var packClaims = packIds.Length == 0 ? [] : await database.GrabClaims.AsNoTracking().Where(claim => packIds.Contains(claim.GrabId))
            .Select(claim => new { claim.GrabId, claim.EpisodeId }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var byId = grabs.ToDictionary(operation => operation.Id);
        var latestGrab = grabs.Where(operation => !JellyfinMod.Services.Acquisition.ReleaseScopes.IsPack(operation.Scope))
            .Select(operation => (Target: operation.EpisodeId ?? Guid.Empty, Operation: operation))
            .Concat(packClaims.Select(claim => (Target: claim.EpisodeId, Operation: byId[claim.GrabId])))
            .GroupBy(item => item.Target)
            .ToDictionary(group => group.Key, group => group.Select(item => item.Operation).OrderByDescending(operation => operation.CreatedAt).First());
        AcquisitionSummaryDto? Summary(Guid? targetId) => latestGrab.TryGetValue(targetId ?? Guid.Empty, out var operation)
            ? AcquisitionSummaryDto.From(operation, isAdmin) : null;
        var projections = await JellyfinMod.Services.Import.QueueReadModel.ProjectAsync(database, snapshots, [entry.Id], cancellationToken)
            .ConfigureAwait(false);
        var versions = new JellyfinMod.Services.Automation.VersionReader(database, mediaSources, files ?? new UnixFileInspector(),
            library, userData);
        var bindings = await BindingsAsync(entry, cancellationToken).ConfigureAwait(false);
        versions.Prepare(bindings.Episodes.SelectMany(group => group).Select(binding => binding.OwnerItemId ?? binding.JellyfinItemId).Distinct().ToArray());
        var warnings = await RetentionWarningsAsync(entry, episodes, bindings, policy, evaluations, history, isAdmin, cancellationToken).ConfigureAwait(false);
        // The item that plays each file once Jellyfin can play it (P4.FU12), read from Jellyfin now, one pass over the bindings.
        var playable = PlayableItems(entry, readableEpisodes, bindings, versions);
        var episodeDtos = new List<EpisodeDto>();
        foreach (var e in readableEpisodes)
            episodeDtos.Add(new EpisodeDto(e, RetentionSummaries.ForViewer(RetentionSummaries.ForTarget(entry, policy,
                evaluations.GetValueOrDefault(e.Id), e), isAdmin), Summary(e.Id), projections.GetValueOrDefault(e.Id), WordsInJellyfin(e))
            {
                RetentionWarning = warnings.GetValueOrDefault(e.Id),
                PlayableItemId = playable.TryGetValue(e.Id, out var playableEpisode) ? playableEpisode : null,
                PlaceholderItemId = e.State == FileState.OnDisk ? null
                    : placeholders.TryGetValue((e.SeasonNumber, e.EpisodeNumber), out var placeholder) ? placeholder : null,
                Versions = e.State == FileState.OnDisk
                    ? await versions.ForEpisodeAsync(entry.Id, bindings.Episodes[e.Id], evaluations.GetValueOrDefault(e.Id), isAdmin, user, cancellationToken)
                    : []
            });
        // A series aggregate is built only from episodes this requester may read (P3.T15).
        var readableTargets = readableEpisodes.Select(e => e.Id).Append(entry.Id).ToHashSet();
        var entryRetention = RetentionSummaries.ForViewer(RetentionSummaries.ForEntry(entry, policy,
            evaluations.Values.Where(evaluation => readableTargets.Contains(evaluation.TargetId))), isAdmin);
        var readableHistory = await ReadableHistoryAsync(user, history, episodes, readableEpisodes, entry.MediaType == "series",
            cancellationToken).ConfigureAwait(false);
        var ratingsSettings = ratings is null ? null : await ratings.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        return new EntryDetail(new EntryDto(entry, projections.GetValueOrDefault(entry.Id))
            { PlaceholderItemId = titleItem, PlayableItemId = playable.TryGetValue(entry.Id, out var playableTitle) ? playableTitle : null }, readableHistory,
            episodeDtos, entryRetention,
            entry.MediaType == "movie" ? Summary(null) : null)
        {
            Versions = entry.MediaType == "movie" && entry.State == FileState.OnDisk
                ? await versions.ForMovieAsync(entry.Id, bindings.Movie, evaluations.GetValueOrDefault(entry.Id), isAdmin, user, cancellationToken)
                : [],
            Upgrade = isAdmin && entry.MediaType == "movie" ? await versions.UpgradeAsync(entry, cancellationToken) : null,
            RetentionWarning = entry.MediaType == "movie" ? warnings.GetValueOrDefault(entry.Id) : null,
            EpisodeListLoaded = entry.MediaType != "series" || episodes.Any(episode => !episode.IsPositionIdentity) ||
                history.Any(record => record.EventType == SeriesMetadataRefresher.EpisodeListEvent),
            // Display only (user decision 7): read from SQLite and the host's item, never fetched here (P9.R5).
            Ratings = ratingsSettings is null ? [] : await ratings!.ForEntryAsync(entry, ratingsSettings, cancellationToken).ConfigureAwait(false),
            RatingsFetching = ratingsSettings is not null && await ratings!.FetchingAsync(entry, ratingsSettings, cancellationToken).ConfigureAwait(false)
        };
    }
}

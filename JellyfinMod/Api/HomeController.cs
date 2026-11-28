using System.Globalization;
using System.Text.Json;
using Jellyfin.Data.Enums;
using JellyfinMod.Api.Contracts;
using JellyfinMod.Data;
using JellyfinMod.Services;
using JellyfinMod.Services.Placeholders;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using JellyfinEpisode = MediaBrowser.Controller.Entities.TV.Episode;

namespace JellyfinMod.Api;

/// <summary>
/// Home's New Releases (nr.t2, plan NEW-RELEASES.md §2–§3): the aired seasons and episodes not on disk of the shows the signed-in
/// user has played an episode of, after the furthest episode they played. Read-only; the user comes from authentication only.
/// </summary>
[ApiController, Authorize, Route("JellyfinMod/Home")]
public sealed class HomeController(ModDbContext database, DatabaseInitializer readiness, LibraryAccess access, ILibraryManager library,
    IDtoService dto, ILogger<HomeController>? logger = null) : ControllerBase
{
    private const string DateFormat = "yyyy-MM-dd";

    /// <summary>
    /// One card per show, newest release first (ties by series name), the first <paramref name="limit"/> (0 for every card) and the
    /// total. A season out in full that the user has not started and holds none of is a <c>season</c> card; otherwise the latest
    /// aired episode not on disk is an <c>episode</c> card. A card with no Jellyfin item (placeholders off for its library) is left
    /// out. <paramref name="upcoming"/> adds the same shows' episodes still to air, for the Calendar view.
    /// </summary>
    [HttpGet("NewReleases")]
    public async Task<ActionResult<NewReleasesResult>> NewReleases([FromQuery] int limit = 20, [FromQuery] bool upcoming = false,
        CancellationToken cancellationToken = default)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        if (limit < 0) return BadRequest();
        // How long each step takes (review P2, 2026-11-28): the debug log and a Server-Timing header, read on the production copy.
        var timing = new Timing();

        // 1. Every episode the user has played, in one query: the furthest (season, episode) of each series, specials left out, the
        // last number of a multi-episode file included (LibraryAccess.LastPlayedEpisode's rule). Placeholders count: marking one
        // played moves the user past it.
        var furthest = new Dictionary<Guid, (int Season, int Episode)>();
        // A lean read: no images, user data or extra fields are loaded for these items, only their numbers and series.
        foreach (var played in library.GetItemList(new InternalItemsQuery(user)
                 {
                     IncludeItemTypes = [BaseItemKind.Episode], IsPlayed = true, Recursive = true, GroupByPresentationUniqueKey = false,
                     DtoOptions = new DtoOptions(false) { EnableImages = false, EnableUserData = false }
                 }).OfType<JellyfinEpisode>())
        {
            if (played.ParentIndexNumber is not > 0 || played.IndexNumber is not { } number || played.SeriesId == Guid.Empty) continue;
            var position = (played.ParentIndexNumber.Value, Math.Max(number, played.IndexNumberEnd ?? 0));
            if (!furthest.TryGetValue(played.SeriesId, out var known) || position.CompareTo(known) > 0) furthest[played.SeriesId] = position;
        }

        timing.Mark("played");
        if (furthest.Count == 0) return new NewReleasesResult(0, []) { Upcoming = upcoming ? [] : null };

        // 2. Their series entries, found as the entries list finds one by item (P1.P11): the entry's selected copy, any bound copy
        // (EntryBindings; most library series have no selected copy of their own), or the plugin's own file-less series item (its
        // path names the TMDB id and the library); in a library this user can read.
        // One read for every series, not one by id each.
        // Read as the user: a series the user may not see (a rating, a tag) gives no card and no upcoming episode.
        var seriesItems = library.GetItemList(new InternalItemsQuery(user)
            {
                ItemIds = furthest.Keys.ToArray(), GroupByPresentationUniqueKey = false,
                DtoOptions = new DtoOptions(false) { EnableImages = false, EnableUserData = false }
            }).OfType<Series>().DistinctBy(series => series.Id).ToDictionary(series => series.Id);
        var seriesIds = seriesItems.Keys.ToArray();
        var bindings = await database.EntryBindings.AsNoTracking().Where(binding => seriesIds.Contains(binding.JellyfinItemId))
            .Select(binding => new { binding.JellyfinItemId, binding.EntryId }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var boundEntryIds = bindings.Select(binding => binding.EntryId).Distinct().ToArray();
        // Without their metadata JSON (cast, ratings, seasons): only a season-card candidate reads its seasons, below.
        var entries = await database.Entries.AsNoTracking()
            .Where(entry => entry.MediaType == "series" && (entry.JellyfinItemId != null && seriesIds.Contains(entry.JellyfinItemId.Value) ||
                boundEntryIds.Contains(entry.Id)))
            .Select(entry => new SeriesEntry(entry.Id, entry.TmdbId, entry.TargetLibraryId, entry.JellyfinItemId))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var bySeries = entries.Where(entry => entry.JellyfinItemId is { } id && seriesItems.ContainsKey(id))
            .GroupBy(entry => entry.JellyfinItemId!.Value).ToDictionary(group => group.Key, group => group.First());
        var byId = entries.ToDictionary(entry => entry.Id);
        foreach (var binding in bindings)
            if (!bySeries.ContainsKey(binding.JellyfinItemId) && byId.TryGetValue(binding.EntryId, out var bound)) bySeries[binding.JellyfinItemId] = bound;
        foreach (var series in seriesItems.Values.Where(series => !bySeries.ContainsKey(series.Id) && PlaceholderItems.IsOwn(series)))
        {
            if (PlaceholderItems.TmdbIdOfPath(series.Path) is not { } tmdbId || LibraryOfPath(series.Path) is not { } libraryId) continue;
            if (await database.Entries.AsNoTracking().Where(entry => entry.MediaType == "series" && entry.TmdbId == tmdbId &&
                        entry.TargetLibraryId == libraryId)
                    .Select(entry => new SeriesEntry(entry.Id, entry.TmdbId, entry.TargetLibraryId, entry.JellyfinItemId))
                    .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) is { } entry)
                bySeries[series.Id] = entry;
        }

        timing.Mark("entries");
        // Access once per library (review P2, 2026-11-28).
        var usable = new Dictionary<Guid, bool>();
        bool Readable(Guid? libraryId)
        {
            if (libraryId is not { } id) return false;
            if (!usable.TryGetValue(id, out var allowed)) usable[id] = allowed = access.CanUseLibrary(user, "series", id);
            return allowed;
        }

        foreach (var seriesId in bySeries.Keys.ToArray())
            if (!Readable(bySeries[seriesId].TargetLibraryId)) bySeries.Remove(seriesId);
        // The furthest play is the show's, across every readable copy, a library with placeholders off included (a show in two
        // libraries, played in both): an episode watched in one copy is never new in the other (review P2, 2026-11-28).
        var showFurthest = bySeries.GroupBy(pair => ShowKey(pair.Value))
            .ToDictionary(group => group.Key, group => group.Max(pair => furthest[pair.Key]));
        // Every series item of those shows the user may see, played or not, so the browser matches any copy against Continue
        // Watching (review P2: a copy with only a resume point is a copy too).
        var showSeries = await CopiesAsync(user, bySeries, cancellationToken).ConfigureAwait(false);
        // Only then the placeholder setting: a library with placeholders off supplies no card and no upcoming episode, since its
        // cards would be stale items an administrator has not removed yet (NEW-RELEASES.md §3, API.md).
        var disabled = PlaceholderSettings.DisabledLibraries();
        foreach (var seriesId in bySeries.Keys.ToArray())
            if (bySeries[seriesId].TargetLibraryId is { } libraryId && disabled.Contains(libraryId)) bySeries.Remove(seriesId);
        timing.Mark("access");
        var entryIds = bySeries.Values.Select(entry => entry.Id).Distinct().ToArray();
        var episodes = (await database.Episodes.AsNoTracking().Where(episode => entryIds.Contains(episode.EntryId) && episode.SeasonNumber > 0)
                .Select(episode => new Row(episode.Id, episode.EntryId, episode.TmdbId, episode.SeasonNumber, episode.EpisodeNumber, episode.Title,
                    episode.AirDate, episode.State, episode.JellyfinItemId))
                .ToListAsync(cancellationToken).ConfigureAwait(false))
            .GroupBy(row => row.EntryId).ToDictionary(group => group.Key, group => group.ToList());
        timing.Mark("episodes");

        // 3. The rules of §2, one plan per show: first which season and episode, then (in one read) the season-card candidates' TMDB
        // counts and dates, then (in one user-scoped read) whether the user may see each card's item.
        var today = DateTime.UtcNow.Date;
        var plans = new List<Plan>();
        var future = new List<(Guid SeriesId, Series Series, SeriesEntry Entry, Row Row)>();
        foreach (var (seriesId, entry) in bySeries)
        {
            if (!episodes.TryGetValue(entry.Id, out var rows)) continue;
            var series = seriesItems[seriesId];
            var last = showFurthest[ShowKey(entry)];
            if (upcoming) future.AddRange(rows.Where(row => row.AirDate is { } date && date.Date > today).Select(row => (seriesId, series, entry, row)));
            var candidates = rows.Where(row => Aired(row, today) && row.State != FileState.OnDisk && (row.Season, row.Episode).CompareTo(last) > 0)
                .ToList();
            if (candidates.Count == 0) continue;
            var season = candidates.Max(row => row.Season);
            var inSeason = rows.Where(row => row.Season == season).ToList();
            var episode = candidates.Where(row => row.Season == season).OrderByDescending(row => row.AirDate).ThenByDescending(row => row.Episode).First();
            // A season card needs the season untouched and every listed episode aired; only then are its TMDB count and date read.
            var seasonCandidate = last.Season < season && inSeason.All(row => row.State != FileState.OnDisk && Aired(row, today));
            plans.Add(new Plan(seriesId, entry, series, season, inSeason, episode, seasonCandidate));
        }

        // A coming episode already in the library follows its own item's rules (review P1, 2026-11-28): one the user may not see
        // gives no title and no date.
        var hidden = await HiddenEpisodesAsync(user, future.Select(item => item.Row).ToList(), cancellationToken).ConfigureAwait(false);
        var soon = future.Where(item => !hidden.Contains(item.Row.Id)).Select(item => new UpcomingEpisode(item.SeriesId, item.Series.Name,
            item.Row.Season, item.Row.Episode, NullIfEmpty(item.Row.Title), Day(item.Row.AirDate!.Value))).ToList();
        var listedSeasons = await SeasonsAsync(plans.Where(plan => plan.SeasonCandidate).Select(plan => (plan.Entry.Id, plan.Season)).ToList(),
            cancellationToken).ConfigureAwait(false);
        timing.Mark("seasons");
        foreach (var plan in plans)
        {
            // Out in full: the distinct episodes TMDB lists for the season are exactly as many as its episode count (review P2: a
            // leftover row after a renumbering must not make a season look complete).
            (int EpisodeCount, string? AirDate)? listed = listedSeasons.TryGetValue((plan.Entry.Id, plan.Season), out var found) ? found : null;
            plan.Full = plan.SeasonCandidate && listed is { EpisodeCount: > 0 } && plan.EpisodeCount == listed.Value.EpisodeCount;
            plan.Listed = listed;
            plan.ItemId = plan.Full
                ? library.GetNewItemId(PlaceholderItems.SeasonPath(plan.Series.Id, plan.Season), typeof(Season))
                : library.GetNewItemId(PlaceholderItems.EpisodePath(plan.Series.Id, plan.Episode.Season, plan.Episode.Episode), typeof(JellyfinEpisode));
        }

        // The items this user may see, as Jellyfin's own queries decide (library, parental rating, blocked and allowed tags): a play
        // on an allowed pilot never reveals a later episode the user may not see (review P1, 2026-11-28).
        var visible = plans.Count == 0 ? new Dictionary<Guid, BaseItem>() : library.GetItemList(new InternalItemsQuery(user)
            {
                ItemIds = plans.Select(plan => plan.ItemId).ToArray(), GroupByPresentationUniqueKey = false,
                DtoOptions = new DtoOptions(false) { EnableImages = false, EnableUserData = false }
            }).DistinctBy(item => item.Id).ToDictionary(item => item.Id);
        timing.Mark("visible");

        var options = new DtoOptions
        {
            Fields = [ItemFields.PrimaryImageAspectRatio, ItemFields.DateCreated, ItemFields.Overview],
            ImageTypeLimit = 1, ImageTypes = [ImageType.Primary, ImageType.Backdrop, ImageType.Thumb]
        };
        var cards = new List<NewReleaseCard>();
        foreach (var plan in plans)
        {
            var series = plan.Series;
            var copies = showSeries[ShowKey(plan.Entry)];
            var latest = plan.InSeason.Where(row => Aired(row, today)).Max(row => row.AirDate!.Value.Date);
            if (plan.Full)
            {
                // The placeholder season, else the series' own season of that number, if the user may see it.
                if ((visible.GetValueOrDefault(plan.ItemId) ?? RealSeason(user, series, plan.Season)) is not { } seasonItem) continue;
                var first = plan.InSeason.OrderBy(row => row.Episode).First(row => row.AirDate is not null).AirDate!.Value.Date;
                var dated = DateTime.TryParseExact(plan.Listed!.Value.AirDate, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None,
                    out var seasonDate) ? seasonDate : first;
                var seasonDto = dto.GetBaseItemDto(seasonItem, options, user);
                // A placeholder season has no poster of its own and Jellyfin gives it no series poster either: the card draws the
                // series' (NEW-RELEASES.md §4), as a season card on Home does.
                if (seasonDto.SeriesPrimaryImageTag is null && (seasonDto.ImageTags is null || !seasonDto.ImageTags.ContainsKey(ImageType.Primary)) &&
                    // No user: only the image tag is wanted, and a user would count the whole series' played episodes.
                    dto.GetBaseItemDto(series, new DtoOptions { Fields = [], ImageTypeLimit = 1, ImageTypes = [ImageType.Primary] })
                        .ImageTags?.TryGetValue(ImageType.Primary, out var poster) == true)
                {
                    seasonDto.SeriesPrimaryImageTag = poster;
                    seasonDto.SeriesId ??= series.Id;
                }

                cards.Add(new NewReleaseCard(plan.SeriesId, seasonItem.Id, "season", plan.Season, null, Day(dated), Day(latest), series.Name, null,
                    plan.EpisodeCount, seasonDto) { SeriesIds = copies });
                continue;
            }

            if (visible.GetValueOrDefault(plan.ItemId) is not { } episodeItem) continue;
            var row = plan.Episode;
            cards.Add(new NewReleaseCard(plan.SeriesId, episodeItem.Id, "episode", plan.Season, row.Episode, Day(row.AirDate!.Value),
                Day(row.AirDate!.Value), series.Name, NullIfEmpty(row.Title), plan.EpisodeCount, dto.GetBaseItemDto(episodeItem, options, user))
                { SeriesIds = copies });
        }

        timing.Mark("cards");
        Response.Headers["Server-Timing"] = timing.Header();
        logger?.LogDebug("JellyfinMod New Releases for {User}: {Timing}", user.Id, timing.Header());

        // One card per show also across copies of it in two libraries: the newest.
        var ordered = cards.OrderByDescending(card => card.SortDate, StringComparer.Ordinal)
            .ThenBy(card => card.SeriesName, StringComparer.OrdinalIgnoreCase).ThenBy(card => card.SeriesId)
            .DistinctBy(card => ShowKey(bySeries[card.SeriesId])).ToList();
        return new NewReleasesResult(ordered.Count, limit == 0 ? ordered : ordered.Take(limit).ToList())
        {
            Upcoming = upcoming ? soon.DistinctBy(item => (ShowKey(bySeries[item.SeriesId]), item.SeasonNumber, item.EpisodeNumber)).OrderBy(item => item.AirDate, StringComparer.Ordinal).ThenBy(item => item.SeriesName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.SeasonNumber).ThenBy(item => item.EpisodeNumber).ToList() : null
        };
    }

    /// <summary>Milliseconds per step, as a Server-Timing header value.</summary>
    private sealed class Timing
    {
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private readonly List<string> _steps = [];
        private long _last;

        public void Mark(string step)
        {
            var now = _clock.ElapsedMilliseconds;
            _steps.Add(string.Create(CultureInfo.InvariantCulture, $"{step};dur={now - _last}"));
            _last = now;
        }

        public string Header() => string.Join(", ", _steps.Append(string.Create(CultureInfo.InvariantCulture, $"total;dur={_clock.ElapsedMilliseconds}")));
    }

    private sealed record SeriesEntry(Guid Id, int TmdbId, Guid? TargetLibraryId, Guid? JellyfinItemId);

    /// <summary>One show across libraries: its TMDB id, or its own entry when it has none (review P3, 2026-11-28).</summary>
    private static string ShowKey(SeriesEntry entry) => entry.TmdbId > 0
        ? "tmdb:" + entry.TmdbId.ToString(CultureInfo.InvariantCulture)
        : "entry:" + entry.Id.ToString("N");

    /// <summary>
    /// The TMDB episode count and air date of each season-card candidate's season, from its entry's stored metadata, in one read
    /// (review P2, 2026-11-28).
    /// </summary>
    private async Task<Dictionary<(Guid EntryId, int Season), (int EpisodeCount, string? AirDate)>> SeasonsAsync(
        IReadOnlyList<(Guid EntryId, int Season)> wanted, CancellationToken cancellationToken)
    {
        var result = new Dictionary<(Guid EntryId, int Season), (int EpisodeCount, string? AirDate)>();
        if (wanted.Count == 0) return result;
        var ids = wanted.Select(item => item.EntryId).Distinct().ToArray();
        var documents = await database.Entries.AsNoTracking().Where(entry => ids.Contains(entry.Id))
            .Select(entry => new { entry.Id, entry.MetadataJson }).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var document in documents)
        {
            if (document.MetadataJson is null) continue;
            var seasonsWanted = wanted.Where(item => item.EntryId == document.Id).Select(item => item.Season).ToHashSet();
            try
            {
                using var json = JsonDocument.Parse(document.MetadataJson);
                if (!json.RootElement.TryGetProperty("seasons", out var seasons) || seasons.ValueKind != JsonValueKind.Array) continue;
                foreach (var season in seasons.EnumerateArray())
                {
                    if (!season.TryGetProperty("number", out var value) || !value.TryGetInt32(out var number) || !seasonsWanted.Contains(number)) continue;
                    var count = season.TryGetProperty("episodeCount", out var episodes) && episodes.TryGetInt32(out var parsed) ? parsed : 0;
                    var date = season.TryGetProperty("airDate", out var aired) && aired.ValueKind == JsonValueKind.String ? aired.GetString() : null;
                    result[(document.Id, number)] = (count, date);
                }
            }
            catch (JsonException)
            {
            }
        }

        return result;
    }

    private sealed record Row(Guid Id, Guid EntryId, int TmdbId, int Season, int Episode, string Title, DateTime? AirDate, FileState State,
        Guid? JellyfinItemId);

    /// <summary>
    /// Every series item of each show the user may see (the same <see cref="ShowKey"/>), played or not: the show's entries in every
    /// library, each through its selected copy, its bound copies and the plugin's own file-less series item, read as the user.
    /// </summary>
    private async Task<Dictionary<string, IReadOnlyList<Guid>>> CopiesAsync(Jellyfin.Database.Implementations.Entities.User user, Dictionary<Guid, SeriesEntry> bySeries,
        CancellationToken cancellationToken)
    {
        var copies = bySeries.GroupBy(pair => ShowKey(pair.Value)).ToDictionary(group => group.Key, group => group.Select(pair => pair.Key).ToHashSet());
        var tmdbIds = bySeries.Values.Where(entry => entry.TmdbId > 0).Select(entry => entry.TmdbId).Distinct().ToArray();
        if (tmdbIds.Length > 0)
        {
            var entries = await database.Entries.AsNoTracking().Where(entry => entry.MediaType == "series" && tmdbIds.Contains(entry.TmdbId))
                .Select(entry => new { entry.Id, entry.TmdbId, entry.TargetLibraryId, entry.JellyfinItemId })
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            var entryIds = entries.Select(entry => entry.Id).ToArray();
            var bound = await database.EntryBindings.AsNoTracking().Where(binding => entryIds.Contains(binding.EntryId))
                .Select(binding => new { binding.EntryId, binding.JellyfinItemId }).ToListAsync(cancellationToken).ConfigureAwait(false);
            var tmdbOf = entries.ToDictionary(entry => entry.Id, entry => entry.TmdbId);
            var candidates = entries.SelectMany(entry => new[]
                {
                    entry.JellyfinItemId,
                    entry.TargetLibraryId is { } libraryId
                        ? library.GetNewItemId(PlaceholderItems.SeriesPath(libraryId, entry.TmdbId), typeof(Series))
                        : null
                }.OfType<Guid>().Select(id => (Id: id, entry.TmdbId)))
                .Concat(bound.Select(binding => (Id: binding.JellyfinItemId, TmdbId: tmdbOf[binding.EntryId])))
                .ToLookup(item => item.Id, item => item.TmdbId);
            var seen = candidates.Count == 0 ? [] : library.GetItemList(new InternalItemsQuery(user)
            {
                ItemIds = candidates.Select(group => group.Key).ToArray(), GroupByPresentationUniqueKey = false,
                DtoOptions = new DtoOptions(false) { EnableImages = false, EnableUserData = false }
            }).OfType<Series>();
            foreach (var series in seen)
                foreach (var tmdbId in candidates[series.Id])
                    if (copies.TryGetValue("tmdb:" + tmdbId.ToString(CultureInfo.InvariantCulture), out var set)) set.Add(series.Id);
        }

        return copies.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<Guid>)pair.Value.ToList());
    }

    /// <summary>
    /// The coming episodes the user may not see: one bound to a library item (its own row's item or an episode binding) that the
    /// user's query does not return, as <see cref="LibraryAccess.CanReadEpisode(Jellyfin.Database.Implementations.Entities.User, JellyfinMod.Data.Episode)"/> decides (a binding to an item
    /// Jellyfin no longer has is stale, not a restriction; a further version is read through its main episode and its own rules).
    /// </summary>
    private async Task<HashSet<Guid>> HiddenEpisodesAsync(Jellyfin.Database.Implementations.Entities.User user, List<Row> rows, CancellationToken cancellationToken)
    {
        var hidden = new HashSet<Guid>();
        if (rows.Count == 0) return hidden;
        var ids = rows.Select(row => row.Id).ToArray();
        var bindings = (await database.EpisodeBindings.AsNoTracking().Where(binding => ids.Contains(binding.EpisodeId))
                .Select(binding => new { binding.EpisodeId, binding.JellyfinItemId }).ToListAsync(cancellationToken).ConfigureAwait(false))
            .Select(binding => (binding.EpisodeId, binding.JellyfinItemId))
            .Concat(rows.Where(row => row.JellyfinItemId is not null).Select(row => (EpisodeId: row.Id, JellyfinItemId: row.JellyfinItemId!.Value)))
            .Distinct().ToList();
        if (bindings.Count == 0) return hidden;
        var seen = library.GetItemList(new InternalItemsQuery(user)
            {
                ItemIds = bindings.Select(binding => binding.JellyfinItemId).Distinct().ToArray(), GroupByPresentationUniqueKey = false,
                DtoOptions = new DtoOptions(false) { EnableImages = false, EnableUserData = false }
            }).Select(item => item.Id).ToHashSet();
        foreach (var (episodeId, itemId) in bindings)
        {
            if (seen.Contains(itemId) ? access.CanSeeVersion(user, itemId) : library.GetItemById(itemId) is null) continue;
            // Not returned: a further version is readable through its main episode, if the user may see both.
            if (!seen.Contains(itemId) && access.MainVersionOf(itemId) is { } main && library.GetItemList(new InternalItemsQuery(user)
                    { ItemIds = [main], GroupByPresentationUniqueKey = false, DtoOptions = new DtoOptions(false) }).Count > 0 &&
                access.CanSeeVersion(user, itemId))
                continue;
            hidden.Add(episodeId);
        }

        return hidden;
    }

    /// <summary>What one show's card will be, before its season facts and its item's visibility are read.</summary>
    private sealed class Plan(Guid seriesId, SeriesEntry entry, Series series, int season, List<Row> inSeason, Row episode, bool seasonCandidate)
    {
        public Guid SeriesId { get; } = seriesId;
        public SeriesEntry Entry { get; } = entry;
        public Series Series { get; } = series;
        public int Season { get; } = season;
        public List<Row> InSeason { get; } = inSeason;
        public Row Episode { get; } = episode;
        public bool SeasonCandidate { get; } = seasonCandidate;
        public bool Full { get; set; }

        /// <summary>The distinct TMDB episodes listed for the season: what decides "out in full" and the count the card shows.</summary>
        public int EpisodeCount { get; } = inSeason.Where(row => row.TmdbId > 0).Select(row => row.Episode).Distinct().Count();
        public (int EpisodeCount, string? AirDate)? Listed { get; set; }
        public Guid ItemId { get; set; }
    }

    /// <summary>Aired: TMDB's date on or before today's UTC date, the placeholders' own test (PlaceholderService.Items).</summary>
    private static bool Aired(Row row, DateTime today) => row.AirDate is { } date && date.Date <= today;

    private static string Day(DateTime date) => date.ToString(DateFormat, CultureInfo.InvariantCulture);

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>The library a file-less series' placeholder path names (<see cref="PlaceholderItems.SeriesPath"/>).</summary>
    private static Guid? LibraryOfPath(string? path)
    {
        var parts = path?.Split('/');
        return parts is { Length: >= 2 } && Guid.TryParseExact(parts[^2], "N", out var id) ? id : null;
    }

    /// <summary>The series' own (real) season of that number, when the user may see it: the season card when no placeholder season is there.</summary>
    private Season? RealSeason(Jellyfin.Database.Implementations.Entities.User user, Series series, int number) =>
        library.GetItemList(new InternalItemsQuery(user)
        {
            ParentId = series.Id, IncludeItemTypes = [BaseItemKind.Season], IsVirtualItem = false, GroupByPresentationUniqueKey = false
        }).OfType<Season>().FirstOrDefault(value => value.IndexNumber == number);
}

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
        foreach (var played in library.GetItemList(new InternalItemsQuery(user)
                 {
                     IncludeItemTypes = [BaseItemKind.Episode], IsPlayed = true, Recursive = true, GroupByPresentationUniqueKey = false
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
        var seriesItems = furthest.Keys.Select(id => library.GetItemById(id)).OfType<Series>().ToDictionary(series => series.Id);
        var seriesIds = seriesItems.Keys.ToArray();
        var bindings = await database.EntryBindings.AsNoTracking().Where(binding => seriesIds.Contains(binding.JellyfinItemId))
            .Select(binding => new { binding.JellyfinItemId, binding.EntryId }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var boundEntryIds = bindings.Select(binding => binding.EntryId).Distinct().ToArray();
        var entries = await database.Entries.AsNoTracking()
            .Where(entry => entry.MediaType == "series" && (entry.JellyfinItemId != null && seriesIds.Contains(entry.JellyfinItemId.Value) ||
                boundEntryIds.Contains(entry.Id)))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var bySeries = entries.Where(entry => entry.JellyfinItemId is { } id && seriesItems.ContainsKey(id))
            .GroupBy(entry => entry.JellyfinItemId!.Value).ToDictionary(group => group.Key, group => group.First());
        var byId = entries.ToDictionary(entry => entry.Id);
        foreach (var binding in bindings)
            if (!bySeries.ContainsKey(binding.JellyfinItemId) && byId.TryGetValue(binding.EntryId, out var bound)) bySeries[binding.JellyfinItemId] = bound;
        foreach (var series in seriesItems.Values.Where(series => !bySeries.ContainsKey(series.Id) && PlaceholderItems.IsOwn(series)))
        {
            if (PlaceholderItems.TmdbIdOfPath(series.Path) is not { } tmdbId || LibraryOfPath(series.Path) is not { } libraryId) continue;
            if (await database.Entries.AsNoTracking().FirstOrDefaultAsync(entry => entry.MediaType == "series" && entry.TmdbId == tmdbId &&
                    entry.TargetLibraryId == libraryId, cancellationToken).ConfigureAwait(false) is { } entry)
                bySeries[series.Id] = entry;
        }

        timing.Mark("entries");
        foreach (var seriesId in bySeries.Keys.ToArray())
            if (!access.CanUseLibrary(user, "series", bySeries[seriesId].TargetLibraryId)) bySeries.Remove(seriesId);
        var entryIds = bySeries.Values.Select(entry => entry.Id).Distinct().ToArray();
        var episodes = (await database.Episodes.AsNoTracking().Where(episode => entryIds.Contains(episode.EntryId) && episode.SeasonNumber > 0)
                .Select(episode => new Row(episode.EntryId, episode.SeasonNumber, episode.EpisodeNumber, episode.Title, episode.AirDate,
                    episode.State))
                .ToListAsync(cancellationToken).ConfigureAwait(false))
            .GroupBy(row => row.EntryId).ToDictionary(group => group.Key, group => group.ToList());
        timing.Mark("episodes");

        // 3. The rules of §2, one card per show.
        var today = DateTime.UtcNow.Date;
        var options = new DtoOptions
        {
            Fields = [ItemFields.PrimaryImageAspectRatio, ItemFields.DateCreated, ItemFields.Overview],
            ImageTypeLimit = 1, ImageTypes = [ImageType.Primary, ImageType.Backdrop, ImageType.Thumb]
        };
        var cards = new List<NewReleaseCard>();
        var soon = new List<UpcomingEpisode>();
        foreach (var (seriesId, entry) in bySeries)
        {
            if (!episodes.TryGetValue(entry.Id, out var rows)) continue;
            var series = seriesItems[seriesId];
            var last = furthest[seriesId];
            if (upcoming)
                soon.AddRange(rows.Where(row => row.AirDate is { } date && date.Date > today)
                    .Select(row => new UpcomingEpisode(seriesId, series.Name, row.Season, row.Episode, NullIfEmpty(row.Title), Day(row.AirDate!.Value))));
            var candidates = rows.Where(row => Aired(row, today) && row.State != FileState.OnDisk && (row.Season, row.Episode).CompareTo(last) > 0)
                .ToList();
            if (candidates.Count == 0) continue;
            var season = candidates.Max(row => row.Season);
            var inSeason = rows.Where(row => row.Season == season).ToList();
            var listed = Metadata(entry.MetadataJson)?.Seasons.FirstOrDefault(value => value.Number == season);
            var full = listed is { EpisodeCount: > 0 } && inSeason.Count >= listed.EpisodeCount && inSeason.All(row => Aired(row, today));
            var latest = inSeason.Where(row => Aired(row, today)).Max(row => row.AirDate!.Value.Date);
            if (full && last.Season < season && inSeason.All(row => row.State != FileState.OnDisk))
            {
                if (SeasonItem(series, season) is not { } seasonItem) continue;
                var first = inSeason.OrderBy(row => row.Episode).First(row => row.AirDate is not null).AirDate!.Value.Date;
                var dated = DateTime.TryParseExact(listed!.AirDate, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var seasonDate)
                    ? seasonDate : first;
                var seasonDto = dto.GetBaseItemDto(seasonItem, options, user);
                // A placeholder season has no poster of its own and Jellyfin gives it no series poster either: the card draws the
                // series' (NEW-RELEASES.md §4), as a season card on Home does.
                if (seasonDto.SeriesPrimaryImageTag is null && (seasonDto.ImageTags is null || !seasonDto.ImageTags.ContainsKey(ImageType.Primary)) &&
                    dto.GetBaseItemDto(series, new DtoOptions { Fields = [], ImageTypeLimit = 1, ImageTypes = [ImageType.Primary] }, user)
                        .ImageTags?.TryGetValue(ImageType.Primary, out var poster) == true)
                {
                    seasonDto.SeriesPrimaryImageTag = poster;
                    seasonDto.SeriesId ??= series.Id;
                }

                cards.Add(new NewReleaseCard(seriesId, seasonItem.Id, "season", season, null, Day(dated), Day(latest), series.Name, null,
                    inSeason.Count, seasonDto));
                continue;
            }

            var episode = candidates.Where(row => row.Season == season).OrderByDescending(row => row.AirDate).ThenByDescending(row => row.Episode).First();
            if (EpisodeItem(series, episode.Season, episode.Episode) is not { } episodeItem) continue;
            cards.Add(new NewReleaseCard(seriesId, episodeItem.Id, "episode", season, episode.Episode, Day(episode.AirDate!.Value),
                Day(episode.AirDate!.Value), series.Name, NullIfEmpty(episode.Title), inSeason.Count, dto.GetBaseItemDto(episodeItem, options, user)));
        }

        timing.Mark("cards");
        Response.Headers["Server-Timing"] = timing.Header();
        logger?.LogDebug("JellyfinMod New Releases for {User}: {Timing}", user.Id, timing.Header());

        // One card per show also across copies of it in two libraries: the newest.
        var ordered = cards.OrderByDescending(card => card.SortDate, StringComparer.Ordinal)
            .ThenBy(card => card.SeriesName, StringComparer.OrdinalIgnoreCase).ThenBy(card => card.SeriesId)
            .DistinctBy(card => bySeries[card.SeriesId].TmdbId).ToList();
        return new NewReleasesResult(ordered.Count, limit == 0 ? ordered : ordered.Take(limit).ToList())
        {
            Upcoming = upcoming ? soon.OrderBy(item => item.AirDate, StringComparer.Ordinal).ThenBy(item => item.SeriesName, StringComparer.OrdinalIgnoreCase)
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

    private sealed record Row(Guid EntryId, int Season, int Episode, string Title, DateTime? AirDate, FileState State);

    /// <summary>Aired: TMDB's date on or before today's UTC date, the placeholders' own test (PlaceholderService.Items).</summary>
    private static bool Aired(Row row, DateTime today) => row.AirDate is { } date && date.Date <= today;

    private static string Day(DateTime date) => date.ToString(DateFormat, CultureInfo.InvariantCulture);

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static TmdbMetadata? Metadata(string? json)
    {
        if (json is null) return null;
        try
        {
            return JsonSerializer.Deserialize<TmdbMetadata>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The library a file-less series' placeholder path names (<see cref="PlaceholderItems.SeriesPath"/>).</summary>
    private static Guid? LibraryOfPath(string? path)
    {
        var parts = path?.Split('/');
        return parts is { Length: >= 2 } && Guid.TryParseExact(parts[^2], "N", out var id) ? id : null;
    }

    /// <summary>The placeholder item of a missing episode under this series, as the placeholder sync makes it.</summary>
    private BaseItem? EpisodeItem(Series series, int season, int episode) =>
        library.GetItemById(library.GetNewItemId(PlaceholderItems.EpisodePath(series.Id, season, episode), typeof(JellyfinEpisode)));

    /// <summary>The season's item: the placeholder season, else the series' own season of that number.</summary>
    private BaseItem? SeasonItem(Series series, int number) =>
        library.GetItemById(library.GetNewItemId(PlaceholderItems.SeasonPath(series.Id, number), typeof(Season))) as Season ??
        library.GetItemList(new InternalItemsQuery
        {
            Parent = series, IncludeItemTypes = [BaseItemKind.Season], IsVirtualItem = false, GroupByPresentationUniqueKey = false
        }).OfType<Season>().FirstOrDefault(value => value.IndexNumber == number);
}

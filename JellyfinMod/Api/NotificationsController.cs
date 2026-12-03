using System.Globalization;
using JellyfinMod.Api.Contracts;
using JellyfinMod.Data;
using JellyfinMod.Services;
using JellyfinMod.Services.Placeholders;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using Series = MediaBrowser.Controller.Entities.TV.Series;
using TvEpisode = MediaBrowser.Controller.Entities.TV.Episode;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using User = Jellyfin.Database.Implementations.Entities.User;

namespace JellyfinMod.Api;

/// <summary>
/// The notifications bar (nb.1, design approved by the user 2026-12-01; workspace <c>reviews/notifications/PLAN.md</c>). The list is
/// read for the signed-in user only: Ready to Watch rows the user may see (library access and the item's own rules), Available and
/// System rows for administrators only, but a System row written for one person for that person alone (all three kept 30 days), and
/// the cards of the user's own New Releases that aired in the last 30 days (the user's decision), each dated by its air date, until
/// it is older or the user plays or downloads it as on the New Releases page. Opening the list (<c>POST Seen</c>) makes every row so
/// far no longer new. No per-row read state, no dismiss.
/// </summary>
[ApiController, Authorize, Route("JellyfinMod/Notifications")]
public sealed class NotificationsController(
    ModDbContext database,
    DatabaseInitializer readiness,
    LibraryAccess access,
    ILibraryManager library,
    HomeRowsCache homeRows,
    IAuthorizationService authorization,
    ILogger<NotificationsController> logger) : ControllerBase
{
    /// <summary>The newest rows (stored ones and New Releases cards of the last 30 days), at most 50, and how many are new.</summary>
    [HttpGet]
    public async Task<ActionResult<NotificationsResult>> List(CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        var administrator = (await authorization.AuthorizeAsync(User, Policies.RequiresElevation).ConfigureAwait(false)).Succeeded;
        var now = DateTime.UtcNow;
        var cutoff = now - NotificationStore.Kept;
        var seenAt = await database.NotificationsSeen.AsNoTracking().Where(seen => seen.UserId == user.Id)
            .Select(seen => (DateTime?)seen.SeenAt).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) ?? DateTime.MinValue;

        var rows = new List<NotificationRow>();
        var stored = await database.Notifications.AsNoTracking().Where(row => row.CreatedAt >= cutoff)
            .OrderByDescending(row => row.CreatedAt).ToListAsync(cancellationToken).ConfigureAwait(false);
        var entryIds = stored.Where(row => row.EntryId is not null).Select(row => row.EntryId!.Value).Distinct().ToList();
        var entries = await database.Entries.AsNoTracking().Where(entry => entryIds.Contains(entry.Id))
            .ToDictionaryAsync(entry => entry.Id, cancellationToken).ConfigureAwait(false);
        var episodeIds = stored.Where(row => row.Type == NotificationTypes.Available && row.ItemId is not null).Select(row => row.ItemId!.Value).ToList();
        var episodes = await database.Episodes.AsNoTracking().Where(episode => episodeIds.Contains(episode.Id))
            .ToDictionaryAsync(episode => episode.Id, cancellationToken).ConfigureAwait(false);
        var bound = (await database.EntryBindings.AsNoTracking().Where(binding => entryIds.Contains(binding.EntryId))
            .Select(binding => new { binding.EntryId, binding.JellyfinItemId }).ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToLookup(binding => binding.EntryId, binding => binding.JellyfinItemId);
        foreach (var row in stored)
        {
            if (rows.Count >= NotificationStore.MaxRows) break;
            // A System row for one person is theirs alone, administrator or not.
            if (row.UserId is { } person ? person != user.Id : row.Type is NotificationTypes.Available or NotificationTypes.System && !administrator) continue;
            BaseItem? item = null;
            if (row.Type == NotificationTypes.Available)
            {
                if (row.EntryId is not { } entryId || !entries.TryGetValue(entryId, out var entry) || !access.CanRead(user, entry)) continue;
                item = ItemsOf(entry, row.ItemId is { } episodeId ? episodes.GetValueOrDefault(episodeId) : null, bound[entryId])
                    .FirstOrDefault(found => Visible(user, found));
            }
            else if (row.ItemId is { } itemId)
            {
                item = Item(itemId);
            }

            if (row.Type == NotificationTypes.Ready && (item is null || !Visible(user, item))) continue;
            var (imageId, imageType) = Image(item);
            // SQLite gives the time back without its kind; it was written in UTC, and the client reads it as UTC.
            rows.Add(new NotificationRow(row.Id.ToString("N"), row.Type, row.Title, row.Detail, DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc),
                row.CreatedAt > seenAt)
            {
                ItemId = item?.Id, ItemType = item?.GetBaseItemKind().ToString(), SeriesId = (item as TvEpisode)?.SeriesId,
                EntryId = row.EntryId, Section = row.Section, Href = row.Href, ImageItemId = imageId, ImageType = imageType
            });
        }

        foreach (var card in await ReleasesAsync(user, cancellationToken).ConfigureAwait(false))
        {
            // New by its air date: a release learnt of after it aired shows in the list but does not light the bell (the plan's cost).
            if (!DateTime.TryParseExact(card.AirDate, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var aired)) continue;
            if (aired < cutoff.Date) continue;
            rows.Add(new NotificationRow("release:" + card.ItemId.ToString("N"), NotificationTypes.Release, card.SeriesName, string.Empty,
                aired, aired > seenAt) { ItemId = card.OpenItemId ?? card.ItemId, SeriesId = card.SeriesId, Release = card });
        }

        var list = rows.OrderByDescending(row => row.CreatedAt).Take(NotificationStore.MaxRows).ToList();
        return new NotificationsResult(list.Count(row => row.IsNew), list, now);
    }

    /// <summary>
    /// The user opened the list: every row of the list they were shown is no longer new. <paramref name="asOf"/> is that list's own
    /// <c>asOf</c>, so a row written after it stays new (Codex review of nb, P2 2); without it (an older client) every row so far.
    /// The seen time never moves back, and two devices opening the list at once both succeed (P3 4).
    /// </summary>
    [HttpPost("Seen")]
    public async Task<ActionResult> Seen([FromQuery] DateTimeOffset? asOf, CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        var now = DateTime.UtcNow;
        var at = asOf is { } shown && shown.UtcDateTime < now ? shown.UtcDateTime : now;
        // One statement each, so concurrent calls keep the later time: move an existing row forward only; else insert, and when
        // another call inserted first, move that one forward.
        if (await ForwardAsync(user.Id, at, cancellationToken).ConfigureAwait(false) > 0) return NoContent();
        try
        {
            database.NotificationsSeen.Add(new NotificationSeen { UserId = user.Id, SeenAt = at });
            await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException error) when (error.InnerException is SqliteException { SqliteErrorCode: 19 })
        {
            database.ChangeTracker.Clear();
            await ForwardAsync(user.Id, at, cancellationToken).ConfigureAwait(false);
        }

        return NoContent();
    }

    /// <summary>Moves the user's seen time to <paramref name="at"/> when it is later; the rows matched (0 when there is none).</summary>
    private Task<int> ForwardAsync(Guid userId, DateTime at, CancellationToken cancellationToken) =>
        database.NotificationsSeen.Where(row => row.UserId == userId)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.SeenAt, row => row.SeenAt < at ? at : row.SeenAt), cancellationToken);

    /// <summary>The user's New Releases as Home reads them (the same cached answer), or none when they cannot be read now.</summary>
    private async Task<IReadOnlyList<NewReleaseCard>> ReleasesAsync(User user, CancellationToken cancellationToken)
    {
        try
        {
            var read = await homeRows.GetAsync(user, HomeRow.NewReleases, "upcoming", async (services, owner, token) =>
            {
                var build = await services.GetRequiredService<NewReleasesBuilder>().BuildAsync(owner, true, token).ConfigureAwait(false);
                return new HomeAnswer(build.Result, build.Timing);
            }, cancellationToken).ConfigureAwait(false);
            return ((NewReleasesResult)read.Answer.Result).Items;
        }
        catch (Exception error) when (error is HomeRowBusyException or InvalidOperationException)
        {
            logger.LogDebug("JellyfinMod listed notifications without New Releases: {Error}", error.Message);
            return [];
        }
    }

    /// <summary>
    /// The items an Available row can stand for, best first, as Jellyfin holds them now (a placeholder comes and goes, and a real
    /// series replaces the plugin's own): the episode's or the movie's own item, else its placeholder, else an episode's series.
    /// </summary>
    private IEnumerable<BaseItem> ItemsOf(Entry entry, Episode? episode, IEnumerable<Guid> bound)
    {
        // The order the entry's own page reads them in, so the release picker finds the episode by the item named here.
        var titles = new List<Guid>();
        if (entry.JellyfinItemId is { } own) titles.Add(own);
        if (entry.TargetLibraryId is { } libraryId)
            titles.Add(entry.MediaType == "movie"
                ? library.GetNewItemId(PlaceholderItems.MoviePath(libraryId, entry.TmdbId), typeof(Movie))
                : library.GetNewItemId(PlaceholderItems.SeriesPath(libraryId, entry.TmdbId), typeof(Series)));
        titles.AddRange(bound.Order());
        var ids = episode is null
            ? titles
            : titles.Select(seriesId => library.GetNewItemId(
                    PlaceholderItems.EpisodePath(seriesId, episode.SeasonNumber, episode.EpisodeNumber), typeof(TvEpisode)))
                .Prepend(episode.JellyfinItemId ?? Guid.Empty).Concat(titles);
        return ids.Where(id => id != Guid.Empty).Select(Item).OfType<BaseItem>();
    }

    private BaseItem? Item(Guid id)
    {
        try
        {
            return library.GetItemById(id);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// Filed today in a library of its kind the user can read (an item found by id is not checked by Jellyfin's query, review P2
    /// 2026-11-28), and the item's own rules (tags, rating), a further version's own included.
    /// </summary>
    private bool Visible(User user, BaseItem item)
    {
        try
        {
            return item.IsVisible(user) && access.InReadableLibrary(user, item is Movie ? "movie" : "series", item.Id) &&
                LibraryAccess.CanSeeVersion(user, item);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return false;
        }
    }

    /// <summary>An episode's still, else its series' backdrop; a movie's backdrop, else its poster.</summary>
    private static (Guid? Id, string? Type) Image(BaseItem? item) => item switch
    {
        null => (null, null),
        TvEpisode episode when episode.HasImage(ImageType.Primary) => (episode.Id, "Primary"),
        TvEpisode episode => (episode.SeriesId, "Backdrop"),
        _ when item.HasImage(ImageType.Backdrop) => (item.Id, "Backdrop"),
        _ => (item.Id, "Primary")
    };
}

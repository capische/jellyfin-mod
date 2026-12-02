using System.Globalization;
using JellyfinMod.Api.Contracts;
using JellyfinMod.Data;
using JellyfinMod.Services;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using TvEpisode = MediaBrowser.Controller.Entities.TV.Episode;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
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
        foreach (var row in stored)
        {
            if (rows.Count >= NotificationStore.MaxRows) break;
            // A System row for one person is theirs alone, administrator or not.
            if (row.UserId is { } person ? person != user.Id : row.Type is NotificationTypes.Available or NotificationTypes.System && !administrator) continue;
            var item = row.ItemId is { } itemId ? Item(itemId) : null;
            if (row.Type == NotificationTypes.Ready && (item is null || !Visible(user, item))) continue;
            if (row.Type == NotificationTypes.Available &&
                (row.EntryId is not { } entryId || !entries.TryGetValue(entryId, out var entry) || !access.CanRead(user, entry))) continue;
            if (row.Type == NotificationTypes.Available && item is not null && !Visible(user, item)) item = null;
            var (imageId, imageType) = Image(item);
            // SQLite gives the time back without its kind; it was written in UTC, and the client reads it as UTC.
            rows.Add(new NotificationRow(row.Id.ToString("N"), row.Type, row.Title, row.Detail, DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc),
                row.CreatedAt > seenAt)
            {
                ItemId = item?.Id, ItemType = item?.GetBaseItemKind().ToString(), SeriesId = (item as TvEpisode)?.SeriesId,
                EntryId = row.EntryId, Section = row.Section, ImageItemId = imageId, ImageType = imageType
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
        return new NotificationsResult(list.Count(row => row.IsNew), list);
    }

    /// <summary>The user opened the list: every row so far is no longer new.</summary>
    [HttpPost("Seen")]
    public async Task<ActionResult> Seen(CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        var seen = await database.NotificationsSeen.FirstOrDefaultAsync(row => row.UserId == user.Id, cancellationToken).ConfigureAwait(false);
        if (seen is null) database.NotificationsSeen.Add(seen = new NotificationSeen { UserId = user.Id });
        seen.SeenAt = DateTime.UtcNow;
        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return NoContent();
    }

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

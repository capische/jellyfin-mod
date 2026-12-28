using System.Globalization;
using JellyfinMod.Api.Contracts;
using JellyfinMod.Data;
using JellyfinMod.Services;
using JellyfinMod.Services.Acquisition;
using JellyfinMod.Services.Import;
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
using Microsoft.AspNetCore.Mvc.ModelBinding;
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
/// it is older or the user plays or downloads it as on the New Releases page. Each row is unread until the user reads it (nm read
/// state, the user 2026-12-04): opened, its button pressed, its Mark as Read, or Mark All as Read (<c>POST Read</c>). No dismiss.
/// </summary>
[ApiController, Authorize, Route("JellyfinMod/Notifications")]
public sealed class NotificationsController(
    ModDbContext database,
    DatabaseInitializer readiness,
    LibraryAccess access,
    ILibraryManager library,
    HomeRowsCache homeRows,
    IAuthorizationService authorization,
    NotificationChecks checks,
    ILogger<NotificationsController> logger) : ControllerBase
{
    /// <summary>The newest rows (stored ones and New Releases cards of the last 30 days), at most 50, and how many are unread.</summary>
    [HttpGet]
    public async Task<ActionResult<NotificationsResult>> List(CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        var administrator = (await authorization.AuthorizeAsync(User, Policies.RequiresElevation).ConfigureAwait(false)).Succeeded;
        // The problems that last (nm): their System rows are kept up to date in the background.
        if (administrator) await checks.ReadingAsync(cancellationToken).ConfigureAwait(false);
        var now = DateTime.UtcNow;
        var cutoff = now - NotificationStore.Kept;
        var seenAt = await database.NotificationsSeen.AsNoTracking().Where(seen => seen.UserId == user.Id)
            .Select(seen => (DateTime?)seen.SeenAt).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) ?? DateTime.MinValue;
        var reads = await database.NotificationReads.AsNoTracking().Where(read => read.UserId == user.Id)
            .ToDictionaryAsync(read => read.Key, read => read.ReadAt, cancellationToken).ConfigureAwait(false);
        // Unread while dated after both Mark All as Read and the row's own read: a row written again (a later date) is unread again.
        bool Unread(string id, DateTime at) => at > seenAt && (!reads.TryGetValue(id, out var read) || at > read);

        var rows = new List<NotificationRow>();
        var stored = await database.Notifications.AsNoTracking().Where(row => row.CreatedAt >= cutoff)
            .OrderByDescending(row => row.CreatedAt).ToListAsync(cancellationToken).ConfigureAwait(false);
        var entryIds = stored.Where(row => row.EntryId is not null).Select(row => row.EntryId!.Value).Distinct().ToList();
        var entries = await database.Entries.AsNoTracking().Where(entry => entryIds.Contains(entry.Id))
            .ToDictionaryAsync(entry => entry.Id, cancellationToken).ConfigureAwait(false);
        var episodeIds = stored.Where(row => row.Type == NotificationTypes.Available && row.ItemId is not null).Select(row => row.ItemId!.Value).ToList();
        var episodes = await EpisodesAsync(episodeIds, cancellationToken).ConfigureAwait(false);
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
                if (row.EntryId is not { } entryId || !entries.TryGetValue(entryId, out var entry) || !CanRead(user, entry)) continue;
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
            var id = row.Id.ToString("N");
            rows.Add(new NotificationRow(id, row.Type, row.Title, row.Detail, DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc),
                Unread(id, row.CreatedAt))
            {
                ItemId = item?.Id, ItemType = item?.GetBaseItemKind().ToString(), SeriesId = (item as TvEpisode)?.SeriesId,
                EntryId = row.EntryId, Section = row.Section, Href = row.Href, ImageItemId = imageId, ImageType = imageType,
                Icon = row.Type == NotificationTypes.System ? IconOf(row.Key) : null,
                Code = row.Type == NotificationTypes.System ? CodeOf(row.Key, row.UserId) : null
            });
        }

        rows.AddRange(await AttentionAsync(user, administrator, Unread, now, cancellationToken).ConfigureAwait(false));

        foreach (var card in await ReleasesAsync(user, cancellationToken).ConfigureAwait(false))
        {
            // Unread by its air date: a release learnt of after it aired shows in the list but does not light the bell (the plan's cost).
            if (!DateTime.TryParseExact(card.AirDate, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var aired)) continue;
            if (aired < cutoff.Date) continue;
            var id = "release:" + card.ItemId.ToString("N");
            rows.Add(new NotificationRow(id, NotificationTypes.Release, card.SeriesName, string.Empty, aired, Unread(id, aired))
            {
                ItemId = card.OpenItemId ?? card.ItemId, SeriesId = card.SeriesId, Release = card
            });
        }

        var list = rows.OrderByDescending(row => row.CreatedAt).Take(NotificationStore.MaxRows).ToList();
        return new NotificationsResult(list.Count(row => row.Unread), list, now);
    }

    private readonly Dictionary<Guid, bool> _readable = new();

    /// <summary>Whether the user may read the title, judged once however many rows name it.</summary>
    private bool CanRead(User user, Entry entry)
    {
        if (!_readable.TryGetValue(entry.Id, out var readable)) _readable[entry.Id] = readable = access.CanRead(user, entry);
        return readable;
    }

    /// <summary>These episodes, with only their item and numbers (an episode's overview and credits are the most of its row).</summary>
    private async Task<Dictionary<Guid, Episode>> EpisodesAsync(List<Guid> ids, CancellationToken cancellationToken) =>
        await database.Episodes.AsNoTracking().Where(episode => ids.Contains(episode.Id))
            .Select(episode => new Episode
            {
                Id = episode.Id, EntryId = episode.EntryId, JellyfinItemId = episode.JellyfinItemId, SeasonNumber = episode.SeasonNumber,
                EpisodeNumber = episode.EpisodeNumber
            }).ToDictionaryAsync(episode => episode.Id, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Needs Attention (nm, the user 2026-12-02): the downloads the Queue shows as stopped, read when the list is read: blocked (not
    /// because importing is turned off, the administrator's own choice), failed and not retried, or stalled. Shown to administrators
    /// and to the person who asked for the download, or who added its title when automation asked, for a title they may read; one row per grab, so a pack is one row. Dated by when
    /// it stopped: blocked by its newest <c>import_blocked</c> History record (one per reason change; <c>UpdatedAt</c> moves on every
    /// pass), failed when it failed, stalled since it stalled. Not cut at 30 days: it is listed while the download is stopped.
    /// </summary>
    private async Task<List<NotificationRow>> AttentionAsync(User user, bool administrator, Func<string, DateTime, bool> unread, DateTime now,
        CancellationToken cancellationToken)
    {
        var operations = await database.ImportOperations.AsNoTracking()
            .Where(operation => operation.State == ImportStates.Blocked && operation.Reason != ImportReasons.ImportDisabled ||
                operation.State == ImportStates.Failed && !database.ImportOperations.Any(retry => retry.RetryOfId == operation.Id) ||
                operation.State == ImportStates.Waiting && operation.StalledSince != null && operation.Progress > 0)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (operations.Count == 0) return [];
        operations = operations.Where(operation => operation.EntryId is not null).ToList();
        if (!administrator)
        {
            // Someone else sees a stopped download when they asked for it or added its title (the user, 2026-12-03: "yes").
            // The adder counts only when no person asked (automation's grab; nm review P2): a download someone else asked for stays theirs.
            var grabIds = operations.Select(operation => operation.GrabId).Distinct().ToList();
            var requesters = await database.GrabOperations.AsNoTracking().Where(grab => grabIds.Contains(grab.Id))
                .Select(grab => new { grab.Id, grab.RequestedBy }).ToDictionaryAsync(grab => grab.Id, grab => grab.RequestedBy, cancellationToken)
                .ConfigureAwait(false);
            var candidates = operations.Select(operation => operation.EntryId!.Value).Distinct().ToList();
            var added = (await database.History.AsNoTracking()
                    .Where(history => history.EventType == "added" && history.Data != null && candidates.Contains(history.EntryId))
                    .Select(history => new { history.EntryId, history.Data }).ToListAsync(cancellationToken).ConfigureAwait(false))
                .Where(record => DataGuid(record.Data, "userId") == user.Id).Select(record => record.EntryId).ToHashSet();
            operations = operations.Where(operation => requesters.TryGetValue(operation.GrabId, out var requester) &&
                    requester != GrabService.AutomationUserId && requester != Guid.Empty
                ? requester == user.Id
                : added.Contains(operation.EntryId!.Value)).ToList();
        }

        if (operations.Count == 0) return [];
        var entryIds = operations.Select(operation => operation.EntryId!.Value).Distinct().ToList();
        var entries = await database.Entries.AsNoTracking().Where(entry => entryIds.Contains(entry.Id))
            .ToDictionaryAsync(entry => entry.Id, cancellationToken).ConfigureAwait(false);
        var episodeIds = operations.Where(operation => operation.EpisodeId is not null).Select(operation => operation.EpisodeId!.Value).ToList();
        var episodes = await EpisodesAsync(episodeIds, cancellationToken).ConfigureAwait(false);
        var bound = (await database.EntryBindings.AsNoTracking().Where(binding => entryIds.Contains(binding.EntryId))
            .Select(binding => new { binding.EntryId, binding.JellyfinItemId }).ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToLookup(binding => binding.EntryId, binding => binding.JellyfinItemId);
        var blockedAt = new Dictionary<Guid, DateTime>();
        if (operations.Any(operation => operation.State == ImportStates.Blocked))
        {
            foreach (var record in await database.History.AsNoTracking()
                         .Where(history => history.EventType == "import_blocked" && entryIds.Contains(history.EntryId))
                         .Select(history => new { history.CreatedAt, history.Data }).ToListAsync(cancellationToken).ConfigureAwait(false))
            {
                if (DataGuid(record.Data, "operationId") is { } id && (!blockedAt.TryGetValue(id, out var at) || record.CreatedAt > at)) blockedAt[id] = record.CreatedAt;
            }
        }

        var stalledAfter = (await AcquisitionConfiguration.GetSettingsAsync(database, cancellationToken).ConfigureAwait(false)).StalledAfterHours;
        var rows = new List<NotificationRow>();
        foreach (var grab in operations.Select(operation =>
                     {
                         // A blocked download stays blocked from its first record; one without a record (an old one) counts from when it began.
                         var when = operation.State switch
                         {
                             ImportStates.Blocked => blockedAt.TryGetValue(operation.Id, out var at) ? at : operation.CreatedAt,
                             ImportStates.Failed => operation.CompletedAt ?? operation.CreatedAt,
                             _ => operation.StalledSince!.Value
                         };
                         return (Operation: operation, When: when);
                     }).GroupBy(value => value.Operation.GrabId))
        {
            var (operation, when) = grab.OrderByDescending(value => value.When).First();
            if (!entries.TryGetValue(operation.EntryId!.Value, out var entry) || !CanRead(user, entry)) continue;
            var episode = operation.EpisodeId is { } episodeId ? episodes.GetValueOrDefault(episodeId) : null;
            var item = ItemsOf(entry, episode, bound[entry.Id]).FirstOrDefault(found => Visible(user, found));
            var code = episode is null ? "" : $"S{episode.SeasonNumber}:E{episode.EpisodeNumber} · ";
            string detail, mark;
            string? alert = null;
            if (operation.State == ImportStates.Waiting)
            {
                var percent = Math.Floor(Math.Clamp(operation.Progress ?? 0, 0, 1) * 100).ToString(CultureInfo.InvariantCulture);
                detail = $"{code}Stalled at {percent} %: no progress for {Span(now - when + TimeSpan.FromHours(Math.Max(1, stalledAfter)))}";
                mark = "stalled";
            }
            else
            {
                alert = operation.State == ImportStates.Blocked ? "Stopped:" : "Failed:";
                var sentence = ImportMessages.For(operation.Reason);
                detail = $"{code}{alert} {char.ToUpperInvariant(sentence[0])}{sentence[1..]}";
                mark = "failed";
            }

            var at = DateTime.SpecifyKind(when, DateTimeKind.Utc);
            var (imageId, imageType) = Image(item);
            var id = "attention:" + operation.Id.ToString("N");
            rows.Add(new NotificationRow(id, NotificationTypes.Attention, entry.Title, detail, at, unread(id, when))
            {
                ItemId = item?.Id, ItemType = item?.GetBaseItemKind().ToString(), SeriesId = (item as TvEpisode)?.SeriesId, EntryId = entry.Id,
                ImageItemId = imageId, ImageType = imageType, Mark = mark, Alert = alert
            });
        }

        return rows;
    }

    /// <summary>A History record's id field: the operation an <c>import_blocked</c> record names, the person an <c>added</c> one does.</summary>
    private static Guid? DataGuid(string? data, string field)
    {
        if (string.IsNullOrEmpty(data)) return null;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(data);
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                document.RootElement.TryGetProperty(field, out var id) && id.TryGetGuid(out var value) ? value : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary><c>an hour</c>, <c>5 hours</c>, <c>a day</c>, <c>3 days</c>.</summary>
    private static string Span(TimeSpan span) => span.TotalHours < 24
        ? Math.Max(1, (int)span.TotalHours) is var hours && hours == 1 ? "an hour" : $"{hours} hours"
        : (int)span.TotalDays is var days && days == 1 ? "a day" : $"{days} days";

    /// <summary>A System row's glyph, from its key (no column): a condition's own, the link on Trakt's rows (Phase 14), else the gear.</summary>
    private static string? IconOf(string key) => key switch
    {
        _ when key.StartsWith("system:condition.disk", StringComparison.Ordinal) => "storage",
        _ when key.StartsWith("system:condition.client", StringComparison.Ordinal) => "client",
        _ when key.StartsWith("system:condition.indexers", StringComparison.Ordinal) => "list",
        _ when key.StartsWith("system:trakt", StringComparison.Ordinal) => "link",
        _ when key.StartsWith("system:condition.restart", StringComparison.Ordinal) => "refresh",
        _ => null
    };

    /// <summary>
    /// A System row's code: its key without <c>system:</c> and without the person it is for (<c>condition.client</c>,
    /// <c>trakt-app-refused</c>), so a Settings section can repeat the row it belongs to.
    /// </summary>
    private static string CodeOf(string key, Guid? userId)
    {
        var code = key.StartsWith("system:", StringComparison.Ordinal) ? key["system:".Length..] : key;
        var person = userId is { } id ? ":" + id.ToString("N") : null;
        return person is not null && code.EndsWith(person, StringComparison.Ordinal) ? code[..^person.Length] : code;
    }

    /// <summary>The most rows one <c>Read</c> names: the list holds at most 50.</summary>
    private const int MaxReadIds = 100;

    /// <summary>
    /// The user read rows (nm read state, the user 2026-12-04). With <c>ids</c> (rows' ids in the list) those rows are read; without
    /// them, Mark All as Read: every row of the list. <paramref name="asOf"/> is the shown list's own <c>asOf</c>, so a row written
    /// after it stays unread (Codex review of nb, P2 2); without it, now. A read time never moves back, and two calls at once both
    /// succeed (P3 4).
    /// </summary>
    [HttpPost("Read")]
    public async Task<ActionResult> Read([FromQuery] DateTimeOffset? asOf, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] NotificationsReadRequest? request, CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        var ids = request?.Ids?.Distinct(StringComparer.Ordinal).ToList() ?? [];
        if (ids.Count > MaxReadIds || ids.Any(id => string.IsNullOrEmpty(id) || id.Length > 200)) return BadRequest();
        var now = DateTime.UtcNow;
        var at = asOf is { } shown && shown.UtcDateTime < now ? shown.UtcDateTime : now;
        if (ids.Count == 0)
        {
            await ForwardAsync(user.Id, at, cancellationToken).ConfigureAwait(false);
            // Every read of a row the list time covers is now said by Mark All.
            await database.NotificationReads.Where(read => read.UserId == user.Id && read.ReadAt <= at)
                .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            return NoContent();
        }

        foreach (var id in ids) await ForwardReadAsync(user.Id, id, at, cancellationToken).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>Moves the user's Mark All time to <paramref name="at"/> when it is later, or writes it.</summary>
    private async Task ForwardAsync(Guid userId, DateTime at, CancellationToken cancellationToken)
    {
        // One statement each, so concurrent calls keep the later time: move an existing row forward only; else insert, and when
        // another call inserted first, move that one forward.
        if (await database.NotificationsSeen.Where(row => row.UserId == userId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.SeenAt, row => row.SeenAt < at ? at : row.SeenAt), cancellationToken)
                .ConfigureAwait(false) > 0) return;
        try
        {
            database.NotificationsSeen.Add(new NotificationSeen { UserId = userId, SeenAt = at });
            await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException error) when (error.InnerException is SqliteException { SqliteErrorCode: 19 })
        {
            database.ChangeTracker.Clear();
            await database.NotificationsSeen.Where(row => row.UserId == userId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.SeenAt, row => row.SeenAt < at ? at : row.SeenAt), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Moves one row's read time to <paramref name="at"/> when it is later, or writes it; as <see cref="ForwardAsync"/>.</summary>
    private async Task ForwardReadAsync(Guid userId, string key, DateTime at, CancellationToken cancellationToken)
    {
        if (await database.NotificationReads.Where(row => row.UserId == userId && row.Key == key)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.ReadAt, row => row.ReadAt < at ? at : row.ReadAt), cancellationToken)
                .ConfigureAwait(false) > 0) return;
        try
        {
            database.NotificationReads.Add(new NotificationRead { UserId = userId, Key = key, ReadAt = at });
            await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException error) when (error.InnerException is SqliteException { SqliteErrorCode: 19 })
        {
            database.ChangeTracker.Clear();
            await database.NotificationReads.Where(row => row.UserId == userId && row.Key == key)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.ReadAt, row => row.ReadAt < at ? at : row.ReadAt), cancellationToken)
                .ConfigureAwait(false);
        }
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

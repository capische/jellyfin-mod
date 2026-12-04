using System.Globalization;
using JellyfinMod.Data;
using JellyfinMod.Services.Acquisition;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services;

/// <summary>
/// Writes the notifications bar's stored rows (nb.1, design approved by the user 2026-12-01; workspace
/// <c>reviews/notifications/PLAN.md</c>). Each kind has one dedup key, so a row is replaced, never repeated. Rows older than
/// 30 days are deleted before every write and when the database starts; the list reads the last 30 days only. New Release rows are
/// never stored (<see cref="Api.NotificationsController"/> reads them from New Releases).
/// </summary>
public static class NotificationStore
{
    /// <summary>How long a row is kept and listed.</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromDays(30);

    /// <summary>The most rows the list returns.</summary>
    public const int MaxRows = 50;

    /// <summary>
    /// A note for administrators, or for the one person <paramref name="userId"/> names (an administrator or not; nobody else sees
    /// it). It is replaced by the next one with the same <paramref name="key"/> for the same person, which also makes it new again;
    /// each person's and the shared one are separate rows. <paramref name="section"/> is the Settings section the row opens
    /// (<c>#/catalog/settings?section=…</c>); <paramref name="href"/>, when given, is the app page it opens instead (an in-app
    /// route such as <c>#/catalog/trakt</c>; anything else is refused). Saved at once.
    /// </summary>
    public static async Task SystemAsync(ModDbContext database, string key, string title, string detail, string? section = null,
        Guid? userId = null, string? href = null, CancellationToken cancellationToken = default)
    {
        CheckRoute(href);
        // Pruned first: a row of this key older than 30 days is gone before the key is read, so the refreshed row is written new
        // rather than deleted by the prune (Codex review of nb, P2 3).
        var now = DateTime.UtcNow;
        await PruneAsync(database, now, cancellationToken).ConfigureAwait(false);
        var row = await RowAsync(database, SystemKey(key, userId), NotificationTypes.System, cancellationToken).ConfigureAwait(false);
        (row.UserId, row.Href) = (userId, href);
        (row.Title, row.Detail, row.Section, row.ItemId, row.EntryId) = (Clip(title, 300), Clip(detail, 500), section, null, null);
        row.CreatedAt = now;
        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A System row that stands for a condition rather than an event (nm, the user 2026-12-02: messages into the bar): while
    /// <paramref name="present"/> holds the row is there, and it goes as soon as it does not. Found for the first time, it is
    /// written dated now, so it is new and lights the bell once; while it holds only its words follow (a count that changes), its
    /// date and so its "new" stay; a row older than the 30 days kept is dated now again and is new once more. Keys and routes as
    /// <see cref="SystemAsync"/>. Saved at once, and only when something changed. Returns whether a row is there now.
    /// </summary>
    public static async Task<bool> ConditionAsync(ModDbContext database, string key, bool present, string title, string detail,
        string? section = null, Guid? userId = null, string? href = null, CancellationToken cancellationToken = default)
    {
        CheckRoute(href);
        var dedup = SystemKey(key, userId);
        var row = await database.Notifications.FirstOrDefaultAsync(value => value.Key == dedup, cancellationToken).ConfigureAwait(false);
        var now = DateTime.UtcNow;
        if (!present)
        {
            if (row is null) return false;
            database.Notifications.Remove(row);
        }
        else
        {
            if (row is null) database.Notifications.Add(row = new Notification { Type = NotificationTypes.System, Key = dedup, CreatedAt = now });
            else if (row.CreatedAt < now - Kept) row.CreatedAt = now;
            (row.UserId, row.Href, row.Section) = (userId, href, section);
            (row.Title, row.Detail, row.ItemId, row.EntryId) = (Clip(title, 300), Clip(detail, 500), null, null);
            if (!database.ChangeTracker.HasChanges()) return true;
        }

        try
        {
            await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException error) when (error is DbUpdateConcurrencyException ||
            error.InnerException is SqliteException { SqliteErrorCode: 19 })
        {
            // Another reader wrote or deleted the same row at the same moment: theirs stands.
        }
        finally
        {
            database.ChangeTracker.Clear();
        }

        return present;
    }

    /// <summary>
    /// An automation run found releases for a title that has no file but grabbed none (below the profile's minimum score or
    /// seeders). One row per title: a title already listed is left as it is, so later runs do not make it new again. Added to the
    /// run's own unit of work; the run saves it. It keeps the catalog's episode, not an item: the list finds that episode's or
    /// movie's item (a placeholder comes and goes) when it is read.
    /// </summary>
    public static async Task AvailableAsync(ModDbContext database, Entry entry, Episode? episode, string reason, DateTime now,
        CancellationToken cancellationToken)
    {
        await PruneAsync(database, now, cancellationToken).ConfigureAwait(false);
        var key = AvailableKey(entry.Id);
        if (database.Notifications.Local.Any(row => row.Key == key) ||
            await database.Notifications.AnyAsync(row => row.Key == key, cancellationToken).ConfigureAwait(false)) return;
        database.Notifications.Add(new Notification
        {
            Type = NotificationTypes.Available, Key = key, EntryId = entry.Id, ItemId = episode?.Id,
            Title = Clip(entry.Title, 300), Detail = Clip(episode is null ? reason : $"{EpisodeCode(episode)} · {reason}", 500), CreatedAt = DateTime.UtcNow
        });
    }

    /// <summary>
    /// A grab was admitted or an import finished for the title: its Available row goes, deleted at once by its key and not as part
    /// of the caller's save, so a row another writer (the prune) deleted first is no error and never rolls back the grab (Codex
    /// review of nb, P2 1). A row of the key this context tracks is let go, an unsaved one with it.
    /// </summary>
    public static async Task DropAvailableAsync(ModDbContext database, Guid entryId, CancellationToken cancellationToken)
    {
        var key = AvailableKey(entryId);
        foreach (var tracked in database.ChangeTracker.Entries<Notification>().Where(row => row.Entity.Key == key).ToList())
            tracked.State = EntityState.Detached;
        await database.Notifications.Where(row => row.Key == key).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// An import finished: one Ready to Watch row per grab. A season or series pack imports episode by episode, so its row is
    /// written again as each completes: <c>Season 1 · 3 episodes</c>, playing the first. Called after the import's transaction
    /// committed; it never throws, so the import's outcome never depends on it. The title's Available row goes.
    /// </summary>
    public static async Task ReadyAsync(ModDbContext database, ImportOperation operation, Guid nativeItemId, ILogger logger)
    {
        if (operation.EntryId is not { } entryId) return;
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                database.ChangeTracker.Clear();
                var entry = await database.Entries.AsNoTracking().SingleOrDefaultAsync(value => value.Id == entryId).ConfigureAwait(false);
                if (entry is null) return;
                var now = DateTime.UtcNow;
                await PruneAsync(database, now, default).ConfigureAwait(false);
                await DropAvailableAsync(database, entryId, default).ConfigureAwait(false);
                var grab = await database.GrabOperations.AsNoTracking().SingleOrDefaultAsync(value => value.Id == operation.GrabId).ConfigureAwait(false);
                var row = await RowAsync(database, "ready:" + operation.GrabId.ToString("N"), NotificationTypes.Ready, default).ConfigureAwait(false);
                var quality = Quality(operation.VersionLabel, operation.SourceLogicalBytes);
                string detail;
                var itemId = nativeItemId;
                if (grab is not null && ReleaseScopes.IsPack(grab.Scope))
                {
                    // Every episode of the grab imported so far, first by season and number: the row plays the first.
                    var done = await (from import in database.ImportOperations.AsNoTracking()
                                      join episode in database.Episodes.AsNoTracking() on import.EpisodeId equals episode.Id
                                      where import.GrabId == operation.GrabId && import.State == ImportStates.Completed && import.NativeItemId != null
                                      select new { episode.SeasonNumber, episode.EpisodeNumber, import.NativeItemId, import.SourceLogicalBytes })
                        .ToListAsync().ConfigureAwait(false);
                    var ordered = done.OrderBy(value => value.SeasonNumber).ThenBy(value => value.EpisodeNumber).ToList();
                    if (ordered.FirstOrDefault()?.NativeItemId is { } first) itemId = first;
                    var seasons = ordered.Select(value => value.SeasonNumber).Distinct().ToList();
                    var count = Math.Max(1, ordered.Count);
                    var where = seasons.Count > 1 ? $"Seasons {seasons.Min()}–{seasons.Max()}" : $"Season {seasons.FirstOrDefault()}";
                    var bytes = ordered.Sum(value => value.SourceLogicalBytes ?? 0);
                    detail = $"{where} · {count} episode{(count == 1 ? "" : "s")}" + Tail(Quality(operation.VersionLabel, bytes > 0 ? bytes : null));
                }
                else if (operation.EpisodeId is { } episodeId &&
                         await database.Episodes.AsNoTracking().SingleOrDefaultAsync(value => value.Id == episodeId).ConfigureAwait(false) is { } episode)
                {
                    detail = EpisodeCode(episode) + (string.IsNullOrWhiteSpace(episode.Title) ? "" : " · " + episode.Title) + Tail(quality);
                }
                else
                {
                    detail = quality;
                }

                (row.Title, row.Detail, row.ItemId, row.EntryId, row.Section) = (Clip(entry.Title, 300), Clip(detail, 500), itemId, entryId, null);
                row.CreatedAt = now;
                await database.SaveChangesAsync().ConfigureAwait(false);
                return;
            }
            catch (DbUpdateException error) when (attempt == 1 && error.InnerException is SqliteException { SqliteErrorCode: 19 })
            {
                // Another episode of the same pack wrote the row first: read it again and update it.
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                logger.LogWarning("JellyfinMod could not write the Ready to Watch notification of import {Operation}: {Error}", operation.Id, error.Message);
                return;
            }
            finally
            {
                database.ChangeTracker.Clear();
            }
        }
    }

    /// <summary>
    /// Deletes the rows older than 30 days at once, by their time and not as part of the caller's save, so a row another writer
    /// deleted or wrote again meanwhile is no error, and the reads made more than 30 days ago (nm read state). Writers call it
    /// before they read a row.
    /// </summary>
    public static async Task PruneAsync(ModDbContext database, DateTime now, CancellationToken cancellationToken)
    {
        var cutoff = now - Kept;
        await database.Notifications.Where(row => row.CreatedAt < cutoff).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await database.NotificationReads.Where(read => read.ReadAt < cutoff).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The Available row's key for a title.</summary>
    public static string AvailableKey(Guid entryId) => "available:" + entryId.ToString("N");

    /// <summary><c>S2:E4</c>, as the interface writes an episode.</summary>
    private static string EpisodeCode(Episode episode) => $"S{episode.SeasonNumber}:E{episode.EpisodeNumber}";

    /// <summary><c>1080p WEB-DL, 1.2 GB</c>, either part when known.</summary>
    private static string Quality(string? label, long? bytes)
    {
        var size = bytes is > 0 and var value
            ? value >= 1_000_000_000 ? (value / 1e9).ToString("0.0", CultureInfo.InvariantCulture) + " GB"
                : Math.Max(1, value / 1_000_000).ToString(CultureInfo.InvariantCulture) + " MB"
            : null;
        return string.Join(", ", new[] { label, size }.Where(part => !string.IsNullOrWhiteSpace(part)));
    }

    private static string Tail(string quality) => quality.Length == 0 ? "" : " · " + quality;

    private static async Task<Notification> RowAsync(ModDbContext database, string key, string type, CancellationToken cancellationToken)
    {
        var row = database.Notifications.Local.FirstOrDefault(value => value.Key == key) ??
            await database.Notifications.FirstOrDefaultAsync(value => value.Key == key, cancellationToken).ConfigureAwait(false);
        if (row is not null) return row;
        row = new Notification { Type = type, Key = key };
        database.Notifications.Add(row);
        return row;
    }

    private static string Clip(string value, int length) => value.Length > length ? value[..length] : value;

    private static string SystemKey(string key, Guid? userId) => "system:" + key + (userId is { } person ? ":" + person.ToString("N") : "");

    private static void CheckRoute(string? href)
    {
        if (href is not null && (!href.StartsWith("#/", StringComparison.Ordinal) || href.StartsWith("#//", StringComparison.Ordinal) ||
                href.Length > 200))
            throw new ArgumentException("A notification opens only an in-app route that starts with #/.", nameof(href));
    }
}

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
/// 30 days are deleted with every write and when the database starts; the list reads the last 30 days only. New Release rows are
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
        if (href is not null && (!href.StartsWith("#/", StringComparison.Ordinal) || href.StartsWith("#//", StringComparison.Ordinal) ||
                href.Length > 200))
            throw new ArgumentException("A notification opens only an in-app route that starts with #/.", nameof(href));
        var row = await RowAsync(database, "system:" + key + (userId is { } person ? ":" + person.ToString("N") : ""),
            NotificationTypes.System, cancellationToken).ConfigureAwait(false);
        (row.UserId, row.Href) = (userId, href);
        (row.Title, row.Detail, row.Section, row.ItemId, row.EntryId) = (Clip(title, 300), Clip(detail, 500), section, null, null);
        row.CreatedAt = DateTime.UtcNow;
        await PruneAsync(database, row.CreatedAt, cancellationToken).ConfigureAwait(false);
        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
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
        var key = AvailableKey(entry.Id);
        if (database.Notifications.Local.Any(row => row.Key == key) ||
            await database.Notifications.AnyAsync(row => row.Key == key, cancellationToken).ConfigureAwait(false)) return;
        database.Notifications.Add(new Notification
        {
            Type = NotificationTypes.Available, Key = key, EntryId = entry.Id, ItemId = episode?.Id,
            Title = Clip(entry.Title, 300), Detail = Clip(episode is null ? reason : $"{EpisodeCode(episode)} · {reason}", 500), CreatedAt = now
        });
        await PruneAsync(database, now, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A grab was admitted for the title: its Available row goes (not saved here; the grab's own save removes it).</summary>
    public static void DropAvailable(ModDbContext database, Guid entryId)
    {
        var key = AvailableKey(entryId);
        foreach (var row in database.Notifications.Local.Where(row => row.Key == key).ToList()) database.Notifications.Remove(row);
        foreach (var row in database.Notifications.Where(row => row.Key == key).ToList()) database.Notifications.Remove(row);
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
                row.CreatedAt = DateTime.UtcNow;
                DropAvailable(database, entryId);
                await PruneAsync(database, row.CreatedAt, default).ConfigureAwait(false);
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

    /// <summary>Deletes the rows older than 30 days (not saved here; the caller's save deletes them).</summary>
    public static async Task PruneAsync(ModDbContext database, DateTime now, CancellationToken cancellationToken)
    {
        var cutoff = now - Kept;
        database.Notifications.RemoveRange(await database.Notifications.Where(row => row.CreatedAt < cutoff)
            .ToListAsync(cancellationToken).ConfigureAwait(false));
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
}

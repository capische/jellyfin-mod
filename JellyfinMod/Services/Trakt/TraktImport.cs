using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Data.Enums;
using JellyfinMod.Data;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Episode = MediaBrowser.Controller.Entities.TV.Episode;
using Movie = MediaBrowser.Controller.Entities.Movies.Movie;
using Series = MediaBrowser.Controller.Entities.TV.Series;
using User = Jellyfin.Database.Implementations.Entities.User;

namespace JellyfinMod.Services.Trakt;

/// <summary>What one import brought: the titles it changed here, or why it stopped.</summary>
public sealed record TraktImportResult(int Brought, string? Error);

/// <summary>
/// Bringing a person's watches from Trakt (Phase 14, T3), the stock <c>SyncFromTraktTask</c> rules: skipped when Trakt's
/// <c>/sync/last_activities</c>, the person's options and library are unchanged since the last import; marks watched here what
/// Trakt has watched (the higher play count, Trakt's time only when more than 10 minutes newer, a show's rewatch reset
/// honoured); sets resume points from Trakt's paused list when Trakt's pause is newer. It never marks anything unwatched here
/// (user, 2026-12-07: a watch on either side goes to the other, an unwatched state travels in neither direction). The plugin's
/// placeholders take the watches only, never a resume point (user, 2026-12-06). While the stock Trakt plugin is loaded it runs
/// for the placeholders only (<c>placeholdersOnly</c>, user 2026-12-08): the stock plugin keeps every real item. Saves with <see cref="UserDataSaveReason.Import"/> inside <see cref="Saving"/>:
/// retention reads it as "watched on another device (Trakt)", nothing it saves is sent back, and the Trakt indicator's
/// listener (Q16) records it.
/// </summary>
public sealed class TraktImport(
    TraktClient trakt,
    TraktActivityLog activity,
    ILibraryManager library,
    IUserDataManager userData,
    IServiceScopeFactory scopes,
    ILogger<TraktImport> logger)
{
    private static readonly TimeSpan Newer = TimeSpan.FromMinutes(10);
    private static readonly AsyncLocal<bool> Importing = new();

    /// <summary>Gets a value indicating whether the current save is JellyfinMod's Trakt import (the Q16 listener records it).</summary>
    public static bool IsSaving => Importing.Value;

    /// <summary>Marks the saves made until the result is disposed as JellyfinMod's Trakt import.</summary>
    public static IDisposable Saving()
    {
        Importing.Value = true;
        return new Scope();
    }

    /// <summary>
    /// Runs the person's import; the export follows it in the same sync. <paramref name="placeholdersOnly"/>: only the plugin's
    /// placeholders take Trakt's watches (the stock Trakt plugin is loaded and owns every real item).
    /// </summary>
    public async Task<TraktImportResult> RunAsync(TraktAccount account, User user, string token, CancellationToken cancellationToken, bool placeholdersOnly = false)
    {
        var log = account.DetailedLogs;
        var activities = await trakt.SendAsync(HttpMethod.Get, "/sync/last_activities", null, token, cancellationToken, log).ConfigureAwait(false);
        if (!activities.Ok) return new(0, activities.Status == 0 ? "Trakt could not be reached" : $"Trakt answered {activities.Status}");
        var items = library.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],
            Recursive = true,
            IsVirtualItem = false
        }).Where(item => TraktItems.CanShareWatch(item, account, library) && (!placeholdersOnly || TraktPlaceholders.IsPlaceholder(item))).ToList();
        // The gate: Trakt's activity stamps (a hash: the body is long), the person's options and the library as it is: a hash of
        // every title's id, provider ids and numbering, and of each series its episodes belong to, so a corrected id or numbering
        // opens it as an addition does (hard-coded audit, finding 35; Astra re-review, P2 9). Only each series is read besides.
        var stamp = JsonSerializer.Serialize(new
        {
            trakt = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(activities.Body?.ToJsonString() ?? string.Empty))),
            options = $"{account.ImportWatched}{account.ImportProgress}{account.FirstSyncDone}{account.ExcludedLibraryIds}{(placeholdersOnly ? "/placeholders" : string.Empty)}",
            library = LibraryStamp(items, library)
        });
        if (stamp == account.ImportStamps) return new(0, null);

        // Activity's time is when the title was brought here (Trakt's watch can be older than Activity's 30 days).
        var changed = new List<(BaseItem Item, string State, int? Detail, DateTime At)>();
        if (account.ImportWatched)
        {
            var movies = await trakt.GetAllAsync("/sync/watched/movies", token, cancellationToken, log).ConfigureAwait(false);
            var shows = movies is null ? null : await trakt.GetAllAsync("/sync/watched/shows", token, cancellationToken, log).ConfigureAwait(false);
            if (movies is null || shows is null) return new(0, "Trakt could not be reached");
            foreach (var item in items)
            {
                var watch = Watch(item, movies, shows);
                var data = userData.GetUserData(user, item);
                if (data is null) continue;
                if (watch is { } seen)
                {
                    var became = !data.Played;
                    var later = data.LastPlayedDate is { } last && seen.At - DateTime.SpecifyKind(last, DateTimeKind.Utc) > Newer;
                    var morePlays = seen.Plays > data.PlayCount;
                    if (!became && !later && !morePlays) continue;
                    data.Played = true;
                    data.PlayCount = Math.Max(data.PlayCount, seen.Plays);
                    if (became || later || data.LastPlayedDate is null) data.LastPlayedDate = seen.At;
                    Save(user, item, data, cancellationToken);
                    if (became) changed.Add((item, "imported", null, DateTime.UtcNow));
                }
            }
        }

        if (account.ImportProgress && !placeholdersOnly)
        {
            var paused = await trakt.GetAllAsync("/sync/playback/movies", token, cancellationToken, log).ConfigureAwait(false);
            var pausedEpisodes = paused is null ? null : await trakt.GetAllAsync("/sync/playback/episodes", token, cancellationToken, log).ConfigureAwait(false);
            if (paused is null || pausedEpisodes is null) return new(changed.Count, "Trakt could not be reached");
            foreach (var entry in paused.Concat(pausedEpisodes))
            {
                var item = items.FirstOrDefault(candidate => !TraktPlaceholders.IsPlaceholder(candidate) && Names(entry, candidate));
                var data = item is null ? null : userData.GetUserData(user, item);
                if (item is null || data is null || item.RunTimeTicks is not > 0 || data.Played) continue;
                var pausedAt = Time(entry["paused_at"]);
                if (pausedAt is null || (data.LastPlayedDate is { } last && DateTime.SpecifyKind(last, DateTimeKind.Utc) >= pausedAt)) continue;
                var progress = entry["progress"]?.GetValue<double>() ?? 0;
                var position = (long)(item.RunTimeTicks.Value * Math.Clamp(progress, 0, 100) / 100);
                if (Math.Abs(position - data.PlaybackPositionTicks) < TimeSpan.FromSeconds(30).Ticks) continue;
                data.PlaybackPositionTicks = position;
                data.LastPlayedDate = pausedAt;
                Save(user, item, data, cancellationToken);
                changed.Add((item, "position", (int)TimeSpan.FromTicks(position).TotalMinutes, DateTime.UtcNow));
            }
        }

        var started = DateTime.UtcNow;
        if (changed.Count > TraktActivityLog.BurstLimit)
        {
            await activity.SyncedAsync(account.UserId, started, new HashSet<Guid>(), changed.Select(change => (change.Item, change.At)).ToList(), "from", "imported").ConfigureAwait(false);
        }
        else
        {
            foreach (var change in changed) await activity.SetAsync(account.UserId, change.Item, "from", change.State, change.Detail, change.At).ConfigureAwait(false);
        }

        using (var scope = scopes.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<ModDbContext>();
            var row = await database.TraktAccounts.FirstOrDefaultAsync(entry => entry.UserId == account.UserId, cancellationToken).ConfigureAwait(false);
            if (row is not null)
            {
                row.ImportStamps = stamp.Length > 2000 ? null : stamp;
                await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        if (changed.Count > 0) logger.LogInformation("Trakt import for user {UserId}: {Count} title(s) changed here", account.UserId, changed.Count);
        return new(changed.Count, null);
    }

    /// <summary>
    /// A hash of every title's id, provider ids and numbering, and of each series its episodes belong to: an episode's watch is
    /// matched by its series' provider ids, so a series whose id is corrected opens the gate though none of its episodes changed
    /// (Astra re-review, P2 9). Each distinct series is read once.
    /// </summary>
    private static string LibraryStamp(IReadOnlyList<BaseItem> items, ILibraryManager library)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        void Line(BaseItem item, params object?[] more) => hash.AppendData(System.Text.Encoding.UTF8.GetBytes(string.Join('|',
            new object?[] { item.Id.ToString("N"), item.GetProviderId(MetadataProvider.Tmdb), item.GetProviderId(MetadataProvider.Imdb),
                item.GetProviderId(MetadataProvider.Tvdb) }.Concat(more)) + "\n"));
        foreach (var item in items.OrderBy(item => item.Id))
            Line(item, item.ParentIndexNumber, item.IndexNumber, (item as Episode)?.IndexNumberEnd, (item as Episode)?.SeriesId.ToString("N"));
        foreach (var seriesId in items.OfType<Episode>().Select(episode => episode.SeriesId).Distinct().Order())
        {
            if (library.GetItemById(seriesId) is Series series) Line(series, "series");
            else hash.AppendData(System.Text.Encoding.UTF8.GetBytes(seriesId.ToString("N") + "|missing\n"));
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>
    /// Trakt's play of this title: its count and last time, or null (a rewatch reset counts plays before it as none). A file of
    /// several episodes is played only when Trakt has every one of them (hard-coded audit, finding 8): its plays are the fewest
    /// of any, its time the latest; a watch of only some of them leaves the file as it is, since one file cannot be part played.
    /// </summary>
    private (int Plays, DateTime At)? Watch(BaseItem item, IReadOnlyList<JsonNode> movies, IReadOnlyList<JsonNode> shows)
    {
        if (item is Movie)
        {
            var entry = movies.FirstOrDefault(candidate => TraktItems.Same(candidate["movie"]?["ids"], item));
            return entry is not null && Time(entry["last_watched_at"]) is { } at ? (Math.Max(1, entry["plays"]?.GetValue<int>() ?? 1), at) : null;
        }

        if (item is not Episode { ParentIndexNumber: { } season } episode || library.GetItemById(episode.SeriesId) is not Series series) return null;
        (int Plays, DateTime At)? all = null;
        foreach (var number in TraktItems.Numbers(episode))
        {
            if (EpisodeWatch(series, season, number, shows) is not { } one) return null;
            all = all is { } so ? (Math.Min(so.Plays, one.Plays), so.At > one.At ? so.At : one.At) : one;
        }

        return all;
    }

    private static (int Plays, DateTime At)? EpisodeWatch(Series series, int season, int number, IReadOnlyList<JsonNode> shows)
    {
        foreach (var show in shows.Where(candidate => TraktItems.Same(candidate["show"]?["ids"], series)))
        {
            var reset = Time(show["reset_at"]);
            var match = (show["seasons"]?.AsArray() ?? []).Where(node => node?["number"]?.GetValue<int>() == season)
                .SelectMany(node => node!["episodes"]?.AsArray() ?? []).FirstOrDefault(node => node?["number"]?.GetValue<int>() == number);
            if (match is null || Time(match["last_watched_at"]) is not { } at) continue;
            if (reset is { } after && at < after) return null;
            return (Math.Max(1, match["plays"]?.GetValue<int>() ?? 1), at);
        }

        return null;
    }

    /// <summary>
    /// Whether a playback entry (<c>{ type, movie | show + episode }</c>) names this item. A file of several episodes is never
    /// named: a paused point in one of them is no point in the whole file (hard-coded audit, finding 8).
    /// </summary>
    private bool Names(JsonNode entry, BaseItem item)
    {
        if (item is Movie) return entry["type"]?.GetValue<string>() == "movie" && TraktItems.Same(entry["movie"]?["ids"], item);
        return item is Episode { IndexNumber: { } number, ParentIndexNumber: { } season } episode && TraktItems.Numbers(episode).Count() == 1 &&
            entry["type"]?.GetValue<string>() == "episode" &&
            entry["episode"]?["season"]?.GetValue<int>() == season && entry["episode"]?["number"]?.GetValue<int>() == number &&
            library.GetItemById(episode.SeriesId) is Series series && TraktItems.Same(entry["show"]?["ids"], series);
    }

    private static DateTime? Time(JsonNode? node) =>
        node?.GetValueKind() == JsonValueKind.String && DateTime.TryParse(node.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
            ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null;

    private void Save(User user, BaseItem item, MediaBrowser.Controller.Entities.UserItemData data, CancellationToken cancellationToken)
    {
        using (Saving()) userData.SaveUserData(user, item, data, UserDataSaveReason.Import, cancellationToken);
    }

    private sealed class Scope : IDisposable
    {
        public void Dispose() => Importing.Value = false;
    }
}

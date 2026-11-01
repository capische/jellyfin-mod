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
/// honoured); marks unwatched here what Trakt has no play of only with the Careful switch; sets resume points from Trakt's
/// paused list when Trakt's pause is newer. Saves with <see cref="UserDataSaveReason.Import"/> (retention reads it as
/// "watched on another device (Trakt)", and nothing it saves is sent back) and records the Trakt indicator's observation (Q16).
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

    /// <summary>Runs the person's import; the export follows it in the same sync.</summary>
    public async Task<TraktImportResult> RunAsync(TraktAccount account, User user, string token, CancellationToken cancellationToken)
    {
        var log = account.DetailedLogs;
        var activities = await trakt.SendAsync(HttpMethod.Get, "/sync/last_activities", null, token, cancellationToken, log).ConfigureAwait(false);
        if (!activities.Ok) return new(0, activities.Status == 0 ? "Trakt could not be reached" : $"Trakt answered {activities.Status}");
        var items = library.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],
            Recursive = true,
            IsVirtualItem = false
        }).Where(item => TraktItems.CanSync(item, account, library)).ToList();
        // The gate: Trakt's activity stamps, the person's options and the library as it is (count and newest addition).
        var stamp = JsonSerializer.Serialize(new
        {
            trakt = activities.Body?.ToJsonString(),
            options = $"{account.ImportWatched}{account.ImportProgress}{account.ImportUnwatched}{account.ExcludedLibraryIds}",
            library = $"{items.Count}/{(items.Count > 0 ? items.Max(item => item.DateCreated).Ticks : 0)}"
        });
        if (stamp == account.ImportStamps) return new(0, null);

        // Activity's time is when the title was brought here (Trakt's watch can be older than Activity's 30 days).
        var changed = new List<(BaseItem Item, string State, int? Detail, DateTime At)>();
        if (account.ImportWatched || account.ImportUnwatched)
        {
            var movies = await trakt.GetAllAsync("/sync/watched/movies", token, cancellationToken, log).ConfigureAwait(false);
            var shows = movies is null ? null : await trakt.GetAllAsync("/sync/watched/shows", token, cancellationToken, log).ConfigureAwait(false);
            if (movies is null || shows is null) return new(0, "Trakt could not be reached");
            foreach (var item in items)
            {
                var watch = Watch(item, movies, shows);
                var data = userData.GetUserData(user, item);
                if (data is null) continue;
                if (watch is { } seen && account.ImportWatched)
                {
                    var became = !data.Played;
                    var later = data.LastPlayedDate is { } last && seen.At - DateTime.SpecifyKind(last, DateTimeKind.Utc) > Newer;
                    var morePlays = seen.Plays > data.PlayCount;
                    if (!became && !later && !morePlays) continue;
                    data.Played = true;
                    data.PlayCount = Math.Max(data.PlayCount, seen.Plays);
                    if (became || later || data.LastPlayedDate is null) data.LastPlayedDate = seen.At;
                    userData.SaveUserData(user, item, data, UserDataSaveReason.Import, cancellationToken);
                    if (became) changed.Add((item, "imported", null, DateTime.UtcNow));
                }
                else if (watch is null && account.ImportUnwatched && data.Played)
                {
                    data.Played = false;
                    data.PlayCount = 0;
                    userData.SaveUserData(user, item, data, UserDataSaveReason.Import, cancellationToken);
                    changed.Add((item, "unwatched", null, DateTime.UtcNow));
                }
            }
        }

        if (account.ImportProgress)
        {
            var paused = await trakt.GetAllAsync("/sync/playback/movies", token, cancellationToken, log).ConfigureAwait(false);
            var pausedEpisodes = paused is null ? null : await trakt.GetAllAsync("/sync/playback/episodes", token, cancellationToken, log).ConfigureAwait(false);
            if (paused is null || pausedEpisodes is null) return new(changed.Count, "Trakt could not be reached");
            foreach (var entry in paused.Concat(pausedEpisodes))
            {
                var item = items.FirstOrDefault(candidate => Names(entry, candidate));
                var data = item is null ? null : userData.GetUserData(user, item);
                if (item is null || data is null || item.RunTimeTicks is not > 0 || data.Played) continue;
                var pausedAt = Time(entry["paused_at"]);
                if (pausedAt is null || (data.LastPlayedDate is { } last && DateTime.SpecifyKind(last, DateTimeKind.Utc) >= pausedAt)) continue;
                var progress = entry["progress"]?.GetValue<double>() ?? 0;
                var position = (long)(item.RunTimeTicks.Value * Math.Clamp(progress, 0, 100) / 100);
                if (Math.Abs(position - data.PlaybackPositionTicks) < TimeSpan.FromSeconds(30).Ticks) continue;
                data.PlaybackPositionTicks = position;
                data.LastPlayedDate = pausedAt;
                userData.SaveUserData(user, item, data, UserDataSaveReason.Import, cancellationToken);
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

        await ObserveAsync(account.UserId, changed.Where(change => change.State != "unwatched").Select(change => change.Item).ToList(), cancellationToken).ConfigureAwait(false);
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

    /// <summary>Trakt's play of this title: its count and last time, or null (a rewatch reset counts plays before it as none).</summary>
    private (int Plays, DateTime At)? Watch(BaseItem item, IReadOnlyList<JsonNode> movies, IReadOnlyList<JsonNode> shows)
    {
        if (item is Movie)
        {
            var entry = movies.FirstOrDefault(candidate => TraktItems.Same(candidate["movie"]?["ids"], item));
            return entry is not null && Time(entry["last_watched_at"]) is { } at ? (Math.Max(1, entry["plays"]?.GetValue<int>() ?? 1), at) : null;
        }

        if (item is not Episode { IndexNumber: { } number, ParentIndexNumber: { } season } episode || library.GetItemById(episode.SeriesId) is not Series series) return null;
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

    /// <summary>Whether a playback entry (<c>{ type, movie | show + episode }</c>) names this item.</summary>
    private bool Names(JsonNode entry, BaseItem item)
    {
        if (item is Movie) return entry["type"]?.GetValue<string>() == "movie" && TraktItems.Same(entry["movie"]?["ids"], item);
        return item is Episode { IndexNumber: { } number, ParentIndexNumber: { } season } episode && entry["type"]?.GetValue<string>() == "episode" &&
            entry["episode"]?["season"]?.GetValue<int>() == season && entry["episode"]?["number"]?.GetValue<int>() == number &&
            library.GetItemById(episode.SeriesId) is Series series && TraktItems.Same(entry["show"]?["ids"], series);
    }

    private static DateTime? Time(JsonNode? node) =>
        node?.GetValueKind() == JsonValueKind.String && DateTime.TryParse(node.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
            ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null;

    /// <summary>The Trakt indicator's rows (Q16): this title's history arrived from Trakt for this person.</summary>
    private async Task ObserveAsync(Guid userId, IReadOnlyList<BaseItem> items, CancellationToken cancellationToken)
    {
        if (items.Count == 0) return;
        using var scope = scopes.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ModDbContext>();
        var now = DateTime.UtcNow;
        foreach (var item in items)
        {
            var row = await database.TraktObservations.FirstOrDefaultAsync(entry => entry.UserId == userId && entry.JellyfinItemId == item.Id, cancellationToken).ConfigureAwait(false);
            var episode = item as Episode;
            if (row is null)
            {
                database.TraktObservations.Add(new TraktObservation
                {
                    UserId = userId, JellyfinItemId = item.Id, SeriesId = episode?.SeriesId, SeasonId = episode?.SeasonId, FirstSyncedAt = now, LastSyncedAt = now
                });
            }
            else
            {
                row.LastSyncedAt = now;
            }
        }

        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}

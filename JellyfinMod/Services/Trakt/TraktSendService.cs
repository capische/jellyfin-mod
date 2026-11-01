using System.Collections.Concurrent;
using JellyfinMod.Data;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Episode = MediaBrowser.Controller.Entities.TV.Episode;
using Movie = MediaBrowser.Controller.Entities.Movies.Movie;

namespace JellyfinMod.Services.Trakt;

/// <summary>
/// Sending as it happens (Phase 14, T2), for each person with "Send my watches to Trakt" on, while the stock plugin is not
/// loaded. Scrobbling (the stock rules): start on playback start; on progress only when the pause state changes or a skip
/// (more than 10 s off real time) sends pause or start; on stop, stop at 100 when Jellyfin says played to completion, else
/// pause at the percent. Instant marks: a person marking by hand (<c>TogglePlayed</c>) is batched for 5 s, then sent to
/// <c>sync/history</c> with the last-played time or to <c>sync/history/remove</c> (the stock bug — a watched mark sending a
/// removal — fixed). Placeholders, quiet re-saves, switched-off libraries and titles Trakt cannot match send nothing. Every
/// result is written to Activity from Trakt's own answer; a send that fails leaves the title waiting for the sync 10 minutes
/// later.
/// </summary>
public sealed class TraktSendService(
    ISessionManager sessions,
    IUserDataManager userData,
    ILibraryManager library,
    TraktAccounts accounts,
    TraktClient trakt,
    TraktStockPlugin stock,
    TraktActivityLog activity,
    TraktSyncService sync,
    ILogger<TraktSendService> logger) : IHostedService
{
    private static readonly TimeSpan Batch = TimeSpan.FromSeconds(5);
    private readonly ConcurrentDictionary<string, (bool Paused, long Position, DateTime At)> _plays = new();
    private readonly ConcurrentDictionary<Guid, List<(BaseItem Item, bool Watched, DateTime At)>> _marks = new();

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        sessions.PlaybackStart += OnPlaybackStart;
        sessions.PlaybackProgress += OnPlaybackProgress;
        sessions.PlaybackStopped += OnPlaybackStopped;
        userData.UserDataSaved += OnUserDataSaved;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        sessions.PlaybackStart -= OnPlaybackStart;
        sessions.PlaybackProgress -= OnPlaybackProgress;
        sessions.PlaybackStopped -= OnPlaybackStopped;
        userData.UserDataSaved -= OnUserDataSaved;
        return Task.CompletedTask;
    }

    private static string Key(PlaybackProgressEventArgs args, Guid userId) => $"{userId:N}|{args.PlaySessionId ?? args.DeviceId}|{args.Item?.Id:N}";

    private static double Percent(BaseItem item, long? position)
    {
        var runtime = item.RunTimeTicks ?? 0;
        return runtime > 0 ? Math.Clamp(100.0 * (position ?? 0) / runtime, 0, 100) : 0;
    }

    /// <summary>The person's account when this item is sent for him/her now, else null.</summary>
    private async Task<TraktAccount?> ReadyAsync(Guid userId, BaseItem item)
    {
        if (stock.IsLoaded || item is not (Movie or Episode)) return null;
        var account = await accounts.GetAsync(userId, CancellationToken.None).ConfigureAwait(false);
        return account is { State: "linked", SendWatches: true } && TraktItems.CanSync(item, account, library) ? account : null;
    }

    private void OnPlaybackStart(object? sender, PlaybackProgressEventArgs args)
    {
        if (args.Item is not { } item) return;
        foreach (var user in args.Users ?? [])
        {
            _plays[Key(args, user.Id)] = (args.IsPaused, args.PlaybackPositionTicks ?? 0, DateTime.UtcNow);
            _ = Run(async () =>
            {
                if (await ReadyAsync(user.Id, item).ConfigureAwait(false) is not { Scrobble: true } account) return;
                var answer = await ScrobbleAsync(account, item, "start", Percent(item, args.PlaybackPositionTicks)).ConfigureAwait(false);
                if (answer.Ok) await activity.SetAsync(user.Id, item, "to", "playing", null, DateTime.UtcNow).ConfigureAwait(false);
            });
        }
    }

    private void OnPlaybackProgress(object? sender, PlaybackProgressEventArgs args)
    {
        if (args.Item is not { } item) return;
        foreach (var user in args.Users ?? [])
        {
            var key = Key(args, user.Id);
            var now = DateTime.UtcNow;
            var position = args.PlaybackPositionTicks ?? 0;
            if (!_plays.TryGetValue(key, out var last))
            {
                _plays[key] = (args.IsPaused, position, now);
                continue;
            }

            _plays[key] = (args.IsPaused, position, now);
            string? action = null;
            if (args.IsPaused != last.Paused) action = args.IsPaused ? "pause" : "start";
            else if (!args.IsPaused)
            {
                // A skip: the position moved more than 10 s away from where real time would have taken it.
                var expected = last.Position + (now - last.At).Ticks;
                if (Math.Abs(position - expected) > TimeSpan.FromSeconds(10).Ticks) action = "start";
            }

            if (action is null) continue;
            _ = Run(async () =>
            {
                if (await ReadyAsync(user.Id, item).ConfigureAwait(false) is not { Scrobble: true } account) return;
                await ScrobbleAsync(account, item, action, Percent(item, position)).ConfigureAwait(false);
            });
        }
    }

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs args)
    {
        if (args.Item is not { } item) return;
        foreach (var user in args.Users ?? [])
        {
            _plays.TryRemove(Key(args, user.Id), out _);
            var completed = args.PlayedToCompletion;
            var percent = Percent(item, args.PlaybackPositionTicks);
            _ = Run(async () =>
            {
                if (await ReadyAsync(user.Id, item).ConfigureAwait(false) is not { } account) return;
                if (!completed)
                {
                    if (!account.Scrobble) return;
                    var paused = await ScrobbleAsync(account, item, "pause", percent).ConfigureAwait(false);
                    if (paused.Ok) await activity.SetAsync(user.Id, item, "to", "stopped", (int)percent, DateTime.UtcNow).ConfigureAwait(false);
                    return;
                }

                if (account.Scrobble)
                {
                    var answer = await ScrobbleAsync(account, item, "stop", 100).ConfigureAwait(false);
                    // 409: Trakt already has this scrobble (the same play sent twice within its window).
                    if (answer.Ok || answer.Status == 409)
                    {
                        await activity.SetAsync(user.Id, item, "to", "scrobbled", null, DateTime.UtcNow).ConfigureAwait(false);
                        return;
                    }

                    if (answer.Status == 404)
                    {
                        await activity.SetAsync(user.Id, item, "to", "failed", null, DateTime.UtcNow).ConfigureAwait(false);
                        return;
                    }
                }

                // Not scrobbled (Trakt down, or scrobbling off): the watch waits for the sync, which sends it with its time.
                await activity.SetAsync(user.Id, item, "to", "waiting", null, DateTime.UtcNow).ConfigureAwait(false);
                await sync.ScheduleAsync(user.Id).ConfigureAwait(false);
            });
        }
    }

    private void OnUserDataSaved(object? sender, UserDataSaveEventArgs args)
    {
        if (args.SaveReason != UserDataSaveReason.TogglePlayed || TraktPlaceholders.IsQuietSave || args.Item is not { } item || args.UserData is not { } data) return;
        var watched = data.Played;
        var at = data.LastPlayedDate is { } last ? DateTime.SpecifyKind(last, DateTimeKind.Utc) : DateTime.UtcNow;
        var userId = args.UserId;
        _ = Run(async () =>
        {
            if (await ReadyAsync(userId, item).ConfigureAwait(false) is not { } account) return;
            if (watched ? !account.MarkWatched : !account.MarkUnwatched) return;
            var first = false;
            lock (_marks)
            {
                if (!_marks.TryGetValue(userId, out var list))
                {
                    _marks[userId] = list = [];
                    first = true;
                }

                list.RemoveAll(mark => mark.Item.Id == item.Id);
                if (list.Count < 100) list.Add((item, watched, at));
            }

            if (!first) return;
            await Task.Delay(Batch).ConfigureAwait(false);
            await FlushAsync(userId).ConfigureAwait(false);
        });
    }

    private async Task FlushAsync(Guid userId)
    {
        List<(BaseItem Item, bool Watched, DateTime At)> marks;
        lock (_marks)
        {
            if (!_marks.TryRemove(userId, out var list)) return;
            marks = list;
        }

        var account = await accounts.GetAsync(userId, CancellationToken.None).ConfigureAwait(false);
        if (account is null || stock.IsLoaded) return;
        var token = await accounts.AccessTokenAsync(userId, CancellationToken.None).ConfigureAwait(false);
        var adds = marks.Where(mark => mark.Watched).Select(mark => (mark.Item, (DateTime?)mark.At)).ToList();
        var removes = marks.Where(mark => !mark.Watched).Select(mark => (mark.Item, (DateTime?)null)).ToList();
        if (adds.Count > 0)
        {
            var answer = token is null ? new TraktAnswer(0, null) :
                await trakt.SendAsync(HttpMethod.Post, "/sync/history", TraktItems.Batch(adds, library), token, CancellationToken.None, account.DetailedLogs).ConfigureAwait(false);
            if (answer.Ok)
            {
                var failed = new HashSet<Guid>();
                sync.NotFound(answer.Body, adds.Select(pair => pair.Item).ToList(), failed);
                foreach (var (item, at) in adds) await activity.SetAsync(userId, item, "to", failed.Contains(item.Id) ? "failed" : "sent", null, at ?? DateTime.UtcNow).ConfigureAwait(false);
            }
            else
            {
                foreach (var (item, at) in adds) await activity.SetAsync(userId, item, "to", "waiting", null, at ?? DateTime.UtcNow).ConfigureAwait(false);
                await sync.ScheduleAsync(userId).ConfigureAwait(false);
            }
        }

        if (removes.Count > 0 && token is not null)
        {
            var answer = await trakt.SendAsync(HttpMethod.Post, "/sync/history/remove", TraktItems.Batch(removes, library), token, CancellationToken.None, account.DetailedLogs).ConfigureAwait(false);
            if (answer.Ok) foreach (var (item, _) in removes) await activity.SetAsync(userId, item, "to", "removed", null, DateTime.UtcNow).ConfigureAwait(false);
            else logger.LogInformation("Trakt did not take the unwatched marks of user {UserId} (status {Status})", userId, answer.Status);
        }
    }

    private async Task<TraktAnswer> ScrobbleAsync(TraktAccount account, BaseItem item, string action, double percent)
    {
        var token = await accounts.AccessTokenAsync(account.UserId, CancellationToken.None).ConfigureAwait(false);
        if (token is null) return new TraktAnswer(0, null);
        return await trakt.SendAsync(HttpMethod.Post, "/scrobble/" + action, TraktItems.Scrobble(item, library, percent), token, CancellationToken.None, account.DetailedLogs).ConfigureAwait(false);
    }

    private Task Run(Func<Task> work) => Task.Run(async () =>
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            logger.LogWarning(error, "JellyfinMod could not send a watch to Trakt");
        }
    });
}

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
/// loaded (while it is, only a placeholder's watched mark). Scrobbling (the stock rules): start on playback start; on progress only when the pause state changes or a skip
/// (more than 10 s off real time) sends pause or start; on stop, stop at 100 when Jellyfin says played to completion, else
/// pause at the percent. Instant marks: a person marking by hand (<c>TogglePlayed</c>) is batched for 5 s, then sent to
/// <c>sync/history</c> with the last-played time or to <c>sync/history/remove</c> (the stock bug — a watched mark sending a
/// removal — fixed). A placeholder sends only a watched mark (a history add, user 2026-12-07), and that also while the stock plugin
/// is loaded, which sends every real item (user, 2026-12-08); quiet re-saves, switched-off
/// libraries and titles Trakt cannot match send nothing. Every
/// result is written to Activity from Trakt's own answer; a send that fails leaves the title waiting for the sync 10 minutes
/// later. A title is held from its playback start or its mark until its send is done, and the stop and the batch write under
/// the person's history gate, so the sync never adds it too (<see cref="TraktSyncService.History"/>). A multi-episode file
/// scrobbles its first episode; on a stop at 100 the rest of its range goes to <c>sync/history</c>. A batch of more than 100 marks
/// goes in requests of 100.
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
    private const int PerRequest = 100;
    private readonly ConcurrentDictionary<string, (bool Paused, long Position, DateTime At)> _plays = new();
    private readonly ConcurrentDictionary<Guid, List<(BaseItem Item, bool Watched, DateTime At)>> _marks = new();
    private readonly ConcurrentDictionary<string, byte> _playHolds = new();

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

    /// <summary>
    /// The person's account when this item is sent for him/her now, else null. <paramref name="watch"/>: a watched mark, a history
    /// add only, which a placeholder may send too (<see cref="TraktItems.CanShareWatch"/>).
    /// </summary>
    private async Task<TraktAccount?> ReadyAsync(Guid userId, BaseItem item, bool watch = false)
    {
        if (item is not (Movie or Episode)) return null;
        // While the stock plugin is loaded it sends every real item; JellyfinMod sends only a placeholder's watched mark (user,
        // 2026-12-08: one sender per item).
        if (stock.IsLoaded && !(watch && TraktPlaceholders.IsPlaceholder(item))) return null;
        var account = await accounts.GetAsync(userId, CancellationToken.None).ConfigureAwait(false);
        if (account is not { State: "linked", SendWatches: true }) return null;
        return (watch ? TraktItems.CanShareWatch(item, account, library) : TraktItems.CanSync(item, account, library)) ? account : null;
    }

    private void OnPlaybackStart(object? sender, PlaybackProgressEventArgs args)
    {
        if (args.Item is not { } item) return;
        foreach (var user in args.Users ?? [])
        {
            _plays[Key(args, user.Id)] = (args.IsPaused, args.PlaybackPositionTicks ?? 0, DateTime.UtcNow);
            // One hold per playback, freed by its own stop.
            if (item is Movie or Episode && _playHolds.TryAdd(Key(args, user.Id), 0)) sync.Hold(user.Id, item.Id);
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
            if (item is not (Movie or Episode)) continue;
            // The stop frees only its own playback's hold (a play started before JellyfinMod saw it takes one now).
            if (!_playHolds.TryRemove(Key(args, user.Id), out _)) sync.Hold(user.Id, item.Id);
            var completed = args.PlayedToCompletion;
            var percent = Percent(item, args.PlaybackPositionTicks);
            _ = Run(async () =>
            {
                var gate = sync.History(user.Id);
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    await StoppedAsync(user.Id, item, completed, percent).ConfigureAwait(false);
                }
                finally
                {
                    sync.Free(user.Id, item.Id);
                    gate.Release();
                }
            });
        }
    }

    /// <summary>A playback stop, under the person's history gate.</summary>
    private async Task StoppedAsync(Guid userId, BaseItem item, bool completed, double percent)
    {
        if (await ReadyAsync(userId, item).ConfigureAwait(false) is not { } account) return;
        if (!completed)
        {
            if (!account.Scrobble) return;
            var paused = await ScrobbleAsync(account, item, "pause", percent).ConfigureAwait(false);
            if (paused.Ok) await activity.SetAsync(userId, item, "to", "stopped", (int)percent, DateTime.UtcNow).ConfigureAwait(false);
            return;
        }

        if (account.Scrobble)
        {
            var answer = await ScrobbleAsync(account, item, "stop", 100).ConfigureAwait(false);
            // 409: Trakt already has this scrobble (the same play sent twice within its window).
            var taken = answer.Ok || answer.Status == 409;
            // A multi-episode file: Trakt's scrobble took its first episode; the rest of its range goes to the history now.
            var rest = taken && item is Episode { IndexNumber: { } first } episode && TraktItems.Numbers(episode).Any(number => number != first)
                ? await RestOfRangeAsync(account, episode, first).ConfigureAwait(false) : true;
            if (taken && rest)
            {
                await activity.SetAsync(userId, item, "to", "scrobbled", null, DateTime.UtcNow).ConfigureAwait(false);
                return;
            }

            if (answer.Status == 404)
            {
                await activity.SetAsync(userId, item, "to", "failed", null, DateTime.UtcNow).ConfigureAwait(false);
                return;
            }
        }

        // Not scrobbled (Trakt down, or scrobbling off), or the rest of a range not taken: the watch waits for the sync, which
        // sends what Trakt lacks with its time.
        await activity.SetAsync(userId, item, "to", "waiting", null, DateTime.UtcNow).ConfigureAwait(false);
        await sync.ScheduleAsync(userId).ConfigureAwait(false);
    }

    /// <summary>The episodes of a multi-episode file after the one its scrobble took, as history now. False when Trakt did not take them.</summary>
    private async Task<bool> RestOfRangeAsync(TraktAccount account, Episode episode, int first)
    {
        var token = await accounts.AccessTokenAsync(account.UserId, CancellationToken.None).ConfigureAwait(false);
        if (token is null) return false;
        var body = TraktItems.Batch([(episode, DateTime.UtcNow)], library, include: (_, number) => number != first);
        return (await trakt.SendAsync(HttpMethod.Post, "/sync/history", body, token, CancellationToken.None, account.DetailedLogs).ConfigureAwait(false)).Ok;
    }

    private void OnUserDataSaved(object? sender, UserDataSaveEventArgs args)
    {
        if (args.SaveReason != UserDataSaveReason.TogglePlayed || TraktPlaceholders.IsQuietSave || args.Item is not { } item || args.UserData is not { } data) return;
        var watched = data.Played;
        var at = data.LastPlayedDate is { } last ? DateTime.SpecifyKind(last, DateTimeKind.Utc) : DateTime.UtcNow;
        var userId = args.UserId;
        // Held from the mark itself (the save is already done), so a sync starting now leaves it to the batch.
        if (item is Movie or Episode) sync.Hold(userId, item.Id);
        _ = Run(async () =>
        {
            TraktAccount? account;
            try
            {
                account = await ReadyAsync(userId, item, watch: watched).ConfigureAwait(false);
            }
            catch
            {
                // A failure before the mark is queued frees its hold (the export would skip the title until restart).
                sync.Free(userId, item.Id);
                throw;
            }

            var first = false;
            lock (_marks)
            {
                if (account is null || (watched ? !account.MarkWatched : !account.MarkUnwatched))
                {
                    // Not sent: this mark's hold is freed (an earlier mark of it in the batch keeps its own).
                    sync.Free(userId, item.Id);
                    return;
                }

                if (!_marks.TryGetValue(userId, out var list))
                {
                    _marks[userId] = list = [];
                    first = true;
                }

                // An earlier mark of the title this one replaces frees its hold; this one keeps its own.
                for (var replaced = list.RemoveAll(mark => mark.Item.Id == item.Id); replaced > 0; replaced--) sync.Free(userId, item.Id);
                list.Add((item, watched, at));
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

        var gate = sync.History(userId);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await SendMarksAsync(userId, marks).ConfigureAwait(false);
        }
        finally
        {
            // Each mark of the batch frees its own hold; a title marked again meanwhile is held by that newer mark.
            foreach (var mark in marks) sync.Free(userId, mark.Item.Id);
            gate.Release();
        }
    }

    /// <summary>A batch of marks, under the person's history gate, with the person's options as they are now.</summary>
    private async Task SendMarksAsync(Guid userId, List<(BaseItem Item, bool Watched, DateTime At)> marks)
    {
        var account = await accounts.GetAsync(userId, CancellationToken.None).ConfigureAwait(false);
        if (account is not { State: "linked", SendWatches: true }) return;
        // While the stock plugin is loaded: placeholders' history adds only (one sender per item, user 2026-12-08).
        var stockSends = stock.IsLoaded;
        var token = await accounts.AccessTokenAsync(userId, CancellationToken.None).ConfigureAwait(false);
        var adds = marks.Where(mark => mark.Watched && account.MarkWatched && TraktItems.CanShareWatch(mark.Item, account, library) &&
                (!stockSends || TraktPlaceholders.IsPlaceholder(mark.Item)))
            .Select(mark => (mark.Item, (DateTime?)mark.At)).ToList();
        var removes = marks.Where(mark => !stockSends && !mark.Watched && account.MarkUnwatched && TraktItems.CanSync(mark.Item, account, library))
            .Select(mark => (mark.Item, (DateTime?)null)).ToList();
        foreach (var chunk in adds.Chunk(PerRequest))
        {
            var answer = token is null ? new TraktAnswer(0, null) :
                await trakt.SendAsync(HttpMethod.Post, "/sync/history", TraktItems.Batch(chunk, library), token, CancellationToken.None, account.DetailedLogs).ConfigureAwait(false);
            if (answer.Ok)
            {
                var failed = new HashSet<Guid>();
                sync.NotFound(answer.Body, chunk.Select(pair => pair.Item).ToList(), failed);
                foreach (var (item, at) in chunk) await activity.SetAsync(userId, item, "to", failed.Contains(item.Id) ? "failed" : "sent", null, at ?? DateTime.UtcNow).ConfigureAwait(false);
            }
            else
            {
                foreach (var (item, at) in chunk) await activity.SetAsync(userId, item, "to", "waiting", null, at ?? DateTime.UtcNow).ConfigureAwait(false);
                await sync.ScheduleAsync(userId).ConfigureAwait(false);
            }
        }

        foreach (var chunk in removes.Chunk(PerRequest))
        {
            if (token is null) break;
            var answer = await trakt.SendAsync(HttpMethod.Post, "/sync/history/remove", TraktItems.Batch(chunk, library), token, CancellationToken.None, account.DetailedLogs).ConfigureAwait(false);
            if (answer.Ok) foreach (var (item, _) in chunk) await activity.SetAsync(userId, item, "to", "removed", null, DateTime.UtcNow).ConfigureAwait(false);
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

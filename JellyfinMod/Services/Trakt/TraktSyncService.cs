using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Jellyfin.Data.Enums;
using JellyfinMod.Data;
using JellyfinMod.Services.Placeholders;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Episode = MediaBrowser.Controller.Entities.TV.Episode;
using Movie = MediaBrowser.Controller.Entities.Movies.Movie;
using Series = MediaBrowser.Controller.Entities.TV.Series;

namespace JellyfinMod.Services.Trakt;

/// <summary>
/// "Sync with Trakt" (Phase 14, T2–T4), per linked person: the import first (T3), then the export diff — the stock
/// <c>SyncLibraryTask</c> rules: every title played here that Trakt has no play of goes with its last-played time, never a second
/// play; Trakt plays of titles unwatched here are removed only with the Careful switch — then the collection (T4). It runs on
/// Sync Now, once a day (<see cref="TraktSyncTask"/>), and 10 minutes after a watch Trakt missed, retrying 15 minutes doubling
/// up to 6 hours while Trakt fails (Phase 13's pacing). One run at a time per person; Sync Now joins a running one. Before the
/// person's first Sync Now only watches made since connecting go (D188: older watches only on the first Sync Now).
/// Every history write of a person goes through one gate (<see cref="History"/>): the export's read, diff and write, the 5 s
/// mark batch and the scrobble stop. A title an instant send holds (<see cref="Hold"/>: from its playback start, or its mark,
/// until that send is done) is left out of the export, so no title is added by both. While the stock Trakt plugin is loaded the
/// sync runs for the plugin's placeholders only (user, 2026-12-08: one sender per item): the import brings Trakt's watches to
/// them, the export adds the ones watched here that Trakt lacks, and nothing else runs (no resume points, no removal, no
/// collection); the sign-in is the stock plugin's pair, never renewed here (<see cref="TraktAccounts.AccessTokenAsync"/>). A
/// placeholder pass that made items starts every linked person's sync at once (<see cref="PlaceholderItems.MadeAt"/>).
/// </summary>
public sealed class TraktSyncService(
    TraktAccounts accounts,
    TraktClient trakt,
    TraktStockPlugin stock,
    TraktActivityLog activity,
    TraktImport import,
    TraktCollection collection,
    ILibraryManager library,
    IUserManager users,
    IUserDataManager userData,
    ILogger<TraktSyncService> logger) : IHostedService, IDisposable
{
    private readonly ConcurrentDictionary<Guid, Task> _runs = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _history = new();
    private readonly Dictionary<(Guid UserId, Guid ItemId), int> _held = new();
    private readonly CancellationTokenSource _stopping = new();
    private Task? _loop;

    /// <summary>Gets the minutes of the test pace (<c>TraktExportTestMinutes</c>), or 0 for the real pace.</summary>
    public static int TestMinutes => Plugin.Instance?.Configuration.TraktExportTestMinutes ?? 0;

    /// <summary>Gets the wait after a watch Trakt missed before the sync sends it: 10 minutes, or the test pace.</summary>
    public static TimeSpan Quiet => TestMinutes > 0 ? TimeSpan.FromMinutes(TestMinutes) : TimeSpan.FromMinutes(10);

    /// <summary>The person's history gate: held across the export's read, diff and write, the mark batch and the scrobble stop.</summary>
    public SemaphoreSlim History(Guid userId) => _history.GetOrAdd(userId, static _ => new SemaphoreSlim(1, 1));

    /// <summary>
    /// An instant send is on its way for this title (a playback, a mark): the export leaves it out until every hold is freed.
    /// Each hold is matched by exactly one <see cref="Free"/>.
    /// </summary>
    public void Hold(Guid userId, Guid itemId)
    {
        lock (_held) _held[(userId, itemId)] = _held.GetValueOrDefault((userId, itemId)) + 1;
    }

    /// <summary>One instant send of the title is done (called inside <see cref="History"/>).</summary>
    public void Free(Guid userId, Guid itemId)
    {
        lock (_held)
        {
            if (!_held.TryGetValue((userId, itemId), out var count)) return;
            if (count <= 1) _held.Remove((userId, itemId));
            else _held[(userId, itemId)] = count - 1;
        }
    }

    private bool IsHeld(Guid userId, Guid itemId)
    {
        lock (_held) return _held.ContainsKey((userId, itemId));
    }

    /// <summary>Gets a value indicating whether a sync runs for this person now.</summary>
    public bool IsRunning(Guid userId) => _runs.TryGetValue(userId, out var run) && !run.IsCompleted;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _loop = Task.Run(() => LoopAsync(_stopping.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        if (_loop is not null) await Task.WhenAny(_loop, Task.Delay(TimeSpan.FromSeconds(5), cancellationToken)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose() => _stopping.Dispose();

    /// <summary>Sync Now: starts the person's sync, or joins the one running. Null when started; else why not.</summary>
    public async Task<string?> SyncNowAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (stock.IsLoaded) return "stock_plugin";
        var account = await accounts.GetAsync(userId, cancellationToken).ConfigureAwait(false);
        if (account is null) return "not_connected";
        if (account.State != "linked") return "reconnect";
        _ = Start(userId, manual: true);
        return null;
    }

    /// <summary>Runs every linked person's sync (the daily task).</summary>
    public async Task RunAllAsync(CancellationToken cancellationToken)
    {
        foreach (var account in await accounts.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            if (account.State == "linked") await Start(account.UserId, manual: false).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A watch Trakt missed (or a send that failed): the person's sync runs after the quiet time, unless one is due sooner. Only
    /// when the sync would send it ("Send watches Trakt is missing" on); otherwise the title waits and no sync is scheduled.
    /// </summary>
    public Task ScheduleAsync(Guid userId) => accounts.UpdateAsync(userId, row =>
    {
        if (!row.SendWatches || !row.SendMissing) return;
        var due = DateTime.UtcNow + Quiet;
        if (row.NextSyncAt is null || row.NextSyncAt > due) row.NextSyncAt = due;
    }, CancellationToken.None);

    private Task Start(Guid userId, bool manual)
    {
        lock (_runs)
        {
            if (_runs.TryGetValue(userId, out var running) && !running.IsCompleted) return running;
            var run = Task.Run(() => RunAsync(userId, manual, _stopping.Token), CancellationToken.None);
            _runs[userId] = run;
            return run;
        }
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        var borrowAt = DateTime.MinValue;
        var stockNoted = false;
        var madeSeen = PlaceholderItems.MadeAt;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TestMinutes > 0 ? TimeSpan.FromSeconds(3) : TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
                var now = DateTime.UtcNow;
                // Once per start, the stock plugin's sign-ins are borrowed (D298); again in 10 minutes while the pass does not complete
                // (Trakt not answering, or a failure).
                // Administrators are told once that Trakt is paused while the stock plugin runs (user, 2026-12-03).
                if (!stockNoted && stock.IsLoaded)
                {
                    stockNoted = true;
                    await accounts.NotifyAdminsAsync("trakt-stock-on", "Trakt is paused",
                        "The Trakt plugin is on: each watch would count twice.", once: true,
                        cancellationToken).ConfigureAwait(false);
                }

                if (now >= borrowAt)
                {
                    borrowAt = now.AddMinutes(10);
                    if (await accounts.BorrowStockSignInsAsync(id => users.GetUserById(id) is not null, cancellationToken).ConfigureAwait(false)) borrowAt = DateTime.MaxValue;
                }

                // New placeholders (a show just added): every linked person's sync brings their Trakt watches now.
                var made = PlaceholderItems.MadeAt;
                var placeholdersMade = made != madeSeen;
                madeSeen = made;
                foreach (var account in await accounts.ListAsync(cancellationToken).ConfigureAwait(false))
                {
                    // A Jellyfin user deleted since he/she connected loses the account row and the tokens.
                    if (users.GetUserById(account.UserId) is null)
                    {
                        await accounts.DisconnectAsync(account.UserId, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    if (account.State == "linked" && (placeholdersMade || (account.NextSyncAt is { } due && due <= now))) _ = Start(account.UserId, manual: false);
                    // While the stock plugin runs, a borrowed pair's copy follows its renewals (D298).
                    if (stock.IsLoaded && account.State == "linked") await accounts.FollowStockAsync(account.UserId, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                logger.LogWarning(error, "JellyfinMod's Trakt sync loop failed once; it goes on");
            }
        }
    }

    private async Task RunAsync(Guid userId, bool manual, CancellationToken cancellationToken)
    {
        try
        {
            // The stock plugin loaded: placeholders only (it owns every real item).
            var placeholdersOnly = stock.IsLoaded;
            var account = await accounts.GetAsync(userId, cancellationToken).ConfigureAwait(false);
            var user = users.GetUserById(userId);
            if (account is null || account.State != "linked" || user is null) return;
            var token = await accounts.AccessTokenAsync(userId, cancellationToken).ConfigureAwait(false);
            if (token is null) return;
            var started = DateTime.UtcNow;
            var log = account.DetailedLogs;
            string? error = null;
            var brought = 0;
            var sent = 0;
            // The import first (D109): what Trakt has is marked here before the export diff looks for what Trakt lacks.
            if (account.BringWatches)
            {
                var result = await import.RunAsync(account, user, token, cancellationToken, placeholdersOnly).ConfigureAwait(false);
                brought = result.Brought;
                error = result.Error;
            }

            if (account.SendWatches && (account.SendMissing || (account.RemoveUnwatched && !placeholdersOnly)) && error is null)
            {
                var result = await ExportAsync(account, user, token, manual || account.FirstSyncDone, started, log, placeholdersOnly, cancellationToken).ConfigureAwait(false);
                sent = result.Sent;
                error ??= result.Error;
            }

            if (account.SendWatches && account.Collection && !placeholdersOnly && error is null)
            {
                error = await collection.SyncAsync(account, user, token, cancellationToken).ConfigureAwait(false);
            }

            // Titles still waiting bring the sync back after the quiet time only when it sends them. Not in the placeholders-only
            // mode: a real title's waiting row (from before the stock plugin was on) is the stock plugin's, and would bring it back
            // every quiet time; a placeholder's failed send schedules its own sync.
            var waiting = !placeholdersOnly && account.SendWatches && account.SendMissing && await activity.HasWaitingAsync(userId).ConfigureAwait(false);
            await accounts.UpdateAsync(userId, row =>
            {
                row.LastSyncError = error;
                if (error is null)
                {
                    row.LastSyncAt = DateTime.UtcNow;
                    row.LastSyncSent = sent;
                    row.LastSyncBrought = brought;
                    row.SyncFailures = 0;
                    row.NextSyncAt = waiting ? DateTime.UtcNow + Quiet : null;
                    if (manual) row.FirstSyncDone = true;
                }
                else
                {
                    row.SyncFailures++;
                    var minutes = (TestMinutes > 0 ? TestMinutes : 15) * Math.Pow(2, Math.Min(row.SyncFailures - 1, 10));
                    row.NextSyncAt = DateTime.UtcNow + TimeSpan.FromMinutes(Math.Min(minutes, TestMinutes > 0 ? 24 * TestMinutes : 360));
                }
            }, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Trakt sync of user {UserId}: {Sent} sent, {Brought} brought{Error}", userId, sent, brought, error is null ? string.Empty : "; " + error);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            logger.LogWarning(error, "JellyfinMod's Trakt sync of user {UserId} failed", userId);
            await accounts.UpdateAsync(userId, row =>
            {
                row.LastSyncError = "The sync failed: " + error.Message;
                row.SyncFailures++;
                row.NextSyncAt = DateTime.UtcNow + TimeSpan.FromMinutes(TestMinutes > 0 ? TestMinutes : 15);
            }, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The titles of this person the export diff sends (<paramref name="played"/>) or removes. A placeholder watched here is sent
    /// like any title (a history add, user 2026-12-07); a placeholder is never removed.
    /// </summary>
    private List<BaseItem> Items(Jellyfin.Database.Implementations.Entities.User user, TraktAccount account, bool played, bool placeholdersOnly = false) =>
        library.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],
            IsPlayed = played,
            Recursive = true,
            IsVirtualItem = false
        }).Where(item => played ? TraktItems.CanShareWatch(item, account, library) && (!placeholdersOnly || TraktPlaceholders.IsPlaceholder(item))
            : !placeholdersOnly && TraktItems.CanSync(item, account, library)).ToList();

    private async Task<(int Sent, string? Error)> ExportAsync(TraktAccount account, Jellyfin.Database.Implementations.Entities.User user, string token, bool all,
        DateTime started, bool log, bool placeholdersOnly, CancellationToken cancellationToken)
    {
        // The read, the diff and the write under the person's history gate: a mark batch or a scrobble stop goes before or after.
        var gate = History(account.UserId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var movies = await trakt.GetAllAsync("/sync/watched/movies", token, cancellationToken, log).ConfigureAwait(false);
            var shows = movies is null ? null : await trakt.GetAllAsync("/sync/watched/shows", token, cancellationToken, log).ConfigureAwait(false);
            if (movies is null || shows is null) return (0, "Trakt could not be reached");

            var send = new List<(BaseItem Item, DateTime? At)>();
            var failed = new HashSet<Guid>();
            if (account.SendMissing)
            {
                foreach (var item in Items(user, account, played: true, placeholdersOnly))
                {
                    if (IsHeld(account.UserId, item.Id)) continue;
                    var data = userData.GetUserData(user, item);
                    var at = data?.LastPlayedDate is { } last ? DateTime.SpecifyKind(last, DateTimeKind.Utc) : started;
                    // Before the first Sync Now, only watches since connecting (D188).
                    if (!all && at < DateTime.SpecifyKind(account.ConnectedAt, DateTimeKind.Utc)) continue;
                    // Any play Trakt has counts here, whatever a rewatch reset says: an older play is never sent again.
                    if (Numbers(item).Any(number => !HasPlay(item, number, movies, shows, honourReset: false))) send.Add((item, at));
                }

                if (send.Count > 0)
                {
                    // A multi-episode file sends only the episodes of its range Trakt has no play of.
                    var body = TraktItems.Batch(send, library, include: (item, number) => !HasPlay(item, number, movies, shows, honourReset: false));
                    var answer = await trakt.SendAsync(HttpMethod.Post, "/sync/history", body, token, cancellationToken, log).ConfigureAwait(false);
                    if (!answer.Ok) return (0, $"Trakt answered {answer.Status}");
                    NotFound(answer.Body, send.Select(pair => pair.Item).ToList(), failed);
                }
            }

            if (account.RemoveUnwatched && !placeholdersOnly)
            {
                // A file of several episodes is removed only when Trakt has every one of them, the only state an unplayed file
                // here can stand for; a watch of only some of them is kept, as the import leaves the file unplayed for it
                // (hard-coded audit, finding 8).
                var remove = Items(user, account, played: false).Where(item => !IsHeld(account.UserId, item.Id) &&
                    Numbers(item).ToList() is { Count: > 0 } numbers && numbers.All(number => HasPlay(item, number, movies, shows, honourReset: true)))
                    .Select(item => (item, (DateTime?)null)).ToList();
                if (remove.Count > 0)
                {
                    var answer = await trakt.SendAsync(HttpMethod.Post, "/sync/history/remove", TraktItems.Batch(remove, library), token, cancellationToken, log).ConfigureAwait(false);
                    if (!answer.Ok) return (0, $"Trakt answered {answer.Status}");
                    await activity.SyncedAsync(account.UserId, started, failed, remove.Select(pair => (pair.item, started)).ToList(), "to", "removed").ConfigureAwait(false);
                }
            }

            // Waiting rows read sent only when the additions ran.
            // A title an instant send holds stays waiting: that send writes its row.
            if (account.SendMissing)
            {
                // Placeholders only: a real title's waiting row (from before the stock plugin was on) is left as it is.
                await activity.SyncedAsync(account.UserId, started, failed, send.Select(pair => (pair.Item, pair.At ?? started)).ToList(),
                    held: id => IsHeld(account.UserId, id) || (placeholdersOnly && !(library.GetItemById(id) is { } item && TraktPlaceholders.IsPlaceholder(item))))
                    .ConfigureAwait(false);
            }
            return (send.Count - failed.Count, null);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>A movie as one number (0); an episode as each episode number of its file.</summary>
    private static IEnumerable<int> Numbers(BaseItem item) => item is Episode episode ? TraktItems.Numbers(episode) : [0];

    /// <summary>
    /// Whether Trakt has a play of this movie, or of this episode number of the item's show (the watched lists). With
    /// <paramref name="honourReset"/> (removals only) an episode last played before its show's rewatch reset counts as none.
    /// </summary>
    private bool HasPlay(BaseItem item, int number, IReadOnlyList<JsonNode> movies, IReadOnlyList<JsonNode> shows, bool honourReset)
    {
        if (item is Movie) return movies.Any(entry => TraktItems.Same(entry["movie"]?["ids"], item) && (entry["plays"]?.GetValue<int>() ?? 1) > 0);
        if (item is not Episode { ParentIndexNumber: { } season } episode || library.GetItemById(episode.SeriesId) is not Series series) return false;
        foreach (var show in shows.Where(entry => TraktItems.Same(entry["show"]?["ids"], series)))
        {
            var resetAt = show["reset_at"]?.GetValueKind() == System.Text.Json.JsonValueKind.String ? DateTime.Parse(show["reset_at"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture).ToUniversalTime() : (DateTime?)null;
            foreach (var seasonNode in show["seasons"]?.AsArray() ?? [])
            {
                if (seasonNode?["number"]?.GetValue<int>() != season) continue;
                foreach (var entry in seasonNode["episodes"]?.AsArray() ?? [])
                {
                    if (entry?["number"]?.GetValue<int>() != number) continue;
                    // A rewatch reset on Trakt: plays before it no longer count as watched (for a removal).
                    if (honourReset && resetAt is { } reset && entry["last_watched_at"]?.GetValue<string>() is { } last &&
                        DateTime.Parse(last, System.Globalization.CultureInfo.InvariantCulture).ToUniversalTime() < reset) return false;
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>The titles of a sync answer's <c>not_found</c> (<see cref="TraktItems.NotFound"/>).</summary>
    public void NotFound(JsonNode? body, IReadOnlyList<BaseItem> sent, HashSet<Guid> failed) => TraktItems.NotFound(body, sent, failed, library);
}

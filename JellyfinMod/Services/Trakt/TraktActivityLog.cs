using JellyfinMod.Data;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TvEpisode = MediaBrowser.Controller.Entities.TV.Episode;

namespace JellyfinMod.Services.Trakt;

/// <summary>
/// Settings › Trakt's per-title activity (Phase 13, D125–D127, kept by Phase 14): one row per title, direction and user with its
/// latest state from Trakt's own answer, in the plugin's database, the last 30 days. Writes never throw: a failed write is
/// logged and the sync goes on.
/// </summary>
public sealed class TraktActivityLog(IServiceScopeFactory scopes, ILogger<TraktActivityLog> logger)
{
    /// <summary>More titles than this at once (a first export of older watches, a first import) read as one count row.</summary>
    public const int BurstLimit = 50;

    /// <summary>
    /// A waiting title the sync had nothing to send for (Trakt already has the play). Its key reads as it is shown: Settings ›
    /// Trakt's Activity prints a state it does not name as it is.
    /// </summary>
    public const string OnTrakt = "already on Trakt";

    private static readonly TimeSpan Kept = TimeSpan.FromDays(30);
    private readonly SemaphoreSlim _write = new(1, 1);

    /// <summary>One title's latest state in one direction (Phase 14, JellyfinMod's own client): from Trakt's own answer.</summary>
    public Task SetAsync(Guid userId, BaseItem item, string direction, string state, int? detail, DateTime at) =>
        UpsertAsync(userId, item, direction, state, detail, at);

    /// <summary>
    /// The end of a sync (Phase 14): with the export's additions (<c>to</c>, <c>sent</c>), every title of this person still waiting
    /// from before it started reads sent when the diff sent it (failed when Trakt answered not found), stays waiting while an instant
    /// send holds it (<paramref name="held"/>), else <see cref="OnTrakt"/> (the diff had nothing to send for it: Trakt already has the
    /// play); a burst of more than 50 titles at once is one count row.
    /// </summary>
    public Task SyncedAsync(Guid userId, DateTime started, IReadOnlySet<Guid> failed, IReadOnlyList<(BaseItem Item, DateTime At)> sent,
        string direction = "to", string state = "sent", Func<Guid, bool>? held = null) =>
        WriteAsync(async database =>
        {
            if (direction == "to" && state == "sent")
            {
                var waiting = await database.TraktActivity
                    .Where(entry => entry.UserId == userId && entry.Direction == "to" && entry.State == "waiting" && entry.At <= started)
                    .ToListAsync().ConfigureAwait(false);
                var sentIds = sent.Select(pair => pair.Item.Id).ToHashSet();
                foreach (var row in waiting)
                {
                    if (row.ItemId is { } heldId && !sentIds.Contains(heldId) && held?.Invoke(heldId) == true) continue;
                    row.State = row.ItemId is not { } id || !sentIds.Contains(id) ? OnTrakt : failed.Contains(id) ? "failed" : "sent";
                }
            }

            if (sent.Count > BurstLimit)
            {
                database.TraktActivity.Add(new TraktActivityEntry
                {
                    UserId = userId, Direction = direction, State = "summary", Detail = sent.Count, Title = string.Empty, Kind = "episode", At = started
                });
                return;
            }

            foreach (var (item, at) in sent) await SetAsync(database, userId, item, direction, failed.Contains(item.Id) ? "failed" : state, null, at).ConfigureAwait(false);
        });

    /// <summary>A count row (collection adds, Phase 14).</summary>
    public Task CountAsync(Guid userId, string direction, string state, int count, DateTime at) =>
        WriteAsync(database =>
        {
            database.TraktActivity.Add(new TraktActivityEntry { UserId = userId, Direction = direction, State = state, Detail = count, Title = string.Empty, Kind = "episode", At = at });
            return Task.CompletedTask;
        });

    /// <summary>One person's newest rows, at most <paramref name="count"/> (Phase 14).</summary>
    public async Task<IReadOnlyList<TraktActivityEntry>> ReadForAsync(Guid userId, int count)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<ModDbContext>();
            var cutoff = DateTime.UtcNow - Kept;
            return await database.TraktActivity.AsNoTracking().Where(entry => entry.UserId == userId && entry.At >= cutoff).OrderByDescending(entry => entry.At)
                .Take(count).ToListAsync().ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            logger.LogWarning("JellyfinMod could not read the Trakt activity: {Error}", error.Message);
            return [];
        }
    }

    /// <summary>Whether this person has titles still waiting for Trakt (Phase 14).</summary>
    public async Task<bool> HasWaitingAsync(Guid userId)
    {
        await using var scope = scopes.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ModDbContext>();
        return await database.TraktActivity.AnyAsync(entry => entry.UserId == userId && entry.Direction == "to" && entry.State == "waiting").ConfigureAwait(false);
    }

    /// <summary>The titles of this person still waiting for Trakt (Phase 14).</summary>
    public async Task<HashSet<Guid>> WaitingAsync(Guid userId)
    {
        await using var scope = scopes.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ModDbContext>();
        var ids = await database.TraktActivity.AsNoTracking()
            .Where(entry => entry.UserId == userId && entry.Direction == "to" && entry.State == "waiting" && entry.ItemId != null)
            .Select(entry => entry.ItemId!.Value).ToListAsync().ConfigureAwait(false);
        return ids.ToHashSet();
    }

    private Task UpsertAsync(Guid userId, BaseItem item, string direction, string state, int? detail, DateTime at) =>
        WriteAsync(database => SetAsync(database, userId, item, direction, state, detail, at));

    private static async Task SetAsync(ModDbContext database, Guid userId, BaseItem item, string direction, string state, int? detail, DateTime at)
    {
        var row = await database.TraktActivity.FirstOrDefaultAsync(entry => entry.UserId == userId && entry.ItemId == item.Id && entry.Direction == direction).ConfigureAwait(false);
        if (row is null)
        {
            row = new TraktActivityEntry { UserId = userId, ItemId = item.Id, Direction = direction };
            database.TraktActivity.Add(row);
        }

        (row.Title, row.Code, row.Kind) = Label(item);
        row.State = state;
        row.Detail = detail;
        row.At = at;
    }

    /// <summary>"The Office" and "S02E04" for an episode, the name for a movie.</summary>
    private static (string Title, string? Code, string Kind) Label(BaseItem item) => item is TvEpisode episode
        ? (Clip(episode.SeriesName ?? episode.Name ?? string.Empty), $"S{episode.ParentIndexNumber ?? 0:00}E{episode.IndexNumber ?? 0:00}", "episode")
        : (Clip(item.Name ?? string.Empty), null, "movie");

    private static string Clip(string value) => value.Length > 300 ? value[..300] : value;

    private async Task WriteAsync(Func<ModDbContext, Task> change)
    {
        await _write.WaitAsync().ConfigureAwait(false);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<ModDbContext>();
            await change(database).ConfigureAwait(false);
            var cutoff = DateTime.UtcNow - Kept;
            database.TraktActivity.RemoveRange(await database.TraktActivity.Where(entry => entry.At < cutoff).ToListAsync().ConfigureAwait(false));
            await database.SaveChangesAsync().ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            logger.LogWarning("JellyfinMod could not write the Trakt activity: {Error}", error.Message);
        }
        finally
        {
            _write.Release();
        }
    }
}

using System.Text;
using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Extensions.Json;
using JellyfinMod.Api.Contracts;
using JellyfinMod.Data;
using JellyfinMod.Services.Acquisition;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services.Import;

/// <summary>
/// Pushes the download queue over Jellyfin's own websocket (P5.FU12), so an open page needs no poll: each signed-in user with a
/// connected session is sent the queue <see cref="QueueReader"/> builds for that user (the same rows, visibility and private
/// queue setting as <c>GET /JellyfinMod/Queue</c>) whenever a row, its state, its percentage or its import changed. At most one
/// message per <see cref="Interval"/>, the poll's own pace, and the last state always goes out. The message is Jellyfin's
/// <c>RefreshProgress</c> with string values only, which stock clients read as the refresh of an item nobody has
/// (<see cref="NoItem"/>) and ignore; the queue is the JSON in <see cref="QueueKey"/>, or <see cref="Private"/> when the
/// administrator made the queue private after it was sent. The client reads the queue once when it opens and again after its
/// socket reconnects, and falls back to polling while the socket is closed or the plugin is older.
/// </summary>
public sealed class QueuePush(
    IServiceScopeFactory scopes,
    DatabaseInitializer readiness,
    ISessionManager sessions,
    IUserManager users,
    ClientSnapshotCache snapshots,
    TimeProvider time,
    ILogger<QueuePush> logger) : IHostedService
{
    /// <summary>How often the queue is looked at, and so the most often a user is sent it: the web's own queue poll (3 s).</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How often the queue is built again although nothing it is read from changed, for what changes by itself (a seeding copy's
    /// ratio and time, a stalled download, a title or a user's access); a seeding copy's counters alone are sent this often.
    /// </summary>
    public static readonly TimeSpan Refresh = TimeSpan.FromSeconds(60);

    /// <summary>How old the shared client snapshot may be for a push; the import monitor reads the client while a download runs.</summary>
    public static readonly TimeSpan Freshness = TimeSpan.FromMinutes(1);

    /// <summary>The message value that carries the queue's JSON.</summary>
    public const string QueueKey = "JellyfinModQueue";

    /// <summary>The <see cref="QueueKey"/> value when the user may no longer see the queue: the client reads it once and gets 403.</summary>
    public const string Private = "private";

    /// <summary>The item id the message names: none, so stock clients' refresh indicators never match it.</summary>
    public static readonly string NoItem = Guid.Empty.ToString("N");

    private readonly CancellationTokenSource _stopping = new();
    // What each user was last sent, without the read times: with and without a seeding copy's counters.
    private readonly Dictionary<Guid, Sent> _sent = [];
    private Task _loop = Task.CompletedTask;
    private string? _sources;
    private DateTime _refreshed;
    private long _pushes;

    /// <summary>Gets how many queue messages were sent since start, for log evidence.</summary>
    public long Pushes => Interlocked.Read(ref _pushes);

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _loop = Task.Run(() => RunAsync(_stopping.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        try
        {
            await _loop.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            for (var attempt = 0; !readiness.IsReady && attempt < 600; attempt++)
                await Task.Delay(TimeSpan.FromMilliseconds(100), time, token).ConfigureAwait(false);
            if (!readiness.IsReady) return;
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(Interval, time, token).ConfigureAwait(false);
                try
                {
                    await CycleAsync(token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
                {
                    logger.LogWarning("JellyfinMod could not push the download queue; pages keep polling until the next push: {Error}", error.Message);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private async Task CycleAsync(CancellationToken token)
    {
        // Only users with a connected session are worked out and sent to, as Jellyfin's own notifier does.
        var userIds = sessions.Sessions.Where(session => session.UserId != Guid.Empty && session.SessionControllers.Any(controller => controller.IsSessionActive))
            .Select(session => session.UserId).Distinct().ToArray();
        lock (_sent)
            foreach (var gone in _sent.Keys.Except(userIds).ToArray()) _sent.Remove(gone);
        if (userIds.Length == 0) return;

        using var scope = scopes.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ModDbContext>();
        var sources = await SourcesAsync(database, token).ConfigureAwait(false);
        var now = time.GetUtcNow().UtcDateTime;
        var refresh = now - _refreshed >= Refresh;
        // A user who connected since the last build has been sent nothing yet; the others only when what the rows are read from moved.
        bool fresh;
        lock (_sent) fresh = userIds.Any(id => !_sent.ContainsKey(id));
        if (sources == _sources && !refresh && !fresh) return;
        _sources = sources;
        if (refresh) _refreshed = now;

        foreach (var user in userIds.Select(users.GetUserById).OfType<Jellyfin.Database.Implementations.Entities.User>())
        {
            if (user.HasPermission(PermissionKind.IsDisabled)) continue;
            // A reader per user: its verdicts are kept per user, and its database context sees this cycle's reads.
            var reader = scope.ServiceProvider.GetRequiredService<QueueReader>();
            var result = await reader.ReadAsync(user, user.HasPermission(PermissionKind.IsAdministrator), null, null, Freshness, token)
                .ConfigureAwait(false);
            string json, compare, counters;
            if (result is null)
            {
                json = compare = counters = Private;
            }
            else
            {
                json = JsonSerializer.Serialize(result, JsonDefaults.Options);
                compare = JsonSerializer.Serialize(ComparisonForm(result, false), JsonDefaults.Options);
                counters = JsonSerializer.Serialize(ComparisonForm(result, true), JsonDefaults.Options);
            }

            Sent last;
            bool known;
            lock (_sent) known = _sent.TryGetValue(user.Id, out last);
            // Never sent: a private queue needs no message (the client's own read says so). Sent before: a change goes out at once,
            // a seeding copy's counters that moved only with a refresh.
            if (known ? last.Compare == compare && !(refresh && last.Counters != counters) : result is null)
            {
                if (!known) lock (_sent) _sent[user.Id] = new(compare, counters);
                continue;
            }

            lock (_sent) _sent[user.Id] = new(compare, counters);

            var data = new Dictionary<string, string> { ["ItemId"] = NoItem, ["Progress"] = "100", [QueueKey] = json };
            await sessions.SendMessageToUserSessions([user.Id], SessionMessageType.RefreshProgress, data, token).ConfigureAwait(false);
            var count = Interlocked.Increment(ref _pushes);
            logger.LogDebug("Pushed the download queue to {User}: {Rows} rows, {Bytes} bytes (push {Count})", user.Username,
                result?.Items.Count ?? 0, json.Length, count);
        }
    }

    /// <summary>
    /// What the rows are read from, as one string: every queued, open, failed or seeding operation's state and last change, the
    /// queue settings, and when each client was last read (a read brings new percentages). Cheap: no client call and no row.
    /// </summary>
    private async Task<string> SourcesAsync(ModDbContext database, CancellationToken token)
    {
        var text = new StringBuilder();
        var settings = await AcquisitionConfiguration.GetSettingsAsync(database, token).ConfigureAwait(false);
        text.Append(settings.QueueVisibleToUsers).Append(settings.ImportEnabled).Append(settings.SeedReleaseEnabled).Append('|');
        foreach (var grab in await database.GrabOperations.AsNoTracking().Where(grab => grab.ActiveTarget != null)
                     .Select(grab => new { grab.Id, grab.State, grab.UpdatedAt }).OrderBy(grab => grab.Id).ToListAsync(token).ConfigureAwait(false))
            text.Append(grab.Id).Append(grab.State).Append(grab.UpdatedAt.Ticks).Append(';');
        text.Append('|');
        foreach (var seed in await database.SeedReleaseOperations.AsNoTracking().Where(seed => SeedReleaseStates.Open.Contains(seed.State))
                     .Select(seed => new { seed.Id, seed.State, seed.UpdatedAt }).OrderBy(seed => seed.Id).ToListAsync(token).ConfigureAwait(false))
            text.Append(seed.Id).Append(seed.State).Append(seed.UpdatedAt.Ticks).Append(';');
        text.Append('|');
        foreach (var operation in await database.ImportOperations.AsNoTracking()
                     .Where(operation => ImportStates.Open.Contains(operation.State) || operation.State == ImportStates.Failed ||
                         database.SeedReleaseOperations.Any(seed => seed.ImportOperationId == operation.Id && SeedReleaseStates.Open.Contains(seed.State)))
                     .Select(operation => new { operation.Id, operation.State, operation.UpdatedAt, operation.DownloadClientId })
                     .OrderBy(operation => operation.Id).ToListAsync(token).ConfigureAwait(false))
            text.Append(operation.Id).Append(operation.State).Append(operation.UpdatedAt.Ticks).Append(';');
        text.Append('|');
        foreach (var clientId in await database.AcquisitionDownloadClients.AsNoTracking().Select(client => client.Id).OrderBy(id => id)
                     .ToListAsync(token).ConfigureAwait(false))
            text.Append(clientId).Append(snapshots.Latest(clientId)?.CheckedAt.Ticks).Append(';');
        return text.ToString();
    }

    /// <summary>
    /// The queue without the read times, which change on every read, and unless <paramref name="counters"/> without a seeding
    /// copy's ratio and seeding time, which change on every client read while it seeds.
    /// </summary>
    private static QueueResultDto ComparisonForm(QueueResultDto result, bool counters) => result with
    {
        GeneratedAt = default,
        ClientStatus = result.ClientStatus with { CheckedAt = null },
        Items = result.Items.Select(row => row with
        {
            ObservedAt = null,
            Seeding = row.Seeding is null || counters ? row.Seeding : row.Seeding with { Ratio = null, SeedingSeconds = null }
        }).ToArray()
    };

    private readonly record struct Sent(string Compare, string Counters);
}

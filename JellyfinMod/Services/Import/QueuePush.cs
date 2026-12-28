using System.Text;
using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Extensions.Json;
using JellyfinMod.Api.Contracts;
using JellyfinMod.Data;
using JellyfinMod.Services.Acquisition;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Net.WebSocketMessages;
using MediaBrowser.Model.Session;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services.Import;

/// <summary>
/// Pushes the download queue over Jellyfin's own websocket (P5.FU12), so an open page needs no poll: each open connection
/// (<see cref="QueueSockets"/>, every tab's own, by the user its token signed in) is sent the queue <see cref="QueueReader"/> builds for that user (the same rows, visibility and private
/// queue setting as <c>GET /JellyfinMod/Queue</c>) whenever a row, its state, its percentage or its import changed. At most one
/// message per <see cref="Interval"/>, the poll's own pace, and the last state always goes out. The message is Jellyfin's
/// <c>RefreshProgress</c> with string values only, which stock clients read as the refresh of an item nobody has
/// (<see cref="NoItem"/>) and ignore; the queue is the JSON in <see cref="QueueKey"/>, or <see cref="Private"/> when the
/// administrator made the queue private. Every connection is sent the queue as it stands once, when it is first seen, private
/// or not. The client reads the queue once when it opens and again after its socket reconnects, and falls back to polling while
/// the socket is closed or the plugin is older.
/// </summary>
public sealed class QueuePush(
    IServiceScopeFactory scopes,
    DatabaseInitializer readiness,
    QueueSockets sockets,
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

    /// <summary>How long one send may take before it counts as failed and is tried again at the next push.</summary>
    public static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The message value that carries the queue's JSON.</summary>
    public const string QueueKey = "JellyfinModQueue";

    /// <summary>The <see cref="QueueKey"/> value when the user may not see the queue: the client hides the rows as a 403 would.</summary>
    public const string Private = "private";

    /// <summary>The item id the message names: none, so stock clients' refresh indicators never match it.</summary>
    public static readonly string NoItem = Guid.Empty.ToString("N");

    private readonly CancellationTokenSource _stopping = new();
    // What each connection was last sent, without the read times: with and without a seeding copy's counters.
    private readonly Dictionary<IWebSocketConnection, Sent> _sent = new(ReferenceEqualityComparer.Instance);
    private Task _loop = Task.CompletedTask;
    private volatile string? _sources;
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
                // Only the service's own stop ends the loop; a cancelled read or send is one more failed cycle.
                catch (Exception error) when (error is not OutOfMemoryException && !(error is OperationCanceledException && token.IsCancellationRequested))
                {
                    _sources = null;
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
        // Every open connection, by the user its own token signed in (Astra review, findings 1 and 6): never a session's additional
        // users, and each tab's socket, not only a session's most recently active one.
        var open = sockets.Open();
        lock (_sent)
        {
            var current = open.Select(socket => socket.Connection).ToHashSet(ReferenceEqualityComparer.Instance);
            foreach (var gone in _sent.Keys.Where(connection => !current.Contains(connection)).ToArray()) _sent.Remove(gone);
        }
        if (open.Count == 0) return;

        using var scope = scopes.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ModDbContext>();
        var sources = await SourcesAsync(database, token).ConfigureAwait(false);
        var now = time.GetUtcNow().UtcDateTime;
        var refresh = now - _refreshed >= Refresh;
        // A connection that opened since the last build has been sent nothing yet; the others only when what the rows are read from
        // moved, or a send failed (then _sources was cleared).
        bool fresh;
        lock (_sent) fresh = open.Any(socket => !_sent.ContainsKey(socket.Connection));
        if (sources == _sources && !refresh && !fresh) return;
        if (refresh) _refreshed = now;

        var failed = false;
        foreach (var group in open.GroupBy(socket => socket.UserId))
        {
            if (users.GetUserById(group.Key) is not { } user || user.HasPermission(PermissionKind.IsDisabled)) continue;
            try
            {
                failed |= !await PushAsync(scope, user, group.Select(socket => socket.Connection).ToArray(), refresh, token).ConfigureAwait(false);
            }
            // One user's failure does not stop the others; that user is sent again next cycle.
            catch (Exception error) when (error is not OutOfMemoryException && !(error is OperationCanceledException && token.IsCancellationRequested))
            {
                failed = true;
                logger.LogWarning("JellyfinMod could not push the download queue to {User}; it tries again at the next push: {Error}", user.Username, error.Message);
            }
        }

        // Only a cycle that reached everyone it meant to settles the sources; otherwise the next one builds again.
        _sources = failed ? null : sources;
    }

    /// <summary>Builds the user's queue and sends it to each of their connections it differs for; false when a send failed.</summary>
    private async Task<bool> PushAsync(IServiceScope scope, User user, IReadOnlyList<IWebSocketConnection> connections, bool refresh,
        CancellationToken token)
    {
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

        var delivered = true;
        foreach (var connection in connections)
        {
            Sent last;
            bool known;
            lock (_sent) known = _sent.TryGetValue(connection, out last);
            // Never sent: the queue as it is now, a private one too, so a page that read the rows before the queue turned private
            // learns it from its first push (Astra re-review of the web, P1 3). Sent before: a change goes out at once, a seeding
            // copy's counters that moved only with a refresh.
            if (known && last.Compare == compare && !(refresh && last.Counters != counters)) continue;

            var data = new Dictionary<string, string> { ["ItemId"] = NoItem, ["Progress"] = "100", [QueueKey] = json };
            try
            {
                using var bounded = CancellationTokenSource.CreateLinkedTokenSource(token);
                bounded.CancelAfter(SendTimeout);
                await connection.SendAsync(new OutboundWebSocketMessage<Dictionary<string, string>>
                {
                    MessageType = SessionMessageType.RefreshProgress, Data = data, MessageId = Guid.NewGuid()
                }, bounded.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OutOfMemoryException && !(error is OperationCanceledException && token.IsCancellationRequested))
            {
                // What this connection was last sent stays as it was, so the next cycle sends this state again.
                delivered = false;
                logger.LogDebug("JellyfinMod could not send the download queue to a connection of {User}: {Error}", user.Username, error.Message);
                continue;
            }

            // Recorded only once the send succeeded.
            lock (_sent) _sent[connection] = new(compare, counters);
            var count = Interlocked.Increment(ref _pushes);
            logger.LogDebug("Pushed the download queue to {User}: {Rows} rows, {Bytes} bytes (push {Count})", user.Username,
                result?.Items.Count ?? 0, json.Length, count);
        }

        return delivered;
    }

    /// <summary>
    /// What the rows are read from, as one string: every queued, open or failed operation's state and last change, what each
    /// seeding copy's row shows apart from its counters, the queue settings, and what each client's latest read shows. Cheap: no
    /// client call and no row.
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
        var seededImports = new List<Guid>();
        // A seeding copy by what its row shows, not by its last change (Astra re-review, P2 8): the seed release records the ratio and
        // seeding time at every client read, which changes nothing a row shows but the counters, sent with Refresh. Its goals and what
        // it waits for are read as the row reads them, from the client's latest read where there is one.
        foreach (var seed in await database.SeedReleaseOperations.AsNoTracking().Where(seed => SeedReleaseStates.Open.Contains(seed.State))
                     .Select(seed => new
                     {
                         seed.Id, seed.State, seed.Reason, seed.GoalRatio, seed.GoalSeconds, seed.GoalMetAt, seed.DownloadClientId, seed.InfoHash,
                         seed.ImportOperationId, seed.IndexerRatio, seed.IndexerSeconds
                     })
                     .OrderBy(seed => seed.Id).ToListAsync(token).ConfigureAwait(false))
        {
            seededImports.Add(seed.ImportOperationId);
            var torrent = snapshots.Latest(seed.DownloadClientId)?.Find(seed.InfoHash);
            var goal = torrent is null ? null : SeedReleaseService.Evaluate(torrent, seed.IndexerRatio, seed.IndexerSeconds, settings);
            text.Append(seed.Id).Append(seed.State).Append(',').Append(seed.Reason).Append(',').Append(goal?.Ratio ?? seed.GoalRatio).Append(',')
                .Append(goal?.Seconds ?? seed.GoalSeconds).Append(',').Append(seed.GoalMetAt?.Ticks).Append(',')
                .AppendJoin('+', goal?.WaitingFor ?? []).Append(';');
        }
        text.Append('|');
        foreach (var operation in await database.ImportOperations.AsNoTracking()
                     .Where(operation => ImportStates.Open.Contains(operation.State) || operation.State == ImportStates.Failed || seededImports.Contains(operation.Id))
                     .Select(operation => new { operation.Id, operation.State, operation.UpdatedAt, operation.DownloadClientId })
                     .OrderBy(operation => operation.Id).ToListAsync(token).ConfigureAwait(false))
            text.Append(operation.Id).Append(operation.State).Append(operation.UpdatedAt.Ticks).Append(';');
        text.Append('|');
        foreach (var clientId in await database.AcquisitionDownloadClients.AsNoTracking().Select(client => client.Id).OrderBy(id => id)
                     .ToListAsync(token).ConfigureAwait(false))
            text.Append(clientId).Append(Fingerprint(snapshots.Latest(clientId))).Append(';');
        return text.ToString();
    }

    /// <summary>
    /// What the rows show from a client read, without its time and a seeding copy's counters (Astra review, finding 7): the import
    /// monitor reads the client every two seconds while a download runs, and a read that changed nothing a row shows builds no queue.
    /// The counters go out with <see cref="Refresh"/>, as before.
    /// </summary>
    private string Fingerprint(ClientSnapshot? snapshot)
    {
        if (snapshot is null) return string.Empty;
        // Every torrent's files are walked once per client read, not at every look.
        if (_fingerprints.TryGetValue(snapshot.ClientId, out var known) && ReferenceEquals(known.Snapshot, snapshot)) return known.Text;
        var text = new StringBuilder().Append(snapshot.Reachable).Append(snapshot.Reason).Append(':');
        foreach (var torrent in snapshot.Torrents.Values.OrderBy(torrent => torrent.InfoHash, StringComparer.Ordinal))
        {
            text.Append(torrent.InfoHash).Append(',').Append(torrent.PercentDone).Append(',').Append(torrent.SizeWhenDone).Append(',')
                .Append(torrent.LeftUntilDone).Append(',').Append(torrent.RateDownload).Append(',').Append(torrent.EtaSeconds).Append(',')
                .Append(torrent.Status).Append(',').Append(torrent.IsFinished).Append(',').Append(torrent.HasClientError).Append(',')
                .Append(torrent.QueuePosition);
            foreach (var file in torrent.Files) text.Append(',').Append(file.BytesCompleted);
            text.Append(';');
        }

        var result = text.ToString();
        _fingerprints[snapshot.ClientId] = (snapshot, result);
        return result;
    }

    // What the last read of each client shows, for that read (only the loop uses it).
    private readonly Dictionary<Guid, (ClientSnapshot Snapshot, string Text)> _fingerprints = new();

    /// <summary>
    /// The queue without the read times and the disk's free space, which change on every read, and unless <paramref name="counters"/> without a seeding
    /// copy's ratio and seeding time, which change on every client read while it seeds.
    /// </summary>
    private static QueueResultDto ComparisonForm(QueueResultDto result, bool counters) => result with
    {
        GeneratedAt = default,
        Disk = null,
        ClientStatus = result.ClientStatus with { CheckedAt = null },
        Items = result.Items.Select(row => row with
        {
            ObservedAt = null,
            Seeding = row.Seeding is null || counters ? row.Seeding : row.Seeding with { Ratio = null, SeedingSeconds = null }
        }).ToArray()
    };

    private readonly record struct Sent(string Compare, string Counters);
}

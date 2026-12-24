using Jellyfin.Database.Implementations.Entities;
using JellyfinMod.Api.Contracts;
using JellyfinMod.Data;
using JellyfinMod.Services.Acquisition;
using MediaBrowser.Controller.Library;
using Microsoft.EntityFrameworkCore;

namespace JellyfinMod.Services.Import;

/// <summary>
/// Builds the download queue one user may see (P5.I7), for <c>GET /JellyfinMod/Queue</c> and for the queue pushed over the
/// websocket (P5.FU12), so both apply the same visibility: library access, each episode's own access, a pack only when every
/// episode it claimed is readable, and the administrator-only queue setting. One instance answers for one request or one push.
/// </summary>
public sealed class QueueReader(
    ModDbContext database,
    LibraryAccess access,
    ImportService imports,
    ImportMonitor monitor,
    UnixFileInspector files,
    TimeProvider time,
    JellyfinMod.Services.Automation.AutomationStatusService? automation = null,
    DiskSpaceReader? disk = null)
{
    // The verdicts this instance has already reached, per user: the title's own check reads Jellyfin's library, and a pack
    // asked it again for every episode it claimed (about 25 library queries for staging's four rows, P5.FU10).
    private readonly Dictionary<(Guid User, Guid Entry), bool> _entryReadable = [];
    // The episodes of each series already listed, per user, for LibraryAccess.CanReadEpisode.
    private readonly Dictionary<Guid, Dictionary<Guid, HashSet<Guid>>> _seriesEpisodes = [];

    /// <summary>
    /// The queue <paramref name="user"/> may see, or null when the administrator keeps it private and the user is not one.
    /// <paramref name="freshness"/> is how old the shared client snapshot may be.
    /// </summary>
    public async Task<QueueResultDto?> ReadAsync(User user, bool administrator, string[]? states, Guid? entryId, TimeSpan freshness,
        CancellationToken cancellationToken)
    {
        var settings = await AcquisitionConfiguration.GetSettingsAsync(database, cancellationToken).ConfigureAwait(false);
        if (!administrator && !settings.QueueVisibleToUsers) return null;

        // Grabs not handed to the client yet (held, being sent, unconfirmed) are queued rows too (P4.FU10). They are read before
        // the imports: a grab accepted between the two reads then shows as both (its held row is dropped below), never as neither.
        var held = await database.GrabOperations.AsNoTracking()
            .Where(grab => grab.ActiveTarget != null && GrabStates.Unresolved.Contains(grab.State) &&
                !database.ImportOperations.Any(operation => operation.GrabId == grab.Id))
            .OrderBy(grab => grab.CreatedAt).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (entryId is { } heldEntry) held = held.Where(grab => grab.EntryId == heldEntry).ToList();

        var seeds = await database.SeedReleaseOperations.AsNoTracking()
            .Where(seed => SeedReleaseStates.Open.Contains(seed.State)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var seedImportIds = seeds.Select(seed => seed.ImportOperationId).ToHashSet();
        // Failed operations stay listed until retried or removed, so an administrator can act on them.
        var operations = await database.ImportOperations.AsNoTracking()
            .Where(operation => ImportStates.Open.Contains(operation.State) || seedImportIds.Contains(operation.Id) ||
                operation.State == ImportStates.Failed && !database.ImportOperations.Any(retry => retry.RetryOfId == operation.Id))
            .OrderBy(operation => operation.CreatedAt).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (entryId is { } onlyEntry) operations = operations.Where(operation => operation.EntryId == onlyEntry).ToList();

        var clientStatus = new QueueClientStatusDto(true, null, null);
        var clientSnapshots = new Dictionary<Guid, ClientSnapshot>();
        foreach (var clientId in operations.Select(operation => operation.DownloadClientId).Distinct())
        {
            // One shared read per freshness window, whoever asks (P5.I7 polling cost).
            var snapshot = await imports.SnapshotAsync(clientId, freshness, cancellationToken).ConfigureAwait(false);
            clientSnapshots[clientId] = snapshot;
            if (!snapshot.Reachable || clientStatus.CheckedAt is null)
                clientStatus = new QueueClientStatusDto(snapshot.Reachable, QueueReadModel.Utc(snapshot.CheckedAt),
                    snapshot.Reachable ? null : snapshot.Reason ?? ImportReasons.ClientUnreachable);
        }

        // A download this read finds complete is imported now, not at the monitor's next poll (P4.FU11); the read is the one the
        // pages poll anyway, so this costs the client nothing more than the monitor's own tick.
        if (settings.ImportEnabled && operations.Any(operation => operation.State == ImportStates.Waiting &&
                clientSnapshots[operation.DownloadClientId].Find(operation.InfoHash) is { Complete: true }))
            monitor.Wake();

        var entries = await LoadEntriesAsync(operations, cancellationToken).ConfigureAwait(false);
        var episodes = await LoadEpisodesAsync(operations, cancellationToken).ConfigureAwait(false);
        var clients = await database.AcquisitionDownloadClients.AsNoTracking().ToDictionaryAsync(client => client.Id, cancellationToken)
            .ConfigureAwait(false);
        var rows = new List<QueueRowDto>();
        // A pack is one row (season and series packs, 2026-10-08): its first listed import stands for the torrent, and the row
        // lists every claimed episode's own state. It is shown only to a user who may see every one of them.
        var grabIds = operations.Select(operation => operation.GrabId).Distinct().ToArray();
        // Every row's grab: a pack's for its one row, and each row's parsed release and indexer (P1.FU20).
        var grabs = await database.GrabOperations.AsNoTracking().Where(grab => grabIds.Contains(grab.Id))
            .ToDictionaryAsync(grab => grab.Id, cancellationToken).ConfigureAwait(false);
        var packs = grabs.Values.Where(grab => grab.Scope == "season" || grab.Scope == "series").ToDictionary(grab => grab.Id);
        var packChildren = packs.Count == 0 ? [] : await database.ImportOperations.AsNoTracking()
            .Where(operation => packs.Keys.Contains(operation.GrabId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var packClaims = packs.Count == 0 ? [] : await database.GrabClaims.AsNoTracking().Where(claim => packs.Keys.Contains(claim.GrabId))
            .Join(database.Episodes.AsNoTracking(), claim => claim.EpisodeId, value => value.Id, (claim, value) => new { claim.GrabId, claim.Held, Episode = value })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var packsShown = new HashSet<Guid>();
        // The downloads this user may see, whatever states were asked for.
        var visible = new HashSet<Guid>();
        foreach (var operation in operations)
        {
            var entry = operation.EntryId is { } id ? entries.GetValueOrDefault(id) : null;
            var episode = operation.EpisodeId is { } episodeId ? episodes.GetValueOrDefault(episodeId) : null;
            if (packs.TryGetValue(operation.GrabId, out var pack))
            {
                if (!packsShown.Add(pack.Id)) continue;
                var claimed = packClaims.Where(claim => claim.GrabId == pack.Id).Select(claim => claim.Episode)
                    .OrderBy(value => value.SeasonNumber).ThenBy(value => value.EpisodeNumber).ToArray();
                if (!CanSee(user, administrator, entry, null) || claimed.Any(value => !CanSee(user, administrator, entry, value))) continue;
                visible.Add(pack.Id);
                // The row stands for the pack as a whole (Codex review of the pack plugin, finding 9): an episode still
                // downloading first, then one importing, then a failed one, and only then a seeding one, so the row's state and
                // its Retry match what the pack still needs. Downloading comes before importing (P4.FU12): a pack episode imports
                // as soon as its own file is in, so the row would otherwise say importing and then downloading again.
                var representative = operations.Where(value => value.GrabId == pack.Id)
                    .OrderBy(value => value.State == ImportStates.Waiting ? 0 : value.State == ImportStates.Blocked ? 2
                        : ImportStates.Open.Contains(value.State) ? 1 : value.State == ImportStates.Failed ? 3 : 4)
                    .ThenBy(value => value.CreatedAt).ThenBy(value => value.Id).First();
                var packSeed = representative.State == ImportStates.Completed
                    ? seeds.FirstOrDefault(value => value.ImportOperationId == representative.Id) ?? seeds.FirstOrDefault(value => value.GrabId == pack.Id)
                    : null;
                var packRow = QueueReadModel.Row(representative, packSeed, entry, null,
                    clients.GetValueOrDefault(representative.DownloadClientId), clientSnapshots.GetValueOrDefault(representative.DownloadClientId),
                    settings, administrator, packSeed is not null && LibraryLinkPresent(packSeed)) with { Episode = null };
                if (states is { Length: > 0 } && !states.Contains(packRow.State, StringComparer.Ordinal)) continue;
                rows.Add(packRow with
                {
                    Pack = QueueReadModel.Pack(pack, claimed, packChildren, clientSnapshots.GetValueOrDefault(representative.DownloadClientId),
                        packClaims.Where(claim => claim.GrabId == pack.Id && claim.Held).Select(claim => claim.Episode.Id).ToHashSet()),
                    Parsed = QueueReadModel.Parsed(pack),
                    IndexerName = pack.IndexerName,
                    Mode = pack.Mode
                });
                continue;
            }

            if (!CanSee(user, administrator, entry, episode)) continue;
            visible.Add(operation.GrabId);
            var seed = seeds.FirstOrDefault(value => value.ImportOperationId == operation.Id);
            var row = QueueReadModel.Row(operation, seed, entry, episode, clients.GetValueOrDefault(operation.DownloadClientId),
                clientSnapshots.GetValueOrDefault(operation.DownloadClientId), settings, administrator,
                seed is not null && LibraryLinkPresent(seed));
            if (states is { Length: > 0 } && !states.Contains(row.State, StringComparer.Ordinal)) continue;
            var grab = grabs.GetValueOrDefault(operation.GrabId);
            rows.Add(grab is null ? row : row with
            {
                Parsed = QueueReadModel.Parsed(grab), IndexerName = grab.IndexerName, Mode = grab.Mode, Replaces = QueueReadModel.Replaces(grab)
            });
        }

        // Whether Remove may delete what the download fetched, by the removal's own test (queue Remove dialog, 2026-10-29).
        if (administrator) rows = await WithDeleteFlagsAsync(rows, operations, cancellationToken).ConfigureAwait(false);

        held = held.Where(grab => !grabs.ContainsKey(grab.Id)).ToList();
        if (held.Count > 0)
        {
            var heldRows = await HeldRowsAsync(held, user, administrator, clients, cancellationToken).ConfigureAwait(false);
            visible.UnionWith(heldRows.Select(row => row.GrabId));
            if (states is not { Length: > 0 } || states.Contains("queued", StringComparer.Ordinal)) rows.AddRange(heldRows);
        }

        return new QueueResultDto(rows, rows.Count, time.GetUtcNow().UtcDateTime, clientStatus, settings.ImportEnabled,
            settings.SeedReleaseEnabled)
        {
            Automation = automation is null ? null : await automation.BannerAsync(cancellationToken).ConfigureAwait(false),
            // An administrator's figures are the whole disk's, which what fits is decided with; another user's name only their libraries
            // and count only the downloads they see (Astra review of disk space, P2 8).
            Disk = disk is null || entryId is not null ? null : (await (administrator ? disk.ReadAsync(cancellationToken)
                : disk.ReadAsync(cancellationToken, id => access.CanUseLibrary(user, id), visible)).ConfigureAwait(false))?.Space
        };
    }

    /// <summary>Whether the user may see a row of this title and episode: the one visibility rule of every queue endpoint.</summary>
    public bool CanSee(User user, bool administrator, Entry? entry, Episode? episode)
    {
        // A detached row (its entry was removed) is visible to administrators only.
        if (entry is null) return administrator;
        if (!_entryReadable.TryGetValue((user.Id, entry.Id), out var readable))
            _entryReadable[(user.Id, entry.Id)] = readable = access.CanRead(user, entry);
        if (!readable) return false;
        if (episode is null) return true;
        if (!_seriesEpisodes.TryGetValue(user.Id, out var listed)) _seriesEpisodes[user.Id] = listed = [];
        return access.CanReadEpisode(user, episode, listed);
    }

    /// <summary>Whether the user may see an import's title and episode.</summary>
    public async Task<bool> CanSeeAsync(User user, bool administrator, ImportOperation operation, CancellationToken cancellationToken)
    {
        var entry = operation.EntryId is { } entryId
            ? await database.Entries.AsNoTracking().SingleOrDefaultAsync(value => value.Id == entryId, cancellationToken).ConfigureAwait(false)
            : null;
        var episode = operation.EpisodeId is { } episodeId
            ? await database.Episodes.AsNoTracking().SingleOrDefaultAsync(value => value.Id == episodeId, cancellationToken).ConfigureAwait(false)
            : null;
        return CanSee(user, administrator, entry, episode);
    }

    /// <summary>Whether the user may see the pack's title and every episode it claimed, as the queue lists it.</summary>
    public async Task<bool> CanSeePackAsync(User user, bool administrator, GrabOperation grab, CancellationToken cancellationToken)
    {
        var entry = grab.EntryId is { } entryId
            ? await database.Entries.AsNoTracking().SingleOrDefaultAsync(value => value.Id == entryId, cancellationToken).ConfigureAwait(false)
            : null;
        if (!CanSee(user, administrator, entry, null)) return false;
        var claimed = await database.GrabClaims.AsNoTracking().Where(claim => claim.GrabId == grab.Id)
            .Join(database.Episodes.AsNoTracking(), claim => claim.EpisodeId, value => value.Id, (_, value) => value)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return claimed.All(value => CanSee(user, administrator, entry, value));
    }

    /// <summary>Whether the seeding copy's library link is still the file it seeds.</summary>
    public bool LibraryLinkPresent(SeedReleaseOperation seed) =>
        files.TryInspect(seed.LibraryPath, out var file) && file.PhysicalIdentity == seed.SeedingPhysicalIdentity;

    private static readonly string[] LinkedStates = [ImportStates.Linking, ImportStates.Linked, ImportStates.Scanning, ImportStates.Completed];

    /// <summary>
    /// The imports' half of the test whether any file of a download may be in a library, for a removal and for a queue read
    /// alike: an import that linked, bound or reached a linking state, or whose recorded destination is there (the destination
    /// is recorded before the link is made, so a link that failed leaves it with nothing at that path; any file there, the
    /// download's or not, or a path that cannot be read, counts; user, 2026-10-29).
    /// </summary>
    public static bool Imported(IEnumerable<ImportOperation> related, UnixFileInspector files) =>
        related.Any(value => value.LinkedAt != null || value.BindingId != null || LinkedStates.Contains(value.State) ||
            value.DestinationPath is { } destination && files.Probe(destination) != PathPresence.Absent);

    /// <summary>
    /// The queued rows of grabs the client has not accepted yet (P4.FU10), with the visibility of the rows they become: a title
    /// and episode the user may read, and for a pack every episode it claimed.
    /// </summary>
    private async Task<List<QueueRowDto>> HeldRowsAsync(IReadOnlyList<GrabOperation> held, User user, bool administrator,
        IReadOnlyDictionary<Guid, AcquisitionDownloadClient> clients, CancellationToken cancellationToken)
    {
        var entryIds = held.Where(grab => grab.EntryId.HasValue).Select(grab => grab.EntryId!.Value).Distinct().ToArray();
        var entries = await database.Entries.AsNoTracking().Where(entry => entryIds.Contains(entry.Id))
            .ToDictionaryAsync(entry => entry.Id, cancellationToken).ConfigureAwait(false);
        var heldIds = held.Select(grab => grab.Id).ToArray();
        var claims = await database.GrabClaims.AsNoTracking().Where(claim => heldIds.Contains(claim.GrabId))
            .Join(database.Episodes.AsNoTracking(), claim => claim.EpisodeId, value => value.Id, (claim, value) => new { claim.GrabId, claim.Held, Episode = value })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<QueueRowDto>();
        foreach (var grab in held)
        {
            var entry = grab.EntryId is { } id ? entries.GetValueOrDefault(id) : null;
            var claimed = claims.Where(claim => claim.GrabId == grab.Id).Select(claim => claim.Episode)
                .OrderBy(value => value.SeasonNumber).ThenBy(value => value.EpisodeNumber).ToArray();
            var episode = grab.EpisodeId is { } episodeId ? claimed.FirstOrDefault(value => value.Id == episodeId) : null;
            if (!CanSee(user, administrator, entry, episode) || claimed.Any(value => !CanSee(user, administrator, entry, value))) continue;
            rows.Add(QueueReadModel.Held(grab, entry, episode, claimed, clients.GetValueOrDefault(grab.DownloadClientId), administrator,
                claims.Where(claim => claim.GrabId == grab.Id && claim.Held).Select(claim => claim.Episode.Id).ToHashSet()));
        }

        return rows;
    }

    private async Task<Dictionary<Guid, Entry>> LoadEntriesAsync(IEnumerable<ImportOperation> operations, CancellationToken cancellationToken)
    {
        var ids = operations.Where(operation => operation.EntryId.HasValue).Select(operation => operation.EntryId!.Value).Distinct().ToArray();
        return await database.Entries.AsNoTracking().Where(entry => ids.Contains(entry.Id)).ToDictionaryAsync(entry => entry.Id, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<Dictionary<Guid, Episode>> LoadEpisodesAsync(IEnumerable<ImportOperation> operations, CancellationToken cancellationToken)
    {
        var ids = operations.Where(operation => operation.EpisodeId.HasValue).Select(operation => operation.EpisodeId!.Value).Distinct().ToArray();
        return await database.Episodes.AsNoTracking().Where(episode => ids.Contains(episode.Id)).ToDictionaryAsync(episode => episode.Id, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Sets each administrator row's <c>canDeleteFiles</c> by the removal's own test, read for all rows at once: a held grab (no
    /// import yet) keeps null.
    /// </summary>
    private async Task<List<QueueRowDto>> WithDeleteFlagsAsync(List<QueueRowDto> rows, IReadOnlyCollection<ImportOperation> operations,
        CancellationToken cancellationToken)
    {
        var byId = operations.ToDictionary(operation => operation.Id);
        var shown = rows.Where(row => byId.ContainsKey(row.Id)).Select(row => byId[row.Id]).ToList();
        if (shown.Count == 0) return rows;
        var grabIds = shown.Select(operation => operation.GrabId).Distinct().ToArray();
        var hashes = shown.Select(operation => operation.InfoHash).Distinct().ToArray();
        var related = await database.ImportOperations.AsNoTracking()
            .Where(value => grabIds.Contains(value.GrabId) || hashes.Contains(value.InfoHash)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var seeded = await database.SeedReleaseOperations.AsNoTracking()
            .Where(value => grabIds.Contains(value.GrabId) || hashes.Contains(value.InfoHash)).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(row =>
        {
            if (!byId.TryGetValue(row.Id, out var operation)) return row;
            return row with
            {
                CanDeleteFiles = !DownloadRemoval.LibraryUses(
                    related.Where(value => value.GrabId == operation.GrabId ||
                        value.InfoHash == operation.InfoHash && value.DownloadClientId == operation.DownloadClientId),
                    seeded.Where(value => value.GrabId == operation.GrabId ||
                        value.InfoHash == operation.InfoHash && value.DownloadClientId == operation.DownloadClientId).ToArray(), files)
            };
        }).ToList();
    }
}

using JellyfinMod.Api.Contracts;
using JellyfinMod.Data;
using JellyfinMod.Services.Acquisition;
using JellyfinMod.Services.Import;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.EntityFrameworkCore;

namespace JellyfinMod.Services;

/// <summary>
/// Reads how full the disk that downloads land on is (disk space): one <c>statvfs</c> and what the queue still has to fetch. The
/// disk is the one that holds the download client's folder, which the movie and TV libraries share so that an import can
/// hardlink. Without a client, or when its folder or a library on its disk cannot be found (a mount that is gone), it is the fullest
/// library disk, marked as not the downloads' own (<see cref="DiskSpaceDto.Downloads"/>): figures to show, never to decide with.
/// </summary>
public sealed class DiskSpaceReader(ModDbContext database, ILibraryManager library, UnixFileInspector files, ClientSnapshotCache snapshots)
{
    /// <summary>The disk and its filesystem device, as a file's physical identity starts with it.</summary>
    public sealed record Disk(string Device, DiskSpaceDto Space);

    /// <summary>
    /// Reads the disk, or null when no movie or TV library folder can be read. For a user who sees part of the queue, only the libraries
    /// <paramref name="sees"/> allows are named and only the downloads in <paramref name="grabs"/> are counted.
    /// </summary>
    public async Task<Disk?> ReadAsync(CancellationToken cancellationToken, Func<Guid, bool>? sees = null, IReadOnlySet<Guid>? grabs = null)
    {
        var folders = new List<(string? Library, string Device, long Free, long Total)>();
        foreach (var folder in library.GetVirtualFolders() ?? [])
        {
            if (folder.CollectionType is not (CollectionTypeOptions.movies or CollectionTypeOptions.tvshows)) continue;
            foreach (var location in folder.Locations ?? [])
                if (files.TryGetDirectoryDevice(location, out _, out var device) && files.TryGetFreeSpace(location, out var free, out var total))
                    folders.Add((sees is null || Guid.TryParse(folder.ItemId, out var id) && sees(id) ? folder.Name : null, device, (long)free,
                        (long)total));
        }

        if (folders.Count == 0) return null;
        var settings = await AcquisitionConfiguration.GetSettingsAsync(database, cancellationToken).ConfigureAwait(false);
        var downloads = settings.DownloadClientId is { } clientId
            ? await database.AcquisitionDownloadClients.AsNoTracking().Where(client => client.Id == clientId)
                .Select(client => client.LocalDirectory).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false)
            : null;
        var known = downloads is not null && files.TryGetDirectoryDevice(downloads, out _, out var downloadDevice)
            ? folders.FindIndex(folder => folder.Device == downloadDevice) : -1;
        var disk = known >= 0 ? folders[known] : folders.MinBy(folder => folder.Free);
        return new Disk(disk.Device, new DiskSpaceDto(disk.Total, disk.Free, await ToDownloadAsync(grabs, cancellationToken).ConfigureAwait(false),
            folders.Where(folder => folder.Device == disk.Device).Select(folder => folder.Library).OfType<string>().Distinct(StringComparer.Ordinal)
                .ToArray(), known >= 0));
    }

    /// <summary>Every disk that holds a movie or TV library, once each, in the libraries' order.</summary>
    public async Task<IReadOnlyList<LibraryDiskDto>> DisksAsync(CancellationToken cancellationToken)
    {
        var settings = await AcquisitionConfiguration.GetSettingsAsync(database, cancellationToken).ConfigureAwait(false);
        var folders = new List<(string Library, string Location, string Device, ulong Free, ulong Total)>();
        foreach (var folder in library.GetVirtualFolders() ?? [])
        {
            if (folder.CollectionType is not (CollectionTypeOptions.movies or CollectionTypeOptions.tvshows)) continue;
            foreach (var location in folder.Locations ?? [])
                if (files.TryGetDirectoryDevice(location, out _, out var device) && files.TryGetFreeSpace(location, out var free, out var total))
                    folders.Add((folder.Name, location, device, free, total));
        }

        return folders.GroupBy(folder => folder.Device).Select(disk =>
        {
            var one = disk.First();
            // The highest folder still on the same disk is where it is mounted.
            var mount = Path.GetFullPath(one.Location);
            while (Path.GetDirectoryName(mount) is { } parent && files.TryGetDirectoryDevice(parent, out _, out var above) && above == one.Device) mount = parent;
            return new LibraryDiskDto(mount, (long)one.Total, (long)one.Free, one.Free < Automation.AutomationStatusService.FloorOf(settings, one.Total),
                disk.Select(folder => folder.Library).Distinct(StringComparer.Ordinal).ToArray());
        }).ToArray();
    }

    /// <summary>
    /// What the queue still has to fetch, each grab once: the rest of its torrent by the latest client read (none is made here), or its
    /// size less what its import last saw while no read says how large the torrent is (a grab just accepted, a magnet without its
    /// metadata). A pack whose episodes are all in the library may still fetch other files (Codex review 2026-12-23, P2 6): it is counted by
    /// its torrent, or by the last its imports saw of it while the client has not answered since the start. One statement, so a grab that gets its import meanwhile is neither missed nor counted twice (Astra review, P2 6).
    /// </summary>
    private async Task<long> ToDownloadAsync(IReadOnlySet<Guid>? only, CancellationToken cancellationToken)
    {
        // A pack has an import per episode and one torrent.
        var fetching = database.ImportOperations.Where(operation => ImportStates.Open.Contains(operation.State) && operation.CompletedDownloadAt == null);
        var grabs = await database.GrabOperations.AsNoTracking()
            .Where(grab => fetching.Any(operation => operation.GrabId == grab.Id) || grab.ActiveTarget != null &&
                GrabStates.Active.Contains(grab.State) &&
                !database.ImportOperations.Any(operation => operation.GrabId == grab.Id) ||
                database.ImportOperations.Any(operation => operation.GrabId == grab.Id && ImportStates.Open.Contains(operation.State)) ||
                database.SeedReleaseOperations.Any(seed => seed.GrabId == grab.Id && SeedReleaseStates.Open.Contains(seed.State)))
            .Select(grab => new
            {
                grab.Id, grab.Size, Fetching = fetching.Any(operation => operation.GrabId == grab.Id),
                Torrent = database.ImportOperations.Where(operation => operation.GrabId == grab.Id).OrderByDescending(operation => operation.ObservedAt)
                    .Select(operation => new { operation.DownloadClientId, operation.InfoHash, operation.SizeBytes, operation.DownloadedBytes }).FirstOrDefault()
            }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return grabs.Where(grab => only?.Contains(grab.Id) != false).Sum(grab =>
            grab.Torrent is { } tracked && snapshots.Latest(tracked.DownloadClientId)?.Find(tracked.InfoHash) is { SizeWhenDone: > 0 } torrent
                ? torrent.LeftUntilDone
                : grab.Torrent?.SizeBytes is > 0 and var size ? Math.Max(0, size - (grab.Torrent.DownloadedBytes ?? 0))
                // Never observed: an import that finished always was, so only one still to come needs its release's size.
                : grab.Fetching || grab.Torrent is null ? grab.Size ?? 0 : 0);
    }
}

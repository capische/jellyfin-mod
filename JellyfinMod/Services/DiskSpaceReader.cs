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
/// hardlink; without a client, or when no library is on its disk, the fullest library disk.
/// </summary>
public sealed class DiskSpaceReader(ModDbContext database, ILibraryManager library, UnixFileInspector files, ClientSnapshotCache snapshots)
{
    /// <summary>The disk and its filesystem device, as a file's physical identity starts with it.</summary>
    public sealed record Disk(string Device, DiskSpaceDto Space);

    /// <summary>Reads the disk, or null when no movie or TV library folder can be read.</summary>
    public async Task<Disk?> ReadAsync(CancellationToken cancellationToken)
    {
        var folders = new List<(string Library, string Device, long Free, long Total)>();
        foreach (var folder in library.GetVirtualFolders() ?? [])
        {
            if (folder.CollectionType is not (CollectionTypeOptions.movies or CollectionTypeOptions.tvshows)) continue;
            foreach (var location in folder.Locations ?? [])
                if (files.TryGetDirectoryDevice(location, out _, out var device) && files.TryGetFreeSpace(location, out var free, out var total))
                    folders.Add((folder.Name, device, (long)free, (long)total));
        }

        if (folders.Count == 0) return null;
        var settings = await AcquisitionConfiguration.GetSettingsAsync(database, cancellationToken).ConfigureAwait(false);
        var downloads = settings.DownloadClientId is { } clientId
            ? await database.AcquisitionDownloadClients.AsNoTracking().Where(client => client.Id == clientId)
                .Select(client => client.LocalDirectory).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false)
            : null;
        var disk = downloads is not null && files.TryGetDirectoryDevice(downloads, out _, out var downloadDevice) &&
            folders.Any(folder => folder.Device == downloadDevice)
                ? folders.First(folder => folder.Device == downloadDevice)
                : folders.MinBy(folder => folder.Free);
        return new Disk(disk.Device, new DiskSpaceDto(disk.Total, disk.Free, await ToDownloadAsync(cancellationToken).ConfigureAwait(false),
            folders.Where(folder => folder.Device == disk.Device).Select(folder => folder.Library).Distinct(StringComparer.Ordinal).ToArray()));
    }

    /// <summary>
    /// What the queue still has to fetch: the rest of each torrent that is not complete, by the latest client read (none is made
    /// here), and the whole of a grab the client does not have yet.
    /// </summary>
    private async Task<long> ToDownloadAsync(CancellationToken cancellationToken)
    {
        var open = await database.ImportOperations.AsNoTracking()
            .Where(operation => ImportStates.Open.Contains(operation.State) && operation.CompletedDownloadAt == null)
            .Select(operation => new { operation.GrabId, operation.DownloadClientId, operation.InfoHash, operation.SizeBytes, operation.DownloadedBytes })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var held = await database.GrabOperations.AsNoTracking()
            .Where(grab => grab.ActiveTarget != null && GrabStates.Unresolved.Contains(grab.State) &&
                !database.ImportOperations.Any(operation => operation.GrabId == grab.Id))
            .Select(grab => grab.Size).ToListAsync(cancellationToken).ConfigureAwait(false);
        // A pack has an import per episode and one torrent.
        return held.Sum(size => size ?? 0) + open.DistinctBy(operation => operation.GrabId).Sum(operation =>
            snapshots.Latest(operation.DownloadClientId)?.Find(operation.InfoHash) is { } torrent
                ? torrent.LeftUntilDone
                : Math.Max(0, (operation.SizeBytes ?? 0) - (operation.DownloadedBytes ?? 0)));
    }
}

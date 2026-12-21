using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace JellyfinMod.Services.Import;

/// <summary>How a library location relates to a path.</summary>
public enum ExposureRelation
{
    /// <summary>The location does not show the path.</summary>
    None,

    /// <summary>The path lies under the location's own canonical folder.</summary>
    SamePath,

    /// <summary>The location shows the path under another name: a bind mount of a folder above it, or another name for one.</summary>
    Alias,

    /// <summary>It could not be established; callers that delete treat it as shown.</summary>
    Unknown
}

/// <summary>One library location that shows a path.</summary>
/// <param name="LibraryId">The library, when its id reads as one.</param>
/// <param name="Location">The location as the library lists it.</param>
/// <param name="Relation">How it shows the path.</param>
public sealed record LibraryExposureHit(Guid? LibraryId, string Location, ExposureRelation Relation);

/// <summary>
/// Whether a library shows a directory entry, by more than its path (prod safety review 2, findings 4 and 5): canonical paths
/// resolve links but not bind mounts, so <c>/legacy-TV</c> and <c>/data/downloads/TV</c> can be one folder. A location shows a
/// path when the path lies under it by name, when the mount table places both on one device with the path's place inside the
/// location's (<see cref="MountExposure"/>), when a mount below the location shows it, or when a folder above the path is the
/// location's folder by device and inode.
/// Every library counts, whatever its type. Anything that cannot be read is <see cref="ExposureRelation.Unknown"/>.
/// </summary>
public static class LibraryExposure
{
    /// <summary>
    /// Every library location that shows <paramref name="canonicalPath"/>, or null when that cannot be established (the mount
    /// table, a folder on the path or a location could not be read).
    /// </summary>
    public static IReadOnlyList<LibraryExposureHit>? Find(ILibraryManager library, UnixFileInspector files, string canonicalPath)
    {
        var mounts = MountExposure.Read();
        if (mounts is null) return null;
        var hits = new List<LibraryExposureHit>();
        foreach (var folder in library.GetVirtualFolders() ?? [])
        {
            Guid? libraryId = Guid.TryParse(folder.ItemId, out var parsed) ? parsed : null;
            foreach (var location in folder.Locations ?? [])
            {
                var relation = Relate(files, mounts, canonicalPath, location);
                if (relation == ExposureRelation.Unknown) return null;
                if (relation != ExposureRelation.None) hits.Add(new(libraryId, location, relation));
            }
        }

        return hits;
    }

    /// <summary>Whether any library shows <paramref name="canonicalPath"/>; true also when that cannot be established.</summary>
    public static bool ShownByAnyLibrary(ILibraryManager library, UnixFileInspector files, string canonicalPath)
    {
        try
        {
            return Find(library, files, canonicalPath) is not { Count: 0 };
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return true;
        }
    }

    /// <summary>
    /// Whether a Jellyfin item's file, resolved through every link, is one of <paramref name="torrentFiles"/> (Codex round 3, P1 2;
    /// user, 2026-12-08): <c>/media/Legacy/Show -&gt; /downloads/…/Show</c> shows downloaded files that no location, mount or folder
    /// inode does. A file counts by canonical path or by inode (another name for it, a bind mount); an item that is a folder (a
    /// disc) counts when it holds one of them. True also when an item's file exists but cannot be read.
    /// </summary>
    public static bool ItemReaches(ILibraryManager library, UnixFileInspector files, IReadOnlyList<VerifiedTorrentFile> torrentFiles)
    {
        try
        {
            if (torrentFiles.Count == 0) return false;
            var paths = torrentFiles.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
            var identities = torrentFiles.Select(file => file.PhysicalIdentity).ToHashSet(StringComparer.Ordinal);
            foreach (var item in library.GetItemList(new InternalItemsQuery
                     {
                         IsFolder = false, IsVirtualItem = false, Recursive = true, IncludeAlternateVersions = true, IncludeOwnedItems = true
                     }))
            {
                if (item.Path is not { Length: > 0 } path || !Path.IsPathFullyQualified(path)) continue;
                // Resolved first, so an item that is itself a link (to a file anywhere) is judged by its target (Codex round 3 delta).
                if (!files.TryCanonicalize(path, out var resolved))
                {
                    // A path, or a link's target, that is not there shows nothing now; one that cannot be read may.
                    if (files.Probe(path) == PathPresence.Absent || IsDangling(path)) continue;
                    return true;
                }

                if (files.TryInspect(resolved, out var file))
                {
                    if (paths.Contains(file.CanonicalPath) || identities.Contains(file.PhysicalIdentity)) return true;
                    continue;
                }

                switch (files.Probe(resolved))
                {
                    case PathPresence.Absent:
                        continue;
                    case PathPresence.Present when Directory.Exists(resolved):
                        if (paths.Any(torrentFile => MediaStorageIdentity.Contains(resolved, torrentFile))) return true;
                        continue;
                    default:
                        return true;
                }
            }

            return false;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return true;
        }
    }

    /// <summary>
    /// Whether a Jellyfin item other than <paramref name="itemIds"/> shows the very directory entry at <paramref name="canonicalPath"/>
    /// (Astra review, finding 4): an item in any library whose path, resolved through every link, is that path (a file link under
    /// another name, a folder link above it), a folder item that holds it, or the same file name in the same folder by device and inode
    /// (a bind mount of a folder above it). Moving that entry away breaks such an item. Another name for the same inode in another
    /// folder (an independent hardlink) keeps its own entry and does not count. True also when an item's file exists but cannot be
    /// read, or the entry's folder cannot be.
    /// </summary>
    public static bool OtherItemShowsEntry(ILibraryManager library, UnixFileInspector files, string canonicalPath, IReadOnlySet<Guid> itemIds)
    {
        try
        {
            if (Path.GetDirectoryName(canonicalPath) is not { } folder || !files.TryGetDirectoryId(folder, out var folderId)) return true;
            var name = Path.GetFileName(canonicalPath);
            foreach (var item in library.GetItemList(new InternalItemsQuery
                     {
                         IsFolder = false, IsVirtualItem = false, Recursive = true, IncludeAlternateVersions = true, IncludeOwnedItems = true
                     }))
            {
                // The query's own filters, held here too: a series or season folder holds its episodes and shows no file itself.
                if (item.IsFolder || item.IsVirtualItem || itemIds.Contains(item.Id) || item.Path is not { Length: > 0 } path ||
                    !Path.IsPathFullyQualified(path)) continue;
                if (!files.TryCanonicalize(path, out var resolved))
                {
                    if (files.Probe(path) == PathPresence.Absent || IsDangling(path)) continue;
                    return true;
                }

                if (string.Equals(resolved, canonicalPath, StringComparison.Ordinal)) return true;
                switch (files.Probe(resolved))
                {
                    case PathPresence.Absent:
                        continue;
                    case PathPresence.Unknown:
                        return true;
                }

                if (Directory.Exists(resolved))
                {
                    if (MediaStorageIdentity.Contains(resolved, canonicalPath)) return true;
                    continue;
                }

                if (!string.Equals(Path.GetFileName(resolved), name, StringComparison.Ordinal)) continue;
                if (Path.GetDirectoryName(resolved) is not { } itemFolder || !files.TryGetDirectoryId(itemFolder, out var itemFolderId) ||
                    itemFolderId == folderId) return true;
            }

            return false;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return true;
        }
    }

    /// <summary>Whether a path is a link whose final target is not there (File.Exists is true for such a link on Linux).</summary>
    private static bool IsDangling(string path)
    {
        try
        {
            var link = new FileInfo(path);
            return link.LinkTarget is not null && link.ResolveLinkTarget(true) is { Exists: false };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// How the folder <paramref name="outerPath"/> (a library location as configured, or any folder) relates to
    /// <paramref name="innerCanonical"/>: whether the entry at that canonical path lies inside it under any name.
    /// </summary>
    public static ExposureRelation Relate(UnixFileInspector files, MountExposure mounts, string innerCanonical, string outerPath)
    {
        if (string.IsNullOrWhiteSpace(outerPath) || !Path.IsPathFullyQualified(innerCanonical)) return ExposureRelation.Unknown;
        switch (files.Probe(outerPath))
        {
            case PathPresence.Absent:
                // A location that is not there shows nothing now.
                return ExposureRelation.None;
            case PathPresence.Unknown:
                return ExposureRelation.Unknown;
        }

        if (!files.TryCanonicalize(outerPath, out var outer) || !files.TryGetDirectoryId(outer, out var outerId))
            return ExposureRelation.Unknown;
        if (MediaStorageIdentity.Contains(outer, innerCanonical)) return ExposureRelation.SamePath;
        if (mounts.Locate(innerCanonical) is not { } inner || mounts.Locate(outer) is not { } place) return ExposureRelation.Unknown;
        if (inner.Device == place.Device && MediaStorageIdentity.Contains(place.SourcePath, inner.SourcePath)) return ExposureRelation.Alias;
        // A mount below the location that shows the entry, or a part of it (a download folder bind-mounted into a library's tree).
        if (mounts.ExposesBelow(outer, inner.Device, inner.SourcePath)) return ExposureRelation.Alias;

        // A folder above the entry (or the entry itself, when it is a folder) that is the location's folder by device and inode.
        var current = innerCanonical;
        while (true)
        {
            switch (files.Probe(current))
            {
                case PathPresence.Present:
                    if (Directory.Exists(current))
                    {
                        if (!files.TryGetDirectoryId(current, out var id)) return ExposureRelation.Unknown;
                        if (id == outerId) return ExposureRelation.Alias;
                    }

                    break;
                case PathPresence.Unknown:
                    return ExposureRelation.Unknown;
            }

            if (current == "/" || Path.GetDirectoryName(current) is not { } parent) return ExposureRelation.None;
            current = parent;
        }
    }
}

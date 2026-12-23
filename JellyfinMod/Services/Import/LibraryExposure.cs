using JellyfinMod.Services.Placeholders;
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
    /// disc) counts when it holds one of them. True also when an item's file exists but cannot be read. An item whose own file is one of <paramref name="leaving"/>, by
    /// canonical path, does not count: those library files are about to be removed (ds.t31). Inside <see cref="ShareItemPaths"/> only the
    /// items that may show one of these files are read, live, as <see cref="OtherItemShowsEntry"/> reads them; another name for the same
    /// bytes in a folder of its own is no candidate there, so the caller has checked the files' link count first.
    /// </summary>
    public static bool ItemReaches(ILibraryManager library, UnixFileInspector files, IReadOnlyList<VerifiedTorrentFile> torrentFiles,
        IReadOnlySet<string>? leaving = null)
    {
        try
        {
            if (torrentFiles.Count == 0) return false;
            var paths = torrentFiles.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
            var identities = torrentFiles.Select(file => file.PhysicalIdentity).ToHashSet(StringComparer.Ordinal);
            var items = SharedPaths.Value is { Closed: false } shared
                ? shared.Candidates(library, files, torrentFiles.Select(file => file.Path).ToArray()).Select(item => item.Path)
                : library.GetItemList(FileItems()).Select(item => item.Path);
            foreach (var path in items)
            {
                if (path is not { Length: > 0 } || !Path.IsPathFullyQualified(path)) continue;
                // Resolved first, so an item that is itself a link (to a file anywhere) is judged by its target (Codex round 3 delta).
                if (!files.TryCanonicalize(path, out var resolved))
                {
                    // A path, or a link's target, that is not there shows nothing now; one that cannot be read may.
                    if (files.Probe(path) == PathPresence.Absent || IsDangling(path)) continue;
                    return true;
                }

                if (files.TryInspect(resolved, out var file))
                {
                    if (leaving?.Contains(file.CanonicalPath) != true &&
                        (paths.Contains(file.CanonicalPath) || identities.Contains(file.PhysicalIdentity))) return true;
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
    /// read, or the entry's folder cannot be. Inside <see cref="ShareItemPaths"/> the library is read once for the batch and each
    /// check reads live only the items that may show this entry (Astra re-review, P2 7).
    /// </summary>
    public static bool OtherItemShowsEntry(ILibraryManager library, UnixFileInspector files, string canonicalPath, IReadOnlySet<Guid> itemIds)
    {
        try
        {
            if (Path.GetDirectoryName(canonicalPath) is not { } folder || !files.TryGetDirectoryId(folder, out var folderId)) return true;
            var name = Path.GetFileName(canonicalPath);
            var items = SharedPaths.Value is { Closed: false } shared
                ? shared.Candidates(library, files, [canonicalPath])
                : library.GetItemList(FileItems()).Select(item => (item.Id, Path: Usable(item)));
            foreach (var (id, path) in items)
                if (path is not null && !itemIds.Contains(id) && Shows(files, path, canonicalPath, name, folderId)) return true;
            return false;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return true;
        }
    }

    /// <summary>
    /// Shares one reading of the library's item paths across the removals of a batch (a retention run, the replacements or upgrades
    /// of one tick) until disposed (Astra re-review, P2 7): every removal used to read every item and resolve its path. The first
    /// check reads them all; each later one reads only the library's item ids, adds the items that are new and drops those that are
    /// gone (an item's id is made from its path, so an item that keeps its id keeps its path), then reads live every item that may
    /// show the entry: one whose path is the entry or holds it, one with the entry's file name, one reached through a link, one
    /// whose file was not there or could not be read. A plain file of another name in a folder of its own cannot show the entry
    /// whatever happens to it, as long as no folder on its path is replaced by a link, which only someone else managing the disk
    /// could do.
    /// </summary>
    public static IDisposable ShareItemPaths()
    {
        var previous = SharedPaths.Value;
        if (previous is { Closed: false }) return new Restore(() => { });
        // A batch that ended is never adopted, by work it started that still carries it: its reading is closed with it.
        var paths = new ItemPaths();
        SharedPaths.Value = paths;
        return new Restore(() =>
        {
            paths.Closed = true;
            SharedPaths.Value = previous;
        });
    }

    private static readonly AsyncLocal<ItemPaths?> SharedPaths = new();

    private static InternalItemsQuery FileItems() => new()
    {
        IsFolder = false, IsVirtualItem = false, Recursive = true, IncludeAlternateVersions = true, IncludeOwnedItems = true
    };

    // The query's own filters, held here too: a series or season folder holds its episodes and shows no file itself.
    private static string? Usable(BaseItem item) =>
        item.IsFolder || item.IsVirtualItem || item.Path is not { Length: > 0 } path || !Path.IsPathFullyQualified(path) ? null : item.Path;

    /// <summary>Whether the item at <paramref name="path"/> shows the entry, read live.</summary>
    private static bool Shows(UnixFileInspector files, string path, string canonicalPath, string name, string folderId)
    {
        if (!files.TryCanonicalize(path, out var resolved)) return files.Probe(path) != PathPresence.Absent && !IsDangling(path);
        if (string.Equals(resolved, canonicalPath, StringComparison.Ordinal)) return true;
        switch (files.Probe(resolved))
        {
            case PathPresence.Absent:
                return false;
            case PathPresence.Unknown:
                return true;
        }

        if (Directory.Exists(resolved)) return MediaStorageIdentity.Contains(resolved, canonicalPath);
        if (!string.Equals(Path.GetFileName(resolved), name, StringComparison.Ordinal)) return false;
        return Path.GetDirectoryName(resolved) is not { } itemFolder || !files.TryGetDirectoryId(itemFolder, out var itemFolderId) ||
            itemFolderId == folderId;
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    /// <summary>The library's file items as one batch read them: the path and what it resolved to then.</summary>
    private sealed class ItemPaths
    {
        private readonly Lock _gate = new();
        private Dictionary<Guid, Seen>? _items;
        // The plugin's own placeholders (a movie's or an episode's, not virtual and with no file): listed by the id query but never
        // a file, so they are remembered and not read again for every check of the batch (Astra re-review 3, P2 6).
        private readonly HashSet<Guid> _placeholders = [];

        private volatile bool _closed;

        /// <summary>Gets or sets a value indicating whether the batch that made this reading has ended.</summary>
        public bool Closed
        {
            get => _closed;
            set => _closed = value;
        }

        /// <summary>The items a check of these entries must read live, every other one shown by its earlier reading not to show any.</summary>
        public List<(Guid Id, string? Path)> Candidates(ILibraryManager library, UnixFileInspector files, IReadOnlyList<string> canonicalPaths)
        {
            lock (_gate)
            {
                if (_items is null || !Refresh(library, files)) ReadAll(library, files);
                return _items!.Where(item => canonicalPaths.Any(item.Value.MayShow)).Select(item => (item.Key, (string?)item.Value.Path)).ToList();
            }
        }

        private void ReadAll(ILibraryManager library, UnixFileInspector files)
        {
            var items = new Dictionary<Guid, Seen>();
            _placeholders.Clear();
            foreach (var item in library.GetItemList(FileItems()))
            {
                if (Usable(item) is { } path) items[item.Id] = Seen.Read(files, path);
                else if (PlaceholderItems.IsOwn(item.Path)) _placeholders.Add(item.Id);
            }

            _items = items;
        }

        // False when the library's ids cannot be read, or an item that is new cannot: then it is read whole again.
        private bool Refresh(ILibraryManager library, UnixFileInspector files)
        {
            IReadOnlyList<Guid>? ids;
            try
            {
                ids = library.GetItemIds(FileItems());
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                return false;
            }

            if (ids is null) return false;
            var current = ids.ToHashSet();
            foreach (var gone in _items!.Keys.Where(id => !current.Contains(id)).ToList()) _items.Remove(gone);
            _placeholders.RemoveWhere(id => !current.Contains(id));
            foreach (var id in current.Where(id => !_items.ContainsKey(id) && !_placeholders.Contains(id)).ToList())
            {
                if (library.GetItemById(id) is not { } item) return false;
                // A placeholder is remembered; any other with no usable path is not held, so it is read again at the next check.
                if (Usable(item) is { } path) _items[id] = Seen.Read(files, path);
                else if (PlaceholderItems.IsOwn(item.Path)) _placeholders.Add(id);
            }

            return true;
        }
    }

    /// <summary>How an item's path read when the batch saw it.</summary>
    private sealed record Seen(string Path, string? Resolved, bool Settled, bool Folder)
    {
        public static Seen Read(UnixFileInspector files, string path)
        {
            // Settled: a file or folder that was there at its own path, reached through no link. Anything else is read live each time.
            if (!files.TryCanonicalize(path, out var resolved)) return new(path, null, false, false);
            var present = files.Probe(resolved) == PathPresence.Present;
            return new(path, resolved, present && string.Equals(resolved, path, StringComparison.Ordinal), present && Directory.Exists(resolved));
        }

        public bool MayShow(string canonicalPath) => !Settled ||
            string.Equals(Resolved, canonicalPath, StringComparison.Ordinal) ||
            string.Equals(System.IO.Path.GetFileName(Resolved), System.IO.Path.GetFileName(canonicalPath), StringComparison.Ordinal) ||
            Folder && MediaStorageIdentity.Contains(Resolved!, canonicalPath);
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

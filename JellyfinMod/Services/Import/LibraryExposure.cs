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

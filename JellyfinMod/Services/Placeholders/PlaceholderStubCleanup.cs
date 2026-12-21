using System.Text;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services.Placeholders;

/// <summary>
/// The one-time clean-up of the stubs line's placeholder files (P1.FU30; review P1-1, 2026-10-22). A server that ran the stubs
/// line holds the plugin's <c>.disc</c> stubs and Jellyfin's items for them; left there, a movie stub would read as the title's
/// file and every stubbed episode would get a second placeholder. So at start, before this line makes any item
/// (<see cref="WaitAsync"/>), every <c>.disc</c> file in a title or season folder of a TV or movie library whose first line is the
/// stubs' marker is moved out of the library into the location's quarantine folder (<see cref="UnixFileInspector.QuarantineFolderName"/>,
/// which Jellyfin's scan skips; prod safety fixes review, P1 5). Retention's purge deletes only what the database records moving
/// there (Astra review, finding 3) and no record names a stub, so a moved stub (at most 4 KB) stays there, reported, until someone
/// removes it. Nothing is
/// unlinked here, and no folder is ever removed, even one the move left empty (user, 2026-11-29: "never delete folders, only
/// delete stub files (for now)"). The plugin removes no Jellyfin item: each folder it moved a stub out of is reported to
/// Jellyfin's library monitor, and Jellyfin's own scan drops the stub's item.
/// <para>
/// Each library location is opened once and held by descriptor; the title and season folders are opened below it without
/// following a link and listed through their descriptors; a stub is checked and removed through one no-follow, non-blocking handle
/// (<see cref="UnixFileInspector.PinnedFolder.QuarantineMarked"/>): a regular file with one link, at most 4 KB, starting with the
/// marker line, its whole contents read and its name checked again with that handle open just before the move; after the move the
/// moved file must be that file with those bytes, or it is moved back (or, when its name was taken again meanwhile, left in the
/// quarantine). Nothing is lost when the instant between the check and the move is raced.
/// </para>
/// <para>
/// Jellyfin's removal of an item, its scan's included, deletes the trickplay folder named like its file beside it (<c>Film.disc</c>
/// and <c>Film.mkv</c> share <c>Film.trickplay</c>) and promotes or deletes the other versions of a version group
/// (LibraryManager.DeleteItem, 12.2): a stub with such a folder beside it, or whose item is in a version group (its rows read
/// with owned and alternate items included, under every name the configured locations give its folder, as configured and in the
/// full form Jellyfin stores), stays, with its item; an error reading either, or a folder type the filesystem did not report,
/// keeps it too. A trickplay folder made after that check, before Jellyfin's scan, is left to that scan. Such a kept stub still
/// covers its episode for the placeholder sync; reconciliation leaves it out of its group's versions and drops a binding an
/// earlier version recorded for it, and a real file grouped under a kept main stub stays unobserved until the stub is gone. Left:
/// one export mounted twice as two filesystems (two NFS mounts with their own superblocks) gives a folder two device numbers, so a
/// version group recorded under the other mount's name is not found and its stub is removed (accepted: the production server
/// holds no <c>.disc</c> file, and a library reaching one folder through two such mounts is not a setup in use). A folder link
/// Jellyfin's scan follows names a folder in a way this walk does not: a stub whose folder, title folder or location a link in a
/// library's location or title folder leads to stays, counted as not removed; it is told by device and inode, so the stub stays
/// on every walk that reaches its folder, also through another location or mount with no link above it. Left: a link deeper
/// than that, or to a folder above a library location that no walk reaches that location from (a folder no library walks, or
/// one more than two levels up).
/// </para>
/// Done once: nothing is removed unless every configured path of every library, of any type, is among the locations Jellyfin
/// resolved (a library whose configured paths cannot be read counts as missing one) and every location and folder was walked (an
/// empty location counts as not there), since a folder missed may be another name of a stub's folder; only movie and TV libraries
/// have their stubs removed. It is recorded in the configuration only after that and every candidate read and removed. Until then it runs
/// again at the next start, and the title source never takes a marked stub, or a <c>.disc</c> whose marker it cannot read, for
/// media. Off Linux it removes nothing and is never recorded as done.
/// </summary>
public sealed class PlaceholderStubCleanup(ILibraryManager library, UnixFileInspector files, ILibraryMonitor monitor,
    ILogger<PlaceholderStubCleanup> logger) : IHostedService
{
    /// <summary>The first line of every stub the stubs line wrote; a file without it is never the plugin's.</summary>
    public const string Marker = "<!-- JellyfinMod placeholder v1 -->";

    /// <summary>A stub is far below this; a larger <c>.disc</c> file is never the plugin's.</summary>
    private const int MaxBytes = 4096;

    /// <summary>How long a sync waits for the clean-up before it defers its items to the next run.</summary>
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    private static readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The marker and the line break the stubs line always wrote after it.</summary>
    private static readonly byte[] Head = Encoding.UTF8.GetBytes(Marker + "\n");

    private static readonly UnixFileInspector Inspector = new();

    /// <summary>Whether the clean-up has run (or had nothing to do); until then no placeholder item is made.</summary>
    public static bool IsDone => Finished.Task.IsCompleted;

    /// <summary>Waits for the clean-up, at most a minute; false when it has not finished (the caller makes no item now).</summary>
    public static async Task<bool> WaitAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Finished.Task.WaitAsync(Wait, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether the file at <paramref name="path"/> is one of the stubs line's stubs: a regular <c>.disc</c> file (not a link, FIFO
    /// or device) of at most 4 KB whose first line is the marker. Read only; an unreadable file is not a stub.
    /// </summary>
    public static bool IsStubFile(string? path) =>
        path is not null && path.EndsWith(".disc", StringComparison.OrdinalIgnoreCase) && Inspector.ReadsAsMarked(path, Head, MaxBytes) == true;

    /// <summary>Whether the file may be one of the stubs line's stubs: one (<see cref="IsStubFile"/>), or a <c>.disc</c> file whose marker could not be read.</summary>
    public static bool MayBeStubFile(string? path) =>
        path is not null && path.EndsWith(".disc", StringComparison.OrdinalIgnoreCase) && Inspector.ReadsAsMarked(path, Head, MaxBytes) != false;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = Task.Run(Run, CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Runs the clean-up now unless it was done before; returns the stubs removed, those that could not be removed or read, and
    /// whether every location and folder could be walked (only then, with none failed, is it recorded as done).
    /// </summary>
    public (int Removed, int Failed, bool Complete) Run()
    {
        try
        {
            if (PlaceholderSettings.StubsRemoved()) return (0, 0, true);
            var (removed, failed, complete) = RemoveAll();
            if (failed == 0 && complete) PlaceholderSettings.MarkStubsRemoved();
            if (removed + failed > 0 || !complete)
                logger.LogInformation("JellyfinMod removed {Removed} placeholder stub file(s) of its earlier stubs line, {Failed} could not be removed or read{Again}",
                    removed, failed, failed > 0 || !complete ? " (tried again at the next start)" : string.Empty);
            return (removed, failed, complete);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            logger.LogWarning("JellyfinMod could not clean up the stub files of its earlier stubs line; it tries again at the next start: {Error}",
                error.Message);
            return (0, 1, false);
        }
        finally
        {
            Finished.TrySetResult();
        }
    }

    private (int Removed, int Failed, bool Complete) RemoveAll()
    {
        if (!OperatingSystem.IsLinux())
        {
            logger.LogInformation("JellyfinMod removes the old placeholder stubs of its stubs line only on Linux; it leaves them here");
            return (0, 0, false);
        }

        // Every library is checked, whatever its type, since any folder missed may be another name of a stub's folder; only movie
        // and TV libraries hold stubs to remove.
        var complete = true;
        var locations = new List<(string Location, bool Clean)>();
        foreach (var folder in library.GetVirtualFolders() ?? [])
        {
            var listed = folder.Locations ?? [];
            // Jellyfin leaves a location it could not resolve (an unreadable shortcut) out of the list, and two shortcuts can name
            // one folder: every configured path must be among the resolved ones, else it is walked again at the next start. With
            // no configured paths to compare (the library's options unreadable, which Jellyfin answers with empty ones) it is too.
            var configured = folder.LibraryOptions?.PathInfos ?? [];
            var resolved = listed.Where(location => !string.IsNullOrEmpty(location)).Select(Normalized).ToHashSet(StringComparer.Ordinal);
            if (listed.Length == 0 || configured.Length == 0 || configured.Any(info =>
                    string.IsNullOrEmpty(info?.Path) || !resolved.Contains(Normalized(info.Path))))
            {
                logger.LogInformation("JellyfinMod could not read every location of the library {Library}; it looks for old placeholder stubs there again at the next start",
                    folder.Name);
                complete = false;
            }

            var clean = folder.CollectionType is CollectionTypeOptions.tvshows or CollectionTypeOptions.movies;
            locations.AddRange(listed.Select(location => (location, clean)));
        }

        // Each location is opened once, its links followed that once, and held for both passes, so both see the same trees.
        var roots = locations.Select(item => (item.Location, Root: string.IsNullOrEmpty(item.Location) ? null : files.PinLocation(item.Location), item.Clean))
            .ToList();
        try
        {
            // First every folder of the walk by device and inode, with each name the configured locations give it, and the form
            // Jellyfin stores its items under (FileSystemInfo.FullName), so a stub's Jellyfin items are looked up under all of
            // them: Jellyfin compares paths as strings. A folder link Jellyfin's scan follows gives its target a name of its own
            // that this walk does not take: the folders it leads to are noted, and their stubs kept.
            var names = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var linked = new HashSet<string>(StringComparer.Ordinal);
            var below = new List<(string Parent, string Child)>();
            string? rootId = null, titleId = null;
            complete &= Walk(roots.Select(root => (root.Location, root.Root)), (folder, shown, depth) =>
            {
                var id = folder.Identity;
                var parent = depth switch { 1 => rootId, 2 => titleId, _ => null };
                if (depth == 0) rootId = id;
                else if (depth == 1) titleId = id;
                if (id is null) return false;
                if (parent is not null) below.Add((parent, id));
                if (!names.TryGetValue(id, out var list)) names[id] = list = [];
                foreach (var spelling in new[] { shown, Path.GetFullPath(shown) })
                    if (!list.Contains(spelling, StringComparer.Ordinal)) list.Add(spelling);
                return true;
            }, linked);

            // A folder or location missed there may be another name of a stub's folder, under which Jellyfin keeps its version
            // group: then nothing is removed, and the whole run is tried again at the next start.
            if (!complete)
            {
                logger.LogInformation("JellyfinMod removes no old placeholder stub this time, as not every library folder could be read; it tries again at the next start");
                return (0, 0, false);
            }

            // A stub whose folder, title folder or location a folder link leads to stays: Jellyfin may keep its item, in a version
            // group, under the link's name. That holds by device and inode, so on every walk that reaches the folder: every folder
            // walked below a folder a link leads to is kept too, until no more are added (a season below a linked title may be
            // another location's title folder, with seasons of its own). The walk is depth first, so the location's and title's
            // answers hold for what is below.
            var guarded = new HashSet<string>(linked, StringComparer.Ordinal);
            for (var grew = true; grew;)
            {
                grew = false;
                foreach (var (parent, child) in below)
                    if (guarded.Contains(parent)) grew |= guarded.Add(child);
            }

            int removed = 0, failed = 0;
            bool rootLinked = false, titleLinked = false;
            complete &= Walk(roots.Where(root => root.Clean).Select(root => (root.Location, root.Root)), (folder, shown, depth) =>
            {
                var id = folder.Identity;
                var here = id is not null && guarded.Contains(id);
                if (depth == 0)
                {
                    rootLinked = here;
                    return true;
                }

                if (depth == 1) titleLinked = here;
                return Clean(folder, shown, id is not null && names.TryGetValue(id, out var list) ? list : null, rootLinked || titleLinked || here,
                    ref removed, ref failed);
            });
            return (removed, failed, complete);
        }
        finally
        {
            foreach (var root in roots) root.Root?.Dispose();
        }
    }

    private static string Normalized(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    /// <summary>
    /// Walks each library location, its title folders and their season folders (a stub lies in a title's folder, a movie's or a
    /// series' beside its seasons, or in a season folder: never deeper, never loose in the library folder). The location comes
    /// opened and held by descriptor (<see cref="UnixFileInspector.PinLocation"/>), every folder below it opened through its parent's
    /// descriptor without following a link. <paramref name="visit"/> gets each folder, its path under the location and its depth
    /// (0: the location) and says whether it did its part; false when anything could not be walked. A location that is not there
    /// (an unmounted disk, a blank entry), or is there with nothing in it (a mount point without its disk), counts as not walked.
    /// A folder link in a location or title folder is not followed; with <paramref name="linked"/> the folder it leads to is added
    /// to it by device and inode.
    /// </summary>
    private bool Walk(IEnumerable<(string Location, UnixFileInspector.PinnedFolder? Root)> locations,
        Func<UnixFileInspector.PinnedFolder, string, int, bool> visit, HashSet<string>? linked = null)
    {
        var complete = true;
        foreach (var (location, root) in locations)
        {
            if (root is null || !HasEntries(root))
            {
                logger.LogInformation("JellyfinMod could not look for old placeholder stubs in the library location {Location}; it looks again at the next start",
                    location);
                complete = false;
                continue;
            }

            complete &= visit(root, location, 0);
            if (Folders(root, location, linked) is not { } titles)
            {
                complete = false;
                continue;
            }

            foreach (var titleName in titles)
            {
                using var title = root.OpenFolder(titleName, out var titleFailed);
                if (title is null)
                {
                    complete &= !titleFailed;
                    continue;
                }

                var titlePath = Path.Combine(location, titleName);
                complete &= visit(title, titlePath, 1);
                if (Folders(title, titlePath, linked) is not { } seasons)
                {
                    complete = false;
                    continue;
                }

                foreach (var seasonName in seasons)
                {
                    using var season = title.OpenFolder(seasonName, out var seasonFailed);
                    if (season is null) complete &= !seasonFailed;
                    else complete &= visit(season, Path.Combine(titlePath, seasonName), 2);
                }
            }
        }

        return complete;
    }

    private bool HasEntries(UnixFileInspector.PinnedFolder folder)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(folder.ListingPath).Any();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _ = error;
            return false;
        }
    }

    /// <summary>
    /// The names of the real folders in a folder (no links); null when it could not be listed. With <paramref name="linked"/>, the
    /// device and inode of each folder a link in it leads to go into it; null too when one could not be read.
    /// </summary>
    private string[]? Folders(UnixFileInspector.PinnedFolder parent, string shown, HashSet<string>? linked)
    {
        try
        {
            var real = new List<string>();
            foreach (var path in Directory.EnumerateDirectories(parent.ListingPath))
            {
                // The quarantine holds the stubs already moved out; walking it would move them again.
                if (Path.GetFileName(path) is not { Length: > 0 } name || name == UnixFileInspector.QuarantineFolderName) continue;
                if (new DirectoryInfo(path).LinkTarget is null) real.Add(name);
                else if (linked is not null)
                {
                    if (!files.TryGetDirectoryId(path, out var target))
                    {
                        logger.LogInformation("JellyfinMod could not tell where the folder link {Link} leads for old placeholder stubs; it looks again at the next start",
                            Path.Combine(shown, name));
                        return null;
                    }

                    linked.Add(target);
                }
            }

            return [.. real];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogInformation("JellyfinMod could not list {Folder} for old placeholder stubs; it looks again at the next start: {Error}",
                shown, error.Message);
            return null;
        }
    }

    /// <summary>
    /// Removes the marked stubs in one folder (<paramref name="shown"/> is its path as Jellyfin names it), then reports the folder to
    /// Jellyfin's library monitor so its scan drops their items; false when the folder could not be listed. A stub in a folder a
    /// folder link leads to (<paramref name="throughLink"/>) stays, counted as not removed.
    /// </summary>
    private bool Clean(UnixFileInspector.PinnedFolder folder, string shown, IReadOnlyList<string>? spellings, bool throughLink,
        ref int removed, ref int failed)
    {
        string[] names;
        try
        {
            names = Directory.EnumerateFiles(folder.ListingPath, "*.disc").Select(Path.GetFileName).OfType<string>().ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogInformation("JellyfinMod could not list {Folder} for old placeholder stubs; it looks again at the next start: {Error}",
                shown, error.Message);
            return false;
        }

        var here = 0;
        foreach (var name in names)
        {
            var path = Path.Combine(shown, name);
            switch (folder.ReadsAsMarked(name, Head, MaxBytes))
            {
                case false: continue;
                case null:
                    failed++;
                    logger.LogWarning("JellyfinMod could not read {Path} to tell whether it is one of its old placeholder stubs", path);
                    continue;
            }

            // Jellyfin may keep its item under the link's name, in a version group this walk cannot look up.
            if (throughLink)
            {
                failed++;
                logger.LogWarning("JellyfinMod left its old placeholder stub {Path}: a folder link leads to its folder, so its Jellyfin items cannot all be checked",
                    path);
                continue;
            }

            // An error reading it is no absence: the stub stays and the run is tried again at the next start.
            switch (folder.HasFolder(Path.ChangeExtension(name, ".trickplay")))
            {
                case null:
                    failed++;
                    logger.LogWarning("JellyfinMod could not tell whether a trickplay folder is beside its old placeholder stub {Path}; it leaves the stub", path);
                    continue;
                case true:
                    logger.LogInformation("JellyfinMod left its old placeholder stub {Path}: Jellyfin's removal of its item would delete the trickplay folder beside it",
                        path);
                    continue;
            }

            switch (spellings is null ? null : InVersionGroup(spellings.Select(spelling => Path.Combine(spelling, name))))
            {
                case null:
                    failed++;
                    logger.LogWarning("JellyfinMod could not read the Jellyfin items of {Path} to tell whether it can remove that old placeholder stub", path);
                    continue;
                case true:
                    logger.LogInformation("JellyfinMod left its old placeholder stub {Path}: its Jellyfin item is in a version group, which removing it would change",
                        path);
                    continue;
            }

            switch (folder.QuarantineMarked(name, Head, MaxBytes))
            {
                case MarkedRemoval.Removed:
                    removed++;
                    here++;
                    break;
                case MarkedRemoval.Failed:
                    failed++;
                    logger.LogWarning("JellyfinMod could not remove its old placeholder stub {Path}", path);
                    break;
            }
        }

        if (here > 0) Report(shown);
        return true;
    }

    /// <summary>
    /// Whether any of Jellyfin's items for a file, under any of the names the configured locations give it, is in a version group:
    /// an alternate or owned item, or the main item of others, read as Jellyfin's DeleteItem reads them, with owned and alternate
    /// rows included (FindByPath leaves them out); null when that could not be read, or the folder's names are not known.
    /// </summary>
    private bool? InVersionGroup(IEnumerable<string> paths)
    {
        try
        {
            var rows = paths.SelectMany(path => library.GetItemList(new InternalItemsQuery { Path = path, IncludeOwnedItems = true, IncludeAlternateVersions = true }));
            return rows.OfType<Video>().Any(video => (video.PrimaryVersionId is { } primary && !primary.Equals(Guid.Empty)) ||
                !video.OwnerId.Equals(Guid.Empty) || video.LocalAlternateVersions is { Length: > 0 } ||
                video.LinkedAlternateVersions is { Length: > 0 } || library.GetLocalAlternateVersionIds(video).Any() ||
                library.GetLinkedAlternateVersions(video).Any());
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _ = error;
            return null;
        }
    }

    private void Report(string folder)
    {
        try
        {
            monitor.ReportFileSystemChanged(folder);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            logger.LogDebug("JellyfinMod could not report {Folder} to the library monitor; Jellyfin's next scan drops the old stubs' items: {Error}",
                folder, error.Message);
        }
    }
}

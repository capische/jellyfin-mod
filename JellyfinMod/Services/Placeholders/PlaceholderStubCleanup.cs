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
/// stubs' marker is removed. Only marked stub files are ever deleted: never a folder, even one the removal left empty (user,
/// 2026-11-29: "never delete folders, only delete stub files (for now)"). The plugin removes no Jellyfin item: each folder it
/// removed a stub from is reported to Jellyfin's library monitor, and Jellyfin's own scan drops the stub's item.
/// <para>
/// Each library location is opened once and held by descriptor; the title and season folders are opened below it without
/// following a link and listed through their descriptors; a stub is checked and removed through one no-follow, non-blocking handle
/// (<see cref="UnixFileInspector.PinnedFolder.RemoveMarked"/>): a regular file with one link, at most 4 KB, starting with the
/// marker line, its name read again with that handle open just before the unlink. Left: a file renamed into the name, or the stub
/// rewritten in place, in the instant between that check and the unlink (two system calls).
/// </para>
/// <para>
/// Jellyfin's removal of an item, its scan's included, deletes the trickplay folder named like its file beside it (<c>Film.disc</c>
/// and <c>Film.mkv</c> share <c>Film.trickplay</c>) and promotes or deletes the other versions of a version group
/// (LibraryManager.DeleteItem, 12.2): a stub with such a folder beside it, or whose item is in a version group (its rows read
/// with owned and alternate items included), stays, with its item. A trickplay folder made after that check, before Jellyfin's
/// scan, is left to that scan. Such a kept stub still covers its episode for the placeholder sync, and a kept main movie stub
/// stands for its playable versions in reconciliation.
/// </para>
/// Done once: recorded in the configuration only after every location was walked (an empty location counts as not there) and
/// every candidate read and removed; until then it runs again at the next start, and the title source never takes a marked stub
/// for media. Off Linux it removes nothing and is never recorded as done.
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

        int removed = 0, failed = 0;
        var complete = true;
        foreach (var folder in library.GetVirtualFolders() ?? [])
        {
            if (folder.CollectionType is not (CollectionTypeOptions.tvshows or CollectionTypeOptions.movies)) continue;
            foreach (var location in folder.Locations ?? [])
            {
                using var root = string.IsNullOrEmpty(location) ? null : files.PinLocation(location);
                // A location that is not there now (an unmounted disk, a blank entry), or is there with nothing in it (a mount
                // point without its disk), is walked again at the next start.
                if (root is null || !HasEntries(root))
                {
                    logger.LogInformation("JellyfinMod could not look for old placeholder stubs in the library location {Location}; it looks again at the next start",
                        location);
                    complete = false;
                    continue;
                }

                // A stub lies in a title's folder (a movie, or a series beside its seasons) or in a season folder: never deeper,
                // never loose in the library folder. Only the stub files go; every folder stays.
                if (Folders(root, location) is not { } titles)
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
                    if (Folders(title, titlePath) is { } seasons)
                    {
                        foreach (var seasonName in seasons)
                        {
                            using var season = title.OpenFolder(seasonName, out var seasonFailed);
                            if (season is null) complete &= !seasonFailed;
                            else complete &= Clean(season, Path.Combine(titlePath, seasonName), ref removed, ref failed);
                        }
                    }
                    else
                    {
                        complete = false;
                    }

                    complete &= Clean(title, titlePath, ref removed, ref failed);
                }
            }
        }

        return (removed, failed, complete);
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

    /// <summary>The names of the real folders in a folder (no links); null when it could not be listed.</summary>
    private string[]? Folders(UnixFileInspector.PinnedFolder parent, string shown)
    {
        try
        {
            return Directory.EnumerateDirectories(parent.ListingPath).Where(path => new DirectoryInfo(path).LinkTarget is null)
                .Select(Path.GetFileName).OfType<string>().ToArray();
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
    /// Jellyfin's library monitor so its scan drops their items; false when the folder could not be listed.
    /// </summary>
    private bool Clean(UnixFileInspector.PinnedFolder folder, string shown, ref int removed, ref int failed)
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

            if (Directory.Exists(Path.Combine(folder.ListingPath, Path.ChangeExtension(name, ".trickplay"))))
            {
                logger.LogInformation("JellyfinMod left its old placeholder stub {Path}: Jellyfin's removal of its item would delete the trickplay folder beside it",
                    path);
                continue;
            }

            switch (InVersionGroup(path))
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

            switch (folder.RemoveMarked(name, Head, MaxBytes))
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
    /// Whether any of Jellyfin's items for a file is in a version group: an alternate or owned item, or the main item of others,
    /// read as Jellyfin's DeleteItem reads them, with owned and alternate rows included (FindByPath leaves them out); null when that
    /// could not be read.
    /// </summary>
    private bool? InVersionGroup(string path)
    {
        try
        {
            var rows = library.GetItemList(new InternalItemsQuery { Path = path, IncludeOwnedItems = true, IncludeAlternateVersions = true });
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

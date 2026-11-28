using System.Text;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services.Placeholders;

/// <summary>
/// The one-time clean-up of the stubs line's placeholder files (P1.FU30; review P1-1, 2026-10-22). A server that ran the stubs
/// line holds the plugin's <c>.disc</c> stubs and Jellyfin's items for them; left there, a movie stub would read as the title's
/// file and every stubbed episode would get a second placeholder. So at start, before this line makes any item
/// (<see cref="WaitAsync"/>), every <c>.disc</c> file in a TV or movie library whose first line is the stubs' marker is removed,
/// with the season and title folders that this removal left empty (the shapes the stubs line made and removed), and Jellyfin's
/// items of the removed stubs and folders. Nothing else is ever touched: a <c>.disc</c> without the marker, a link, a file over
/// 4 KB, a folder with anything left in it, a library folder, and an empty folder the clean-up did not empty itself (the user's
/// own empty season folders on a production copy, 2026-11-25: only folders a removed stub was in, or a title folder whose
/// season folders it dropped, are ever deleted). A folder that is itself a configured library location, under whatever name,
/// is never deleted either: folders are compared by filesystem identity (device and inode, links followed by the kernel), never
/// by path (review P1, 2026-11-28), and a run that cannot identify every location drops no folder at all (off Linux, every
/// run: the identity is read with statx). Done once: recorded in the configuration; a run that could not remove every stub runs
/// again at the next start, and until then the title source still never takes a marked stub for media.
/// </summary>
public sealed class PlaceholderStubCleanup(ILibraryManager library, UnixFileInspector files, ILogger<PlaceholderStubCleanup> logger)
    : IHostedService
{
    /// <summary>The first line of every stub the stubs line wrote; a file without it is never the plugin's.</summary>
    public const string Marker = "<!-- JellyfinMod placeholder v1 -->";

    /// <summary>A stub is far below this; a larger <c>.disc</c> file is never the plugin's.</summary>
    private const int MaxBytes = 4096;

    /// <summary>How long a sync waits for the clean-up before it defers its items to the next run.</summary>
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    private static readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// The identity of every configured library location, read at the start of a run; null when one could not be identified, and
    /// then the run drops no folder (<see cref="IsLibraryLocation"/>).
    /// </summary>
    private HashSet<string>? locationIds;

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
    /// Whether the file at <paramref name="path"/> is one of the stubs line's stubs: a regular <c>.disc</c> file (not a link) of at
    /// most 4 KB whose first line is the marker. Read only; an unreadable file is not a stub.
    /// </summary>
    public static bool IsStubFile(string? path)
    {
        if (path is null || !path.EndsWith(".disc", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.LinkTarget is not null || info.Length > MaxBytes) return false;
            var expected = Encoding.UTF8.GetBytes(Marker);
            var buffer = new byte[expected.Length];
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.None);
            var read = 0;
            while (read < buffer.Length)
            {
                var count = stream.Read(buffer, read, buffer.Length - read);
                if (count == 0) return false;
                read += count;
            }

            return buffer.AsSpan().SequenceEqual(expected);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = Task.Run(Run, CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Runs the clean-up now unless it was done before; returns the stubs removed and those that could not be.</summary>
    public (int Removed, int Failed) Run()
    {
        try
        {
            if (PlaceholderSettings.StubsRemoved()) return (0, 0);
            var (removed, failed) = RemoveAll();
            if (failed == 0) PlaceholderSettings.MarkStubsRemoved();
            if (removed + failed > 0)
                logger.LogInformation("JellyfinMod removed {Removed} placeholder stub file(s) of its earlier stubs line, {Failed} could not be removed{Again}",
                    removed, failed, failed > 0 ? " (tried again at the next start)" : string.Empty);
            return (removed, failed);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            logger.LogWarning("JellyfinMod could not clean up the stub files of its earlier stubs line; it tries again at the next start: {Error}",
                error.Message);
            return (0, 1);
        }
        finally
        {
            Finished.TrySetResult();
        }
    }

    private (int Removed, int Failed) RemoveAll()
    {
        int removed = 0, failed = 0;
        var folders = library.GetVirtualFolders() ?? [];
        // Every configured location of every library, by filesystem identity: a folder that is one is never dropped, whatever name
        // another library's walk reaches it by (overlapping locations, a link, a bind mount; review P1, 2026-11-28). A folder that
        // holds one is never empty, so it never goes either. The location is stat'ed as written, so the kernel resolves its links
        // and "..". One that cannot be identified as a folder (a blank entry, a file, a broken link, an unreadable path) leaves
        // every folder of this run in place; the marked stubs still go.
        locationIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var location in folders.SelectMany(folder => folder.Locations ?? []))
        {
            if (files.TryGetDirectoryId(location ?? string.Empty, out var id))
            {
                locationIds.Add(id);
                continue;
            }

            logger.LogInformation("JellyfinMod could not identify the library location {Location}; it removes its old placeholder stubs but leaves every folder of them",
                location);
            locationIds = null;
            break;
        }

        foreach (var folder in folders)
        {
            if (folder.CollectionType is not (CollectionTypeOptions.tvshows or CollectionTypeOptions.movies)) continue;
            foreach (var root in folder.Locations ?? [])
            {
                if (!Directory.Exists(root)) continue;
                // A stub lies in a title's folder (a movie, or a series beside its seasons) or in a season folder: never deeper,
                // never loose in the library folder.
                foreach (var title in Folders(root))
                {
                    // A folder is dropped only when this run removed a stub from it (or, for a title, dropped a season of it):
                    // an empty folder that was empty before is the user's and stays.
                    var emptied = false;
                    foreach (var season in Folders(title))
                    {
                        if (Clean(season, ref removed, ref failed) > 0 && IsSeasonFolderName(Path.GetFileName(season)))
                            emptied |= DropFolder(season);
                    }

                    var own = Clean(title, ref removed, ref failed) > 0;
                    if ((own || emptied) && Path.GetFileName(title).Contains("[tmdbid-", StringComparison.OrdinalIgnoreCase)) DropFolder(title);
                }
            }
        }

        return (removed, failed);
    }

    /// <summary>The real folders inside a folder (no links out of it).</summary>
    private IEnumerable<string> Folders(string parent)
    {
        try
        {
            return Directory.EnumerateDirectories(parent).Where(path => new DirectoryInfo(path).LinkTarget is null).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug("JellyfinMod could not list {Folder} for stub files: {Error}", parent, error.Message);
            return [];
        }
    }

    /// <summary>Removes the marked stubs in one folder, and Jellyfin's items for them; returns how many it removed there.</summary>
    private int Clean(string folder, ref int removed, ref int failed)
    {
        string[] stubs;
        try
        {
            stubs = Directory.EnumerateFiles(folder, "*.disc").Where(IsStubFile).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return 0;
        }

        var here = 0;

        foreach (var stub in stubs)
        {
            var item = Find(stub, false);
            try
            {
                // Checked again just before: only a marked stub is ever deleted.
                if (!IsStubFile(stub)) continue;
                File.Delete(stub);
                removed++;
                here++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                failed++;
                logger.LogWarning("JellyfinMod could not remove its old placeholder stub {Path}: {Error}", stub, error.Message);
                continue;
            }

            if (item is Video { IsPlaceHolder: true }) DeleteItem(item);
        }

        return here;
    }

    /// <summary>
    /// Whether a folder is a configured library location, by device and inode; a folder whose identity cannot be read counts as
    /// one, and so does every folder of a run that could not identify every location, so it stays. The folder is identified both
    /// as the walk listed it and as the delete will name it (.NET collapses ".." before any link is followed, the kernel after;
    /// Codex review of the identity fix, P1 1): when the two are not the same folder it stays too.
    /// </summary>
    private bool IsLibraryLocation(string folder)
    {
        if (locationIds is null || !files.TryGetDirectoryId(folder, out var listed)) return true;
        string deleted;
        try
        {
            if (!files.TryGetDirectoryId(Path.GetFullPath(folder), out deleted)) return true;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return true;
        }

        return listed != deleted || locationIds.Contains(listed);
    }

    /// <summary>Removes a season or title folder the removal left empty, and Jellyfin's item for it; true when it was removed.</summary>
    private bool DropFolder(string folder)
    {
        try
        {
            if (IsLibraryLocation(folder))
            {
                // Said once for the whole run when a location could not be identified (RemoveAll).
                if (locationIds is not null) logger.LogInformation("JellyfinMod left the folder {Folder} of its old stubs: it is, or may be, a library location", folder);
                return false;
            }

            if (Directory.EnumerateFileSystemEntries(folder).Any()) return false;
            var item = Find(folder, true);
            Directory.Delete(folder, false);
            if (item is Season or Series or Video) DeleteItem(item);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug("JellyfinMod left the folder {Folder} of its old stubs: {Error}", folder, error.Message);
            return false;
        }
    }

    private BaseItem? Find(string path, bool isFolder)
    {
        try
        {
            return library.FindByPath(path, isFolder);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _ = error;
            return null;
        }
    }

    private void DeleteItem(BaseItem item)
    {
        try
        {
            library.DeleteItem(item, new DeleteOptions { DeleteFileLocation = false, DeleteFromExternalProvider = false }, true);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            logger.LogDebug("JellyfinMod could not delete the Jellyfin item of an old stub; its library scan will: {Error}", error.Message);
        }
    }

    private static bool IsSeasonFolderName(string name) =>
        name.StartsWith("Season ", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "Specials", StringComparison.OrdinalIgnoreCase);
}

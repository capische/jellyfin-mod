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
/// stubs' marker is removed, with Jellyfin's item of each removed stub. Only marked stub files are ever deleted: never a folder,
/// even one the removal left empty (user, 2026-11-29: "never delete folders, only delete stub files (for now)").
/// <para>
/// A stub is checked and removed through one handle (<see cref="UnixFileInspector.RemoveMarked"/>): the title and season folders
/// are opened below the library location without following a link, and the file without following one and without blocking; it
/// must be a regular file with one link, at most 4 KB, starting with the marker line. Its name is read again just before the
/// unlink, so a file put in its place is kept, except one put there in the instant between that check and the unlink (two system
/// calls). Jellyfin's own removal of an item deletes the trickplay folder named like its file beside it (<c>Film.disc</c> and
/// <c>Film.mkv</c> share <c>Film.trickplay</c>) and promotes or deletes the other versions of a version group
/// (LibraryManager.DeleteItem, 12.2), and so does its scan when the file is gone: a stub with such a folder beside it, or whose
/// item has another version, stays with its item. Jellyfin's own per-item folders of a removed stub's item (its metadata and
/// extracted data under the configuration) go with that item.
/// </para>
/// Done once: recorded in the configuration only after every location was walked and every candidate read; a run that could not
/// do that, or could not remove a stub, runs again at the next start, and until then the title source never takes a marked stub
/// for media.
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
        int removed = 0, failed = 0;
        var complete = true;
        foreach (var folder in library.GetVirtualFolders() ?? [])
        {
            if (folder.CollectionType is not (CollectionTypeOptions.tvshows or CollectionTypeOptions.movies)) continue;
            foreach (var location in folder.Locations ?? [])
            {
                // A location that is not there now (an unmounted disk, a blank entry) is walked again at the next start.
                if (string.IsNullOrEmpty(location) || !Path.IsPathFullyQualified(location) || !Directory.Exists(location))
                {
                    logger.LogInformation("JellyfinMod could not look for old placeholder stubs in the library location {Location}; it looks again at the next start",
                        location);
                    complete = false;
                    continue;
                }

                // A stub lies in a title's folder (a movie, or a series beside its seasons) or in a season folder: never deeper,
                // never loose in the library folder. Only the stub files go; every folder stays.
                if (Folders(location) is not { } titles)
                {
                    complete = false;
                    continue;
                }

                foreach (var title in titles)
                {
                    var titleName = Path.GetFileName(title);
                    if (Folders(title) is { } seasons)
                    {
                        foreach (var season in seasons)
                            complete &= Clean(location, [titleName, Path.GetFileName(season)], season, ref removed, ref failed);
                    }
                    else
                    {
                        complete = false;
                    }

                    complete &= Clean(location, [titleName], title, ref removed, ref failed);
                }
            }
        }

        return (removed, failed, complete);
    }

    /// <summary>The real folders inside a folder (no links out of it); null when it could not be listed.</summary>
    private string[]? Folders(string parent)
    {
        try
        {
            return Directory.EnumerateDirectories(parent).Where(path => new DirectoryInfo(path).LinkTarget is null).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogInformation("JellyfinMod could not list {Folder} for old placeholder stubs; it looks again at the next start: {Error}",
                parent, error.Message);
            return null;
        }
    }

    /// <summary>
    /// Removes the marked stubs in one folder, <paramref name="folders"/> below <paramref name="location"/>, and Jellyfin's items for
    /// them; false when the folder could not be listed.
    /// </summary>
    private bool Clean(string location, string[] folders, string folder, ref int removed, ref int failed)
    {
        string[] candidates;
        try
        {
            candidates = Directory.EnumerateFiles(folder, "*.disc").ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogInformation("JellyfinMod could not list {Folder} for old placeholder stubs; it looks again at the next start: {Error}",
                folder, error.Message);
            return false;
        }

        foreach (var path in candidates)
        {
            switch (Inspector.ReadsAsMarked(path, Head, MaxBytes))
            {
                case false: continue;
                case null:
                    failed++;
                    logger.LogWarning("JellyfinMod could not read {Path} to tell whether it is one of its old placeholder stubs", path);
                    continue;
            }

            // Jellyfin, whether this removes its item or its scan does once the file is gone, would delete that folder.
            if (Directory.Exists(Path.ChangeExtension(path, ".trickplay")))
            {
                logger.LogInformation("JellyfinMod left its old placeholder stub {Path}: removing its Jellyfin item would delete the trickplay folder beside it",
                    path);
                continue;
            }

            // A lookup that failed is no answer: the stub stays and the run is tried again at the next start.
            if (!TryFind(path, out var item) || (item is Video video ? HasOtherVersion(video) : false) is not { } grouped)
            {
                failed++;
                logger.LogWarning("JellyfinMod could not read the Jellyfin item of {Path} to tell whether it can remove that old placeholder stub", path);
                continue;
            }

            if (grouped)
            {
                logger.LogInformation("JellyfinMod left its old placeholder stub {Path}: its Jellyfin item has another version, which removing it would change",
                    path);
                continue;
            }

            switch (files.RemoveMarked(location, folders, Path.GetFileName(path), Head, MaxBytes))
            {
                case MarkedRemoval.Removed:
                    removed++;
                    if (item is Video { IsPlaceHolder: true }) DeleteItem(item);
                    break;
                case MarkedRemoval.Failed:
                    failed++;
                    logger.LogWarning("JellyfinMod could not remove its old placeholder stub {Path}", path);
                    break;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether a video is in a version group: an alternate of another item, or the main item of others, read as Jellyfin's
    /// DeleteItem reads them; null when that could not be read.
    /// </summary>
    private bool? HasOtherVersion(Video video)
    {
        try
        {
            return (video.PrimaryVersionId is { } primary && !primary.Equals(Guid.Empty)) || !video.OwnerId.Equals(Guid.Empty) ||
                video.LocalAlternateVersions is { Length: > 0 } || video.LinkedAlternateVersions is { Length: > 0 } ||
                library.GetLocalAlternateVersionIds(video).Any() || library.GetLinkedAlternateVersions(video).Any();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _ = error;
            return null;
        }
    }

    /// <summary>Jellyfin's item for a file, or null when it has none; false when the lookup failed.</summary>
    private bool TryFind(string path, out BaseItem? item)
    {
        try
        {
            item = library.FindByPath(path, false);
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _ = error;
            item = null;
            return false;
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
}

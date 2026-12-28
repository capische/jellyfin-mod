using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services;

/// <summary>
/// Prepares, in the background, the resized pictures a title's first look asks the server for, so they come from Jellyfin's image
/// cache instead of being made while the page waits (P5.FU11; the user, 2026-12-20: "ideally we need all those tasks to be done during
/// import"). A title is prepared when its pictures land or change (Jellyfin's <c>ItemUpdated</c> with <c>ImageUpdate</c>, which an
/// import's refresh raises) and by <see cref="TitlePicturesTask"/> for every title already in the library. One picture at a time, with
/// a pause as long as the picture took after each one actually made, through Jellyfin's own <see cref="IImageProcessor"/> with the
/// options its image controller builds for the same address, so the cache file is the one the browser's request finds.
/// </summary>
/// <remarks>
/// Only fixed sizes are prepared, the ones jellyfin-web asks for: its `preparedSizes.ts` picks the smallest of the backdrop's two and the
/// poster's three that fills its place on the screen (ip.47, ip.49), and the stills have fixed widths.
/// Logos are asked without a size and are served as the original file, so there is nothing to make.
/// </remarks>
public sealed class TitlePictures(ILibraryManager library, IImageProcessor images, ILogger<TitlePictures> logger) : IHostedService
{
    /// <summary>Formats a Chromium browser's <c>Accept</c> header gives the image controller (WebOS's browser and Chrome alike).</summary>
    private static readonly ImageFormat[] BrowserFormats = [ImageFormat.Webp, ImageFormat.Jpg, ImageFormat.Png, ImageFormat.Gif];

    /// <summary>A picture made faster than this was already in the cache, so no pause follows it.</summary>
    private static readonly TimeSpan Hit = TimeSpan.FromMilliseconds(10);

    /// <summary>The widths a poster is asked for at (jellyfin-web `preparedSizes.ts`).</summary>
    private static readonly int[] PosterWidths = [320, 480, 640];

    /// <summary>The cast pictures prepared per title: about the first row of Cast on a TV.</summary>
    private const int People = 8;

    /// <summary>
    /// How many titles wait for the worker at most (Astra review, finding 9): a library-wide image refresh beyond that is left to the
    /// daily <see cref="TitlePicturesTask"/>, which makes whatever is missing.
    /// </summary>
    private const int MaxPending = 1000;

    // Full: TryWrite says false (the default Wait mode), so the id's reservation is released and nothing waits.
    private readonly Channel<Guid> pending = Channel.CreateBounded<Guid>(new BoundedChannelOptions(MaxPending) { SingleReader = true });
    private readonly ConcurrentDictionary<Guid, byte> queued = new();
    private readonly SemaphoreSlim one = new(1, 1);
    private CancellationTokenSource? stopping;
    private Task? worker;

    /// <summary>Prepares a movie's or series' pictures, and with <paramref name="episodes"/> its episodes' stills; returns the count made.</summary>
    public async Task<int> PrepareAsync(BaseItem item, bool episodes, CancellationToken cancellationToken)
    {
        var made = 0;
        foreach (var (owner, type, index, size) in Wanted(item, episodes))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await PrepareOneAsync(owner, type, index, size, cancellationToken).ConfigureAwait(false)) made++;
        }

        return made;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        stopping = new CancellationTokenSource();
        // Taken now: StopAsync clears the field, maybe before the worker first runs (Astra review, finding 14).
        var token = stopping.Token;
        library.ItemUpdated += OnItemUpdated;
        worker = Task.Run(() => ProcessAsync(token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        library.ItemUpdated -= OnItemUpdated;
        pending.Writer.TryComplete();
        var source = Interlocked.Exchange(ref stopping, null);
        if (source is null) return;
        await source.CancelAsync().ConfigureAwait(false);
        try
        {
            if (worker is not null) await worker.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            source.Dispose();
        }
    }

    // On Jellyfin's event thread: only a note of the id.
    private void OnItemUpdated(object? sender, ItemChangeEventArgs eventArgs)
    {
        if ((eventArgs.UpdateReason & ItemUpdateType.ImageUpdate) == 0) return;
        if (eventArgs.Item is not (Movie or Series or Season or Episode) || eventArgs.Item.IsVirtualItem) return;
        if (queued.TryAdd(eventArgs.Item.Id, 0) && !pending.Writer.TryWrite(eventArgs.Item.Id)) queued.TryRemove(eventArgs.Item.Id, out _);
    }

    private async Task ProcessAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var id in pending.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                queued.TryRemove(id, out _);
                try
                {
                    // A series' episodes come with their own events; the scheduled pass covers the ones already there.
                    if (library.GetItemById(id) is { } item && await PrepareAsync(item, false, cancellationToken).ConfigureAwait(false) is > 0 and var made)
                        logger.LogDebug("JellyfinMod prepared {Count} pictures of {Name}", made, item.Name);
                }
                // Only the service's own stop ends the worker (Astra review, finding 9): one picture's failure, a cancelled one's
                // included, costs only that title.
                catch (Exception error) when (error is not OutOfMemoryException && !(error is OperationCanceledException && cancellationToken.IsCancellationRequested))
                {
                    logger.LogDebug(error, "JellyfinMod could not prepare the pictures of {Id}; the page makes them when asked", id);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    // The addresses the title pages ask for (jellyfin-web `titlePreload.ts`, `SeriesEpisodes.tsx`, upstream cards), as captured from
    // Chromium at TV 1920 × 1080 and computer 1440 × 900 on 2026-12-20.
    private IEnumerable<(BaseItem Owner, ImageType Type, int Index, Size Size)> Wanted(BaseItem item, bool episodes)
    {
        if (item is Episode)
        {
            yield return (item, ImageType.Primary, 0, new(FillWidth: 448, Quality: 90));
            yield return (item, ImageType.Primary, 0, new(FillWidth: 640, Quality: 90));
            yield break;
        }

        if (item is not (Movie or Series or Season)) yield break;
        foreach (var width in PosterWidths) yield return (item, ImageType.Primary, 0, new(FillWidth: width, Quality: 96));
        if (item is Season) yield break;
        // The title page's backdrop on the TV and on a sharper screen.
        yield return (item, ImageType.Backdrop, 0, new(MaxWidth: 1920, Quality: 80));
        yield return (item, ImageType.Backdrop, 0, new(MaxWidth: 3840, Quality: 80));
        // The computer's episodes row draws the series' backdrop at a fixed width.
        if (item is Series) yield return (item, ImageType.Backdrop, 0, new(FillWidth: 640, Quality: 90));
        // Cast, in the order Jellyfin lists the title's people.
        var cast = library.GetPeople(item)
            .OrderBy(person => person.SortOrder ?? int.MaxValue)
            .ThenBy(person => person.Type == PersonKind.Actor ? 0 : person.Type == PersonKind.GuestStar ? 1 : 2)
            .Select(person => person.Name).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(Person).OfType<Person>().Where(person => person.HasImage(ImageType.Primary)).Take(People).ToList();
        foreach (var person in cast)
        {
            yield return (person, ImageType.Primary, 0, new(FillWidth: 240, Quality: 90));
            foreach (var width in PosterWidths) yield return (person, ImageType.Primary, 0, new(FillWidth: width, Quality: 96));
        }

        if (!episodes || item is not Series series) yield break;
        foreach (var child in series.GetRecursiveChildren(one => one is Season or Episode { IsVirtualItem: false }))
        {
            foreach (var wanted in Wanted(child, false)) yield return wanted;
        }
    }

    private Person? Person(string name)
    {
        try
        {
            return library.GetPerson(name);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return null;
        }
    }

    // True when a picture was made rather than found in the cache.
    private async Task<bool> PrepareOneAsync(BaseItem owner, ImageType type, int index, Size size, CancellationToken cancellationToken)
    {
        var image = owner.GetImageInfo(type, index);
        if (image is null || !image.IsLocalFile) return false;
        // Field for field what `ImageController.GetImageInternal` builds for the same query, so the cache key is the same.
        var options = new ImageProcessingOptions
        {
            ImageIndex = index,
            Image = image,
            Item = owner,
            ItemId = owner.Id,
            MaxWidth = size.MaxWidth,
            FillWidth = size.FillWidth,
            Quality = size.Quality,
            PercentPlayed = 0,
            SupportedOutputFormats = BrowserFormats
        };
        await one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var watch = Stopwatch.StartNew();
            await images.ProcessImage(options).ConfigureAwait(false);
            var took = watch.Elapsed;
            if (took <= Hit) return false;
            // Low priority: idle as long as the picture took, so the server's own work and a page's requests come first. The pause is
            // held inside the shared turn (Astra review, finding 8), so the import's worker and the daily pass share one budget
            // instead of encoding by turns while the other rests.
            await Task.Delay(took, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            one.Release();
        }
    }

    private readonly record struct Size(int Quality, int? MaxWidth = null, int? FillWidth = null);
}

/// <summary>
/// Prepares the first-look pictures of every movie and series and their episodes (<see cref="TitlePictures"/>). Pictures in the cache
/// are found and skipped, so a run after the first only makes what is missing: Jellyfin's cache cleanup removes resized pictures 30
/// days after they were made, and the daily run puts the ones a title page asks for back.
/// </summary>
public sealed class TitlePicturesTask(ILibraryManager library, TitlePictures pictures, ILogger<TitlePicturesTask> logger) : IScheduledTask
{
    /// <inheritdoc />
    public string Name => "Prepare JellyfinMod title pictures";

    /// <inheritdoc />
    public string Key => "JellyfinModTitlePictures";

    /// <inheritdoc />
    public string Description => "Makes, one at a time, the resized pictures a title page asks for, so its first look comes from the image cache.";

    /// <inheritdoc />
    public string Category => "JellyfinMod";

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        // Jellyfin first runs an interval task an hour after it starts, then every 24 hours: never during start-up.
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(24).Ticks };
    }

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var titles = library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
            Recursive = true,
            IsVirtualItem = false,
            OrderBy = [(ItemSortBy.DateCreated, SortOrder.Descending)]
        });
        var made = 0;
        for (var index = 0; index < titles.Count; index++)
        {
            try
            {
                made += await pictures.PrepareAsync(titles[index], true, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
            {
                logger.LogDebug(error, "JellyfinMod could not prepare the pictures of {Name}", titles[index].Name);
            }

            progress.Report(100.0 * (index + 1) / titles.Count);
        }

        logger.LogInformation("JellyfinMod prepared {Made} title pictures for {Titles} titles", made, titles.Count);
    }
}

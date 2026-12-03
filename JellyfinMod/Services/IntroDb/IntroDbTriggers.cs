using System.Collections.Concurrent;
using System.Threading.Channels;
using JellyfinMod.Data;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Episode = MediaBrowser.Controller.Entities.TV.Episode;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services.IntroDb;

/// <summary>
/// Looks a title up as soon as it arrives, besides Jellyfin's own Media Segment Scan every 12 hours (plan §3.3): a movie when it
/// is added, an episode once its series has a TVDB or TMDB id, and either again when its metadata is downloaded. It runs
/// Jellyfin's own segment pass for the item in the background, outside the library's event callback. Nothing is asked on
/// playback start. On its first start it also borrows the stock plugin's API key (IDB4).
/// </summary>
public sealed class IntroDbTriggers(ILibraryManager library, IMediaSegmentManager segments, DatabaseInitializer readiness,
    IntroDbStockPlugin stock, ILogger<IntroDbTriggers> logger) : BackgroundService
{
    private readonly Channel<Guid> _queue = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<Guid, byte> _pending = new();

    /// <inheritdoc />
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        library.ItemAdded += OnItemAdded;
        library.ItemUpdated += OnItemUpdated;
        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc />
    public override Task StopAsync(CancellationToken cancellationToken)
    {
        library.ItemAdded -= OnItemAdded;
        library.ItemUpdated -= OnItemUpdated;
        _queue.Writer.TryComplete();
        return base.StopAsync(cancellationToken);
    }

    private void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        if (e.Item is Movie || e.Item is Episode { Series: { } series } && HasSeriesIds(series)) Enqueue(e.Item);
    }

    private void OnItemUpdated(object? sender, ItemChangeEventArgs e)
    {
        if (e.UpdateReason.HasFlag(ItemUpdateType.MetadataDownload) && e.Item is Movie or Episode) Enqueue(e.Item);
    }

    private static bool HasSeriesIds(Series series) => series.HasProviderId(MetadataProvider.Tvdb) || series.HasProviderId(MetadataProvider.Tmdb);

    private void Enqueue(BaseItem item)
    {
        var settings = Plugin.Instance?.Configuration;
        if (settings is null || !settings.IntroDbEnabled || !IntroDbSegmentProvider.IsCandidate(item)) return;
        if (_pending.TryAdd(item.Id, 0)) _queue.Writer.TryWrite(item.Id);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // First start: borrow the stock plugin's API key when JellyfinMod has none, and say so in the notifications bar (IDB4),
        // once JellyfinMod's database is ready for that row.
        try
        {
            for (var wait = 0; !readiness.IsReady && wait < 600; wait++) await Task.Delay(100, stoppingToken).ConfigureAwait(false);
            await stock.BorrowKeyAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
        {
            logger.LogWarning("Borrowing the TheIntroDB plugin's API key failed: {ErrorType}", error.GetType().Name);
        }

        await foreach (var id in _queue.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            _pending.TryRemove(id, out _);
            try
            {
                for (var wait = 0; !readiness.IsReady && wait < 600; wait++) await Task.Delay(100, stoppingToken).ConfigureAwait(false);
                // The stock plugin has its own triggers while it runs; the provider would only stand aside.
                if (stock.IsLoaded || Plugin.Instance?.Configuration.IntroDbEnabled != true) continue;
                // Jellyfin's scan reads only local files that exist; so does this.
                if (library.GetItemById(id) is not { } item || !item.IsFileProtocol || !File.Exists(item.Path)) continue;
                await segments.RunSegmentPluginProviders(item, library.GetLibraryOptions(item), false, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                logger.LogWarning("Looking up skip times for item {ItemId} failed: {ErrorType}", id, error.GetType().Name);
            }
        }
    }
}

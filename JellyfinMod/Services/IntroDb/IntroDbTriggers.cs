using System.Collections.Concurrent;
using System.Threading.Channels;
using Jellyfin.Data.Enums;
using JellyfinMod.Api;
using JellyfinMod.Data;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Episode = MediaBrowser.Controller.Entities.TV.Episode;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services.IntroDb;

/// <summary>
/// Looks a title up as soon as it arrives, besides Jellyfin's own Media Segment Scan every 12 hours (plan §3.3): a movie when it
/// is added, an episode once its series has a TVDB or TMDB id, and either again when its file is read or its metadata downloaded. It runs
/// Jellyfin's own segment pass for the item in the background, outside the library's event callback. Nothing is asked on
/// playback start. On its first start it also borrows the stock plugin's API key (IDB4) and turns other segment providers off
/// for Movies and Shows (IDB5).
/// </summary>
public sealed class IntroDbTriggers(ILibraryManager library, IMediaSegmentManager segments, DatabaseInitializer readiness,
    IntroDbStockPlugin stock, IEnumerable<IMediaSegmentProvider> providers, IServiceScopeFactory scopes, ILogger<IntroDbTriggers> logger)
    : BackgroundService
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
        // MetadataImport is the file itself read: its length, which a lookup waits for (idb.r2).
        if ((e.UpdateReason & (ItemUpdateType.MetadataDownload | ItemUpdateType.MetadataImport)) != 0 && e.Item is Movie or Episode) Enqueue(e.Item);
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

        try
        {
            await TurnOffOtherProvidersAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
        {
            logger.LogWarning("Turning other media segment providers off failed: {ErrorType}", error.GetType().Name);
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

    /// <summary>
    /// Another media segment provider beside TheIntroDB gives an episode two intros (IDB5, user 2026-12-03). So on a start each
    /// other provider is turned off in every Movies and Shows library, as Library › Edit would, and the administrators are told
    /// once. Once per provider name: one the administrator turns back on stays on. Its rows stay in Jellyfin's database, only
    /// unused. Nothing happens while the stock plugin is loaded, because JellyfinMod stands aside then. Jellyfin 12.4 has no
    /// provider of its own; every other one comes from a plugin.
    /// </summary>
    private async Task TurnOffOtherProvidersAsync(CancellationToken cancellationToken)
    {
        if (stock.IsLoaded) return;
        var handled = Plugin.Instance!.Configuration.IntroDbOtherProvidersHandled;
        var names = providers.Select(provider => provider.Name)
            .Where(name => !string.Equals(name, IntroDbSegmentProvider.ProviderName, StringComparison.OrdinalIgnoreCase) &&
                !handled.Contains(name, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (names.Length == 0) return;
        var folders = library.GetVirtualFolders()
            .Where(folder => folder.CollectionType is CollectionTypeOptions.movies or CollectionTypeOptions.tvshows)
            .Select(folder => Guid.TryParse(folder.ItemId, out var id) ? library.GetItemById<CollectionFolder>(id) : null)
            .OfType<CollectionFolder>().ToArray();
        // No Movies or Shows library yet: nothing to turn off, so the names are left for the next start.
        if (folders.Length == 0) return;
        var turnedOff = new List<string>();
        foreach (var folder in folders)
        {
            var options = folder.GetLibraryOptions();
            var added = names.Where(name => !options.DisabledMediaSegmentProviders.Contains(name, StringComparer.OrdinalIgnoreCase)).ToArray();
            if (added.Length == 0) continue;
            options.DisabledMediaSegmentProviders = [.. options.DisabledMediaSegmentProviders, .. added];
            folder.UpdateLibraryOptions(options);
            turnedOff.AddRange(added);
        }

        await using (await SettingsMutationGate.AcquireAsync(cancellationToken).ConfigureAwait(false))
        {
            var configuration = Plugin.Instance.Configuration;
            configuration.IntroDbOtherProvidersHandled = [.. configuration.IntroDbOtherProvidersHandled, .. names];
            Plugin.Instance.UpdateConfiguration(configuration);
        }

        var said = names.Where(name => turnedOff.Contains(name, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (said.Length == 0) return;
        var list = said.Length == 1 ? said[0] : string.Join(", ", said[..^1]) + " and " + said[^1];
        logger.LogInformation("JellyfinMod turned off the media segment providers {Providers} for Movies and Shows", list);
        using var scope = scopes.CreateScope();
        await NotificationStore.SystemAsync(scope.ServiceProvider.GetRequiredService<ModDbContext>(), "introdb.other-provider-off",
            "Other Skip Times Turned Off",
            $"{list} {(said.Length == 1 ? "was" : "were")} turned off for Movies and Shows so episodes don't get two intros. Turn it back on in each library's settings.",
            "introdb", cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}

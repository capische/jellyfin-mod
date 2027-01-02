using JellyfinMod.Api.Filters;
using JellyfinMod.Data;
using JellyfinMod.Services;
using JellyfinMod.Services.Acquisition;
using JellyfinMod.Services.Automation;
using JellyfinMod.Services.Import;
using JellyfinMod.Services.IntroDb;
using JellyfinMod.Services.Placeholders;
using JellyfinMod.Services.Ratings;
using JellyfinMod.Services.Trakt;
using JellyfinMod.Services.Web;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Mvc;
using MediaBrowser.Controller.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JellyfinMod;

/// <summary>
/// Registers this plugin's services into the host's own container.
/// </summary>
/// <remarks>
/// Some host services are scoped rather than singleton, so nothing registered here may capture
/// one in a singleton. The database context is transient for the same reason.
/// </remarks>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost)
    {
        services.AddTransient(_ =>
            new ModDbContext(Path.Combine(Plugin.Instance!.DataPath, "jellyfinmod.db")));
        services.AddTransient<LibraryAccess>();
        services.AddTransient<CatalogSortName>();
        services.AddSingleton<ReconciliationLibraryLock>();
        services.AddSingleton<ReconciliationRunGate>();
        services.AddSingleton<RetentionExecutionGate>();
        services.AddSingleton<RetentionRunGate>();
        services.AddSingleton<MediaStorageIdentity>();
        services.AddSingleton<UnixFileInspector>();
        services.AddTransient<ReconciliationService>();
        services.AddTransient<JellyfinNativeTitleSource>();
        services.AddTransient<CatalogBackfillRunner>();
        services.AddTransient<JellyfinItemReconciliationRunner>();
        services.AddTransient<RetentionPolicyService>();
        services.AddSingleton(_ => new RetentionConfigurationSource(() => Plugin.Instance!.Configuration,
            configuration => Plugin.Instance!.UpdateConfiguration(configuration)));
        services.AddSingleton(provider => new SettingsXmlImportSource(provider.GetRequiredService<RetentionConfigurationSource>()));
        services.AddTransient<RetentionCompletionService>();
        services.AddTransient<RetentionEvaluator>();
        services.AddTransient<RetentionPreviewService>();
        services.AddTransient<RetentionLiveCheck>();
        services.AddTransient<RetentionExecutor>();
        services.AddTransient<RetentionRunner>();
        services.AddTransient(provider => new TransmissionSeedClient(
            provider.GetRequiredService<IHttpClientFactory>(), () => Plugin.Instance!.Configuration,
            provider.GetRequiredService<UnixFileInspector>(), provider.GetRequiredService<ILogger<TransmissionSeedClient>>(),
            provider.GetRequiredService<AcquisitionSecretStore>()));
        services.AddSingleton(TimeProvider.System);
        // Jellyfin's own TMDb connection, used when no TMDB token is saved (P1.FU13); bound once, at first use.
        services.AddSingleton<JellyfinTmdb>();
        services.AddTransient(provider => new TmdbClient(provider.GetRequiredService<IHttpClientFactory>(),
            () => Plugin.Instance!.Configuration, provider.GetRequiredService<ILogger<TmdbClient>>(),
            provider.GetRequiredService<AcquisitionSecretStore>(), () => provider.GetRequiredService<ModDbContext>(),
            jellyfin: provider.GetRequiredService<JellyfinTmdb>()));
        services.AddSingleton(provider => new TmdbTitleCache(Path.Combine(Plugin.Instance!.CachePath, "tmdb"),
            provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<TmdbTitleCache>>()));
        AcquisitionServices.Add(services, () => Plugin.Instance!.DataPath);
        ImportServices.Add(services);
        AutomationServices.Add(services);
        RatingsServices.Add(services, () => Plugin.Instance!.Configuration);
        services.AddSingleton(provider => new WebBundleStore(
            Plugin.Instance!.DataPath,
            Path.GetDirectoryName(typeof(Plugin).Assembly.Location) ?? Plugin.Instance!.DataPath,
            provider.GetRequiredService<ILogger<WebBundleStore>>()));
        services.AddSingleton<TakeoverHistory>();
        services.AddSingleton(provider => new WebRootTakeover(
            Plugin.Instance!.DataPath,
            provider.GetRequiredService<WebBundleStore>(),
            provider.GetRequiredService<ILogger<WebRootTakeover>>(),
            provider.GetRequiredService<IServerConfigurationManager>().GetNetworkConfiguration().BaseUrl,
            provider.GetRequiredService<TakeoverHistory>().RecordAsync));
        services.AddSingleton(provider => new PluginRepository(
            Path.GetDirectoryName(typeof(Plugin).Assembly.Location) ?? Plugin.Instance!.DataPath,
            Plugin.Instance!.DataPath,
            provider.GetRequiredService<ILogger<PluginRepository>>()));
        // The database first: the takeover's first patch writes its history row (§4.6 "after the database is ready").
        services.AddSingleton<DatabaseInitializer>();
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<DatabaseInitializer>());
        services.AddSingleton<IHostedService, WebBundleInstaller>();
        AcquisitionServices.AddHostedServices(services);
        ImportServices.AddHostedServices(services);
        services.AddSingleton<LibraryEventListener>();
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<LibraryEventListener>());
        services.AddSingleton<RetentionEventListener>();
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<RetentionEventListener>());
        // Before anything that makes a placeholder: the Trakt plugin never sends one (prod safety review 2, finding 1).
        services.AddSingleton<TraktPlaceholderGuard>();
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<TraktPlaceholderGuard>());
        // The Trakt indicator (P7.Q16): a listener of its own for the history JellyfinMod's import brings (Phase 14).
        services.AddSingleton<IHostedService, TraktObservationListener>();
        // Settings › Trakt's per-title Activity (Phase 13, kept by Phase 14).
        services.AddSingleton<TraktActivityLog>();
        // JellyfinMod's own Trakt client (Phase 14, D186): each person's sign-in, its tokens in the secret store, and the stock
        // plugin read from the host's plugin list only.
        services.AddSingleton<TraktStockPlugin>();
        services.AddSingleton<TraktClient>();
        services.AddSingleton<TraktAccounts>();
        services.AddSingleton<TraktImport>();
        services.AddSingleton<TraktCollection>();
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<TraktCollection>());
        services.AddSingleton<TraktSyncService>();
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<TraktSyncService>());
        services.AddSingleton<IHostedService, TraktSendService>();
        // Placeholders for missing episodes (P1.FU24, P1.FU30): the item store, and the filter that keeps stock apps from
        // offering or playing them. The filter shapes every stock controller's answers; MVC is configured after this runs.
        services.AddTransient<PlaceholderService>();
        // The administrator's watched restore from retention history (P1.FU27).
        services.AddTransient<PlaceholderWatchedRestore>();
        // The stubs line's .disc stubs go once, before any placeholder item is made (review P1-1).
        services.AddSingleton<IHostedService, PlaceholderStubCleanup>();
        services.AddSingleton<IHostedService, PlaceholderItemListener>();
        services.AddSingleton<IHostedService, PlaceholderBackfillStarter>();
        // A fresh install fills its catalog a minute after start, not at the next library scan (2026-11-25).
        services.AddSingleton<IHostedService, CatalogBackfillStarter>();
        // After each catalog reconcile, every series' TMDB episode list is loaded in the background (2026-11-26).
        services.AddSingleton<EpisodeListPreloader>();
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<EpisodeListPreloader>());
        // Home's New Releases, Continue Watching and Start Watching, built per user and kept in memory until an event changes them
        // (the user, 2026-11-28).
        services.AddTransient<NewReleasesBuilder>();
        services.AddTransient<HomeRowsBuilder>();
        services.AddTransient<LeanItemQueries>();
        services.AddTransient<DiskSpaceReader>();
        services.AddTransient<DiskSpaceTitles>();
        services.AddSingleton<HomeRowsCache>();
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<HomeRowsCache>());
        // A delete in Jellyfin brings the title's placeholders back at once (P1.FU29, P4.FU12), and a real item that arrives
        // takes its placeholder's place (P1.FU30).
        services.AddSingleton<IHostedService, DeleteRepair>();
        services.AddSingleton<IHostedService, PlaceholderItemRepair>();
        // The clients hear of a plugin change at once, through Jellyfin's own LibraryChanged message (P4.FU12).
        services.AddSingleton<LibraryNotifications>();
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<LibraryNotifications>());
        // A title's first-look pictures are made in the background when they land or change, and daily for the library (P5.FU11).
        services.AddSingleton<TitlePictures>();
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<TitlePictures>());
        // Every open websocket connection and its own user, so the queue reaches each tab and never another account (Astra review).
        services.AddSingleton<QueueSockets>();
        services.AddSingleton<IWebSocketListener>(provider => provider.GetRequiredService<QueueSockets>());
        // The problems the bell lists while they last, checked beside its reads (ip.43).
        services.AddSingleton<NotificationChecks>();
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<NotificationChecks>());
        services.AddSingleton<QueuePush>();
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<QueuePush>());
        // Jellyfin holds the files the import links at once, by its own folder validation (P4.FU12).
        services.AddSingleton<FolderRefresh>();
        services.AddSingleton<IMediaDiscovery>(provider => provider.GetRequiredService<FolderRefresh>());
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<FolderRefresh>());
        services.AddSingleton<PlaceholderSyncQueue>();
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<PlaceholderSyncQueue>());
        services.AddSingleton<PlaceholderFilter>();
        services.Configure<MvcOptions>(options => options.Filters.AddService<PlaceholderFilter>());
        // The stock Trakt plugin's settings leave placeholders out wherever they change (prod safety fixes review, P1 4).
        services.AddSingleton<TraktExclusionFilter>();
        services.Configure<MvcOptions>(options => options.Filters.AddService<TraktExclusionFilter>());
        // Ratings (Phase 9): manual refreshes run in the background, through the daily task's gate and budget.
        RatingsServices.AddHostedServices(services);
        // TheIntroDB (IDB1): a media segment provider named like the stock plugin's, so it keeps its rows, and the arrival triggers.
        services.AddSingleton<IntroDbStockPlugin>();
        services.AddSingleton(provider => new IntroDbClient(provider.GetRequiredService<IHttpClientFactory>(), () => Plugin.Instance!.Configuration,
            provider.GetRequiredService<ILogger<IntroDbClient>>(), provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IntroDbSegmentProvider>();
        services.AddSingleton<IMediaSegmentProvider>(provider => provider.GetRequiredService<IntroDbSegmentProvider>());
        services.AddSingleton<IHostedService, IntroDbTriggers>();
    }
}

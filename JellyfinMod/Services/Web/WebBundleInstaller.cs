using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using MediaBrowser.Controller;

namespace JellyfinMod.Services.Web;

/// <summary>
/// Installs the packaged web bundle once, at startup, before anything asks to be served (P7.S3).
/// </summary>
/// <remarks>
/// Extraction failure is never fatal. A server whose plugin cannot unpack its interface still runs Jellyfin, and
/// the reason is reported through Health rather than through a crash on boot.
/// </remarks>
public sealed class WebBundleInstaller(
    WebBundleStore store,
    WebRootTakeover takeover,
    PluginRepository repository,
    IApplicationPaths paths,
    ILogger<WebBundleInstaller> logger) : IHostedService
{
    /// <summary>The installer this server started, for the plugin's uninstall (it has no services of its own).</summary>
    internal static WebBundleInstaller? Running { get; private set; }

    /// <summary>
    /// Puts the host's own index.html back as the plugin is removed (prod safety review 2, finding 9): the verified pristine copy
    /// replaces the patched document. When that cannot be done, nothing is written and the recovery copies stay where they are.
    /// </summary>
    internal Task<TakeoverState> RestoreForUninstallAsync() =>
        takeover.ReconcileAsync(false, (paths as IServerApplicationPaths)?.WebPath, "uninstall", CancellationToken.None);

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        Running = this;
        try
        {
            var configuration = Plugin.Instance?.Configuration;
            // The bundles the live page loads, and the one its recorded patch names, stay (prod safety fixes review, P2 8; Codex
            // round 3, P2 6). An interrupted update is finished by the reconcile below, which re-renders the plugin's own page.
            var webPath = (paths as IServerApplicationPaths)?.WebPath;
            var kept = takeover.KeptBundleIds(webPath);
            await store.InstallAsync(configuration?.WebBundleGraceDays ?? 14, cancellationToken, kept, prune: kept is not null).ConfigureAwait(false);

            // Reconciled at every startup, not only when something changed: a host upgrade replaces index.html
            // behind our back, and a container recreate resets the whole web directory.
            await takeover.ReconcileAsync(
                configuration?.UiTakeoverEnabled ?? true,
                (paths as IServerApplicationPaths)?.WebPath,
                "startup",
                cancellationToken).ConfigureAwait(false);

            // Built here rather than on the first Dashboard visit, so opening the plugin page is not the thing
            // that pays for zipping the package.
            await repository.PublishAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogError(error, "JellyfinMod could not install its web bundle; the stock interface is unchanged");
        }
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

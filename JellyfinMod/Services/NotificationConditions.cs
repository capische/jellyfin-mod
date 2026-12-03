using System.Globalization;
using JellyfinMod.Api;
using JellyfinMod.Data;
using JellyfinMod.Services.Acquisition;
using JellyfinMod.Services.Automation;
using JellyfinMod.Services.Import;
using MediaBrowser.Controller;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services;

/// <summary>
/// The problems the notifications bar lists for as long as they last (nm, the user 2026-12-02: "move all jellyfin / jellyfinmod
/// messages into bar"; workspace <c>reviews/notifications/messages/PROPOSAL.md</c>, rows 2–7): checked when a list is read and
/// written as System rows through <see cref="NotificationStore.ConditionAsync"/>, so a row appears when its problem is first found,
/// stays while it holds and goes when it clears, all of them for administrators and checked on an administrator's read. A person's
/// Trakt sign-in row is Phase 14's (<c>TraktAccounts</c>, written when it happens). A check whose service the host lacks, or that
/// fails, leaves its row as it is.
/// </summary>
public static class NotificationConditions
{
    /// <summary>How long a reachability probe of the download client answers for (a timeout too), so the bell does not knock on every read.</summary>
    private static readonly TimeSpan ProbeKept = TimeSpan.FromMinutes(1);

    /// <summary>How long a probe may take before it counts as no answer (the row stays as it was).</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    private static readonly Lock ProbeGate = new();
    private static (Guid Client, int Revision, DateTime At, bool? Reachable)? _probe;

    /// <summary>Checks the conditions the reader may see and brings their rows up to date.</summary>
    public static async Task EvaluateAsync(IServiceProvider services, ModDbContext database, bool administrator, ILogger logger,
        CancellationToken cancellationToken)
    {
        if (!administrator) return;
        await CheckAsync("restart", () => RestartAsync(services, database, cancellationToken), logger).ConfigureAwait(false);
        await CheckAsync("setup", () => SetupAsync(services, database, cancellationToken), logger).ConfigureAwait(false);
        await CheckAsync("automation", () => AutomationAsync(services, database, cancellationToken), logger).ConfigureAwait(false);
        await CheckAsync("client", () => ClientAsync(services, database, cancellationToken), logger).ConfigureAwait(false);
    }

    private static async Task CheckAsync(string name, Func<Task> check, ILogger logger)
    {
        try
        {
            await check().ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException and not OperationCanceledException)
        {
            logger.LogDebug("JellyfinMod left the {Condition} notification as it was: {Error}", name, error.Message);
        }
    }

    /// <summary>Row 7: Jellyfin is waiting for a restart (a plugin installed or updated, or a setting that needs one).</summary>
    private static async Task RestartAsync(IServiceProvider services, ModDbContext database, CancellationToken cancellationToken)
    {
        if (services.GetService<IServerApplicationHost>() is not { } host) return;
        await NotificationStore.ConditionAsync(database, "condition.restart", host.HasPendingRestart, "Restart Jellyfin to finish",
            "A plugin or a setting changed. Playback stops while it restarts.", href: "#/dashboard", cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Row 6: setup is neither complete nor dismissed (the Home banner it replaces had the same rule).</summary>
    private static async Task SetupAsync(IServiceProvider services, ModDbContext database, CancellationToken cancellationToken)
    {
        var setup = await SettingsController.ReadSetupAsync(services, database, cancellationToken).ConfigureAwait(false);
        var open = setup.Steps.Count(step => !step.Optional && step.Status != "done");
        await NotificationStore.ConditionAsync(database, "condition.setup", !setup.Complete && setup.DismissedAt is null,
            "Finish setting up JellyfinMod", $"{open} {(open == 1 ? "step" : "steps")} left before titles can be grabbed.",
            href: "#/catalog/settings/setup", cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Rows 2 and 4, while automation runs (only automation keeps the free-space floor, and a paused run is what finds the indexers
    /// not ready): from the status the Queue's automation line reads.
    /// </summary>
    private static async Task AutomationAsync(IServiceProvider services, ModDbContext database, CancellationToken cancellationToken)
    {
        if (services.GetService<AutomationStatusService>() is not { } automation) return;
        var status = await automation.StatusAsync(cancellationToken).ConfigureAwait(false);
        var floor = status.Budgets.FreeFloorBytes is { } bytes ? (bytes / 1e9).ToString("0", CultureInfo.InvariantCulture) + " GB" : "the floor";
        await NotificationStore.ConditionAsync(database, "condition.disk", status.Enabled && status.PausedReasons.Contains(AutomationReasons.FreeSpaceFloor),
            "Disk space is low", $"Free space is below the floor you set ({floor}), so automation stopped grabbing.", "automation",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await NotificationStore.ConditionAsync(database, "condition.indexers",
            status.Enabled && status.PausedReasons.Contains(AutomationReasons.AcquisitionNotReady), "Indexers are not ready",
            "Automation is paused until Prowlarr’s indexers or the download client answer.", "indexers", cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Row 3: the selected download client does not answer, whether or not automation runs. The client snapshot the Queue and the
    /// import monitor share is used while it is fresh; otherwise one probe, kept a minute. A probe that times out decides nothing.
    /// </summary>
    private static async Task ClientAsync(IServiceProvider services, ModDbContext database, CancellationToken cancellationToken)
    {
        var acquisition = services.GetRequiredService<AcquisitionConfiguration>();
        var state = await acquisition.GetStateAsync(database, cancellationToken).ConfigureAwait(false);
        bool? reachable = null;
        if (state.Client is { Enabled: true } client)
        {
            var now = DateTime.UtcNow;
            if (services.GetService<ClientSnapshotCache>()?.Latest(client.Id) is { } snapshot && now - snapshot.CheckedAt <= TimeSpan.FromMinutes(2))
                reachable = snapshot.Reachable;
            else
                reachable = await ProbeAsync(services, acquisition, client, now, cancellationToken).ConfigureAwait(false);
            if (reachable is null) return;
        }

        await NotificationStore.ConditionAsync(database, "condition.client", reachable == false, "Download client is offline",
            "Downloads cannot start or be followed until it answers.", "client", cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool?> ProbeAsync(IServiceProvider services, AcquisitionConfiguration acquisition, AcquisitionDownloadClient client,
        DateTime now, CancellationToken cancellationToken)
    {
        lock (ProbeGate)
        {
            if (_probe is { } kept && kept.Client == client.Id && kept.Revision == client.Revision && now - kept.At <= ProbeKept) return kept.Reachable;
        }

        if (services.GetService<DownloadClientDrivers>()?.Get(client.Kind) is not { } driver) return null;
        bool? reachable;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeout);
        try
        {
            await driver.ProbeAsync(await acquisition.ConnectAsync(client, timeout.Token).ConfigureAwait(false), timeout.Token).ConfigureAwait(false);
            reachable = true;
        }
        catch (Exception error) when (error is DownloadClientRejectedException or DownloadClientUnavailableException or HttpRequestException)
        {
            reachable = false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // No answer in time decides nothing, and is kept the minute too: a host that drops packets costs one wait a minute, not one a read.
            reachable = null;
        }

        lock (ProbeGate) _probe = (client.Id, client.Revision, now, reachable);
        return reachable;
    }
}

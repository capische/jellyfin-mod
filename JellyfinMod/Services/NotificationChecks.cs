using JellyfinMod.Data;
using JellyfinMod.Services.Import;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services;

/// <summary>
/// Runs the <see cref="NotificationConditions"/> in the background, so reading the bell only reads (ip.43): at the server's start,
/// when an app connects, before it asks for the list, and each minute while one is connected. An administrator's read asks for a check when the last one is
/// older, without waiting for it; only a read that follows a saved setting waits, so the row of a problem just settled is gone from it.
/// </summary>
public sealed class NotificationChecks(IServiceScopeFactory scopes, DatabaseInitializer readiness, TimeProvider time,
    ILogger<NotificationChecks> logger, QueueSockets? sockets = null) : IHostedService, IDisposable
{
    /// <summary>How long a check answers for.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    // Counts the saves of a setting the conditions read; a check answers for the ones made before it began.
    private static long _saved;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _checkedSaves;
    private DateTimeOffset _checkedAt;
    private ITimer? _timer;

    /// <summary>A setting the conditions read was saved (the plugin's settings, download clients, indexers, quality profiles).</summary>
    public static void SettingsSaved() => Interlocked.Increment(ref _saved);

    /// <summary>Called by an administrator's read of the list: waits for a check only when a setting was saved since the last.</summary>
    public Task ReadingAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Read(ref _saved) != Interlocked.Read(ref _checkedSaves)) return CheckAsync(cancellationToken);
        CheckInBackground();
        return Task.CompletedTask;
    }

    /// <summary>Checks every condition now and brings its row up to date.</summary>
    public async Task CheckAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await CheckHeldAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task CheckHeldAsync(CancellationToken cancellationToken)
    {
        var saved = Interlocked.Read(ref _saved);
        using var scope = scopes.CreateScope();
        await NotificationConditions.EvaluateAsync(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ModDbContext>(), logger,
            cancellationToken).ConfigureAwait(false);
        Interlocked.Exchange(ref _checkedSaves, saved);
        _checkedAt = time.GetUtcNow();
    }

    /// <summary>Starts a check when the last one is older than <see cref="Interval"/> and none is running.</summary>
    private void CheckInBackground()
    {
        if (readiness.IsReady && time.GetUtcNow() - _checkedAt >= Interval && _gate.Wait(0)) _ = Task.Run(async () =>
        {
            try
            {
                await CheckHeldAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                logger.LogDebug("JellyfinMod could not check the notification conditions; the next check tries again: {Error}", error.Message);
            }
            finally
            {
                _gate.Release();
            }
        });
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (sockets is not null) sockets.Opened += CheckInBackground;
        if (Plugin.Instance is { } plugin) plugin.ConfigurationChanged += OnConfiguration;
        // Once at the server's start, so a row of before it (a restart that was pending) is not read again; then while an app is connected.
        _timer = time.CreateTimer(_ =>
        {
            if (_checkedAt == default || sockets?.Open().Count > 0) CheckInBackground();
        }, null, TimeSpan.Zero, Interval);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (sockets is not null) sockets.Opened -= CheckInBackground;
        if (Plugin.Instance is { } plugin) plugin.ConfigurationChanged -= OnConfiguration;
        _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        return Task.CompletedTask;
    }

    private void OnConfiguration(object? sender, BasePluginConfiguration args) => SettingsSaved();

    /// <inheritdoc />
    public void Dispose() => _timer?.Dispose();
}

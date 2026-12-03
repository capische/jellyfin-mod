using System.Xml;
using System.Xml.Linq;
using JellyfinMod.Api;
using JellyfinMod.Data;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services.IntroDb;

/// <summary>
/// The stock TheIntroDB plugin as Jellyfin's own plugin list reports it (plan §3.2, Q2). <c>active</c>: a copy is enabled and a
/// copy is loaded (after an automatic update the loaded copy is Superseded and the new one is Active until a restart, and the
/// plugin still runs); <c>turned_off</c>: a copy is loaded and none is enabled, so it still runs until Jellyfin restarts;
/// <c>none</c>: absent, or disabled and not loaded. Of the plugin's files JellyfinMod reads one value: its API key, borrowed
/// once (IDB4, user 2026-12-01, which supersedes plan §3.2's "never its settings or files").
/// </summary>
public sealed class IntroDbStockPlugin(IPluginManager plugins, IApplicationPaths paths, AcquisitionSecretStore secrets, IServiceScopeFactory scopes,
    ILogger<IntroDbStockPlugin> logger)
{
    /// <summary>Where a borrowed key came from, as Settings › TheIntroDB names it.</summary>
    public const string BorrowedFrom = "TheIntroDB plugin";

    /// <summary>The id of <c>TheIntroDB/jellyfin-plugin</c> (its manifest's guid).</summary>
    public static readonly Guid PluginId = Guid.Parse("c9e41b95-63e4-45e2-9db6-b83df21ae5e7");

    /// <summary>Gets the state: <c>active</c>, <c>turned_off</c> or <c>none</c>.</summary>
    public string State
    {
        get
        {
            var copies = Copies() ?? [];
            if (!copies.Any(plugin => plugin.Instance is not null)) return "none";
            return copies.Any(plugin => plugin.Manifest.Status == PluginStatus.Active) ? "active" : "turned_off";
        }
    }

    /// <summary>
    /// Gets a value indicating whether the plugin's assembly is loaded. While it is, its provider (also named "TheIntroDB")
    /// writes the same rows, so JellyfinMod's provider stands aside. A plugin list that cannot be read counts as loaded, so a
    /// doubt never makes two writers.
    /// </summary>
    public bool IsLoaded => Copies()?.Any(plugin => plugin.Instance is not null) ?? true;

    /// <summary>Turns the plugin off as the Dashboard's Disable does; it stops running at the next restart of Jellyfin.</summary>
    /// <returns>True when a copy was enabled and is now disabled.</returns>
    public bool TurnOff()
    {
        var changed = false;
        foreach (var plugin in (Copies() ?? []).Where(plugin => plugin.Manifest.Status is not PluginStatus.Disabled))
        {
            plugins.DisablePlugin(plugin);
            changed = true;
        }

        if (changed) logger.LogInformation("JellyfinMod turned the TheIntroDB plugin off; it stops at the next restart of Jellyfin");
        return changed;
    }

    /// <summary>
    /// The borrowed key while JellyfinMod still uses it: where it came from and when (UTC), or null once the key was changed or
    /// cleared, or when nothing was borrowed. Settings › TheIntroDB shows it under the key field.
    /// </summary>
    public static (string From, DateTime At)? BorrowedKey(PluginConfiguration configuration) =>
        configuration.IntroDbKeyBorrowedAt is { } at && configuration.IntroDbKeyBorrowedRef is { } borrowed && borrowed == configuration.IntroDbApiKeyRef
            ? (BorrowedFrom, at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : DateTime.SpecifyKind(at, DateTimeKind.Utc))
            : null;

    /// <summary>
    /// On any start with no TheIntroDB key of JellyfinMod's own and nothing borrowed before, takes the stock plugin's API key from
    /// its saved settings (<c>plugins/configurations/TheIntroDB.xml</c>, loaded or not) and stores it as a key typed in Settings
    /// is stored. After one borrow it never borrows again, so a key the administrator then changes or clears stays that way.
    /// Until a borrow happens the check repeats at every start: an administrator who clears a key they typed themselves gets the
    /// stock plugin's key at the next start. The key is never logged. The borrow is announced once, to administrators, as a System row of the notifications bar.
    /// </summary>
    public async Task BorrowKeyAsync(CancellationToken cancellationToken)
    {
        var configuration = Plugin.Instance!.Configuration;
        if (configuration.IntroDbApiKeyRef is not null || configuration.IntroDbKeyBorrowedAt is not null) return;
        var file = Path.Combine(paths.PluginConfigurationsPath, "TheIntroDB.xml");
        string? key;
        try
        {
            key = File.Exists(file) ? XDocument.Load(file).Root?.Element("ApiKey")?.Value.Trim() : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException)
        {
            logger.LogWarning("JellyfinMod could not read the TheIntroDB plugin's settings: {ErrorType}", error.GetType().Name);
            return;
        }

        if (string.IsNullOrEmpty(key) || key.Length > 1024) return;
        // As a save in Settings: under the settings gate, with a new revision, so a page loaded before it is asked to reload.
        await using var gate = await SettingsMutationGate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        configuration = Plugin.Instance.Configuration;
        if (configuration.IntroDbApiKeyRef is not null || configuration.IntroDbKeyBorrowedAt is not null) return;
        configuration.IntroDbApiKeyRef = await secrets.AddAsync(key, cancellationToken).ConfigureAwait(false);
        configuration.IntroDbKeyBorrowedRef = configuration.IntroDbApiKeyRef;
        configuration.IntroDbKeyBorrowedAt = DateTime.UtcNow;
        configuration.IntroDbRevision++;
        Plugin.Instance.UpdateConfiguration(configuration);
        logger.LogInformation("JellyfinMod borrowed an API key from the TheIntroDB plugin");
        // Only here, when the borrow happens: a later start never writes the row again, so it is not made new again.
        using var scope = scopes.CreateScope();
        await NotificationStore.SystemAsync(scope.ServiceProvider.GetRequiredService<ModDbContext>(), "introdb.key-borrowed", "TheIntroDB Key Borrowed",
            "JellyfinMod is using the API key from the TheIntroDB plugin. Change it in Settings › TheIntroDB.", "introdb",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private LocalPlugin[]? Copies()
    {
        try
        {
            // The host's list is live and mutable: copy it before reading.
            return plugins.Plugins.ToArray().Where(plugin => plugin.Id == PluginId).ToArray();
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or NullReferenceException)
        {
            logger.LogDebug(error, "JellyfinMod could not read the host's plugin list");
            return null;
        }
    }
}

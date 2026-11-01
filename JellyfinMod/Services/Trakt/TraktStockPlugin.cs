using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services.Trakt;

/// <summary>
/// The stock Trakt plugin as Jellyfin's own plugin list reports it (Phase 14, D186, D188). JellyfinMod reads only that list,
/// never the plugin's settings, tasks or tokens. <c>active</c>: enabled and loaded; <c>turned_off</c>: disabled while its
/// assembly is still loaded, so it still runs until Jellyfin restarts; <c>none</c>: absent, or disabled and not loaded.
/// </summary>
public sealed class TraktStockPlugin(IPluginManager plugins, ILogger<TraktStockPlugin> logger)
{
    /// <summary>The id of <c>jellyfin/jellyfin-plugin-trakt</c> (its <c>build.yaml</c> guid).</summary>
    public static readonly Guid PluginId = Guid.Parse("4fe3201e-d6ae-4f2e-8917-e12bda571281");

    /// <summary>Gets the state: <c>active</c>, <c>turned_off</c> or <c>none</c>.</summary>
    public string State
    {
        get
        {
            var copies = Copies();
            if (copies.Any(plugin => plugin.Manifest.Status == PluginStatus.Active && plugin.Instance is not null)) return "active";
            return copies.Any(plugin => plugin.Instance is not null) ? "turned_off" : "none";
        }
    }

    /// <summary>
    /// Gets a value indicating whether the plugin's assembly is loaded. While it is, JellyfinMod sends nothing to Trakt for
    /// anyone except signing in (D188), because two writers would count each play twice.
    /// </summary>
    public bool IsLoaded => Copies().Any(plugin => plugin.Instance is not null);

    /// <summary>Turns the plugin off as the Dashboard's Disable does; it stops running at the next restart of Jellyfin.</summary>
    /// <returns>True when a copy was enabled and is now disabled.</returns>
    public bool TurnOff()
    {
        var changed = false;
        foreach (var plugin in Copies().Where(plugin => plugin.Manifest.Status is not PluginStatus.Disabled))
        {
            plugins.DisablePlugin(plugin);
            changed = true;
        }

        if (changed) logger.LogInformation("JellyfinMod turned the Trakt plugin off; it stops at the next restart of Jellyfin");
        return changed;
    }

    private LocalPlugin[] Copies()
    {
        try
        {
            // The host's list is live and mutable: copy it before reading.
            return plugins.Plugins.ToArray().Where(plugin => plugin.Id == PluginId).ToArray();
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or NullReferenceException)
        {
            logger.LogDebug(error, "JellyfinMod could not read the host's plugin list");
            return [];
        }
    }
}

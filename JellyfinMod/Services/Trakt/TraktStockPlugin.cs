using System.Collections;
using System.Reflection;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services.Trakt;

/// <summary>
/// The stock Trakt plugin as Jellyfin's own plugin list reports it (Phase 14, D186, D188). JellyfinMod reads only that list
/// and writes one thing in the plugin's settings, the placeholder exclusion (<see cref="ExcludePlaceholders"/>). <c>active</c>: enabled and loaded; <c>turned_off</c>: disabled while its
/// assembly is still loaded, so it still runs until Jellyfin restarts; <c>none</c>: absent, or disabled and not loaded.
/// </summary>
public sealed class TraktStockPlugin(IPluginManager plugins, ILogger<TraktStockPlugin> logger)
{
    /// <summary>The id of <c>jellyfin/jellyfin-plugin-trakt</c> (its <c>build.yaml</c> guid).</summary>
    public static readonly Guid PluginId = Guid.Parse("4fe3201e-d6ae-4f2e-8917-e12bda571281");

    /// <summary>The <c>Key</c> of the plugin's import task, which reads its settings when it starts.</summary>
    public const string SyncTaskKey = "TraktSyncFromTraktTask";

    /// <summary>The <c>Key</c> of the plugin's export task, which reads its settings when it starts.</summary>
    public const string ExportTaskKey = "TraktSyncLibraryTask";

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

    private readonly object _exclusionGate = new();
    private bool _exclusionUnsaved;

    /// <summary>
    /// Puts <see cref="Placeholders.PlaceholderItems.Scheme"/> in every Trakt user's excluded locations where it is missing, and
    /// saves the Trakt plugin's settings when that changed one; the only thing the plugin writes there. Every loaded copy counts,
    /// one disabled until the next restart included, as it still sends. True when no loaded copy would send a placeholder; false
    /// when one's settings do not have the shape of v31 to v33 or could not be saved.
    /// </summary>
    public bool ExcludePlaceholders()
    {
        lock (_exclusionGate)
        {
            try
            {
                foreach (var plugin in plugins.Plugins.ToArray().Where(candidate => candidate.Id == PluginId && candidate.Instance is not null))
                {
                    if (plugin.Instance is not IHasPluginConfiguration configured || configured.Configuration is not { } configuration ||
                        configuration.GetType().GetProperty("TraktUsers", BindingFlags.Public | BindingFlags.Instance)?.GetValue(configuration)
                            is not IEnumerable users)
                        return false;
                    var changed = 0;
                    foreach (var user in users)
                    {
                        if (user is null) continue;
                        var property = user.GetType().GetProperty("LocationsExcluded", BindingFlags.Public | BindingFlags.Instance);
                        if (property is null || property.PropertyType != typeof(string[]) || !property.CanWrite) return false;
                        var current = property.GetValue(user) as string[] ?? [];
                        if (current.Contains(Placeholders.PlaceholderItems.Scheme, StringComparer.OrdinalIgnoreCase)) continue;
                        property.SetValue(user, current.Append(Placeholders.PlaceholderItems.Scheme).ToArray());
                        changed++;
                    }

                    if (changed == 0 && !_exclusionUnsaved) continue;
                    // Excluded in memory already; a save that fails is tried again at the next check.
                    _exclusionUnsaved = true;
                    configured.UpdateConfiguration(configuration);
                    _exclusionUnsaved = false;
                    logger.LogInformation("JellyfinMod excluded its placeholders from the Trakt plugin for {Count} user(s)", changed);
                }

                return true;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                logger.LogDebug("JellyfinMod could not update the Trakt plugin's excluded locations: {Error}", error.GetType().Name);
                return false;
            }
        }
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

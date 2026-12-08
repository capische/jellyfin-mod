using System.Collections;
using System.Reflection;
using System.Text.Json;
using Jellyfin.Extensions.Json;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using Microsoft.AspNetCore.Http;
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
    /// Puts <see cref="Placeholders.PlaceholderItems.Scheme"/> in every Trakt user's excluded locations where it is missing, on the
    /// settings object the plugin runs with, in place, and saves that object when that changed one (prod safety fixes review, P2 6:
    /// never a captured copy, which would put back settings an administrator changed meanwhile). Every loaded copy counts, one
    /// disabled until the next restart included, as it still sends. True when no loaded copy would send a placeholder: every
    /// user's list in memory has the scheme, which the plugin reads at each send; a save that fails is tried again at the next
    /// call. False when one's settings do not have the shape of v31 to v33.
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
                        AddExclusion(configuration) is not { } changed)
                        return false;
                    if (changed == 0 && !_exclusionUnsaved) continue;
                    _exclusionUnsaved = true;
                    try
                    {
                        // BasePlugin's own save of the object it holds now, as the Trakt plugin saves after a sign-in. That save reads
                        // the object before it takes its lock (Codex round 3, P2 5), so settings an administrator installed meanwhile
                        // can be overwritten on disk by the older ones: while the object held afterwards is not the one held before
                        // the save, the one held now gets the exclusion and is saved again, at most three times, else the save is
                        // tried again at the next call.
                        var save = configured.GetType().GetMethod("SaveConfiguration", BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes)!;
                        for (var attempt = 1; ; attempt++)
                        {
                            var held = configured.Configuration;
                            save.Invoke(configured, null);
                            if (ReferenceEquals(configured.Configuration, held)) break;
                            if (AddExclusion(configured.Configuration) is null) return false;
                            if (attempt == 3) throw new IOException("The Trakt plugin's settings kept being replaced during the save.");
                        }

                        _exclusionUnsaved = false;
                        logger.LogInformation("JellyfinMod excluded its placeholders from the Trakt plugin for {Count} user(s)", changed);
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        logger.LogWarning("JellyfinMod excluded its placeholders from the Trakt plugin in memory but could not save its settings: {Error}",
                            (error.InnerException ?? error).GetType().Name);
                    }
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

    /// <summary>
    /// Rewrites a settings save for the Trakt plugin (<c>POST /Plugins/{id}/Configuration</c>) before Jellyfin reads it, so the
    /// settings it installs already leave placeholders out (prod safety fixes review, P1 4): the body is read as the plugin's
    /// settings type with Jellyfin's own JSON options, the scheme is added to every user's excluded locations, and the result
    /// replaces the body. False, with the body left as it was, when it could not be read or has another shape.
    /// </summary>
    public async Task<bool> ExcludeInSaveAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (Copies().Select(plugin => plugin.Instance).OfType<IHasPluginConfiguration>().FirstOrDefault() is not { } configured) return false;
        using var buffer = new MemoryStream();
        await request.Body.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        var original = buffer.ToArray();
        request.Body = new MemoryStream(original);
        try
        {
            if (JsonSerializer.Deserialize(original, configured.ConfigurationType, JsonDefaults.Options) is not { } configuration ||
                AddExclusion(configuration) is null)
                return false;
            var rewritten = JsonSerializer.SerializeToUtf8Bytes(configuration, configured.ConfigurationType, JsonDefaults.Options);
            request.Body = new MemoryStream(rewritten);
            request.ContentLength = rewritten.Length;
            return true;
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or ArgumentException or TargetInvocationException)
        {
            logger.LogDebug("JellyfinMod could not read a Trakt plugin settings save: {Error}", error.GetType().Name);
            return false;
        }
    }

    /// <summary>Adds the scheme to every user's excluded locations in one settings object; how many changed, or null for another shape.</summary>
    private static int? AddExclusion(object configuration)
    {
        if (configuration.GetType().GetProperty("TraktUsers", BindingFlags.Public | BindingFlags.Instance)?.GetValue(configuration)
            is not IEnumerable users)
            return null;
        var changed = 0;
        foreach (var user in users)
        {
            if (user is null) continue;
            var property = user.GetType().GetProperty("LocationsExcluded", BindingFlags.Public | BindingFlags.Instance);
            if (property is null || property.PropertyType != typeof(string[]) || !property.CanWrite) return null;
            var current = property.GetValue(user) as string[] ?? [];
            if (current.Contains(Placeholders.PlaceholderItems.Scheme, StringComparer.OrdinalIgnoreCase)) continue;
            property.SetValue(user, current.Append(Placeholders.PlaceholderItems.Scheme).ToArray());
            changed++;
        }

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

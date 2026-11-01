using MediaBrowser.Controller.Entities;

namespace JellyfinMod.Services.Trakt;

/// <summary>
/// The one line-specific piece of JellyfinMod's Trakt client (Phase 14): a missing-episode or missing-movie placeholder is
/// never sent to Trakt or changed from it, and a quiet re-save of placeholder data is not a watch. On the 12.2 line a
/// placeholder is JellyfinMod's own item (or a leftover stub file).
/// </summary>
public static class TraktPlaceholders
{
    /// <summary>Whether the item is one of JellyfinMod's placeholders.</summary>
    public static bool IsPlaceholder(BaseItem item) =>
        Placeholders.PlaceholderItems.IsOwn(item) || Placeholders.PlaceholderStubCleanup.IsStubFile(item.Path);

    /// <summary>Whether the current save is JellyfinMod's quiet re-save of placeholder data (never a watch).</summary>
    public static bool IsQuietSave => Placeholders.PlaceholderUserData.IsResaving;
}

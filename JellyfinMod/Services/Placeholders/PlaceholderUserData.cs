using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services.Placeholders;

/// <summary>
/// Keeps Jellyfin's per-user data cache right for a new item that took another one's user data (P1.FU25 follow-up): a
/// placeholder swapped for the imported file, a file swapped for a placeholder by a reclaim, the same for movies (P1.FU26).
/// </summary>
/// <remarks>
/// <para>The cause, in Jellyfin 12.0 (<c>Emby.Server.Implementations/Library/UserDataManager.cs</c>): list answers
/// (<c>/Items</c>, <c>/Shows/{id}/Episodes</c>) read user data through <c>GetUserDataBatch</c>, which keeps each user's data
/// per item id in an in-memory LRU cache and, on a miss, caches what the database holds, or an empty "unplayed" record when it
/// holds nothing. A new item's data is re-attached by key (the removed item's parked rows move to the new id) only at its first
/// metadata refresh (<c>MetadataService.SaveItemAsync</c> → <c>ReattachUserDataAsync</c>), which never touches that cache. A
/// client that lists the item in the second or two between its creation and that refresh caches "unplayed", and list answers
/// keep saying so until the server restarts. <c>/Items/{id}</c> (<c>GetUserData</c>, no cache) and the played and favourite
/// filters (SQL) are right throughout.</para>
/// <para>The remedy: once a new movie or episode's first refresh has saved it, and only when it then holds stored user data
/// (which a brand-new item never does: such rows exist only when Jellyfin re-attached them), each such user's cached answer is
/// compared with the rows as stored now. When they agree, which is nearly always, nothing changes. When the cache is stale, the
/// stored values are copied onto the cached record itself, and nothing is written to the database (prod safety fixes review,
/// P1 3): a save of what was read could overwrite a play, a resume point or a Trakt import saved in between. Jellyfin 12.4's
/// <c>GetUserDataBatch</c> returns the cache's own record on a hit, and its <c>ResetPlaybackStreamSelections</c> changes a cached
/// record the same way. The cached record is taken before the stored rows are read: a save in between puts its own record in
/// the cache, and the copy then lands on the replaced one, changing nothing anyone reads.</para>
/// </remarks>
public static class PlaceholderUserData
{
    [ThreadStatic]
    private static bool _resaving;

    /// <summary>Gets a value indicating whether the current thread is re-saving re-attached data (listeners skip it).</summary>
    public static bool IsResaving => _resaving;

    /// <summary>
    /// Saves one user's data of an item with <see cref="UserDataSaveReason.UpdateUserData"/> under the quiet flag: the retention
    /// listener records no completion from it and the Trakt plugin sends nothing (the watched restore, P1.FU27, and the version
    /// merge).
    /// </summary>
    public static void SaveQuietly(IUserDataManager userData, Jellyfin.Database.Implementations.Entities.User user, BaseItem item,
        UserItemData data, CancellationToken cancellationToken)
    {
        _resaving = true;
        try
        {
            userData.SaveUserData(user, item, data, UserDataSaveReason.UpdateUserData, cancellationToken);
        }
        finally
        {
            _resaving = false;
        }
    }

    /// <summary>
    /// Merges every user's data before a version is removed (D279). Read stored rows, but save through the served item so
    /// Jellyfin's cache is updated too. A failed user never stops another user's copy, but it makes the result false, and the
    /// caller then keeps the removed version (or its native item) until a later attempt copies everything.
    /// </summary>
    /// <returns>Whether every user's data is on <paramref name="remaining"/>.</returns>
    public static bool CopyTo(IUserDataManager userData, IReadOnlyCollection<Jellyfin.Database.Implementations.Entities.User> users,
        ILibraryManager library, BaseItem source, BaseItem remaining, bool sameContent, ILogger logger)
    {
        var kept = true;
        foreach (var user in users)
        {
            try
            {
                var old = userData.GetUserData(user, source)
                    ?? throw new InvalidOperationException("Jellyfin returned no source user data record.");
                var served = library.GetItemById(remaining.Id);
                // The survivor's stored rows are read last, right before the save, and the merge is applied to that record itself
                // (Codex round 3, P1 3; user, 2026-12-08: the newest watch event and its data win): the removed version's last-played
                // date and resume point only when it was played strictly later (resume only where it fits this file), watched,
                // the higher play count, favourite, and a rating only where none is set. Nothing is cleared, a merge never makes
                // an item unwatched, and every other field (likes, streams) is saved as it was just read. RetrieveItem bypasses
                // Jellyfin's item cache.
                var fresh = library.RetrieveItem(remaining.Id)
                    ?? throw new InvalidOperationException("The survivor is no longer available.");
                var current = userData.GetUserData(user, fresh)
                    ?? throw new InvalidOperationException("Jellyfin returned no survivor user data record.");
                var changed = false;
                if ((current.LastPlayedDate is null && (old.LastPlayedDate.HasValue || current.PlaybackPositionTicks == 0) ||
                        old.LastPlayedDate > current.LastPlayedDate) &&
                    (old.PlaybackPositionTicks == 0 || sameContent || fresh.RunTimeTicks is > 0 && old.PlaybackPositionTicks <= fresh.RunTimeTicks) &&
                    old.PlaybackPositionTicks != current.PlaybackPositionTicks)
                    (current.PlaybackPositionTicks, changed) = (old.PlaybackPositionTicks, true);
                if (old.LastPlayedDate is { } lastPlayed && (current.LastPlayedDate is null || lastPlayed > current.LastPlayedDate))
                    (current.LastPlayedDate, changed) = (lastPlayed, true);
                if (old.Played && !current.Played) (current.Played, changed) = (true, true);
                if (old.PlayCount > current.PlayCount) (current.PlayCount, changed) = (old.PlayCount, true);
                if (old.IsFavorite && !current.IsFavorite) (current.IsFavorite, changed) = (true, true);
                if (current.Rating is null && old.Rating is not null) (current.Rating, changed) = (old.Rating, true);
                if (!changed) continue;
                SaveQuietly(userData, user, served ?? fresh, current, CancellationToken.None);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                kept = false;
                logger.LogWarning("JellyfinMod could not keep user data for user {User} from item {OldItem} on {RemainingItem}: {Error}",
                    user.Id, source.Id, remaining.Id, error.Message);
            }
        }

        return kept;
    }

    /// <summary>Whether a new item is one whose user data Jellyfin may re-attach from a removed item: a movie or an episode.</summary>
    public static bool IsCandidate(BaseItem item) => item is Movie or Episode && item.Path is { Length: > 0 };

    /// <summary>
    /// Makes Jellyfin's per-user cache of an item agree with what is stored, for each user with stored rows, without writing to the
    /// database. Returns how many cached records were corrected; never throws.
    /// </summary>
    public static int RefreshCache(IUserDataManager userData, IUserManager users, ILibraryManager library, Guid itemId, ILogger logger)
    {
        var refreshed = 0;
        try
        {
            if (StoredUserData.TryItem(library, itemId, out var listed, out _) != StoredRead.Found || listed is null) return 0;
            foreach (var userId in (listed.UserData ?? []).Where(row => row.ItemId == itemId).Select(row => row.UserId).Distinct().ToArray())
            {
                if (users.GetUserById(userId) is not { } user) continue;
                // The cache's own record, taken first; a miss is filled from the fresh instance's own rows, so it agrees.
                if (!userData.GetUserDataBatch([listed], user).TryGetValue(itemId, out var cached)) continue;
                if (StoredUserData.TryItem(library, itemId, out var fresh, out _) != StoredRead.Found || fresh is null) return refreshed;
                if (userData.GetUserData(user, fresh) is not { } stored || SameData(cached, stored)) continue;
                cached.Played = stored.Played;
                cached.PlayCount = stored.PlayCount;
                cached.LastPlayedDate = stored.LastPlayedDate;
                cached.PlaybackPositionTicks = stored.PlaybackPositionTicks;
                cached.IsFavorite = stored.IsFavorite;
                cached.Rating = stored.Rating;
                cached.Likes = stored.Likes;
                cached.AudioStreamIndex = stored.AudioStreamIndex;
                cached.SubtitleStreamIndex = stored.SubtitleStreamIndex;
                refreshed++;
            }

            if (refreshed > 0)
                logger.LogInformation("JellyfinMod refreshed Jellyfin's cached user data of new item {Item} for {Count} user(s) after Jellyfin re-attached it",
                    itemId, refreshed);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            logger.LogWarning("JellyfinMod could not refresh the cached user data of item {Item}: {Error}", itemId, error.Message);
        }

        return refreshed;
    }

    private static bool SameData(UserItemData left, UserItemData right) =>
        left.Played == right.Played && left.PlayCount == right.PlayCount && left.LastPlayedDate == right.LastPlayedDate &&
        left.PlaybackPositionTicks == right.PlaybackPositionTicks && left.IsFavorite == right.IsFavorite && left.Rating == right.Rating &&
        left.Likes == right.Likes && left.AudioStreamIndex == right.AudioStreamIndex && left.SubtitleStreamIndex == right.SubtitleStreamIndex;
}

using System.Collections.Concurrent;
using JellyfinMod.Api.Contracts;
using JellyfinMod.Data;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using User = Jellyfin.Database.Implementations.Entities.User;

namespace JellyfinMod.Services;

/// <summary>
/// The New Releases answer per user, kept in memory (the user, 2026-11-28: "cache per user ... .25 is only okay for cache miss").
/// One answer per user and <c>upcoming</c> flag, every card in it (a request's limit is a slice). Every event that can change an
/// answer drops it at once, before the event returns, so no answer older than the event is ever served; the answers of users who
/// asked recently are then built again in the background, a moment after the last event, so the next request is usually a hit.
/// One build per user at a time. An answer also ends at the next midnight (UTC, when an episode's date becomes aired, and the
/// server's local one).
/// </summary>
public sealed class NewReleasesCache(IServiceScopeFactory scopes, ILibraryManager library, IUserManager users, IUserDataManager userData,
    TimeProvider time, ILogger<NewReleasesCache> logger) : IHostedService, IDisposable
{
    /// <summary>How long the background rebuild waits after the last event, so a library scan's many events give one rebuild.</summary>
    public static readonly TimeSpan RebuildDelay = TimeSpan.FromSeconds(2);

    /// <summary>A user who has not asked for this long is not rebuilt in the background.</summary>
    private static readonly TimeSpan RecentlyAsked = TimeSpan.FromDays(2);

    private readonly ConcurrentDictionary<(Guid User, bool Upcoming), Slot> _slots = new();
    private readonly ConcurrentDictionary<(Guid User, bool Upcoming), DateTimeOffset> _asked = new();
    private readonly ConcurrentDictionary<Guid, long> _userDroppedAt = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _gates = new();
    private long _counter;
    private long _allDroppedAt;
    private ITimer? _rebuild;
    private ITimer? _midnight;
    private int _rebuilding;

    private sealed record Slot(NewReleasesBuild Build, DateTimeOffset ExpiresAt, long Stamp, string Access);

    /// <summary>The user's answer: from memory when it is current, else built now (and kept).</summary>
    public async Task<(NewReleasesBuild Build, bool Hit)> GetAsync(User user, bool upcoming, CancellationToken cancellationToken)
    {
        var key = (user.Id, upcoming);
        _asked[key] = time.GetUtcNow();
        // The user as this request read them, so an answer built for an older policy is never served (AccessOf).
        var access = AccessOf(user);
        if (Current(key, access) is { } hit) return (hit.Build, true);
        var gate = _gates.GetOrAdd(user.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Built by another request or the background while this one waited.
            if (Current(key, access) is { } built) return (built.Build, true);
            NewReleasesBuild? last = null;
            // An event during the build makes it old before it is kept: build again (at most twice more, then answer uncached).
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var stamp = Interlocked.Read(ref _counter);
                using var scope = scopes.CreateScope();
                last = await scope.ServiceProvider.GetRequiredService<NewReleasesBuilder>().BuildAsync(user, upcoming, cancellationToken)
                    .ConfigureAwait(false);
                var slot = new Slot(last, NextMidnight(), stamp, access);
                _slots[key] = slot;
                // Kept first, then checked: an event that came meanwhile has already raised its mark, so a reader rejects the slot.
                if (Valid(key.Item1, stamp)) return (last, false);
                _slots.TryRemove(new KeyValuePair<(Guid, bool), Slot>(key, slot));
            }

            return (last!, false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Drops one user's answers now (their plays, a rename) and rebuilds them shortly. A policy save has no event; AccessOf sees it.</summary>
    public void Drop(Guid userId, bool rebuild = true)
    {
        _userDroppedAt[userId] = Interlocked.Increment(ref _counter);
        _slots.TryRemove((userId, false), out _);
        _slots.TryRemove((userId, true), out _);
        if (rebuild) ScheduleRebuild();
    }

    /// <summary>Drops every answer now (an item, a library, the catalog, the settings, midnight) and rebuilds them shortly.</summary>
    public void DropAll()
    {
        Interlocked.Exchange(ref _allDroppedAt, Interlocked.Increment(ref _counter));
        _slots.Clear();
        ScheduleRebuild();
    }

    private Slot? Current((Guid User, bool Upcoming) key, string access) =>
        _slots.TryGetValue(key, out var slot) && time.GetUtcNow() < slot.ExpiresAt && Valid(key.User, slot.Stamp) &&
        string.Equals(slot.Access, access, StringComparison.Ordinal) ? slot : null;

    /// <summary>
    /// Everything about the user an answer depends on: the policy (parental rating, blocked and allowed tags, blocked unrated items,
    /// libraries), the settings and permissions, and the libraries Jellyfin shows them now. Jellyfin 12 raises no event when a
    /// policy or a configuration is saved (<c>UserManager.UpdatePolicyAsync</c> and <c>UpdateConfigurationAsync</c>; its
    /// <c>OnUserUpdated</c> is raised only on a rename), and a removed library leaves the user's views without an event of its own,
    /// so every read compares the user it read from Jellyfin's database with the one the answer was built for (review, 2026-11-28).
    /// </summary>
    private string AccessOf(User user)
    {
        var text = new System.Text.StringBuilder();
        text.Append(user.MaxParentalRatingScore).Append('/').Append(user.MaxParentalRatingSubScore).Append('|').Append(user.HidePlayedInLatest)
            .Append(user.DisplayMissingEpisodes).Append(user.DisplayCollectionsView).Append('|');
        foreach (var permission in user.Permissions.OrderBy(permission => permission.Kind))
            text.Append((int)permission.Kind).Append(permission.Value ? '+' : '-');
        text.Append('|');
        foreach (var preference in user.Preferences.OrderBy(preference => preference.Kind))
            text.Append((int)preference.Kind).Append('=').Append(preference.Value).Append(';');
        text.Append('|');
        foreach (var view in library.GetUserRootFolder().GetChildren(user, true).Select(view => view.Id).Order()) text.Append(view.ToString("N"));
        return text.ToString();
    }

    private bool Valid(Guid userId, long stamp) =>
        stamp >= Interlocked.Read(ref _allDroppedAt) && stamp >= _userDroppedAt.GetValueOrDefault(userId);

    /// <summary>The next midnight, UTC or the server's local one, whichever comes first.</summary>
    private DateTimeOffset NextMidnight()
    {
        var now = time.GetUtcNow();
        var utc = new DateTimeOffset(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
        var zone = time.LocalTimeZone;
        var localDay = TimeZoneInfo.ConvertTime(now, zone).Date.AddDays(1);
        var local = new DateTimeOffset(localDay, zone.GetUtcOffset(localDay));
        return utc < local ? utc : local;
    }

    private void ScheduleRebuild()
    {
        if (_rebuild is null) return;
        _rebuild.Change(RebuildDelay, Timeout.InfiniteTimeSpan);
    }

    private async Task RebuildAsync()
    {
        if (Interlocked.Exchange(ref _rebuilding, 1) == 1)
        {
            // One rebuild at a time; the running one's events scheduled another.
            ScheduleRebuild();
            return;
        }

        try
        {
            var now = time.GetUtcNow();
            foreach (var (key, at) in _asked.ToArray())
            {
                if (now - at > RecentlyAsked)
                {
                    _asked.TryRemove(key, out _);
                    continue;
                }

                if (users.GetUserById(key.User) is not { } user)
                {
                    // A deleted user: nothing of theirs is kept or built again.
                    _asked.TryRemove(key, out _);
                    _slots.TryRemove(key, out _);
                    continue;
                }

                if (Current(key, AccessOf(user)) is not null) continue;
                await GetAsync(user, key.Upcoming, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            logger.LogDebug(error, "JellyfinMod could not build New Releases ahead; the next request builds it");
        }
        finally
        {
            Interlocked.Exchange(ref _rebuilding, 0);
        }
    }

    private void ArmMidnight() => _midnight?.Change(NextMidnight() - time.GetUtcNow() + TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _rebuild = time.CreateTimer(_ => _ = RebuildAsync(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _midnight = time.CreateTimer(_ =>
        {
            DropAll();
            ArmMidnight();
        }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        ArmMidnight();
        library.ItemAdded += OnItem;
        library.ItemUpdated += OnItem;
        library.ItemRemoved += OnItem;
        userData.UserDataSaved += OnUserData;
        users.OnUserUpdated += OnUser;
        CollectionFolder.LibraryOptionsUpdated += OnLibraryOptions;
        CatalogSignals.Changed += DropAll;
        if (Plugin.Instance is { } plugin) plugin.ConfigurationChanged += OnConfiguration;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        library.ItemAdded -= OnItem;
        library.ItemUpdated -= OnItem;
        library.ItemRemoved -= OnItem;
        userData.UserDataSaved -= OnUserData;
        users.OnUserUpdated -= OnUser;
        CollectionFolder.LibraryOptionsUpdated -= OnLibraryOptions;
        CatalogSignals.Changed -= DropAll;
        if (Plugin.Instance is { } plugin) plugin.ConfigurationChanged -= OnConfiguration;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Any item change drops every answer (a new or deleted file, a refresh's metadata, tags or rating), except for the kinds New
    /// Releases never reads: movies, music, photos, books and the people, studios and genres a refresh touches. An item of any
    /// other kind counts, so an item that cannot be told apart is treated as one that can narrow what a user sees.
    /// </summary>
    private void OnItem(object? sender, ItemChangeEventArgs args)
    {
        if (args.Item is Movie or Audio or MusicAlbum or MusicArtist or Photo or PhotoAlbum or Book or Person or Studio or Genre or MusicGenre
            or Year) return;
        DropAll();
    }

    /// <summary>
    /// A play, an unplay or a watched mark changes that user's answer; a playback position alone does not. A progress report past
    /// the server's resume limit is a play too (Jellyfin 12's <c>UserDataManager.UpdatePlayState</c> marks the item played then,
    /// and a client that never reports the stop sends no other save): it drops the answer, but builds nothing ahead, since
    /// a play reports its progress every few seconds.
    /// </summary>
    private void OnUserData(object? sender, UserDataSaveEventArgs args)
    {
        if (args.SaveReason == UserDataSaveReason.PlaybackProgress)
        {
            if (args.UserData?.Played == true) Drop(args.UserId, rebuild: false);
            return;
        }

        Drop(args.UserId);
    }

    private void OnUser(object? sender, Jellyfin.Data.Events.GenericEventArgs<User> args) => Drop(args.Argument.Id);

    private void OnLibraryOptions(object? sender, LibraryOptionsUpdatedEventArgs args) => DropAll();

    private void OnConfiguration(object? sender, MediaBrowser.Model.Plugins.BasePluginConfiguration args) => DropAll();

    /// <inheritdoc />
    public void Dispose()
    {
        _rebuild?.Dispose();
        _midnight?.Dispose();
    }
}

/// <summary>Raised after a save that changed what New Releases reads from the catalog: entries, episodes and their bindings.</summary>
public static class CatalogSignals
{
    /// <summary>A save changed the catalog.</summary>
    public static event Action? Changed;

    internal static void Raise()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // A listener's failure never fails the save that already happened.
        }
    }
}

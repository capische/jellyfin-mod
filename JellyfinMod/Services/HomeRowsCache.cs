using System.Collections.Concurrent;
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

/// <summary>A Home row the server builds and keeps per user (nr.t2, nr.t5).</summary>
public enum HomeRow
{
    /// <summary>New Releases (<see cref="NewReleasesBuilder"/>).</summary>
    NewReleases,

    /// <summary>Continue Watching: resume points and Next Up merged (<see cref="HomeRowsBuilder"/>).</summary>
    ContinueWatching,

    /// <summary>Start Watching: the libraries' Latest items on disk (<see cref="HomeRowsBuilder"/>).</summary>
    StartWatching
}

/// <summary>One built row: the answer as the endpoint returns it, and how long each step took (a Server-Timing value).</summary>
public sealed record HomeAnswer(object Result, string Timing);

/// <summary>
/// Every build of a row for this request was made old by an event during it (a library scan's stream of events, say): the request
/// is answered 503, to be asked again, rather than with an answer the cache knows predates an event (review P2, 2026-11-29).
/// </summary>
public sealed class HomeRowBusyException() : Exception("Home's row changed during every build; ask again");

/// <summary>
/// Home's rows per user, kept in memory (the user, 2026-11-28: "cache per user ... .25 is only okay for cache miss"; "also cache
/// Continue Watching and Start Watching the same way"). One answer per user and row, for the parameters it was last asked with (the
/// client's settings are part of the key; other parameters replace it). Every event that can change an answer drops it at once,
/// before the event returns, so no answer older than the event is ever served; the answers of users who asked recently are then
/// built again in the background, a moment after the last event, so the next request is usually a hit. One build per user and row
/// at a time. An answer also ends at the next midnight (UTC, when an episode's date becomes aired, and the server's local one).
/// </summary>
public sealed class HomeRowsCache(IServiceScopeFactory scopes, ILibraryManager library, IUserManager users, IUserDataManager userData,
    TimeProvider time, ILogger<HomeRowsCache> logger) : IHostedService, IDisposable
{
    /// <summary>How long the background rebuild waits after the last event, so a library scan's many events give one rebuild.</summary>
    public static readonly TimeSpan RebuildDelay = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long one user's rebuild waits after what they did themselves (a play that stopped, a watched mark): just long enough to take
    /// the marks of a whole season as one, so Home is ready when they go back to it.
    /// </summary>
    public static readonly TimeSpan UserRebuildDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>A user who has not asked for this long is not rebuilt in the background.</summary>
    private static readonly TimeSpan RecentlyAsked = TimeSpan.FromDays(2);

    private static readonly HomeRow[] AllRows = Enum.GetValues<HomeRow>();

    private readonly ConcurrentDictionary<(Guid User, HomeRow Row), Slot> _slots = new();
    private readonly ConcurrentDictionary<(Guid User, HomeRow Row), Asked> _asked = new();
    private readonly ConcurrentDictionary<(Guid User, HomeRow Row), long> _userDroppedAt = new();
    private readonly ConcurrentDictionary<HomeRow, long> _rowDroppedAt = new();
    private readonly ConcurrentDictionary<(Guid User, HomeRow Row), SemaphoreSlim> _gates = new();
    private readonly ConcurrentDictionary<Guid, bool> _changedUsers = new();
    private long _counter;
    private ITimer? _rebuild;
    private ITimer? _userRebuild;
    private ITimer? _midnight;
    private int _rebuilding;

    private sealed record Slot(HomeAnswer Answer, string Parameters, DateTimeOffset ExpiresAt, long Stamp, string Access);

    private sealed record Asked(DateTimeOffset At, string Parameters, Func<IServiceProvider, User, CancellationToken, Task<HomeAnswer>> Build);

    /// <summary>
    /// The user's row for these parameters: from memory when it is current, else built now with <paramref name="build"/> (in its own
    /// scope) and kept. Throws <see cref="HomeRowBusyException"/> when an event made every build old before it was kept.
    /// <paramref name="access"/> is <see cref="AccessOf"/> of this user, for a request that reads more than one row.
    /// </summary>
    public Task<(HomeAnswer Answer, bool Hit)> GetAsync(User user, HomeRow row, string parameters,
        Func<IServiceProvider, User, CancellationToken, Task<HomeAnswer>> build, CancellationToken cancellationToken, string? access = null)
    {
        // Only a request renews the user's last ask: the background's own rebuilds never keep an inactive user active (review P3).
        _asked[(user.Id, row)] = new Asked(time.GetUtcNow(), parameters, build);
        return ReadOrBuildAsync(user, row, parameters, build, access ?? AccessOf(user), cancellationToken);
    }

    private async Task<(HomeAnswer Answer, bool Hit)> ReadOrBuildAsync(User user, HomeRow row, string parameters,
        Func<IServiceProvider, User, CancellationToken, Task<HomeAnswer>> build, string access, CancellationToken cancellationToken)
    {
        // The access is the user's as this request read them, so an answer built for an older policy is never served (AccessOf).
        var key = (user.Id, row);
        if (Current(key, parameters, access) is { } hit) return (hit.Answer, true);
        var gate = _gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The user as Jellyfin holds them now: a policy saved while this request waited is the one its answer is for (review,
            // 2026-11-28).
            if (users.GetUserById(user.Id) is { } current)
            {
                user = current;
                access = AccessOf(user);
            }

            // Built by another request or the background while this one waited.
            if (Current(key, parameters, access) is { } built) return (built.Answer, true);
            // An event during the build makes it old before it is kept: build again, at most twice more, then ask the client to.
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var stamp = Interlocked.Read(ref _counter);
                using var scope = scopes.CreateScope();
                var answer = await build(scope.ServiceProvider, user, cancellationToken).ConfigureAwait(false);
                var slot = new Slot(answer, parameters, NextMidnight(), stamp, access);
                _slots[key] = slot;
                // Kept first, then checked: an event that came meanwhile has already raised its mark, so a reader rejects the slot.
                if (Valid(key, stamp)) return (answer, false);
                _slots.TryRemove(new KeyValuePair<(Guid, HomeRow), Slot>(key, slot));
            }

            throw new HomeRowBusyException();
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Drops one user's answers of these rows now; <paramref name="rebuild"/> builds that user's again at once.</summary>
    public void Drop(Guid userId, IReadOnlyCollection<HomeRow> rows, bool rebuild = true)
    {
        var mark = Interlocked.Increment(ref _counter);
        foreach (var row in rows)
        {
            Raise(_userDroppedAt, (userId, row), mark);
            _slots.TryRemove((userId, row), out _);
        }

        if (!rebuild) return;
        _changedUsers[userId] = true;
        _userRebuild?.Change(UserRebuildDelay, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Drops every user's answers of these rows now (an item, a library, the catalog, the settings, midnight).</summary>
    public void DropRows(IReadOnlyCollection<HomeRow> rows)
    {
        var mark = Interlocked.Increment(ref _counter);
        foreach (var row in rows) Raise(_rowDroppedAt, row, mark);
        foreach (var key in _slots.Keys)
            if (rows.Contains(key.Row)) _slots.TryRemove(key, out _);
        ScheduleRebuild();
    }

    /// <summary>Drops every answer now.</summary>
    public void DropAll() => DropRows(AllRows);

    /// <summary>
    /// Raises a drop mark to <paramref name="mark"/>, never lowering it: two events can take their marks in one order and write them
    /// in the other, and a lowered mark would pass a build made before the later event (review P2, 2026-11-29).
    /// </summary>
    private static void Raise<TKey>(ConcurrentDictionary<TKey, long> marks, TKey key, long mark) where TKey : notnull =>
        marks.AddOrUpdate(key, mark, (_, known) => Math.Max(known, mark));

    private Slot? Current((Guid User, HomeRow Row) key, string parameters, string access) =>
        _slots.TryGetValue(key, out var slot) && time.GetUtcNow() < slot.ExpiresAt && Valid(key, slot.Stamp) &&
        string.Equals(slot.Parameters, parameters, StringComparison.Ordinal) && string.Equals(slot.Access, access, StringComparison.Ordinal)
            ? slot
            : null;

    private bool Valid((Guid User, HomeRow Row) key, long stamp) =>
        stamp >= _rowDroppedAt.GetValueOrDefault(key.Row) && stamp >= _userDroppedAt.GetValueOrDefault(key);

    /// <summary>
    /// Everything about the user an answer depends on: the policy (parental rating, blocked and allowed tags, blocked unrated items,
    /// libraries), the settings and permissions, and the libraries Jellyfin shows them now. Jellyfin 12 raises no event when a
    /// policy or a configuration is saved (<c>UserManager.UpdatePolicyAsync</c> and <c>UpdateConfigurationAsync</c>; its
    /// <c>OnUserUpdated</c> is raised only on a rename), and a removed library leaves the user's views without an event of its own,
    /// so every read compares the user it read from Jellyfin's database with the one the answer was built for (review, 2026-11-28).
    /// </summary>
    public string AccessOf(User user)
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

    /// <summary>Builds the old rows again: every recent user's, or only those of the users who changed something themselves.</summary>
    private async Task RebuildAsync(bool changedUsers)
    {
        if (Interlocked.Exchange(ref _rebuilding, 1) == 1)
        {
            // One rebuild at a time; the running one's events scheduled another.
            if (changedUsers) _userRebuild?.Change(UserRebuildDelay, Timeout.InfiniteTimeSpan);
            else ScheduleRebuild();
            return;
        }

        try
        {
            var only = changedUsers ? _changedUsers.Keys.Where(id => _changedUsers.TryRemove(id, out _)).ToHashSet() : null;
            var now = time.GetUtcNow();
            foreach (var (key, asked) in _asked.ToArray())
            {
                if (only?.Contains(key.User) == false) continue;
                if (now - asked.At > RecentlyAsked)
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

                var access = AccessOf(user);
                if (Current(key, asked.Parameters, access) is not null) continue;
                try
                {
                    await ReadOrBuildAsync(user, key.Row, asked.Parameters, asked.Build, access, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    logger.LogDebug(error, "JellyfinMod could not build {Row} ahead; the next request builds it", key.Row);
                }
            }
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
        _rebuild = time.CreateTimer(_ => _ = RebuildAsync(false), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _userRebuild = time.CreateTimer(_ => _ = RebuildAsync(true), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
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
        CatalogSignals.Changed += OnCatalog;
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
        CatalogSignals.Changed -= OnCatalog;
        if (Plugin.Instance is { } plugin) plugin.ConfigurationChanged -= OnConfiguration;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Any item change drops every answer (a new or deleted file, a refresh's metadata, tags or rating), except for the kinds no row
    /// reads: music, photos, books and the people, studios and genres a refresh touches. A movie drops only the rows that hold movies
    /// (New Releases has none). An item of any other kind counts, so an item that cannot be told apart is treated as one that can
    /// narrow what a user sees.
    /// </summary>
    private void OnItem(object? sender, ItemChangeEventArgs args)
    {
        if (args.Item is Audio or MusicAlbum or MusicArtist or Photo or PhotoAlbum or Book or Person or Studio or Genre or MusicGenre or Year) return;
        if (args.Item is Movie) DropRows([HomeRow.ContinueWatching, HomeRow.StartWatching]);
        else DropAll();
    }

    /// <summary>
    /// A play, an unplay, a watched mark or a favourite changes every row of that user (their cards carry the user's data). A progress
    /// report changes Continue Watching's resume position at once; it is a play too when it went past the server's resume limit
    /// (Jellyfin 12's <c>UserDataManager.UpdatePlayState</c> marks the item played then, and a client that never reports the stop
    /// sends no other save). Progress builds nothing ahead, since a play reports its progress every few seconds.
    /// </summary>
    private void OnUserData(object? sender, UserDataSaveEventArgs args)
    {
        if (args.SaveReason == UserDataSaveReason.PlaybackProgress)
        {
            Drop(args.UserId, args.UserData?.Played == true ? AllRows : [HomeRow.ContinueWatching], rebuild: false);
            return;
        }

        Drop(args.UserId, AllRows);
    }

    private void OnUser(object? sender, Jellyfin.Data.Events.GenericEventArgs<User> args) => Drop(args.Argument.Id, AllRows);

    /// <summary>Only New Releases reads the catalog (entries, episodes, bindings).</summary>
    private void OnCatalog() => DropRows([HomeRow.NewReleases]);

    private void OnLibraryOptions(object? sender, LibraryOptionsUpdatedEventArgs args) => DropAll();

    private void OnConfiguration(object? sender, MediaBrowser.Model.Plugins.BasePluginConfiguration args) => DropAll();

    /// <inheritdoc />
    public void Dispose()
    {
        _rebuild?.Dispose();
        _userRebuild?.Dispose();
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

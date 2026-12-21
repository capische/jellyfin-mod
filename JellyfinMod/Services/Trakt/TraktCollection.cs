using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Data.Enums;
using JellyfinMod.Data;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Episode = MediaBrowser.Controller.Entities.TV.Episode;
using Movie = MediaBrowser.Controller.Entities.Movies.Movie;
using User = Jellyfin.Database.Implementations.Entities.User;

namespace JellyfinMod.Services.Trakt;

/// <summary>
/// "Add my library to my Trakt collection" (Phase 14, T4; off by default, D188), for each person with it on: library adds,
/// updates whose file details changed and removals of real movies and episodes, debounced 10 s, go to <c>sync/collection</c>
/// (a removal only when "Keep titles in my collection" is off), with the file details when "Send file details" is on; the
/// sync adds whatever the collection lacks and never removes. Placeholders, switched-off libraries and titles Trakt cannot
/// match are never sent, and nothing goes for a person without access to the title's library (a removal by the libraries the
/// title was in when it was removed, which also decide whether it is in a library the person switched off). With "Send file
/// details" on, the sync also sends the titles the collection holds with other file details than their files have.
/// </summary>
public sealed partial class TraktCollection(
    ILibraryManager library,
    IUserManager users,
    TraktAccounts accounts,
    TraktClient trakt,
    TraktStockPlugin stock,
    TraktActivityLog activity,
    ILogger<TraktCollection> logger) : IHostedService
{
    private static readonly TimeSpan Debounce = TimeSpan.FromSeconds(10);
    private readonly ConcurrentDictionary<Guid, (BaseItem Item, bool Removed, Guid[] Libraries)> _pending = new();
    private readonly ConcurrentDictionary<(Guid UserId, Guid ItemId), string> _sentDetails = new();
    // Each title's file details by its DateModified (reading the media streams is a database read per title).
    private readonly ConcurrentDictionary<Guid, (DateTime Modified, JsonObject? Details)> _details = new();
    // Titles Trakt answered not found to a collection add: not posted again in this process.
    private readonly ConcurrentDictionary<(Guid UserId, Guid ItemId), byte> _notFound = new();
    private readonly object _timerGate = new();
    private Timer? _timer;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        library.ItemAdded += OnAdded;
        library.ItemUpdated += OnUpdated;
        library.ItemRemoved += OnRemoved;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        library.ItemAdded -= OnAdded;
        library.ItemUpdated -= OnUpdated;
        library.ItemRemoved -= OnRemoved;
        _timer?.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>
    /// The sync's collection diff: adds every title of the person's libraries the collection lacks (each episode of a multi-episode
    /// file), and with "Send file details" on every title it holds with other file details (a file replaced while the collection
    /// was off, or whose update failed), with Trakt's own <c>collected_at</c>. A title whose details JellyfinMod already sent in this
    /// run is not sent again for them (Trakt may keep a value it does not take: it has no documented way to clear one), nor a title
    /// Trakt answered not found. Null when done.
    /// </summary>
    public async Task<string?> SyncAsync(TraktAccount account, User user, string token, CancellationToken cancellationToken)
    {
        var movies = await trakt.GetAllAsync("/sync/collection/movies?extended=metadata", token, cancellationToken, account.DetailedLogs).ConfigureAwait(false);
        var shows = movies is null ? null : await trakt.GetAllAsync("/sync/collection/shows?extended=metadata", token, cancellationToken, account.DetailedLogs).ConfigureAwait(false);
        if (movies is null || shows is null) return "Trakt could not be reached";
        var items = library.GetItemList(new InternalItemsQuery(user) { IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode], Recursive = true, IsVirtualItem = false })
            .Where(item => TraktItems.CanSync(item, account, library)).ToList();
        var send = new List<(BaseItem Item, DateTime? At)>();
        // A details-only repair keeps each episode's own collected_at on Trakt (a resend updates it), by item and episode number.
        var traktAt = new Dictionary<(Guid ItemId, int Number), DateTime>();
        foreach (var item in items)
        {
            if (_notFound.ContainsKey((account.UserId, item.Id))) continue;
            if (!Collected(item, movies, shows, out var entries))
            {
                send.Add((item, Created(item)));
                continue;
            }

            // Details are read only for a collected title, and only with "Send file details" on.
            if (!account.CollectionDetails || !entries.Any(entry => Differs(entry["metadata"], DetailsOf(item)))) continue;
            if (_sentDetails.TryGetValue((account.UserId, item.Id), out var sent) && sent == Sent(item, account)) continue;
            if (item is Episode episode)
            {
                // Collected lists the entries in the order of the file's episode numbers.
                foreach (var (number, entry) in TraktItems.Numbers(episode).Zip(entries))
                {
                    if (CollectedAt(entry) is { } at) traktAt[(item.Id, number)] = at;
                }
            }

            send.Add((item, item is Movie ? CollectedAt(entries[0]) ?? Created(item) : Created(item)));
        }

        if (send.Count == 0) return null;
        var answer = await trakt.SendAsync(HttpMethod.Post, "/sync/collection", Body(send, account, (item, number) => traktAt.TryGetValue((item.Id, number), out var at) ? at : null),
            token, cancellationToken, account.DetailedLogs).ConfigureAwait(false);
        if (!answer.Ok) return $"Trakt answered {answer.Status}";
        await TakenAsync(account, send.Select(pair => pair.Item).ToList(), answer.Body).ConfigureAwait(false);
        return null;
    }

    /// <summary>After an add Trakt took: what was sent is remembered, a title it answered not found is not posted again; Activity counts the rest.</summary>
    private async Task TakenAsync(TraktAccount account, IReadOnlyList<BaseItem> items, JsonNode? body)
    {
        var failed = new HashSet<Guid>();
        TraktItems.NotFound(body, items, failed, library);
        foreach (var item in items)
        {
            if (failed.Contains(item.Id)) _notFound[(account.UserId, item.Id)] = 0;
            else _sentDetails[(account.UserId, item.Id)] = Sent(item, account);
        }

        if (items.Count > failed.Count) await activity.CountAsync(account.UserId, "to", "collection", items.Count - failed.Count, DateTime.UtcNow).ConfigureAwait(false);
    }

    private void OnAdded(object? sender, ItemChangeEventArgs args)
    {
        // An add is always sent (the same path comes back with the same item id after a removal).
        foreach (var key in _sentDetails.Keys.Where(key => key.ItemId == args.Item?.Id).ToList()) _sentDetails.TryRemove(key, out _);
        foreach (var key in _notFound.Keys.Where(key => key.ItemId == args.Item?.Id).ToList()) _notFound.TryRemove(key, out _);
        if (args.Item is { } item) _details.TryRemove(item.Id, out _);
        Queue(args.Item, false);
    }

    private void OnUpdated(object? sender, ItemChangeEventArgs args)
    {
        // An update may carry the probe's streams with the same DateModified: the details are read again.
        if (args.Item is { } item) _details.TryRemove(item.Id, out _);
        Queue(args.Item, false);
    }

    private void OnRemoved(object? sender, ItemChangeEventArgs args)
    {
        foreach (var key in _sentDetails.Keys.Where(key => key.ItemId == args.Item?.Id).ToList()) _sentDetails.TryRemove(key, out _);
        if (args.Item is { } item) _details.TryRemove(item.Id, out _);
        Queue(args.Item, true, args.Parent);
    }

    private void Queue(BaseItem? item, bool removed, BaseItem? parent = null)
    {
        if (item is not (Movie or Episode) || item.IsVirtualItem || stock.IsLoaded) return;
        // A removed title's libraries are read now, from the title or else the parent it was removed from: once it is gone (a
        // deleted series above it), they no longer resolve.
        _pending[item.Id] = (item, removed, !removed ? [] : Libraries(item) is { Length: > 0 } own ? own : parent is null ? [] : Libraries(parent));
        lock (_timerGate)
        {
            _timer ??= new Timer(_ => _ = FlushAsync(), null, Timeout.Infinite, Timeout.Infinite);
            _timer.Change(Debounce, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>The ids of the libraries a title is in; none when they cannot be read (then no removal goes for anyone).</summary>
    private Guid[] Libraries(BaseItem item)
    {
        try
        {
            return (library.GetCollectionFolders(item) ?? []).Select(folder => folder.Id).ToArray();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            logger.LogDebug(error, "JellyfinMod could not read the libraries of a removed title");
            return [];
        }
    }

    private async Task FlushAsync()
    {
        try
        {
            var batch = _pending.Values.ToList();
            foreach (var entry in batch) _pending.TryRemove(entry.Item.Id, out _);
            if (batch.Count == 0 || stock.IsLoaded) return;
            foreach (var account in await accounts.ListAsync(CancellationToken.None).ConfigureAwait(false))
            {
                if (account is not { State: "linked", SendWatches: true, Collection: true }) continue;
                var user = users.GetUserById(account.UserId);
                if (user is null) continue;
                // Only the person's own libraries (Jellyfin's per-user access, as IsVisibleStandalone reads it; a removal by the
                // libraries it was in, and none when they are unknown), and only what Trakt can match; an update is sent only when
                // its file details changed.
                var readable = library.GetUserRootFolder().GetChildren(user, true).Select(folder => folder.Id).ToHashSet();
                var visible = batch.Where(entry => entry.Removed ? entry.Libraries.Any(readable.Contains) && entry.Item.IsVisible(user) : entry.Item.IsVisibleStandalone(user))
                    .Where(entry => TraktItems.CanSync(entry.Item, account, library, entry.Removed ? entry.Libraries : null)).ToList();
                var adds = visible.Where(entry => !entry.Removed).Select(entry => entry.Item).Where(item => !_notFound.ContainsKey((account.UserId, item.Id)))
                    .Where(item => !_sentDetails.TryGetValue((account.UserId, item.Id), out var sent) || sent != Sent(item, account)).ToList();
                var removes = account.CollectionKeep ? [] : visible.Where(entry => entry.Removed).Select(entry => entry.Item).ToList();
                if (adds.Count == 0 && removes.Count == 0) continue;
                var token = await accounts.AccessTokenAsync(account.UserId, CancellationToken.None).ConfigureAwait(false);
                if (token is null) continue;
                if (adds.Count > 0)
                {
                    var answer = await trakt.SendAsync(HttpMethod.Post, "/sync/collection", Body(adds.Select(item => (item, Created(item))), account), token, CancellationToken.None,
                        account.DetailedLogs).ConfigureAwait(false);
                    if (answer.Ok) await TakenAsync(account, adds, answer.Body).ConfigureAwait(false);
                }

                if (removes.Count > 0)
                {
                    var answer = await trakt.SendAsync(HttpMethod.Post, "/sync/collection/remove", TraktItems.Batch(removes.Select(item => (item, (DateTime?)null)), library, "collected_at"),
                        token, CancellationToken.None, account.DetailedLogs).ConfigureAwait(false);
                    if (answer.Ok) await activity.CountAsync(account.UserId, "to", "uncollected", removes.Count, DateTime.UtcNow).ConfigureAwait(false);
                }
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            logger.LogWarning(error, "JellyfinMod could not update a Trakt collection");
        }
    }

    private JsonObject Body(IEnumerable<(BaseItem Item, DateTime? At)> titles, TraktAccount account, Func<BaseItem, int, DateTime?>? episodeAt = null) =>
        TraktItems.Batch(titles, library, "collected_at", account.CollectionDetails ? DetailsOf : null, episodeAt: episodeAt);

    private static DateTime? Created(BaseItem item) => DateTime.SpecifyKind(item.DateCreated, DateTimeKind.Utc);

    private static DateTime? CollectedAt(JsonNode entry) => entry["collected_at"]?.GetValueKind() == JsonValueKind.String &&
        DateTime.TryParse(entry["collected_at"]!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    /// <summary>What an add sent for the title: its file details with "Send file details" on, else none (then a change of them sends nothing).</summary>
    private string Sent(BaseItem item, TraktAccount account) => account.CollectionDetails ? DetailsOf(item)?.ToJsonString() ?? string.Empty : "-";

    /// <summary>The title's file details, read again only when its <c>DateModified</c> changed.</summary>
    private JsonObject? DetailsOf(BaseItem item)
    {
        if (_details.TryGetValue(item.Id, out var cached) && cached.Modified == item.DateModified) return cached.Details;
        var details = Details(item);
        _details[item.Id] = (item.DateModified, details);
        return details;
    }

    /// <summary>
    /// The file details Trakt's collection takes, only values from Trakt's own lists (an unknown codec or channel count is left out, so
    /// Trakt can hold all of it): "digital", resolution, HDR, audio codec and channels, and 3D (false too, which clears it on Trakt).
    /// </summary>
    private static JsonObject? Details(BaseItem item)
    {
        var streams = item.GetMediaStreams();
        var video = streams.FirstOrDefault(stream => stream.Type == MediaStreamType.Video);
        var audio = streams.Where(stream => stream.Type == MediaStreamType.Audio).OrderByDescending(stream => stream.IsDefault).FirstOrDefault();
        if (video is null && audio is null) return null;
        var details = new JsonObject { ["media_type"] = "digital" };
        // Either dimension decides, so a 1440×1080 (4:3) or a 1920×800 (scope) picture is still 1080 lines; interlaced pictures
        // take Trakt's interlaced values (hard-coded audit, finding 37).
        if (video is { Width: { } width } || video is { Height: > 0 })
        {
            var (w, h, i) = (video.Width ?? 0, video.Height ?? 0, video.IsInterlaced);
            details["resolution"] = w >= 3800 || h >= 2100 ? "uhd_4k"
                : w >= 1900 || h >= 1060 ? i ? "hd_1080i" : "hd_1080p"
                : w >= 1200 || h >= 700 ? "hd_720p"
                : h >= 560 ? i ? "sd_576i" : "sd_576p"
                : i ? "sd_480i" : "sd_480p";
        }

        var hdr = video?.VideoRangeType.ToString() ?? string.Empty;
        if (hdr.StartsWith("DOVI", StringComparison.OrdinalIgnoreCase)) details["hdr"] = "dolby_vision";
        else if (hdr.Contains("HDR10Plus", StringComparison.OrdinalIgnoreCase)) details["hdr"] = "hdr10_plus";
        else if (hdr.Contains("HDR10", StringComparison.OrdinalIgnoreCase)) details["hdr"] = "hdr10";
        else if (hdr.Contains("HLG", StringComparison.OrdinalIgnoreCase)) details["hdr"] = "hlg";
        if (audio?.Codec is { } codec)
        {
            details["audio"] = codec.ToLowerInvariant() switch
            {
                "ac3" => "dolby_digital",
                "eac3" => "dolby_digital_plus",
                "truehd" => "dolby_truehd",
                "dts" => "dts",
                "aac" => "aac",
                "flac" => "flac",
                "opus" => "ogg_opus",
                "mp3" => "mp3",
                _ => null
            };
        }

        if (audio is not null) details["audio_channels"] = AudioChannels(audio);
        foreach (var key in details.Where(pair => pair.Value is null).Select(pair => pair.Key).ToList()) details.Remove(key);
        details["3d"] = item is Movie { Video3DFormat: not null };
        return details;
    }

    /// <summary>Trakt's documented <c>audio_channels</c> values.</summary>
    private static readonly HashSet<string> TraktChannels = ["1.0", "2.0", "2.1", "3.0", "3.1", "4.0", "4.1", "5.0", "5.1", "6.1", "7.1", "9.1", "10.1"];

    /// <summary>
    /// The track's channels as Trakt lists them, read from its layout (<c>5.1(side)</c> and <c>5.1.2</c> give 5.1, height
    /// channels having no value of their own; <c>stereo</c> 2.0), and from the channel count only when the layout says
    /// nothing; a value Trakt does not list is left out (hard-coded audit, finding 37).
    /// </summary>
    private static string? AudioChannels(MediaStream audio)
    {
        var layout = audio.ChannelLayout?.Trim().ToLowerInvariant();
        var named = layout switch { "mono" => "1.0", "stereo" => "2.0", "quad" or "quad(side)" => "4.0", _ => null };
        if (named is null && layout is not null && LayoutPattern().Match(layout) is { Success: true } match) named = match.Value;
        named ??= audio.Channels switch { >= 8 => "7.1", >= 6 => "5.1", >= 1 and var count => $"{count}.0", _ => null };
        return named is not null && TraktChannels.Contains(named) ? named : null;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^\d{1,2}\.\d")]
    private static partial System.Text.RegularExpressions.Regex LayoutPattern();

    /// <summary>
    /// Whether the collection holds the title: a movie, or every episode of the file's range (a show Trakt lists without its seasons
    /// counts whole, with nothing to compare). <paramref name="entries"/>: Trakt's entries of it (the movie, or each episode).
    /// </summary>
    private static bool Collected(BaseItem item, IReadOnlyList<JsonNode> movies, IReadOnlyList<JsonNode> shows, out List<JsonNode> entries)
    {
        entries = [];
        if (item is Movie)
        {
            var movie = movies.FirstOrDefault(entry => TraktItems.Same(entry["movie"]?["ids"], item));
            if (movie is null) return false;
            entries.Add(movie);
            return true;
        }

        if (item is not Episode { Series: { } series } episode) return false;
        var listed = shows.Where(entry => entry["show"]?["ids"] is { } ids && TraktItems.Same(ids, series)).ToList();
        if (listed.Any(show => show["seasons"] is null)) return true;
        foreach (var number in TraktItems.Numbers(episode))
        {
            var entry = listed.SelectMany(show => show["seasons"]?.AsArray() ?? []).Where(season => season?["number"]?.GetValue<int>() == episode.ParentIndexNumber)
                .SelectMany(season => season?["episodes"]?.AsArray() ?? []).FirstOrDefault(entry => entry?["number"]?.GetValue<int>() == number);
            if (entry is null) return false;
            entries.Add(entry);
        }

        return true;
    }

    private static readonly string[] Keys = ["media_type", "resolution", "hdr", "audio", "audio_channels", "3d"];

    /// <summary>
    /// Whether Trakt's <c>metadata</c> holds another value than the file's for one JellyfinMod sends, or an HDR or 3D the file no
    /// longer has (3D false and unset are the same).
    /// </summary>
    private static bool Differs(JsonNode? metadata, JsonObject? details)
    {
        if (details is null) return false;
        foreach (var key in Keys)
        {
            var mine = Value(details, key);
            if (mine is null && key is not ("hdr" or "3d")) continue;
            if (!JsonNode.DeepEquals(mine, Value(metadata as JsonObject, key))) return true;
        }

        return false;
    }

    private static JsonNode? Value(JsonObject? values, string key) =>
        values?[key] is { } value && !(key == "3d" && value.GetValueKind() == JsonValueKind.False) ? value : null;
}

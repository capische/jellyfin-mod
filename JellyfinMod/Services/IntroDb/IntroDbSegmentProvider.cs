using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using JellyfinMod.Data;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Episode = MediaBrowser.Controller.Entities.TV.Episode;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaSegments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services.IntroDb;

/// <summary>
/// JellyfinMod's TheIntroDB media segment provider (IDB1). Named exactly "TheIntroDB": Jellyfin keys a provider's rows by the
/// MD5 of its lower-cased name, so these are the rows the stock plugin wrote, and every skip time it found keeps playing (Q1).
/// </summary>
/// <remarks>
/// <para>Jellyfin deletes a provider's rows when it returns an empty list, so only TheIntroDB's own "nothing here" (404 with its code)
/// for an item that is not asked daily, or times only of kinds switched off, return empty. Every other non-answer — the feature off, the stock plugin still loaded, a rate limit, an error, a timeout,
/// a refused number, an unusable body, no ids — hands back the existing rows unchanged, which Jellyfin leaves as they are.
/// </para>
/// <para>Jellyfin builds its segment manager, and so this provider, before any plugin is loaded, while <c>Plugin.Instance</c> is
/// still null; the plugin's own services are therefore resolved at the first lookup, not here.</para>
/// </remarks>
public sealed partial class IntroDbSegmentProvider(IServiceProvider services, ILibraryManager library, ILogger<IntroDbSegmentProvider> logger)
    : IMediaSegmentProvider
{
    /// <summary>The provider's name, shared with the stock plugin on purpose (plan Q1).</summary>
    public const string ProviderName = "TheIntroDB";

    /// <summary>
    /// How long a watched item whose numbers TheIntroDB refused (a season TVDB does not list yet), or that it has nothing for,
    /// waits before it is asked again. One nobody has watched is asked daily, whatever the answer (idb.r5, the user 2026-12-31).
    /// </summary>
    public static readonly TimeSpan NotFoundWait = TimeSpan.FromDays(14);

    private static readonly TimeSpan DailyWait = TimeSpan.FromHours(20);

    /// <summary>Of TheIntroDB's daily limit, the part that asking again may use (idb.r6, the user 2027-01-01: "don't use much").</summary>
    private const int AgainPart = 10;

    private static readonly TimeSpan UsersKept = TimeSpan.FromMinutes(1);

    /// <summary>The first of two intros that starts within this many milliseconds is a recap (idb.r1).</summary>
    private const long RecapWithinMs = 60_000;

    private readonly ConcurrentDictionary<Guid, byte> _loggedSeries = new();

    // The key reference a refused key was last logged for, so a scan logs it once, not once per title.
    private string? _refusedKeyLogged;

    // Jellyfin reads every user with its permissions from the database at each call; a scan asks once per item.
    private (DateTime At, User[] All)? _users;

    private (DateTime At, int Count)? _unwatched;

    /// <inheritdoc />
    public string Name => ProviderName;

    /// <inheritdoc />
    public ValueTask<bool> Supports(BaseItem item) => ValueTask.FromResult(IsCandidate(item));

    /// <summary>A movie, an episode or a plain video that is a real file: not an extra, not a missing item, not a JellyfinMod placeholder.</summary>
    public static bool IsCandidate(BaseItem item) => item is Video video && video.ExtraType is null && !video.IsVirtualItem && !video.IsPlaceHolder &&
        (video is Movie or Episode || video.GetType() == typeof(Video));

    /// <inheritdoc />
    public Task CleanupExtractedData(Guid itemId, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public async Task<IReadOnlyList<MediaSegmentDto>> GetMediaSegments(MediaSegmentGenerationRequest request, CancellationToken cancellationToken)
    {
        var existing = request.ExistingSegments;
        var settings = Plugin.Instance?.Configuration;
        if (settings is null || !settings.IntroDbEnabled) return existing;
        var stock = services.GetRequiredService<IntroDbStockPlugin>();
        var readiness = services.GetRequiredService<DatabaseInitializer>();
        if (stock.IsLoaded || !readiness.IsReady) return existing;
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var clock = services.GetRequiredService<TimeProvider>();
        if (library.GetItemById(request.ItemId) is not { } item || !IsCandidate(item)) return existing;

        using var scope = scopes.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ModDbContext>();
        var record = await database.IntroDbLookups.SingleOrDefaultAsync(row => row.ItemId == item.Id, cancellationToken).ConfigureAwait(false);
        var now = clock.GetUtcNow().UtcDateTime;
        if (record is null && existing.Count > 0)
        {
            // Rows already here and no record: the stock plugin found them before JellyfinMod took over. Remember them as found,
            // due at a time spread over the refresh window, so the takeover makes no burst of requests (plan §3.3, seeding).
            var seeded = RecapFirstOfTwoIntros(existing, settings);
            database.IntroDbLookups.Add(new IntroDbLookup
            {
                ItemId = item.Id, AskedAt = now, Outcome = IntroDbOutcomes.Found, DueAt = now + Spread(settings, seeding: true),
                Segments = seeded.Count
            });
            await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return seeded;
        }

        var client = services.GetRequiredService<IntroDbClient>();
        // What asking again may use, and how long a daily item waits: whole days more for each such share the unwatched ones need, so
        // those asked today are not due again before the rest had their turn.
        var again = Math.Max(1, client.Usage(!string.IsNullOrEmpty(settings.IntroDbApiKeyRef)).Limit / AgainPart);
        var daily = DailyWait + TimeSpan.FromDays(Math.Max(0, (await UnwatchedAsync(database, now, cancellationToken).ConfigureAwait(false) - 1) / again));
        if (record is not null && (!Due(record, item, existing.Count, now, daily, settings) ||
            record.DueAt is not null && !Recent(item, now) && await AskedAsync(database, client, now, cancellationToken).ConfigureAwait(false) >= again))
        {
            // A recap dropped because Recap is off leaves one row fewer; the record follows, so the next scan does not ask again.
            var kept = RecapFirstOfTwoIntros(existing, settings);
            if (kept.Count != existing.Count && record.Outcome == IntroDbOutcomes.Found)
            {
                record.Segments = kept.Count;
                await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            return kept;
        }

        // A file that just arrived is not read yet. Without its length, credits that run to the end have no end and were dropped,
        // and the item then waited a month (idb.r2). Nothing is recorded, so the pass after its metadata asks (IntroDbTriggers).
        if (item.RunTimeTicks is not > 0)
        {
            logger.LogInformation("Skip times for {Title}: not asked yet, Jellyfin has not read the video's length", Title(item));
            return existing;
        }

        var query = BuildQuery(item);
        if (query is null) return existing;
        var key = await services.GetRequiredService<AcquisitionSecretStore>().GetAsync(settings.IntroDbApiKeyRef, cancellationToken).ConfigureAwait(false);
        // While nobody has watched it, an answer that leaves a kind out, or has nothing, does not take the times found before away (idb.r6).
        // Once watched, or when an administrator asked for it, the answer is taken as it is.
        var unwatched = !Watched(item);
        var often = unwatched || Recent(item, now);
        var keep = unwatched && record?.DueAt is not null;
        var answer = await client.LookupAsync(query, key, cancellationToken).ConfigureAwait(false);
        switch (answer.Kind)
        {
            case IntroDbAnswers.Found:
            {
                var segments = Map(answer.Ranges, item, settings, existing, keep, out var usable);
                // An answer without one usable range while a kind is switched on (empty arrays, ranges dropped for want of a runtime)
                // is not TheIntroDB's "nothing here": keep the rows. Otherwise the mapped segments replace them, which clears the
                // rows of kinds switched off (all of them when every kind is off).
                var anyKind = settings.IntroDbIntro || settings.IntroDbRecap || settings.IntroDbCredits || settings.IntroDbPreview;
                var kept = anyKind && !usable;
                record = await RecordAsync(database, record, item.Id, IntroDbOutcomes.Found, now + Spread(settings, seeding: false),
                    kept ? existing.Count : segments.Count, cancellationToken).ConfigureAwait(false);
                LogAnswer(item, string.Join(", ", answer.Ranges.Select(range => $"{range.Kind} {Seconds(range.StartMs) ?? "start"}-{Seconds(range.EndMs) ?? "end"}")),
                    kept ? existing : segments, often ? daily : null, record);
                return kept ? existing : segments;
            }

            case IntroDbAnswers.NotFound:
            {
                var kept = keep ? existing.Where(segment => Enabled(settings, segment.Type)).ToList() : [];
                record = kept.Count > 0
                    ? await RecordAsync(database, record, item.Id, IntroDbOutcomes.Found, now + Spread(settings, seeding: false), kept.Count, cancellationToken).ConfigureAwait(false)
                    : await RecordAsync(database, record, item.Id, IntroDbOutcomes.NotFound, now + NotFoundWait, 0, cancellationToken).ConfigureAwait(false);
                LogAnswer(item, "nothing for it", kept, often ? daily : null, record);
                return kept;
            }

            case IntroDbAnswers.Refused:
                record = await RecordAsync(database, record, item.Id, IntroDbOutcomes.Refused, now + NotFoundWait, existing.Count, cancellationToken).ConfigureAwait(false);
                LogAnswer(item, "that it does not know this number", existing, often ? daily : null, record);
                return existing;
            case IntroDbAnswers.Unauthorized:
                if (Interlocked.Exchange(ref _refusedKeyLogged, settings.IntroDbApiKeyRef ?? string.Empty) != (settings.IntroDbApiKeyRef ?? string.Empty))
                    logger.LogWarning("TheIntroDB refused JellyfinMod's API key; lookups keep the existing skip times until the key is changed in Settings › TheIntroDB");
                return existing;
            default:
                logger.LogInformation("Skip times for {Title}: no answer ({Answer}), asked again at the next scan", Title(item), answer.Kind);
                return existing;
        }
    }

    /// <summary>One line per answer: what TheIntroDB sent, what is saved from it, and when it is asked again (idb.r2).</summary>
    private void LogAnswer(BaseItem item, string answer, IReadOnlyList<MediaSegmentDto> saved, TimeSpan? daily, IntroDbLookup record) =>
        logger.LogInformation("Skip times for {Title} ({Length} s): TheIntroDB answered {Answer}; saved {Saved}; asked again after {Due:yyyy-MM-dd HH:mm} UTC",
            Title(item), Seconds(item.RunTimeTicks / TimeSpan.TicksPerMillisecond), answer,
            saved.Count == 0 ? "nothing" : string.Join(", ", saved.Select(segment =>
                $"{segment.Type} {Seconds(segment.StartTicks / TimeSpan.TicksPerMillisecond)}-{Seconds(segment.EndTicks / TimeSpan.TicksPerMillisecond)}")),
            daily is { } wait && record.AskedAt + wait is var next && next < record.DueAt ? next : record.DueAt);

    private static string? Seconds(long? milliseconds) => milliseconds is { } value ? (value / 1000d).ToString("0.#", CultureInfo.InvariantCulture) : null;

    private static string Title(BaseItem item) =>
        item is Episode episode ? $"{episode.SeriesName} S{episode.ParentIndexNumber}E{episode.IndexNumber}" : item.Name;

    /// <summary>
    /// Whether a recorded item is asked now. Until a user has watched it, a day after it was last asked, whatever the answer and its
    /// stored due time: times are added and corrected on TheIntroDB long after an item was first found (idb.r5). In a library too large to
    /// ask daily within a tenth of TheIntroDB's limit, each waits its turn longer (idb.r6). Watched, a found or refused
    /// item waits for its due time and a not-found one 14 days. An episode that aired within the last week is asked daily all the same.
    /// A found item whose rows are no longer the ones it wrote (Jellyfin's segment editor, a replace-all refresh removed them) is asked at once.
    /// </summary>
    private bool Due(IntroDbLookup record, BaseItem item, int existingCount, DateTime now, TimeSpan daily, PluginConfiguration settings) => record.Outcome switch
    {
        IntroDbOutcomes.Found => existingCount != record.Segments || Usual(record, settings) is not { } due || due <= now || DailyDue(record, item, now, daily),
        // Counted from when it was asked: one watched since, or not, changes the wait.
        IntroDbOutcomes.NotFound => record.AskedAt + NotFoundWait <= now || DailyDue(record, item, now, daily),
        IntroDbOutcomes.Refused => Usual(record, settings) is not { } due || due <= now || DailyDue(record, item, now, daily),
        _ => true
    };

    /// <summary>
    /// When it is asked again once watched. Before idb.r6 an unwatched one's due time was a day away: watched since, it waits the usual time.
    /// </summary>
    private static DateTime? Usual(IntroDbLookup record, PluginConfiguration settings) =>
        record.DueAt is { } due && settings.IntroDbTestRefreshSeconds <= 0 && due - record.AskedAt <= DailyWait
            ? record.AskedAt + (record.Outcome == IntroDbOutcomes.Refused ? NotFoundWait : TimeSpan.FromDays(Math.Clamp(settings.IntroDbRefreshDays, 1, 365)))
            : record.DueAt;

    /// <summary>Whether any user has watched it, as Jellyfin has it stored; unknown counts as not watched.</summary>
    private bool Watched(BaseItem item) =>
        StoredUserData.TryItem(library, item.Id, out var stored, out _) == StoredRead.Found &&
        Users().Any(user => services.GetRequiredService<IUserDataManager>().GetUserData(user, stored!)?.Played == true);

    private User[] Users()
    {
        var now = DateTime.UtcNow;
        if (_users is not { } read || read.At + UsersKept < now) _users = read = (now, services.GetRequiredService<IUserManager>().GetUsers().ToArray());
        return read.All;
    }

    private bool DailyDue(IntroDbLookup record, BaseItem item, DateTime now, TimeSpan daily) =>
        record.AskedAt + DailyWait <= now && (Recent(item, now) || record.AskedAt + daily <= now && !Watched(item));

    /// <summary>
    /// How much was asked today (UTC), new items included: what SQLite holds, so a restart does not start the count again, or this
    /// server's own count, which has the lookups that failed.
    /// </summary>
    private static async Task<int> AskedAsync(ModDbContext database, IntroDbClient client, DateTime now, CancellationToken cancellationToken)
    {
        var today = now.Date;
        return Math.Max(client.SentToday, await database.IntroDbLookups.CountAsync(row => row.AskedAt >= today, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>How many recorded items no user has watched; it only sets the pace, so it is counted once an hour.</summary>
    private async Task<int> UnwatchedAsync(ModDbContext database, DateTime now, CancellationToken cancellationToken)
    {
        if (_unwatched is { } counted && counted.At + TimeSpan.FromHours(1) > now) return counted.Count;
        var watched = Users().SelectMany(user => library.GetItemIds(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode], IsPlayed = true, Recursive = true, GroupByPresentationUniqueKey = false
        })).ToHashSet();
        var recorded = await database.IntroDbLookups.Select(row => row.ItemId).ToListAsync(cancellationToken).ConfigureAwait(false);
        var count = recorded.Count(id => !watched.Contains(id));
        _unwatched = (now, count);
        return count;
    }

    private static bool Recent(BaseItem item, DateTime now) => item is Episode && item.PremiereDate is { } aired && aired > now.AddDays(-7);

    /// <summary>
    /// When a found item is asked again: the refresh window ±25 %, or a seeded one anywhere within the window; the hidden test
    /// setting replaces both with a fixed number of seconds.
    /// </summary>
    private static TimeSpan Spread(PluginConfiguration settings, bool seeding)
    {
        if (settings.IntroDbTestRefreshSeconds > 0) return TimeSpan.FromSeconds(settings.IntroDbTestRefreshSeconds);
        var days = Math.Clamp(settings.IntroDbRefreshDays, 1, 365);
        var factor = seeding ? Random.Shared.NextDouble() : 0.75 + Random.Shared.NextDouble() * 0.5;
        return TimeSpan.FromDays(days * factor);
    }

    private static async Task<IntroDbLookup> RecordAsync(ModDbContext database, IntroDbLookup? record, Guid itemId, string outcome, DateTime? due,
        int segments, CancellationToken cancellationToken)
    {
        if (record is null)
        {
            record = new IntroDbLookup { ItemId = itemId };
            database.IntroDbLookups.Add(record);
        }

        record.AskedAt = DateTime.UtcNow;
        record.Outcome = outcome;
        record.DueAt = due;
        record.Segments = segments;
        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return record;
    }

    /// <summary>
    /// TheIntroDB's ranges as Jellyfin segments: intro → Intro, recap → Recap, credits → Outro, preview → Preview, only the kinds
    /// switched on. A missing start is the beginning, a missing end the runtime; a range that ends where it starts is dropped.
    /// A kind switched on whose ranges are all dropped keeps its existing rows. With <paramref name="keep"/> so does one the answer leaves
    /// out, unless the answer has another kind over its middle (an intro corrected to a recap). <paramref name="usable"/> says whether any range had
    /// usable times, whatever its kind.
    /// </summary>
    private static List<MediaSegmentDto> Map(IReadOnlyList<IntroDbRange> ranges, BaseItem item, PluginConfiguration settings,
        IReadOnlyList<MediaSegmentDto> existing, bool keep, out bool usable)
    {
        var runtime = item.RunTimeTicks;
        var result = new List<MediaSegmentDto>();
        var dropped = new HashSet<MediaSegmentType>();
        usable = false;
        // Two intros and no recap, the first in the opening minute: TheIntroDB's submitters typed a "Previously on" as an
        // intro (Tulsa King S4E6: 11.8-65 s and 350-415 s), so the first one is the recap (idb.r1, the user 2026-12-18).
        var intros = ranges.Where(range => range.Kind == "intro").OrderBy(range => range.StartMs ?? 0).ToList();
        if (intros.Count >= 2 && ranges.All(range => range.Kind != "recap") && (intros[0].StartMs ?? 0) < RecapWithinMs)
            ranges = ranges.Select(range => ReferenceEquals(range, intros[0]) ? range with { Kind = "recap" } : range).ToList();
        foreach (var range in ranges)
        {
            MediaSegmentType? type = range.Kind switch
            {
                "intro" when settings.IntroDbIntro => MediaSegmentType.Intro,
                "recap" when settings.IntroDbRecap => MediaSegmentType.Recap,
                "credits" when settings.IntroDbCredits => MediaSegmentType.Outro,
                "preview" when settings.IntroDbPreview => MediaSegmentType.Preview,
                _ => null
            };
            var start = (range.StartMs ?? 0) * TimeSpan.TicksPerMillisecond;
            long? end = range.EndMs is { } endMs ? endMs * TimeSpan.TicksPerMillisecond : runtime;
            if (end is not { } stop || stop <= start)
            {
                if (type is { } droppedType) dropped.Add(droppedType);
                continue;
            }

            usable = true;
            if (type is null) continue;
            result.Add(new MediaSegmentDto { Id = Guid.NewGuid(), ItemId = item.Id, Type = type.Value, StartTicks = start, EndTicks = stop });
        }

        var answered = result.ToArray();
        result.AddRange(existing.Where(segment => answered.All(other => other.Type != segment.Type) && (dropped.Contains(segment.Type) ||
            keep && Enabled(settings, segment.Type) && !answered.Any(other => Holds(other, (segment.StartTicks + segment.EndTicks) / 2)))));
        return result;
    }

    private static bool Holds(MediaSegmentDto segment, long at) => segment.StartTicks <= at && at < segment.EndTicks;

    private static bool Enabled(PluginConfiguration settings, MediaSegmentType type) => type switch
    {
        MediaSegmentType.Intro => settings.IntroDbIntro,
        MediaSegmentType.Recap => settings.IntroDbRecap,
        MediaSegmentType.Outro => settings.IntroDbCredits,
        MediaSegmentType.Preview => settings.IntroDbPreview,
        _ => false
    };

    /// <summary>
    /// The same rule for rows already saved (idb.r1): two or more Intro rows, no Recap, the first starting within the opening
    /// minute — the first is a recap, so items imported before the rule pick it up at the next scan with no request. With Recap
    /// switched on it becomes a Recap (Jellyfin rewrites the rows because a type differs; the count stays); with Recap off it is left
    /// out, as a fresh answer leaves it out (Astra review, finding 11), so a "Previously on" is never skipped as an intro.
    /// </summary>
    private static IReadOnlyList<MediaSegmentDto> RecapFirstOfTwoIntros(IReadOnlyList<MediaSegmentDto> segments, PluginConfiguration settings)
    {
        var intros = segments.Where(segment => segment.Type == MediaSegmentType.Intro).OrderBy(segment => segment.StartTicks).ToList();
        if (intros.Count < 2 || segments.Any(segment => segment.Type == MediaSegmentType.Recap) ||
            intros[0].StartTicks >= RecapWithinMs * TimeSpan.TicksPerMillisecond) return segments;
        if (!settings.IntroDbRecap) return segments.Where(segment => !ReferenceEquals(segment, intros[0])).ToList();
        return segments.Select(segment => ReferenceEquals(segment, intros[0])
            ? new MediaSegmentDto { Id = segment.Id, ItemId = segment.ItemId, Type = MediaSegmentType.Recap, StartTicks = segment.StartTicks, EndTicks = segment.EndTicks }
            : segment).ToList();
    }

    /// <summary>
    /// The lookup for an item: TVDB id first, then TMDB, then IMDb. An episode is addressed by its series' ids with its season,
    /// number, own TVDB id and the series' display order; a movie or video by its own ids. Null when nothing addresses it.
    /// </summary>
    private IntroDbQuery? BuildQuery(BaseItem item)
    {
        var duration = item.RunTimeTicks is > 0 and var ticks ? ticks / TimeSpan.TicksPerMillisecond : (long?)null;
        if (item is Episode episode)
        {
            if (episode.Series is not { } series || episode.ParentIndexNumber is not { } season || episode.IndexNumber is not { } number) return null;
            if (Address(series) is not { } address) return null;
            var order = series.DisplayOrder?.Trim() ?? string.Empty;
            string? mapping = order.ToLowerInvariant() switch
            {
                "" or "aired" or "official" or "default" => null,
                "dvd" or "absolute" or "alternate" or "regional" => order.ToLowerInvariant(),
                _ => "?"
            };
            if (mapping == "?")
            {
                LogOnce(series, "TheIntroDB does not know the display order {Order}; the episodes of {Series} are not looked up", order);
                return null;
            }

            if (mapping is not null && address.Name != "tvdb_id")
            {
                LogOnce(series, "Episodes shown in {Order} order are not looked up without the series' TVDB id: {Series}", order);
                return null;
            }

            long? episodeId = long.TryParse(episode.GetProviderId(MetadataProvider.Tvdb), NumberStyles.Integer, CultureInfo.InvariantCulture, out var tvdbEpisode) &&
                tvdbEpisode > 0 ? tvdbEpisode : null;
            return new IntroDbQuery(address.Name, address.Value, season, number, episodeId, mapping, duration);
        }

        return Address(item) is { } own ? new IntroDbQuery(own.Name, own.Value, null, null, null, null, duration) : null;
    }

    private static (string Name, string Value)? Address(BaseItem item)
    {
        if (long.TryParse(item.GetProviderId(MetadataProvider.Tvdb), NumberStyles.Integer, CultureInfo.InvariantCulture, out var tvdb) && tvdb is >= 1 and <= 100_000_000)
            return ("tvdb_id", tvdb.ToString(CultureInfo.InvariantCulture));
        if (long.TryParse(item.GetProviderId(MetadataProvider.Tmdb), NumberStyles.Integer, CultureInfo.InvariantCulture, out var tmdb) && tmdb is >= 1 and <= 10_000_000)
            return ("tmdb_id", tmdb.ToString(CultureInfo.InvariantCulture));
        return item.GetProviderId(MetadataProvider.Imdb) is { } imdb && ImdbId().IsMatch(imdb) ? ("imdb_id", imdb) : null;
    }

    private void LogOnce(Series series, string message, string order)
    {
        if (!_loggedSeries.TryAdd(series.Id, 0)) return;
#pragma warning disable CA2254 // two fixed templates, chosen above
        logger.LogInformation(message, order, series.Name);
#pragma warning restore CA2254
    }

    [GeneratedRegex("^tt[0-9]{7,8}$")]
    private static partial Regex ImdbId();
}

using System.Text.Json.Nodes;
using JellyfinMod.Data;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using Episode = MediaBrowser.Controller.Entities.TV.Episode;
using Series = MediaBrowser.Controller.Entities.TV.Series;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace JellyfinMod.Services.Trakt;

/// <summary>
/// What JellyfinMod sends to Trakt for an item, and which items it sends at all (Phase 14). The stock plugin's
/// <c>TraktApi.CanSync</c> rule at v33 (a real file, a movie with an IMDb or TMDB id, an episode with a number or ids whose
/// series has TV ids), plus JellyfinMod's own: none of a library the person switched off (D188), and a placeholder only for a
/// watch (<see cref="CanShareWatch"/>).
/// </summary>
public static class TraktItems
{
    /// <summary>
    /// Whether this item is sent to (and changed from) Trakt for this person. <paramref name="libraries"/>: the ids of the libraries a
    /// removed title was in when it was removed (they no longer resolve from the title then); null reads them from the title.
    /// </summary>
    public static bool CanSync(BaseItem item, TraktAccount account, ILibraryManager library, IReadOnlyCollection<Guid>? libraries = null) =>
        !TraktPlaceholders.IsPlaceholder(item) && CanShareWatch(item, account, library, libraries);

    /// <summary>
    /// Whether a watch travels between the item and Trakt, in either direction: <see cref="CanSync"/>'s rule with the plugin's
    /// placeholders let in (user, 2026-12-06 and 2026-12-07: what Trakt has watched shows watched here, and a placeholder marked
    /// watched here, such as a cinema visit, is added to Trakt's history). Only Trakt's watches and history adds use it; a
    /// placeholder never sends a removal, a scrobble, a collection change or a resume point.
    /// </summary>
    public static bool CanShareWatch(BaseItem item, TraktAccount account, ILibraryManager library, IReadOnlyCollection<Guid>? libraries = null)
    {
        if (item is not (Movie or Episode) || item.Path is null || item.IsVirtualItem) return false;
        if (IsExcluded(item, account, library, libraries)) return false;
        if (item is Movie movie) return movie.HasProviderId(MetadataProvider.Imdb) || movie.HasProviderId(MetadataProvider.Tmdb);
        return item is Episode episode && library.GetItemById(episode.SeriesId) is Series series &&
            episode.IndexNumber.HasValue && episode.ParentIndexNumber.HasValue && HasTvIds(series);
    }

    /// <summary>Whether the item is in a library the person switched off for Trakt (by <paramref name="libraries"/> when given).</summary>
    public static bool IsExcluded(BaseItem item, TraktAccount account, ILibraryManager library, IReadOnlyCollection<Guid>? libraries = null)
    {
        if (string.IsNullOrEmpty(account.ExcludedLibraryIds)) return false;
        var excluded = account.ExcludedLibraryIds.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(id => Guid.TryParse(id, out var guid) ? guid : Guid.Empty).ToHashSet();
        return (libraries ?? library.GetCollectionFolders(item).Select(folder => folder.Id).ToList()).Any(excluded.Contains);
    }

    /// <summary>The ids Trakt knows a title by: <c>{ imdb, tmdb, tvdb }</c> (only those set).</summary>
    public static JsonObject Ids(BaseItem item)
    {
        var ids = new JsonObject();
        if (item.GetProviderId(MetadataProvider.Imdb) is { Length: > 0 } imdb) ids["imdb"] = imdb;
        if (int.TryParse(item.GetProviderId(MetadataProvider.Tmdb), out var tmdb)) ids["tmdb"] = tmdb;
        if (int.TryParse(item.GetProviderId(MetadataProvider.Tvdb), out var tvdb)) ids["tvdb"] = tvdb;
        return ids;
    }

    /// <summary>A scrobble's subject: <c>{ movie }</c> or <c>{ show, episode }</c>, with the progress.</summary>
    public static JsonObject Scrobble(BaseItem item, ILibraryManager library, double progress)
    {
        var body = new JsonObject { ["progress"] = Math.Round(progress, 2) };
        if (item is Movie)
        {
            body["movie"] = new JsonObject { ["title"] = item.Name, ["year"] = item.ProductionYear, ["ids"] = Ids(item) };
        }
        else if (item is Episode episode && library.GetItemById(episode.SeriesId) is Series series)
        {
            body["show"] = new JsonObject { ["title"] = series.Name, ["year"] = series.ProductionYear, ["ids"] = Ids(series) };
            body["episode"] = new JsonObject { ["season"] = episode.ParentIndexNumber, ["number"] = episode.IndexNumber };
        }

        return body;
    }

    /// <summary>The episode numbers a file holds: every number of a multi-episode file's range (<c>IndexNumberEnd</c>), else its one.</summary>
    public static IEnumerable<int> Numbers(Episode episode)
    {
        if (episode.IndexNumber is not { } first) yield break;
        var last = episode.IndexNumberEnd is { } end && end > first ? end : first;
        for (var number = first; number <= last; number++) yield return number;
    }

    /// <summary>
    /// A history (or collection) body for several titles: <c>{ movies: [...], shows: [{ ids, seasons: [{ number, episodes }] }] }</c>,
    /// each with its time under <paramref name="timeKey"/> (<c>watched_at</c> or <c>collected_at</c>), or none when null. A
    /// multi-episode file goes as each episode of its range, or only those <paramref name="include"/> takes; an episode's time is
    /// <paramref name="episodeAt"/>'s when it gives one (each episode's own), else the title's.
    /// </summary>
    public static JsonObject Batch(IEnumerable<(BaseItem Item, DateTime? At)> titles, ILibraryManager library, string timeKey = "watched_at",
        Func<BaseItem, JsonObject?>? details = null, Func<BaseItem, int, bool>? include = null, Func<BaseItem, int, DateTime?>? episodeAt = null)
    {
        var movies = new JsonArray();
        var shows = new Dictionary<Guid, (Series Series, SortedDictionary<int, JsonArray> Seasons)>();
        foreach (var (item, at) in titles)
        {
            var extra = details?.Invoke(item);
            if (item is Movie)
            {
                var movie = new JsonObject { ["title"] = item.Name, ["year"] = item.ProductionYear, ["ids"] = Ids(item) };
                if (at is { } time) movie[timeKey] = Iso(time);
                Merge(movie, extra);
                movies.Add(movie);
            }
            else if (item is Episode { ParentIndexNumber: { } season } episode && library.GetItemById(episode.SeriesId) is Series series)
            {
                foreach (var number in Numbers(episode).Where(number => include?.Invoke(item, number) ?? true))
                {
                    if (!shows.TryGetValue(series.Id, out var show)) shows[series.Id] = show = (series, new SortedDictionary<int, JsonArray>());
                    if (!show.Seasons.TryGetValue(season, out var episodes)) show.Seasons[season] = episodes = new JsonArray();
                    var entry = new JsonObject { ["number"] = number };
                    if ((episodeAt?.Invoke(item, number) ?? at) is { } time) entry[timeKey] = Iso(time);
                    Merge(entry, extra);
                    episodes.Add(entry);
                }
            }
        }

        var showArray = new JsonArray();
        foreach (var (series, seasons) in shows.Values)
        {
            showArray.Add(new JsonObject
            {
                ["title"] = series.Name,
                ["year"] = series.ProductionYear,
                ["ids"] = Ids(series),
                ["seasons"] = new JsonArray(seasons.Select(pair => (JsonNode)new JsonObject { ["number"] = pair.Key, ["episodes"] = pair.Value }).ToArray())
            });
        }

        return new JsonObject { ["movies"] = movies, ["shows"] = showArray };
    }

    /// <summary>The titles of a sync answer's <c>not_found</c>, by their ids, or by season and number within a show.</summary>
    public static void NotFound(JsonNode? body, IReadOnlyList<BaseItem> sent, HashSet<Guid> failed, ILibraryManager library)
    {
        var notFound = body?["not_found"];
        if (notFound is null) return;
        foreach (var movie in notFound["movies"]?.AsArray() ?? [])
        {
            foreach (var item in sent.Where(item => item is Movie && Same(movie?["ids"], item))) failed.Add(item.Id);
        }

        foreach (var show in notFound["shows"]?.AsArray() ?? [])
        {
            foreach (var item in sent.OfType<Episode>().Where(item => library.GetItemById(item.SeriesId) is Series series && Same(show?["ids"], series))) failed.Add(item.Id);
        }

        foreach (var entry in notFound["episodes"]?.AsArray() ?? [])
        {
            var season = entry?["season"]?.GetValue<int>();
            var number = entry?["number"]?.GetValue<int>();
            // The episode's own ids pick it when the answer carries them; otherwise every sent episode with that numbering stays
            // failed, since the answer cannot tell which show's it was, and a failure is never reported as a success
            // (hard-coded audit, finding 36).
            var matches = sent.OfType<Episode>().Where(item => item.ParentIndexNumber == season && number is { } value && Numbers(item).Contains(value)).ToList();
            var byIds = matches.Where(item => Same(entry?["ids"], item)).ToList();
            foreach (var match in byIds.Count > 0 ? byIds : matches) failed.Add(match.Id);
        }
    }

    /// <summary>A time as Trakt takes it: UTC with milliseconds and a Z.</summary>
    public static string Iso(DateTime time) => DateTime.SpecifyKind(time, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Whether a Trakt id set names this item (any id both carry agrees).</summary>
    public static bool Same(JsonNode? traktIds, BaseItem item)
    {
        if (traktIds is null) return false;
        static string? Read(JsonNode? node) => node is null ? null : node.GetValueKind() == System.Text.Json.JsonValueKind.String ? node.GetValue<string>() : node.ToJsonString();
        return Matches(Read(traktIds["imdb"]), item.GetProviderId(MetadataProvider.Imdb)) ||
            Matches(Read(traktIds["tmdb"]), item.GetProviderId(MetadataProvider.Tmdb)) ||
            Matches(Read(traktIds["tvdb"]), item.GetProviderId(MetadataProvider.Tvdb));
    }

    private static bool Matches(string? trakt, string? local) =>
        !string.IsNullOrEmpty(trakt) && trakt != "null" && !string.IsNullOrEmpty(local) && string.Equals(trakt, local, StringComparison.OrdinalIgnoreCase);

    private static void Merge(JsonObject target, JsonObject? extra)
    {
        if (extra is null) return;
        foreach (var (key, value) in extra.ToList()) target[key] = value?.DeepClone();
    }

    private static bool HasTvIds(BaseItem item) => item.HasProviderId(MetadataProvider.Imdb) || item.HasProviderId(MetadataProvider.Tmdb) ||
        item.HasProviderId(MetadataProvider.Tvdb) || item.HasProviderId(MetadataProvider.TvRage);
}

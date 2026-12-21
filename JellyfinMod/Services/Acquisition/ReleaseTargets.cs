using System.Text.Json;
using JellyfinMod.Data;

namespace JellyfinMod.Services.Acquisition;

/// <summary>What a search covers (season and series packs, 2026-10-08).</summary>
public static class ReleaseScopes
{
    /// <summary>One movie entry: the implicit scope of a movie.</summary>
    public const string Title = "title";

    /// <summary>One episode.</summary>
    public const string Episode = "episode";

    /// <summary>Every aired, tracked episode of one season, through a pack of exactly that season.</summary>
    public const string Season = "season";

    /// <summary>Every aired, tracked episode outside specials, through a complete-series pack or a covering range.</summary>
    public const string Series = "series";

    /// <summary>Whether a scope is a pack scope.</summary>
    public static bool IsPack(string? scope) => scope is Season or Series;
}

/// <summary>One episode a pack search covers, with whether it already holds a file and, where the search counted them, how many.</summary>
public sealed record CoveredEpisode(Guid Id, int SeasonNumber, int EpisodeNumber, bool Held, int? RuntimeMinutes, int? Files = null);

/// <summary>Builds the search target of an entry or episode, shared by the picker and automation.</summary>
public static class ReleaseTargets
{
    /// <summary>Returns the target of one movie entry or one episode.</summary>
    public static ReleaseTarget For(Entry entry, Episode? episode)
    {
        var metadata = entry.MetadataJson is { } json ? JsonSerializer.Deserialize<TmdbMetadata>(json) : null;
        // A folder's provider tags are never searched for: no text-only indexer finds "The Matrix (1999) [tmdbid-603]"
        // (2026-10-26). A movie's year is added to its query anyway; a series keeps it in the title.
        return new ReleaseTarget(entry.Id, episode?.Id, entry.MediaType, SearchTitle(entry),
            metadata?.OriginalTitle, TargetYear(entry),
            episode?.SeasonNumber, episode?.EpisodeNumber,
            // An episode's own runtime only: a series average would be a guessed duration (P4.A4).
            entry.MediaType == "series" ? episode?.RuntimeMinutes : metadata?.RuntimeMinutes,
            entry.ImdbId ?? metadata?.ImdbId, entry.TmdbId, metadata?.TvdbId)
        {
            Scope = entry.MediaType == "series" ? ReleaseScopes.Episode : ReleaseScopes.Title
        };
    }

    private static string SearchTitle(Entry entry) => Import.ImportNaming.TitleOf(entry.Title, keepYear: entry.MediaType == "series");

    // A folder-named entry has no year until Jellyfin reads its metadata; the folder's year then keeps "Dune (1984)" from
    // admitting a text-only Dune 2021 (final review 2026-10-26, finding 5).
    private static int? TargetYear(Entry entry) => entry.Year ?? Import.ImportNaming.FolderYearOf(entry.Title);

    /// <summary>
    /// The episodes a pack scope covers: the series' aired, tracked episodes of that season (season scope) or of every season
    /// but specials (series scope). An episode counts as aired once its air date has passed or it already holds a file.
    /// </summary>
    public static List<Episode> Covered(IEnumerable<Episode> episodes, string scope, int? seasonNumber, DateTime now) => episodes
        .Where(episode => episode.SeasonNumber > 0 && (scope != ReleaseScopes.Season || episode.SeasonNumber == seasonNumber))
        .Where(episode => episode.AirDate is { } aired && aired <= now || episode.State == FileState.OnDisk)
        .OrderBy(episode => episode.SeasonNumber).ThenBy(episode => episode.EpisodeNumber).ToList();

    /// <summary>
    /// Returns the target of a season or series pack. Size per hour is checked against the summed runtime of the covered
    /// episodes; an episode without a runtime counts as the series' typical one (the median of the known runtimes, else the
    /// series' own), and with neither the runtime stays unknown. <paramref name="files"/> counts each covered episode's files, for
    /// the picker's Replace (an episode it does not name holds none).
    /// </summary>
    public static ReleaseTarget ForPack(Entry entry, string scope, int? seasonNumber, IReadOnlyList<Episode> covered,
        IEnumerable<Episode> allEpisodes, IReadOnlyDictionary<Guid, int>? files = null)
    {
        var metadata = entry.MetadataJson is { } json ? JsonSerializer.Deserialize<TmdbMetadata>(json) : null;
        var known = allEpisodes.Where(episode => episode.RuntimeMinutes is > 0).Select(episode => episode.RuntimeMinutes!.Value)
            .OrderBy(value => value).ToArray();
        int? typical = known.Length > 0 ? known[known.Length / 2] : metadata?.RuntimeMinutes is > 0 ? metadata.RuntimeMinutes : null;
        int? runtime = covered.Count == 0 ? null : 0;
        foreach (var episode in covered)
        {
            var minutes = episode.RuntimeMinutes is > 0 ? episode.RuntimeMinutes : typical;
            runtime = minutes is null || runtime is null ? null : runtime + minutes;
        }

        return new ReleaseTarget(entry.Id, null, entry.MediaType, SearchTitle(entry), metadata?.OriginalTitle,
            TargetYear(entry),
            scope == ReleaseScopes.Season ? seasonNumber : null, null, runtime, entry.ImdbId ?? metadata?.ImdbId, entry.TmdbId,
            metadata?.TvdbId)
        {
            Scope = scope,
            // Each covered episode keeps the runtime the sum above counted, so a partial pack is sized by its own episodes.
            Covered = covered.Select(episode => new CoveredEpisode(episode.Id, episode.SeasonNumber, episode.EpisodeNumber,
                episode.State == FileState.OnDisk, episode.RuntimeMinutes is > 0 ? episode.RuntimeMinutes : typical,
                files is null ? null : files.GetValueOrDefault(episode.Id))).ToArray(),
            SeasonEpisodes = scope == ReleaseScopes.Season ? allEpisodes.Count(episode => episode.SeasonNumber == seasonNumber) : null
        };
    }

    /// <summary>
    /// The covered episodes a release holds in a pack search: those of the seasons a pack names (all of them for a complete
    /// pack), or, in a season search, the episodes of that season a run such as <c>S04E01-E09</c> names (Get a Release,
    /// 2026-12-13: a partial pack is listed as "9 of 10", not rejected). A season-titled pack is taken to hold every covered
    /// episode of its season, unless the title numbers them (<see cref="ParsedRelease.PackEpisodes"/>). The one answer the evaluator,
    /// the coverage, the order and a grab's claims share.
    /// </summary>
    public static IReadOnlyList<CoveredEpisode> Holds(ReleaseTarget target, ParsedRelease parsed)
    {
        if (!ReleaseScopes.IsPack(target.Scope)) return [];
        if (!parsed.SeasonPack)
            return target.Scope == ReleaseScopes.Season && parsed.EpisodeNumbers.Count > 1 && parsed.SeasonNumber == target.SeasonNumber
                ? target.Covered.Where(episode => episode.SeasonNumber == parsed.SeasonNumber && parsed.EpisodeNumbers.Contains(episode.EpisodeNumber)).ToArray()
                : [];
        var seasons = parsed.PackSeasons();
        var complete = parsed.SeriesPack && seasons.Count == 0;
        // A tracker's whole-season title that numbers its episodes holds those only (Astra review, finding 12).
        return target.Covered.Where(episode => (complete || seasons.Contains(episode.SeasonNumber)) &&
            (parsed.PackEpisodes is not { Count: > 0 } named || named.Contains(episode.EpisodeNumber))).ToArray();
    }

    /// <summary>The summed runtime of some covered episodes, or null when one is unknown or there are none.</summary>
    public static int? Runtime(IReadOnlyList<CoveredEpisode> episodes)
    {
        if (episodes.Count == 0) return null;
        var total = 0;
        foreach (var episode in episodes)
        {
            if (episode.RuntimeMinutes is not > 0) return null;
            total += episode.RuntimeMinutes.Value;
        }

        return total;
    }
}

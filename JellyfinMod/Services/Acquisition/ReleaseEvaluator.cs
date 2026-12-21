using System.Text.Json.Serialization;

namespace JellyfinMod.Services.Acquisition;

/// <summary>
/// What a search is for: one library-scoped movie entry, one stable episode, or the episodes of a season or series pack.
/// A pack target carries its season (season scope only), no episode, and the summed runtime of the episodes it covers.
/// </summary>
public sealed record ReleaseTarget(
    Guid EntryId,
    Guid? EpisodeId,
    string MediaType,
    string Title,
    string? OriginalTitle,
    int? Year,
    int? SeasonNumber,
    int? EpisodeNumber,
    int? RuntimeMinutes,
    string? ImdbId,
    int TmdbId,
    int? TvdbId)
{
    /// <summary>Gets the scope: <c>title</c>, <c>episode</c>, <c>season</c> or <c>series</c> (see <see cref="ReleaseScopes"/>).</summary>
    public string Scope { get; init; } = ReleaseScopes.Episode;

    /// <summary>Gets the episodes a pack scope covers; empty for a title or an episode.</summary>
    public IReadOnlyList<CoveredEpisode> Covered { get; init; } = [];

    /// <summary>
    /// Gets how many episodes TMDB lists for the searched season, aired or not: the M of a season search's "N of M"
    /// (Get a Release, 2026-12-13). Null outside a season search.
    /// </summary>
    public int? SeasonEpisodes { get; init; }

    /// <summary>Gets the seasons the covered episodes belong to, in order.</summary>
    public IReadOnlyList<int> CoveredSeasons() => Covered.Select(episode => episode.SeasonNumber).Distinct().Order().ToArray();
}

/// <summary>
/// A profile as evaluated: ordered qualities, optional size-per-hour limits, and the Prefer field with what the ticked TVs
/// play (Phase 12 M30; null TVs when none is ticked).
/// </summary>
public sealed record EvaluationProfile(
    Guid Id,
    string Name,
    int Revision,
    IReadOnlyList<string> Qualities,
    long? MinimumBytesPerHour,
    long? MaximumBytesPerHour,
    string? Prefer = null,
    TvCapabilities? Tvs = null)
{
    /// <summary>The evaluated form of a stored profile under the current settings (its Prefer and the ticked TVs).</summary>
    public static EvaluationProfile From(JellyfinMod.Data.AcquisitionQualityProfile profile, JellyfinMod.Data.AcquisitionSettings settings) =>
        new(profile.Id, profile.Name, profile.Revision, AcquisitionConfiguration.Qualities(profile), profile.MinimumBytesPerHour,
            profile.MaximumBytesPerHour, profile.Prefer, profile.Prefer == JellyfinMod.Data.ProfilePreferences.Tvs
                ? TvCatalog.Capabilities(settings.TvModels) : null);
}

/// <summary>How a feed row was found, which decides whether its identity is verified.</summary>
public enum SearchIdentity
{
    /// <summary>Found by an advertised provider-id search parameter.</summary>
    ProviderId,

    /// <summary>Found by free-text query only; never grabbable.</summary>
    QueryOnly
}

/// <summary>One stable hard rejection.</summary>
public sealed record ReleaseRejection(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("message")] string Message);

/// <summary>One documented score contribution.</summary>
public sealed record ScoreContribution(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("points")] int Points);

/// <summary>A deterministic evaluation of one feed row against a target and profile.</summary>
public sealed record ReleaseEvaluation(
    bool Eligible,
    int Score,
    IReadOnlyList<ScoreContribution> Contributions,
    IReadOnlyList<ReleaseRejection> Rejections,
    string Identity);

/// <summary>The facts about one feed row that evaluation uses; unknown values stay null.</summary>
public sealed record ReleaseFacts(
    ParsedRelease Parsed,
    SearchIdentity Search,
    long? Size,
    int? Seeders,
    bool? Freeleech,
    string? ImdbId,
    int? TmdbId,
    int? TvdbId,
    int? SeasonAttribute,
    int? EpisodeAttribute,
    bool HasLocator,
    bool LocatorHostAllowed,
    string? UnsupportedHashReason,
    IReadOnlyList<int> Categories,
    string? RawTitle = null,
    IReadOnlyCollection<string>? ConflictingIds = null);

/// <summary>
/// Applies hard constraints before scoring and exposes every rejection and score contribution (P4.A4).
/// </summary>
/// <remarks>
/// Scoring version <see cref="Version"/>: quality rank is <c>(count - index) * 100</c> for the profile's ordered
/// list; proper or repack adds 15; freeleech adds 10; known seeders add up to 20 on a logarithmic scale; a profile's Prefer adds
/// up to 20 for the picture and 20 for the sound (Phase 12, <see cref="ReleasePreference"/>), so everything but the quality
/// stays under one quality step. Ties are broken by seeders (unknown last), then indexer priority, then newer publication,
/// then release id.
/// </remarks>
public static class ReleaseEvaluator
{
    /// <summary>The scoring rules version recorded on every grab.</summary>
    public const string Version = "p12.m30.v1";

    /// <summary>
    /// The identity of an episodic text match that carries no year: grabbable by hand, never by automation, because nothing
    /// tells same-named series apart (whole-review chunk 2a, P2 6).
    /// </summary>
    public const string TitleWithoutYear = "title_without_year";

    /// <summary>Evaluates one row.</summary>
    public static ReleaseEvaluation Evaluate(ReleaseTarget target, EvaluationProfile profile, ReleaseFacts facts)
    {
        var rejections = new List<ReleaseRejection>();
        var parsed = facts.Parsed;
        var identity = IdentityRejections(target, facts, rejections);

        if (!facts.HasLocator)
            rejections.Add(new("no_download_locator", "The indexer did not provide a torrent or magnet link."));
        else if (!facts.LocatorHostAllowed)
            rejections.Add(new("download_host_not_allowed",
                "The torrent link points to a host this indexer is not allowed to use."));
        if (facts.UnsupportedHashReason is { } hashReason)
            rejections.Add(new("unsupported_hash", hashReason));

        if (parsed.Source == "cam")
            rejections.Add(new("quality_forbidden", "Camera, telesync and screener copies are never acquired."));
        else if (parsed.Source == "disc")
            rejections.Add(new("full_disc", "Full disc releases cannot be imported."));
        else if (parsed.Quality is null)
            rejections.Add(new("quality_unknown", parsed.Resolution is null
                ? "The resolution could not be read from the release title."
                : "The source could not be read from the release title."));
        else if (!profile.Qualities.Contains(parsed.Quality))
            rejections.Add(new("quality_not_allowed", $"{parsed.Quality} is not allowed by profile {profile.Name}."));

        if (profile.MinimumBytesPerHour.HasValue || profile.MaximumBytesPerHour.HasValue)
        {
            if (facts.Size is not > 0)
                rejections.Add(new("size_unknown", "The profile limits size, but the indexer did not report one."));
            else if (RuntimeOf(target, parsed) is not { } runtime)
                rejections.Add(new("runtime_unknown", "The profile limits size per hour, but the runtime is unknown."));
            else
            {
                var perHour = (long)(facts.Size.Value / (runtime / 60.0));
                if (profile.MinimumBytesPerHour is { } minimum && perHour < minimum)
                    rejections.Add(new("size_below_minimum", "The release is smaller than the profile allows."));
                if (profile.MaximumBytesPerHour is { } maximum && perHour > maximum)
                    rejections.Add(new("size_above_maximum", "The release is larger than the profile allows."));
            }
        }

        var contributions = new List<ScoreContribution>();
        if (parsed.Quality is not null && profile.Qualities.ToList().IndexOf(parsed.Quality) is var index and >= 0)
            contributions.Add(new("quality_rank", (profile.Qualities.Count - index) * 100));
        if (parsed.Proper || parsed.Repack) contributions.Add(new("proper_or_repack", 15));
        if (facts.Freeleech == true) contributions.Add(new("freeleech", 10));
        if (facts.Seeders is { } seeders and > 0)
            contributions.Add(new("seeders", Math.Min(20, (int)Math.Floor(Math.Log2(seeders + 1) * 4))));
        var (picture, sound) = ReleasePreference.Points(profile.Prefer, profile.Tvs, parsed);
        if (picture > 0) contributions.Add(new("prefer_picture", picture));
        if (sound > 0) contributions.Add(new("prefer_sound", sound));
        return new ReleaseEvaluation(rejections.Count == 0, contributions.Sum(item => item.Points), contributions,
            rejections, identity);
    }

    /// <summary>
    /// The runtime a release's size is judged against: a pack's own episodes (a partial pack holds fewer than the season),
    /// else the target's.
    /// </summary>
    private static int? RuntimeOf(ReleaseTarget target, ParsedRelease parsed)
    {
        var runtime = ReleaseScopes.IsPack(target.Scope) && ReleaseTargets.Holds(target, parsed) is { Count: > 0 } held
            ? ReleaseTargets.Runtime(held)
            : target.RuntimeMinutes;
        return runtime is > 0 ? runtime : null;
    }

    private static string IdentityRejections(ReleaseTarget target, ReleaseFacts facts, List<ReleaseRejection> rejections)
    {
        var parsed = facts.Parsed;
        // A season named with episodes the parser cannot read as that season's (S01E01- S02E02, S01E02 -E01) is still a TV
        // release: the film is never verified by it (Astra re-review 4, P2 3).
        var episodic = parsed.EpisodeNumbers.Count > 0 || parsed.SeasonPack || parsed.DailyNumbering ||
            parsed.SeasonNumber is not null && parsed.EpisodeNumbers.Count == 0;
        if (target.MediaType == "movie")
        {
            if (episodic) rejections.Add(new("media_type_mismatch", "The release is a TV episode or season."));
        }
        else if (ReleaseScopes.IsPack(target.Scope))
        {
            PackRejections(target, facts, rejections);
        }
        else
        {
            if (target.SeasonNumber == 0)
                rejections.Add(new("ambiguous_special",
                    "Specials are numbered differently by TMDB and indexers, so they cannot be matched safely yet."));
            else if (parsed.SeasonPack)
                rejections.Add(new("season_pack", "Season packs are not supported until their import mapping exists."));
            else if (parsed.EpisodeNumbers.Count > 1)
                rejections.Add(new("multi_episode", "Multi-episode releases are not supported yet."));
            else if (parsed.DailyNumbering)
                rejections.Add(new("ambiguous_numbering", "Date-numbered releases cannot be matched to an episode."));
            else if (parsed.AbsoluteNumbering && parsed.EpisodeNumbers.Count == 0)
                rejections.Add(new("absolute_numbering", "Absolute-numbered releases are not supported yet."));
            else if (parsed.EpisodeNumbers.Count == 0 || parsed.SeasonNumber is null)
                rejections.Add(new("ambiguous_numbering", "No season and episode number could be read."));
            else if (parsed.SeasonNumber != target.SeasonNumber || parsed.EpisodeNumbers[0] != target.EpisodeNumber)
                rejections.Add(new("episode_mismatch",
                    $"The release is S{parsed.SeasonNumber:00}E{parsed.EpisodeNumbers[0]:00}, not the requested episode."));
            if (facts.SeasonAttribute is { } season && season != target.SeasonNumber ||
                facts.EpisodeAttribute is { } episode && episode != target.EpisodeNumber)
                rejections.Add(new("episode_mismatch", "The indexer reports a different season or episode."));
        }

        // TMDB numbers movies and series apart (604 is both The Matrix Reloaded and Teen Titans), so a TMDB id means something only
        // within one kind (2026-10-24). A release the indexer lists as the other kind is refused, whatever number it carries; one
        // only its name calls a series is already refused for a movie above, and its ids are not used. A release whose kind
        // cannot be decided keeps the rule from before: a movie compares TMDB ids, a series TVDB ids only.
        var (kind, listed) = ReleaseKind(facts, episodic);
        var targetKind = target.MediaType == "movie" ? "movie" : "series";
        if (kind is not null && kind != targetKind && listed)
        {
            rejections.Add(new("identity_mismatch", kind == "movie"
                ? "The indexer lists this release as a movie, not a series."
                : "The indexer lists this release as a TV series, not a movie."));
            return "mismatch";
        }

        var tmdbComparable = kind == targetKind || kind is null && targetKind == "movie";
        var tmdbKnown = tmdbComparable && facts.TmdbId is > 0 && target.TmdbId > 0;

        // An id the indexer reports with two different values names no one title: the row is refused as a mismatch, as a
        // different id is, wherever that id would be compared, that is where the title knows it too (Astra re-review, P2 6).
        if (facts.ConflictingIds is { Count: > 0 } conflicting && (tmdbComparable && target.TmdbId > 0 && conflicting.Contains("tmdb") ||
                (targetKind == "movie" ? target.ImdbId is not null && conflicting.Contains("imdb") : target.TvdbId is not null && conflicting.Contains("tvdb"))))
        {
            rejections.Add(new("identity_mismatch", "The indexer reports two different identities for this release."));
            return "mismatch";
        }

        // A reported provider id that disagrees is a hard mismatch, whatever the title says. An id counts only when both sides
        // know it: a title found in the library may know its TMDB id but not its IMDb one, and a release that reports both must
        // not be refused for the one the title lacks (2026-10-24).
        var idMismatch = tmdbKnown && facts.TmdbId != target.TmdbId || (targetKind == "movie"
            ? facts.ImdbId is { } imdb && target.ImdbId is not null && !SameImdb(imdb, target.ImdbId)
            : facts.TvdbId is { } tvdb && target.TvdbId is not null && tvdb != target.TvdbId);
        if (idMismatch)
        {
            rejections.Add(new("identity_mismatch", "The indexer reports a different title identity."));
            return "mismatch";
        }

        // Most public trackers advertise no id search at all, so a text match is the only identity they can
        // offer. The parsed title and year must both agree; such a release is grabbable by hand and, unless the
        // indexer is trusted for it, never grabbed automatically (user decision 2026-09-20).
        var titleOnly = facts.Search == SearchIdentity.QueryOnly;
        var idConfirmed = tmdbKnown || (targetKind == "movie"
            ? facts.ImdbId is not null && SameImdb(facts.ImdbId, target.ImdbId)
            : facts.TvdbId is not null && facts.TvdbId == target.TvdbId);
        var titleMatches = TitleMatches(target, parsed.Title);
        var year = parsed.Year;
        int? yearLast = null;
        // Russian and Ukrainian trackers put a local title first ("Начало / Inception [2010, США, …]"), so a name whose parsed
        // title differs may still carry the title as whole words; a movie's year is then the first one after it (P4.FU22).
        if (!titleMatches && TitleInName(target, facts.RawTitle) is { } titleEnd)
        {
            titleMatches = true;
            if (target.MediaType == "movie") (year, yearLast) = ReleaseParser.YearAfter(facts.RawTitle!, titleEnd);
        }

        if (idConfirmed) return "verified";
        if (!titleMatches)
        {
            rejections.Add(new("title_mismatch", "The release title does not match this title."));
            return "unverified";
        }

        if (target.MediaType == "movie")
        {
            if (year is null)
            {
                rejections.Add(new("year_missing", "The release has no year and the indexer did not confirm the title."));
                return "unverified";
            }

            if (yearLast is { } last)
            {
                rejections.Add(new("year_mismatch", $"The release spans {year}–{last}, a collection, not one film."));
                return "unverified";
            }

            if (target.Year is { } expected && year.Value != expected)
            {
                rejections.Add(new("year_mismatch", $"The release is from {year}, not {expected}."));
                return "unverified";
            }
        }
        else
        {
            // Two series can share a name (Ghosts, 2019 and 2021). A year the release carries must be the series' own
            // (whole-review chunk 2a, P2 6).
            if (parsed.Year is { } released && target.Year is { } premiered && released != premiered)
            {
                rejections.Add(new("year_mismatch", $"The release is from {released}, not {premiered}."));
                return "unverified";
            }

            // Episodic releases rarely carry a year, so a text match without one stays grabbable by hand, but nothing
            // confirms which same-named series it is: automation never takes it, even from a trusted indexer.
            if (titleOnly && parsed.Year is null) return TitleWithoutYear;
        }

        return titleOnly ? "title" : "verified";
    }

    /// <summary>
    /// Decides whether a release is a <c>movie</c> or a <c>series</c>, and whether the indexer says so (<c>listed</c>) or only the
    /// name does. A TVDB id makes it a series (TVDB is where indexers number series). A TV category (5000–5999) without a movie
    /// one makes it a series, unless its name looks like a film: a year and no season or episode, which is how a film filed in
    /// a TV category looks, so the kind stays undecided. A season, an episode or a pack marker in the name makes it a series.
    /// A movie category (2000–2999) without a TV one makes it a movie. Anything else (no category, both, or only the indexer's
    /// own numbers above 99999) is undecided.
    /// </summary>
    private static (string? Kind, bool Listed) ReleaseKind(ReleaseFacts facts, bool episodic)
    {
        var tvCategory = facts.Categories.Any(category => category is >= 5000 and <= 5999);
        var movieCategory = facts.Categories.Any(category => category is >= 2000 and <= 2999);
        // TVDB lists films too, so its id names a series only when nothing says otherwise: a film category with no episode
        // marking leaves the kind undecided (hard-coded audit, finding 21). Two different TVDB ids name no one series, but they
        // still say the indexer files the release as a series (Astra re-review 3, P2 5).
        var tvdbReported = facts.TvdbId is not null || facts.ConflictingIds?.Contains("tvdb") == true;
        if (tvdbReported) return movieCategory && !tvCategory && !episodic ? (null, false) : ("series", true);
        if (tvCategory && !movieCategory && (episodic || facts.Parsed.Year is null)) return ("series", true);
        if (episodic) return ("series", false);
        if (movieCategory && !tvCategory) return ("movie", true);
        return (null, false);
    }

    /// <summary>
    /// A season search takes a pack of exactly that season, or a run of two or more of its aired episodes (a partial pack, Get
    /// a Release 2026-12-13); an All Seasons search takes a complete pack or a range covering every season with covered episodes
    /// (season and series packs, 2026-10-08). One episode is never a pack. An indexer's episode attribute on a pack row is
    /// ignored; its season attribute must name the searched season.
    /// </summary>
    private static void PackRejections(ReleaseTarget target, ReleaseFacts facts, List<ReleaseRejection> rejections)
    {
        var parsed = facts.Parsed;
        if (!parsed.SeasonPack)
        {
            if (parsed.EpisodeNumbers.Count == 1 && parsed.SeasonNumber is { } one && !parsed.DailyNumbering)
                rejections.Add(new("not_a_pack", $"One episode (S{one}:E{parsed.EpisodeNumbers[0]}), not a pack."));
            else if (target.Scope == ReleaseScopes.Season && parsed.EpisodeNumbers.Count > 1 && parsed.SeasonNumber is { } run &&
                     !parsed.DailyNumbering)
                RunRejections(target, facts, run, rejections);
            else
                rejections.Add(parsed.EpisodeNumbers.Count > 0 || parsed.DailyNumbering || parsed.AbsoluteNumbering
                    ? new("not_a_pack", "The release is one or a few episodes, not a pack.")
                    : new("ambiguous_numbering", "No season could be read from the release title."));
            return;
        }

        var seasons = parsed.PackSeasons();
        var complete = parsed.SeriesPack && seasons.Count == 0;
        if (target.Scope == ReleaseScopes.Season)
        {
            var season = target.SeasonNumber!.Value;
            if (parsed.SeriesPack && (complete || seasons.Contains(season)))
                rejections.Add(new("pack_range", "The release covers several seasons; search All Seasons for it."));
            else if (parsed.SeriesPack || parsed.SeasonNumber != season)
                rejections.Add(new("season_mismatch", $"The release is a pack of {Seasons(seasons)}, not season {season}."));
            if (facts.SeasonAttribute is { } attribute && attribute != season)
                rejections.Add(new("season_mismatch", "The indexer reports a different season."));
            return;
        }

        if (!parsed.SeriesPack)
        {
            rejections.Add(new("not_complete", $"The release is a pack of {Seasons(seasons)} only, not every season."));
            return;
        }

        var missing = complete ? [] : target.CoveredSeasons().Except(seasons).ToArray();
        if (missing.Length > 0)
            rejections.Add(new("pack_incomplete", $"The release covers {Seasons(seasons)}, not {Seasons(missing)}."));
    }

    /// <summary>A run of episodes in a season search: of that season, and two or more of its aired episodes.</summary>
    private static void RunRejections(ReleaseTarget target, ReleaseFacts facts, int run, List<ReleaseRejection> rejections)
    {
        var season = target.SeasonNumber!.Value;
        if (run != season)
            rejections.Add(new("season_mismatch", $"The release holds episodes of season {run}, not season {season}."));
        else if (ReleaseTargets.Holds(target, facts.Parsed).Count < 2)
            rejections.Add(new("not_a_pack", $"The release holds fewer than two aired episodes of season {season}, not a pack."));
        if (facts.SeasonAttribute is { } attribute && attribute != season)
            rejections.Add(new("season_mismatch", "The indexer reports a different season."));
    }

    private static string Seasons(IReadOnlyList<int> seasons) => seasons.Count switch
    {
        0 => "no season",
        1 => $"season {seasons[0]}",
        _ when seasons.Zip(seasons.Skip(1)).All(pair => pair.Second == pair.First + 1) => $"seasons {seasons[0]}–{seasons[^1]}",
        _ => "seasons " + string.Join(", ", seasons)
    };

    private static bool TitleMatches(ReleaseTarget target, string? parsedTitle)
    {
        var release = ReleaseParser.NormalizeTitle(parsedTitle);
        if (release.Length == 0) return false;
        return release == ReleaseParser.NormalizeTitle(target.Title) ||
            release == ReleaseParser.NormalizeTitle(target.OriginalTitle);
    }

    private static int? TitleInName(ReleaseTarget target, string? rawTitle) =>
        ReleaseParser.FindTitle(rawTitle, target.Title) ?? ReleaseParser.FindTitle(rawTitle, target.OriginalTitle);

    private static bool SameImdb(string reported, string? target)
    {
        static string Digits(string? value) => (value ?? string.Empty).Trim().TrimStart('t', 'T').TrimStart('0');
        return target is not null && Digits(reported).Length > 0 && Digits(reported) == Digits(target);
    }
}

using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using JellyfinMod.Data;
using JellyfinMod.Services.Acquisition;

namespace JellyfinMod.Api.Contracts;

/// <summary>The searched target.</summary>
public sealed record ReleaseTargetDto(
    [property: JsonPropertyName("entryId")] Guid EntryId,
    [property: JsonPropertyName("episodeId"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] Guid? EpisodeId,
    [property: JsonPropertyName("mediaType")] string MediaType,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("year"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? Year,
    [property: JsonPropertyName("seasonNumber"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? SeasonNumber,
    [property: JsonPropertyName("episodeNumber"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? EpisodeNumber,
    [property: JsonPropertyName("scope")] string Scope = ReleaseScopes.Episode,
    [property: JsonPropertyName("covered")] IReadOnlyList<CoveredEpisodeDto>? Covered = null)
{
    /// <summary>
    /// Gets how many episodes TMDB lists for a season search's season, aired or not (the M of "N of M", Get a Release
    /// 2026-12-13); absent outside a season search.
    /// </summary>
    [JsonPropertyName("seasonEpisodes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SeasonEpisodes { get; init; }
}

/// <summary>One episode a season or series search covers, and whether it already holds a file.</summary>
public sealed record CoveredEpisodeDto(
    [property: JsonPropertyName("episodeId")] Guid EpisodeId,
    [property: JsonPropertyName("seasonNumber")] int SeasonNumber,
    [property: JsonPropertyName("episodeNumber")] int EpisodeNumber,
    [property: JsonPropertyName("held")] bool Held);

/// <summary>
/// What a pack row covers, for the picker (season and series packs, 2026-10-08): its seasons (empty for a complete pack that
/// names none), whether it is complete, and how many of the searched episodes it covers are missing or already held. Missing
/// plus held is the N of a season search's "N of M"; a partial pack counts only the episodes it holds (Get a Release, 2026-12-13).
/// <c>heldFiles</c> counts the files the held episodes hold at the search, every copy of each: what Replace removes (Astra
/// re-review of the web, P1 1); null when the search did not count them.
/// </summary>
public sealed record PackCoverageDto(
    [property: JsonPropertyName("seasons")] IReadOnlyList<int> Seasons,
    [property: JsonPropertyName("complete")] bool Complete,
    [property: JsonPropertyName("missing")] int Missing,
    [property: JsonPropertyName("held")] int Held,
    [property: JsonPropertyName("heldFiles")] int? HeldFiles = null)
{
    /// <summary>The coverage of one parsed row against a pack target, or null for a row that is no pack.</summary>
    public static PackCoverageDto? For(ReleaseTarget target, ParsedRelease parsed)
    {
        if (!ReleaseScopes.IsPack(target.Scope) || !parsed.SeasonPack && parsed.PackSeasons().Count == 0) return null;
        var seasons = parsed.PackSeasons();
        var complete = parsed.SeriesPack && seasons.Count == 0;
        var covered = ReleaseTargets.Holds(target, parsed);
        if (!parsed.SeasonPack && covered.Count < 2) return null;
        var held = covered.Where(episode => episode.Held).ToArray();
        return new PackCoverageDto(seasons, complete, covered.Count - held.Length, held.Length,
            held.All(episode => episode.Files.HasValue) ? held.Sum(episode => episode.Files!.Value) : null);
    }
}

/// <summary>The profile a search was evaluated under.</summary>
public sealed record ReleaseProfileDto(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("revision")] int Revision,
    [property: JsonPropertyName("inherited")] bool Inherited);

/// <summary>Whether a grab can start from this search, and why not.</summary>
/// <param name="Available">Whether a grab can start now.</param>
/// <param name="Reason">Why not, or null.</param>
/// <param name="HoldSeconds">How long a grab is held before it is sent.</param>
/// <param name="ActiveOperationId">The grab that holds the target, or null.</param>
/// <param name="Modes">
/// The grab modes this search's rows may offer (user, 2026-10-09): <c>fill</c> for a title or episode without a file,
/// <c>add</c> for another version beside what is held, and <c>replace</c> only while the "Upgrade episodes and allow Replace"
/// switch is on. A web client that finds no list offers what it did before.
/// </param>
/// <param name="HeldFiles">For a movie's or an episode's another version, how many files it holds: what Replace removes. Absent otherwise.</param>
/// <param name="ReplaceTargets">
/// With <paramref name="HeldFiles"/>, the name of those files (Astra re-review of the web, P1 2): a Replace sends it back, and is
/// refused when the files changed since.
/// </param>
public sealed record GrabAvailabilityDto(
    [property: JsonPropertyName("available")] bool Available,
    [property: JsonPropertyName("reason"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Reason,
    [property: JsonPropertyName("holdSeconds")] int HoldSeconds,
    [property: JsonPropertyName("activeOperationId"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] Guid? ActiveOperationId,
    [property: JsonPropertyName("modes")] IReadOnlyList<string> Modes,
    [property: JsonPropertyName("heldFiles")] int? HeldFiles = null,
    [property: JsonPropertyName("replaceTargets")] string? ReplaceTargets = null)
{
    /// <summary>
    /// Gets a value indicating whether this search, on the quality profile for phones, adds the copy phones play to a title that
    /// has none (Phase 12 M31): its rows offer Add only, and the picker says so.
    /// </summary>
    [JsonPropertyName("forPhones")]
    public bool ForPhones { get; init; }

    /// <summary>Gets how full the disk downloads land on is, so a release that does not fit says so; null when it cannot be read.</summary>
    [JsonPropertyName("disk")]
    public DiskSpaceDto? Disk { get; init; }
}

/// <summary>One per-indexer search outcome.</summary>
public sealed record IndexerOutcomeDto(
    [property: JsonPropertyName("indexerId")] Guid IndexerId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("message"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Message,
    [property: JsonPropertyName("resultCount")] int ResultCount,
    [property: JsonPropertyName("truncated")] bool Truncated,
    [property: JsonPropertyName("retryAfterSeconds"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? RetryAfterSeconds,
    [property: JsonPropertyName("colorIndex")] int ColorIndex = 0);

/// <summary>One indexer's line of a running search.</summary>
public sealed record ReleaseProgressIndexerDto(
    [property: JsonPropertyName("indexerId")] Guid IndexerId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("startedAt"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTime? StartedAt,
    [property: JsonPropertyName("resultCount")] int ResultCount,
    [property: JsonPropertyName("retryAfterSeconds"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? RetryAfterSeconds,
    [property: JsonPropertyName("colorIndex")] int ColorIndex = 0);

/// <summary>The response of <c>GET /JellyfinMod/Releases/Progress/{key}</c>.</summary>
/// <param name="Indexers">One line per enabled indexer.</param>
/// <param name="Finished">Whether the search is over.</param>
/// <param name="Search">
/// The rows of the indexers that have answered, ranked as the final list and grabbable by its <c>searchId</c> (the final
/// response carries the same id); null until the first indexer has answered (P4.FU24).
/// </param>
public sealed record ReleaseProgressDto(
    [property: JsonPropertyName("indexers")] IReadOnlyList<ReleaseProgressIndexerDto> Indexers,
    [property: JsonPropertyName("finished")] bool Finished,
    [property: JsonPropertyName("search"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] ReleaseSearchDto? Search = null)
{
    /// <summary>Builds the public view of a search's progress.</summary>
    public static ReleaseProgressDto From(SearchProgress progress, ReleaseSearchDto? search = null) => new(
        progress.Indexers.Select(line => new ReleaseProgressIndexerDto(line.IndexerId, line.Name, line.State,
            line.StartedAt is { } started ? Utc(started) : null, line.ResultCount, line.RetryAfterSeconds, line.ColorIndex)).ToArray(),
        progress.Finished, search);

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}

/// <summary>How the row matched the target.</summary>
public sealed record ReleaseMatchDto(
    [property: JsonPropertyName("identity")] string Identity,
    [property: JsonPropertyName("method")] string Method);

/// <summary>One evaluated release. The download locator is never included.</summary>
public sealed record ReleaseCandidateDto(
    [property: JsonPropertyName("releaseId")] string ReleaseId,
    [property: JsonPropertyName("indexerId")] Guid IndexerId,
    [property: JsonPropertyName("indexerName")] string IndexerName,
    [property: JsonPropertyName("rawTitle")] string RawTitle,
    [property: JsonPropertyName("parsed")] ParsedRelease Parsed,
    [property: JsonPropertyName("match")] ReleaseMatchDto Match,
    [property: JsonPropertyName("size"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? Size,
    [property: JsonPropertyName("seeders"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? Seeders,
    [property: JsonPropertyName("peers"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? Peers,
    [property: JsonPropertyName("publishedAt"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTime? PublishedAt,
    [property: JsonPropertyName("freeleech"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] bool? Freeleech,
    [property: JsonPropertyName("proper")] bool Proper,
    [property: JsonPropertyName("repack")] bool Repack,
    [property: JsonPropertyName("infoHash"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? InfoHash,
    [property: JsonPropertyName("sameHashReleaseIds")] IReadOnlyList<string> SameHashReleaseIds,
    [property: JsonPropertyName("score")] int Score,
    [property: JsonPropertyName("contributions")] IReadOnlyList<ScoreContribution> Contributions,
    [property: JsonPropertyName("eligible")] bool Eligible,
    [property: JsonPropertyName("rejections")] IReadOnlyList<ReleaseRejection> Rejections,
    [property: JsonPropertyName("seedRatio"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? SeedRatio,
    [property: JsonPropertyName("seedMinutes"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? SeedMinutes,
    [property: JsonPropertyName("heldQuality")] bool HeldQuality = false,
    [property: JsonPropertyName("coverage"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] PackCoverageDto? Coverage = null,
    [property: JsonPropertyName("detailsUrl"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? DetailsUrl = null,
    [property: JsonPropertyName("indexerColorIndex")] int IndexerColorIndex = 0);

/// <summary>The response of <c>GET /JellyfinMod/Releases</c>.</summary>
public sealed record ReleaseSearchDto(
    [property: JsonPropertyName("searchId")] Guid SearchId,
    [property: JsonPropertyName("createdAt")] DateTime CreatedAt,
    [property: JsonPropertyName("expiresAt")] DateTime ExpiresAt,
    [property: JsonPropertyName("target")] ReleaseTargetDto Target,
    [property: JsonPropertyName("profile")] ReleaseProfileDto Profile,
    [property: JsonPropertyName("grab")] GrabAvailabilityDto Grab,
    [property: JsonPropertyName("candidates")] IReadOnlyList<ReleaseCandidateDto> Candidates,
    [property: JsonPropertyName("eligibleCount")] int EligibleCount,
    [property: JsonPropertyName("rejectedCount")] int RejectedCount,
    [property: JsonPropertyName("indexers")] IReadOnlyList<IndexerOutcomeDto> Indexers,
    [property: JsonPropertyName("partial")] bool Partial,
    [property: JsonPropertyName("truncated")] bool Truncated,
    [property: JsonPropertyName("intent")] string Intent = "acquire")
{
    /// <summary>Builds the public view of a snapshot.</summary>
    public static ReleaseSearchDto From(ReleaseSearchSnapshot snapshot, GrabAvailabilityDto grab)
    {
        var byHash = snapshot.Candidates.Where(candidate => candidate.InfoHash is not null)
            .GroupBy(candidate => candidate.InfoHash!).ToDictionary(group => group.Key, group => group.Select(c => c.ReleaseId).ToArray());
        var target = snapshot.Target;
        var colours = snapshot.Indexers.GroupBy(outcome => outcome.IndexerId).ToDictionary(group => group.Key, group => group.First().ColorIndex);
        return new ReleaseSearchDto(snapshot.SearchId, Utc(snapshot.CreatedAt), Utc(snapshot.ExpiresAt),
            new ReleaseTargetDto(target.EntryId, target.EpisodeId, target.MediaType, target.Title, target.Year, target.SeasonNumber,
                target.EpisodeNumber, target.Scope,
                target.Covered.Select(episode => new CoveredEpisodeDto(episode.Id, episode.SeasonNumber, episode.EpisodeNumber,
                    episode.Held)).ToArray()) { SeasonEpisodes = target.SeasonEpisodes },
            new ReleaseProfileDto(snapshot.Profile.Id, snapshot.Profile.Name, snapshot.Profile.Revision, snapshot.ProfileInherited),
            grab,
            snapshot.Candidates.Select(candidate => new ReleaseCandidateDto(candidate.ReleaseId, candidate.IndexerId,
                candidate.IndexerName, candidate.RawTitle, candidate.Parsed,
                new ReleaseMatchDto(candidate.Evaluation.Identity, candidate.SearchMethod), candidate.Size, candidate.Seeders,
                candidate.Peers, candidate.PublishedAt is { } published ? Utc(published) : null, candidate.Freeleech,
                candidate.Parsed.Proper, candidate.Parsed.Repack, candidate.InfoHash,
                candidate.InfoHash is { } hash ? byHash[hash].Where(id => id != candidate.ReleaseId).ToArray() : [],
                candidate.Evaluation.Score, candidate.Evaluation.Contributions, candidate.Evaluation.Eligible,
                candidate.Evaluation.Rejections, candidate.SeedRatio, candidate.SeedMinutes,
                candidate.Parsed.Quality is { } quality && snapshot.HeldQualities.Contains(quality),
                PackCoverageDto.For(target, candidate.Parsed), candidate.DetailsUrl,
                colours.GetValueOrDefault(candidate.IndexerId))).ToArray(),
            snapshot.Candidates.Count(candidate => candidate.Evaluation.Eligible),
            snapshot.Candidates.Count(candidate => !candidate.Evaluation.Eligible),
            snapshot.Indexers.Select(outcome => new IndexerOutcomeDto(outcome.IndexerId, outcome.Name, outcome.Status,
                outcome.Message, outcome.ResultCount, outcome.Truncated, outcome.RetryAfterSeconds, outcome.ColorIndex)).ToArray(),
            snapshot.Indexers.Any(outcome => outcome.Status is not ("ok" or "no_results")),
            snapshot.Indexers.Any(outcome => outcome.Truncated), snapshot.Intent);
    }

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}

/// <summary>The only fields a grab request may carry; everything else is derived from server records.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class GrabReleaseRequest
{
    /// <summary>Gets or sets the search the release came from.</summary>
    [JsonPropertyName("searchId")]
    public Guid SearchId { get; set; }

    /// <summary>Gets or sets the opaque release identity.</summary>
    [Required, MaxLength(64), JsonPropertyName("releaseId")]
    public string ReleaseId { get; set; } = string.Empty;

    /// <summary>Gets or sets the client-generated idempotency key.</summary>
    [Required, MinLength(8), MaxLength(128), RegularExpression("^[A-Za-z0-9._:-]+$"), JsonPropertyName("idempotencyKey")]
    public string IdempotencyKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets how held episodes are written: <c>fill</c>, <c>add</c> or <c>replace</c> (season and series packs,
    /// 2026-10-08). Optional: a pack fills where nothing is held and adds where something is; an episode's another-version
    /// grab adds unless <c>replace</c> is asked.
    /// </summary>
    [MaxLength(16), JsonPropertyName("mode")]
    public string? Mode { get; set; }

    /// <summary>
    /// Gets or sets whether the person chose to grab a release the profile or the identity checks rejected (user,
    /// 2026-10-10: a rejection is soft, the choice is the person's). Never honoured for automation.
    /// </summary>
    [JsonPropertyName("acceptRejected")]
    public bool AcceptRejected { get; set; }

    /// <summary>
    /// Gets or sets, for a movie's or an episode's Replace, the search's <c>grab.replaceTargets</c>: the files the person was told
    /// it removes. A Replace whose files changed since is refused with 409 <c>replace_targets_changed</c>.
    /// </summary>
    [MaxLength(128), JsonPropertyName("replaceTargets")]
    public string? ReplaceTargets { get; set; }
}

/// <summary>The canonical grab operation.</summary>
public sealed record GrabOperationDto(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("active")] bool Active,
    [property: JsonPropertyName("cancellable")] bool Cancellable,
    [property: JsonPropertyName("entryId"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] Guid? EntryId,
    [property: JsonPropertyName("episodeId"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] Guid? EpisodeId,
    [property: JsonPropertyName("releaseTitle")] string ReleaseTitle,
    [property: JsonPropertyName("indexerName")] string IndexerName,
    [property: JsonPropertyName("quality"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Quality,
    [property: JsonPropertyName("size"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? Size,
    [property: JsonPropertyName("infoHash"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? InfoHash,
    [property: JsonPropertyName("score")] int Score,
    [property: JsonPropertyName("seedRatio"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? SeedRatio,
    [property: JsonPropertyName("seedMinutes"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? SeedMinutes,
    [property: JsonPropertyName("holdUntil")] DateTime HoldUntil,
    [property: JsonPropertyName("createdAt")] DateTime CreatedAt,
    [property: JsonPropertyName("updatedAt")] DateTime UpdatedAt,
    [property: JsonPropertyName("submittedAt"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTime? SubmittedAt,
    [property: JsonPropertyName("acceptedAt"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTime? AcceptedAt,
    [property: JsonPropertyName("cancelledAt"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTime? CancelledAt,
    [property: JsonPropertyName("failureCode"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? FailureCode,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("openUrl"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? OpenUrl,
    [property: JsonPropertyName("scope")] string Scope = "episode",
    [property: JsonPropertyName("seasonNumber"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? SeasonNumber = null,
    [property: JsonPropertyName("mode")] string Mode = GrabModes.Fill)
{
    /// <summary>Builds the public view of an operation.</summary>
    public static GrabOperationDto From(GrabOperation operation, string? openUrl)
    {
        var parsed = JsonSerializer.Deserialize<ParsedRelease>(operation.ParsedJson);
        static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
        static DateTime? UtcOrNull(DateTime? value) => value is { } date ? Utc(date) : null;
        return new GrabOperationDto(operation.Id, operation.State, operation.ActiveTarget is not null,
            operation.State == GrabStates.Pending, operation.EntryId, operation.EpisodeId, operation.RawTitle, operation.IndexerName,
            parsed?.Quality, operation.Size, operation.InfoHash, operation.Score, operation.SeedRatio, operation.SeedMinutes,
            Utc(operation.HoldUntil), Utc(operation.CreatedAt), Utc(operation.UpdatedAt), UtcOrNull(operation.SubmittedAt),
            UtcOrNull(operation.AcceptedAt), UtcOrNull(operation.CancelledAt), operation.FailureCode, Describe(operation),
            operation.State == GrabStates.Accepted ? openUrl : null, operation.Scope, operation.SeasonNumber, operation.Mode);
    }

    private static string Describe(GrabOperation operation) => operation.State switch
    {
        GrabStates.Pending => "Held before sending; it can still be cancelled.",
        GrabStates.Submitting => "Sending to the download client.",
        GrabStates.Accepted => "The download client accepted the torrent.",
        GrabStates.Cancelled => "Cancelled before anything was sent.",
        GrabStates.Unknown => operation.FailureCode == "client_settings_mismatch"
            ? "The download client holds the torrent with different settings. Check it in the client."
            : "The download client did not confirm the torrent. It is checked again before any retry.",
        _ => operation.FailureCode switch
        {
            "interrupted_before_submit" => "The server restarted during the hold; nothing was sent. Search again.",
            "client_torrent_exists" => "The download client already has this torrent outside JellyfinMod; it was left untouched.",
            "client_auth_failed" => "The download client rejected its credentials.",
            "client_unreachable" => "The download client could not be reached; nothing was sent.",
            "client_absent" => "The download client does not have the torrent.",
            "destination_not_same_filesystem" => "The download folder no longer shares a filesystem with the library.",
            "configuration_changed" => "The download client settings changed during the hold; nothing was sent.",
            "acquisition_disabled" => "Grabbing was turned off during the hold; nothing was sent.",
            "automation_disabled" => "Automatic grabbing was turned off during the hold; nothing was sent.",
            "episode_upgrades_disabled" => "Episode upgrades were turned off during the hold; nothing was sent.",
            "reacquire_disabled" => "Reacquiring reclaimed titles was turned off during the hold; nothing was sent.",
            "phone_copies_disabled" => "Fetching copies for phones was turned off during the hold; nothing was sent.",
            "no_longer_wanted" => "The title was no longer wanted when the hold ended; nothing was sent.",
            _ => "The grab failed."
        }
    };
}

/// <summary>A privacy-safe acquisition summary for entry and episode reads (P4.A6).</summary>
public sealed record AcquisitionSummaryDto(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("updatedAt")] DateTime UpdatedAt,
    [property: JsonPropertyName("operationId"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] Guid? OperationId,
    [property: JsonPropertyName("releaseTitle"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ReleaseTitle,
    [property: JsonPropertyName("quality"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Quality,
    [property: JsonPropertyName("failureCode"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? FailureCode)
{
    /// <summary>Summarizes the newest operation; ordinary users see only its state and time.</summary>
    public static AcquisitionSummaryDto From(GrabOperation operation, bool administrator)
    {
        var updated = DateTime.SpecifyKind(operation.UpdatedAt, DateTimeKind.Utc);
        if (!administrator) return new AcquisitionSummaryDto(operation.State, updated, null, null, null, null);
        var parsed = JsonSerializer.Deserialize<ParsedRelease>(operation.ParsedJson);
        return new AcquisitionSummaryDto(operation.State, updated, operation.Id, operation.RawTitle, parsed?.Quality,
            operation.FailureCode);
    }
}

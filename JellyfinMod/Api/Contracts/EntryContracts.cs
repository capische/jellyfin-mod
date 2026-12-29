using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using JellyfinMod.Data;
using JellyfinMod.Services;
using JellyfinMod.Services.Automation;

namespace JellyfinMod.Api.Contracts;

/// <summary>The stable plugin wire representation, independent of host serializer defaults.</summary>
public sealed class EntryDto(Entry entry, JellyfinMod.Services.Import.ProjectedAcquisition? acquisition = null, bool card = false)
{
    // Acquisition is projected only onto file-less entries; an on-disk title keeps its native state (P5.I3).
    private readonly JellyfinMod.Services.Import.ProjectedAcquisition? _projected =
        entry.MediaType == "movie" && entry.State is FileState.None or FileState.Reclaimed ? acquisition : null;

    /// <summary>Gets id.</summary>
    [JsonPropertyName("id")]
    public Guid Id { get; } = entry.Id;
    /// <summary>Gets mediaType.</summary>
    [JsonPropertyName("mediaType")]
    public string MediaType { get; } = entry.MediaType;
    /// <summary>Gets tmdbId.</summary>
    [JsonPropertyName("tmdbId")]
    public int TmdbId { get; } = entry.TmdbId;
    /// <summary>Gets imdbId.</summary>
    [JsonPropertyName("imdbId")]
    public string? ImdbId { get; } = entry.ImdbId;
    /// <summary>Gets title.</summary>
    [JsonPropertyName("title")]
    public string Title { get; } = entry.Title;
    /// <summary>Gets year.</summary>
    [JsonPropertyName("year")]
    public int? Year { get; } = entry.Year;
    /// <summary>Gets overview.</summary>
    [JsonPropertyName("overview")]
    public string? Overview { get; } = entry.Overview;
    /// <summary>Gets posterPath.</summary>
    [JsonPropertyName("posterPath")]
    public string? PosterPath { get; } = entry.PosterPath;
    /// <summary>Gets state.</summary>
    [JsonPropertyName("state")]
    public string State => _projected?.State ?? FileStates.ToWire(entry.State);
    /// <summary>Gets monitored.</summary>
    [JsonPropertyName("monitored")]
    public bool Monitored { get; } = entry.Monitored;
    /// <summary>Gets jellyfinItemId.</summary>
    [JsonPropertyName("jellyfinItemId")]
    public Guid? JellyfinItemId { get; } = entry.JellyfinItemId;
    /// <summary>Gets targetLibraryId.</summary>
    [JsonPropertyName("targetLibraryId")]
    public Guid? TargetLibraryId { get; } = entry.TargetLibraryId;
    /// <summary>
    /// Gets the Jellyfin item that stands for this title while it has no file (P1.FU26): the plugin's placeholder movie, or the
    /// series item of a series with only placeholders; set on entry detail and Browse answers, null otherwise.
    /// </summary>
    [JsonPropertyName("placeholderItemId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? PlaceholderItemId { get; init; }
    /// <summary>
    /// Gets the Jellyfin item that plays this movie's file once Jellyfin can play it (P4.FU12): bound, no placeholder, refreshed and
    /// probed. A response-only projection of Jellyfin's current state (not the stored availability), set on entry detail answers;
    /// null while the file is only listed or absent. The web keeps an import's ring until the page has drawn this item.
    /// </summary>
    [JsonPropertyName("playableItemId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? PlayableItemId { get; init; }
    /// <summary>Gets progress.</summary>
    [JsonPropertyName("progress")]
    public int? Progress => _projected is null ? entry.Progress : _projected.Progress;
    /// <summary>Gets addedAt.</summary>
    [JsonPropertyName("addedAt")]
    public DateTime AddedAt { get; } = DateTime.SpecifyKind(entry.AddedAt, DateTimeKind.Utc);
    /// <summary>Gets watchedAt. Deprecated: never written; retention state is in <c>retention</c> (P1.P11).</summary>
    [JsonPropertyName("watchedAt")]
    public DateTime? WatchedAt { get; } = Utc(entry.WatchedAt);
    /// <summary>Gets reclaimAt. Deprecated: never written; the deadline is <c>retention.deadline</c> (P1.P11).</summary>
    [JsonPropertyName("reclaimAt")]
    public DateTime? ReclaimAt { get; } = Utc(entry.ReclaimAt);
    /// <summary>Gets reclaimAfterDays.</summary>
    [JsonPropertyName("reclaimAfterDays")]
    public int? ReclaimAfterDays { get; } = entry.ReclaimAfterDays;
    /// <summary>Gets retentionPolicy.</summary>
    [JsonPropertyName("retentionPolicy")]
    public string RetentionPolicy { get; } = RetentionPolicies.ToWire(entry.RetentionPolicy);
    /// <summary>Gets the assigned quality profile; null inherits the configured default (P4.A2).</summary>
    [JsonPropertyName("qualityProfileId"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public Guid? QualityProfileId { get; } = entry.QualityProfileId;
    /// <summary>Gets metadata. A card's (a Browse row) leaves out the seasons and the episodes' ratings, which only a title's own page shows.</summary>
    [JsonPropertyName("metadata")]
    public TmdbMetadata? Metadata { get; } = entry.MetadataJson is not { } json || JsonSerializer.Deserialize<TmdbMetadata>(json) is not { } metadata ? null
        : card ? metadata with { Seasons = [], EpisodeRatings = null } : metadata;
    private static DateTime? Utc(DateTime? value) => value.HasValue ? DateTime.SpecifyKind(value.Value, DateTimeKind.Utc) : null;
}

/// <summary>Explicit stable retention-policy names.</summary>
public static class RetentionPolicies
{
    /// <summary>Converts an internal retention policy into the public contract.</summary>
    public static string ToWire(RetentionPolicy policy) => policy switch
    {
        RetentionPolicy.Inherit => "inherit",
        RetentionPolicy.Days => "days",
        RetentionPolicy.Never => "never",
        _ => throw new ArgumentOutOfRangeException(nameof(policy))
    };
}

/// <summary>One durable history event.</summary>
public sealed record HistoryDto([property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("entryId")] Guid EntryId,
    [property: JsonPropertyName("eventType")] string EventType,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("createdAt")] DateTime CreatedAt)
{
    /// <summary>Gets the episode the event is about, or null for an event about the title (P10.E3).</summary>
    [JsonPropertyName("episodeId"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public Guid? EpisodeId { get; init; }

    /// <summary>
    /// Gets the binding of the one file the event is about, or null for an event about the title or the episode and for
    /// events recorded before the plugin stamped it (0.1.0.0 detail page design fix, 2026-10-07; Health <c>history.files</c>).
    /// </summary>
    [JsonPropertyName("bindingId"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public Guid? BindingId { get; init; }

    /// <summary>Reads the episode identity episode events carry in their structured data.</summary>
    public static Guid? EpisodeOf(string? data) => GuidOf(data, "episodeId");

    /// <summary>Reads one identity property, matched case-insensitively, from an event's structured data.</summary>
    public static Guid? GuidOf(string? data, string name)
    {
        if (string.IsNullOrWhiteSpace(data)) return null;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(data);
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
            foreach (var property in document.RootElement.EnumerateObject())
                if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                    property.Value.ValueKind == System.Text.Json.JsonValueKind.String && property.Value.TryGetGuid(out var id))
                    return id;
        }
        catch (System.Text.Json.JsonException)
        {
        }

        return null;
    }
}

/// <summary>A Jellyfin title's entry with everything its page draws, null when the user has none for it (ip.23).</summary>
public sealed record TitleResult([property: JsonPropertyName("entry"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] EntryDetail? Entry);

/// <summary>One correctly paginated entry query.</summary>
public sealed record EntriesResult([property: JsonPropertyName("items")] IReadOnlyList<EntryDto> Items,
    [property: JsonPropertyName("totalRecordCount")] int TotalRecordCount);

/// <summary>Canonical result of an idempotent add.</summary>
public sealed record CreateEntryResult([property: JsonPropertyName("entry")] EntryDto Entry,
    [property: JsonPropertyName("created")] bool Created);

/// <summary>Entry metadata, history and individually tracked episodes.</summary>
public sealed record EntryDetail([property: JsonPropertyName("entry")] EntryDto Entry,
    [property: JsonPropertyName("history")] IReadOnlyList<HistoryDto> History,
    [property: JsonPropertyName("episodes")] IReadOnlyList<EpisodeDto> Episodes,
    [property: JsonPropertyName("retention")] RetentionSummaryDto Retention,
    [property: JsonPropertyName("acquisition"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] AcquisitionSummaryDto? Acquisition = null)
{
    /// <summary>Gets a movie's held versions for the version selector (P6.M8); empty for series and file-less titles.</summary>
    [JsonPropertyName("versions")]
    public IReadOnlyList<VersionDto> Versions { get; init; } = [];

    /// <summary>Gets whether a movie holds files and none at 1080p or below, so phones have no copy of their own (Phase 12 M31).</summary>
    [JsonPropertyName("phoneCopyMissing")]
    public bool PhoneCopyMissing => PhoneCopies.Missing(Versions);

    /// <summary>Gets a movie's retention warning when its window is running (PHASE10 Q8, Q11); null otherwise.</summary>
    [JsonPropertyName("retentionWarning"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public RetentionWarningDto? RetentionWarning { get; init; }

    /// <summary>
    /// Gets whether the series' TMDB season and episode list has been loaded (P1.FU); always true for a movie. A series
    /// discovered in the library has only the episodes of its files until an administrator's Refresh loads the list.
    /// </summary>
    [JsonPropertyName("episodeListLoaded")]
    public bool EpisodeListLoaded { get; init; } = true;

    /// <summary>Gets a movie's upgrade state; administrators only, null otherwise.</summary>
    [JsonPropertyName("upgrade"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public UpgradeStateDto? Upgrade { get; init; }

    /// <summary>Gets the title's ratings, one per source in its own scale; empty while ratings are off (P9.R5).</summary>
    [JsonPropertyName("ratings")]
    public IReadOnlyList<RatingDto> Ratings { get; init; } = [];

    /// <summary>Gets whether a fetch of the title's ratings is waiting or under way, so the page reads again soon (ds.t16).</summary>
    [JsonPropertyName("ratingsFetching")]
    public bool RatingsFetching { get; init; }
}

/// <summary>Filtered remote page with an explicit continuation, not a misleading remote total.</summary>
public sealed record DiscoveryResult([property: JsonPropertyName("items")] IReadOnlyList<TmdbMetadata> Items,
    [property: JsonPropertyName("nextPage")] int? NextPage,
    [property: JsonPropertyName("skipped")] int Skipped = 0);

/// <summary>
/// A TMDB title for its page before it is added (TM2): its metadata (with its cast and, for a season, its episodes' ratings), the
/// crew Jellyfin keeps, a series' creators, and the season's episodes when one was asked for (unsaved rows: no entry, no file).
/// </summary>
public sealed record DiscoverTitleResult([property: JsonPropertyName("metadata")] TmdbMetadata Metadata,
    [property: JsonPropertyName("crew")] IReadOnlyList<TmdbCrewCredit> Crew,
    [property: JsonPropertyName("creators")] IReadOnlyList<string> Creators,
    [property: JsonPropertyName("episodes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<EpisodeDto>? Episodes);

/// <summary>Only these fields may be supplied when adding a title.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class CreateEntryRequest
{
    /// <summary>Gets or sets movie or series.</summary>
    [Required, RegularExpression("^(movie|series)$"), JsonPropertyName("mediaType")]
    public string MediaType { get; set; } = string.Empty;
    /// <summary>Gets or sets a positive TMDB identity.</summary>
    [Range(1, int.MaxValue), JsonPropertyName("tmdbId")]
    public int TmdbId { get; set; }
    /// <summary>Gets or sets the explicitly chosen destination library.</summary>
    [JsonPropertyName("targetLibraryId")]
    public Guid TargetLibraryId { get; set; }
}

/// <summary>The admin-only entry settings: monitoring and, for entries, the quality profile (P4.A2).</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class PatchEntryRequest
{
    private Guid? _qualityProfileId;

    /// <summary>Gets or sets future acquisition monitoring.</summary>
    [JsonPropertyName("monitored")]
    public bool? Monitored { get; set; }

    /// <summary>Gets or sets the assigned quality profile; an explicit null restores inheritance.</summary>
    [JsonPropertyName("qualityProfileId")]
    public Guid? QualityProfileId
    {
        get => _qualityProfileId;
        set
        {
            _qualityProfileId = value;
            QualityProfileIdSpecified = true;
        }
    }

    /// <summary>Gets a value indicating whether the request named a quality profile, including an explicit null.</summary>
    [JsonIgnore]
    public bool QualityProfileIdSpecified { get; private set; }

    /// <summary>Gets or sets a request to search on the next automation run, resetting backoff (P6.M3).</summary>
    [JsonPropertyName("searchNow")]
    public bool? SearchNow { get; set; }
}

/// <summary>An administrator's episode retention setting (PHASE10 Q4): inherit, days with a count, or never.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class EpisodeRetentionRequest
{
    /// <summary>Gets or sets inherit, days or never.</summary>
    [JsonPropertyName("policy")]
    public string? Policy { get; set; }

    /// <summary>Gets or sets the episode's own window, only with <c>days</c>.</summary>
    [JsonPropertyName("reclaimAfterDays")]
    public int? ReclaimAfterDays { get; set; }
}

/// <summary>
/// A running retention window, shown to everyone who can see the title (PHASE10 Q8 and Q11, 2026-09-24): when its files
/// will be deleted unless kept, why the window started, and which files it applies to. Ordinary users get the date and the
/// cause only; the file names, which can name library folders, are for administrators (RET2-R10). A date that has already
/// passed is reported as overdue: the files go at the next retention run (RET2-R5).
/// </summary>
public sealed record RetentionWarningDto([property: JsonPropertyName("deadline")] DateTime Deadline,
    [property: JsonPropertyName("cause")] string Cause,
    [property: JsonPropertyName("files")] IReadOnlyList<string> Files,
    [property: JsonPropertyName("overdue")] bool Overdue = false);

/// <summary>Whether one file is now kept (PHASE10 Q3).</summary>
public sealed record VersionKeepResult([property: JsonPropertyName("bindingId")] Guid BindingId,
    [property: JsonPropertyName("kept")] bool Kept);

/// <summary>What Remove this version did (V1 decision 3).</summary>
/// <param name="BindingId">The removed version's binding.</param>
/// <param name="LogicalBytesUnlinked">The bytes of the file unlinked.</param>
/// <param name="PhysicalBytesReleased">Bytes freed; 0 while another link (a seeding copy) holds the file, null when unknown.</param>
/// <param name="State">The title's file state afterwards: <c>onDisk</c>, or <c>none</c> when the last copy went.</param>
/// <param name="Monitored">Whether the title is still monitored; removing the last copy stops monitoring.</param>
/// <param name="Deleted">Whether the file was deleted for good; false while it waits in the quarantine.</param>
public sealed record VersionRemoveResult([property: JsonPropertyName("bindingId")] Guid BindingId,
    [property: JsonPropertyName("logicalBytesUnlinked")] long LogicalBytesUnlinked,
    [property: JsonPropertyName("physicalBytesReleased"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? PhysicalBytesReleased,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("monitored")] bool Monitored,
    [property: JsonPropertyName("deleted")] bool Deleted = false);

/// <summary>The files of one title to delete for good, as the Free Up Space page showed them.</summary>
/// <param name="Files">The files, deleted in this order.</param>
/// <param name="WatchedOnly">Remove Watched Episodes: each file goes only while its episode is one the caller has watched and nobody is in the
/// middle of, and a torrent only when it holds nothing else (ip.53). It must be said: a page from before this rule asks without it, and is refused.</param>
public sealed record VersionsDeleteRequest([property: JsonPropertyName("files")] IReadOnlyList<VersionToDelete>? Files,
    [property: JsonPropertyName("watchedOnly")] bool? WatchedOnly);

/// <summary>One file to delete.</summary>
/// <param name="BindingId">The version's binding.</param>
/// <param name="Confirmed">The file's <c>confirm</c> from <c>GET /DiskSpace/Titles</c>: another file bound there since, another last copy or
/// another download than was shown is refused.</param>
/// <param name="EndsSeeding">Whether the torrent that seeds it was confirmed to go with it (<c>seeding: "ends"</c>); without it the torrent
/// and its copy are left alone.</param>
/// <param name="Trims">Whether its copy in the download folder was confirmed to be emptied, its torrent seeding the rest on (<c>seeding: "trims"</c>);
/// only with <c>watchedOnly</c>.</param>
public sealed record VersionToDelete([property: JsonPropertyName("bindingId")] Guid BindingId,
    [property: JsonPropertyName("confirm")] string? Confirmed, [property: JsonPropertyName("endsSeeding")] bool EndsSeeding = false,
    [property: JsonPropertyName("trims")] bool Trims = false);

/// <summary>What deleting a title's files did.</summary>
/// <param name="Files">The files removed, in order; one with <c>deleted: false</c> waits in the quarantine.</param>
/// <param name="Reason">Why it stopped before the rest, or null. After <c>reclaimed_native_cleanup_failed</c> the last file was removed
/// and waits in the quarantine, and Jellyfin still lists its item. <c>client_unreachable</c> and <c>seeding_copy_stays</c> come before
/// anything went: the client did not answer, or a torrent that was to go may not be deleted. <c>confirmation_changed</c>: removing it would
/// not do what the page showed any more.</param>
/// <param name="SeedingBytesReleased">What deleting the torrents freed: the client confirmed and the files are gone.</param>
/// <param name="SeedingReason">Why a torrent that was to go is still there after its library files went, or null.</param>
/// <param name="Disk">The disk downloads land on, read after it.</param>
public sealed record VersionsDeleteResult([property: JsonPropertyName("files")] IReadOnlyList<VersionRemoveResult> Files,
    [property: JsonPropertyName("reason"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Reason,
    [property: JsonPropertyName("seedingBytesReleased")] long SeedingBytesReleased,
    [property: JsonPropertyName("seedingReason"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? SeedingReason,
    [property: JsonPropertyName("disk")] DiskSpaceDto? Disk);

/// <summary>Explicit stable file-state names; integer serialization is never exposed.</summary>
public static class FileStates
{
    /// <summary>Converts an internal state into the public contract.</summary>
    public static string ToWire(FileState state) => state switch
    {
        FileState.None => "none", FileState.Searching => "searching", FileState.Grabbed => "grabbed",
        FileState.Downloading => "downloading", FileState.OnDisk => "onDisk", FileState.Reclaimed => "reclaimed",
        _ => throw new ArgumentOutOfRangeException(nameof(state))
    };
}

using System.Text.Json.Serialization;

namespace JellyfinMod.Api.Contracts;

/// <summary>The disk downloads land on, which also holds the libraries named (disk space).</summary>
/// <param name="TotalBytes">The disk's size.</param>
/// <param name="FreeBytes">What Jellyfin's user may still write.</param>
/// <param name="ToDownloadBytes">What the downloads in the queue still have to fetch.</param>
/// <param name="Libraries">The names of the movie and TV libraries with a folder on it.</param>
/// <param name="Downloads">Whether downloads land on it. False when the download client's folder, or a library on its disk, cannot be
/// found: the figures are the fullest library disk's then, to show only, and say nothing about what fits.</param>
public sealed record DiskSpaceDto(
    [property: JsonPropertyName("totalBytes")] long TotalBytes,
    [property: JsonPropertyName("freeBytes")] long FreeBytes,
    [property: JsonPropertyName("toDownloadBytes")] long ToDownloadBytes,
    [property: JsonPropertyName("libraries")] IReadOnlyList<string> Libraries,
    [property: JsonPropertyName("downloads")] bool Downloads);

/// <summary>One disk that holds movie or TV libraries, for the profile menu's gauge.</summary>
/// <param name="Mount">Where it is mounted, as Jellyfin sees it.</param>
/// <param name="TotalBytes">The disk's size.</param>
/// <param name="FreeBytes">What Jellyfin's user may still write.</param>
/// <param name="Low">Whether less is free than automation keeps.</param>
/// <param name="Libraries">The names of the movie and TV libraries with a folder on it.</param>
public sealed record LibraryDiskDto(
    [property: JsonPropertyName("mount")] string Mount,
    [property: JsonPropertyName("totalBytes")] long TotalBytes,
    [property: JsonPropertyName("freeBytes")] long FreeBytes,
    [property: JsonPropertyName("low")] bool Low,
    [property: JsonPropertyName("libraries")] IReadOnlyList<string> Libraries);

/// <summary>One library file of a row of the Free Up Space page.</summary>
/// <param name="BindingId">The version's binding.</param>
/// <param name="Confirm">Names what the page shows of it, for <c>POST /Entries/{id}/Versions/Delete</c>: this very file, whether it is the last
/// copy, and the torrent data that goes with it.</param>
/// <param name="Episode">The episode's code (<c>S01E02</c>); null for a movie.</param>
/// <param name="SizeBytes">The file's size.</param>
/// <param name="Linked">Whether the file has another hardlink, so removing it here frees nothing unless its torrent goes with it.</param>
/// <param name="Kept">Whether an administrator's Keep refuses its removal.</param>
/// <param name="Seeding">What removing the row does to the torrent that still seeds this file: <c>ends</c> (it is deleted with its copy),
/// <c>kept</c> (a kept file of the row uses it, so the whole torrent stays), <c>used</c> (the library uses another file of it, or waits for
/// one), <c>stays</c> (it may not be deleted), <c>trims</c> (of a watched episode: its copy is emptied and the torrent seeds the rest on); null when no
/// torrent seeds it.</param>
/// <param name="LastEpisode">The number of the last episode in a file that holds several; null for one.</param>
/// <param name="SharedBytes">With <c>trims</c>, what its copy keeps: the bytes in its neighbours' pieces.</param>
public sealed record DiskSpaceFileDto(
    [property: JsonPropertyName("bindingId")] Guid BindingId,
    [property: JsonPropertyName("confirm")] string Confirm,
    [property: JsonPropertyName("episode"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Episode,
    [property: JsonPropertyName("sizeBytes")] long SizeBytes,
    [property: JsonPropertyName("linked")] bool Linked,
    [property: JsonPropertyName("kept")] bool Kept,
    [property: JsonPropertyName("seeding"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Seeding,
    [property: JsonPropertyName("lastEpisode"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? LastEpisode = null,
    [property: JsonPropertyName("sharedBytes")] long SharedBytes = 0)
{
    /// <summary>The <c>seeding</c> of a file whose torrent a kept file of the row holds.</summary>
    public const string SeedingKept = "kept";
}

/// <summary>One movie, or one season of a series, with files on the disk.</summary>
/// <param name="EntryId">The catalog entry.</param>
/// <param name="MediaType"><c>movie</c> or <c>series</c>.</param>
/// <param name="Title">The movie's or the series' title.</param>
/// <param name="Year">The title's year.</param>
/// <param name="SeasonNumber">The season; null for a movie.</param>
/// <param name="ImageItemId">The Jellyfin item whose poster stands for the row.</param>
/// <param name="Quality">The quality most of its files' names give, or null.</param>
/// <param name="Resolution">The resolution of that quality, or the picture's own.</param>
/// <param name="WatchedAt">The newest play of any user, or null when nobody played it.</param>
/// <param name="AddedAt">When its newest file was added.</param>
/// <param name="NotFinishedBy">The users who started it and have some of it left.</param>
/// <param name="BeforeGoal">Whether a torrent that ends with the row has not met its seeding goal yet; null when the
/// download client does not answer, so that is not known.</param>
/// <param name="LastCopy">Whether removing its files that are not kept leaves the movie, or the season, without any file: false when a
/// version stays, one on another disk or one this user may not see included.</param>
/// <param name="Files">Its files.</param>
public sealed record DiskSpaceTitleDto(
    [property: JsonPropertyName("entryId")] Guid EntryId,
    [property: JsonPropertyName("mediaType")] string MediaType,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("year"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? Year,
    [property: JsonPropertyName("seasonNumber"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? SeasonNumber,
    [property: JsonPropertyName("imageItemId"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] Guid? ImageItemId,
    [property: JsonPropertyName("quality"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Quality,
    [property: JsonPropertyName("resolution"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Resolution,
    [property: JsonPropertyName("watchedAt"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTime? WatchedAt,
    [property: JsonPropertyName("addedAt"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTime? AddedAt,
    [property: JsonPropertyName("notFinishedBy")] IReadOnlyList<string> NotFinishedBy,
    [property: JsonPropertyName("beforeGoal"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] bool? BeforeGoal,
    [property: JsonPropertyName("lastCopy")] bool LastCopy,
    [property: JsonPropertyName("files")] IReadOnlyList<DiskSpaceFileDto> Files)
{
    /// <summary>The part of a season this user has watched and nobody is in the middle of, without its kept files: the same row for that part
    /// alone, whose files are removed by their own <c>confirm</c> (ip.48). Null for a movie, when there is none, and when it is the whole row.</summary>
    [JsonPropertyName("watched"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public DiskSpaceTitleDto? Watched { get; init; }
}

/// <summary>The response of <c>GET /JellyfinMod/DiskSpace/Titles</c>.</summary>
/// <param name="Disk">The disk.</param>
/// <param name="HoldDays">How many days a file that could not be deleted at once waits in the quarantine.</param>
/// <param name="Items">Watched longest ago first, then the never-watched ones, added longest ago first. Empty when the disk downloads land
/// on is not known: removing from another disk makes no room for them.</param>
public sealed record DiskSpaceTitlesDto(
    [property: JsonPropertyName("disk")] DiskSpaceDto Disk,
    [property: JsonPropertyName("holdDays")] int HoldDays,
    [property: JsonPropertyName("items")] IReadOnlyList<DiskSpaceTitleDto> Items);

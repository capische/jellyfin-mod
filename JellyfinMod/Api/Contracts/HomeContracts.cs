using System.Text.Json.Serialization;
using MediaBrowser.Model.Dto;

namespace JellyfinMod.Api.Contracts;

/// <summary>Home's New Releases (nr.t2): one card per show the user watches, newest first, and the total.</summary>
public sealed record NewReleasesResult(
    [property: JsonPropertyName("total")] int Total,
    [property: JsonPropertyName("items")] IReadOnlyList<NewReleaseCard> Items)
{
    /// <summary>The episodes still to air of the same shows, oldest first, only when asked (<c>upcoming=true</c>, the Calendar view).</summary>
    [JsonPropertyName("upcoming"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<UpcomingEpisode>? Upcoming { get; init; }
}

/// <summary>
/// One card: a season out in full that the user has not started (<c>season</c>), or the latest aired episode not on disk
/// (<c>episode</c>). <c>item</c> is the Jellyfin item it draws and opens: the placeholder episode, or the season.
/// </summary>
public sealed record NewReleaseCard(
    [property: JsonPropertyName("seriesId")] Guid SeriesId,
    [property: JsonPropertyName("itemId")] Guid ItemId,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("seasonNumber")] int SeasonNumber,
    [property: JsonPropertyName("episodeNumber")] int? EpisodeNumber,
    [property: JsonPropertyName("airDate")] string AirDate,
    [property: JsonPropertyName("sortDate")] string SortDate,
    [property: JsonPropertyName("seriesName")] string SeriesName,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("episodeCount")] int EpisodeCount,
    [property: JsonPropertyName("item")] BaseItemDto Item)
{
    /// <summary>Every series item of the show the user may use (one per library holding a copy), <c>seriesId</c> among them.</summary>
    [JsonPropertyName("seriesIds")]
    public IReadOnlyList<Guid> SeriesIds { get; init; } = [];
}

/// <summary>An episode of a watched show still to air: no Jellyfin item yet, so the series and the numbers stand for it.</summary>
public sealed record UpcomingEpisode(
    [property: JsonPropertyName("seriesId")] Guid SeriesId,
    [property: JsonPropertyName("seriesName")] string SeriesName,
    [property: JsonPropertyName("seasonNumber")] int SeasonNumber,
    [property: JsonPropertyName("episodeNumber")] int EpisodeNumber,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("airDate")] string AirDate);

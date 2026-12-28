using System.Globalization;
using System.Text.Json.Serialization;
using Jellyfin.Data.Enums;
using JellyfinMod.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TvEpisode = MediaBrowser.Controller.Entities.TV.Episode;

namespace JellyfinMod.Api;

/// <summary>What the web draws on Jellyfin's own cards that Jellyfin has no single read for.</summary>
[ApiController, Authorize, Route("JellyfinMod/Items")]
public sealed class ItemsController(LibraryAccess access, ILibraryManager library, LeanItemQueries lean) : ControllerBase
{
    /// <summary>
    /// The items with nothing to play, of the libraries the user may see: every placeholder episode and movie, and every series and
    /// season that holds nothing else (or nothing at all). A series' and a season's count is the one Jellyfin's item answer gives
    /// (<c>RecursiveItemCount</c>, <c>ChildCount</c>), read from the same batch reads. Ids as Jellyfin's item ids: 32 lower-case hex
    /// digits.
    /// </summary>
    [HttpGet("WithoutFiles")]
    public ActionResult<WithoutFilesResult> WithoutFiles()
    {
        if (access.GetUser(User) is not { } user) return Unauthorized();
        InternalItemsQuery Of(params BaseItemKind[] kinds) => new(user) { IncludeItemTypes = kinds, Recursive = true };
        var stubs = Of(BaseItemKind.Episode, BaseItemKind.Movie);
        stubs.IsPlaceHolder = true;
        var placeholders = lean.Available
            ? lean.Query(user, stubs, (items, _) => items.Select(item => new { item.Id, item.SeasonId, item.SeriesId }))
            : library.GetItemList(stubs).Select(item => new { item.Id, (item as TvEpisode)?.SeasonId, (item as TvEpisode)?.SeriesId }).ToList();
        // A season of a show filed twice names the other series item, so a series and a season are counted apart, each by its own id.
        var within = placeholders.SelectMany(item => new[] { item.SeasonId, item.SeriesId }).OfType<Guid>().CountBy(id => id).ToDictionary();
        var series = library.GetItemIds(Of(BaseItemKind.Series));
        var episodes = library.GetPlayedAndTotalCountBatch(series, user);
        var seasons = library.GetItemIds(Of(BaseItemKind.Season));
        var children = library.GetChildCountBatch(seasons, user);
        return new WithoutFilesResult(series.Where(id => episodes.GetValueOrDefault(id).Total == within.GetValueOrDefault(id))
            .Concat(seasons.Where(id => children.GetValueOrDefault(id) == within.GetValueOrDefault(id)))
            .Concat(placeholders.Select(item => item.Id))
            .Select(id => id.ToString("N", CultureInfo.InvariantCulture)).ToArray());
    }
}

/// <summary>The items a user has nothing to play of.</summary>
public sealed record WithoutFilesResult([property: JsonPropertyName("ids")] IReadOnlyList<string> Ids);

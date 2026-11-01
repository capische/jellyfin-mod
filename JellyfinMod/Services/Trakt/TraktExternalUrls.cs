using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using Episode = MediaBrowser.Controller.Entities.TV.Episode;
using Movie = MediaBrowser.Controller.Entities.Movies.Movie;
using Series = MediaBrowser.Controller.Entities.TV.Series;

namespace JellyfinMod.Services.Trakt;

/// <summary>
/// The Trakt link among an item's external links (Phase 14, T4), the stock plugin's own link shapes: a movie or a show by its
/// IMDb id (else a Trakt search by TMDB or TVDB id), and an episode under its show by season and number. Only while the stock plugin is not
/// loaded, so a detail page never shows two Trakt links.
/// </summary>
public sealed class TraktExternalUrls(ILibraryManager library, TraktStockPlugin stock) : IExternalUrlProvider
{
    /// <inheritdoc />
    public string Name => "Trakt";

    /// <inheritdoc />
    public IEnumerable<string> GetExternalUrls(BaseItem item)
    {
        if (stock.IsLoaded) yield break;
        switch (item)
        {
            case Movie when Imdb(item) is { } movie:
                yield return $"https://trakt.tv/movies/{movie}";
                break;
            case Movie when item.GetProviderId(MetadataProvider.Tmdb) is { Length: > 0 } tmdb:
                yield return $"https://trakt.tv/search/tmdb/{tmdb}?id_type=movie";
                break;
            case Series when Imdb(item) is { } show:
                yield return $"https://trakt.tv/shows/{show}";
                break;
            case Series when item.GetProviderId(MetadataProvider.Tvdb) is { Length: > 0 } tvdb:
                yield return $"https://trakt.tv/search/tvdb/{tvdb}?id_type=show";
                break;
            case Episode { IndexNumber: { } number, ParentIndexNumber: { } season } episode
                when library.GetItemById(episode.SeriesId) is Series series && Imdb(series) is { } parent:
                yield return $"https://trakt.tv/shows/{parent}/seasons/{season}/episodes/{number}";
                break;
        }
    }

    private static string? Imdb(BaseItem item) => item.GetProviderId(MetadataProvider.Imdb) is { Length: > 0 } imdb ? imdb : null;
}

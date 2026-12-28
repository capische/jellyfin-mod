using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using Microsoft.EntityFrameworkCore;

namespace JellyfinMod.Services;

/// <summary>
/// A user-scoped Jellyfin item query that reads only the columns it needs, instead of building an item for each row (Home row
/// speed, the user: ".25 is only okay for cache miss"). The query is Jellyfin's own: <see cref="ILibraryManager.ConfigureUserAccess"/>
/// adds what every user query adds (the user's libraries), and <see cref="IItemQueryHelpers.TranslateQuery"/> applies every filter
/// of the <see cref="InternalItemsQuery"/>, the user's parental rating, tags and played state included, as Jellyfin's repository
/// does. Unavailable (null) outside a Jellyfin host; callers then read items as before.
/// </summary>
public sealed class LeanItemQueries(ILibraryManager library, IItemQueryHelpers? helpers = null, IDbContextFactory<JellyfinDbContext>? jellyfin = null)
{
    /// <summary>Whether the host offers Jellyfin's query helpers and database.</summary>
    public bool Available => helpers is not null && jellyfin is not null;

    /// <summary>The rows <paramref name="query"/> matches for <paramref name="user"/>, shaped by <paramref name="shape"/>.</summary>
    public List<T> Query<T>(User user, InternalItemsQuery query, Func<IQueryable<BaseItemEntity>, JellyfinDbContext, IQueryable<T>> shape)
    {
        library.ConfigureUserAccess(query, user);
        helpers!.PrepareFilterQuery(query);
        using var context = jellyfin!.CreateDbContext();
        return shape(helpers.TranslateQuery(context.BaseItems.AsNoTracking(), context, query), context).ToList();
    }

    /// <summary>The latest play date of the user's episodes under each series, as the user may see them.</summary>
    public Dictionary<Guid, DateTime> LastPlayedBySeries(User user, IReadOnlyCollection<Guid> seriesIds) =>
        Query(user, new InternalItemsQuery(user)
            {
                AncestorIds = seriesIds.ToArray(), Recursive = true, IncludeItemTypes = [Jellyfin.Data.Enums.BaseItemKind.Episode],
                GroupByPresentationUniqueKey = false
            }, (items, context) => items.Join(context.UserData.Where(data => data.UserId == user.Id && data.LastPlayedDate != null),
                    item => item.Id, data => data.ItemId, (item, data) => new { item.SeriesId, data.LastPlayedDate })
                .GroupBy(row => row.SeriesId).Select(group => new { Series = group.Key, Last = group.Max(row => row.LastPlayedDate) }))
            .Where(row => row.Series is not null && row.Last is not null).ToDictionary(row => row.Series!.Value, row => row.Last!.Value);

    /// <summary>
    /// What a title's detail needs of each episode of <see cref="LibraryAccess.GetEpisodes"/>, in its order (Jellyfin lists a series'
    /// episodes by sort name): the episodes are the ones <see cref="LibraryAccess.GetEpisodeIds"/> names.
    /// </summary>
    public List<ListedEpisode> EpisodesOf(User user, BaseItem series, IReadOnlySet<Guid> ids) =>
        Query(user, new InternalItemsQuery(user)
            {
                IncludeItemTypes = [Jellyfin.Data.Enums.BaseItemKind.Episode], Recursive = true, IsVirtualItem = false,
                SeriesPresentationUniqueKey = series.GetPresentationUniqueKey()
            }, (items, _) => items.OrderBy(item => item.SortName)
                .Select(item => new ListedEpisode(item.Id, item.Path, item.ParentIndexNumber, item.IndexNumber)))
            .Where(episode => ids.Contains(episode.Id)).ToList();

    /// <summary>
    /// The stored JSON of those of these items whose JSON holds <paramref name="containing"/> (fields Jellyfin keeps only there, such
    /// as an episode's last number): the database leaves the others out, so only the few that carry the field are read.
    /// </summary>
    public Dictionary<Guid, string?> DataOf(IReadOnlyCollection<Guid> ids, string containing)
    {
        if (ids.Count == 0) return [];
        using var context = jellyfin!.CreateDbContext();
        var wanted = ids.ToArray();
        return context.BaseItems.AsNoTracking().Where(item => wanted.Contains(item.Id) && item.Data != null && item.Data.Contains(containing))
            .Select(item => new { item.Id, item.Data })
            .ToDictionary(row => row.Id, row => row.Data);
    }
}

/// <summary>One episode Jellyfin lists, by its path and numbers.</summary>
public sealed record ListedEpisode(Guid Id, string? Path, int? Season, int? Number);

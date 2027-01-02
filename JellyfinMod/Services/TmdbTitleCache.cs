using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using JellyfinMod.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services;

/// <summary>
/// The TMDB titles and seasons shown before they are added (TM2), kept as files in Jellyfin's cache folder so a title once
/// shown opens at once, also after a restart (tm2.r2). One kept for more than a day is still answered at once and read again
/// behind the answer. Jellyfin's own "Clean Cache Directory" task removes those nobody has opened for thirty days.
/// </summary>
/// <remarks>
/// Only what TMDB says about the title is kept, never what one user may see of it: each answer is checked for its user as
/// before. Adding a title and refreshing a series in the library do not read from here.
/// </remarks>
public sealed class TmdbTitleCache(string folder, IServiceScopeFactory scopes, TimeProvider clock, ILogger<TmdbTitleCache> logger)
{
    /// <summary>How long a kept answer is given without asking TMDB again.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromDays(1);

    private readonly ConcurrentDictionary<string, bool> _refreshing = new();

    /// <summary>One read at a time behind the answers, so a page of search results never floods TMDB.</summary>
    private readonly SemaphoreSlim _turn = new(1);

    /// <summary>A movie or series, as <see cref="TmdbClient.GetTitleAsync"/> reads it.</summary>
    public Task<TmdbTitle> GetTitleAsync(TmdbClient tmdb, string mediaType, int id, CancellationToken cancellationToken) =>
        GetAsync($"{mediaType}-{id}", tmdb, (client, token) => client.GetTitleAsync(mediaType, id, token), cancellationToken);

    /// <summary>A season's episodes, as <see cref="TmdbClient.GetSeasonAsync"/> reads them.</summary>
    public Task<Episode[]> GetSeasonAsync(TmdbClient tmdb, int seriesId, int season, CancellationToken cancellationToken) =>
        GetAsync($"series-{seriesId}-{season}", tmdb,
            async (client, token) => (await client.GetSeasonAsync(seriesId, season, token).ConfigureAwait(false)).ToArray(), cancellationToken);

    private async Task<T> GetAsync<T>(string name, TmdbClient tmdb, Func<TmdbClient, CancellationToken, Task<T>> read, CancellationToken cancellationToken)
        where T : class
    {
        var path = Path.Combine(folder, name + ".json");
        if (await LoadAsync<T>(path, cancellationToken).ConfigureAwait(false) is { } kept)
        {
            if (clock.GetUtcNow().UtcDateTime - File.GetLastWriteTimeUtc(path) > Fresh && _refreshing.TryAdd(name, true))
                _ = Task.Run(() => RefreshAsync(name, path, read), CancellationToken.None);
            return kept;
        }

        var answer = await read(tmdb, cancellationToken).ConfigureAwait(false);
        await SaveAsync(path, answer).ConfigureAwait(false);
        return answer;
    }

    /// <summary>Reads a kept answer again in a scope of its own: the request that asked is over by then.</summary>
    private async Task RefreshAsync<T>(string name, string path, Func<TmdbClient, CancellationToken, Task<T>> read)
        where T : class
    {
        await _turn.WaitAsync().ConfigureAwait(false);
        try
        {
            using var scope = scopes.CreateScope();
            await SaveAsync(path, await read(scope.ServiceProvider.GetRequiredService<TmdbClient>(), CancellationToken.None).ConfigureAwait(false))
                .ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // A title TMDB no longer has goes; after any other failure the kept one stays and the next opening tries again.
            if (error is TmdbException { StatusCode: HttpStatusCode.NotFound }) Delete(path);
            logger.LogDebug(error, "The kept TMDB title {Name} could not be read again", name);
        }
        finally
        {
            _turn.Release();
            _refreshing.TryRemove(name, out _);
        }
    }

    private async Task<T?> LoadAsync<T>(string path, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            await using var file = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<T>(file, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogDebug(error, "A kept TMDB title could not be read; TMDB is asked");
            return null;
        }
    }

    /// <summary>Written beside and moved into place, so a reader never sees half a file. A full or read-only disk only costs the copy.</summary>
    private async Task SaveAsync<T>(string path, T answer)
    {
        var part = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            Directory.CreateDirectory(folder);
            await File.WriteAllBytesAsync(part, JsonSerializer.SerializeToUtf8Bytes(answer)).ConfigureAwait(false);
            File.Move(part, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(error, "A TMDB title could not be kept");
            Delete(part);
        }
    }

    private void Delete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(error, "A kept TMDB title could not be removed");
        }
    }
}

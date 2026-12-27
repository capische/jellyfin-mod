using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services.Trakt;

/// <summary>A Trakt answer: its status and its JSON body (null when it had none or was not JSON).</summary>
/// <param name="Status">The HTTP status; 0 when Trakt could not be reached.</param>
/// <param name="Body">The parsed body, or null.</param>
public sealed record TraktAnswer(int Status, JsonNode? Body)
{
    /// <summary>Gets a value indicating whether Trakt answered 2xx.</summary>
    public bool Ok => Status is >= 200 and < 300;

    /// <summary>Gets Trakt's <c>Retry-After</c> on a 429, or null.</summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>Gets the list's page count (<c>X-Pagination-Page-Count</c>), or null.</summary>
    public int? PageCount { get; init; }

    /// <summary>Gets a value indicating whether Trakt did not answer in time (status 0): the request may have been applied.</summary>
    public bool TimedOut { get; init; }
}

/// <summary>
/// JellyfinMod's own Trakt client (Phase 14, D186): <c>https://api.trakt.tv</c> with JellyfinMod's app id and API version 2,
/// one request at a time for the whole server (as the stock plugin, which keeps inside Trakt's limits). While the stock
/// Trakt plugin's assembly is loaded only sign-in calls go out (<c>/oauth/*</c> and the profile read), D188, plus what the
/// placeholders' sync needs (user, 2026-12-08): reading the watched lists and adding to the history; never a removal, a scrobble
/// or a collection change (<see cref="AllowedBesideStock"/>). A sign-in call's
/// body is never logged (it carries tokens); other bodies only with the person's detailed logs on (T4).
/// Retries (the stock rules, T2): 429 after <c>Retry-After</c> (else 1 s doubling); 502, 503, 504 and a connection failure
/// after 30 s doubling with jitter; 500 only on a read (a write may have applied); three retries at most. A history or
/// collection write (<c>POST /sync/history*</c>, <c>/sync/collection*</c>) is not retried after a timeout or a 504 either: Trakt
/// may have stored it, so the failure is reported and the next sync's diff decides. Sign-in calls are never retried here:
/// their callers poll or try again at the next use.
/// </summary>
public sealed class TraktClient(IHttpClientFactory http, TraktStockPlugin stock, ILogger<TraktClient> logger)
{
    private const string BaseUrl = "https://api.trakt.tv";
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    /// <summary>Sends one request. A connection failure answers status 0 instead of throwing.</summary>
    /// <param name="method">The HTTP method.</param>
    /// <param name="path">The path from <c>/</c>, such as <c>/users/settings</c>.</param>
    /// <param name="body">The JSON body, or null.</param>
    /// <param name="accessToken">The person's access token for a user call, or null.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="logBody">True when the person's detailed logs are on: the body is written at Debug (never a sign-in call's).</param>
    /// <exception cref="InvalidOperationException">The stock Trakt plugin is loaded and the call is not a sign-in call.</exception>
    public async Task<TraktAnswer> SendAsync(HttpMethod method, string path, object? body, string? accessToken, CancellationToken cancellationToken,
        bool logBody = false)
    {
        var signIn = path.StartsWith("/oauth/", StringComparison.Ordinal);
        for (var attempt = 0; ; attempt++)
        {
            var answer = await SendOnceAsync(method, path, body, accessToken, cancellationToken, logBody && !signIn).ConfigureAwait(false);
            if (signIn || attempt >= 3) return answer;
            var write = method == HttpMethod.Post && (path.StartsWith("/sync/history", StringComparison.Ordinal) || path.StartsWith("/sync/collection", StringComparison.Ordinal));
            TimeSpan? wait = answer.Status switch
            {
                0 when write && answer.TimedOut => null,
                504 when write => null,
                429 => answer.RetryAfter ?? Pace(TimeSpan.FromSeconds(Math.Pow(2, attempt))),
                0 or 502 or 503 or 504 => Pace(TimeSpan.FromSeconds(30 * Math.Pow(2, attempt) + Random.Shared.Next(0, 5))),
                500 when method == HttpMethod.Get => Pace(TimeSpan.FromSeconds(30 * Math.Pow(2, attempt))),
                _ => null
            };
            if (wait is null) return answer;
            logger.LogInformation("Trakt answered {Status} to {Method} {Path}; trying again in {Seconds} s", answer.Status, method.Method, path, (int)wait.Value.TotalSeconds);
            await Task.Delay(wait.Value, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads every page of a list (<c>X-Pagination-Page-Count</c>, 250 per page, 500 pages at most). Null when a page could not
    /// be read: a partial list is never taken for the whole one.
    /// </summary>
    public async Task<List<JsonNode>?> GetAllAsync(string path, string accessToken, CancellationToken cancellationToken, bool logBody = false)
    {
        var items = new List<JsonNode>();
        var separator = path.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        for (var page = 1; page <= 500; page++)
        {
            var answer = await SendAsync(HttpMethod.Get, $"{path}{separator}page={page}&limit=250", null, accessToken, cancellationToken, logBody).ConfigureAwait(false);
            if (!answer.Ok || answer.Body is not JsonArray array) return null;
            items.AddRange(array.Where(item => item is not null)!);
            if (page >= (answer.PageCount ?? 1)) break;
        }

        return items;
    }

    /// <summary>
    /// What the person has watched. Trakt lists a show's seasons and episodes only with <c>extended=progress</c>. A show without
    /// them is no answer, not a show without plays: read as that, every episode was sent again and none came back (2026-12-26).
    /// </summary>
    /// <returns>Null when Trakt could not be reached, or did not say which episodes.</returns>
    public async Task<(List<JsonNode> Movies, List<JsonNode> Shows)?> GetWatchedAsync(string accessToken, CancellationToken cancellationToken, bool logBody = false)
    {
        var movies = await GetAllAsync("/sync/watched/movies", accessToken, cancellationToken, logBody).ConfigureAwait(false);
        var shows = movies is null ? null : await GetAllAsync("/sync/watched/shows?extended=progress", accessToken, cancellationToken, logBody).ConfigureAwait(false);
        return movies is null || shows is null || shows.Any(show => show["seasons"] is not JsonArray) ? null : (movies, shows);
    }

    /// <summary>In the test pace (<c>TraktExportTestMinutes</c> set) every wait is a thirtieth, so a run rides out a 502 in a second.</summary>
    private static TimeSpan Pace(TimeSpan wait) => (Plugin.Instance?.Configuration.TraktExportTestMinutes ?? 0) > 0 ? wait / 30 : wait;

    /// <summary>
    /// The calls the placeholders' sync makes while the stock plugin is loaded (it owns every real item): the activity stamps, the
    /// watched lists (with their paging query) and history adds.
    /// </summary>
    private static bool AllowedBesideStock(HttpMethod method, string path) =>
        (method == HttpMethod.Get && (path == "/sync/last_activities" || path.StartsWith("/sync/watched/", StringComparison.Ordinal))) ||
        (method == HttpMethod.Post && path == "/sync/history");

    private async Task<TraktAnswer> SendOnceAsync(HttpMethod method, string path, object? body, string? accessToken, CancellationToken cancellationToken, bool logBody)
    {
        if (!path.StartsWith("/oauth/", StringComparison.Ordinal) && path != "/users/settings" && stock.IsLoaded && !AllowedBesideStock(method, path))
        {
            throw new InvalidOperationException("The Trakt plugin is loaded; JellyfinMod sends nothing to Trakt until it is off.");
        }

        using var request = new HttpRequestMessage(method, BaseUrl + path);
        request.Headers.Add("trakt-api-version", "2");
        // A token call names its app in the body (JellyfinMod's, or the stock plugin's for a borrowed sign-in, D298); the header
        // names the same app.
        var bodyApp = accessToken is null && body is not null ? System.Text.Json.JsonSerializer.SerializeToNode(body)?["client_id"]?.GetValue<string>() : null;
        request.Headers.Add("trakt-api-key", bodyApp ?? TraktApp.KeyFor(accessToken));
        request.Headers.UserAgent.ParseAdd("JellyfinMod/" + (typeof(TraktClient).Assembly.GetName().Version?.ToString() ?? "0"));
        if (accessToken is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var json = body is null ? null : JsonSerializer.Serialize(body);
        if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        if (logBody && json is not null) logger.LogDebug("Trakt {Method} {Path}: {Body}", method.Method, path, json);

        await OneAtATime.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var response = await http.CreateClient(NamedClient.Default).SendAsync(request, cancellationToken).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            JsonNode? parsed = null;
            try
            {
                parsed = string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
            }
            catch (JsonException)
            {
                // Not JSON (a proxy's page): the status says enough.
            }

            if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.NoContent or HttpStatusCode.BadRequest))
            {
                logger.LogDebug("Trakt answered {Status} to {Method} {Path}", (int)response.StatusCode, method.Method, path);
            }

            var retryAfter = response.Headers.RetryAfter?.Delta;
            var pages = response.Headers.TryGetValues("X-Pagination-Page-Count", out var values) && int.TryParse(values.FirstOrDefault(), out var count) ? count : (int?)null;
            if (logBody) logger.LogDebug("Trakt answered {Status} to {Method} {Path}: {Body}", (int)response.StatusCode, method.Method, path, text.Length > 4000 ? text[..4000] : text);
            return new TraktAnswer((int)response.StatusCode, parsed) { RetryAfter = retryAfter, PageCount = pages };
        }
        catch (HttpRequestException error)
        {
            logger.LogInformation("Trakt could not be reached for {Method} {Path}: {Reason}", method.Method, path, error.Message);
            return new TraktAnswer(0, null);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Trakt did not answer {Method} {Path} in time", method.Method, path);
            return new TraktAnswer(0, null) { TimedOut = true };
        }
        finally
        {
            OneAtATime.Release();
        }
    }
}

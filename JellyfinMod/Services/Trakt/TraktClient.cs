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
}

/// <summary>
/// JellyfinMod's own Trakt client (Phase 14, D186): <c>https://api.trakt.tv</c> with JellyfinMod's app id and API version 2,
/// one request at a time for the whole server (as the stock plugin, which keeps inside Trakt's limits). While the stock
/// Trakt plugin's assembly is loaded only sign-in calls go out (<c>/oauth/*</c> and the profile read), D188. Request and
/// answer bodies are never logged: they carry tokens.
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
    /// <exception cref="InvalidOperationException">The stock Trakt plugin is loaded and the call is not a sign-in call.</exception>
    public async Task<TraktAnswer> SendAsync(HttpMethod method, string path, object? body, string? accessToken, CancellationToken cancellationToken)
    {
        if (!path.StartsWith("/oauth/", StringComparison.Ordinal) && path != "/users/settings" && stock.IsLoaded)
        {
            throw new InvalidOperationException("The Trakt plugin is loaded; JellyfinMod sends nothing to Trakt until it is off.");
        }

        using var request = new HttpRequestMessage(method, BaseUrl + path);
        request.Headers.Add("trakt-api-version", "2");
        request.Headers.Add("trakt-api-key", TraktApp.ClientId);
        request.Headers.UserAgent.ParseAdd("JellyfinMod/" + (typeof(TraktClient).Assembly.GetName().Version?.ToString() ?? "0"));
        if (accessToken is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        await OneAtATime.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var response = await http.CreateClient(NamedClient.Default).SendAsync(request, cancellationToken).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            JsonNode? json = null;
            try
            {
                json = string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
            }
            catch (JsonException)
            {
                // Not JSON (a proxy's page): the status says enough.
            }

            if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.NoContent or HttpStatusCode.BadRequest))
            {
                logger.LogDebug("Trakt answered {Status} to {Method} {Path}", (int)response.StatusCode, method.Method, path);
            }

            return new TraktAnswer((int)response.StatusCode, json);
        }
        catch (HttpRequestException error)
        {
            logger.LogInformation("Trakt could not be reached for {Method} {Path}: {Reason}", method.Method, path, error.Message);
            return new TraktAnswer(0, null);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Trakt did not answer {Method} {Path} in time", method.Method, path);
            return new TraktAnswer(0, null);
        }
        finally
        {
            OneAtATime.Release();
        }
    }
}

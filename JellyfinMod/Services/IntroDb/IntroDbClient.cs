using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services.IntroDb;

/// <summary>
/// One <c>GET /v4/media</c> lookup, written from TheIntroDB's published OpenAPI spec (theintrodb.org/openapi.yaml, v4).
/// <paramref name="IdName"/> is <c>tvdb_id</c>, <c>tmdb_id</c> or <c>imdb_id</c>.
/// </summary>
public sealed record IntroDbQuery(string IdName, string IdValue, int? Season, int? Episode, long? TvdbEpisodeId, string? Mapping, long? DurationMs);

/// <summary>One time range as TheIntroDB sent it: <c>intro</c>, <c>recap</c>, <c>credits</c> or <c>preview</c>, in milliseconds.</summary>
public sealed record IntroDbRange(string Kind, long? StartMs, long? EndMs);

/// <summary>What one lookup produced. Never carries the key or the request address.</summary>
/// <param name="Kind">An <see cref="IntroDbAnswers"/> code.</param>
/// <param name="Ranges">The times (only for <see cref="IntroDbAnswers.Found"/>).</param>
public sealed record IntroDbAnswer(string Kind, IReadOnlyList<IntroDbRange> Ranges)
{
    /// <summary>An answer without times.</summary>
    public static IntroDbAnswer Of(string kind) => new(kind, []);
}

/// <summary>The kinds of answer a lookup gives.</summary>
public static class IntroDbAnswers
{
    /// <summary>200 with times.</summary>
    public const string Found = "found";

    /// <summary>404 with one of TheIntroDB's own codes: it has nothing for this media. The only answer that clears rows.</summary>
    public const string NotFound = "not_found";

    /// <summary>400: TheIntroDB cannot place these numbers or this order.</summary>
    public const string Refused = "refused";

    /// <summary>401 or 403: the key was refused.</summary>
    public const string Unauthorized = "unauthorized";

    /// <summary>429, or parked after one: nothing was learned.</summary>
    public const string RateLimited = "rate_limited";

    /// <summary>Any other non-answer: an error, a timeout, an unreachable server, a body of another shape.</summary>
    public const string Unavailable = "unavailable";
}

/// <summary>
/// TheIntroDB's client (IDB1). One request at a time for the whole server, at least 400 ms apart without a key (25 per 10 s,
/// under the documented 30) and 100 ms with one; a daily usage-limit 429 parks every request until <c>X-UsageLimit-Reset</c>
/// (at most 24 h), a plain 429 until <c>X-RateLimit-Reset</c> or <c>Retry-After</c> (at most 5 min). Sends nothing but the
/// lookups: no usage reporting. Logs never carry the key.
/// </summary>
public sealed class IntroDbClient(IHttpClientFactory clients, Func<PluginConfiguration> configuration, ILogger<IntroDbClient> logger, TimeProvider clock)
{
    /// <summary>TheIntroDB's API root.</summary>
    public static Uri DefaultBase { get; } = new("https://api.theintrodb.org/v4/");

    /// <summary>How long one request may take.</summary>
    public static TimeSpan Timeout { get; } = TimeSpan.FromSeconds(10);

    private static readonly string UserAgent = "JellyfinMod/" + (typeof(IntroDbClient).Assembly.GetName().Version?.ToString() ?? "0");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _lock = new();
    private DateTime _lastRequest = DateTime.MinValue;
    private DateTime? _parkedUntil;
    private string? _parkReason;
    private DateTime _countDay;
    private int _countToday;
    private int? _usageLimit;
    private int? _usageRemaining;
    private DateTime _usageSeenAt;

    /// <summary>Gets the base address in use: the hidden test override or TheIntroDB's own.</summary>
    public Uri BaseAddress => Override(configuration()) ?? DefaultBase;

    /// <summary>The hidden XML override, when it is a usable address.</summary>
    public static Uri? Override(PluginConfiguration settings) =>
        settings.IntroDbBaseUrl is { Length: > 0 } value && Uri.TryCreate(value.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
            ? uri : null;

    /// <summary>Gets when parked requests may start again, or null while none are parked.</summary>
    public (DateTime Until, string Reason)? Parked
    {
        get
        {
            lock (_lock)
            {
                return _parkedUntil is { } until && until > clock.GetUtcNow().UtcDateTime ? (until, _parkReason ?? "rate_limit") : null;
            }
        }
    }

    /// <summary>
    /// Today's lookups and the daily limit: TheIntroDB's own count from its last <c>X-UsageLimit-*</c> headers when it sent
    /// them today, otherwise this server's own count since midnight UTC (or since the start) and the documented limit.
    /// </summary>
    public (int Used, int Limit) Usage(bool withKey)
    {
        lock (_lock)
        {
            var today = clock.GetUtcNow().UtcDateTime.Date;
            if (_usageLimit is { } limit && _usageRemaining is { } remaining && _usageSeenAt.Date == today) return (Math.Max(0, limit - remaining), limit);
            return (_countDay == today ? _countToday : 0, withKey ? 100000 : 5000);
        }
    }

    /// <summary>Gets how many requests this server has sent since midnight UTC, or since it started.</summary>
    public int SentToday
    {
        get
        {
            lock (_lock) return _countDay == clock.GetUtcNow().UtcDateTime.Date ? _countToday : 0;
        }
    }

    /// <summary>Looks one media up. Every failure is a kind; nothing throws except cancellation of the caller's token.</summary>
    public async Task<IntroDbAnswer> LookupAsync(IntroDbQuery query, string? apiKey, CancellationToken cancellationToken)
    {
        if (Parked is not null) return IntroDbAnswer.Of(IntroDbAnswers.RateLimited);
        return await SendAsync(query, apiKey, honourPark: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The key field's Test: TheIntroDB has no endpoint that only checks a key, so this is one real lookup (The Simpsons S01E01,
    /// the spec's own example) with the key; 401 or 403 is a refused key, any other answer from TheIntroDB means it was taken.
    /// </summary>
    public Task<IntroDbAnswer> TestAsync(string apiKey, CancellationToken cancellationToken) =>
        SendAsync(new IntroDbQuery("tvdb_id", "71663", 1, 1, null, null, null), apiKey, honourPark: false, cancellationToken);

    private async Task<IntroDbAnswer> SendAsync(IntroDbQuery query, string? apiKey, bool honourPark, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (honourPark && Parked is not null) return IntroDbAnswer.Of(IntroDbAnswers.RateLimited);
            var gap = TimeSpan.FromMilliseconds(string.IsNullOrEmpty(apiKey) ? 400 : 100);
            var wait = _lastRequest + gap - clock.GetUtcNow().UtcDateTime;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
            _lastRequest = clock.GetUtcNow().UtcDateTime;
            Count();
            return await RequestAsync(query, apiKey, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lastRequest = clock.GetUtcNow().UtcDateTime;
            _gate.Release();
        }
    }

    private async Task<IntroDbAnswer> RequestAsync(IntroDbQuery query, string? apiKey, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseAddress, "media" + QueryString(query)));
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.UserAgent.Clear();
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            if (!string.IsNullOrEmpty(apiKey)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using var response = await clients.CreateClient(NamedClient.Default)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            RecordUsage(response);
            var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            switch (response.StatusCode)
            {
                case HttpStatusCode.OK:
                    return Parse(body);
                case HttpStatusCode.NotFound:
                    // Only TheIntroDB's own codes say it has nothing; a bare 404 (a proxy, a wrong address) proves nothing.
                    return Code(body) is "no_submissions" or "media_not_found" or "episode_not_found"
                        ? IntroDbAnswer.Of(IntroDbAnswers.NotFound) : IntroDbAnswer.Of(IntroDbAnswers.Unavailable);
                case HttpStatusCode.BadRequest:
                    return IntroDbAnswer.Of(IntroDbAnswers.Refused);
                case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                    return IntroDbAnswer.Of(IntroDbAnswers.Unauthorized);
                case HttpStatusCode.TooManyRequests:
                    Park(response, Code(body));
                    return IntroDbAnswer.Of(IntroDbAnswers.RateLimited);
                default:
                    logger.LogInformation("TheIntroDB answered {Status}; the item keeps its skip times", (int)response.StatusCode);
                    return IntroDbAnswer.Of(IntroDbAnswers.Unavailable);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("TheIntroDB did not answer within {Seconds} s; the item keeps its skip times", Timeout.TotalSeconds);
            return IntroDbAnswer.Of(IntroDbAnswers.Unavailable);
        }
        catch (HttpRequestException error)
        {
            logger.LogInformation("TheIntroDB could not be reached: {ErrorType}", error.GetType().Name);
            return IntroDbAnswer.Of(IntroDbAnswers.Unavailable);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or FormatException)
        {
            return IntroDbAnswer.Of(IntroDbAnswers.Unavailable);
        }
    }

    private static string QueryString(IntroDbQuery query)
    {
        var text = new StringBuilder("?").Append(query.IdName).Append('=').Append(Uri.EscapeDataString(query.IdValue));
        if (query.Season is { } season && query.Episode is { } episode)
        {
            text.Append("&season=").Append(season.ToString(CultureInfo.InvariantCulture));
            text.Append("&episode=").Append(episode.ToString(CultureInfo.InvariantCulture));
        }

        if (query.TvdbEpisodeId is { } episodeId) text.Append("&tvdb_episode_id=").Append(episodeId.ToString(CultureInfo.InvariantCulture));
        if (query.Mapping is { } mapping) text.Append("&mapping=").Append(Uri.EscapeDataString(mapping));
        if (query.DurationMs is { } duration) text.Append("&duration_ms=").Append(duration.ToString(CultureInfo.InvariantCulture));
        return text.ToString();
    }

    /// <summary>
    /// Reads a <c>MediaResponse</c>: at least one of <c>intro</c>, <c>recap</c>, <c>credits</c>, <c>preview</c>, each an array of
    /// <c>{start_ms, end_ms}</c> (either may be null). Anything else (the version list, the episode-list fallback, a malformed
    /// range) is unusable and changes nothing.
    /// </summary>
    private static IntroDbAnswer Parse(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("episodes", out _) || root.TryGetProperty("versions", out _))
                return IntroDbAnswer.Of(IntroDbAnswers.Unavailable);
            var ranges = new List<IntroDbRange>();
            var kinds = 0;
            foreach (var kind in new[] { "intro", "recap", "credits", "preview" })
            {
                if (!root.TryGetProperty(kind, out var list) || list.ValueKind == JsonValueKind.Null) continue;
                if (list.ValueKind != JsonValueKind.Array) return IntroDbAnswer.Of(IntroDbAnswers.Unavailable);
                kinds++;
                foreach (var range in list.EnumerateArray())
                {
                    if (range.ValueKind != JsonValueKind.Object || !TryMs(range, "start_ms", out var start) || !TryMs(range, "end_ms", out var end))
                        return IntroDbAnswer.Of(IntroDbAnswers.Unavailable);
                    ranges.Add(new IntroDbRange(kind, start, end));
                }
            }

            return kinds == 0 ? IntroDbAnswer.Of(IntroDbAnswers.Unavailable) : new IntroDbAnswer(IntroDbAnswers.Found, ranges);
        }
        catch (JsonException)
        {
            return IntroDbAnswer.Of(IntroDbAnswers.Unavailable);
        }
    }

    private static bool TryMs(JsonElement range, string name, out long? value)
    {
        value = null;
        if (!range.TryGetProperty(name, out var raw) || raw.ValueKind == JsonValueKind.Null) return true;
        if (raw.ValueKind != JsonValueKind.Number || !raw.TryGetInt64(out var ms) || ms < 0) return false;
        value = ms;
        return true;
    }

    private static string? Code(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("code", out var code) &&
                code.ValueKind == JsonValueKind.String ? code.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void Park(HttpResponseMessage response, string? code)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (code == "specific_media_usage_limit_exceeded")
        {
            // One media's own daily cap (2,000 lookups of the same media): the others are not affected, so nothing is parked.
            return;
        }

        TimeSpan wait;
        string reason;
        if (code == "usage_limit_exceeded" || Header(response, "X-UsageLimit-Remaining") == 0)
        {
            reason = "usage_limit";
            wait = TimeSpan.FromSeconds(Math.Clamp(Header(response, "X-UsageLimit-Reset") ?? 3600, 60, 86400));
        }
        else
        {
            reason = "rate_limit";
            var seconds = Header(response, "X-RateLimit-Reset") ?? (response.Headers.RetryAfter?.Delta is { } delta ? (long?)delta.TotalSeconds : null) ?? 10;
            wait = TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 300));
        }

        lock (_lock)
        {
            _parkedUntil = now + wait;
            _parkReason = reason;
        }

        logger.LogWarning("TheIntroDB says {Reason}; JellyfinMod asks nothing until {Until:u}", reason == "usage_limit" ? "today's lookups are spent" : "slow down",
            now + wait);
    }

    private void RecordUsage(HttpResponseMessage response)
    {
        if (Header(response, "X-UsageLimit-Limit") is not { } limit || Header(response, "X-UsageLimit-Remaining") is not { } remaining) return;
        lock (_lock)
        {
            (_usageLimit, _usageRemaining, _usageSeenAt) = ((int)Math.Min(limit, int.MaxValue), (int)Math.Clamp(remaining, 0, int.MaxValue), clock.GetUtcNow().UtcDateTime);
        }
    }

    private void Count()
    {
        lock (_lock)
        {
            var today = clock.GetUtcNow().UtcDateTime.Date;
            if (_countDay != today) (_countDay, _countToday) = (today, 0);
            _countToday++;
        }
    }

    private static long? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) && long.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value : null;
}

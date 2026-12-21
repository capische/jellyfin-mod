using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace JellyfinMod.Services;

/// <summary>
/// The legacy Transmission RPC transport shared by Phase 3 seed protection and the Phase 4 acquisition driver:
/// one POST per method, HTTP Basic credentials when configured, and a single retry with the session id that a
/// 409 answer supplies. The last session id per endpoint is sent with the next call (P4.FU12), so a read every 2 s costs one
/// request, not a 409 and a retry each time.
/// </summary>
public static class TransmissionRpc
{
    /// <summary>The CSRF session header.</summary>
    public const string SessionHeader = "X-Transmission-Session-Id";

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Sessions = new(StringComparer.Ordinal);

    /// <summary>Sends one RPC call, completing the session-id handshake once.</summary>
    public static async Task<HttpResponseMessage> SendAsync(HttpClient client, Uri endpoint, string method, object arguments,
        string? username, string? password, CancellationToken cancellationToken)
    {
        var key = endpoint.AbsoluteUri;
        using var request = Request(endpoint, method, arguments, username, password);
        if (Sessions.TryGetValue(key, out var known)) request.Headers.TryAddWithoutValidation(SessionHeader, known);
        var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Conflict ||
            !response.Headers.TryGetValues(SessionHeader, out var values) || values.FirstOrDefault() is not { } sessionId)
            return response;

        response.Dispose();
        Sessions[key] = sessionId;
        using var retry = Request(endpoint, method, arguments, username, password);
        retry.Headers.TryAddWithoutValidation(SessionHeader, sessionId);
        return await client.SendAsync(retry, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Returns true when the envelope reports success and carries an arguments object.</summary>
    public static bool Success(JsonElement root, out JsonElement arguments)
    {
        arguments = default;
        return root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.String &&
            result.GetString() == "success" &&
            root.TryGetProperty("arguments", out arguments) && arguments.ValueKind == JsonValueKind.Object;
    }

    private static HttpRequestMessage Request(Uri endpoint, string method, object arguments, string? username, string? password)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            // A buffered body carries Content-Length; JsonContent streams it chunked, which minimal RPC
            // servers and proxies can read as an empty request (P3.T18).
            Content = new StringContent(JsonSerializer.Serialize(new { method, arguments }, JsonSerializerOptions.Web),
                Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrEmpty(username) || !string.IsNullOrEmpty(password))
        {
            var value = Convert.ToBase64String(Encoding.UTF8.GetBytes(username + ":" + password));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", value);
        }

        return request;
    }
}

/// <summary>
/// The Transmission session settings that decide which seed goal a torrent follows and where its data lies while it downloads,
/// read once per <c>session-get</c> and shared by the Phase 3 seed reader and the acquisition driver, so both interpret a torrent
/// the same way (hard-coded audit, findings 1 and 2).
/// </summary>
/// <param name="RatioLimited">Whether the session's ratio limit is on.</param>
/// <param name="RatioLimit">The session's ratio limit.</param>
/// <param name="IdleLimited">Whether the session's idle-seeding limit is on.</param>
/// <param name="IdleLimitMinutes">The session's idle-seeding limit in minutes.</param>
/// <param name="IncompleteDirectory">The daemon's folder for unfinished torrents, when it is on; null otherwise.</param>
/// <param name="RenamePartialFiles">Whether an unfinished file carries the <c>.part</c> suffix.</param>
public sealed record TransmissionSessionSettings(bool RatioLimited, double RatioLimit, bool IdleLimited, int IdleLimitMinutes,
    string? IncompleteDirectory, bool RenamePartialFiles)
{
    /// <summary>The <c>session-get</c> fields these settings are read from.</summary>
    public static readonly string[] Fields =
        ["seedRatioLimited", "seedRatioLimit", "idle-seeding-limit-enabled", "idle-seeding-limit", "incomplete-dir", "incomplete-dir-enabled",
            "rename-partial-files"];

    /// <summary>The partial-file suffix Transmission adds when <see cref="RenamePartialFiles"/> is on.</summary>
    public const string PartialSuffix = ".part";

    /// <summary>Reads the settings from a <c>session-get</c> answer's arguments.</summary>
    public static TransmissionSessionSettings Parse(JsonElement arguments) => new(
        arguments.TryGetProperty("seedRatioLimited", out var ratioEnabled) && ratioEnabled.ValueKind == JsonValueKind.True,
        arguments.TryGetProperty("seedRatioLimit", out var ratioLimit) && ratioLimit.ValueKind == JsonValueKind.Number ? ratioLimit.GetDouble() : 0,
        arguments.TryGetProperty("idle-seeding-limit-enabled", out var idleEnabled) && idleEnabled.ValueKind == JsonValueKind.True,
        arguments.TryGetProperty("idle-seeding-limit", out var idleLimit) && idleLimit.ValueKind == JsonValueKind.Number ? idleLimit.GetInt32() : 0,
        arguments.TryGetProperty("incomplete-dir-enabled", out var incompleteEnabled) && incompleteEnabled.ValueKind == JsonValueKind.True &&
            arguments.TryGetProperty("incomplete-dir", out var incompleteDir) && incompleteDir.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(incompleteDir.GetString())
            ? incompleteDir.GetString()!.Trim() : null,
        arguments.TryGetProperty("rename-partial-files", out var renamePartial) && renamePartial.ValueKind == JsonValueKind.True);

    /// <summary>
    /// A torrent's ratio goal by its <c>seedRatioMode</c>: 0 follows the session (when its limit is on), 1 is the torrent's own
    /// <paramref name="torrentLimit"/>, anything else (2, unlimited) has none.
    /// </summary>
    public double? RatioGoal(long? mode, double? torrentLimit) => mode switch
    {
        0 when RatioLimited => RatioLimit,
        1 => torrentLimit,
        _ => null
    };

    /// <summary>A torrent's idle goal in minutes by its <c>seedIdleMode</c>, read as <see cref="RatioGoal"/> reads the ratio.</summary>
    public long? IdleGoalMinutes(long? mode, long? torrentLimit) => mode switch
    {
        0 when IdleLimited => IdleLimitMinutes,
        1 => torrentLimit,
        _ => null
    };

    /// <summary>
    /// Every daemon path a torrent file's data can have: its download directory or, while unfinished, the incomplete directory,
    /// each under the file's own name or, when partial names are on, with the <c>.part</c> suffix. The final path comes first.
    /// </summary>
    public IReadOnlyList<string> Locations(string downloadDirectory, string name) =>
        Locations(downloadDirectory, name, IncompleteDirectory, RenamePartialFiles);

    /// <summary>The same paths for a torrent read elsewhere, with the session's incomplete directory and partial-name setting.</summary>
    public static IReadOnlyList<string> Locations(string downloadDirectory, string name, string? incompleteDirectory, bool renamePartialFiles)
    {
        var directories = incompleteDirectory is { } incomplete &&
            !string.Equals(incomplete.TrimEnd('/'), downloadDirectory.TrimEnd('/'), StringComparison.Ordinal)
            ? new[] { downloadDirectory, incomplete } : [downloadDirectory];
        var result = new List<string>(4);
        foreach (var directory in directories)
        {
            var path = directory.TrimEnd('/') + "/" + name;
            result.Add(path);
            if (renamePartialFiles) result.Add(path + PartialSuffix);
        }

        return result;
    }
}

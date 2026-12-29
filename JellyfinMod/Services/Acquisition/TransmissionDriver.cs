using System.Globalization;
using System.Net;
using System.Text.Json;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services.Acquisition;

/// <summary>
/// The Phase 4 write driver (user decision 1): Transmission 4.x legacy RPC through the same transport the Phase 3
/// seed reader uses. Isolation is the configured label plus the configured download directory; a second,
/// per-operation label proves ownership during recovery.
/// </summary>
public sealed class TransmissionDriver(IHttpClientFactory clients, ILogger<TransmissionDriver> logger) : IDownloadClientDriver
{
    /// <summary>The configuration kind.</summary>
    public const string DriverKind = "transmission";

    /// <summary>Labels in <c>torrent-add</c> need RPC version 17 (Transmission 4.0).</summary>
    public const int MinimumRpcVersion = 17;

    /// <summary>Transmission's per-torrent mode that disables a ratio or idle stop condition.</summary>
    private const int Unlimited = 2;

    private static readonly string[] TorrentFields = ["hashString", "downloadDir", "labels", "seedRatioMode", "seedIdleMode"];

    /// <inheritdoc />
    public string Kind => DriverKind;

    /// <inheritdoc />
    public async Task<DownloadClientProbe> ProbeAsync(DownloadClientConnection connection, CancellationToken cancellationToken)
    {
        using var document = await CallAsync(connection, "session-get", new { fields = new[] { "version", "rpc-version" } },
            cancellationToken, definite: true).ConfigureAwait(false);
        TransmissionRpc.Success(document.RootElement, out var arguments);
        var version = arguments.TryGetProperty("version", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()! : "unknown";
        var rpc = arguments.TryGetProperty("rpc-version", out var rpcValue) && rpcValue.TryGetInt32(out var number) ? number : 0;
        if (rpc < MinimumRpcVersion)
            throw new DownloadClientRejectedException("client_unsupported_version",
                $"Transmission RPC version {rpc} is too old; labels need version {MinimumRpcVersion} or later.");
        return new DownloadClientProbe(version, rpc.ToString(CultureInfo.InvariantCulture));
    }

    /// <inheritdoc />
    public async Task<DownloadClientTorrent?> FindAsync(DownloadClientConnection connection, string infoHash,
        CancellationToken cancellationToken)
    {
        using var document = await CallAsync(connection, "torrent-get", new { ids = new[] { infoHash }, fields = TorrentFields },
            cancellationToken, definite: false).ConfigureAwait(false);
        TransmissionRpc.Success(document.RootElement, out var arguments);
        if (!arguments.TryGetProperty("torrents", out var torrents) || torrents.ValueKind != JsonValueKind.Array)
            throw new DownloadClientUnavailableException("client_invalid_response", "Transmission returned an invalid torrent list.");
        foreach (var torrent in torrents.EnumerateArray())
        {
            var hash = torrent.TryGetProperty("hashString", out var hashValue) ? hashValue.GetString() : null;
            if (!string.Equals(hash, infoHash, StringComparison.OrdinalIgnoreCase)) continue;
            var labels = torrent.TryGetProperty("labels", out var labelValues) && labelValues.ValueKind == JsonValueKind.Array
                ? labelValues.EnumerateArray().Select(label => label.GetString()).OfType<string>().ToArray()
                : [];
            var ratioMode = torrent.TryGetProperty("seedRatioMode", out var ratio) && ratio.TryGetInt32(out var r) ? r : -1;
            var idleMode = torrent.TryGetProperty("seedIdleMode", out var idle) && idle.TryGetInt32(out var i) ? i : -1;
            return new DownloadClientTorrent(infoHash,
                torrent.TryGetProperty("downloadDir", out var directory) ? directory.GetString() : null,
                labels, ratioMode == Unlimited && idleMode == Unlimited);
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<SubmissionResult> SubmitAsync(DownloadClientConnection connection, DownloadSubmission submission,
        CancellationToken cancellationToken)
    {
        object arguments = submission.Metainfo is { } metainfo
            ? new Dictionary<string, object>
            {
                ["metainfo"] = Convert.ToBase64String(metainfo), ["download-dir"] = submission.DownloadDirectory,
                ["labels"] = submission.Labels, ["paused"] = false
            }
            : new Dictionary<string, object>
            {
                ["filename"] = submission.MagnetUri ?? throw new ArgumentException("A submission needs metainfo or a magnet.", nameof(submission)),
                ["download-dir"] = submission.DownloadDirectory, ["labels"] = submission.Labels, ["paused"] = false
            };
        using var document = await CallAsync(connection, "torrent-add", arguments, cancellationToken, definite: false,
            rejectOnFailureResult: true).ConfigureAwait(false);
        TransmissionRpc.Success(document.RootElement, out var result);
        if (result.TryGetProperty("torrent-added", out var added) && SameHash(added, submission.InfoHash)) return SubmissionResult.Added;
        if (result.TryGetProperty("torrent-duplicate", out var duplicate) && SameHash(duplicate, submission.InfoHash))
            return SubmissionResult.Duplicate;
        // A success envelope naming another hash is not proof of anything; recovery decides by lookup.
        throw new DownloadClientUnavailableException("client_unconfirmed", "Transmission did not confirm the torrent it added.");
    }

    /// <inheritdoc />
    public async Task ApplySeedSettingsAsync(DownloadClientConnection connection, string infoHash, CancellationToken cancellationToken)
    {
        using var _ = await CallAsync(connection, "torrent-set",
            new Dictionary<string, object> { ["ids"] = new[] { infoHash }, ["seedRatioMode"] = Unlimited, ["seedIdleMode"] = Unlimited },
            cancellationToken, definite: false).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SetDownloadOrderAsync(DownloadClientConnection connection, string infoHash, IReadOnlyCollection<int> highFiles,
        IReadOnlyCollection<int> normalFiles, int? bandwidthPriority, bool moveTop, CancellationToken cancellationToken)
    {
        // Transmission reads an empty file list as every file, so a list is sent only when it names one.
        var arguments = new Dictionary<string, object> { ["ids"] = new[] { infoHash } };
        if (highFiles.Count > 0) arguments["priority-high"] = highFiles.Order().ToArray();
        if (normalFiles.Count > 0) arguments["priority-normal"] = normalFiles.Order().ToArray();
        if (bandwidthPriority is { } priority) arguments["bandwidthPriority"] = Math.Clamp(priority, -1, 1);
        if (arguments.Count > 1)
        {
            using var _ = await CallAsync(connection, "torrent-set", arguments, cancellationToken, definite: false).ConfigureAwait(false);
        }

        if (moveTop)
        {
            using var _ = await CallAsync(connection, "queue-move-top", new Dictionary<string, object> { ["ids"] = new[] { infoHash } },
                cancellationToken, definite: false).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task LeaveOutAsync(DownloadClientConnection connection, string infoHash, IReadOnlyCollection<int> fileIndexes, CancellationToken cancellationToken)
    {
        // Transmission reads an empty list as every file.
        ArgumentOutOfRangeException.ThrowIfZero(fileIndexes.Count);
        using var _ = await CallAsync(connection, "torrent-set",
            new Dictionary<string, object> { ["ids"] = new[] { infoHash }, ["files-unwanted"] = fileIndexes.Order().ToArray() }, cancellationToken, definite: false).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task RecheckAsync(DownloadClientConnection connection, string infoHash, CancellationToken cancellationToken)
    {
        using var _ = await CallAsync(connection, "torrent-verify", new Dictionary<string, object> { ["ids"] = new[] { infoHash } }, cancellationToken,
            definite: false).ConfigureAwait(false);
    }

    private static readonly string[] StatusFields =
    [
        "hashString", "name", "downloadDir", "labels", "percentDone", "sizeWhenDone", "leftUntilDone", "rateDownload", "eta",
        "status", "isFinished", "uploadRatio", "secondsSeeding", "seedRatioMode", "seedRatioLimit", "seedIdleMode",
        "seedIdleLimit", "error", "files", "fileStats", "bandwidthPriority", "queuePosition",
        "pieceSize", "pieceCount", "totalSize"
    ];

    /// <inheritdoc />
    public async Task<IReadOnlyList<ClientTorrentStatus>> GetStatusAsync(DownloadClientConnection connection,
        IReadOnlyCollection<string> infoHashes, CancellationToken cancellationToken)
        => infoHashes.Count == 0 ? [] : await ReadAsync(connection, infoHashes, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<IReadOnlyList<ClientTorrentStatus>> ListAsync(DownloadClientConnection connection, CancellationToken cancellationToken) =>
        ReadAsync(connection, null, cancellationToken);

    // Without hashes Transmission answers with every torrent it holds.
    private async Task<IReadOnlyList<ClientTorrentStatus>> ReadAsync(DownloadClientConnection connection, IReadOnlyCollection<string>? infoHashes,
        CancellationToken cancellationToken)
    {
        // The session decides a torrent's ratio goal in mode 0 and where an unfinished torrent's data lies, so it is read with
        // every status read (one small call; hard-coded audit, findings 1 and 2).
        TransmissionSessionSettings session;
        using (var sessionDocument = await CallAsync(connection, "session-get", new { fields = TransmissionSessionSettings.Fields },
                   cancellationToken, definite: false).ConfigureAwait(false))
        {
            TransmissionRpc.Success(sessionDocument.RootElement, out var sessionArguments);
            session = TransmissionSessionSettings.Parse(sessionArguments);
        }

        using var document = await CallAsync(connection, "torrent-get", infoHashes is null ? (object)new { fields = StatusFields } : new { ids = infoHashes.ToArray(), fields = StatusFields },
            cancellationToken, definite: false).ConfigureAwait(false);
        TransmissionRpc.Success(document.RootElement, out var arguments);
        if (!arguments.TryGetProperty("torrents", out var torrents) || torrents.ValueKind != JsonValueKind.Array)
            throw new DownloadClientUnavailableException("client_invalid_response", "Transmission returned an invalid torrent list.");
        var wanted = infoHashes?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new List<ClientTorrentStatus>();
        try
        {
            foreach (var torrent in torrents.EnumerateArray())
            {
                var hash = ReadString(torrent, "hashString")?.ToLowerInvariant();
                if (hash is null && wanted is null) throw new FormatException("A torrent has no hash.");
                if (hash is null || wanted?.Contains(hash) == false) continue;
                // Read to find out who uses a file: one whose files are not named uses it, for all that is known.
                if (wanted is null && (!torrent.TryGetProperty("files", out var named) || named.ValueKind != JsonValueKind.Array))
                    throw new FormatException("A torrent's files are not listed.");
                result.Add(ParseStatus(hash, torrent, session));
            }
        }
        catch (Exception error) when (error is InvalidOperationException or FormatException or KeyNotFoundException)
        {
            // A torrent the plugin cannot read is unknown, never absent.
            throw new DownloadClientUnavailableException("client_invalid_response", "Transmission returned an unreadable torrent.");
        }

        return result;
    }

    /// <inheritdoc />
    public async Task RemoveAsync(DownloadClientConnection connection, string infoHash, bool deleteData,
        CancellationToken cancellationToken)
    {
        using var _ = await CallAsync(connection, "torrent-remove",
            new Dictionary<string, object> { ["ids"] = new[] { infoHash }, ["delete-local-data"] = deleteData },
            cancellationToken, definite: false).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads one torrent. Transmission reports ratio goals per torrent (mode 1) or through the session (mode 0); Phase 4
    /// sets both to unlimited (mode 2), so a finite limit here means someone changed it in the client. The session's own
    /// reading (<see cref="TransmissionSessionSettings"/>) is the seed reader's, so retention and the seed release agree.
    /// </summary>
    private static ClientTorrentStatus ParseStatus(string hash, JsonElement torrent, TransmissionSessionSettings session)
    {
        var files = torrent.TryGetProperty("files", out var fileArray) && fileArray.ValueKind == JsonValueKind.Array
            ? fileArray.EnumerateArray().ToArray() : [];
        var stats = torrent.TryGetProperty("fileStats", out var statArray) && statArray.ValueKind == JsonValueKind.Array
            ? statArray.EnumerateArray().ToArray() : [];
        var parsedFiles = files.Select((file, index) => new ClientTorrentFile(
            (ReadString(file, "name") ?? throw new FormatException("A torrent file has no name.")).Replace('\\', '/'),
            ReadLong(file, "length") ?? 0, ReadLong(file, "bytesCompleted") ?? 0,
            index >= stats.Length || !stats[index].TryGetProperty("wanted", out var flag) || flag.ValueKind != JsonValueKind.False,
            index < stats.Length && ReadLong(stats[index], "priority") is { } priority ? (int)Math.Clamp(priority, -1, 1) : 0))
            .ToArray();
        var ratioMode = ReadLong(torrent, "seedRatioMode");
        var idleMode = ReadLong(torrent, "seedIdleMode");
        var eta = ReadLong(torrent, "eta");
        var labels = torrent.TryGetProperty("labels", out var labelValues) && labelValues.ValueKind == JsonValueKind.Array
            ? labelValues.EnumerateArray().Select(label => label.GetString()).OfType<string>().ToArray()
            : [];
        return new ClientTorrentStatus(hash, ReadString(torrent, "name") ?? string.Empty, ReadString(torrent, "downloadDir"), labels,
            ReadDouble(torrent, "percentDone") ?? 0, ReadLong(torrent, "sizeWhenDone") ?? 0, ReadLong(torrent, "leftUntilDone") ?? 0,
            ReadLong(torrent, "rateDownload") ?? 0, eta is >= 0 ? eta : null, StatusName(ReadLong(torrent, "status")),
            torrent.TryGetProperty("isFinished", out var finished) && finished.ValueKind == JsonValueKind.True,
            Math.Max(0, ReadDouble(torrent, "uploadRatio") ?? 0), ReadLong(torrent, "secondsSeeding") ?? 0,
            session.RatioGoal(ratioMode, ReadDouble(torrent, "seedRatioLimit")),
            session.IdleGoalMinutes(idleMode, ReadLong(torrent, "seedIdleLimit")) is { } idle ? idle * 60 : null,
            ReadLong(torrent, "error") is > 0, parsedFiles, (int)Math.Clamp(ReadLong(torrent, "bandwidthPriority") ?? 0, -1, 1),
            ReadLong(torrent, "queuePosition") is { } position ? (int)Math.Clamp(position, 0, int.MaxValue) : null,
            session.IncompleteDirectory, session.RenamePartialFiles,
            // Files share the piece they meet in. Only a size that accounts for the listed files, end to end, says where the pieces begin.
            ReadLong(torrent, "pieceSize") is > 0 and var piece && ReadLong(torrent, "totalSize") is > 0 and var total && parsedFiles.Sum(file => file.Length) == total &&
                ReadLong(torrent, "pieceCount") == (total + piece - 1) / piece ? piece : null);
    }

    private static string StatusName(long? status) => status switch
    {
        0 => "stopped",
        1 => "check_wait",
        2 => "checking",
        3 => "download_wait",
        4 => "downloading",
        5 => "seed_wait",
        6 => "seeding",
        _ => "unknown"
    };

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? ReadLong(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : element.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Number ? (long)value.GetDouble() : null;

    private static double? ReadDouble(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;

    private static bool SameHash(JsonElement torrent, string infoHash) =>
        torrent.ValueKind == JsonValueKind.Object && torrent.TryGetProperty("hashString", out var hash) &&
        string.Equals(hash.GetString(), infoHash, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Calls one method. Refused connections and refused credentials prove nothing was processed; every other
    /// transport failure leaves the outcome unknown.
    /// </summary>
    private async Task<JsonDocument> CallAsync(DownloadClientConnection connection, string method, object arguments,
        CancellationToken cancellationToken, bool definite, bool rejectOnFailureResult = false)
    {
        using var client = clients.CreateClient(NamedClient.Default);
        HttpResponseMessage response;
        try
        {
            response = await TransmissionRpc.SendAsync(client, connection.Endpoint, method, arguments, connection.Username,
                connection.Password, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.ConnectionError)
        {
            logger.LogWarning("Transmission at {Host} refused the connection", connection.Endpoint.Host);
            throw new DownloadClientRejectedException("client_unreachable", "Transmission could not be reached.");
        }
        catch (HttpRequestException error) when (definite)
        {
            logger.LogWarning("Transmission at {Host} failed: {Error}", connection.Endpoint.Host, error.HttpRequestError);
            throw new DownloadClientRejectedException("client_unreachable", "Transmission could not be reached.");
        }
        catch (HttpRequestException error)
        {
            logger.LogWarning("Transmission at {Host} failed mid-request: {Error}", connection.Endpoint.Host, error.HttpRequestError);
            throw new DownloadClientUnavailableException("client_unreachable", "Transmission stopped answering.");
        }

        using (response)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new DownloadClientRejectedException("client_auth_failed", "Transmission rejected its credentials.");
            if (response.StatusCode == HttpStatusCode.Conflict)
                throw new DownloadClientRejectedException("client_session_rejected", "Transmission did not accept its session id.");
            if (!response.IsSuccessStatusCode)
            {
                if (definite)
                    throw new DownloadClientRejectedException("client_error", $"Transmission answered HTTP {(int)response.StatusCode}.");
                throw new DownloadClientUnavailableException("client_error", $"Transmission answered HTTP {(int)response.StatusCode}.");
            }

            JsonDocument document;
            try
            {
                document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                throw new DownloadClientUnavailableException("client_invalid_response", "Transmission returned invalid JSON.");
            }

            if (TransmissionRpc.Success(document.RootElement, out _)) return document;
            document.Dispose();
            // A non-success result is Transmission's own answer that it did not do the work.
            if (definite || rejectOnFailureResult)
                throw new DownloadClientRejectedException("client_rejected", "Transmission refused the request.");
            throw new DownloadClientUnavailableException("client_invalid_response", "Transmission refused the request.");
        }
    }
}

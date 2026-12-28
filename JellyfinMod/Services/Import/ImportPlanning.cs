using Emby.Naming.Common;
using Emby.Naming.Video;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using JellyfinMod.Data;
using JellyfinMod.Services.Acquisition;

namespace JellyfinMod.Services.Import;

/// <summary>Maps a path as the download client reports it to the same path as this server sees it (P5.I2).</summary>
public static class ImportPaths
{
    /// <summary>
    /// Applies the longest matching explicit mapping, then the client's own verified download-folder pair. Returns null when
    /// nothing maps the path, which blocks the import as <c>path_unmapped</c>.
    /// </summary>
    public static string? Map(string clientPath, IEnumerable<DownloadClientPathMapping> mappings, AcquisitionDownloadClient client) =>
        Resolve(clientPath, mappings, client, out var local) == PathMapOutcome.Mapped ? local : null;

    /// <summary>
    /// Resolves a client path through the longest matching explicit mapping, then the client's own verified download-folder
    /// pair, and says whether a verified prefix matched, an unverified prefix was the best match, or nothing matched.
    /// </summary>
    public static PathMapOutcome Resolve(string clientPath, IEnumerable<DownloadClientPathMapping> mappings,
        AcquisitionDownloadClient client, out string? localPath)
    {
        localPath = null;
        var normalized = Normalize(clientPath);
        if (normalized is null) return PathMapOutcome.Unmatched;
        // An unverified mapping is kept on the client but never used: when it is the best match, the import blocks as
        // path_unmapped instead of falling back to a shorter prefix that would point somewhere else.
        var pairs = mappings
            .Select(mapping => (Client: Normalize(mapping.ClientPathPrefix), Local: Normalize(mapping.LocalPathPrefix),
                Verified: mapping.VerifiedAt is not null, Order: mapping.Order))
            .Append((Client: Normalize(client.DownloadDirectory), Local: Normalize(client.LocalDirectory), Verified: true,
                Order: int.MaxValue))
            .Where(pair => pair.Client is not null && pair.Local is not null)
            .OrderByDescending(pair => pair.Client!.Length).ThenBy(pair => pair.Order);
        foreach (var (prefix, local, verified, _) in pairs)
        {
            if (!Within(prefix!, normalized)) continue;
            if (!verified) return PathMapOutcome.Unverified;
            var relative = normalized.Length == prefix!.Length ? string.Empty : normalized[(prefix.Length + (prefix == "/" ? 0 : 1))..];
            localPath = relative.Length == 0 ? local : local!.TrimEnd('/') + "/" + relative;
            return PathMapOutcome.Mapped;
        }

        return PathMapOutcome.Unmatched;
    }

    /// <summary>Normalizes an absolute path: forward slashes, no trailing slash, no <c>..</c> segment.</summary>
    public static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var value = path.Trim().Replace('\\', '/');
        if (!value.StartsWith('/') || value.Contains('\0', StringComparison.Ordinal)) return null;
        var segments = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(segment => segment is "." or "..")) return null;
        return "/" + string.Join('/', segments);
    }

    /// <summary>
    /// The files a client's remove-with-data would delete, as this server sees them: each torrent file at every place the client
    /// can keep its data (its download directory, or the incomplete directory while unfinished, under its own or its partial
    /// name), mapped and resolved through every symbolic link. The final path is always listed; another place only when
    /// something is there. Null, which must refuse the deletion, when a place cannot be mapped or resolved, or when a file
    /// the client holds bytes of is found nowhere (whole-review P1 5 and P1 9; hard-coded audit, finding 1). A place this server
    /// cannot map refuses even when a file of the same name lies at a mapped one (Astra re-review, P1 1): that file need not be
    /// the client's, whose data may be in the unmapped place, unchecked. When the client is to delete the data
    /// (<paramref name="deleting"/>), every place must map, a finished torrent's too: Transmission reports a torrent complete before
    /// it has moved its files out of the incomplete folder, and its answers name no place the data is in now, so completion proves
    /// nothing about where the data is (Astra re-review 3, P1 1). A read that deletes nothing (the seed release, a removal that keeps
    /// the files) still takes a finished torrent with no client error as past its incomplete folder. A file has one place, so one found in two
    /// of them is not known to be the client's in both, and nothing may be deleted (Codex review 2026-12-23, fourth round, P1 1).
    /// </summary>
    public static IReadOnlyList<TorrentDataPath>? ResolveTorrentData(ClientTorrentStatus torrent, IEnumerable<DownloadClientPathMapping> mappings,
        AcquisitionDownloadClient client, UnixFileInspector files, bool deleting)
    {
        var mappingList = mappings as IReadOnlyCollection<DownloadClientPathMapping> ?? mappings.ToArray();
        var result = new List<TorrentDataPath>(torrent.Files.Count);
        var settled = !deleting && torrent.Complete && !torrent.HasClientError;
        foreach (var file in torrent.Files)
        {
            var depth = file.Name.Split('/', StringSplitOptions.RemoveEmptyEntries).Length;
            string? held = null;
            var unmapped = false;
            var locations = torrent.DataLocations(file);
            for (var index = 0; index < locations.Count; index++)
            {
                var localPath = Normalize(locations[index]) is { } clientPath ? Map(clientPath, mappingList, client) : null;
                if (localPath is null)
                {
                    // The final path must map, and so must every other place the data can be, unless nothing is deleted and the
                    // torrent is past its incomplete folder.
                    if (index == 0 || !settled) return null;
                    unmapped = true;
                    continue;
                }

                var presence = files.Probe(localPath);
                if (presence == PathPresence.Unknown) return null;
                if (index > 0 && presence == PathPresence.Absent) continue;
                if (!files.TryResolveForDeletion(localPath, out var resolved)) return null;
                result.Add(new TorrentDataPath(resolved, depth));
                if (presence != PathPresence.Present) continue;
                if (deleting && held is not null && held != resolved) return null;
                held = resolved;
            }

            // A file the client holds data of, or one that may lie in a place this server cannot see, is not where any checked
            // path says: its real location is unknown, so nothing may be deleted.
            if (held is null && (file.BytesCompleted > 0 || unmapped)) return null;
        }

        return result;
    }

    /// <summary>
    /// The version of a client's mappings: every save replaces the rows with new identities, so any save that leaves a
    /// mapping, even of the same prefixes, changes it. Two empty sets have the same version; an edit started from an empty
    /// set and saved over another empty one overwrites nothing (Codex delta review 6, P2).
    /// </summary>
    public static string MappingsVersion(IEnumerable<JellyfinMod.Data.DownloadClientPathMapping> mappings) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('\n',
            mappings.OrderBy(mapping => mapping.Order).Select(mapping =>
                $"{mapping.Id:N}|{mapping.Order}|{mapping.ClientPathPrefix}|{mapping.LocalPathPrefix}")))))[..16];

    /// <summary>A torrent file's path as the client reports it: its download directory and its name, normalized.</summary>
    public static string? ClientPath(ClientTorrentStatus torrent, ClientTorrentFile file) =>
        Normalize((torrent.DownloadDirectory ?? string.Empty).TrimEnd('/') + "/" + file.Name);

    /// <summary>The index, in the client's file order, of the torrent's file at <paramref name="clientPath"/>, or -1.</summary>
    public static int FileIndex(ClientTorrentStatus torrent, string? clientPath)
    {
        if (clientPath is null) return -1;
        for (var index = 0; index < torrent.Files.Count; index++)
            if (string.Equals(ClientPath(torrent, torrent.Files[index]), clientPath, StringComparison.Ordinal)) return index;
        return -1;
    }

    /// <summary>Returns true when <paramref name="path"/> equals or lies below <paramref name="prefix"/>.</summary>
    public static bool Within(string prefix, string path) =>
        prefix == "/" || path == prefix || path.StartsWith(prefix + "/", StringComparison.Ordinal);
}

/// <summary>One place a torrent file's data lies, and how many path segments the file's own name has below its folder.</summary>
/// <param name="Path">The canonical local path.</param>
/// <param name="Depth">The number of segments of the torrent file's name, which taken off the path leave its folder.</param>
public sealed record TorrentDataPath(string Path, int Depth);

/// <summary>How a client path resolved against a client's path mappings.</summary>
public enum PathMapOutcome
{
    /// <summary>No mapping prefix covers the path.</summary>
    Unmatched,

    /// <summary>A verified prefix mapped the path to a local one.</summary>
    Mapped,

    /// <summary>The best matching prefix is unverified, so the path must not be used.</summary>
    Unverified
}

/// <summary>The file chosen from a completed torrent, or why none could be chosen.</summary>
public sealed record ImportFileChoice(ClientTorrentFile? File, string? Reason, string? Detail);

/// <summary>
/// A pack's files mapped to the episodes it claimed (season and series packs, 2026-10-08), the files no claimed episode takes
/// with why, or why nothing could be mapped at all.
/// </summary>
public sealed record PackMapping(IReadOnlyDictionary<(int Season, int Episode), ClientTorrentFile> Files,
    IReadOnlyList<(string Name, string Reason)> Skipped, string? Reason, string? Detail)
{
    /// <summary>The sentence for a skip reason.</summary>
    public static string Describe(string reason) => reason switch
    {
        "special" => "specials are never imported from a pack.",
        "other_season" => "it belongs to a season the pack was not grabbed for.",
        "not_claimed" => "its episode was not grabbed from this pack.",
        "multi_episode" => "it holds several episodes in one file.",
        "unnumbered" => "no season and episode number could be read from its name.",
        "duplicate" => "another file of the pack is the same episode.",
        "sample" => "it is a sample of the episode, not the episode.",
        _ => "it could not be matched to an episode."
    };
}

/// <summary>Chooses the one file of a torrent that is the title (P5.I1 defaults table).</summary>
public static partial class ImportFileSelector
{
    private static HashSet<string> Extensions(string videoExtensions) =>
        videoExtensions.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(extension => extension.TrimStart('.').ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);

    /// <summary>Whether a file is a video by its name: one imports take, or one they would by default, whatever they are set to.</summary>
    public static bool IsVideo(string path, string videoExtensions) =>
        Extensions(videoExtensions).Concat(Extensions(ImportDefaults.VideoExtensions)).Contains(Extension(path));

    /// <summary>
    /// Exactly one allow-listed video file of at least 90 % of the largest such file, excluding samples, trailers and
    /// extras. An episode's file must also parse to the grabbed season and episode.
    /// </summary>
    public static ImportFileChoice Choose(ClientTorrentStatus torrent, string videoExtensions, Episode? episode)
    {
        var allowed = Extensions(videoExtensions);
        var wanted = torrent.Files.Where(file => file.Wanted).ToArray();
        var videos = wanted.Where(file => allowed.Contains(Extension(file.Name)) && !IsExtra(file.Name, torrent.Name)).ToArray();
        if (videos.Length == 0)
        {
            return wanted.Any(file => ImportDefaults.ArchiveExtensions.Contains(Extension(file.Name)) || RarPartPattern().IsMatch(file.Name))
                ? new(null, ImportReasons.ArchiveUnsupported, "The release is packed in an archive; archives are never extracted.")
                : new(null, ImportReasons.NoVideoFile, "The torrent holds no allow-listed video file.");
        }

        var largest = videos.Max(file => file.Length);
        var candidates = videos.Where(file => file.Length >= largest * 0.9).ToArray();
        if (candidates.Length != 1)
            return new(null, ImportReasons.AmbiguousFiles, $"{candidates.Length} files could be the title.");
        var chosen = candidates[0];
        if (episode is not null && !MatchesEpisode(chosen.Name, episode))
            return new(null, ImportReasons.EpisodeMismatch,
                $"The file is not numbered S{episode.SeasonNumber:00}E{episode.EpisodeNumber:00}.");
        return new(chosen, null, null);
    }

    /// <summary>
    /// Maps a completed pack's video files to the episodes it claimed by their names, and a season folder when the file name
    /// carries only an episode number. Each file's episode is read first (hard-coded audit, findings 6 and 7): a file numbered
    /// as a claimed episode is that episode's candidate whatever its size, and an extras word in its name
    /// (<c>S02E04.The.Trailer</c>) makes it an extra only when it is also small (under a tenth of the pack's largest video), as a
    /// sample is; an extras folder always does. Within one episode, a file under a tenth of another is that episode's sample and
    /// is dropped; two files of comparable size are two versions the pack does not explain, so both are skipped as duplicates.
    /// Files that are not a claimed episode are ignored silently when they are extras or under a tenth of the largest video;
    /// specials, other seasons, unclaimed episodes, multi-episode and unnumbered files are skipped and named.
    /// </summary>
    public static PackMapping MapPack(ClientTorrentStatus torrent, string videoExtensions, IReadOnlySet<(int Season, int Episode)> claimed)
    {
        var allowed = Extensions(videoExtensions);
        var wanted = torrent.Files.Where(file => file.Wanted).ToArray();
        var videos = wanted.Where(file => allowed.Contains(Extension(file.Name)) && !InExtrasFolder(file.Name, torrent.Name)).ToArray();
        if (videos.Length == 0)
        {
            var archive = wanted.Any(file => ImportDefaults.ArchiveExtensions.Contains(Extension(file.Name)) || RarPartPattern().IsMatch(file.Name));
            return new(new Dictionary<(int, int), ClientTorrentFile>(), [],
                archive ? ImportReasons.ArchiveUnsupported : ImportReasons.NoVideoFile,
                archive ? "The release is packed in an archive; archives are never extracted." : "The torrent holds no allow-listed video file.");
        }

        var floor = videos.Max(file => file.Length) / 10;
        var claimedSeasons = claimed.Select(item => item.Season).ToHashSet();
        var candidates = new Dictionary<(int, int), List<ClientTorrentFile>>();
        var skipped = new List<(string, string)>();
        foreach (var file in videos.OrderByDescending(file => file.Length))
        {
            var (season, episodes, sampleMark) = Numbering(file.Name);
            string? reason = season is null || episodes.Count == 0 ? "unnumbered"
                : season == 0 ? "special"
                : episodes.Count > 1 ? "multi_episode"
                : !claimedSeasons.Contains(season.Value) ? "other_season"
                : !claimed.Contains((season.Value, episodes[0])) ? "not_claimed"
                : null;
            // A file named a sample by its structure (S01E03.sample.mkv, …-sample.mkv, S01E03.1080p.sample-GRP.mkv, Season 01/E03
            // [sample].mkv) is never the episode, whatever its size (Astra re-reviews, P1 2): with the full file missing, a large
            // sample would stand in for it. One a claimed episode's numbering names, and too large to pass unnoticed, is named as
            // skipped. The mark is read from the same parse as the numbering.
            var sample = sampleMark || JellyfinSample(file.Name);
            if (reason is null && !sample && !(file.Length < floor && IsExtra(file.Name, torrent.Name)))
            {
                if (!candidates.TryGetValue((season!.Value, episodes[0]), out var list)) candidates[(season.Value, episodes[0])] = list = [];
                list.Add(file);
            }
            else if (reason is null && sample && file.Length >= floor) skipped.Add((file.Name, "sample"));
            // An extra by its name, or a small file, that is no claimed episode is not worth naming.
            else if (reason is not null && file.Length >= floor && !IsExtra(file.Name, torrent.Name)) skipped.Add((file.Name, reason));
        }

        var files = new Dictionary<(int, int), ClientTorrentFile>();
        foreach (var (key, list) in candidates)
        {
            // Largest first: the episode's own samples (under a tenth of the largest) drop out; what is left must be one file.
            var kept = list.Where(file => file.Length >= list[0].Length / 10).ToList();
            if (kept.Count == 1) files[key] = kept[0];
            else foreach (var file in kept) skipped.Add((file.Name, "duplicate"));
        }

        return new(files, skipped, null, null);
    }

    /// <summary>
    /// A file's season and episodes: from its own name, else from a folder's; a name with only an episode number
    /// (<c>E03</c>, <c>Episode 3</c>, <c>03 - Title</c>) takes its season from the nearest season folder. <c>Sample</c> says
    /// whether the name marks the file a sample after that numbering (<see cref="ReleaseParser.MarksSample"/>), read from the
    /// same parse, so every file is parsed once (Astra re-review 4, P1 1 and P3 5).
    /// </summary>
    internal static (int? Season, IReadOnlyList<int> Episodes, bool Sample) Numbering(string name)
    {
        var segments = name.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stem = Path.GetFileNameWithoutExtension(segments[^1]);
        var own = ReleaseParser.Parse(stem);
        // A name whose numbering cannot be read as one season's episodes (S01E01-S02E03) stays unresolved: its season with no
        // episode, never a folder's guess (hard-coded audit, finding 4).
        if (own.SeasonNumber is not null && (own.EpisodeNumbers.Count > 0 || !own.SeasonPack))
            return (own.SeasonNumber, own.EpisodeNumbers, own.SampleTagged);
        int? folderSeason = null;
        for (var index = segments.Length - 2; index >= 0 && folderSeason is null; index--)
        {
            var folder = ReleaseParser.Parse(segments[index]);
            if (folder.SeasonNumber is not null && folder.SeasonLast is null) folderSeason = folder.SeasonNumber;
        }

        if (folderSeason is null) return (null, [], own.SampleTagged);
        var bare = BareEpisodePattern().Match(stem);
        if (!bare.Success) return (null, [], own.SampleTagged);
        List<int> episodes = [int.Parse(bare.Groups["episode"].Value, System.Globalization.CultureInfo.InvariantCulture)];
        // Every number right after the first (E01E02, E01E02E03, E01-E02-E03, E01-02, 01-02, 01 & 02) makes a multi-episode
        // file, never the first episode alone: it is skipped as several episodes, like S01E01E02 (Codex review of the pack
        // plugin, finding 6; re-review, finding 4: three or more). A quality or a title after the number ("E01 - 720p",
        // "03 - Title") is not another episode.
        var rest = stem[(bare.Index + bare.Length)..];
        for (var more = BareEpisodeContinuation().Match(rest); more.Success; more = BareEpisodeContinuation().Match(rest))
        {
            episodes.Add(int.Parse(more.Groups["episode"].Value, System.Globalization.CultureInfo.InvariantCulture));
            rest = rest[more.Length..];
        }

        // The parser does not see a bare number, so the mark is read after it here: E03 [sample], 03 (sample).
        return (folderSeason, episodes, own.SampleTagged || ReleaseParser.MarksSample(rest));
    }

    /// <summary>Returns the lower-case extension without its dot.</summary>
    public static string Extension(string name)
    {
        var extension = Path.GetExtension(name);
        return extension.Length > 1 ? extension[1..].ToLowerInvariant() : string.Empty;
    }

    /// <summary>
    /// A file is an extra when a folder below the torrent root is an extras folder, or when its own name carries an extras
    /// word that the release title itself does not (so "Sample Movie" is not mistaken for a sample).
    /// </summary>
    private static bool IsExtra(string name, string torrentName)
    {
        if (InExtrasFolder(name, torrentName)) return true;
        var segments = name.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var file = Path.GetFileNameWithoutExtension(segments[^1]);
        return ExtraPattern().Matches(file).Any(match => !ExtraPattern().Matches(torrentName)
            .Any(title => string.Equals(title.Groups[2].Value, match.Groups[2].Value, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Whether a file's name calls it a sample: by Jellyfin's own extras rules (a <c>sample</c> name, or a <c>.sample</c>,
    /// <c>-sample</c> or <c>_sample</c> ending), or by a mark after its numbering that only a tag can be, which Jellyfin 12.4 does
    /// not read (<see cref="ReleaseParser.MarksSample"/>: <c>S01E03 [sample]</c>, <c>S01E03.1080p.sample-GRP</c>, and under a
    /// season folder <c>E03 [sample]</c>; Astra re-reviews 3 and 4). A word of the series' or the episode's title
    /// (<c>Sample.Show.S01E03</c>, <c>S01E03.The.Sample-720p</c>) is not one. The path's season folder counts as the pack's
    /// mapping reads it; a sample folder is <see cref="InExtrasFolder"/>'s, which knows the torrent's root.
    /// </summary>
    public static bool IsSample(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var path = name.Replace('\\', '/');
        return JellyfinSample(path) || Numbering(path).Sample;
    }

    /// <summary>Whether Jellyfin's own extras rules read the file's name as a sample.</summary>
    private static bool JellyfinSample(string name) =>
        ExtraRuleResolver.GetExtraInfo(Path.GetFileName(name), ImportNaming.JellyfinNaming, null).ExtraType == MediaBrowser.Model.Entities.ExtraType.Sample;

    /// <summary>An extra by where it is: below an extras folder of the torrent, whatever its name.</summary>
    private static bool InExtrasFolder(string name, string torrentName)
    {
        var segments = name.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length > 2 && segments[1..^1].Any(segment => ExtraFolderPattern().IsMatch(segment))) return true;
        return segments.Length == 2 && ExtraFolderPattern().IsMatch(segments[0]) && segments[0] != torrentName;
    }

    private static bool MatchesEpisode(string name, Episode episode)
    {
        // The file name decides, with a season folder when the name has only an episode number (Season 02/03 - Title.mkv), as a
        // pack's files are read (hard-coded audit, finding 30); other folders are consulted only when the file name carries no
        // numbering at all.
        var (season, episodes, _) = Numbering(name);
        if (season is not null)
            return season == episode.SeasonNumber && episodes.Count == 1 && episodes[0] == episode.EpisodeNumber;
        var segments = name.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var index = segments.Length - 1; index >= 0; index--)
        {
            var parsed = ReleaseParser.Parse(index == segments.Length - 1 ? Path.GetFileNameWithoutExtension(segments[index]) : segments[index]);
            if (parsed.SeasonNumber is null || parsed.EpisodeNumbers.Count == 0) continue;
            return parsed.SeasonNumber == episode.SeasonNumber && parsed.EpisodeNumbers.Count == 1 &&
                parsed.EpisodeNumbers[0] == episode.EpisodeNumber;
        }

        return false;
    }

    [GeneratedRegex(@"(^|[\s._\-\[\(])(sample|trailer|extras?|featurette|behind[\s._\-]?the[\s._\-]?scenes)([\s._\-\]\)]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex ExtraPattern();

    [GeneratedRegex(@"^(samples?|trailers?|extras?|featurettes?|behind the scenes|deleted scenes)$", RegexOptions.IgnoreCase)]
    private static partial Regex ExtraFolderPattern();

    [GeneratedRegex(@"\.r\d{2}$", RegexOptions.IgnoreCase)]
    private static partial Regex RarPartPattern();

    [GeneratedRegex(@"^(?:.*?[\s._\-])??(?:E|Ep|Episode)[\s._\-]?(?<episode>\d{1,4})(?![0-9])|^(?<episode>\d{1,4})(?=[\s._\-]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex BareEpisodePattern();

    [GeneratedRegex(@"^(?:[\s._]*[-&+~][\s._]*(?:E|Ep|Episode)?[\s._]?|[\s._]*(?:E|Ep|Episode)[\s._]?)(?<episode>\d{1,4})(?=[\s._\-\[(]|$|(?:E|Ep|Episode)[\s._]?\d)", RegexOptions.IgnoreCase)]
    private static partial Regex BareEpisodeContinuation();
}

/// <summary>Jellyfin-compatible names for imported files (P5.I1 defaults table).</summary>
public static partial class ImportNaming
{
    // A budget in UTF-8 bytes, the unit of the filesystem's 255-byte name limit, leaving room for what a file name adds to a
    // folder or series name (" S01E01 - label.ext"); hard-coded audit, finding 32.
    private const int MaxNameBytes = 180;
    internal static readonly NamingOptions JellyfinNaming = new();

    /// <summary>The folder name of a new movie or series folder: <c>Title (Year) [tmdbid-N]</c>.</summary>
    public static string TitleFolder(string title, int? year, int tmdbId)
    {
        var name = Sanitize(title);
        if (name.Length == 0) name = "Untitled";
        var tag = " [tmdbid-" + tmdbId.ToString(CultureInfo.InvariantCulture) + "]";
        // A title that is already such a folder name (an entry made from a library folder before Jellyfin named it) is used
        // as it is, not tagged twice (2026-10-24).
        // The tag is the folder's identity, so it is kept whole and only the title before it is shortened.
        var budget = MaxNameBytes - Encoding.UTF8.GetByteCount(tag);
        if (name.EndsWith(tag, StringComparison.Ordinal)) return Trim(name[..^tag.Length], budget) + tag;
        if (year is { } value) name += " (" + value.ToString(CultureInfo.InvariantCulture) + ")";
        return Trim(name, budget) + tag;
    }

    /// <summary>
    /// A title without what a library folder name adds to it: provider tags such as <c>[tmdbid-603]</c>,
    /// <c>[imdbid-tt0133093]</c> or <c>{tmdb-603}</c>, then a trailing <c>(1999)</c> unless <paramref name="keepYear"/>.
    /// Jellyfin names a title after its folder until it reads the metadata (2026-10-26). A provider tag is the only sign of a
    /// folder name: a title without one, such as <c>Dune (2021)</c>, is returned as it is.
    /// </summary>
    public static string TitleOf(string title, bool keepYear = false)
    {
        if (!FolderTagPattern().IsMatch(title)) return title;
        var untagged = FolderTagPattern().Replace(title, string.Empty).Trim();
        var clean = keepYear ? untagged : TrailingYearPattern().Replace(untagged, string.Empty).Trim();
        return clean.Length == 0 ? title : clean;
    }

    /// <summary>
    /// The trailing year of a folder-named title (<c>Dune (1984) [tmdbid-841]</c> gives 1984), or null when the title carries
    /// no provider tag or no year. It stands in for the entry's year until Jellyfin reads the metadata (2026-10-26).
    /// </summary>
    public static int? FolderYearOf(string title)
    {
        if (!FolderTagPattern().IsMatch(title)) return null;
        var match = TrailingYearPattern().Match(FolderTagPattern().Replace(title, string.Empty).Trim());
        return match.Success ? int.Parse(match.Value.Trim()[1..5], CultureInfo.InvariantCulture) : null;
    }

    /// <summary>
    /// A movie file inside <paramref name="folderName"/>. Jellyfin groups versions only when every file name starts with
    /// the folder name character for character, followed by <c> - Label</c>.
    /// </summary>
    public static string MovieFile(string folderName, string label, string extension) =>
        folderName + " - " + Sanitize(label) + "." + extension;

    /// <summary>
    /// An episode file: <c>Series (Year) SNNENN.ext</c>. A version label is added only for an explicit additional version
    /// (P6.M6), which stays off until the host is shown to group episode versions.
    /// </summary>
    public static string EpisodeFile(string seriesFolderName, int season, int episode, string extension, string? label = null) =>
        Trim(StripProviderTag(seriesFolderName)) + " " +
        string.Create(CultureInfo.InvariantCulture, $"S{season:00}E{episode:00}") +
        (label is null ? string.Empty : " - " + Sanitize(label)) + "." + extension;

    /// <summary>
    /// The first video directly in <paramref name="folder"/> that stops Jellyfin 12 from grouping the folder's videos as
    /// versions of one movie, or null when a new <c>Folder - Label</c> file would be grouped with them (v12.0
    /// <c>VideoListResolver.IsEligibleForMultiVersion</c>): every name must start with the folder name, followed by nothing,
    /// a <c>-</c>, <c>_</c> or <c>.</c>, or a bracketed label. What is a video and what is an extra (<c>-trailer</c> and the
    /// like, which do not take part) is Jellyfin's own naming code's answer (hard-coded audit, finding 31). This is stricter
    /// than Jellyfin, which also strips release words first, so it can only refuse a case Jellyfin would group.
    /// </summary>
    public static string? NonGroupingVideo(string folder, string folderName)
    {
        try
        {
            if (!Directory.Exists(folder)) return null;
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (!VideoResolver.IsVideoFile(file, JellyfinNaming) || ExtraRuleResolver.GetExtraInfo(file, JellyfinNaming, null).ExtraType is not null)
                    continue;
                if (!name.StartsWith(folderName, StringComparison.OrdinalIgnoreCase)) return Path.GetFileName(file);
                var rest = name[folderName.Length..].Trim();
                if (rest.Length == 0 || rest[0] is '-' or '_' or '.' || rest[0] == '[' && rest.Contains(']', StringComparison.Ordinal))
                    continue;
                return Path.GetFileName(file);
            }

            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // An unreadable folder cannot be shown to group; nothing is linked into it.
            return Path.GetFileName(folder);
        }
    }

    /// <summary>Whether a held episode file's own name reads as exactly this season and episode (one episode, not a range).</summary>
    public static bool IsSingleEpisodeFile(string path, int season, int episode)
    {
        // The file's own name, or its season folder with a name that has only the episode number (hard-coded audit, finding 30).
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var (parsedSeason, episodes, _) = ImportFileSelector.Numbering(string.Join('/', segments.TakeLast(2)));
        return parsedSeason == season && episodes.Count == 1 && episodes[0] == episode;
    }

    /// <summary>The season folder name.</summary>
    public static string SeasonFolder(int season) =>
        season == 0 ? "Specials" : string.Create(CultureInfo.InvariantCulture, $"Season {season:00}");

    /// <summary>
    /// The version label: <c>resolution source</c>, else resolution, else release group, else <c>v1</c>.
    /// </summary>
    public static string VersionLabel(ParsedRelease? parsed)
    {
        var resolution = parsed?.Resolution;
        var source = parsed?.Source switch
        {
            "bluray" => "BluRay",
            "webdl" => "WEB-DL",
            "webrip" => "WEBRip",
            "hdtv" => "HDTV",
            "dvd" => "DVD",
            "remux" => "Remux",
            _ => null
        };
        if (resolution is not null && source is not null) return resolution + " " + source;
        if (resolution is not null) return resolution;
        if (!string.IsNullOrWhiteSpace(parsed?.Group) && Sanitize(parsed.Group).Length > 0) return Sanitize(parsed.Group);
        return "v1";
    }

    /// <summary>
    /// A version label that names no resolution, for another version that must not become Jellyfin's main one: Jellyfin 12 puts
    /// a file whose name matches <c>[0-9]{3,}[ip]</c> ahead of one without (v12.0 <c>VideoListResolver</c>). The source, else
    /// the release group, else <c>Version</c> (user, 2026-10-09).
    /// </summary>
    public static string UnrankedVersionLabel(ParsedRelease? parsed)
    {
        var label = VersionLabel(parsed);
        if (parsed?.Resolution is { } resolution && label.StartsWith(resolution, StringComparison.Ordinal))
            label = label[resolution.Length..].Trim();
        if (label.Length == 0 || label == "v1" || ResolutionTokenPattern().IsMatch(label))
            label = !string.IsNullOrWhiteSpace(parsed?.Group) && Sanitize(parsed.Group) is { Length: > 0 } group &&
                !ResolutionTokenPattern().IsMatch(group) ? group : "Version";
        return label;
    }

    /// <summary>
    /// The stems a lower version may be named after, so that it sorts right after the main file it goes beside: the main file's
    /// own name when it names no resolution. Otherwise that name with Jellyfin's resolution tokens (<c>720p</c>) and the
    /// plugin's own aliases (<c>4K</c>, <c>UHD</c>) taken out, then with each alias kept but ended by a letter (<c>4Kx</c>),
    /// which neither reads as a resolution nor sorts ahead of the main file. A resolution the main file names is never carried
    /// into the new file's name (Codex review of the user fixes, finding 1); each name is still checked against Jellyfin's own
    /// grouping before it is used.
    /// </summary>
    public static IReadOnlyList<string> UnrankedStems(string? mainStem)
    {
        if (string.IsNullOrWhiteSpace(mainStem)) return [];
        if (!NamesResolution(mainStem)) return [mainStem];
        var bare = ResolutionTokenPattern().Replace(mainStem, string.Empty);
        string Tidy(string value) => SpacesPattern().Replace(value, " ").Trim(' ', '-', '.', '_');
        return new[] { Tidy(AliasPattern().Replace(bare, string.Empty)), Tidy(AliasPattern().Replace(bare, match => match.Value + "x")) }
            .Where(stem => stem.Length > 0 && !NamesResolution(stem)).Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// Whether a name says a resolution to Jellyfin (its version ordering token) or to the plugin's own readers
    /// (<see cref="Automation.VersionQuality.Parse"/>, which also reads <c>4K</c> and <c>UHD</c>).
    /// </summary>
    public static bool NamesResolution(string stem) =>
        ResolutionTokenPattern().IsMatch(stem) || AliasPattern().IsMatch(stem) ||
        Automation.VersionQuality.Parse("/" + stem + ".mkv").Resolution is not null;

    /// <summary>Another version named after the file it goes beside: <c>Show - S01E01 - Pilot - WEB-DL.mkv</c>, never cut short.</summary>
    public static string VersionBeside(string mainStem, string label, string extension) =>
        mainStem + " - " + Sanitize(label) + "." + extension;

    /// <summary>Whether a file name fits the filesystem's 255-byte limit; a longer one is never cut, it is not used.</summary>
    public static bool FitsFileName(string name) => name.Length > 0 && Encoding.UTF8.GetByteCount(name) <= 255;

    /// <summary>Removes path separators, control and reserved characters, and trailing dots and spaces.</summary>
    public static string Sanitize(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value.Normalize(NormalizationForm.FormC))
        {
            if (char.IsControl(character) || character is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
            {
                builder.Append(' ');
                continue;
            }

            builder.Append(character);
        }

        return Trim(SpacesPattern().Replace(builder.ToString(), " ").Trim().TrimEnd('.', ' '));
    }

    /// <summary>
    /// The name cut to <paramref name="budget"/> UTF-8 bytes at a whole character (a letter with its accents, a surrogate pair),
    /// never inside one.
    /// </summary>
    private static string Trim(string value, int budget = MaxNameBytes)
    {
        if (Encoding.UTF8.GetByteCount(value) <= budget) return value;
        var (end, used) = (0, 0);
        var elements = StringInfo.GetTextElementEnumerator(value);
        while (elements.MoveNext())
        {
            var size = Encoding.UTF8.GetByteCount(elements.GetTextElement());
            if (used + size > budget) break;
            used += size;
            end = elements.ElementIndex + elements.GetTextElement().Length;
        }

        return value[..end].TrimEnd('.', ' ');
    }

    /// <summary>The TMDB id a library folder name carries as a provider tag (<c>[tmdbid-841]</c>, <c>{tmdb-841}</c>), or null.</summary>
    public static int? FolderTmdbId(string folderName) =>
        FolderTmdbTagPattern().Match(folderName) is { Success: true } match &&
        int.TryParse(match.Groups["id"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    [GeneratedRegex(@"[\[{]tmdb(?:id)?[-=](?<id>[0-9]+)[\]}]", RegexOptions.IgnoreCase)]
    private static partial Regex FolderTmdbTagPattern();

    private static string StripProviderTag(string folderName) => ProviderTagPattern().Replace(folderName, string.Empty).Trim();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex SpacesPattern();

    /// <summary>The resolutions the plugin's release parser reads, aliases included (<c>ReleaseParser.ResolutionPattern</c>).</summary>
    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:2160p|1080p|1080i|720p|576p|480p|4k|uhd)(?![A-Za-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex AliasPattern();

    /// <summary>Jellyfin 12's resolution pattern for version ordering (v12.0 <c>VideoListResolver.ResolutionRegex</c>).</summary>
    [GeneratedRegex(@"[0-9]{2}[0-9]+[ip]", RegexOptions.IgnoreCase)]
    private static partial Regex ResolutionTokenPattern();

    [GeneratedRegex(@"\s*\[(tmdbid|imdbid|tvdbid)-[^\]]*\]", RegexOptions.IgnoreCase)]
    private static partial Regex ProviderTagPattern();

    [GeneratedRegex(@"\s*[\[{](?:tmdb|imdb|tvdb)(?:id)?[-=][^\]}]*[\]}]", RegexOptions.IgnoreCase)]
    private static partial Regex FolderTagPattern();

    // ASCII digits only: \d also matches other scripts' digits, which int.Parse rejects.
    [GeneratedRegex(@"\s*\([0-9]{4}\)$")]
    private static partial Regex TrailingYearPattern();
}

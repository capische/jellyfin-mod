using System.Globalization;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using JellyfinMod.Api.Contracts;
using JellyfinMod.Data;
using JellyfinMod.Services.Automation;
using JellyfinMod.Services.Import;
using MediaBrowser.Controller.Library;
using Microsoft.EntityFrameworkCore;

namespace JellyfinMod.Services;

/// <summary>
/// Lists what is on the disk for the Free Up Space page (disk space): one row per movie and per season, watched longest ago first
/// by any user's newest play, then the never-watched ones by the date added. Read-only: it reads both databases once each and each
/// bound file's size and link count, never the libraries' folders. Only files the user may see, by the removal's own rules.
/// </summary>
public sealed class DiskSpaceTitles(ModDbContext database, DiskSpaceReader reader, LibraryAccess access, IUserManager users,
    UnixFileInspector files, DownloadRemoval downloads, RetentionLiveCheck liveCheck, IDbContextFactory<JellyfinDbContext>? jellyfin = null)
{
    private sealed record Bound(Guid EntryId, Guid Target, int? Season, int Episode, Guid? EpisodeItemId,
        Guid BindingId, Guid ItemId, string? Path, string? Fingerprint, bool Unverified = false);

    private sealed record Held(Bound Bound, UnixFileSnapshot File, bool Kept);

    /// <summary>The page's rows, or null when the disk or Jellyfin's database cannot be read.</summary>
    public async Task<DiskSpaceTitlesDto?> BuildAsync(User user, CancellationToken cancellationToken)
    {
        if (jellyfin is null || await reader.ReadAsync(cancellationToken).ConfigureAwait(false) is not { } disk) return null;
        if (!disk.Space.Downloads) return new DiskSpaceTitlesDto(disk.Space, UnixFileInspector.QuarantineDays.Days, []);
        var bound = await database.EntryBindings.AsNoTracking()
            .Join(database.Entries.Where(entry => entry.MediaType == "movie"), binding => binding.EntryId, entry => entry.Id,
                (binding, _) => new Bound(binding.EntryId, binding.EntryId, null, 0, null, binding.Id, binding.JellyfinItemId, binding.MediaPath,
                    binding.FileFingerprint))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        bound.AddRange(await database.EpisodeBindings.AsNoTracking()
            .Join(database.Episodes, binding => binding.EpisodeId, episode => episode.Id, (binding, episode) => new Bound(episode.EntryId,
                episode.Id, episode.SeasonNumber, episode.EpisodeNumber, episode.JellyfinItemId, binding.Id, binding.JellyfinItemId,
                binding.MediaPath, binding.FileFingerprint, binding.IdentityUnverified))
            .ToListAsync(cancellationToken).ConfigureAwait(false));

        var entryIds = bound.Select(file => file.EntryId).ToHashSet();
        // The metadata (cast, seasons) is read only where the access rule needs it: an entry with no item and no recorded rating.
        var entries = (await database.Entries.AsNoTracking().Select(entry => new Entry
            {
                Id = entry.Id, MediaType = entry.MediaType, Title = entry.Title, Year = entry.Year, TargetLibraryId = entry.TargetLibraryId,
                JellyfinItemId = entry.JellyfinItemId, NativeRating = entry.NativeRating, NativeTagsJson = entry.NativeTagsJson,
                MetadataJson = entry.JellyfinItemId == null && entry.NativeTagsJson == null ? entry.MetadataJson : null
            }).ToListAsync(cancellationToken).ConfigureAwait(false)).Where(entry => entryIds.Contains(entry.Id)).ToDictionary(entry => entry.Id);
        var readable = access.ReadableEntryIds(user, entries.Values);
        var keeps = (await database.VersionKeeps.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false)).ToLookup(keep => keep.EntryId);

        // An episode or a further version hidden from this user by its own tags or rating is no row, as its removal would answer; only a
        // user with such restrictions can have one (Astra review of disk space, P2 7).
        var restricted = LibraryAccess.HasContentRestrictions(user);
        var seriesEpisodes = new Dictionary<Guid, HashSet<Guid>>();
        bool Visible(Bound file) => readable.Contains(file.EntryId) && (!restricted || access.CanSeeFile(user, file.ItemId) &&
            (file.Season is null || access.CanReadEpisode(user, new Episode { JellyfinItemId = file.EpisodeItemId }, seriesEpisodes)));

        // Only files on this disk; one that is not there now frees nothing and is no row.
        var held = new List<Held>();
        foreach (var file in bound.Where(Visible))
            if (file.Path is not null && files.TryInspect(file.Path, out var found) &&
                found.PhysicalIdentity.StartsWith(disk.Device + ":", StringComparison.Ordinal))
                held.Add(new Held(file, found, keeps[file.EntryId].Any(keep => keep.MediaPath == file.Path || keep.MediaPath == found.CanonicalPath ||
                    keep.PhysicalIdentity == found.PhysicalIdentity)));

        var ids = held.Select(file => file.Bound.ItemId).Distinct().ToArray();
        // Whether an episode is watched is asked of every copy of it, on any disk and hidden ones too; only yes or no of it is ever said.
        var episodesHere = held.Where(file => file.Bound.Season is not null).Select(file => file.Bound.Target).ToHashSet();
        var everyCopy = bound.Where(file => episodesHere.Contains(file.Target)).ToLookup(file => file.Target);
        // With the item the episode itself names and the season's files of several episodes, as the removal's own rule counts them.
        var several = bound.Where(file => file.Season is not null && liveCheck.HoldsSeveralEpisodes(file.ItemId, file.Path)).ToLookup(file => (file.EntryId, file.Season));
        var asked = ids.Concat(everyCopy.SelectMany(copy => copy).SelectMany(file => new[] { file.ItemId, file.EpisodeItemId ?? file.ItemId }))
            .Concat(several.SelectMany(file => file).Select(file => file.ItemId)).Distinct().ToArray();
        var standsFor = (await database.Episodes.AsNoTracking().Where(episode => episode.JellyfinItemId != null && ids.Contains(episode.JellyfinItemId.Value))
            .Select(episode => new { episode.Id, ItemId = episode.JellyfinItemId!.Value }).ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToLookup(episode => episode.ItemId, episode => episode.Id);
        var disputed = (await database.EpisodeConflicts.AsNoTracking().Where(conflict => conflict.State == EpisodeConflictStates.Open)
            .Select(conflict => conflict.JellyfinItemId).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
        await using var native = await jellyfin.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var items = await native.BaseItems.AsNoTracking().Where(item => ids.Contains(item.Id))
            .Select(item => new { item.Id, item.DateCreated, item.SeasonId, item.SeriesId, item.Width, item.Height })
            .ToDictionaryAsync(item => item.Id, cancellationToken).ConfigureAwait(false);
        var seasonIds = items.Values.Select(item => item.SeasonId).OfType<Guid>().Distinct().ToArray();
        var pictured = (await native.BaseItems.AsNoTracking()
            .Where(item => seasonIds.Contains(item.Id) && item.Images!.Any(image => image.ImageType == ImageInfoImageType.Primary))
            .Select(item => item.Id).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
        var plays = (await native.UserData.AsNoTracking()
                .Where(data => asked.Contains(data.ItemId) && (data.LastPlayedDate != null || data.Played || data.PlaybackPositionTicks > 0))
                .Select(data => new { data.ItemId, data.UserId, data.LastPlayedDate, data.Played, data.PlaybackPositionTicks })
                .ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToLookup(data => data.ItemId);
        var names = users.GetUsers().ToDictionary(known => known.Id, known => known.Username);
        var seeding = (await database.SeedReleaseOperations.AsNoTracking().Where(seed => SeedReleaseStates.Open.Contains(seed.State))
            .Select(seed => new { seed.SeedingPhysicalIdentity, seed.InfoHash }).ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToLookup(seed => seed.SeedingPhysicalIdentity, seed => seed.InfoHash, StringComparer.Ordinal);

        // Every binding counts as a copy, as the removal counts them, whatever disk or user it is hidden from (P2 12).
        var copies = bound.CountBy(file => (file.EntryId, file.Season)).ToDictionary();
        var groups = held.GroupBy(file => (file.Bound.EntryId, file.Bound.Season)).ToList();
        var rows = new List<DiskSpaceTitleDto>();
        foreach (var group in groups)
        {
            var row = await RowAsync(group.Key, group.ToArray(), false).ConfigureAwait(false);
            // What to remove to go on watching a season (ip.48): a part of it, judged as the removal of that part alone.
            rows.Add(Watched(group.ToArray()) is { Length: > 0 } seen
                ? row with { Watched = await RowAsync(group.Key, seen, true).ConfigureAwait(false) } : row);
        }

        // The files of the episodes this user has watched and nobody is in the middle of or plays now: the rule their removal is held to
        // (RetentionLiveCheck.IsWatchedAsync, asked again right before each goes), answered here from what was read above, since that one reads every
        // stored item anew (37 ms a file on the Pi). None for a movie, nor when it is all that Remove takes.
        Held[] Watched(Held[] group)
        {
            if (group[0].Bound.Season is null) return [];
            bool Known(Bound file) => !file.Unverified && !disputed.Contains(file.ItemId);
            bool Seen(IGrouping<Guid, Held> episode)
            {
                var all = everyCopy[episode.Key].ToArray();
                var used = all.SelectMany(copy => new[] { copy.ItemId, copy.EpisodeItemId ?? copy.ItemId })
                    .Concat(several[(all[0].EntryId, all[0].Season)].Where(file => liveCheck.MayHold(file.ItemId, file.Path, all[0].Episode)).Select(file => file.ItemId)).ToHashSet();
                return all.Where(Known).Any(copy => plays[copy.ItemId].Any(play => play.UserId == user.Id && play.Played)) &&
                    !used.Any(item => plays[item].Any(play => play.PlaybackPositionTicks > 0)) && liveCheck.IsPlaying(used) == false;
            }

            var done = group.GroupBy(file => file.Bound.Target).Where(Seen).Select(episode => episode.Key).ToHashSet();
            var seen = group.Where(file => !file.Kept && done.Contains(file.Bound.Target) && Known(file.Bound) &&
                standsFor[file.Bound.ItemId].All(episode => episode == file.Bound.Target) && !several[(file.Bound.EntryId, file.Bound.Season)].Contains(file.Bound)).ToArray();
            return seen.Length == group.Count(file => !file.Kept) ? [] : seen;
        }

        async Task<DiskSpaceTitleDto> RowAsync((Guid EntryId, int? Season) key, Held[] group, bool watched)
        {
            // What removing these files would do to the torrents that seed them (ds.t31), asked only where one does.
            var ending = group.Any(file => !file.Kept && seeding.Contains(file.File.PhysicalIdentity))
                ? await downloads.JudgeAsync(user, group.Where(file => !file.Kept).Select(file => file.File).ToArray(), QueuePush.Freshness, false,
                    cancellationToken).ConfigureAwait(false) : [];
            // The watched part ends a torrent only when that holds nothing else: what else is in one, nobody was asked about. Any other seeds its rest on, without
            // the copies of these (user, 2026-12-28).
            if (watched) ending = ending.Select(torrent => torrent is { Verdict: SeedingTorrent.Ends, Whole: false } ? torrent with { Verdict = SeedingTorrent.Stays } : torrent).ToArray();
            var trims = watched && ending.Any(torrent => torrent.Verdict != SeedingTorrent.Ends)
                ? (await downloads.TrimsAsync(user, group.Select(file => file.File).ToArray(), QueuePush.Freshness, false, false, cancellationToken).ConfigureAwait(false))
                    .ToDictionary(trim => trim.File.PhysicalIdentity) : [];
            string? Seeding(Held file)
            {
                if (file.Kept || ending.FirstOrDefault(torrent => torrent.Identities.Contains(file.File.PhysicalIdentity)) is not { } torrent) return null;
                if (torrent.Verdict != SeedingTorrent.Ends && trims.ContainsKey(file.File.PhysicalIdentity)) return SeedingTorrent.Trims;
                return torrent.Verdict == SeedingTorrent.Used && group.Any(other => other.Kept && seeding[other.File.PhysicalIdentity].Contains(torrent.InfoHash))
                    ? DiskSpaceFileDto.SeedingKept : torrent.Verdict;
            }

            string? Torrent(Held file) => Seeding(file) switch
            {
                SeedingTorrent.Ends => RemovalConfirmation.TorrentOf(ending.First(torrent => torrent.Identities.Contains(file.File.PhysicalIdentity))),
                SeedingTorrent.Trims => RemovalConfirmation.TrimOf(trims[file.File.PhysicalIdentity].File),
                _ => null
            };

            var ends = ending.Where(torrent => torrent.Verdict == SeedingTorrent.Ends).ToArray();
            // As the removal counts it (RetentionExecutor.OtherCopyAsync): every binding, whatever disk or user it is hidden from.
            var lastCopy = group.Count(file => !file.Kept) == copies[key];
            var entry = entries[key.EntryId];
            var played = group.SelectMany(file => plays[file.Bound.ItemId].Select(play => (file.Bound.Target, Play: play))).ToList();
            var targets = group.Select(file => file.Bound.Target).Distinct().Count();
            var natives = group.Select(file => items.GetValueOrDefault(file.Bound.ItemId)).ToList();
            var item = natives.FirstOrDefault(known => known is not null);
            var quality = group.Select(file => Quality(file.Bound.Path!, items.GetValueOrDefault(file.Bound.ItemId) is { } picture
                    ? (picture.Width, picture.Height) : default))
                .GroupBy(value => value).OrderByDescending(value => value.Count()).First().Key;
            return new DiskSpaceTitleDto(entry.Id, entry.MediaType, entry.Title, entry.Year, key.Season,
                key.Season is null ? entry.JellyfinItemId ?? item?.Id
                    : item?.SeasonId is { } season && pictured.Contains(season) ? season : item?.SeriesId ?? entry.JellyfinItemId,
                quality.Quality, quality.Resolution, Utc(played.Max(play => play.Play.LastPlayedDate)), Utc(natives.Max(known => known?.DateCreated)),
                played.GroupBy(play => play.Play.UserId)
                    .Where(own => own.Where(play => play.Play.Played).Select(play => play.Target).Distinct().Count() < targets)
                    .Select(own => names.GetValueOrDefault(own.Key)).OfType<string>().Order(StringComparer.OrdinalIgnoreCase).ToArray(),
                ends.Any(torrent => torrent.BeforeGoal == true) ? true : ends.Any(torrent => torrent.BeforeGoal is null) ? null : false, lastCopy,
                group.OrderBy(file => file.Bound.Episode).ThenBy(file => file.Bound.Path, StringComparer.Ordinal)
                    .Select(file => new DiskSpaceFileDto(file.Bound.BindingId,
                        new RemovalConfirmation(RemovalConfirmation.FileOf(file.Bound.Path, file.Bound.Fingerprint, key.Season is null ? null : file.Bound.Target), lastCopy, Torrent(file)).ToString(),
                        key.Season is { } number ? string.Create(CultureInfo.InvariantCulture, $"S{number:00}E{file.Bound.Episode:00}") : null,
                        (long)file.File.LogicalBytes, file.File.HardlinkCount > 1, file.Kept, Seeding(file), key.Season is null ? null : liveCheck.LastEpisode(file.Bound.ItemId, file.Bound.Path),
                        Seeding(file) == SeedingTorrent.Trims && trims[file.File.PhysicalIdentity] is var kept ? kept.Head + kept.Tail : 0)).ToArray());
        }

        return new DiskSpaceTitlesDto(disk.Space, UnixFileInspector.QuarantineDays.Days, rows.OrderBy(row => row.WatchedAt is null).ThenBy(row => row.WatchedAt ?? row.AddedAt)
                .ThenBy(row => row.Title, StringComparer.OrdinalIgnoreCase).ThenBy(row => row.SeasonNumber).ToArray());
    }

    /// <summary>The quality a file's name gives, else the size of its picture.</summary>
    private static (string? Quality, string? Resolution) Quality(string path, (int? Width, int? Height) picture)
    {
        var (quality, resolution) = VersionQuality.Parse(path);
        return (quality, resolution ?? VersionQuality.FineNativeResolution(picture.Width, picture.Height));
    }

    private static DateTime? Utc(DateTime? value) => value is { } date ? DateTime.SpecifyKind(date, DateTimeKind.Utc) : null;
}

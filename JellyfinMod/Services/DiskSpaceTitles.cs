using System.Globalization;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using JellyfinMod.Api.Contracts;
using JellyfinMod.Data;
using JellyfinMod.Services.Automation;
using MediaBrowser.Controller.Library;
using Microsoft.EntityFrameworkCore;

namespace JellyfinMod.Services;

/// <summary>
/// Lists what is on the disk for the Free Up Space page (disk space): one row per movie and per season, watched longest ago first
/// by any user's newest play, then the never-watched ones by the date added. Read-only: it reads both databases once each and each
/// bound file's size and link count, never the libraries' folders. Only files the user may see, by the removal's own rules.
/// </summary>
public sealed class DiskSpaceTitles(ModDbContext database, DiskSpaceReader reader, LibraryAccess access, IUserManager users,
    UnixFileInspector files, IDbContextFactory<JellyfinDbContext>? jellyfin = null)
{
    private sealed record Bound(Guid EntryId, Guid Target, int? Season, int Episode, Guid? EpisodeItemId,
        Guid BindingId, Guid ItemId, string? Path, string? Fingerprint);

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
                binding.MediaPath, binding.FileFingerprint))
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
        bool Visible(Bound file) => readable.Contains(file.EntryId) && (!restricted || access.CanSeeVersion(user, file.ItemId) &&
            (file.Season is null || access.CanReadEpisode(user, new Episode { JellyfinItemId = file.EpisodeItemId }, seriesEpisodes)));

        // Only files on this disk; one that is not there now frees nothing and is no row.
        var held = new List<Held>();
        foreach (var file in bound.Where(Visible))
            if (file.Path is not null && files.TryInspect(file.Path, out var found) &&
                found.PhysicalIdentity.StartsWith(disk.Device + ":", StringComparison.Ordinal))
                held.Add(new Held(file, found, keeps[file.EntryId].Any(keep => keep.MediaPath == file.Path || keep.MediaPath == found.CanonicalPath ||
                    keep.PhysicalIdentity == found.PhysicalIdentity)));

        var ids = held.Select(file => file.Bound.ItemId).Distinct().ToArray();
        await using var native = await jellyfin.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var items = await native.BaseItems.AsNoTracking().Where(item => ids.Contains(item.Id))
            .Select(item => new { item.Id, item.DateCreated, item.SeasonId, item.SeriesId, item.Width, item.Height })
            .ToDictionaryAsync(item => item.Id, cancellationToken).ConfigureAwait(false);
        var seasonIds = items.Values.Select(item => item.SeasonId).OfType<Guid>().Distinct().ToArray();
        var pictured = (await native.BaseItems.AsNoTracking()
            .Where(item => seasonIds.Contains(item.Id) && item.Images!.Any(image => image.ImageType == ImageInfoImageType.Primary))
            .Select(item => item.Id).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
        var plays = (await native.UserData.AsNoTracking()
                .Where(data => ids.Contains(data.ItemId) && (data.LastPlayedDate != null || data.Played || data.PlaybackPositionTicks > 0))
                .Select(data => new { data.ItemId, data.UserId, data.LastPlayedDate, data.Played })
                .ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToLookup(data => data.ItemId);
        var names = users.GetUsers().ToDictionary(known => known.Id, known => known.Username);
        var seeding = (await database.SeedReleaseOperations.AsNoTracking().Where(seed => SeedReleaseStates.Open.Contains(seed.State))
            .Select(seed => seed.SeedingPhysicalIdentity).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);

        // Every binding counts as a copy, as the removal counts them, whatever disk or user it is hidden from (P2 12).
        var copies = bound.CountBy(file => (file.EntryId, file.Season)).ToDictionary();
        var rows = held.GroupBy(file => (file.Bound.EntryId, file.Bound.Season)).Select(group =>
        {
            var entry = entries[group.Key.EntryId];
            var played = group.SelectMany(file => plays[file.Bound.ItemId].Select(play => (file.Bound.Target, Play: play))).ToList();
            var targets = group.Select(file => file.Bound.Target).Distinct().Count();
            var natives = group.Select(file => items.GetValueOrDefault(file.Bound.ItemId)).ToList();
            var item = natives.FirstOrDefault(known => known is not null);
            var quality = group.Select(file => Quality(file.Bound.Path!, items.GetValueOrDefault(file.Bound.ItemId) is { } picture
                    ? (picture.Width, picture.Height) : default))
                .GroupBy(value => value).OrderByDescending(value => value.Count()).First().Key;
            return new DiskSpaceTitleDto(entry.Id, entry.MediaType, entry.Title, entry.Year, group.Key.Season,
                group.Key.Season is null ? entry.JellyfinItemId ?? item?.Id
                    : item?.SeasonId is { } season && pictured.Contains(season) ? season : item?.SeriesId ?? entry.JellyfinItemId,
                quality.Quality, quality.Resolution, Utc(played.Max(play => play.Play.LastPlayedDate)), Utc(natives.Max(known => known?.DateCreated)),
                played.GroupBy(play => play.Play.UserId)
                    .Where(own => own.Where(play => play.Play.Played).Select(play => play.Target).Distinct().Count() < targets)
                    .Select(own => names.GetValueOrDefault(own.Key)).OfType<string>().Order(StringComparer.OrdinalIgnoreCase).ToArray(),
                group.Any(file => seeding.Contains(file.File.PhysicalIdentity)), group.Count(file => !file.Kept) == copies[group.Key],
                group.OrderBy(file => file.Bound.Episode).ThenBy(file => file.Bound.Path, StringComparer.Ordinal)
                    .Select(file => new DiskSpaceFileDto(file.Bound.BindingId,
                        RetentionExecutor.ConfirmedFile(file.Bound.Path, file.Bound.Fingerprint),
                        group.Key.Season is { } number ? string.Create(CultureInfo.InvariantCulture, $"S{number:00}E{file.Bound.Episode:00}") : null,
                        (long)file.File.LogicalBytes, file.File.HardlinkCount > 1, file.Kept)).ToArray());
        });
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

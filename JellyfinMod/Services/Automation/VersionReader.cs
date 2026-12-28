using System.Globalization;
using JellyfinMod.Api.Contracts;
using JellyfinMod.Data;
using JellyfinMod.Services.Acquisition;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.EntityFrameworkCore;

namespace JellyfinMod.Services.Automation;

/// <summary>
/// Describes each held version for the version selector (P6.M8) from fields the Jellyfin 12.0.0 host returns for its media
/// streams, plus each version's own retention state (P6.M7). Nothing is guessed: unknown fields stay null.
/// </summary>
public sealed class VersionReader(ModDbContext database, IMediaSourceManager? mediaSources, UnixFileInspector files,
    ILibraryManager? library = null, IUserDataManager? userData = null)
{
    /// <summary>Reads the versions of a movie entry.</summary>
    /// <param name="entryId">The entry.</param>
    /// <param name="bound">The movie's bindings, as the caller read them.</param>
    /// <param name="evaluation">The movie's retention evaluation.</param>
    /// <param name="administrator">Whether the viewer is an administrator.</param>
    /// <param name="viewer">The viewer, whose own progress marks the version they are part-way through (V1).</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    public Task<IReadOnlyList<VersionDto>> ForMovieAsync(Guid entryId, IEnumerable<EntryBinding> bound, RetentionEvaluation? evaluation,
        bool administrator, Jellyfin.Database.Implementations.Entities.User viewer, CancellationToken cancellationToken) =>
        ReadAsync(entryId, bound.Select(binding => new Bound(binding.Id, binding.JellyfinItemId, binding.OwnerItemId ?? binding.JellyfinItemId,
            binding.MediaPath, binding.OwnerItemId is null && binding.JellyfinItemId == binding.VersionGroupId)).ToList(), evaluation,
            administrator, viewer, cancellationToken);

    /// <summary>Reads the versions of one episode; the parameters are <see cref="ForMovieAsync"/>'s, for the episode.</summary>
    public Task<IReadOnlyList<VersionDto>> ForEpisodeAsync(Guid entryId, IEnumerable<EpisodeBinding> bound, RetentionEvaluation? evaluation,
        bool administrator, Jellyfin.Database.Implementations.Entities.User viewer, CancellationToken cancellationToken)
    {
        var bindings = bound.Select(binding => new Bound(binding.Id, binding.JellyfinItemId, binding.OwnerItemId ?? binding.JellyfinItemId,
            binding.MediaPath, binding.OwnerItemId is null)).ToList();
        // Jellyfin's own default is its main item; an episode bound before V1 without one gets its first binding (P6.M8).
        if (bindings.Count(binding => binding.IsDefault) != 1)
            bindings = bindings.Select((binding, index) => binding with { IsDefault = index == 0 }).ToList();
        return ReadAsync(entryId, bindings, evaluation, administrator, viewer, cancellationToken);
    }

    /// <summary>
    /// A file's media streams, read once per reader: whether it can be played and what its version shows are both read from them. A
    /// read that fails is not kept.
    /// </summary>
    public IReadOnlyList<MediaStream> Streams(Guid itemId)
    {
        if (!_streams.TryGetValue(itemId, out var streams)) _streams[itemId] = streams = mediaSources?.GetMediaStreams(itemId) ?? [];
        return streams;
    }

    private readonly Dictionary<Guid, IReadOnlyList<MediaStream>> _streams = new();

    /// <summary>
    /// Asks Jellyfin once which of these items have further versions, so the files of the others are not looked for item by item
    /// (<see cref="UntrackedVersions"/>). Without an answer every item is read on its own.
    /// </summary>
    public void Prepare(IReadOnlyCollection<Guid> itemIds)
    {
        if (library is null || itemIds.Count == 0) return;
        try
        {
            if (library.GetItemIdsWithAlternateVersions(itemIds.ToArray()) is { } grouped) _single.UnionWith(itemIds.Where(id => !grouped.Contains(id)));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Every item is read on its own.
        }
    }

    // The items Jellyfin has no further version of.
    private readonly HashSet<Guid> _single = new();

    /// <summary>
    /// A bound file. A version is a media source: its own item carries the streams and is what Play must ask for, while the item a
    /// client opens is the title that owns it (P6.M6).
    /// </summary>
    private sealed record Bound(Guid BindingId, Guid ItemId, Guid OwnerId, string? Path, bool IsDefault);

    private async Task<IReadOnlyList<VersionDto>> ReadAsync(Guid entryId, List<Bound> bindings, RetentionEvaluation? evaluation,
        bool administrator, Jellyfin.Database.Implementations.Entities.User viewer, CancellationToken cancellationToken)
    {
        if (bindings.Count == 0) return [];
        var trackedCount = bindings.Count;
        // Files Jellyfin plays for the title that the plugin has not bound yet are rows too, so the list never hides a copy
        // that Delete would remove or that holds a quality (V1, analysis C11, C12).
        foreach (var untracked in UntrackedVersions(bindings.Select(binding => binding.OwnerId).Distinct(),
                     bindings.Select(binding => binding.ItemId).ToHashSet(), bindings.Select(binding => binding.Path)))
            bindings.Add(new Bound(Guid.Empty, untracked.Item.Id, bindings[0].OwnerId, untracked.Path, false));
        // With a copy the plugin has not bound yet, no bound copy is the last one and none is removed until
        // reconciliation binds it (review P2-8).
        var untrackedCount = bindings.Count - trackedCount;
        var (labels, imported, seeds, keeps) = await EntryFilesAsync(entryId, cancellationToken).ConfigureAwait(false);
        var result = new List<VersionDto>();
        foreach (var binding in bindings.OrderBy(binding => binding.IsDefault ? 0 : 1).ThenBy(binding => binding.Path, StringComparer.Ordinal))
        {
            var label = binding.Path is null ? null : labels.GetValueOrDefault(binding.Path);
            var (quality, resolution) = VersionQuality.Parse(binding.Path);
            IReadOnlyList<MediaStream> streams = [];
            try
            {
                streams = Streams(binding.ItemId);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                streams = [];
            }

            var video = streams.FirstOrDefault(stream => stream.Type == MediaStreamType.Video);
            var audio = streams.Where(stream => stream.Type == MediaStreamType.Audio).OrderByDescending(stream => stream.IsDefault).FirstOrDefault();
            UnixFileSnapshot file = default;
            var inspected = binding.Path is not null && files.TryInspect(binding.Path, out file);
            // A version that must not become Jellyfin's main one carries no resolution in its file name; the label of the
            // completed import that linked this very file still names it (user, 2026-10-09). Anything else, a file replaced
            // at that path or an import not finished, is read from the media itself below.
            if (resolution is null && inspected && imported.FirstOrDefault(import =>
                    (import.DestinationPath == binding.Path || import.DestinationPath == file.CanonicalPath) &&
                    import.DestinationFingerprint == file.FileFingerprint) is { } linked)
                (quality, resolution) = VersionQuality.ParseLabel(linked.VersionLabel);
            var seeding = inspected && seeds.Any(seed => seed.SeedingPhysicalIdentity == file.PhysicalIdentity && seed.GoalMetAt is null);
            var kept = keeps.Any(keep => keep.MediaPath == binding.Path ||
                inspected && (keep.MediaPath == file.CanonicalPath || keep.PhysicalIdentity == file.PhysicalIdentity));
            var tracked = binding.BindingId != Guid.Empty;
            var retention = !tracked ? null
                : kept ? new VersionRetentionDto("blocked", administrator ? "version_kept" : "protected")
                : seeding
                ? new VersionRetentionDto("waiting", administrator ? SeedReleaseReasons.GoalUnmet : "seeding")
                : evaluation is null ? null
                : new VersionRetentionDto(evaluation.State, administrator ? evaluation.Reason : null);
            var read = TryNative(binding.ItemId, out var native);
            // A row whose item Jellyfin no longer has is not a version to show or act on (a library that moved leaves them until a
            // scan clears them); it still counts above, as it does for the removal that follows, so no row claims to be the last copy
            // while the executor still sees another. A failed read keeps the row.
            if (library is not null && read && native is null) continue;
            // A further version hidden from the viewer by its own tags or parental rating is not listed, although its main item
            // is readable (review P2-12); it still counts above, so no row claims to be the last copy. A version whose item
            // cannot be read now cannot be shown to be visible, so it is left out too (re-review P-3); Remove and Keep answer
            // 404 for it through LibraryAccess.CanSeeVersion.
            if (!read || !LibraryAccess.CanSeeVersion(viewer, native)) continue;
            var progress = UserProgress(viewer, native);
            result.Add(new VersionDto(binding.OwnerId, binding.ItemId.ToString("N", CultureInfo.InvariantCulture), binding.BindingId,
                label ?? Label(binding.Path),
                quality, resolution ?? ResolutionOf(video),
                video?.Width, video?.Height, video?.Codec, video?.VideoRange.ToString(), video?.BitDepth, audio?.Codec, audio?.Channels,
                inspected ? (long)file.LogicalBytes : null, binding.IsDefault, retention)
            {
                Kept = kept,
                Tracked = tracked,
                // Remove this version (decision 3): administrators, a bound single file that no per-file Keep holds.
                Removable = administrator && tracked && !kept && untrackedCount == 0 &&
                    native is not Video { AdditionalParts.Length: > 0 },
                IsLast = tracked && trackedCount == 1 && untrackedCount == 0,
                InProgress = progress?.PlaybackPositionTicks > 0,
                LastPlayedDate = progress?.LastPlayedDate,
                EpisodeRange = EpisodeRange(native)
            });
        }

        return PhoneCopies.Mark(result);
    }

    private readonly Dictionary<Guid, EntryFiles> _entryFiles = new();

    private sealed record EntryFiles(Dictionary<string, string> Labels,
        List<(string? DestinationPath, string? DestinationFingerprint, string? VersionLabel)> Imported, List<SeedReleaseOperation> Seeds,
        List<VersionKeep> Keeps);

    /// <summary>
    /// An entry's import labels, completed imports, open seed releases and keeps, read once per reader: every episode of a series
    /// reads the same rows.
    /// </summary>
    private async Task<EntryFiles> EntryFilesAsync(Guid entryId, CancellationToken cancellationToken)
    {
        if (_entryFiles.TryGetValue(entryId, out var known)) return known;
        // Keyed by the file the import landed, because a version's binding can be re-identified when a sibling goes.
        var labels = (await database.ImportOperations.AsNoTracking()
                .Where(operation => operation.DestinationPath != null && operation.VersionLabel != null && operation.EntryId == entryId)
                .ToListAsync(cancellationToken).ConfigureAwait(false))
            .GroupBy(operation => operation.DestinationPath!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(operation => operation.CompletedAt).First().VersionLabel!,
                StringComparer.Ordinal);
        // The completed imports' files by their content fingerprint when linked: a label says what a file is only while the file
        // at that path still holds the bytes the import linked, not after a replacement or a rewrite in place (Codex review of
        // the user fixes, finding 3 and re-review 5).
        var imported = (await database.ImportOperations.AsNoTracking()
                .Where(operation => operation.EntryId == entryId && operation.State == ImportStates.Completed &&
                    operation.DestinationPath != null && operation.DestinationFingerprint != null && operation.VersionLabel != null)
                .Select(operation => new { operation.DestinationPath, operation.DestinationFingerprint, operation.VersionLabel })
                .ToListAsync(cancellationToken).ConfigureAwait(false));
        var seeds = await database.SeedReleaseOperations.AsNoTracking()
            .Where(seed => seed.EntryId == entryId && SeedReleaseStates.Open.Contains(seed.State))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        // A kept file is kept by path or by identity, like the preview reads it (PHASE10 Q3).
        var keeps = await database.VersionKeeps.AsNoTracking().Where(keep => keep.EntryId == entryId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return _entryFiles[entryId] = new EntryFiles(labels,
            imported.Select(import => (import.DestinationPath, import.DestinationFingerprint, import.VersionLabel)).ToList(), seeds, keeps);
    }

    private IEnumerable<NativeVersion> UntrackedVersions(IEnumerable<Guid> owners, IReadOnlySet<Guid> boundItems, IEnumerable<string?> boundPaths)
    {
        if (library is null) return [];
        var paths = boundPaths.OfType<string>().ToHashSet(StringComparer.Ordinal);
        var result = new List<NativeVersion>();
        foreach (var owner in owners)
        {
            try
            {
                if (library.GetItemById(owner) is not Video video) continue;
                var main = NativeVersions.MainOf(library, video);
                if (boundItems.Contains(main.Id) && _single.Contains(main.Id)) continue;
                result.AddRange(NativeVersions.Read(library, main, null).Versions
                    .Where(version => !boundItems.Contains(version.Item.Id) && !paths.Contains(version.Path)));
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // The bound versions stand; the rest is read again next time.
            }
        }

        return result.DistinctBy(version => version.Item.Id);
    }

    /// <summary>Reads a version's item: false when the read failed, true with null when Jellyfin has no such item.</summary>
    private bool TryNative(Guid itemId, out BaseItem? item)
    {
        try
        {
            item = library?.GetItemById(itemId);
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            item = null;
            return false;
        }
    }

    /// <summary>The viewer's own source history, before the host projects alternate history onto the primary DTO.</summary>
    private UserItemData? UserProgress(Jellyfin.Database.Implementations.Entities.User viewer, BaseItem? native)
    {
        try
        {
            return native is not null ? userData?.GetUserData(viewer, native) : null;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary><c>S01E01-E02</c> for a file holding several episodes; null otherwise.</summary>
    private static string? EpisodeRange(BaseItem? native) =>
        native is MediaBrowser.Controller.Entities.TV.Episode { IndexNumber: { } first, IndexNumberEnd: { } last } episode && last > first
            ? string.Create(CultureInfo.InvariantCulture, $"S{episode.ParentIndexNumber ?? 0:00}E{first:00}-E{last:00}")
            : null;

    /// <summary>Assesses whether a movie can be upgraded now, and names an open upgrade.</summary>
    public async Task<UpgradeStateDto> UpgradeAsync(Entry entry, CancellationToken cancellationToken)
    {
        var settings = await AcquisitionConfiguration.GetSettingsAsync(database, cancellationToken).ConfigureAwait(false);
        var profileId = entry.QualityProfileId ?? settings.DefaultQualityProfileId;
        var profile = profileId is { } id
            ? await database.AcquisitionQualityProfiles.AsNoTracking().SingleOrDefaultAsync(value => value.Id == id, cancellationToken)
                .ConfigureAwait(false)
            : null;
        var held = await VersionQuality.HeldAsync(database, entry.Id, null, cancellationToken, library).ConfigureAwait(false);
        var assessment = UpgradeAssessment.For(profile, held, false, settings.EpisodeUpgradesEnabled);
        var open = await database.UpgradeOperations.AsNoTracking().Where(upgrade => upgrade.EntryId == entry.Id && upgrade.EpisodeId == null &&
                UpgradeStates.Open.Contains(upgrade.State))
            .Select(upgrade => upgrade.State).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return new UpgradeStateDto(assessment.Eligible, assessment.Cutoff, assessment.HeldBest, assessment.Mode, assessment.BlockedReason, open);
    }

    /// <summary>The version label Jellyfin shows: the text after the last " - " of a file name.</summary>
    private static string? Label(string? path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrEmpty(name)) return null;
        var separator = name.LastIndexOf(" - ", StringComparison.Ordinal);
        return separator < 0 ? null : name[(separator + 3)..];
    }

    // A file whose name says nothing reads its size: a 2K picture is 1440p here, not 1080p, so it is never taken for the phone
    // copy (Codex review of Phase 12, P2).
    private static string? ResolutionOf(MediaStream? video) => VersionQuality.FineNativeResolution(video?.Width, video?.Height);
}

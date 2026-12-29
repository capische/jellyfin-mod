using System.ComponentModel.DataAnnotations;

namespace JellyfinMod.Data;

/// <summary>Stable import operation states (P5.I1).</summary>
public static class ImportStates
{
    /// <summary>The grab was accepted and the download is not complete yet.</summary>
    public const string Waiting = "waiting";

    /// <summary>The download is complete and the file that belongs to the grab is being identified.</summary>
    public const string Identifying = "identifying";

    /// <summary>The destination is recorded and the hardlink is being created.</summary>
    public const string Linking = "linking";

    /// <summary>The hardlink exists and was verified; no native binding is known yet.</summary>
    public const string Linked = "linked";

    /// <summary>A targeted scan was requested; the operation waits for reconciliation to bind the file.</summary>
    public const string Scanning = "scanning";

    /// <summary>Reconciliation bound the imported file.</summary>
    public const string Completed = "completed";

    /// <summary>Stopped with a stable reason; an administrator can retry after fixing the cause.</summary>
    public const string Blocked = "blocked";

    /// <summary>Terminal failure of this operation; a retry creates a new operation for the same grab.</summary>
    public const string Failed = "failed";

    /// <summary>Removed from the queue by an administrator.</summary>
    public const string Cancelled = "cancelled";

    /// <summary>Gets the states that still own their grab.</summary>
    public static IReadOnlyList<string> Open { get; } = [Waiting, Identifying, Linking, Linked, Scanning, Blocked];

    /// <summary>Gets the states the monitor advances on every tick.</summary>
    public static IReadOnlyList<string> Active { get; } = [Waiting, Identifying, Linking, Linked, Scanning];
}

/// <summary>Where a <c>replace</c> grab's removal of an episode's other files stands (season and series packs, 2026-10-08).</summary>
public static class ReplaceStates
{
    /// <summary>The new file is bound; the episode's other files are still to be removed.</summary>
    public const string Pending = "pending";

    /// <summary>Every other file was removed.</summary>
    public const string Done = "done";

    /// <summary>A removal was refused (playing, kept, protected); both files stay.</summary>
    public const string Refused = "refused";
}

/// <summary>Stable import reasons shared by the API and the web message table (P5.I1).</summary>
public static class ImportReasons
{
    /// <summary>No mapping turns the client's path into a path this server can open.</summary>
    public const string PathUnmapped = "path_unmapped";

    /// <summary>The mapped source file does not exist.</summary>
    public const string SourceMissing = "source_missing";

    /// <summary>The mapped source file has a different size from the one the client reports.</summary>
    public const string SourceSizeMismatch = "source_size_mismatch";

    /// <summary>The torrent contains no allow-listed video file.</summary>
    public const string NoVideoFile = "no_video_file";

    /// <summary>More than one file could be the title.</summary>
    public const string AmbiguousFiles = "ambiguous_files";

    /// <summary>The torrent holds an archive, which is never extracted.</summary>
    public const string ArchiveUnsupported = "archive_unsupported";

    /// <summary>The file's episode numbering differs from the grabbed episode.</summary>
    public const string EpisodeMismatch = "episode_mismatch";

    /// <summary>The episode already has a playable file.</summary>
    public const string TargetExists = "target_exists";

    /// <summary>The source and the destination are not on the same mount.</summary>
    public const string CrossFilesystem = "cross_filesystem";

    /// <summary>The destination folder cannot be written.</summary>
    public const string DestinationNotWritable = "destination_not_writable";

    /// <summary>A different file already has the destination name.</summary>
    public const string DestinationCollision = "destination_collision";

    /// <summary>
    /// The new file would not be grouped with the title's existing file as a version: Jellyfin 12 groups a folder's videos
    /// only when every one of them is named after the folder, and an episode's only when they parse to the same season and
    /// episode (V1, analysis C14). Nothing was linked.
    /// </summary>
    public const string VersionsNotGrouped = "versions_not_grouped";

    /// <summary>The target library has no usable root on the source's mount.</summary>
    public const string LibraryRootMissing = "library_root_missing";

    /// <summary>The scan did not bind the file in time.</summary>
    public const string ScanTimeout = "scan_timeout";

    /// <summary>The scan finished without reconciliation binding the imported file.</summary>
    public const string BindingNotObserved = "binding_not_observed";

    /// <summary>The download client could not be reached.</summary>
    public const string ClientUnreachable = "client_unreachable";

    /// <summary>The download client no longer holds the torrent.</summary>
    public const string TorrentMissing = "torrent_missing";

    /// <summary>Importing is turned off in the plugin settings.</summary>
    public const string ImportDisabled = "import_disabled";

    /// <summary>Removed from the queue.</summary>
    public const string Cancelled = "cancelled";

    /// <summary>The catalog entry or episode the grab targeted no longer exists.</summary>
    public const string TargetMissing = "target_missing";

    /// <summary>The configured download client no longer exists.</summary>
    public const string ClientMissing = "client_missing";

    /// <summary>A pack holds no file numbered as this claimed episode (season and series packs, 2026-10-08).</summary>
    public const string PackEpisodeMissing = "pack_episode_missing";

    /// <summary>No file of a pack mapped to any episode it claimed.</summary>
    public const string PackNoFiles = "pack_no_files";
}

/// <summary>One durable import of one accepted grab (P5.I2).</summary>
/// <remarks>
/// The operation records every physical fact before acting on it, so recovery after a crash inspects the recorded
/// source and destination instead of guessing. It never stores a credential or a credential-bearing URL.
/// </remarks>
public sealed class ImportOperation
{
    /// <summary>Gets or sets the operation identity; also the identity of its one <c>imported</c> history event.</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Gets or sets the Phase 4 grab this operation imports.</summary>
    public Guid GrabId { get; set; }

    /// <summary>
    /// Gets or sets the grab while this operation is open; unique, so a grab has one open import. A pack's imports add their
    /// episode (<c>grab:episode</c>), so a pack owns one open import per episode (season and series packs, 2026-10-08).
    /// </summary>
    [MaxLength(80)]
    public string? OpenGrabKey { get; set; }

    /// <summary>
    /// Gets or sets where a <c>replace</c> grab's removal of the episode's other files stands once this import completed:
    /// <c>pending</c>, <c>done</c> or <c>refused</c> (season and series packs, 2026-10-08). Null for every other import.
    /// </summary>
    [MaxLength(16)]
    public string? ReplaceState { get; set; }

    /// <summary>
    /// Gets or sets the episode's other files a <c>replace</c> import may remove, fixed when the import completed: a JSON list of
    /// each file's binding, path and content fingerprint (Codex re-review of the pack plugin, finding 2). Only these files are
    /// ever removed, and each only while it is still that very file, so a version added after the replacement was decided stays.
    /// </summary>
    public string? ReplaceTargets { get; set; }

    /// <summary>Gets or sets why a replacement removed nothing, or what it removed.</summary>
    [MaxLength(1024)]
    public string? ReplaceDetail { get; set; }

    /// <summary>Gets or sets the target entry. Detached, never cascaded, when an entry is removed.</summary>
    public Guid? EntryId { get; set; }

    /// <summary>Gets or sets the target episode for series acquisition.</summary>
    public Guid? EpisodeId { get; set; }

    /// <summary>Gets or sets the library the file is imported into.</summary>
    public Guid TargetLibraryId { get; set; }

    /// <summary>Gets or sets the download client that holds the torrent.</summary>
    public Guid DownloadClientId { get; set; }

    /// <summary>Gets or sets the normalized BitTorrent v1 infohash.</summary>
    [MaxLength(40)]
    public string InfoHash { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the downloaded files an administrator's queue removal left on disk when the client forgot the torrent,
    /// as JSON (Codex delta review 5; user decisions 2026-10-02: nothing is deleted automatically, and 0.1.0.0 never deletes a download; a cleanup tool is planned for a later version).
    /// Null when there is nothing recorded.
    /// </summary>
    public string? CleanupManifest { get; set; }

    /// <summary>Gets or sets the raw release title copied from the grab.</summary>
    [MaxLength(1024)]
    public string ReleaseTitle { get; set; } = string.Empty;

    /// <summary>Gets or sets the acquisition intent: <c>acquire</c> or <c>addVersion</c> (P6.M6).</summary>
    [MaxLength(16)]
    public string Intent { get; set; } = "acquire";

    /// <summary>Gets or sets the state.</summary>
    [MaxLength(16)]
    public string State { get; set; } = ImportStates.Waiting;

    /// <summary>Gets or sets the stable reason while blocked, failed or cancelled.</summary>
    [MaxLength(48)]
    public string? Reason { get; set; }

    /// <summary>Gets or sets bounded, administrator-only error detail.</summary>
    [MaxLength(1024)]
    public string? Error { get; set; }

    /// <summary>Gets or sets the reason last written to history, so a blocked tick writes one event per reason.</summary>
    [MaxLength(48)]
    public string? HistoryReason { get; set; }

    /// <summary>Gets or sets the last observed download fraction, 0 to 1; null until observed.</summary>
    public double? Progress { get; set; }

    /// <summary>Gets or sets the last observed wanted size in bytes.</summary>
    public long? SizeBytes { get; set; }

    /// <summary>Gets or sets the last observed downloaded bytes.</summary>
    public long? DownloadedBytes { get; set; }

    /// <summary>Gets or sets the last observed download rate in bytes per second.</summary>
    public long? DownloadRateBytes { get; set; }

    /// <summary>Gets or sets the last observed ETA in seconds; null when the client reports none.</summary>
    public long? EtaSeconds { get; set; }

    /// <summary>Gets or sets the client's own status word at the last observation.</summary>
    [MaxLength(24)]
    public string? ClientStatus { get; set; }

    /// <summary>Gets or sets when the client state columns were last observed with a change.</summary>
    public DateTime? ObservedAt { get; set; }

    /// <summary>Gets or sets when progress last increased; the stalled clock starts here.</summary>
    public DateTime? LastProgressAt { get; set; }

    /// <summary>Gets or sets when the download was first seen stalled.</summary>
    public DateTime? StalledSince { get; set; }

    /// <summary>Gets or sets the chosen file's path as the client reports it.</summary>
    [MaxLength(4096)]
    public string? SourceClientPath { get; set; }

    /// <summary>Gets or sets the chosen file's path as this server sees it. Administrator-only.</summary>
    [MaxLength(4096)]
    public string? SourceLocalPath { get; set; }

    /// <summary>Gets or sets the source's device and inode identity.</summary>
    [MaxLength(96)]
    public string? SourcePhysicalIdentity { get; set; }

    /// <summary>Gets or sets the source's mount identity.</summary>
    [MaxLength(2048)]
    public string? SourceMountIdentity { get; set; }

    /// <summary>Gets or sets the source's logical size in bytes.</summary>
    public long? SourceLogicalBytes { get; set; }

    /// <summary>Gets or sets the library root the destination was placed under.</summary>
    [MaxLength(4096)]
    public string? DestinationRoot { get; set; }

    /// <summary>Gets or sets the destination path, recorded before the link is created. Administrator-only.</summary>
    [MaxLength(4096)]
    public string? DestinationPath { get; set; }

    /// <summary>
    /// Gets or sets the path the host's library monitor groups this import's change under: the topmost folder the link
    /// created, or the file itself when its folders already existed (P5.I5 scan wait).
    /// </summary>
    [MaxLength(4096)]
    public string? RefreshAnchorPath { get; set; }

    /// <summary>Gets or sets the destination's device and inode identity after linking.</summary>
    [MaxLength(96)]
    public string? DestinationPhysicalIdentity { get; set; }

    /// <summary>
    /// Gets or sets the destination's content fingerprint when it was linked (identity, size and modification time): a version's
    /// label speaks for the file at that path only while it is still these bytes, also after a rewrite in place (Codex review
    /// of the user fixes, 2026-10-09).
    /// </summary>
    [MaxLength(256)]
    public string? DestinationFingerprint { get; set; }

    /// <summary>Gets or sets the hardlink count observed after linking.</summary>
    public long? HardlinkCountAfter { get; set; }

    /// <summary>Gets or sets the Jellyfin item reconciliation bound to the destination.</summary>
    public Guid? NativeItemId { get; set; }

    /// <summary>Gets or sets the binding reconciliation created for the destination.</summary>
    public Guid? BindingId { get; set; }

    /// <summary>Gets or sets the version label placed in the file name, for movies.</summary>
    [MaxLength(64)]
    public string? VersionLabel { get; set; }

    /// <summary>Gets or sets how many targeted scans were requested.</summary>
    public int ScanAttempts { get; set; }

    /// <summary>Gets or sets when the operation was created.</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>Gets or sets when the operation last changed state.</summary>
    public DateTime UpdatedAt { get; set; }

    /// <summary>Gets or sets when the client first reported the download complete.</summary>
    public DateTime? CompletedDownloadAt { get; set; }

    /// <summary>Gets or sets when the hardlink was verified.</summary>
    public DateTime? LinkedAt { get; set; }

    /// <summary>Gets or sets when the last targeted scan was requested.</summary>
    public DateTime? ScanRequestedAt { get; set; }

    /// <summary>Gets or sets when reconciliation's binding was attributed to this operation.</summary>
    public DateTime? BoundAt { get; set; }

    /// <summary>Gets or sets when the operation completed.</summary>
    public DateTime? CompletedAt { get; set; }

    /// <summary>Gets or sets who cancelled the operation.</summary>
    public Guid? CancelledBy { get; set; }

    /// <summary>Gets or sets the operation this one replaced through Retry.</summary>
    public Guid? RetryOfId { get; set; }
}

/// <summary>Stable seed release states (P5.I6).</summary>
public static class SeedReleaseStates
{
    /// <summary>Seeding towards the effective goal.</summary>
    public const string Waiting = "waiting";

    /// <summary>
    /// The client is being asked to forget the torrent, never to delete its data; the checked files are recorded first.
    /// </summary>
    public const string Removing = "removing";

    /// <summary>
    /// Terminal: every recorded file was accounted for, or the torrent was removed outside the plugin.
    /// </summary>
    public const string Completed = "completed";

    /// <summary>A precondition failed; nothing was removed.</summary>
    public const string Blocked = "blocked";

    /// <summary>
    /// The client forgot the torrent after its goal and nothing was deleted: the downloaded files stay on disk, recorded, for
    /// the administrator to remove (0.1.0.0 never deletes a download; a cleanup tool is planned for a later version; user decisions 2026-10-02). Not open: no tick changes it, and a missing torrent
    /// never completes it.
    /// </summary>
    public const string Detached = "detached";

    /// <summary>Terminal: removed from the queue by an administrator.</summary>
    public const string Cancelled = "cancelled";

    /// <summary>Gets the open states.</summary>
    public static IReadOnlyList<string> Open { get; } = [Waiting, Removing, Blocked];
}

/// <summary>Stable seed release reasons.</summary>
public static class SeedReleaseReasons
{
    /// <summary>The effective goal is not met yet.</summary>
    public const string GoalUnmet = "seed_goal_unmet";

    /// <summary>A pack's file waits until every file of the pack is imported (season and series packs, 2026-10-08).</summary>
    public const string PackImporting = "pack_importing";

    /// <summary>A pack's file is releasable and waits for the pack's other files, which release the torrent together.</summary>
    public const string PackWaiting = "pack_waiting";

    /// <summary>The download is not complete in the client.</summary>
    public const string Incomplete = "seeding_incomplete";

    /// <summary>Seed release is turned off.</summary>
    public const string Disabled = "seed_release_disabled";

    /// <summary>The torrent does not carry this plugin's ownership labels.</summary>
    public const string NotOwned = "torrent_not_owned";

    /// <summary>A retention operation on the same file is still open.</summary>
    public const string RetentionOpen = "retention_operation_open";

    /// <summary>The seeding path lies inside a library root.</summary>
    public const string SeedingInsideLibrary = "seeding_path_inside_library";

    /// <summary>The library link is gone without a retention operation that removed it.</summary>
    public const string LibraryLinkUnexpected = "library_link_unexpected";

    /// <summary>The seeding file could not be inspected.</summary>
    public const string SeedingUnavailable = "seeding_path_unavailable";

    /// <summary>The download client could not be reached.</summary>
    public const string ClientUnreachable = "client_unreachable";

    /// <summary>
    /// Of an open release: its copy is being emptied, or was and the client has not checked the torrent since. Recorded before the first change, so that a stop in
    /// between is finished by the next tick (Astra review of ip.53, P2 5); its CleanupManifest is the quarantine entry the copy is moved to.
    /// </summary>
    public const string Emptying = "seeding_copy_emptying";

    /// <summary>An administrator removed the watched episode: its copy was emptied and left out of the torrent, which seeds the rest on.</summary>
    public const string Emptied = "seeding_copy_emptied";

    /// <summary>The client removed the torrent but the seeding file is still on disk.</summary>
    public const string SeedingSurvived = "seeding_copy_survived";

    /// <summary>Released after the goal: detached, and its recorded files accounted for.</summary>
    public const string Released = "released";

    /// <summary>The client no longer held the torrent; the plugin deleted nothing.</summary>
    public const string CopyMissing = "seeding_copy_missing";

    /// <summary>Removed from the queue.</summary>
    public const string Cancelled = "cancelled";

    /// <summary>
    /// Closed because the same seeding copy is imported again (user, 2026-10-28): the new import's own seed release takes over.
    /// </summary>
    public const string Reimported = "reimported";

    /// <summary>Detached; its checked files wait for the administrator's manual cleanup.</summary>
    public const string CleanupPending = "cleanup_pending";

    /// <summary>
    /// Detached by an older build without a trustworthy list of its files: shown for manual cleanup with its seeding path and
    /// never resolved automatically (Codex delta review 5, P2).
    /// </summary>
    public const string ManualCleanup = "manual_cleanup";
}

/// <summary>The plugin's ownership of one seeding copy after its import (P5.I6).</summary>
public sealed class SeedReleaseOperation
{
    /// <summary>Gets or sets the identity; also the identity of its one <c>seeding_released</c> history event.</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Gets or sets the completed import this seeding copy belongs to; unique.</summary>
    public Guid ImportOperationId { get; set; }

    /// <summary>Gets or sets the grab that added the torrent.</summary>
    public Guid GrabId { get; set; }

    /// <summary>
    /// Gets or sets whether this is one file of a pack (season and series packs, 2026-10-08): every imported file of the pack
    /// keeps its own release, so seed protection stays per file, and the pack's releases detach the torrent once, together,
    /// only when every one of them is releasable; one blocked file keeps the whole torrent.
    /// </summary>
    public bool Pack { get; set; }

    /// <summary>Gets or sets the entry.</summary>
    public Guid? EntryId { get; set; }

    /// <summary>Gets or sets the episode.</summary>
    public Guid? EpisodeId { get; set; }

    /// <summary>Gets or sets the infohash.</summary>
    [MaxLength(40)]
    public string InfoHash { get; set; } = string.Empty;

    /// <summary>Gets or sets the client that holds the torrent.</summary>
    public Guid DownloadClientId { get; set; }

    /// <summary>Gets or sets the state.</summary>
    [MaxLength(16)]
    public string State { get; set; } = SeedReleaseStates.Waiting;

    /// <summary>Gets or sets the stable reason for the current state.</summary>
    [MaxLength(48)]
    public string? Reason { get; set; }

    /// <summary>Gets or sets bounded, administrator-only error detail.</summary>
    [MaxLength(1024)]
    public string? Error { get; set; }

    /// <summary>Gets or sets the effective ratio goal; null when no ratio component applies.</summary>
    public double? GoalRatio { get; set; }

    /// <summary>Gets or sets where the ratio goal came from: indexer, client or floor.</summary>
    [MaxLength(16)]
    public string? GoalRatioSource { get; set; }

    /// <summary>Gets or sets the effective seeding-time goal in seconds.</summary>
    public long? GoalSeconds { get; set; }

    /// <summary>Gets or sets where the seeding-time goal came from.</summary>
    [MaxLength(16)]
    public string? GoalSecondsSource { get; set; }

    /// <summary>Gets or sets the indexer ratio requirement snapshot from the grab.</summary>
    public double? IndexerRatio { get; set; }

    /// <summary>Gets or sets the indexer seeding-time requirement snapshot from the grab, in seconds.</summary>
    public long? IndexerSeconds { get; set; }

    /// <summary>Gets or sets the last observed ratio.</summary>
    public double? ObservedRatio { get; set; }

    /// <summary>Gets or sets the last observed seeding time in seconds.</summary>
    public long? ObservedSeedingSeconds { get; set; }

    /// <summary>Gets or sets when the effective goal was first observed met.</summary>
    public DateTime? GoalMetAt { get; set; }

    /// <summary>Gets or sets the seeding file inside the client's download directory. Administrator-only.</summary>
    [MaxLength(4096)]
    public string SeedingPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the seeding file's device and inode identity at import.</summary>
    [MaxLength(96)]
    public string SeedingPhysicalIdentity { get; set; } = string.Empty;

    /// <summary>Gets or sets the library hardlink created by the import. Administrator-only.</summary>
    [MaxLength(4096)]
    public string LibraryPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the torrent's checked files, as JSON, stored before the client is asked to forget the torrent and kept
    /// on disk afterwards for the administrator to remove (Codex delta reviews 3 and 5; user decisions 2026-10-02: nothing is
    /// deleted automatically, and 0.1.0.0 never deletes a download; a cleanup tool is planned for a later version). Null when there is nothing recorded, or for a release left by an older build without
    /// a trustworthy list, which is marked for manual cleanup instead.
    /// </summary>
    public string? CleanupManifest { get; set; }

    /// <summary>Gets or sets the logical size of the file.</summary>
    public long SourceLogicalBytes { get; set; }

    /// <summary>Gets or sets the link count of the seeding file right before removal.</summary>
    public long? HardlinkCountBefore { get; set; }

    /// <summary>Gets or sets physical bytes proven released. Zero while the library link remains; null unknown.</summary>
    public long? PhysicalBytesReleased { get; set; }

    /// <summary>Gets or sets the earlier retention reclaim this release freed the bytes of.</summary>
    public Guid? CreditedRetentionOperationId { get; set; }

    /// <summary>Gets or sets when the release was created.</summary>
    public DateTime PreparedAt { get; set; }

    /// <summary>Gets or sets when the operation last changed.</summary>
    public DateTime UpdatedAt { get; set; }

    /// <summary>Gets or sets when the client was asked to remove the torrent.</summary>
    public DateTime? RemovingAt { get; set; }

    /// <summary>Gets or sets when the removal was confirmed.</summary>
    public DateTime? RemovedAt { get; set; }

    /// <summary>Gets or sets when the operation ended.</summary>
    public DateTime? CompletedAt { get; set; }
}

/// <summary>One ordered client-to-local path prefix mapping for a download client (P5.I2).</summary>
public sealed class DownloadClientPathMapping
{
    /// <summary>Gets or sets the identity.</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Gets or sets the download client.</summary>
    public Guid DownloadClientId { get; set; }

    /// <summary>Gets or sets the order; unique per client.</summary>
    public int Order { get; set; }

    /// <summary>Gets or sets the path prefix as the client reports it.</summary>
    [MaxLength(1024)]
    public string ClientPathPrefix { get; set; } = string.Empty;

    /// <summary>Gets or sets the same prefix as this server sees it.</summary>
    [MaxLength(1024)]
    public string LocalPathPrefix { get; set; } = string.Empty;

    /// <summary>Gets or sets when a hardlink probe last succeeded.</summary>
    public DateTime? VerifiedAt { get; set; }

    /// <summary>Gets or sets the stable reason the last probe failed.</summary>
    [MaxLength(64)]
    public string? VerificationReason { get; set; }
}

/// <summary>A release an administrator never wants grabbed again (P5.I7).</summary>
public sealed class ReleaseBlocklistEntry
{
    /// <summary>Gets or sets the identity.</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Gets or sets the blocked infohash.</summary>
    [MaxLength(40)]
    public string? InfoHash { get; set; }

    /// <summary>Gets or sets the indexer that namespaces <see cref="SourceGuid"/>.</summary>
    public Guid? IndexerId { get; set; }

    /// <summary>Gets or sets the indexer-namespaced GUID.</summary>
    [MaxLength(1024)]
    public string? SourceGuid { get; set; }

    /// <summary>Gets or sets the raw release title.</summary>
    [MaxLength(1024)]
    public string RawTitle { get; set; } = string.Empty;

    /// <summary>Gets or sets the entry it was blocked for.</summary>
    public Guid? EntryId { get; set; }

    /// <summary>Gets or sets the episode it was blocked for.</summary>
    public Guid? EpisodeId { get; set; }

    /// <summary>Gets or sets the stable reason.</summary>
    [MaxLength(48)]
    public string Reason { get; set; } = "queue_removed";

    /// <summary>Gets or sets when the entry was created.</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>Gets or sets the administrator who created it.</summary>
    public Guid CreatedByUserId { get; set; }
}


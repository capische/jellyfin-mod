namespace JellyfinMod.Data;

/// <summary>
/// One Jellyfin user's own Trakt sign-in with JellyfinMod's Trakt app (Phase 14, D186): the account, its state and this
/// person's Trakt options. The access and refresh tokens are never here: <see cref="TokenRef"/> names them in the
/// secret store (file mode 0600), so they never reach SQLite, the XML, a log, an answer or the browser.
/// </summary>
public sealed class TraktAccount
{
    /// <summary>Gets or sets the Jellyfin user (the key: one Trakt account per person).</summary>
    public Guid UserId { get; set; }

    /// <summary>Gets or sets the Trakt username, read from <c>/users/settings</c>, or null.</summary>
    public string? TraktUsername { get; set; }

    /// <summary>Gets or sets the Trakt avatar's http(s) address, or null.</summary>
    public string? AvatarUrl { get; set; }

    /// <summary>Gets or sets when the profile was last read from Trakt, in UTC.</summary>
    public DateTime? ProfileReadAt { get; set; }

    /// <summary>Gets or sets the secret store reference of the tokens (a JSON pair), or null after a rejected refresh.</summary>
    public string? TokenRef { get; set; }

    /// <summary>Gets or sets when the access token is refreshed (75 % of its life, as the stock plugin), in UTC.</summary>
    public DateTime RefreshAt { get; set; }

    /// <summary>Gets or sets <c>linked</c>, <c>reconnect</c> (Trakt refused the refresh) or <c>locked</c> (Trakt's 423).</summary>
    public string State { get; set; } = "linked";

    /// <summary>Gets or sets when the state last changed, in UTC.</summary>
    public DateTime StateSince { get; set; }

    /// <summary>Gets or sets when this person connected, in UTC.</summary>
    public DateTime ConnectedAt { get; set; }

    /// <summary>Gets or sets the master for every outgoing watch (scrobble, marks, sync of missing watches).</summary>
    public bool SendWatches { get; set; } = true;

    /// <summary>Gets or sets the master for the import from Trakt.</summary>
    public bool BringWatches { get; set; } = true;

    /// <summary>Gets or sets "Show what I am watching on Trakt" (the stock <c>Scrobble</c>).</summary>
    public bool Scrobble { get; set; } = true;

    /// <summary>Gets or sets "Mark watched on Trakt when I mark it watched here" (<c>PostSetWatched</c>).</summary>
    public bool MarkWatched { get; set; } = true;

    /// <summary>Gets or sets "Mark unwatched on Trakt when I mark it unwatched here" (<c>PostSetUnwatched</c>).</summary>
    public bool MarkUnwatched { get; set; }

    /// <summary>Gets or sets "Send watches Trakt is missing" (<c>PostWatchedHistory</c>).</summary>
    public bool SendMissing { get; set; } = true;

    /// <summary>Gets or sets "Remove Trakt plays of titles unwatched here" (<c>PostUnwatchedHistory</c>, careful).</summary>
    public bool RemoveUnwatched { get; set; }

    /// <summary>Gets or sets "Mark watched here what I watched on Trakt" (inverted <c>SkipWatchedImportFromTrakt</c>).</summary>
    public bool ImportWatched { get; set; } = true;

    /// <summary>Gets or sets "Bring resume points from Trakt" (inverted <c>SkipPlaybackProgressImportFromTrakt</c>).</summary>
    public bool ImportProgress { get; set; } = true;

    /// <summary>
    /// Gets or sets nothing any more: the retired "Mark unwatched here what Trakt has no play of" (user, 2026-12-07: an unwatched
    /// state never travels from Trakt). Kept only because its column is <c>NOT NULL</c> without a default; never read.
    /// </summary>
    public bool ImportUnwatched { get; set; }

    /// <summary>Gets or sets "Add my library to my Trakt collection" (<c>SynchronizeCollections</c>; off by default, D188).</summary>
    public bool Collection { get; set; }

    /// <summary>Gets or sets "Keep titles in my collection after their files are deleted" (<c>DontRemoveItemFromTrakt</c>).</summary>
    public bool CollectionKeep { get; set; } = true;

    /// <summary>Gets or sets "Send file details to my collection" (<c>ExportMediaInfo</c>).</summary>
    public bool CollectionDetails { get; set; } = true;

    /// <summary>Gets or sets "Write detailed Trakt logs" (<c>ExtraLogging</c>; never tokens).</summary>
    public bool DetailedLogs { get; set; }

    /// <summary>Gets or sets the libraries switched off for Trakt, as comma-separated ids (D188: by whole library), or null.</summary>
    public string? ExcludedLibraryIds { get; set; }

    /// <summary>Gets or sets when the last sync with Trakt finished, in UTC, or null.</summary>
    public DateTime? LastSyncAt { get; set; }

    /// <summary>Gets or sets whether the first Sync Now has run (older watches go only then, D188).</summary>
    public bool FirstSyncDone { get; set; }

    /// <summary>Gets or sets Trakt's <c>/sync/last_activities</c> stamps of the last import (JSON), or null.</summary>
    public string? ImportStamps { get; set; }

    /// <summary>Gets or sets how many titles the last sync sent to Trakt.</summary>
    public int LastSyncSent { get; set; }

    /// <summary>Gets or sets how many titles the last sync brought from Trakt.</summary>
    public int LastSyncBrought { get; set; }

    /// <summary>Gets or sets why the last sync did not finish (Trakt's answer), or null when it did.</summary>
    public string? LastSyncError { get; set; }

    /// <summary>Gets or sets when the next sync runs by itself (after a watch Trakt missed, or a retry), in UTC, or null.</summary>
    public DateTime? NextSyncAt { get; set; }

    /// <summary>Gets or sets the syncs that failed in a row (the retry waits 15 minutes doubling, up to 6 hours).</summary>
    public int SyncFailures { get; set; }
}

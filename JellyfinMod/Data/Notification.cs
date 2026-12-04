namespace JellyfinMod.Data;

/// <summary>
/// One stored row of the notifications bar (design approved by the user 2026-12-01, workspace <c>reviews/notifications/PLAN.md</c>):
/// Ready to Watch (an import finished, one row per grab), Available (an automation run found releases it would not grab, one
/// row per title) or System (one row per key, for administrators or for one person). New Release rows are not stored: they are the user's own
/// New Releases aired in the last 30 days, read when the list is read. Kept 30 days.
/// </summary>
public sealed class Notification
{
    /// <summary>Gets or sets the row identity.</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Gets or sets <c>ready</c>, <c>available</c> or <c>system</c> (<see cref="NotificationTypes"/>).</summary>
    public string Type { get; set; } = NotificationTypes.System;

    /// <summary>Gets or sets the dedup key: <c>ready:{grab}</c>, <c>available:{entry}</c>, <c>system:{key}</c> or
    /// <c>system:{key}:{user}</c>. Unique.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Gets or sets the one person a System row is for; without one it is for administrators.</summary>
    public Guid? UserId { get; set; }

    /// <summary>Gets or sets the Jellyfin item a Ready row plays (the episode or the movie); an Available row's catalog episode, if
    /// it is for one.</summary>
    public Guid? ItemId { get; set; }

    /// <summary>Gets or sets the catalog entry (Available's release picker; Ready's and Available's access check), if any.</summary>
    public Guid? EntryId { get; set; }

    /// <summary>Gets or sets the movie's or series' name, or the System row's title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the one line under the title.</summary>
    public string Detail { get; set; } = string.Empty;

    /// <summary>Gets or sets the Settings section a System row opens (<c>trakt</c>, <c>download</c>…), if any.</summary>
    public string? Section { get; set; }

    /// <summary>Gets or sets the in-app route (<c>#/…</c>) a System row opens instead of a Settings section, if any.</summary>
    public string? Href { get; set; }

    /// <summary>Gets or sets when it happened, in UTC. A row is unread while this is after the user's read time for it.</summary>
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// When a user last pressed Mark All as Read (nm read state, the user 2026-12-04): every row dated before it is read for that user.
/// </summary>
public sealed class NotificationSeen
{
    /// <summary>Gets or sets the Jellyfin user.</summary>
    public Guid UserId { get; set; }

    /// <summary>Gets or sets the list time Mark All as Read covered, in UTC.</summary>
    public DateTime SeenAt { get; set; }
}

/// <summary>
/// One row a user read (nm read state, the user 2026-12-04): opened, its button pressed or its Mark as Read. <see cref="Key"/> is the
/// row's id in the list (a stored row's id, <c>release:…</c>, <c>attention:…</c>); the row is read while its date is not after
/// <see cref="ReadAt"/>, so a row written again is unread again. Kept 30 days.
/// </summary>
public sealed class NotificationRead
{
    /// <summary>Gets or sets the Jellyfin user.</summary>
    public Guid UserId { get; set; }

    /// <summary>Gets or sets the row's id in the list.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Gets or sets the list time the row was read at, in UTC.</summary>
    public DateTime ReadAt { get; set; }
}

/// <summary>The kinds of notification rows.</summary>
public static class NotificationTypes
{
    /// <summary>A grab finished importing and can be played.</summary>
    public const string Ready = "ready";

    /// <summary>An automation run found releases for a wanted title but grabbed none (score or seeders).</summary>
    public const string Available = "available";

    /// <summary>A note for administrators, or for one person, from a service of the plugin.</summary>
    public const string System = "system";

    /// <summary>An aired episode or season the user has not got yet (read from New Releases, never stored).</summary>
    public const string Release = "release";

    /// <summary>
    /// Needs Attention (nm, the user 2026-12-02): a download that stopped (blocked, failed or stalled), read from the queue when the
    /// list is read, never stored.
    /// </summary>
    public const string Attention = "attention";
}

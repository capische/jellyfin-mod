namespace JellyfinMod.Data;

/// <summary>
/// What TheIntroDB last answered for one Jellyfin item (IDB1): when it was asked, the answer and when to ask again. One row per
/// movie or episode, kept in the plugin's SQLite so a restart forgets nothing (the stock plugin's in-memory lists made every
/// restart ask again, plan §1.1).
/// </summary>
public sealed class IntroDbLookup
{
    /// <summary>Gets or sets the Jellyfin item.</summary>
    public Guid ItemId { get; set; }

    /// <summary>Gets or sets when TheIntroDB was last asked, in UTC; for a seeded row, when it was seeded.</summary>
    public DateTime AskedAt { get; set; }

    /// <summary>Gets or sets <see cref="IntroDbOutcomes.Found"/>, <see cref="IntroDbOutcomes.NotFound"/> or <see cref="IntroDbOutcomes.Refused"/>.</summary>
    public string Outcome { get; set; } = IntroDbOutcomes.Found;

    /// <summary>Gets or sets when the item may be asked again, in UTC; null for a refused one (asked again after an upgrade).</summary>
    public DateTime? DueAt { get; set; }

    /// <summary>Gets or sets how many segments the last answer wrote (after the segment-type switches); fewer rows mean they went.</summary>
    public int Segments { get; set; }

    /// <summary>Gets or sets the plugin version that recorded a refusal; a new version asks again.</summary>
    public string? PluginVersion { get; set; }
}

/// <summary>The answers a lookup record holds.</summary>
public static class IntroDbOutcomes
{
    /// <summary>TheIntroDB had times (or the item already had TheIntroDB rows when JellyfinMod took over).</summary>
    public const string Found = "found";

    /// <summary>TheIntroDB said it has nothing for the item (404 <c>no_submissions</c>, <c>media_not_found</c>, <c>episode_not_found</c>).</summary>
    public const string NotFound = "not_found";

    /// <summary>TheIntroDB refused the request itself (400): numbers it cannot place, such as a year-numbered season.</summary>
    public const string Refused = "refused";
}

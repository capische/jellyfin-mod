using System.Text.Json.Serialization;

namespace JellyfinMod.Api.Contracts;

/// <summary>
/// The notifications bar's list (nb.1): the newest rows, at most 50, and how many are unread. <c>asOf</c> is the server's time the
/// list was read at (UTC); the client sends it back with <c>Read</c>, so a row written after this list stays unread (Codex review of
/// nb, P2 2).
/// </summary>
public sealed record NotificationsResult(
    [property: JsonPropertyName("unreadCount")] int UnreadCount,
    [property: JsonPropertyName("items")] IReadOnlyList<NotificationRow> Items,
    [property: JsonPropertyName("asOf")] DateTime AsOf);

/// <summary>
/// One row. <c>type</c> is <c>release</c>, <c>available</c>, <c>ready</c>, <c>system</c> or <c>attention</c>; <c>unread</c> until the user
/// reads it (nm read state: opened, its button, its Mark as Read or Mark All as Read), and again when it is written again. A <c>release</c> row carries its New Releases card (<c>release</c>), from which the client draws
/// its line and its link as the New Releases page does. <c>imageItemId</c> and <c>imageType</c> name the row's 16:9 picture.
/// </summary>
public sealed record NotificationRow(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("detail")] string Detail,
    [property: JsonPropertyName("createdAt")] DateTime CreatedAt,
    [property: JsonPropertyName("unread")] bool Unread)
{
    /// <summary>The Jellyfin item Play plays or the row opens (the episode, the movie), if any.</summary>
    [JsonPropertyName("itemId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ItemId { get; init; }

    /// <summary>The item's kind (<c>Episode</c>, <c>Movie</c>…), so the row opens the right page.</summary>
    [JsonPropertyName("itemType"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ItemType { get; init; }

    /// <summary>An episode's series, so its row opens the series page on that episode.</summary>
    [JsonPropertyName("seriesId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SeriesId { get; init; }

    /// <summary>The catalog entry (Available's Download opens the release picker on it).</summary>
    [JsonPropertyName("entryId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? EntryId { get; init; }

    /// <summary>The Settings section a System row opens.</summary>
    [JsonPropertyName("section"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Section { get; init; }

    /// <summary>The in-app route (<c>#/…</c>) a System row opens instead of its Settings section.</summary>
    [JsonPropertyName("href"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Href { get; init; }

    /// <summary>The item whose image the thumb shows.</summary>
    [JsonPropertyName("imageItemId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ImageItemId { get; init; }

    /// <summary><c>Primary</c> (an episode's still) or <c>Backdrop</c>.</summary>
    [JsonPropertyName("imageType"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ImageType { get; init; }

    /// <summary>An <c>attention</c> row's mark on its picture: <c>failed</c> (blocked or failed) or <c>stalled</c>.</summary>
    [JsonPropertyName("mark"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Mark { get; init; }

    /// <summary>The words of <c>detail</c> drawn in the error colour (<c>Stopped:</c>, <c>Failed:</c>), if any.</summary>
    [JsonPropertyName("alert"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Alert { get; init; }

    /// <summary>A System row's glyph (<c>storage</c>, <c>client</c>, <c>list</c>, <c>link</c>, <c>gear</c>, <c>refresh</c>); the gear without one.</summary>
    [JsonPropertyName("icon"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Icon { get; init; }

    /// <summary>
    /// A System row's code, its key without the person (<c>condition.client</c>, <c>condition.indexers</c>, <c>trakt-app-refused</c>),
    /// so the Settings section a row belongs to can repeat it.
    /// </summary>
    [JsonPropertyName("code"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Code { get; init; }

    /// <summary>A <c>release</c> row's New Releases card.</summary>
    [JsonPropertyName("release"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NewReleaseCard? Release { get; init; }
}

/// <summary><c>POST Notifications/Read</c>'s body: the ids of the rows read; none, or no body, is Mark All as Read.</summary>
public sealed record NotificationsReadRequest([property: JsonPropertyName("ids")] IReadOnlyList<string>? Ids);

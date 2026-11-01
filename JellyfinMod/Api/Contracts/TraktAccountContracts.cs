using System.Text.Json.Serialization;

namespace JellyfinMod.Api.Contracts;

/// <summary>
/// A person's Trakt options (Phase 14). In an answer every value is set; in <c>PUT /JellyfinMod/Trakt/Me/Options</c> only the
/// named ones change.
/// </summary>
public sealed class TraktOptionsDto
{
    /// <summary>Gets or sets "Send my watches to Trakt".</summary>
    [JsonPropertyName("sendWatches")] public bool? SendWatches { get; set; }

    /// <summary>Gets or sets "Bring my watches from Trakt".</summary>
    [JsonPropertyName("bringWatches")] public bool? BringWatches { get; set; }

    /// <summary>Gets or sets "Show what I am watching on Trakt".</summary>
    [JsonPropertyName("scrobble")] public bool? Scrobble { get; set; }

    /// <summary>Gets or sets "Mark watched on Trakt when I mark it watched here".</summary>
    [JsonPropertyName("markWatched")] public bool? MarkWatched { get; set; }

    /// <summary>Gets or sets "Mark unwatched on Trakt when I mark it unwatched here".</summary>
    [JsonPropertyName("markUnwatched")] public bool? MarkUnwatched { get; set; }

    /// <summary>Gets or sets "Send watches Trakt is missing".</summary>
    [JsonPropertyName("sendMissing")] public bool? SendMissing { get; set; }

    /// <summary>Gets or sets "Remove Trakt plays of titles unwatched here".</summary>
    [JsonPropertyName("removeUnwatched")] public bool? RemoveUnwatched { get; set; }

    /// <summary>Gets or sets "Mark watched here what I watched on Trakt".</summary>
    [JsonPropertyName("importWatched")] public bool? ImportWatched { get; set; }

    /// <summary>Gets or sets "Bring resume points from Trakt".</summary>
    [JsonPropertyName("importProgress")] public bool? ImportProgress { get; set; }

    /// <summary>Gets or sets "Mark unwatched here what Trakt has no play of".</summary>
    [JsonPropertyName("importUnwatched")] public bool? ImportUnwatched { get; set; }

    /// <summary>Gets or sets "Add my library to my Trakt collection".</summary>
    [JsonPropertyName("collection")] public bool? Collection { get; set; }

    /// <summary>Gets or sets "Keep titles in my collection after their files are deleted".</summary>
    [JsonPropertyName("collectionKeep")] public bool? CollectionKeep { get; set; }

    /// <summary>Gets or sets "Send file details to my collection".</summary>
    [JsonPropertyName("collectionDetails")] public bool? CollectionDetails { get; set; }

    /// <summary>Gets or sets "Write detailed Trakt logs".</summary>
    [JsonPropertyName("detailedLogs")] public bool? DetailedLogs { get; set; }

    /// <summary>Gets or sets the person's libraries switched off for Trakt.</summary>
    [JsonPropertyName("excludedLibraries")] public List<Guid>? ExcludedLibraries { get; set; }
}

/// <summary>The signed-in person's Trakt account (Phase 14). Never a token.</summary>
/// <param name="TraktUsername">The Trakt username, or null.</param>
/// <param name="AvatarUrl">The Trakt avatar's http(s) address, or null.</param>
/// <param name="State"><c>linked</c>, <c>reconnect</c> (Trakt refused to renew the sign-in) or <c>locked</c>.</param>
/// <param name="StateSince">When the state began, in UTC.</param>
/// <param name="ConnectedAt">When the person connected, in UTC.</param>
/// <param name="LastSyncAt">When the last sync finished, in UTC, or null.</param>
/// <param name="Options">The person's options.</param>
/// <param name="LastSyncSent">Titles the last sync sent.</param>
/// <param name="LastSyncBrought">Titles the last sync brought.</param>
/// <param name="LastSyncError">Why the last sync did not finish (Trakt's answer), or null.</param>
/// <param name="NextSyncAt">When the next sync runs by itself (a watch Trakt missed, or a retry), in UTC, or null.</param>
/// <param name="Syncing">True while a sync runs.</param>
/// <param name="FirstSyncDone">True once the person pressed Sync Now (older watches go only then).</param>
public sealed record TraktAccountDto(
    [property: JsonPropertyName("traktUsername")] string? TraktUsername,
    [property: JsonPropertyName("avatarUrl")] string? AvatarUrl,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("stateSince")] DateTime StateSince,
    [property: JsonPropertyName("connectedAt")] DateTime ConnectedAt,
    [property: JsonPropertyName("lastSyncAt")] DateTime? LastSyncAt,
    [property: JsonPropertyName("options")] TraktOptionsDto Options,
    [property: JsonPropertyName("lastSyncSent")] int LastSyncSent = 0,
    [property: JsonPropertyName("lastSyncBrought")] int LastSyncBrought = 0,
    [property: JsonPropertyName("lastSyncError")] string? LastSyncError = null,
    [property: JsonPropertyName("nextSyncAt")] DateTime? NextSyncAt = null,
    [property: JsonPropertyName("syncing")] bool Syncing = false,
    [property: JsonPropertyName("firstSyncDone")] bool FirstSyncDone = false);

/// <summary>One title of the person's Trakt activity, the last 30 days (Phase 14; the rows of Phase 13's D125).</summary>
/// <param name="At">When, in UTC.</param>
/// <param name="Title">The movie or series name.</param>
/// <param name="Code">The episode's <c>S02E04</c>, or null.</param>
/// <param name="Kind"><c>movie</c> or <c>episode</c>.</param>
/// <param name="Direction"><c>to</c> (sent to Trakt) or <c>from</c> (brought from it).</param>
/// <param name="State">playing, stopped, scrobbled, waiting, sent, removed, failed, imported, unwatched, position, collection, summary.</param>
/// <param name="Detail">A percent, minutes or a count, or null.</param>
public sealed record TraktActivityRowDto(
    [property: JsonPropertyName("at")] DateTime At,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("code")] string? Code,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("direction")] string Direction,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("detail")] int? Detail);

/// <summary>A sign-in in progress: the code to enter on trakt.tv (not a credential: it only works with the person's approval there).</summary>
/// <param name="UserCode">The code.</param>
/// <param name="VerificationUrl">Where to enter it.</param>
/// <param name="ExpiresAt">When it stops working, in UTC.</param>
public sealed record TraktConnectingDto(
    [property: JsonPropertyName("userCode")] string UserCode,
    [property: JsonPropertyName("verificationUrl")] string VerificationUrl,
    [property: JsonPropertyName("expiresAt")] DateTime ExpiresAt);

/// <summary>One of the person's movie or TV libraries, for the per-library switches.</summary>
/// <param name="Id">The library id.</param>
/// <param name="Name">Its name.</param>
public sealed record TraktLibraryDto(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("name")] string Name);

/// <summary><c>GET /JellyfinMod/Trakt/Me</c> (Phase 14): the signed-in person's own Trakt state.</summary>
/// <param name="App">True when this build carries JellyfinMod's Trakt app; without it nobody can connect.</param>
/// <param name="Stock">For administrators: the stock Trakt plugin, <c>active</c>, <c>turned_off</c> or <c>none</c>; null otherwise.</param>
/// <param name="StockLoaded">True while the stock plugin's assembly is loaded: JellyfinMod sends nothing to Trakt meanwhile.</param>
/// <param name="ViewerName">The signed-in user's name.</param>
/// <param name="IsAdmin">True for an administrator.</param>
/// <param name="Account">The person's account, or null when not connected.</param>
/// <param name="Connecting">The sign-in in progress, or null.</param>
/// <param name="Outcome">How the last sign-in ended without linking (<c>denied</c>, <c>used</c>, <c>expired</c>, <c>failed</c>), or null.</param>
/// <param name="Libraries">The person's movie and TV libraries.</param>
/// <param name="Activity">The person's titles of the last 30 days, newest first.</param>
/// <param name="QuietMinutes">The minutes after a watch Trakt missed before the sync sends it (10, or the test pace).</param>
public sealed record TraktMeDto(
    [property: JsonPropertyName("app")] bool App,
    [property: JsonPropertyName("stock")] string? Stock,
    [property: JsonPropertyName("stockLoaded")] bool StockLoaded,
    [property: JsonPropertyName("viewerName")] string ViewerName,
    [property: JsonPropertyName("isAdmin")] bool IsAdmin,
    [property: JsonPropertyName("account")] TraktAccountDto? Account,
    [property: JsonPropertyName("connecting")] TraktConnectingDto? Connecting,
    [property: JsonPropertyName("outcome")] string? Outcome,
    [property: JsonPropertyName("libraries")] IReadOnlyList<TraktLibraryDto> Libraries,
    [property: JsonPropertyName("activity")] IReadOnlyList<TraktActivityRowDto> Activity,
    [property: JsonPropertyName("quietMinutes")] int QuietMinutes);

/// <summary>One person on this server with a Trakt account, for administrators (Phase 14). Never a token.</summary>
/// <param name="UserId">The Jellyfin user's id.</param>
/// <param name="Name">The Jellyfin user name.</param>
/// <param name="TraktUsername">The Trakt username, or null.</param>
/// <param name="AvatarUrl">The Trakt avatar, or null.</param>
/// <param name="State"><c>linked</c>, <c>reconnect</c> or <c>locked</c>.</param>
/// <param name="StateSince">When the state began, in UTC.</param>
public sealed record TraktPersonDto(
    [property: JsonPropertyName("userId")] Guid UserId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("traktUsername")] string? TraktUsername,
    [property: JsonPropertyName("avatarUrl")] string? AvatarUrl,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("stateSince")] DateTime StateSince);

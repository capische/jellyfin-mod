using System.Text.Json.Serialization;

namespace JellyfinMod.Api.Contracts;

/// <summary>
/// Settings › TheIntroDB (IDB1); the API key is write-only. <c>keyBorrowedFrom</c> and <c>keyBorrowedAt</c> (UTC) are set while
/// the saved key is still the one borrowed from the stock plugin (IDB4), and null otherwise.
/// </summary>
public sealed record IntroDbSettingsDto(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("intro")] bool Intro,
    [property: JsonPropertyName("recap")] bool Recap,
    [property: JsonPropertyName("credits")] bool Credits,
    [property: JsonPropertyName("preview")] bool Preview,
    [property: JsonPropertyName("refreshDays")] int RefreshDays,
    [property: JsonPropertyName("apiKeyConfigured")] bool ApiKeyConfigured,
    [property: JsonPropertyName("providerOverride")] bool ProviderOverride,
    [property: JsonPropertyName("revision")] int Revision,
    [property: JsonPropertyName("keyBorrowedFrom"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? KeyBorrowedFrom,
    [property: JsonPropertyName("keyBorrowedAt"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTime? KeyBorrowedAt);

/// <summary>A change to Settings › TheIntroDB; a field left out stays as it is.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class IntroDbSettingsRequest
{
    /// <summary>Gets or sets whether skip times are looked up.</summary>
    [JsonPropertyName("enabled")]
    public bool? Enabled { get; set; }

    /// <summary>Gets or sets whether intros are kept.</summary>
    [JsonPropertyName("intro")]
    public bool? Intro { get; set; }

    /// <summary>Gets or sets whether recaps are kept.</summary>
    [JsonPropertyName("recap")]
    public bool? Recap { get; set; }

    /// <summary>Gets or sets whether credits are kept.</summary>
    [JsonPropertyName("credits")]
    public bool? Credits { get; set; }

    /// <summary>Gets or sets whether previews are kept.</summary>
    [JsonPropertyName("preview")]
    public bool? Preview { get; set; }

    /// <summary>Gets or sets after how many days a title with skip times is asked again.</summary>
    [JsonPropertyName("refreshDays")]
    public int? RefreshDays { get; set; }

    /// <summary>Gets or sets the API key change.</summary>
    [JsonPropertyName("apiKey")]
    public SecretChangeRequest ApiKey { get; set; } = new();

    /// <summary>Gets or sets the revision the change was made against.</summary>
    [JsonPropertyName("revision")]
    public int? Revision { get; set; }
}

/// <summary>The key field's Test: a code and a sentence.</summary>
public sealed record IntroDbTestDto(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("message")] string Message);

/// <summary>What Settings › TheIntroDB shows under its title and in Advanced.</summary>
/// <param name="Enabled">The feature switch.</param>
/// <param name="Stock">The stock plugin: <c>active</c>, <c>turned_off</c> (until a restart) or <c>none</c>.</param>
/// <param name="WithTimes">Movies and episodes with a file and TheIntroDB skip times, whoever wrote them (of <c>Eligible</c>).</param>
/// <param name="Eligible">Movies and episodes with a file.</param>
/// <param name="WithoutTimes">Titles TheIntroDB had nothing for (or refused), waiting to be asked again.</param>
/// <param name="RequestsToday">Lookups today.</param>
/// <param name="DailyLimit">The daily lookup limit.</param>
/// <param name="LastScan">When Jellyfin's Media Segment Scan last finished, in UTC.</param>
/// <param name="ParkedUntil">While TheIntroDB asked to wait: until when, in UTC.</param>
/// <param name="ParkReason"><c>usage_limit</c> or <c>rate_limit</c> while parked.</param>
public sealed record IntroDbStatusDto(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("stock")] string Stock,
    [property: JsonPropertyName("withTimes")] int WithTimes,
    [property: JsonPropertyName("eligible")] int Eligible,
    [property: JsonPropertyName("withoutTimes")] int WithoutTimes,
    [property: JsonPropertyName("requestsToday")] int RequestsToday,
    [property: JsonPropertyName("dailyLimit")] int DailyLimit,
    [property: JsonPropertyName("lastScan"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTime? LastScan,
    [property: JsonPropertyName("parkedUntil"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTime? ParkedUntil,
    [property: JsonPropertyName("parkReason"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ParkReason);

/// <summary>Look Again Now: how many answers without times were forgotten.</summary>
public sealed record IntroDbLookAgainDto([property: JsonPropertyName("forgotten")] int Forgotten);

/// <summary>The player's recap name (idb.r1): true when the subtitles say "Previously on" around the Recap segment.</summary>
public sealed record IntroDbRecapDto([property: JsonPropertyName("previouslyOn")] bool PreviouslyOn);

using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace JellyfinMod.Api.Contracts;

/// <summary>A write-only secret change. Reads never return a value, only whether one is configured.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SecretChangeRequest
{
    /// <summary>Gets or sets <c>unchanged</c>, <c>replace</c> or <c>clear</c>.</summary>
    [JsonPropertyName("action")]
    public string Action { get; set; } = "unchanged";

    /// <summary>Gets or sets the replacement value; only valid with <c>replace</c>.</summary>
    [JsonPropertyName("value")]
    public string? Value { get; set; }
}

/// <summary>One redacted Torznab indexer.</summary>
public sealed record IndexerSettingsDto(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("baseUrl")] string BaseUrl,
    [property: JsonPropertyName("apiKeyConfigured")] bool ApiKeyConfigured,
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("automateTitleMatches")] bool AutomateTitleMatches,
    [property: JsonPropertyName("categories")] IReadOnlyList<int> Categories,
    [property: JsonPropertyName("priority")] int Priority,
    [property: JsonPropertyName("downloadHosts")] IReadOnlyList<string> DownloadHosts,
    [property: JsonPropertyName("minimumSeedRatio"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? MinimumSeedRatio,
    [property: JsonPropertyName("minimumSeedMinutes"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? MinimumSeedMinutes,
    [property: JsonPropertyName("revision")] int Revision,
    [property: JsonPropertyName("verified")] bool Verified,
    [property: JsonPropertyName("capabilities"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] IndexerCapabilitiesDto? Capabilities,
    [property: JsonPropertyName("capabilitiesFetchedAt"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTime? CapabilitiesFetchedAt,
    [property: JsonPropertyName("lastError"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? LastError,
    [property: JsonPropertyName("minIntervalSeconds")] int MinIntervalSeconds = 10,
    [property: JsonPropertyName("dailyQueryBudget")] int DailyQueryBudget = 200,
    [property: JsonPropertyName("managedBy")] string ManagedBy = "manual",
    [property: JsonPropertyName("prowlarrSourceId"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] Guid? ProwlarrSourceId = null,
    [property: JsonPropertyName("prowlarrIndexerId"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? ProwlarrIndexerId = null,
    [property: JsonPropertyName("prowlarrRemovedAt"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTime? ProwlarrRemovedAt = null,
    [property: JsonPropertyName("breakerOpenUntil"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTime? BreakerOpenUntil = null,
    [property: JsonPropertyName("colorIndex")] int ColorIndex = 0,
    [property: JsonPropertyName("slowSetupHowTo"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? SlowSetupHowTo = null);

/// <summary>The safe subset of a verified Torznab capability document.</summary>
public sealed record IndexerCapabilitiesDto(
    [property: JsonPropertyName("movieSearch")] IReadOnlyList<string> MovieSearch,
    [property: JsonPropertyName("tvSearch")] IReadOnlyList<string> TvSearch,
    [property: JsonPropertyName("search")] IReadOnlyList<string> Search,
    [property: JsonPropertyName("categories")] IReadOnlyList<int> Categories,
    [property: JsonPropertyName("limitMax"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? LimitMax,
    [property: JsonPropertyName("limitDefault"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? LimitDefault);

/// <summary>Torznab indexer write contract. PATCH must echo the current revision.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class IndexerSettingsRequest
{
    /// <summary>Gets or sets the unique display name.</summary>
    [Required, MaxLength(128), JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the Torznab endpoint, without credentials, query or fragment.</summary>
    [Required, MaxLength(1024), JsonPropertyName("baseUrl")]
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the API-key change.</summary>
    [JsonPropertyName("apiKey")]
    public SecretChangeRequest ApiKey { get; set; } = new();

    /// <summary>Gets or sets whether searches use this indexer.</summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    /// <summary>
    /// Gets or sets whether automation may grab a release this indexer matched by title and year alone.
    /// </summary>
    [JsonPropertyName("automateTitleMatches")]
    public bool AutomateTitleMatches { get; set; }

    /// <summary>Gets or sets the numeric Torznab categories searched.</summary>
    [JsonPropertyName("categories")]
    public int[] Categories { get; set; } = [];

    /// <summary>Gets or sets the lower-first priority.</summary>
    [Range(0, 1000), JsonPropertyName("priority")]
    public int Priority { get; set; }

    /// <summary>Gets or sets extra host names allowed to serve torrent downloads.</summary>
    [JsonPropertyName("downloadHosts")]
    public string[] DownloadHosts { get; set; } = [];

    /// <summary>Gets or sets the tracker's minimum seed ratio.</summary>
    [Range(0.0, 100.0), JsonPropertyName("minimumSeedRatio")]
    public double? MinimumSeedRatio { get; set; }

    /// <summary>Gets or sets the tracker's minimum seeding time in minutes.</summary>
    [Range(0, 525600), JsonPropertyName("minimumSeedMinutes")]
    public int? MinimumSeedMinutes { get; set; }

    /// <summary>Gets or sets the minimum seconds between two searches of this indexer (P6.M2); null keeps the saved value.</summary>
    [Range(0, 3600), JsonPropertyName("minIntervalSeconds")]
    public int? MinIntervalSeconds { get; set; }

    /// <summary>Gets or sets the daily query budget (P6.M2); null keeps the saved value.</summary>
    [Range(0, 100000), JsonPropertyName("dailyQueryBudget")]
    public int? DailyQueryBudget { get; set; }

    /// <summary>Gets or sets the revision being replaced; required by PATCH.</summary>
    [JsonPropertyName("revision")]
    public int? Revision { get; set; }
}

/// <summary>One redacted download client.</summary>
public sealed record DownloadClientSettingsDto(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("baseUrl")] string BaseUrl,
    [property: JsonPropertyName("username")] string Username,
    [property: JsonPropertyName("passwordConfigured")] bool PasswordConfigured,
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("downloadDirectory")] string DownloadDirectory,
    [property: JsonPropertyName("localDirectory")] string LocalDirectory,
    [property: JsonPropertyName("sameFilesystemLibraryIds")] IReadOnlyList<Guid> SameFilesystemLibraryIds,
    [property: JsonPropertyName("openUrl"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? OpenUrl,
    [property: JsonPropertyName("revision")] int Revision,
    [property: JsonPropertyName("verified")] bool Verified,
    [property: JsonPropertyName("clientVersion"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ClientVersion,
    [property: JsonPropertyName("apiVersion"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ApiVersion,
    [property: JsonPropertyName("verifiedAt"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTime? VerifiedAt,
    [property: JsonPropertyName("lastError"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? LastError,
    [property: JsonPropertyName("pathMappings")] IReadOnlyList<PathMappingDto> PathMappings,
    [property: JsonPropertyName("mappingsVersion")] string MappingsVersion);

/// <summary>Download client write contract. PATCH must echo the current revision.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class DownloadClientSettingsRequest
{
    /// <summary>Gets or sets the unique display name.</summary>
    [Required, MaxLength(128), JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the driver kind; Phase 4 supports <c>transmission</c>.</summary>
    [Required, MaxLength(32), JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    /// <summary>Gets or sets the RPC endpoint, without credentials, query or fragment.</summary>
    [Required, MaxLength(1024), JsonPropertyName("baseUrl")]
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional username.</summary>
    [MaxLength(256), JsonPropertyName("username")]
    public string Username { get; set; } = string.Empty;

    /// <summary>Gets or sets the password change.</summary>
    [JsonPropertyName("password")]
    public SecretChangeRequest Password { get; set; } = new();

    /// <summary>Gets or sets whether grabs may use this client.</summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    /// <summary>Gets or sets the isolation label.</summary>
    [Required, MaxLength(64), JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    /// <summary>Gets or sets the download directory as the client sees it.</summary>
    [Required, MaxLength(1024), JsonPropertyName("downloadDirectory")]
    public string DownloadDirectory { get; set; } = string.Empty;

    /// <summary>Gets or sets the same directory as Jellyfin sees it.</summary>
    [Required, MaxLength(1024), JsonPropertyName("localDirectory")]
    public string LocalDirectory { get; set; } = string.Empty;

    /// <summary>Gets or sets an optional credential-free web interface link.</summary>
    [MaxLength(1024), JsonPropertyName("openUrl")]
    public string? OpenUrl { get; set; }

    /// <summary>Gets or sets the ordered path mappings (P5.I2); null keeps the saved mappings.</summary>
    [JsonPropertyName("pathMappings")]
    public PathMappingRequest[]? PathMappings { get; set; }

    /// <summary>
    /// Gets or sets the version of the mappings being replaced (<c>mappingsVersion</c>); required by a PATCH that sends
    /// <c>pathMappings</c>, so a stale copy never replaces newer mappings (final review, finding 4).
    /// </summary>
    [MaxLength(64), JsonPropertyName("mappingsVersion")]
    public string? MappingsVersion { get; set; }

    /// <summary>Gets or sets the revision being replaced; required by PATCH.</summary>
    [JsonPropertyName("revision")]
    public int? Revision { get; set; }
}

/// <summary>One quality profile.</summary>
public sealed record QualityProfileDto(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("qualities")] IReadOnlyList<string> Qualities,
    [property: JsonPropertyName("minimumBytesPerHour"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? MinimumBytesPerHour,
    [property: JsonPropertyName("maximumBytesPerHour"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? MaximumBytesPerHour,
    [property: JsonPropertyName("revision")] int Revision,
    [property: JsonPropertyName("isDefault")] bool IsDefault,
    [property: JsonPropertyName("cutoff"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Cutoff = null,
    [property: JsonPropertyName("upgradeAllowed")] bool UpgradeAllowed = false,
    [property: JsonPropertyName("upgradeMode")] string UpgradeMode = "replace",
    [property: JsonPropertyName("minimumAutoScore"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? MinimumAutoScore = null,
    [property: JsonPropertyName("minimumSeeders"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? MinimumSeeders = null,
    [property: JsonPropertyName("presetId"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] Guid? PresetId = null,
    [property: JsonPropertyName("prefer"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Prefer = null,
    [property: JsonPropertyName("isPhoneProfile")] bool IsPhoneProfile = false);

/// <summary>Quality profile write contract. PATCH must echo the current revision.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class QualityProfileRequest
{
    /// <summary>Gets or sets the unique display name.</summary>
    [Required, MaxLength(128), JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the ordered allowed quality identifiers, best first.</summary>
    [JsonPropertyName("qualities")]
    public string[] Qualities { get; set; } = [];

    /// <summary>Gets or sets the optional minimum size per runtime hour.</summary>
    [Range(1, long.MaxValue), JsonPropertyName("minimumBytesPerHour")]
    public long? MinimumBytesPerHour { get; set; }

    /// <summary>Gets or sets the optional maximum size per runtime hour.</summary>
    [Range(1, long.MaxValue), JsonPropertyName("maximumBytesPerHour")]
    public long? MaximumBytesPerHour { get; set; }

    /// <summary>Gets or sets the quality where upgrades stop; must be one of the allowed qualities (P6.M2).</summary>
    [MaxLength(32), JsonPropertyName("cutoff")]
    public string? Cutoff { get; set; }

    /// <summary>Gets or sets whether automation upgrades titles below the cutoff.</summary>
    [JsonPropertyName("upgradeAllowed")]
    public bool UpgradeAllowed { get; set; }

    /// <summary>Gets or sets <c>replace</c> or <c>add</c>.</summary>
    [JsonPropertyName("upgradeMode")]
    public string UpgradeMode { get; set; } = "replace";

    /// <summary>Gets or sets the minimum score an automatic grab needs.</summary>
    [Range(0, 100000), JsonPropertyName("minimumAutoScore")]
    public int? MinimumAutoScore { get; set; }

    /// <summary>Gets or sets the minimum seeders an automatic grab needs.</summary>
    [Range(0, 100000), JsonPropertyName("minimumSeeders")]
    public int? MinimumSeeders { get; set; }

    /// <summary>
    /// Gets or sets the Prefer field (Phase 12 M30): <c>tvs</c>, <c>everywhere</c> or null for No Preference. A request that
    /// leaves it out keeps the stored value, so an editor that does not know the field (the Dashboard page, an older web)
    /// never clears it.
    /// </summary>
    [JsonPropertyName("prefer")]
    public string? Prefer
    {
        get => prefer;
        set
        {
            prefer = value;
            PreferSet = true;
        }
    }

    /// <summary>Gets a value indicating whether the request carried <see cref="Prefer"/>.</summary>
    [JsonIgnore]
    public bool PreferSet { get; private set; }

    private string? prefer;

    /// <summary>Gets or sets the revision being replaced; required by PATCH.</summary>
    [JsonPropertyName("revision")]
    public int? Revision { get; set; }
}

/// <summary>One quality profile preset shipped with the plugin (P4.FU9); <c>added</c> when a profile with its id exists.</summary>
public sealed record QualityPresetDto(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("isDefaultPreset")] bool IsDefaultPreset,
    [property: JsonPropertyName("qualities")] IReadOnlyList<string> Qualities,
    [property: JsonPropertyName("minimumBytesPerHour"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? MinimumBytesPerHour,
    [property: JsonPropertyName("maximumBytesPerHour"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? MaximumBytesPerHour,
    [property: JsonPropertyName("cutoff"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Cutoff,
    [property: JsonPropertyName("upgradeAllowed")] bool UpgradeAllowed,
    [property: JsonPropertyName("upgradeMode")] string UpgradeMode,
    [property: JsonPropertyName("minimumSeeders"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? MinimumSeeders,
    [property: JsonPropertyName("added")] bool Added,
    [property: JsonPropertyName("prefer"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Prefer = null,
    [property: JsonPropertyName("isPhonesPreset")] bool IsPhonesPreset = false);

/// <summary>One preset that Add Preset Profiles left out, with why: <c>already_added</c> or <c>name_in_use</c>.</summary>
public sealed record QualityPresetSkippedDto(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("reason")] string Reason);

/// <summary>What Add Preset Profiles did.</summary>
public sealed record QualityPresetsAddedDto(
    [property: JsonPropertyName("added")] IReadOnlyList<QualityPresetDto> Added,
    [property: JsonPropertyName("skipped")] IReadOnlyList<QualityPresetSkippedDto> Skipped,
    [property: JsonPropertyName("defaultQualityProfileId"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] Guid? DefaultQualityProfileId,
    [property: JsonPropertyName("message")] string Message);

/// <summary>The implemented quality vocabulary for the profile editor.</summary>
public sealed record QualityDefinitionDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("resolution")] string Resolution);

/// <summary>
/// Acquisition defaults and readiness. <c>enabled</c> is the same as <c>ready</c> since the "Allow grabs" switch was removed
/// (user, 2026-11-25): grabs are allowed whenever acquisition is ready. It stays for older webs and scripts that read it.
/// </summary>
public sealed record AcquisitionSettingsDto(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("downloadClientId"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] Guid? DownloadClientId,
    [property: JsonPropertyName("defaultQualityProfileId"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] Guid? DefaultQualityProfileId,
    [property: JsonPropertyName("revision")] int Revision,
    [property: JsonPropertyName("ready")] bool Ready,
    [property: JsonPropertyName("blockers")] IReadOnlyList<string> Blockers,
    [property: JsonPropertyName("holdSeconds")] int HoldSeconds,
    [property: JsonPropertyName("seedProtectionMatchesClient")] bool SeedProtectionMatchesClient,
    [property: JsonPropertyName("qualities")] IReadOnlyList<QualityDefinitionDto> Qualities,
    [property: JsonPropertyName("phoneProfileId"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] Guid? PhoneProfileId = null);

/// <summary>Acquisition defaults write contract.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class AcquisitionSettingsRequest
{
    /// <summary>
    /// Gets or sets the retired "Allow grabs" switch (user, 2026-11-25). Accepted and ignored, so a save from an older web or
    /// script that still sends it is not refused.
    /// </summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    /// <summary>Gets or sets the selected download client.</summary>
    [JsonPropertyName("downloadClientId")]
    public Guid? DownloadClientId { get; set; }

    /// <summary>Gets or sets the default quality profile.</summary>
    [JsonPropertyName("defaultQualityProfileId")]
    public Guid? DefaultQualityProfileId { get; set; }

    /// <summary>
    /// Gets or sets the quality profile for phones (Phase 12 M30). A request that leaves it out keeps the stored choice, so an
    /// older web's Grabbing save never clears it.
    /// </summary>
    [JsonPropertyName("phoneProfileId")]
    public Guid? PhoneProfileId
    {
        get => phoneProfileId;
        set
        {
            phoneProfileId = value;
            PhoneProfileIdSet = true;
        }
    }

    /// <summary>Gets a value indicating whether the request carried <see cref="PhoneProfileId"/>.</summary>
    [JsonIgnore]
    public bool PhoneProfileIdSet { get; private set; }

    private Guid? phoneProfileId;

    /// <summary>Gets or sets the revision being replaced.</summary>
    [JsonPropertyName("revision")]
    public int? Revision { get; set; }
}

/// <summary>
/// What a key field's Test may send (ds.t9): a key (and for Prowlarr an address) typed but not saved. It is tested as given and
/// never stored; a test without it tests the saved values, so callers that send no body keep working.
/// </summary>
public sealed class KeyTestRequest
{
    /// <summary>Gets or sets the typed key or token, or null to test the saved one.</summary>
    [JsonPropertyName("apiKey"), MaxLength(4096)]
    public string? ApiKey { get; set; }

    /// <summary>Gets or sets the typed address (Prowlarr only), or null to test the saved one.</summary>
    [JsonPropertyName("baseUrl"), MaxLength(2048)]
    public string? BaseUrl { get; set; }

    /// <summary>The typed key, trimmed, or null when none was typed.</summary>
    [JsonIgnore]
    public string? TypedKey => string.IsNullOrWhiteSpace(ApiKey) ? null : ApiKey.Trim();
}

/// <summary>A bounded, credential-free connection test result.</summary>
public sealed record ConnectionTestDto(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("version"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Version,
    [property: JsonPropertyName("apiVersion"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ApiVersion,
    [property: JsonPropertyName("source"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Source = null);

/// <summary>A Prowlarr source; the API key is write-only (P7.S9).</summary>
public sealed record ProwlarrSourceDto(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("baseUrl")] string BaseUrl,
    [property: JsonPropertyName("apiKeyConfigured")] bool ApiKeyConfigured,
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("syncIntervalMinutes")] int SyncIntervalMinutes,
    [property: JsonPropertyName("lastSyncAt"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTime? LastSyncAt,
    [property: JsonPropertyName("lastSyncOutcome"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? LastSyncOutcome,
    [property: JsonPropertyName("lastError"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? LastError,
    [property: JsonPropertyName("consecutiveEmptySyncs")] int ConsecutiveEmptySyncs,
    [property: JsonPropertyName("indexerCount")] int IndexerCount,
    [property: JsonPropertyName("revision")] int Revision);

/// <summary>
/// One download client Prowlarr knows, as the Download Client step offers it (P6.FU1). Never a password: Prowlarr masks
/// it, and the plugin does not read it. <c>kind</c> and <c>baseUrl</c> are set only for a client this plugin can drive.
/// </summary>
public sealed record ProwlarrDownloadClientDto(
    [property: JsonPropertyName("implementation")] string Implementation,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("host"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Host,
    [property: JsonPropertyName("port"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? Port,
    [property: JsonPropertyName("useSsl")] bool UseSsl,
    [property: JsonPropertyName("urlBase"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? UrlBase,
    [property: JsonPropertyName("username"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Username,
    [property: JsonPropertyName("kind"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Kind,
    [property: JsonPropertyName("baseUrl"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? BaseUrl);

/// <summary>Prowlarr's download clients, the read's outcome code, and this server's private default gateway, if any (P6.FU1).</summary>
public sealed record ProwlarrDownloadClientsDto(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("clients")] IReadOnlyList<ProwlarrDownloadClientDto> Clients,
    [property: JsonPropertyName("gateway"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Gateway);

/// <summary>Creates or replaces a Prowlarr source.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ProwlarrSourceRequest
{
    /// <summary>Gets or sets the unique name; optional: a new source is called "Prowlarr", and an edit without one keeps its name.</summary>
    [MaxLength(64), JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>Gets or sets the base URL, without credentials or query.</summary>
    [Required, MaxLength(1024), JsonPropertyName("baseUrl")]
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the API key change.</summary>
    [JsonPropertyName("apiKey")]
    public SecretChangeRequest ApiKey { get; set; } = new();

    /// <summary>Gets or sets whether the scheduled sync runs.</summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>Gets or sets the minutes between scheduled syncs.</summary>
    [Range(15, 10080), JsonPropertyName("syncIntervalMinutes")]
    public int SyncIntervalMinutes { get; set; } = 360;

    /// <summary>Gets or sets the revision the change was made against.</summary>
    [JsonPropertyName("revision")]
    public int? Revision { get; set; }
}

/// <summary>One model of the TVs catalogue and whether it is ticked (Phase 12 M30).</summary>
public sealed record TvModelDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("year")] int Year,
    [property: JsonPropertyName("webOS")] string WebOs,
    [property: JsonPropertyName("dolbyVision")] bool DolbyVision,
    [property: JsonPropertyName("hdr10Plus")] bool Hdr10Plus,
    [property: JsonPropertyName("hlg")] bool Hlg,
    [property: JsonPropertyName("ddPlusAtmos")] bool DdPlusAtmos,
    [property: JsonPropertyName("dts")] bool Dts,
    [property: JsonPropertyName("trueHd")] bool TrueHd,
    [property: JsonPropertyName("selected")] bool Selected);

/// <summary>The TVs catalogue with the ticked models (Phase 12 M30).</summary>
public sealed record TvModelsDto(
    [property: JsonPropertyName("models")] IReadOnlyList<TvModelDto> Models,
    [property: JsonPropertyName("selected")] IReadOnlyList<string> Selected,
    [property: JsonPropertyName("revision")] int Revision);

/// <summary>The TVs write contract: the ticked model ids and the revision being replaced.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class TvModelsRequest
{
    /// <summary>Gets or sets the ticked model ids.</summary>
    [JsonPropertyName("selected")]
    public string[] Selected { get; set; } = [];

    /// <summary>Gets or sets the revision being replaced.</summary>
    [JsonPropertyName("revision")]
    public int? Revision { get; set; }
}

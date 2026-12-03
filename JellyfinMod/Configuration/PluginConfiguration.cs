using MediaBrowser.Model.Plugins;

namespace JellyfinMod;

/// <summary>Whose completed playback starts a retention window.</summary>
public enum WatchedUserMode
{
    /// <summary>Every user with access to the library must finish the media.</summary>
    AllUsers = 0,

    /// <summary>One administrator-selected user must finish the media.</summary>
    SelectedUser = 1,

    /// <summary>The first user with access to finish the media starts the window.</summary>
    AnyUser = 2
}

/// <summary>
/// Plugin settings. Serialized as XML by the host, so no Dictionary&lt;,&gt; members.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Gets or sets the TMDB API Read Access Token used for discovery. Stays server-side.</summary>
    public string TmdbReadAccessToken { get; set; } = string.Empty;

    /// <summary>Gets or sets the TMDB API key used for discovery. Stays server-side.</summary>
    public string TmdbApiKey { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether retention may delete media files.</summary>
    public bool RetentionEnabled { get; set; }

    /// <summary>Gets or sets how many days after finishing a title its file is reclaimed.</summary>
    public int ReclaimAfterDays { get; set; } = 14;

    /// <summary>
    /// Gets or sets a test-only retention window in minutes that replaces every day window when above zero.
    /// </summary>
    /// <remarks>Not shown in the Dashboard; set it in the XML of an isolated test instance only.</remarks>
    public int RetentionTestWindowMinutes { get; set; }

    /// <summary>
    /// Gets or sets the address ratings are fetched from instead of MDBList's own (P9, plan decision 6).
    /// </summary>
    /// <remarks>
    /// Not shown on any page; set it in the XML of an isolated test instance only, to point at a boundary server. Empty
    /// means <c>https://api.mdblist.com</c>. Only an absolute http(s) address without credentials, query or fragment is
    /// honoured, and the ratings settings report <c>providerOverride</c> while it is set.
    /// </remarks>
    public string RatingsProviderBaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a test-only pace for JellyfinMod's Trakt sync in minutes (Phase 14): when above zero it replaces the
    /// 10-minute wait after a watch Trakt missed and the 15-minute first retry (then doubling, at most 24 times it), and every
    /// retry wait of the Trakt client is a thirtieth.
    /// </summary>
    /// <remarks>Not shown anywhere; set it in the XML of an isolated test instance only.</remarks>
    public int TraktExportTestMinutes { get; set; }

    /// <summary>Gets or sets whose watched state starts the retention window.</summary>
    public WatchedUserMode RetentionWatchedUserMode { get; set; } = WatchedUserMode.AllUsers;

    /// <summary>Gets or sets the selected Jellyfin user when SelectedUser mode is active.</summary>
    public Guid? RetentionSelectedUserId { get; set; }

    /// <summary>Gets or sets a value indicating whether favourites are exempt from retention.</summary>
    public bool ExemptFavourites { get; set; } = true;

    /// <summary>Gets or sets the Transmission RPC endpoint used for read-only seed checks.</summary>
    public string TransmissionRpcUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional Transmission RPC username.</summary>
    public string TransmissionUsername { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional Transmission RPC password.</summary>
    /// <remarks>Write-only: a submitted value moves to the secret store and this field is saved empty.</remarks>
    public string TransmissionPassword { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether the plugin replaces the Jellyfin interface at <c>/web</c>.
    /// </summary>
    /// <remarks>
    /// On by default, in every shape (accepted user decision 7, 2026-09-20): installing the plugin is how an
    /// operator asks for this interface, so it applies as soon as the web root is writable. Turning it off
    /// restores the host's own document; the interface stays reachable at <c>/web-mod</c> either way.
    /// </remarks>
    public bool UiTakeoverEnabled { get; set; } = true;

    /// <summary>
    /// Gets or sets how many days a superseded web bundle stays reachable after a plugin upgrade (P7.S3).
    /// </summary>
    /// <remarks>
    /// A television app holds the page it loaded until it is fully closed and reopened, so deleting the old
    /// bundle the moment a new one arrives would break a running client for no gain.
    /// </remarks>
    public int WebBundleGraceDays { get; set; } = 14;

    /// <summary>
    /// Gets or sets the TV libraries an administrator turned placeholders off for (P1.FU24). Every other TV library, a new one
    /// included, shows its missing aired episodes as Jellyfin items: on by default (user, 2026-10-15: "Show missing episodes -
    /// should be enabled by default. That's the point.").
    /// </summary>
    /// <remarks>An older configuration's opt-in list (<c>PlaceholderLibraryIds</c>, only ever on a local test environment) is an
    /// unknown element the XML reader skips.</remarks>
    public Guid[] PlaceholderDisabledLibraryIds { get; set; } = [];

    /// <summary>
    /// Gets or sets whether the one-time clean-up of the stubs line's <c>.disc</c> stubs has removed them all (P1.FU30, review
    /// P1-1); until it has, it runs at every start before any placeholder item is made.
    /// </summary>
    public bool PlaceholderStubsRemoved { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether JellyfinMod finds skip times on TheIntroDB (IDB1). On by default (plan Q4).
    /// Off stops every lookup and keeps the times already found.
    /// </summary>
    public bool IntroDbEnabled { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether TheIntroDB's intro times become Intro segments.</summary>
    public bool IntroDbIntro { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether TheIntroDB's recap times become Recap segments.</summary>
    public bool IntroDbRecap { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether TheIntroDB's credits times become Outro segments.</summary>
    public bool IntroDbCredits { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether TheIntroDB's preview times become Preview segments.</summary>
    public bool IntroDbPreview { get; set; } = true;

    /// <summary>Gets or sets after how many days a title with skip times is asked again (spread ±25 %).</summary>
    public int IntroDbRefreshDays { get; set; } = 30;

    /// <summary>Gets or sets the secret-store reference for the optional TheIntroDB API key (write-only).</summary>
    public string? IntroDbApiKeyRef { get; set; }

    /// <summary>
    /// Gets or sets when JellyfinMod borrowed the stock TheIntroDB plugin's API key (UTC), or null when it never did (IDB4). Once
    /// set it never borrows again, even after the key is changed or cleared.
    /// </summary>
    public DateTime? IntroDbKeyBorrowedAt { get; set; }

    /// <summary>
    /// Gets or sets the secret-store reference the borrowed key was stored under; while <see cref="IntroDbApiKeyRef"/> is still
    /// this one, Settings says the key was borrowed.
    /// </summary>
    public string? IntroDbKeyBorrowedRef { get; set; }

    /// <summary>
    /// Gets or sets the other media segment providers JellyfinMod already turned off for Movies and Shows (IDB5). A name here is
    /// never turned off again, so one the administrator turns back on stays on.
    /// </summary>
    public string[] IntroDbOtherProvidersHandled { get; set; } = [];

    /// <summary>Gets or sets the TheIntroDB settings' revision; a save against an older one is refused.</summary>
    public int IntroDbRevision { get; set; } = 1;

    /// <summary>
    /// Gets or sets the address TheIntroDB is reached at instead of <c>https://api.theintrodb.org/v4</c>.
    /// </summary>
    /// <remarks>Not shown anywhere; set it in the XML of an isolated test instance only, to point at a boundary server.</remarks>
    public string IntroDbBaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a test-only refresh in seconds: when above zero it replaces the days a title with skip times waits before
    /// it is asked again, without the spread.
    /// </summary>
    /// <remarks>Not shown anywhere; set it in the XML of an isolated test instance only.</remarks>
    public int IntroDbTestRefreshSeconds { get; set; }

    /// <summary>Gets or sets the secret-store reference for the TMDB Read Access Token (user decision 3).</summary>
    public string? TmdbReadAccessTokenRef { get; set; }

    /// <summary>Gets or sets the secret-store reference for the TMDB API key.</summary>
    public string? TmdbApiKeyRef { get; set; }

    /// <summary>Gets or sets the secret-store reference for the Transmission RPC password.</summary>
    public string? TransmissionPasswordRef { get; set; }
}

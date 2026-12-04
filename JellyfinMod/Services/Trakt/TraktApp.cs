using System.Collections.Concurrent;

namespace JellyfinMod.Services.Trakt;

/// <summary>
/// JellyfinMod's one Trakt app (Phase 14, D188 option A). <c>ClientId</c> and <c>ClientSecret</c> are generated at build time
/// (the <c>JfmodTraktApp</c> target in the project) from the build environment or the repository's ignored <c>.env</c>;
/// both are empty in a build without them, and then nobody can connect (Settings › Trakt says so).
/// <c>StockClientId</c> and <c>StockClientSecret</c> (D298) are the stock Trakt plugin's own public app, built in the same way:
/// a sign-in borrowed from that plugin belongs to its app, so it is renewed and used with that app's id.
/// </summary>
internal static partial class TraktApp
{
    /// <summary>The app name a borrowed sign-in is saved with.</summary>
    internal const string Stock = "stock";

    // Which app each access token in use belongs to, so a call sends that app's id (only borrowed tokens are listed). A renewal
    // does not forget the old token: a call made with it may still be on its way and must carry its app's id.
    private static readonly ConcurrentDictionary<string, byte> StockTokens = new(StringComparer.Ordinal);

    /// <summary>Gets a value indicating whether this build carries JellyfinMod's own Trakt app.</summary>
    internal static bool HasOwn => ClientId.Length > 0 && ClientSecret.Length > 0;

    /// <summary>Gets a value indicating whether anyone can connect: JellyfinMod's own app, or else the stock plugin's.</summary>
    internal static bool IsBuiltIn => HasOwn || CanCarryOver;

    /// <summary>
    /// The app a new connection uses (user, 2026-12-02: "for now use stock app"): JellyfinMod's own once a build carries it,
    /// else the stock plugin's (<see cref="Stock"/>). Its sign-ins are renewed with the same app.
    /// </summary>
    internal static string? ConnectApp => HasOwn ? null : Stock;

    /// <summary>Gets a value indicating whether this build can borrow sign-ins from the stock plugin.</summary>
    internal static bool CanCarryOver => StockClientId.Length > 0 && StockClientSecret.Length > 0;

    /// <summary>The client id and secret of an app: <see cref="Stock"/> or JellyfinMod's own (any other value).</summary>
    internal static (string Id, string Secret) Credentials(string? app) =>
        app == Stock ? (StockClientId, StockClientSecret) : (ClientId, ClientSecret);

    /// <summary>Remembers that an access token belongs to the stock plugin's app.</summary>
    internal static void RememberStock(string accessToken) => StockTokens.TryAdd(accessToken, 0);

    /// <summary>Forgets an access token that is no longer used.</summary>
    internal static void Forget(string? accessToken)
    {
        if (accessToken is not null) StockTokens.TryRemove(accessToken, out _);
    }

    /// <summary>The <c>trakt-api-key</c> for a call made with this access token (or none).</summary>
    internal static string KeyFor(string? accessToken) =>
        accessToken is not null && StockTokens.ContainsKey(accessToken) || !HasOwn ? StockClientId : ClientId;
}

namespace JellyfinMod.Services.Trakt;

/// <summary>
/// JellyfinMod's one Trakt app (Phase 14, D188 option A). <c>ClientId</c> and <c>ClientSecret</c> are generated at build time
/// (the <c>JfmodTraktApp</c> target in the project) from the build environment or the repository's ignored <c>.env</c>;
/// both are empty in a build without them, and then nobody can connect (Settings › Trakt says so).
/// </summary>
internal static partial class TraktApp
{
    /// <summary>Gets a value indicating whether this build carries a Trakt app.</summary>
    internal static bool IsBuiltIn => ClientId.Length > 0 && ClientSecret.Length > 0;
}

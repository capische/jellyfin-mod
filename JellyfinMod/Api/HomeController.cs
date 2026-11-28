using JellyfinMod.Api.Contracts;
using JellyfinMod.Data;
using JellyfinMod.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace JellyfinMod.Api;

/// <summary>
/// Home's New Releases (nr.t2, plan NEW-RELEASES.md §2–§3), built by <see cref="NewReleasesBuilder"/> and kept per user by
/// <see cref="NewReleasesCache"/>. Read-only; the user comes from authentication only.
/// </summary>
[ApiController, Authorize, Route("JellyfinMod/Home")]
public sealed class HomeController(DatabaseInitializer readiness, LibraryAccess access, NewReleasesCache cache) : ControllerBase
{
    /// <summary>
    /// One card per show, newest release first (ties by series name), the first <paramref name="limit"/> (0 for every card) and the
    /// total. <paramref name="upcoming"/> adds the same shows' episodes still to air, for the Calendar view. Server-Timing says
    /// whether the answer came from memory (<c>cache;desc=hit</c>) or was built (<c>cache;desc=miss</c>, with each step's time).
    /// </summary>
    [HttpGet("NewReleases")]
    public async Task<ActionResult<NewReleasesResult>> NewReleases([FromQuery] int limit = 20, [FromQuery] bool upcoming = false,
        CancellationToken cancellationToken = default)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        if (limit < 0) return BadRequest();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var (build, hit) = await cache.GetAsync(user, upcoming, cancellationToken).ConfigureAwait(false);
        Response.Headers["Server-Timing"] = hit
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"cache;desc=hit, total;dur={clock.ElapsedMilliseconds}")
            : "cache;desc=miss, " + build.Timing;
        var answer = build.Result;
        return limit == 0 || answer.Items.Count <= limit ? answer : answer with { Items = answer.Items.Take(limit).ToList() };
    }
}

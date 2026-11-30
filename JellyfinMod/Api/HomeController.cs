using System.Globalization;
using JellyfinMod.Api.Contracts;
using JellyfinMod.Data;
using JellyfinMod.Services;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace JellyfinMod.Api;

/// <summary>
/// Home's rows built on the server and kept per user by <see cref="HomeRowsCache"/>: New Releases (nr.t2, plan NEW-RELEASES.md
/// §2–§3, <see cref="NewReleasesBuilder"/>), Continue Watching and Start Watching (nr.t5, <see cref="HomeRowsBuilder"/>). Read-only;
/// the user comes from authentication only. Server-Timing says whether the answer came from memory (<c>cache;desc=hit</c>) or was
/// built (<c>cache;desc=miss</c>, with each step's time).
/// </summary>
[ApiController, Authorize, Route("JellyfinMod/Home")]
public sealed class HomeController(DatabaseInitializer readiness, LibraryAccess access, HomeRowsCache cache) : ControllerBase
{
    /// <summary>
    /// One card per show, newest release first (ties by series name), the first <paramref name="limit"/> (0 for every card) and the
    /// total. <paramref name="upcoming"/> adds the same shows' episodes still to air, for the Calendar view.
    /// </summary>
    [HttpGet("NewReleases")]
    public async Task<ActionResult<NewReleasesResult>> NewReleases([FromQuery] int limit = 20, [FromQuery] bool upcoming = false,
        CancellationToken cancellationToken = default)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        if (limit < 0) return BadRequest();
        var read = await ReadAsync(user, HomeRow.NewReleases, upcoming ? "upcoming" : "", async (services, owner, token) =>
        {
            var build = await services.GetRequiredService<NewReleasesBuilder>().BuildAsync(owner, upcoming, token).ConfigureAwait(false);
            return new HomeAnswer(build.Result, build.Timing);
        }, cancellationToken).ConfigureAwait(false);
        if (read is not { Answer: var answer }) return Busy();
        var result = (NewReleasesResult)answer.Result;
        return limit == 0 || result.Items.Count <= limit ? result : result with { Items = result.Items.Take(limit).ToList() };
    }

    /// <summary>
    /// Continue Watching (nr.t5): resume points and Next Up merged, newest first, at most 24, as <c>/Items</c> answers each item. The
    /// client's settings are the parameters: which feeds Home shows (<paramref name="resume"/>, <paramref name="nextUp"/>), its Next
    /// Up cutoff day (<c>YYYY-MM-DD</c>, from "Max days in Next Up") and rewatching.
    /// </summary>
    [HttpGet("ContinueWatching")]
    public async Task<ActionResult<QueryResult<BaseItemDto>>> ContinueWatching([FromQuery] bool resume = true, [FromQuery] bool nextUp = true,
        [FromQuery] string? nextUpDateCutoff = null, [FromQuery] bool rewatching = false, CancellationToken cancellationToken = default)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        DateTime? cutoff = null;
        if (!string.IsNullOrEmpty(nextUpDateCutoff))
        {
            if (!DateTime.TryParseExact(nextUpDateCutoff, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                return BadRequest();
            cutoff = day;
        }

        var parameters = string.Create(CultureInfo.InvariantCulture, $"{resume}|{nextUp}|{nextUpDateCutoff}|{rewatching}");
        var read = await ReadAsync(user, HomeRow.ContinueWatching, parameters, (services, owner, _) =>
            Task.FromResult(services.GetRequiredService<HomeRowsBuilder>().ContinueWatching(owner, resume, nextUp, cutoff, rewatching)),
            cancellationToken).ConfigureAwait(false);
        if (read is not { Answer: var answer }) return Busy();
        return (QueryResult<BaseItemDto>)answer.Result;
    }

    /// <summary>
    /// Start Watching (nr.t5): the Latest items on disk of the movie and TV libraries Home shows (<paramref name="libraryIds"/>,
    /// comma-separated; only those the user can read are read), newest added first, one card per title and per series, at most 24.
    /// </summary>
    [HttpGet("StartWatching")]
    public async Task<ActionResult<QueryResult<BaseItemDto>>> StartWatching([FromQuery] string? libraryIds = null,
        CancellationToken cancellationToken = default)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        var ids = new List<Guid>();
        foreach (var value in (libraryIds ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Guid.TryParse(value, out var id)) return BadRequest();
            ids.Add(id);
        }

        ids = ids.Distinct().Order().ToList();
        var read = await ReadAsync(user, HomeRow.StartWatching, string.Join(',', ids.Select(id => id.ToString("N"))), (services, owner, _) =>
            Task.FromResult(services.GetRequiredService<HomeRowsBuilder>().StartWatching(owner, ids)), cancellationToken).ConfigureAwait(false);
        if (read is not { Answer: var answer }) return Busy();
        return (QueryResult<BaseItemDto>)answer.Result;
    }

    private ObjectResult Busy()
    {
        Response.Headers.RetryAfter = "1";
        return StatusCode(503, "Home's row changed while it was built; ask again");
    }

    /// <summary>The row, or null when every build was made old during it: the request then gets 503 with a Retry-After of 1 s.</summary>
    private async Task<(HomeAnswer Answer, bool Hit)?> ReadAsync(Jellyfin.Database.Implementations.Entities.User user, HomeRow row,
        string parameters, Func<IServiceProvider, Jellyfin.Database.Implementations.Entities.User, CancellationToken, Task<HomeAnswer>> build,
        CancellationToken cancellationToken)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        (HomeAnswer Answer, bool Hit) read;
        try
        {
            read = await cache.GetAsync(user, row, parameters, build, cancellationToken).ConfigureAwait(false);
        }
        catch (HomeRowBusyException)
        {
            return null;
        }

        Response.Headers["Server-Timing"] = read.Hit
            ? string.Create(CultureInfo.InvariantCulture, $"cache;desc=hit, total;dur={clock.ElapsedMilliseconds}")
            : "cache;desc=miss, " + read.Answer.Timing;
        return read;
    }
}

using System.Globalization;
using JellyfinMod.Api.Contracts;
using JellyfinMod.Data;
using Jellyfin.Data.Enums;
using JellyfinMod.Services;
using JellyfinMod.Services.Ratings;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Library;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using User = Jellyfin.Database.Implementations.Entities.User;

namespace JellyfinMod.Api;

/// <summary>
/// Home's rows built on the server and kept per user by <see cref="HomeRowsCache"/>: New Releases (nr.t2, plan NEW-RELEASES.md
/// §2–§3, <see cref="NewReleasesBuilder"/>), Continue Watching and Start Watching (nr.t5, <see cref="HomeRowsBuilder"/>), and the
/// first screen's one answer, which holds them (ip.23). Read-only;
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
        if (Told(await NewReleasesAsync(user, upcoming, cancellationToken).ConfigureAwait(false)) is not NewReleasesResult result) return Busy();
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
        if (!TryCutoff(nextUpDateCutoff, out var cutoff)) return BadRequest();
        var read = await ContinueWatchingAsync(user, resume, nextUp, nextUpDateCutoff, cutoff, rewatching, cancellationToken).ConfigureAwait(false);
        return Told(read) is QueryResult<BaseItemDto> row ? row : Busy();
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
        if (ParseIds(libraryIds) is not { } ids) return BadRequest();
        return Told(await StartWatchingAsync(user, ids, cancellationToken).ConfigureAwait(false)) is QueryResult<BaseItemDto> row ? row : Busy();
    }

    /// <summary>
    /// What Home's first screen needs, in one answer (ip.23), so a TV does not ask one thing after another before it may draw: the
    /// server's information, the user and their libraries, the rows and the hero's ratings. Each part is what its own request answers
    /// for this user: the rows from the same cache and parameters, the rest from the host's own services. A row that is not ready
    /// within <see cref="RowWait"/> (its first build after a restart) is left out and still finishes, for its own request to find.
    /// </summary>
    /// <remarks>The user's display preferences are not here: the host has no service that answers them as its request does.</remarks>
    [HttpGet("FirstScreen")]
    public async Task<ActionResult<FirstScreenResult>> FirstScreen([FromServices] ISystemManager system, [FromServices] IUserManager users,
        [FromServices] IUserViewManager views, [FromServices] IDtoService dto, [FromServices] ILibraryManager library,
        [FromServices] ModDbContext database, [FromServices] RatingsStore ratings, [FromQuery] bool resume = true, [FromQuery] bool nextUp = true,
        [FromQuery] string? nextUpDateCutoff = null, [FromQuery] bool rewatching = false, [FromQuery] bool latest = true,
        [FromQuery] string? libraryIds = null, CancellationToken cancellationToken = default)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        if (!TryCutoff(nextUpDateCutoff, out var cutoff) || ParseIds(libraryIds) is not { } ids) return BadRequest();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        // The same user and libraries for all three rows.
        _access = cache.AccessOf(user);
        // Side by side, and not ended with this request: a row that is late is kept for the next one.
        var continuing = InTimeAsync(() => ContinueWatchingAsync(user, resume, nextUp, nextUpDateCutoff, cutoff, rewatching, CancellationToken.None));
        var starting = latest ? InTimeAsync(() => StartWatchingAsync(user, ids, CancellationToken.None)) : Task.FromResult<HomeRead?>(null);
        var releases = latest ? InTimeAsync(() => NewReleasesAsync(user, true, CancellationToken.None)) : Task.FromResult<HomeRead?>(null);

        // UserViewsController.GetUserViews and its fields.
        var options = new DtoOptions();
        options.Fields = [.. options.Fields, ItemFields.PrimaryImageAspectRatio, ItemFields.DisplayPreferencesId];
        // One call for them all, as there: their child counts are then one read, not one a library.
        var libraries = dto.GetBaseItemDtos(views.GetUserViews(new UserViewQuery { User = user }) ?? [], options, user);
        var answer = new FirstScreenResult
        {
            PublicInfo = system.GetPublicSystemInfo(Request), SystemInfo = system.GetSystemInfo(Request),
            User = users.GetUserDto(user, HttpContext.GetNormalizedRemoteIP().ToString()), Views = new QueryResult<BaseItemDto>(libraries)
        };
        var hostMs = clock.ElapsedMilliseconds;

        var settings = await ratings.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        var rows = await Task.WhenAll(continuing, starting, releases).ConfigureAwait(false);
        answer = answer with
        {
            RatingsDefaults = RatingsController.Defaults(settings), ContinueWatching = rows[0]?.Answer.Result,
            StartWatching = rows[1]?.Answer.Result, NewReleases = rows[2]?.Answer.Result
        };
        // The hero: the first of Continue Watching that plays (`HomeHero.tsx`).
        var hero = (answer.ContinueWatching as QueryResult<BaseItemDto>)?.Items
            .FirstOrDefault(item => item.IsPlaceHolder != true && item.Type is BaseItemKind.Movie or BaseItemKind.Episode);
        if (settings.Enabled && hero is not null &&
            await RatingsController.ItemRatingsAsync(user, hero.Id, library, access, database, ratings, cancellationToken).ConfigureAwait(false) is { } heroRatings)
            answer = answer with { Ratings = new FirstScreenRatings(hero.Id, heroRatings) };
        Response.Headers["Server-Timing"] = string.Create(CultureInfo.InvariantCulture,
            $"host;dur={hostMs}, {Step("continue", rows[0])}, {Step("start", rows[1])}, {Step("releases", rows[2])}, total;dur={clock.ElapsedMilliseconds}");
        return answer;

        static string Step(string name, HomeRead? read) => read is null ? $"{name};desc=none" :
            string.Create(CultureInfo.InvariantCulture, $"{name};desc={(read.Hit ? "hit" : "miss")};dur={read.Milliseconds}");
    }

    /// <summary>How long the first screen waits for a row: the rest of its answer must not come late for one row's first build.</summary>
    private static readonly TimeSpan RowWait = TimeSpan.FromMilliseconds(400);

    /// <summary>The row when it is ready in time, else null; a row that failed answers for itself on its own request.</summary>
    private static async Task<HomeRead?> InTimeAsync(Func<Task<HomeRead?>> read)
    {
        try
        {
            return await Task.Run(read).WaitAsync(RowWait).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return null;
        }
    }

    private Task<HomeRead?> NewReleasesAsync(User user, bool upcoming, CancellationToken cancellationToken) =>
        ReadAsync(user, HomeRow.NewReleases, upcoming ? "upcoming" : "", async (services, owner, token) =>
        {
            var build = await services.GetRequiredService<NewReleasesBuilder>().BuildAsync(owner, upcoming, token).ConfigureAwait(false);
            return new HomeAnswer(build.Result, build.Timing);
        }, cancellationToken);

    private Task<HomeRead?> ContinueWatchingAsync(User user, bool resume, bool nextUp, string? cutoffDay, DateTime? cutoff, bool rewatching,
        CancellationToken cancellationToken) =>
        ReadAsync(user, HomeRow.ContinueWatching, string.Create(CultureInfo.InvariantCulture, $"{resume}|{nextUp}|{cutoffDay}|{rewatching}"),
            (services, owner, _) => Task.FromResult(services.GetRequiredService<HomeRowsBuilder>().ContinueWatching(owner, resume, nextUp, cutoff, rewatching)),
            cancellationToken);

    private Task<HomeRead?> StartWatchingAsync(User user, IReadOnlyList<Guid> ids, CancellationToken cancellationToken) =>
        ReadAsync(user, HomeRow.StartWatching, string.Join(',', ids.Select(id => id.ToString("N"))),
            (services, owner, _) => Task.FromResult(services.GetRequiredService<HomeRowsBuilder>().StartWatching(owner, ids)), cancellationToken);

    /// <summary>The cutoff day (<c>YYYY-MM-DD</c>, or none); false when it is not one.</summary>
    private static bool TryCutoff(string? text, out DateTime? cutoff)
    {
        cutoff = null;
        if (string.IsNullOrEmpty(text)) return true;
        if (!DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) return false;
        cutoff = day;
        return true;
    }

    /// <summary>The comma-separated library ids in order, null when one is not an id.</summary>
    private static List<Guid>? ParseIds(string? text)
    {
        var ids = new List<Guid>();
        foreach (var value in (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Guid.TryParse(value, out var id)) return null;
            ids.Add(id);
        }

        return ids.Distinct().Order().ToList();
    }

    private ObjectResult Busy()
    {
        Response.Headers.RetryAfter = "1";
        return StatusCode(503, "Home's row changed while it was built; ask again");
    }

    // What the rows are checked against, when one request reads them all; else each row reads it.
    private string? _access;

    /// <summary>The row, or null when every build was made old during it: the request then gets 503 with a Retry-After of 1 s.</summary>
    private async Task<HomeRead?> ReadAsync(User user, HomeRow row, string parameters,
        Func<IServiceProvider, User, CancellationToken, Task<HomeAnswer>> build, CancellationToken cancellationToken)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var (answer, hit) = await cache.GetAsync(user, row, parameters, build, cancellationToken, _access).ConfigureAwait(false);
            return new HomeRead(answer, hit, clock.ElapsedMilliseconds);
        }
        catch (HomeRowBusyException)
        {
            return null;
        }
    }

    /// <summary>A row's own answer, its time told in Server-Timing; null when there is none.</summary>
    private object? Told(HomeRead? read)
    {
        if (read is null) return null;
        Response.Headers["Server-Timing"] = read.Hit
            ? string.Create(CultureInfo.InvariantCulture, $"cache;desc=hit, total;dur={read.Milliseconds}")
            : "cache;desc=miss, " + read.Answer.Timing;
        return read.Answer.Result;
    }

    private sealed record HomeRead(HomeAnswer Answer, bool Hit, long Milliseconds);
}

using JellyfinMod.Api.Contracts;
using JellyfinMod.Data;
using JellyfinMod.Services;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace JellyfinMod.Api;

/// <summary>What the Free Up Space page lists (disk space). Administrators only: it names other users' plays. Read-only.</summary>
[ApiController, Authorize(Policy = Policies.RequiresElevation), Route("JellyfinMod/DiskSpace")]
public sealed class DiskSpaceController(DatabaseInitializer readiness, LibraryAccess access, DiskSpaceTitles titles, DiskSpaceReader reader) : ControllerBase
{
    /// <summary>Lists the disks that hold movie and TV libraries.</summary>
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<LibraryDiskDto>>> Disks(CancellationToken cancellationToken) =>
        readiness.IsReady ? Ok(await reader.DisksAsync(cancellationToken).ConfigureAwait(false)) : StatusCode(503);

    /// <summary>Lists the movies and seasons on the disk downloads land on, watched longest ago first.</summary>
    [HttpGet("Titles")]
    public async Task<ActionResult<DiskSpaceTitlesDto>> Titles(CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        return await titles.BuildAsync(user, cancellationToken) is { } result ? result : StatusCode(503);
    }
}

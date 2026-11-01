using JellyfinMod.Api.Contracts;
using JellyfinMod.Data;
using JellyfinMod.Services;
using JellyfinMod.Services.Trakt;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace JellyfinMod.Api;

/// <summary>
/// JellyfinMod's own Trakt sign-in (Phase 14, T1, D186): each signed-in person connects his/her own Trakt account with the
/// device code, sees and changes only his/her own account (the user is read from authentication, never from the request);
/// administrators also see everyone's accounts, disconnect them and turn the stock Trakt plugin off. No answer carries a token.
/// </summary>
[ApiController, Authorize, Route("JellyfinMod/Trakt")]
public sealed class TraktAccountController(
    TraktAccounts accounts,
    TraktStockPlugin stock,
    TraktSyncService sync,
    TraktActivityLog activity,
    DatabaseInitializer readiness,
    LibraryAccess access,
    IUserManager users,
    IAuthorizationService authorization) : ControllerBase
{
    /// <summary>The signed-in person's Trakt state.</summary>
    /// <response code="200">The state.</response>
    /// <response code="401">No signed-in user.</response>
    [HttpGet("Me")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<TraktMeDto>> GetMe(CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        var account = await accounts.GetAsync(user.Id, cancellationToken).ConfigureAwait(false);
        // While someone looks, a sign-in whose renewal is due is renewed and the profile read again (at most daily
        // otherwise), in the background; never while the stock plugin is loaded.
        if (account is { State: not "reconnect" } && !stock.IsLoaded &&
            (DateTime.UtcNow >= account.RefreshAt || account.ProfileReadAt is null || DateTime.UtcNow - account.ProfileReadAt > TimeSpan.FromDays(1)))
        {
            _ = Task.Run(() => accounts.RefreshProfileAsync(user.Id, CancellationToken.None), CancellationToken.None);
        }

        var admin = await IsAdminAsync().ConfigureAwait(false);
        var connecting = accounts.Connecting(user.Id);
        var libraries = access.GetLibraries(user, "movie").Concat(access.GetLibraries(user, "series"))
            .Select(folder => new TraktLibraryDto(folder.Id, folder.Name)).ToList();
        var rows = account is null ? [] : await activity.ReadForAsync(user.Id, 500).ConfigureAwait(false);
        return new TraktMeDto(
            TraktApp.IsBuiltIn,
            admin ? stock.State : null,
            stock.IsLoaded,
            user.Username,
            admin,
            account is null ? null : ToDto(account, sync.IsRunning(user.Id)),
            connecting is null ? null : new TraktConnectingDto(connecting.UserCode, connecting.VerificationUrl, connecting.ExpiresAt),
            accounts.Outcome(user.Id),
            libraries,
            rows.Select(row => new TraktActivityRowDto(Utc(row.At), row.Title, row.Code, row.Kind, row.Direction, row.State, row.Detail)).ToList(),
            (int)TraktSyncService.Quiet.TotalMinutes);
    }

    /// <summary>Starts connecting the signed-in person: asks Trakt for a code, then waits for his/her approval on trakt.tv.</summary>
    /// <response code="200">The code is shown; the state is returned.</response>
    /// <response code="409"><c>error</c>: <c>no_app</c> (no Trakt app in this build), <c>unreachable</c> or <c>refused</c>.</response>
    [HttpPost("Me/Connect")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<TraktMeDto>> Connect(CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        var error = await accounts.StartConnectAsync(user.Id, cancellationToken).ConfigureAwait(false);
        if (error is not null) return Conflict(new { error });
        return await GetMe(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Cancels the signed-in person's sign-in in progress.</summary>
    /// <response code="204">Cancelled (or nothing was in progress).</response>
    [HttpDelete("Me/Connect")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public ActionResult CancelConnect()
    {
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        accounts.CancelConnect(user.Id);
        return NoContent();
    }

    /// <summary>Changes the signed-in person's Trakt options; only the named ones change.</summary>
    /// <param name="request">The options to change.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <response code="200">The resulting state.</response>
    /// <response code="404">The person is not connected.</response>
    [HttpPut("Me/Options")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TraktMeDto>> PutOptions([FromBody] TraktOptionsDto request, CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        var mine = access.GetLibraries(user, "movie").Concat(access.GetLibraries(user, "series")).Select(folder => folder.Id).ToHashSet();
        var found = await accounts.UpdateAsync(user.Id, row =>
        {
            row.SendWatches = request.SendWatches ?? row.SendWatches;
            row.BringWatches = request.BringWatches ?? row.BringWatches;
            row.Scrobble = request.Scrobble ?? row.Scrobble;
            row.MarkWatched = request.MarkWatched ?? row.MarkWatched;
            row.MarkUnwatched = request.MarkUnwatched ?? row.MarkUnwatched;
            row.SendMissing = request.SendMissing ?? row.SendMissing;
            row.RemoveUnwatched = request.RemoveUnwatched ?? row.RemoveUnwatched;
            row.ImportWatched = request.ImportWatched ?? row.ImportWatched;
            row.ImportProgress = request.ImportProgress ?? row.ImportProgress;
            row.ImportUnwatched = request.ImportUnwatched ?? row.ImportUnwatched;
            row.Collection = request.Collection ?? row.Collection;
            row.CollectionKeep = request.CollectionKeep ?? row.CollectionKeep;
            row.CollectionDetails = request.CollectionDetails ?? row.CollectionDetails;
            row.DetailedLogs = request.DetailedLogs ?? row.DetailedLogs;
            if (request.ExcludedLibraries is { } excluded)
            {
                // Only the person's own libraries can be switched off.
                var ids = excluded.Where(mine.Contains).Distinct().ToList();
                row.ExcludedLibraryIds = ids.Count == 0 ? null : string.Join(',', ids);
            }
        }, cancellationToken).ConfigureAwait(false);
        if (!found) return NotFound();
        return await GetMe(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sync Now: brings the person's watches from Trakt and sends those Trakt is missing (joins a sync already running).</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <response code="202">Started, or already running.</response>
    /// <response code="409"><c>error</c>: <c>stock_plugin</c> (the Trakt plugin is loaded), <c>not_connected</c> or <c>reconnect</c>.</response>
    [HttpPost("Me/Sync")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<TraktMeDto>> SyncNow(CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        var refusal = await sync.SyncNowAsync(user.Id, cancellationToken).ConfigureAwait(false);
        if (refusal is not null) return Conflict(new { error = refusal });
        var me = await GetMe(cancellationToken).ConfigureAwait(false);
        return Accepted(me.Value);
    }

    /// <summary>Disconnects the signed-in person: revokes the sign-in at Trakt and forgets the tokens and his/her Trakt options.</summary>
    /// <response code="204">Disconnected.</response>
    /// <response code="404">The person was not connected.</response>
    [HttpDelete("Me")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Disconnect(CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var user = access.GetUser(User);
        if (user is null) return Unauthorized();
        return await accounts.DisconnectAsync(user.Id, cancellationToken).ConfigureAwait(false) ? NoContent() : NotFound();
    }

    /// <summary>Everyone on this server with a Trakt account. Administrators only.</summary>
    /// <response code="200">The accounts.</response>
    [HttpGet("Accounts")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<List<TraktPersonDto>>> GetAccounts(CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var rows = await accounts.ListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(row => (row, user: users.GetUserById(row.UserId))).Where(pair => pair.user is not null)
            .OrderBy(pair => pair.user!.Username, StringComparer.OrdinalIgnoreCase)
            .Select(pair => new TraktPersonDto(pair.row.UserId, pair.user!.Username, pair.row.TraktUsername, pair.row.AvatarUrl, pair.row.State,
                Utc(pair.row.StateSince)))
            .ToList();
    }

    /// <summary>Disconnects someone's Trakt account. Administrators only.</summary>
    /// <param name="userId">The Jellyfin user.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <response code="204">Disconnected.</response>
    /// <response code="404">That user has no Trakt account.</response>
    [HttpDelete("Accounts/{userId:guid}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> DisconnectAccount([FromRoute] Guid userId, CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        return await accounts.DisconnectAsync(userId, cancellationToken).ConfigureAwait(false) ? NoContent() : NotFound();
    }

    /// <summary>Turns the stock Trakt plugin off (as the Dashboard's Disable); it stops at the next restart. Administrators only.</summary>
    /// <response code="200"><c>state</c>: the plugin's state afterwards (<c>turned_off</c> until the restart).</response>
    [HttpPost("StockPlugin")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult TurnOffStockPlugin()
    {
        stock.TurnOff();
        return Ok(new { state = stock.State });
    }

    private async Task<bool> IsAdminAsync() =>
        (await authorization.AuthorizeAsync(User, Policies.RequiresElevation).ConfigureAwait(false)).Succeeded;

    private static TraktAccountDto ToDto(TraktAccount row, bool syncing) => new(
        row.TraktUsername,
        row.AvatarUrl,
        row.State,
        Utc(row.StateSince),
        Utc(row.ConnectedAt),
        row.LastSyncAt is { } last ? Utc(last) : null,
        new TraktOptionsDto
        {
            SendWatches = row.SendWatches,
            BringWatches = row.BringWatches,
            Scrobble = row.Scrobble,
            MarkWatched = row.MarkWatched,
            MarkUnwatched = row.MarkUnwatched,
            SendMissing = row.SendMissing,
            RemoveUnwatched = row.RemoveUnwatched,
            ImportWatched = row.ImportWatched,
            ImportProgress = row.ImportProgress,
            ImportUnwatched = row.ImportUnwatched,
            Collection = row.Collection,
            CollectionKeep = row.CollectionKeep,
            CollectionDetails = row.CollectionDetails,
            DetailedLogs = row.DetailedLogs,
            ExcludedLibraries = (row.ExcludedLibraryIds ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(id => Guid.TryParse(id, out var guid) ? guid : Guid.Empty).Where(id => id != Guid.Empty).ToList()
        },
        row.LastSyncSent,
        row.LastSyncBrought,
        row.LastSyncError,
        row.NextSyncAt is { } next ? Utc(next) : null,
        syncing,
        row.FirstSyncDone);

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}

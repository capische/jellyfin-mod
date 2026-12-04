using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using JellyfinMod.Data;
using MediaBrowser.Common.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services.Trakt;

/// <summary>A sign-in in progress: the code the person enters on trakt.tv, and until when it works.</summary>
/// <param name="UserCode">The code to enter.</param>
/// <param name="VerificationUrl">Where to enter it (trakt.tv/activate).</param>
/// <param name="ExpiresAt">When the code stops working, in UTC.</param>
public sealed record TraktConnecting(string UserCode, string VerificationUrl, DateTime ExpiresAt);

/// <summary>
/// Each person's own Trakt sign-in (Phase 14, T1): the device flow for the signed-in user, the tokens in the secret store,
/// their refresh, the profile and Disconnect. Refresh rule (fixing the stock plugin's 2026-10-07 incident): refresh when
/// the saved time is reached, one refresh at a time per account (refresh tokens rotate), never blank the old tokens first;
/// Trakt not answering keeps both tokens and tries again at the next use; only Trakt refusing the refresh (400/401) moves
/// the account to <c>reconnect</c>, which pauses only that person.
/// </summary>
public sealed class TraktAccounts(
    IServiceScopeFactory scopes,
    AcquisitionSecretStore secrets,
    TraktClient trakt,
    TraktStockPlugin stock,
    TimeProvider time,
    IApplicationPaths paths,
    ILogger<TraktAccounts> logger)
{
    private const string RedirectUri = "urn:ietf:wg:oauth:2.0:oob";
    private readonly ConcurrentDictionary<Guid, (TraktConnecting View, CancellationTokenSource Cancel)> _connecting = new();
    private readonly ConcurrentDictionary<Guid, string> _outcomes = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();
    private readonly object _borrowedGate = new();

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>Gets the person's sign-in in progress, or null.</summary>
    public TraktConnecting? Connecting(Guid userId) => _connecting.TryGetValue(userId, out var pending) ? pending.View : null;

    /// <summary>
    /// Gets how the person's last sign-in ended without linking: <c>denied</c> (refused on trakt.tv), <c>used</c> (the code was
    /// used elsewhere), <c>expired</c>, <c>failed</c> (Trakt answered something else); null when none.
    /// </summary>
    public string? Outcome(Guid userId) => _outcomes.GetValueOrDefault(userId);

    /// <summary>Reads the person's account row, or null.</summary>
    public async Task<TraktAccount?> GetAsync(Guid userId, CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ModDbContext>();
        return await database.TraktAccounts.AsNoTracking().FirstOrDefaultAsync(row => row.UserId == userId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads every account row (administrators' list).</summary>
    public async Task<List<TraktAccount>> ListAsync(CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ModDbContext>();
        return await database.TraktAccounts.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Changes the person's options; only the named ones change.</summary>
    public async Task<bool> UpdateAsync(Guid userId, Action<TraktAccount> change, CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ModDbContext>();
        var row = await database.TraktAccounts.FirstOrDefaultAsync(account => account.UserId == userId, cancellationToken).ConfigureAwait(false);
        if (row is null) return false;
        change(row);
        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Asks Trakt for a code and starts waiting for the person's approval in the background (polling at Trakt's interval).
    /// A sign-in already in progress for this person is replaced.
    /// </summary>
    /// <returns>Null when the code is shown; <c>no_app</c> when this build has no Trakt app; <c>unreachable</c> or
    /// <c>refused</c> when Trakt did not give a code.</returns>
    public async Task<string?> StartConnectAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (!TraktApp.IsBuiltIn) return "no_app";
        CancelConnect(userId);
        _outcomes.TryRemove(userId, out _);
        var app = TraktApp.ConnectApp;
        var answer = await trakt.SendAsync(HttpMethod.Post, "/oauth/device/code", new { client_id = TraktApp.Credentials(app).Id }, null, cancellationToken).ConfigureAwait(false);
        if (answer.Status == 0) return "unreachable";
        var deviceCode = answer.Body?["device_code"]?.GetValue<string>();
        var userCode = answer.Body?["user_code"]?.GetValue<string>();
        if (IsAppRefused(answer)) await AppRefusedAsync().ConfigureAwait(false);
        if (!answer.Ok || deviceCode is null || userCode is null) return "refused";
        var url = answer.Body?["verification_url"]?.GetValue<string>() ?? "https://trakt.tv/activate";
        var expiresIn = answer.Body?["expires_in"]?.GetValue<int>() ?? 600;
        var interval = Math.Max(1, answer.Body?["interval"]?.GetValue<int>() ?? 5);
        var view = new TraktConnecting(userCode, url, Now.AddSeconds(expiresIn));
        var cancel = new CancellationTokenSource();
        _connecting[userId] = (view, cancel);
        _ = Task.Run(() => PollAsync(userId, app, deviceCode, interval, view, cancel), CancellationToken.None);
        return null;
    }

    /// <summary>Stops waiting for the person's approval; the code shown is forgotten.</summary>
    public void CancelConnect(Guid userId)
    {
        if (_connecting.TryRemove(userId, out var pending)) pending.Cancel.Cancel();
    }

    /// <summary>
    /// The person's access token for a Trakt call, refreshed first when its time has come. Null when the person is not
    /// linked or must reconnect.
    /// </summary>
    public async Task<string?> AccessTokenAsync(Guid userId, CancellationToken cancellationToken)
    {
        var gate = _locks.GetOrAdd(userId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var scope = scopes.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<ModDbContext>();
            var row = await database.TraktAccounts.FirstOrDefaultAsync(account => account.UserId == userId, cancellationToken).ConfigureAwait(false);
            if (row is null || row.State == "reconnect") return null;
            var saved = ReadTokens(await secrets.GetAsync(row.TokenRef, cancellationToken).ConfigureAwait(false));
            var tokens = Current(userId, saved, row.RefreshAt, out var refreshAt);
            if (tokens is null) return null;
            if (tokens.Value.App == TraktApp.Stock) TraktApp.RememberStock(tokens.Value.Access);
            try
            {
                await FollowAsync(database, row, saved, tokens, refreshAt).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
            {
                // The copy follows at a later call; this one goes on with the file's pair.
                logger.LogWarning(error, "JellyfinMod could not save the newer borrowed Trakt sign-in of user {UserId}", userId);
            }

            // While the stock plugin runs, a borrowed sign-in is its to renew (D298): a renewal here would sign that plugin out.
            if (Now < refreshAt || (tokens.Value is { Borrowed: true, Own: false } && stock.IsLoaded)) return tokens.Value.Access;

            var app = TraktApp.Credentials(tokens.Value.App);
            // From the moment the refresh is sent nothing is cancelled: once Trakt answers, the old refresh token is spent, so
            // the new pair must reach the secret store and the row whatever the caller does.
            var answer = await trakt.SendAsync(HttpMethod.Post, "/oauth/token", new
            {
                refresh_token = tokens.Value.Refresh,
                client_id = app.Id,
                client_secret = app.Secret,
                redirect_uri = RedirectUri,
                grant_type = "refresh_token"
            }, null, CancellationToken.None).ConfigureAwait(false);
            if (answer.Ok && ParseTokens(answer.Body, tokens.Value.App, tokens.Value.Borrowed) is { } fresh)
            {
                // A borrowed sign-in stays with the stock plugin's app (D298): its renewal belongs to that app. The old access token
                // keeps its app: a call made with it may still be on its way.
                if (tokens.Value.App == TraktApp.Stock) TraktApp.RememberStock(fresh.Access);
                // The new pair is saved before the old one is removed and before it is used, so a failure in between never
                // leaves the account without a working refresh token.
                var oldRef = row.TokenRef;
                row.TokenRef = await secrets.AddAsync(fresh.Json, CancellationToken.None).ConfigureAwait(false);
                row.RefreshAt = fresh.RefreshAt;
                await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
                await secrets.RemoveAsync(oldRef, CancellationToken.None).ConfigureAwait(false);
                logger.LogInformation("JellyfinMod renewed the Trakt sign-in of user {UserId}", userId);
                return fresh.Access;
            }

            if (answer.Status is 400 or 401 && answer.Body?["error"]?.GetValue<string>() != "invalid_client")
            {
                // Trakt refused the refresh token (invalid_grant; not the app, invalid_client): only now is the sign-in gone. This person pauses until
                // he/she connects again; everyone else goes on.
                var oldRef = row.TokenRef;
                row.TokenRef = null;
                row.State = "reconnect";
                row.StateSince = Now;
                await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
                await secrets.RemoveAsync(oldRef, CancellationToken.None).ConfigureAwait(false);
                logger.LogWarning("Trakt refused to renew the sign-in of user {UserId}; he/she has to connect again", userId);
                await NotifyAsync(userId, "Connect Trakt again",
                    "Trakt did not renew your sign-in, so nothing is sent or brought for you until you connect again.", CancellationToken.None).ConfigureAwait(false);
                return null;
            }

            if (IsAppRefused(answer)) await AppRefusedAsync().ConfigureAwait(false);
            // Trakt could not be reached or failed: both tokens are kept and the refresh is tried again at the next use.
            logger.LogInformation("The Trakt sign-in of user {UserId} could not be renewed now (status {Status}); kept, tried again later", userId, answer.Status);
            return tokens.Value.Access;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// While the stock plugin runs it renews a borrowed pair (D298), and nothing here asks for a token: the sync loop calls this so
    /// the copy in the secret store follows <c>Trakt.xml</c>. Renews and sends nothing; a failure is logged and tried at the next pass.
    /// </summary>
    public async Task FollowStockAsync(Guid userId, CancellationToken cancellationToken)
    {
        var gate = _locks.GetOrAdd(userId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var scope = scopes.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<ModDbContext>();
            var row = await database.TraktAccounts.FirstOrDefaultAsync(account => account.UserId == userId, cancellationToken).ConfigureAwait(false);
            if (row is null || row.State == "reconnect") return;
            var saved = ReadTokens(await secrets.GetAsync(row.TokenRef, cancellationToken).ConfigureAwait(false));
            await FollowAsync(database, row, saved, Current(userId, saved, row.RefreshAt, out var refreshAt), refreshAt).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
        {
            // Tried again at the next pass; the other people go on.
            logger.LogWarning(error, "JellyfinMod could not save the newer borrowed Trakt sign-in of user {UserId}", userId);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// A borrowed pair the stock plugin renewed (<see cref="Current"/> read a newer one from its <c>Trakt.xml</c>): the copy is
    /// saved, so it is never a spent refresh token once the file's entry is gone. The same order as a renewal, never cancelled; a
    /// failed save removes the new copy again and leaves the row as it was.
    /// </summary>
    private async Task FollowAsync(ModDbContext database, TraktAccount row, (string Access, string Refresh, string? App, bool Own, bool Borrowed)? saved,
        (string Access, string Refresh, string? App, bool Own, bool Borrowed)? tokens, DateTime refreshAt)
    {
        if (saved is not { } copy || tokens is not { } file || (copy.Access == file.Access && copy.Refresh == file.Refresh)) return;
        var (copyRef, copyAt) = (row.TokenRef, row.RefreshAt);
        var newRef = await secrets.AddAsync(TokenJson(file.Access, file.Refresh, TraktApp.Stock, own: false, borrowed: true), CancellationToken.None).ConfigureAwait(false);
        try
        {
            (row.TokenRef, row.RefreshAt) = (newRef, refreshAt);
            await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            (row.TokenRef, row.RefreshAt) = (copyRef, copyAt);
            await secrets.RemoveAsync(newRef, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        await secrets.RemoveAsync(copyRef, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Reads the person's Trakt username and avatar again (renewing the sign-in first when due).</summary>
    public async Task RefreshProfileAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (stock.IsLoaded) return;
        var token = await AccessTokenAsync(userId, cancellationToken).ConfigureAwait(false);
        if (token is null) return;
        var answer = await trakt.SendAsync(HttpMethod.Get, "/users/settings", null, token, cancellationToken).ConfigureAwait(false);
        if (answer.Status == 0) return;
        await UpdateAsync(userId, row =>
        {
            if (answer.Status == 423)
            {
                if (row.State != "locked") (row.State, row.StateSince) = ("locked", Now);
                return;
            }

            if (!answer.Ok) return;
            (row.TraktUsername, row.AvatarUrl) = Profile(answer.Body);
            row.ProfileReadAt = Now;
            if (row.State == "locked") (row.State, row.StateSince) = ("linked", Now);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Disconnects the person: revokes the sign-in at Trakt (best effort), deletes the tokens and the account row with the
    /// person's Trakt options. Nothing changes on Trakt or in Jellyfin otherwise.
    /// </summary>
    /// <returns>False when the person had no account.</returns>
    public async Task<bool> DisconnectAsync(Guid userId, CancellationToken cancellationToken)
    {
        CancelConnect(userId);
        _outcomes.TryRemove(userId, out _);
        var gate = _locks.GetOrAdd(userId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var scope = scopes.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<ModDbContext>();
            var row = await database.TraktAccounts.FirstOrDefaultAsync(account => account.UserId == userId, cancellationToken).ConfigureAwait(false);
            if (row is null) return false;
            var tokens = Current(userId, ReadTokens(await secrets.GetAsync(row.TokenRef, cancellationToken).ConfigureAwait(false)), row.RefreshAt, out _);
            // While the stock plugin runs, a borrowed sign-in is also its own: JellyfinMod only forgets its copy.
            if (tokens is not null && !(tokens.Value is { Borrowed: true, Own: false } && stock.IsLoaded))
            {
                var app = TraktApp.Credentials(tokens.Value.App);
                var answer = await trakt.SendAsync(HttpMethod.Post, "/oauth/revoke",
                    new { token = tokens.Value.Access, client_id = app.Id, client_secret = app.Secret }, null, cancellationToken).ConfigureAwait(false);
                if (!answer.Ok) logger.LogInformation("Trakt did not confirm revoking the sign-in of user {UserId} (status {Status})", userId, answer.Status);
                TraktApp.Forget(tokens.Value.Access);
            }

            database.TraktAccounts.Remove(row);
            await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await secrets.RemoveAsync(row.TokenRef, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("JellyfinMod disconnected Trakt for user {UserId}", userId);
            // A Disconnect is never undone by a later borrow of the stock plugin's sign-in (D298: once per person).
            try
            {
                RememberBorrowed(userId);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(error, "JellyfinMod could not note the Trakt Disconnect of user {UserId} for the borrow", userId);
            }

            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Whether the person's sign-in was borrowed from the stock Trakt plugin (D298) and still uses its app.</summary>
    public async Task<bool> IsBorrowedAsync(TraktAccount account, CancellationToken cancellationToken) =>
        ReadTokens(await secrets.GetAsync(account.TokenRef, cancellationToken).ConfigureAwait(false))?.Borrowed == true;

    /// <summary>
    /// Borrows the sign-ins people had in the stock Trakt plugin (D298), with no step from them: for every person with an entry in
    /// that plugin's saved settings and no JellyfinMod account, the tokens are checked with one profile read (renewed once when
    /// Trakt refuses the access token) and become the person's account, renewed from now on with the stock plugin's own app.
    /// From the very first start, also while that plugin is loaded: then JellyfinMod renews and revokes nothing (two holders of
    /// one single-use refresh token would sign each other out) and <see cref="Current"/> follows that plugin's renewals. Each person is
    /// borrowed once: a Disconnect is not undone at the next start. A sign-in whose renewal Trakt refuses (<c>invalid_grant</c>)
    /// leaves the account in <c>reconnect</c>, so the person is asked to connect again; any other failure leaves the person for the
    /// next pass.
    /// </summary>
    /// <param name="exists">Whether a Jellyfin user still exists: an entry of a deleted user is never borrowed.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>False when a person could not be checked because Trakt did not answer or the check failed (try again later).</returns>
    public async Task<bool> BorrowStockSignInsAsync(Func<Guid, bool> exists, CancellationToken cancellationToken)
    {
        if (!TraktApp.CanCarryOver) return true;
        var done = BorrowedOnce();
        // Not readable now (the stock plugin, or the placeholder guard through it, is saving the file): tried again later.
        if (OldSignIns() is not { } signIns) return false;
        var complete = true;
        foreach (var old in signIns)
        {
            if (done.Contains(old.UserId) || !exists(old.UserId)) continue;
            try
            {
                // A person who already has an account is noted too, so a later Disconnect is not undone by a borrow.
                if (await GetAsync(old.UserId, cancellationToken).ConfigureAwait(false) is not null)
                {
                    RememberBorrowed(old.UserId);
                    continue;
                }

                if (await BorrowAsync(old, cancellationToken).ConfigureAwait(false) == "unreachable")
                {
                    complete = false;
                    continue;
                }

                RememberBorrowed(old.UserId);
            }
            catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
            {
                // One person's failure never stops the others; he/she is tried again at the next pass.
                logger.LogWarning(error, "JellyfinMod could not borrow the Trakt plugin's sign-in of user {UserId}; tried again later", old.UserId);
                complete = false;
            }
        }

        return complete;
    }

    private string BorrowedFile => Path.Combine(paths.DataPath, "jellyfinmod", "trakt-borrowed.txt");

    private HashSet<Guid> BorrowedOnce()
    {
        try
        {
            return ReadBorrowed();
        }
        catch (IOException)
        {
            return [];
        }
    }

    private HashSet<Guid> ReadBorrowed() => File.Exists(BorrowedFile)
        ? File.ReadAllLines(BorrowedFile).Select(line => Guid.TryParse(line, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToHashSet()
        : [];

    /// <summary>
    /// Whether the person is still to be borrowed, read again right before the account is written: a Disconnect or a Connect
    /// during the pass (after its first look) wins. Throws when the file cannot be read now (the person is tried again later).
    /// </summary>
    private async Task<bool> StillToBorrowAsync(Guid userId, CancellationToken cancellationToken)
    {
        bool noted;
        lock (_borrowedGate) noted = ReadBorrowed().Contains(userId);
        return !noted && await GetAsync(userId, cancellationToken).ConfigureAwait(false) is null;
    }

    /// <summary>Notes the person as handled by the borrow (borrowed, skipped for an account of his/her own, or disconnected).</summary>
    private void RememberBorrowed(Guid userId)
    {
        lock (_borrowedGate)
        {
            // Read without the fallback: a file that cannot be read now is never overwritten with only this person.
            var done = ReadBorrowed();
            if (!done.Add(userId)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(BorrowedFile)!);
            File.WriteAllLines(BorrowedFile, done.Select(id => id.ToString("N")));
        }
    }

    /// <returns><c>linked</c>, <c>skipped</c> (disconnected or connected meanwhile), <c>expired</c> (Trakt refused the grant: left in reconnect) or <c>unreachable</c> (anything else:
    /// tried again later).</returns>
    private async Task<string> BorrowAsync((Guid UserId, string Access, string Refresh, DateTime RefreshAt) old, CancellationToken cancellationToken)
    {
        TraktApp.RememberStock(old.Access);
        var profile = await trakt.SendAsync(HttpMethod.Get, "/users/settings", null, old.Access, cancellationToken).ConfigureAwait(false);
        var tokens = (old.Access, old.Refresh, RefreshAt: old.RefreshAt > Now ? old.RefreshAt : Now, Json: TokenJson(old.Access, old.Refresh, TraktApp.Stock, own: false, borrowed: true));
        if (profile.Status == 0)
        {
            TraktApp.Forget(old.Access);
            return "unreachable";
        }

        if (profile.Status == 401)
        {
            TraktApp.Forget(old.Access);
            // The stock plugin renews its own sign-in at its next call; it is borrowed at a later pass.
            if (stock.IsLoaded) return "unreachable";
            // The access token ran out: renew it once with the stock plugin's app.
            var app = TraktApp.Credentials(TraktApp.Stock);
            // From the moment the refresh is sent nothing is cancelled (the old refresh token is spent once Trakt answers).
            cancellationToken = CancellationToken.None;
            var answer = await trakt.SendAsync(HttpMethod.Post, "/oauth/token", new
            {
                refresh_token = old.Refresh,
                client_id = app.Id,
                client_secret = app.Secret,
                redirect_uri = RedirectUri,
                grant_type = "refresh_token"
            }, null, cancellationToken).ConfigureAwait(false);
            // Only Trakt refusing the grant itself means the sign-in is gone; anything else (Trakt down, a refused app) is tried
            // again later, so the one borrow per person is never spent on it.
            if (answer.Body?["error"]?.GetValue<string>() == "invalid_grant")
            {
                return await StillToBorrowAsync(old.UserId, cancellationToken).ConfigureAwait(false) ? await LostAsync(old.UserId, cancellationToken).ConfigureAwait(false) : "skipped";
            }

            if (IsAppRefused(answer)) await AppRefusedAsync().ConfigureAwait(false);
            if (!answer.Ok || ParseTokens(answer.Body, TraktApp.Stock, borrowed: true) is not { } fresh)
            {
                logger.LogWarning("Trakt did not renew the Trakt plugin's sign-in of user {UserId} (status {Status}); tried again later", old.UserId, answer.Status);
                return "unreachable";
            }

            TraktApp.RememberStock(fresh.Access);
            tokens = fresh;
        }
        else if (!profile.Ok && profile.Status != 423)
        {
            TraktApp.Forget(old.Access);
            logger.LogWarning("Trakt did not read the profile of user {UserId} with the Trakt plugin's sign-in (status {Status}); tried again later", old.UserId, profile.Status);
            return "unreachable";
        }

        if (!await StillToBorrowAsync(old.UserId, cancellationToken).ConfigureAwait(false))
        {
            TraktApp.Forget(tokens.Access);
            logger.LogInformation("JellyfinMod did not borrow the Trakt plugin's sign-in of user {UserId}: he/she disconnected or connected meanwhile", old.UserId);
            return "skipped";
        }

        await LinkAsync(old.UserId, tokens, cancellationToken).ConfigureAwait(false);
        logger.LogInformation("JellyfinMod borrowed the Trakt sign-in user {UserId} had in the Trakt plugin", old.UserId);
        await NotifyAsync(old.UserId, "Trakt sign-in borrowed",
            "JellyfinMod now uses your sign-in from the Trakt plugin, so there was no code to enter.", cancellationToken).ConfigureAwait(false);
        return "linked";
    }

    /// <summary>
    /// The person's tokens as they are now: a borrowed pair JellyfinMod has not renewed itself yet is the stock plugin's to renew
    /// while that plugin runs, so the pair in its <c>Trakt.xml</c> (the newest) is used instead of the copy.
    /// </summary>
    private (string Access, string Refresh, string? App, bool Own, bool Borrowed)? Current(
        Guid userId, (string Access, string Refresh, string? App, bool Own, bool Borrowed)? saved, DateTime savedRefreshAt, out DateTime refreshAt)
    {
        refreshAt = savedRefreshAt;
        if (saved is not { App: TraktApp.Stock, Own: false, Borrowed: true }) return saved;
        foreach (var old in (OldSignIns() ?? []).Where(old => old.UserId == userId))
        {
            refreshAt = old.RefreshAt;
            return (old.Access, old.Refresh, TraktApp.Stock, false, true);
        }

        return saved;
    }

    /// <summary>
    /// The person's own System row in the notifications bar (D298; one per person, user 2026-12-02), opening the person's own
    /// Trakt page: written once when a borrow ends or Trakt refuses a renewal (the Home banner is gone), each replacing the last.
    /// A failure to write it never undoes what happened.
    /// </summary>
    private async Task NotifyAsync(Guid userId, string title, string detail, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<ModDbContext>();
            await NotificationStore.SystemAsync(database, "trakt", title, detail, userId: userId, href: "#/catalog/trakt", cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is DbUpdateException or InvalidOperationException)
        {
            logger.LogWarning(error, "JellyfinMod could not write the Trakt notification for user {UserId}", userId);
        }
    }

    /// <summary>
    /// A global System row for administrators only (user, 2026-12-03: "Add restart to finish. Other rows okay."), opening
    /// Settings › Trakt. With <paramref name="once"/>, written only when no such row is kept yet (rows are kept 30 days).
    /// </summary>
    internal async Task NotifyAdminsAsync(string key, string title, string detail, bool once, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<ModDbContext>();
            if (once && await database.Notifications.AnyAsync(row => row.Key == "system:" + key && row.UserId == null, cancellationToken).ConfigureAwait(false)) return;
            await NotificationStore.SystemAsync(database, key, title, detail, section: "trakt", cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is DbUpdateException or InvalidOperationException)
        {
            logger.LogWarning(error, "JellyfinMod could not write the Trakt notification {Key}", key);
        }
    }

    private int _appRefused;

    /// <summary>Trakt answered <c>invalid_client</c>: the app this build uses is refused; administrators are told once per start.</summary>
    private Task AppRefusedAsync() => Interlocked.Exchange(ref _appRefused, 1) == 1 ? Task.CompletedTask :
        NotifyAdminsAsync("trakt-app-refused", "Trakt refuses JellyfinMod's app",
            "Nobody can connect or sync with Trakt until a JellyfinMod build with a working Trakt app is installed.", once: false, CancellationToken.None);

    // A sign-in call Trakt answers 403 (an unknown or unapproved app's key) or invalid_client (a refused app's id or secret).
    private static bool IsAppRefused(TraktAnswer answer) => answer.Status == 403 ||
        (answer.Status is 400 or 401 && answer.Body?["error"]?.GetValue<string>() == "invalid_client");

    /// <summary>A borrowed sign-in Trakt no longer accepts: the person gets an account in <c>reconnect</c> (connect again).</summary>
    private async Task<string> LostAsync(Guid userId, CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ModDbContext>();
        database.TraktAccounts.Add(new TraktAccount { UserId = userId, ConnectedAt = Now, State = "reconnect", StateSince = Now, RefreshAt = Now });
        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        logger.LogWarning("Trakt no longer accepts the sign-in user {UserId} had in the Trakt plugin; he/she has to connect again", userId);
        await NotifyAsync(userId, "Connect Trakt again",
            "Trakt no longer accepts your sign-in from the Trakt plugin, so JellyfinMod could not borrow it.", cancellationToken).ConfigureAwait(false);
        return "expired";
    }

    /// <summary>The people's entries in the stock plugin's saved settings (<c>Trakt.xml</c>); the file is only read. Null when it cannot be read now.</summary>
    private List<(Guid UserId, string Access, string Refresh, DateTime RefreshAt)>? OldSignIns()
    {
        var found = new List<(Guid, string, string, DateTime)>();
        var file = Path.Combine(paths.PluginConfigurationsPath, "Trakt.xml");
        try
        {
            if (!File.Exists(file)) return found;
            var users = XDocument.Load(file).Root?.Element("TraktUsers")?.Elements("TraktUser") ?? [];
            foreach (var user in users)
            {
                if (!Guid.TryParse(user.Element("LinkedMbUserId")?.Value, out var id)) continue;
                var access = user.Element("AccessToken")?.Value;
                var refresh = user.Element("RefreshToken")?.Value;
                if (string.IsNullOrWhiteSpace(access) || string.IsNullOrWhiteSpace(refresh)) continue;
                var refreshAt = DateTime.TryParse(user.Element("AccessTokenExpiration")?.Value, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : Now;
                found.Add((id, access.Trim(), refresh.Trim(), refreshAt));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            logger.LogDebug(error, "JellyfinMod could not read the Trakt plugin's saved sign-ins");
            return null;
        }

        return found;
    }

    private async Task PollAsync(Guid userId, string? app, string deviceCode, int interval, TraktConnecting view, CancellationTokenSource cancel)
    {
        var token = cancel.Token;
        string? outcome = null;
        try
        {
            while (outcome is null)
            {
                await Task.Delay(TimeSpan.FromSeconds(interval), time, token).ConfigureAwait(false);
                if (Now >= view.ExpiresAt)
                {
                    outcome = "expired";
                    break;
                }

                var answer = await trakt.SendAsync(HttpMethod.Post, "/oauth/device/token",
                    new { code = deviceCode, client_id = TraktApp.Credentials(app).Id, client_secret = TraktApp.Credentials(app).Secret }, null, token).ConfigureAwait(false);
                switch (answer.Status)
                {
                    case 200 when ParseTokens(answer.Body, app) is { } tokens:
                        if (app == TraktApp.Stock) TraktApp.RememberStock(tokens.Access);
                        await LinkAsync(userId, tokens, token).ConfigureAwait(false);
                        outcome = "linked";
                        break;
                    case 400: break; // pending: the person has not approved yet
                    case 429: interval++; break; // slow down
                    case 404 or 410: outcome = "expired"; break;
                    case 409: outcome = "used"; break;
                    case 418: outcome = "denied"; break;
                    case 0 or >= 500: break; // Trakt not answering now: keep waiting until the code expires
                    default: outcome = "failed"; break;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error) when (error is DbUpdateException or IOException or InvalidOperationException or JsonException)
        {
            logger.LogWarning(error, "JellyfinMod could not finish the Trakt sign-in of user {UserId}", userId);
            outcome = "failed";
        }

        // Only this sign-in's own entry is removed: a newer Connect may have replaced it meanwhile.
        if (_connecting.TryGetValue(userId, out var current) && ReferenceEquals(current.Cancel, cancel))
        {
            if (outcome != "linked") _outcomes[userId] = outcome!;
            _connecting.TryRemove(new KeyValuePair<Guid, (TraktConnecting, CancellationTokenSource)>(userId, current));
        }

        cancel.Dispose();
    }

    /// <summary>
    /// Saves the pair as the person's account. When that does not finish (a Cancel, a Disconnect, a failed save), the stored pair is
    /// removed again and revoked at Trakt (best effort), unless it is the stock plugin's own pair (borrowed and not renewed here, D298:
    /// that plugin's, or the next borrow pass's). A borrowed pair JellyfinMod renewed itself is revoked: the one in <c>Trakt.xml</c>
    /// is spent, so nothing else could use it. Once the gate is held a Cancel no longer stops the save.
    /// </summary>
    private async Task LinkAsync(Guid userId, (string Access, string Refresh, DateTime RefreshAt, string Json) tokens, CancellationToken cancellationToken)
    {
        string? reference = null;
        var saved = false;
        try
        {
            reference = await secrets.AddAsync(tokens.Json, cancellationToken).ConfigureAwait(false);
            var profile = await trakt.SendAsync(HttpMethod.Get, "/users/settings", null, tokens.Access, cancellationToken).ConfigureAwait(false);
            var gate = _locks.GetOrAdd(userId, static _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var scope = scopes.CreateScope();
                var database = scope.ServiceProvider.GetRequiredService<ModDbContext>();
                var row = await database.TraktAccounts.FirstOrDefaultAsync(account => account.UserId == userId, CancellationToken.None).ConfigureAwait(false);
                var oldRef = row?.TokenRef;
                if (row is null)
                {
                    // A new account starts from the defaults (D188: collection off; older watches only on the first Sync Now).
                    row = new TraktAccount { UserId = userId, ConnectedAt = Now };
                    database.TraktAccounts.Add(row);
                }

                // Reconnecting keeps the person's options and sync state.
                row.TokenRef = reference;
                row.RefreshAt = tokens.RefreshAt;
                row.State = "linked";
                row.StateSince = Now;
                if (profile.Ok)
                {
                    (row.TraktUsername, row.AvatarUrl) = Profile(profile.Body);
                    row.ProfileReadAt = Now;
                }

                await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
                // From here the account holds the pair.
                saved = true;
                await secrets.RemoveAsync(oldRef, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
        catch (Exception) when (!saved)
        {
            await DropUnusedAsync(userId, reference, tokens.Json).ConfigureAwait(false);
            throw;
        }

        logger.LogInformation("JellyfinMod linked user {UserId} to Trakt", userId);
    }

    /// <summary>A pair no account holds: removed from the secret store, and revoked at Trakt unless it is the stock plugin's own. Never throws.</summary>
    private async Task DropUnusedAsync(Guid userId, string? reference, string json)
    {
        try
        {
            await secrets.RemoveAsync(reference, CancellationToken.None).ConfigureAwait(false);
            if (ReadTokens(json) is not { } pair || pair is { Borrowed: true, Own: false }) return;
            var app = TraktApp.Credentials(pair.App);
            var answer = await trakt.SendAsync(HttpMethod.Post, "/oauth/revoke", new { token = pair.Access, client_id = app.Id, client_secret = app.Secret }, null, CancellationToken.None).ConfigureAwait(false);
            if (!answer.Ok) logger.LogInformation("Trakt did not confirm revoking the unused sign-in of user {UserId} (status {Status})", userId, answer.Status);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            logger.LogWarning(error, "JellyfinMod could not remove the unused Trakt sign-in of user {UserId}", userId);
        }
    }

    private (string Access, string Refresh, DateTime RefreshAt, string Json)? ParseTokens(JsonNode? body, string? app, bool borrowed = false)
    {
        var access = body?["access_token"]?.GetValue<string>();
        var refresh = body?["refresh_token"]?.GetValue<string>();
        if (string.IsNullOrEmpty(access) || string.IsNullOrEmpty(refresh)) return null;
        var lifetime = body?["expires_in"]?.GetValue<long>() ?? 7776000;
        // Renewed at 75 % of its life, as the stock plugin does.
        var refreshAt = Now.AddSeconds(Math.Max(1, lifetime * 3 / 4));
        return (access, refresh, refreshAt, TokenJson(access, refresh, app, own: true, borrowed));
    }

    private static string TokenJson(string access, string refresh, string? app, bool own, bool borrowed)
    {
        var values = new Dictionary<string, string> { ["access"] = access, ["refresh"] = refresh };
        if (app == TraktApp.Stock) values["app"] = TraktApp.Stock;
        // JellyfinMod renewed a borrowed pair itself: the stock plugin's saved copy is spent.
        if (app == TraktApp.Stock && own) values["own"] = "1";
        // Borrowed from the stock plugin (D298), not connected here with its app (Settings says which).
        if (borrowed) values["borrowed"] = "1";
        return JsonSerializer.Serialize(values);
    }

    private static (string Access, string Refresh, string? App, bool Own, bool Borrowed)? ReadTokens(string? json)
    {
        if (json is null) return null;
        try
        {
            var values = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            return values is not null && values.TryGetValue("access", out var access) && values.TryGetValue("refresh", out var refresh)
                ? (access, refresh, values.GetValueOrDefault("app"), values.ContainsKey("own"), values.ContainsKey("borrowed")) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static (string? Username, string? Avatar) Profile(JsonNode? body)
    {
        var user = body?["user"];
        var username = user?["username"]?.GetValue<string>();
        var avatar = user?["images"]?["avatar"]?["full"]?.GetValue<string>();
        // Only an http(s) address is kept: it becomes an <img> in the browser.
        if (avatar is not null && !(avatar.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || avatar.StartsWith("http://", StringComparison.OrdinalIgnoreCase))) avatar = null;
        return (username?.Length > 100 ? username[..100] : username, avatar?.Length > 500 ? null : avatar);
    }
}

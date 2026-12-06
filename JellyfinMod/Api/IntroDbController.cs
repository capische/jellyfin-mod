using System.Globalization;
using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations;
using JellyfinMod.Api.Contracts;
using JellyfinMod.Data;
using JellyfinMod.Services;
using JellyfinMod.Services.IntroDb;
using MediaBrowser.Common.Api;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace JellyfinMod.Api;

/// <summary>
/// Settings › TheIntroDB (IDB1): the settings with the write-only key, its Test, Look Again Now, turning the stock TheIntroDB
/// plugin off, and the status line. Administrators only. Nothing here asks TheIntroDB except Test.
/// </summary>
[ApiController, Authorize(Policy = Policies.RequiresElevation), Route("JellyfinMod")]
public sealed class IntroDbController(
    ModDbContext database,
    DatabaseInitializer readiness,
    AcquisitionSecretStore secrets,
    IntroDbClient client,
    IntroDbStockPlugin stock,
    ILibraryManager library,
    ITaskManager tasks,
    TimeProvider clock,
    IDbContextFactory<JellyfinDbContext>? jellyfin = null) : ControllerBase
{
    /// <summary>The key of Jellyfin's own Media Segment Scan task.</summary>
    public const string SegmentScanKey = "TaskExtractMediaSegments";

    private static readonly string ProviderId = IntroDbSegmentProvider.ProviderName.ToLowerInvariant().GetMD5().ToString("N", CultureInfo.InvariantCulture);

    /// <summary>Gets the settings.</summary>
    [HttpGet("Settings/IntroDb")]
    public async Task<ActionResult<IntroDbSettingsDto>> Settings(CancellationToken cancellationToken) => await DtoAsync(Plugin.Instance!.Configuration, cancellationToken);

    /// <summary>
    /// Changes the settings; a field left out stays as it is. When the segment kinds change, every title with skip times is due
    /// at the next scan, so its rows are written again with the new kinds.
    /// </summary>
    [HttpPatch("Settings/IntroDb")]
    public async Task<ActionResult<IntroDbSettingsDto>> PatchSettings(IntroDbSettingsRequest request, CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        await using var settingsMutation = await SettingsMutationGate.AcquireAsync(cancellationToken);
        if (request.Revision is null) return Invalid("revision_required");
        if (ValidateSecret(request.ApiKey) is { } error) return Invalid(error);
        if (request.RefreshDays is < 1 or > 365) return Invalid("invalid_refresh_days", "Look again after 1 to 365 days.");
        var configuration = Plugin.Instance!.Configuration;
        if (request.Revision != configuration.IntroDbRevision) return Conflict(new ProblemDetails
        {
            Status = 409, Type = "revision_conflict", Title = "This configuration changed since it was loaded. Reload and try again."
        });
        // The database first, then the configuration: a database failure leaves the settings as they were.
        var kinds = (configuration.IntroDbIntro, configuration.IntroDbRecap, configuration.IntroDbCredits, configuration.IntroDbPreview);
        var nextKinds = (request.Intro ?? kinds.Item1, request.Recap ?? kinds.Item2, request.Credits ?? kinds.Item3, request.Preview ?? kinds.Item4);
        if (kinds != nextKinds)
        {
            var now = clock.GetUtcNow().UtcDateTime;
            await database.IntroDbLookups.Where(row => row.Outcome == IntroDbOutcomes.Found)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.DueAt, now), cancellationToken);
        }

        Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var userId);
        database.History.Add(new HistoryRecord
        {
            EntryId = Guid.Empty, EventType = "settings_changed", Summary = "Settings changed: TheIntroDB",
            Data = JsonSerializer.Serialize(new { area = "introdb", revision = configuration.IntroDbRevision + 1, userId })
        });
        await database.SaveChangesAsync(cancellationToken);

        var previous = configuration.IntroDbApiKeyRef;
        var keyRef = request.ApiKey.Action switch
        {
            "replace" => await secrets.AddAsync(request.ApiKey.Value!.Trim(), cancellationToken),
            "clear" => null,
            _ => previous
        };
        if (request.Enabled is { } enabled) configuration.IntroDbEnabled = enabled;
        (configuration.IntroDbIntro, configuration.IntroDbRecap, configuration.IntroDbCredits, configuration.IntroDbPreview) = nextKinds;
        if (request.RefreshDays is { } days) configuration.IntroDbRefreshDays = days;
        configuration.IntroDbApiKeyRef = keyRef;
        configuration.IntroDbRevision++;
        Plugin.Instance.UpdateConfiguration(configuration);
        if (previous != configuration.IntroDbApiKeyRef) await secrets.RemoveAsync(previous, CancellationToken.None);
        return await DtoAsync(configuration, cancellationToken);
    }

    /// <summary>
    /// Tests the typed key (a body with <c>apiKey</c>) or the saved one with one real lookup; TheIntroDB has no endpoint that only
    /// checks a key, so a refused key is a 401 or 403 and any other answer from TheIntroDB means it was taken.
    /// </summary>
    [HttpPost("Settings/IntroDb/Test")]
    public async Task<ActionResult<IntroDbTestDto>> Test(
        [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] KeyTestRequest? request, CancellationToken cancellationToken)
    {
        var typed = request?.TypedKey;
        var key = typed ?? await secrets.GetAsync(Plugin.Instance!.Configuration.IntroDbApiKeyRef, cancellationToken);
        if (string.IsNullOrEmpty(key)) return new IntroDbTestDto(false, "not_configured", "No TheIntroDB key is saved yet.");
        var answer = await client.TestAsync(key, cancellationToken);
        return answer.Kind switch
        {
            IntroDbAnswers.Unauthorized => new IntroDbTestDto(false, "unauthorized", "TheIntroDB refused this key. Check it was copied completely."),
            IntroDbAnswers.RateLimited => new IntroDbTestDto(false, "rate_limited", "TheIntroDB asked to wait; try again later."),
            IntroDbAnswers.Unavailable => new IntroDbTestDto(false, "unreachable", "TheIntroDB could not be reached or answered with an error."),
            _ => new IntroDbTestDto(true, "ok", typed is null ? "TheIntroDB accepted the key." : "TheIntroDB accepted this key. Save it to use it.")
        };
    }

    /// <summary>
    /// Look Again Now: forgets every answer without times (nothing submitted, or numbers TheIntroDB refused), so the next scan asks
    /// TheIntroDB again for those titles. A refused title that kept earlier rows is made due rather than forgotten: without a record,
    /// its rows would read as a takeover and wait for the refresh window.
    /// </summary>
    [HttpPost("IntroDb/LookAgain")]
    public async Task<ActionResult<IntroDbLookAgainDto>> LookAgain(CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var now = clock.GetUtcNow().UtcDateTime;
        var due = await database.IntroDbLookups.Where(row => row.Outcome == IntroDbOutcomes.Refused && row.Segments > 0)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.DueAt, now), cancellationToken);
        var forgotten = await database.IntroDbLookups
            .Where(row => (row.Outcome == IntroDbOutcomes.NotFound || row.Outcome == IntroDbOutcomes.Refused) && row.Segments == 0)
            .ExecuteDeleteAsync(cancellationToken);
        return new IntroDbLookAgainDto(due + forgotten);
    }

    /// <summary>Turns the stock TheIntroDB plugin off, as the Dashboard's Disable does; it stops at the next restart of Jellyfin.</summary>
    [HttpPost("IntroDb/StockPlugin")]
    public async Task<ActionResult<IntroDbStatusDto>> TurnOffStock(CancellationToken cancellationToken)
    {
        stock.TurnOff();
        return await Status(cancellationToken);
    }

    /// <summary>The status line and Advanced's lookup facts.</summary>
    [HttpGet("IntroDb/Status")]
    public async Task<ActionResult<IntroDbStatusDto>> Status(CancellationToken cancellationToken)
    {
        if (!readiness.IsReady) return StatusCode(503);
        var configuration = Plugin.Instance!.Configuration;
        // Both numbers count the same set, movies and episodes with a file: rows of virtual (missing) episodes, placeholders or
        // deleted items are left out, so "with times" never exceeds the total.
        var eligibleIds = library.GetItemIds(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode], IsVirtualItem = false, IsPlaceHolder = false, Recursive = true
        }).ToHashSet();
        var eligible = eligibleIds.Count;
        var withTimes = 0;
        if (jellyfin is not null)
        {
            var context = await jellyfin.CreateDbContextAsync(cancellationToken);
            await using (context.ConfigureAwait(false))
            {
                var itemIds = await context.MediaSegments.Where(row => row.SegmentProviderId == ProviderId).Select(row => row.ItemId).Distinct()
                    .ToListAsync(cancellationToken);
                withTimes = itemIds.Count(eligibleIds.Contains);
            }
        }

        var withoutTimes = await database.IntroDbLookups.CountAsync(row => row.Outcome == IntroDbOutcomes.NotFound || row.Outcome == IntroDbOutcomes.Refused,
            cancellationToken);
        var usage = client.Usage(!string.IsNullOrEmpty(configuration.IntroDbApiKeyRef));
        var scan = tasks.ScheduledTasks.ToArray().FirstOrDefault(worker => worker.ScheduledTask?.Key == SegmentScanKey)?.LastExecutionResult;
        var parked = client.Parked;
        return new IntroDbStatusDto(configuration.IntroDbEnabled, stock.State, withTimes, eligible, withoutTimes, usage.Used, usage.Limit,
            Utc(scan?.EndTimeUtc), parked is { } until ? Utc(until.Until) : null, parked?.Reason);
    }

    private async Task<IntroDbSettingsDto> DtoAsync(PluginConfiguration configuration, CancellationToken cancellationToken)
    {
        var borrowed = IntroDbStockPlugin.BorrowedKey(configuration);
        return new(configuration.IntroDbEnabled, configuration.IntroDbIntro, configuration.IntroDbRecap, configuration.IntroDbCredits, configuration.IntroDbPreview,
            configuration.IntroDbRefreshDays, await secrets.HasAsync(configuration.IntroDbApiKeyRef, cancellationToken),
            IntroDbClient.Override(configuration) is not null, configuration.IntroDbRevision, borrowed?.From, borrowed?.At);
    }

    private static DateTime? Utc(DateTime? value) => value is { } at && at != default ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null;

    private static string? ValidateSecret(SecretChangeRequest change) => change.Action switch
    {
        "unchanged" when change.Value is null => null,
        "replace" when !string.IsNullOrWhiteSpace(change.Value) && change.Value.Length <= 1024 => null,
        "clear" when change.Value is null => null,
        _ => "invalid_secret_change"
    };

    private BadRequestObjectResult Invalid(string code, string? message = null) =>
        BadRequest(new ProblemDetails { Status = 400, Type = code, Title = message ?? "The configuration is not valid." });
}

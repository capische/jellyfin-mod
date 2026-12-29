using System.Text.Json;
using JellyfinMod.Data;
using JellyfinMod.Services.Acquisition;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JellyfinMod.Services.Automation;

/// <summary>Prevents two automation runs from overlapping.</summary>
public sealed class AutomationRunGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Gets a value indicating whether a run is active.</summary>
    public bool Busy => _gate.CurrentCount == 0;

    /// <summary>Acquires the run lease immediately when no run is active.</summary>
    public async ValueTask<IAsyncDisposable?> TryAcquireAsync(CancellationToken cancellationToken)
    {
        if (!await _gate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return null;
        return new Lease(_gate);
    }

    private sealed class Lease(SemaphoreSlim gate) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            gate.Release();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Signals that a second automation run was refused without waiting.</summary>
public sealed class AutomationRunAlreadyActiveException : InvalidOperationException
{
    /// <summary>Initializes the stable overlap error.</summary>
    public AutomationRunAlreadyActiveException()
        : base("A JellyfinMod automation run is already active.")
    {
    }
}

/// <summary>
/// One searchable target of a run. <paramref name="Then"/> is searched in the same run when this one finds nothing to grab: the
/// best copy's upgrade behind a copy for phones, so neither can keep the other from being searched (Codex re-review of Phase 12).
/// </summary>
internal sealed record AutomationTarget(Guid TargetId, Entry Entry, Episode? Episode, AcquisitionQualityProfile Profile, bool Inherited,
    UpgradeAssessment? Upgrade, bool PhoneCopy = false, bool PhoneCopyRemoved = false, AutomationTarget? Then = null)
{
    public bool IsUpgrade => Upgrade is { Eligible: true };

    /// <summary>Gets a value indicating whether the target holds a file and needs one: an upgrade or the missing phone copy.</summary>
    public bool OnDisk => IsUpgrade || PhoneCopy;
}

/// <summary>
/// Searches monitored targets on a schedule, within budgets, and grabs the best eligible release through the Phase 4 grab
/// path (P6.M3/M4/M5). It decides and records; Phase 5 imports, Phase 3 deletes and Phase 2 binds. Nothing here writes an
/// entry's file state, a binding or a file.
/// </summary>
public sealed class AutomationRunner(
    ModDbContext database,
    IServiceScopeFactory scopes,
    AutomationRunGate runGate,
    AcquisitionConfiguration configuration,
    DownloadClientDrivers drivers,
    ILibraryManager library,
    UnixFileInspector files,
    TimeProvider time,
    ILogger<AutomationRunner> logger)
{
    /// <summary>The first backoff after an empty search; doubled per empty search up to <see cref="MaxBackoff"/>.</summary>
    public static readonly TimeSpan FirstBackoff = TimeSpan.FromHours(12);

    /// <summary>The longest backoff.</summary>
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromDays(7);

    /// <summary>How long after an automatic grab its entry may not be grabbed again automatically.</summary>
    public static readonly TimeSpan PerEntryGrabWindow = TimeSpan.FromHours(24);

    /// <summary>The most series refreshed from TMDB in one run.</summary>
    public const int MaxRefreshesPerRun = 10;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Runs one batch. A scheduled run that is not due yet (see <c>AutomationIntervalHours</c>) returns null without
    /// recording anything; a manual run always runs.
    /// </summary>
    public async Task<AutomationRun?> RunAsync(string trigger, CancellationToken cancellationToken)
    {
        await using var lease = await runGate.TryAcquireAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new AutomationRunAlreadyActiveException();
        var now = Now;
        // This process holds the gate, so a "running" row belongs to a process that died (the P3.T9 pattern).
        foreach (var stale in await database.AutomationRuns.Where(run => run.Status == AutomationRunStatuses.Running)
                     .ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            stale.Status = AutomationRunStatuses.Interrupted;
            stale.CompletedAt = now;
            stale.Detail = "The process stopped before this run finished.";
        }

        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var settings = await AcquisitionConfiguration.GetSettingsAsync(database, cancellationToken).ConfigureAwait(false);
        if (trigger == "scheduled")
        {
            var last = await database.AutomationRuns.AsNoTracking().Where(run => run.Status != AutomationRunStatuses.Disabled)
                .OrderByDescending(run => run.StartedAt).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (last is not null && last.StartedAt > now - TimeSpan.FromHours(Math.Max(1, settings.AutomationIntervalHours)) &&
                settings.AutomationEnabled)
                return null;
        }

        packsTried.Clear();
        var run = new AutomationRun { Trigger = trigger, StartedAt = now };
        database.AutomationRuns.Add(run);
        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var queries = new Dictionary<Guid, int>();
        try
        {
            if (!settings.AutomationEnabled)
            {
                await FinishAsync(run, AutomationRunStatuses.Disabled, "Automation is off; no indexer was contacted.", queries)
                    .ConfigureAwait(false);
                return run;
            }

            var state = await configuration.GetStateAsync(database, cancellationToken).ConfigureAwait(false);
            if (!state.Ready)
            {
                await FinishAsync(run, AutomationRunStatuses.Paused,
                    "Acquisition is not ready: " + string.Join(", ", state.Blockers) + ".", queries).ConfigureAwait(false);
                return run;
            }

            // An unreachable client pauses automatic grabs until the next run; nothing is searched for nothing.
            if (!await ClientReachableAsync(state.Client!, cancellationToken).ConfigureAwait(false))
            {
                await FinishAsync(run, AutomationRunStatuses.Paused, AutomationReasons.ClientUnreachable, queries).ConfigureAwait(false);
                return run;
            }

            await RefreshAiringSeriesAsync(now, cancellationToken).ConfigureAwait(false);
            var targets = await TargetsAsync(settings, state, now, cancellationToken).ConfigureAwait(false);
            run.TargetsConsidered = targets.Count;
            var targetStates = await EnsureTargetStatesAsync(targets, now, cancellationToken).ConfigureAwait(false);
            var due = targets.Where(target => targetStates[target.TargetId] is var row &&
                    (row.SearchNowRequestedAt is not null || row.NextSearchAt <= now))
                .OrderBy(target => targetStates[target.TargetId].SearchNowRequestedAt is null)
                .ThenBy(target => targetStates[target.TargetId].NextSearchAt)
                .ThenBy(target => target.TargetId)
                .Take(Math.Max(1, settings.AutomationBatchSize)).ToArray();

            var today = now.Date;
            var grabsToday = await database.GrabOperations.CountAsync(grab => grab.Automatic && grab.CreatedAt >= today, cancellationToken)
                .ConfigureAwait(false);
            foreach (var scheduled in due)
            for (var target = scheduled; target is not null;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Turning automation off stops the run before the next target, not after the batch.
                database.ChangeTracker.Clear();
                var current = await AcquisitionConfiguration.GetSettingsAsync(database, cancellationToken).ConfigureAwait(false);
                if (!current.AutomationEnabled)
                {
                    run = await database.AutomationRuns.SingleAsync(value => value.Id == run.Id, cancellationToken).ConfigureAwait(false);
                    await FinishAsync(run, AutomationRunStatuses.Completed, "Automation was turned off during the run.", queries)
                        .ConfigureAwait(false);
                    return run;
                }

                run = await database.AutomationRuns.SingleAsync(value => value.Id == run.Id, cancellationToken).ConfigureAwait(false);
                var row = await database.AutomationTargets.SingleAsync(value => value.TargetId == target.TargetId, cancellationToken)
                    .ConfigureAwait(false);
                var (outcome, created) = await ProcessAsync(run, target, row, current, grabsToday, queries, cancellationToken)
                    .ConfigureAwait(false);
                if (outcome == AutomationReasons.Grabbed || outcome == AutomationReasons.UpgradePlanned) grabsToday++;

                run.QueriesByIndexerJson = JsonSerializer.Serialize(queries);
                try
                {
                    await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch when (created is not null)
                {
                    // The grab, its upgrade and the target's schedule are kept together: a grab whose upgrade or schedule
                    // could not be saved is cancelled during its hold, never submitted (whole-review chunk 2c, P2 3).
                    await CancelUnrecordedAsync(created).ConfigureAwait(false);
                    throw;
                }

                // Dispatch is scheduled only once everything the grab belongs to is saved.
                if (created is not null)
                {
                    using var scope = scopes.CreateScope();
                    scope.ServiceProvider.GetRequiredService<GrabDispatcher>().Schedule(created.Id, created.HoldUntil);
                }

                target = target.Then is { } next && FoundNothing.Contains(outcome) ? next : null;
            }

            run = await database.AutomationRuns.SingleAsync(value => value.Id == run.Id, cancellationToken).ConfigureAwait(false);
            await PruneAsync(settings.DecisionLogCap, cancellationToken).ConfigureAwait(false);
            await FinishAsync(run, AutomationRunStatuses.Completed, null, queries).ConfigureAwait(false);
            return run;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            database.ChangeTracker.Clear();
            run = await database.AutomationRuns.SingleAsync(value => value.Id == run.Id, CancellationToken.None).ConfigureAwait(false);
            await FinishAsync(run, AutomationRunStatuses.Interrupted, "The run was cancelled between targets.", queries).ConfigureAwait(false);
            throw;
        }
        catch (Exception error)
        {
            logger.LogError(error, "JellyfinMod automation run {Run} failed", run.Id);
            database.ChangeTracker.Clear();
            run = await database.AutomationRuns.SingleAsync(value => value.Id == run.Id, CancellationToken.None).ConfigureAwait(false);
            await FinishAsync(run, AutomationRunStatuses.Failed, error.Message, queries).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Cancels an automatic grab whose run step could not be saved; it is still within its hold.</summary>
    private async Task CancelUnrecordedAsync(GrabOperation created)
    {
        try
        {
            using var scope = scopes.CreateScope();
            await scope.ServiceProvider.GetRequiredService<GrabService>()
                .CancelAsync(created.Id, GrabService.AutomationUserId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            logger.LogError(error, "JellyfinMod could not cancel automatic grab {Grab} after its run step failed", created.Id);
        }
    }

    /// <summary>
    /// Open imports and the automatic or manual grabs that will become imports: held, submitting or unconfirmed grabs, and
    /// accepted ones whose import row is not created yet, counted once each and read again before every target
    /// (whole-review chunk 2c, P2 2).
    /// </summary>
    /// <summary>
    /// Open imports and the grabs that will become one, counted in one statement over one snapshot: a grab whose import is
    /// created meanwhile is counted once, as either, never neither (Codex delta review 2). A pack that has no imports yet counts
    /// as the episodes it claimed, each of which becomes an import (Codex review of the pack plugin, finding 8).
    /// </summary>
    private async Task<int> OpenImportsAsync(CancellationToken cancellationToken) =>
        await database.ImportOperations.Where(operation => ImportStates.Open.Contains(operation.State)).Select(operation => operation.Id)
            .Concat(database.GrabOperations.Where(grab => grab.Scope != ReleaseScopes.Season && grab.Scope != ReleaseScopes.Series &&
                (grab.State == GrabStates.Pending || grab.State == GrabStates.Submitting || grab.State == GrabStates.Unknown ||
                 grab.State == GrabStates.Accepted && grab.ActiveTarget != null &&
                 !database.ImportOperations.Any(operation => operation.GrabId == grab.Id))).Select(grab => grab.Id))
            .Concat(database.GrabClaims.Where(claim => claim.ActiveKey != null && database.GrabOperations.Any(grab => grab.Id == claim.GrabId &&
                (grab.Scope == ReleaseScopes.Season || grab.Scope == ReleaseScopes.Series) &&
                (grab.State == GrabStates.Pending || grab.State == GrabStates.Submitting || grab.State == GrabStates.Unknown ||
                 grab.State == GrabStates.Accepted && grab.ActiveTarget != null &&
                 !database.ImportOperations.Any(operation => operation.GrabId == grab.Id)))).Select(claim => claim.Id))
            .CountAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Whether the target, read again now, is still one automation may grab: monitored (the series and the episode), and
    /// still without a file, or still holding one for an upgrade (whole-review chunk 2c, P2 1).
    /// </summary>
    private static bool StillWanted(AutomationTarget target, Entry entry, Episode? episode)
    {
        if (!entry.Monitored) return false;
        if (target.Episode is not null && episode is not { Monitored: true }) return false;
        var state = episode?.State ?? entry.State;
        return target.OnDisk ? state == FileState.OnDisk : state != FileState.OnDisk;
    }

    /// <summary>The outcomes of a search that found nothing to grab, after which a target's <c>Then</c> is searched.</summary>
    private static readonly HashSet<string> FoundNothing = [AutomationReasons.NoEligibleCandidate, AutomationReasons.Blocklisted,
        AutomationReasons.BelowMinimumScore, AutomationReasons.BelowMinimumSeeders];

    /// <summary>Checks budgets, searches, picks and grabs for one target, recording exactly one decision.</summary>
    private async Task<(string Outcome, GrabOperation? Created)> ProcessAsync(AutomationRun run, AutomationTarget target,
        AutomationTargetState row, AcquisitionSettings settings, int grabsToday, Dictionary<Guid, int> queries,
        CancellationToken cancellationToken)
    {
        createdGrab = null;
        var outcome = await ProcessCoreAsync(run, target, row, settings, grabsToday, queries, cancellationToken).ConfigureAwait(false);
        return (outcome, createdGrab);
    }

    /// <summary>The grab the current target's step created, scheduled by the run once the step is saved.</summary>
    private GrabOperation? createdGrab;

    /// <summary>The seasons this run already searched a pack for, so one season is asked for once per run.</summary>
    private readonly HashSet<(Guid EntryId, int Season)> packsTried = [];

    private async Task<string> ProcessCoreAsync(AutomationRun run, AutomationTarget target, AutomationTargetState row,
        AcquisitionSettings settings, int grabsToday, Dictionary<Guid, int> queries, CancellationToken cancellationToken)
    {
        var now = Now;
        var targetKey = GrabService.TargetKey(target.Entry.Id, target.Episode?.Id);
        row.SearchNowRequestedAt = null;
        // A pack that claimed the episode holds it as a single-episode grab would (season and series packs, 2026-10-08).
        if (await database.GrabOperations.AnyAsync(grab => grab.ActiveTarget == targetKey || grab.ActiveTarget == targetKey + "+add",
                cancellationToken).ConfigureAwait(false) ||
            await database.GrabClaims.AnyAsync(claim => claim.ActiveKey == targetKey || claim.ActiveKey == targetKey + "+add",
                cancellationToken).ConfigureAwait(false) ||
            await database.UpgradeOperations.AnyAsync(upgrade => upgrade.OpenTargetKey == targetKey, cancellationToken).ConfigureAwait(false))
            return Skip(run, target, row, AutomationReasons.ActiveGrabExists, null, retryIn: TimeSpan.FromHours(1));
        // A copy for phones (Phase 12 M36): never one that was removed (Q6), and none once the title holds a file at 1080p or below.
        if (target.PhoneCopyRemoved)
            return Skip(run, target, row, AutomationReasons.PhoneCopyRemoved,
                "A file at 1080p or below was removed from this title; it is not fetched again.", retryIn: MaxBackoff);
        if (target.PhoneCopy &&
            !await PhoneCopies.MissingAsync(database, target.Entry.Id, target.Episode?.Id, library, cancellationToken).ConfigureAwait(false))
            return Skip(run, target, row, AutomationReasons.PhoneCopyHeld, null, retryIn: MaxBackoff);
        if (grabsToday >= Math.Max(0, settings.DailyAutoGrabBudget))
            return Skip(run, target, row, AutomationReasons.BudgetGrabs, "The daily automatic grab budget is used up.",
                retryIn: now.Date.AddDays(1) - now, kind: AutomationDecisionKinds.BudgetExhausted);
        if (row.LastAutoGrabAt is { } lastGrab && now - lastGrab < PerEntryGrabWindow)
            return Skip(run, target, row, AutomationReasons.BudgetGrabs, "This title was grabbed automatically in the last 24 hours.",
                retryIn: PerEntryGrabWindow - (now - lastGrab));
        if (await OpenImportsAsync(cancellationToken).ConfigureAwait(false) >= Math.Max(0, settings.MaxConcurrentImports))
            return Skip(run, target, row, AutomationReasons.TooManyOpenImports, null, retryIn: TimeSpan.FromHours(1));
        if (FreeSpaceBelowFloor(target.Entry.TargetLibraryId, settings, out var freeDetail))
            return Skip(run, target, row, AutomationReasons.FreeSpaceFloor, freeDetail, retryIn: TimeSpan.FromHours(6));

        // Budgets and breakers are applied inside the Phase 4 fan-out; when every indexer is out the search is skipped.
        var indexers = await database.AcquisitionIndexers.AsNoTracking().Where(indexer => indexer.Enabled)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var budgets = await database.IndexerBudgets.AsNoTracking().ToDictionaryAsync(budget => budget.IndexerId, cancellationToken)
            .ConfigureAwait(false);
        var usable = indexers.Where(indexer => budgets.GetValueOrDefault(indexer.Id) is not { } budget ||
            (budget.BreakerOpenUntil is null || budget.BreakerOpenUntil <= now) &&
            (budget.Day != now.Date || budget.QueriesUsed < indexer.DailyQueryBudget)).ToArray();
        if (usable.Length == 0)
        {
            var allBroken = indexers.Count > 0 && indexers.All(indexer => budgets.GetValueOrDefault(indexer.Id)?.BreakerOpenUntil > now);
            return Skip(run, target, row, allBroken ? AutomationReasons.BreakerOpen : AutomationReasons.BudgetIndexer, null,
                retryIn: allBroken ? ReleaseSearchService.BreakerDuration : now.Date.AddDays(1) - now,
                kind: allBroken ? AutomationDecisionKinds.Skipped : AutomationDecisionKinds.BudgetExhausted);
        }

        // Automation prefers packs: a missing episode of a season with at least two monitored episodes missing searches that season's packs
        // first, once per run; with none eligible, the episode is searched alone as before.
        if (!target.IsUpgrade && target.Episode is { } wanted && packsTried.Add((target.Entry.Id, wanted.SeasonNumber)) &&
            await TryPackAsync(run, target, row, settings, wanted.SeasonNumber, queries, cancellationToken).ConfigureAwait(false) is { } packOutcome)
            return packOutcome;

        ReleaseSearchSnapshot snapshot;
        using (var scope = scopes.CreateScope())
        {
            var search = scope.ServiceProvider.GetRequiredService<ReleaseSearchService>();
            var held = target.OnDisk
                ? (await VersionQuality.HeldAsync(database, target.Entry.Id, target.Episode?.Id, cancellationToken, library).ConfigureAwait(false))
                    .Select(version => version.Quality).OfType<string>().ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            try
            {
                snapshot = await search.SearchAsync(GrabService.AutomationUserId, ReleaseTargets.For(target.Entry, target.Episode),
                    EvaluationProfile.From(target.Profile, settings),
                    target.Inherited, settings.Revision, cancellationToken,
                    new ReleaseSearchOptions(target.OnDisk ? GrabIntents.AddVersion : GrabIntents.Acquire, held)).ConfigureAwait(false);
            }
            catch (Exception error) when (error is TorznabException or HttpRequestException or DbUpdateException)
            {
                return Skip(run, target, row, AutomationReasons.SearchFailed, error.GetType().Name, empty: true);
            }
        }

        foreach (var (indexerId, count) in snapshot.QueriesByIndexer) queries[indexerId] = queries.GetValueOrDefault(indexerId) + count;
        foreach (var opened in snapshot.BreakersOpened)
            Record(run, target, AutomationDecisionKinds.BreakerOpened, AutomationReasons.BreakerOpen,
                "The indexer failed five times in a row and is paused for an hour.", indexerId: opened);
        run.Searched++;
        row.LastSearchedAt = now;

        var qualities = AcquisitionConfiguration.Qualities(target.Profile);
        var heldIndex = target.IsUpgrade ? VersionQuality.ProfileIndex(qualities, target.Upgrade!.HeldBest) : int.MaxValue;
        // A release matched only by title and year is grabbable by hand, but automation takes one only from an
        // indexer the administrator marked as trusted for that (user decision 2026-09-20).
        var titleMatchIndexers = await database.AcquisitionIndexers.AsNoTracking()
            .Where(indexer => indexer.AutomateTitleMatches).Select(indexer => indexer.Id)
            .ToArrayAsync(cancellationToken).ConfigureAwait(false);
        // Only an id-verified release, or a title-and-year match from a trusted indexer; never a match without a year.
        var eligible = snapshot.Candidates.Where(candidate => candidate.Evaluation.Eligible &&
                (candidate.Evaluation.Identity == "verified" ||
                 candidate.Evaluation.Identity == "title" && titleMatchIndexers.Contains(candidate.IndexerId)) &&
                (!target.IsUpgrade || VersionQuality.ProfileIndex(qualities, candidate.Parsed.Quality) < heldIndex) &&
                // The copy for phones is a file at 1080p or below, whatever the chosen profile allows.
                (!target.PhoneCopy || PhoneCopies.Fits(candidate.Parsed.Resolution)))
            .ToArray();
        if (eligible.Length == 0)
        {
            var blocklistedOnly = snapshot.Candidates.Any(candidate => candidate.Evaluation.Rejections.Any(rejection => rejection.Code == "blocklisted"));
            return Skip(run, target, row, blocklistedOnly ? AutomationReasons.Blocklisted : AutomationReasons.NoEligibleCandidate,
                $"{snapshot.Candidates.Count} candidates, none eligible.", empty: true);
        }

        // The thresholds apply to every candidate before the best is chosen: a better-scored release with too few seeders
        // must not hide a lower-ranked one that meets both (whole-review chunk 2c, P2 6). The skip names the first
        // threshold the best candidate missed.
        var qualifying = eligible.Where(candidate =>
                (target.Profile.MinimumAutoScore is not { } score || candidate.Evaluation.Score >= score) &&
                (target.Profile.MinimumSeeders is not { } seeders || (candidate.Seeders ?? 0) >= seeders))
            .ToArray();
        if (qualifying.Length == 0)
        {
            var top = eligible[0];
            var belowScore = target.Profile.MinimumAutoScore is { } lowest && top.Evaluation.Score < lowest;
            // The notifications bar's Available (the user, 2026-12-01, Q1 (a)): only here, where a run found releases for a title
            // without a file and grabbed none; one row per title, not repeated (NotificationStore).
            if (!target.OnDisk)
                await NotificationStore.AvailableAsync(database, target.Entry, target.Episode,
                    $"{eligible.Length} release{(eligible.Length == 1 ? "" : "s")} found · not grabbed: " +
                    (belowScore ? "below the minimum score" : "too few seeders"), now, cancellationToken).ConfigureAwait(false);
            if (target.Profile.MinimumAutoScore is { } minimumScore && top.Evaluation.Score < minimumScore)
                return Skip(run, target, row, AutomationReasons.BelowMinimumScore, $"Best score {top.Evaluation.Score} < {minimumScore}.", empty: true);
            return Skip(run, target, row, AutomationReasons.BelowMinimumSeeders,
                $"No release meeting the score has {target.Profile.MinimumSeeders} seeders; the best has {top.Seeders ?? 0}.", empty: true);
        }

        var best = qualifying[0];

        var upgradeId = target.IsUpgrade ? Guid.NewGuid() : (Guid?)null;
        GrabOperation grab;
        using (var scope = scopes.CreateScope())
        {
            var grabs = scope.ServiceProvider.GetRequiredService<GrabService>();
            try
            {
                // The key is derived from run and target, so a replayed run step cannot create a second grab.
                // The target is read again when the grab is committed: unmonitored meanwhile, or no longer without a file
                // (or no longer with one, for an upgrade), it is not grabbed (whole-review chunk 2c, P2 1).
                var (operation, created) = await grabs.CreateAsync(GrabService.AutomationUserId,
                    new GrabRequest(snapshot.SearchId, best.ReleaseId, $"auto-{run.Id:N}-{target.TargetId:N}", true, upgradeId),
                    (entry, episode) => StillWanted(target, entry, episode), cancellationToken,
                    // The open-import limit is checked again at the insert, under the gate every grab is admitted through,
                    // so a manual grab admitted during this search counts (Codex round 2 P2).
                    async token => await OpenImportsAsync(token).ConfigureAwait(false) >= Math.Max(0, settings.MaxConcurrentImports)
                        ? "too_many_open_imports" : null).ConfigureAwait(false);
                grab = operation;
                if (created) createdGrab = operation;
            }
            catch (GrabException error)
            {
                var reason = error.Code switch
                {
                    "grab_active" => AutomationReasons.ActiveGrabExists,
                    "held_quality" => AutomationReasons.AlreadyHeldAtCutoff,
                    "target_not_found" => AutomationReasons.NoLongerWanted,
                    "too_many_open_imports" => AutomationReasons.TooManyOpenImports,
                    _ => AutomationReasons.GrabRefused
                };
                return Skip(run, target, row, reason, error.Code, retryIn: TimeSpan.FromHours(1));
            }
        }

        row.LastGrabId = grab.Id;
        row.LastAutoGrabAt = now;
        row.ConsecutiveEmpty = 0;
        // The next search waits for this grab to be imported or to fail; an active grab keeps later runs away anyway.
        row.NextSearchAt = now + FirstBackoff;
        if (upgradeId is { } id)
        {
            database.UpgradeOperations.Add(new UpgradeOperation
            {
                Id = id, EntryId = target.Entry.Id, EpisodeId = target.Episode?.Id, OpenTargetKey = GrabService.TargetKey(target.Entry.Id, target.Episode?.Id),
                SupersededBindingId = target.Upgrade!.Superseded!.BindingId, SupersededPath = target.Upgrade.Superseded.MediaPath,
                SupersededQuality = target.Upgrade.HeldBest,
                NewQuality = best.Parsed.Quality, NewGrabId = grab.Id,
                // While copies for phones are fetched, an upgrade from a file at 1080p or below to one above it adds, so the old
                // file stays as the phone copy (Phase 12 M36).
                Mode = target.Profile.UpgradeMode == "add" || settings.FetchPhoneCopies && PhoneCopies.Fits(target.Upgrade.Superseded.Resolution) &&
                    !PhoneCopies.Fits(best.Parsed.Resolution) ? "add" : "replace",
                State = UpgradeStates.Planned, CreatedAt = now, UpdatedAt = now
            });
            run.UpgradesPlanned++;
            row.LastOutcome = AutomationReasons.UpgradePlanned;
            Record(run, target, AutomationDecisionKinds.UpgradePlanned, AutomationReasons.UpgradePlanned,
                $"{target.Upgrade.HeldBest} → {best.Parsed.Quality}: {best.RawTitle}", grabId: grab.Id, indexerId: best.IndexerId);
            return AutomationReasons.UpgradePlanned;
        }

        run.Grabbed++;
        row.LastOutcome = AutomationReasons.Grabbed;
        Record(run, target, AutomationDecisionKinds.Grabbed, AutomationReasons.Grabbed,
            target.PhoneCopy ? "Copy for phones: " + best.RawTitle : best.RawTitle, grabId: grab.Id, indexerId: best.IndexerId);
        return AutomationReasons.Grabbed;
    }

    /// <summary>
    /// The minimum number of monitored missing episodes for which a season is searched as a pack first, and which a part of it must fill (season
    /// and series packs, 2026-10-08, proposed default; partial packs, the user, 2026-12-28).
    /// </summary>
    public const int PackMinimumMissing = 2;

    /// <summary>
    /// Searches and grabs a season pack in <c>fill</c> mode for a season with at least <see cref="PackMinimumMissing"/> aired monitored episodes
    /// missing: a whole one once every episode has aired, else the part that fills the most of them, and the rest is searched one at a time. Returns the outcome when the pack was grabbed or
    /// the grab refused, or null to search the episode alone. The same profile, identity, score and seeder rules apply; one
    /// pack counts as one grab against the daily budget and as its claimed episodes against the open-import limit.
    /// </summary>
    private async Task<string?> TryPackAsync(AutomationRun run, AutomationTarget target, AutomationTargetState row,
        AcquisitionSettings settings, int season, Dictionary<Guid, int> queries, CancellationToken cancellationToken)
    {
        var now = Now;
        var entry = target.Entry;
        var episodes = await database.Episodes.AsNoTracking().Where(value => value.EntryId == entry.Id).ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var seasonEpisodes = episodes.Where(value => value.SeasonNumber == season).ToArray();
        // A copy for phones (Phase 12 M36): a season whose every episode holds files and none at 1080p or below gets a pack added
        // beside them; an episode without a file would be filled by the pack too, so such a season is searched episode by episode.
        var phone = target.PhoneCopy;
        var phoneWanted = new HashSet<Guid>();
        if (phone)
        {
            if (seasonEpisodes.Any(value => value.State != FileState.OnDisk)) return null;
            foreach (var value in seasonEpisodes.Where(value => value.Monitored))
                if (await PhoneCopies.MissingAsync(database, entry.Id, value.Id, library, cancellationToken).ConfigureAwait(false) &&
                    !await PhoneCopies.RemovedAsync(database, entry.Id, value.Id, cancellationToken).ConfigureAwait(false))
                    phoneWanted.Add(value.Id);
        }

        // An episode another grab already holds (its own or a pack's) is not missing for this purpose.
        var suffix = phone ? "+add" : string.Empty;
        var keys = seasonEpisodes.Select(value => GrabService.TargetKey(entry.Id, value.Id) + suffix).ToArray();
        var taken = (await database.GrabOperations.AsNoTracking().Where(grab => grab.ActiveTarget != null && keys.Contains(grab.ActiveTarget))
                .Select(grab => grab.ActiveTarget!).ToListAsync(cancellationToken).ConfigureAwait(false))
            .Concat(await database.GrabClaims.AsNoTracking().Where(claim => claim.ActiveKey != null && keys.Contains(claim.ActiveKey))
                .Select(claim => claim.ActiveKey!).ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToHashSet(StringComparer.Ordinal);
        bool Wanted(Episode value) => (phone
                ? phoneWanted.Contains(value.Id) && value.State == FileState.OnDisk
                : value.Monitored && value.State != FileState.OnDisk && (value.State != FileState.Reclaimed || settings.ReacquireReclaimed)) &&
            !taken.Contains(GrabService.TargetKey(entry.Id, value.Id) + suffix);
        bool Aired(Episode value) => value.AirDate is { } aired && aired.AddMinutes(Math.Max(0, settings.NewEpisodeDelayMinutes)) <= now;
        var missing = seasonEpisodes.Where(value => Wanted(value) && Aired(value)).Select(value => value.Id).ToHashSet();
        if (season <= 0 || missing.Count < PackMinimumMissing) return null;
        var over = seasonEpisodes.All(Aired);
        if (await database.GrabOperations.AnyAsync(grab => grab.ActiveTarget == GrabService.PackKey(entry.Id, season), cancellationToken)
                .ConfigureAwait(false))
            return null;

        var covered = ReleaseTargets.Covered(episodes, ReleaseScopes.Season, season, now);
        var packTarget = ReleaseTargets.ForPack(entry, ReleaseScopes.Season, season, covered, episodes);
        ReleaseSearchSnapshot snapshot;
        using (var scope = scopes.CreateScope())
        {
            try
            {
                snapshot = await scope.ServiceProvider.GetRequiredService<ReleaseSearchService>().SearchAsync(GrabService.AutomationUserId,
                    packTarget,
                    EvaluationProfile.From(target.Profile, settings),
                    target.Inherited, settings.Revision, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is TorznabException or HttpRequestException or DbUpdateException)
            {
                return null;
            }
        }

        foreach (var (indexerId, count) in snapshot.QueriesByIndexer) queries[indexerId] = queries.GetValueOrDefault(indexerId) + count;
        foreach (var opened in snapshot.BreakersOpened)
            Record(run, target, AutomationDecisionKinds.BreakerOpened, AutomationReasons.BreakerOpen,
                "The indexer failed five times in a row and is paused for an hour.", indexerId: opened);
        run.Searched++;
        var titleMatchIndexers = await database.AcquisitionIndexers.AsNoTracking()
            .Where(indexer => indexer.AutomateTitleMatches).Select(indexer => indexer.Id)
            .ToArrayAsync(cancellationToken).ConfigureAwait(false);
        // The whole season first. Else a part of it, which names its episodes: a run such as S01E01-E05, or a tracker's season title that numbers fewer
        // than have aired (Astra review, finding 12); the one that fills the most, the better ranked of two alike (the user, 2026-12-28: "partial packs too").
        var eligible = snapshot.Candidates.Where(candidate => candidate.Evaluation.Eligible &&
            (candidate.Evaluation.Identity == "verified" ||
             candidate.Evaluation.Identity == "title" && titleMatchIndexers.Contains(candidate.IndexerId)) &&
            (target.Profile.MinimumAutoScore is not { } score || candidate.Evaluation.Score >= score) &&
            (target.Profile.MinimumSeeders is not { } seeders || (candidate.Seeders ?? 0) >= seeders) &&
            (!phone || PhoneCopies.Fits(candidate.Parsed.Resolution))).ToArray();
        HashSet<Guid> Fills(ReleaseCandidate candidate) =>
            ReleaseTargets.Holds(packTarget, candidate.Parsed).Select(episode => episode.Id).Where(missing.Contains).ToHashSet();
        // One that brings more than may ever run at once would be put off for good: a smaller one, or the episodes one at a time, are taken instead.
        var limit = Math.Max(0, settings.MaxConcurrentImports);
        bool Suits(ReleaseCandidate candidate) => Fills(candidate).Count is var count && count >= PackMinimumMissing && count <= limit;
        // One that numbers every episode is the whole season, which is not out while it airs.
        bool Whole(ReleaseCandidate candidate) => (candidate.Parsed.PackEpisodes ?? candidate.Parsed.EpisodeNumbers) is { } numbers &&
            seasonEpisodes.All(value => numbers.Contains(value.EpisodeNumber));
        var best = !over ? null : eligible.FirstOrDefault(candidate => candidate.Parsed.SeasonPack && Suits(candidate) &&
            (candidate.Parsed.PackEpisodes is not { Count: > 0 } || ReleaseTargets.Holds(packTarget, candidate.Parsed).Count == packTarget.Covered.Count));
        best ??= eligible.Where(candidate => (!candidate.Parsed.SeasonPack || candidate.Parsed.PackEpisodes is { Count: > 0 }) && Suits(candidate) && (over || !Whole(candidate)))
            .OrderByDescending(candidate => Fills(candidate).Count).FirstOrDefault();
        if (best is null)
        {
            // The episode's own search follows and records the step's one decision.
            logger.LogInformation("No eligible season {Season} pack for {Entry} among {Count} candidates; searching episodes one at a time",
                season, entry.Id, snapshot.Candidates.Count);
            return null;
        }

        var filled = Fills(best);
        GrabOperation grab;
        using (var scope = scopes.CreateScope())
        {
            try
            {
                var (operation, created) = await scope.ServiceProvider.GetRequiredService<GrabService>().CreateAsync(
                    GrabService.AutomationUserId,
                    new GrabRequest(snapshot.SearchId, best.ReleaseId, $"auto-{run.Id:N}-pack-{entry.Id:N}-{season}{(phone ? "-phones" : "")}", true,
                        null, phone ? GrabModes.Add : GrabModes.Fill),
                    (current, episode) => current.Monitored && (episode is null || filled.Contains(episode.Id) && Wanted(episode) && Aired(episode)), cancellationToken,
                    async token =>
                    {
                        // Every one of them must still be wanted after the search and the torrent's download, so what is counted here is what is claimed.
                        var still = await database.Episodes.AsNoTracking().Where(value => filled.Contains(value.Id)).ToListAsync(token).ConfigureAwait(false);
                        return still.Count(value => Wanted(value) && Aired(value)) != filled.Count ? "nothing_to_fill"
                            : await OpenImportsAsync(token).ConfigureAwait(false) + filled.Count > limit ? "too_many_open_imports" : null;
                    }).ConfigureAwait(false);
                grab = operation;
                if (created) createdGrab = operation;
            }
            catch (GrabException error)
            {
                if (error.Code is "too_many_open_imports")
                    return Skip(run, target, row, AutomationReasons.TooManyOpenImports, "Season " + season + " pack", retryIn: TimeSpan.FromHours(1));
                // Any other refusal (an episode claimed meanwhile, nothing left to fill) leaves the episode to its own search.
                logger.LogInformation("Season {Season} pack for {Entry} was not grabbed ({Code}); searching episodes one at a time",
                    season, entry.Id, error.Code);
                return null;
            }
        }

        row.LastSearchedAt = now;
        row.ConsecutiveEmpty = 0;
        if (target.Episode is { } own && filled.Contains(own.Id))
        {
            row.LastGrabId = grab.Id;
            row.LastAutoGrabAt = now;
            row.NextSearchAt = now + FirstBackoff;
        }
        // The part does not hold this one: the next run searches it.
        else row.NextSearchAt = now;
        run.Grabbed++;
        row.LastOutcome = AutomationReasons.Grabbed;
        Record(run, target, AutomationDecisionKinds.Grabbed, AutomationReasons.Grabbed,
            $"Season {season} pack{(phone ? " for phones" : "")}: {best.RawTitle}",
            grabId: grab.Id, indexerId: best.IndexerId);
        return AutomationReasons.Grabbed;
    }

    /// <summary>Records a skip and schedules the next search: an empty search backs off, a blocked one retries later.</summary>
    private string Skip(AutomationRun run, AutomationTarget target, AutomationTargetState row, string reason, string? detail,
        TimeSpan? retryIn = null, bool empty = false, string kind = AutomationDecisionKinds.Skipped)
    {
        var now = Now;
        if (empty)
        {
            row.ConsecutiveEmpty++;
            row.NextSearchAt = now + Backoff(row.ConsecutiveEmpty);
        }
        else
        {
            row.NextSearchAt = now + (retryIn ?? FirstBackoff);
        }

        row.LastOutcome = reason;
        run.Skipped++;
        Record(run, target, kind, reason, detail);
        return reason;
    }

    /// <summary>12 h, 24 h, 48 h, 96 h, then capped at seven days.</summary>
    public static TimeSpan Backoff(int consecutiveEmpty)
    {
        var hours = FirstBackoff.TotalHours * Math.Pow(2, Math.Max(0, consecutiveEmpty - 1));
        return hours >= MaxBackoff.TotalHours ? MaxBackoff : TimeSpan.FromHours(hours);
    }

    private void Record(AutomationRun run, AutomationTarget target, string kind, string reason, string? detail, Guid? grabId = null,
        Guid? indexerId = null) =>
        database.AutomationDecisions.Add(new AutomationDecision
        {
            RunId = run.Id, TargetId = target.TargetId, EntryId = target.Entry.Id, EpisodeId = target.Episode?.Id, Kind = kind,
            Reason = reason, Detail = detail is null ? null : Bound(detail), GrabId = grabId, IndexerId = indexerId, CreatedAt = Now
        });

    /// <summary>
    /// Monitored movies without a file, aired monitored episodes without a file, and on-disk targets whose profile asks for
    /// a better version. Reclaimed titles only when allowed; specials never (Phase 4 cannot match them yet).
    /// </summary>
    private async Task<IReadOnlyList<AutomationTarget>> TargetsAsync(AcquisitionSettings settings, AcquisitionState state, DateTime now,
        CancellationToken cancellationToken)
    {
        var profiles = await database.AcquisitionQualityProfiles.AsNoTracking().ToDictionaryAsync(profile => profile.Id, cancellationToken)
            .ConfigureAwait(false);
        var liveLibraries = LiveLibraries();
        var phoneProfile = settings.PhoneProfileId is { } phoneId ? profiles.GetValueOrDefault(phoneId) : null;
        var entries = await database.Entries.AsNoTracking().Where(entry => entry.Monitored && entry.TargetLibraryId != null)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var targets = new List<AutomationTarget>();
        foreach (var entry in entries.Where(entry => liveLibraries.Contains(entry.TargetLibraryId!.Value)))
        {
            var profileId = entry.QualityProfileId ?? state.Settings.DefaultQualityProfileId;
            if (profileId is not { } id || !profiles.TryGetValue(id, out var profile)) continue;
            var inherited = entry.QualityProfileId is null;
            if (entry.MediaType == "movie")
            {
                var target = await TargetAsync(entry, null, entry.State, profile, inherited, settings, cancellationToken, phoneProfile)
                    .ConfigureAwait(false);
                if (target is not null) targets.Add(target);
                continue;
            }

            var episodes = await database.Episodes.AsNoTracking().Where(episode => episode.EntryId == entry.Id && episode.Monitored &&
                    episode.SeasonNumber > 0 && episode.AirDate != null)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var episode in episodes.Where(episode =>
                         episode.AirDate!.Value.AddMinutes(Math.Max(0, settings.NewEpisodeDelayMinutes)) <= now))
            {
                var target = await TargetAsync(entry, episode, episode.State, profile, inherited, settings, cancellationToken, phoneProfile)
                    .ConfigureAwait(false);
                if (target is not null) targets.Add(target);
            }
        }

        return targets;
    }

    private async Task<AutomationTarget?> TargetAsync(Entry entry, Episode? episode, FileState fileState, AcquisitionQualityProfile profile,
        bool inherited, AcquisitionSettings settings, CancellationToken cancellationToken, AcquisitionQualityProfile? phoneProfile = null)
    {
        var targetId = episode?.Id ?? entry.Id;
        if (fileState == FileState.OnDisk)
        {
            var held = await VersionQuality.HeldAsync(database, entry.Id, episode?.Id, cancellationToken, library).ConfigureAwait(false);
            var assessment = UpgradeAssessment.For(profile, held, episode is not null, settings.EpisodeUpgradesEnabled);
            // Also get a 1080p copy for phones (Phase 12 M36): a title whose files are all above 1080p is searched with the quality
            // profile for phones and the release added beside them. A multi-episode file is never given a single-episode version.
            // The missing copy is searched first and an eligible upgrade right after it in the same run when no release fits the
            // copy, so neither an upgrade whose release never appears nor a copy no release fits keeps the other from being
            // searched (Codex review and re-review of Phase 12, P2); once the copy is held, the upgrade is the target alone.
            var phoneMissing = settings.FetchPhoneCopies && phoneProfile is not null && !held.Any(version => version.MultiEpisode) &&
                await PhoneCopies.MissingAsync(database, entry.Id, episode?.Id, library, cancellationToken).ConfigureAwait(false);
            var removed = phoneMissing && await PhoneCopies.RemovedAsync(database, entry.Id, episode?.Id, cancellationToken).ConfigureAwait(false);
            var upgrade = assessment.Eligible ? new AutomationTarget(targetId, entry, episode, profile, inherited, assessment) : null;
            if (phoneMissing && !removed)
                return new AutomationTarget(targetId, entry, episode, phoneProfile!, false, null, PhoneCopy: true, Then: upgrade);
            if (upgrade is not null) return upgrade;
            return phoneMissing ? new AutomationTarget(targetId, entry, episode, phoneProfile!, false, null, PhoneCopyRemoved: true) : null;
        }

        if (fileState == FileState.Reclaimed && !settings.ReacquireReclaimed) return null;
        return new AutomationTarget(targetId, entry, episode, profile, inherited, null);
    }

    /// <summary>Creates missing schedule rows (due now) and resets backoff when the profile or air date changed.</summary>
    private async Task<Dictionary<Guid, AutomationTargetState>> EnsureTargetStatesAsync(IReadOnlyList<AutomationTarget> targets, DateTime now,
        CancellationToken cancellationToken)
    {
        var ids = targets.Select(target => target.TargetId).ToArray();
        var rows = await database.AutomationTargets.Where(row => ids.Contains(row.TargetId))
            .ToDictionaryAsync(row => row.TargetId, cancellationToken).ConfigureAwait(false);
        foreach (var target in targets)
        {
            if (!rows.TryGetValue(target.TargetId, out var row))
            {
                row = new AutomationTargetState
                {
                    TargetId = target.TargetId, EntryId = target.Entry.Id, EpisodeId = target.Episode?.Id, NextSearchAt = now,
                    ProfileRevisionSeen = target.Profile.Revision, AirDateSeen = target.Episode?.AirDate
                };
                database.AutomationTargets.Add(row);
                rows[target.TargetId] = row;
                continue;
            }

            if (row.ProfileRevisionSeen != target.Profile.Revision || target.Episode is { } episode && row.AirDateSeen != episode.AirDate)
            {
                row.ProfileRevisionSeen = target.Profile.Revision;
                row.AirDateSeen = target.Episode?.AirDate;
                row.ConsecutiveEmpty = 0;
                row.NextSearchAt = now;
            }
        }

        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return rows;
    }

    /// <summary>
    /// Refreshes, at most once a day, the metadata of monitored series that still have unaired or undated monitored
    /// episodes, so new air dates arrive without an administrator (P6.M4). Refresh never deletes an episode or changes
    /// availability (P7/T10).
    /// </summary>
    private async Task RefreshAiringSeriesAsync(DateTime now, CancellationToken cancellationToken)
    {
        var series = await database.Entries.AsNoTracking().Where(entry => entry.Monitored && entry.MediaType == "series" &&
                database.Episodes.Any(episode => episode.EntryId == entry.Id && episode.Monitored &&
                    (episode.AirDate == null || episode.AirDate > now)))
            .Select(entry => entry.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var refreshed = 0;
        foreach (var seriesId in series)
        {
            if (refreshed >= MaxRefreshesPerRun) break;
            var row = await database.AutomationTargets.SingleOrDefaultAsync(value => value.TargetId == seriesId, cancellationToken)
                .ConfigureAwait(false);
            if (row?.MetadataRefreshedAt is { } last && now - last < TimeSpan.FromDays(1)) continue;
            if (row is null)
            {
                row = new AutomationTargetState { TargetId = seriesId, EntryId = seriesId, NextSearchAt = DateTime.MaxValue };
                database.AutomationTargets.Add(row);
            }

            row.MetadataRefreshedAt = now;
            await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            refreshed++;
            try
            {
                using var scope = scopes.CreateScope();
                var refresher = scope.ServiceProvider.GetService<SeriesMetadataRefresher>();
                if (refresher is null) return;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                await refresher.RefreshAsync(seriesId, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is TmdbException or HttpRequestException or InvalidOperationException or
                OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                logger.LogInformation("Automation could not refresh series {Series}: {Error}", seriesId, error.GetType().Name);
            }
        }
    }

    private async Task<bool> ClientReachableAsync(AcquisitionDownloadClient client, CancellationToken cancellationToken)
    {
        if (drivers.Get(client.Kind) is not { } driver) return false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            await driver.ProbeAsync(await configuration.ConnectAsync(client, timeout.Token).ConfigureAwait(false), timeout.Token)
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (error is DownloadClientRejectedException or DownloadClientUnavailableException or HttpRequestException or
            OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Reads the library mount's free space with statvfs; the larger of the percentage and byte floors applies.</summary>
    public bool FreeSpaceBelowFloor(Guid? libraryId, AcquisitionSettings settings, out string? detail)
    {
        detail = null;
        // One measurement decides: a root whose free space cannot be read is not room to spare, so acquisition waits for a
        // real measurement of every root (whole-review chunk 2c, P2 4; Codex round 2 P2).
        if (MeasureFreeSpace(libraryId) is not { } roots)
        {
            detail = "The library mount's free space could not be read.";
            return true;
        }

        foreach (var (_, free, total) in roots)
        {
            var floor = Math.Max((ulong)Math.Max(0, settings.FreeSpaceFloorBytes),
                (ulong)(total * (Math.Clamp(settings.FreeSpaceFloorPercent, 0, 100) / 100.0)));
            if (free < floor)
            {
                detail = $"{free} bytes free on the library mount, floor {floor}.";
                return true;
            }
        }

        return false;
    }

    /// <summary>Free and total bytes of every root of a library, or null when it has none or any one cannot be read.</summary>
    private IReadOnlyList<(string Root, ulong Free, ulong Total)>? MeasureFreeSpace(Guid? libraryId)
    {
        try
        {
            var folder = library.GetVirtualFolders()?.FirstOrDefault(value => Guid.TryParse(value.ItemId, out var id) && id == libraryId);
            var locations = folder?.Locations ?? [];
            if (locations.Length == 0) return null;
            var roots = new List<(string Root, ulong Free, ulong Total)>(locations.Length);
            foreach (var location in locations)
            {
                if (!files.TryGetFreeSpace(location, out var free, out var total) || total == 0) return null;
                roots.Add((location, free, total));
            }

            return roots;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return null;
        }
    }

    private HashSet<Guid> LiveLibraries()
    {
        try
        {
            return (library.GetVirtualFolders() ?? []).Where(folder => folder.CollectionType is CollectionTypeOptions.movies or
                    CollectionTypeOptions.tvshows)
                .Select(folder => Guid.TryParse(folder.ItemId, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToHashSet();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return [];
        }
    }

    private async Task PruneAsync(int cap, CancellationToken cancellationToken)
    {
        var keep = Math.Max(100, cap);
        var cutoff = await database.AutomationDecisions.OrderByDescending(decision => decision.CreatedAt).Skip(keep - 1)
            .Select(decision => (DateTime?)decision.CreatedAt).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (cutoff is not { } oldest) return;
        database.AutomationDecisions.RemoveRange(await database.AutomationDecisions.Where(decision => decision.CreatedAt < oldest)
            .ToListAsync(cancellationToken).ConfigureAwait(false));
        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task FinishAsync(AutomationRun run, string status, string? detail, Dictionary<Guid, int> queries)
    {
        run.Status = status;
        run.Detail = detail is null ? null : Bound(detail);
        run.CompletedAt = Now;
        run.QueriesByIndexerJson = JsonSerializer.Serialize(queries);
        await database.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static string Bound(string value) => value.Length <= 1024 ? value : value[..1024];
}

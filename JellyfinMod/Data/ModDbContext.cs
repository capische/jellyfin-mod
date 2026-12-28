using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;

namespace JellyfinMod.Data;

/// <summary>The plugin's own SQLite database. Nothing here is a Jellyfin library item.</summary>
public class ModDbContext : DbContext
{
    private readonly string _dbPath;

    /// <summary>Initializes a new instance of the <see cref="ModDbContext"/> class.</summary>
    public ModDbContext(string dbPath) => _dbPath = dbPath;

    /// <summary>Gets or sets the catalog entries.</summary>
    public DbSet<Entry> Entries => Set<Entry>();

    /// <summary>Gets or sets the history records.</summary>
    public DbSet<HistoryRecord> History => Set<HistoryRecord>();

    /// <summary>Gets the individually tracked series episodes.</summary>
    public DbSet<Episode> Episodes => Set<Episode>();

    /// <summary>Gets the durable native title representations.</summary>
    public DbSet<EntryBinding> EntryBindings => Set<EntryBinding>();

    /// <summary>Gets the durable native episode representations.</summary>
    public DbSet<EpisodeBinding> EpisodeBindings => Set<EpisodeBinding>();

    /// <summary>Gets the files an administrator kept while other versions of the same title may go (P10).</summary>
    public DbSet<VersionKeep> VersionKeeps => Set<VersionKeep>();

    /// <summary>Gets full reconciliation run summaries.</summary>
    public DbSet<ReconciliationRun> ReconciliationRuns => Set<ReconciliationRun>();

    /// <summary>Gets durable per-user completion and protection evidence.</summary>
    public DbSet<CompletionObservation> CompletionObservations => Set<CompletionObservation>();

    /// <summary>Gets persisted retention policy revisions.</summary>
    public DbSet<RetentionPolicySnapshot> RetentionPolicySnapshots => Set<RetentionPolicySnapshot>();

    /// <summary>Gets durable access-aware completion policy results.</summary>
    public DbSet<RetentionEvaluation> RetentionEvaluations => Set<RetentionEvaluation>();

    /// <summary>Gets durable physical reclamation intents and outcomes.</summary>
    public DbSet<RetentionOperation> RetentionOperations => Set<RetentionOperation>();

    /// <summary>Gets durable scheduled/manual retention run summaries.</summary>
    public DbSet<RetentionRun> RetentionRuns => Set<RetentionRun>();

    /// <summary>Gets bound native episodes whose provider identity disagrees with their tracked episode.</summary>
    public DbSet<EpisodeConflict> EpisodeConflicts => Set<EpisodeConflict>();

    /// <summary>Gets the configured Torznab indexers (P4.A2).</summary>
    public DbSet<AcquisitionIndexer> AcquisitionIndexers => Set<AcquisitionIndexer>();

    /// <summary>Gets the configured download clients (P4.A2).</summary>
    public DbSet<AcquisitionDownloadClient> AcquisitionDownloadClients => Set<AcquisitionDownloadClient>();

    /// <summary>Gets the quality profiles (P4.A2).</summary>
    public DbSet<AcquisitionQualityProfile> AcquisitionQualityProfiles => Set<AcquisitionQualityProfile>();

    /// <summary>Gets the singleton acquisition settings (P4.A2).</summary>
    public DbSet<AcquisitionSettings> AcquisitionSettings => Set<AcquisitionSettings>();

    /// <summary>Gets the Prowlarr sources whose indexers are synced (P7.S9).</summary>
    public DbSet<ProwlarrSource> ProwlarrSources => Set<ProwlarrSource>();

    /// <summary>Gets durable manual grab operations (P4.A5).</summary>
    public DbSet<GrabOperation> GrabOperations => Set<GrabOperation>();

    /// <summary>Gets durable imports of accepted grabs (P5.I2).</summary>
    public DbSet<ImportOperation> ImportOperations => Set<ImportOperation>();

    /// <summary>Gets the plugin's ownership of seeding copies after import (P5.I6).</summary>
    public DbSet<SeedReleaseOperation> SeedReleaseOperations => Set<SeedReleaseOperation>();

    /// <summary>Gets the episodes each grab writes (season and series packs, 2026-10-08).</summary>
    public DbSet<GrabClaim> GrabClaims => Set<GrabClaim>();

    /// <summary>Gets the grab requests answered with an earlier grab (P4.FU29).</summary>
    public DbSet<GrabRequestKey> GrabRequestKeys => Set<GrabRequestKey>();

    /// <summary>Gets ordered client-to-local path mappings (P5.I2).</summary>
    public DbSet<DownloadClientPathMapping> DownloadClientPathMappings => Set<DownloadClientPathMapping>();

    /// <summary>Gets releases an administrator blocked (P5.I7).</summary>
    public DbSet<ReleaseBlocklistEntry> ReleaseBlocklist => Set<ReleaseBlocklistEntry>();

    /// <summary>Gets per-target automation schedules (P6.M2).</summary>
    public DbSet<AutomationTargetState> AutomationTargets => Set<AutomationTargetState>();

    /// <summary>Gets the automation decision log (P6.M2).</summary>
    public DbSet<AutomationDecision> AutomationDecisions => Set<AutomationDecision>();

    /// <summary>Gets automation run summaries (P6.M2).</summary>
    public DbSet<AutomationRun> AutomationRuns => Set<AutomationRun>();

    /// <summary>Gets per-indexer budgets and breakers (P6.M2).</summary>
    public DbSet<IndexerBudgetState> IndexerBudgets => Set<IndexerBudgetState>();

    /// <summary>Gets upgrade operations (P6.M5).</summary>
    public DbSet<UpgradeOperation> UpgradeOperations => Set<UpgradeOperation>();

    /// <summary>Gets titles whose watch history arrived from Trakt, per user (P7.Q16).</summary>
    public DbSet<TraktObservation> TraktObservations => Set<TraktObservation>();

    /// <summary>Gets the singleton ratings settings (P9.R2).</summary>
    public DbSet<RatingsSettings> RatingsSettings => Set<RatingsSettings>();

    /// <summary>Gets the singleton ratings provider state (P9.R3).</summary>
    public DbSet<RatingsProviderState> RatingsProviderStates => Set<RatingsProviderState>();

    /// <summary>Gets the stored ratings per entry, source and provider (P9.R2).</summary>
    public DbSet<TitleRating> TitleRatings => Set<TitleRating>();

    /// <summary>Gets the latest ratings fetch attempt per entry (P9.R3).</summary>
    public DbSet<RatingsFetch> RatingsFetches => Set<RatingsFetch>();

    /// <summary>Gets Settings › Trakt's per-title activity, the last 30 days (Phase 13, D127).</summary>
    public DbSet<TraktActivityEntry> TraktActivity => Set<TraktActivityEntry>();

    /// <summary>Gets the notifications bar's stored rows, the last 30 days (2026-12-01, nb.1).</summary>
    public DbSet<Notification> Notifications => Set<Notification>();

    /// <summary>Gets when each user last pressed Mark All as Read (nb.1; until nm read state, when they last opened the list).</summary>
    public DbSet<NotificationSeen> NotificationsSeen => Set<NotificationSeen>();

    /// <summary>Gets the rows each user has read (nm read state).</summary>
    public DbSet<NotificationRead> NotificationReads => Set<NotificationRead>();

    /// <summary>Gets each person's own Trakt sign-in and options (Phase 14, D186); the tokens are in the secret store.</summary>
    public DbSet<TraktAccount> TraktAccounts => Set<TraktAccount>();

    /// <summary>Gets what TheIntroDB last answered per Jellyfin item (IDB1).</summary>
    public DbSet<IntroDbLookup> IntroDbLookups => Set<IntroDbLookup>();

    /// <summary>
    /// Saves, and saves again after a pause when SQLite reported the database busy (another writer held the write lock past
    /// the busy timeout). A failed save wrote nothing and leaves every tracked change in place, so the retry is the same
    /// save. Inside an explicit transaction the caller owns the outcome and nothing is retried here.
    /// </summary>
    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        // A save that changes what New Releases reads (entries, episodes, their bindings) tells its cache, once saved.
        var catalog = ChangeTracker.Entries().Any(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted &&
            entry.Entity is JellyfinMod.Data.Entry or Episode or EntryBinding or EpisodeBinding);
        // One that changes a setting the bell's checks read makes its next read check again.
        var settings = ChangeTracker.Entries().Any(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted &&
            entry.Entity is JellyfinMod.Data.AcquisitionSettings or AcquisitionDownloadClient or DownloadClientPathMapping or AcquisitionIndexer or AcquisitionQualityProfile);
        var saved = await SaveWithRetryAsync(acceptAllChangesOnSuccess, cancellationToken).ConfigureAwait(false);
        if (settings) JellyfinMod.Services.NotificationChecks.SettingsSaved();
        if (catalog)
        {
            // Inside a transaction another reader still sees the old rows until the commit, so a build started now would keep them as
            // current: the commit tells the cache again (CatalogCommitInterceptor).
            if (Database.CurrentTransaction is not null) _catalogUncommitted = true;
            JellyfinMod.Services.CatalogSignals.Raise();
        }

        return saved;
    }

    private bool _catalogUncommitted;

    /// <summary>Whether a save in the transaction just ended changed the catalog; reading it clears it.</summary>
    internal bool TakeCatalogUncommitted()
    {
        var pending = _catalogUncommitted;
        _catalogUncommitted = false;
        return pending;
    }

    private async Task<int> SaveWithRetryAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken)
    {
        // Inside the caller's transaction (a Prowlarr sync's, begun IMMEDIATE) the write lock is already held, so the colours are
        // read and given under it.
        if (Database.CurrentTransaction is not null)
        {
            await AssignIndexerColoursAsync(cancellationToken).ConfigureAwait(false);
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken).ConfigureAwait(false);
        }

        if (!ChangeTracker.Entries<AcquisitionIndexer>().Any(entry => entry.State == EntityState.Added))
            return await SqliteBusy.RetryAsync(() => base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken), cancellationToken)
                .ConfigureAwait(false);

        // An indexer is added: its colour is read, given and inserted under one write lock, so two saves at once cannot both take
        // the same free colour; a busy retry gives the colours again (P4.FU25 review).
        return await SqliteBusy.RetryAsync(async () =>
        {
            await using var transaction = await Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await AssignIndexerColoursAsync(cancellationToken).ConfigureAwait(false);
            var saved = await base.SaveChangesAsync(false, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            if (acceptAllChangesOnSuccess) ChangeTracker.AcceptAllChanges();
            return saved;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The number of indexer colours the web's palette has (P4.FU25).</summary>
    public const int IndexerColourCount = 8;

    /// <summary>
    /// Gives each indexer being added its colour (P4.FU25), in the order they were added: the colour fewest indexers have, the
    /// lowest first, counting only the indexers that remain after this save. The first eight indexers get eight colours, a ninth
    /// wraps to the first, and a removed indexer's colour is the first given again. An indexer keeps its colour for as long as it
    /// exists; one removed and added again is a new indexer.
    /// </summary>
    private async Task AssignIndexerColoursAsync(CancellationToken cancellationToken)
    {
        var tracked = ChangeTracker.Entries<AcquisitionIndexer>().ToList();
        var added = tracked.Where(entry => entry.State == EntityState.Added).Select(entry => entry.Entity).ToList();
        if (added.Count == 0) return;
        // Neither the indexers being added nor those being removed in this save count.
        var skipped = tracked.Where(entry => entry.State is EntityState.Added or EntityState.Deleted).Select(entry => entry.Entity.Id).ToArray();
        var used = new int[IndexerColourCount];
        foreach (var colour in await AcquisitionIndexers.AsNoTracking().Where(indexer => !skipped.Contains(indexer.Id))
                     .Select(indexer => indexer.ColorIndex).ToListAsync(cancellationToken).ConfigureAwait(false))
            used[((colour % IndexerColourCount) + IndexerColourCount) % IndexerColourCount]++;
        foreach (var indexer in added)
        {
            var colour = Array.IndexOf(used, used.Min());
            indexer.ColorIndex = colour;
            used[colour]++;
        }
    }

    /// <inheritdoc />
    protected override void OnConfiguring(DbContextOptionsBuilder options)
        => options.UseSqlite(new SqliteConnectionStringBuilder { DataSource = _dbPath }.ToString())
            .AddInterceptors(SqliteWriteDiagnostics.Interceptors).AddInterceptors(CatalogCommitInterceptor.Instance);

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Entry>(e =>
        {
            e.HasIndex(x => new { x.MediaType, x.TmdbId, x.TargetLibraryId }).IsUnique();
            e.HasIndex(x => x.JellyfinItemId);
            e.HasIndex(x => x.State);
        });

        b.Entity<Episode>(e =>
        {
            e.HasIndex(x => new { x.EntryId, x.SeasonNumber, x.EpisodeNumber });
            // TMDB is an episode's identity when it has one; an episode known only from a TVDB-scraped library is
            // identified by its position instead (P10.E1). Either way one row per identity.
            e.HasIndex(x => new { x.EntryId, x.TmdbId }).IsUnique().HasFilter("\"TmdbId\" <> 0");
            e.HasIndex(x => new { x.EntryId, x.SeasonNumber, x.EpisodeNumber }, "IX_Episodes_EntryId_Position")
                .IsUnique().HasFilter("\"TmdbId\" = 0");
            // An episode's item finds its title (ip.43).
            e.HasIndex(x => x.JellyfinItemId);
            e.Ignore(x => x.IsPositionIdentity);
            e.Ignore(x => x.VoteAverage);
            e.HasOne<Entry>().WithMany().HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<EntryBinding>(e =>
        {
            e.HasIndex(x => x.JellyfinItemId).IsUnique();
            e.HasOne<Entry>().WithMany().HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<EpisodeBinding>(e =>
        {
            e.HasIndex(x => x.JellyfinItemId).IsUnique();
            // The further versions of a main episode (ip.43).
            e.HasIndex(x => x.OwnerItemId);
            e.HasOne<Episode>().WithMany().HasForeignKey(x => x.EpisodeId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<VersionKeep>(e =>
        {
            e.HasIndex(x => new { x.EntryId, x.MediaPath }).IsUnique();
            e.HasIndex(x => x.PhysicalIdentity);
            e.HasOne<Entry>().WithMany().HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Episode>().WithMany().HasForeignKey(x => x.EpisodeId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<EpisodeConflict>(e =>
        {
            e.HasIndex(x => x.JellyfinItemId).IsUnique();
            e.HasIndex(x => x.EntryId);
            e.HasOne<Entry>().WithMany().HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Episode>().WithMany().HasForeignKey(x => x.EpisodeId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ReconciliationRun>(e =>
        {
            e.Property(x => x.Status).HasMaxLength(16);
            e.HasIndex(x => x.StartedAt);
        });

        b.Entity<CompletionObservation>(e =>
        {
            e.HasIndex(x => new { x.TargetId, x.UserId }).IsUnique();
            e.HasIndex(x => x.JellyfinItemId);
            e.HasOne<Entry>().WithMany().HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<RetentionPolicySnapshot>(e => e.HasKey(x => x.Id));

        b.Entity<RetentionEvaluation>(e =>
        {
            e.HasIndex(x => x.TargetId).IsUnique();
            e.HasIndex(x => x.Deadline);
            e.HasOne<Entry>().WithMany().HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Episode>().WithMany().HasForeignKey(x => x.EpisodeId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<RetentionOperation>(e =>
        {
            e.HasIndex(x => x.ActionId);
            e.HasIndex(x => new { x.BindingId, x.State });
            e.HasIndex(x => x.PhysicalIdentity);
            // A reclaimed item finds the title it belonged to (ip.43).
            e.HasIndex(x => x.JellyfinItemId);
            e.HasIndex(x => x.PreparedAt);
            // Reclamation operations are the audit trail of deleted media; removing an entry or episode
            // must detach them, never cascade them away (P3.T10).
            e.HasOne<Entry>().WithMany().HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Episode>().WithMany().HasForeignKey(x => x.EpisodeId).OnDelete(DeleteBehavior.SetNull);
        });

        b.Entity<RetentionRun>(e =>
        {
            e.Property(x => x.Status).HasMaxLength(16);
            e.HasIndex(x => x.StartedAt);
        });

        b.Entity<HistoryRecord>(e => e.HasIndex(x => x.EntryId));

        b.Entity<AcquisitionIndexer>(e =>
        {
            e.HasIndex(x => x.Name).IsUnique();
            // A source's synced indexers go with it; a manual indexer has no source.
            e.HasOne<ProwlarrSource>().WithMany().HasForeignKey(x => x.ProwlarrSourceId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<ProwlarrSource>(e => e.HasIndex(x => x.Name).IsUnique());
        b.Entity<AcquisitionDownloadClient>(e => e.HasIndex(x => x.Name).IsUnique());
        b.Entity<AcquisitionQualityProfile>(e => e.HasIndex(x => x.Name).IsUnique());
        b.Entity<AcquisitionSettings>(e =>
        {
            // A selected client or default profile cannot disappear underneath the settings (P4.A2).
            e.HasOne<AcquisitionDownloadClient>().WithMany().HasForeignKey(x => x.DownloadClientId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne<AcquisitionQualityProfile>().WithMany().HasForeignKey(x => x.DefaultQualityProfileId)
                .OnDelete(DeleteBehavior.Restrict);
        });
        // Validated in code, not by a foreign key: adding one to Entries would make SQLite rebuild the catalog table
        // during the upgrade. Profile deletion refuses while an entry still uses the profile (P4.A2).
        b.Entity<Entry>(e => e.HasIndex(x => x.QualityProfileId));
        b.Entity<GrabOperation>(e =>
        {
            e.Property(x => x.State).HasMaxLength(16);
            e.HasIndex(x => new { x.RequestedBy, x.IdempotencyKey }).IsUnique();
            // Durable single ownership of a target and of a client/hash while an operation is active (P4.A5).
            e.HasIndex(x => x.ActiveTarget).IsUnique();
            e.HasIndex(x => x.ActiveHash).IsUnique();
            e.HasIndex(x => x.State);
            e.HasIndex(x => x.EntryId);
            // Grab operations are the audit of client handoffs; an entry removal detaches, never erases them.
            e.HasOne<Entry>().WithMany().HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Episode>().WithMany().HasForeignKey(x => x.EpisodeId).OnDelete(DeleteBehavior.SetNull);
            // Releasing a grab's target clears its claims' keys (GrabClaimRelease trigger, migration SeasonPacks).
            e.ToTable(table => table.HasTrigger("GrabClaimRelease"));
        });
        b.Entity<GrabRequestKey>(e =>
        {
            // A key answers once per requester, like a grab's own (RequestedBy, IdempotencyKey).
            e.HasIndex(x => new { x.RequestedBy, x.IdempotencyKey }).IsUnique();
            e.HasOne<GrabOperation>().WithMany().HasForeignKey(x => x.GrabId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<GrabClaim>(e =>
        {
            // One active claim per episode target key across every grab, single-episode and pack alike.
            e.HasIndex(x => x.ActiveKey).IsUnique();
            e.HasIndex(x => new { x.GrabId, x.EpisodeId }).IsUnique();
            e.HasIndex(x => x.EpisodeId);
            e.HasOne<GrabOperation>().WithMany().HasForeignKey(x => x.GrabId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Episode>().WithMany().HasForeignKey(x => x.EpisodeId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<ImportOperation>(e =>
        {
            e.Property(x => x.State).HasMaxLength(16);
            // One open import per grab; terminal operations release the key (P5.I2).
            e.HasIndex(x => x.OpenGrabKey).IsUnique();
            e.HasIndex(x => x.GrabId);
            e.HasIndex(x => x.State);
            e.HasIndex(x => x.EntryId);
            e.HasIndex(x => x.InfoHash);
            // Imports are the audit of library files the plugin created; an entry removal detaches them.
            e.HasOne<Entry>().WithMany().HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Episode>().WithMany().HasForeignKey(x => x.EpisodeId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<GrabOperation>().WithMany().HasForeignKey(x => x.GrabId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<SeedReleaseOperation>(e =>
        {
            e.Property(x => x.State).HasMaxLength(16);
            e.HasIndex(x => x.ImportOperationId).IsUnique();
            e.HasIndex(x => x.State);
            e.HasIndex(x => x.SeedingPhysicalIdentity);
            e.HasOne<ImportOperation>().WithMany().HasForeignKey(x => x.ImportOperationId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<DownloadClientPathMapping>(e =>
        {
            e.HasIndex(x => new { x.DownloadClientId, x.Order }).IsUnique();
            e.HasOne<AcquisitionDownloadClient>().WithMany().HasForeignKey(x => x.DownloadClientId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<ReleaseBlocklistEntry>(e =>
        {
            e.HasIndex(x => x.InfoHash);
            e.HasIndex(x => new { x.IndexerId, x.SourceGuid });
        });
        b.Entity<AutomationTargetState>(e =>
        {
            e.HasIndex(x => x.NextSearchAt);
            e.HasIndex(x => x.EntryId);
            e.HasOne<Entry>().WithMany().HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<AutomationDecision>(e =>
        {
            e.HasIndex(x => x.CreatedAt);
            e.HasIndex(x => x.EntryId);
            e.HasIndex(x => x.RunId);
        });
        b.Entity<AutomationRun>(e =>
        {
            e.Property(x => x.Status).HasMaxLength(16);
            e.HasIndex(x => x.StartedAt);
        });
        b.Entity<IndexerBudgetState>(e =>
            e.HasOne<AcquisitionIndexer>().WithMany().HasForeignKey(x => x.IndexerId).OnDelete(DeleteBehavior.Cascade));
        b.Entity<UpgradeOperation>(e =>
        {
            e.HasIndex(x => x.OpenTargetKey).IsUnique();
            e.HasIndex(x => x.State);
            e.HasIndex(x => x.NewGrabId);
            e.HasOne<Entry>().WithMany().HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<GrabOperation>(e => e.HasIndex(x => new { x.Automatic, x.CreatedAt }));
        b.Entity<TraktObservation>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.JellyfinItemId }).IsUnique();
            e.HasIndex(x => new { x.UserId, x.SeriesId });
            e.HasIndex(x => new { x.UserId, x.SeasonId });
        });
        b.Entity<TitleRating>(e =>
        {
            e.HasIndex(x => new { x.EntryId, x.Source, x.Provider }).IsUnique();
            // Ratings belong to the title; removing the entry removes them.
            e.HasOne<Entry>().WithMany().HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<RatingsFetch>(e =>
        {
            // One attempt per title identity, outliving any one entry (review 2026-10-07 round 2, P2 5).
            e.HasIndex(x => new { x.MediaType, x.TmdbId }).IsUnique();
            e.HasIndex(x => x.AttemptedAt);
        });
        b.Entity<TraktActivityEntry>(e =>
        {
            e.ToTable("TraktActivity");
            e.Property(x => x.Direction).HasMaxLength(8);
            e.Property(x => x.Title).HasMaxLength(300);
            e.Property(x => x.Code).HasMaxLength(16);
            e.Property(x => x.State).HasMaxLength(16);
            e.Property(x => x.Kind).HasMaxLength(8);
            e.HasIndex(x => new { x.UserId, x.ItemId, x.Direction });
            e.HasIndex(x => x.At);
        });
        b.Entity<Notification>(e =>
        {
            e.Property(x => x.Type).HasMaxLength(16);
            e.Property(x => x.Key).HasMaxLength(200);
            e.Property(x => x.Title).HasMaxLength(300);
            e.Property(x => x.Detail).HasMaxLength(500);
            e.Property(x => x.Section).HasMaxLength(64);
            e.Property(x => x.Href).HasMaxLength(200);
            e.HasIndex(x => x.Key).IsUnique();
            e.HasIndex(x => x.CreatedAt);
        });
        b.Entity<NotificationSeen>(e =>
        {
            e.ToTable("NotificationsSeen");
            e.HasKey(x => x.UserId);
        });
        b.Entity<NotificationRead>(e =>
        {
            e.HasKey(x => new { x.UserId, x.Key });
            e.Property(x => x.Key).HasMaxLength(200);
            e.HasIndex(x => x.ReadAt);
        });
        b.Entity<TraktAccount>(e =>
        {
            e.HasKey(x => x.UserId);
            e.Property(x => x.TraktUsername).HasMaxLength(100);
            e.Property(x => x.AvatarUrl).HasMaxLength(500);
            e.Property(x => x.TokenRef).HasMaxLength(64);
            e.Property(x => x.State).HasMaxLength(16);
            e.Property(x => x.ExcludedLibraryIds).HasMaxLength(2000);
            e.Property(x => x.ImportStamps).HasMaxLength(2000);
            e.Property(x => x.LastSyncError).HasMaxLength(300);
        });
        b.Entity<IntroDbLookup>(e =>
        {
            e.HasKey(x => x.ItemId);
            e.Property(x => x.ItemId).ValueGeneratedNever();
            e.Property(x => x.Outcome).HasMaxLength(16);
            e.HasIndex(x => x.Outcome);
        });
    }
}

/// <summary>Tells New Releases' cache once a transaction that changed the catalog has committed (its saves told it before the commit).</summary>
internal sealed class CatalogCommitInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
{
    public static CatalogCommitInterceptor Instance { get; } = new();

    public override void TransactionCommitted(System.Data.Common.DbTransaction transaction,
        Microsoft.EntityFrameworkCore.Diagnostics.TransactionEndEventData eventData)
    {
        if (eventData.Context is ModDbContext context && context.TakeCatalogUncommitted()) JellyfinMod.Services.CatalogSignals.Raise();
    }

    public override Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction,
        Microsoft.EntityFrameworkCore.Diagnostics.TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        TransactionCommitted(transaction, eventData);
        return Task.CompletedTask;
    }

    public override void TransactionRolledBack(System.Data.Common.DbTransaction transaction,
        Microsoft.EntityFrameworkCore.Diagnostics.TransactionEndEventData eventData)
    {
        if (eventData.Context is ModDbContext context) context.TakeCatalogUncommitted();
    }

    public override Task TransactionRolledBackAsync(System.Data.Common.DbTransaction transaction,
        Microsoft.EntityFrameworkCore.Diagnostics.TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        TransactionRolledBack(transaction, eventData);
        return Task.CompletedTask;
    }
}

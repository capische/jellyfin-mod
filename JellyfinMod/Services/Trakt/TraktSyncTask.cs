using MediaBrowser.Model.Tasks;

namespace JellyfinMod.Services.Trakt;

/// <summary>"Sync with Trakt" (Phase 14): every linked person's sync, once a day by default (Scheduled Tasks can change it).</summary>
public sealed class TraktSyncTask(TraktSyncService sync) : IScheduledTask
{
    /// <inheritdoc />
    public string Name => "Sync with Trakt";

    /// <inheritdoc />
    public string Key => "JellyfinModTraktSync";

    /// <inheritdoc />
    public string Description => "Brings each person's watches from Trakt and sends the watches Trakt is missing (JellyfinMod).";

    /// <inheritdoc />
    public string Category => "JellyfinMod";

    /// <inheritdoc />
    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken) => sync.RunAllAsync(cancellationToken);

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
        [new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(4).Ticks }];
}

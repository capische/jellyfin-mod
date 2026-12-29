using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using JellyfinMod.Data;
using JellyfinMod.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Deleting files at once and the disk's figures (ds.t27, ds.t28; Astra review of disk space, findings 1 to 8), through the real HTTP
/// host, database and files.
/// </summary>
internal sealed class DiskSpaceScenario(World world, PluginHost host, HttpClient admin, HttpClient ordinary, string dbPath, Guid movieId, Guid seriesId)
{
    private int _made;
    private string _folder = string.Empty;

    public async Task RunAsync()
    {
        await using (var database = new ModDbContext(dbPath))
            _folder = Path.GetDirectoryName((await database.EntryBindings.AsNoTracking().FirstAsync(value => value.EntryId == movieId && value.MediaPath != null)).MediaPath)!;
        await ReplacedFileAsync();
        await PlaybackAsync();
        await QuarantineFolderAsync();
        await NativeCleanupAsync();
        await HiddenEpisodeAsync();
        await HiddenCopyAsync();
        await WatchedOnlyAsync();
        // The profile menu's gauges: each library disk once, for administrators only.
        var disks = JsonDocument.Parse(await admin.GetStringAsync("/JellyfinMod/DiskSpace")).RootElement.EnumerateArray().ToArray();
        Check(disks.Length > 0 && disks.All(disk => disk.GetProperty("totalBytes").GetInt64() >= disk.GetProperty("freeBytes").GetInt64() &&
                world.Movies.Location.StartsWith(disk.GetProperty("mount").GetString()!, StringComparison.Ordinal) && disk.GetProperty("libraries").GetArrayLength() > 0),
            "Each library disk is listed with its mount: " + string.Join(' ', disks));
        using (var refused = await host.Client(world.Ordinary, false).GetAsync("/JellyfinMod/DiskSpace")) Check((int)refused.StatusCode == 403, $"Not for others: {(int)refused.StatusCode}");
        await FiguresAsync();
        Console.WriteLine("PASS: disk space: a replaced file, late playback, a writable quarantine, a failed native cleanup and a hidden episode keep their files; " +
            "Remove Watched Episodes takes only what its user has watched and nobody is in the middle of, asked again right before each file goes; " +
            "the queue's figures count each download once, name the downloads' own disk only, and show each user their own part");
    }

    /// <summary>Finding 1: the binding keeps its id when its file is replaced in place, and the replacement was never confirmed.</summary>
    private async Task ReplacedFileAsync()
    {
        var (shown, other) = (await VersionAsync(), await VersionAsync());
        using (var unnamed = await admin.PostAsJsonAsync(Address(movieId), new { files = new[] { new { bindingId = shown.Id } } }))
            Check((int)unnamed.StatusCode == 400 && File.Exists(shown.MediaPath), "A file that is not named as it was shown is not deleted");
        using (var forbidden = await ordinary.PostAsJsonAsync(Address(movieId), Body(shown)))
            Check((int)forbidden.StatusCode == 403 && File.Exists(shown.MediaPath), "An ordinary user cannot delete a file at once");

        await File.WriteAllTextAsync(shown.MediaPath + ".new", "a better release of the same movie");
        File.Move(shown.MediaPath + ".new", shown.MediaPath!, true);
        await VersionAsync(); // its scan reconciles the whole folder
        await UntilAsync(async () => (await BindingAsync(shown.Id)) is { } now && now.MediaPath == shown.MediaPath && now.FileFingerprint != shown.FileFingerprint,
            "Reconciliation records the replacement on the same binding");
        var (status, answer) = await DeleteAsync(movieId, shown, other);
        Check(status == 409 && answer.GetProperty("reason").GetString() == "media_identity_changed" && answer.GetProperty("files").GetArrayLength() == 0 &&
            File.ReadAllText(shown.MediaPath!) == "a better release of the same movie" && File.Exists(other.MediaPath), $"A file replaced after it was shown stays: {status} {answer}");
        var current = (await BindingAsync(shown.Id))!;
        (status, answer) = await DeleteAsync(movieId, current, other);
        Check(status == 200 && answer.GetProperty("reason").ValueKind == JsonValueKind.Null && Deleted(answer).SequenceEqual([true, true]) &&
            !File.Exists(current.MediaPath) && !File.Exists(other.MediaPath) && Held(current) == 0 && Held(other) == 0 &&
            answer.GetProperty("disk").GetProperty("freeBytes").GetInt64() > 0, $"Shown again, both are deleted for good and the disk is read: {status} {answer}");
    }

    /// <summary>Finding 2: playback that starts after the checks, before the move and before the unlink.</summary>
    private async Task PlaybackAsync()
    {
        var file = await VersionAsync();
        // The sessions are read by the checks, after the users' data is kept, right before the move, and right before the unlink.
        var (status, answer) = await WithSessionAsync(3, () => world.Native.Playing[file.JellyfinItemId] = true, () => DeleteAsync(movieId, file));
        Check(status == 409 && answer.GetProperty("reason").GetString() == "active_session" && File.Exists(file.MediaPath) && Held(file) == 0,
            $"Playback that starts before the move keeps the file: {status} {answer}");
        world.Native.Playing.Clear();
        (status, answer) = await WithSessionAsync(4, () => world.Native.Playing[file.JellyfinItemId] = true, () => DeleteAsync(movieId, file));
        Check(status == 200 && Deleted(answer).SequenceEqual([false]) && !File.Exists(file.MediaPath) && Held(file) == 1,
            $"The refusal left nothing open, and playback that starts after the move keeps the file in the quarantine: {status} {answer}");
        world.Native.Playing.Clear();
        var unread = await VersionAsync();
        (status, answer) = await WithSessionAsync(4, () => throw new IOException("the sessions cannot be read"), () => DeleteAsync(movieId, unread));
        Check(status == 200 && Deleted(answer).SequenceEqual([false]) && Held(unread) == 1, $"Playback that cannot be told keeps it there too: {status} {answer}");
    }

    /// <summary>Finding 3: a quarantine or purge folder others may write to.</summary>
    private async Task QuarantineFolderAsync()
    {
        if (OperatingSystem.IsWindows()) return;
        const UnixFileMode Own = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        var quarantine = QuarantineOf(_folder);
        foreach (var (folder, others) in new[] { (Path.Combine(quarantine, ".purging"), UnixFileMode.OtherWrite), (quarantine, UnixFileMode.GroupWrite) })
        {
            var file = await VersionAsync();
            File.SetUnixFileMode(folder, Own | others);
            var (status, answer) = await DeleteAsync(movieId, file);
            File.SetUnixFileMode(folder, Own);
            Check(status == 200 && Deleted(answer).SequenceEqual([false]) && !File.Exists(file.MediaPath) && Held(file) == 1,
                $"Nothing is deleted at once in a folder others can write to ({Path.GetFileName(folder)}, {others}): {status} {answer}");
        }
    }

    /// <summary>Finding 4: Jellyfin keeps its item, so the file is kept too and the rest of the batch stays.</summary>
    private async Task NativeCleanupAsync()
    {
        var (first, second) = (await VersionAsync(), await VersionAsync());
        world.Native.Undeletable.Add(first.JellyfinItemId);
        var (status, answer) = await DeleteAsync(movieId, first, second);
        world.Native.Undeletable.Remove(first.JellyfinItemId);
        Check(status == 409 && answer.GetProperty("reason").GetString() == "reclaimed_native_cleanup_failed" && Deleted(answer).SequenceEqual([false]) &&
            Held(first) == 1 && File.Exists(second.MediaPath) && await BindingAsync(second.Id) is not null,
            $"A file whose item Jellyfin keeps waits in the quarantine, and the batch stops there: {status} {answer}");
        using var scope = host.App.Services.CreateScope();
        Check(await scope.ServiceProvider.GetRequiredService<RetentionExecutor>().RetryNativeCleanupAsync(CancellationToken.None) == 1 &&
            world.Native.Items.All(item => item.Id != first.JellyfinItemId), "The next run removes that item");
        (status, answer) = await DeleteAsync(movieId, second);
        Check(status == 200 && Deleted(answer).SequenceEqual([true]) && !File.Exists(second.MediaPath), $"The rest can still be deleted: {status} {answer}");
    }

    /// <summary>Finding 7: an episode, or one version of it, this administrator may not see refuses the whole batch before anything goes.</summary>
    private async Task HiddenEpisodeAsync()
    {
        string season;
        await using (var database = new ModDbContext(dbPath))
            season = Path.GetDirectoryName((await database.EpisodeBindings.AsNoTracking().FirstAsync(value => value.MediaPath != null &&
                database.Episodes.Any(episode => episode.Id == value.EpisodeId && episode.EntryId == seriesId))).MediaPath)!;
        var paths = new[] { "Auto Show (2024) S01E01 - space 1080p.mkv", "Auto Show (2024) S01E01 - space 720p.mkv" }.Select(name => Path.Combine(season, name)).ToArray();
        foreach (var path in paths) await File.WriteAllTextAsync(path, path);
        world.Native.Scan(paths[0]);
        var main = (MediaBrowser.Controller.Entities.TV.Episode)world.Native.Items.Single(item => item.Path == paths[0]);
        var further = world.Native.AddEpisodeVersion(main, paths[1]);
        EpisodeBinding[] bindings = [];
        await UntilAsync(async () =>
        {
            await using var database = new ModDbContext(dbPath);
            bindings = await database.EpisodeBindings.AsNoTracking().Where(value => paths.Contains(value.MediaPath) && value.FileFingerprint != null)
                .OrderByDescending(value => value.MediaPath).ToArrayAsync();
            return bindings.Length == 2;
        }, "Both versions of the episode are bound");
        foreach (var hidden in new[] { further, main })
        {
            hidden.Tags = ["jfmod-space-hidden"];
            world.Admin.SetPreference(PreferenceKind.BlockedTags, ["jfmod-space-hidden"]);
            using var refused = await admin.PostAsJsonAsync(Address(seriesId), Body(bindings));
            world.Admin.SetPreference(PreferenceKind.BlockedTags, []);
            hidden.Tags = [];
            Check((int)refused.StatusCode == 404 && paths.All(File.Exists), $"A hidden {Path.GetFileName(hidden.Path)} answers 404 and nothing went: {(int)refused.StatusCode}");
        }

        using var response = await admin.PostAsJsonAsync(Address(seriesId), Body(bindings));
        Check(response.IsSuccessStatusCode && !paths.Any(File.Exists), "Seen, both are deleted: " + await response.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// Remove Watched Episodes is held to by the server, whatever the page read before (Astra review of ip.48, P1 1 to 4): the caller's own
    /// watched state, everybody's place in any copy, a file that holds more than the episode, one that may be another, and a change at the last moment.
    /// </summary>
    private async Task WatchedOnlyAsync()
    {
        string season;
        await using (var database = new ModDbContext(dbPath))
            season = Path.GetDirectoryName((await database.EpisodeBindings.AsNoTracking().FirstAsync(value => value.MediaPath != null &&
                database.Episodes.Any(episode => episode.Id == value.EpisodeId && episode.EntryId == seriesId))).MediaPath)!;
        var paths = new[] { "Auto Show (2024) S01E01 - seen 1080p.mkv", "Auto Show (2024) S01E01 - seen 720p.mkv" }.Select(name => Path.Combine(season, name)).ToArray();
        foreach (var path in paths) await File.WriteAllTextAsync(path, path);
        world.Native.Scan(paths[0]);
        var main = (MediaBrowser.Controller.Entities.TV.Episode)world.Native.Items.Single(item => item.Path == paths[0]);
        var further = (MediaBrowser.Controller.Entities.TV.Episode)world.Native.AddEpisodeVersion(main, paths[1]);
        EpisodeBinding[] bound = [];
        await UntilAsync(async () =>
        {
            await using var database = new ModDbContext(dbPath);
            bound = await database.EpisodeBindings.AsNoTracking().Where(value => paths.Contains(value.MediaPath) && value.FileFingerprint != null)
                .OrderBy(value => value.MediaPath).ToArrayAsync();
            return bound.Length == 2;
        }, "Both copies of the watched episode are bound");
        var (first, second) = (bound.Single(value => value.JellyfinItemId == main.Id), bound.Single(value => value.JellyfinItemId == further.Id));
        void State(Guid user, Guid item, bool played, int minutes = 0) => world.Native.UserData[(user, item)] =
            new MediaBrowser.Controller.Entities.UserItemData { Key = item.ToString("N"), Played = played, PlaybackPositionTicks = TimeSpan.FromMinutes(minutes).Ticks };
        void Fresh(bool watched)
        {
            foreach (var user in world.Users)
                foreach (var item in new[] { main.Id, further.Id }) State(user.Id, item, false);
            if (watched) State(world.Admin.Id, main.Id, true);
        }

        async Task<(int, JsonElement)> WatchedAsync(params EpisodeBinding[] files)
        {
            using var response = await admin.PostAsJsonAsync(Address(seriesId), new
                { watchedOnly = true, files = files.Select(file => new { bindingId = file.Id, confirm = Confirm(file.MediaPath, file.FileFingerprint, file.EpisodeId) }) });
            return ((int)response.StatusCode, JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement);
        }

        // The rule says yes to both as they are now: only then is a file's name in the request looked at, and this one is wrong.
        async Task MayGoAsync(string when)
        {
            foreach (var file in new[] { first, second })
            {
                using var response = await admin.PostAsJsonAsync(Address(seriesId), new
                    { watchedOnly = true, files = new[] { new { bindingId = file.Id, confirm = Confirm(file.MediaPath, "another file") } } });
                var reason = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("reason").GetString();
                Check(reason == "media_identity_changed" && paths.All(File.Exists), $"{when}: the rule lets {Path.GetFileName(file.MediaPath)} go: {reason}");
            }
        }

        async Task StaysAsync(string when, params EpisodeBinding[] files)
        {
            var (status, answer) = await WatchedAsync(files);
            Check(status == 409 && answer.GetProperty("reason").GetString() == "confirmation_changed" && answer.GetProperty("files").GetArrayLength() == 0 && paths.All(File.Exists),
                $"{when}: nothing goes: {status} {answer}");
        }

        async Task ChangeAsync(Action<ModDbContext, EpisodeBinding> change)
        {
            await using var database = new ModDbContext(dbPath);
            change(database, await database.EpisodeBindings.SingleAsync(value => value.Id == second.Id));
            await database.SaveChangesAsync();
        }

        // This world's scan gives no TMDB id, so both are bound by their number only.
        await using (var database = new ModDbContext(dbPath))
            await database.EpisodeBindings.Where(value => value.Id == first.Id || value.Id == second.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(value => value.IdentityUnverified, false));
        Fresh(true);
        await MayGoAsync("Watched");
        Fresh(false);
        await StaysAsync("Not watched, or marked unwatched since the page was read", first, second);
        State(world.Ordinary.Id, main.Id, true);
        await StaysAsync("Watched by somebody else only", first, second);
        Fresh(true);
        State(world.Ordinary.Id, further.Id, false, 12);
        await StaysAsync("Somebody is in the middle of the other copy", first);
        Fresh(true);
        world.Native.Playing[further.Id] = true;
        await StaysAsync("Somebody plays the other copy", first);
        world.Native.Playing.Clear();
        await MayGoAsync("Nobody plays it now");
        further.IndexNumberEnd = 2;
        await StaysAsync("The second copy holds the next episode too", second);
        further.IndexNumberEnd = null;
        await ChangeAsync((_, binding) => binding.IdentityUnverified = true);
        await StaysAsync("The second copy may be another episode", second);
        // Watched there only, it says nothing of this episode.
        State(world.Admin.Id, main.Id, false);
        State(world.Admin.Id, further.Id, true);
        await StaysAsync("Only the copy that may be another episode was watched", first);
        await ChangeAsync((_, binding) => binding.IdentityUnverified = false);
        Fresh(true);
        await MayGoAsync("Both are known again");
        var conflict = Guid.NewGuid();
        await ChangeAsync((database, binding) => database.EpisodeConflicts.Add(new EpisodeConflict { Id = conflict, EntryId = seriesId, EpisodeId = binding.EpisodeId,
            JellyfinItemId = binding.JellyfinItemId, ObservedTmdbId = 990001, ObservedSeasonNumber = 1, ObservedEpisodeNumber = 9 }));
        await StaysAsync("Which episode the second copy is waits for an administrator", second);
        await using (var database = new ModDbContext(dbPath)) await database.EpisodeConflicts.Where(value => value.Id == conflict).ExecuteDeleteAsync();

        // A page from before this rule does not say which it asks for (Astra review of ip.50, P1 5).
        using (var old = await admin.PostAsJsonAsync(Address(seriesId), new { files = new[] { new { bindingId = first.Id, confirm = Confirm(first.MediaPath, first.FileFingerprint, first.EpisodeId) } } }))
            Check((int)old.StatusCode == 400 && paths.All(File.Exists), $"A request that does not say whether only watched files go is refused: {(int)old.StatusCode}");

        // The file was moved to another episode after it was shown, which was watched too (P1 1).
        Guid was = second.EpisodeId, now;
        await using (var database = new ModDbContext(dbPath))
            now = (await database.Episodes.AsNoTracking().FirstAsync(value => value.EntryId == seriesId && value.Id != was)).Id;
        await ChangeAsync((_, binding) => binding.EpisodeId = now);
        await StaysAsync("The file is another episode's by now", second);
        using (var moved = await admin.PostAsJsonAsync(Address(seriesId), Body([second])))
            Check((int)moved.StatusCode == 409 && paths.All(File.Exists), $"Nor does Remove All take it: {(int)moved.StatusCode}");
        await ChangeAsync((_, binding) => binding.EpisodeId = was);

        // Somebody is in the middle of this episode in a file that holds it with the one before (P1 4).
        await using (var database = new ModDbContext(dbPath))
        {
            var other = await database.EpisodeBindings.AsNoTracking().FirstAsync(value => value.EpisodeId != was && database.Episodes.Any(episode => episode.Id == value.EpisodeId &&
                episode.EntryId == seriesId && episode.SeasonNumber == 1));
            var both = (MediaBrowser.Controller.Entities.TV.Episode)world.Native.Items.Single(item => item.Id == other.JellyfinItemId);
            var (from, to) = (both.IndexNumber, both.IndexNumberEnd);
            (both.IndexNumber, both.IndexNumberEnd) = (1, 2);
            State(world.Ordinary.Id, both.Id, false, 8);
            await StaysAsync("Somebody is in the middle of a file that holds this episode too", first);
            (both.IndexNumber, both.IndexNumberEnd) = (8, 9);
            await MayGoAsync("That file holds other episodes");
            // One whose name alone says so (Astra's last review of ip.50, P2 2).
            (both.IndexNumber, both.IndexNumberEnd) = (1, null);
            async Task NamedAsync(string? name) => await ChangePathAsync(other.Id, name is null ? other.MediaPath : Path.Combine(season, name));
            await NamedAsync("Auto Show S01E01- S01E02 (2).mkv");
            await StaysAsync("Somebody is in the middle of a file whose name says it holds this episode too", first);
            await NamedAsync("Auto Show S01E08- S01E09 (2).mkv");
            await MayGoAsync("Its name says other episodes");
            await NamedAsync(null);
            (both.IndexNumber, both.IndexNumberEnd) = (from, to);
            world.Native.UserData.TryRemove((world.Ordinary.Id, both.Id), out _);
        }

        async Task ChangePathAsync(Guid id, string? path)
        {
            await using var database = new ModDbContext(dbPath);
            await database.EpisodeBindings.Where(value => value.Id == id).ExecuteUpdateAsync(set => set.SetProperty(value => value.MediaPath, path));
        }

        // Every check has passed and the removal is recorded when somebody's place in it is saved.
        var (late, said) = await WithSessionAsync(3, () => State(world.Ordinary.Id, main.Id, false, 20), () => WatchedAsync(first));
        Check(late == 409 && said.GetProperty("reason").GetString() == "confirmation_changed" && paths.All(File.Exists), $"A place saved right before the file goes keeps it: {late} {said}");

        Fresh(true);
        // Two items merged into one, the main one first: the other becomes the main one when it goes (P2 7).
        (main.LocalAlternateVersions, further.OwnerId) = ([], Guid.Empty);
        main.LinkedAlternateVersions = [new MediaBrowser.Controller.Entities.LinkedChild { ItemId = further.Id, Type = MediaBrowser.Controller.Entities.LinkedChildType.LinkedAlternateVersion }];
        var (status, answer) = await WatchedAsync(first, second);
        Check(status == 200 && Deleted(answer).SequenceEqual([true, true]) && !paths.Any(File.Exists), $"Watched, and nobody in the middle of it, both copies go: {status} {answer}");
        foreach (var user in world.Users)
            foreach (var item in new[] { main.Id, further.Id }) world.Native.UserData.TryRemove((user.Id, item), out _);
    }

    /// <summary>A second copy of the movie that Jellyfin files as an item of its own, hidden from this administrator, answers as none (Codex
    /// review 2026-12-23, P1 2).</summary>
    private async Task HiddenCopyAsync()
    {
        int tmdb;
        await using (var database = new ModDbContext(dbPath)) tmdb = (await database.Entries.AsNoTracking().SingleAsync(value => value.Id == movieId)).TmdbId;
        var path = Path.Combine(world.Movies.Location, "Disk space second copy", "Disk space second copy.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var copy = await VersionAsync(path, tmdb);
        var item = world.Native.Items.Single(value => value.Id == copy.JellyfinItemId);
        Check(item is MediaBrowser.Controller.Entities.Video { PrimaryVersionId: null }, "The copy is an item of its own");
        item.Tags = ["jfmod-space-hidden"];
        world.Admin.SetPreference(PreferenceKind.BlockedTags, ["jfmod-space-hidden"]);
        int status, removed;
        using (var refused = await admin.PostAsJsonAsync(Address(movieId), Body(copy))) status = (int)refused.StatusCode;
        using (var refused = await admin.PostAsync($"/JellyfinMod/Entries/{movieId}/Versions/{copy.Id}/Remove", null)) removed = (int)refused.StatusCode;
        world.Admin.SetPreference(PreferenceKind.BlockedTags, []);
        item.Tags = [];
        Check(status == 404 && removed == 404 && File.Exists(copy.MediaPath), $"A hidden copy of a visible movie answers 404, deleted at once or not, and stays: {status} {removed}");
        var (seen, answer) = await DeleteAsync(movieId, copy);
        Check(seen == 200 && !File.Exists(copy.MediaPath), $"Seen, it goes: {seen} {answer}");
    }

    /// <summary>Findings 5, 6 and 8: what is still to download, on which disk, and who sees it.</summary>
    private async Task FiguresAsync()
    {
        const long MovieBytes = 40_000_000_000, SeriesBytes = 7_000_000_000, HeldBytes = 3_000_000_000;
        // This user sees the TV library alone, and is no administrator here.
        var tvOnly = host.Client(world.RestrictedAdmin, false);
        var before = await DiskAsync(admin);
        Check(before.GetProperty("downloads").GetBoolean() && Libraries(before).Contains("TV", StringComparer.OrdinalIgnoreCase),
            "The download client's folder and the libraries share a disk: " + before);
        var private_ = await QueueVisibleAsync(true);
        var own = await DiskAsync(tvOnly);
        var added = new List<Guid>();
        await using (var database = new ModDbContext(dbPath))
        {
            var template = await database.GrabOperations.AsNoTracking().FirstAsync();
            foreach (var (entryId, size, state) in new[] { (movieId, MovieBytes, GrabStates.Accepted), (seriesId, SeriesBytes, GrabStates.Accepted), (movieId, HeldBytes, GrabStates.Pending) })
            {
                var grab = new GrabOperation
                {
                    RequestedBy = world.Admin.Id, IdempotencyKey = "space-" + added.Count, RequestFingerprint = "space", EntryId = entryId, SearchId = template.SearchId,
                    ReleaseId = "space-" + added.Count, IndexerId = template.IndexerId, IndexerName = template.IndexerName, SourceGuid = "space-" + added.Count,
                    RawTitle = "Space.Release", ProfileId = template.ProfileId, DownloadClientId = template.DownloadClientId, State = state, Size = size,
                    ActiveTarget = "space:" + added.Count, HoldUntil = DateTime.UtcNow.AddDays(1)
                };
                database.GrabOperations.Add(grab);
                added.Add(grab.Id);
                // Its import exists and nothing has said yet how large the torrent is.
                if (state == GrabStates.Accepted)
                    database.ImportOperations.Add(new ImportOperation
                    {
                        GrabId = grab.Id, OpenGrabKey = grab.Id.ToString("N"), EntryId = entryId, TargetLibraryId = Guid.NewGuid(), DownloadClientId = template.DownloadClientId,
                        InfoHash = Convert.ToHexStringLower(SHA1.HashData(grab.Id.ToByteArray())), ReleaseTitle = "Space.Release", Intent = "acquire", State = ImportStates.Waiting,
                        CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
                    });
            }

            await database.SaveChangesAsync();
        }

        // A pack of 40 GB whose episodes are all imported and seeding with 12 GB of it there, and a client that has not answered since the start
        // (second review of 2026-12-23, P2 6): it still needs the rest.
        const long PackBytes = 40_000_000_000, PackThere = 12_000_000_000;
        await using (var database = new ModDbContext(dbPath))
        {
            var template = await database.GrabOperations.AsNoTracking().FirstAsync(value => value.Id == added[1]);
            var pack = template;
            (pack.Id, pack.IdempotencyKey, pack.ReleaseId, pack.SourceGuid, pack.ActiveTarget, pack.Size) = (Guid.NewGuid(), "space-pack", "space-pack", "space-pack", null, PackBytes);
            database.GrabOperations.Add(pack);
            added.Add(pack.Id);
            var hash = Convert.ToHexStringLower(SHA1.HashData(pack.Id.ToByteArray()));
            foreach (var (there, seen) in new[] { (PackThere, 0), (PackThere / 2, -5) })
            {
                var import = new ImportOperation
                {
                    GrabId = pack.Id, EntryId = seriesId, TargetLibraryId = Guid.NewGuid(), DownloadClientId = pack.DownloadClientId, InfoHash = hash, ReleaseTitle = "Space.Release",
                    Intent = "acquire", State = ImportStates.Completed, SizeBytes = PackBytes, DownloadedBytes = there, ObservedAt = DateTime.UtcNow.AddMinutes(seen),
                    CompletedDownloadAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow.AddMinutes(seen), UpdatedAt = DateTime.UtcNow
                };
                database.ImportOperations.Add(import);
                database.SeedReleaseOperations.Add(new SeedReleaseOperation
                {
                    ImportOperationId = import.Id, GrabId = pack.Id, EntryId = seriesId, InfoHash = hash, DownloadClientId = import.DownloadClientId, State = SeedReleaseStates.Waiting,
                    SeedingPath = "/nowhere", LibraryPath = "/nowhere", SeedingPhysicalIdentity = "none", PreparedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
                });
            }

            await database.SaveChangesAsync();
        }

        long Added(JsonElement now, JsonElement then) => now.GetProperty("toDownloadBytes").GetInt64() - then.GetProperty("toDownloadBytes").GetInt64();
        var all = await DiskAsync(admin);
        Check(Added(all, before) == MovieBytes + SeriesBytes + HeldBytes + PackBytes - PackThere, "Each download counts once with its known size: " + all);
        var part = await DiskAsync(tvOnly);
        Check(Added(part, own) == SeriesBytes + PackBytes - PackThere && Libraries(part).SequenceEqual(["TV"]),
            $"A user of the TV library alone is told of its downloads and its name only: {part}");
        await using (var database = new ModDbContext(dbPath))
        {
            await database.SeedReleaseOperations.Where(value => added.Contains(value.GrabId)).ExecuteDeleteAsync();
            await database.ImportOperations.Where(value => added.Contains(value.GrabId)).ExecuteDeleteAsync();
            await database.GrabOperations.Where(value => added.Contains(value.Id)).ExecuteDeleteAsync();
        }

        await QueueVisibleAsync(private_);
        // The client's folder is on a mount that is gone.
        var folders = new Dictionary<Guid, string>();
        await using (var database = new ModDbContext(dbPath))
        {
            foreach (var client in await database.AcquisitionDownloadClients.ToListAsync())
            {
                folders[client.Id] = client.LocalDirectory;
                client.LocalDirectory += "-unmounted";
            }

            await database.SaveChangesAsync();
        }

        var lost = await DiskAsync(admin);
        await using (var database = new ModDbContext(dbPath))
        {
            foreach (var client in await database.AcquisitionDownloadClients.ToListAsync()) client.LocalDirectory = folders[client.Id];
            await database.SaveChangesAsync();
        }

        Check(!lost.GetProperty("downloads").GetBoolean() && lost.GetProperty("freeBytes").GetInt64() > 0, "Without the client's folder the figures decide nothing: " + lost);
        Check((await DiskAsync(admin)).GetProperty("downloads").GetBoolean(), "The folder is back");
    }

    private async Task<bool> QueueVisibleAsync(bool visible)
    {
        await using var database = new ModDbContext(dbPath);
        var settings = await database.AcquisitionSettings.SingleAsync();
        var was = settings.QueueVisibleToUsers;
        settings.QueueVisibleToUsers = visible;
        await database.SaveChangesAsync();
        return was;
    }

    private static async Task<JsonElement> DiskAsync(HttpClient client) =>
        JsonDocument.Parse(await client.GetStringAsync("/JellyfinMod/Queue")).RootElement.GetProperty("disk");

    private static string[] Libraries(JsonElement disk) => disk.GetProperty("libraries").EnumerateArray().Select(name => name.GetString()!).ToArray();

    /// <summary>One more version of the movie, on disk, in Jellyfin and bound.</summary>
    private async Task<EntryBinding> VersionAsync(string? at = null, int? tmdb = null)
    {
        var path = at ?? Path.Combine(_folder, $"Disk space {++_made}.mkv");
        await File.WriteAllTextAsync(path, "disk space version " + _made);
        world.Native.AddMovie(world.Movies, path, tmdb);
        EntryBinding? bound = null;
        await UntilAsync(async () =>
        {
            await using var database = new ModDbContext(dbPath);
            bound = await database.EntryBindings.AsNoTracking().SingleOrDefaultAsync(value => value.EntryId == movieId && value.MediaPath == path && value.FileFingerprint != null);
            return bound is not null;
        }, path + " is bound");
        return bound!;
    }

    private async Task<EntryBinding?> BindingAsync(Guid id)
    {
        await using var database = new ModDbContext(dbPath);
        return await database.EntryBindings.AsNoTracking().SingleOrDefaultAsync(value => value.Id == id);
    }

    /// <summary>Runs a request and acts at its given reading of the sessions.</summary>
    private async Task<(int, JsonElement)> WithSessionAsync(int reading, Action act, Func<Task<(int, JsonElement)>> request)
    {
        var read = 0;
        world.Native.SessionsRead = () =>
        {
            if (Environment.StackTrace.Contains(nameof(RetentionExecutor.DeleteVersionsAsync), StringComparison.Ordinal) ||
                Environment.StackTrace.Contains(nameof(RetentionExecutor.RemoveVersionAsync), StringComparison.Ordinal))
                if (++read == reading) act();
        };
        try
        {
            var answer = await request();
            Check(read >= reading, $"The sessions were read {read} times");
            return answer;
        }
        finally
        {
            world.Native.SessionsRead = null;
        }
    }

    private static string Address(Guid entryId) => $"/JellyfinMod/Entries/{entryId}/Versions/Delete";

    private static object Body(EntryBinding file) => new { watchedOnly = false, files = new[] { new { bindingId = file.Id, confirm = Confirm(file.MediaPath, file.FileFingerprint) } } };

    private static object Body(EpisodeBinding[] files) => new { watchedOnly = false, files = files.Select(file => new { bindingId = file.Id, confirm = Confirm(file.MediaPath, file.FileFingerprint, file.EpisodeId) }) };

    // As GET /DiskSpace/Titles names a file, which this host cannot answer: it has no Jellyfin database. Every case here leaves other copies
    // of the movie and of the season.
    private static string Confirm(string? path, string? fingerprint, Guid? episode = null) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path + "\0" + fingerprint + (episode is { } id ? "\0" + id.ToString("N") : null)))) + ".more.";

    private async Task<(int, JsonElement)> DeleteAsync(Guid entryId, params EntryBinding[] files)
    {
        using var response = await admin.PostAsJsonAsync(Address(entryId), new { watchedOnly = false, files = files.Select(file => new { bindingId = file.Id, confirm = Confirm(file.MediaPath, file.FileFingerprint) }) });
        return ((int)response.StatusCode, JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement);
    }

    private static bool[] Deleted(JsonElement answer) => answer.GetProperty("files").EnumerateArray().Select(file => file.GetProperty("deleted").GetBoolean()).ToArray();

    private int Held(EntryBinding file) => Directory.GetFiles(QuarantineOf(_folder), "*-" + Path.GetFileName(file.MediaPath)).Length;

    private static string QuarantineOf(string? folder)
    {
        for (; folder is not null; folder = Path.GetDirectoryName(folder))
            if (Path.Combine(folder, UnixFileInspector.QuarantineFolderName) is var quarantine && Directory.Exists(quarantine)) return quarantine;
        throw new InvalidOperationException("The library has no quarantine");
    }

    private static async Task UntilAsync(Func<Task<bool>> done, string message)
    {
        for (var deadline = DateTime.UtcNow.AddSeconds(20); !await done(); await Task.Delay(50))
            Check(DateTime.UtcNow < deadline, message);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using JellyfinMod.Data;
using JellyfinMod.Services.Acquisition;
using JellyfinMod.Services;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Season and series packs after the Codex review of the pack plugin (2026-10-08), through the same real host, HTTP,
/// SQLite, Torznab and Transmission boundaries and real files as the rest of Phase 5: Add and Replace imported end to end
/// through the replacement (refused when the episode is kept, when its old file is bound by number only, and when the pack
/// held no file for it; never while the new file is missing), an All Seasons pack across two seasons with a folder-numbered
/// file and a bare double-episode file, a retried episode, a coordinated seed detach that a sibling's failed check stops,
/// a whole-pack Remove, and access to every claimed episode for queue actions and grabs. After the re-review: Keep saved while
/// a removal is under way, a version added while a replacement waits, a file lost while an add pack is fetched, and a bare
/// triple-episode file. After re-review 2: another version of one episode grabbed after the episode lost its file.
/// </summary>
internal static class PackReviewScenarios
{
    private const long Size = 300_000;

    public static async Task RunAsync(Func<Task> tick, HttpClient admin, HttpClient tvAdmin, World world, string dbPath,
        Dictionary<string, Guid> ids, TorznabBoundary torznab, TransmissionBoundary transmission)
    {
        // Jellyfin's metadata gives the shows' files their TMDB ids by number, as it does once it fetched them: a file bound
        // this way is verified as its episode. Replace Show's old S01E03 is left numbered only, so it is never verified.
        var numbered = new Regex(@"S(\d{2})E(\d{2})", RegexOptions.IgnoreCase);
        var folderTmdb = new Regex(@"\[tmdbid-(2[2-6]0)\]");
        world.Native.EpisodeTmdbId = file =>
            folderTmdb.Match(file) is { Success: true } show && numbered.Match(Path.GetFileName(file)) is { Success: true } number &&
            !file.EndsWith("Replace Show S01E03.mkv", StringComparison.Ordinal)
                ? int.Parse(show.Groups[1].Value, CultureInfo.InvariantCulture) * 100 +
                    int.Parse(number.Groups[1].Value, CultureInfo.InvariantCulture) * 10 + int.Parse(number.Groups[2].Value, CultureInfo.InvariantCulture)
                : null;

        await using (var database = new ModDbContext(dbPath))
        {
            (await database.AcquisitionSettings.SingleAsync()).EpisodeUpgradesEnabled = true;
            void Show(string key, int tmdb, string title, params (int Season, int Episode)[] numbers)
            {
                var entry = new Entry
                {
                    MediaType = "series", TmdbId = tmdb, Title = title, Year = 2022, TargetLibraryId = world.Tv.Id,
                    MetadataJson = JsonSerializer.Serialize(new TmdbMetadata("series", tmdb, title, new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                        null, null, null, null, tmdb + 100, false, null, 100, [], [], [new TmdbSeason(1, "Season 1", 5, null, null)]))
                };
                database.Entries.Add(entry);
                ids[key] = entry.Id;
                foreach (var (season, episode) in numbers)
                {
                    var row = new Episode
                    {
                        EntryId = entry.Id, TmdbId = tmdb * 100 + season * 10 + episode, SeasonNumber = season, EpisodeNumber = episode,
                        Title = $"{title} {season}x{episode}", RuntimeMinutes = 45,
                        AirDate = new DateTime(2022, 3, season * 10 + episode, 0, 0, 0, DateTimeKind.Utc)
                    };
                    database.Episodes.Add(row);
                    ids[$"{key}s{season}e{episode}"] = row.Id;
                }
            }

            Show("repl", 220, "Replace Show", (1, 1), (1, 2), (1, 3), (1, 4), (1, 5), (1, 6), (1, 7));
            Show("addp", 230, "Add Show", (1, 1), (1, 2));
            Show("multi", 240, "Multi Show", (1, 1), (1, 2), (2, 1), (2, 2));
            Show("rmv", 250, "Remove Show", (1, 1), (1, 2), (1, 3));
            Show("race", 260, "Race Show", (1, 1), (1, 2));
            Show("short", 9270, "Short Show", (1, 1), (1, 2), (1, 3));
            Show("smpl", 9280, "Sample Show", (1, 1), (1, 2), (1, 3), (1, 4), (1, 5), (1, 6), (1, 7), (1, 8), (1, 9), (1, 10), (1, 11),
                (1, 12));
            Show("rchk", 9300, "Recheck Show", (1, 1));
            Show("span", 9290, "Span Show", (1, 1), (1, 2));
            Show("len", 9310, "Length Show", (1, 1), (1, 2), (1, 3));
            Show("rng", 9320, "Range Show", (1, 1), (1, 2), (1, 3));
            await database.SaveChangesAsync();
        }

        // The held files: Replace Show holds all seven episodes, Add Show and Race Show their first.
        var replFolder = Path.Combine(world.Tv.Location, "Replace Show (2022) [tmdbid-220]", "Season 01");
        var addFolder = Path.Combine(world.Tv.Location, "Add Show (2022) [tmdbid-230]", "Season 01");
        var raceFolder = Path.Combine(world.Tv.Location, "Race Show (2022) [tmdbid-260]", "Season 01");
        Directory.CreateDirectory(replFolder);
        Directory.CreateDirectory(addFolder);
        Directory.CreateDirectory(raceFolder);
        string Old(int number) => Path.Combine(replFolder, $"Replace Show S01E0{number}.mkv");
        for (var number = 1; number <= 7; number++) await File.WriteAllBytesAsync(Old(number), RandomNumberGenerator.GetBytes(4096));
        var addOld = Path.Combine(addFolder, "Add Show S01E01.mkv");
        await File.WriteAllBytesAsync(addOld, RandomNumberGenerator.GetBytes(4096));
        await File.WriteAllBytesAsync(Path.Combine(raceFolder, "Race Show S01E01.mkv"), RandomNumberGenerator.GetBytes(4096));
        world.Native.Scan(Path.GetDirectoryName(replFolder)!);
        world.Native.Scan(Path.GetDirectoryName(addFolder)!);
        world.Native.Scan(Path.GetDirectoryName(raceFolder)!);
        await WaitAsync(async () =>
        {
            await using var database = new ModDbContext(dbPath);
            var bound = await database.EpisodeBindings.AsNoTracking().Where(binding =>
                    Enumerable.Range(1, 7).Select(number => ids[$"repls1e{number}"]).Contains(binding.EpisodeId) ||
                    binding.EpisodeId == ids["addps1e1"] || binding.EpisodeId == ids["races1e1"])
                .ToListAsync();
            return bound.Count == 9 && bound.Count(binding => binding.IdentityUnverified) == 1 &&
                bound.Single(binding => binding.IdentityUnverified).EpisodeId == ids["repls1e3"] ? true : null;
        }, "The held files are bound, Replace Show's S01E03 by its number only");
        await using (var database = new ModDbContext(dbPath))
        {
            // Keep protects Replace Show's S01E04.
            (await database.Episodes.SingleAsync(value => value.Id == ids["repls1e4"])).RetentionPolicy = RetentionPolicy.Never;
            await database.SaveChangesAsync();
        }

        TorrentFixture Pack(string key, string name, string tvdb, params string[] files)
        {
            var fixture = TorrentFixture.Multi(name, files.Select(file => (file, Size)).ToArray());
            torznab.Torrents[key] = fixture.Bytes;
            transmission.Register(fixture);
            lock (torznab.MovieItems)
                torznab.TvItems.Add(new(name, "guid-" + key, torznab.Download(key), Size * files.Length, 25, new() { ["tvdbid"] = tvdb }));
            return fixture;
        }

        var replPack = Pack("replpack", "Replace.Show.S01.1080p.WEB-DL-GRP", "320", "Replace.Show.S01E01.1080p.WEB-DL-GRP.mkv",
            "Replace.Show.S01E03.1080p.WEB-DL-GRP.mkv", "Replace.Show.S01E04.1080p.WEB-DL-GRP.mkv", "Replace.Show.S01E05.1080p.WEB-DL-GRP.mkv",
            "Replace.Show.S01E06.1080p.WEB-DL-GRP.mkv", "Replace.Show.S01E07.1080p.WEB-DL-GRP.mkv");
        var addPack = Pack("addpack", "Add.Show.S01.1080p.WEB-DL-GRP", "330", "Add.Show.S01E01.1080p.WEB-DL-GRP.mkv",
            "Add.Show.S01E02.1080p.WEB-DL-GRP.mkv");
        // "Season 01/E01E02E03.mkv" comes first, so read as S01E01 alone it would take that episode (re-review, finding 4).
        var multiPack = Pack("multipack", "Multi.Show.S01-S02.1080p.WEB-DL-GRP", "340", "Season 01/E01E02E03.mkv",
            "Season 01/Multi.Show.S01E01.1080p.WEB-DL-GRP.mkv",
            "Season 01/E02.mkv", "Season 02/Multi.Show.S02E01.1080p.WEB-DL-GRP.mkv", "Season 02/Multi.Show.S02E02.1080p.WEB-DL-GRP.mkv",
            "Season 02/E02E03.mkv");
        var rmvPack = Pack("rmvpack", "Remove.Show.S01.1080p.WEB-DL-GRP", "350", "Remove.Show.S01E01.1080p.WEB-DL-GRP.mkv",
            "Remove.Show.S01E02.1080p.WEB-DL-GRP.mkv");
        Pack("racepack", "Race.Show.S01.1080p.WEB-DL-GRP", "360", "Race.Show.S01E01.1080p.WEB-DL-GRP.mkv",
            "Race.Show.S01E02.1080p.WEB-DL-GRP.mkv");
        lock (torznab.MovieItems)
        {
            torznab.TvItems.Add(new("Add.Show.S01E02.1080p.WEB-DL-GRP", "guid-add-e2", torznab.Download("adde2"), Size, 25,
                new() { ["tvdbid"] = "330" }));
            torznab.TvItems.Add(new("Race.Show.S01E01.1080p.WEB-DL-GRP", "guid-race-e1", torznab.Download("racee1"), Size, 25,
                new() { ["tvdbid"] = "360" }));
        }

        async Task<(JsonElement Search, string ReleaseId)> PackSearchAsync(HttpClient client, string key, string query, string rawTitle)
        {
            var search = await ReadAsync(await client.GetAsync($"/JellyfinMod/Releases?entryId={ids[key]}&{query}"), 200, "Pack search " + rawTitle);
            var row = search.GetProperty("candidates").EnumerateArray().Single(item => item.GetProperty("rawTitle").GetString() == rawTitle);
            Assert(row.GetProperty("eligible").GetBoolean(), "The pack is eligible: " + row.GetRawText());
            return (search, row.GetProperty("releaseId").GetString()!);
        }

        async Task<Guid> GrabPackAsync(string key, string query, string rawTitle, string? mode, string expectedMode)
        {
            var (search, release) = await PackSearchAsync(admin, key, query, rawTitle);
            var grab = await ReadAsync(await admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab", new
            {
                searchId = search.GetProperty("searchId").AsGuid(), releaseId = release, idempotencyKey = "p5r-" + Guid.NewGuid().ToString("N"),
                mode
            }), 202, "Administrator grabs " + rawTitle);
            Assert(grab.GetProperty("mode").GetString() == expectedMode, $"{rawTitle} is grabbed to {expectedMode}: " + grab.GetRawText());
            var id = grab.GetProperty("id").AsGuid();
            await WaitAsync(async () => Json.Parse(await admin.GetStringAsync($"/JellyfinMod/Grabs/{id}")).GetProperty("state").GetString() ==
                "accepted" ? true : (bool?)null, rawTitle + " is accepted");
            return id;
        }

        async Task<List<ImportOperation>> ChildrenAsync(Guid grabId)
        {
            await using var database = new ModDbContext(dbPath);
            return await database.ImportOperations.AsNoTracking().Where(value => value.GrabId == grabId).OrderBy(value => value.CreatedAt)
                .ToListAsync();
        }

        async Task SettleAsync(Guid grabId, int children, string message)
        {
            try
            {
                await WaitAsync(async () =>
                {
                    await tick();
                    var all = await ChildrenAsync(grabId);
                    return all.Count >= children && all.All(child => !ImportStates.Open.Contains(child.State)) ? true : (bool?)null;
                }, message, 60);
            }
            catch (InvalidOperationException error) when (error.Message.StartsWith("Timed out", StringComparison.Ordinal))
            {
                // A timeout names each import's state, so a stuck one can be told from a missing one.
                throw new InvalidOperationException(error.Message + ": " + string.Join(" | ",
                    (await ChildrenAsync(grabId)).Select(child => $"{child.EpisodeId} {child.State} {child.Reason} {child.ReplaceState} {child.SourceLocalPath}")));
            }
        }

        // ---------------- Add: the held S01E01 gains the pack's file as another version, the missing S01E02 is filled. The
        // missing episode is claimed under its own key, so a single-episode grab of it is refused while the pack holds it
        // (finding 4).
        var addId = await GrabPackAsync("addp", "scope=season&seasonNumber=1", "Add.Show.S01.1080p.WEB-DL-GRP", null, "add");
        await using (var database = new ModDbContext(dbPath))
        {
            var claims = await database.GrabClaims.AsNoTracking().Where(claim => claim.GrabId == addId).ToDictionaryAsync(claim => claim.EpisodeId);
            Assert(claims.Count == 2 && claims[ids["addps1e1"]].ActiveKey == ids["addps1e1"].ToString("N") + "+add" &&
                claims[ids["addps1e2"]].ActiveKey == ids["addps1e2"].ToString("N"),
                "An add pack claims the held episode under its version key and the missing one under its own key");
        }

        var e2Search = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={ids["addp"]}&episodeId={ids["addps1e2"]}"), 200,
            "Add Show S01E02 search while the add pack holds it");
        Assert(e2Search.GetProperty("grab").GetProperty("reason").GetString() == "grab_active" &&
            e2Search.GetProperty("grab").GetProperty("activeOperationId").AsGuid() == addId, "The episode search learns the add pack holds it");
        var singleE2 = e2Search.GetProperty("candidates").EnumerateArray()
            .Single(item => item.GetProperty("rawTitle").GetString() == "Add.Show.S01E02.1080p.WEB-DL-GRP");
        var duplicate = await admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab", new
        {
            searchId = e2Search.GetProperty("searchId").AsGuid(), releaseId = singleE2.GetProperty("releaseId").GetString(),
            idempotencyKey = "p5r-e2-" + Guid.NewGuid().ToString("N")
        });
        var duplicateBody = await duplicate.Content.ReadAsStringAsync();
        Assert(duplicate.StatusCode == HttpStatusCode.Conflict && duplicateBody.Contains("grab_active", StringComparison.Ordinal) &&
            duplicateBody.Contains("S01E02", StringComparison.Ordinal),
            "A single-episode grab of a missing episode an add pack fills is refused (finding 4): " + duplicateBody);

        transmission.Progress(addPack.InfoHash, 1.0);
        await SettleAsync(addId, 2, "Every import of the add pack is final");
        await using (var database = new ModDbContext(dbPath))
        {
            var children = (await ChildrenAsync(addId)).ToDictionary(child => child.EpisodeId!.Value);
            var e1Bindings = await database.EpisodeBindings.AsNoTracking().Where(binding => binding.EpisodeId == ids["addps1e1"]).ToListAsync();
            Assert(children[ids["addps1e1"]].State == ImportStates.Completed && children[ids["addps1e1"]].Intent == GrabIntents.AddVersion &&
                children[ids["addps1e1"]].ReplaceState is null && children[ids["addps1e2"]].State == ImportStates.Completed &&
                children[ids["addps1e2"]].Intent == GrabIntents.Acquire && File.Exists(addOld) && e1Bindings.Count == 2 &&
                e1Bindings.Any(binding => binding.MediaPath == addOld) &&
                e1Bindings.Any(binding => binding.MediaPath == children[ids["addps1e1"]].DestinationPath),
                "Add imports the pack's S01E01 beside the held file and fills S01E02: " +
                string.Join(" | ", children.Values.Select(child => $"{child.State} {child.Reason} {child.Intent} {child.DestinationPath}")));
            Assert(await database.GrabClaims.Where(claim => claim.GrabId == addId).AllAsync(claim => claim.ActiveKey == null) &&
                (await database.GrabOperations.AsNoTracking().SingleAsync(value => value.Id == addId)).ActiveTarget is null,
                "The add pack holds nothing once both episodes are imported");
        }

        // ---------------- A coordinated detach stopped by a sibling (finding 3): the first removal request fails and both
        // releases stay `removing`; then S01E02's library file is moved away. The retry checks every release of the pack, so
        // S01E02's blocks and S01E01's waits with it: the torrent stays in the client. With the file back, both detach once.
        var addE2Library = (await ChildrenAsync(addId)).Single(child => child.EpisodeId == ids["addps1e2"]).DestinationPath!;
        var addE2Away = addE2Library + ".away";
        // Every removal is refused until the file is back, so no tick, the background monitor's included, can detach early.
        var removesBefore = transmission.RemoveCalls;
        transmission.FailRemoves = 1_000;
        transmission.Torrents[addPack.InfoHash].UploadRatio = 1.5;
        await WaitAsync(async () =>
        {
            await tick();
            await using var database = new ModDbContext(dbPath);
            return await database.SeedReleaseOperations.Where(seed => seed.GrabId == addId).AllAsync(seed => seed.State == SeedReleaseStates.Removing) &&
                transmission.RemoveCalls > removesBefore ? true : (bool?)null;
        }, "The add pack's releases are removing after a refused removal");
        File.Move(addE2Library, addE2Away);
        try
        {
            var e1Seed = ids["addps1e1"];
            var e2Seed = ids["addps1e2"];
            await WaitAsync(async () =>
            {
                await tick();
                await using var probe = new ModDbContext(dbPath);
                return await probe.SeedReleaseOperations.AnyAsync(seed => seed.GrabId == addId && seed.EpisodeId == e2Seed &&
                        seed.State == SeedReleaseStates.Blocked) &&
                    await probe.SeedReleaseOperations.AnyAsync(seed => seed.GrabId == addId && seed.EpisodeId == e1Seed &&
                        seed.State == SeedReleaseStates.Waiting) ? true : (bool?)null;
            }, "The retry blocks S01E02's release and S01E01's waits");
            for (var index = 0; index < 3; index++) await tick();
            await using var database = new ModDbContext(dbPath);
            var seeds = await database.SeedReleaseOperations.AsNoTracking().Where(seed => seed.GrabId == addId).ToDictionaryAsync(seed => seed.EpisodeId!.Value);
            Assert(transmission.Torrents.ContainsKey(addPack.InfoHash) && seeds.Values.All(seed => seed.State != SeedReleaseStates.Detached) &&
                seeds[ids["addps1e2"]].State == SeedReleaseStates.Blocked &&
                seeds[ids["addps1e2"]].Reason == SeedReleaseReasons.LibraryLinkUnexpected &&
                seeds[ids["addps1e1"]].State == SeedReleaseStates.Waiting && seeds[ids["addps1e1"]].Reason == SeedReleaseReasons.PackWaiting,
                "A retried pack detach checks every release: one whose library file went blocks, the other waits, the torrent stays (finding 3): " +
                string.Join(" | ", seeds.Values.Select(seed => $"{seed.State} {seed.Reason}")) + $" removals {transmission.RemoveCalls - removesBefore}");
        }
        finally
        {
            if (File.Exists(addE2Away)) File.Move(addE2Away, addE2Library);
            transmission.FailRemoves = 0;
        }

        await WaitAsync(async () =>
        {
            await tick();
            await using var database = new ModDbContext(dbPath);
            return await database.SeedReleaseOperations.Where(seed => seed.GrabId == addId).AllAsync(seed => seed.State == SeedReleaseStates.Detached)
                ? true : (bool?)null;
        }, "With the file back, the add pack's releases detach together");
        Assert(!transmission.Torrents.ContainsKey(addPack.InfoHash) && File.Exists(addOld) && File.Exists(addE2Library),
            "The torrent is detached once, and every library file stays");

        // ---------------- Replace: S01E01 is replaced once its new file is in the library; S01E02's file is missing from the
        // pack, so its old file stays; S01E03's old file is bound by number only and S01E04 is kept, so both stay; S01E05's
        // replacement waits while its old file plays and while its new file is gone, and goes ahead once it is back.
        var replId = await GrabPackAsync("repl", "scope=season&seasonNumber=1", "Replace.Show.S01.1080p.WEB-DL-GRP", "replace", "replace");
        Guid OldItem(int number) => world.Native.Items.Single(item => item.Path == Old(number)).Id;
        world.Native.Playing[OldItem(5)] = true;
        world.Native.Playing[OldItem(6)] = true;
        world.Native.Playing[OldItem(7)] = true;
        transmission.Progress(replPack.InfoHash, 1.0);
        await SettleAsync(replId, 7, "Every import of the replace pack is final");
        for (var index = 0; index < 2; index++) await tick();
        // Codex review of the movie Replace, P1 4: a new file Jellyfin has not shown to play (no video stream from its probe) never
        // replaces anything, however long the import waited; the old files stay until the new one plays.
        await using (var database = new ModDbContext(dbPath))
        {
            var e1Unprobed = await database.ImportOperations.AsNoTracking().SingleAsync(value => value.GrabId == replId &&
                value.EpisodeId == ids["repls1e1"]);
            Assert(e1Unprobed.ReplaceState == ReplaceStates.Pending && e1Unprobed.ReplaceDetail!.Contains("successor_unavailable", StringComparison.Ordinal) &&
                File.Exists(Old(1)), $"S01E01's old file stays while the new one has no video stream: {e1Unprobed.ReplaceState} {e1Unprobed.ReplaceDetail}");
        }

        foreach (var child in await ChildrenAsync(replId))
            if (child.DestinationPath is { } probed) world.Native.Probe(probed);
        for (var index = 0; index < 2; index++) await tick();
        var replChildren = (await ChildrenAsync(replId)).ToDictionary(child => child.EpisodeId!.Value);
        ImportOperation Child(int number) => replChildren[ids[$"repls1e{number}"]];
        await using (var database = new ModDbContext(dbPath))
        {
            var bindings = await database.EpisodeBindings.AsNoTracking().ToListAsync();
            int Bound(int number) => bindings.Count(binding => binding.EpisodeId == ids[$"repls1e{number}"]);
            var summary = string.Join(" | ", replChildren.Values.Select(child =>
                $"{child.State} {child.Reason} {child.ReplaceState} {child.ReplaceDetail}"));
            Assert(Child(1).State == ImportStates.Completed && Child(1).ReplaceState == ReplaceStates.Done && !File.Exists(Old(1)) &&
                File.Exists(Child(1).DestinationPath!) && Bound(1) == 1,
                "Replace removes S01E01's old file once the pack's file is bound: " + summary);
            var oldE1 = Old(1);
            var newE1Binding = Child(1).BindingId;
            var operation = await database.RetentionOperations.AsNoTracking().SingleAsync(value => value.MediaPath == oldE1);
            Assert(operation.Provenance == RetentionProvenances.PackReplaced && operation.State == "completed" &&
                await database.History.AnyAsync(history => history.EventType == "version_replaced" && history.BindingId == operation.BindingId) &&
                await database.History.AnyAsync(history => history.EventType == "pack_replaced" && history.BindingId == newE1Binding),
                "The removal is a pack_replaced retention operation, named on the old file's and the new file's history");
            Assert(Child(2).State == ImportStates.Failed && Child(2).Reason == ImportReasons.PackEpisodeMissing && Child(2).ReplaceState is null &&
                File.Exists(Old(2)) && Bound(2) == 1, "S01E02's old file stays: the pack held no file for it: " + summary);
            Assert(Child(3).State == ImportStates.Completed && Child(3).ReplaceState == ReplaceStates.Refused &&
                Child(3).ReplaceDetail!.Contains("identity_unverified", StringComparison.Ordinal) && File.Exists(Old(3)) && Bound(3) == 2,
                "S01E03's old file, bound by its number only, is kept beside the new one (finding 2): " + summary);
            Assert(Child(4).State == ImportStates.Completed && Child(4).ReplaceState == ReplaceStates.Refused &&
                Child(4).ReplaceDetail!.Contains("Keep", StringComparison.Ordinal) && File.Exists(Old(4)) && Bound(4) == 2,
                "Keep on S01E04 keeps its old file: " + summary);
            Assert(Child(5).State == ImportStates.Completed && Child(5).ReplaceState == ReplaceStates.Pending &&
                Child(5).ReplaceDetail!.Contains("active_session", StringComparison.Ordinal) && File.Exists(Old(5)),
                "S01E05's replacement waits while its old file plays: " + summary);
        }

        // The new S01E05 file goes away while the old one still plays; then playback stops. The replacement must not remove
        // the old file, now the only copy (finding 1).
        var newE5 = Child(5).DestinationPath!;
        var e5Import = Child(5).Id;
        var oldE5 = Old(5);
        var newE5Away = newE5 + ".away";
        File.Move(newE5, newE5Away);
        try
        {
            world.Native.Playing.TryRemove(OldItem(5), out _);
            for (var index = 0; index < 3; index++) await tick();
            await using var database = new ModDbContext(dbPath);
            var e5 = await database.ImportOperations.AsNoTracking().SingleAsync(value => value.Id == e5Import);
            Assert(e5.ReplaceState == ReplaceStates.Pending && e5.ReplaceDetail!.Contains("successor_unavailable", StringComparison.Ordinal) &&
                File.Exists(oldE5) && !await database.RetentionOperations.AnyAsync(value => value.MediaPath == oldE5),
                $"With the new file gone, the old S01E05 file is never removed (finding 1): {e5.ReplaceState} {e5.ReplaceDetail}");
        }
        finally
        {
            if (File.Exists(newE5Away)) File.Move(newE5Away, newE5);
        }

        await WaitAsync(async () =>
        {
            await tick();
            await using var database = new ModDbContext(dbPath);
            return (await database.ImportOperations.AsNoTracking().SingleAsync(value => value.Id == e5Import)).ReplaceState == ReplaceStates.Done
                ? true : (bool?)null;
        }, "With the new file back, S01E05's replacement goes ahead");
        Assert(!File.Exists(Old(5)) && File.Exists(newE5), "S01E05's old file is replaced and the new one stays");

        // ---------------- A version added while a replacement waits is never removed (re-review, finding 2): S01E07's
        // replacement waits while its old file plays; meanwhile another version of S01E07 is added. Once playback stops, only
        // the old file the replacement fixed when its import completed is removed; the added version stays.
        var e7Import = Child(7).Id;
        var newE7 = Child(7).DestinationPath!;
        var addedE7 = Path.Combine(replFolder, "Replace Show S01E07 - 720p.mkv");
        await using (var database = new ModDbContext(dbPath))
        {
            var e7 = await database.ImportOperations.AsNoTracking().SingleAsync(value => value.Id == e7Import);
            Assert(e7.ReplaceState == ReplaceStates.Pending && e7.ReplaceTargets is { } targets &&
                targets.Contains(JsonSerializer.Serialize(Old(7)), StringComparison.Ordinal) &&
                !targets.Contains(JsonSerializer.Serialize(newE7), StringComparison.Ordinal),
                $"S01E07's replacement waits and names only the old file as its target: {e7.ReplaceState} {e7.ReplaceTargets}");
        }

        await File.WriteAllBytesAsync(addedE7, RandomNumberGenerator.GetBytes(4096));
        world.Native.Scan(Path.GetDirectoryName(replFolder)!);
        await WaitAsync(async () =>
        {
            await using var database = new ModDbContext(dbPath);
            return await database.EpisodeBindings.AnyAsync(binding => binding.EpisodeId == ids["repls1e7"] && binding.MediaPath == addedE7 &&
                !binding.IdentityUnverified && binding.FileFingerprint != null) ? true : (bool?)null;
        }, "The added S01E07 version is bound and verified as that episode");
        world.Native.Playing.TryRemove(OldItem(7), out _);
        await WaitAsync(async () =>
        {
            await tick();
            await using var database = new ModDbContext(dbPath);
            return (await database.ImportOperations.AsNoTracking().SingleAsync(value => value.Id == e7Import)).ReplaceState != ReplaceStates.Pending
                ? true : (bool?)null;
        }, "S01E07's replacement ends once its old file stops playing");
        await using (var database = new ModDbContext(dbPath))
        {
            var e7 = await database.ImportOperations.AsNoTracking().SingleAsync(value => value.Id == e7Import);
            Assert(e7.ReplaceState == ReplaceStates.Done && !File.Exists(Old(7)) && File.Exists(newE7) && File.Exists(addedE7) &&
                await database.EpisodeBindings.AnyAsync(binding => binding.EpisodeId == ids["repls1e7"] && binding.MediaPath == addedE7) &&
                !await database.RetentionOperations.AnyAsync(value => value.MediaPath == addedE7),
                $"Only S01E07's old file is replaced; the version added while it waited stays (finding 2): {e7.ReplaceState} {e7.ReplaceDetail}");
        }

        // ---------------- Keep that lands while a replacement is under way is honoured (re-review, finding 1): S01E06's
        // replacement passed its own Keep check; Keep on the episode is saved while the removal reads the sessions, after the
        // replacement looked and before its unlink. The removal reads Keep again last, under its locks, and keeps the old file.
        var e6Import = Child(6).Id;
        var e6Episode = ids["repls1e6"];
        var keptDuringRemoval = 0;
        world.Native.SessionsRead = () =>
        {
            // The library-change message reads the sessions too, on a thread of its own, right after the replacement before this one: Keep
            // saved from there races the removal instead of landing inside it.
            if (!Environment.StackTrace.Contains(nameof(RetentionExecutor.ReplaceVersionAsync), StringComparison.Ordinal)) return;
            if (Interlocked.Exchange(ref keptDuringRemoval, 1) != 0) return;
            using var keeping = new ModDbContext(dbPath);
            keeping.Episodes.Where(value => value.Id == e6Episode)
                .ExecuteUpdate(set => set.SetProperty(value => value.RetentionPolicy, RetentionPolicy.Never));
        };
        try
        {
            world.Native.Playing.TryRemove(OldItem(6), out _);
            await WaitAsync(async () =>
            {
                await tick();
                await using var database = new ModDbContext(dbPath);
                return (await database.ImportOperations.AsNoTracking().SingleAsync(value => value.Id == e6Import)).ReplaceState != ReplaceStates.Pending
                    ? true : (bool?)null;
            }, "S01E06's replacement ends once its old file stops playing");
        }
        finally
        {
            world.Native.SessionsRead = null;
        }

        var oldE6 = Old(6);
        await using (var database = new ModDbContext(dbPath))
        {
            var e6 = await database.ImportOperations.AsNoTracking().SingleAsync(value => value.Id == e6Import);
            Assert(keptDuringRemoval == 1 && e6.ReplaceState == ReplaceStates.Refused &&
                e6.ReplaceDetail!.Contains("(" + "kept" + ")", StringComparison.Ordinal) && File.Exists(oldE6) &&
                !await database.RetentionOperations.AnyAsync(value => value.MediaPath == oldE6),
                $"Keep saved during the removal keeps S01E06's old file (finding 1): {e6.ReplaceState} {e6.ReplaceDetail}");
        }

        // ---------------- All Seasons: a S01-S02 pack fills both seasons. "Season 01/E02.mkv" takes its season from its folder;
        // "Season 02/E02E03.mkv" is a double episode and "Season 01/E01E02E03.mkv" a triple; both are skipped, never imported as
        // S02E02 or S01E01 (finding 6; re-review, finding 4). The pack's own S02E02
        // file is not wanted in the client at first, so S02E02 fails; once it is wanted, Retry imports that episode alone with
        // the pack's ownership taken again (finding 5).
        var (seriesSearch, _) = await PackSearchAsync(admin, "multi", "scope=series", "Multi.Show.S01-S02.1080p.WEB-DL-GRP");
        Assert(seriesSearch.GetProperty("target").GetProperty("covered").GetArrayLength() == 4, "All Seasons covers both seasons' episodes");
        var multiId = await GrabPackAsync("multi", "scope=series", "Multi.Show.S01-S02.1080p.WEB-DL-GRP", null, "fill");
        var unwanted = transmission.Torrents[multiPack.InfoHash].Files.Single(file => file.Name.EndsWith("Multi.Show.S02E02.1080p.WEB-DL-GRP.mkv",
            StringComparison.Ordinal));
        unwanted.Wanted = false;
        transmission.Progress(multiPack.InfoHash, 1.0);
        await SettleAsync(multiId, 4, "Every import of the All Seasons pack is final");
        var multiChildren = (await ChildrenAsync(multiId)).ToDictionary(child => child.EpisodeId!.Value);
        var showFolder = Path.Combine(world.Tv.Location, "Multi Show (2022) [tmdbid-240]");
        Assert(multiChildren[ids["multis1e1"]].DestinationPath == Path.Combine(showFolder, "Season 01", "Multi Show (2022) S01E01.mkv") &&
            multiChildren[ids["multis1e2"]].DestinationPath == Path.Combine(showFolder, "Season 01", "Multi Show (2022) S01E02.mkv") &&
            multiChildren[ids["multis2e1"]].DestinationPath == Path.Combine(showFolder, "Season 02", "Multi Show (2022) S02E01.mkv") &&
            multiChildren.Values.Count(child => child.State == ImportStates.Completed) == 3 &&
            multiChildren[ids["multis2e2"]].State == ImportStates.Failed && multiChildren[ids["multis2e2"]].Reason == ImportReasons.PackEpisodeMissing,
            "The All Seasons pack imports into both seasons; S02E02 has no file of its own: " +
            string.Join(" | ", multiChildren.Values.Select(child => $"{child.State} {child.Reason} {child.DestinationPath}")));
        await using (var database = new ModDbContext(dbPath))
        {
            var skipped = await database.History.AsNoTracking().Where(history => history.EntryId == ids["multi"] &&
                history.EventType == "pack_file_skipped").Select(history => history.Summary).ToListAsync();
            Assert(skipped.Count == 2 && skipped.All(summary => summary.Contains("several episodes", StringComparison.Ordinal)) &&
                skipped.Any(summary => summary.StartsWith("Skipped E02E03.mkv", StringComparison.Ordinal)) &&
                skipped.Any(summary => summary.StartsWith("Skipped E01E02E03.mkv", StringComparison.Ordinal)),
                "The bare double- and triple-episode files are skipped as several episodes (re-review, finding 4): " + string.Join(" | ", skipped));
            Assert((await database.GrabOperations.AsNoTracking().SingleAsync(value => value.Id == multiId)).ActiveTarget is null &&
                await database.GrabClaims.Where(claim => claim.GrabId == multiId).AllAsync(claim => claim.ActiveKey == null),
                "The pack holds nothing once every import is final");
        }

        unwanted.Wanted = true;
        transmission.Progress(multiPack.InfoHash, 1.0);
        var failedE2 = multiChildren[ids["multis2e2"]];
        var retried = await ReadAsync(await admin.PostAsync($"/JellyfinMod/Imports/{failedE2.Id}/Retry", null), 202, "Retry S02E02 of the pack");
        await using (var database = new ModDbContext(dbPath))
        {
            var grab = await database.GrabOperations.AsNoTracking().SingleAsync(value => value.Id == multiId);
            var claims = await database.GrabClaims.AsNoTracking().Where(claim => claim.GrabId == multiId).ToListAsync();
            Assert(retried.GetProperty("episodeId").AsGuid() == ids["multis2e2"] && retried.GetProperty("retryOfId").AsGuid() == failedE2.Id &&
                grab.ActiveTarget == GrabService.PackKey(ids["multi"], null) &&
                claims.Single(claim => claim.EpisodeId == ids["multis2e2"]).ActiveKey == ids["multis2e2"].ToString("N") &&
                claims.Where(claim => claim.EpisodeId != ids["multis2e2"]).All(claim => claim.ActiveKey == null),
                "Retry recreates S02E02 alone, as the failed one's retry, and takes back the pack's target and that episode's claim only: " +
                retried.GetRawText());
        }

        await SettleAsync(multiId, 5, "The retried S02E02 is final");
        await using (var database = new ModDbContext(dbPath))
        {
            var retry = await database.ImportOperations.AsNoTracking().SingleAsync(value => value.Id == retried.GetProperty("id").AsGuid());
            Assert(retry.State == ImportStates.Completed && retry.Intent == failedE2.Intent &&
                retry.DestinationPath == Path.Combine(showFolder, "Season 02", "Multi Show (2022) S02E02.mkv") &&
                (await database.GrabOperations.AsNoTracking().SingleAsync(value => value.Id == multiId)).ActiveTarget is null &&
                await database.GrabClaims.Where(claim => claim.GrabId == multiId).AllAsync(claim => claim.ActiveKey == null),
                $"The retried episode imports its now wanted file and the pack lets go again: {retry.State} {retry.Reason} {retry.DestinationPath}");
        }

        await ExpectAsync(admin.PostAsync($"/JellyfinMod/Imports/{multiChildren[ids["multis1e1"]].Id}/Retry", null), 409, "import_not_retryable",
            "Retry on the pack's row once no episode of it failed is refused");

        // ---------------- Access to every claimed episode (finding 10), then a whole-pack Remove (finding 9). Remove Show's
        // pack lacks S01E03, so its row is failed while S01E01 and S01E02 seed.
        var rmvId = await GrabPackAsync("rmv", "scope=season&seasonNumber=1", "Remove.Show.S01.1080p.WEB-DL-GRP", null, "fill");
        transmission.Progress(rmvPack.InfoHash, 1.0);
        await SettleAsync(rmvId, 3, "Every import of the Remove Show pack is final");
        var rmvChildren = (await ChildrenAsync(rmvId)).ToDictionary(child => child.EpisodeId!.Value);
        Assert(rmvChildren[ids["rmvs1e3"]].State == ImportStates.Failed &&
            rmvChildren.Values.Count(child => child.State == ImportStates.Completed) == 2, "Remove Show's S01E03 fails, the others import");
        var queue = Json.Parse(await admin.GetStringAsync($"/JellyfinMod/Queue?entryId={ids["rmv"]}"));
        var rmvRows = queue.GetProperty("items").EnumerateArray().Where(item => item.GetProperty("grabId").AsGuid() == rmvId).ToArray();
        Assert(rmvRows.Length == 1 && rmvRows[0].GetProperty("state").GetString() == "failed" &&
            rmvRows[0].GetProperty("id").AsGuid() == rmvChildren[ids["rmvs1e3"]].Id,
            "The pack's one row shows what the pack still needs: its failed episode, not a seeding one (finding 9): " + queue.GetRawText());

        // The restricted administrator may read Remove Show's S01E01 but not S01E02, whose file carries a tag they block.
        world.RestrictedAdmin.SetPreference(PreferenceKind.BlockedTags, ["jfmod-hidden"]);
        var (tvSearch, tvRelease) = await PackSearchAsync(tvAdmin, "rmv", "scope=season&seasonNumber=1", "Remove.Show.S01.1080p.WEB-DL-GRP");
        var hiddenItem = world.Native.Items.Single(item => item.Id == rmvChildren[ids["rmvs1e2"]].NativeItemId);
        hiddenItem.Tags = ["jfmod-hidden"];
        try
        {
            Assert((await tvAdmin.GetAsync($"/JellyfinMod/Releases?entryId={ids["rmv"]}&scope=season&seasonNumber=1")).StatusCode ==
                HttpStatusCode.Forbidden, "A season search is refused to someone who cannot read one of its episodes");
            var hiddenGrab = await tvAdmin.PostAsJsonAsync("/JellyfinMod/Releases/Grab", new
            {
                searchId = tvSearch.GetProperty("searchId").AsGuid(), releaseId = tvRelease, idempotencyKey = "p5r-hidden-" + Guid.NewGuid().ToString("N")
            });
            Assert(hiddenGrab.StatusCode == HttpStatusCode.NotFound,
                $"A pack grab is refused once one of its episodes is hidden from the requester: {(int)hiddenGrab.StatusCode}");
            var tvQueue = Json.Parse(await tvAdmin.GetStringAsync($"/JellyfinMod/Queue?entryId={ids["rmv"]}"));
            Assert(!tvQueue.GetProperty("items").EnumerateArray().Any(item => item.GetProperty("grabId").AsGuid() == rmvId),
                "The pack's row is hidden from them");
            var readable = rmvChildren[ids["rmvs1e1"]].Id;
            Assert((await tvAdmin.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/JellyfinMod/Queue/{readable}")
                    { Content = JsonContent.Create(new { blocklist = true }) })).StatusCode == HttpStatusCode.NotFound &&
                (await tvAdmin.PostAsync($"/JellyfinMod/Imports/{rmvChildren[ids["rmvs1e3"]].Id}/Retry", null)).StatusCode == HttpStatusCode.NotFound,
                "Remove and Retry through an episode they can read are refused: the pack claims one they cannot (finding 10)");
            await using var database = new ModDbContext(dbPath);
            Assert(await database.ImportOperations.CountAsync(value => value.GrabId == rmvId && value.State == ImportStates.Cancelled) == 0 &&
                !await database.ReleaseBlocklist.AnyAsync(value => value.InfoHash == rmvPack.InfoHash),
                "Nothing of the pack was removed or blocklisted by them");
        }
        finally
        {
            hiddenItem.Tags = [];
            world.RestrictedAdmin.SetPreference(PreferenceKind.BlockedTags, []);
        }

        var removed = await ReadAsync(await admin.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/JellyfinMod/Queue/{rmvChildren[ids["rmvs1e1"]].Id}")
            { Content = JsonContent.Create(new { }) }), 200, "Administrator removes the pack through a seeding episode");
        await using (var database = new ModDbContext(dbPath))
        {
            var children = await database.ImportOperations.AsNoTracking().Where(value => value.GrabId == rmvId).ToListAsync();
            var seeds = await database.SeedReleaseOperations.AsNoTracking().Where(value => value.GrabId == rmvId).ToListAsync();
            var grab = await database.GrabOperations.AsNoTracking().SingleAsync(value => value.Id == rmvId);
            Assert(children.Single(child => child.EpisodeId == ids["rmvs1e3"]).State == ImportStates.Cancelled &&
                seeds.Count == 2 && seeds.All(seed => seed.State == SeedReleaseStates.Cancelled) && grab.ActiveHash is null &&
                grab.ActiveTarget is null && removed.GetProperty("id").AsGuid() == rmvChildren[ids["rmvs1e1"]].Id,
                "Removing the pack cancels its failed episode and every seed release of it (finding 9): " +
                string.Join(" | ", children.Select(child => $"{child.State} {child.Reason}")) + " / " +
                string.Join(" | ", seeds.Select(seed => seed.State)));
        }

        var after = Json.Parse(await admin.GetStringAsync($"/JellyfinMod/Queue?entryId={ids["rmv"]}"));
        Assert(!after.GetProperty("items").EnumerateArray().Any(item => item.GetProperty("grabId").AsGuid() == rmvId),
            "No row of the removed pack is left in the queue: " + after.GetRawText());
        // ---------------- A file lost while an add pack fetches its torrent (re-review, finding 3): Race Show's S01E01 is held when
        // the pack is planned and loses its file while the torrent downloads. The claim is read again under the library lock, so
        // S01E01 is claimed under its own key, to acquire it, and a single-episode grab of it is refused while the pack holds it.
        var raceE1 = ids["races1e1"];
        var heldWhenFetched = false;
        torznab.OnDownload = async id =>
        {
            if (id != "racepack") return;
            await using var database = new ModDbContext(dbPath);
            heldWhenFetched = await database.Episodes.AnyAsync(value => value.Id == raceE1 && value.State == FileState.OnDisk);
            await database.Episodes.Where(value => value.Id == raceE1).ExecuteUpdateAsync(set => set.SetProperty(value => value.State, FileState.None));
        };
        Guid raceId;
        try
        {
            raceId = await GrabPackAsync("race", "scope=season&seasonNumber=1", "Race.Show.S01.1080p.WEB-DL-GRP", "add", "add");
        }
        finally
        {
            torznab.OnDownload = null;
        }

        await using (var database = new ModDbContext(dbPath))
        {
            var claims = await database.GrabClaims.AsNoTracking().Where(claim => claim.GrabId == raceId).ToDictionaryAsync(claim => claim.EpisodeId);
            var children = await database.ImportOperations.AsNoTracking().Where(value => value.GrabId == raceId).ToListAsync();
            Assert(heldWhenFetched && claims.Count == 2 && claims[raceE1].ActiveKey == raceE1.ToString("N") && !claims[raceE1].Held &&
                children.Single(child => child.EpisodeId == raceE1).Intent == GrabIntents.Acquire,
                "An episode that lost its file while the pack was fetched is claimed under its own key, to acquire it (finding 3): " +
                string.Join(" | ", claims.Values.Select(claim => $"{claim.ActiveKey} {claim.Held}")));
        }

        var raceSearch = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={ids["race"]}&episodeId={raceE1}"), 200,
            "Race Show S01E01 search while the add pack holds it");
        var raceSingle = raceSearch.GetProperty("candidates").EnumerateArray()
            .Single(item => item.GetProperty("rawTitle").GetString() == "Race.Show.S01E01.1080p.WEB-DL-GRP");
        var raceDuplicate = await admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab", new
        {
            searchId = raceSearch.GetProperty("searchId").AsGuid(), releaseId = raceSingle.GetProperty("releaseId").GetString(),
            idempotencyKey = "p5r-race-" + Guid.NewGuid().ToString("N")
        });
        var raceDuplicateBody = await raceDuplicate.Content.ReadAsStringAsync();
        Assert(raceDuplicate.StatusCode == HttpStatusCode.Conflict && raceDuplicateBody.Contains("grab_active", StringComparison.Ordinal),
            "A single-episode grab of the episode the add pack now acquires is refused (finding 3): " +
            $"{(int)raceDuplicate.StatusCode} {raceDuplicateBody}");

        var raceChild = (await ChildrenAsync(raceId)).First();
        await ReadAsync(await admin.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/JellyfinMod/Queue/{raceChild.Id}")
            { Content = JsonContent.Create(new { }) }), 200, "Administrator removes the Race Show pack");
        await using (var database = new ModDbContext(dbPath))
        {
            await database.Episodes.Where(value => value.Id == raceE1).ExecuteUpdateAsync(set => set.SetProperty(value => value.State, FileState.OnDisk));
            Assert(await database.GrabClaims.Where(claim => claim.GrabId == raceId).AllAsync(claim => claim.ActiveKey == null) &&
                (await database.GrabOperations.AsNoTracking().SingleAsync(value => value.Id == raceId)).ActiveTarget is null,
                "The removed pack holds nothing");
        }

        // ---------------- Another version from a search made while the episode held its file (re-review 2, P2 2). Race Show's
        // S01E01 is held when the Add search runs and loses its file before the grab: the grab is refused whatever its first read
        // saw, so no "+add" claim stands beside nothing, and a plain acquire of the episode is not blocked by one. The same holds
        // when the file goes while the torrent is fetched, the case the grab's locked read catches.
        var raceE1Torrent = TorrentFixture.Single("Race.Show.S01E01.1080p.WEB-DL-GRP.mkv", Size);
        torznab.Torrents["racee1"] = raceE1Torrent.Bytes;
        transmission.Register(raceE1Torrent);
        async Task<(Guid SearchId, string ReleaseId)> RaceE1SearchAsync(string intent)
        {
            var search = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={ids["race"]}&episodeId={raceE1}&intent={intent}"),
                200, $"Race Show S01E01 {intent} search");
            var row = search.GetProperty("candidates").EnumerateArray()
                .Single(item => item.GetProperty("rawTitle").GetString() == "Race.Show.S01E01.1080p.WEB-DL-GRP");
            Assert(row.GetProperty("eligible").GetBoolean() && search.GetProperty("grab").GetProperty("available").GetBoolean(),
                $"The {intent} search offers the single-episode release: " + search.GetRawText());
            return (search.GetProperty("searchId").AsGuid(), row.GetProperty("releaseId").GetString()!);
        }

        async Task SetRaceE1Async(FileState state)
        {
            await using var database = new ModDbContext(dbPath);
            await database.Episodes.Where(value => value.Id == raceE1).ExecuteUpdateAsync(set => set.SetProperty(value => value.State, state));
        }

        async Task ExpectStaleAsync((Guid SearchId, string ReleaseId) search, string message)
        {
            using var response = await admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab", new
            {
                searchId = search.SearchId, releaseId = search.ReleaseId, idempotencyKey = "p5r-stale-" + Guid.NewGuid().ToString("N")
            });
            var body = await response.Content.ReadAsStringAsync();
            await using var database = new ModDbContext(dbPath);
            var versionKey = GrabService.ClaimKey(raceE1, true);
            Assert(response.StatusCode == HttpStatusCode.Conflict && body.Contains("\"search_stale\"", StringComparison.Ordinal) &&
                !await database.GrabClaims.AnyAsync(claim => claim.ActiveKey == versionKey) &&
                !await database.GrabOperations.AnyAsync(value => value.ActiveTarget == versionKey),
                message + $": {(int)response.StatusCode} {body}");
        }

        var cachedAdd = await RaceE1SearchAsync(GrabIntents.AddVersion);
        await SetRaceE1Async(FileState.None);
        await ExpectStaleAsync(cachedAdd, "Another version grabbed from a search made before the episode lost its file is refused");

        await SetRaceE1Async(FileState.OnDisk);
        var fetchedAdd = await RaceE1SearchAsync(GrabIntents.AddVersion);
        var lostWhileFetched = false;
        torznab.OnDownload = async id =>
        {
            if (id != "racee1") return;
            await using var database = new ModDbContext(dbPath);
            lostWhileFetched = await database.Episodes.AnyAsync(value => value.Id == raceE1 && value.State == FileState.OnDisk);
            await database.Episodes.Where(value => value.Id == raceE1).ExecuteUpdateAsync(set => set.SetProperty(value => value.State, FileState.None));
        };
        try
        {
            await ExpectStaleAsync(fetchedAdd, "Another version whose episode lost its file while the torrent was fetched is refused");
        }
        finally
        {
            torznab.OnDownload = null;
        }

        Assert(lostWhileFetched, "The episode still held its file when the grab started fetching the torrent");
        var acquire = await RaceE1SearchAsync(GrabIntents.Acquire);
        var acquired = await ReadAsync(await admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab", new
        {
            searchId = acquire.SearchId, releaseId = acquire.ReleaseId, idempotencyKey = "p5r-race-acquire-" + Guid.NewGuid().ToString("N")
        }), 202, "A plain acquire of the episode that lost its file is not blocked by a version claim");
        var acquiredId = acquired.GetProperty("id").AsGuid();
        await using (var database = new ModDbContext(dbPath))
        {
            var claim = await database.GrabClaims.AsNoTracking().SingleAsync(value => value.GrabId == acquiredId);
            Assert(claim.EpisodeId == raceE1 && claim.ActiveKey == raceE1.ToString("N") && !claim.Held,
                "The acquire claims the episode under its own key: " + $"{claim.ActiveKey} {claim.Held}");
        }

        await WaitAsync(async () => Json.Parse(await admin.GetStringAsync($"/JellyfinMod/Grabs/{acquiredId}")).GetProperty("state").GetString() ==
            "accepted" && (await ChildrenAsync(acquiredId)).Count > 0 ? true : (bool?)null, "The Race Show S01E01 acquire is accepted");
        await ReadAsync(await admin.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/JellyfinMod/Queue/{(await ChildrenAsync(acquiredId)).First().Id}")
            { Content = JsonContent.Create(new { }) }), 200, "Administrator removes the Race Show S01E01 acquire");
        await SetRaceE1Async(FileState.OnDisk);
        await using (var database = new ModDbContext(dbPath))
            Assert((await database.GrabOperations.AsNoTracking().SingleAsync(value => value.Id == acquiredId)).ActiveTarget is null &&
                await database.GrabClaims.Where(claim => claim.GrabId == acquiredId).AllAsync(claim => claim.ActiveKey == null),
                "The removed acquire holds nothing");

        world.Native.EpisodeTmdbId = null;

        // ---------------- Hard-coded audit, findings 6 and 7: a pack's files are read by their numbering first. A short episode
        // (under a tenth of the feature-length first) and an episode whose title holds the word "Trailer" are episodes; only the
        // first episode's own small sample drops out. Before, both were left out silently and failed as missing from the pack.
        var shortName = "Short.Show.S01.1080p.WEB-DL-GRP";
        var shortPack = TorrentFixture.Multi(shortName, ("Short.Show.S01E01.1080p.WEB-DL-GRP.mkv", Size * 10),
            ("Short.Show.S01E02.1080p.WEB-DL-GRP.mkv", Size / 2), ("Short.Show.S01E03.The.Trailer.1080p.WEB-DL-GRP.mkv", Size * 8),
            ("Short.Show.S01E01.sample.mkv", Size / 50));
        torznab.Torrents["shortpack"] = shortPack.Bytes;
        transmission.Register(shortPack);
        lock (torznab.MovieItems)
            torznab.TvItems.Add(new(shortName, "guid-shortpack", torznab.Download("shortpack"), Size * 19, 25, new() { ["tvdbid"] = "9370" }));
        var shortId = await GrabPackAsync("short", "scope=season&seasonNumber=1", shortName, null, "fill");
        transmission.Progress(shortPack.InfoHash, 1.0);
        await SettleAsync(shortId, 3, "Every import of the Short Show pack is final");
        var shortChildren = (await ChildrenAsync(shortId)).ToDictionary(child => child.EpisodeId!.Value);
        var shortFolder = Path.Combine(world.Tv.Location, "Short Show (2022) [tmdbid-9270]", "Season 01");
        Assert(Enumerable.Range(1, 3).All(number => shortChildren[ids[$"shorts1e{number}"]] is { State: ImportStates.Completed } child &&
                child.DestinationPath == Path.Combine(shortFolder, $"Short Show (2022) S01E0{number}.mkv")) &&
            shortChildren[ids["shorts1e1"]].SourceLocalPath?.EndsWith("Short.Show.S01E01.1080p.WEB-DL-GRP.mkv", StringComparison.Ordinal) == true,
            "The short episode and the episode titled The Trailer are imported, the first episode from its full file, not its sample: " +
            string.Join(" | ", shortChildren.Values.Select(child => $"{child.State} {child.Reason} {child.SourceLocalPath} {child.DestinationPath}")));

        // ---------------- Astra re-review, P1 2: a file Jellyfin names a sample by its structure (S01E03.sample.mkv, or any file in
        // a Sample folder) is never an episode, whatever its size. Here the pack lacks E03's full file and its samples are above a
        // tenth of the largest video; before, a sample was imported as E03, and a Replace would have removed the full episode for it.
        var sampleName = "Sample.Show.S01.1080p.WEB-DL-GRP";
        var samplePack = TorrentFixture.Multi(sampleName, ("Sample.Show.S01E01.1080p.WEB-DL-GRP.mkv", Size * 10),
            ("Sample.Show.S01E02.1080p.WEB-DL-GRP.mkv", Size * 10), ("Sample.Show.S01E03.1080p.WEB-DL-GRP.sample.mkv", Size * 2),
            ("Sample/Sample.Show.S01E03.1080p.WEB-DL-GRP.mkv", Size * 3),
            // Astra re-review 3, P1 2: a sample word among the tags that Jellyfin 12.4 does not read as a sample, set apart by a dash
            // before the group or by brackets; and an episode whose own title is The Sample, which stays an episode.
            ("Sample.Show.S01E04.1080p.sample-GRP.mkv", Size * 2), ("Sample.Show.S01E05.1080p [sample].mkv", Size * 2),
            ("Sample.Show.S01E06.The.Sample.1080p.WEB-DL-GRP.mkv", Size * 10),
            // With no resolution or codec in the name: in brackets it is a mark; right before the group it cannot be told from a title
            // (S01E12 below), so it is imported, and its probed length keeps it from replacing anything (Length Show).
            ("Sample.Show.S01E07.sample-GRP.mkv", Size * 2), ("Sample.Show.S01E08 [sample].mkv", Size * 2),
            // Astra re-review 4, P1 1: in brackets after a bare number the season folder completes; P2 4: episode titles with the word.
            ("Season 01/E09 [sample].mkv", Size * 2), ("Season 01/10 (sample).mkv", Size * 2),
            ("Sample.Show.S01E11.The.Sample-720p.mkv", Size * 10), ("Sample.Show.S01E12 - Sample-Size.mkv", Size * 10));
        torznab.Torrents["samplepack"] = samplePack.Bytes;
        transmission.Register(samplePack);
        lock (torznab.MovieItems)
            torznab.TvItems.Add(new(sampleName, "guid-samplepack", torznab.Download("samplepack"), Size * 25, 25, new() { ["tvdbid"] = "9380" }));
        var sampleId = await GrabPackAsync("smpl", "scope=season&seasonNumber=1", sampleName, null, "fill");
        transmission.Progress(samplePack.InfoHash, 1.0);
        await SettleAsync(sampleId, 2, "Every import of the Sample Show pack is final");
        var sampleChildren = await ChildrenAsync(sampleId);
        var sampleFolder = Path.Combine(world.Tv.Location, "Sample Show (2022) [tmdbid-9280]", "Season 01");
        Assert(sampleChildren.Where(child => child.EpisodeId == ids["smpls1e1"] || child.EpisodeId == ids["smpls1e2"])
                .Count(child => child.State == ImportStates.Completed) == 2 &&
            sampleChildren.All(child => child.SourceLocalPath?.EndsWith(".sample.mkv", StringComparison.Ordinal) != true &&
                child.SourceLocalPath?.Contains("/Sample/", StringComparison.Ordinal) != true) &&
            sampleChildren.Where(child => child.EpisodeId == ids["smpls1e3"]).All(child => child.State != ImportStates.Completed) &&
            !File.Exists(Path.Combine(sampleFolder, "Sample Show (2022) S01E03.mkv")),
            "The pack's two full episodes are imported and neither of E03's samples is taken for the episode: " +
            string.Join(" | ", sampleChildren.Select(child => $"{child.EpisodeId == ids["smpls1e3"]} {child.State} {child.Reason} {child.SourceLocalPath}")));
        // Before, S01E04's and S01E05's samples were imported as the episodes, and a Replace would have removed the full ones for them;
        // before re-review 4, S01E09's and S01E10's too, and S01E11 and S01E12 were skipped as samples.
        string[] marked = ["smpls1e4", "smpls1e5", "smpls1e8", "smpls1e9", "smpls1e10"];
        bool ImportedFrom(string key, string source) => sampleChildren.Count(child => child.EpisodeId == ids[key] &&
            child.State == ImportStates.Completed && child.SourceLocalPath?.EndsWith(source, StringComparison.Ordinal) == true) == 1;
        Assert(sampleChildren.Where(child => marked.Any(key => child.EpisodeId == ids[key])).All(child => child.State != ImportStates.Completed) &&
            sampleChildren.All(child => child.SourceLocalPath?.Contains("1080p.sample-GRP", StringComparison.Ordinal) != true &&
                child.SourceLocalPath?.Contains("[sample]", StringComparison.Ordinal) != true &&
                child.SourceLocalPath?.Contains("(sample)", StringComparison.Ordinal) != true) &&
            new[] { 4, 5, 8, 9, 10 }.All(number => !File.Exists(Path.Combine(sampleFolder, $"Sample Show (2022) S01E{number:00}.mkv"))) &&
            ImportedFrom("smpls1e6", "Sample.Show.S01E06.The.Sample.1080p.WEB-DL-GRP.mkv") &&
            ImportedFrom("smpls1e7", "Sample.Show.S01E07.sample-GRP.mkv") &&
            ImportedFrom("smpls1e11", "Sample.Show.S01E11.The.Sample-720p.mkv") &&
            ImportedFrom("smpls1e12", "Sample.Show.S01E12 - Sample-Size.mkv"),
            "The marked samples of S01E04, S01E05, S01E08, S01E09 and S01E10 are not taken for the episodes; S01E06, S01E11 and S01E12, " +
            "titled with the word, and S01E07, which no structure marks, are imported: " +
            string.Join(" | ", sampleChildren.Select(child => $"{child.EpisodeId} {child.State} {child.Reason} {child.SourceLocalPath}")));

        // ---------------- Astra re-review, P1 3: Span Show's one file holds S01E01 and S01E02 by Jellyfin's reading (its
        // IndexNumberEnd), and like every such file it is bound to S01E01 alone, S01E02 covered with no binding of its own. A
        // Replace pack with only S01E01 must not remove it, which would leave S01E02 with no file; it is refused as a file of
        // several episodes, as an upgrade's is. Before, it was removed.
        var spanFolder = Path.Combine(world.Tv.Location, "Span Show (2022) [tmdbid-9290]", "Season 01");
        Directory.CreateDirectory(spanFolder);
        var spanOld = Path.Combine(spanFolder, "Span Show S01E01.mkv");
        await File.WriteAllBytesAsync(spanOld, RandomNumberGenerator.GetBytes(4096));
        // Jellyfin's metadata gives every S01E01 file of the show its TMDB id, the new one too.
        world.Native.EpisodeTmdbId = file => Path.GetDirectoryName(file) == spanFolder && Path.GetFileName(file).Contains("S01E01", StringComparison.Ordinal)
            ? 9290 * 100 + 11 : null;
        world.Native.EpisodeLastNumber = file => file == spanOld ? 2 : null;
        world.Native.Scan(Path.GetDirectoryName(spanFolder)!);
        await WaitAsync(async () =>
        {
            await tick();
            await using var database = new ModDbContext(dbPath);
            var bound = await database.EpisodeBindings.AsNoTracking()
                .Where(binding => binding.EpisodeId == ids["spans1e1"] || binding.EpisodeId == ids["spans1e2"]).ToListAsync();
            return bound.Count == 1 && bound[0].EpisodeId == ids["spans1e1"] && !bound[0].IdentityUnverified && bound[0].MediaPath == spanOld
                ? true : (bool?)null;
        }, "Span Show's two-episode file is bound to S01E01 alone, verified");
        var spanName = "Span.Show.S01.1080p.WEB-DL-GRP";
        var spanPack = TorrentFixture.Multi(spanName, ("Span.Show.S01E01.1080p.WEB-DL-GRP.mkv", Size));
        torznab.Torrents["spanpack"] = spanPack.Bytes;
        transmission.Register(spanPack);
        lock (torznab.MovieItems)
            torznab.TvItems.Add(new(spanName, "guid-spanpack", torznab.Download("spanpack"), Size, 25, new() { ["tvdbid"] = "9390" }));
        var spanId = await GrabPackAsync("span", "scope=season&seasonNumber=1", spanName, "replace", "replace");
        transmission.Progress(spanPack.InfoHash, 1.0);
        await SettleAsync(spanId, 2, "Every import of the Span Show pack is final");
        foreach (var child in await ChildrenAsync(spanId))
            if (child.DestinationPath is { } probed) world.Native.Probe(probed);
        await WaitAsync(async () =>
        {
            await tick();
            var child = (await ChildrenAsync(spanId)).SingleOrDefault(value => value.EpisodeId == ids["spans1e1"]);
            return child?.ReplaceState is ReplaceStates.Done or ReplaceStates.Refused ? true : (bool?)null;
        }, "Span Show's S01E01 replacement is decided");
        var spanE1Import = (await ChildrenAsync(spanId)).Single(value => value.EpisodeId == ids["spans1e1"]);
        Assert(spanE1Import.State == ImportStates.Completed && spanE1Import.ReplaceState == ReplaceStates.Refused &&
            spanE1Import.ReplaceDetail?.Contains("multi_episode_unsupported", StringComparison.Ordinal) == true && File.Exists(spanOld),
            $"The two-episode file stays beside the new S01E01: {spanE1Import.ReplaceState} {spanE1Import.ReplaceDetail}");
        world.Native.EpisodeTmdbId = null;
        world.Native.EpisodeLastNumber = null;

        // ---------------- Astra re-review 3, P1 2: a Replace waits for its new file; the import's record names its source a sample, as
        // an older build's import of a sample would. The replacement reads the record again and removes nothing. Before, it replaced
        // the full S01E01 with the sample.
        var recheckFolder = Path.Combine(world.Tv.Location, "Recheck Show (2022) [tmdbid-9300]", "Season 01");
        Directory.CreateDirectory(recheckFolder);
        var recheckOld = Path.Combine(recheckFolder, "Recheck Show S01E01.mkv");
        await File.WriteAllBytesAsync(recheckOld, RandomNumberGenerator.GetBytes(4096));
        world.Native.EpisodeTmdbId = file => Path.GetDirectoryName(file) == recheckFolder &&
            Path.GetFileName(file).Contains("S01E01", StringComparison.Ordinal) ? 9300 * 100 + 11 : null;
        world.Native.Scan(Path.GetDirectoryName(recheckFolder)!);
        await WaitAsync(async () =>
        {
            await tick();
            await using var database = new ModDbContext(dbPath);
            var bound = await database.EpisodeBindings.AsNoTracking().Where(binding => binding.EpisodeId == ids["rchks1e1"]).ToListAsync();
            return bound.Count == 1 && !bound[0].IdentityUnverified && bound[0].MediaPath == recheckOld ? true : (bool?)null;
        }, "Recheck Show's S01E01 file is bound, verified");
        var recheckName = "Recheck.Show.S01.1080p.WEB-DL-GRP";
        var recheckPack = TorrentFixture.Multi(recheckName, ("Recheck.Show.S01E01.1080p.WEB-DL-GRP.mkv", Size));
        torznab.Torrents["recheckpack"] = recheckPack.Bytes;
        transmission.Register(recheckPack);
        lock (torznab.MovieItems)
            torznab.TvItems.Add(new(recheckName, "guid-recheckpack", torznab.Download("recheckpack"), Size, 25, new() { ["tvdbid"] = "9400" }));
        var recheckId = await GrabPackAsync("rchk", "scope=season&seasonNumber=1", recheckName, "replace", "replace");
        transmission.Progress(recheckPack.InfoHash, 1.0);
        await SettleAsync(recheckId, 1, "Every import of the Recheck Show pack is final");
        await using (var database = new ModDbContext(dbPath))
        {
            // Unprobed, the new file has no video stream yet, so its replacement waits; its record is rewritten as an older build's.
            var import = await database.ImportOperations.SingleAsync(value => value.GrabId == recheckId && value.EpisodeId == ids["rchks1e1"]);
            Assert(import.State == ImportStates.Completed && import.ReplaceState == ReplaceStates.Pending,
                $"Recheck Show's S01E01 replacement waits for its new file: {import.State} {import.ReplaceState} {import.ReplaceDetail}");
            import.SourceClientPath = import.SourceClientPath!.Replace("WEB-DL-GRP.mkv", "sample-GRP.mkv", StringComparison.Ordinal);
            import.SourceLocalPath = import.SourceLocalPath!.Replace("WEB-DL-GRP.mkv", "sample-GRP.mkv", StringComparison.Ordinal);
            await database.SaveChangesAsync();
        }

        foreach (var child in await ChildrenAsync(recheckId))
            if (child.DestinationPath is { } probed) world.Native.Probe(probed);
        await WaitAsync(async () =>
        {
            await tick();
            var child = (await ChildrenAsync(recheckId)).SingleOrDefault(value => value.EpisodeId == ids["rchks1e1"]);
            return child?.ReplaceState is ReplaceStates.Done or ReplaceStates.Refused ? true : (bool?)null;
        }, "Recheck Show's S01E01 replacement is decided");
        var recheckImport = (await ChildrenAsync(recheckId)).Single(value => value.EpisodeId == ids["rchks1e1"]);
        Assert(recheckImport.ReplaceState == ReplaceStates.Refused &&
            recheckImport.ReplaceDetail?.Contains("sample", StringComparison.Ordinal) == true && File.Exists(recheckOld),
            $"A new file recorded as a sample replaces nothing, and the full S01E01 stays: {recheckImport.ReplaceState} {recheckImport.ReplaceDetail}");
        world.Native.EpisodeTmdbId = null;

        // ---------------- Astra re-review 4, P1 1: a cut-off file whose name says nothing of it (Season 01/Episode 2-GRP.mkv) is a
        // playable file as large as the episode, so it is imported as S01E02. Jellyfin's probe measures it at a minute against the
        // old file's 45, so its Replace removes nothing; S01E01's new file, 44 minutes against 45, replaces the old one. Before, the
        // short file replaced the full S01E02.
        // Astra re-review 5, P1 1: a sample whose name the import does not read as one (Season 01/S01E03.sample-GRP.mkv) fills a
        // missing episode, but its container reports the full 45 minutes, as a short extract's can, so its length passes. Its name
        // carries the word, so its Replace removes nothing. Before, it replaced the full S01E03.
        var lengthFolder = Path.Combine(world.Tv.Location, "Length Show (2022) [tmdbid-9310]", "Season 01");
        Directory.CreateDirectory(lengthFolder);
        var lengthOld1 = Path.Combine(lengthFolder, "Length Show S01E01.mkv");
        var lengthOld2 = Path.Combine(lengthFolder, "Length Show S01E02.mkv");
        var lengthOld3 = Path.Combine(lengthFolder, "Length Show S01E03.mkv");
        await File.WriteAllBytesAsync(lengthOld1, RandomNumberGenerator.GetBytes(4096));
        await File.WriteAllBytesAsync(lengthOld2, RandomNumberGenerator.GetBytes(4096));
        await File.WriteAllBytesAsync(lengthOld3, RandomNumberGenerator.GetBytes(4096));
        world.Native.EpisodeTmdbId = file => Path.GetDirectoryName(file) == lengthFolder && numbered.Match(Path.GetFileName(file)) is { Success: true } number
            ? 9310 * 100 + 10 + int.Parse(number.Groups[2].Value, CultureInfo.InvariantCulture) : null;
        world.Native.Runtime = file => Path.GetDirectoryName(file) != lengthFolder ? NativeWorld.DefaultRuntime(file)
            : file == lengthOld1 || file == lengthOld2 || file == lengthOld3 ? TimeSpan.FromMinutes(45)
            : Path.GetFileName(file).Contains("S01E01", StringComparison.Ordinal) ? TimeSpan.FromMinutes(44)
            : Path.GetFileName(file).Contains("S01E03", StringComparison.Ordinal) ? TimeSpan.FromMinutes(45)
            : TimeSpan.FromMinutes(1);
        world.Native.Scan(Path.GetDirectoryName(lengthFolder)!);
        await WaitAsync(async () =>
        {
            await tick();
            await using var database = new ModDbContext(dbPath);
            var bound = await database.EpisodeBindings.AsNoTracking()
                .Where(binding => binding.EpisodeId == ids["lens1e1"] || binding.EpisodeId == ids["lens1e2"] ||
                    binding.EpisodeId == ids["lens1e3"]).ToListAsync();
            return bound.Count == 3 && bound.All(binding => !binding.IdentityUnverified) ? true : (bool?)null;
        }, "Length Show's three files are bound, verified");
        var lengthName = "Length.Show.S01.1080p.WEB-DL-GRP";
        var lengthPack = TorrentFixture.Multi(lengthName, ("Season 01/Length.Show.S01E01.1080p.WEB-DL-GRP.mkv", Size * 10),
            ("Season 01/Episode 2-GRP.mkv", Size * 10), ("Season 01/S01E03.sample-GRP.mkv", Size * 10));
        torznab.Torrents["lengthpack"] = lengthPack.Bytes;
        transmission.Register(lengthPack);
        lock (torznab.MovieItems)
            torznab.TvItems.Add(new(lengthName, "guid-lengthpack", torznab.Download("lengthpack"), Size * 30, 25, new() { ["tvdbid"] = "9410" }));
        var lengthId = await GrabPackAsync("len", "scope=season&seasonNumber=1", lengthName, "replace", "replace");
        transmission.Progress(lengthPack.InfoHash, 1.0);
        await SettleAsync(lengthId, 3, "Every import of the Length Show pack is final");
        foreach (var child in await ChildrenAsync(lengthId))
            if (child.DestinationPath is { } probed) world.Native.Probe(probed);
        await WaitAsync(async () =>
        {
            await tick();
            var children = await ChildrenAsync(lengthId);
            return children.Count(child => child.ReplaceState is ReplaceStates.Done or ReplaceStates.Refused) == 3 ? true : (bool?)null;
        }, "Length Show's three replacements are decided");
        var lengthChildren = await ChildrenAsync(lengthId);
        var lengthE1 = lengthChildren.Single(value => value.EpisodeId == ids["lens1e1"]);
        var lengthE2 = lengthChildren.Single(value => value.EpisodeId == ids["lens1e2"]);
        var lengthE3 = lengthChildren.Single(value => value.EpisodeId == ids["lens1e3"]);
        Assert(lengthE2.State == ImportStates.Completed && lengthE2.ReplaceState == ReplaceStates.Refused &&
            lengthE2.ReplaceDetail?.Contains("successor_shorter", StringComparison.Ordinal) == true && File.Exists(lengthOld2),
            $"A one-minute new S01E02 replaces nothing, and the full file stays: {lengthE2.State} {lengthE2.ReplaceState} {lengthE2.ReplaceDetail}");
        Assert(lengthE1.ReplaceState == ReplaceStates.Done && !File.Exists(lengthOld1),
            $"A 44-minute new S01E01 replaces the 45-minute one: {lengthE1.ReplaceState} {lengthE1.ReplaceDetail}");
        Assert(lengthE3.State == ImportStates.Completed && lengthE3.SourceLocalPath?.EndsWith("/S01E03.sample-GRP.mkv", StringComparison.Ordinal) == true &&
            lengthE3.ReplaceState == ReplaceStates.Refused &&
            lengthE3.ReplaceDetail?.Contains("successor_sample_named", StringComparison.Ordinal) == true && File.Exists(lengthOld3),
            $"A new S01E03 named as a sample, 45 minutes by its container, replaces nothing, and the full file stays: {lengthE3.State} {lengthE3.ReplaceState} {lengthE3.ReplaceDetail}");
        world.Native.EpisodeTmdbId = null;
        world.Native.Runtime = NativeWorld.DefaultRuntime;

        // ---------------- Astra re-review 4, P1 2: Range Show's S01E01 is held three times: an ordinary file, and two whose names list
        // episodes as a whole season (S01E01.S01E02- S01E03 (3), S01E01- S01E02 (2)), which Jellyfin 12.4 reads as S01E01 with no
        // ending number, so it groups them with S01E01's versions. The parser reads such a name as the season's pack, with no
        // episodes of its own; each file still holds the other episodes, perhaps their only copies. A Replace pack with only S01E01
        // replaces the ordinary file and keeps both. Before, it removed them too.
        var rangeFolder = Path.Combine(world.Tv.Location, "Range Show (2022) [tmdbid-9320]", "Season 01");
        Directory.CreateDirectory(rangeFolder);
        var rangeOld = Path.Combine(rangeFolder, "Range Show S01E01.mkv");
        // No resolution in the held names, so Jellyfin keeps the ordinary file the main version and the new one is grouped beside it.
        var rangeThree = Path.Combine(rangeFolder, "Range Show S01E01.S01E02- S01E03 (3).mkv");
        var rangeTwo = Path.Combine(rangeFolder, "Range Show S01E01- S01E02 (2).mkv");
        foreach (var file in new[] { rangeOld, rangeThree, rangeTwo }) await File.WriteAllBytesAsync(file, RandomNumberGenerator.GetBytes(4096));
        world.Native.EpisodeTmdbId = file => Path.GetDirectoryName(file) == rangeFolder && Path.GetFileName(file).Contains("S01E01", StringComparison.Ordinal)
            ? 9320 * 100 + 11 : null;
        // The ordinary file is S01E01's main item; the other two are its further versions, as Jellyfin groups them.
        world.Native.Scan(rangeOld);
        var rangeMain = world.Native.Items.OfType<MediaBrowser.Controller.Entities.TV.Episode>().Single(item => item.Path == rangeOld);
        world.Native.AddEpisodeVersion(rangeMain, rangeThree);
        world.Native.AddEpisodeVersion(rangeMain, rangeTwo);
        await WaitAsync(async () =>
        {
            await tick();
            await using var database = new ModDbContext(dbPath);
            var bound = await database.EpisodeBindings.AsNoTracking().Where(binding => binding.EpisodeId == ids["rngs1e1"]).ToListAsync();
            return bound.Count == 3 && bound.All(binding => !binding.IdentityUnverified) ? true : (bool?)null;
        }, "Range Show's three S01E01 files are bound, verified");
        var rangeName = "Range.Show.S01.1080p.WEB-DL-GRP";
        var rangePack = TorrentFixture.Multi(rangeName, ("Range.Show.S01E01.1080p.WEB-DL-GRP.mkv", Size));
        torznab.Torrents["rangepack"] = rangePack.Bytes;
        transmission.Register(rangePack);
        lock (torznab.MovieItems)
            torznab.TvItems.Add(new(rangeName, "guid-rangepack", torznab.Download("rangepack"), Size, 25, new() { ["tvdbid"] = "9420" }));
        var rangeId = await GrabPackAsync("rng", "scope=season&seasonNumber=1", rangeName, "replace", "replace");
        transmission.Progress(rangePack.InfoHash, 1.0);
        await SettleAsync(rangeId, 3, "Every import of the Range Show pack is final");
        foreach (var child in await ChildrenAsync(rangeId))
            if (child.DestinationPath is { } probed) world.Native.Probe(probed);
        await WaitAsync(async () =>
        {
            await tick();
            var child = (await ChildrenAsync(rangeId)).SingleOrDefault(value => value.EpisodeId == ids["rngs1e1"]);
            return child?.ReplaceState is ReplaceStates.Done or ReplaceStates.Refused ? true : (bool?)null;
        }, "Range Show's S01E01 replacement is decided");
        var rangeE1 = (await ChildrenAsync(rangeId)).Single(value => value.EpisodeId == ids["rngs1e1"]);
        Assert(rangeE1.State == ImportStates.Completed && rangeE1.ReplaceState == ReplaceStates.Refused && File.Exists(rangeThree) &&
            File.Exists(rangeTwo) && rangeE1.ReplaceDetail?.Contains(Path.GetFileName(rangeThree) + " (multi_episode_unsupported)", StringComparison.Ordinal) == true &&
            rangeE1.ReplaceDetail.Contains(Path.GetFileName(rangeTwo) + " (multi_episode_unsupported)", StringComparison.Ordinal),
            $"Both files that list several episodes stay beside the new S01E01: {rangeE1.ReplaceState} {rangeE1.ReplaceDetail}");
        Assert(!File.Exists(rangeOld), $"The ordinary S01E01 file is replaced: {rangeE1.ReplaceDetail}");
        world.Native.EpisodeTmdbId = null;
    }

    private static void Assert(bool condition, string message) => Phase5.Assert(condition, message);

    private static Task<bool> WaitAsync(Func<Task<bool?>> probe, string message, int seconds = 30) => Phase5.WaitAsync(probe, message, seconds);

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, int status, string message)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert((int)response.StatusCode == status, $"{message}: expected {status}, got {(int)response.StatusCode} {body}");
        return Json.Parse(body);
    }

    private static async Task ExpectAsync(Task<HttpResponseMessage> request, int status, string type, string message)
    {
        using var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert((int)response.StatusCode == status && body.Contains($"\"{type}\"", StringComparison.Ordinal),
            $"{message}: expected {status} {type}, got {(int)response.StatusCode} {body}");
    }
}

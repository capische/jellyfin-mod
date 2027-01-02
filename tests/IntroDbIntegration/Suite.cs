using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// IntroDbIntegration (IDB1): JellyfinMod's TheIntroDB provider inside a real Jellyfin 12.4 — a local environment from
/// <c>envs/</c>, named by <c>INTRODB_ENV</c> and leased by the caller — with its real plugin loading, media segment manager,
/// Media Segment Scan task, <c>/MediaSegments</c> endpoint, authentication and both SQLite databases. TheIntroDB is a real
/// Kestrel server on this Mac (<see cref="FakeIntroDb"/>), reached from the container through <c>host.docker.internal</c> and the
/// hidden <c>IntroDbBaseUrl</c>. The stock plugin is a throwaway stand-in with its id and provider name. The environment is left
/// as it was found: settings restored, no TheIntroDB rows or records, the stand-in removed.
/// </summary>
internal static partial class Suite
{
    private const string ModPluginId = "6f1a2b3c4d5e4f609a718b2c3d4e5f60";
    private const string StockPluginId = "c9e41b9563e445e29db6b83df21ae5e7";
    private static readonly string[] ForbiddenPorts = ["18096", "28096", "48096"];

    public static async Task<int> RunAsync()
    {
        var watch = Stopwatch.StartNew();
        if (Environment.GetEnvironmentVariable("INTRODB_ENV") is not { Length: > 0 } name)
        {
            // run-suite.sh all runs every suite in a container with no environment: say so plainly rather than fail there.
            Console.WriteLine("NOT RUN: IntroDbIntegration needs INTRODB_ENV=<local environment>, leased to you, with Docker on this Mac");
            return 0;
        }

        var workspace = FindWorkspace();
        var port = File.ReadLines(Path.Combine(workspace, "envs", "pool.list")).Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .FirstOrDefault(parts => parts.Length == 2 && !parts[0].StartsWith('#') && parts[0] == name)?[1]
            ?? throw new InvalidOperationException($"{name} is not a local environment in envs/pool.list");
        if (ForbiddenPorts.Contains(port)) throw new InvalidOperationException("Refusing a Pi instance port");
        var plugins = Path.Combine(workspace, "envs", "pool", name, "config", "plugins");
        var standInFolder = Path.Combine(plugins, "TheIntroDB_99.0.0.0");
        await using var fake = await FakeIntroDb.StartAsync();
        using var jellyfin = new Jellyfin(new Uri($"http://127.0.0.1:{port}/"), $"jellyfinmod-{name}");
        await jellyfin.SignInAsync();
        JsonObject? original = null;
        // What the run reached, so cleanup undoes only that: a failed precondition changes nothing.
        bool pointed = false, installed = false;
        try
        {
            Assert(Directory.Exists(plugins) && !Directory.Exists(standInFolder), $"{name}'s plugin folder is on this Mac and holds no stand-in");
            var listed = await jellyfin.GetAsync("Plugins");
            Assert(listed!.AsArray().Any(plugin => Id(plugin!["Id"]) == ModPluginId && (string?)plugin["Status"] == "Active") &&
                listed.AsArray().All(plugin => Id(plugin!["Id"]) != StockPluginId),
                "JellyfinMod is active and no TheIntroDB plugin is installed (the suite brings its own stand-in)");
            var items = await Items.FindAsync(jellyfin);
            original = (await jellyfin.GetAsync($"Plugins/{ModPluginId}/Configuration"))!.AsObject();
            await jellyfin.ConfigureAsync(ModPluginId, config =>
            {
                config["IntroDbBaseUrl"] = $"http://host.docker.internal:{fake.Port}/v4";
                config["IntroDbTestRefreshSeconds"] = 1;
                config["IntroDbEnabled"] = true;
                foreach (var kind in new[] { "IntroDbIntro", "IntroDbRecap", "IntroDbCredits", "IntroDbPreview" }) config[kind] = true;
                // No key during the run, set aside rather than cleared, so the environment's own key survives step K's changes and
                // comes back with the restored settings.
                config["IntroDbApiKeyRef"] = null;
            });
            pointed = true;
            Assert((bool?)(await jellyfin.GetAsync("JellyfinMod/Settings/IntroDb"))!["providerOverride"] == true,
                "The hidden IntroDbBaseUrl points JellyfinMod at the stand-in and the settings say so");
            await CleanSlateAsync(jellyfin, fake, items);

            // A. Found: Jellyfin serves TheIntroDB's times; the episode's own TVDB id, numbers and runtime go with the lookup.
            fake.Answers[Scripts.Episode1] = Times(10000, 40000, 1400000);
            fake.Answers[Scripts.Movie] = FakeAnswer.ServerError;
            await SetRefreshSecondsAsync(jellyfin, 0);
            var calls = await ScanAsync(jellyfin, fake);
            Assert(calls.Count(call => call.Target == Scripts.Episode1) == 1 && calls.Count(call => call.Target == Scripts.Episode2) == 1 &&
                calls.Count(call => call.Target == Scripts.Movie) == 1 && calls.Count == 3, "The first scan asks once for each of the three titles", Targets(calls));
            var episodeCall = calls.Single(call => call.Target == Scripts.Episode1);
            Assert(episodeCall.Query.GetValueOrDefault("tvdb_episode_id") == "55187" && !episodeCall.Query.ContainsKey("mapping") &&
                !episodeCall.Query.ContainsKey("tmdb_id") && episodeCall.Query.GetValueOrDefault("duration_ms") == (items.Episode1Runtime / 10000).ToString() &&
                episodeCall.UserAgent.StartsWith("JellyfinMod/", StringComparison.Ordinal) && episodeCall.KeyPrint is null,
                "An episode is addressed by the series' TVDB id, its numbers, its own TVDB id and its runtime, as JellyfinMod, without a key", episodeCall);
            var movieCall = calls.Single(call => call.Target == Scripts.Movie);
            Assert(!movieCall.Query.ContainsKey("season") && movieCall.Query.ContainsKey("duration_ms"), "A movie without a TVDB id is addressed by its TMDB id", movieCall);
            await ExpectSegmentsAsync(jellyfin, items.Episode1, $"Intro 10000-40000, Outro 1400000-{items.Episode1Runtime / 10000}",
                "/MediaSegments serves the intro and the credits (to the runtime, for a null end) as Intro and Outro");
            await ExpectSegmentsAsync(jellyfin, items.Episode2, "", "No submissions: no segments");
            await ExpectSegmentsAsync(jellyfin, items.Movie, "", "An error: no segments");
            var status = await jellyfin.GetAsync("JellyfinMod/IntroDb/Status");
            Assert((int?)status!["withTimes"] == 1 && (int?)status["withoutTimes"] == 1 && (int?)status["eligible"] >= 3 && (string?)status["stock"] == "none" &&
                (int?)status["requestsToday"] >= 3 && status["lastScan"] is not null, "The status counts one title with times and one without", status);

            // B. Remembered: found and not-found titles are not asked again; the title that met an error is.
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.Count == 1 && calls[0].Target == Scripts.Movie, "A second scan asks only for the title whose lookup failed", Targets(calls));

            // C. Across a restart nothing is forgotten (plan §1.1).
            await jellyfin.RestartAsync(name);
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.Count == 1 && calls[0].Target == Scripts.Movie, "After a restart, found and not-found titles are still not asked", Targets(calls));
            await ExpectSegmentsAsync(jellyfin, items.Episode1, $"Intro 10000-40000, Outro 1400000-{items.Episode1Runtime / 10000}", "The times survive the restart");

            // D. Every non-answer keeps the rows: a 500, a timeout, the episode-list fallback, a bare 404 without TheIntroDB's code.
            await SetRefreshSecondsAsync(jellyfin, 1);
            // A change of kinds makes every found title due now (G proves it on its own); the short refresh keeps it due.
            await PatchAsync(jellyfin, new JsonObject { ["preview"] = false });
            await PatchAsync(jellyfin, new JsonObject { ["preview"] = true });
            foreach (var (answer, what) in new[]
            {
                (FakeAnswer.ServerError, "a 500"),
                (Times(10000, 40000, 1400000) with { DelayMs = 12000 }, "no answer within the timeout"),
                (FakeAnswer.Times("""{"tvdb_id":71656,"type":"tv","episodes":[{"season":1,"episode":1}]}"""), "the episode-list fallback"),
                (new FakeAnswer(404, """{"error":"not here"}"""), "a 404 without TheIntroDB's code"),
                (new FakeAnswer(400, """{"error":"Season 1 Episode 1 does not exist on TVDB for this show (order: default)"}"""), "a refused number")
            })
            {
                fake.Answers[Scripts.Episode1] = answer;
                await Task.Delay(1500);
                calls = await ScanAsync(jellyfin, fake);
                Assert(calls.Any(call => call.Target == Scripts.Episode1), $"The due episode is asked again ({what})", Targets(calls));
                await ExpectSegmentsAsync(jellyfin, items.Episode1, $"Intro 10000-40000, Outro 1400000-{items.Episode1Runtime / 10000}", $"{what} keeps the rows");
            }

            // A refused number waits 14 days, like a title TheIntroDB has nothing for; Look Again Now forgets it sooner.
            await Task.Delay(1500);
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.All(call => call.Target != Scripts.Episode1), "A refused episode waits 14 days, as one TheIntroDB has nothing for does", Targets(calls));

            // E. Look Again Now asks the refused episode again at the next scan, with the normal refresh window too: it still has
            // rows, so it is made due rather than forgotten (forgotten, it would read as a takeover and wait up to 30 days).
            // Changed times replace the old ones.
            await SetRefreshSecondsAsync(jellyfin, 0);
            fake.Answers[Scripts.Episode1] = Times(11000, 41000, 1400000);
            var again = await jellyfin.SendAsync(HttpMethod.Post, "JellyfinMod/IntroDb/LookAgain");
            Assert((int?)again!["forgotten"] == 2, "Look Again Now covers the refused episode and the not-found one", again);
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.Count(call => call.Target == Scripts.Episode1) == 1, "With the normal refresh, the next scan asks the refused episode again", Targets(calls));
            await ExpectSegmentsAsync(jellyfin, items.Episode1, $"Intro 11000-41000, Outro 1400000-{items.Episode1Runtime / 10000}",
                "A refresh with changed times replaces the rows");
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.All(call => call.Target != Scripts.Episode1), "Found again, it waits for the refresh window", Targets(calls));
            // Back to the short test refresh; a change of kinds makes it due now, so the short refresh applies from here.
            await SetRefreshSecondsAsync(jellyfin, 1);
            await PatchAsync(jellyfin, new JsonObject { ["preview"] = false });
            await PatchAsync(jellyfin, new JsonObject { ["preview"] = true });
            await ScanAsync(jellyfin, fake);
            await Task.Delay(1500);
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.Count(call => call.Target == Scripts.Episode1) == 1, "With the short test refresh, a found episode is asked again once due", Targets(calls));

            // F. TheIntroDB's daily limit parks every lookup until its reset; the rows stay.
            fake.Override = new FakeAnswer(429, """{"error":"Usage limit exceeded","code":"usage_limit_exceeded","retry_after":"20 seconds"}""",
                new Dictionary<string, string> { ["X-UsageLimit-Limit"] = "5000", ["X-UsageLimit-Remaining"] = "0", ["X-UsageLimit-Reset"] = "20" });
            await Task.Delay(1500);
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.Count == 1, "The first lookup meets the daily limit and nothing else is asked in that scan", Targets(calls));
            await ExpectSegmentsAsync(jellyfin, items.Episode1, $"Intro 11000-41000, Outro 1400000-{items.Episode1Runtime / 10000}", "A usage-limit 429 keeps the rows");
            status = await jellyfin.GetAsync("JellyfinMod/IntroDb/Status");
            Assert((string?)status!["parkReason"] == "usage_limit" && status["parkedUntil"] is not null && (int?)status["requestsToday"] == 5000 &&
                (int?)status["dailyLimit"] == 5000, "The status says lookups are paused, and today's count is TheIntroDB's own", status);
            await Task.Delay(1500);
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.Count == 0, "While parked, a scan asks nothing", Targets(calls));
            fake.Override = null;
            await WaitUntilAsync(async () => (await jellyfin.GetAsync("JellyfinMod/IntroDb/Status"))!["parkedUntil"] is null, TimeSpan.FromSeconds(60),
                "the usage-limit pause to end");
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.Any(call => call.Target == Scripts.Episode1), "After the reset, lookups resume", Targets(calls));

            // G. A change of segment kinds rewrites the found titles at the next scan, even when they are not otherwise due.
            await SetRefreshSecondsAsync(jellyfin, 0);
            await Task.Delay(1500);
            await ScanAsync(jellyfin, fake);
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.All(call => call.Target != Scripts.Episode1), "With the normal refresh, a found episode is not asked", Targets(calls));
            await PatchAsync(jellyfin, new JsonObject { ["credits"] = false });
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.Count(call => call.Target == Scripts.Episode1) == 1, "Turning Credits off makes the found episode due", Targets(calls));
            await ExpectSegmentsAsync(jellyfin, items.Episode1, "Intro 11000-41000", "Without Credits, the Outro row goes");
            await PatchAsync(jellyfin, new JsonObject { ["credits"] = true });
            await ScanAsync(jellyfin, fake);
            await ExpectSegmentsAsync(jellyfin, items.Episode1, $"Intro 11000-41000, Outro 1400000-{items.Episode1Runtime / 10000}", "With Credits on again, it comes back");

            // G2. Times only of a kind switched off clear that kind's rows, even while another kind is on; they are not kept as an
            // unusable answer would be.
            fake.Answers[Scripts.Episode1] = FakeAnswer.Times("""{"tvdb_id":71656,"type":"tv","season":1,"episode":1,"intro":[{"start_ms":11000,"end_ms":41000}]}""");
            await PatchAsync(jellyfin, new JsonObject { ["preview"] = false });
            await PatchAsync(jellyfin, new JsonObject { ["preview"] = true });
            await ScanAsync(jellyfin, fake);
            await ExpectSegmentsAsync(jellyfin, items.Episode1, "Intro 11000-41000", "An intro-only answer leaves the Intro row alone");
            await PatchAsync(jellyfin, new JsonObject { ["intro"] = false });
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.Count(call => call.Target == Scripts.Episode1) == 1, "Turning Intro off makes the found episode due", Targets(calls));
            await ExpectSegmentsAsync(jellyfin, items.Episode1, "", "With Intro off and the others on, an intro-only answer clears the Intro row");
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.All(call => call.Target != Scripts.Episode1), "Cleared, it waits for the refresh window", Targets(calls));
            fake.Answers[Scripts.Episode1] = Times(11000, 41000, 1400000);
            await PatchAsync(jellyfin, new JsonObject { ["intro"] = true });
            await ScanAsync(jellyfin, fake);
            await ExpectSegmentsAsync(jellyfin, items.Episode1, $"Intro 11000-41000, Outro 1400000-{items.Episode1Runtime / 10000}", "With Intro on again, both rows are back");

            // G3. An Intro switched on whose range is unusable (it ends where it starts, as a missing end without a runtime does)
            // keeps its row, while the usable credits of the switched-off Credits clear the Outro row.
            fake.Answers[Scripts.Episode1] = FakeAnswer.Times(
                """{"tvdb_id":71656,"type":"tv","season":1,"episode":1,"intro":[{"start_ms":11000,"end_ms":11000}],"credits":[{"start_ms":1400000,"end_ms":1410000}]}""");
            await PatchAsync(jellyfin, new JsonObject { ["credits"] = false });
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.Count(call => call.Target == Scripts.Episode1) == 1, "Turning Credits off makes the found episode due", Targets(calls));
            await ExpectSegmentsAsync(jellyfin, items.Episode1, "Intro 11000-41000", "An unusable range of a kind switched on keeps its row; the switched-off kind's row goes");
            fake.Answers[Scripts.Episode1] = Times(11000, 41000, 1400000);
            await PatchAsync(jellyfin, new JsonObject { ["credits"] = true });
            await ScanAsync(jellyfin, fake);
            await ExpectSegmentsAsync(jellyfin, items.Episode1, $"Intro 11000-41000, Outro 1400000-{items.Episode1Runtime / 10000}", "With Credits on again, both rows are back");

            // I. The switch off: nothing is asked and the rows stay.
            await SetRefreshSecondsAsync(jellyfin, 1);
            await PatchAsync(jellyfin, new JsonObject { ["enabled"] = false });
            await Task.Delay(1500);
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.Count == 0, "With the switch off, a scan asks nothing", Targets(calls));
            await ExpectSegmentsAsync(jellyfin, items.Episode1, $"Intro 11000-41000, Outro 1400000-{items.Episode1Runtime / 10000}", "With the switch off, the rows stay");
            await PatchAsync(jellyfin, new JsonObject { ["enabled"] = true });

            // I2. Until a user has watched it, a title is asked about again after a day, with times already or with nothing for it; watched,
            // it waits for its usual time (idb.r4-5, the user 2026-12-31). The day passes in the stopped server's database.
            await SetRefreshSecondsAsync(jellyfin, 0);
            string[] watched = [$"UserPlayedItems/{items.Episode1}?userId={jellyfin.UserId}", $"UserPlayedItems/{items.Episode2}?userId={jellyfin.UserId}"];
            foreach (var mark in watched) await jellyfin.SendAsync(HttpMethod.Post, mark);
            try
            {
                Jellyfin.Docker("stop", name);
                try
                {
                    SqliteExec(Path.Combine(workspace, "envs", "pool", name, "config", "data", "jellyfinmod", "jellyfinmod.db"),
                        "UPDATE IntroDbLookups SET AskedAt = strftime('%Y-%m-%d %H:%M:%S', 'now', '-21 hours'), DueAt = strftime('%Y-%m-%d %H:%M:%S', 'now', '-1 hours') WHERE Outcome IN ('found', 'not_found');");
                }
                finally
                {
                    Jellyfin.Docker("start", name);
                    await jellyfin.WaitUpAsync();
                }

                calls = await ScanAsync(jellyfin, fake);
                Assert(calls.All(call => call.Target != Scripts.Episode2), "A watched episode TheIntroDB has nothing for is not asked after a day", Targets(calls));
                Assert(calls.All(call => call.Target != Scripts.Episode1), "A watched episode with times is not asked after a day", Targets(calls));
            }
            finally
            {
                foreach (var mark in watched) await jellyfin.SendAsync(HttpMethod.Delete, mark);
            }

            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.Count(call => call.Target == Scripts.Episode2) == 1, "Not watched, it is asked again after a day", Targets(calls));
            Assert(calls.Count(call => call.Target == Scripts.Episode1) == 1, "Not watched, one with times is asked again after a day too", Targets(calls));
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.All(call => call.Target != Scripts.Episode1), "Asked today, it waits for its day", Targets(calls));

            // I3. Asking again never uses more than a tenth of TheIntroDB's daily limit (idb.r6): with 500 titles asked today, one that is
            // due waits, and one never asked is asked all the same. A daily answer without a kind, or with nothing, keeps its times.
            async Task StoppedSqlAsync(string sql)
            {
                Jellyfin.Docker("stop", name);
                try
                {
                    SqliteExec(Path.Combine(workspace, "envs", "pool", name, "config", "data", "jellyfinmod", "jellyfinmod.db"), sql);
                }
                finally
                {
                    Jellyfin.Docker("start", name);
                    await jellyfin.WaitUpAsync();
                }
            }

            const string DayPassed = "UPDATE IntroDbLookups SET AskedAt = strftime('%Y-%m-%d %H:%M:%S', 'now', '-21 hours') WHERE Outcome = 'found';";
            var rows = $"Intro 11000-41000, Outro 1400000-{items.Episode1Runtime / 10000}";
            await ExpectSegmentsAsync(jellyfin, items.Episode1, rows, "Before the daily answers, both rows are there");
            await StoppedSqlAsync(DayPassed.Replace("-21 hours", "-45 hours", StringComparison.Ordinal) + "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 500) INSERT INTO IntroDbLookups " +
                "(ItemId, AskedAt, Outcome, DueAt, Segments) SELECT printf('FFFFFFFF-0000-4000-8000-%012X', i), strftime('%Y-%m-%d %H:%M:%S', 'now'), 'refused', " +
                "strftime('%Y-%m-%d %H:%M:%S', 'now', '+14 days'), 1 FROM n;");
            await jellyfin.SendAsync(HttpMethod.Post, "JellyfinMod/IntroDb/LookAgain");
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.All(call => call.Target != Scripts.Episode1), "With a tenth of the daily limit used, a due episode is not asked again", Targets(calls));
            Assert(calls.Count(call => call.Target == Scripts.Episode2) == 1, "One an administrator asked for is asked all the same", Targets(calls));
            fake.Answers[Scripts.Episode1] = FakeAnswer.Times("""{"tvdb_id":71656,"type":"tv","season":1,"episode":1,"intro":[{"start_ms":11000,"end_ms":41000}]}""");
            await StoppedSqlAsync(DayPassed + "DELETE FROM IntroDbLookups WHERE ItemId LIKE 'FFFFFFFF-0000-4000-8000-%';");
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.Count(call => call.Target == Scripts.Episode1) == 1, "With the limit free again, it is asked", Targets(calls));
            await ExpectSegmentsAsync(jellyfin, items.Episode1, rows, "A daily answer that leaves the credits out keeps them");
            fake.Answers[Scripts.Episode1] = FakeAnswer.Times("""{"tvdb_id":71656,"type":"tv","season":1,"episode":1,"recap":[{"start_ms":1000,"end_ms":12000}]}""");
            await StoppedSqlAsync(DayPassed);
            await ScanAsync(jellyfin, fake);
            await ExpectSegmentsAsync(jellyfin, items.Episode1, rows + ", Recap 1000-12000", "A recap that only touches the saved intro leaves it");
            fake.Answers[Scripts.Episode1] = FakeAnswer.Times("""{"tvdb_id":71656,"type":"tv","season":1,"episode":1,"recap":[{"start_ms":11000,"end_ms":41000}]}""");
            await StoppedSqlAsync(DayPassed);
            await ScanAsync(jellyfin, fake);
            await ExpectSegmentsAsync(jellyfin, items.Episode1, $"Outro 1400000-{items.Episode1Runtime / 10000}, Recap 11000-41000", "An intro corrected to a recap is a recap only");
            fake.Answers[Scripts.Episode1] = FakeAnswer.NoSubmissions;
            await StoppedSqlAsync(DayPassed);
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.Count(call => call.Target == Scripts.Episode1) == 1, "It is asked again after a day", Targets(calls));
            await ExpectSegmentsAsync(jellyfin, items.Episode1, $"Outro 1400000-{items.Episode1Runtime / 10000}, Recap 11000-41000", "A daily \"nothing here\" keeps the times found before");
            fake.Answers[Scripts.Episode1] = Times(11000, 41000, 1400000);
            await PatchAsync(jellyfin, new JsonObject { ["preview"] = false });
            await PatchAsync(jellyfin, new JsonObject { ["preview"] = true });
            await ScanAsync(jellyfin, fake);
            await ExpectSegmentsAsync(jellyfin, items.Episode1, rows, "Asked for by an administrator, the answer is taken as it is");
            await SetRefreshSecondsAsync(jellyfin, 1);

            // J. Look Again Now forgets the not-found answers; a missing recap start is the beginning.
            fake.Answers[Scripts.Episode2] = FakeAnswer.Times("""{"tvdb_id":71656,"type":"tv","season":1,"episode":2,"recap":[{"start_ms":null,"end_ms":30000}]}""");
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.All(call => call.Target != Scripts.Episode2), "A not-found episode waits for its day", Targets(calls));
            var forgotten = await jellyfin.SendAsync(HttpMethod.Post, "JellyfinMod/IntroDb/LookAgain");
            Assert((int?)forgotten!["forgotten"] == 1, "Look Again Now forgets the one not-found answer", forgotten);
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.Count(call => call.Target == Scripts.Episode2) == 1, "The next scan asks for it again", Targets(calls));
            await ExpectSegmentsAsync(jellyfin, items.Episode2, "Recap 0-30000", "A recap without a start runs from the beginning");

            // K. The optional key: write-only, tested, sent as a Bearer token; a refused key says so.
            const string Key = "introdb-fixture-key-0123456789";
            fake.AcceptedKey = Key;
            var saved = await PatchAsync(jellyfin, new JsonObject { ["apiKey"] = new JsonObject { ["action"] = "replace", ["value"] = Key } });
            Assert((bool?)saved["apiKeyConfigured"] == true && !saved.ToJsonString().Contains(Key, StringComparison.Ordinal), "The key is saved and never sent back");
            var test = await jellyfin.SendAsync(HttpMethod.Post, "JellyfinMod/Settings/IntroDb/Test", new JsonObject());
            Assert((bool?)test!["ok"] == true, "Test takes the saved key", test);
            test = await jellyfin.SendAsync(HttpMethod.Post, "JellyfinMod/Settings/IntroDb/Test", new JsonObject { ["apiKey"] = "introdb-wrong-key" });
            Assert((bool?)test!["ok"] == false && (string?)test["code"] == "unauthorized", "Test reports a refused typed key", test);
            await Task.Delay(1500);
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.Count > 0 && calls.All(call => call.KeyPrint == FakeIntroDb.Print(Key)), "Lookups carry the saved key", Targets(calls));
            await PatchAsync(jellyfin, new JsonObject { ["apiKey"] = new JsonObject { ["action"] = "clear" } });
            fake.AcceptedKey = null;

            // H. The series' display order goes as mapping; an order TheIntroDB does not know skips the series' episodes.
            var series = await jellyfin.GetItemAsync(items.Series);
            var order = (string?)series["DisplayOrder"] ?? string.Empty;
            try
            {
                // A new display order makes Jellyfin refresh the series, and JellyfinMod's metadata trigger may ask before the scan
                // does: every lookup since the change counts.
                var mark = fake.Calls.Count;
                await jellyfin.UpdateItemAsync(items.Series, item => item["DisplayOrder"] = "dvd");
                await Task.Delay(1500);
                await ScanAsync(jellyfin, fake);
                calls = fake.Calls.Skip(mark).ToList();
                // E02 is the due one here (asked again in J with the short refresh); E01 waits for its 30 days since G.
                Assert(calls.Any(call => call.Target == Scripts.Episode2 && call.Query.GetValueOrDefault("mapping") == "dvd" &&
                    call.Query.GetValueOrDefault("tvdb_episode_id") == "55188"), "A DVD-ordered series sends mapping=dvd with the episode's TVDB id",
                    calls.Select(call => call.Target + " " + call.Query.GetValueOrDefault("mapping")));
                await jellyfin.UpdateItemAsync(items.Series, item => item["DisplayOrder"] = "digital");
                await Task.Delay(1500);
                mark = fake.Calls.Count;
                await Task.Delay(1500);
                await ScanAsync(jellyfin, fake);
                calls = fake.Calls.Skip(mark).ToList();
                Assert(calls.All(call => !call.Target.StartsWith(Scripts.PeepShow, StringComparison.Ordinal)), "An order TheIntroDB does not know asks nothing for the series", Targets(calls));
                await ExpectSegmentsAsync(jellyfin, items.Episode1, $"Intro 11000-41000, Outro 1400000-{items.Episode1Runtime / 10000}", "and keeps its rows");
            }
            finally
            {
                await jellyfin.UpdateItemAsync(items.Series, item => item["DisplayOrder"] = order);
            }

            // R. Two intros and no recap, the first in the opening minute: TheIntroDB's submitters typed the recap as an intro, so
            // the first is saved as a Recap (idb.r1, the user 2026-12-18). Times only, no words; each answer is made due by a change
            // of kinds, as the steps above do.
            await SetRefreshSecondsAsync(jellyfin, 0);
            var outro = $"Outro 1400000-{items.Episode1Runtime / 10000}";
            foreach (var (answer, change, expected, what) in new[]
            {
                (TwoIntros(70000, 100000, null), "preview", $"Intro 300000-360000, Intro 70000-100000, {outro}", "Two intros, the first after the opening minute: both stay intros"),
                (TwoIntros(10000, 40000, "0,9000"), "preview", $"Intro 10000-40000, Intro 300000-360000, {outro}, Recap 0-9000", "Two intros and a recap range: the intros stay intros"),
                (TwoIntros(10000, 40000, null), "recap", $"Intro 300000-360000, {outro}", "With Recap switched off, the first of two intros in the opening minute is left out, not skipped as an intro"),
                (TwoIntros(10000, 40000, null), "recap", $"Intro 300000-360000, {outro}, Recap 10000-40000", "Two intros, the first in the opening minute: the first is saved as a Recap")
            })
            {
                fake.Answers[Scripts.Episode1] = answer;
                var settingsNow = await jellyfin.GetAsync("JellyfinMod/Settings/IntroDb");
                var on = (bool?)settingsNow![change] == true;
                await PatchAsync(jellyfin, new JsonObject { [change] = !on });
                if (change == "preview") await PatchAsync(jellyfin, new JsonObject { [change] = on });
                calls = await ScanAsync(jellyfin, fake);
                Assert(calls.Count(call => call.Target == Scripts.Episode1) == 1, $"The change of kinds makes the episode due ({what})", Targets(calls));
                await ExpectSegmentsAsync(jellyfin, items.Episode1, expected, what);
            }

            Assert((bool?)(await jellyfin.GetAsync("JellyfinMod/Settings/IntroDb"))!["recap"] == true, "Recap is switched on again");

            // S. The recap's name for the player: "Previously on" in the episode's English text subtitles around its Recap segment
            // (idb.r1). A real subtitle file goes in through Jellyfin's own upload, saved in the item's metadata folder (the media
            // is read-only), and comes out through its own delete.
            var recapPath = $"JellyfinMod/IntroDb/Items/{items.Episode1}/Recap";
            Assert((bool?)(await jellyfin.GetAsync(recapPath))!["previouslyOn"] == false, "With only image (DVD) subtitles, the recap is a Recap");
            Assert((bool?)(await jellyfin.GetAsync($"JellyfinMod/IntroDb/Items/{items.Movie}/Recap"))!["previouslyOn"] == false,
                "A title without a Recap segment is a Recap");
            var shows = (await jellyfin.GetAsync("Library/VirtualFolders"))!.AsArray().Single(folder => (string?)folder!["Name"] == "Shows")!;
            var withMedia = (bool?)shows["LibraryOptions"]!["SaveSubtitlesWithMedia"] == true;
            if (withMedia) await SetSaveSubtitlesWithMediaAsync(jellyfin, shows, false);
            try
            {
                await UploadSubtitleAsync(jellyfin, items.Episode1, "1\n00:00:12,000 --> 00:00:14,000\nYou sound like a lunatic.\n\n" +
                    "2\n00:01:40,000 --> 00:01:42,000\nPreviously on the radio, a word from our sponsor.\n");
                Assert((bool?)(await jellyfin.GetAsync(recapPath))!["previouslyOn"] == false,
                    "\"Previously on\" well after the recap (1:40) leaves it a Recap");
                await DeleteExternalSubtitlesAsync(jellyfin, items.Episode1);
                await UploadSubtitleAsync(jellyfin, items.Episode1, "1\n00:00:12,000 --> 00:00:14,500\n<i>Previously on</i>\nPeep Show...\n\n" +
                    "2\n00:00:15,000 --> 00:00:17,000\nYou sound like a lunatic.\n");
                Assert((bool?)(await jellyfin.GetAsync(recapPath))!["previouslyOn"] == true,
                    "\"Previously on\" inside the recap (0:12) names it Previously On");
                // A second English track without the line (saved as .eng.0.srt, listed before the first) does not hide it.
                await UploadSubtitleAsync(jellyfin, items.Episode1, "1\n00:00:12,000 --> 00:00:14,500\nPeep Show...\n", 2);
                Assert((bool?)(await jellyfin.GetAsync(recapPath))!["previouslyOn"] == true,
                    "With a second English track that does not say it, the recap is still Previously On");
                // The line split across two cues is still said (hard-coded audit, finding 34); before, each cue was read alone.
                await DeleteExternalSubtitlesAsync(jellyfin, items.Episode1);
                await UploadSubtitleAsync(jellyfin, items.Episode1, "1\n00:00:12,000 --> 00:00:13,000\nPreviously\n\n" +
                    "2\n00:00:13,000 --> 00:00:14,500\non Peep Show...\n");
                Assert((bool?)(await jellyfin.GetAsync(recapPath))!["previouslyOn"] == true,
                    "\"Previously\" and \"on Peep Show\" in two cues name it Previously On");
            }
            finally
            {
                try
                {
                    await DeleteExternalSubtitlesAsync(jellyfin, items.Episode1);
                }
                finally
                {
                    if (withMedia) await SetSaveSubtitlesWithMediaAsync(jellyfin, shows, true);
                }
            }

            // T. A watched episode that aired within the last week is asked again daily, found or not (idb.r3); any other watched one keeps
            // the usual wait. Jellyfin's log says when, with what came and what was saved (idb.r2).
            var aired = (string?)(await jellyfin.GetItemAsync(items.Episode1))["PremiereDate"];
            var seen = $"UserPlayedItems/{items.Episode1}?userId={jellyfin.UserId}";
            await jellyfin.SendAsync(HttpMethod.Post, seen);
            try
            {
                foreach (var (premiere, answer, said, least, most) in new[]
                {
                    (DateTime.UtcNow.AddDays(-1).ToString("O"), Times(10000, 40000, 1400000), "TheIntroDB answered intro 10-40, credits 1400-end; saved Intro 10-40, Outro 1400-", 0.8, 0.9),
                    (DateTime.UtcNow.AddDays(-1).ToString("O"), FakeAnswer.NoSubmissions, "TheIntroDB answered nothing for it; saved nothing", 0.8, 0.9),
                    (aired, Times(10000, 40000, 1400000), "TheIntroDB answered intro 10-40, credits 1400-end; saved Intro 10-40, Outro 1400-", 20, 40)
                })
                {
                    await jellyfin.UpdateItemAsync(items.Episode1, item => item["PremiereDate"] = premiere);
                    fake.Answers[Scripts.Episode1] = answer;
                    await PatchAsync(jellyfin, new JsonObject { ["preview"] = false });
                    await PatchAsync(jellyfin, new JsonObject { ["preview"] = true });
                    await jellyfin.SendAsync(HttpMethod.Post, "JellyfinMod/IntroDb/LookAgain");
                    var since = DateTime.UtcNow;
                    await ScanAsync(jellyfin, fake);
                    var line = Jellyfin.Log(name, since).LastOrDefault(text => text.Contains("Skip times for Peep Show S1E1 (", StringComparison.Ordinal)) ?? "";
                    var due = DateTime.TryParse(line.Split("asked again after ").Last().Replace(" UTC", "", StringComparison.Ordinal), out var at) ? (at - since).TotalDays : -1;
                    Assert(line.Contains(said, StringComparison.Ordinal) && due > least && due < most, $"Aired {premiere?[..10]}: the log says what came and what was saved, and it is asked again in {due:F1} days", line);
                }
            }
            finally
            {
                await jellyfin.UpdateItemAsync(items.Episode1, item => item["PremiereDate"] = aired);
                await jellyfin.SendAsync(HttpMethod.Delete, seen);
            }

            // L. The stock plugin: while it is loaded JellyfinMod stands aside; once off, it takes the rows over without a request.
            await CleanSlateAsync(jellyfin, fake, items);
            await SetRefreshSecondsAsync(jellyfin, 0);
            installed = true;
            InstallStandIn(workspace, standInFolder);
            await jellyfin.RestartAsync(name);
            Assert((string?)(await jellyfin.GetAsync("JellyfinMod/IntroDb/Status"))!["stock"] == "active", "With the stand-in loaded, the stock plugin reads active");
            fake.Override = Times(10000, 40000, 1400000);
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.Count == 0, "While the stock plugin is loaded, JellyfinMod asks nothing", Targets(calls));
            // The stand-in writes a second intro for E01 (300-360 s), as the stock plugin wrote Tulsa King's recap.
            await ExpectSegmentsAsync(jellyfin, items.Episode1, "Intro 2000-7000, Intro 300000-360000", "The stock plugin's two intros are written and JellyfinMod leaves them");
            foreach (var item in new[] { items.Episode2, items.Movie })
                await ExpectSegmentsAsync(jellyfin, item, "Intro 2000-7000", "The stock plugin's rows are written and JellyfinMod leaves them");
            status = await jellyfin.SendAsync(HttpMethod.Post, "JellyfinMod/IntroDb/StockPlugin");
            Assert((string?)status!["stock"] == "turned_off", "Turn Off disables it; it still runs until Jellyfin restarts", status);
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.Count == 0, "Turned off but still loaded: JellyfinMod still waits", Targets(calls));
            await jellyfin.RestartAsync(name);
            status = await jellyfin.GetAsync("JellyfinMod/IntroDb/Status");
            Assert((string?)status!["stock"] == "none", "After the restart, the stock plugin is gone from the running server", status);
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.Count == 0, "The takeover scan asks nothing: every title with rows is remembered as found", Targets(calls));
            foreach (var item in new[] { items.Episode2, items.Movie })
                await ExpectSegmentsAsync(jellyfin, item, "Intro 2000-7000", "JellyfinMod serves the same rows");
            // Rows saved before the recap rule (idb.r1) take it on without a request: the first of the two intros is the recap.
            await ExpectSegmentsAsync(jellyfin, items.Episode1, "Intro 300000-360000, Recap 2000-7000", "The taken-over first of two intros is served as a Recap");
            status = await jellyfin.GetAsync("JellyfinMod/IntroDb/Status");
            Assert((int?)status!["withTimes"] == 3, "The status counts the taken-over titles", status);
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.Count == 0, "and the next scan asks nothing either", Targets(calls));
            await ExpectSegmentsAsync(jellyfin, items.Episode1, "Intro 300000-360000, Recap 2000-7000", "and the Recap stays");

            // L2. The same takeover with Recap switched off (Astra review, finding 11): the first of the stock plugin's two intros is a
            // recap, so it is left out as a fresh answer leaves it out, never served as an intro to skip; the record follows, so the
            // next scan asks nothing.
            await CleanSlateAsync(jellyfin, fake, items);
            await PatchAsync(jellyfin, new JsonObject { ["recap"] = false });
            Directory.Delete(standInFolder, true);
            InstallStandIn(workspace, standInFolder);
            await jellyfin.RestartAsync(name);
            Assert((string?)(await jellyfin.GetAsync("JellyfinMod/IntroDb/Status"))!["stock"] == "active", "The stand-in is loaded again");
            calls = await ScanAsync(jellyfin, fake);
            await ExpectSegmentsAsync(jellyfin, items.Episode1, "Intro 2000-7000, Intro 300000-360000", "The stock plugin writes its two intros again");
            await jellyfin.SendAsync(HttpMethod.Post, "JellyfinMod/IntroDb/StockPlugin");
            await jellyfin.RestartAsync(name);
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.Count == 0, "The takeover with Recap off asks nothing", Targets(calls));
            await ExpectSegmentsAsync(jellyfin, items.Episode1, "Intro 300000-360000", "With Recap off, the taken-over first of two intros is left out, not kept as an Intro");
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.Count == 0, "and the next scan asks nothing: the record counts the rows left", Targets(calls));
            await ExpectSegmentsAsync(jellyfin, items.Episode1, "Intro 300000-360000", "and the intro alone stays");
            await PatchAsync(jellyfin, new JsonObject { ["recap"] = true });

            Console.WriteLine($"PASS: IntroDbIntegration — found, remembered across a restart, kept on every non-answer, refresh, daily limit, segment kinds, switch, Look Again Now, key, display order, stock plugin stand-aside and takeover, recap from two intros and its subtitle name ({watch.Elapsed.TotalSeconds:F0}s)");
            return 0;
        }
        finally
        {
            // Leave the environment as it was found: no TheIntroDB rows or records, the settings and the plugin list as before.
            try
            {
                fake.Override = null;
                fake.AcceptedKey = null;
                // Rows and records are cleared only through the stand-in; settings are restored only when they were read.
                if (pointed) await CleanSlateAsync(jellyfin, fake, await Items.FindAsync(jellyfin));
                if (original is not null)
                {
                    original["IntroDbRevision"] = (int?)(await jellyfin.GetAsync("JellyfinMod/Settings/IntroDb"))!["revision"] + 1;
                    await jellyfin.SendAsync(HttpMethod.Post, $"Plugins/{ModPluginId}/Configuration", original);
                }

                if (installed && Directory.Exists(standInFolder))
                {
                    Directory.Delete(standInFolder, true);
                    await jellyfin.RestartAsync(name);
                }

                Console.WriteLine("cleanup - settings restored, no TheIntroDB rows or records, no stand-in");
            }
            catch (Exception error)
            {
                Console.WriteLine("cleanup FAILED: " + error.Message);
            }
        }
    }

    /// <summary>Two intros (the second at 300-360 s), credits from 1400 s, and a recap when <paramref name="recap"/> is "start,end".</summary>
    private static FakeAnswer TwoIntros(long firstStart, long firstEnd, string? recap)
    {
        var recapJson = recap is null ? "" : $"\"recap\":[{{\"start_ms\":{recap.Split(',')[0]},\"end_ms\":{recap.Split(',')[1]}}}],";
        return FakeAnswer.Times("{\"tvdb_id\":71656,\"type\":\"tv\",\"season\":1,\"episode\":1," +
            $"\"intro\":[{{\"start_ms\":{firstStart},\"end_ms\":{firstEnd}}},{{\"start_ms\":300000,\"end_ms\":360000}}]," +
            recapJson + "\"credits\":[{\"start_ms\":1400000,\"end_ms\":null}]}");
    }

    /// <summary>Turns the Shows library's "save subtitles with media" on or off, as Library › Edit does.</summary>
    private static async Task SetSaveSubtitlesWithMediaAsync(Jellyfin jellyfin, JsonNode folder, bool value)
    {
        var options = (await jellyfin.GetAsync("Library/VirtualFolders"))!.AsArray()
            .Single(candidate => (string?)candidate!["ItemId"] == (string?)folder["ItemId"])!["LibraryOptions"]!.DeepClone().AsObject();
        options["SaveSubtitlesWithMedia"] = value;
        await jellyfin.SendAsync(HttpMethod.Post, "Library/VirtualFolders/LibraryOptions", new JsonObject { ["Id"] = (string?)folder["ItemId"], ["LibraryOptions"] = options });
    }

    /// <summary>Uploads an English .srt through <c>POST /Videos/{id}/Subtitles</c> and waits until the item lists it.</summary>
    private static async Task UploadSubtitleAsync(Jellyfin jellyfin, string itemId, string srt, int listed = 1)
    {
        await jellyfin.SendAsync(HttpMethod.Post, $"Videos/{itemId}/Subtitles", new JsonObject
        {
            ["Language"] = "eng", ["Format"] = "srt", ["IsForced"] = false, ["IsHearingImpaired"] = false,
            ["Data"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(srt))
        });
        await WaitUntilAsync(async () => (await ExternalSubtitlesAsync(jellyfin, itemId)).Count == listed, TimeSpan.FromSeconds(60), "the uploaded subtitle to be listed");
        var files = (await jellyfin.GetAsync($"Items/{itemId}?userId={jellyfin.UserId}&Fields=MediaStreams"))!["MediaStreams"]!.AsArray()
            .Where(stream => (bool?)stream!["IsExternal"] == true).Select(stream => Path.GetFileName((string?)stream!["Path"]) ?? "?");
        Console.WriteLine($"ok - the subtitle is uploaded; external streams in order: {string.Join(", ", files)}");
    }

    /// <summary>Removes every external subtitle of the item through <c>DELETE /Videos/{id}/Subtitles/{index}</c>.</summary>
    private static async Task DeleteExternalSubtitlesAsync(Jellyfin jellyfin, string itemId)
    {
        // One at a time: a delete refreshes the item and renumbers the streams left.
        for (var left = await ExternalSubtitlesAsync(jellyfin, itemId); left.Count > 0; left = await ExternalSubtitlesAsync(jellyfin, itemId))
        {
            await jellyfin.SendAsync(HttpMethod.Delete, $"Videos/{itemId}/Subtitles/{left[0]}");
            var count = left.Count;
            await WaitUntilAsync(async () => (await ExternalSubtitlesAsync(jellyfin, itemId)).Count < count, TimeSpan.FromSeconds(60), "an external subtitle to go");
        }
    }

    private static async Task<List<int>> ExternalSubtitlesAsync(Jellyfin jellyfin, string itemId) =>
        (await jellyfin.GetAsync($"Items/{itemId}?userId={jellyfin.UserId}&Fields=MediaStreams"))!["MediaStreams"]!.AsArray()
            .Where(stream => (string?)stream!["Type"] == "Subtitle" && (bool?)stream["IsExternal"] == true).Select(stream => (int)stream!["Index"]!).ToList();

    private static FakeAnswer Times(long introStart, long introEnd, long creditsStart) => FakeAnswer.Times(
        $$"""{"tvdb_id":71656,"type":"tv","season":1,"episode":1,"intro":[{"start_ms":{{introStart}},"end_ms":{{introEnd}}}],"credits":[{"start_ms":{{creditsStart}},"end_ms":null}]}""");

    /// <summary>
    /// No TheIntroDB rows and no records for the three titles, through the product's own paths: a first scan remembers rows
    /// without a record as found, a change of kinds makes every found title due, TheIntroDB says it has nothing, the scan
    /// removes the rows, and Look Again Now forgets the answers.
    /// </summary>
    private static async Task CleanSlateAsync(Jellyfin jellyfin, FakeIntroDb fake, Items items)
    {
        fake.Override = FakeAnswer.NoSubmissions;
        await SetRefreshSecondsAsync(jellyfin, 1);
        await ScanAsync(jellyfin, fake);
        await PatchAsync(jellyfin, new JsonObject { ["enabled"] = true, ["preview"] = false });
        await PatchAsync(jellyfin, new JsonObject { ["preview"] = true });
        await Task.Delay(1500);
        await ScanAsync(jellyfin, fake);
        await jellyfin.SendAsync(HttpMethod.Post, "JellyfinMod/IntroDb/LookAgain");
        fake.Override = null;
        foreach (var item in new[] { items.Episode1, items.Episode2, items.Movie }) await ExpectSegmentsAsync(jellyfin, item, "", "Clean slate: no TheIntroDB rows");
    }

    private static Task SetRefreshSecondsAsync(Jellyfin jellyfin, int seconds) =>
        jellyfin.ConfigureAsync(ModPluginId, config => config["IntroDbTestRefreshSeconds"] = seconds);

    /// <summary>Saves a change against the current revision, as the settings page does.</summary>
    private static async Task<JsonObject> PatchAsync(Jellyfin jellyfin, JsonObject change)
    {
        change["revision"] = (int?)(await jellyfin.GetAsync("JellyfinMod/Settings/IntroDb"))!["revision"];
        return (await jellyfin.SendAsync(HttpMethod.Patch, "JellyfinMod/Settings/IntroDb", change))!.AsObject();
    }

    /// <summary>Runs Jellyfin's own Media Segment Scan to the end and returns the lookups TheIntroDB saw meanwhile.</summary>
    private static async Task<List<FakeCall>> ScanAsync(Jellyfin jellyfin, FakeIntroDb fake)
    {
        var before = fake.Calls.Count;
        await jellyfin.RunTaskAsync("TaskExtractMediaSegments");
        return fake.Calls.Skip(before).ToList();
    }

    private static async Task ExpectSegmentsAsync(Jellyfin jellyfin, string itemId, string expected, string message)
    {
        var segments = (await jellyfin.GetAsync($"MediaSegments/{itemId}"))!["Items"]!.AsArray()
            .Select(segment => $"{(string?)segment!["Type"]} {(long)segment["StartTicks"]! / 10000}-{(long)segment["EndTicks"]! / 10000}").Order().ToArray();
        Assert(string.Join(", ", segments) == expected, message, segments);
    }

    private static string[] Targets(List<FakeCall> calls) => calls.Select(call => call.Target).ToArray();

    private static string Id(JsonNode? node) => ((string?)node ?? string.Empty).Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant();

    private static void InstallStandIn(string workspace, string folder)
    {
        InstallFixturePlugin(Path.Combine("StandIn", "TheIntroDbStandIn.csproj"), "TheIntroDbStandIn.dll", folder, """
            {"category":"General","changelog":"","description":"IntroDbIntegration stand-in","guid":"c9e41b95-63e4-45e2-9db6-b83df21ae5e7",
             "name":"TheIntroDB","overview":"IntroDbIntegration stand-in","owner":"JellyfinMod tests","targetAbi":"12.0.0.0",
             "timestamp":"2026-12-01T00:00:00.0000000Z","version":"99.0.0.0","status":"Active","autoUpdate":false,"assemblies":[]}
            """);
        _ = workspace;
    }

    /// <summary>Builds a fixture plugin project of the suite and installs it in the folder with the given manifest.</summary>
    private static void InstallFixturePlugin(string projectPath, string assembly, string folder, string meta)
    {
        var project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", projectPath));
        var output = Path.Combine(Path.GetTempPath(), "jfmod-introdb-fixture-" + Guid.NewGuid().ToString("N"));
        var dotnet = Environment.GetEnvironmentVariable("DOTNET") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "dotnet");
        using (var build = Process.Start(new ProcessStartInfo(dotnet, ["build", project, "-c", "Release", "-o", output, "--nologo", "-v", "q"])
            { RedirectStandardOutput = true, RedirectStandardError = true })!)
        {
            build.StandardOutput.ReadToEnd();
            build.WaitForExit();
            Assert(build.ExitCode == 0, $"The fixture plugin {Path.GetFileNameWithoutExtension(assembly)} builds");
        }

        Directory.CreateDirectory(folder);
        File.Copy(Path.Combine(output, assembly), Path.Combine(folder, assembly));
        File.WriteAllText(Path.Combine(folder, "meta.json"), meta);
        Directory.Delete(output, true);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan limit, string what)
    {
        var until = DateTime.UtcNow + limit;
        while (!await condition())
        {
            if (DateTime.UtcNow > until) throw new Exception($"FAIL: timed out waiting for {what}");
            await Task.Delay(1000);
        }
    }

    private static string FindWorkspace()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "envs", "pool.list"))) return folder.FullName;
        throw new InvalidOperationException("The workspace (with envs/pool.list) was not found above the suite");
    }

    public static void Assert(bool condition, string message, object? detail = null)
    {
        if (!condition && detail is not null) throw new Exception("FAIL: " + message + " :: " + JsonSerializer.Serialize(detail));
        if (!condition) throw new Exception("FAIL: " + message);
        Console.WriteLine("ok - " + message);
    }
}

/// <summary>The three titles of the local media set the suite works with.</summary>
internal sealed record Items(string Series, string Episode1, string Episode2, string Movie, long Episode1Runtime)
{
    public static async Task<Items> FindAsync(Jellyfin jellyfin)
    {
        var list = (await jellyfin.GetAsync($"Items?Recursive=true&IncludeItemTypes=Movie,Episode&Fields=ProviderIds&userId={jellyfin.UserId}"))!["Items"]!.AsArray();
        JsonNode Find(Func<JsonNode, bool> match, string what) => list.FirstOrDefault(item => match(item!)) ?? throw new Exception($"FAIL: {what} is not in the library");
        var e1 = Find(item => (string?)item["SeriesName"] == "Peep Show" && (int?)item["ParentIndexNumber"] == 1 && (int?)item["IndexNumber"] == 1 && (string?)item["LocationType"] == "FileSystem", "Peep Show S01E01");
        var e2 = Find(item => (string?)item["SeriesName"] == "Peep Show" && (int?)item["ParentIndexNumber"] == 1 && (int?)item["IndexNumber"] == 2 && (string?)item["LocationType"] == "FileSystem", "Peep Show S01E02");
        var movie = Find(item => (string?)item["ProviderIds"]?["Tmdb"] == "1266701", "Hack Your Health (TMDB 1266701)");
        return new Items((string)e1["SeriesId"]!, (string)e1["Id"]!, (string)e2["Id"]!, (string)movie["Id"]!, (long)e1["RunTimeTicks"]!);
    }
}

/// <summary>Jellyfin's HTTP API, signed in as <c>oleksii</c> with the empty password. The token is never printed.</summary>
internal sealed class Jellyfin(Uri address, string serverName) : IDisposable
{
    private readonly HttpClient _http = new() { BaseAddress = address, Timeout = TimeSpan.FromSeconds(120) };
    private readonly Dictionary<string, string> _tasks = [];
    private string _token = string.Empty;

    public string UserId { get; private set; } = string.Empty;

    public async Task SignInAsync()
    {
        var info = JsonNode.Parse(await _http.GetStringAsync("System/Info/Public"));
        Suite.Assert((string?)info!["ServerName"] == serverName, $"The server answering is {serverName}");
        using var request = new HttpRequestMessage(HttpMethod.Post, "Users/AuthenticateByName")
        {
            Content = new StringContent("""{"Username":"oleksii","Pw":""}""", Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("Authorization", Header(null));
        using var response = await _http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        _token = (string)body["AccessToken"]!;
        UserId = (string)body["User"]!["Id"]!;
    }

    private static string Header(string? token) =>
        $"MediaBrowser Client=\"IntroDbIntegration\", Device=\"suite\", DeviceId=\"jfmod-introdb-suite\", Version=\"1.0\"{(token is null ? "" : $", Token=\"{token}\"")}";

    public Task<JsonNode?> GetAsync(string path) => SendAsync(HttpMethod.Get, path);

    public async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.TryAddWithoutValidation("Authorization", Header(_token));
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new Exception($"FAIL: {method} {path.Split('?')[0]} answered {(int)response.StatusCode}: {text}");
        return text.Length == 0 ? null : JsonNode.Parse(text);
    }

    public async Task ConfigureAsync(string pluginId, Action<JsonObject> change)
    {
        var config = (await GetAsync($"Plugins/{pluginId}/Configuration"))!.AsObject();
        change(config);
        await SendAsync(HttpMethod.Post, $"Plugins/{pluginId}/Configuration", config);
    }

    public async Task<JsonObject> GetItemAsync(string id) => (await GetAsync($"Items/{id}?userId={UserId}"))!.AsObject();

    /// <summary>Changes an item as the metadata editor does: its full DTO back to <c>POST /Items/{id}</c>.</summary>
    public async Task UpdateItemAsync(string id, Action<JsonObject> change)
    {
        var item = await GetItemAsync(id);
        change(item);
        await SendAsync(HttpMethod.Post, $"Items/{id}", item);
    }

    public async Task RunTaskAsync(string key)
    {
        if (!_tasks.TryGetValue(key, out var id))
        {
            id = (string)(await GetAsync("ScheduledTasks"))!.AsArray().First(task => (string?)task!["Key"] == key)!["Id"]!;
            _tasks[key] = id;
        }

        var before = (string?)(await GetAsync($"ScheduledTasks/{id}"))!["LastExecutionResult"]?["EndTimeUtc"];
        await SendAsync(HttpMethod.Post, $"ScheduledTasks/Running/{id}");
        var until = DateTime.UtcNow.AddMinutes(3);
        while (true)
        {
            await Task.Delay(500);
            var task = await GetAsync($"ScheduledTasks/{id}");
            var end = (string?)task!["LastExecutionResult"]?["EndTimeUtc"];
            if ((string?)task["State"] == "Idle" && end != before)
            {
                Suite.Assert((string?)task["LastExecutionResult"]!["Status"] == "Completed", "Media Segment Scan completed");
                return;
            }

            if (DateTime.UtcNow > until) throw new Exception("FAIL: the Media Segment Scan did not finish within 3 minutes");
        }
    }

    /// <summary>Restarts the environment's container and waits until Jellyfin and JellyfinMod answer again.</summary>
    public async Task RestartAsync(string name)
    {
        Docker("restart", name);
        await WaitUpAsync();
    }

    /// <summary>Runs <c>docker restart|stop|start</c> on the environment's container.</summary>
    public static void Docker(string verb, string name)
    {
        using var docker = Process.Start(new ProcessStartInfo("docker", [verb, $"jellyfinmod-{name}"]) { RedirectStandardOutput = true })!;
        docker.StandardOutput.ReadToEnd();
        docker.WaitForExit();
        Suite.Assert(docker.ExitCode == 0, $"docker {verb} jellyfinmod-{name}");
    }

    /// <summary>The container's log lines since a moment.</summary>
    public static string[] Log(string name, DateTime since)
    {
        using var docker = Process.Start(new ProcessStartInfo("docker", ["logs", "--since", since.ToString("yyyy-MM-ddTHH:mm:ss'Z'"), $"jellyfinmod-{name}"])
            { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var errors = docker.StandardError.ReadToEndAsync();
        var text = docker.StandardOutput.ReadToEnd();
        docker.WaitForExit();
        return (text + errors.Result).Split('\n', StringSplitOptions.TrimEntries);
    }

    /// <summary>Waits until Jellyfin and JellyfinMod answer again.</summary>
    public async Task WaitUpAsync()
    {
        var until = DateTime.UtcNow.AddMinutes(3);
        while (true)
        {
            await Task.Delay(1000);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "JellyfinMod/Settings/IntroDb");
                request.Headers.TryAddWithoutValidation("Authorization", Header(_token));
                using var response = await _http.SendAsync(request);
                if (response.StatusCode == HttpStatusCode.OK) return;
            }
            catch (HttpRequestException)
            {
            }

            if (DateTime.UtcNow > until) throw new Exception("FAIL: Jellyfin did not come back within 3 minutes");
        }
    }

    public void Dispose() => _http.Dispose();
}

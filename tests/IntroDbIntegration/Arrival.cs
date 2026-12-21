using System.Diagnostics;
using System.Text.Json.Nodes;

/// <summary>
/// IntroDbIntegration's arrival run (idb.r2, <c>dotnet run -- arrival</c>): a real video file is dropped into the environment's
/// own Movies folder, as an import does, and Jellyfin scans it. TheIntroDB is asked only once Jellyfin has read the file's length, so
/// credits that run to the end are saved. Its TMDB id does not exist, so only the file's own reading can set the lookup off. The file
/// is deleted through Jellyfin at the end.
/// </summary>
internal static partial class Suite
{
    private const string ArrivalTitle = "JellyfinMod Arrival Fixture";
    private const string ArrivalTmdb = "9999999";

    public static async Task<int> ArrivalAsync()
    {
        var watch = Stopwatch.StartNew();
        if (Environment.GetEnvironmentVariable("INTRODB_ENV") is not { Length: > 0 } name)
        {
            Console.WriteLine("NOT RUN: IntroDbIntegration arrival needs INTRODB_ENV=<local environment>, leased to you, with Docker on this Mac");
            return 0;
        }

        var workspace = FindWorkspace();
        var port = File.ReadLines(Path.Combine(workspace, "envs", "pool.list")).Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .FirstOrDefault(parts => parts.Length == 2 && !parts[0].StartsWith('#') && parts[0] == name)?[1]
            ?? throw new InvalidOperationException($"{name} is not a local environment in envs/pool.list");
        if (ForbiddenPorts.Contains(port)) throw new InvalidOperationException("Refusing a Pi instance port");
        var movies = Path.Combine(workspace, "envs", "pool", name, "test-media", "movies");
        var folder = Path.Combine(movies, $"{ArrivalTitle} (2024) [tmdbid-{ArrivalTmdb}]");
        var video = Path.Combine(workspace, "envs", "pool", name, "test-media", "jellyfinmod-arrival.mkv");
        await using var fake = await FakeIntroDb.StartAsync();
        using var jellyfin = new Jellyfin(new Uri($"http://127.0.0.1:{port}/"), $"jellyfinmod-{name}");
        await jellyfin.SignInAsync();
        JsonObject? original = null;
        // The verdict comes after the cleanup (Astra review, finding 15): a run that could not clean up does not pass.
        // The fixture is this run's to delete only once it is known not to be there before (Astra re-review, P2 10): a run that
        // stops on that check leaves what it found.
        var ownsFixture = false;
        var fixtureCleaned = false;
        var settingsRestored = false;
        try
        {
            Assert(Directory.Exists(movies) && !Directory.Exists(folder) && !File.Exists(video) && (await ArrivalsAsync(jellyfin)).Count == 0,
                $"{name}'s own Movies folder is on this Mac and holds no fixture");
            ownsFixture = true;
            original = (await jellyfin.GetAsync($"Plugins/{ModPluginId}/Configuration"))!.AsObject();
            await jellyfin.ConfigureAsync(ModPluginId, config =>
            {
                config["IntroDbBaseUrl"] = $"http://host.docker.internal:{fake.Port}/v4";
                config["IntroDbEnabled"] = true;
                foreach (var kind in new[] { "IntroDbIntro", "IntroDbRecap", "IntroDbCredits", "IntroDbPreview" }) config[kind] = true;
                config["IntroDbApiKeyRef"] = null;
            });
            var target = $"tmdb_id={ArrivalTmdb}";
            fake.Answers[target] = FakeAnswer.Times($$"""{"tmdb_id":{{ArrivalTmdb}},"type":"movie","intro":[{"start_ms":10000,"end_ms":40000}],"credits":[{"start_ms":100000,"end_ms":null}]}""");

            // Two minutes of picture, made beside the library and moved in whole.
            using (var make = Process.Start(new ProcessStartInfo("docker", ["exec", $"jellyfinmod-{name}", "/usr/lib/jellyfin-ffmpeg/ffmpeg", "-v", "error", "-y",
                "-f", "lavfi", "-i", "testsrc=size=320x180:rate=5:duration=120", "-c:v", "libx264", "-preset", "ultrafast", "/test-media/jellyfinmod-arrival.mkv"]))!)
            {
                await make.WaitForExitAsync();
                Assert(make.ExitCode == 0 && File.Exists(video), "The two-minute video is made");
            }

            Directory.CreateDirectory(folder);
            File.Move(video, Path.Combine(folder, $"{ArrivalTitle} (2024).mkv"));
            await jellyfin.SendAsync(HttpMethod.Post, "Library/Refresh");
            await WaitUntilAsync(() => Task.FromResult(fake.CallsFor(target) > 0), TimeSpan.FromSeconds(120), "the arrival to be looked up");
            var item = (await ArrivalsAsync(jellyfin)).Single()!;
            var id = (string)item["Id"]!;
            await WaitUntilAsync(async () => (await jellyfin.GetAsync($"MediaSegments/{id}"))!["Items"]!.AsArray().Count > 0, TimeSpan.FromSeconds(30), "its skip times to be saved");
            var length = (long?)(await jellyfin.GetItemAsync(id))["RunTimeTicks"] / 10000;
            var calls = fake.Calls.Where(call => call.Target == target).ToList();
            Assert(calls.Count == 1 && calls[0].Query.GetValueOrDefault("duration_ms") == length.ToString(),
                "The arrival is asked once, with the length Jellyfin read from the file", calls);
            await ExpectSegmentsAsync(jellyfin, id, $"Intro 10000-40000, Outro 100000-{length}", "Its intro and its credits, which run to the end, are both saved");
        }
        finally
        {
            // The fixture and the settings are put back each on its own, so a failed removal still restores the settings.
            try
            {
                if (ownsFixture)
                {
                    File.Delete(video);
                    // Through Jellyfin, file and all: a library scan keeps the titles of a folder that has become empty.
                    foreach (var left in await ArrivalsAsync(jellyfin)) await jellyfin.SendAsync(HttpMethod.Delete, $"Items/{(string)left!["Id"]!}");
                    if (Directory.Exists(folder)) Directory.Delete(folder, true);
                    await WaitUntilAsync(async () => (await ArrivalsAsync(jellyfin)).Count == 0, TimeSpan.FromSeconds(60), "the fixture to leave the library");
                    Console.WriteLine("cleanup - the fixture has left the library");
                }

                fixtureCleaned = true;
            }
            catch (Exception error)
            {
                Console.WriteLine("cleanup FAILED (fixture): " + error.Message);
            }

            try
            {
                if (original is not null)
                {
                    original["IntroDbRevision"] = (int?)(await jellyfin.GetAsync("JellyfinMod/Settings/IntroDb"))!["revision"] + 1;
                    await jellyfin.SendAsync(HttpMethod.Post, $"Plugins/{ModPluginId}/Configuration", original);
                    Console.WriteLine("cleanup - settings restored");
                }

                settingsRestored = true;
            }
            catch (Exception error)
            {
                Console.WriteLine("cleanup FAILED (settings): " + error.Message);
            }
        }

        if (!fixtureCleaned || !settingsRestored)
        {
            Console.WriteLine("FAIL: IntroDbIntegration arrival — the checks passed but the cleanup did not");
            return 1;
        }

        Console.WriteLine($"PASS: IntroDbIntegration arrival — a new file is looked up once its length is known ({watch.Elapsed.TotalSeconds:F0}s)");
        return 0;
    }

    private static async Task<JsonArray> ArrivalsAsync(Jellyfin jellyfin) =>
        (await jellyfin.GetAsync($"Items?userId={jellyfin.UserId}&Recursive=true&IncludeItemTypes=Movie&SearchTerm={Uri.EscapeDataString(ArrivalTitle)}"))!["Items"]!.AsArray();
}

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

/// <summary>
/// IntroDbIntegration's other-provider run (IDB5, <c>dotnet run -- other-provider</c>): a second skip-time plugin beside TheIntroDB
/// gives an episode two intros, so JellyfinMod turns it off for Movies and Shows on a start, once, and says so. The second plugin
/// is a fixture built here (<c>OtherSegments/</c>, provider "JellyfinMod Test Segments"); the stock plugin is the suite's stand-in.
/// The environment is left as it was found: both libraries' options byte for byte, JellyfinMod's settings, no fixture plugin,
/// no fixture or TheIntroDB rows.
/// </summary>
internal static partial class Suite
{
    private const string OtherName = "JellyfinMod Test Segments";
    private const string OtherRows = "Intro 1000-9000";
    private const string StandInRows = "Intro 2000-7000";
    private const string OtherTitle = "Other Skip Times Turned Off";
    private const string OtherDetail = OtherName + " was turned off for Movies and Shows so episodes don't get two intros. Turn it back on in each library's settings.";

    public static async Task<int> OtherProviderAsync()
    {
        var watch = Stopwatch.StartNew();
        if (Environment.GetEnvironmentVariable("INTRODB_ENV") is not { Length: > 0 } name)
        {
            Console.WriteLine("NOT RUN: IntroDbIntegration other-provider needs INTRODB_ENV=<local environment>, leased to you, with Docker on this Mac");
            return 0;
        }

        var workspace = FindWorkspace();
        var port = File.ReadLines(Path.Combine(workspace, "envs", "pool.list")).Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .FirstOrDefault(parts => parts.Length == 2 && !parts[0].StartsWith('#') && parts[0] == name)?[1]
            ?? throw new InvalidOperationException($"{name} is not a local environment in envs/pool.list");
        if (ForbiddenPorts.Contains(port)) throw new InvalidOperationException("Refusing a Pi instance port");
        var pool = Path.Combine(workspace, "envs", "pool", name);
        var plugins = Path.Combine(pool, "config", "plugins");
        var standInFolder = Path.Combine(plugins, "TheIntroDB_99.0.0.0");
        var otherFolder = Path.Combine(plugins, "JellyfinMod Test Segments_1.0.0.0");
        var database = Path.Combine(pool, "config", "data", "jellyfin.db");
        var otherProvider = new Guid(MD5.HashData(Encoding.Unicode.GetBytes(OtherName.ToLowerInvariant()))).ToString("N");
        await using var fake = await FakeIntroDb.StartAsync();
        using var jellyfin = new Jellyfin(new Uri($"http://127.0.0.1:{port}/"), $"jellyfinmod-{name}");
        await jellyfin.SignInAsync();
        JsonObject? original = null;
        // The Movies and Shows libraries' options files, as found; restored byte for byte while Jellyfin is stopped.
        var optionFiles = new Dictionary<string, byte[]>();
        bool pointed = false, installed = false, stopped = false;
        try
        {
            Assert(!Directory.Exists(standInFolder) && !Directory.Exists(otherFolder), $"{name} holds no stand-in and no fixture plugin");
            var listed = await jellyfin.GetAsync("Plugins");
            Assert(listed!.AsArray().Any(plugin => Id(plugin!["Id"]) == ModPluginId && (string?)plugin["Status"] == "Active") &&
                listed.AsArray().All(plugin => Id(plugin!["Id"]) != StockPluginId),
                "JellyfinMod is active and no TheIntroDB plugin is installed (the run brings its own stand-in)");
            var libraries = await LibrariesAsync(jellyfin);
            Assert(libraries.Count >= 2 && libraries.All(library => !Disabled(library).Contains(OtherName)),
                "The environment has its Movies and Shows libraries, and none turns the fixture provider off yet",
                libraries.Select(library => $"{library["Name"]}: {string.Join(",", Disabled(library))}"));
            foreach (var library in libraries)
            {
                var file = Path.Combine(pool, "config", "root", "default", (string)library["Name"]!, "options.xml");
                Assert(File.Exists(file), $"{library["Name"]}'s options file is on this Mac");
                optionFiles[file] = File.ReadAllBytes(file);
            }

            var items = await Items.FindAsync(jellyfin);
            original = (await jellyfin.GetAsync($"Plugins/{ModPluginId}/Configuration"))!.AsObject();
            Assert(original["IntroDbOtherProvidersHandled"]!.AsArray().Count == 0, "JellyfinMod has turned no other provider off before", original["IntroDbOtherProvidersHandled"]);
            await jellyfin.ConfigureAsync(ModPluginId, config =>
            {
                config["IntroDbBaseUrl"] = $"http://host.docker.internal:{fake.Port}/v4";
                config["IntroDbEnabled"] = true;
                foreach (var kind in new[] { "IntroDbIntro", "IntroDbRecap", "IntroDbCredits", "IntroDbPreview" }) config[kind] = true;
                config["IntroDbApiKeyRef"] = null;
            });
            pointed = true;
            await CleanSlateAsync(jellyfin, fake, items);
            await SetRefreshSecondsAsync(jellyfin, 0);

            // A. With the stock plugin loaded JellyfinMod stands aside, so it leaves the other provider on: two intros.
            installed = true;
            InstallStandIn(workspace, standInFolder);
            InstallFixturePlugin(Path.Combine("OtherSegments", "OtherSegments.csproj"), "JellyfinModTestSegments.dll", otherFolder, """
                {"category":"General","changelog":"","description":"IntroDbIntegration fixture","guid":"5e0c1d2e-3f40-4a51-8b62-7c83d94ea5f6",
                 "name":"JellyfinMod Test Segments","overview":"IntroDbIntegration fixture","owner":"JellyfinMod tests","targetAbi":"12.0.0.0",
                 "timestamp":"2026-12-03T00:00:00.0000000Z","version":"1.0.0.0","status":"Active","autoUpdate":false,"assemblies":[]}
                """);
            await jellyfin.RestartAsync(name);
            Assert((string?)(await jellyfin.GetAsync("JellyfinMod/IntroDb/Status"))!["stock"] == "active", "With the stand-in loaded, the stock plugin reads active");
            await Task.Delay(5000);
            libraries = await LibrariesAsync(jellyfin);
            Assert(libraries.All(library => !Disabled(library).Contains(OtherName)), "While the stock plugin is loaded, JellyfinMod turns nothing off",
                libraries.Select(library => $"{library["Name"]}: {string.Join(",", Disabled(library))}"));
            await ScanAsync(jellyfin, fake);
            await ExpectSegmentsAsync(jellyfin, items.Episode2, $"{OtherRows}, {StandInRows}", "Both providers write an intro: the episode has two");
            await ExpectSegmentsAsync(jellyfin, items.Movie, $"{OtherRows}, {StandInRows}", "and so does the movie");

            // B. On the first start without the stock plugin, the other provider is turned off in both libraries, and said once.
            Jellyfin.Docker("stop", name);
            stopped = true;
            Directory.Delete(standInFolder, true);
            Jellyfin.Docker("start", name);
            stopped = false;
            await jellyfin.WaitUpAsync();
            Assert((string?)(await jellyfin.GetAsync("JellyfinMod/IntroDb/Status"))!["stock"] == "none", "The stock plugin is gone from the running server");
            await WaitUntilAsync(async () => (await LibrariesAsync(jellyfin)).All(library => Disabled(library).Contains(OtherName)), TimeSpan.FromSeconds(60),
                "the fixture provider to be turned off in every Movies and Shows library");
            libraries = await LibrariesAsync(jellyfin);
            Assert(libraries.Count >= 2 && libraries.All(library => Disabled(library).Contains(OtherName)), "JellyfinMod turned the other provider off in each Movies and Shows library, as Library › Edit does",
                libraries.Select(library => $"{library["Name"]}: {string.Join(",", Disabled(library))}"));
            await ExpectSegmentsAsync(jellyfin, items.Episode2, StandInRows, "/MediaSegments serves one intro: the other provider's is no longer returned");
            await ExpectSegmentsAsync(jellyfin, items.Movie, StandInRows, "and the movie's neither");
            var said = await OtherRowsAsync(jellyfin);
            Assert(said.Count == 1 && (string?)said[0]["detail"] == OtherDetail && (string?)said[0]["section"] == "introdb" &&
                Math.Abs((DateTime.UtcNow - ((DateTime?)said[0]["createdAt"])!.Value.ToUniversalTime()).TotalMinutes) < 10,
                "The notifications bar shows the administrator one System row, Other Skip Times Turned Off, naming the provider", said);
            var saidAt = (string?)said[0]["createdAt"];
            var handled = (await jellyfin.GetAsync($"Plugins/{ModPluginId}/Configuration"))!["IntroDbOtherProvidersHandled"]!.AsArray();
            Assert(handled.Count == 1 && (string?)handled[0] == OtherName, "JellyfinMod remembers the provider as handled", handled);

            // C. The administrator turns it back on in each library; after a restart it stays on, its rows were never deleted, and
            //    nothing is said again.
            foreach (var library in libraries)
            {
                var options = library["LibraryOptions"]!.DeepClone().AsObject();
                options["DisabledMediaSegmentProviders"] = new JsonArray(Disabled(library).Where(provider => provider != OtherName).Select(provider => (JsonNode)provider!).ToArray());
                await jellyfin.SendAsync(HttpMethod.Post, "Library/VirtualFolders/LibraryOptions",
                    new JsonObject { ["Id"] = (string?)library["ItemId"], ["LibraryOptions"] = options });
            }

            Jellyfin.Docker("stop", name);
            stopped = true;
            var kept = SqliteCount(database, $"SELECT COUNT(*) FROM MediaSegments WHERE SegmentProviderId = '{otherProvider}'");
            Assert(kept >= 2, "The other provider's rows are still in Jellyfin's database: turned off, never deleted", kept);
            Jellyfin.Docker("start", name);
            stopped = false;
            await jellyfin.WaitUpAsync();
            await Task.Delay(5000);
            libraries = await LibrariesAsync(jellyfin);
            Assert(libraries.All(library => !Disabled(library).Contains(OtherName)), "After a restart the provider the administrator turned back on stays on",
                libraries.Select(library => $"{library["Name"]}: {string.Join(",", Disabled(library))}"));
            await ExpectSegmentsAsync(jellyfin, items.Episode2, $"{OtherRows}, {StandInRows}", "and its kept rows are served again");
            said = await OtherRowsAsync(jellyfin);
            Assert(said.Count == 1 && (string?)said[0]["createdAt"] == saidAt, "and nothing is said again: still the one System row", said);

            Console.WriteLine($"PASS: IntroDbIntegration other-provider — left on while the stock plugin runs, turned off once in Movies and Shows with its rows kept, said once, stays on once turned back on ({watch.Elapsed.TotalSeconds:F0}s)");
            return 0;
        }
        finally
        {
            try
            {
                fake.Override = null;
                if (installed)
                {
                    if (!stopped) Jellyfin.Docker("stop", name);
                    stopped = true;
                    if (Directory.Exists(standInFolder)) Directory.Delete(standInFolder, true);
                    if (Directory.Exists(otherFolder)) Directory.Delete(otherFolder, true);
                    // The fixture's rows: Jellyfin no longer serves them without the plugin, but none may stay behind.
                    SqliteExec(database, $"DELETE FROM MediaSegments WHERE SegmentProviderId = '{otherProvider}';");
                    foreach (var (file, bytes) in optionFiles) File.WriteAllBytes(file, bytes);
                }

                if (stopped)
                {
                    Jellyfin.Docker("start", name);
                    await jellyfin.WaitUpAsync();
                }

                if (pointed) await CleanSlateAsync(jellyfin, fake, await Items.FindAsync(jellyfin));
                if (original is not null)
                {
                    original["IntroDbRevision"] = (int?)(await jellyfin.GetAsync("JellyfinMod/Settings/IntroDb"))!["revision"] + 1;
                    await jellyfin.SendAsync(HttpMethod.Post, $"Plugins/{ModPluginId}/Configuration", original);
                }

                var same = optionFiles.All(pair => File.ReadAllBytes(pair.Key).AsSpan().SequenceEqual(pair.Value));
                Console.WriteLine($"cleanup - undid what the run reached: fixture plugins {(installed ? "removed with their rows" : "never installed")}, library options {(optionFiles.Count == 0 ? "untouched" : same ? "restored byte for byte" : "NOT the same as before")}, TheIntroDB rows and records {(pointed ? "cleared" : "untouched")}, JellyfinMod settings {(original is not null ? "restored" : "untouched")}");
            }
            catch (Exception error)
            {
                Console.WriteLine("cleanup FAILED: " + error.Message);
            }
        }
    }

    /// <summary>The Movies and Shows libraries, with their options, as Library › Edit reads them.</summary>
    private static async Task<List<JsonNode>> LibrariesAsync(Jellyfin jellyfin) =>
        (await jellyfin.GetAsync("Library/VirtualFolders"))!.AsArray()
            .Where(library => (string?)library!["CollectionType"] is "movies" or "tvshows").Select(library => library!).ToList();

    private static string[] Disabled(JsonNode library) =>
        library["LibraryOptions"]?["DisabledMediaSegmentProviders"]?.AsArray().Select(provider => (string)provider!).ToArray() ?? [];

    private static async Task<List<JsonNode>> OtherRowsAsync(Jellyfin jellyfin) =>
        (await jellyfin.GetAsync("JellyfinMod/Notifications"))!["items"]!.AsArray()
            .Where(row => (string?)row!["type"] == "system" && (string?)row["title"] == OtherTitle).Select(row => row!).ToList();

    private static long SqliteCount(string database, string sql)
    {
        using var sqlite = Process.Start(new ProcessStartInfo("sqlite3", [database, sql]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var output = sqlite.StandardOutput.ReadToEnd();
        var error = sqlite.StandardError.ReadToEnd();
        sqlite.WaitForExit();
        Assert(sqlite.ExitCode == 0 && long.TryParse(output.Trim(), out _), "Jellyfin's database is read while Jellyfin is stopped", error);
        return long.Parse(output.Trim());
    }

    private static void SqliteExec(string database, string sql)
    {
        using var sqlite = Process.Start(new ProcessStartInfo("sqlite3", [database, sql]) { RedirectStandardError = true })!;
        var error = sqlite.StandardError.ReadToEnd();
        sqlite.WaitForExit();
        if (sqlite.ExitCode != 0) throw new Exception("sqlite3: " + error);
    }
}

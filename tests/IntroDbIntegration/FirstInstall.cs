using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;

/// <summary>
/// IntroDbIntegration's first-install run (IDB4, <c>dotnet run -- first-install</c>): JellyfinMod starts for the first time on a
/// Jellyfin 12.4 that already runs the real stock TheIntroDB plugin, with an API key in its settings and skip times it wrote.
/// The stock plugin is copied from the environment's <c>removed-plugins/</c>; its key is a fixture value made here and never
/// printed; its rows are written into <c>jellyfin.db</c> while the container is stopped, exactly as the plugin stores them.
/// Nothing is scanned while the real stock plugin is loaded, because it would ask the real TheIntroDB with the fixture key;
/// standing aside during a scan is step L of the main run. The environment is left as it was found.
/// </summary>
internal static partial class Suite
{
    /// <summary>The stock plugin's rows for Peep Show S01E02: an intro and credits.</summary>
    private const string StockRows = "Intro 5000-35000, Outro 1300000-1330000";

    private const string BorrowLine = "borrowed an API key from the TheIntroDB plugin";

    public static async Task<int> FirstInstallAsync()
    {
        var watch = Stopwatch.StartNew();
        if (Environment.GetEnvironmentVariable("INTRODB_ENV") is not { Length: > 0 } name)
        {
            Console.WriteLine("NOT RUN: IntroDbIntegration first-install needs INTRODB_ENV=<local environment>, leased to you, with Docker on this Mac");
            return 0;
        }

        var workspace = FindWorkspace();
        var port = File.ReadLines(Path.Combine(workspace, "envs", "pool.list")).Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .FirstOrDefault(parts => parts.Length == 2 && !parts[0].StartsWith('#') && parts[0] == name)?[1]
            ?? throw new InvalidOperationException($"{name} is not a local environment in envs/pool.list");
        if (ForbiddenPorts.Contains(port)) throw new InvalidOperationException("Refusing a Pi instance port");
        var pool = Path.Combine(workspace, "envs", "pool", name);
        var plugins = Path.Combine(pool, "config", "plugins");
        var stockSource = Directory.Exists(Path.Combine(pool, "removed-plugins"))
            ? Directory.GetDirectories(Path.Combine(pool, "removed-plugins"), "TheIntroDB_*").SingleOrDefault()
            : null;
        Assert(stockSource is not null && File.Exists(Path.Combine(stockSource, "TheIntroDB.dll")),
            $"The real stock TheIntroDB plugin is kept in {name}'s removed-plugins folder");
        var stockFolder = Path.Combine(plugins, Path.GetFileName(stockSource!));
        var stockXml = Path.Combine(plugins, "configurations", "TheIntroDB.xml");
        var stockXmlBefore = File.Exists(stockXml) ? File.ReadAllBytes(stockXml) : null;
        var database = Path.Combine(pool, "config", "data", "jellyfin.db");
        var logs = Path.Combine(pool, "config", "log");
        var key = "introdb-first-install-fixture-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        await using var fake = await FakeIntroDb.StartAsync();
        using var jellyfin = new Jellyfin(new Uri($"http://127.0.0.1:{port}/"), $"jellyfinmod-{name}");
        await jellyfin.SignInAsync();
        JsonObject? original = null;
        // What the run reached, so cleanup undoes only that: a failed precondition changes nothing.
        bool pointed = false, stopped = false, copied = false, xmlWritten = false;
        try
        {
            Assert(Directory.GetDirectories(plugins, "TheIntroDB*").Length == 0, $"{name} has no TheIntroDB plugin installed before the run");
            var listed = await jellyfin.GetAsync("Plugins");
            Assert(listed!.AsArray().Any(plugin => Id(plugin!["Id"]) == ModPluginId && (string?)plugin["Status"] == "Active"), "JellyfinMod is active");
            var items = await Items.FindAsync(jellyfin);
            original = (await jellyfin.GetAsync($"Plugins/{ModPluginId}/Configuration"))!.AsObject();
            await jellyfin.ConfigureAsync(ModPluginId, config =>
            {
                config["IntroDbBaseUrl"] = $"http://host.docker.internal:{fake.Port}/v4";
                config["IntroDbEnabled"] = true;
                foreach (var kind in new[] { "IntroDbIntro", "IntroDbRecap", "IntroDbCredits", "IntroDbPreview" }) config[kind] = true;
            });
            pointed = true;
            // The scan inside the clean slate also restarts the Media Segment Scan's 12-hour interval, so it cannot run while the
            // real stock plugin is loaded below.
            await CleanSlateAsync(jellyfin, fake, items);
            await SetRefreshSecondsAsync(jellyfin, 0);
            // JellyfinMod as on its first start: no key of its own and nothing borrowed (its configuration otherwise stays).
            await jellyfin.ConfigureAsync(ModPluginId, config =>
            {
                config["IntroDbApiKeyRef"] = null;
                config["IntroDbKeyBorrowedAt"] = null;
                config["IntroDbKeyBorrowedRef"] = null;
            });

            // Stage the server the stock plugin ran on, with Jellyfin stopped: its folder, its settings with a key, its rows.
            Jellyfin.Docker("stop", name);
            stopped = true;
            foreach (var file in new[] { "", "-wal", "-shm" }.Select(suffix => database + suffix).Where(File.Exists))
                File.Copy(file, Path.Combine(pool, Path.GetFileName(file) + ".introdb-first-install.bak"), true);
            copied = true;
            CopyFolder(stockSource!, stockFolder);
            xmlWritten = true;
            new XDocument(new XElement("PluginConfiguration",
                new XElement("ApiKey", key),
                new XElement("EnableIntro", true), new XElement("EnableRecap", true), new XElement("EnableCredits", true), new XElement("EnablePreview", true),
                new XElement("IgnoreMediaWithExistingSegments", true),
                // Nothing leaves this Mac for TheIntroDB from the real plugin: no usage events, no lookups on playback.
                new XElement("EnableAnonymousUsageReporting", false), new XElement("EnableOnDemandFetch", false))).Save(stockXml);
            var provider = new Guid(MD5.HashData(Encoding.Unicode.GetBytes("theintrodb"))).ToString("N");
            var item = Guid.Parse(items.Episode2).ToString("D").ToUpperInvariant();
            Sqlite(database, $"""
                INSERT INTO MediaSegments (Id, EndTicks, ItemId, SegmentProviderId, StartTicks, Type) VALUES
                ('{Guid.NewGuid().ToString("D").ToUpperInvariant()}', 350000000, '{item}', '{provider}', 50000000, 5),
                ('{Guid.NewGuid().ToString("D").ToUpperInvariant()}', 13300000000, '{item}', '{provider}', 13000000000, 4);
                """);
            var borrowsBefore = CountInLogs(logs, BorrowLine);
            Jellyfin.Docker("start", name);
            stopped = false;
            await jellyfin.WaitUpAsync();

            // a. The key is borrowed on the first start, stored write-only, and the log says so without it.
            var settings = (await jellyfin.GetAsync("JellyfinMod/Settings/IntroDb"))!;
            var borrowedAt = (DateTime?)settings["keyBorrowedAt"];
            Assert((bool?)settings["apiKeyConfigured"] == true && (string?)settings["keyBorrowedFrom"] == "TheIntroDB plugin" &&
                borrowedAt is { } at && Math.Abs((DateTime.UtcNow - at.ToUniversalTime()).TotalMinutes) < 10 && !settings.ToJsonString().Contains(key, StringComparison.Ordinal),
                "On its first start JellyfinMod borrowed the stock plugin's key: Settings says from where and when, never the key", Redact(settings, key));
            Assert(CountInLogs(logs, BorrowLine) - borrowsBefore == 1 && CountInLogs(logs, key) == 0,
                "Jellyfin's log has one line saying the key was borrowed, and the key itself nowhere");
            var announced = await BorrowRowsAsync(jellyfin);
            Assert(announced.Count == 1 && (string?)announced[0]["detail"] == "JellyfinMod is using the API key from the TheIntroDB plugin. Change it in Settings › TheIntroDB." &&
                (string?)announced[0]["section"] == "introdb" &&
                Math.Abs((DateTime.UtcNow - ((DateTime?)announced[0]["createdAt"])!.Value.ToUniversalTime()).TotalMinutes) < 10 && !announced[0].ToJsonString().Contains(key, StringComparison.Ordinal),
                "The notifications bar shows the administrator one System row, TheIntroDB Key Borrowed, opening Settings › TheIntroDB", announced);
            var announcedAt = (string?)announced[0]["createdAt"];

            // b. The stock plugin stays on and JellyfinMod stands aside; c. its rows are served unchanged.
            listed = await jellyfin.GetAsync("Plugins");
            Assert(listed!.AsArray().Any(plugin => Id(plugin!["Id"]) == StockPluginId && (string?)plugin["Status"] == "Active"),
                "The real stock plugin is loaded and active", listed.AsArray().Select(plugin => $"{plugin!["Name"]} {plugin["Version"]} {plugin["Status"]}"));
            var status = await jellyfin.GetAsync("JellyfinMod/IntroDb/Status");
            Assert((string?)status!["stock"] == "active", "Settings › TheIntroDB reads the stock plugin as on (its band offers Turn Off)", status);
            await ExpectSegmentsAsync(jellyfin, items.Episode2, StockRows, "/MediaSegments serves the stock plugin's rows");

            status = await jellyfin.SendAsync(HttpMethod.Post, "JellyfinMod/IntroDb/StockPlugin");
            Assert((string?)status!["stock"] == "turned_off", "Turn Off disables the stock plugin until Jellyfin restarts", status);
            await jellyfin.RestartAsync(name);
            listed = await jellyfin.GetAsync("Plugins");
            Assert(listed!.AsArray().Any(plugin => Id(plugin!["Id"]) == StockPluginId && (string?)plugin["Status"] == "Disabled"),
                "After the restart the stock plugin is listed as disabled", listed.AsArray().Select(plugin => $"{plugin!["Name"]} {plugin["Status"]}"));
            status = await jellyfin.GetAsync("JellyfinMod/IntroDb/Status");
            Assert((string?)status!["stock"] == "none", "and Settings › TheIntroDB no longer shows its band", status);
            await ExpectSegmentsAsync(jellyfin, items.Episode2, StockRows, "The same rows are served after Turn Off and the restart");

            // a, c. The takeover scan asks nothing for the title with rows, and asks the others with the borrowed key.
            fake.AcceptedKey = key;
            var calls = await ScanAsync(jellyfin, fake);
            Assert(calls.Count > 0 && calls.All(call => call.Target != Scripts.Episode2) && calls.All(call => call.KeyPrint == FakeIntroDb.Print(key)),
                "The first scan of JellyfinMod asks nothing for the title the stock plugin had times for, and sends the borrowed key with every lookup",
                calls.Select(call => $"{call.Target} key:{call.KeyPrint is not null}"));
            await ExpectSegmentsAsync(jellyfin, items.Episode2, StockRows, "The stock plugin's rows are unchanged after JellyfinMod's scan");
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.All(call => call.Target != Scripts.Episode2), "and the next scan does not ask for it either", Targets(calls));

            // d. A second start does not borrow again; clearing the key does not bring it back.
            await jellyfin.RestartAsync(name);
            settings = (await jellyfin.GetAsync("JellyfinMod/Settings/IntroDb"))!;
            Assert((DateTime?)settings["keyBorrowedAt"] == borrowedAt && CountInLogs(logs, BorrowLine) - borrowsBefore == 1,
                "A second start borrows nothing: the same borrow time, no new log line", Redact(settings, key));
            announced = await BorrowRowsAsync(jellyfin);
            Assert(announced.Count == 1 && (string?)announced[0]["createdAt"] == announcedAt,
                "and announces nothing again: still the one System row, from the first start", announced);
            settings = await PatchAsync(jellyfin, new JsonObject { ["apiKey"] = new JsonObject { ["action"] = "clear" } });
            Assert((bool?)settings["apiKeyConfigured"] == false && settings["keyBorrowedFrom"] is null && settings["keyBorrowedAt"] is null,
                "Clearing the key removes it and the borrowed note", settings);
            await jellyfin.RestartAsync(name);
            settings = (await jellyfin.GetAsync("JellyfinMod/Settings/IntroDb"))!;
            Assert((bool?)settings["apiKeyConfigured"] == false && settings["keyBorrowedAt"] is null && CountInLogs(logs, BorrowLine) - borrowsBefore == 1,
                "After a restart the cleared key stays cleared: nothing is borrowed again", settings);
            fake.AcceptedKey = null;
            await SetRefreshSecondsAsync(jellyfin, 1);
            await PatchAsync(jellyfin, new JsonObject { ["preview"] = false });
            await PatchAsync(jellyfin, new JsonObject { ["preview"] = true });
            await Task.Delay(1500);
            fake.Answers[Scripts.Episode2] = FakeAnswer.Times(
                """{"tvdb_id":71656,"type":"tv","season":1,"episode":2,"intro":[{"start_ms":5000,"end_ms":35000}],"credits":[{"start_ms":1300000,"end_ms":1330000}]}""");
            calls = await ScanAsync(jellyfin, fake);
            Assert(calls.Count > 0 && calls.All(call => call.KeyPrint is null), "Lookups go without a key now", Targets(calls));
            fake.Answers.TryRemove(Scripts.Episode2, out _);

            Console.WriteLine($"PASS: IntroDbIntegration first-install — key borrowed once, stock plugin stood aside and turned off, its rows kept with no lookups, no borrowing again ({watch.Elapsed.TotalSeconds:F0}s)");
            return 0;
        }
        finally
        {
            try
            {
                fake.Override = null;
                fake.AcceptedKey = null;
                if (copied && Directory.Exists(stockFolder))
                {
                    Jellyfin.Docker("stop", name);
                    stopped = true;
                    Directory.Delete(stockFolder, true);
                }

                if (xmlWritten && stockXmlBefore is not null) File.WriteAllBytes(stockXml, stockXmlBefore);
                else if (xmlWritten && File.Exists(stockXml)) File.Delete(stockXml);
                if (stopped)
                {
                    Jellyfin.Docker("start", name);
                    await jellyfin.WaitUpAsync();
                }

                // Rows and records are cleared only through the stand-in; settings are restored only when they were read.
                if (pointed) await CleanSlateAsync(jellyfin, fake, await Items.FindAsync(jellyfin));
                if (original is not null)
                {
                    original["IntroDbRevision"] = (int?)(await jellyfin.GetAsync("JellyfinMod/Settings/IntroDb"))!["revision"] + 1;
                    await jellyfin.SendAsync(HttpMethod.Post, $"Plugins/{ModPluginId}/Configuration", original);
                }

                // The safety copy of jellyfin.db is only for a cleanup that fails; a clean one leaves nothing behind.
                foreach (var copy in Directory.GetFiles(pool, "jellyfin.db*.introdb-first-install.bak")) File.Delete(copy);
                Console.WriteLine($"cleanup - undid what the run reached: stock plugin copy {(copied ? "removed" : "never made")}, TheIntroDB rows and records {(pointed ? "cleared" : "untouched")}, JellyfinMod settings {(original is not null ? "restored" : "untouched")}");
            }
            catch (Exception error)
            {
                Console.WriteLine("cleanup FAILED: " + error.Message);
            }
        }
    }

    /// <summary>The notifications bar's System rows about the borrowed key, as the bar reads them for the signed-in user.</summary>
    private static async Task<List<JsonNode>> BorrowRowsAsync(Jellyfin jellyfin) =>
        (await jellyfin.GetAsync("JellyfinMod/Notifications"))!["items"]!.AsArray()
            .Where(row => (string?)row!["type"] == "system" && (string?)row["title"] == "TheIntroDB Key Borrowed").Select(row => row!).ToList();

    /// <summary>
    /// Copies the stock plugin's folder with its automatic update off: Jellyfin's Update Plugins task runs at every start and
    /// would otherwise download the newest release from the plugin repository mid-run.
    /// </summary>
    private static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        var meta = Path.Combine(to, "meta.json");
        var manifest = JsonNode.Parse(File.ReadAllText(meta))!.AsObject();
        manifest["autoUpdate"] = false;
        manifest["status"] = "Active";
        File.WriteAllText(meta, manifest.ToJsonString());
    }

    private static void Sqlite(string database, string sql)
    {
        using var sqlite = Process.Start(new ProcessStartInfo("sqlite3", [database, sql]) { RedirectStandardError = true })!;
        var error = sqlite.StandardError.ReadToEnd();
        sqlite.WaitForExit();
        Assert(sqlite.ExitCode == 0, "The stock plugin's rows are written while Jellyfin is stopped", error);
    }

    /// <summary>Lines containing the text across Jellyfin's logs (the text itself is never printed).</summary>
    private static int CountInLogs(string logs, string text) =>
        Directory.GetFiles(logs, "*.log").Sum(file =>
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var count = 0;
            while (reader.ReadLine() is { } line) if (line.Contains(text, StringComparison.Ordinal)) count++;
            return count;
        });

    private static string Redact(JsonNode node, string key) => node.ToJsonString().Replace(key, "[key]", StringComparison.Ordinal);
}

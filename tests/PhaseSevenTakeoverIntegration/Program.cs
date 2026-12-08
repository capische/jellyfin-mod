using System.Diagnostics;
using System.Text.Json;
using JellyfinMod.Data;
using JellyfinMod.Services.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

if (args.Length == 4 && args[0] == "--crash-after-swap")
{
    var childStore = new WebBundleStore(args[1], Path.GetDirectoryName(args[2])!, NullLogger<WebBundleStore>.Instance);
    await childStore.InstallAsync(7, CancellationToken.None);
    var child = new WebRootTakeover(args[3], childStore, new ExitAfterSwapLogger());
    await child.ReconcileAsync(true, Path.Combine(args[3], "web"), "startup", default);
    throw new Exception("Expected process termination after the live swap");
}

var package = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(AppContext.BaseDirectory, "jellyfinmod-web.zip");
var root = Path.Combine(Path.GetTempPath(), "jfmod-takeover-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var store = new WebBundleStore(Path.Combine(root, "bundles"), Path.GetDirectoryName(package)!, NullLogger<WebBundleStore>.Instance);
    await store.InstallAsync(7, CancellationToken.None);
    Check(store.Current is not null, "packaged web bundle installed");

    // ---- At most three bundles on disk (§4.5): four earlier bundles within their grace period, then a restart.
    var bundlesRoot = Path.Combine(root, "bundles", "web");
    var earlier = new Dictionary<string, DateTime>();
    for (var index = 1; index <= 4; index++)
    {
        var id = $"00000000000{index}";
        Directory.CreateDirectory(Path.Combine(bundlesRoot, id));
        File.WriteAllText(Path.Combine(bundlesRoot, id, "jellyfinmod.html"), "earlier bundle");
        earlier[id] = DateTime.UtcNow.AddHours(-index);
    }
    earlier[store.Current!.BundleId] = DateTime.UtcNow.AddHours(-5);
    File.WriteAllText(Path.Combine(bundlesRoot, "retained.json"), JsonSerializer.Serialize(earlier));
    var restartedStore = new WebBundleStore(Path.Combine(root, "bundles"), Path.GetDirectoryName(package)!, NullLogger<WebBundleStore>.Instance);
    await restartedStore.InstallAsync(14, CancellationToken.None);
    Check(restartedStore.RetainedBundleIds.SequenceEqual([store.Current.BundleId, "000000000001", "000000000002"]),
        "three bundles retained: the current one and the two most recent (" + string.Join(",", restartedStore.RetainedBundleIds) + ")");
    Check(!Directory.Exists(Path.Combine(bundlesRoot, "000000000003")) && !Directory.Exists(Path.Combine(bundlesRoot, "000000000004")) &&
        Directory.Exists(Path.Combine(bundlesRoot, "000000000002")), "older bundles are pruned from disk at once, inside their grace period");

    // ---- Whole-review chunk 3c, P2 4: bundle 9 was current for 20 days without a restart (its record is its last start),
    // then the packaged bundle replaces it. Bundle 9's grace starts now, so it stays; bundle 1, superseded 30 days ago, goes.
    Directory.CreateDirectory(Path.Combine(bundlesRoot, "000000000009"));
    File.WriteAllText(Path.Combine(bundlesRoot, "000000000009", "jellyfinmod.html"), "long-running bundle");
    File.WriteAllText(Path.Combine(bundlesRoot, "retained.json"), JsonSerializer.Serialize(new Dictionary<string, DateTime>
    {
        ["000000000009"] = DateTime.UtcNow.AddDays(-20), ["000000000001"] = DateTime.UtcNow.AddDays(-30)
    }));
    File.WriteAllText(Path.Combine(bundlesRoot, "current-bundle"), "000000000009");
    var upgradedStore = new WebBundleStore(Path.Combine(root, "bundles"), Path.GetDirectoryName(package)!, NullLogger<WebBundleStore>.Instance);
    await upgradedStore.InstallAsync(14, CancellationToken.None);
    Check(Directory.Exists(Path.Combine(bundlesRoot, "000000000009")) && upgradedStore.RetainedBundleIds.Contains("000000000009") &&
        !Directory.Exists(Path.Combine(bundlesRoot, "000000000001")),
        "a bundle replaced after a long run keeps its grace from the replacement (whole-review c3cf4): " +
        string.Join(",", upgradedStore.RetainedBundleIds));

    // ---- Codex round 2 P2: the upgrade from bundle 8 to bundle 6 twenty days ago gave both the same time. Bundle 6 has been
    // current since; the packaged bundle now replaces it. Bundle 6 keeps its grace from now and bundle 8 goes, whatever
    // order the record lists them in.
    foreach (var id in new[] { "000000000006", "000000000008" })
    {
        Directory.CreateDirectory(Path.Combine(bundlesRoot, id));
        File.WriteAllText(Path.Combine(bundlesRoot, id, "jellyfinmod.html"), "bundle " + id);
    }

    var tied = DateTime.UtcNow.AddDays(-20);
    File.WriteAllText(Path.Combine(bundlesRoot, "retained.json"), JsonSerializer.Serialize(new Dictionary<string, DateTime>
    {
        ["000000000008"] = tied, ["000000000006"] = tied
    }));
    File.WriteAllText(Path.Combine(bundlesRoot, "current-bundle"), "000000000006");
    var secondUpgrade = new WebBundleStore(Path.Combine(root, "bundles"), Path.GetDirectoryName(package)!, NullLogger<WebBundleStore>.Instance);
    await secondUpgrade.InstallAsync(14, CancellationToken.None);
    Check(Directory.Exists(Path.Combine(bundlesRoot, "000000000006")) && !Directory.Exists(Path.Combine(bundlesRoot, "000000000008")),
        "a second upgrade keeps the bundle that was current, not one that shared its time (Codex round 2 P2): " +
        string.Join(",", secondUpgrade.RetainedBundleIds));

    // ---- Prod safety review 2, finding 7: an altered or wrongly restored retained.json can name anything. A key that climbs out
    // of the bundle root, and a bundle id that is a link to a folder elsewhere, are both long expired; neither is deleted or
    // followed, and neither is advertised.
    var outside = Path.Combine(root, "victim");
    var linked = Path.Combine(root, "victim-linked");
    foreach (var folder in new[] { outside, linked })
    {
        Directory.CreateDirectory(Path.Combine(folder, "config"));
        File.WriteAllText(Path.Combine(folder, "config", "jellyfin.db"), "must survive");
    }

    Directory.CreateSymbolicLink(Path.Combine(bundlesRoot, "00000000000a"), linked);
    File.WriteAllText(Path.Combine(bundlesRoot, "retained.json"), JsonSerializer.Serialize(new Dictionary<string, DateTime>
    {
        ["../../victim"] = DateTime.UtcNow.AddDays(-90), ["00000000000a"] = DateTime.UtcNow.AddDays(-90),
        [store.Current!.BundleId] = DateTime.UtcNow.AddDays(-1)
    }));
    var tampered = new WebBundleStore(Path.Combine(root, "bundles"), Path.GetDirectoryName(package)!, NullLogger<WebBundleStore>.Instance);
    await tampered.InstallAsync(14, CancellationToken.None);
    Check(File.Exists(Path.Combine(outside, "config", "jellyfin.db")) && File.Exists(Path.Combine(linked, "config", "jellyfin.db")) &&
        new DirectoryInfo(Path.Combine(bundlesRoot, "00000000000a")).LinkTarget is not null,
        "a retained record naming a folder outside the bundle root, or a link, deletes nothing (prod safety 7)");
    Check(tampered.RetainedBundleIds.SequenceEqual([store.Current.BundleId]) &&
        !File.ReadAllText(Path.Combine(bundlesRoot, "retained.json")).Contains("victim", StringComparison.Ordinal),
        "unsafe retained entries are neither kept nor advertised (prod safety 7): " + string.Join(",", tampered.RetainedBundleIds));
    File.Delete(Path.Combine(bundlesRoot, "00000000000a"));

    (WebRootTakeover Engine, string Index, string Stock) Scenario(string name, string prefix = "")
    {
        var web = Path.Combine(root, name, "web");
        Directory.CreateDirectory(web);
        var index = Path.Combine(web, "index.html");
        var stock = "<!doctype html><html><head></head><body>stock login and Dashboard</body></html>";
        File.WriteAllText(index, stock);
        var engine = new WebRootTakeover(Path.Combine(root, name, "data"), store, NullLogger<WebRootTakeover>.Instance, prefix);
        return (engine, index, stock);
    }

    var normal = Scenario("normal");
    Check((await normal.Engine.ReconcileAsync(true, Path.GetDirectoryName(normal.Index), "startup", default)).Status == "patched", "normal patch");
    var rendered = File.ReadAllText(normal.Index);
    Check(rendered.Contains($"/web-mod/{store.Current!.BundleId}/", StringComparison.Ordinal), "empty base URL asset root");
    Check(rendered.Contains("function redirectToStock()", StringComparison.Ordinal), "fallback script installed");
    Check((await normal.Engine.ReconcileAsync(false, Path.GetDirectoryName(normal.Index), "setting", default)).Status == "stock", "normal restore");
    Check(File.ReadAllText(normal.Index) == normal.Stock, "normal original bytes restored");

    var prefixed = Scenario("prefixed", "/jellyfin/");
    Check((await prefixed.Engine.ReconcileAsync(true, Path.GetDirectoryName(prefixed.Index), "startup", default)).Status == "patched", "prefixed patch");
    Check(File.ReadAllText(prefixed.Index).Contains($"/jellyfin/web-mod/{store.Current.BundleId}/", StringComparison.Ordinal), "prefixed assets");
    var movedPrefix = new WebRootTakeover(Path.Combine(root, "prefixed", "data"), store, NullLogger<WebRootTakeover>.Instance, "/media");
    Check((await movedPrefix.ReconcileAsync(true, Path.GetDirectoryName(prefixed.Index), "startup", default)).Status == "patched", "changed prefix re-renders");
    Check(File.ReadAllText(prefixed.Index).Contains($"/media/web-mod/{store.Current.BundleId}/", StringComparison.Ordinal), "changed prefix assets");
    Check((await prefixed.Engine.ReconcileAsync(false, Path.GetDirectoryName(prefixed.Index), "setting", default)).Status == "stock", "prefixed restore");
    Check(File.ReadAllText(prefixed.Index) == prefixed.Stock, "prefixed original bytes restored");

    var failedRecord = Scenario("state-failure");
    var stateDir = Path.Combine(root, "state-failure", "data", "web-root");
    Directory.CreateDirectory(stateDir);
    var stateTemp = Path.Combine(stateDir, "state.json.jellyfinmod-tmp");
    Directory.CreateDirectory(stateTemp);
    Check((await failedRecord.Engine.ReconcileAsync(true, Path.GetDirectoryName(failedRecord.Index), "startup", default)).Status == "inconsistent", "state write fails");
    Check(File.ReadAllText(failedRecord.Index) == failedRecord.Stock, "state write failure leaves live stock intact");
    Directory.Delete(stateTemp);
    var restarted = new WebRootTakeover(Path.Combine(root, "state-failure", "data"), store, NullLogger<WebRootTakeover>.Instance);
    Check((await restarted.ReconcileAsync(true, Path.GetDirectoryName(failedRecord.Index), "startup", default)).Status == "patched", "retry after state failure");
    Check((await restarted.ReconcileAsync(false, Path.GetDirectoryName(failedRecord.Index), "setting", default)).Status == "stock", "restore after state failure");
    Check(File.ReadAllText(failedRecord.Index) == failedRecord.Stock, "state failure original bytes restored");

    var failedIndex = Scenario("index-failure");
    var indexTemp = failedIndex.Index + ".jellyfinmod-tmp";
    Directory.CreateDirectory(indexTemp);
    Check((await failedIndex.Engine.ReconcileAsync(true, Path.GetDirectoryName(failedIndex.Index), "startup", default)).Status == "inconsistent", "index write fails after state save");
    Check(File.Exists(Path.Combine(root, "index-failure", "data", "web-root", "state.json")), "recovery record saved first");
    Check(File.ReadAllText(failedIndex.Index) == failedIndex.Stock, "index failure leaves stock live");
    Directory.Delete(indexTemp);
    restarted = new WebRootTakeover(Path.Combine(root, "index-failure", "data"), store, NullLogger<WebRootTakeover>.Instance);
    Check((await restarted.ReconcileAsync(true, Path.GetDirectoryName(failedIndex.Index), "startup", default)).Status == "patched", "restart after index failure");
    Check((await restarted.ReconcileAsync(false, Path.GetDirectoryName(failedIndex.Index), "setting", default)).Status == "stock", "restore after index failure");
    Check(File.ReadAllText(failedIndex.Index) == failedIndex.Stock, "index failure original bytes restored");

    var interrupted = Scenario("interrupted");
    var executable = Environment.ProcessPath!;
    var start = new ProcessStartInfo(executable) { UseShellExecute = false };
    if (Path.GetFileNameWithoutExtension(executable) == "dotnet")
        start.ArgumentList.Add(typeof(WebRootTakeover).Assembly.Location.Replace("JellyfinMod.dll", "PhaseSevenTakeoverIntegration.dll", StringComparison.Ordinal));
    start.ArgumentList.Add("--crash-after-swap");
    start.ArgumentList.Add(Path.Combine(root, "bundles"));
    start.ArgumentList.Add(package);
    start.ArgumentList.Add(Path.Combine(root, "interrupted", "data"));
    // The child uses its own disposable web directory, just as a restarted host would.
    Directory.CreateDirectory(Path.Combine(root, "interrupted", "data", "web"));
    File.Copy(interrupted.Index, Path.Combine(root, "interrupted", "data", "web", "index.html"));
    using (var process = Process.Start(start)!)
    {
        await process.WaitForExitAsync();
        Check(process.ExitCode == 71, "process exits immediately after live swap");
    }
    var childIndex = Path.Combine(root, "interrupted", "data", "web", "index.html");
    Check(WebDocumentRenderer.IsRendered(File.ReadAllText(childIndex)), "child had swapped live document");
    var afterCrash = new WebRootTakeover(Path.Combine(root, "interrupted", "data"), store, NullLogger<WebRootTakeover>.Instance);
    Check((await afterCrash.ReconcileAsync(true, Path.GetDirectoryName(childIndex), "startup", default)).Status == "patched", "restart after process death");
    Check((await afterCrash.ReconcileAsync(false, Path.GetDirectoryName(childIndex), "setting", default)).Status == "stock", "restore after process death");
    Check(File.ReadAllText(childIndex) == interrupted.Stock, "interrupted original bytes restored");

    // ---- History rows (REVIEW-2026-09-24 S4-R4): every patch and restore leaves exactly one row in a real, migrated
    //      SQLite database, with ids, hashes and who applied it, and never a path.
    var historyDb = Path.Combine(root, "history.db");
    await using (var database = new ModDbContext(historyDb))
        await database.Database.MigrateAsync();
    await using var services = new ServiceCollection().AddTransient(_ => new ModDbContext(historyDb)).BuildServiceProvider();
    var history = new TakeoverHistory(services.GetRequiredService<IServiceScopeFactory>());
    var recorded = Scenario("history");
    var historyWeb = Path.GetDirectoryName(recorded.Index)!;
    var historyData = Path.Combine(root, "history", "data");
    WebRootTakeover Engine() => new(historyData, store, NullLogger<WebRootTakeover>.Instance, "", history.RecordAsync);
    async Task<List<HistoryRecord>> Rows()
    {
        await using var database = new ModDbContext(historyDb);
        return await database.History.AsNoTracking().OrderBy(row => row.CreatedAt).ToListAsync();
    }

    string Field(HistoryRecord row, string name) =>
        JsonDocument.Parse(row.Data!).RootElement.TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";
    var engine = Engine();
    Check((await engine.ReconcileAsync(true, historyWeb, "startup", default)).PatchedBy == "automatic", "fresh install reports automatic");
    var rows = await Rows();
    Check(rows.Count == 1 && rows[0].EventType == "interface_patched" && Field(rows[0], "patchedBy") == "automatic" &&
        Field(rows[0], "bundleId") == store.Current!.BundleId && Field(rows[0], "stockSha256").Length == 64 &&
        Field(rows[0], "patchedSha256").Length == 64 && rows[0].EntryId == Guid.Empty, "fresh install writes one interface_patched row, automatic");
    Check((await Engine().ReconcileAsync(true, historyWeb, "startup", default)).Status == "patched" && (await Rows()).Count == 1,
        "a restart with nothing to change writes no row");
    await engine.ReconcileAsync(false, historyWeb, "setting", default);
    rows = await Rows();
    Check(rows.Count == 2 && rows[1].EventType == "interface_restored" && Field(rows[1], "restoredBy") == "setting" &&
        Field(rows[1], "stockSha256") == Field(rows[0], "stockSha256"), "takeover off writes one interface_restored row");
    Check((await engine.ReconcileAsync(true, historyWeb, "setting", default)).PatchedBy == "setting", "takeover on reports setting");
    rows = await Rows();
    Check(rows.Count == 3 && rows[2].EventType == "interface_patched" && Field(rows[2], "patchedBy") == "setting", "takeover on writes one row, setting");
    // A bundle change: the record names the bundle the page was rendered for; a different one is installed now.
    var statePath = Path.Combine(historyData, "web-root", "state.json");
    File.WriteAllText(statePath, File.ReadAllText(statePath).Replace(store.Current.BundleId, "0123456789ab", StringComparison.Ordinal));
    Check((await Engine().ReconcileAsync(true, historyWeb, "startup", default)).PatchedBy == "bundle", "a bundle change reports bundle");
    rows = await Rows();
    Check(rows.Count == 4 && Field(rows[3], "patchedBy") == "bundle" && Field(rows[3], "previousBundleId") == "0123456789ab" &&
        Field(rows[3], "bundleId") == store.Current.BundleId, "a bundle change writes one row naming both bundles");
    await Engine().ReconcileAsync(false, historyWeb, "restoreStock", default);
    rows = await Rows();
    Check(rows.Count == 5 && rows[4].EventType == "interface_restored" && Field(rows[4], "restoredBy") == "restoreStock" &&
        File.ReadAllText(recorded.Index) == recorded.Stock, "Restore stock now writes one row and restores the original bytes");
    Check(rows.All(row => !row.Data!.Contains(root, StringComparison.Ordinal) && !row.Summary.Contains(root, StringComparison.Ordinal)),
        "no history row carries a path");
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

    // ---- Prod safety review 2, finding 10: another plugin (or an administrator) edits the patched index.html. A restart keeps
    // the edit, archives it once, and does not replace the document until an administrator restores the stock page.
    var edited = Scenario("edited");
    var editedWeb = Path.GetDirectoryName(edited.Index)!;
    var editedState = Path.Combine(root, "edited", "data", "web-root");
    Check((await edited.Engine.ReconcileAsync(true, editedWeb, "startup", default)).Status == "patched", "edited: first patch");
    var foreign = File.ReadAllText(edited.Index).Replace("</head>", "<script src=\"/other-plugin.js\"></script></head>", StringComparison.Ordinal);
    File.WriteAllText(edited.Index, foreign);
    WebRootTakeover EditedEngine() => new(Path.Combine(root, "edited", "data"), store, NullLogger<WebRootTakeover>.Instance);
    var afterEdit = await EditedEngine().ReconcileAsync(true, editedWeb, "startup", default);
    string[] Archives() => Directory.GetFiles(editedState, "index.html.modified-*");
    Check(afterEdit.Status == "inconsistent" && afterEdit.Blocker == "patched_file_modified" && File.ReadAllText(edited.Index) == foreign,
        "a restart keeps another writer's edit to the patched index.html and reports it (prod safety 10): " + afterEdit.Status);
    Check(Archives().Length == 1 && File.ReadAllText(Archives()[0]) == foreign, "the edited document is archived (prod safety 10)");
    Check((await EditedEngine().ReconcileAsync(true, editedWeb, "startup", default)).Status == "inconsistent" &&
        File.ReadAllText(edited.Index) == foreign && Archives().Length == 1, "a second restart still keeps it and archives it once");
    // Prod safety fixes review, P2 8: the kept page loads the bundle it was patched with. An upgrade installs a newer bundle and
    // prunes, but never the bundle the takeover's record names, however long ago it was superseded. Codex round 3, P2 6: nor the
    // bundle the live page itself loads when that is another (an update interrupted after its record, then the page kept).
    var editedRecordFile = Path.Combine(editedState, "state.json");
    var keptRecord = JsonSerializer.Deserialize<TakeoverRecord>(File.ReadAllText(editedRecordFile))!;
    foreach (var id in new[] { "00000000000b", "00000000000c" })
    {
        Directory.CreateDirectory(Path.Combine(bundlesRoot, id));
        File.WriteAllText(Path.Combine(bundlesRoot, id, "jellyfinmod.html"), "bundle the kept page loads");
    }

    File.WriteAllText(Path.Combine(bundlesRoot, "retained.json"), JsonSerializer.Serialize(new Dictionary<string, DateTime>
    {
        ["00000000000b"] = DateTime.UtcNow.AddDays(-90), ["00000000000c"] = DateTime.UtcNow.AddDays(-90),
        [store.Current!.BundleId] = DateTime.UtcNow.AddDays(-1)
    }));
    File.WriteAllText(editedRecordFile, JsonSerializer.Serialize(keptRecord with { BundleId = "00000000000b" }));
    Check(foreign.Contains($"/web-mod/{store.Current.BundleId}/", StringComparison.Ordinal), "the kept page loads a bundle by its URL");
    File.WriteAllText(edited.Index, foreign.Replace($"/web-mod/{store.Current.BundleId}/", "/web-mod/00000000000c/", StringComparison.Ordinal));
    var keepingStore = new WebBundleStore(Path.Combine(root, "bundles"), Path.GetDirectoryName(package)!, NullLogger<WebBundleStore>.Instance);
    await keepingStore.InstallAsync(14, CancellationToken.None, EditedEngine().KeptBundleIds(editedWeb));
    Check(Directory.Exists(Path.Combine(bundlesRoot, "00000000000b")) && keepingStore.RetainedBundleIds.Contains("00000000000b"),
        "the bundle a kept page's record names is never pruned (prod safety fixes P2 8): " + string.Join(",", keepingStore.RetainedBundleIds));
    Check(Directory.Exists(Path.Combine(bundlesRoot, "00000000000c")) && keepingStore.RetainedBundleIds.Contains("00000000000c"),
        "the bundle the live page loads is never pruned, though the record names another (Codex round 3, P2 6): " +
        string.Join(",", keepingStore.RetainedBundleIds));
    var pruningStore = new WebBundleStore(Path.Combine(root, "bundles"), Path.GetDirectoryName(package)!, NullLogger<WebBundleStore>.Instance);
    await pruningStore.InstallAsync(14, CancellationToken.None);
    Check(!Directory.Exists(Path.Combine(bundlesRoot, "00000000000b")) && !Directory.Exists(Path.Combine(bundlesRoot, "00000000000c")),
        "control: with no page or record naming them, the expired bundles are pruned");
    File.WriteAllText(edited.Index, foreign);
    File.WriteAllText(editedRecordFile, JsonSerializer.Serialize(keptRecord));
    Check((await EditedEngine().ReconcileAsync(false, editedWeb, "restoreStock", default)).Status == "stock" &&
        File.ReadAllText(edited.Index) == edited.Stock && Archives().Length == 1, "Restore stock now restores the original bytes, the edit stays archived");
    Check((await EditedEngine().ReconcileAsync(true, editedWeb, "setting", default)).Status == "patched", "turning the takeover on patches again");

    // The plugin's own document from before an interrupted re-render (the record names the new document, the rename never
    // happened) is not someone else's edit: it is re-rendered, and nothing is archived.
    var editedRecordPath = Path.Combine(editedState, "state.json");
    var liveHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(File.ReadAllText(edited.Index))));
    var interruptedRecord = JsonSerializer.Deserialize<TakeoverRecord>(File.ReadAllText(editedRecordPath))! with
    {
        PatchedSha256 = new string('a', 64), PreviousPatchedSha256 = liveHash, BundleId = "0123456789ab"
    };
    File.WriteAllText(editedRecordPath, JsonSerializer.Serialize(interruptedRecord));
    var resumed = await EditedEngine().ReconcileAsync(true, editedWeb, "startup", default);
    Check(resumed.Status == "patched" && resumed.BundleId == store.Current!.BundleId && Archives().Length == 1,
        "the plugin's own document left by an interrupted re-render is re-rendered, not archived: " + resumed.Status);

    // ---- Prod safety review 2, finding 9: the uninstall puts the host's own index.html back from the verified pristine copy;
    // without a pristine copy it writes nothing and leaves the stock copy beside the page.
    var removed = Scenario("uninstall");
    var removedWeb = Path.GetDirectoryName(removed.Index)!;
    Check((await removed.Engine.ReconcileAsync(true, removedWeb, "startup", default)).Status == "patched", "uninstall: first patch");
    Check((await removed.Engine.ReconcileAsync(false, removedWeb, "uninstall", default)).Status == "stock" &&
        File.ReadAllText(removed.Index) == removed.Stock && !File.Exists(Path.Combine(removedWeb, WebDocumentRenderer.StockCopyName)),
        "the uninstall restores the original bytes (prod safety 9)");
    Check((await removed.Engine.ReconcileAsync(true, removedWeb, "startup", default)).Status == "patched", "uninstall: patched again");
    var patchedDocument = File.ReadAllText(removed.Index);
    File.Delete(Path.Combine(root, "uninstall", "data", "web-root", "index.html.pristine"));
    Check((await removed.Engine.ReconcileAsync(false, removedWeb, "uninstall", default)).Status == "inconsistent" &&
        File.ReadAllText(removed.Index) == patchedDocument &&
        File.ReadAllText(Path.Combine(removedWeb, WebDocumentRenderer.StockCopyName)) == removed.Stock,
        "an uninstall without a pristine copy writes nothing and keeps the stock copy (prod safety 9)");

    Console.WriteLine("PASS: real filesystem patch, URL prefix, both write failures, process death, restart, exact restore and history rows");
}

finally
{
    Directory.Delete(root, true);
}

static void Check(bool condition, string name)
{
    if (!condition) throw new Exception("FAIL: " + name);
}

sealed class ExitAfterSwapLogger : ILogger<WebRootTakeover>
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (logLevel == LogLevel.Information && formatter(state, exception).Contains("replaced the Jellyfin web interface", StringComparison.Ordinal))
            Environment.Exit(71);
    }
}

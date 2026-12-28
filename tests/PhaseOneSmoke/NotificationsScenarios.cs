using System.Globalization;
using System.Net;
using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using JellyfinMod.Data;
using JellyfinMod.Services;
using JellyfinMod.Services.Acquisition;
using MediaBrowser.Controller.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using TvEpisode = MediaBrowser.Controller.Entities.TV.Episode;

/// <summary>
/// The notifications bar (nb.1) over the New Releases host (a real Kestrel host: production MVC, authentication, serialization and
/// SQLite migrations): the stored kinds written through the plugin's own NotificationStore, the user's New Releases read at list
/// time, who sees what (administrators, library access, an item's own rules), Seen, the dedup keys, the 30-day prune and the cap.
/// </summary>
internal static class NotificationsScenarios
{
    public static async Task RunAsync(string address, string dbPath, Guid libraryId, Guid movieLibrary, Guid privateLibrary, User viewer, User blocked,
        User other, BaseItem shown, BaseItem hidden, TvEpisode missing, BaseItem missingMovie, Dictionary<Guid, BaseItem> items,
        Dictionary<Guid, Guid> libraryOf)
    {
        await RunCoreAsync(address, dbPath, libraryId, movieLibrary, privateLibrary, viewer, blocked, other, shown, hidden, missing, missingMovie, items, libraryOf);
        await MessagesAsync(address, dbPath, libraryId, viewer, blocked, other, missing);
        Console.WriteLine("PASS: notification messages (nm) over authenticated HTTP: Needs Attention read from the queue (a blocked import dated by its import_blocked record, a failed one by when it failed, a stalled one by when it stalled; not import turned off, not a retried failure; one row per grab) seen by the person who asked for the download, by the person who added the title (automation's grab) and by administrators, not by another user or an administrator without the library; a condition's System row (restart pending) written when first found and new, held with the same date and not new again after Seen, new once more after 30 days, and deleted when it clears; Trakt's rows (Phase 14's) draw the link glyph, each with its code; a Needs Attention row read by one person stays unread for an administrator");

        Console.WriteLine("PASS: notifications (nb.1) over authenticated HTTP: New Releases aired in the last 30 days read at list time (an older one left out), Ready to Watch, Available and System written through the store, administrators only for Available and shared System, a System row for one person seen by that person alone, a System row's Settings section or in-app route (any other route refused), library and item access, Mark All as Read (through the list's own asOf: a row written after it stays new, to the tick, never back, a time to come counts as now; concurrent first calls all 204 with one row), per-row read state (a New Release and a System row read by id alone, the count following, per user, through the list's asOf to the tick and never back, unread again when written again, concurrent first reads one row, Mark All dropping the reads it covers, a read older than 30 days pruned, too many or overlong ids refused, opening the list reading nothing), one row per key (System replaced and new again, one older than 30 days written again kept, Available not repeated, dropped by a grab by its key even when already gone), an Available row's own episode or movie placeholder (gone, made again, not readable), the 30-day prune and the 50-row cap");
    }

    private static async Task RunCoreAsync(string address, string dbPath, Guid libraryId, Guid movieLibrary, Guid privateLibrary, User viewer, User blocked,
        User other, BaseItem shown, BaseItem hidden, TvEpisode missing, BaseItem missingMovie, Dictionary<Guid, BaseItem> items,
        Dictionary<Guid, Guid> libraryOf)
    {
        using var anonymous = new HttpClient { BaseAddress = new Uri(address) };
        using (var refused = await anonymous.GetAsync("/JellyfinMod/Notifications"))
            Assert(refused.StatusCode == HttpStatusCode.Unauthorized, "An anonymous list gets 401");
        using (var refused = await anonymous.PostAsync("/JellyfinMod/Notifications/Read", null))
            Assert(refused.StatusCode == HttpStatusCode.Unauthorized, "An anonymous Read gets 401");

        HttpClient Client(User user, bool admin)
        {
            var client = new HttpClient { BaseAddress = new Uri(address) };
            client.DefaultRequestHeaders.Add("X-Smoke-User", user.Id.ToString());
            if (admin) client.DefaultRequestHeaders.Add("X-Smoke-Role", "admin");
            return client;
        }

        async Task<JsonElement> List(User user, bool admin = false)
        {
            using var client = Client(user, admin);
            using var response = await client.GetAsync("/JellyfinMod/Notifications");
            var body = await response.Content.ReadAsStringAsync();
            Assert(response.StatusCode == HttpStatusCode.OK, $"The list answers: {(int)response.StatusCode} {body}");
            return JsonDocument.Parse(body).RootElement.Clone();
        }

        // Mark All as Read (nm read state): Read with no body, as the panel's head button sends it.
        async Task Seen(User user, string? asOf = null)
        {
            using var client = Client(user, false);
            using var response = await client.PostAsync("/JellyfinMod/Notifications/Read" + (asOf is null ? "" : "?asOf=" + Uri.EscapeDataString(asOf)), null);
            Assert(response.StatusCode == HttpStatusCode.NoContent, $"Mark All answers 204: {(int)response.StatusCode}");
        }

        // One or more rows read: opened, their button, their Mark as Read.
        async Task<HttpStatusCode> ReadRows(User user, IEnumerable<string> ids, string? asOf = null)
        {
            using var client = Client(user, false);
            using var content = new StringContent(JsonSerializer.Serialize(new { ids }), System.Text.Encoding.UTF8, "application/json");
            using var response = await client.PostAsync("/JellyfinMod/Notifications/Read" + (asOf is null ? "" : "?asOf=" + Uri.EscapeDataString(asOf)), content);
            return response.StatusCode;
        }

        async Task<DateTime?> SeenAt(User user)
        {
            await using var database = new ModDbContext(dbPath);
            return await database.NotificationsSeen.AsNoTracking().Where(row => row.UserId == user.Id).Select(row => (DateTime?)row.SeenAt).SingleOrDefaultAsync();
        }

        static string[] Types(JsonElement list) => list.GetProperty("items").EnumerateArray().Select(row => row.GetProperty("type").GetString()!).ToArray();

        // New Releases: the cards of the viewer's own that aired in the last 30 days, each dated by its air date, all new before any
        // Seen. The fixture's third card (NewReleasesScenarios' renumbered show) aired 40 days ago and is not listed.
        JsonElement cards;
        using (var client = Client(viewer, false))
            cards = JsonDocument.Parse(await client.GetStringAsync("/JellyfinMod/Home/NewReleases?limit=0&upcoming=true")).RootElement.Clone();
        var since = DateTime.UtcNow.Date.AddDays(-30);
        var aired = cards.GetProperty("items").EnumerateArray().ToLookup(
            card => DateTime.ParseExact(card.GetProperty("airDate").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture) >= since,
            card => card.GetProperty("itemId").GetString()!.Replace("-", "", StringComparison.Ordinal));
        var recent = aired[true].Order().ToArray();
        var first = await List(viewer);
        var releases = first.GetProperty("items").EnumerateArray().Where(row => row.GetProperty("type").GetString() == "release").ToArray();
        var listed = releases.Select(row => row.GetProperty("id").GetString()!["release:".Length..]).Order().ToArray();
        Assert(recent.Length > 0 && aired[false].Any(), $"The fixture holds a card aired in the last 30 days and an older one: {cards}");
        Assert(!listed.Intersect(aired[false]).Any(), $"A release aired more than 30 days ago is not listed: {first} (cards {cards})");
        Assert(listed.SequenceEqual(recent) &&
            releases.All(row => row.GetProperty("unread").GetBoolean() && row.GetProperty("release").GetProperty("seriesName").GetString() == row.GetProperty("title").GetString()) &&
            first.GetProperty("unreadCount").GetInt32() == first.GetProperty("items").GetArrayLength(),
            $"The list holds the cards of the viewer's New Releases aired in the last 30 days, each with its card, all new before the list was ever opened: {first} (cards {cards})");

        // A New Release row read by its id (nm read state): that row only, and opening the list reads nothing.
        var releaseId = releases[0].GetProperty("id").GetString()!;
        Assert(await ReadRows(viewer, [releaseId], first.GetProperty("asOf").GetString()) == HttpStatusCode.NoContent, "Reading a row answers 204");
        var afterRelease = await List(viewer);
        Assert(afterRelease.GetProperty("items").EnumerateArray().All(row => row.GetProperty("unread").GetBoolean() == (row.GetProperty("id").GetString() != releaseId)) &&
            afterRelease.GetProperty("unreadCount").GetInt32() == first.GetProperty("unreadCount").GetInt32() - 1,
            $"Reading one New Release row reads that row alone, and the count follows: {afterRelease}");

        // The stored kinds, written through the plugin's own store.
        Guid entryId = Guid.NewGuid(), episodeId = Guid.NewGuid(), hiddenEntry = Guid.NewGuid(), hiddenEpisode = Guid.NewGuid(), grab = Guid.NewGuid();
        await using (var database = new ModDbContext(dbPath))
        {
            foreach (var (id, episode, title) in new[] { (entryId, episodeId, "JellyfinMod NB Shown"), (hiddenEntry, hiddenEpisode, "JellyfinMod NB Hidden") })
            {
                database.Entries.Add(new Entry
                {
                    Id = id, MediaType = "series", TmdbId = id == entryId ? 9801 : 9802, Title = title, TargetLibraryId = libraryId, Monitored = true,
                    MetadataJson = JsonSerializer.Serialize(new TmdbMetadata("series", 9801, title, null, null, null, null, null, null, false, null, null,
                        [], [], [], EpisodeRatings: new Dictionary<int, double>(), Cast: [], Status: "Returning Series"))
                });
                database.Episodes.Add(new JellyfinMod.Data.Episode { Id = episode, EntryId = id, TmdbId = 980101, SeasonNumber = 2, EpisodeNumber = 4, Title = "University" });
            }

            database.Notifications.Add(new Notification
            {
                Type = NotificationTypes.System, Key = "system:old", Title = "JellyfinMod NB Old", Detail = "", CreatedAt = DateTime.UtcNow.AddDays(-31)
            });
            await database.SaveChangesAsync();
        }

        await using (var database = new ModDbContext(dbPath))
        {
            await NotificationStore.ReadyAsync(database, new ImportOperation { Id = Guid.NewGuid(), GrabId = grab, EntryId = entryId, EpisodeId = episodeId,
                VersionLabel = "720p", SourceLogicalBytes = 600_000_000 }, shown.Id, NullLogger.Instance);
            // The same grab again (a pack's next episode): the one row is written again, not a second.
            await NotificationStore.ReadyAsync(database, new ImportOperation { Id = Guid.NewGuid(), GrabId = grab, EntryId = entryId, EpisodeId = episodeId,
                VersionLabel = "1080p", SourceLogicalBytes = 1_200_000_000 }, shown.Id, NullLogger.Instance);
            await NotificationStore.ReadyAsync(database, new ImportOperation { Id = Guid.NewGuid(), GrabId = Guid.NewGuid(), EntryId = hiddenEntry, EpisodeId = hiddenEpisode,
                VersionLabel = "1080p" }, hidden.Id, NullLogger.Instance);
            var entry = await database.Entries.AsNoTracking().SingleAsync(value => value.Id == entryId);
            var episode = await database.Episodes.AsNoTracking().SingleAsync(value => value.Id == episodeId);
            await NotificationStore.AvailableAsync(database, entry, episode, "3 releases found · not grabbed: too few seeders", DateTime.UtcNow, default);
            // The same title in the same run, and in the next: not added again.
            await NotificationStore.AvailableAsync(database, entry, null, "2 releases found · not grabbed: below the minimum score", DateTime.UtcNow, default);
            await database.SaveChangesAsync();
            await NotificationStore.AvailableAsync(database, entry, null, "1 release found · not grabbed: below the minimum score", DateTime.UtcNow, default);
            await database.SaveChangesAsync();
            await NotificationStore.SystemAsync(database, "nb-test", "JellyfinMod NB First", "First", "trakt");
            await NotificationStore.SystemAsync(database, "nb-test", "JellyfinMod NB System", "Replaced", "trakt");
        }

        await using (var database = new ModDbContext(dbPath))
        {
            var stored = await database.Notifications.AsNoTracking().ToListAsync();
            Assert(stored.Count == 4 && stored.Count(row => row.Key == "ready:" + grab.ToString("N")) == 1 &&
                stored.Count(row => row.Type == NotificationTypes.Available) == 1 && stored.Count(row => row.Type == NotificationTypes.System) == 1 &&
                stored.All(row => row.Key != "system:old"),
                $"One row per key (a grab, a title, a System key) and the row older than 30 days pruned by the writes: {string.Join(", ", stored.Select(row => row.Key))}");
            var ready = stored.Single(row => row.Key == "ready:" + grab.ToString("N"));
            Assert(ready.Detail == "S2:E4 · University · 1080p, 1.2 GB" && ready.ItemId == shown.Id && ready.Title == "JellyfinMod NB Shown",
                $"Ready to Watch names the episode, its quality and size, and plays the imported item: {ready.Detail}");
            var available = stored.Single(row => row.Type == NotificationTypes.Available);
            Assert(available.Detail == "S2:E4 · 3 releases found · not grabbed: too few seeders",
                $"Available keeps its first reason, not repeated by later runs: {available.Detail}");
            var system = stored.Single(row => row.Type == NotificationTypes.System);
            Assert(system.Title == "JellyfinMod NB System" && system.Detail == "Replaced" && system.Section == "trakt",
                $"System is replaced by the same key: {system.Title} {system.Detail}");
        }

        var plain = await List(viewer);
        Assert(Types(plain).Count(type => type == "ready") == 1 && !Types(plain).Contains("available") && !Types(plain).Contains("system"),
            $"A user who is not an administrator sees Ready to Watch for what they may see, and no Available or System: {plain}");
        var readyRow = plain.GetProperty("items").EnumerateArray().Single(row => row.GetProperty("type").GetString() == "ready");
        Assert(Guid.Parse(readyRow.GetProperty("itemId").GetString()!) == shown.Id && readyRow.GetProperty("itemType").GetString() == "Episode" &&
            readyRow.GetProperty("unread").GetBoolean() && readyRow.GetProperty("imageType").GetString() == "Backdrop",
            $"The Ready row names its item, its kind and its picture (an episode without a still shows its series' backdrop): {readyRow}");
        var admin = await List(viewer, admin: true);
        Assert(Types(admin).Count(type => type == "ready") == 1 && Types(admin).Contains("available") && Types(admin).Contains("system"),
            $"An administrator also sees Available and System, and still no Ready row for an item outside their libraries: {admin}");
        var stranger = await List(blocked, admin: true);
        Assert(!Types(stranger).Contains("ready") && !Types(stranger).Contains("available") && Types(stranger).Contains("system"),
            $"An administrator without the library sees neither its Ready nor its Available row: {stranger}");

        await Seen(viewer);
        var seen = await List(viewer, admin: true);
        Assert(seen.GetProperty("unreadCount").GetInt32() == 0 && seen.GetProperty("items").EnumerateArray().All(row => !row.GetProperty("unread").GetBoolean()),
            $"After Seen nothing is new for that user: {seen}");
        Assert((await List(blocked, admin: true)).GetProperty("unreadCount").GetInt32() > 0, "Seen is per user");
        await using (var database = new ModDbContext(dbPath))
            await NotificationStore.SystemAsync(database, "nb-test", "JellyfinMod NB System", "Again", "trakt");
        var again = await List(viewer, admin: true);
        Assert(again.GetProperty("unreadCount").GetInt32() == 1 && again.GetProperty("items")[0].GetProperty("type").GetString() == "system",
            $"A System row written again with its key is new again, at the top: {again}");

        // The same System key shared and for two people: three rows, each person's seen by that person alone (administrator or not)
        // and the shared one by administrators alone; a person's row written again is new again for that person only.
        static string[] Systems(JsonElement list) => list.GetProperty("items").EnumerateArray().Where(row => row.GetProperty("type").GetString() == "system")
            .Select(row => row.GetProperty("title").GetString()!).Where(title => title.StartsWith("JellyfinMod NB Person ", StringComparison.Ordinal))
            .Select(title => title["JellyfinMod NB Person ".Length..]).Order().ToArray();
        await Seen(other);
        await Seen(blocked);
        await using (var database = new ModDbContext(dbPath))
        {
            await NotificationStore.SystemAsync(database, "nb-person", "JellyfinMod NB Person Shared", "", "trakt");
            await NotificationStore.SystemAsync(database, "nb-person", "JellyfinMod NB Person Viewer", "", "trakt", viewer.Id);
            await NotificationStore.SystemAsync(database, "nb-person", "JellyfinMod NB Person Blocked", "", "trakt", blocked.Id);
            Assert(await database.Notifications.CountAsync(row => row.Key.StartsWith("system:nb-person")) == 3, "One key holds a shared row and one per person");
        }

        var mine = await List(viewer);
        Assert(Systems(mine).SequenceEqual(["Viewer"]) && mine.GetProperty("unreadCount").GetInt32() == 1,
            $"A person who is not an administrator sees their own System row alone, counted as new: {mine}");
        Assert(Systems(await List(blocked)).SequenceEqual(["Blocked"]), "Another person sees their own row of the key alone");
        var bystander = await List(other, admin: true);
        Assert(Systems(bystander).SequenceEqual(["Shared"]) && bystander.GetProperty("unreadCount").GetInt32() == 1,
            $"An administrator a row is not for sees the shared row alone: {bystander}");
        Assert(Systems(await List(viewer, admin: true)).SequenceEqual(["Shared", "Viewer"]), "An administrator sees the shared row and their own");

        await Seen(viewer);
        await Seen(blocked);
        await Seen(other);
        Assert((await List(viewer)).GetProperty("unreadCount").GetInt32() == 0, "Seen covers a person's own System row");
        await using (var database = new ModDbContext(dbPath))
            await NotificationStore.SystemAsync(database, "nb-person", "JellyfinMod NB Person Viewer Again", "", "trakt", viewer.Id);
        mine = await List(viewer, admin: true);
        Assert(Systems(mine).SequenceEqual(["Shared", "Viewer Again"]) && mine.GetProperty("unreadCount").GetInt32() == 1 &&
            mine.GetProperty("items")[0].GetProperty("title").GetString() == "JellyfinMod NB Person Viewer Again" &&
            (await List(blocked)).GetProperty("unreadCount").GetInt32() == 0 && (await List(other, admin: true)).GetProperty("unreadCount").GetInt32() == 0,
            $"One person's System row written again replaces it and is new again for that person only: {mine}");

        // A System row opens its Settings section, or an in-app route given instead; nothing else is accepted as a route.
        await using (var database = new ModDbContext(dbPath))
        {
            await NotificationStore.SystemAsync(database, "nb-person", "JellyfinMod NB Person Viewer Route", "", "trakt", viewer.Id, "#/catalog/trakt");
            foreach (var bad in new[] { "javascript:alert(1)", "https://example.invalid/", "//example.invalid/", "#//example.invalid", "/catalog/trakt", "" })
            {
                var refused = false;
                try
                {
                    await NotificationStore.SystemAsync(database, "nb-bad", "JellyfinMod NB Bad", "", null, viewer.Id, bad);
                }
                catch (ArgumentException)
                {
                    refused = true;
                }

                Assert(refused, $"A route that is not in the app is refused: {bad}");
            }

            Assert(!await database.Notifications.AnyAsync(row => row.Key.StartsWith("system:nb-bad")), "A refused route writes no row");
        }

        string? Text(JsonElement row, string name) => row.TryGetProperty(name, out var value) ? value.GetString() : null;
        var routed = (await List(viewer)).GetProperty("items").EnumerateArray().Single(row => row.GetProperty("type").GetString() == "system");
        var sectioned = (await List(other, admin: true)).GetProperty("items").EnumerateArray()
            .First(row => row.GetProperty("title").GetString() == "JellyfinMod NB Person Shared");
        Assert(Text(routed, "href") == "#/catalog/trakt" && Text(routed, "section") == "trakt" && Text(sectioned, "section") == "trakt" && Text(routed, "code") == "nb-person" &&
            Text(sectioned, "href") is null, $"The list returns a row's route and keeps the section of a row without one: {routed} {sectioned}");

        // Seen through the list the user was shown (Codex review of nb, P2 2): the list's asOf goes back with Seen, so a row written
        // after that list stays new; the seen time is that list's, to the tick, and never moves back; a time to come counts as now.
        var shownList = await List(viewer, admin: true);
        var asOf = shownList.GetProperty("asOf").GetString()!;
        await using (var database = new ModDbContext(dbPath))
            await NotificationStore.SystemAsync(database, "nb-later", "JellyfinMod NB Later", "Written after the list", "trakt");
        await Seen(viewer, asOf);
        var shownAt = DateTime.Parse(asOf, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        Assert(shownAt.Kind == DateTimeKind.Utc && (await SeenAt(viewer))?.Ticks == shownAt.Ticks, $"Seen keeps the list's own time to the tick: {asOf} {await SeenAt(viewer):O}");
        var later = await List(viewer, admin: true);
        var laterRows = later.GetProperty("items").EnumerateArray().ToArray();
        Assert(later.GetProperty("unreadCount").GetInt32() == 1 && laterRows.Single(row => row.GetProperty("unread").GetBoolean()).GetProperty("title").GetString() == "JellyfinMod NB Later" &&
            shownList.GetProperty("items").EnumerateArray().All(row => laterRows.Any(now => now.GetProperty("id").GetString() == row.GetProperty("id").GetString() && !now.GetProperty("unread").GetBoolean())),
            $"A row written after the list the user was shown is still new after Seen, and every row of that list is not: {later}");
        await Seen(viewer, shownAt.AddMinutes(-10).ToString("O", CultureInfo.InvariantCulture));
        Assert((await SeenAt(viewer))?.Ticks == shownAt.Ticks && (await List(viewer, admin: true)).GetProperty("unreadCount").GetInt32() == 1,
            "An older list's Seen never moves the seen time back");
        await Seen(viewer, DateTime.UtcNow.AddDays(1).ToString("O", CultureInfo.InvariantCulture));
        Assert((await SeenAt(viewer)) is { } clamped && clamped <= DateTime.UtcNow && (await List(viewer, admin: true)).GetProperty("unreadCount").GetInt32() == 0,
            "A Seen time still to come counts as now");

        // Two devices opening the list at once for the first time (P3 4): every call answers 204 and the user keeps one seen row.
        for (var round = 0; round < 5; round++)
        {
            await using (var database = new ModDbContext(dbPath))
                await database.NotificationsSeen.Where(row => row.UserId == other.Id).ExecuteDeleteAsync();
            var clients = Enumerable.Range(0, 8).Select(_ => Client(other, false)).ToArray();
            var answers = await Task.WhenAll(clients.Select(client => client.PostAsync("/JellyfinMod/Notifications/Read", null)));
            Assert(answers.All(answer => answer.StatusCode == HttpStatusCode.NoContent),
                $"Concurrent first Seen calls all answer 204: {string.Join(", ", answers.Select(answer => (int)answer.StatusCode))}");
            foreach (var answer in answers) answer.Dispose();
            foreach (var client in clients) client.Dispose();
            await using (var database = new ModDbContext(dbPath))
                Assert(await database.NotificationsSeen.CountAsync(row => row.UserId == other.Id) == 1, "Concurrent first Seen calls keep one seen row");
        }

        // Per-row read state (nm, the user 2026-12-04): Read with ids reads those rows only, through the shown list's asOf, never
        // back, per user; a row written again is unread again; Mark All drops the rows' own reads it covers; a read older than 30
        // days is pruned; too many ids or an overlong one is refused.
        await using (var database = new ModDbContext(dbPath))
        {
            await NotificationStore.SystemAsync(database, "nb-read-a", "JellyfinMod NB Read A", "", "trakt");
            await NotificationStore.SystemAsync(database, "nb-read-b", "JellyfinMod NB Read B", "", "trakt");
        }

        static JsonElement RowOf(JsonElement list, string title) => list.GetProperty("items").EnumerateArray().Single(row => row.GetProperty("title").GetString() == title);
        static bool Unread(JsonElement list, string title) => RowOf(list, title).GetProperty("unread").GetBoolean();
        var readList = await List(viewer, admin: true);
        var readA = RowOf(readList, "JellyfinMod NB Read A").GetProperty("id").GetString()!;
        var readAsOf = readList.GetProperty("asOf").GetString()!;
        Assert(readList.GetProperty("unreadCount").GetInt32() == 2 && Unread(readList, "JellyfinMod NB Read A") && Unread(readList, "JellyfinMod NB Read B") &&
            RowOf(readList, "JellyfinMod NB Read A").GetProperty("code").GetString() == "nb-read-a",
            $"Two rows written after Mark All are unread, each with its code: {readList}");
        Assert(await ReadRows(viewer, [readA], readAsOf) == HttpStatusCode.NoContent, "Reading a System row answers 204");
        var afterOne = await List(viewer, admin: true);
        Assert(!Unread(afterOne, "JellyfinMod NB Read A") && Unread(afterOne, "JellyfinMod NB Read B") && afterOne.GetProperty("unreadCount").GetInt32() == 1,
            $"Reading one row reads that row alone, and the count follows: {afterOne}");
        Assert(Unread(await List(other, admin: true), "JellyfinMod NB Read A"), "A read is the reader's own");
        var readAt = DateTime.Parse(readAsOf, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        Assert(await ReadRows(viewer, [readA], readAt.AddMinutes(-10).ToString("O", CultureInfo.InvariantCulture)) == HttpStatusCode.NoContent, "An older read answers 204");
        await using (var database = new ModDbContext(dbPath))
        {
            var kept = await database.NotificationReads.AsNoTracking().SingleAsync(row => row.UserId == viewer.Id && row.Key == readA);
            Assert(kept.ReadAt.Ticks == readAt.Ticks, $"A row's read keeps the shown list's time to the tick and never moves back: {kept.ReadAt:O} {readAsOf}");
            await NotificationStore.SystemAsync(database, "nb-read-a", "JellyfinMod NB Read A", "Written again", "trakt");
        }

        var rewritten = await List(viewer, admin: true);
        Assert(Unread(rewritten, "JellyfinMod NB Read A") && RowOf(rewritten, "JellyfinMod NB Read A").GetProperty("id").GetString() == readA,
            $"A read row written again is unread again: {rewritten}");
        Assert(await ReadRows(viewer, Enumerable.Range(0, 101).Select(index => "nb-" + index)) == HttpStatusCode.BadRequest &&
            await ReadRows(viewer, [new string('x', 201)]) == HttpStatusCode.BadRequest, "Too many ids, or an overlong one, are refused");
        for (var round = 0; round < 5; round++)
        {
            await using (var database = new ModDbContext(dbPath))
                await database.NotificationReads.Where(row => row.UserId == other.Id).ExecuteDeleteAsync();
            var codes = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => ReadRows(other, [readA])));
            Assert(codes.All(code => code == HttpStatusCode.NoContent), $"Concurrent first reads of one row all answer 204: {string.Join(", ", codes)}");
            await using (var database = new ModDbContext(dbPath))
                Assert(await database.NotificationReads.CountAsync(row => row.UserId == other.Id && row.Key == readA) == 1, "Concurrent first reads keep one read");
        }

        await Seen(viewer);
        await using (var database = new ModDbContext(dbPath))
        {
            Assert(!await database.NotificationReads.AnyAsync(row => row.UserId == viewer.Id), "Mark All drops the rows' own reads it covers");
            database.NotificationReads.Add(new NotificationRead { UserId = viewer.Id, Key = "nb-read-old", ReadAt = DateTime.UtcNow.AddDays(-31) });
            await database.SaveChangesAsync();
            await NotificationStore.SystemAsync(database, "nb-read-b", "JellyfinMod NB Read B", "Prune", "trakt");
            Assert(!await database.NotificationReads.AnyAsync(row => row.Key == "nb-read-old"), "A read older than 30 days is pruned with the rows");
        }

        Assert((await List(viewer, admin: true)).GetProperty("items").EnumerateArray().Count(row => row.GetProperty("unread").GetBoolean()) == 1,
            "After Mark All only the row written since is unread");

        // A System row whose key is older than 30 days, written again, is kept as a new row (P2 3), not deleted by the prune.
        await using (var database = new ModDbContext(dbPath))
        {
            database.Notifications.Add(new Notification
            {
                Type = NotificationTypes.System, Key = "system:nb-stale", Title = "JellyfinMod NB Stale", Detail = "", Section = "trakt", CreatedAt = DateTime.UtcNow.AddDays(-31)
            });
            await database.SaveChangesAsync();
        }

        await using (var database = new ModDbContext(dbPath))
            await NotificationStore.SystemAsync(database, "nb-stale", "JellyfinMod NB Stale Again", "Refreshed", "trakt");
        await using (var database = new ModDbContext(dbPath))
        {
            var refreshed = await database.Notifications.AsNoTracking().Where(row => row.Key == "system:nb-stale").ToListAsync();
            Assert(refreshed.Count == 1 && refreshed[0].Title == "JellyfinMod NB Stale Again" && refreshed[0].CreatedAt > DateTime.UtcNow.AddMinutes(-5),
                $"A System row older than 30 days written again is kept, written now: {string.Join(", ", refreshed.Select(row => $"{row.Title} {row.CreatedAt:O}"))}");
        }

        Assert((await List(viewer, admin: true)).GetProperty("items").EnumerateArray().Any(row => row.GetProperty("title").GetString() == "JellyfinMod NB Stale Again" &&
            row.GetProperty("unread").GetBoolean()), "The refreshed System row is listed as new");

        // A grab admitted for the title drops its Available row (P2 1): by its key, outside the grab's own save, so a row another
        // writer deleted first (here after the grab's context read it) is no error and the grab's own rows are still saved.
        await using (var database = new ModDbContext(dbPath))
        {
            _ = await database.Notifications.SingleAsync(row => row.Key == NotificationStore.AvailableKey(entryId));
            await using (var pruner = new ModDbContext(dbPath))
                await pruner.Notifications.Where(row => row.Key == NotificationStore.AvailableKey(entryId)).ExecuteDeleteAsync();
            database.Notifications.Add(new Notification
            {
                Type = NotificationTypes.System, Key = "system:nb-grab", Title = "JellyfinMod NB Grab", Detail = "", CreatedAt = DateTime.UtcNow
            });
            await database.SaveChangesAsync();
            await NotificationStore.DropAvailableAsync(database, entryId, default);
            await NotificationStore.DropAvailableAsync(database, entryId, default);
            await database.SaveChangesAsync();
            Assert(await database.Notifications.AsNoTracking().AnyAsync(row => row.Key == "system:nb-grab") &&
                !await database.Notifications.AsNoTracking().AnyAsync(row => row.Key == NotificationStore.AvailableKey(entryId)),
                "Dropping an Available row already gone is no error and leaves the grab's own save in place");
        }

        Assert(!Types(await List(viewer, admin: true)).Contains("available"), "A grab's admission drops the title's Available row");

        // An Available row stands for its own episode or movie, found when the list is read: the placeholder, which comes and goes;
        // an episode without one stands for its series, and nothing the user may not see is named.
        Guid seriesEntry = Guid.NewGuid(), movieEntry = Guid.NewGuid();
        await using (var database = new ModDbContext(dbPath))
        {
            Entry Title(Guid id, string type, int tmdb, string title, Guid inLibrary, Guid? itemId) => new()
            {
                Id = id, MediaType = type, TmdbId = tmdb, Title = title, TargetLibraryId = inLibrary, JellyfinItemId = itemId, Monitored = true,
                MetadataJson = JsonSerializer.Serialize(new TmdbMetadata(type, tmdb, title, null, null, null, null, null, null, false, null, null,
                    [], [], [], EpisodeRatings: new Dictionary<int, double>(), Cast: [], Status: "Released"))
            };
            var series = Title(seriesEntry, "series", 9803, "JellyfinMod NB Shown", libraryId, missing.SeriesId);
            var movie = Title(movieEntry, "movie", 9804, "JellyfinMod NB Movie", movieLibrary, null);
            var episode = new JellyfinMod.Data.Episode { EntryId = seriesEntry, TmdbId = 980305, SeasonNumber = 2, EpisodeNumber = 5, Title = "Missing" };
            database.Entries.AddRange(series, movie);
            database.Episodes.Add(episode);
            await NotificationStore.AvailableAsync(database, series, episode, "1 release found · not grabbed: too few seeders", DateTime.UtcNow, default);
            await NotificationStore.AvailableAsync(database, movie, null, "1 release found · not grabbed: too few seeders", DateTime.UtcNow, default);
            await database.SaveChangesAsync();
        }

        async Task<JsonElement> Available(Guid id) => (await List(viewer, admin: true)).GetProperty("items").EnumerateArray()
            .Single(row => row.GetProperty("type").GetString() == "available" && Guid.Parse(row.GetProperty("entryId").GetString()!) == id);
        static Guid? Named(JsonElement row, string name) => row.TryGetProperty(name, out var value) ? Guid.Parse(value.GetString()!) : null;
        var episodeRow = await Available(seriesEntry);
        Assert(Named(episodeRow, "itemId") == missing.Id && episodeRow.GetProperty("itemType").GetString() == "Episode" &&
            Named(episodeRow, "seriesId") == missing.SeriesId && Named(episodeRow, "imageItemId") == missing.Id &&
            episodeRow.GetProperty("imageType").GetString() == "Primary",
            $"An Available row for an episode with no file names that episode's placeholder and its still: {episodeRow}");
        var movieRow = await Available(movieEntry);
        Assert(Named(movieRow, "itemId") == missingMovie.Id && movieRow.GetProperty("itemType").GetString() == "Movie" &&
            Named(movieRow, "imageItemId") == missingMovie.Id, $"An Available row for a movie with no file names its placeholder and its picture: {movieRow}");
        items.Remove(missing.Id);
        episodeRow = await Available(seriesEntry);
        Assert(Named(episodeRow, "itemId") == missing.SeriesId && episodeRow.GetProperty("itemType").GetString() == "Series",
            $"Without a placeholder the row stands for the series: {episodeRow}");
        items[missing.Id] = missing;
        Assert(Named(await Available(seriesEntry), "itemId") == missing.Id, "A placeholder made again is the row's episode again");
        var shelf = libraryOf[missing.SeriesId];
        libraryOf[missing.SeriesId] = privateLibrary;
        episodeRow = await Available(seriesEntry);
        Assert(Named(episodeRow, "itemId") is null && Named(episodeRow, "imageItemId") is null,
            $"An item Jellyfin now files in a library the user cannot read is not named: {episodeRow}");
        libraryOf[missing.SeriesId] = shelf;
        var blockedList = await List(blocked, admin: true);
        Assert(!Types(blockedList).Contains("available"), $"An administrator without the libraries sees neither row: {blockedList}");
        await using (var database = new ModDbContext(dbPath))
        {
            await NotificationStore.DropAvailableAsync(database, seriesEntry, default);
            await NotificationStore.DropAvailableAsync(database, movieEntry, default);
        }

        // At most 50 rows, newest first.
        await using (var database = new ModDbContext(dbPath))
        {
            for (var index = 0; index < 60; index++)
                database.Notifications.Add(new Notification
                {
                    Type = NotificationTypes.System, Key = "system:nb-cap-" + index, Title = "JellyfinMod NB Cap", Detail = "", CreatedAt = DateTime.UtcNow.AddMinutes(-index)
                });
            await database.SaveChangesAsync();
        }

        var capped = await List(viewer, admin: true);
        var times = capped.GetProperty("items").EnumerateArray().Select(row => row.GetProperty("createdAt").GetDateTime()).ToArray();
        Assert(times.Length == 50 && times.SequenceEqual(times.OrderByDescending(time => time)), $"The list holds at most 50 rows, newest first: {times.Length}");

        await using (var database = new ModDbContext(dbPath))
        {
            database.Notifications.RemoveRange(database.Notifications);
            database.NotificationsSeen.RemoveRange(database.NotificationsSeen);
            database.NotificationReads.RemoveRange(database.NotificationReads);
            database.Episodes.RemoveRange(database.Episodes.Where(episode => episode.EntryId == entryId || episode.EntryId == hiddenEntry ||
                episode.EntryId == seriesEntry));
            database.Entries.RemoveRange(database.Entries.Where(entry => entry.Id == entryId || entry.Id == hiddenEntry || entry.Id == seriesEntry ||
                entry.Id == movieEntry));
            await database.SaveChangesAsync();
        }
    }

    /// <summary>Whether the host reports a restart pending, for the condition rows (the host's stubbed IServerApplicationHost reads it).</summary>
    public static bool PendingRestart { get; set; }

    /// <summary>The host's background checks: the list only reads what they last found (ip.43), so the scenario runs one when the host changes.</summary>
    public static JellyfinMod.Services.NotificationChecks Checks { get; set; } = null!;

    /// <summary>Needs Attention and the condition rows (nm, the user 2026-12-02).</summary>
    private static async Task MessagesAsync(string address, string dbPath, Guid libraryId, User viewer, User blocked, User other, TvEpisode missing)
    {
        async Task<JsonElement> List(User user, bool admin = false)
        {
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            client.DefaultRequestHeaders.Add("X-Smoke-User", user.Id.ToString());
            if (admin) client.DefaultRequestHeaders.Add("X-Smoke-Role", "admin");
            using var response = await client.GetAsync("/JellyfinMod/Notifications");
            var body = await response.Content.ReadAsStringAsync();
            Assert(response.StatusCode == HttpStatusCode.OK, $"The list answers: {(int)response.StatusCode} {body}");
            return JsonDocument.Parse(body).RootElement.Clone();
        }

        static JsonElement[] Of(JsonElement list, string type) =>
            list.GetProperty("items").EnumerateArray().Where(row => row.GetProperty("type").GetString() == type).ToArray();
        static string? Text(JsonElement row, string name) => row.TryGetProperty(name, out var value) ? value.GetString() : null;

        // A series the viewer and the other user may read, five downloads of it in the queue's stopped states.
        var now = DateTime.UtcNow;
        Guid entryId = Guid.NewGuid(), e5 = Guid.NewGuid(), e6 = Guid.NewGuid(), e7 = Guid.NewGuid();
        Guid addedEntry = Guid.NewGuid(), addedOp = Guid.NewGuid();
        Guid blockedOp = Guid.NewGuid(), failedOp = Guid.NewGuid(), stalledOp = Guid.NewGuid(), offOp = Guid.NewGuid(), retriedOp = Guid.NewGuid();
        var blockedAt = now.AddHours(-2);
        var failedAt = now.AddHours(-1);
        var stalledSince = now.AddHours(-3);
        await using (var database = new ModDbContext(dbPath))
        {
            database.Entries.Add(new Entry
            {
                Id = entryId, MediaType = "series", TmdbId = 9811, Title = "JellyfinMod NM Stopped", TargetLibraryId = libraryId, Monitored = true,
                JellyfinItemId = missing.SeriesId,
                MetadataJson = JsonSerializer.Serialize(new TmdbMetadata("series", 9811, "JellyfinMod NM Stopped", null, null, null, null, null, null, false, null, null,
                    [], [], [], EpisodeRatings: new Dictionary<int, double>(), Cast: [], Status: "Returning Series"))
            });
            foreach (var (id, number) in new[] { (e5, 5), (e6, 6), (e7, 7) })
                database.Episodes.Add(new JellyfinMod.Data.Episode { Id = id, EntryId = entryId, TmdbId = 981100 + number, SeasonNumber = 3, EpisodeNumber = number, Title = "E" + number });
            void Download(Guid operation, Guid requester, Guid episode, string state, string? reason, Action<ImportOperation>? more = null, Guid? retryOf = null)
            {
                var grab = new GrabOperation { RequestedBy = requester, IdempotencyKey = "nm-" + operation.ToString("N"), EntryId = entryId, EpisodeId = episode, State = "accepted" };
                database.GrabOperations.Add(grab);
                var import = new ImportOperation
                {
                    Id = operation, GrabId = grab.Id, EntryId = entryId, EpisodeId = episode, TargetLibraryId = libraryId, InfoHash = operation.ToString("N"),
                    ReleaseTitle = "JellyfinMod NM Release", State = state, Reason = reason, CreatedAt = now.AddDays(-2), UpdatedAt = now, RetryOfId = retryOf
                };
                more?.Invoke(import);
                database.ImportOperations.Add(import);
            }

            // The other user added this title, but the viewer asked for its downloads: those stay the viewer's (nm review P2).
            database.History.Add(new HistoryRecord { EntryId = entryId, EventType = "added", Summary = "Added to library", Data = JsonSerializer.Serialize(new { userId = other.Id }) });
            Download(blockedOp, viewer.Id, e5, ImportStates.Blocked, ImportReasons.DestinationNotWritable);
            Download(failedOp, viewer.Id, e6, ImportStates.Failed, ImportReasons.TorrentMissing, operation => operation.CompletedAt = failedAt);
            Download(stalledOp, other.Id, e7, ImportStates.Waiting, null, operation => (operation.StalledSince, operation.Progress) = (stalledSince, 0.613));
            Download(offOp, viewer.Id, e7, ImportStates.Blocked, ImportReasons.ImportDisabled);
            Download(retriedOp, viewer.Id, e7, ImportStates.Failed, ImportReasons.TorrentMissing, operation => operation.CompletedAt = now);
            // A second title the other user added (as the add writes it), its download stopped and asked for by someone else (automation).
            database.Entries.Add(new Entry
            {
                Id = addedEntry, MediaType = "series", TmdbId = 9812, Title = "JellyfinMod NM Added", TargetLibraryId = libraryId, Monitored = true,
                JellyfinItemId = missing.SeriesId,
                MetadataJson = JsonSerializer.Serialize(new TmdbMetadata("series", 9812, "JellyfinMod NM Added", null, null, null, null, null, null, false, null, null,
                    [], [], [], EpisodeRatings: new Dictionary<int, double>(), Cast: [], Status: "Returning Series"))
            });
            database.History.Add(new HistoryRecord { EntryId = addedEntry, EventType = "added", Summary = "Added to library", Data = JsonSerializer.Serialize(new { userId = other.Id }) });
            var automation = new GrabOperation { RequestedBy = GrabService.AutomationUserId, IdempotencyKey = "nm-added", EntryId = addedEntry, State = "accepted" };
            database.GrabOperations.Add(automation);
            database.ImportOperations.Add(new ImportOperation
            {
                Id = addedOp, GrabId = automation.Id, EntryId = addedEntry, TargetLibraryId = libraryId, InfoHash = addedOp.ToString("N"),
                ReleaseTitle = "JellyfinMod NM Release", State = ImportStates.Failed, Reason = ImportReasons.TorrentMissing, CreatedAt = now.AddDays(-2),
                UpdatedAt = now, CompletedAt = failedAt
            });
            Download(Guid.NewGuid(), viewer.Id, e7, ImportStates.Completed, null, retryOf: retriedOp);
            // The blocked download's records: the newest reason change dates it; another operation's record does not.
            foreach (var (at, operation) in new[] { (now.AddHours(-5), blockedOp), (blockedAt, blockedOp), (now, offOp) })
                database.History.Add(new HistoryRecord
                {
                    EntryId = entryId, EventType = "import_blocked", CreatedAt = at, Summary = "Import stopped",
                    Data = JsonSerializer.Serialize(new { operationId = operation, EpisodeId = e5, reason = "x" })
                });
            await database.SaveChangesAsync();
        }

        static string Attention(JsonElement list) => string.Join(" | ", Of(list, "attention").Select(row => row.GetProperty("detail").GetString()));
        var mine = await List(viewer);
        var rows = Of(mine, "attention");
        Assert(rows.Length == 2, $"The person who asked sees their stopped downloads: blocked and failed, not import turned off or a retried failure: {Attention(mine)}");
        var stopped = rows.Single(row => row.GetProperty("id").GetString() == "attention:" + blockedOp.ToString("N"));
        var failed = rows.Single(row => row.GetProperty("id").GetString() == "attention:" + failedOp.ToString("N"));
        Assert(stopped.GetProperty("detail").GetString() == "S3:E5 · Stopped: The library folder cannot be written." && Text(stopped, "alert") == "Stopped:" &&
            Text(stopped, "mark") == "failed" && stopped.GetProperty("title").GetString() == "JellyfinMod NM Stopped" &&
            Math.Abs((stopped.GetProperty("createdAt").GetDateTime().ToUniversalTime() - blockedAt).TotalSeconds) < 1 && stopped.GetProperty("unread").GetBoolean() &&
            Text(stopped, "entryId") is not null && Text(stopped, "itemId") is not null,
            $"A blocked download says why in the queue's words, marked failed, dated by its newest import_blocked record: {stopped}");
        Assert(failed.GetProperty("detail").GetString() == "S3:E6 · Failed: The download client no longer has this torrent." && Text(failed, "alert") == "Failed:" &&
            Math.Abs((failed.GetProperty("createdAt").GetDateTime().ToUniversalTime() - failedAt).TotalSeconds) < 1,
            $"A failed download is dated by when it failed: {failed}");
        var theirs = await List(other);
        var added = Of(theirs, "attention").Where(row => Text(row, "id") == "attention:" + addedOp.ToString("N")).ToArray();
        Assert(added.Length == 1 && added[0].GetProperty("title").GetString() == "JellyfinMod NM Added" && Text(added[0], "alert") == "Failed:",
            $"The person who added a title sees its stopped download though automation asked for it: {Attention(theirs)}");
        var stalled = Of(theirs, "attention").Where(row => Text(row, "id") != "attention:" + addedOp.ToString("N")).ToArray();
        Assert(stalled.Length == 1 && stalled[0].GetProperty("detail").GetString() == "S3:E7 · Stalled at 61 %: no progress for a day" &&
            Text(stalled[0], "mark") == "stalled" && Text(stalled[0], "alert") is null &&
            Math.Abs((stalled[0].GetProperty("createdAt").GetDateTime().ToUniversalTime() - stalledSince).TotalSeconds) < 1,
            $"Another user sees their own stalled download, not the viewer's, though they added the title, dated since it stalled: {Attention(theirs)}");
        Assert(Of(await List(viewer), "attention").All(row => Text(row, "id") != "attention:" + addedOp.ToString("N")),
            "A user who neither added the title nor asked for its download does not see it");
        Assert(Of(await List(viewer, admin: true), "attention").Length == 4, "An administrator sees every stopped download");
        // A Needs Attention row read by one person (nm read state) stays unread for everyone else.
        var attentionId = "attention:" + addedOp.ToString("N");
        using (var client = new HttpClient { BaseAddress = new Uri(address) })
        {
            client.DefaultRequestHeaders.Add("X-Smoke-User", other.Id.ToString());
            using var content = new StringContent(JsonSerializer.Serialize(new { ids = new[] { attentionId } }), System.Text.Encoding.UTF8, "application/json");
            using var answer = await client.PostAsync("/JellyfinMod/Notifications/Read", content);
            Assert(answer.StatusCode == HttpStatusCode.NoContent, $"Reading a Needs Attention row answers 204: {(int)answer.StatusCode}");
        }

        static bool UnreadOf(JsonElement list, string id) => Of(list, "attention").Single(row => Text(row, "id") == id).GetProperty("unread").GetBoolean();
        Assert(!UnreadOf(await List(other), attentionId) && UnreadOf(await List(viewer, admin: true), attentionId),
            "A Needs Attention row read by the person who added the title stays unread for an administrator");
        Assert(Of(await List(blocked, admin: true), "attention").Length == 0, "An administrator without the library sees none");
        Assert(Of(await List(blocked), "attention").Length == 0, "A user who asked for none sees none");

        // A condition: restart pending, as the host reports it.
        static JsonElement? Restart(JsonElement list) =>
            Of(list, "system").Where(row => row.GetProperty("title").GetString() == "Restart Jellyfin to finish").Cast<JsonElement?>().FirstOrDefault();
        Assert(Restart(await List(viewer, admin: true)) is null, "No restart row while none is pending");
        PendingRestart = true;
        await Checks.CheckAsync(CancellationToken.None);
        var first = Restart(await List(viewer, admin: true));
        Assert(first is { } found && found.GetProperty("unread").GetBoolean() && Text(found, "href") == "#/dashboard" && Text(found, "icon") == "refresh",
            $"A pending restart writes its row, new, opening the Dashboard: {first}");
        Assert(Restart(await List(viewer)) is null, "A user who is not an administrator does not see it");
        using (var client = new HttpClient { BaseAddress = new Uri(address) })
        {
            client.DefaultRequestHeaders.Add("X-Smoke-User", viewer.Id.ToString());
            (await client.PostAsync("/JellyfinMod/Notifications/Read", null)).Dispose();
        }

        var held = Restart(await List(viewer, admin: true));
        Assert(held is { } kept && Text(kept, "id") == Text(first!.Value, "id") && kept.GetProperty("createdAt").GetDateTime() == first.Value.GetProperty("createdAt").GetDateTime() &&
            !kept.GetProperty("unread").GetBoolean(), $"While it holds the row stays, dated when it was first found, and is not new again: {held}");
        await using (var database = new ModDbContext(dbPath))
        {
            var row = await database.Notifications.SingleAsync(value => value.Key == "system:condition.restart");
            row.CreatedAt = DateTime.UtcNow.AddDays(-31);
            await database.SaveChangesAsync();
        }

        await Checks.CheckAsync(CancellationToken.None);
        var again = Restart(await List(viewer, admin: true));
        Assert(again is { } renewed && renewed.GetProperty("unread").GetBoolean() &&
            DateTime.UtcNow - renewed.GetProperty("createdAt").GetDateTime().ToUniversalTime() < TimeSpan.FromMinutes(1),
            $"A condition still there after the 30 days kept is dated again and new once more: {again}");
        PendingRestart = false;
        await Checks.CheckAsync(CancellationToken.None);
        Assert(Restart(await List(viewer, admin: true)) is null, "The row goes when the condition clears");

        // Phase 14's Trakt rows, written the way TraktAccounts writes them: the person's sign-in row and the administrators' Trakt
        // rows all draw the link glyph (the approved read-state mockup), each with its code.
        await using (var database = new ModDbContext(dbPath))
        {
            await NotificationStore.SystemAsync(database, "trakt", "JellyfinMod NM Trakt Person", "", userId: viewer.Id, href: "#/catalog/trakt");
            await NotificationStore.SystemAsync(database, "trakt-stock-on", "JellyfinMod NM Trakt Admins", "", section: "trakt");
        }

        JsonElement TraktRow(JsonElement list, string title) => Of(list, "system").Single(row => row.GetProperty("title").GetString() == title);
        var traktList = await List(viewer, admin: true);
        Assert(Text(TraktRow(traktList, "JellyfinMod NM Trakt Person"), "icon") == "link" && Text(TraktRow(traktList, "JellyfinMod NM Trakt Admins"), "icon") == "link" &&
            Text(TraktRow(traktList, "JellyfinMod NM Trakt Person"), "code") == "trakt" && Text(TraktRow(traktList, "JellyfinMod NM Trakt Admins"), "code") == "trakt-stock-on",
            $"Trakt's rows draw the link glyph, each with its code (a person's without the person): {traktList}");
        await using (var database = new ModDbContext(dbPath))
        {
            Assert(!await database.Notifications.AnyAsync(row => row.Key == "system:condition.restart"), "A cleared condition's row is deleted");
            database.History.RemoveRange(database.History.Where(row => row.EntryId == entryId || row.EntryId == addedEntry));
            database.ImportOperations.RemoveRange(database.ImportOperations.Where(row => row.EntryId == entryId || row.EntryId == addedEntry));
            await database.SaveChangesAsync();
            database.GrabOperations.RemoveRange(database.GrabOperations.Where(row => row.EntryId == entryId || row.EntryId == addedEntry));
            database.Notifications.RemoveRange(database.Notifications);
            database.NotificationsSeen.RemoveRange(database.NotificationsSeen);
            database.NotificationReads.RemoveRange(database.NotificationReads);
            database.Episodes.RemoveRange(database.Episodes.Where(row => row.EntryId == entryId));
            database.Entries.RemoveRange(database.Entries.Where(row => row.Id == entryId || row.Id == addedEntry));
            await database.SaveChangesAsync();
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

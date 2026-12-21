using System.Net.Http.Json;
using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using JellyfinMod;
using JellyfinMod.Data;
using JellyfinMod.Services;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Russian and Ukrainian tracker names (P4.FU22, user 2026-10-25): a release is the title when the title stands in its name
/// as whole words and, for a film, the year follows it; quality is read from the whole name; full discs are refused; a
/// remux is a remux whatever other words it carries. Every title below is a real one, as RuTracker, Kinozal, Mazepa, 1337x
/// and Uindex returned it through Prowlarr on 2026-10-25, except the two marked as the tracker's own Cyrillic season form
/// (Prowlarr rewrites it to S1E1-4) and the one marked as a scene full-disc name. Real Kestrel host, HTTP, serializer,
/// migrations, SQLite and a text-only Torznab boundary over real HTTP.
/// </summary>
internal static class TrackerTitleScenarios
{
    public static async Task RunAsync(string folder, CapturingLoggerProvider logs)
    {
        var media = Path.Combine(folder, "tracker-media");
        foreach (var directory in new[] { "movies", "movies2", "tv", "far" }) Directory.CreateDirectory(Path.Combine(media, directory));
        var world = new World
        {
            Admin = new User("tadmin", "auth", "reset") { Id = Guid.NewGuid() },
            SecondAdmin = new User("tadmin2", "auth", "reset") { Id = Guid.NewGuid() },
            RestrictedAdmin = new User("ttv", "auth", "reset") { Id = Guid.NewGuid() },
            Ordinary = new User("tviewer", "auth", "reset") { Id = Guid.NewGuid() },
            Movies = new TestLibrary { Id = Guid.NewGuid(), CollectionType = Jellyfin.Data.Enums.CollectionType.movies, Location = Path.Combine(media, "movies") },
            Movies2 = new TestLibrary { Id = Guid.NewGuid(), CollectionType = Jellyfin.Data.Enums.CollectionType.movies, Location = Path.Combine(media, "movies2") },
            Tv = new TestLibrary { Id = Guid.NewGuid(), CollectionType = Jellyfin.Data.Enums.CollectionType.tvshows, Location = Path.Combine(media, "tv") },
            Far = new TestLibrary { Id = Guid.NewGuid(), CollectionType = Jellyfin.Data.Enums.CollectionType.movies, Location = Path.Combine(media, "far") },
            Folder = folder
        };

        var dbPath = Path.Combine(folder, "tracker-titles.db");
        await using var torznab = new TorznabBoundary();
        await torznab.StartAsync();
        var inception = Guid.NewGuid();
        var matrix = Guid.NewGuid();
        var adolescence = Guid.NewGuid();
        var peepShow = Guid.NewGuid();
        await using (var host = await PluginHost.StartAsync(world, dbPath, new ShiftedTimeProvider(), logs, TimeSpan.FromSeconds(2), new PluginConfiguration()))
        {
            using var admin = host.Client(world.Admin, true);
            await using (var database = new ModDbContext(dbPath))
            {
                var added = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
                string Metadata(string type, int tmdb, string title, int year, string? imdb, int runtime) => JsonSerializer.Serialize(new TmdbMetadata(
                    type, tmdb, title, new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc), null, null, null, imdb, null, false, null, runtime, [], [], [],
                    OriginalTitle: title));
                foreach (var (id, tmdb, imdb, title, year, runtime) in new[]
                         {
                             (inception, 27205, "tt1375666", "Inception", 2010, 148), (matrix, 603, "tt0133093", "The Matrix", 1999, 136)
                         })
                {
                    var metadata = Metadata("movie", tmdb, title, year, imdb, runtime);
                    await database.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO Entries (Id, MediaType, TmdbId, ImdbId, Title, Year, MetadataJson, State, Monitored, AddedAt, TargetLibraryId, RetentionPolicy)
                        VALUES ({id}, 'movie', {tmdb}, {imdb}, {title}, {year}, {metadata}, 0, 1, {added}, {world.Movies.Id}, 0)
                        """);
                }

                foreach (var (id, tmdb, title, year, episodes) in new[] { (adolescence, 249042, "Adolescence", 2025, 4), (peepShow, 815, "Peep Show", 2003, 6) })
                {
                    var metadata = Metadata("series", tmdb, title, year, null, 45);
                    await database.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO Entries (Id, MediaType, TmdbId, Title, Year, MetadataJson, State, Monitored, AddedAt, TargetLibraryId, RetentionPolicy)
                        VALUES ({id}, 'series', {tmdb}, {title}, {year}, {metadata}, 0, 1, {added}, {world.Tv.Id}, 0)
                        """);
                    var aired = new DateTime(year, 3, 1, 0, 0, 0, DateTimeKind.Utc);
                    for (var episode = 1; episode <= episodes; episode++)
                        await database.Database.ExecuteSqlInterpolatedAsync($"""
                            INSERT INTO Episodes (Id, EntryId, TmdbId, SeasonNumber, EpisodeNumber, Title, RuntimeMinutes, Monitored, State, AirDate)
                            VALUES ({Guid.NewGuid()}, {id}, {tmdb * 100 + episode}, 1, {episode}, 'Episode', 45, 1, 0, {aired})
                            """);
                }
            }

            // Text-only, as Prowlarr's RuTracker, Kinozal and Mazepa definitions are: no ids, so identity is the name alone.
            var feed = new IndexerScript { ApiKey = "tracker-key", Caps = TorznabBoundary.Caps("q", "q") };
            torznab.Indexers["trackers"] = feed;
            var indexer = await ReadAsync(await admin.PostAsJsonAsync("/JellyfinMod/Settings/Indexers", new
            {
                name = "Trackers", baseUrl = new Uri(torznab.Address, "/trackers/api").ToString(), enabled = true, categories = new[] { 2000, 5000 },
                priority = 1, minIntervalSeconds = 0, apiKey = new { action = "replace", value = feed.ApiKey }
            }), 201, "The tracker scenario's indexer is created");
            Assert((await ReadAsync(await admin.PostAsync($"/JellyfinMod/Settings/Indexers/{indexer.GetProperty("id").AsGuid()}/Test", null), 200,
                "The tracker scenario's indexer is verified")).GetProperty("ok").GetBoolean(), "The tracker scenario's indexer answers its capabilities");

            FeedItem Row(string title, int category) => new(title, title, new Uri(torznab.Address, "/dl/none").ToString(), 20_000_000_000, 25, new(),
                Categories: [category]);

            JsonElement lastSearch = default;
            async Task<Dictionary<string, JsonElement>> SearchAsync(string step, string query, List<FeedItem> items, params (string Title, int Category)[] rows)
            {
                items.Clear();
                items.AddRange(rows.Select(row => Row(row.Title, row.Category)));
                var search = await ReadAsync(await admin.GetAsync("/JellyfinMod/Releases?" + query), 200, step);
                lastSearch = search;
                var candidates = search.GetProperty("candidates").EnumerateArray().ToDictionary(row => row.GetProperty("rawTitle").GetString()!);
                Assert(candidates.Count == rows.Length, step + ": every row is evaluated: " + candidates.Count);
                return candidates;
            }

            static string Codes(JsonElement row) => string.Join(",", row.GetProperty("rejections").EnumerateArray().Select(item => item.GetProperty("code").GetString()));
            static void Eligible(Dictionary<string, JsonElement> rows, string title, string quality, string identity, string? rip = null)
            {
                var row = rows[title];
                var parsed = row.GetProperty("parsed");
                Assert(row.GetProperty("eligible").GetBoolean() && parsed.GetProperty("quality").GetString() == quality &&
                    row.GetProperty("match").GetProperty("identity").GetString() == identity && parsed.GetProperty("rip").GetString() == rip,
                    $"{title} is eligible as {quality} ({identity}, rip {rip ?? "none"}): {Codes(row)} {parsed.GetRawText()}");
            }

            static void Rejected(Dictionary<string, JsonElement> rows, string title, string code) => Assert(!rows[title].GetProperty("eligible").GetBoolean() &&
                rows[title].GetProperty("rejections").EnumerateArray().Any(item => item.GetProperty("code").GetString() == code),
                $"{title} is rejected as {code}: {Codes(rows[title])}");

            // ---- A film: the original title after the local one, the year after the title, quality inside the brackets.
            const string ruRemux = "Начало / Inception [2010, США, Великобритания, фантастика, боевик, триллер, драма, детектив, UHD BDRemux 2160p, HDR10, Dolby Vision] [Hybrid] Dub + 2x DVO + 2x AVO + VO + Dub (Ukr) + Original (Eng) + )";
            const string ruUhdRip = "Начало / Inception [2010, США, Великобритания, фантастика, боевик, триллер, драма, детектив, UHD BDRip 1080p, HDR10, Dolby Vision] [Hybrid] Dub + 3x DVO + 2x AVO + VO + 2x Ukr + Original (Eng) + )";
            const string ruDisc = "Начало / Inception [2010, США, Великобритания, фантастика, боевик, триллер, драма, UHD BR-DISK 2160p] Dub + Original Eng";
            const string uaRemux = "Початок / Inception (2010) UHD BDRemux 4K 2160p HDR H.265 2xUkr/Eng | Sub Ukr/Eng";
            const string uaRip = "Початок / Inception (2010) BDRip 1080p 2xUkr/Eng | Sub Ukr/Eng";
            const string uaTalk = "Початок / Inception - обговорення фільму (2015) HDTV";
            const string kzRip = "Inception 2010 DUB, 2 x DVO, Sub 4K, HEVC, SDR BDRip 2160p - RUSSIAN";
            const string kzShort = "Inception: The Cobol Job 2010 2 x VO, Sub BDRip 1080p - RUSSIAN";
            const string kzDisc = "Inception 2010 DUB, Sub 4K, HEVC, HDR  BR-DISK 2160p - RUSSIAN";
            const string uindexCut = "Inception 2010 UHD BluRay 2160p DTS-HD MA 5 1 DV HEVC HYBRID REMU...";
            const string fullRemux = "Inception 2010 UHD BluRay 2160p DTS HD MA 5 1 DV HEVC HYBRID REMUX-FraMeSToR";
            const string scene = "Inception 2010 1080p BluRay HEVC x265 5.1 BONE";
            // The one name here not seen on a tracker: the scene form of a full UHD disc.
            const string sceneDisc = "Inception.2010.COMPLETE.UHD.BLURAY-SURCODE";
            var rows = await SearchAsync("Inception from Russian, Ukrainian and scene trackers", $"entryId={inception}", feed.MovieItems,
                (ruRemux, 2045), (ruUhdRip, 2040), (ruDisc, 2045), (uaRemux, 2045), (uaRip, 2040), (uaTalk, 5000), (kzRip, 2000), (kzShort, 5000),
                (kzDisc, 2000), (uindexCut, 2000), (fullRemux, 2000), (scene, 2000), (sceneDisc, 2000));
            Eligible(rows, ruRemux, "remux-2160p", "title");
            Eligible(rows, ruUhdRip, "bluray-1080p", "title", "BDRip");
            Eligible(rows, uaRemux, "remux-2160p", "title");
            Eligible(rows, uaRip, "bluray-1080p", "title", "BDRip");
            Eligible(rows, kzRip, "bluray-2160p", "title", "BDRip");
            Eligible(rows, uindexCut, "remux-2160p", "title");
            Eligible(rows, fullRemux, "remux-2160p", "title");
            Eligible(rows, scene, "bluray-1080p", "title");
            Rejected(rows, kzShort, "title_mismatch");
            Rejected(rows, uaTalk, "title_mismatch");
            foreach (var disc in new[] { ruDisc, kzDisc, sceneDisc })
            {
                Rejected(rows, disc, "full_disc");
                Assert(rows[disc].GetProperty("parsed").GetProperty("source").GetString() == "disc" &&
                    rows[disc].GetProperty("parsed").GetProperty("quality").ValueKind == JsonValueKind.Null &&
                    rows[disc].GetProperty("rejections").EnumerateArray().Single(item => item.GetProperty("code").GetString() == "full_disc")
                        .GetProperty("message").GetString() == "Full disc releases cannot be imported.",
                    $"{disc} is a full disc with no quality tier, refused as one: {rows[disc].GetRawText()}");
            }

            Assert(rows[sceneDisc].GetProperty("rejections").EnumerateArray().All(item => item.GetProperty("code").GetString() != "media_type_mismatch"),
                "COMPLETE UHD BLURAY names a disc, not a complete-series pack");

            // ---- Sequels, collections and other works stay out; the film itself passes on every tracker.
            const string ruMatrix = "Матрица / The Matrix [1999, США, фантастика, BDRemux 1080p] Dub + 3х MVO + 3х DVO + 8х AVO + VO + Original (Eng) + )";
            const string ruReloaded = "Матрица: Перезагрузка / The Matrix Reloaded [2003, США, Австралия, фантастика, боевик, BDRemux 1080p] Dub + 2x MVO + 4x DVO + 5x AVO + Original (Eng) + )";
            const string ruResurrections = "Матрица: Воскрешение / The Matrix Resurrections [2021, США, фантастика, боевик, WEB-DL 2160p, HDR10] [Локализованный видеоряд] Dub + Original (Eng) + )";
            const string uaMatrix = "Матриця / The Matrix (1999) UHD BDRemux 2160p 4K HDR H.265 3xUkr/Eng | Sub Ukr/Eng";
            const string uaTrilogy = "Матриця: Трилогія / The Matrix: Trilogy (1999-2003) BDRemux 1080p [Remastered] 3xUkr/Eng | Sub Ukr/Eng";
            const string uaTrilogyShort = "Матриця / The Matrix: Trilogy (1999-2003) BDRip 720р Ukr/Eng | Sub Ukr/Eng";
            const string kzMatrix = "The Matrix (Remastered) 1999 DUB, 3 x MVO, 3 x DVO, 9 x AVO, Sub Blu-Ray Remux 1080p - RUSSIAN";
            const string kzCollection = "The Matrix 1999-2021 DUB HEVC, HDR BDRip 1080p - RUSSIAN";
            const string kzReloaded = "The Matrix: Reloaded (Remastered) 2003 DUB, 2 x MVO, 5 x DVO, 6 x AVO, Sub Blu-Ray Remux 1080p - RUSSIAN";
            const string uindexMatrix = "The Matrix 1999 UHD BluRay 2160p TrueHD Atmos 7 1 DV HEVC REMUX-F...";
            const string sceneMatrix = "The.Matrix.1999.1080p.UHD.BluRay.DD+.71.HDR.x265-TaurohtaR.mkv";
            const string song = "(Drum & Bass) [WEB] Cold FX - The Matrix - 2026, FLAC (tracks), lossless";
            const string pack = "[PACK] The Matrix 4K UHD Collection (1999 2003) (2160p HDR BDRip x265 10bit DTS) [4KLiGHT]";
            rows = await SearchAsync("The Matrix and its sequels", $"entryId={matrix}", feed.MovieItems, (ruMatrix, 2040), (ruReloaded, 2040),
                (ruResurrections, 2045), (uaMatrix, 2045), (uaTrilogy, 2040), (uaTrilogyShort, 2040), (kzMatrix, 2000), (kzCollection, 2000),
                (kzReloaded, 2000), (uindexMatrix, 2000), (sceneMatrix, 2000), (song, 3040), (pack, 2000));
            Eligible(rows, ruMatrix, "remux-1080p", "title");
            Eligible(rows, uaMatrix, "remux-2160p", "title");
            Eligible(rows, kzMatrix, "remux-1080p", "title");
            Eligible(rows, uindexMatrix, "remux-2160p", "title");
            Eligible(rows, sceneMatrix, "bluray-1080p", "title");
            foreach (var other in new[] { ruReloaded, ruResurrections, uaTrilogy, uaTrilogyShort, kzReloaded, pack })
                Rejected(rows, other, "title_mismatch");
            Rejected(rows, kzCollection, "year_mismatch");
            Assert(rows[kzCollection].GetProperty("rejections").EnumerateArray().Any(item =>
                    item.GetProperty("message").GetString() == "The release spans 1999–2021, a collection, not one film."),
                "A year range after the title is a collection: " + Codes(rows[kzCollection]));
            Assert(!rows[song].GetProperty("eligible").GetBoolean(), "A song called The Matrix is not the film: " + Codes(rows[song]));

            // ---- A season: S1E1-4 of 4 (RuTracker through Prowlarr), (S1) (Mazepa), Season 1 (1337x), and the tracker's own
            // "Сезон: 1 / Серии: 1-4 из 4" (the two names with it are that form, not seen through Prowlarr); a shorter range or one without its total stays several episodes, not a pack.
            const string ruSeason = "Переходный возраст / Adolescence / S1E1-4 of 4 [2025, Великобритания, Драма, триллер, WEB-DL 1080p] 4 x + Ukr Dub (Postmodern) + Original + )";
            const string uaSeason = "Юнацтво / Adolescence (S1) (2025) WEB-DL 1080p Ukr/Eng";
            const string enSeason = "[moon] Adolescence   Season 1 1080p WEBRip x265 AC3 MultiSubs";
            const string kzEpisodes = "Adolescence - S1E1-4 - 2025  4 x MVO, Sub WEBDL 1080p - RUSSIAN";
            const string ruOwnSeason = "Переходный возраст / Adolescence / Сезон: 1 / Серии: 1-4 из 4 [2025, Великобритания, драма, WEB-DL 1080p]";
            const string ruOwnPart = "Переходный возраст / Adolescence / Сезон: 1 / Серии: 1-3 из 4 [2025, Великобритания, драма, WEB-DL 1080p]";
            const string otherSeries = "Взрослеть на полную / Big Time Adolescence [2019, США, драма, комедия, WEB-DL 1080p] Dub (Пифагор (iTunes)) + Original Eng";
            // A tracker that counts the season shorter than the catalog does (Astra review, finding 12): "S1E1-3 of 3" and "Серии: 1-3 из 3"
            // are whole seasons by the tracker's own count, yet hold episodes 1 to 3 only, not the catalog's fourth.
            const string ruShortSeason = "Переходный возраст / Adolescence / S1E1-3 of 3 [2025, Великобритания, Драма, WEB-DL 1080p]";
            const string ruOwnShort = "Переходный возраст / Adolescence / Сезон: 1 / Серии: 1-3 из 3 [2025, Великобритания, драма, WEB-DL 1080p]";
            rows = await SearchAsync("Adolescence season 1", $"entryId={adolescence}&scope=season&seasonNumber=1", feed.TvItems, (ruSeason, 5040),
                (uaSeason, 5040), (enSeason, 5000), (kzEpisodes, 5000), (ruOwnSeason, 5040), (ruOwnPart, 5040), (otherSeries, 2040),
                (ruShortSeason, 5040), (ruOwnShort, 5040));
            foreach (var (title, quality) in new[] { (ruSeason, "webdl-1080p"), (uaSeason, "webdl-1080p"), (enSeason, "webrip-1080p"), (ruOwnSeason, "webdl-1080p") })
            {
                Eligible(rows, title, quality, "title_without_year");
                var parsed = rows[title].GetProperty("parsed");
                Assert(parsed.GetProperty("seasonPack").GetBoolean() && parsed.GetProperty("seasonNumber").GetInt32() == 1,
                    $"{title} is a pack of season 1: {parsed.GetRawText()}");
            }

            // A run of two or more of the season's episodes is a partial pack (Get a Release, 2026-12-13): listed, never rejected as
            // "not a pack", with its own count against the season's episodes (the picker's "3 of 4").
            Eligible(rows, kzEpisodes, "webdl-1080p", "title_without_year");
            Eligible(rows, ruOwnPart, "webdl-1080p", "title_without_year");
            Assert(rows[ruOwnPart].GetProperty("parsed").GetProperty("episodeNumbers").EnumerateArray().Select(value => value.GetInt32()).SequenceEqual([1, 2, 3]),
                "Серии: 1-3 из 4 names three episodes");
            static int Holds(JsonElement row) => row.GetProperty("coverage").GetProperty("missing").GetInt32() + row.GetProperty("coverage").GetProperty("held").GetInt32();
            Assert(Holds(rows[ruOwnPart]) == 3 && Holds(rows[kzEpisodes]) == 4 && Holds(rows[ruOwnSeason]) == 4 &&
                rows[ruOwnPart].GetProperty("coverage").GetProperty("seasons").EnumerateArray().Single().GetInt32() == 1,
                $"A partial pack counts the episodes it holds, a whole season all four: {rows[ruOwnPart].GetProperty("coverage").GetRawText()} " +
                $"{rows[kzEpisodes].GetProperty("coverage").GetRawText()}");
            foreach (var title in new[] { ruShortSeason, ruOwnShort })
            {
                var parsed = rows[title].GetProperty("parsed");
                Assert(parsed.GetProperty("seasonPack").GetBoolean() &&
                    parsed.GetProperty("packEpisodes").EnumerateArray().Select(value => value.GetInt32()).SequenceEqual([1, 2, 3]) && Holds(rows[title]) == 3,
                    $"A tracker's whole season of three holds three of the catalog's four episodes, not all four: {parsed.GetRawText()} " +
                    rows[title].GetProperty("coverage").GetRawText());
            }

            Assert(lastSearch.GetProperty("target").GetProperty("seasonEpisodes").GetInt32() == 4,
                "A season search says how many episodes the season has: " + lastSearch.GetProperty("target").GetRawText());
            // Quality first, then coverage: the three 1080p WEB-DL whole-season packs come before the partial 1-3 of 4.
            var order = lastSearch.GetProperty("candidates").EnumerateArray().Select(row => row.GetProperty("rawTitle").GetString()).ToList();
            Assert(order.IndexOf(ruSeason) < order.IndexOf(ruOwnPart) && order.IndexOf(ruOwnSeason) < order.IndexOf(ruOwnPart) &&
                order.IndexOf(kzEpisodes) < order.IndexOf(ruOwnPart) && order.IndexOf(ruOwnPart) < order.IndexOf(enSeason),
                "Within one quality the release that fills more episodes comes first; a lower quality comes after: " + string.Join(" | ", order));
            Assert(!rows[otherSeries].GetProperty("eligible").GetBoolean(), "Big Time Adolescence is not Adolescence: " + Codes(rows[otherSeries]));

            // A pack of season 1 out of a run of seasons: the right season matches; another season, a partial one and an
            // episode marked "Серия: 3 из 6" do not.
            const string psSeasonOne = "Пип Шоу / Peep Show / S1E1-6 (6) (Jeremy Wooding) [2003, Великобритания, Комедия, SATRip]";
            const string psSeasonTwo = "Пип Шоу / Peep Show / S2E1-6 (6) (Tristram Shapeero) [2004, Великобритания, Комедия, SATRip]";
            const string psPartial = "Пип шоу / Peep Show / S1E1-4 (6) / [2003-2009, Великобритания, комедия, DVDRip]";
            const string psEpisode = "Пип шоу / Peep show / S3 / Серия: 3 из 6 (Tristram Shapeero) [2005, Великобритания, Ситком, HDTV-AVC] Original + rus )";
            const string psRun = "Peep.Show.S01E01-E05.1080p.WEB-DL.DDP5.1.H.264-GRP";
            rows = await SearchAsync("Peep Show season 1", $"entryId={peepShow}&scope=season&seasonNumber=1", feed.TvItems, (psSeasonOne, 5020),
                (psSeasonTwo, 5020), (psPartial, 5020), (psEpisode, 5020), (psRun, 5020));
            Assert(Holds(rows[psRun]) == 5 &&
                rows[psRun].GetProperty("parsed").GetProperty("episodeNumbers").GetArrayLength() == 5,
                "S01E01-E05 is the run of episodes 1 to 5, a partial pack of 5 of season 1's 6: " + rows[psRun].GetRawText());
            // The title, the season and the pack all match; only SATRip (a satellite copy of no stated resolution) is unknown.
            Assert(Codes(rows[psSeasonOne]) == "quality_unknown" && rows[psSeasonOne].GetProperty("parsed").GetProperty("seasonPack").GetBoolean(),
                "Peep Show S1E1-6 (6) is the season 1 pack, refused only for its unknown quality: " + Codes(rows[psSeasonOne]));
            Rejected(rows, psSeasonTwo, "season_mismatch");
            Assert(Codes(rows[psPartial]) == "quality_unknown" && Holds(rows[psPartial]) == 4,
                "Peep Show S1E1-4 (6) is a partial pack of season 1, 4 of its 6 episodes, refused only for its unknown quality: " + Codes(rows[psPartial]));
            Rejected(rows, psEpisode, "not_a_pack");
            Assert(rows[psEpisode].GetProperty("rejections").EnumerateArray().Any(item => item.GetProperty("code").GetString() == "not_a_pack" &&
                    item.GetProperty("message").GetString() == "One episode (S3:E3), not a pack."),
                "One episode names itself as the reason it is not a pack: " + rows[psEpisode].GetProperty("rejections").GetRawText());
            Assert(rows[psEpisode].GetProperty("parsed").GetProperty("seasonNumber").GetInt32() == 3 &&
                rows[psEpisode].GetProperty("parsed").GetProperty("episodeNumbers").EnumerateArray().Single().GetInt32() == 3,
                "S3 / Серия: 3 из 6 is episode 3 of season 3");

            // ---- Hard-coded audit, findings 4, 13, 14 and 15: a numbering is read component by component. A repeated season, a list
            // and a range mixed with a list name every episode; a backwards range or a second season leaves the release unnumbered,
            // never its first episode alone; one-digit cross numbering is read; an episode list the parser cannot read is not the
            // whole season. Before, the first three read as episode 1 (or 1, 3, 5), the next two as episode 3 and episode 1. A cross
            // number keeps two episode digits, so a DVD's 16x9 picture shape is no episode.
            static int[] Episodes(JsonElement row) => row.GetProperty("parsed").GetProperty("episodeNumbers").EnumerateArray().Select(value => value.GetInt32()).ToArray();
            const string psRepeated = "Peep.Show.S01E01-S01E02.1080p.WEB-DL-GRP";
            const string psPlus = "Peep.Show.S01E01+E02.1080p.WEB-DL-GRP";
            const string psMixed = "Peep.Show.S01E01-E03E05.1080p.WEB-DL-GRP";
            const string psBackwards = "Peep.Show.S01E03-E01.1080p.WEB-DL-GRP";
            const string psTwoSeasons = "Peep.Show.S01E06-S02E01.1080p.WEB-DL-GRP";
            const string psCross = "Peep.Show.1x01-03.1080p.WEB-DL-GRP";
            const string psUkrList = "Пип шоу / Peep Show / Сезон 1 / Серії 1–3 з 6 [2003, WEB-DL 1080p]";
            const string psListed = "Пип шоу / Peep Show / Сезон: 1 / Серии: 1, 3, 5 из 6 [2003, WEB-DL 1080p]";
            // Astra re-review, P2 5: a numbering written in full on both sides of a dash, with spaces round it or a repeated season,
            // names both episodes; a title or a quality after " - " names none. Before, the first two read as episode 1 alone.
            const string psSpaced = "Peep.Show.S01E01 - S01E02.1080p.WEB-DL-GRP";
            const string psCrossRepeated = "Peep.Show.1x01-1x02.1080p.WEB-DL-GRP";
            const string psTitled = "Peep Show S01E01 - Warring Factions 1080p WEB-DL-GRP";
            // Astra re-review 3, P1 3: spaces on one side of the dash only, before an explicit episode, name both episodes too; a
            // quality or a title after such a dash names none. Before, the first three read as episode 1 alone.
            const string psSpacedAfter = "Peep.Show.S01E01- S01E02.1080p.WEB-DL-GRP";
            const string psSpacedBefore = "Peep.Show.S01E01 -S01E02.1080p.WEB-DL-GRP";
            const string psCrossSpaced = "Peep.Show.1x01- 1x02.1080p.WEB-DL-GRP";
            const string psQualityAfter = "Peep Show S01E01- 720p WEB-DL-GRP";
            const string psTitledAfter = "Peep Show S01E01 -Warring Factions 1080p WEB-DL-GRP";
            rows = await SearchAsync("Peep Show numbering read component by component", $"entryId={peepShow}&scope=season&seasonNumber=1", feed.TvItems,
                (psRepeated, 5040), (psPlus, 5040), (psMixed, 5040), (psBackwards, 5040), (psTwoSeasons, 5040), (psCross, 5040), (psUkrList, 5040),
                (psListed, 5040), (psSpaced, 5040), (psCrossRepeated, 5040), (psTitled, 5040), (psSpacedAfter, 5040), (psSpacedBefore, 5040),
                (psCrossSpaced, 5040), (psQualityAfter, 5040), (psTitledAfter, 5040));
            foreach (var (title, expected) in new[]
                     {
                         (psRepeated, new[] { 1, 2 }), (psPlus, new[] { 1, 2 }), (psMixed, new[] { 1, 2, 3, 5 }), (psBackwards, Array.Empty<int>()),
                         (psTwoSeasons, Array.Empty<int>()), (psCross, new[] { 1, 2, 3 }), (psUkrList, new[] { 1, 2, 3 }), (psListed, Array.Empty<int>()),
                         (psSpaced, new[] { 1, 2 }), (psCrossRepeated, new[] { 1, 2 }), (psTitled, new[] { 1 }),
                         (psSpacedAfter, new[] { 1, 2 }), (psSpacedBefore, new[] { 1, 2 }), (psCrossSpaced, new[] { 1, 2 }),
                         (psQualityAfter, new[] { 1 }), (psTitledAfter, new[] { 1 })
                     })
                Assert(Episodes(rows[title]).SequenceEqual(expected) && !rows[title].GetProperty("parsed").GetProperty("seasonPack").GetBoolean() &&
                    rows[title].GetProperty("parsed").GetProperty("seasonNumber").GetInt32() == 1,
                    $"{title} names episodes [{string.Join(",", expected)}] of season 1 and is no whole season: {rows[title].GetProperty("parsed").GetRawText()}");
            foreach (var title in new[] { psBackwards, psTwoSeasons, psListed })
                Rejected(rows, title, "ambiguous_numbering");

            // ---- Hard-coded audit, findings 16 to 20: quality words are read the same in any case and form. "Madame Web" keeps its
            // HDTV source and its year; an upper-case 1080P is 1080p, not the UHD word's 2160p; H 265 is H.265, an unknown codec
            // stays unknown; Ukrainian audio and subtitle lists are languages; a channel layout belongs to its own track only.
            const string madameWeb = "Madame.Web.2024.1080p.HDTV.x264-GRP";
            const string upperP = "Inception 2010 UHD BDRip 1080P x265-GRP";
            const string spacedCodec = "Inception.2010.1080p.BluRay.H 265-GRP";
            const string secondTrack = "Inception 2010 BluRay 1080p TrueHD Atmos + AAC 2.0-GRP";
            const string spacedLayout = "Inception 2010 BluRay 1080p DTS-HD MA 5 1-GRP";
            const string aspect = "Inception.2010.DVDRip.16x9.XviD-GRP";
            // Astra re-review, P3 11: a dot between a format and its layout (TrueHD.7.1, DDP.5.1); before, the layout was lost.
            const string dottedLayout = "Inception.2010.1080p.BluRay.TrueHD.7.1.Atmos.x264-GRP";
            const string dottedPlus = "Inception.2010.1080p.WEB-DL.DDP.5.1.H.264-GRP";
            // Astra re-review 3, P3 8: a format whose name ends in a digit (AC3, EAC3) keeps its dotted layout, and that digit is no part
            // of it. Before, AC3.5.1 and EAC3.5.1 had no layout and AC3.2.0 read as 3.2.
            const string dottedAc3 = "Inception.2010.1080p.WEB-DL.AC3.5.1.x264-GRP";
            const string dottedEac3 = "Inception.2010.1080p.WEB-DL.EAC3.5.1.x264-GRP";
            const string dottedStereo = "Inception.2010.1080p.WEB-DL.AC3.2.0.x264-GRP";
            rows = await SearchAsync("Quality words read in any case and form", $"entryId={inception}", feed.MovieItems, (madameWeb, 2040),
                (upperP, 2040), (spacedCodec, 2040), (secondTrack, 2040), (spacedLayout, 2040), (uaRip, 2040), (aspect, 2040),
                (dottedLayout, 2040), (dottedPlus, 2040), (dottedAc3, 2040), (dottedEac3, 2040), (dottedStereo, 2040));
            JsonElement Parsed(string title) => rows[title].GetProperty("parsed");
            static string? Text(JsonElement parsed, string name) => parsed.GetProperty(name).ValueKind == JsonValueKind.Null ? null : parsed.GetProperty(name).GetString();
            static string[] Codes2(JsonElement parsed, string name) =>
                parsed.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().Select(value => value.GetString()!).ToArray() : [];
            Assert(Text(Parsed(madameWeb), "source") == "hdtv" && Parsed(madameWeb).GetProperty("year").GetInt32() == 2024 &&
                Text(Parsed(madameWeb), "title") == "Madame Web",
                "Madame Web is an HDTV release of 2024 whose title holds the word Web: " + Parsed(madameWeb).GetRawText());
            Assert(Text(Parsed(upperP), "resolution") == "1080p", "UHD BDRip 1080P is 1080p: " + Parsed(upperP).GetRawText());
            Assert(Text(Parsed(spacedCodec), "codec") == "h265", "H 265 is H.265: " + Parsed(spacedCodec).GetRawText());
            Assert(Text(Parsed(secondTrack), "audio") == "TrueHD Atmos" && Text(Parsed(secondTrack), "audioChannels") is null,
                "TrueHD takes no layout from the AAC track after it: " + Parsed(secondTrack).GetRawText());
            Assert(Text(Parsed(spacedLayout), "audioChannels") == "5.1", "DTS-HD MA 5 1 is 5.1: " + Parsed(spacedLayout).GetRawText());
            Assert(Text(Parsed(dottedLayout), "audioChannels") == "7.1" && Text(Parsed(dottedPlus), "audioChannels") == "5.1",
                "TrueHD.7.1 is 7.1 and DDP.5.1 is 5.1: " + Parsed(dottedLayout).GetRawText() + " " + Parsed(dottedPlus).GetRawText());
            Assert(Text(Parsed(dottedAc3), "audioChannels") == "5.1" && Text(Parsed(dottedEac3), "audioChannels") == "5.1" &&
                Text(Parsed(dottedStereo), "audioChannels") == "2.0",
                "AC3.5.1 and EAC3.5.1 are 5.1, AC3.2.0 is 2.0: " + Parsed(dottedAc3).GetRawText() + " " + Parsed(dottedEac3).GetRawText() + " " +
                Parsed(dottedStereo).GetRawText());
            Assert(Parsed(aspect).GetProperty("seasonNumber").ValueKind == JsonValueKind.Null && Codes(rows[aspect]).Split(',').All(code => code != "media_type_mismatch"),
                "A DVD's 16x9 picture shape is no episode: " + rows[aspect].GetRawText());
            Assert(Codes2(Parsed(uaRip), "languages").Contains("UK") && Codes2(Parsed(uaRip), "languages").Contains("EN") &&
                Codes2(Parsed(uaRip), "subtitles").Contains("UK") && Codes2(Parsed(uaRip), "subtitles").Contains("EN"),
                "2xUkr/Eng | Sub Ukr/Eng is Ukrainian and English audio and subtitles: " + Parsed(uaRip).GetRawText());

            // ---- Astra re-review, P2 6: an id the indexer repeats is read by its meaning. tt1375666 and 1375666 are one IMDb id, so
            // the row is verified by it; two different IMDb ids name no one film and refuse the row. Before, both rows lost their id
            // and passed on the title alone. The second attribute differs only in case, as Torznab readers fold attribute names.
            const string sameId = "Inception.2010.1080p.BluRay.x264-SAME";
            const string twoIds = "Inception.2010.1080p.BluRay.x264-TWO";
            feed.MovieItems.Clear();
            feed.MovieItems.Add(Row(sameId, 2040) with { Attributes = new() { ["imdbid"] = "tt1375666", ["IMDBID"] = "1375666" } });
            feed.MovieItems.Add(Row(twoIds, 2040) with { Attributes = new() { ["imdbid"] = "tt1375666", ["IMDBID"] = "tt0133093" } });
            var idRows = (await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={inception}"), 200, "Rows with repeated ids"))
                .GetProperty("candidates").EnumerateArray().ToDictionary(row => row.GetProperty("rawTitle").GetString()!);
            Eligible(idRows, sameId, "bluray-1080p", "verified");
            Rejected(idRows, twoIds, "identity_mismatch");

            // ---- Astra re-review 3, P2 5: two different TVDB ids still say the indexer files the release as a series. A row with no
            // category, Inception's TMDB number and two TVDB ids is refused for the film; before, the conflict erased the TVDB evidence
            // and the TMDB number verified it.
            const string twoTvdb = "Inception.2010.1080p.BluRay.x264-TWOTVDB";
            feed.MovieItems.Clear();
            feed.MovieItems.Add(Row(twoTvdb, 2040) with
            {
                Categories = [], Attributes = new() { ["tmdbid"] = "27205", ["tvdbid"] = "300", ["TVDBID"] = "301" }
            });
            var tvdbRows = (await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={inception}"), 200, "A row with two TVDB ids"))
                .GetProperty("candidates").EnumerateArray().ToDictionary(row => row.GetProperty("rawTitle").GetString()!);
            Rejected(tvdbRows, twoTvdb, "identity_mismatch");

            // ---- Astra re-review 4, P2 3: a numbering the parser cannot read as one season's episodes still names a season, so the
            // row is a TV release and never a film, also with no category and the film's own TMDB number. Before, these three were
            // eligible and verified for Inception, their episodes left unresolved.
            string[] unresolved = ["Peep.Show.S01E01- S02E02.1080p.WEB-DL-GRP", "Peep.Show.S01E02 -E01.1080p.WEB-DL-GRP", "Peep.Show.1x01- 2x02.1080p.WEB-DL-GRP"];
            feed.MovieItems.Clear();
            feed.MovieItems.AddRange(unresolved.Select(title => Row(title, 2040) with { Categories = [], Attributes = new() { ["tmdbid"] = "27205" } }));
            var unresolvedRows = (await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={inception}"), 200, "Rows with unresolved numbering"))
                .GetProperty("candidates").EnumerateArray().ToDictionary(row => row.GetProperty("rawTitle").GetString()!);
            foreach (var title in unresolved) Rejected(unresolvedRows, title, "media_type_mismatch");

            // ---- 2026-10-26 (beta, The Matrix): an entry still named after its library folder is searched by its title alone.
            // Every text-only tracker answered "The Matrix (1999) [tmdbid-603]" with nothing.
            var heat = Guid.NewGuid();
            await using (var database = new ModDbContext(dbPath))
            {
                var folderNamed = "Heat (1995) [tmdbid-949]";
                var metadata = JsonSerializer.Serialize(new TmdbMetadata("movie", 949, folderNamed, null, null, null, null, null, null, false,
                    null, null, [], [], []));
                var added = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
                await database.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO Entries (Id, MediaType, TmdbId, Title, Year, MetadataJson, State, Monitored, AddedAt, TargetLibraryId, RetentionPolicy)
                    VALUES ({heat}, 'movie', 949, {folderNamed}, 1995, {metadata}, 0, 1, {added}, {world.Movies.Id}, 0)
                    """);
            }

            const string heatRelease = "Схватка / Heat (1995) BDRip 1080p";
            feed.MovieItems.Clear();
            feed.MovieItems.Add(Row(heatRelease, 2040));
            var sentBefore = feed.Queries.Count;
            var heatSearch = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={heat}"), 200, "A folder-named entry is searched");
            var heatQueries = feed.Queries.Skip(sentBefore).Select(Uri.UnescapeDataString)
                .Where(query => !query.Contains("t=caps", StringComparison.Ordinal)).ToArray();
            Assert(heatQueries.Length > 0 && heatQueries[0].Contains("q=Heat 1995", StringComparison.Ordinal) &&
                heatQueries.All(query => !query.Contains("tmdbid", StringComparison.OrdinalIgnoreCase) && !query.Contains('[') &&
                    !query.Contains("(1995)", StringComparison.Ordinal)) &&
                heatSearch.GetProperty("target").GetProperty("title").GetString() == "Heat" &&
                heatSearch.GetProperty("candidates").EnumerateArray().Any(row => row.GetProperty("rawTitle").GetString() == heatRelease),
                "A folder-named entry's text query carries neither its year in brackets nor its tmdbid tag: " + string.Join(" | ", heatQueries));

            // A folder-named series keeps its year, which tells it from an older series of the same name, and drops its tag.
            var doctor = Guid.NewGuid();
            var doctorEpisode = Guid.NewGuid();
            await using (var database = new ModDbContext(dbPath))
            {
                var folderNamed = "Doctor Who (2005) [tvdbid-78804]";
                var metadata = JsonSerializer.Serialize(new TmdbMetadata("series", 57243, folderNamed, null, null, null, null, null, null, false,
                    null, null, [], [], []));
                var added = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
                await database.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO Entries (Id, MediaType, TmdbId, Title, Year, MetadataJson, State, Monitored, AddedAt, TargetLibraryId, RetentionPolicy)
                    VALUES ({doctor}, 'series', 57243, {folderNamed}, 2005, {metadata}, 0, 1, {added}, {world.Tv.Id}, 0)
                    """);
                var aired = new DateTime(2005, 3, 26, 0, 0, 0, DateTimeKind.Utc);
                await database.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO Episodes (Id, EntryId, TmdbId, SeasonNumber, EpisodeNumber, Title, RuntimeMinutes, Monitored, State, AirDate)
                    VALUES ({doctorEpisode}, {doctor}, 1001, 1, 1, 'Rose', 45, 1, 0, {aired})
                    """);
            }

            const string doctorRelease = "Doctor Who 2005 S01E01 1080p WEB-DL";
            feed.TvItems.Clear();
            feed.TvItems.Add(Row(doctorRelease, 5040));
            sentBefore = feed.Queries.Count;
            var doctorSearch = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={doctor}&episodeId={doctorEpisode}"), 200,
                "A folder-named series episode is searched");
            var doctorQueries = feed.Queries.Skip(sentBefore).Select(Uri.UnescapeDataString)
                .Where(query => !query.Contains("t=caps", StringComparison.Ordinal)).ToArray();
            Assert(doctorQueries.Length > 0 && doctorQueries[0].Contains("q=Doctor Who (2005) S01E01", StringComparison.Ordinal) &&
                doctorQueries.All(query => !query.Contains("tvdbid", StringComparison.OrdinalIgnoreCase) && !query.Contains('[')) &&
                doctorSearch.GetProperty("candidates").EnumerateArray().Any(row => row.GetProperty("rawTitle").GetString() == doctorRelease),
                "A folder-named series' text query keeps its year and drops its tvdbid tag: " + string.Join(" | ", doctorQueries));

            // A folder-named movie has no year until Jellyfin reads its metadata; the folder's year is searched and keeps a
            // same-named remake out (final review 2026-10-26, finding 5).
            var dune = Guid.NewGuid();
            await using (var database = new ModDbContext(dbPath))
            {
                var folderNamed = "Dune (1984) [tmdbid-841]";
                var metadata = JsonSerializer.Serialize(new TmdbMetadata("movie", 841, folderNamed, null, null, null, null, null, null, false,
                    null, null, [], [], []));
                var added = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
                await database.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO Entries (Id, MediaType, TmdbId, Title, Year, MetadataJson, State, Monitored, AddedAt, TargetLibraryId, RetentionPolicy)
                    VALUES ({dune}, 'movie', 841, {folderNamed}, NULL, {metadata}, 0, 1, {added}, {world.Movies.Id}, 0)
                    """);
            }

            const string duneRemake = "Dune.2021.1080p.WEB-DL.DDP5.1.Atmos.H.264";
            const string duneOriginal = "Dune.1984.1080p.BluRay.x264";
            feed.MovieItems.Clear();
            feed.MovieItems.Add(Row(duneRemake, 2040));
            feed.MovieItems.Add(Row(duneOriginal, 2040));
            sentBefore = feed.Queries.Count;
            var duneSearch = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={dune}"), 200, "A folder-named entry without a year is searched");
            var duneQueries = feed.Queries.Skip(sentBefore).Select(Uri.UnescapeDataString)
                .Where(query => !query.Contains("t=caps", StringComparison.Ordinal)).ToArray();
            var duneRows = duneSearch.GetProperty("candidates").EnumerateArray().ToDictionary(row => row.GetProperty("rawTitle").GetString()!);
            Assert(duneQueries.Length > 0 && duneQueries[0].Contains("q=Dune 1984", StringComparison.Ordinal) &&
                duneSearch.GetProperty("target").GetProperty("title").GetString() == "Dune",
                "A folder-named entry without a year searches the folder's year: " + string.Join(" | ", duneQueries));
            Rejected(duneRows, duneRemake, "year_mismatch");
            Assert(duneRows[duneOriginal].GetProperty("rejections").EnumerateArray().All(item => item.GetProperty("code").GetString() != "year_mismatch"),
                "The folder's own year is not a mismatch: " + Codes(duneRows[duneOriginal]));
        }

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Console.WriteLine("PASS: Russian and Ukrainian tracker names: title as whole words, year after it, quality from the whole name, full discs refused, cut remux names");
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, int status, string message)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert((int)response.StatusCode == status, $"{message}: expected {status}, got {(int)response.StatusCode} {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using JellyfinMod;
using JellyfinMod.Data;
using JellyfinMod.Services;
using JellyfinMod.Services.Acquisition;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

// Phase 4 acquisition integration: a real Kestrel plugin host with authentication, authorization, MVC
// serialization, EF migrations and SQLite, talking real HTTP to a Torznab boundary server and a Transmission RPC
// boundary server. No plugin client is mocked; the boundaries are the external systems.
var stopwatch = Stopwatch.StartNew();
var folder = Path.Combine(Path.GetTempPath(), "jfmod-phase-four-" + Guid.NewGuid().ToString("N"));
var far = Path.Combine("/dev/shm", "jfmod-phase-four-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(folder);
Directory.CreateDirectory(far);
// A third filesystem (the container's /dev tmpfs) that holds no movie or TV library root.
var foreign = Path.Combine("/dev", "jfmod-phase-four-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(foreign);
var logs = new CapturingLoggerProvider();
var secrets = new List<string>();
try
{
    // Quality profile presets on their own databases first (P4.FU9).
    await PresetScenarios.RunAsync(folder, logs);
    await TrackerTitleScenarios.RunAsync(folder, logs);
    await SlowIndexerScenario.RunAsync(folder, logs);
    await SourcesScenario.RunAsync(folder, logs);
    // Phase 12: the quality profile for phones, Prefer, the TVs catalogue and the add-version search for phones.
    await CopiesScenario.RunAsync(folder, logs);
    await RunAsync(folder, far, foreign, logs, secrets);
    // No credential, API key or tracker passkey may appear in any log line the plugin wrote.
    foreach (var secret in secrets)
        Assert(!logs.Lines.Any(line => line.Contains(secret, StringComparison.Ordinal)), "Logs never contain a credential or passkey");
    Console.WriteLine($"PASS: Phase 4 acquisition settings, Torznab search, scoring, held Transmission handoff, recovery and redaction ({stopwatch.Elapsed.TotalSeconds:F1}s)");
}
finally
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    Directory.Delete(folder, true);
    Directory.Delete(far, true);
    Directory.Delete(foreign, true);
}

static async Task RunAsync(string folder, string far, string foreign, CapturingLoggerProvider logs, List<string> secrets)
{
    var media = Path.Combine(folder, "media");
    foreach (var directory in new[] { "movies", "movies2", "tv", "downloads", "movies/inside" })
        Directory.CreateDirectory(Path.Combine(media, directory));
    var world = new World
    {
        Admin = new User("admin", "auth", "reset") { Id = Guid.NewGuid() },
        SecondAdmin = new User("admin2", "auth", "reset") { Id = Guid.NewGuid() },
        RestrictedAdmin = new User("tvadmin", "auth", "reset") { Id = Guid.NewGuid() },
        Ordinary = new User("viewer", "auth", "reset") { Id = Guid.NewGuid() },
        Movies = new TestLibrary { Id = Guid.NewGuid(), CollectionType = Jellyfin.Data.Enums.CollectionType.movies, Location = Path.Combine(media, "movies") },
        Movies2 = new TestLibrary { Id = Guid.NewGuid(), CollectionType = Jellyfin.Data.Enums.CollectionType.movies, Location = Path.Combine(media, "movies2") },
        Tv = new TestLibrary { Id = Guid.NewGuid(), CollectionType = Jellyfin.Data.Enums.CollectionType.tvshows, Location = Path.Combine(media, "tv") },
        Far = new TestLibrary { Id = Guid.NewGuid(), CollectionType = Jellyfin.Data.Enums.CollectionType.movies, Location = far },
        Folder = folder
    };

    // ---- Migration: an existing Phase 3 database upgrades with entries and episodes intact (P4.A2).
    var dbPath = Path.Combine(folder, "jellyfinmod.db");
    var movieId = Guid.NewGuid();
    var copyId = Guid.NewGuid();
    var seriesId = Guid.NewGuid();
    var episodeIds = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
    await using (var database = new ModDbContext(dbPath))
    {
        await database.GetService<IMigrator>().MigrateAsync("20260919043933_PhaseThreeNativeVisibility");
        var movieMetadata = Metadata("movie", 100, "Example Movie", 2024, "tt0000100", null, 118);
        var seriesMetadata = Metadata("series", 200, "Example Show", 2023, null, 300, null);
        var added = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        await database.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO Entries (Id, MediaType, TmdbId, ImdbId, Title, Year, MetadataJson, State, Monitored, AddedAt, TargetLibraryId, RetentionPolicy)
            VALUES ({movieId}, 'movie', 100, 'tt0000100', 'Example Movie', 2024, {movieMetadata}, 0, 1, {added}, {world.Movies.Id}, 0)
            """);
        await database.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO Entries (Id, MediaType, TmdbId, ImdbId, Title, Year, MetadataJson, State, Monitored, AddedAt, TargetLibraryId, RetentionPolicy)
            VALUES ({copyId}, 'movie', 100, 'tt0000100', 'Example Movie', 2024, {movieMetadata}, 5, 1, {added}, {world.Movies2.Id}, 0)
            """);
        await database.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO Entries (Id, MediaType, TmdbId, Title, Year, MetadataJson, State, Monitored, AddedAt, TargetLibraryId, RetentionPolicy)
            VALUES ({seriesId}, 'series', 200, 'Example Show', 2023, {seriesMetadata}, 0, 1, {added}, {world.Tv.Id}, 0)
            """);
        var numbers = new[] { (1, 1), (1, 2), (1, 3), (0, 1) };
        for (var index = 0; index < numbers.Length; index++)
            await database.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO Episodes (Id, EntryId, TmdbId, SeasonNumber, EpisodeNumber, Title, RuntimeMinutes, Monitored, State)
                VALUES ({episodeIds[index]}, {seriesId}, {2000 + index}, {numbers[index].Item1}, {numbers[index].Item2}, 'Episode', 45, 1, 0)
                """);
        await database.Database.MigrateAsync();
        var applied = (await database.Database.GetAppliedMigrationsAsync()).ToList();
        // Later phases append migrations; the Phase 4 one must still follow the latest Phase 3 migration.
        Assert(applied.IndexOf("20260919071544_PhaseFourAcquisition") > applied.IndexOf("20260919043933_PhaseThreeNativeVisibility") &&
            applied.IndexOf("20260919043933_PhaseThreeNativeVisibility") >= 0,
            "The Phase 4 migration applies after the latest Phase 3 migration");
        Assert(await database.Entries.CountAsync() == 3 && await database.Episodes.CountAsync() == 4 &&
            await database.Entries.AllAsync(entry => entry.QualityProfileId == null) &&
            (await database.Entries.SingleAsync(entry => entry.Id == copyId)).State == FileState.Reclaimed &&
            !await database.GrabOperations.AnyAsync(),
            "Upgrade preserves entries, episodes and reclaimed provenance, and new entries inherit the default profile");
    }

    await using var torznab = new TorznabBoundary();
    await using var canary = new CanaryBoundary();
    await using var transmission = new TransmissionBoundary();
    await torznab.StartAsync();
    await canary.StartAsync();
    await transmission.StartAsync();
    secrets.Add(transmission.Password);

    // ---- Controlled fixtures: self-created v1 torrents whose announce URLs carry a tracker passkey.
    var passkey = "pk" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(10));
    secrets.Add(passkey);
    var announce = $"http://tracker.invalid/announce?passkey={passkey}";
    var movieTorrent = TorrentFixture.Create("Example.Movie.2024.1080p.WEB-DL.DDP5.1.H.264-GRP.mkv", 4_000_000_000, announce);
    var webripTorrent = TorrentFixture.Create("Example.Movie.2024.720p.WEBRip.x264-GRP.mkv", 1_200_000_000, announce);
    var episodeTorrent = TorrentFixture.Create("Example.Show.S01E01.1080p.WEB-DL.DDP5.1.H.264-GRP.mkv", 1_500_000_000, announce);
    var episodeTwoTorrent = TorrentFixture.Create("Example.Show.S01E02.1080p.WEB-DL.DDP5.1.H.264-GRP.mkv", 1_500_000_000, announce);
    var episodeThreeTorrent = TorrentFixture.Create("Example.Show.S01E03.1080p.WEB-DL.DDP5.1.H.264-GRP.mkv", 1_500_000_000, announce);
    var hybridTorrent = TorrentFixture.Create("Example.Movie.2024.1080p.BluRay.x265-HYB.mkv", 5_000_000_000, announce, hybrid: true);
    foreach (var (id, fixture) in new[] { ("movie", movieTorrent), ("webrip", webripTorrent), ("e1", episodeTorrent),
                 ("e2", episodeTwoTorrent), ("e3", episodeThreeTorrent), ("hybrid", hybridTorrent) })
    {
        torznab.Torrents[id] = fixture.Bytes;
        transmission.MetainfoHashes[Convert.ToBase64String(fixture.Bytes)] = fixture.InfoHash;
    }

    torznab.Redirects["bounce"] = new Uri(canary.Address, "/steal").ToString();
    var dl = (string id) => new Uri(torznab.Address, $"/dl/{id}?passkey={passkey}").ToString();
    var properHash = Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes("proper")));
    var properBase32 = Base32(Convert.FromHexString(properHash));
    var good = new IndexerScript
    {
        ApiKey = "good-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12)), PageSize = 2,
        Caps = TorznabBoundary.Caps("q,imdbid,tmdbid", "q,tvdbid,season,ep")
    };
    secrets.Add(good.ApiKey);
    Dictionary<string, string> Attributes(params (string, string)[] values) => values.ToDictionary(value => value.Item1, value => value.Item2);
    good.MovieItems.AddRange([
        // The release's page (release picker, 2026-10-12): comments wins; one carrying a passkey or the indexer's API key is
        // dropped, and a guid that is a web address stands in.
        new("Example.Movie.2024.1080p.WEB-DL.DDP5.1.H.264-GRP", "good-a", dl("movie"), 4_000_000_000, 50,
            Attributes(("imdbid", "0000100"), ("language", "English, French"), ("subs", "German")), "https://tracker.example/torrent/100"),
        new("Example.Movie.2024.2160p.BluRay.REMUX.HEVC.TrueHD.Atmos-GRP", "good-b", dl("missing"), 60_000_000_000, 20, []),
        new("Example.Movie.2024.720p.WEBRip.x264-GRP", "good-c", dl("webrip"), 1_200_000_000, 5, Attributes(("downloadvolumefactor", "0")),
            $"https://tracker.example/details.php?id=3&passkey={passkey}"),
        new("Example.Movie.2024.HDCAM.x264-BAD", "https://tracker.example/torrent/good-d", dl("missing"), 1_000_000_000, 900, [],
            $"https://tracker.example/t/4?x={good.ApiKey}"),
        new("Other.Film.2019.1080p.WEB-DL-GRP", "good-e", dl("missing"), 4_000_000_000, 10, Attributes(("imdbid", "9999999"))),
        new("Example.Movie.2024.1080p.WEB-DL-EVIL", "good-f", new Uri(canary.Address, "/torrent").ToString(), 4_000_000_000, 10, []),
        new("Example.Movie.2024.1080p.BluRay.x264-REDIR", "good-g", dl("bounce"), 8_000_000_000, 10, []),
        new("Example.Movie.2024.1080p.WEB-DL.PROPER-GRP2", "good-h", null, 4_100_000_000, 30,
            Attributes(("magneturl", $"magnet:?xt=urn:btih:{properBase32}&dn=proper"))),
        new("Example.Movie.2024.1080p.WEB-DL-V2", "good-i", null, 4_000_000_000, 30,
            Attributes(("magneturl", "magnet:?xt=urn:btmh:1220" + new string('a', 64)))),
        new("Example.Movie.2024.1080p.BluRay.x265-HYB", "https://tracker.example/torrent/good-j", dl("hybrid"), 5_000_000_000, 40, [])
    ]);
    good.TvItems.AddRange([
        new("Example.Show.S01E01.1080p.WEB-DL.DDP5.1.H.264-GRP", "tv-1", dl("e1"), 1_500_000_000, 40, Attributes(("tvdbid", "300"))),
        new("Example.Show.S01E01E02.1080p.WEB-DL-GRP", "tv-2", dl("missing"), 3_000_000_000, 10, []),
        new("Example.Show.S01.1080p.WEB-DL-GRP", "tv-3", dl("missing"), 20_000_000_000, 10, []),
        new("Example.Show.S01E02.1080p.WEB-DL.DDP5.1.H.264-GRP", "tv-4", dl("e2"), 1_500_000_000, 35, []),
        new("Example Show - 101 [1080p WEB-DL]", "tv-5", dl("missing"), 1_500_000_000, 10, []),
        new("Example.Show.S01E03.1080p.WEB-DL.DDP5.1.H.264-GRP", "tv-6", dl("e3"), 1_500_000_000, 30, []),
        new("Example.Show.S00E01.1080p.WEB-DL-GRP", "tv-7", dl("missing"), 1_500_000_000, 30, []),
        // Whole-review chunk 2a, P2 7: a double episode in 1x01-02 numbering.
        new("Example.Show.1x01-02.1080p.WEB-DL-GRP", "tv-8", dl("missing"), 3_000_000_000, 10, [])
    ]);
    torznab.Indexers["good"] = good;
    var queryOnly = new IndexerScript { ApiKey = "q-key", Caps = TorznabBoundary.Caps("q", "q") };
    queryOnly.MovieItems.Add(new("Example.Movie.2024.1080p.WEB-DL-QONLY", "q-a", dl("movie"), 4_000_000_000, 60, []));
    // Same title, wrong year: a text-only match must still be refused on the year (user decision 2026-09-20).
    queryOnly.MovieItems.Add(new("Example.Movie.1998.1080p.WEB-DL-QOLD", "q-b", dl("movie"), 4_000_000_000, 60, []));
    // Languages and subtitles read from the title when the indexer sends no attributes (release picker, 2026-10-10).
    queryOnly.MovieItems.Add(new("Example.Movie.2024.1080p.WEB-DL.DDP5.1.MULTi.GERMAN.VOSTFR-QLANG", "q-c", dl("movie"), 4_000_000_000, 7, []));
    torznab.Indexers["qonly"] = queryOnly;
    // Whole-review chunk 2a, P2 6: text-only episode matches. The series is from 2023; another series shares its name.
    var queryTv = new IndexerScript { ApiKey = "qtv-key", Caps = TorznabBoundary.Caps("q", "q") };
    queryTv.TvItems.Add(new("Example.Show.2023.S01E01.1080p.WEB-DL-QTV", "q-tv-a", dl("missing"), 1_500_000_000, 60, []));
    queryTv.TvItems.Add(new("Example.Show.2019.S01E01.1080p.WEB-DL-QTVOLD", "q-tv-b", dl("missing"), 1_500_000_000, 60, []));
    queryTv.TvItems.Add(new("Example.Show.S01E01.1080p.WEB-DL-QTVNY", "q-tv-c", dl("missing"), 1_500_000_000, 60, []));
    // TMDB numbers movies and series apart (2026-10-24): a TV row's TMDB id is compared with the series' own, and a row the
    // indexer files as a movie is refused for a series even when its number is the series' TMDB id.
    queryTv.TvItems.Add(new("Example.Show.S01E01.1080p.WEB-DL-QTVTMDB", "q-tv-d", dl("missing"), 1_500_000_000, 60,
        Attributes(("tmdbid", "200"), ("category", "5000"))));
    queryTv.TvItems.Add(new("Example.Show.S01E01.1080p.WEB-DL-QTVOTHER", "q-tv-e", dl("missing"), 1_500_000_000, 60,
        Attributes(("tmdbid", "999"), ("category", "5000"))));
    queryTv.TvItems.Add(new("Example.Show.S01E01.1080p.WEB-DL-QTVCAT", "q-tv-f", dl("missing"), 1_500_000_000, 60,
        Attributes(("tmdbid", "200")), Categories: [2040]));
    queryTv.TvItems.Add(new("Example.Show.The.Movie.2023.1080p.WEB-DL-QTVFILM", "q-tv-g", dl("missing"), 1_500_000_000, 60,
        Attributes(("tmdbid", "200"), ("category", "2000"))));
    // Astra re-review, P2 6: two different TVDB ids on one row name no one series; the row is refused, not read as id-less.
    queryTv.TvItems.Add(new("Example.Show.S01E01.1080p.WEB-DL-QTVTWOIDS", "q-tv-h", dl("missing"), 1_500_000_000, 60,
        Attributes(("tvdbid", "300"), ("TVDBID", "301"))));
    torznab.Indexers["qtv"] = queryTv;
    // Whole-review chunk 2a, P2 4: an indexer that finds nothing, so every search falls back through all its queries.
    var sparse = new IndexerScript { ApiKey = "sparse-key", Caps = TorznabBoundary.Caps("q,imdbid", "q") };
    torznab.Indexers["sparse"] = sparse;
    torznab.Indexers["slow"] = new IndexerScript
    {
        ApiKey = "slow-key", Caps = TorznabBoundary.Caps("q,imdbid", "q"),
        Override = async context =>
        {
            if (context.Request.Query["t"] == "caps") return false;
            // It never answers: the search gives up on it at its timeout, however long that is.
            try
            {
                await Task.Delay(Timeout.Infinite, context.RequestAborted);
            }
            catch (OperationCanceledException)
            {
            }

            return true;
        }
    };
    torznab.Indexers["malformed"] = new IndexerScript
    {
        ApiKey = "m-key", Caps = TorznabBoundary.Caps("q,imdbid", "q"),
        Override = async context =>
        {
            if (context.Request.Query["t"] == "caps") return false;
            await context.Response.WriteAsync("<rss><channel><item><title>broken");
            return true;
        }
    };
    var rateLimited = new IndexerScript
    {
        ApiKey = "r-key", Caps = TorznabBoundary.Caps("q,imdbid", "q"),
        Override = context =>
        {
            if (context.Request.Query["t"] == "caps") return Task.FromResult(false);
            context.Response.StatusCode = 429;
            context.Response.Headers.RetryAfter = "120";
            return Task.FromResult(true);
        }
    };
    torznab.Indexers["ratelimit"] = rateLimited;
    torznab.Indexers["xxe"] = new IndexerScript
    {
        ApiKey = "x-key",
        Caps = $"""<?xml version="1.0"?><!DOCTYPE caps [<!ENTITY leak SYSTEM "{new Uri(canary.Address, "/xxe")}">]><caps><server title="&leak;"/></caps>"""
    };
    var big = new IndexerScript { ApiKey = "b-key", PageSize = 2, ReportedTotal = 1000, Caps = TorznabBoundary.Caps("q,imdbid", "q", max: 2) };
    for (var index = 0; index < 20; index++)
        big.MovieItems.Add(new($"Example.Movie.2024.1080p.WEB-DL-BIG{index}", $"big-{index}", dl("missing"), 4_000_000_000, 1, []));
    torznab.Indexers["big"] = big;
    // Season and series packs (2026-10-08): an indexer that lists season id search without an episode parameter.
    var seasonPackTorrent = TorrentFixture.Create("Example.Show.S01.1080p.WEB-DL-PACK.mkv", 6_000_000_000, announce);
    torznab.Torrents["s1pack"] = seasonPackTorrent.Bytes;
    transmission.MetainfoHashes[Convert.ToBase64String(seasonPackTorrent.Bytes)] = seasonPackTorrent.InfoHash;
    var partPackTorrent = TorrentFixture.Create("Example.Show.S01E02-E03.1080p.WEB-DL-PART.mkv", 4_000_000_000, announce);
    torznab.Torrents["s1part"] = partPackTorrent.Bytes;
    transmission.MetainfoHashes[Convert.ToBase64String(partPackTorrent.Bytes)] = partPackTorrent.InfoHash;
    var packs = new IndexerScript { ApiKey = "packs-key", Caps = TorznabBoundary.Caps("q", "q,tvdbid,season") };
    packs.TvItems.AddRange([
        new("Example.Show.S01.1080p.WEB-DL-PACK", "pack-1", dl("s1pack"), 6_000_000_000, 40, Attributes(("tvdbid", "300"))),
        new("Example.Show.S01-S02.1080p.WEB-DL-RANGE", "pack-2", dl("missing"), 6_000_000_000, 30, []),
        new("Example.Show.Complete.Series.1080p.WEB-DL-CMPL", "pack-3", dl("missing"), 6_000_000_000, 30, []),
        new("Example.Show.S02.1080p.WEB-DL-OTHER", "pack-4", dl("missing"), 6_000_000_000, 30, []),
        new("Example.Show.S02-S03.1080p.WEB-DL-NARROW", "pack-5", dl("missing"), 6_000_000_000, 30, []),
        new("Example.Show.S01E02.1080p.WEB-DL-SINGLE", "pack-6", dl("missing"), 1_500_000_000, 30, []),
        new("Example.Show.Season.1.1080p.WEB-DL-WORDS", "pack-7", dl("missing"), 6_000_000_000, 20, []),
        // A partial pack (Get a Release, 2026-12-13): two of season 1's three episodes.
        new("Example.Show.S01E02-E03.1080p.WEB-DL-PART", "pack-8", dl("s1part"), 4_000_000_000, 50, [])
    ]);
    torznab.Indexers["packs"] = packs;
    // A season id search on this indexer answers with single episodes only; its text search lists the season pack.
    var fallback = new IndexerScript { ApiKey = "fallback-key", Caps = TorznabBoundary.Caps("q", "tvdbid,season") };
    fallback.TvItems.Add(new("Example.Show.S01E01.1080p.WEB-DL-FALLBACK", "fallback-1", dl("missing"), 1_500_000_000, 30, Attributes(("tvdbid", "300"))));
    fallback.MovieItems.Add(new("Example.Show.Season.1.1080p.WEB-DL-FALLBACK", "fallback-2", dl("missing"), 6_000_000_000, 30, []));
    torznab.Indexers["fallback"] = fallback;

    var time = new ShiftedTimeProvider();
    var configuration = new PluginConfiguration();
    var hold = TimeSpan.FromSeconds(2);
    var host = await PluginHost.StartAsync(world, dbPath, time, logs, hold, configuration);
    try
    {
        using var anonymous = host.Client(null, false);
        using var ordinary = host.Client(world.Ordinary, false);
        using var admin = host.Client(world.Admin, true);
        using var admin2 = host.Client(world.SecondAdmin, true);
        using var tvAdmin = host.Client(world.RestrictedAdmin, true);

        // ---- A2: authorization, validation, redaction and reference integrity.
        Assert((await anonymous.GetAsync("/JellyfinMod/Settings/Indexers")).StatusCode == HttpStatusCode.Unauthorized, "Anonymous settings read is rejected");
        foreach (var path in new[] { "Settings/Indexers", "Settings/DownloadClients", "Settings/QualityProfiles", "Settings/Acquisition", "Grabs",
                     $"Releases?entryId={movieId}" })
            Assert((await ordinary.GetAsync("/JellyfinMod/" + path)).StatusCode == HttpStatusCode.Forbidden, "Ordinary users cannot use " + path);
        Assert((await ordinary.PostAsJsonAsync("/JellyfinMod/Settings/QualityProfiles", new { name = "x", qualities = new[] { "webdl-1080p" } }))
            .StatusCode == HttpStatusCode.Forbidden, "Ordinary users cannot change settings");

        await ExpectAsync(admin.PostAsJsonAsync("/JellyfinMod/Settings/QualityProfiles", new { name = "Bad", qualities = new[] { "webdl-9000p" } }),
            400, "invalid_qualities", "Unknown qualities are rejected");
        Assert((await admin.PostAsJsonAsync("/JellyfinMod/Settings/QualityProfiles",
                new { name = "Bad", qualities = new[] { "webdl-1080p" }, preferFreeleech = true })).StatusCode == HttpStatusCode.BadRequest,
            "Unknown profile fields are rejected");
        await ExpectAsync(admin.PostAsJsonAsync("/JellyfinMod/Settings/QualityProfiles",
            new { name = "Bad", qualities = new[] { "webdl-1080p" }, minimumBytesPerHour = 10, maximumBytesPerHour = 5 }), 400, "invalid_size_range",
            "Minimum size must not exceed maximum");
        var hd = await ReadAsync(await admin.PostAsJsonAsync("/JellyfinMod/Settings/QualityProfiles", new
        {
            name = "HD", qualities = new[] { "webdl-1080p", "bluray-1080p", "webrip-1080p", "webdl-720p", "webrip-720p" },
            minimumBytesPerHour = 500_000_000L, maximumBytesPerHour = 20_000_000_000L
        }), 201, "Administrator creates a quality profile");
        var hdId = hd.GetProperty("id").AsGuid();
        var sd = await ReadAsync(await admin.PostAsJsonAsync("/JellyfinMod/Settings/QualityProfiles",
            new { name = "Small", qualities = new[] { "webrip-720p" } }), 201, "Administrator creates a second profile");
        var sdId = sd.GetProperty("id").AsGuid();
        await ExpectAsync(admin.PostAsJsonAsync("/JellyfinMod/Settings/QualityProfiles", new { name = "HD", qualities = new[] { "webdl-1080p" } }),
            409, "name_in_use", "Profile names are unique");

        var goodIndexer = await ReadAsync(await admin.PostAsJsonAsync("/JellyfinMod/Settings/Indexers", new
        {
            name = "Good", baseUrl = new Uri(torznab.Address, "/good/api").ToString(), enabled = true, categories = new[] { 2000, 5000 },
            priority = 1, minimumSeedRatio = 1.0, minimumSeedMinutes = 2880,
            apiKey = new { action = "replace", value = good.ApiKey }
        }), 201, "Administrator creates an indexer with a write-only key");
        var goodId = goodIndexer.GetProperty("id").AsGuid();
        Assert(goodIndexer.GetProperty("apiKeyConfigured").GetBoolean() && !goodIndexer.GetRawText().Contains(good.ApiKey, StringComparison.Ordinal),
            "The indexer response reports a configured key without returning it");
        var listed = await admin.GetStringAsync("/JellyfinMod/Settings/Indexers");
        Assert(!listed.Contains(good.ApiKey, StringComparison.Ordinal) && !listed.Contains("sec_", StringComparison.Ordinal),
            "Indexer reads expose neither the key nor its secret reference");
        await ExpectAsync(admin.PostAsJsonAsync("/JellyfinMod/Settings/Indexers", new
        {
            name = "Creds", baseUrl = "http://user:pass@127.0.0.1/api", categories = new[] { 2000 }
        }), 400, "invalid_indexer_url", "Credentials embedded in an indexer URL are refused");
        await ExpectAsync(admin.PatchAsJsonAsync($"/JellyfinMod/Settings/Indexers/{goodId}", new
        {
            name = "Good", baseUrl = new Uri(torznab.Address, "/good/api").ToString(), enabled = true, categories = new[] { 2000, 5000 }, revision = 9
        }), 409, "revision_conflict", "A stale indexer revision is refused");
        var patchedIndexer = await ReadAsync(await admin.PatchAsJsonAsync($"/JellyfinMod/Settings/Indexers/{goodId}", new
        {
            name = "Good", baseUrl = new Uri(torznab.Address, "/good/api").ToString(), enabled = true, categories = new[] { 2000, 5000 },
            priority = 1, minimumSeedRatio = 1.0, minimumSeedMinutes = 2880, revision = 1, apiKey = new { action = "unchanged" }
        }), 200, "Administrator updates an indexer without re-entering its key");
        Assert(patchedIndexer.GetProperty("revision").GetInt32() == 2 && patchedIndexer.GetProperty("apiKeyConfigured").GetBoolean() &&
            !patchedIndexer.GetProperty("verified").GetBoolean(), "An indexer change keeps the key but requires new verification");
        var test = await ReadAsync(await admin.PostAsync($"/JellyfinMod/Settings/Indexers/{goodId}/Test", null), 200, "Indexer test answers");
        Assert(test.GetProperty("ok").GetBoolean() && good.Queries.Any(query => query.Contains("t=caps", StringComparison.Ordinal) &&
                query.Contains("apikey=" + good.ApiKey, StringComparison.Ordinal)),
            "Capabilities are fetched over real HTTP with the stored key");
        var verified = Json.Parse(await admin.GetStringAsync("/JellyfinMod/Settings/Indexers")).EnumerateArray().Single();
        Assert(verified.GetProperty("verified").GetBoolean() &&
            verified.GetProperty("capabilities").GetProperty("movieSearch").EnumerateArray().Select(value => value.GetString()).Contains("imdbid"),
            "Verified capabilities are recorded against the indexer revision");

        var wrongKey = await ReadAsync(await admin.PostAsJsonAsync("/JellyfinMod/Settings/Indexers", new
        {
            name = "Wrong key", baseUrl = new Uri(torznab.Address, "/good/api").ToString(), enabled = false, categories = new[] { 2000 },
            apiKey = new { action = "replace", value = "wrong-key-value" }
        }), 201, "An indexer with a wrong key can be saved");
        var wrongTest = await ReadAsync(await admin.PostAsync($"/JellyfinMod/Settings/Indexers/{wrongKey.GetProperty("id").AsGuid()}/Test", null), 200,
            "Wrong-key test answers");
        Assert(!wrongTest.GetProperty("ok").GetBoolean() && wrongTest.GetProperty("code").GetString() == "auth_failed",
            "A Torznab credential error delivered with HTTP 200 is reported as an authentication failure, not an empty result");

        await using (var database = new ModDbContext(dbPath))
            Assert(await database.AcquisitionIndexers.AllAsync(indexer => indexer.ApiKeySecretRef!.StartsWith("sec_")),
                "SQLite rows hold only opaque secret references");
        var secretFile = Path.Combine(folder, "acquisition-secrets.json");
        Assert(!OperatingSystem.IsWindows() && File.GetUnixFileMode(secretFile) == (UnixFileMode.UserRead | UnixFileMode.UserWrite) &&
            File.ReadAllText(secretFile).Contains(good.ApiKey, StringComparison.Ordinal),
            "Secret values live only in the plugin-owned 0600 secret file");

        // Download client: the destination must share one filesystem and mount with the library roots (decision 6).
        object Client(string localDirectory, string label = "jellyfinmod-test", string kind = "transmission", string? password = null) => new
        {
            name = "Transmission " + Guid.NewGuid().ToString("N")[..6], kind, baseUrl = transmission.Endpoint.ToString(), username = transmission.Username,
            password = new { action = "replace", value = password ?? transmission.Password }, enabled = true, label,
            downloadDirectory = "/downloads/jellyfinmod", localDirectory, openUrl = "http://127.0.0.1:9/transmission/web/"
        };
        await ExpectAsync(admin.PostAsJsonAsync("/JellyfinMod/Settings/DownloadClients", Client(Path.Combine(media, "absent"))), 400,
            "destination_missing", "A missing download folder is refused");
        await ExpectAsync(admin.PostAsJsonAsync("/JellyfinMod/Settings/DownloadClients", Client(Path.Combine(media, "movies", "inside"))), 400,
            "destination_inside_library", "A download folder inside a watched library is refused");
        await ExpectAsync(admin.PostAsJsonAsync("/JellyfinMod/Settings/DownloadClients", Client(foreign)), 400,
            "destination_not_same_filesystem", "A download folder on a filesystem without any movie/TV root is refused");
        Directory.CreateDirectory(far + "-downloads");
        var shmClient = await ReadAsync(await admin.PostAsJsonAsync("/JellyfinMod/Settings/DownloadClients", Client(far + "-downloads")), 201,
            "A download folder beside a library on another filesystem is accepted");
        Assert(shmClient.GetProperty("sameFilesystemLibraryIds").EnumerateArray().Select(value => value.AsGuid()).SequenceEqual([world.Far.Id]),
            "Only libraries whose roots share the folder's statx device and mount are recorded");
        // The very first client is selected on creation (P7.S11), and a selected client cannot be deleted.
        var shmId = shmClient.GetProperty("id").AsGuid();
        var firstSelection = await ReadAsync(await admin.GetAsync("/JellyfinMod/Settings/Acquisition"), 200, "Acquisition settings read");
        Assert(firstSelection.GetProperty("downloadClientId").AsGuid() == shmId, "The first client created is selected when none exists");
        await ExpectAsync(admin.DeleteAsync($"/JellyfinMod/Settings/DownloadClients/{shmId}"), 409, "download_client_selected",
            "The selected client cannot be deleted");
        await ReadAsync(await admin.PatchAsJsonAsync("/JellyfinMod/Settings/Acquisition",
            new { downloadClientId = (Guid?)null, defaultQualityProfileId = (Guid?)null,
                revision = firstSelection.GetProperty("revision").GetInt32() }), 200, "An administrator can leave no client selected");
        Assert((await admin.DeleteAsync($"/JellyfinMod/Settings/DownloadClients/{shmId}")).StatusCode ==
            HttpStatusCode.NoContent, "An unused client can be deleted");
        Directory.Delete(far + "-downloads");
        await ExpectAsync(admin.PostAsJsonAsync("/JellyfinMod/Settings/DownloadClients", Client(Path.Combine(media, "downloads"), label: "jfmod-owned")),
            400, "invalid_label", "The per-operation ownership label prefix is reserved");
        await ExpectAsync(admin.PostAsJsonAsync("/JellyfinMod/Settings/DownloadClients", Client(Path.Combine(media, "downloads"), kind: "qbittorrent")),
            400, "unsupported_client_kind", "Only registered driver kinds are accepted");
        var clientDto = await ReadAsync(await admin.PostAsJsonAsync("/JellyfinMod/Settings/DownloadClients", Client(Path.Combine(media, "downloads"))),
            201, "Administrator creates the Transmission client");
        var clientId = clientDto.GetProperty("id").AsGuid();
        // Again the only client, so selected; clear it so readiness below starts from nothing selected.
        var secondSelection = await ReadAsync(await admin.GetAsync("/JellyfinMod/Settings/Acquisition"), 200, "Acquisition settings read");
        Assert(secondSelection.GetProperty("downloadClientId").AsGuid() == clientId, "A client created when none exists is selected");
        await ReadAsync(await admin.PatchAsJsonAsync("/JellyfinMod/Settings/Acquisition",
            new { downloadClientId = (Guid?)null, defaultQualityProfileId = (Guid?)null,
                revision = secondSelection.GetProperty("revision").GetInt32() }), 200, "The selection is cleared");
        var sameFilesystem = clientDto.GetProperty("sameFilesystemLibraryIds").EnumerateArray().Select(value => value.AsGuid()).ToHashSet();
        Assert(sameFilesystem.SetEquals([world.Movies.Id, world.Movies2.Id, world.Tv.Id]) &&
            clientDto.GetProperty("passwordConfigured").GetBoolean() && !clientDto.GetRawText().Contains(transmission.Password, StringComparison.Ordinal),
            "The client records which libraries share its filesystem and never returns its password");
        transmission.RpcVersion = 16;
        var oldRpc = await ReadAsync(await admin.PostAsync($"/JellyfinMod/Settings/DownloadClients/{clientId}/Test", null), 200, "Client test answers");
        Assert(!oldRpc.GetProperty("ok").GetBoolean() && oldRpc.GetProperty("code").GetString() == "client_unsupported_version",
            "A Transmission without label support fails the connection test");
        transmission.RpcVersion = 17;
        var clientTest = await ReadAsync(await admin.PostAsync($"/JellyfinMod/Settings/DownloadClients/{clientId}/Test", null), 200, "Client test answers");
        Assert(clientTest.GetProperty("ok").GetBoolean() && clientTest.GetProperty("version").GetString() == "4.0.6 (boundary)" &&
            clientTest.GetProperty("apiVersion").GetString() == "17" && transmission.HandshakeRejections > 0 && transmission.AddCalls == 0,
            "The client test completes the session-id handshake over real HTTP and adds nothing");
        var badPassword = await ReadAsync(await admin.PostAsJsonAsync("/JellyfinMod/Settings/DownloadClients",
            Client(Path.Combine(media, "downloads"), password: "not-the-password")), 201, "A client with a wrong password can be saved");
        var noneSelected = await ReadAsync(await admin.GetAsync("/JellyfinMod/Settings/Acquisition"), 200, "Acquisition settings read");
        Assert(noneSelected.GetProperty("downloadClientId").ValueKind == JsonValueKind.Null,
            "Creating a client while others exist never selects it, even with none selected");
        var acquisitionRevision = noneSelected.GetProperty("revision").GetInt32();
        var badTest = await ReadAsync(await admin.PostAsync($"/JellyfinMod/Settings/DownloadClients/{badPassword.GetProperty("id").AsGuid()}/Test", null),
            200, "Wrong password test answers");
        Assert(!badTest.GetProperty("ok").GetBoolean() && badTest.GetProperty("code").GetString() == "client_auth_failed",
            "Refused client credentials are reported safely");

        var settings = await ReadAsync(await admin.GetAsync("/JellyfinMod/Settings/Acquisition"), 200, "Acquisition settings read");
        Assert(!settings.GetProperty("ready").GetBoolean() && Strings(settings.GetProperty("blockers")).SequenceEqual(["no_download_client", "no_default_profile"]),
            "Readiness lists every missing prerequisite");
        Assert(!settings.GetProperty("enabled").GetBoolean(), "Grabs are not allowed while acquisition is not ready");
        // There is no "Allow grabs" switch (user, 2026-11-25): a save that still sends the retired field, as an older web's
        // does, is accepted and ignored, and grabs are allowed as soon as acquisition is ready.
        settings = await ReadAsync(await admin.PatchAsJsonAsync("/JellyfinMod/Settings/Acquisition",
            new { enabled = false, downloadClientId = clientId, defaultQualityProfileId = hdId, revision = acquisitionRevision }), 200,
            "Administrator selects the client and the default profile, with the retired enabled field set to false");
        Assert(settings.GetProperty("enabled").GetBoolean() && settings.GetProperty("ready").GetBoolean() &&
            settings.GetProperty("holdSeconds").GetInt32() == 2 && settings.GetProperty("seedProtectionMatchesClient").GetBoolean(),
            "Ready acquisition allows grabs whatever the retired field says, reports its hold, and with no XML endpoint seed protection " +
            "reads the selected client (P7.S7 default 12)");
        // Whole-review chunk 3a, P2 4: an update that fails after the proposed configuration was checked (here, its final
        // save) changes nothing at all: not the default profile, and not the revision.
        await using (var trigger = new ModDbContext(dbPath))
            await trigger.Database.ExecuteSqlRawAsync("CREATE TRIGGER jfmod_fail_acquisition BEFORE UPDATE OF Revision ON AcquisitionSettings " +
                "BEGIN SELECT RAISE(ABORT, 'injected: the final save fails'); END;");
        var interruptedUpdate = await admin.PatchAsJsonAsync("/JellyfinMod/Settings/Acquisition",
            new { downloadClientId = clientId, defaultQualityProfileId = sdId, revision = settings.GetProperty("revision").GetInt32() });
        await using (var trigger = new ModDbContext(dbPath))
            await trigger.Database.ExecuteSqlRawAsync("DROP TRIGGER jfmod_fail_acquisition;");
        var afterInterrupted = await ReadAsync(await admin.GetAsync("/JellyfinMod/Settings/Acquisition"), 200, "Acquisition settings read");
        Assert(!interruptedUpdate.IsSuccessStatusCode && afterInterrupted.GetProperty("ready").GetBoolean() &&
            afterInterrupted.GetProperty("defaultQualityProfileId").AsGuid() == hdId &&
            afterInterrupted.GetProperty("revision").GetInt32() == settings.GetProperty("revision").GetInt32(),
            $"An interrupted acquisition update leaves the previous settings in place (whole-review c3af4): {afterInterrupted.GetRawText()}");
        configuration.TransmissionRpcUrl = transmission.Endpoint.ToString();
        settings = await ReadAsync(await admin.GetAsync("/JellyfinMod/Settings/Acquisition"), 200, "Acquisition settings read");
        Assert(settings.GetProperty("seedProtectionMatchesClient").GetBoolean(), "Seed protection reading the same Transmission is reported: " + settings.GetRawText());
        await ExpectAsync(admin.DeleteAsync($"/JellyfinMod/Settings/QualityProfiles/{hdId}"), 409, "profile_is_default",
            "The default profile cannot be deleted");
        await ExpectAsync(admin.DeleteAsync($"/JellyfinMod/Settings/DownloadClients/{clientId}"), 409, "download_client_selected",
            "The selected client cannot be deleted");

        // ---- A3/A4: capability-first search, partial failures, hostile answers and explicit rejections.
        var noisy = new Dictionary<string, Guid>();
        foreach (var name in new[] { "qonly", "slow", "malformed", "ratelimit", "xxe", "big" })
        {
            var created = await ReadAsync(await admin.PostAsJsonAsync("/JellyfinMod/Settings/Indexers", new
            {
                name, baseUrl = new Uri(torznab.Address, $"/{name}/api").ToString(), enabled = true, categories = new[] { 2000, 5000 }, priority = 5,
                apiKey = new { action = "replace", value = torznab.Indexers[name].ApiKey }
            }), 201, "Indexer " + name + " created");
            noisy[name] = created.GetProperty("id").AsGuid();
        }

        var search = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}"), 200, "Movie release search answers");
        var outcomes = search.GetProperty("indexers").EnumerateArray().ToDictionary(value => value.GetProperty("name").GetString()!);
        Assert(outcomes["Good"].GetProperty("status").GetString() == "ok" && outcomes["Good"].GetProperty("resultCount").GetInt32() == 10,
            "The verified indexer returns every row across its pages");
        Assert(outcomes["slow"].GetProperty("status").GetString() == "timeout", "A slow indexer times out without failing the search");
        Assert(outcomes["malformed"].GetProperty("status").GetString() == "malformed_response", "Malformed XML is an error, not an empty result");
        Assert(outcomes["ratelimit"].GetProperty("status").GetString() == "rate_limited" &&
            outcomes["ratelimit"].GetProperty("retryAfterSeconds").GetInt32() == 120, "Rate-limit guidance is reported");
        Assert(outcomes["xxe"].GetProperty("status").GetString() == "malformed_response" && canary.Hits == 0,
            "A DTD/external entity in caps is refused and never resolved");
        Assert(outcomes["big"].GetProperty("truncated").GetBoolean() && outcomes["big"].GetProperty("resultCount").GetInt32() == 10 &&
            search.GetProperty("truncated").GetBoolean() && search.GetProperty("partial").GetBoolean(),
            "Pagination stops at its bound and says the result is truncated and partial");
        var goodQueries = good.Queries.Where(query => query.Contains("t=movie", StringComparison.Ordinal)).ToArray();
        Assert(goodQueries.Length == 5 && goodQueries.All(query => query.Contains("imdbid=0000100", StringComparison.Ordinal) &&
                query.Contains("cat=2000%2C5000", StringComparison.Ordinal) && query.Contains("limit=100", StringComparison.Ordinal)) &&
            Enumerable.Range(0, 5).All(page => goodQueries.Any(query => query.Contains($"offset={page * 2}", StringComparison.Ordinal))),
            "Movie search uses the advertised imdbid parameter and offset pagination");
        Assert(queryOnly.Queries.Any(query => query.Contains("t=movie", StringComparison.Ordinal) && query.Contains("q=Example%20Movie%202024", StringComparison.Ordinal)),
            "An indexer without provider ids receives only a text query");
        var rows = search.GetProperty("candidates").EnumerateArray().ToArray();
        var byTitle = rows.ToDictionary(row => row.GetProperty("rawTitle").GetString()!);
        Assert(!search.GetRawText().Contains(passkey, StringComparison.Ordinal) && !search.GetRawText().Contains("/dl/", StringComparison.Ordinal),
            "Search responses never contain download locators or passkeys");
        var best = byTitle["Example.Movie.2024.1080p.WEB-DL.DDP5.1.H.264-GRP"];
        var bestParsed = best.GetProperty("parsed");
        Assert(best.GetProperty("eligible").GetBoolean() && bestParsed.GetProperty("quality").GetString() == "webdl-1080p" &&
            bestParsed.GetProperty("codec").GetString() == "h264" && bestParsed.GetProperty("audio").GetString() == "DD+" &&
            bestParsed.GetProperty("group").GetString() == "GRP" && bestParsed.GetProperty("year").GetInt32() == 2024 &&
            best.GetProperty("match").GetProperty("identity").GetString() == "verified" &&
            best.GetProperty("seedRatio").GetDouble() == 1.0 && best.GetProperty("seedMinutes").GetInt32() == 2880 &&
            best.GetProperty("freeleech").ValueKind == JsonValueKind.Null,
            "An eligible release exposes parsed fields, verified identity, seed requirements and unknown flags as null");
        Assert(best.GetProperty("contributions").EnumerateArray().Any(item => item.GetProperty("code").GetString() == "quality_rank" &&
            item.GetProperty("points").GetInt32() == 500), "Score contributions are exposed");
        void Rejected(string title, string code) => Assert(!byTitle[title].GetProperty("eligible").GetBoolean() &&
            byTitle[title].GetProperty("rejections").EnumerateArray().Any(item => item.GetProperty("code").GetString() == code),
            $"{title} is rejected as {code}");
        Rejected("Example.Movie.2024.2160p.BluRay.REMUX.HEVC.TrueHD.Atmos-GRP", "quality_not_allowed");
        Rejected("Example.Movie.2024.HDCAM.x264-BAD", "quality_forbidden");
        Rejected("Other.Film.2019.1080p.WEB-DL-GRP", "identity_mismatch");
        Rejected("Example.Movie.2024.1080p.WEB-DL-EVIL", "download_host_not_allowed");
        Rejected("Example.Movie.2024.1080p.WEB-DL-V2", "unsupported_hash");
        // Most public trackers advertise no id search, so a title-and-year match is the only identity they can
        // give. It is grabbable by hand and marked as such; automation ignores it unless the indexer is trusted.
        var titleMatched = byTitle["Example.Movie.2024.1080p.WEB-DL-QONLY"];
        Assert(titleMatched.GetProperty("eligible").GetBoolean() &&
            titleMatched.GetProperty("match").GetProperty("identity").GetString() == "title" &&
            titleMatched.GetProperty("match").GetProperty("method").GetString()!.StartsWith("q", StringComparison.Ordinal),
            "A text-only indexer's release matching title and year is eligible and reported as a title match: " +
            titleMatched.GetRawText());
        Rejected("Example.Movie.1998.1080p.WEB-DL-QOLD", "year_mismatch");
        var freeleech = byTitle["Example.Movie.2024.720p.WEBRip.x264-GRP"];
        Assert(freeleech.GetProperty("eligible").GetBoolean() && freeleech.GetProperty("freeleech").GetBoolean() &&
            freeleech.GetProperty("contributions").EnumerateArray().Any(item => item.GetProperty("code").GetString() == "freeleech"),
            "Freeleech is reported and scored");
        var proper = byTitle["Example.Movie.2024.1080p.WEB-DL.PROPER-GRP2"];
        Assert(proper.GetProperty("eligible").GetBoolean() && proper.GetProperty("proper").GetBoolean() &&
            proper.GetProperty("infoHash").GetString() == properHash, "A base32 magnet is normalized to a lower-case v1 hash");
        // Release picker (2026-10-12): each row carries its page on the tracker for a person to open, from comments, else from a
        // guid that is a web address, and never one that carries the passkey or the indexer's API key; null when there is none.
        string? Details(string title) => byTitle[title].GetProperty("detailsUrl").GetString();
        Assert(Details("Example.Movie.2024.1080p.WEB-DL.DDP5.1.H.264-GRP") == "https://tracker.example/torrent/100" &&
            Details("Example.Movie.2024.1080p.BluRay.x265-HYB") == "https://tracker.example/torrent/good-j" &&
            Details("Example.Movie.2024.HDCAM.x264-BAD") == "https://tracker.example/torrent/good-d" &&
            Details("Example.Movie.2024.720p.WEBRip.x264-GRP") is null &&
            Details("Example.Movie.2024.2160p.BluRay.REMUX.HEVC.TrueHD.Atmos-GRP") is null &&
            Details("Example.Movie.2024.1080p.WEB-DL.PROPER-GRP2") is null &&
            rows.All(row => row.TryGetProperty("detailsUrl", out _)) && !search.GetRawText().Contains(good.ApiKey, StringComparison.Ordinal),
            "A release's page comes from comments, else an http guid, and never carries a passkey or the API key: " +
            string.Join(", ", rows.Select(row => row.GetProperty("detailsUrl").GetString() ?? "null")));
        var eligible = rows.TakeWhile(row => row.GetProperty("eligible").GetBoolean()).ToArray();
        Assert(eligible.Length == search.GetProperty("eligibleCount").GetInt32() &&
            rows.Skip(eligible.Length).All(row => !row.GetProperty("eligible").GetBoolean()) &&
            eligible.Zip(eligible.Skip(1)).All(pair => pair.First.GetProperty("score").GetInt32() >= pair.Second.GetProperty("score").GetInt32()),
            "Eligible releases come first, sorted by descending score");
        var rateQueries = rateLimited.Queries.Count;
        var again = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}"), 200, "Repeated search answers");
        Assert(rateLimited.Queries.Count == rateQueries &&
            again.GetProperty("indexers").EnumerateArray().Single(value => value.GetProperty("name").GetString() == "ratelimit")
                .GetProperty("status").GetString() == "rate_limited",
            "A rate-limited indexer is not asked again before its Retry-After");
        Assert(again.GetProperty("candidates").EnumerateArray().Where(row => row.GetProperty("indexerName").GetString() == "Good")
                .Select(row => row.GetProperty("releaseId").GetString())
                .SequenceEqual(rows.Where(row => row.GetProperty("indexerName").GetString() == "Good").Select(row => row.GetProperty("releaseId").GetString())),
            "Scoring and ordering are deterministic across searches");

        // Release picker (2026-10-10): languages and subtitles from attributes and from title tokens, additive in `parsed`.
        var attributed = best.GetProperty("parsed");
        string[] Codes(JsonElement parsed, string name) => parsed.GetProperty(name).EnumerateArray().Select(value => value.GetString()!).ToArray();
        Assert(Codes(attributed, "languages").SequenceEqual(["EN", "FR"]) && Codes(attributed, "subtitles").SequenceEqual(["DE"]) &&
            attributed.GetProperty("audioChannels").GetString() == "5.1",
            "Indexer language and subs attributes become ISO codes, and the title's channel count is read: " + attributed.GetRawText());
        var tokenParsed = byTitle["Example.Movie.2024.1080p.WEB-DL.DDP5.1.MULTi.GERMAN.VOSTFR-QLANG"].GetProperty("parsed");
        Assert(Codes(tokenParsed, "languages").SequenceEqual(["MULTI", "DE"]) && Codes(tokenParsed, "subtitles").SequenceEqual(["FR"]),
            "Title tokens give languages and subtitles when the indexer sends none: " + tokenParsed.GetRawText());
        Assert(Codes(proper.GetProperty("parsed"), "languages").Length == 0 && Codes(proper.GetProperty("parsed"), "subtitles").Length == 0 &&
            proper.GetProperty("parsed").GetProperty("audioChannels").ValueKind == JsonValueKind.Null,
            "A title that names no language or channels leaves the lists empty");

        // Release picker (2026-10-10): the progress side channel shows each indexer's state while the search runs.
        var progressKey = "progress-" + Guid.NewGuid().ToString("N");
        var running = admin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}&progressKey={progressKey}");
        var seenStates = new HashSet<string>();
        var progressSeen = 0;
        // P4.FU24: once the fast indexer has answered and the slow one still asks, its rows are readable from the progress and
        // grabbable by the search id the final answer will carry.
        JsonElement? early = null;
        JsonElement? earlyGrab = null;
        var grabbedWhileAsking = false;
        while (!running.IsCompleted)
        {
            var poll = await admin.GetAsync($"/JellyfinMod/Releases/Progress/{progressKey}");
            if (poll.StatusCode == System.Net.HttpStatusCode.OK)
            {
                progressSeen++;
                var read = Json.Parse(await poll.Content.ReadAsStringAsync());
                var lines = read.GetProperty("indexers").EnumerateArray().ToDictionary(line => line.GetProperty("name").GetString()!);
                foreach (var line in lines.Values) seenStates.Add(line.GetProperty("state").GetString()!);
                if (early is null && lines["Good"].GetProperty("state").GetString() == "ok" &&
                    lines["slow"].GetProperty("state").GetString() is "queued" or "verifying" or "asking")
                {
                    early = read;
                    var rowsSoFar = read.GetProperty("search").GetProperty("candidates").EnumerateArray().ToArray();
                    var bestSoFar = rowsSoFar.Single(row => row.GetProperty("rawTitle").GetString() == "Example.Movie.2024.1080p.WEB-DL.DDP5.1.H.264-GRP");
                    var grabbed = await admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab", new
                    {
                        searchId = read.GetProperty("search").GetProperty("searchId").AsGuid(),
                        releaseId = bestSoFar.GetProperty("releaseId").GetString(), idempotencyKey = "progressive-0001"
                    });
                    grabbedWhileAsking = !running.IsCompleted;
                    earlyGrab = await ReadAsync(grabbed, 202, "A row is grabbed while a slow indexer still asks");
                    // Cancelled during its hold: nothing reaches Transmission, and the rest of the suite starts from no active grab.
                    await ReadAsync(await admin.PostAsync($"/JellyfinMod/Grabs/{earlyGrab.Value.GetProperty("id").AsGuid()}/Cancel", null), 200,
                        "The early grab is cancelled");
                    // Access is read again on every poll: while the title is outside every library the requester can use, its
                    // rows so far are concealed (P4.FU24 review), and they come back with access.
                    Guid? library;
                    await using (var database = new ModDbContext(dbPath))
                    {
                        library = (await database.Entries.AsNoTracking().SingleAsync(entry => entry.Id == movieId)).TargetLibraryId;
                        await database.Database.ExecuteSqlInterpolatedAsync($"UPDATE Entries SET TargetLibraryId = {Guid.NewGuid()} WHERE Id = {movieId}");
                    }
                    var concealed = (await admin.GetAsync($"/JellyfinMod/Releases/Progress/{progressKey}")).StatusCode;
                    await using (var database = new ModDbContext(dbPath))
                        await database.Database.ExecuteSqlInterpolatedAsync($"UPDATE Entries SET TargetLibraryId = {library} WHERE Id = {movieId}");
                    var restored = (await admin.GetAsync($"/JellyfinMod/Releases/Progress/{progressKey}")).StatusCode;
                    Assert(concealed == System.Net.HttpStatusCode.NotFound && restored == System.Net.HttpStatusCode.OK,
                        $"The rows so far are concealed while the requester cannot read the title: {concealed}, then {restored}");
                }
            }

            await Task.Delay(100);
        }

        var progressed = await ReadAsync(await running, 200, "Search with a progress key answers");
        Assert(early is { } first && first.GetProperty("search") is var soFar &&
            soFar.GetProperty("searchId").AsGuid() == progressed.GetProperty("searchId").AsGuid() &&
            soFar.GetProperty("grab").GetProperty("available").GetBoolean() &&
            soFar.GetProperty("candidates").EnumerateArray().Count(row => row.GetProperty("indexerName").GetString() == "Good") == 10 &&
            !soFar.GetProperty("candidates").EnumerateArray().Any(row => row.GetProperty("indexerName").GetString() == "slow") &&
            soFar.GetProperty("candidates").EnumerateArray().Where(row => row.GetProperty("indexerName").GetString() == "Good")
                .Select(row => row.GetProperty("releaseId").GetString())
                .SequenceEqual(progressed.GetProperty("candidates").EnumerateArray().Where(row => row.GetProperty("indexerName").GetString() == "Good")
                    .Select(row => row.GetProperty("releaseId").GetString())),
            "While the slow indexer asks, the fast one's rows are readable from the progress, ranked as in the final answer, under its search id: " +
            (early?.GetRawText() ?? "no early progress"));
        Assert(grabbedWhileAsking && earlyGrab?.GetProperty("state").GetString() == "pending" && transmission.AddCalls == 0,
            "A row is grabbable while another indexer still asks, and the cancelled grab sends nothing");
        var finalProgress = Json.Parse(await admin.GetStringAsync($"/JellyfinMod/Releases/Progress/{progressKey}"));
        var finalLines = finalProgress.GetProperty("indexers").EnumerateArray().ToDictionary(line => line.GetProperty("name").GetString()!);
        Assert(progressSeen > 3 && seenStates.Contains("asking") && finalProgress.GetProperty("finished").GetBoolean() &&
            finalLines.Count == progressed.GetProperty("indexers").GetArrayLength() &&
            finalLines["Good"].GetProperty("state").GetString() == "ok" && finalLines["Good"].GetProperty("resultCount").GetInt32() == 10 &&
            finalLines["slow"].GetProperty("state").GetString() == "timeout",
            "The progress follows each indexer from waiting to its outcome and ends finished: " + string.Join(",", seenStates));
        Assert((await admin2.GetAsync($"/JellyfinMod/Releases/Progress/{progressKey}")).StatusCode == System.Net.HttpStatusCode.NotFound &&
            (await admin.GetAsync("/JellyfinMod/Releases/Progress/unknown-key")).StatusCode == System.Net.HttpStatusCode.NotFound &&
            (await admin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}&progressKey=bad%20key!")).StatusCode == System.Net.HttpStatusCode.BadRequest &&
            (await anonymous.GetAsync($"/JellyfinMod/Releases/Progress/{progressKey}")).StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden,
            "Another user and an unknown key get 404, a malformed key is refused, and a request without sign-in is refused");

        // Picker profile changes rescore one search without touching the entry's saved profile.
        var small = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}&profileId={sdId}"), 200, "Rescored search");
        var smallGood = small.GetProperty("indexers").EnumerateArray().Single(value => value.GetProperty("name").GetString() == "Good");
        Assert(smallGood.GetProperty("status").GetString() == "ok" && smallGood.GetProperty("resultCount").GetInt32() == 10,
            "The rescored search has every row of the verified indexer: " + smallGood.GetRawText());
        var smallRows = small.GetProperty("candidates").EnumerateArray().ToDictionary(row => row.GetProperty("rawTitle").GetString()!);
        Assert(small.GetProperty("profile").GetProperty("id").AsGuid() == sdId && !small.GetProperty("profile").GetProperty("inherited").GetBoolean() &&
            !smallRows["Example.Movie.2024.1080p.WEB-DL.DDP5.1.H.264-GRP"].GetProperty("eligible").GetBoolean() &&
            smallRows["Example.Movie.2024.720p.WEBRip.x264-GRP"].GetProperty("eligible").GetBoolean(),
            "A picker profile produces a new evaluated snapshot");
        var movieDetail = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Entries/{movieId}"), 200, "Entry detail");
        Assert(movieDetail.GetProperty("entry").GetProperty("qualityProfileId").ValueKind == JsonValueKind.Null,
            "Searching never changes the entry's saved profile");

        foreach (var id in noisy.Values)
        {
            var current = Json.Parse(await admin.GetStringAsync("/JellyfinMod/Settings/Indexers")).EnumerateArray()
                .Single(value => value.GetProperty("id").AsGuid() == id);
            await ReadAsync(await admin.PatchAsJsonAsync($"/JellyfinMod/Settings/Indexers/{id}", new
            {
                name = current.GetProperty("name").GetString(), baseUrl = current.GetProperty("baseUrl").GetString(), enabled = false,
                categories = new[] { 2000, 5000 }, priority = 5, revision = current.GetProperty("revision").GetInt32()
            }), 200, "Noisy indexer disabled");
        }

        async Task<Guid> AddIndexerAsync(string name, int dailyQueryBudget = 200, int minIntervalSeconds = 0) => (await ReadAsync(await admin.PostAsJsonAsync(
            "/JellyfinMod/Settings/Indexers", new
            {
                name, baseUrl = new Uri(torznab.Address, $"/{name}/api").ToString(), enabled = true, categories = new[] { 2000, 5000 },
                priority = 5, minIntervalSeconds, dailyQueryBudget, apiKey = new { action = "replace", value = torznab.Indexers[name].ApiKey }
            }), 201, "Indexer " + name + " created")).GetProperty("id").AsGuid();
        async Task DisableIndexerAsync(Guid id)
        {
            var current = Json.Parse(await admin.GetStringAsync("/JellyfinMod/Settings/Indexers")).EnumerateArray()
                .Single(value => value.GetProperty("id").AsGuid() == id);
            await ReadAsync(await admin.PatchAsJsonAsync($"/JellyfinMod/Settings/Indexers/{id}", new
            {
                name = current.GetProperty("name").GetString(), baseUrl = current.GetProperty("baseUrl").GetString(), enabled = false,
                categories = new[] { 2000, 5000 }, priority = 5, revision = current.GetProperty("revision").GetInt32()
            }), 200, "Indexer disabled");
        }

        // 2026-10-24: an id counts only when both sides know it. A title found in the library (here TMDB id 101, no IMDb id,
        // no metadata, Jellyfin's visibility recorded) takes a release that reports an IMDb id and its own TMDB id; a release
        // whose TMDB id is another title's stays refused; and a title that knows its IMDb id still refuses a release reporting
        // another one with its TMDB id.
        var native = Guid.NewGuid();
        await using (var database = new ModDbContext(dbPath))
            await database.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO Entries (Id, MediaType, TmdbId, Title, Year, State, Monitored, AddedAt, TargetLibraryId, RetentionPolicy, NativeTagsJson)
                VALUES ({native}, 'movie', 101, 'Native Film', 1999, 0, 0, {DateTime.UtcNow}, {world.Movies.Id}, 0, '[]')
                """);
        var reloaded = Guid.NewGuid();
        await using (var database = new ModDbContext(dbPath))
            await database.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO Entries (Id, MediaType, TmdbId, Title, Year, State, Monitored, AddedAt, TargetLibraryId, RetentionPolicy, NativeTagsJson)
                VALUES ({reloaded}, 'movie', 604, 'The Matrix Reloaded', 2003, 0, 0, {DateTime.UtcNow}, {world.Movies.Id}, 0, '[]')
                """);
        var idsScript = new IndexerScript { ApiKey = "ids-key", Caps = TorznabBoundary.Caps("q,imdbid,tmdbid", "q") };
        idsScript.MovieItems.AddRange([
            new("Native.Film.1999.1080p.WEB-DL-NIDS", "ids-a", dl("missing"), 4_000_000_000, 30,
                Attributes(("imdbid", "0133093"), ("tmdbid", "101"))),
            new("Native.Film.Resurrections.2021.1080p.WEB-DL-NRES", "ids-b", dl("missing"), 4_000_000_000, 30,
                Attributes(("imdbid", "10838180"), ("tmdbid", "624860"))),
            new("Example.Movie.2024.1080p.WEB-DL-WIMDB", "ids-c", dl("missing"), 4_000_000_000, 30,
                Attributes(("imdbid", "7777777"), ("tmdbid", "100"))),
            // TMDB numbers movies and series apart, so a series can carry the movie's number (live: Teen Titans and The Matrix
            // Reloaded are both 604); its TVDB id gives it away.
            new("Other.Show.2003.1080p.WEB-DL-NTV", "ids-d", dl("missing"), 4_000_000_000, 30,
                Attributes(("imdbid", "0343314"), ("tmdbid", "101"), ("tvdbid", "71503"))),
            // A TMDB id counts only within the release's kind (2026-10-24), decided from its categories and name: the series
            // pack filed under TV, and a row filed under TV with no year or season, are refused for the movie with the same
            // number; the film filed under Movies (an RSS category element, plus a tracker's own number that is ignored) is it;
            // a film filed under TV but named like a film (a year, no season) is undecided and compared by id as before.
            new("Teen.Titans.S01.1080p.WEB-DL-TTPACK", "ids-e", dl("missing"), 4_000_000_000, 30,
                Attributes(("tmdbid", "604"), ("category", "5000"))),
            new("The.Matrix.Reloaded.1080p.WEB-DL-MRNOYEAR", "ids-f", dl("missing"), 4_000_000_000, 30,
                Attributes(("tmdbid", "604"), ("category", "5040"))),
            new("The.Matrix.Reloaded.2003.1080p.WEB-DL-MRFILM", "ids-g", dl("missing"), 4_000_000_000, 30,
                Attributes(("tmdbid", "604")), Categories: [2040, 100045]),
            new("The.Matrix.Reloaded.2003.1080p.WEB-DL-MRTV", "ids-h", dl("missing"), 4_000_000_000, 30,
                Attributes(("tmdbid", "604"), ("category", "5000")))
        ]);
        torznab.Indexers["ids"] = idsScript;
        var idsId = await AddIndexerAsync("ids");
        var nativeSearch = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={native}"), 200, "Native title search");
        var nativeRows = nativeSearch.GetProperty("candidates").EnumerateArray().ToDictionary(row => row.GetProperty("rawTitle").GetString()!);
        string Codes2(JsonElement row) => string.Join(",", row.GetProperty("rejections").EnumerateArray().Select(item => item.GetProperty("code").GetString()));
        var sameTitle = nativeRows["Native.Film.1999.1080p.WEB-DL-NIDS"];
        // The entry has no runtime, so the default profile's size limit refuses it for that alone (runtime_unknown).
        Assert(sameTitle.GetProperty("match").GetProperty("identity").GetString() == "verified" &&
            Codes2(sameTitle) == "runtime_unknown",
            "A release reporting an IMDb id and the title's TMDB id is the title for one that knows only its TMDB id: " + sameTitle.GetRawText());
        Assert(Codes2(nativeRows["Native.Film.Resurrections.2021.1080p.WEB-DL-NRES"]).Contains("identity_mismatch") &&
            Codes2(nativeRows["Example.Movie.2024.1080p.WEB-DL-WIMDB"]).Contains("identity_mismatch") &&
            Codes2(nativeRows["Other.Show.2003.1080p.WEB-DL-NTV"]).Contains("identity_mismatch"),
            "A release whose TMDB id is another title's, or that the indexer names a TV series, is refused as a different title");
        var knownImdb = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}"), 200, "Known IMDb search");
        var wrongImdb = knownImdb.GetProperty("candidates").EnumerateArray()
            .Single(row => row.GetProperty("rawTitle").GetString() == "Example.Movie.2024.1080p.WEB-DL-WIMDB");
        Assert(!wrongImdb.GetProperty("eligible").GetBoolean() && Codes2(wrongImdb).Contains("identity_mismatch"),
            "A title that knows its IMDb id refuses a release reporting another IMDb id, even with the title's TMDB id: " + Codes2(wrongImdb));
        var reloadedSearch = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={reloaded}"), 200, "Movie sharing a series' TMDB id");
        var reloadedRows = reloadedSearch.GetProperty("candidates").EnumerateArray().ToDictionary(row => row.GetProperty("rawTitle").GetString()!);
        bool ListedAsSeries(JsonElement row) => row.GetProperty("match").GetProperty("identity").GetString() == "mismatch" &&
            row.GetProperty("rejections").EnumerateArray().Any(item => item.GetProperty("code").GetString() == "identity_mismatch" &&
                item.GetProperty("message").GetString() == "The indexer lists this release as a TV series, not a movie.");
        var titansPack = reloadedRows["Teen.Titans.S01.1080p.WEB-DL-TTPACK"];
        Assert(ListedAsSeries(titansPack) && Codes2(titansPack).Contains("media_type_mismatch") &&
            ListedAsSeries(reloadedRows["The.Matrix.Reloaded.1080p.WEB-DL-MRNOYEAR"]) &&
            ListedAsSeries(nativeRows["Other.Show.2003.1080p.WEB-DL-NTV"]),
            "A release the indexer files as a series is refused for a movie with the same TMDB number: " + titansPack.GetRawText());
        foreach (var film in new[] { "The.Matrix.Reloaded.2003.1080p.WEB-DL-MRFILM", "The.Matrix.Reloaded.2003.1080p.WEB-DL-MRTV" })
            Assert(reloadedRows[film].GetProperty("match").GetProperty("identity").GetString() == "verified" && Codes2(reloadedRows[film]) == "runtime_unknown",
                "A film filed under Movies, or under TV but named like a film, is the movie with its TMDB id: " + reloadedRows[film].GetRawText());
        await DisableIndexerAsync(idsId);
        var removedReloaded = await admin.DeleteAsync($"/JellyfinMod/Entries/{reloaded}");
        Assert(removedReloaded.IsSuccessStatusCode, $"The TMDB 604 test title is removed: {(int)removedReloaded.StatusCode}");
        var removedNative = await admin.DeleteAsync($"/JellyfinMod/Entries/{native}");
        Assert(removedNative.IsSuccessStatusCode, $"The native test title is removed: {(int)removedNative.StatusCode}");

        // Whole-review chunk 2a, P2 4: two units of budget left. Two concurrent searches that each fall back through every
        // query the indexer allows may send two queries between them, not one batch each.
        var sparseId = await AddIndexerAsync("sparse", dailyQueryBudget: 2);
        var concurrentSearches = await Task.WhenAll(admin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}"),
            admin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}"));
        var sparseQueries = sparse.Queries.Count(query => !query.Contains("t=caps", StringComparison.Ordinal));
        int storedSparse;
        await using (var database = new ModDbContext(dbPath))
            storedSparse = (await database.IndexerBudgets.AsNoTracking().SingleAsync(value => value.IndexerId == sparseId)).QueriesUsed;
        // Codex round 2 P2: both searches answer (a concurrent first budget row is not an error), and the row stores both.
        Assert(sparseQueries == 2 && concurrentSearches.All(response => response.StatusCode == HttpStatusCode.OK) && storedSparse == 2,
            $"An indexer's daily budget stops queries at its limit, across pages, fallbacks and concurrent searches " +
            $"(whole-review c2af4): {sparseQueries} queries for a budget of 2, statuses " +
            $"{string.Join("/", concurrentSearches.Select(response => (int)response.StatusCode))}, stored {storedSparse}");
        var exhausted = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}"), 200, "Search after the budget");
        Assert(exhausted.GetProperty("indexers").EnumerateArray().Single(value => value.GetProperty("name").GetString() == "sparse")
                .GetProperty("status").GetString() == "budget_exhausted" &&
            sparse.Queries.Count(query => !query.Contains("t=caps", StringComparison.Ordinal)) == 2,
            "Once the budget is used up the indexer is not asked again and says why");
        await DisableIndexerAsync(sparseId);

        // Codex round 2 P2: another search saves a higher count while this one is under way. This search's save comes last
        // and must not move the stored count backwards.
        var ordered = new IndexerScript { ApiKey = "ordered-key", Caps = TorznabBoundary.Caps("q,imdbid", "q") };
        torznab.Indexers["ordered"] = ordered;
        var orderedId = await AddIndexerAsync("ordered");
        ordered.Override = async context =>
        {
            if (context.Request.Query["t"] == "caps") return false;
            await using var database = new ModDbContext(dbPath);
            await database.IndexerBudgets.Where(value => value.IndexerId == orderedId)
                .ExecuteUpdateAsync(set => set.SetProperty(value => value.QueriesUsed, 50));
            return false;
        };
        await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}"), 200, "Search while another saves its count");
        ordered.Override = null;
        int storedOrdered;
        await using (var database = new ModDbContext(dbPath))
            storedOrdered = (await database.IndexerBudgets.AsNoTracking().SingleAsync(value => value.IndexerId == orderedId)).QueriesUsed;
        Assert(storedOrdered >= 50, $"A search's saved query count never moves the stored count backwards (Codex round 2 P2): {storedOrdered}");
        await DisableIndexerAsync(orderedId);

        // Final review, finding 5 (whole-review c2a-F4): a search cancelled after one indexer received its queries, while
        // another has not answered, still stores the queries that went out; a restart reads them from the stored row.
        var sentScript = new IndexerScript { ApiKey = "sent-key", Caps = TorznabBoundary.Caps("q,imdbid", "q") };
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sentScript.Override = context =>
        {
            if (context.Request.Query["t"] != "caps") reached.TrySetResult();
            return Task.FromResult(false);
        };
        torznab.Indexers["sent"] = sentScript;
        torznab.Indexers["hang"] = new IndexerScript
        {
            ApiKey = "hang-key", Caps = TorznabBoundary.Caps("q,imdbid", "q"),
            Override = async context =>
            {
                if (context.Request.Query["t"] == "caps") return false;
                try
                {
                    await Task.Delay(Timeout.Infinite, context.RequestAborted);
                }
                catch (OperationCanceledException)
                {
                }

                return true;
            }
        };
        var sentId = await AddIndexerAsync("sent");
        var hangId = await AddIndexerAsync("hang");
        using (var cancel = new CancellationTokenSource())
        {
            var searching = admin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}", cancel.Token);
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(60));
            await Task.Delay(1000);
            cancel.Cancel();
            try
            {
                await searching;
            }
            catch (OperationCanceledException)
            {
            }
        }

        var sentQueries = sentScript.Queries.Count(query => !query.Contains("t=caps", StringComparison.Ordinal));
        int storedSent = 0;
        for (var attempt = 0; attempt < 100 && storedSent < sentQueries; attempt++)
        {
            await Task.Delay(100);
            await using var database = new ModDbContext(dbPath);
            storedSent = (await database.IndexerBudgets.AsNoTracking().SingleOrDefaultAsync(value => value.IndexerId == sentId))?.QueriesUsed ?? 0;
        }

        Assert(sentQueries > 0 && storedSent == sentQueries,
            $"A cancelled search stores every query that went out (final review, finding 5): {sentQueries} sent, {storedSent} stored");
        await DisableIndexerAsync(sentId);
        await DisableIndexerAsync(hangId);

        // Final review 2, finding 2: a search cancelled after an indexer's full first page arrived, while the plugin is still
        // reading it, never stores the next page's query, which is never sent. The page is large, so reading it takes a while;
        // the search is cancelled as soon as the indexer has written it. Over three searches the stored count must equal the
        // queries the indexer received, whichever side of the next page each cancellation lands on.
        var heavyFeed = new System.Text.StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?><rss version=\"2.0\" " +
            "xmlns:torznab=\"http://torznab.com/schemas/2015/feed\"><channel><title>paged</title>");
        for (var item = 0; item < 100; item++)
        {
            heavyFeed.Append($"<item><title>Unrelated.Release.{item}.2010.1080p.WEB-DL-GRP</title><guid>paged-{item}</guid>");
            for (var attribute = 0; attribute < 900; attribute++) heavyFeed.Append($"<torznab:attr name=\"x{attribute}\" value=\"{attribute}\"/>");
            heavyFeed.Append("</item>");
        }

        heavyFeed.Append("</channel></rss>");
        var heavyBytes = System.Text.Encoding.UTF8.GetBytes(heavyFeed.ToString());
        var pageWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pagedScript = new IndexerScript { ApiKey = "paged-key", Caps = TorznabBoundary.Caps("q,imdbid", "q") };
        pagedScript.Override = async context =>
        {
            if (context.Request.Query["t"] == "caps") return false;
            context.Response.ContentType = "application/rss+xml";
            context.Response.ContentLength = heavyBytes.Length;
            await context.Response.Body.WriteAsync(heavyBytes);
            await context.Response.CompleteAsync();
            pageWritten.TrySetResult();
            return true;
        };
        torznab.Indexers["paged"] = pagedScript;
        var pagedId = await AddIndexerAsync("paged");
        for (var attempt = 0; attempt < 3; attempt++)
        {
            pageWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancel = new CancellationTokenSource();
            var searching = admin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}", cancel.Token);
            await pageWritten.Task.WaitAsync(TimeSpan.FromSeconds(60));
            cancel.Cancel();
            try
            {
                await searching;
            }
            catch (OperationCanceledException)
            {
            }

            await Task.Delay(1500);
        }

        var pagedReceived = pagedScript.Queries.Count(query => !query.Contains("t=caps", StringComparison.Ordinal));
        int pagedStored = -1;
        for (var attempt = 0; attempt < 50 && pagedStored != pagedReceived; attempt++)
        {
            await Task.Delay(100);
            await using var database = new ModDbContext(dbPath);
            pagedStored = (await database.IndexerBudgets.AsNoTracking().SingleOrDefaultAsync(value => value.IndexerId == pagedId))?.QueriesUsed ?? 0;
        }

        // At least one cancellation must land between a page and the next, or the case proves nothing: each search sends at
        // least its first page, and a search that also sent its next page sent two.
        Assert(pagedReceived >= 3 && pagedReceived < 6 && pagedStored == pagedReceived,
            $"A search cancelled between one page and the next stores only the queries the indexer received (final review 2, finding 2): " +
            $"{pagedReceived} received, {pagedStored} stored");
        await DisableIndexerAsync(pagedId);

        // Final Pi review, finding 2: an indexer that sends its headers and then cuts its answer off fails as that indexer, not
        // as the search: the search answers, reports the indexer unavailable, and stores the query it sent, so a restart cannot
        // spend it again.
        var cut = new IndexerScript { ApiKey = "cut-key", Caps = TorznabBoundary.Caps("q,imdbid", "q") };
        cut.Override = async context =>
        {
            if (context.Request.Query["t"] == "caps") return false;
            context.Response.ContentType = "application/rss+xml";
            context.Response.ContentLength = 100_000;
            await context.Response.Body.WriteAsync(System.Text.Encoding.UTF8.GetBytes(
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?><rss version=\"2.0\"><channel><title>cut</title>"));
            await context.Response.Body.FlushAsync();
            context.Abort();
            return true;
        };
        torznab.Indexers["cut"] = cut;
        var cutId = await AddIndexerAsync("cut");
        string? cutOutcome = null;
        int cutStatus;
        using (var cutSearch = await admin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}"))
        {
            cutStatus = (int)cutSearch.StatusCode;
            if (cutSearch.IsSuccessStatusCode)
            {
                cutOutcome = Json.Parse(await cutSearch.Content.ReadAsStringAsync()).GetProperty("indexers").EnumerateArray()
                    .Single(value => value.GetProperty("name").GetString() == "cut").GetProperty("status").GetString();
            }
        }

        var cutReceived = cut.Queries.Count(query => !query.Contains("t=caps", StringComparison.Ordinal));
        int cutStored = -1;
        for (var attempt = 0; attempt < 50 && cutStored != cutReceived; attempt++)
        {
            await Task.Delay(100);
            await using var database = new ModDbContext(dbPath);
            cutStored = (await database.IndexerBudgets.AsNoTracking().SingleOrDefaultAsync(value => value.IndexerId == cutId))?.QueriesUsed ?? 0;
        }

        Assert(cutStatus == 200 && cutOutcome == "unavailable" && cutReceived == 1 && cutStored == 1,
            $"An indexer that cuts its answer off fails alone and its sent query is stored (final Pi review, finding 2): search {cutStatus}, " +
            $"outcome {cutOutcome}, {cutReceived} received, {cutStored} stored");
        await DisableIndexerAsync(cutId);

        // Good paces its own queries ten seconds apart, so while it is enabled every search here lasts until its next slot,
        // and the pacing these two cases time is hidden behind it. They run with only their own indexer enabled.
        async Task SetGoodEnabledAsync(bool enabled)
        {
            var revision = Json.Parse(await admin.GetStringAsync("/JellyfinMod/Settings/Indexers")).EnumerateArray()
                .Single(value => value.GetProperty("id").AsGuid() == goodId).GetProperty("revision").GetInt32();
            await ReadAsync(await admin.PatchAsJsonAsync($"/JellyfinMod/Settings/Indexers/{goodId}", new
            {
                name = "Good", baseUrl = new Uri(torznab.Address, "/good/api").ToString(), enabled, categories = new[] { 2000, 5000 },
                priority = 1, minimumSeedRatio = 1.0, minimumSeedMinutes = 2880, revision, apiKey = new { action = "unchanged" }
            }), 200, enabled ? "Good indexer enabled again" : "Good indexer set aside");
        }

        await SetGoodEnabledAsync(false);

        // Codex round 2 P2: a search abandoned while it waits out the minimum interval sent nothing, so it gives back its
        // unit of the budget: with two units, the first search and a later one both run.
        var paced = new IndexerScript { ApiKey = "paced-key", Caps = TorznabBoundary.Caps("q,imdbid", "q") };
        // It answers the first query, so a search sends one query and falls back through nothing.
        paced.MovieItems.Add(new("Example.Movie.2024.1080p.WEB-DL-PACED", "p-a", dl("movie"), 4_000_000_000, 60, []));
        torznab.Indexers["paced"] = paced;
        // Ten seconds apart, so the abandoned search is still waiting when it is cancelled however slowly the first one ends.
        var pacedId = await AddIndexerAsync("paced", dailyQueryBudget: 2, minIntervalSeconds: 10);
        bool PacedQuery(string query) => !query.Contains("t=caps", StringComparison.Ordinal);
        // A search the caller abandons: run in this process, as automation runs it, and cancelled while it waits.
        async Task AbandonedSearchAsync(CancellationToken token)
        {
            using var scope = host.Service<IServiceScopeFactory>().CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<ModDbContext>();
            var target = await database.Entries.AsNoTracking().SingleAsync(value => value.Id == movieId);
            var profile = await database.AcquisitionQualityProfiles.AsNoTracking().OrderBy(value => value.Name).FirstAsync();
            var revision = (await database.AcquisitionSettings.AsNoTracking().SingleAsync()).Revision;
            try
            {
                await scope.ServiceProvider.GetRequiredService<ReleaseSearchService>().SearchAsync(world.Admin.Id,
                    ReleaseTargets.For(target, null), new EvaluationProfile(profile.Id, profile.Name, profile.Revision,
                        AcquisitionConfiguration.Qualities(profile), profile.MinimumBytesPerHour, profile.MaximumBytesPerHour),
                    true, revision, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Given up while it waited for its slot.
            }
        }

        var pacedClock = Stopwatch.StartNew();
        var pacedArrivals = new System.Collections.Concurrent.ConcurrentQueue<string>();
        paced.Override = context =>
        {
            if (context.Request.Query["t"] != "caps") pacedArrivals.Enqueue($"{pacedClock.Elapsed.TotalSeconds:F1}s");
            return Task.FromResult(false);
        };
        await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}"), 200, "The first paced search runs at once");
        var pacedAfterFirst = pacedClock.Elapsed.TotalSeconds;
        using (var abandon = new CancellationTokenSource(TimeSpan.FromMilliseconds(800)))
            await AbandonedSearchAsync(abandon.Token);

        var pacedBefore = paced.Queries.Count(PacedQuery);
        var later = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}"), 200, "A later paced search");
        var laterStatus = later.GetProperty("indexers").EnumerateArray().Single(value => value.GetProperty("name").GetString() == "paced")
            .GetProperty("status").GetString();
        Assert(pacedBefore == 1 && laterStatus != "budget_exhausted" && paced.Queries.Count(PacedQuery) == 2,
            $"An abandoned wait gives its unit of the budget back (Codex round 2 P2): {pacedBefore} sent before, then {laterStatus}, " +
            $"{paced.Queries.Count(PacedQuery)} in all, arriving {string.Join(",", pacedArrivals)}; first search done {pacedAfterFirst:F1}s");
        await DisableIndexerAsync(pacedId);

        // Codex delta review 2: three searches queue on an indexer ten seconds apart. The second is abandoned while it waits;
        // the third moves up into its slot instead of waiting behind a query that was never sent.
        var queued = new IndexerScript { ApiKey = "queued-key", Caps = TorznabBoundary.Caps("q,imdbid", "q") };
        queued.MovieItems.Add(new("Example.Movie.2024.1080p.WEB-DL-QUEUED", "u-a", dl("movie"), 4_000_000_000, 60, []));
        torznab.Indexers["queued"] = queued;
        var queuedId = await AddIndexerAsync("queued", dailyQueryBudget: 10, minIntervalSeconds: 10);
        bool QueuedQuery(string query) => !query.Contains("t=caps", StringComparison.Ordinal);
        await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}"), 200, "The first queued search runs at once");
        using var abandonSecond = new CancellationTokenSource();
        var second = AbandonedSearchAsync(abandonSecond.Token);
        await Task.Delay(300);
        var thirdClock = Stopwatch.StartNew();
        var third = admin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}");
        await Task.Delay(700);
        await abandonSecond.CancelAsync();
        await second;

        using (var thirdResponse = await third)
        {
            thirdClock.Stop();
            Assert(thirdResponse.IsSuccessStatusCode && thirdClock.Elapsed < TimeSpan.FromSeconds(15) && queued.Queries.Count(QueuedQuery) == 2,
                $"A search behind an abandoned wait moves up into its slot (Codex delta review 2): third answered after " +
                $"{thirdClock.Elapsed.TotalSeconds:F1}s, {queued.Queries.Count(QueuedQuery)} queries sent");
        }

        await DisableIndexerAsync(queuedId);

        // Pi review 1, finding 2: a query counts on the day it is sent. A search's first query reserved just before UTC midnight
        // waits out the minimum interval and goes out after it; the stored row then holds that one query on the new day,
        // not two on the old one, where the new day would not see it.
        var midnight = new IndexerScript { ApiKey = "midnight-key", Caps = TorznabBoundary.Caps("q,imdbid", "q") };
        midnight.MovieItems.Add(new("Example.Movie.2024.1080p.WEB-DL-MIDNIGHT", "m-a", dl("movie"), 4_000_000_000, 60, []));
        torznab.Indexers["midnight"] = midnight;
        var midnightId = await AddIndexerAsync("midnight", dailyQueryBudget: 6, minIntervalSeconds: 10);
        var midnightClock = Stopwatch.StartNew();
        var midnightArrivals = new System.Collections.Concurrent.ConcurrentQueue<double>();
        midnight.Override = context =>
        {
            if (context.Request.Query["t"] != "caps") midnightArrivals.Enqueue(midnightClock.Elapsed.TotalSeconds);
            return Task.FromResult(false);
        };
        var offsetBeforeMidnight = time.Offset;
        var shiftedNow = time.GetUtcNow().UtcDateTime;
        time.Offset += shiftedNow.Date.AddDays(1) - shiftedNow - TimeSpan.FromSeconds(6);
        var newDay = time.GetUtcNow().UtcDateTime.Date.AddDays(1);
        try
        {
            await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}"), 200, "The search before midnight runs at once");
            var reservedBefore = time.GetUtcNow().UtcDateTime < newDay;
            await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}"), 200, "The search that waits past midnight");
            IndexerBudgetState? midnightRow = null;
            for (var attempt = 0; attempt < 50 && midnightRow?.Day != newDay; attempt++)
            {
                await Task.Delay(100);
                await using var database = new ModDbContext(dbPath);
                midnightRow = await database.IndexerBudgets.AsNoTracking().SingleOrDefaultAsync(value => value.IndexerId == midnightId);
            }

            var midnightSent = midnight.Queries.Count(query => !query.Contains("t=caps", StringComparison.Ordinal));
            Assert(reservedBefore && midnightSent == 2 && midnightRow is { } row && row.Day == newDay && row.QueriesUsed == 1,
                $"A query reserved before midnight and sent after it counts on the day it is sent (Pi review 1, finding 2): " +
                $"reserved before midnight {reservedBefore}, {midnightSent} sent, stored {midnightRow?.Day:yyyy-MM-dd} " +
                $"{midnightRow?.QueriesUsed} for {newDay:yyyy-MM-dd}");

            // Pi reviews 3 and 4: searches already queued when the clock is set back keep their order and spacing, and none
            // waits for the old clock. Three wait ten seconds apart; the clock goes back about a day; a fourth search, which
            // reads the budget row stored before the change, queues behind them; then the first is abandoned, and every one
            // behind it moves up a slot. They are answered about ten seconds apart, the last about thirty seconds in: a queue
            // that did not move up would answer the last about forty seconds in, with a twenty-second gap.
            midnightArrivals.Clear();
            var queuedAt = midnightClock.Elapsed.TotalSeconds;
            using var abandonQueued = new CancellationTokenSource();
            var abandonedQueued = AbandonedSearchAsync(abandonQueued.Token);
            await Task.Delay(300);
            var secondQueued = admin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}");
            await Task.Delay(300);
            var thirdQueued = admin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}");
            await Task.Delay(300);
            time.Offset = offsetBeforeMidnight;
            var afterChange = admin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}");
            await Task.Delay(600);
            await abandonQueued.CancelAsync();
            await abandonedQueued;
            var queuedStatuses = (await Task.WhenAll(secondQueued, thirdQueued, afterChange)).Select(response => (int)response.StatusCode).ToArray();
            var arrivals = midnightArrivals.Select(at => at - queuedAt).OrderBy(at => at).ToArray();
            var gaps = arrivals.Zip(arrivals.Skip(1), (gapFrom, gapTo) => gapTo - gapFrom).ToArray();
            Assert(queuedStatuses.All(status => status == 200) && arrivals.Length == 3 && gaps.All(gap => gap is >= 9.5 and <= 13)
                && arrivals[^1] < 35,
                $"Searches queued across a clock set back keep their spacing, move up when one ahead is abandoned, and none waits for " +
                $"the old clock (Pi reviews 3 and 4): statuses {string.Join("/", queuedStatuses)}, arrivals " +
                $"{string.Join(",", arrivals.Select(at => at.ToString("F1")))} s");

            // Pi review 2, finding 1: the day already counted is kept after the clock was set back: with a budget of six and
            // four queries on the new day, two more searches are sent and a third is refused, and the stored row holds all
            // six on the new day. The interval is counted from now, not from the later last request.
            var backStatuses = new List<string?>();
            for (var backSearch = 0; backSearch < 3; backSearch++)
            {
                var back = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}"), 200, "A search after the clock was set back");
                backStatuses.Add(back.GetProperty("indexers").EnumerateArray()
                    .Single(value => value.GetProperty("name").GetString() == "midnight").GetProperty("status").GetString());
            }

            IndexerBudgetState? backRow = null;
            for (var attempt = 0; attempt < 50 && backRow?.QueriesUsed != 6; attempt++)
            {
                await Task.Delay(100);
                await using var database = new ModDbContext(dbPath);
                backRow = await database.IndexerBudgets.AsNoTracking().SingleOrDefaultAsync(value => value.IndexerId == midnightId);
            }

            var backSent = midnight.Queries.Count(query => !query.Contains("t=caps", StringComparison.Ordinal)) - midnightSent - 3;
            Assert(backSent == 2 && backStatuses[2] == "budget_exhausted" && backRow is { } kept && kept.Day == newDay && kept.QueriesUsed == 6,
                $"A clock set back keeps counting against the later day (Pi review 2, finding 1): {backSent} sent after it, statuses " +
                $"{string.Join("/", backStatuses)}, stored {backRow?.Day:yyyy-MM-dd} {backRow?.QueriesUsed} for {newDay:yyyy-MM-dd}");
        }
        finally
        {
            time.Offset = offsetBeforeMidnight;
        }

        await DisableIndexerAsync(midnightId);
        await SetGoodEnabledAsync(true);
        var queryTvId = await AddIndexerAsync("qtv");

        // Episodes: one stable episode per search; packs, multi-episode, absolute numbering and specials are refused.
        await ExpectAsync(admin.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}"), 400, "episode_required", "Series searches need an episode");
        Assert((await admin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}&episodeId={episodeIds[0]}")).StatusCode == HttpStatusCode.BadRequest,
            "A movie search refuses an episode");
        Assert((await admin.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}&episodeId={Guid.NewGuid()}")).StatusCode == HttpStatusCode.NotFound,
            "A foreign episode id is concealed");
        Assert((await tvAdmin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}")).StatusCode == HttpStatusCode.NotFound,
            "An administrator without access to the library gets the concealed 404");
        var episodeSearch = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}&episodeId={episodeIds[0]}"), 200,
            "Episode search answers");
        Assert(good.Queries.Any(query => query.Contains("t=tvsearch", StringComparison.Ordinal) && query.Contains("tvdbid=300", StringComparison.Ordinal) &&
            query.Contains("season=1", StringComparison.Ordinal) && query.Contains("ep=1", StringComparison.Ordinal)),
            "Episode search uses advertised tvdbid, season and ep");
        var tvRows = episodeSearch.GetProperty("candidates").EnumerateArray().ToDictionary(row => row.GetProperty("rawTitle").GetString()!);
        byTitle = tvRows;
        Assert(tvRows["Example.Show.S01E01.1080p.WEB-DL.DDP5.1.H.264-GRP"].GetProperty("eligible").GetBoolean(), "The matching episode is eligible");
        Rejected("Example.Show.S01E01E02.1080p.WEB-DL-GRP", "multi_episode");
        Rejected("Example.Show.1x01-02.1080p.WEB-DL-GRP", "multi_episode");
        string Identity(string title) => byTitle[title].GetProperty("match").GetProperty("identity").GetString()!;
        Assert(byTitle["Example.Show.2023.S01E01.1080p.WEB-DL-QTV"].GetProperty("eligible").GetBoolean() &&
            Identity("Example.Show.2023.S01E01.1080p.WEB-DL-QTV") == "title",
            "A text-only episode release carrying the series' own year matches as a title match: " +
            byTitle["Example.Show.2023.S01E01.1080p.WEB-DL-QTV"].GetRawText());
        Rejected("Example.Show.2019.S01E01.1080p.WEB-DL-QTVOLD", "year_mismatch");
        Assert(byTitle["Example.Show.S01E01.1080p.WEB-DL-QTVNY"].GetProperty("eligible").GetBoolean() &&
            Identity("Example.Show.S01E01.1080p.WEB-DL-QTVNY") == "title_without_year",
            "A text-only episode release without a year stays grabbable by hand but is marked as unconfirmed by year");
        // The release's kind decides whether its TMDB id is the series' (2026-10-24): a TV row with the series' TMDB id is the
        // series even from a text search; one with another TMDB id is another series; an episode name filed under a movie
        // category is still an episode, so its TMDB id counts; a row the indexer files as a movie is refused for the series
        // although its TMDB id is the series' number.
        Assert(Identity("Example.Show.S01E01.1080p.WEB-DL-QTVTMDB") == "verified" &&
            byTitle["Example.Show.S01E01.1080p.WEB-DL-QTVTMDB"].GetProperty("eligible").GetBoolean() &&
            Identity("Example.Show.S01E01.1080p.WEB-DL-QTVCAT") == "verified",
            "A TV release with the series' TMDB id is the series: " + byTitle["Example.Show.S01E01.1080p.WEB-DL-QTVTMDB"].GetRawText());
        Rejected("Example.Show.S01E01.1080p.WEB-DL-QTVOTHER", "identity_mismatch");
        Rejected("Example.Show.S01E01.1080p.WEB-DL-QTVTWOIDS", "identity_mismatch");
        var filmForSeries = byTitle["Example.Show.The.Movie.2023.1080p.WEB-DL-QTVFILM"];
        Assert(Identity("Example.Show.The.Movie.2023.1080p.WEB-DL-QTVFILM") == "mismatch" && filmForSeries.GetProperty("rejections")
                .EnumerateArray().Any(item => item.GetProperty("code").GetString() == "identity_mismatch" &&
                    item.GetProperty("message").GetString() == "The indexer lists this release as a movie, not a series."),
            "A release the indexer files as a movie is refused for a series with the series' TMDB number: " + filmForSeries.GetRawText());
        await DisableIndexerAsync(queryTvId);
        Rejected("Example.Show.S01.1080p.WEB-DL-GRP", "season_pack");
        Rejected("Example.Show.S01E03.1080p.WEB-DL.DDP5.1.H.264-GRP", "episode_mismatch");
        Rejected("Example Show - 101 [1080p WEB-DL]", "absolute_numbering");
        var special = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}&episodeId={episodeIds[3]}"), 200, "Special search");
        Assert(special.GetProperty("eligibleCount").GetInt32() == 0 && special.GetProperty("candidates").EnumerateArray()
                .All(row => row.GetProperty("rejections").EnumerateArray().Any(item => item.GetProperty("code").GetString() == "ambiguous_special")),
            "Specials are refused with a visible reason");

        // ---- A5: forged, foreign and rejected grabs never persist anything.
        search = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}"), 200, "Movie search for grabbing");
        var searchId = search.GetProperty("searchId").AsGuid();
        rows = search.GetProperty("candidates").EnumerateArray().ToArray();
        string Release(JsonElement result, string title) => result.GetProperty("candidates").EnumerateArray()
            .Single(row => row.GetProperty("rawTitle").GetString() == title).GetProperty("releaseId").GetString()!;
        var bestRelease = Release(search, "Example.Movie.2024.1080p.WEB-DL.DDP5.1.H.264-GRP");
        object Grab(Guid id, string release, string key) => new { searchId = id, releaseId = release, idempotencyKey = key };
        await ExpectAsync(admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab", Grab(Guid.NewGuid(), bestRelease, "forged-0001")), 404,
            "search_not_found", "A forged search id is refused");
        await ExpectAsync(admin2.PostAsJsonAsync("/JellyfinMod/Releases/Grab", Grab(searchId, bestRelease, "foreign-0001")), 404,
            "search_not_found", "Another administrator cannot grab from someone else's search");
        await ExpectAsync(admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab",
                Grab(searchId, Release(search, "Example.Movie.2024.2160p.BluRay.REMUX.HEVC.TrueHD.Atmos-GRP"), "rejected-0001")), 409,
            "release_rejected", "Rejected releases cannot be grabbed");
        await ExpectAsync(admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab", Grab(searchId, "not-a-release", "missing-0001")), 404,
            "release_not_found", "Unknown release ids are refused");
        Assert((await admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab", new
            {
                searchId, releaseId = bestRelease, idempotencyKey = "extra-0001", downloadUrl = "http://attacker.invalid/x.torrent"
            })).StatusCode == HttpStatusCode.BadRequest, "A browser-supplied download URL is refused");
        Assert((await ordinary.PostAsJsonAsync("/JellyfinMod/Releases/Grab", Grab(searchId, bestRelease, "ordinary-0001"))).StatusCode ==
            HttpStatusCode.Forbidden, "Ordinary users cannot grab");
        await ExpectAsync(admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab",
                Grab(searchId, Release(search, "Example.Movie.2024.1080p.BluRay.x265-HYB"), "hybrid-0001")), 502,
            "unsupported_hash", "A hybrid v1/v2 torrent is refused before anything persists");
        await ExpectAsync(admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab",
                Grab(searchId, Release(search, "Example.Movie.2024.1080p.BluRay.x264-REDIR"), "redirect-0001")), 502,
            "redirect_rejected", "A torrent link redirecting to another host is refused");
        Assert(canary.Hits == 0, "The redirect target was never contacted");
        // Readiness is the only gate (user, 2026-11-25): with the download client off a grab is refused as not ready. The client
        // is turned off in the database, so no settings revision changes and this search stays valid for the grabs below.
        var selectedClient = (await ReadAsync(await admin.GetAsync("/JellyfinMod/Settings/Acquisition"), 200, "Acquisition settings read"))
            .GetProperty("downloadClientId").AsGuid();
        await using (var database = new ModDbContext(dbPath))
            await database.AcquisitionDownloadClients.Where(value => value.Id == selectedClient)
                .ExecuteUpdateAsync(setters => setters.SetProperty(value => value.Enabled, false));
        await ExpectAsync(admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab", Grab(searchId, bestRelease, "not-ready-0001")), 409,
            "acquisition_not_ready", "A grab while the download client is off is refused as not ready");
        await using (var database = new ModDbContext(dbPath))
        {
            await database.AcquisitionDownloadClients.Where(value => value.Id == selectedClient)
                .ExecuteUpdateAsync(setters => setters.SetProperty(value => value.Enabled, true));
            Assert(!await database.GrabOperations.AnyAsync(operation => operation.SearchId == searchId), "No refused grab persisted an operation");
        }
        await using (var database = new ModDbContext(dbPath))
            Assert(!(await database.AcquisitionSettings.AsNoTracking().SingleAsync()).Enabled,
                "The retired switch is stored off, as an install updated with Allow grabs off has it; the grabs below still go through");

        // ---- Decision 2: a held grab is cancellable, idempotently, and nothing reaches Transmission.
        var held = await ReadAsync(await admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab", Grab(searchId, bestRelease, "cancel-0001")), 202,
            "Grab is accepted into its hold");
        var heldId = held.GetProperty("id").AsGuid();
        Assert(held.GetProperty("state").GetString() == "pending" && held.GetProperty("cancellable").GetBoolean() &&
            held.GetProperty("holdUntil").GetDateTime() > DateTime.UtcNow && held.GetProperty("infoHash").GetString() == movieTorrent.InfoHash,
            "A held grab carries its verified torrent identity and hold deadline");
        Assert((await ordinary.PostAsync($"/JellyfinMod/Grabs/{heldId}/Cancel", null)).StatusCode == HttpStatusCode.Forbidden,
            "Ordinary users cannot cancel");
        var cancelled = await ReadAsync(await admin.PostAsync($"/JellyfinMod/Grabs/{heldId}/Cancel", null), 200, "Cancel during hold");
        var cancelledAgain = await ReadAsync(await admin.PostAsync($"/JellyfinMod/Grabs/{heldId}/Cancel", null), 200, "Repeated cancel");
        Assert(cancelled.GetProperty("state").GetString() == "cancelled" && cancelledAgain.GetProperty("state").GetString() == "cancelled",
            "Cancel is idempotent");
        await Task.Delay(hold + TimeSpan.FromSeconds(1.5));
        Assert(transmission.AddCalls == 0 && (await ReadAsync(await admin.GetAsync($"/JellyfinMod/Grabs/{heldId}"), 200, "Grab read"))
            .GetProperty("state").GetString() == "cancelled", "A cancelled grab is never sent after its hold");
        // The other cancelled grab is the early one of the progress check (P4.FU24).
        Assert(await HistoryCountAsync(admin, movieId, "grab_cancelled") == 2, "Cancel writes exactly one history event");
        var replay = await ReadAsync(await admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab", Grab(searchId, bestRelease, "cancel-0001")), 200,
            "Same key and payload replays");
        Assert(replay.GetProperty("id").AsGuid() == heldId, "An idempotent replay returns the same operation");
        await ExpectAsync(admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab",
            Grab(searchId, Release(search, "Example.Movie.2024.720p.WEBRip.x264-GRP"), "cancel-0001")), 409, "idempotency_conflict",
            "A reused key with a different payload conflicts");

        // ---- Concurrent grabs: one operation, one torrent.
        var sameKey = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
            admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab", Grab(searchId, bestRelease, "movie-grab-0001"))));
        var sameKeyIds = new HashSet<Guid>();
        foreach (var response in sameKey)
        {
            Assert(response.StatusCode is HttpStatusCode.Accepted or HttpStatusCode.OK, "Concurrent same-key grabs converge: " + response.StatusCode);
            sameKeyIds.Add(Json.Parse(await response.Content.ReadAsStringAsync()).GetProperty("id").AsGuid());
        }

        Assert(sameKeyIds.Count == 1, "Concurrent same-key grabs return one operation");
        var movieGrabId = sameKeyIds.Single();
        var racers = await Task.WhenAll(Enumerable.Range(0, 4).Select(index =>
            admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab", Grab(searchId, Release(search, "Example.Movie.2024.720p.WEBRip.x264-GRP"), $"race-000{index}"))));
        foreach (var response in racers)
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert(response.StatusCode == HttpStatusCode.Conflict && body.Contains("grab_active") && body.Contains(movieGrabId.ToString("N")),
                "A second grab for an active target is refused and names the owner");
        }

        // A rejection is soft (user, 2026-10-10): a person who chooses to grab a rejected release passes the rejection check and meets
        // the next gate, the torrent fetch (this release has no torrent in the stand-in) or the active grab on this target; without
        // the choice the same request stops at the rejection.
        var rejectedRelease = Release(search, "Example.Movie.2024.2160p.BluRay.REMUX.HEVC.TrueHD.Atmos-GRP");
        var chosen = await admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab",
            new { searchId, releaseId = rejectedRelease, idempotencyKey = "soft-0001", acceptRejected = true });
        var chosenBody = await chosen.Content.ReadAsStringAsync();
        Assert(!chosenBody.Contains("release_rejected") && (chosenBody.Contains("download_failed") || chosenBody.Contains("grab_active")),
            "A rejected release passes the rejection check when the person chooses it: " + chosen.StatusCode + " " + chosenBody);
        var notChosen = await admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab", Grab(searchId, rejectedRelease, "soft-0002"));
        Assert(notChosen.StatusCode == HttpStatusCode.Conflict && (await notChosen.Content.ReadAsStringAsync()).Contains("release_rejected"),
            "Without the choice the same release stops at the rejection");

        var accepted = await WaitForStateAsync(admin, movieGrabId, "accepted");
        Assert(transmission.AddCalls == 1 && transmission.Torrents.TryGetValue(movieTorrent.InfoHash, out var added) &&
            // Each grab downloads into a new folder of its own (prod safety review 2, finding 3).
            added.DownloadDir == "/downloads/jellyfinmod/jellyfinmod-" + movieGrabId.ToString("N") &&
            added.Labels.SequenceEqual(["jellyfinmod-test", "jfmod-" + movieGrabId.ToString("N")]) &&
            added.SeedRatioMode == 2 && added.SeedIdleMode == 2,
            "Transmission holds exactly one torrent with the label, directory, ownership label and unlimited seed modes");
        Assert(accepted.GetProperty("openUrl").GetString() == "http://127.0.0.1:9/transmission/web/" &&
            accepted.GetProperty("seedRatio").GetDouble() == 1.0 && accepted.GetProperty("seedMinutes").GetInt32() == 2880 &&
            accepted.GetProperty("acceptedAt").ValueKind == JsonValueKind.String, "The accepted grab records seed requirements and the client link");
        Assert(await HistoryCountAsync(admin, movieId, "grabbed") == 1, "Acceptance writes exactly one grabbed event");
        movieDetail = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Entries/{movieId}"), 200, "Entry detail after grab");
        var viewerDetail = await ReadAsync(await ordinary.GetAsync($"/JellyfinMod/Entries/{movieId}"), 200, "Viewer entry detail after grab");
        Assert(movieDetail.GetProperty("acquisition").GetProperty("state").GetString() == "accepted" &&
            movieDetail.GetProperty("acquisition").GetProperty("operationId").AsGuid() == movieGrabId &&
            // Phase 5 projects an accepted grab onto the file-less card as "grabbed" (PHASE4 A6); the stored state is unchanged.
            movieDetail.GetProperty("entry").GetProperty("state").GetString() == "grabbed" &&
            viewerDetail.GetProperty("acquisition").GetProperty("state").GetString() == "accepted" &&
            viewerDetail.GetProperty("acquisition").GetProperty("operationId").ValueKind == JsonValueKind.Null &&
            viewerDetail.GetProperty("acquisition").GetProperty("releaseTitle").ValueKind == JsonValueKind.Null,
            "Entry detail summarizes the grab without changing file state; ordinary users see only its state");
        await using (var stored = new ModDbContext(dbPath))
            Assert((await stored.Entries.AsNoTracking().SingleAsync(entry => entry.Id == movieId)).State == FileState.None,
                "The grab projection never writes the entry's file state");
        var blocked = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={movieId}"), 200, "Search after grab");
        Assert(!blocked.GetProperty("grab").GetProperty("available").GetBoolean() &&
            blocked.GetProperty("grab").GetProperty("reason").GetString() == "grab_active" &&
            blocked.GetProperty("grab").GetProperty("activeOperationId").AsGuid() == movieGrabId, "The picker learns the target is already grabbed");
        await ExpectAsync(admin.DeleteAsync($"/JellyfinMod/Entries/{movieId}"), 409, "grab_active", "An entry with an active grab cannot be removed");

        // Cross-library copy of the same title: the same torrent cannot be owned twice.
        var copySearch = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={copyId}"), 200, "Copy search");
        var copyConflict = await admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab",
            Grab(copySearch.GetProperty("searchId").AsGuid(), Release(copySearch, "Example.Movie.2024.1080p.WEB-DL.DDP5.1.H.264-GRP"), "copy-0001"));
        var copyBody = await copyConflict.Content.ReadAsStringAsync();
        Assert(copyConflict.StatusCode == HttpStatusCode.Conflict && copyBody.Contains("duplicate_hash") && copyBody.Contains(movieGrabId.ToString("N")) &&
            transmission.AddCalls == 1, "A second library's copy cannot claim a torrent another grab owns");

        // An unrelated torrent already in the client is a conflict and is never claimed or changed.
        transmission.Torrents[webripTorrent.InfoHash] = new HeldTorrent { Hash = webripTorrent.InfoHash, DownloadDir = "/elsewhere", Labels = ["other"] };
        var unrelated = await ReadAsync(await admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab",
            Grab(copySearch.GetProperty("searchId").AsGuid(), Release(copySearch, "Example.Movie.2024.720p.WEBRip.x264-GRP"), "unrelated-0001")), 202,
            "Grab of a release whose torrent already exists");
        var unrelatedResult = await WaitForStateAsync(admin, unrelated.GetProperty("id").AsGuid(), "failed");
        Assert(unrelatedResult.GetProperty("failureCode").GetString() == "client_torrent_exists" && transmission.AddCalls == 1 &&
            transmission.Torrents[webripTorrent.InfoHash].Labels.SequenceEqual(["other"]) && transmission.Torrents[webripTorrent.InfoHash].SeedRatioMode == 0,
            "An unrelated client torrent is left untouched");
        transmission.Torrents.TryRemove(webripTorrent.InfoHash, out _);

        // Stale and expired searches.
        copySearch = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={copyId}"), 200, "Copy search");
        var hdCurrent = Json.Parse(await admin.GetStringAsync("/JellyfinMod/Settings/QualityProfiles")).EnumerateArray()
            .Single(value => value.GetProperty("id").AsGuid() == hdId);
        await ReadAsync(await admin.PatchAsJsonAsync($"/JellyfinMod/Settings/QualityProfiles/{hdId}", new
        {
            name = "HD", qualities = Strings(hdCurrent.GetProperty("qualities")), minimumBytesPerHour = 500_000_000L,
            maximumBytesPerHour = 20_000_000_000L, revision = hdCurrent.GetProperty("revision").GetInt32()
        }), 200, "Profile revision advances");
        await ExpectAsync(admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab",
            Grab(copySearch.GetProperty("searchId").AsGuid(), Release(copySearch, "Example.Movie.2024.720p.WEBRip.x264-GRP"), "stale-0001")),
            404, "search_not_found", "A settings change forgets cached searches");
        copySearch = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={copyId}"), 200, "Copy search");
        time.Offset += TimeSpan.FromMinutes(11);
        await ExpectAsync(admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab",
            Grab(copySearch.GetProperty("searchId").AsGuid(), Release(copySearch, "Example.Movie.2024.720p.WEBRip.x264-GRP"), "expired-0001")),
            410, "search_expired", "An expired search must be repeated");

        // A lost response after Transmission added the torrent leaves the grab unknown, never resubmitted.
        copySearch = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={copyId}"), 200, "Copy search");
        transmission.DropAfterAdd = true;
        var lost = await ReadAsync(await admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab",
            Grab(copySearch.GetProperty("searchId").AsGuid(), Release(copySearch, "Example.Movie.2024.720p.WEBRip.x264-GRP"), "lost-0001")), 202,
            "Grab whose response will be lost");
        var lostId = lost.GetProperty("id").AsGuid();
        var lostResult = await WaitForStateAsync(admin, lostId, "unknown");
        transmission.DropAfterAdd = false;
        Assert(lostResult.GetProperty("failureCode").GetString() == "client_unconfirmed" && transmission.AddCalls == 2 &&
            transmission.Torrents.ContainsKey(webripTorrent.InfoHash) && await HistoryCountAsync(admin, copyId, "grabbed") == 0,
            "A lost add response is unknown; the torrent reached the client but no grabbed event is written yet");
        var retryBlocked = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={copyId}"), 200, "Copy search while unknown");
        Assert(retryBlocked.GetProperty("grab").GetProperty("reason").GetString() == "grab_active", "An unknown grab blocks blind resubmission");

        // Episode grab and a refused add.
        var episodeGrabSearch = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}&episodeId={episodeIds[0]}"), 200,
            "Episode search for grabbing");
        var episodeGrab = await ReadAsync(await admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab",
            Grab(episodeGrabSearch.GetProperty("searchId").AsGuid(), Release(episodeGrabSearch, "Example.Show.S01E01.1080p.WEB-DL.DDP5.1.H.264-GRP"),
                "episode-0001")), 202, "Episode grab");
        await WaitForStateAsync(admin, episodeGrab.GetProperty("id").AsGuid(), "accepted");
        var seriesDetail = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Entries/{seriesId}"), 200, "Series detail");
        Assert(seriesDetail.GetProperty("episodes").EnumerateArray().Single(e => e.GetProperty("id").AsGuid() == episodeIds[0])
                .GetProperty("acquisition").GetProperty("state").GetString() == "accepted" &&
            seriesDetail.GetProperty("episodes").EnumerateArray().Single(e => e.GetProperty("id").AsGuid() == episodeIds[1])
                .GetProperty("acquisition").ValueKind == JsonValueKind.Null &&
            seriesDetail.GetProperty("history").EnumerateArray().Any(h => h.GetProperty("summary").GetString() is { } summary &&
                (summary == "Grabbed S01E01 webdl-1080p from Good" ||
                    System.Text.RegularExpressions.Regex.IsMatch(summary, @"^Grabbed S01E01 webdl-1080p from Good · [0-9.]+ (B|kB|MB|GB|TB)$"))),
            "An episode grab is summarized on that episode only, with one history event naming it");

        transmission.RefuseAdd = true;
        var refusedSearch = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}&episodeId={episodeIds[1]}"), 200, "E02 search");
        var refused = await ReadAsync(await admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab",
            Grab(refusedSearch.GetProperty("searchId").AsGuid(), Release(refusedSearch, "Example.Show.S01E02.1080p.WEB-DL.DDP5.1.H.264-GRP"),
                "refused-0001")), 202, "Grab Transmission will refuse");
        var refusedResult = await WaitForStateAsync(admin, refused.GetProperty("id").AsGuid(), "failed");
        transmission.RefuseAdd = false;
        Assert(refusedResult.GetProperty("failureCode").GetString() == "client_rejected" && !refusedResult.GetProperty("active").GetBoolean() &&
            await HistoryCountAsync(admin, seriesId, "grab_failed") == 1, "A refused add fails honestly and frees the episode");

        // Lost connection before Transmission recorded anything: unknown until identity lookup can decide.
        transmission.DropBeforeAdd = true;
        refusedSearch = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}&episodeId={episodeIds[1]}"), 200, "E02 search");
        var dropped = await ReadAsync(await admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab",
            Grab(refusedSearch.GetProperty("searchId").AsGuid(), Release(refusedSearch, "Example.Show.S01E02.1080p.WEB-DL.DDP5.1.H.264-GRP"),
                "dropped-0001")), 202, "Grab whose connection drops");
        var droppedId = dropped.GetProperty("id").AsGuid();
        await WaitForStateAsync(admin, droppedId, "unknown");
        transmission.DropBeforeAdd = false;
        var recheck = await ReadAsync(await admin.PostAsync($"/JellyfinMod/Grabs/{droppedId}/Recheck", null), 200, "Recheck within grace");
        Assert(recheck.GetProperty("state").GetString() == "unknown", "An absent torrent inside the in-flight grace stays unknown");

        // Interrupted during the hold: the restart below must fail it without sending anything.
        var e3Search = await ReadAsync(await admin.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}&episodeId={episodeIds[2]}"), 200, "E03 search");
        var interrupted = await ReadAsync(await admin.PostAsJsonAsync("/JellyfinMod/Releases/Grab",
            Grab(e3Search.GetProperty("searchId").AsGuid(), Release(e3Search, "Example.Show.S01E03.1080p.WEB-DL.DDP5.1.H.264-GRP"), "held-0001")),
            202, "Grab interrupted by a restart");
        var interruptedId = interrupted.GetProperty("id").AsGuid();
        var addsBeforeRestart = transmission.AddCalls;
        await host.DisposeAsync();

        // ---- Restart: recovery resolves every unresolved operation by identity lookup only.
        host = await PluginHost.StartAsync(world, dbPath, time, logs, hold, configuration);
        await host.Service<GrabDispatcher>().Recovery;
        using var restarted = host.Client(world.Admin, true);
        Assert((await ReadAsync(await restarted.GetAsync($"/JellyfinMod/Grabs/{lostId}"), 200, "Lost grab after restart")).GetProperty("state")
                .GetString() == "accepted" && transmission.Torrents[webripTorrent.InfoHash].SeedRatioMode == 2 &&
            await HistoryCountAsync(restarted, copyId, "grabbed") == 1, "A torrent added before the response was lost is recovered as accepted once");
        var droppedAfter = await ReadAsync(await restarted.GetAsync($"/JellyfinMod/Grabs/{droppedId}"), 200, "Dropped grab after restart");
        Assert(droppedAfter.GetProperty("state").GetString() == "failed" && droppedAfter.GetProperty("failureCode").GetString() == "client_absent",
            "A torrent the client never recorded is resolved as failed after restart");
        var interruptedAfter = await ReadAsync(await restarted.GetAsync($"/JellyfinMod/Grabs/{interruptedId}"), 200, "Held grab after restart");
        Assert(interruptedAfter.GetProperty("state").GetString() == "failed" &&
            interruptedAfter.GetProperty("failureCode").GetString() == "interrupted_before_submit" &&
            transmission.AddCalls == addsBeforeRestart && !transmission.Torrents.ContainsKey(episodeThreeTorrent.InfoHash),
            "A grab interrupted during its hold fails without anything being sent");
        Assert((await ReadAsync(await restarted.GetAsync($"/JellyfinMod/Grabs/{movieGrabId}"), 200, "Movie grab after restart")).GetProperty("state")
                .GetString() == "accepted" && await HistoryCountAsync(restarted, movieId, "grabbed") == 1,
            "Accepted grabs and their single history event survive a restart");
        var afterRestartTest = await ReadAsync(await restarted.PostAsync($"/JellyfinMod/Settings/Indexers/{goodId}/Test", null), 200, "Indexer test after restart");
        Assert(afterRestartTest.GetProperty("ok").GetBoolean(), "Stored secrets survive a restart");
        // Codex delta review 2: after the restart, the count another search saved while the "ordered" search ran still holds.
        // With the indexer's budget at that count, a search is refused rather than given the allowance back.
        var orderedRow = Json.Parse(await restarted.GetStringAsync("/JellyfinMod/Settings/Indexers")).EnumerateArray()
            .Single(value => value.GetProperty("id").AsGuid() == orderedId);
        await ReadAsync(await restarted.PatchAsJsonAsync($"/JellyfinMod/Settings/Indexers/{orderedId}", new
        {
            name = orderedRow.GetProperty("name").GetString(), baseUrl = orderedRow.GetProperty("baseUrl").GetString(), enabled = true,
            categories = new[] { 2000, 5000 }, priority = 5, dailyQueryBudget = 50, minIntervalSeconds = 0,
            revision = orderedRow.GetProperty("revision").GetInt32()
        }), 200, "The ordered indexer is enabled with a budget of 50");
        var orderedQueriesBefore = ordered.Queries.Count(query => !query.Contains("t=caps", StringComparison.Ordinal));
        var afterRestartSearch = await ReadAsync(await restarted.GetAsync($"/JellyfinMod/Releases?entryId={movieId}"), 200,
            "Search after the restart");
        var orderedAfterRestart = afterRestartSearch.GetProperty("indexers").EnumerateArray()
            .Single(value => value.GetProperty("name").GetString() == "ordered").GetProperty("status").GetString();
        Assert(orderedAfterRestart == "budget_exhausted" &&
            ordered.Queries.Count(query => !query.Contains("t=caps", StringComparison.Ordinal)) == orderedQueriesBefore,
            $"A restart keeps the highest query count any search saved (Codex delta review 2): {orderedAfterRestart}");
        orderedRow = Json.Parse(await restarted.GetStringAsync("/JellyfinMod/Settings/Indexers")).EnumerateArray()
            .Single(value => value.GetProperty("id").AsGuid() == orderedId);
        await ReadAsync(await restarted.PatchAsJsonAsync($"/JellyfinMod/Settings/Indexers/{orderedId}", new
        {
            name = orderedRow.GetProperty("name").GetString(), baseUrl = orderedRow.GetProperty("baseUrl").GetString(), enabled = false,
            categories = new[] { 2000, 5000 }, priority = 5, revision = orderedRow.GetProperty("revision").GetInt32()
        }), 200, "The ordered indexer is disabled again");

        // The administrator removed the torrent in Transmission: a recheck frees the target, history stays.
        transmission.Torrents.TryRemove(movieTorrent.InfoHash, out _);
        var released = await ReadAsync(await restarted.PostAsync($"/JellyfinMod/Grabs/{movieGrabId}/Recheck", null), 200, "Recheck accepted grab");
        Assert(released.GetProperty("state").GetString() == "accepted" && !released.GetProperty("active").GetBoolean(),
            "An accepted grab whose torrent was removed in the client releases its target");
        var freed = await ReadAsync(await restarted.GetAsync($"/JellyfinMod/Releases?entryId={movieId}"), 200, "Search after release");
        Assert(freed.GetProperty("grab").GetProperty("available").GetBoolean(), "The released target can be grabbed again");

        // Entry profile assignment is a separate administrator action; episodes inherit it.
        using var viewer = host.Client(world.Ordinary, false);
        Assert((await viewer.PatchAsJsonAsync($"/JellyfinMod/Entries/{movieId}", new { qualityProfileId = sdId })).StatusCode == HttpStatusCode.Forbidden,
            "Ordinary users cannot assign profiles");
        await ExpectAsync(restarted.PatchAsJsonAsync($"/JellyfinMod/Entries/{movieId}", new { qualityProfileId = Guid.NewGuid() }), 400,
            "invalid_quality_profile", "Unknown profiles are refused");
        var assigned = await ReadAsync(await restarted.PatchAsJsonAsync($"/JellyfinMod/Entries/{movieId}", new { qualityProfileId = sdId }), 200,
            "Assign a profile");
        Assert(assigned.GetProperty("qualityProfileId").AsGuid() == sdId && assigned.GetProperty("monitored").GetBoolean(),
            "Assigning a profile keeps monitoring");
        var assignedSearch = await ReadAsync(await restarted.GetAsync($"/JellyfinMod/Releases?entryId={movieId}"), 200, "Search with assigned profile");
        Assert(assignedSearch.GetProperty("profile").GetProperty("id").AsGuid() == sdId &&
            !assignedSearch.GetProperty("profile").GetProperty("inherited").GetBoolean(), "Searches use the entry's saved profile");
        await ExpectAsync(restarted.DeleteAsync($"/JellyfinMod/Settings/QualityProfiles/{sdId}"), 409, "profile_assigned",
            "An assigned profile cannot be deleted");
        Assert((await restarted.PatchAsJsonAsync($"/JellyfinMod/Entries/{seriesId}/Episodes/{episodeIds[0]}", new { qualityProfileId = sdId }))
            .StatusCode == HttpStatusCode.BadRequest, "Episodes cannot carry their own profile");
        var inherited = await ReadAsync(await restarted.PatchAsJsonAsync($"/JellyfinMod/Entries/{movieId}", new { qualityProfileId = (Guid?)null }), 200,
            "Restore inheritance");
        Assert(inherited.GetProperty("qualityProfileId").ValueKind == JsonValueKind.Null, "An explicit null restores inheritance");

        // ---- Season and series packs (2026-10-08): scope validation, coverage, exact-season and covering-range rules, claims and
        // modes. Nothing has aired yet, so a season search covers nothing.
        var packsId = (await ReadAsync(await restarted.PostAsJsonAsync("/JellyfinMod/Settings/Indexers", new
        {
            name = "packs", baseUrl = new Uri(torznab.Address, "/packs/api").ToString(), enabled = true, categories = new[] { 2000, 5000 },
            priority = 5, minIntervalSeconds = 0, dailyQueryBudget = 200, apiKey = new { action = "replace", value = packs.ApiKey }
        }), 201, "Indexer packs created")).GetProperty("id").AsGuid();
        await ExpectAsync(restarted.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}&scope=season&seasonNumber=1"), 409,
            "no_covered_episodes", "A season without aired episodes covers nothing");
        await using (var database = new ModDbContext(dbPath))
            await database.Database.ExecuteSqlRawAsync("UPDATE Episodes SET AirDate = '2023-03-01 00:00:00' WHERE SeasonNumber = 1");
        await ExpectAsync(restarted.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}&scope=bogus"), 400, "invalid_scope", "An unknown scope is refused");
        await ExpectAsync(restarted.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}&scope=season"), 400, "season_required",
            "A season search needs a season");
        await ExpectAsync(restarted.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}&scope=season&seasonNumber=0"), 400, "season_required",
            "Specials are never searched as a pack");
        await ExpectAsync(restarted.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}&scope=season&seasonNumber=1&episodeId={episodeIds[0]}"),
            400, "invalid_scope", "A season search takes no episode");
        await ExpectAsync(restarted.GetAsync($"/JellyfinMod/Releases?entryId={movieId}&scope=season&seasonNumber=1"), 400, "scope_not_applicable",
            "A movie has no seasons");
        await ExpectAsync(restarted.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}&scope=series&seasonNumber=1"), 400, "season_required",
            "An All Seasons search takes no season number");
        await ExpectAsync(restarted.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}"), 400, "episode_required",
            "A series search with neither an episode nor a scope still needs an episode");
        Assert((await viewer.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}&scope=season&seasonNumber=1")).StatusCode ==
            HttpStatusCode.Forbidden, "Ordinary users cannot search packs");

        // A delete that leaves the file on a path no library reads keeps an episode bound to an item Jellyfin no longer has (beta,
        // 2026-10-24): the episode follows its series, so a pack search still covers it, while an item Jellyfin still has but does
        // not show this administrator keeps the pack search refused.
        var goneItemId = Guid.NewGuid();
        var hiddenItemId = Guid.NewGuid();
        world.Items[hiddenItemId] = new MediaBrowser.Controller.Entities.TV.Episode { Id = hiddenItemId };
        async Task BindFirstEpisodeAsync(Guid? itemId)
        {
            await using var database = new ModDbContext(dbPath);
            await database.Database.ExecuteSqlInterpolatedAsync($"UPDATE Episodes SET JellyfinItemId = {itemId} WHERE Id = {episodeIds[0]}");
        }
        await BindFirstEpisodeAsync(goneItemId);
        foreach (var scope in new[] { "season&seasonNumber=1", "series" })
        {
            var stale = await ReadAsync(await restarted.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}&scope={scope}"), 200,
                "Pack search over an episode bound to an item Jellyfin no longer has, scope " + scope);
            Assert(stale.GetProperty("target").GetProperty("covered").EnumerateArray()
                    .Any(value => value.GetProperty("episodeId").AsGuid() == episodeIds[0]),
                "A pack search covers an episode whose bound item is gone, scope " + scope);
        }
        await BindFirstEpisodeAsync(hiddenItemId);
        Assert((await restarted.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}&scope=season&seasonNumber=1")).StatusCode ==
            HttpStatusCode.Forbidden, "A pack search is refused when a covered episode's item exists but is hidden from the requester");
        await BindFirstEpisodeAsync(null);
        world.Items.Remove(hiddenItemId);

        var packQueriesBefore = packs.Queries.Count;
        var seasonSearch = await ReadAsync(await restarted.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}&scope=season&seasonNumber=1"), 200,
            "Season search");
        var seasonQueries = packs.Queries.Skip(packQueriesBefore).Where(query => !query.Contains("t=caps", StringComparison.Ordinal)).ToArray();
        Assert(seasonQueries.Length > 0 && seasonQueries[0].Contains("t=tvsearch", StringComparison.Ordinal) &&
            seasonQueries[0].Contains("tvdbid=300", StringComparison.Ordinal) && seasonQueries[0].Contains("season=1", StringComparison.Ordinal) &&
            !seasonQueries[0].Contains("ep=", StringComparison.Ordinal),
            "A season search sends tvsearch by the series' id and season, without an episode: " + string.Join(" | ", seasonQueries));
        var seasonTarget = seasonSearch.GetProperty("target");
        Assert(seasonTarget.GetProperty("scope").GetString() == "season" && seasonTarget.GetProperty("seasonNumber").GetInt32() == 1 &&
            seasonTarget.GetProperty("episodeId").ValueKind == JsonValueKind.Null &&
            seasonTarget.GetProperty("covered").EnumerateArray().Select(value => value.GetProperty("episodeId").AsGuid()).ToHashSet()
                .SetEquals(episodeIds.Take(3)),
            "A season search covers the season's aired episodes, never the special: " + seasonTarget.GetRawText());
        byTitle = seasonSearch.GetProperty("candidates").EnumerateArray().ToDictionary(row => row.GetProperty("rawTitle").GetString()!);
        var packRow = byTitle["Example.Show.S01.1080p.WEB-DL-PACK"];
        Assert(packRow.GetProperty("eligible").GetBoolean() && packRow.GetProperty("parsed").GetProperty("seasonPack").GetBoolean() &&
            packRow.GetProperty("coverage").GetProperty("seasons").EnumerateArray().Select(value => value.GetInt32()).SequenceEqual([1]) &&
            !packRow.GetProperty("coverage").GetProperty("complete").GetBoolean() &&
            packRow.GetProperty("coverage").GetProperty("missing").GetInt32() == 3 && packRow.GetProperty("coverage").GetProperty("held").GetInt32() == 0,
            "A pack of exactly that season is eligible and carries its coverage: " + packRow.GetRawText());
        Assert(byTitle["Example.Show.Season.1.1080p.WEB-DL-WORDS"].GetProperty("eligible").GetBoolean(), "\"Season 1\" names a season pack too");
        Rejected("Example.Show.S01E02.1080p.WEB-DL-SINGLE", "not_a_pack");
        Assert(byTitle["Example.Show.S01E02.1080p.WEB-DL-SINGLE"].GetProperty("rejections").EnumerateArray()
                .Any(item => item.GetProperty("message").GetString() == "One episode (S1:E2), not a pack."),
            "A single episode in a season search names itself: " + byTitle["Example.Show.S01E02.1080p.WEB-DL-SINGLE"].GetProperty("rejections").GetRawText());
        // A partial pack is listed with what it holds, against the season's episode count, and ranks after the whole packs of
        // its quality although it has more seeders (quality first, then coverage).
        var partRow = byTitle["Example.Show.S01E02-E03.1080p.WEB-DL-PART"];
        Assert(partRow.GetProperty("eligible").GetBoolean() && !partRow.GetProperty("parsed").GetProperty("seasonPack").GetBoolean() &&
            partRow.GetProperty("coverage").GetProperty("seasons").EnumerateArray().Select(value => value.GetInt32()).SequenceEqual([1]) &&
            partRow.GetProperty("coverage").GetProperty("missing").GetInt32() == 2 && partRow.GetProperty("coverage").GetProperty("held").GetInt32() == 0 &&
            seasonTarget.GetProperty("seasonEpisodes").GetInt32() == 3,
            "A run of two of the season's episodes passes a season search as 2 of 3: " + partRow.GetRawText() + " " + seasonTarget.GetRawText());
        var seasonOrder = seasonSearch.GetProperty("candidates").EnumerateArray().Select(row => row.GetProperty("rawTitle").GetString()).ToList();
        Assert(seasonOrder.IndexOf("Example.Show.S01.1080p.WEB-DL-PACK") < seasonOrder.IndexOf("Example.Show.S01E02-E03.1080p.WEB-DL-PART") &&
            seasonOrder.IndexOf("Example.Show.Season.1.1080p.WEB-DL-WORDS") < seasonOrder.IndexOf("Example.Show.S01E02-E03.1080p.WEB-DL-PART"),
            "Within one quality the whole packs come before the partial one: " + string.Join(" | ", seasonOrder));
        // Its grab claims only the two episodes it holds, then is cancelled during its hold.
        var partGrab = await ReadAsync(await restarted.PostAsJsonAsync("/JellyfinMod/Releases/Grab", new
        {
            searchId = seasonSearch.GetProperty("searchId").AsGuid(), releaseId = Release(seasonSearch, "Example.Show.S01E02-E03.1080p.WEB-DL-PART"),
            idempotencyKey = "pack-part-fill-01", mode = "fill"
        }), 202, "Fill grab of a partial pack");
        var partGrabId = partGrab.GetProperty("id").AsGuid();
        await using (var database = new ModDbContext(dbPath))
        {
            var claims = await database.GrabClaims.AsNoTracking().Where(claim => claim.GrabId == partGrabId).ToListAsync();
            Assert(partGrab.GetProperty("scope").GetString() == "season" && claims.Count == 2 &&
                claims.Select(claim => claim.EpisodeId).ToHashSet().SetEquals(episodeIds.Skip(1).Take(2)),
                "A partial pack claims only its own episodes: " + partGrab.GetRawText());
        }

        await ReadAsync(await restarted.PostAsync($"/JellyfinMod/Grabs/{partGrabId}/Cancel", null), 200, "Cancel the partial pack");
        Rejected("Example.Show.S01-S02.1080p.WEB-DL-RANGE", "pack_range");
        Rejected("Example.Show.Complete.Series.1080p.WEB-DL-CMPL", "pack_range");
        Rejected("Example.Show.S02.1080p.WEB-DL-OTHER", "season_mismatch");
        Assert(byTitle["Example.Show.S01-S02.1080p.WEB-DL-RANGE"].GetProperty("parsed").GetProperty("seasonLast").GetInt32() == 2 &&
            byTitle["Example.Show.S01-S02.1080p.WEB-DL-RANGE"].GetProperty("parsed").GetProperty("seriesPack").GetBoolean() &&
            byTitle["Example.Show.Complete.Series.1080p.WEB-DL-CMPL"].GetProperty("parsed").GetProperty("title").GetString() == "Example Show",
            "A season range keeps both ends, and a complete pack's title stops before \"Complete\"");

        packQueriesBefore = packs.Queries.Count;
        var seriesSearch = await ReadAsync(await restarted.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}&scope=series"), 200, "All Seasons search");
        var seriesQueries = packs.Queries.Skip(packQueriesBefore).Where(query => !query.Contains("t=caps", StringComparison.Ordinal)).ToArray();
        Assert(seriesQueries.Length > 0 && seriesQueries[0].Contains("tvdbid=300", StringComparison.Ordinal) &&
            !seriesQueries[0].Contains("season=", StringComparison.Ordinal) && !seriesQueries[0].Contains("ep=", StringComparison.Ordinal),
            "An All Seasons search sends tvsearch by the series' id alone: " + string.Join(" | ", seriesQueries));
        byTitle = seriesSearch.GetProperty("candidates").EnumerateArray().ToDictionary(row => row.GetProperty("rawTitle").GetString()!);
        Assert(byTitle["Example.Show.Complete.Series.1080p.WEB-DL-CMPL"].GetProperty("eligible").GetBoolean() &&
            byTitle["Example.Show.Complete.Series.1080p.WEB-DL-CMPL"].GetProperty("coverage").GetProperty("complete").GetBoolean() &&
            byTitle["Example.Show.S01-S02.1080p.WEB-DL-RANGE"].GetProperty("eligible").GetBoolean(),
            "All Seasons takes a complete pack and a range covering every season with episodes");
        Rejected("Example.Show.S01.1080p.WEB-DL-PACK", "not_complete");
        Rejected("Example.Show.S02-S03.1080p.WEB-DL-NARROW", "pack_incomplete");
        Rejected("Example.Show.S01E02.1080p.WEB-DL-SINGLE", "not_a_pack");
        Rejected("Example.Show.S01E02-E03.1080p.WEB-DL-PART", "not_a_pack");

        // Claims: the season pack would fill S01E01, which the accepted single-episode grab still holds.
        var packRelease = Release(seasonSearch, "Example.Show.S01.1080p.WEB-DL-PACK");
        var episodeGrabId = episodeGrab.GetProperty("id").AsGuid();
        var claimedFirst = await restarted.PostAsJsonAsync("/JellyfinMod/Releases/Grab",
            Grab(seasonSearch.GetProperty("searchId").AsGuid(), packRelease, "pack-0001"));
        var claimedBody = await claimedFirst.Content.ReadAsStringAsync();
        Assert(claimedFirst.StatusCode == HttpStatusCode.Conflict && claimedBody.Contains("grab_active") && claimedBody.Contains("S01E01") &&
            claimedBody.Contains(episodeGrabId.ToString("N")), "A pack cannot claim an episode a single-episode grab holds: " + claimedBody);
        // Free S01E01: the administrator removes its torrent and a recheck releases the grab; its claim goes with it.
        transmission.Torrents.TryRemove(episodeTorrent.InfoHash, out _);
        await ReadAsync(await restarted.PostAsync($"/JellyfinMod/Grabs/{episodeGrabId}/Recheck", null), 200, "Recheck the episode grab");
        await using (var database = new ModDbContext(dbPath))
            Assert(await database.GrabClaims.CountAsync(claim => claim.GrabId == episodeGrabId) == 1 &&
                await database.GrabClaims.AllAsync(claim => claim.GrabId != episodeGrabId || claim.ActiveKey == null),
                "Releasing a grab clears its claim's key and keeps the claim as a record");

        // Modes: with S01E01 held, the default would add; an unknown mode is refused; replace claims every covered episode
        // under the version key and cancels cleanly during its hold.
        await using (var database = new ModDbContext(dbPath))
            await database.Database.ExecuteSqlInterpolatedAsync($"UPDATE Episodes SET State = 4 WHERE Id = {episodeIds[0]}");

        // Modes by the episode upgrades switch (user, 2026-10-09): adding a version by hand never needs it; replacing does. Every
        // search says which modes its rows may offer, and a replace grab with the switch off is refused, single episode or pack.
        // The Phase 4 host serves no automation settings page; the switch is the stored setting every search and grab reads
        // (Phase 5 turns it through the settings API).
        async Task SetEpisodeUpgradesAsync(bool on)
        {
            await using var database = new ModDbContext(dbPath);
            var settings = await database.AcquisitionSettings.SingleAsync();
            settings.EpisodeUpgradesEnabled = on;
            await database.SaveChangesAsync();
        }

        string[] Modes(JsonElement search) => Strings(search.GetProperty("grab").GetProperty("modes"));
        const string e1Release = "Example.Show.S01E01.1080p.WEB-DL.DDP5.1.H.264-GRP";
        var e1VersionOn = await ReadAsync(await restarted.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}&episodeId={episodeIds[0]}&intent=addVersion"),
            200, "Another version of S01E01 with episode upgrades on");
        var e2Acquire = await ReadAsync(await restarted.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}&episodeId={episodeIds[1]}"), 200,
            "S01E02 acquire search");
        var movieAcquire = await ReadAsync(await restarted.GetAsync($"/JellyfinMod/Releases?entryId={movieId}"), 200, "Movie acquire search");
        Assert(Modes(e1VersionOn).SequenceEqual(["add", "replace"]) && Modes(e2Acquire).SequenceEqual(["fill"]) &&
            Modes(movieAcquire).SequenceEqual(["fill"]),
            $"With episode upgrades on, another version of an episode offers add and replace, an acquire search fills: " +
            $"{string.Join(",", Modes(e1VersionOn))} / {string.Join(",", Modes(e2Acquire))} / {string.Join(",", Modes(movieAcquire))}");

        await SetEpisodeUpgradesAsync(false);
        try
        {
            var offSeason = await ReadAsync(await restarted.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}&scope=season&seasonNumber=1"), 200,
                "Season search with one episode held and episode upgrades off");
            Assert(Modes(offSeason).SequenceEqual(["fill", "add"]),
                "With episode upgrades off a pack offers fill and add, never replace: " + string.Join(",", Modes(offSeason)));
            var offPack = Release(offSeason, "Example.Show.S01.1080p.WEB-DL-PACK");
            await ExpectAsync(restarted.PostAsJsonAsync("/JellyfinMod/Releases/Grab", new
            {
                searchId = offSeason.GetProperty("searchId").AsGuid(), releaseId = offPack, idempotencyKey = "pack-off-replace", mode = "replace"
            }), 409, "episode_replace_disabled", "A replace pack is refused while episode upgrades are off");
            var offAdd = await ReadAsync(await restarted.PostAsJsonAsync("/JellyfinMod/Releases/Grab", new
            {
                searchId = offSeason.GetProperty("searchId").AsGuid(), releaseId = offPack, idempotencyKey = "pack-off-add-01", mode = "add"
            }), 202, "An add pack while episode upgrades are off");
            var offAddId = offAdd.GetProperty("id").AsGuid();
            await using (var database = new ModDbContext(dbPath))
            {
                var claims = await database.GrabClaims.AsNoTracking().Where(claim => claim.GrabId == offAddId).ToListAsync();
                Assert(offAdd.GetProperty("mode").GetString() == "add" && claims.Count == 3 &&
                    claims.Single(claim => claim.EpisodeId == episodeIds[0]).ActiveKey == episodeIds[0].ToString("N") + "+add",
                    "With episode upgrades off an add pack is held and claims the held episode under its version key: " + offAdd.GetRawText());
            }

            await ReadAsync(await restarted.PostAsync($"/JellyfinMod/Grabs/{offAddId}/Cancel", null), 200, "Cancel the add pack");

            var offVersion = await ReadAsync(await restarted.GetAsync(
                $"/JellyfinMod/Releases?entryId={seriesId}&episodeId={episodeIds[0]}&intent=addVersion"), 200,
                "Another version of S01E01 while episode upgrades are off is searched, no longer refused");
            Assert(Modes(offVersion).SequenceEqual(["add"]) && offVersion.GetProperty("grab").GetProperty("available").GetBoolean(),
                "With episode upgrades off another version of an episode offers add alone: " + offVersion.GetProperty("grab").GetRawText());
            await ExpectAsync(restarted.PostAsJsonAsync("/JellyfinMod/Releases/Grab", new
            {
                searchId = offVersion.GetProperty("searchId").AsGuid(), releaseId = Release(offVersion, e1Release), idempotencyKey = "e1-off-replace",
                mode = "replace"
            }), 409, "episode_replace_disabled", "Replacing one episode's file is refused while episode upgrades are off");
            var offVersionAdd = await ReadAsync(await restarted.PostAsJsonAsync("/JellyfinMod/Releases/Grab",
                Grab(offVersion.GetProperty("searchId").AsGuid(), Release(offVersion, e1Release), "e1-off-add-0001")), 202,
                "Adding another version of S01E01 while episode upgrades are off");
            Assert(offVersionAdd.GetProperty("mode").GetString() == "add",
                "Another version of an episode is added while episode upgrades are off: " + offVersionAdd.GetRawText());
            await ReadAsync(await restarted.PostAsync($"/JellyfinMod/Grabs/{offVersionAdd.GetProperty("id").AsGuid()}/Cancel", null), 200,
                "Cancel the added version");
        }
        finally
        {
            await SetEpisodeUpgradesAsync(true);
        }

        seasonSearch = await ReadAsync(await restarted.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}&scope=season&seasonNumber=1"), 200,
            "Season search with one episode held");
        Assert(Modes(seasonSearch).SequenceEqual(["fill", "add", "replace"]),
            "With episode upgrades on a pack offers fill, add and replace: " + string.Join(",", Modes(seasonSearch)));
        var heldCoverage = seasonSearch.GetProperty("candidates").EnumerateArray()
            .Single(row => row.GetProperty("rawTitle").GetString() == "Example.Show.S01.1080p.WEB-DL-PACK").GetProperty("coverage");
        Assert(heldCoverage.GetProperty("missing").GetInt32() == 2 && heldCoverage.GetProperty("held").GetInt32() == 1,
            "Coverage counts the held and the missing episodes: " + heldCoverage.GetRawText());
        packRelease = Release(seasonSearch, "Example.Show.S01.1080p.WEB-DL-PACK");
        var seasonSearchId = seasonSearch.GetProperty("searchId").AsGuid();
        await ExpectAsync(restarted.PostAsJsonAsync("/JellyfinMod/Releases/Grab",
            new { searchId = seasonSearchId, releaseId = packRelease, idempotencyKey = "pack-bogus-01", mode = "bogus" }), 400, "invalid_mode",
            "An unknown mode is refused");
        // Searched before the replace grab, so its grab attempt below fits inside the replace pack's hold.
        var e2WhileReplace = await ReadAsync(await restarted.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}&episodeId={episodeIds[1]}"), 200,
            "S01E02 search before the replace pack");
        var replaceGrab = await ReadAsync(await restarted.PostAsJsonAsync("/JellyfinMod/Releases/Grab",
            new { searchId = seasonSearchId, releaseId = packRelease, idempotencyKey = "pack-replace-01", mode = "replace" }), 202, "Replace pack grab");
        var replaceId = replaceGrab.GetProperty("id").AsGuid();
        Assert(replaceGrab.GetProperty("scope").GetString() == "season" && replaceGrab.GetProperty("seasonNumber").GetInt32() == 1 &&
            replaceGrab.GetProperty("mode").GetString() == "replace" && replaceGrab.GetProperty("episodeId").ValueKind == JsonValueKind.Null,
            "A pack grab carries its scope, season and mode: " + replaceGrab.GetRawText());
        await using (var database = new ModDbContext(dbPath))
        {
            var claims = await database.GrabClaims.AsNoTracking().Where(claim => claim.GrabId == replaceId).ToListAsync();
            var grabRow = await database.GrabOperations.AsNoTracking().SingleAsync(value => value.Id == replaceId);
            Assert(claims.Count == 3 && claims.Single(claim => claim.EpisodeId == episodeIds[0]).Held &&
                claims.Single(claim => claim.EpisodeId == episodeIds[0]).ActiveKey == episodeIds[0].ToString("N") + "+add" &&
                claims.Where(claim => claim.EpisodeId != episodeIds[0]).All(claim => !claim.Held && claim.ActiveKey == claim.EpisodeId.ToString("N")) &&
                grabRow.ActiveTarget == $"pack:{seriesId:N}:1",
                "Replace claims every covered episode: the held one under its version key, the missing ones under their own keys " +
                "(Codex review of the pack plugin, finding 4); the pack owns its season's key");
        }

        // A missing episode a replace pack fills cannot be acquired again by a single-episode grab (finding 4).
        var e2Duplicate = await restarted.PostAsJsonAsync("/JellyfinMod/Releases/Grab", Grab(e2WhileReplace.GetProperty("searchId").AsGuid(),
            Release(e2WhileReplace, "Example.Show.S01E02.1080p.WEB-DL.DDP5.1.H.264-GRP"), "e2-during-replace"));
        var e2DuplicateBody = await e2Duplicate.Content.ReadAsStringAsync();
        Assert(e2Duplicate.StatusCode == HttpStatusCode.Conflict && e2DuplicateBody.Contains("grab_active", StringComparison.Ordinal) &&
            e2DuplicateBody.Contains(replaceId.ToString("N"), StringComparison.Ordinal),
            "A single-episode grab of an episode a replace pack fills is refused: " + e2DuplicateBody);

        await ReadAsync(await restarted.PostAsync($"/JellyfinMod/Grabs/{replaceId}/Cancel", null), 200, "Cancel the replace pack");
        await using (var database = new ModDbContext(dbPath))
            Assert(await database.GrabClaims.Where(claim => claim.GrabId == replaceId).AllAsync(claim => claim.ActiveKey == null),
                "Cancelling a pack releases every claim");

        var fillGrab = await ReadAsync(await restarted.PostAsJsonAsync("/JellyfinMod/Releases/Grab",
            new { searchId = seasonSearchId, releaseId = packRelease, idempotencyKey = "pack-fill-0001", mode = "fill" }), 202, "Fill pack grab");
        var fillId = fillGrab.GetProperty("id").AsGuid();
        var fillAccepted = await WaitForStateAsync(restarted, fillId, "accepted");
        Assert(fillAccepted.GetProperty("mode").GetString() == "fill" && transmission.Torrents.ContainsKey(seasonPackTorrent.InfoHash),
            "The fill pack reaches the client");
        await using (var database = new ModDbContext(dbPath))
        {
            var claims = await database.GrabClaims.AsNoTracking().Where(claim => claim.GrabId == fillId).ToListAsync();
            Assert(claims.Count == 2 && claims.Select(claim => claim.EpisodeId).ToHashSet().SetEquals(episodeIds.Skip(1).Take(2)) &&
                claims.All(claim => claim.ActiveKey == claim.EpisodeId.ToString("N") && !claim.Held),
                "Fill claims only the missing episodes, under their own keys");
            var imports = await database.ImportOperations.AsNoTracking().Where(value => value.GrabId == fillId).ToListAsync();
            Assert(imports.Count == 2 && imports.All(value => value.OpenGrabKey == $"{fillId:N}:{value.EpisodeId:N}") &&
                imports.Select(value => value.EpisodeId!.Value).ToHashSet().SetEquals(episodeIds.Skip(1).Take(2)),
                "An accepted pack owns one open import per claimed episode");
            var grabbed = await database.History.AsNoTracking().Where(history => history.EntryId == seriesId && history.EventType == "grabbed" &&
                history.Data!.Contains(fillId.ToString())).ToListAsync();
            Assert(grabbed.Count == 2 && grabbed.All(history => history.Summary.StartsWith("Grabbed Season 1 pack webdl-1080p from packs",
                    StringComparison.Ordinal)) &&
                episodeIds.Skip(1).Take(2).All(id => grabbed.Any(history => history.Data!.Contains(id.ToString()))),
                "One grabbed event per claimed episode names the pack: " + string.Join(" | ", grabbed.Select(history => history.Summary)));
        }

        var e2Search = await ReadAsync(await restarted.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}&episodeId={episodeIds[1]}"), 200,
            "S01E02 search while the pack holds it");
        Assert(e2Search.GetProperty("grab").GetProperty("reason").GetString() == "grab_active" &&
            e2Search.GetProperty("grab").GetProperty("activeOperationId").AsGuid() == fillId, "An episode search learns a pack holds the episode");
        var single = await restarted.PostAsJsonAsync("/JellyfinMod/Releases/Grab",
            Grab(e2Search.GetProperty("searchId").AsGuid(), Release(e2Search, "Example.Show.S01E02.1080p.WEB-DL.DDP5.1.H.264-GRP"), "e2-after-pack"));
        var singleBody = await single.Content.ReadAsStringAsync();
        Assert(single.StatusCode == HttpStatusCode.Conflict && singleBody.Contains("grab_active") && singleBody.Contains("S01E02") &&
            singleBody.Contains(fillId.ToString("N")), "A single-episode grab of a pack-claimed episode is refused: " + singleBody);
        var seasonAgain = await ReadAsync(await restarted.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}&scope=season&seasonNumber=1"), 200,
            "Season search while its pack is active");
        Assert(seasonAgain.GetProperty("grab").GetProperty("reason").GetString() == "grab_active" &&
            seasonAgain.GetProperty("grab").GetProperty("activeOperationId").AsGuid() == fillId, "One pack per season at a time");
        var seriesAfterPack = await ReadAsync(await restarted.GetAsync($"/JellyfinMod/Entries/{seriesId}"), 200, "Series detail with a pack");
        JsonElement EpisodeRow(Guid id) => seriesAfterPack.GetProperty("episodes").EnumerateArray().Single(e => e.GetProperty("id").AsGuid() == id);
        Assert(EpisodeRow(episodeIds[1]).GetProperty("acquisition").GetProperty("operationId").AsGuid() == fillId &&
            EpisodeRow(episodeIds[2]).GetProperty("acquisition").GetProperty("operationId").AsGuid() == fillId &&
            EpisodeRow(episodeIds[0]).GetProperty("acquisition").GetProperty("operationId").AsGuid() != fillId,
            "Each claimed episode shows the pack as its acquisition; the held one does not");
        var health = await ReadAsync(await restarted.GetAsync("/JellyfinMod/Health"), 200, "Health");
        Assert(health.GetProperty("Capabilities").EnumerateArray().Any(value => value.GetString() == "acquisition.packs"),
            "The plugin advertises pack acquisition");
        var packsRow = Json.Parse(await restarted.GetStringAsync("/JellyfinMod/Settings/Indexers")).EnumerateArray()
            .Single(value => value.GetProperty("id").AsGuid() == packsId);
        await ReadAsync(await restarted.PatchAsJsonAsync($"/JellyfinMod/Settings/Indexers/{packsId}", new
        {
            name = "packs", baseUrl = packsRow.GetProperty("baseUrl").GetString(), enabled = false, categories = new[] { 2000, 5000 },
            priority = 5, revision = packsRow.GetProperty("revision").GetInt32()
        }), 200, "The packs indexer is disabled again");

        // A season id search that answers with single episodes only does not end a pack search: its "Example Show S01" text query
        // still runs and finds the pack, and the search stops there (Codex review of the pack plugin, finding 7).
        var fallbackId = (await ReadAsync(await restarted.PostAsJsonAsync("/JellyfinMod/Settings/Indexers", new
        {
            name = "fallback", baseUrl = new Uri(torznab.Address, "/fallback/api").ToString(), enabled = true, categories = new[] { 2000, 5000 },
            priority = 5, minIntervalSeconds = 0, dailyQueryBudget = 200, apiKey = new { action = "replace", value = fallback.ApiKey }
        }), 201, "Indexer fallback created")).GetProperty("id").AsGuid();
        var fallbackSearch = await ReadAsync(await restarted.GetAsync($"/JellyfinMod/Releases?entryId={seriesId}&scope=season&seasonNumber=1"), 200,
            "Season search through the fallback indexer");
        var fallbackQueries = fallback.Queries.Where(query => !query.Contains("t=caps", StringComparison.Ordinal)).ToArray();
        var fallbackPack = fallbackSearch.GetProperty("candidates").EnumerateArray()
            .Single(row => row.GetProperty("rawTitle").GetString() == "Example.Show.Season.1.1080p.WEB-DL-FALLBACK");
        Assert(fallbackQueries.Length == 2 && fallbackQueries[0].Contains("t=tvsearch", StringComparison.Ordinal) &&
            fallbackQueries[0].Contains("season=1", StringComparison.Ordinal) && fallbackQueries[1].Contains("t=search", StringComparison.Ordinal) &&
            fallbackPack.GetProperty("eligible").GetBoolean(),
            "A pack search goes on past a query without an eligible pack and stops at the one that found it: " + string.Join(" | ", fallbackQueries) +
            " " + fallbackPack.GetRawText());
        var fallbackRow = Json.Parse(await restarted.GetStringAsync("/JellyfinMod/Settings/Indexers")).EnumerateArray()
            .Single(value => value.GetProperty("id").AsGuid() == fallbackId);
        await ReadAsync(await restarted.PatchAsJsonAsync($"/JellyfinMod/Settings/Indexers/{fallbackId}", new
        {
            name = "fallback", baseUrl = fallbackRow.GetProperty("baseUrl").GetString(), enabled = false, categories = new[] { 2000, 5000 },
            priority = 5, revision = fallbackRow.GetProperty("revision").GetInt32()
        }), 200, "The fallback indexer is disabled again");

        // Nothing durable carries a credential or passkey.
        var dbBytes = await File.ReadAllBytesAsync(dbPath);
        foreach (var secret in secrets)
            Assert(!Contains(dbBytes, Encoding.UTF8.GetBytes(secret)), "The SQLite database never stores a credential or passkey");
        Assert(!torznab.Downloads.IsEmpty && torznab.Downloads.All(download => download.Contains(passkey, StringComparison.Ordinal)),
            "Torrent downloads used the indexer's own authenticated links server-side");
        Console.WriteLine($"Evidence: adds={transmission.AddCalls} sets={transmission.SetCalls} torrents={transmission.Torrents.Count} " +
            $"handshakes={transmission.HandshakeRejections} torznabDownloads={torznab.Downloads.Count} canaryHits={canary.Hits}");
    }
    finally
    {
        await host.DisposeAsync();
    }
}

static async Task<JsonElement> WaitForStateAsync(HttpClient client, Guid id, string state)
{
    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
    JsonElement current = default;
    while (DateTime.UtcNow < deadline)
    {
        current = Json.Parse(await client.GetStringAsync($"/JellyfinMod/Grabs/{id}"));
        if (current.GetProperty("state").GetString() == state) return current;
        await Task.Delay(200);
    }

    throw new InvalidOperationException($"Grab {id} did not reach {state}: {current}");
}

static async Task<int> HistoryCountAsync(HttpClient client, Guid entryId, string eventType) =>
    Json.Parse(await client.GetStringAsync($"/JellyfinMod/Entries/{entryId}")).GetProperty("history").EnumerateArray()
        .Count(item => item.GetProperty("eventType").GetString() == eventType);

static async Task<JsonElement> ReadAsync(HttpResponseMessage response, int status, string message)
{
    var body = await response.Content.ReadAsStringAsync();
    Assert((int)response.StatusCode == status, $"{message}: expected {status}, got {(int)response.StatusCode} {body}");
    return Json.Parse(body);
}

static async Task ExpectAsync(Task<HttpResponseMessage> request, int status, string type, string message)
{
    using var response = await request;
    var body = await response.Content.ReadAsStringAsync();
    Assert((int)response.StatusCode == status && body.Contains($"\"{type}\"", StringComparison.Ordinal),
        $"{message}: expected {status} {type}, got {(int)response.StatusCode} {body}");
}

static string[] Strings(JsonElement array) => array.EnumerateArray().Select(value => value.GetString()!).ToArray();

static bool Contains(byte[] haystack, byte[] needle) => haystack.AsSpan().IndexOf(needle) >= 0;

static string Metadata(string mediaType, int tmdbId, string title, int year, string? imdbId, int? tvdbId, int? runtime) =>
    JsonSerializer.Serialize(new TmdbMetadata(mediaType, tmdbId, title, new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc), null, null, null,
        imdbId, tvdbId, false, null, runtime, [], [], mediaType == "series" ? [new TmdbSeason(1, "Season 1", 3, null, null)] : []));

static string Base32(byte[] bytes)
{
    const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    var output = new StringBuilder();
    int buffer = 0, bits = 0;
    foreach (var value in bytes)
    {
        buffer = (buffer << 8) | value;
        bits += 8;
        while (bits >= 5)
        {
            output.Append(alphabet[(buffer >> (bits - 5)) & 31]);
            bits -= 5;
        }
    }

    if (bits > 0) output.Append(alphabet[(buffer << (5 - bits)) & 31]);
    return output.ToString();
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

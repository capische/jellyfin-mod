# JellyfinMod

![JellyfinMod](JellyfinMod/Assets/logo.png)

The plugin keeps a library-scoped catalog, reconciles it with Jellyfin's libraries, searches indexers,
grabs and imports releases through Transmission, and applies retention. Library files are deleted
automatically in two cases only, both after the same protection checks (a per-file Keep, the title's
Keep, shared hardlinks, active sessions, resume points, favourites and seeding):
- retention, when its rules make a watched title's library file due (see the retention settings and
  `../jellyfin-web/docs/jellyfinmod/PHASE10.md`), removes that library file and its Jellyfin item;
- an automatic upgrade, once the better release is imported, replaces the version it supersedes, whether
  or not that version was watched and without waiting for the retention window.

Downloaded files are never deleted automatically (see "Downloaded files: detach and keep" below). The sections further down that name a phase checkpoint record that phase's
validation at the time; they are history, not the current state.

The server half of **JellyfinMod**. The other half is the
[`jellyfin-web`](https://github.com/capische/jellyfin-web) fork.

A title is **one entry** that may or may not have a media file behind it yet. The entry lives here,
in this plugin's own SQLite database; it is never a Jellyfin `BaseItem`. That single decision is
what makes a plugin sufficient and a server fork unnecessary.

Read `../jellyfin-web/docs/jellyfinmod/README.md` for the architecture and
`../jellyfin-web/docs/jellyfinmod/UX.md` for the interface it has to serve. Both carry dated
decision logs; several questions in them are settled.

## Target

Pinned to the server every instance runs, and the one the Docker image pins by digest: Jellyfin
12.4.0 on .NET 10 (retargeted from 12.0.0 on 2026-10-18 and from 12.2.0 on 2026-11-30, with EF Core 10.0.14).

| | |
| --- | --- |
| Framework | `net10.0` |
| Packages | `Jellyfin.Controller` / `Jellyfin.Model` `12.4.0` |
| EF Core | `Microsoft.EntityFrameworkCore.Sqlite` `10.0.14`, the version the host ships |
| `targetAbi` | `12.4.0.0` |

There is no Jellyfin 11.x — versions ran 10.x to 10.11, then dropped the leading `10.`, so 10.12
became 12.0. **Jellyfin 10.11 is no longer supported** (decided 2026-09-24): the plugin compiles
against 12.4.0 and an older server (12.0 to 12.3, or 10.11) refuses to load it (`targetAbi` is a minimum). The compatibility
matrix is PHASE7 §3.5. Building needs the .NET 10 SDK.

## Layout

Follows the official
[`jellyfin-plugin-template`](https://github.com/jellyfin/jellyfin-plugin-template): the project
folder sits at the repo root (no `src/`), `Directory.Build.props` carries the settings every
project shares, and **`build.yaml` is the manifest**. `meta.json` is *generated* from it by
[JPRM](https://github.com/oddstr13/jellyfin-plugin-repository-manager) at package time — do not
hand-write one.

```
plugin/
  build.yaml                 the manifest JPRM reads
  Directory.Build.props      shared build settings
  JellyfinMod/               the project; folder name = csproj name = root namespace
    Plugin.cs
    PluginServiceRegistrator.cs
    Configuration/           PluginConfiguration.cs + configPage.html
    Data/                    Entry.cs, HistoryRecord.cs, ModDbContext.cs
    Api/                     HealthController.cs
```

The template's convention is `Jellyfin.Plugin.<Name>`. This deviates to plain `JellyfinMod`: the
convention is a convention, not a requirement, and `Jellyfin.Plugin.JellyfinMod` stutters.

## Build

```bash
dotnet build -c Release JellyfinMod/JellyfinMod.csproj
```

Package the compiled assembly and plugin-card logo with the JPRM-based helper:

```bash
python3 -m venv .venv
.venv/bin/pip install -r scripts/requirements.txt
.venv/bin/python scripts/package_plugin.py JellyfinMod/bin/Release/net10.0 artifacts/package
```

Copy all three generated files (`JellyfinMod.dll`, `logo.png`, `meta.json`) from `artifacts/package`
into the plugin's own folder under the server's persistent `plugins/` directory, then restart
Jellyfin. The helper reads `build.yaml` and adds the `imagePath` field Jellyfin 12 reads;
copying only the DLL leaves the installed plugin card without its logo.
The assembly version matches `build.yaml` (`0.1.0.0`).
Jellyfin 12.4.0 already supplies EF Core 10 and SQLite, including the native SQLite library; do
not copy the host assemblies or a second database stack into the plugin directory.

For plugin-only deployment from the sibling web checkout:

```bash
JELLYFIN_PLUGIN_PYTHON=../plugin/.venv/bin/python ./jellyfin-sync --local --plugin
```

See `jellyfin-sync.env.example` for project, destination and SDK path overrides. This leaves
the web bundle untouched. `--no-build` packages the existing Release DLL; `--no-restart` only
copies the package. Existing enable/disable and automatic-update choices are preserved.

## Distribution

Two shapes (PHASE7 §4.8). Both are built from one release directory:

```bash
# In the jellyfin-web fork, on jellyfin-mod: npm ci && npm run build:production
JELLYFIN_PLUGIN_PYTHON=.venv/bin/python scripts/build-release.sh --web-dist ../jellyfin-web/dist
```

`artifacts/release/` then holds `package/` (the plugin with `jellyfinmod-web.zip`), the release
archive `jellyfinmod-<version>.zip` and `image/`, the Docker build context. Nothing in the image
build compiles; the assembly is architecture-independent, so build the image on the host that runs
it (or with `buildx` for another platform).

### Docker image (preferred)

Published at **`ghcr.io/capische/jellyfin-mod`** for `linux/amd64` and `linux/arm64` (renamed on 2026-09-25 from
`ghcr.io/capische/jellyfinmod`, which no longer exists; the 0.1.0.0 index is the same, `sha256:beb3d41c5b00…71533bd`):

```bash
docker pull ghcr.io/capische/jellyfin-mod:0.1.0.0   # or :latest
```

**Tags.** Each release is published as its plugin version (`0.1.0.0`, the first public release, for
Jellyfin 12.0.0) and as `latest`. A version tag is never overwritten: a broken release is fixed by
publishing the next version (`0.1.0.1`) and moving `latest` to it. Pin a version tag in production.
The one exception, by the user's decision: `0.1.0.0` has been republished in place, on 2026-09-27
with the Trakt indicator and the import fixes (see the changelog in `build.yaml`), and on 2026-10-03,
2026-10-07 and 2026-10-08 with the review and settings fixes, and on 2026-10-09 with the resolution fix and again with
the Home hero and frosted top bar, on 2026-10-10 with the top bar on every page and fading in, on 2026-11-01 from the
`main-stubs` line (Jellyfin 12.0.0, `sha256:f1f15d9443f8…bc0ec4`), on 2026-12-01 for Jellyfin 12.4.0 (`sha256:7baa0d956628…9a10a8`),
and on 2026-12-08 with the production safety fixes. The current index is `sha256:9779324173b1…1de313`, built from this
repository's `0c22504` and the web fork's `c0a7a31d77`; each index is
recorded in the web fork's `docs/jellyfinmod/PHASE7.md` and `PLAN.md`.
A volume that already ran an earlier `0.1.0.0` build picks the new one up on the next start (see
*Plugin install* below).

To build it yourself from a release directory:

```bash
docker build -t capische/jellyfin-mod:<version> artifacts/release/image
# both architectures, as published (reproducible layer timestamps):
SOURCE_DATE_EPOCH=$(git log -1 --format=%ct) docker buildx build --platform linux/amd64,linux/arm64 \
  --provenance=false -t ghcr.io/capische/jellyfin-mod:<version> artifacts/release/image
```

```yaml
services:
  jellyfin:
    image: ghcr.io/capische/jellyfin-mod:<version>
    user: "1000:1000"
    ports: ["8096:8096"]
    volumes:
      - ./config:/config
      - ./cache:/cache
      - /path/to/media:/media:ro
    # environment:
    #   JELLYFINMOD_UI_TAKEOVER: "false"   # first start only: keep the stock page at /web
```

The image is the pinned `jellyfin/jellyfin` digest (Jellyfin 12.4.0) plus the plugin at
`/opt/jellyfinmod/plugin/`. Its entrypoint runs before Jellyfin and then `exec`s it:

- **Plugin install.** Copies the plugin into `/config/plugins/JellyfinMod_<version>/` when it is
  missing or older than the image's. It never downgrades and never touches another plugin; an
  administrator's *Disabled* status is carried over to a newer version. The same version is replaced,
  in its own `JellyfinMod_<version>` folder and keeping that folder's status, only by a build later
  than every installed build of that version (the `meta.json` timestamps, compared in UTC). That is how
  a volume that ran the first `0.1.0.0` picks up the republished one. A missing or unreadable timestamp
  leaves the plugin alone.
- **Repository, preconfigured once.** Registers *JellyfinMod (this server)* at
  `http://localhost:8096/JellyfinMod/Repository` — the server's own address, so nothing external is
  contacted — which is what gives Dashboard → Plugins a details panel and an update path instead of
  a repository error. It is image configuration, not plugin behaviour: the plugin never edits the
  repository list. It is added once per config volume (a marker in `/config/jellyfinmod-image/`),
  so removing it in Manage Repositories is permanent; it is not added if a JellyfinMod repository is
  already registered. On an empty config the entrypoint lets Jellyfin's first start finish before
  adding it, because a fresh server's setup migrations replace the whole repository list; that
  costs one extra start-up (about 20 s on a Raspberry Pi), once.
- **Takeover.** The plugin replaces `/web/index.html` in the container's own web directory at every
  start (on by default, decision 7). The Dockerfile hands only that directory to `1000:1000`; run as
  that user or as root. Any other user starts cleanly with the takeover blocked
  (`web_root_read_only`) and the interface at `/web-mod/`. `JELLYFINMOD_UI_TAKEOVER=false` is read
  once, before the plugin has a configuration; afterwards the switch is Settings → Interface.

**Upgrade:** pull or build the new tag and `docker compose up -d`. The new plugin is installed beside
the old one, Jellyfin keeps the newest, and the web directory — stock again in the new container —
is re-patched with the new bundle at startup.
**Rollback:** an older image tag rolls back Jellyfin, not the plugin: a newer plugin already in the
config volume stays, because its database migrations are forward-only. To run an older plugin,
remove `/config/plugins/JellyfinMod_<newer>/` with the container stopped, knowing the database
may carry migrations that version does not know. **Settings do not roll back with it.** Since the
Phase 7 settings contract (plugin `8efe9ea`) the TMDB token reference and the seed-protection
connection live in the plugin database, and the one-time import empties them from the XML
configuration. A plugin older than that reads only the XML, so after such a rollback discovery reports
that an administrator must configure a token and retention blocks on `transmission_unconfigured`,
although the token and password are still in the secret store. Nothing is lost and nothing is
deleted (retention fails safe), but the older build needs the TMDB token and the seed-protection
Transmission entered again on its own Dashboard page. Going forward again, the newer plugin imports
whatever the older one saved, and removes a secret only when nothing references it any more.
**Manual recovery** if `/web` is ever broken: recreate the container (its web directory is stock
again), or copy `index.jellyfinmod-stock.html` over `index.html` in the web directory, or copy
`/config/data/jellyfinmod/web-root/index.html.pristine`. None of these needs the Dashboard.

### Release archive (secondary)

`jellyfinmod-<version>.zip` holds `plugin/` and `web/`. Copy `plugin/` into
`<config>/plugins/JellyfinMod_<version>/` of a stock server and restart: the takeover works as in
the image wherever the web directory is writable. Or also point `JELLYFIN_WEB_DIR` (or a volume) at
`web/`: the host then serves the fork's own build, the plugin reports `forkServedByHost` and writes
nothing, `web/index.html` is the fork's stock entry and `web/jellyfinmod.html` the JellyfinMod entry.
In that shape "disable → stock" is the operator's own swap back to the host's web directory.

A manual install registers no repository; add `<your-server>/JellyfinMod/Repository` in Dashboard →
Plugins → Manage Repositories to get the details panel and the update path.

### Troubleshooting: one repository error at each start

Each start of the image logs one line like
`[ERR] … InstallationManager: An error occurred while accessing the plugin manifest: http://localhost:8096/JellyfinMod/Repository`
with a 503 inside it, before `Core startup complete`. It is harmless and upstream timing, not a fault: Jellyfin's
plugin-update task has a startup trigger that fires after 3 s, core startup takes longer on a small host, and until it
completes the server answers every request, its own repository included, with 503 "loading". The catalog and the
daily update check read the repository with 200 afterwards. A 503 **after** `Core startup complete`, or any other
status, is a real error.

### Troubleshooting: slow 1337x searches through Prowlarr

Prowlarr's official 1337x definition reads four results pages, three seconds apart, for every
search, so the release picker waits 10 seconds or more for 1337x. [docs/prowlarr-1337x-fast.md](docs/prowlarr-1337x-fast.md)
explains the one-page "1337x Fast" definition, with a script that sets it up
([scripts/prowlarr-1337x-fast.sh](scripts/prowlarr-1337x-fast.sh)) and the steps to undo it.

## Downloaded files: detach and keep

JellyfinMod 0.1.0.0 never deletes a downloaded file automatically. When a torrent's seed goal is met (seed release) or an
administrator removes it from the queue together with its client, the client is only told to forget the torrent, with its
data kept (`delete-local-data: false`). The files that were verified as that torrent's are recorded on the release or the
queue operation, and the release is marked detached: `cleanup_pending` when its file list was recorded, `manual_cleanup`
when there is no trustworthy list. This build creates `manual_cleanup` releases itself: a torrent that disappears from the
client while its download is still on disk (or cannot be checked) is detached that way, never treated as gone; a release an
earlier build detached without a file list is `manual_cleanup` too. A torrent that disappears after its release was
detached does not change it.

Automatic retention removes only library files. It refuses one that is a recorded download, or the recorded seeding file of
any release, whatever the release's state (seeding, detached or long completed), reached under another name: a bind mount,
or the same name in the same folder reached by another path. Anything it cannot read (a folder it may not open, for
example) is refused too. A separate imported hardlink in the library stays removable; the download it shares data with is
kept.

The plugin's history says when a release stopped seeding or a queue entry was removed and that nothing was deleted; the
recorded file lists stay in the plugin database. 0.1.0.0 has no page that lists them and no action that deletes them:
remove downloads you no longer want in the download client's folders yourself. A cleanup tool that lists the unused files
and removes them on an administrator's confirmation is planned for a later version.

## Ratings (Phase 9, built, not yet accepted)

Title ratings are display only: nothing in acquisition, automation or retention reads them. One MDBList key (Settings →
Ratings, write-only, kept in the `0600` secret store) brings IMDb, Rotten Tomatoes critics and audience, TMDB, Trakt,
Metacritic, Letterboxd and Roger Ebert; a title's own TMDB score stays first-party, and on-disk titles fall back to what the
server's own metadata stored. The daily task *Refresh JellyfinMod ratings* fetches within a daily budget (500 by default,
below the free tier's 1,000), newest titles first, every 7 days per title; a refused key stops it, a rate limit pauses it
to the next UTC day, repeated errors for an hour, and a failure never removes a stored value. Without a key, or with the
provider down, ratings are simply absent. Contract: `../jellyfin-web/docs/jellyfinmod/API.md` *Ratings (Phase 9)*; design and
evidence: `PHASE9.md`. The suite is `tests/PhaseNineRatingsIntegration` (set `RATINGS_DB_COPY` to also migrate a copy of a
real database).

Clickable ratings (D274/D277): ratings in `GET /JellyfinMod/Ratings/Items/{id}` and entry responses may carry an optional
`url`, omitted when unknown. Only rebuilt title-page URLs on the source's fixed host are stored, never raw provider links.
During background refresh, missing Rotten Tomatoes, Metacritic and Letterboxd links are looked up together in Wikidata by
IMDb id. Those calls share the ratings daily budget, one-call-per-second pace and circuit breaker; reads do no lookups.
Roger Ebert links are used only when MDBList supplies an accepted review URL. IMDb, TMDB and Trakt links are built by the web.
Migration `20261106131408_RatingLinks` adds the nullable column and restores TMDB to the exact old default source list;
custom lists stay as saved. As before, an administrator who deliberately saved exactly the old default is indistinguishable
from an unchanged default. Personal display preferences are owned by the web and are untouched.

Skip times from TheIntroDB (IDB1): JellyfinMod's own media segment provider, named "TheIntroDB" like the stock plugin's, so
Jellyfin's rows of that name (Intro, Recap, Outro, Preview) stay and keep playing. It asks `GET /v4/media` during Jellyfin's
own Media Segment Scan and when a movie or episode arrives, once Jellyfin has read the file's length (idb.r2), never on playback; each answer writes one
`Skip times for …` line to Jellyfin's log with what came, what was saved and when it is asked again. An item nobody has watched is asked daily, whatever the last
answer (idb.r5), and so is an episode that aired within the last week (idb.r3); a watched one waits for the refresh days, or 14 days without times.
Asking again never uses more than a tenth of TheIntroDB's daily limit (idb.r6), counted in SQLite from midnight UTC; with more unwatched titles than that, each is asked every second day, or third.
A new file, a change of kinds and Look Again Now are asked all the same. What TheIntroDB answered is kept per item in
SQLite (`IntroDbLookups`), so a restart asks nothing again. While an item is asked daily, an answer that leaves a kind out, or has nothing, keeps
the times found before (idb.r6). Otherwise only TheIntroDB's own "nothing here" (404 with its code) clears an item's rows; every other non-answer keeps them. When TheIntroDB sends two or more intros, no recap, and the first intro starts
within the opening minute, that first one is a "Previously on" typed as an intro and is saved as a Recap (idb.r1); rows saved
before the rule are retyped the same way at the next scan, without a request. `GET /JellyfinMod/IntroDb/Items/{id}/Recap`
(any signed-in user, for an item they can see) answers `previouslyOn` when the item's English or untagged text subtitles say
"Previously on" from 15 s before its Recap segment to its end, read on demand through Jellyfin's own subtitle reader; the
player then says *Previously On* instead of *Recap*. While the stock TheIntroDB plugin is loaded, JellyfinMod stands aside.
Settings › TheIntroDB (`/JellyfinMod/Settings/IntroDb`, `/JellyfinMod/IntroDb/*`) holds the switch, the segment kinds, the
optional write-only key and the refresh days. On a start without a key of its own and before any borrow, JellyfinMod
borrows the stock plugin's API key from `plugins/configurations/TheIntroDB.xml` (IDB4), once: after that it never borrows
again. The notifications bar announces the borrow, and Settings says so while that key is in use. Another skip-time
provider beside TheIntroDB would give an episode two intros, so on a start JellyfinMod turns every other media segment provider
off in each Movies and Shows library (IDB5), once per provider name, and the notifications bar says so; one the administrator
turns back on in Library › Edit stays on, and its rows stay in Jellyfin's database. The suite is `tests/IntroDbIntegration`: unlike the others it drives a real
Jellyfin 12.4 in a local environment (`INTRODB_ENV=<name>`, under your lease, with no TheIntroDB plugin installed) and runs
TheIntroDB as a Kestrel stand-in on the Mac; `dotnet run -- serve <port>` runs that stand-in alone, and `dotnet run -- first-install` starts JellyfinMod on a server that ran
the real stock plugin (its folder copied from the environment's `removed-plugins/`, a fixture key, rows it wrote);
`dotnet run -- other-provider` installs a fixture plugin with a second provider (`OtherSegments/`) and checks it is turned off;
`dotnet run -- arrival` drops a new video into the environment's Movies folder and checks its credits are saved.

## Database and local validation

Startup applies pending EF migrations at `Plugin.Instance.DataPath/jellyfinmod.db`. A database
failure is logged and makes Health return 503, while Jellyfin continues starting. Signed-in
users receive 200 once the database is ready; anonymous requests require authentication.

```bash
dotnet tool restore
dotnet ef migrations has-pending-model-changes --project JellyfinMod/JellyfinMod.csproj
dotnet run -c Release --project tests/PhaseZeroSmoke/PhaseZeroSmoke.csproj
```

The smoke test creates a temporary SQLite database, checks migration and row persistence after
initialization runs twice, checks failure health, and round-trips XML configuration. It does not
replace installation, authentication and Dashboard checks against a running Jellyfin server.

## Phase 2 validation checkpoint

R1–R4 reconciliation reads native titles in pages of at most 50, re-reads a title while holding
its library lease, and commits each title in a separate service scope. Episode observations use
physical ancestry and the episode's own `SeriesId`; they do not use the grouped recursive
`Series.GetItemList` query. A concurrent user add completes its fetched episode set after a
backfill wins the entry race.

Only the post-scan task confirms absence. It requires two identical complete observations while
holding the library lease. Each positive title and episode binding records its native media path
and Linux mount identity. An absent binding is cleared only when that same mount still contains
the configured readable library root; bindings without this provenance remain intact until a
positive reconciliation records it. Manual and scheduled repair runs remain positive-only.

The local suites passed at the 2026-09-13 review checkpoint:

```bash
dotnet run --project tests/PhaseOneSmoke/PhaseOneSmoke.csproj
dotnet run --project tests/PhaseTwoIntegration/PhaseTwoIntegration.csproj
```

- The first backfill fixture processes 57 logical titles: 53 created, two unmatched, one
  conflicted and one failed. Its rerun has 53 unchanged titles and creates no new history.
- An injected item failure preserves all counters: 52 unchanged, two unmatched, one conflicted
  and two failed. Cancellation persists the first completed item before another page is read.
- Grouped series copies preserve three native episode bindings across two durable episodes.
  An unidentified series with incomplete episode numbering does not abort the run.
- Queued work does not overwrite a newer event's replacement binding. Item notifications do
  not enumerate all virtual folders. Repeated events do not duplicate transition history.
- The HTTP series-add race retains the complete monitored episode set, the backfilled pilot's
  local/native IDs, and one creation event plus one monitoring event.
- The absence fixture covers a changing collection larger than one page, a disappeared nested
  mount with a stale nonempty directory, surviving copies, episode-only removal and return,
  stable catalog IDs, transition history and idempotent reruns.

The HTTP suite runs real Kestrel, authentication/authorization middleware, serialization, a TMDB
HTTP boundary and SQLite migrations/transactions. Its users and native library are controlled
fixtures. The Phase 2 suite uses the production DI registrations and pinned native entity types,
but `ILibraryManager` is still a fixture. Neither suite proves behavior inside a running Jellyfin
server or replaces the required browser and native-host acceptance.

The isolated `jellyfinmod-test` host completed the first native-library run on 2026-09-14. Jellyfin
12 exposes video version identities as GUIDs and the deployed Phase 2 binding migration predated
its provenance columns. Compatibility readers and a forward-only provenance migration were added,
then validated against a copy of the deployed SQLite database before redeploying to the test host.

The successful backfill scanned all 159 native title observations in 7.3 seconds: 157 entries were
created, one item without a usable TMDB identity was unmatched, and one series with conflicting
episode provenance failed independently. The immediate rerun scanned the same 159 observations:
157 were unchanged, zero entries or bindings were created or updated, and the same two bounded
diagnostics remained. The durable database then contained 160 entries, 157 entry bindings and 160
history records, with no duplicate library-scoped entries or bindings. Startup and migration logs
contained neither the previous missing-method failure nor a missing-column failure.

These results prove positive backfill and idempotency on the isolated native host. The R4 migration
also preserves all entry, binding, episode and history counts when applied to a copy of that
database and passes SQLite integrity checking.

The isolated R4 movie fixture completed a native scan/removal/return run on 2026-09-15. Entry
`efe27ec9dffe405d8c97a6c23e324cab` changed from `onDisk` to `none` and back to `onDisk`, retained
its durable identity/history, and rebound to native item `ba9815a6b64dfb9820639f36f8271a1a`.
The TV library card refreshed in both directions after scan completion without reloading or losing
focus.

R5 then passed isolated browser acceptance using web commit `4c465f8f37`: one reconciled global
search result, stable `entryId` bookmark redirection, native playback target, desktop/mobile/TV
layouts, TV D-pad navigation and Poster/List views. A temporary non-admin user saw its permitted
movie library but not the restricted TV library; changing that user's played state did not change
the admin user's state. The temporary account was removed after the check.

The remaining native-host scenarios passed on the isolated server on 2026-09-15:

- Two physical copies with TMDB 550 produced one durable catalog entry with two bindings. Removing
  one copy retained the card, rebound it to the survivor and did not emit `media_missing`.
- Overlapping `RefreshLibrary` and `JellyfinModCatalogReconciliation` tasks converged to the restored
  native item with no duplicate entry or binding. The repair summary scanned 161 observations, had
  160 unchanged and one unmatched item, and reported zero failures or conflicts.
- Cancelling reconciliation after three committed observations persisted a bounded partial run.
  Its immediate rerun scanned all 161 observations and again reported 160 unchanged, one unmatched,
  and zero created, updated, conflicted or failed rows.
- A non-admin add for TMDB 552 raced a full reconciliation. Backfill won the insert, the request
  returned the same single entry with monitoring enabled, and history contained one backfill plus
  one monitoring transition.
- A native movie without a provider ID remained unmatched. After its native metadata was corrected
  to TMDB 553, the next scan created one bound `onDisk` entry without title-based guessing.

All disposable media, entries and the temporary user were removed. The database returned to 163
entries and 160 bindings; the TMDB 550 fixture retained one binding to its original C copy. The
four expected test users remained. Phase 2 native and browser acceptance is complete on
`jellyfinmod-test`. No production deployment or production data changes are claimed.

## Phase 3 T1 validation checkpoint

T1 persists the disabled-by-default All/Selected/Any policy, per-user movie and episode completion
evidence, and access-aware deadline evaluations. Native user-data and user-policy callbacks enqueue
work and re-read authoritative Jellyfin state outside the callback. The scheduled evidence repair
recovers missed events. Evaluations retain the policy revision, a non-identifying access-set hash,
completion basis, full-grace start and deadline. They never delete files.

The integration suite covers duplicate and out-of-order notifications, replay/resume, unwatched,
favorites, missing evidence, Keep, per-entry days, restart persistence, re-enable baseline grace,
deadline non-shortening and access membership changes for All, Selected and Any user modes. All
Phase 0–3 integration suites pass, and the eighth migration preserved the isolated database copy's
163 entries, 160 bindings, 22 episodes and 224 completion observations with SQLite integrity and
foreign-key checks clean.

The isolated native-host check then produced 224 observations for 56 bound movie/episode targets
and four users. Real watched, unwatched and favorite events updated only the affected user/target
row. The browser configuration page persisted all three modes and the selected-user picker across
reloads. Selected and Any scheduled the disposable R4 movie after `oleksii` watched it; All waited
for the other accessible users. The movie finished unwatched and unfavorited, retention was restored
to disabled/All users, and all 56 evaluations returned to `retention_disabled`. Production was not
deployed or modified.

## Phase 0 — done when

The plugin loads, `GET /JellyfinMod/Health` answers for a signed-in user, the config page appears
under Dashboard → Plugins, and it survives a container restart.

## Licensing

Jellyfin is **GPL-2.0-only**; Sonarr and Radarr are GPL-3.0 and therefore incompatible. Do not port
their release parsers. Use an MIT-licensed reference (`dreulavelle/PTT`,
`clement-escolano/parse-torrent-title`) or write regexes against Sonarr's *test cases* — behaviour
is not copyrightable, source is.

---
status: canonical
owner: operations
last_verified: 2026-12-10
last_verified_commit: 3fa637f5
sources:
  - FSTService/Persistence/MetaDatabase.FrozenAcquisitionAbandonment.cs
  - docker-compose.yml
  - deploy/docker-compose.yml
  - deploy/config/fstservice-role.env
  - deploy/config/fstworker-role.env
  - FSTService/StartupInitializer.cs
  - FSTService/AutomaticPathGenerationWorker.cs
  - FSTService/Scraping/ItemShopService.cs
  - FSTService/Persistence/DatabaseInitializer.cs
  - FSTService/Persistence/PublicationGeneration.cs
  - FSTService/Persistence/PublicationPathArtifactReleaseGate.cs
  - deploy/fst-compose.sh
  - FSTService/Dockerfile
  - FSTService/Scraping/PiaRegionRotator.cs
  - FSTService/ScraperWorker.cs
  - FSTService/Scraping/PostScrapeOrchestrator.cs
  - FortniteFestivalWeb/Dockerfile
  - FortniteFestivalWeb/nginx.conf
  - tools/fst-worker-compose-guard.sh
  - /home/sfenton/Docker/FestivalServiceTracker/docker-compose.yml
  - /home/sfenton/Docker/FestivalServiceTracker/docker-compose.pia-30.yml
update_triggers:
  - Compose services, images, roles, volumes, ports, networks, health checks, or production ownership change.
  - Role startup ordering or startup readiness gates change.
---

# Deployment topology

## Ownership

Repository Compose files are templates. The live project is owned from:

```text
/home/sfenton/Docker/FestivalServiceTracker
```

Do not run a repository template as a competing project with the same container
names. `deploy/fst-compose.sh` can route to the live directory through
`FST_DEPLOY_COMPOSE_DIR`.

### Production startup ownership

The production startup contract assigns the first idempotent
`docker compose up -d --no-deps` to the production-owned boot orchestrator, not
repository Compose. Its boot set is PostgreSQL, `fstservice`, `festivalweb`, and
the exact effective proxy services; `fstworker` remains stopped or Created.
The orchestrator then hands off to the production-synchronized copy of the
repository guard's `--recover-start` action.

Both repository templates place `fstworker` behind the `worker` Compose
profile. A bare `docker compose up -d` therefore excludes it, while the guard's
Compose config resolutions and targeted `up ... fstworker` commands explicitly
pass `--profile worker`. Proxy-only recreates remain targeted solely at the
validated effective proxy names and do not activate the worker profile.

The repository provides the guard source. Copying it into the live project and
wiring the boot unit remain production operations; repository templates do not
install or mutate that live wiring.

`--recover-start` does not recreate or restart core services. It requires
PostgreSQL and `fstservice` to be healthy/ready, validates the continuous
worker image/config binding, and then branches under the same shared
worker-mutation lock. Idle and unfrozen state keeps the existing bounded
effective-proxy recovery, runtime qualification, and continuous worker
recreate path. A stopped/absent worker plus exact active-candidate state
(`currentUpdate.status` `updating` or `stalled`, frozen reads with
`freezeReason=post-process`, a different published scrape, and a stale/offline
prior worker heartbeat) instead loads the durable PostgreSQL resume state,
rejects legacy/null/incomplete checkpoints, starts only the existing
`scrape-resume` run-once worker, waits for publication and unfreeze
convergence, and only then recreates the continuous worker. Failure leaves the
public service, web, and database containers under their normal ownership. A
failed start stops the worker only while operational state remains idle and
unfrozen; if work or a freeze has begun, the worker remains running for the
guarded no-progress recovery procedure.

This two-step boundary is necessary because a Docker restart policy does not
start a dependent that never passed `service_healthy`. Do not replace it with a
sidecar, relax dependencies to `service_started`, or make the guard a broad
stack reconciler.

The continuous worker uses `restart: on-failure:5`. That policy provides a
bounded response to a nonzero in-process exit while Docker remains up, but it
does not start the worker after a Docker daemon or host restart. Guarded host
startup owns that transition. Run-once overlays continue to resolve to
`restart: no`.

The recovery action has a 1,800-second default total deadline spanning core
readiness, both proxy windows, runtime qualification, and worker readiness.
Size the production unit's outer startup timeout above that deadline plus
signal-cleanup margin. A 300-second timeout is invalid for this contract.

All worker-start/recreate actions share one host lock. Its default is
`.fst-worker-compose-guard.lock` inside the resolved Compose directory.
Production units and manual invocations must resolve the same Compose directory
and run as the same Unix owner, or set one explicit shared absolute lock path.

## Core services

| Service | Role | Key boundary |
|---|---|---|
| `postgres` | PostgreSQL 17 source of truth | Persistent data volume on the FST drive |
| `fstservice` | API/frontend and live catalog/path owner | No Docker socket; scheduled scraper disabled; owns Epic catalog refresh, automatic CHOpt generation/live promotion, and Item Shop provider reconciliation |
| `fstworker` | Full mutation worker and Phase A snapshot owner | `worker` profile, bounded process-crash restart, worker-only Docker socket, guarded host startup; captures `publication_path_artifacts` for scrapes but generates no paths |
| `festivalweb` | Nginx static SPA and reverse proxy | Can render maintenance UI independently of API readiness |

Production PostgreSQL takes most settings from command-line arguments in the
production-owned Compose project (for example `max_wal_size=32GB`,
`wal_buffers=16MB`, `shared_buffers=4GB`). Since the scrape `1501` boundary
(2026-10-09 01:58Z), two reloadable WAL settings are also set with
`ALTER SYSTEM` (stored in the data directory's `postgresql.auto.conf`):
`wal_compression = 'lz4'` and `checkpoint_timeout = '15min'`. The reason: since
2026-09-11, `pg_stat_wal` had recorded about 41 TB of WAL with 6.2 billion
full-page images and 1.19 billion `wal_buffers_full` events. Rank-history
snapshot and band writes also waited on `WALWrite`. Command-line arguments
take precedence over `ALTER SYSTEM`, so settings already given there (such as
`max_wal_size` and `wal_buffers`) need a Compose change and a restart. Roll
back with `ALTER SYSTEM RESET wal_compression; ALTER SYSTEM RESET
checkpoint_timeout; SELECT pg_reload_conf();`.

`fstservice` and `fstworker` use the same .NET image with different command and
role configuration. `festivalweb` is a separate multi-stage image. FSTService
also supports an embedded SPA fallback for single-container deployments.
The service role sets `Scraper__EnableItemShopRefresh=true`; the worker role
sets it to `false`, preventing two processes from replacing the same
`item_shop_tracks` projection.
The service role enables
`Scraper__EnableAutomaticPathGeneration=true` with
`Scraper__PathGenerationParallelism=1`. The worker explicitly sets both
automatic live generation and optional scrape-pass staging to `false` while
retaining `Scraper__UsePublicationPathArtifacts=true`.

When rolling out this ownership split while a scrape is active, recreate
`fstservice` first and leave the running worker untouched. The old worker
binary can still own its legacy midnight shop timer, so recreate it with the
new image and role file at the next verified idle and unfrozen worker boundary,
before the next UTC midnight. Confirm afterward that service logs show Item
Shop scheduling and worker logs show persisted-state-only initialization.

## Repository templates

- Root `docker-compose.yml` builds the four core services for local/template
  use. Copy `.env.example` to an ignored `.env`; proxy arrays are documented
  but inactive. Bare `up` omits the profiled worker.
- `deploy/docker-compose.yml` uses published images, the production-like role
  split, an external backend network, and four optional AirVPN Gluetun services
  under the `vpn` profile. Its worker is independently gated by the `worker`
  profile.

These templates demonstrate shape and defaults. They do not encode the full
live provider inventory.

## Production-owned overlays

Sanitized configuration inspection on 2026-09-26 found:

- a base project with the four core services and 28 numbered Gluetun services;
- `docker-compose.pia-30.yml` with 30 canonical PIA services and 30 effective
  aligned proxy/control/provider/container mappings;
- optional run-once, recovery, preferred-hostname, and 80-endpoint expansion
  overlays.

On 2026-10-05 (scrape `1476`) the production overlay defined 75 canonical
PIA services with 75 effective aligned endpoints, `PIA_DEGREE_OF_PARALLELISM`
300, and `FST_WORKER_CPUS` 12.0 (raised from the 6.0 template default, which
throttled the curl-per-request transport); see
[VPN and proxy pool](vpn-proxy-pool.md) for the exit-scaling and refresh
measurements.

This describes configured files, not a claim about currently running
containers. Never copy resolved credentials, endpoints, account metadata, or
provider keys into the repository.
Service/worker releases use one immutable image built from merged `master`,
with the GHCR digest, local image ID and exact OCI source revision retained
through deployment and guarded worker startup. The master release retains
the shutdown, egress retry and projection changes previously qualified in the
local integration bundle. A service/worker-only rollout preserves the
separately pinned web image and container until an explicit web deployment.
The production-owned worker env enables the egress
refresh plus `Scraper__BandCurrentProjectionMaxParallelScopes=6`,
`BandTeamRankings__OverlapRankHistorySnapshotsWithBandRankings=true`, and
`Scraper__PrepareSoloCurrentProjectionBeforeRivals=true`; the production
`.env` enables `BAND_CURRENT_PROJECTION_USE_BATCHED_MEMBER_STATS_AGGREGATION`.
These remain production canaries, not accepted defaults.

Between master releases, the improvement loop deploys local bundle images at
idle scrape boundaries through the guarded worker deploy: one immutable image
for both API and worker, labelled with the exact bundle revision, built from a
`deploy/loop-bundle*` branch that merges reviewed PRs onto `master`. Bundle
content merges to `master` only after the next scrape on it passes leaderboard
and band fetch. Since the scrape `1460` boundary (2026-10-03) production runs
`deploy/loop-bundle4-20261002` (`1dabb29c`: everything merged through #154
plus #155). The worker env additionally sets
`Scraper__UseValidatedSoloProjectionForLegacyDerivedReaders=true`,
`Scraper__UseValidatedSoloProjectionForLegacyPrecompute=true`,
`Scraper__BandCurrentProjectionPublishParallelism=6`,
`Scraper__BandSearchProjectionParallelBandTypes=true`,
`Scraper__BandSpoolFlushMaxParallelBandTypes=3`, and
`Scraper__RankHistorySnapshotMaxDegreeOfParallelism=2`, and adds US East as an
eighth egress-refresh region (see [VPN/proxy pool](vpn-proxy-pool.md)). These
remain production canaries, not accepted defaults.

From the scrape `1501` boundary (2026-10-09) production ran master
`7e038f96`, which includes the performance bundle #186. From the scrape `1508`
boundary it ran local bundles of reviewed PRs on master: #190 and #191, then
#192 (band over-threshold flags) from the `1509` boundary, then #194 and #195
from the `1510` boundary (`159dbe28`), all now merged. The worker env adds:

- `Scraper__BandRetentionFloorMode=Enforce`. `Report` ran in scrape `1500`
  and `Enforce` started at the `1500` boundary; see
  [worker: band retention floor](../components/worker.md#band-retention-floor).
- `Scraper__UseRankHistoryLatestState=true`, since the scrape `1498`
  boundary; see
  [data storage: rank-history latest rows](../architecture/data-storage.md#rank-history-latest-rows).
- `Scraper__BandCurrentProjectionBatchScopesBySourcePair=true`, since the
  scrape `1508` boundary.
- Since the scrape `1510` boundary:
  - `Scraper__BandCurrentProjectionSinglePassStaleSweep=true`;
  - `Scraper__SoloCurrentProjectionApplyDiff=true`;
  - `Scraper__BandRetentionFloorMarginRows=10`, after the scrape `1510` margin
    check reported no row any margin from 0 to 50 would have skipped.
- `Scraper__BandRetentionFloorMarginRows=0` since the scrape `1511` boundary,
  after scrape `1511` reported no row a margin of 0 or 5 would have skipped. With the
  margin-10 floors, scrape `1512` pruned 59,258 band entries instead of about
  222,000, and band prune and search projection took 4.2 and 1.0 minutes
  instead of 7.3 and 2.6.
- Since the scrape `1512` boundary the local bundle `b26778a2` adds #198 (solo
  projection schema ensured once per process).
- Since the scrape `1520` boundary, `Scraper__BandRetentionFloorApplyToExtraction=true`
  (#200; with #199's rank-history fillfactor). Scrape `1521` extraction wrote 7
  band entries instead of re-inserting about 39,400 that prune then deleted.
- Since the scrape `1521` boundary, `Scraper__BandPruneChangedScopesOnly=true`
  (#202), with #204's longest-first rank-history snapshots: scrape `1522`'s
  snapshots took 646 seconds (718 in `1521`, 773 to 854 before).
- Since the scrape `1522` boundary,
  `Scraper__BandCurrentProjectionStaleSweepChangedPairsOnly=true` (#205), with
  #207 (indexed override ranks in per-instrument solo rankings). The
  PostgreSQL container memory limit was also raised live from 16 to 24 GiB
  (`docker update`, memory-swap 28 GiB) as a page-cache experiment. The
  cgroup reached the 24 GiB limit during post-processing. Post-processing is
  disk-bound: PostgreSQL used 0.3 to 3.5 of its 6 CPUs, with 10 to 23% full
  I/O pressure.
- Since the scrape `1530` boundary (2026-10-11 07:17Z, operator-approved) the
  production `.env` sets `FST_POSTGRES_MEM_LIMIT=24g` and
  `FST_POSTGRES_MEMSWAP_LIMIT=28g`, and `fst-postgres` was recreated to match
  Compose. The worker was stopped at the idle boundary. A `CHECKPOINT` (29
  seconds) preceded a fast shutdown, then `docker compose up -d --no-deps
  --timeout 300 postgres`. PostgreSQL shut down cleanly and accepted
  connections two seconds later without recovery. The repository Compose
  templates keep the 16 GiB default. To roll back, remove both lines and
  recreate PostgreSQL the same way at an idle boundary.
- Since the scrape `1523` boundary, `Scraper__LeaderboardRivalsMaxDegreeOfParallelism=16`
  (one rivals batch per instrument for the ten registered accounts) and
  `Scraper__StartRankHistorySnapshotsAfterInstrumentRankings=true` (#210),
  with #208 (precompute phase timing).
- Since the scrape `1524` boundary, #211 (loose index scan for legacy
  solo-projection scope pairs) and #213 (current-state resolution without a
  `DISTINCT ON` sort).
- Since the scrape `1525` boundary,
  `Scraper__PrecomputeLeaderboardSongParallelism=4` and
  `Scraper__LeaderboardRivalsInstrumentParallelism=3` (#214).

  End-to-end scrape times (start to completion): `1522` 95.8 minutes, `1523`
  86.5, `1524` 80.7, `1525` 77.1. ComputeRankings took 27.0, 21.1, 16.8, and
  15.8 minutes.

  See [worker: band current projection](../components/worker.md) and
  [worker: solo current projection writes](../components/worker.md#solo-current-projection-writes).
- Since the scrape `1539` boundary (2026-10-11 20:23Z), bundle `ab7b8f1f`
  (#224, 30-day rank history; its service code equals master `7a22dbb8`),
  after the one-time rewrite in the
  [rank-history retention runbook](../database/RankHistoryRetentionRewriteRunbook.md).
  On the smaller tables, scrape `1540`'s composite rank-history snapshot took
  168 seconds (342 to 373 in `1536` to `1539`), and all snapshots 399 seconds
  (491 to 602).
- Since 2026-10-12 23:14Z the 10 rank-history tables use
  `autovacuum_vacuum_scale_factor = 0.02` (applied live during scrape `1559`'s
  fetch; #227). Since the scrape `1559` boundary (2026-10-13 00:47Z) the
  worker and API run master `c56460fa`, whose schema initializer keeps that
  setting. The retirement timer's checkout is at the same commit and prunes
  snapshot archives after 24 hours; the 2026-10-12 backlog prune deleted
  2,781 archives (173.4 GiB), leaving 9.1 GiB.
- Since the scrape `1621` boundary (2026-10-16 18:08Z) the worker and API run
  bundle `f2d07f77` (#230; its service code equals master `b085c5d9`). The
  production `.env` sets `BAND_RANK_HISTORY_MODE=CompactDaily` (applied by a
  pre-worker hook that also recreated `fstservice`). For the canary the worker
  env pinned `BandRankHistory__RetentionDays=365` to keep the frozen band
  history. Since the scrape `1622` boundary it is `30`, equal to the default.
  Scrape `1622` wrote the first daily partitions; scrape `1623` dropped the
  frozen ones (see
  [data storage: band rank history](../architecture/data-storage.md#band-rank-history)).
  The rank-history rewrite archives (81.6 GB) were deleted on 2026-10-16 at
  the operator's request.
- Since the scrape `1915` boundary (2026-11-03 16:53Z) the worker and API run
  bundle `968e0b65` (#234: Epic edge 409 retries and retries of a
  lock-contended snapshot partition creation; built on master `44679e8e`).
  `fst-postgres` was recreated at the same boundary with a rotated log.
- Since the scrape `1916` boundary (2026-11-03 18:35Z) the worker and API run
  bundle `74825eef` (#235, built on #234). The worker env enables `ProxyRegionRotationSeedFromPiaServerList` and
  `ProxyRegionRotationPersistServerCatalog`, so the worker grows its PIA target
  catalog from PIA's live list and keeps it in
  `fst-data/pia-server-catalog.json` across restarts (see
  [VPN proxy pool](vpn-proxy-pool.md)). Scrape `1917` fetched about 23,000 to
  25,000 successful requests per minute and finished leaderboard and band
  fetch in 33 minutes, against about 10,000 per minute and 63 minutes in
  `1916`.
- Since 2026-11-20 05:14Z the worker and API run `8f3af8a4` (#239,
  notification feed ordering), pinned as
  `ghcr.io/sfenton/fstservice@sha256:688882e8…`. Scrapes `2149` and `2150` had
  stalled behind sustained Epic edge HTTP 429s, so the operator stopped `2150`
  mid-acquisition to deploy. The graceful stop unfroze reads but left an
  `interrupted` attempt, the current worker operation, and the working
  publication pointer. The documented
  [interrupted-acquisition normalization](live-safety.md#interrupted-acquisition-normalization-handoff)
  followed by ordinary failure isolation (`scrape_acquisition_failed`) released
  it, and `--recreate` then started the worker. Published scrape `2148` stayed
  current throughout.
- Scrape `2151` met the same 429s and stalled after about 4,580 of 6,903
  leaderboards, so the operator stopped the worker at 07:37Z for a cooldown,
  and `2151` was released the same way as `2150`. With the worker stopped, the
  PIA exits drifted unhealthy (TLS failures against the stale server lists
  baked into the Gluetun images). `--recreate` and `--recover-start` refused to
  start the worker because not all 75 exits were healthy, and four exits
  stayed unhealthy even after recovery. With operator approval, and with the
  proxy regions unchanged, the worker was started at 17:16Z under the guard
  lock with
  `docker compose ... --profile worker up -d --no-deps fstworker`. That step
  skipped only the guard's all-exits-healthy gate. The worker's region refresh
  then repaired the exits it could (57 to 63 healthy within two hours). Scrape
  `2152` saw no HTTP 429s, fetched all 6,903 leaderboards in about 24 minutes,
  and published at 19:37Z. The incident is recorded in
  [VPN proxy pool](vpn-proxy-pool.md#november-2026-account-wide-429s).
- Since the scrape `2356` boundary (2026-12-09 05:14Z) the worker and API run
  `1a135cb4` (#242, ASCII-only Item Shop URL slugs), pinned as
  `ghcr.io/sfenton/fstservice@sha256:42b3f5be…` in the `fstservice` service
  of `docker-compose.yml` and the `fstworker` service of the PIA overlay.
  (The base file's `fstworker` image line is overridden by the overlay.) The
  worker was stopped gracefully after `2356` published, and `fstservice` was
  recreated alone. It started `ready` with mutations allowed. Only 20 to 28 of
  75 PIA exits were healthy, so the guard refused `--recreate` even with
  `--allow-unhealthy-proxies 18`. With operator approval, the worker was
  started under the guard lock with
  `docker compose ... --profile worker up -d --no-deps fstworker`, as in
  November. Rollback: restore the `*.pre-1a135cb4` copies of both Compose
  files.
- Scrapes `2348` to `2350`, `2353` to `2355`, and `2357` to `2360` failed in
  `post_process` with `OutOfMemoryException` in
  `RankingsCalculator.ComputeCompositeRankings`. The worker cgroup showed
  `memory.peak` at the 12 GiB limit, `memory.events max` 633, `oom_kill` 0
  and `pids.events max` 0. The exception came from the .NET GC heap hard
  limit (75% of the container limit), not the kernel or the thread pool
  limit below. Composite rankings held about 5.6 GB of per-account
  structures on top of 3.2 GiB of loaded ranking data. The pass sat just at
  the limit, and ranking rows grow about 0.5% a month, so runs failed
  intermittently and then every time. The compact composite builder
  ([derived ranking memory](../components/worker.md#derived-ranking-memory),
  #244) resolved this: scrape `2361` completed all ranking phases at 5.07 GiB
  peak container memory and published cleanly.
- Since 2026-12-10 04:22Z the worker and API run `18980d6d` (#244 + #245),
  pinned as `ghcr.io/sfenton/fstservice@sha256:79e06a18…` in the `fstservice`
  service of `docker-compose.yml` and the `fstworker` service of
  `docker-compose.pia-30.yml`, after an interim local verification build
  (`9bcc6f85`) proved the OOM fix on scrape `2361`. All 75 PIA exits were
  restarted in batches with expanded 60-region disjoint server lists (1,585
  probe-verified UDP 8080 IPs; `pg1-fstworker.env` backed up as
  `pg1-fstworker.env.pre-region-expansion-20261209`), and
  `PIA_MAX_REQUESTS_PER_SECOND` was set to `70` in `.env` to stay below
  Epic's ~72.5 req/s aggregate non-HTML rate limit after scrapes `2362`
  (`incomplete=9`) and `2363` (`incomplete=2`) hit 4-attempt retry exhaustion
  at 800 RPS. Both `fstservice` (`/readyz` 200) and `fstworker`
  (`fst-worker-compose-guard.sh --recreate`: `healthy=75 unique_egress=75
  dns=75 control=75 max_rps=70`) started cleanly, and scrape `2364` ran past
  21,500 requests with 0 HTTP 429s and 0 rotations. Rollback: restore the
  `*.pre-18980d6d` copies of `.env`, `docker-compose.yml`, and
  `docker-compose.pia-30.yml`.

Check the running image's
`org.opencontainers.image.revision` label before deploying a master image:
a newer master build can lack bundle changes that are not merged yet.

The operator-authorized frozen acquisition recovery on 2026-09-29 failed
scrape `1448` and candidate publication `379` through the qualified native
command, preserving publication `377` / published scrape `1447` and retained
publication `375`. It released the acquisition freeze and working pointer;
there is no remaining recovery or publication obligation for that failed
candidate. Published/retained data and worker fingerprints and the public
songs response matched before/after recovery. All candidate staging and
artifacts were retained, so this fact grants no cleanup or deletion authority.

The standard worker guard accepts the canonical PIA overlay by exact filename,
requires every canonical service definition (`pia-gluetun-1` through the
canonical count, which may be 30 to 80), permits an effective count up to the
canonical count, validates aligned arrays and worker dependencies, rejects static effective
PIA endpoint-IP pins, and provides the bounded production startup handoff.
Canonical effective-service membership and static-pin rejection intentionally
apply to every guard action, including checks and existing recreate flows. The
guard also requires the `worker` profile, `on-failure:5` for continuous merges,
and `restart: no` for run-once merges.

Optional PIA region rotation is a **worker-only** behavior in the shared
service image. A new source build does not activate it: configure an explicit
qualified candidate list and the enabled flag in the production-owned worker
overlay only after the immutable image and full effective-proxy guard pass at
an approved safe scrape/publication boundary. Do not recreate the API, web,
database, or entire Compose project for this worker-only rollout. A running
scrape is not a safe boundary merely because its progress is slow: preserve
the shared worker lock, native interrupted-acquisition isolation/normalization
gates, published scrape, read freeze, health, and rollback before any stop.

Many effective exits have static regions whose OpenVPN servers frequently
fail TLS (for example US Las Vegas, US Salt Lake City, SE Stockholm, Denmark,
CA Toronto, US Michigan, and US Ohio in 2026-09-26 trials). After a container
restart such an exit can stay `starting`, which fails the pre-stop 24/24
guard. Moving only that exit's runtime selector to a qualified region through
its Gluetun control API (credential-free region payload, no Compose change)
restored real egress within seconds during the 2026-09-26 cutover; a later
container restart returns the static region. Replacing those static regions
in the production overlay is a separate operator change.

On 2026-09-27 an idle-boundary attempt changed eight effective exits' static
regions to qualified ones and recreated all eight at once; some did not become
healthy within ten minutes (one logged a transient PIA `AUTH_FAILED`), so the
deploy rolled back every file and service. Recreating them with their old
static regions left six stuck in TLS failures, which blocked the rollback
guard until each was moved at runtime. A settings PUT that answers
`already crashed` changes the selector but leaves the VPN loop down; a
`/v1/vpn/status` `stopped` then `running` cycle reconnects it. Change static
regions one exit at a time with a health check between them, or add already
healthy qualified spares to the worker arrays without recreating effective
exits.

A pre-stop guard check during a live scrape can fail repeatedly on transient
duplicate egress or a probe failure while the running worker refreshes
exits; the mid-acquisition cutover retries until one check passes. After the
worker stops, a stale exit left mid-refresh (for example `unhealthy` after
control-loop timeouts) blocks the recreate guard until it is reconnected.

A worker stopped for a mid-acquisition cutover must exit gracefully so it can
record its phase attempt as `interrupted`; native interrupted-acquisition
normalization rejects a candidate whose attempt is still `running` or whose
worker still owns a database transaction. At the higher throughput reached with
egress refresh, 30- and 150-second stop grace periods both ended in SIGKILL
during 2026-09-26 cutovers (the host's 30-second shutdown window is followed by
synchronous service disposal that can wait on in-flight writes). Give the
worker stop a long grace period (600 seconds was used afterwards). Since
`Scraper:WorkerShutdownTimeoutSeconds` (default 120, clamped to 30–600) the
full-worker host waits long enough for a cancelled pass to finish its bounded
30-second cleanup and record the interrupted attempt; the repository template
sets `stop_grace_period: 180s` on `fstworker` so every Compose stop or
force-recreate outlasts that budget, and the production overlay needs the same
value. A guarded rollback to the previous image can mark an older candidate
`abandoned_staging_cleanup` at the next scrape boundary, preserving published
data, only when startup gates admit a new scrape.

A clean container exit alone does not prove durable interruption. A stopped
worker can leave its acquisition attempt `running` and public reads frozen
with reason `scrape`. Neither interrupted-acquisition normalization nor
ordinary failure isolation accepts that state. Restarting the previous image
does not guarantee cleanup: startup notification recovery rejects frozen
reads before a new scrape can reach the abandonment boundary. A replacement
worker also makes the old running attempt foreign to the current worker
identity. If this occurs, retain the stopped worker, published pointer,
working candidate and freeze evidence. The explicit
[frozen acquisition abandonment command](../reference/cli.md#frozen-acquisition-abandonment)
can recover the qualified stopped/uncheckpointed state under the host worker
lock and exclusive publication fence, retaining all candidate artifacts.
Hold deployment if its exact-state check fails. Do not manually clear the freeze, change the attempt or
worker identity, or repeatedly recreate workers to force startup cleanup.

The in-process control update changes a PIA container's **runtime** region,
not its production Compose environment. On container restart the static
`SERVER_REGIONS` baseline returns; the host boot guard must still verify
healthy, distinct effective egresses and a valid worker image before
starting a worker. A failed dynamic update that cannot recover is
quarantined, not masked by the Docker `healthy` flag or a control response.
See [VPN proxy pool](vpn-proxy-pool.md) for live egress and cooldown gates.

### Worker crash dumps

On 2026-10-07 the worker process died from a native general-protection fault
in libc on a .NET thread-pool thread about 18 minutes into scrape `1489`'s
leaderboard fetch (75 exits, `PIA_DEGREE_OF_PARALLELISM` 300,
`FST_WORKER_CPUS` 12.0). It is the only native .NET crash in the host kernel
log since 2026-09-20. Docker restarted the worker, which then held the next
scrape until startup recovery for interrupted frozen acquisitions (#173)
was deployed.

To diagnose a recurrence, the production-owned worker env file
(`pg1-fstworker.env`, worker only) enables the .NET runtime's crash dumps:

| Variable | Value | Effect |
|---|---|---|
| `DOTNET_DbgEnableMiniDump` | `1` | Write a dump on a native crash or unhandled managed exception |
| `DOTNET_DbgMiniDumpType` | `2` | Heap dump: thread stacks plus private read/write memory (about the process size, typically 0.3–5 GB) |
| `DOTNET_DbgMiniDumpName` | `/app/data/crash-dumps/fstworker.%p.%t.dmp` | Host `fst-data/crash-dumps/` on the FST drive (directory mode `0700`); `%p` is the PID and `%t` the Unix time |
| `DOTNET_EnableCrashReport` | `1` | Also write `<dump>.crashreport.json` with managed and native stacks |

The image's `createdump` works under Docker's default seccomp profile and the
host's `ptrace_scope=1` as the `ubuntu` user (verified on a disposable
container from the same image). A dump suspends the dying process only while
it is written; Docker's `on-failure` policy then restarts the worker as
before. Dumps contain process memory, including Epic and database
credentials and tokens: keep them on the FST drive, never attach them to
issues or upload them, read the crash report first, analyze with
`dotnet-dump analyze` on this host, and delete each dump once the crash is
understood. The API role does not set these variables.

### Worker process limit

The worker starts one `curl` process for every Epic request, up to
`PIA_DEGREE_OF_PARALLELISM` (300 in production) at once. Each counts against
the container's cgroup `pids` limit, together with the .NET runtime's threads
(about 290 during a band page fetch). With the old fixed `pids_limit: 512`
the worker reached the limit during most leaderboard fetches. From 2026-10-17
23:02Z to 2026-10-20 15:45Z the kernel refused 1,237 process or thread
creations (`pids.events`).

- `curl` failed to start ("Resource temporarily unavailable"). That left
  scopes incomplete, and the completeness gate refused publication of scrapes
  `1634` (58 scopes) and `1684` (2).
- When the .NET thread pool could not add a thread it threw
  `OutOfMemoryException` from `PortableThreadPool.CreateWorkerThread`, which
  killed the worker mid-fetch in scrapes `1625` and `1642`. The worker's
  memory was not exhausted (the scrape `1642` heap dump was 4.1 GB of 12 GiB).
  The next worker abandoned the interrupted scrape at startup.

The worker's resource anchor now reads
`pids_limit: ${FST_WORKER_PIDS_LIMIT:-2048}` in both repository templates and
in the production overlay `docker-compose.pia-30.yml` (applied at an idle
boundary on 2026-10-20). Concurrency is still bounded by the degree of
parallelism; the limit only keeps process and thread creation from failing.
Raise `FST_WORKER_PIDS_LIMIT` with the degree of parallelism. Check
`pids.peak` and `pids.events` in the worker's cgroup
(`/sys/fs/cgroup/system.slice/docker-<id>.scope/`) after changing either.

### Container log rotation

Docker's daemon on this host sets no log options, so every container's
`json-file` log grows without limit under the Docker data-root
(`/mnt/storage/docker-data`, a shared drive outside the FST drive). By
2026-11-02 the worker's log was 53 GB after 13 days (about 4 GB a day, mostly
per-request debug lines) and `fst-postgres`'s was 33 GB after three weeks
(slow-query plans), with the drive 96% full (73 GB free). The repository
templates now give the worker and PostgreSQL resource anchors a rotated,
compressed `json-file` log:

| Service | Size per file | Files | Override |
|---|---:|---:|---|
| Worker | 512m | 20 | `FST_WORKER_LOG_MAX_SIZE`, `FST_WORKER_LOG_MAX_FILE` |
| PostgreSQL | 256m | 20 | `FST_POSTGRES_LOG_MAX_SIZE`, `FST_POSTGRES_LOG_MAX_FILE` |

Rotated files are compressed, so the worker keeps roughly two days of
`docker logs` history. Log options apply only when a container is created:
recreating it starts a new log and deletes the old one. The production
overlay's worker anchor got the same options at an idle boundary on
2026-11-02. The production `docker-compose.yml` PostgreSQL anchor got them at
the scrape `1915` boundary (2026-11-03 16:50Z). The pre-worker hook ran a
`CHECKPOINT` before recreating `fst-postgres`, which restarts the database.
Per-scrape worker logs that the boundary scripts save under
`fst-data/evidence/` are unaffected.

## Networks and ports

Templates bind API and web ports to localhost. Nginx communicates with
`fstservice` over the Compose network and re-resolves its container DNS name.
The production-like deploy template also joins `festivalweb` to the external
backend network.

Gluetun services expose HTTP proxy/control ports only inside the Compose
network. The worker talks to those service names; the browser and public API do
not.

## Role startup ordering

Only the schema-initializing role applies database releases. Any role that sets
`Scraper__ApiOnly=true`, `Scraper__SkipStartupSchemaInitialization=true`, or
`Scraper__RolloutReadOnlyStartup=true` never runs DDL, so a release that
changes publication-bound surfaces must be applied before those roles start:

1. Stop or hold the old worker before applying a path-manifest release so an
   older binary cannot prepare or commit a candidate after the schema cut.
2. Start the API/schema-initializing role (`fstservice`, which keeps
   `Scraper__SkipStartupSchemaInitialization=false`). Its startup applies the
   schema plan, including the bounded
   `publication-generation-retirement-columns`,
   `publication-generation-foreign-keys` migration, the
   concurrent `publication-generation-retirement-index` migration, the
   `publication-path-artifacts` migration, and the rebinding of retained active
   pointer snapshots to the current path manifest version. Retirement columns
   use a short transaction; the exact partial index uses bounded
   `CREATE INDEX CONCURRENTLY` under a migration advisory lock and repairs an
   invalid interrupted artifact on retry. The foreign-key step additively
   installs a separately named restrictive FK plus a `BEFORE DELETE` guard.
   An old `c35b7f47` service may restore the legacy named FK to CASCADE without
   removing either new invariant. All steps use bounded lock/statement/command
   timeouts and fail startup for retry rather than continuing partially.
3. Confirm that role is healthy on `/readyz`.
4. Start `fstworker`, any API-only role, and any rollout read-only role. With
   `Scraper__UsePublicationPathArtifacts=true` each verifies the current
   publication's path artifact release before signalling ready, including
   before the rollout read-only early return, and fails fast with an explicit
   remediation message if the schema-initializing step has not been applied.

The service role currently enables `UsePublishedScopeSources`. It therefore
does not signal startup readiness until the current publication owns an exact
authoritative source binding, and `/readyz` continues to revalidate that
binding through a one-second keyed cache. Apply the schema and allow a
publication produced by the binding-hash-aware worker before starting that
role. A legacy or partial current mapping is intentionally unhealthy rather
than silently served; a role that deliberately retains the old read path may
keep `UsePublishedScopeSources=false` during a coordinated rolling transition.

The service deployment must provide `MIDI_ENCRYPTION_KEY` as a valid 32- or
64-character hexadecimal AES key while automatic path generation is enabled.
Startup option validation fails before readiness when the key is missing or
malformed. If an operator explicitly enables optional worker scrape-pass
staging instead, that mode has the same key requirement and is mutually
exclusive with service-owned automatic generation. The normal worker role
needs no CHOpt key because both automatic modes are disabled.

Every publication commit also revalidates the candidate path manifest version,
row count, canonical hash, and cache ownership. A stale deferred candidate or a
candidate with staged paths but an inherited songs cache fails before pointer
movement.

The stored-rank `compose.true.yml` and `compose.false.yml` read-only overlays
are post-schema canaries, not schema bootstrap configurations. After any image
or publication-manifest release, apply their sibling `compose.recovery.yml`
first and wait for `fstservice` readiness; only then apply the read-only true or
false overlay. If the release gate rejects a canary, return to the recovery
overlay rather than weakening the gate.

See
[Publication path artifact snapshots](../database/PublicationPathArtifactSnapshots.md)
for the exact readiness conditions and the path-generation role flags.

## Deployment safety

Before a broad deploy or maintenance action, follow
[`live-safety.md`](live-safety.md). Preserve role-specific feature flags,
publication state, PostgreSQL identity/volumes, and the production overlay
order. Candidate throughput profiles remain run-once-only; continuous startup
uses the approved baseline profile and does not authorize candidate
`1600/64/8`.

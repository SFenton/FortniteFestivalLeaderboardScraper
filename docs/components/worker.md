---
status: canonical
owner: worker
last_verified: 2026-12-10
last_verified_commit: 3fa637f5
sources:
  - FSTService/Persistence/MetaDatabase.FrozenAcquisitionAbandonment.cs
  - FSTService/Persistence/MetaDatabase.StartupFrozenAcquisitionRecovery.cs
  - FSTService/Scraping/Capture/
  - FSTService/Scraping/LeaderboardEntryIdentity.cs
  - FSTService/Scraping/LeaderboardPaginationPlanner.cs
  - FSTService/Scraping/Replay/CaptureEntryContracts.cs
  - FSTService/Scraping/Replay/CapturePackageModels.cs
  - FSTService/Scraping/Replay/CapturePackageContract.cs
  - FSTService/Scraping/Replay/CapturePackageJsonLines.cs
  - FSTService/Scraping/Replay/CapturePackageWriter.cs
  - FSTService/Scraping/Replay/CapturePackageReader.cs
  - FSTService.Tests/Unit/CaptureOnlyModeTests.cs
  - FSTService/ScraperWorker.cs
  - FSTService/Persistence/SnapshotRetentionSchemaCommand.cs
  - FSTService/SnapshotGenerationRetentionSafePointQueue.cs
  - FSTService/Scraping/ScrapePassPathIngestion.cs
  - FSTService/SongCatalogRefreshWorker.cs
  - FSTService/AutomaticPathGenerationWorker.cs
  - FSTService/Scraping/ItemShopService.cs
  - FSTService/StartupInitializer.cs
  - FSTService/ScrapePhase.cs
  - FSTService/Scraping/ScrapeOrchestrator.cs
  - FSTService/Scraping/PostScrapeOrchestrator.cs
  - FSTService/Api/NotificationService.cs
  - FSTService/Scraping/GlobalLeaderboardScraper.cs
  - FSTService/Scraping/ResilientHttpExecutor.cs
  - FSTService/Scraping/PiaRegionRotator.cs
  - FSTService/Scraping/ScrapeOrchestrator.cs
  - FSTService/Scraping/RegistrationBackfillWorker.cs
  - FSTService/Scraping/BackfillOrchestrator.cs
  - FSTService/Scraping/RegistrationMutationCoordinator.cs
  - FSTService/Scraping/RankingsCalculator.cs
  - FSTService/Scraping/RankingDataLoader.cs
  - FSTService/Scraping/CompositeRankingBuilder.cs
  - FSTService/Scraping/ComboLeaderboardBuilder.cs
  - FSTService.Tests/Unit/CompositeRankingBuilderTests.cs
  - FSTService.Tests/Unit/GlobalLeaderboardScraperTests.cs
  - FSTService.Tests/Unit/LeaderboardStagingTests.cs
  - FSTService.Tests/Unit/RankingsCalculatorTests.cs
  - FSTService/Scraping/PhaseProgressCatalog.cs
  - FSTService/Scraping/DurablePhaseProgressSink.cs
  - FSTService/Scraping/RivalsCalculator.cs
  - FSTService/Scraping/RivalsOrchestrator.cs
  - FSTService.Tests/Unit/LeaderboardRivalsCalculatorTests.cs
  - FSTService.Tests/Unit/PostScrapeOrchestratorTests.cs
  - FSTService.Tests/Unit/DurablePhaseProgressSinkTests.cs
  - FSTService/Scraping/MaxScoreMaintenanceDerivedStateService.cs
  - FSTService/Scraping/LeaderboardRivalsCalculator.cs
  - FSTService/Persistence/InstrumentDatabase.cs
  - FSTService/Persistence/MaxScoreMaintenanceModels.cs
  - FSTService/Scraping/PlayerStatsTierRebuilder.cs
  - FSTService/Persistence/MaxScoreMaintenanceArtifactValidator.cs
  - FSTService/Persistence/MaxScoreMaintenanceCacheEntryEvidenceStore.cs
  - FSTService/Persistence/GlobalLeaderboardPersistence.cs
  - FSTService/Persistence/PublishedSoloScopeSql.cs
  - FSTService/Scraping/ScrapeTimePrecomputer.cs
  - FSTService/Persistence/SongCatalogSnapshot.cs
  - FSTService/Api/PublicationApiResponseCachePolicy.cs
  - FSTService/Persistence/MetaDatabase.cs
  - FSTService/Persistence/ScrapeAcquisitionCheckpointSchema.cs
  - FSTService/Persistence/DatabaseInitializer.cs
  - FSTService/Persistence/BandCurrentProjectionBuilder.cs
  - FSTService/Scraping/Replay/
  - FSTService/Program.cs
  - FSTService/HostedWorkerMode.cs
  - FSTService/Persistence/Maintenance/DatabaseRetentionMaintenanceService.cs
  - FSTService/Persistence/Maintenance/ServiceMaintenanceLock.cs
  - FSTService/Persistence/Maintenance/SnapshotGenerationRetentionPlanner.cs
  - FSTService/Persistence/Maintenance/SnapshotGenerationRetentionPlanner.Offline.cs
  - FSTService/Persistence/Maintenance/SnapshotGenerationRetentionWorkerConfiguration.cs
  - docs/database/SnapshotGenerationOfflineRetentionReport.md
  - FSTService/Persistence/Maintenance/SnapshotGenerationRetentionPlanner.Reads.cs
  - FSTService/Persistence/Maintenance/SnapshotGenerationRetentionOracle.cs
  - FSTService/Persistence/Maintenance/SnapshotGenerationDropSchema.cs
  - FSTService.Tests/Unit/SnapshotGenerationRetentionPlannerTests.cs
  - FSTService.Tests/Unit/SnapshotGenerationRetentionSafePointQueueTests.cs
  - FSTService.Tests/Unit/ScraperWorkerStatefulTests.cs
  - deploy/config/fstworker-role.env
  - tools/fst-worker-compose-guard.sh
  - tools/fst-worker-no-progress-watchdog.mjs
  - tools/postgres-pro-bass-snapshot-rewrite.py
update_triggers:
  - Worker registration, phase selection, scrape sequencing, background coordination, recovery, or publication changes.
---

# Worker

The full worker is the mutation owner for scheduled leaderboard collection and
derived publication. Production runs it from the FSTService image as a separate
`fstworker` container.

## Hosted services

Full-worker mode registers:

- startup initialization and readiness;
- worker heartbeat/status;
- `ScraperWorker`;
- registration backfill when allowed by the run mode;
- band-rank-history background work.

API/frontend modes register only the background services appropriate to those
roles. Registration-sync mode omits scheduled scrape and band-history work.

Registration backfill polls for queued accounts and history reconstruction
every 30 seconds outside scrapes. Each `HistoryReconstructor` instance reuses
its last season-window discovery for the same caller for 30 minutes instead of
calling the Epic events API on every poll; season rollovers still appear within
that interval, and post-scrape first-seen-season discovery keeps its
synthetic-season backstop.
The production worker role also sets
`Scraper__EnableItemShopRefresh=false`: startup loads persisted Item Shop state
for local consumers without provider HTTP, notification reconciliation, or
shop timers. The API service is the sole supported Item Shop refresh owner.

## Production startup

The production startup contract has the boot orchestrator start the database,
API/web roles, and effective proxies without starting `fstworker`. Docker can
otherwise leave a worker Created forever when a `service_healthy` dependency
misses boot; its restart policy does not apply to a container that never
started.

Repository Compose templates put `fstworker` in the `worker` profile, so bare
Compose startup cannot include it. The continuous policy is
`restart: on-failure:5`: Docker may retry a nonzero process exit up to five
times while the daemon remains running, but daemon/host restart does not start
the worker. The guarded host startup path owns that transition. Run-once
merges retain `restart: no`.

The host then runs `tools/fst-worker-compose-guard.sh --recover-start`. That
action validates the continuous baseline and exact effective arrays, requires
the worker profile and restart policy, and then chooses one of two safe boot
paths under the same nonblocking worker-mutation lock. Idle and unfrozen state
or terminal failed and unfrozen state keeps the existing bounded
effective-proxy recovery, runtime qualification, and continuous `fstworker`
recreate with `--no-deps`. A stopped/absent worker plus
an `updating` or `stalled` exact current scrape, frozen reads with
`freezeReason=post-process`, a different published scrape, and a stale/offline
prior worker heartbeat instead enters active-candidate recovery: the guard
loads the candidate's durable PostgreSQL resume state, validates the exact
acquisition checkpoint and canonical solo scope contract, runs the existing
`scrape-resume` run-once profile, waits for publication and unfreeze
convergence, and only then recreates the continuous worker. The guard
explicitly supplies `--profile worker` both when resolving merged config and
when targeting worker starts. Success additionally requires a healthy
continuous worker container and a new fresh heartbeat through
`/api/service-info`.

The in-worker Gluetun recycler remains responsible for tunnel failures after
startup; it is not the boot healer. Opt-in worker-only PIA egress refreshes
are instead triggered by HTTP 429s on one exit (or an optional request
budget). They hold that exit out, briefly drain in-flight requests, retain any
explicit `Retry-After`, bound concurrent refreshes, and require a healthy real
proxy egress that differs from the previous egress, every other exit's known
egress, and recently rate-limited egresses before reusing that exit. Reports
from the pre-refresh tunnel are ignored. With refresh enabled, tunnel-level
transport failures also reconnect through the control API before falling back
to a container restart. Failed candidates are restored to the prior or static
region; an exit that cannot recover is quarantined. This does not allocate a new scrape, mutate working
publication data, or authorize a worker deployment while an active candidate
is frozen. Recovery failure keeps or returns the
worker to a stopped state only if work remains idle and public reads remain
unfrozen. Once work or a freeze begins, the guard leaves the worker running and
directs the operator to the no-progress watchdog instead of risking a stranded
candidate. PostgreSQL, API, and web roles are never restarted. Candidate
profiles are run-once-only and are not continuous startup authorization.

An interrupted candidate with complete manifests and zero writer/critical
failures uses the guard data profile `scrape-resume`. The profile authorizes
only `SoloRankings` run-once recovery, requires a positive
`Scraper:ResumeScrapeId`, explicit full-worker hosting
(`Scraper:ApiOnly=false`, `Scraper:DisableScraperWorker=false`,
`Scraper:RegistrationSyncWorkerOnly=false`), `Scraper:RunOnce=true`, all nine
canonical `Scraper:Query*` solo flags enabled, the publication correctness and
snapshot-reuse gates, and
`Scraper:RivalsMaxDegreeOfParallelism=2`. The four acquisition totals and Epic
page-count signal are not operator inputs: the worker loads them from the
exact scrape's atomic PostgreSQL acquisition
checkpoint. It rejects normal scrape phases, a missing/partial/invalid
checkpoint, a band-only or reduced-solo acquisition, a count/fingerprint
mismatch in the requested scrape's complete all-time solo manifests, a
manifest song outside the exact publication catalog, a different account cap,
logical-version or stored-rank candidates, and retention rewriting. Band
manifests are excluded from the resume-scope comparison. The worker then
validates the scrape ID against durable state, reloads the candidate's immutable
song catalog, skips network/writer phases, reruns the solo-leaderboards chain
with the persisted metrics, and retains the existing freeze until publication
or durable failure isolation. Normal terminal completion never manufactures a
missing acquisition checkpoint; legacy completed rows therefore remain
non-resumable. The host guard reads this state with the explicit `fst` role and
`fstservice` database, accepts the legacy schema-1 catalog array and the
schema-2 `{ "songs": [...] }` envelope, and permits the exact run-once worker
to remain present during post-start convergence checks. The recovery-only
Compose snapshot is derived from the already validated continuous snapshot:
the guard pins its exact image and forces `restart: no`, the durable scrape ID,
`SoloRankings`, full-worker hosting, all canonical solo queries, and the
publication/snapshot safety gates. Mutable run-once overlay defaults therefore
cannot redirect active recovery.

Acquisition persistence also records exact per-pass HTTP wire telemetry without
changing publication or API contracts. Logical requests remain separate from
physical sends; the checkpoint stores total sends, CDN probe sends and
successes, retryable-status retries, transport errors, and CDN blocks. The
executor owns these counters, including fallback/probe sends, and successful
acquisition persists the snapshot atomically with the checkpoint.
CDN-block counts are physical-response classifications, including foreground,
fallback, and probe responses; they are not merely foreground recovery events.
Failure/isolation cleanup persists only counters observed before the terminal
error, leaving unavailable legacy or incomplete evidence null.
The standard PostgreSQL scrape evidence pack exports and summarizes the same
durable counters, including whether all six values are available.
The `wire-send-telemetry` run-once admission profile pairs the exact
`candidate-800-32-4` network with the same safe worker defaults and refuses
live checks/recreates unless all six telemetry columns and both validated
database constraints are present; config-only validation remains database-free.
Production scrape `1405` accepted the profile and persistence path:
`6,507` expected solo scopes and `8,676/8,676` manifests completed, all six
wire counters were durable at the acquisition boundary, publication `310`
completed with notifications and unfreeze, and the run-once worker exited `0`.

The in-worker `ValidateResumeScrape` admission now also rejects any reduced
canonical solo query scope before post-processing starts: every
`Scraper:Query*` flag backing
`GlobalLeaderboardScraper.AllInstruments` must remain enabled so resume
post-processing cannot silently diverge from the exact acquisition checkpoint.
Before a full run-once guard check or recreate, the live preflight also
requires the worker container stopped, `currentUpdate.status` equal to
`updating` or `stalled`, the exact configured resume scrape ID, public reads
still frozen, freeze reason exactly `post-process`, and a different currently
published scrape ID. A gracefully stopped interrupted worker normally reports
`stalled`; both states are resume-eligible only for the same exact candidate.
`--recover-start` applies the same durable-candidate gate automatically during
boot before it mutates proxies or worker state. Legacy rows without the atomic
acquisition checkpoint, including scrape `1399`, are intentionally refused and
remain frozen until an operator uses the explicit active-candidate failure-
isolation path or another reviewed recovery path. In the normal
`post-process` freeze, `public_reads_frozen_scrape_id` names the preserved
published scrape; the candidate is bound separately by
`working_publication_id` and must differ from that published baseline.
Failure isolation is not terminal until the same fenced transaction also
interrupts the candidate's running phase attempts, moves the prior current
worker operation to failed history, clears it, and persists scraper status
`offline`.
An acquisition failure before the atomic checkpoint commits is separately
eligible only after the worker is offline and reads are already unfrozen. The
service-owned check requires a durable failed `scrape.leaderboards` attempt,
no acquisition checkpoint, no running attempt or current worker operation,
and exact ownership of the noncurrent working publication. Execute mode fails
that candidate and publication and releases the working pointer without
inventing metrics; a valid checkpoint rejects isolation and must use guarded
resume instead.
Starting a durable phase attempt takes a shared row lock on its scrape and
requires that scrape to remain `running`. A terminal failure update therefore
either waits for and interrupts an already-starting attempt, or commits first
and makes later attempt creation fail.

During ordinary acquisition, an eligible checkpoint persistence exception
first invokes durable failed-candidate isolation with failure phase
`acquisition_checkpoint`, then rethrows the original exception so the worker
records the failed acquisition operation and skips post-processing. Lifecycle
cleanup unfreezes reads only after the candidate and its working publication
have been durably failed. If that isolation also throws, the worker preserves
both errors, enters the isolation-pending state, and retains the public-read
freeze instead of exposing the failed candidate.

Resume and ordinary scrape contexts both carry the immutable song catalog
selected for their publication. Cleanup precompute must serialize canonical
`/api/songs` from that explicit collection; it cannot fall back to the
service's newer singleton live catalog. A supplied empty catalog fails before
cache staging.

Cleanup precompute loads each `(song, instrument)` threshold band (scores
within ±5% of the chart maximum) once, for leeway metadata, and reuses those
exact arrays as the player band-scores cache. Both previously ran the same
query over the same scopes with no score writes in between; scrape `1456`
spent 168.7 seconds on the duplicate load (3,482,397 scores, 5,848 pairs).

## Continuous loop

After schema readiness, the full worker publishes its actual report-only
configuration, service-assembly SHA-256, and canonical-cycle lookup protocol
in an immutable instance-bound receipt. Publication is bounded to five
seconds; failure logs a warning and leaves the separate offline reporter
unauthorized, rather than granting it permission or indefinitely delaying
startup. A disabled deployment publishes disabled configuration. API-only
serving does not publish worker authority.

After startup the worker:

1. resumes deferred publication;
2. ensures notification recovery is complete;
3. authenticates with Epic;
4. runs a scrape pass;
5. retries deferred publication/recovery;
6. queues keyed generation-retention safe points for new or startup-recovered
   publications without replacing an earlier item;
7. in run-once mode, drains registration work and the enabled report-only FIFO
   before exit;
8. in continuous mode, sleeps for `ScrapeInterval`, then reads one bounded
   aggregate registration-drain snapshot before the next scrape allocation.
   Runnable work wakes the registration worker and receives up to 30 seconds
   of adaptive polling without background cancellation. A still-runnable drain
   keeps the FIFO and yields to the scheduled scrape. Once durable registration
   work is complete, background work is paused/quiesced once and the FIFO is
   planned. Retryable planner results and unexpected invocation failures remain
   queued until a terminal persisted cycle exists. Missing/error/unknown
   non-runnable backfill state and malformed terminal notification state
   persist a blocked cycle instead, allowing later queued publications to
   advance while every child remains fail-closed.

Background registration and band work is paused and drained at scrape
boundaries so it cannot race publication-critical work. Global offline sync,
registered-subject builds and shared offline blob GC participate in the same
background-quiescence fence; an active operation must exit before retention
can observe quiescence. Global offline rebuild signals coalesce into one
pending request while a build is running or publication is frozen.

An external maintenance owner must not infer a stop boundary from retention
cycle persistence: continuous-mode draining immediately precedes the next
pass, whose freeze occurs before its blocking allocation lock. The separate
[offline report tool](../database/SnapshotGenerationOfflineRetentionReport.md)
instead permits a previously verified idle stop followed by a genuine current
observation. It starts no worker, performs no notifications, and leaves this
worker's broadcast/quiescence admission unchanged. Its transaction is not a
durable worker-start fence; the operator still owns stopped-container proof and
restart exclusion.

Worker and offline callers resolve one canonical cycle per scrape/publication,
with kind retained only as provenance. At the external idle stop, first apply
the dedicated `--initialize-snapshot-retention-schema-only` command and verify
non-retention parity, then recreate the candidate service and guard-start the
compatible worker. The command runs no hosted worker and cannot manufacture
its receipt. Keep the already applied additive schema; the general initializer
is not the retention deployment boundary. Deploy the canonical-aware worker before
allowing offline reports. After an offline cycle exists, do not roll the
mutation worker back to the old kind-scoped lookup: schema uniqueness prevents
duplication but the old client cannot interpret the cross-kind conflict.

At a new scrape boundary, obsolete staging rows and deep-scrape work are
removed, but an older `running` scrape and its allocated publication generation
are transitioned to durable `failed` provenance with
`abandoned_staging_cleanup`; they are not deleted. Named/frozen publication
state is excluded from this transition.

The public service independently polls the Spark Tracks catalog on the
boundary-aligned `Scraper:SongSyncInterval` (five minutes by default). It
persists successful exact provider snapshots to `live_song_catalog` and
`songs`, refreshes the live songs cache, and broadcasts `songs_changed`.
Additions and metadata changes non-blockingly wake the service-owned automatic
path worker. The poller never publishes leaderboard data. New/changed catalog
entries become part of the worker's publication snapshot only when a later
scrape allocation captures them.

The pre-scrape notification gate treats an exact published-scrape marker with
all required notification surfaces already complete as terminal during a
freeze only in explicit run-once resume mode: positive `ResumeScrapeId`, a
different published scrape, and the exact `SoloRankings` resume phase set.
Pending, failed, mismatched, or ordinary-worker notification recovery remains
blocked while frozen. This lets a resume-eligible candidate continue without
weakening candidate isolation.

Registration-sync work also observes the durable max-score maintenance freeze.
The worker reports a pause before invoking a writer, and each backfill/history
orchestrator entry acquires the shared session advisory mutation gate before
its first account/seasonal lookup or persistence mutation. Registered-user
refresh, registered-band discovery/processing, and stale registration pruning
use the same gate. Immediately after acquisition it invalidates path-maxima
state and synchronously refreshes the singleton scraper's song/instrument
support. Gate holders and cancellable waiters use isolated unpooled,
non-multiplexed PostgreSQL sessions, leaving the normal service pool available
for the guarded work itself. The gate holds no transaction, so long
Epic/history waits cannot be expired by
`idle_in_transaction_session_timeout`. Before each guarded mutation the
worker verifies the owning backend/session token; database triggers fence
registration, leaderboard entry/population, and score-history writes if a lost
shared backend allows exclusive maintenance to claim its durable owner token.
This covers registration-only hosting, including the interval before a
publication monitor observes a same-publication release. Exclusive maintenance
admission waits for active holders, blocks later holders, and remains
fail-closed across cancellation/resume. During normal exclusive-lease disposal,
a queued shared holder may briefly acquire the advisory lock before the live
owner clears its durable token; it releases and retries that owner-active
handoff rather than surfacing a false maintenance rejection. A bounded
try-acquire or orphaned durable token still fails immediately. Ordinary scrape
freezes continue to use the existing background-work boundary rather than this
max-score-only rejection.

Optimal-path generation is a separate coordinated workload owned by
`fstservice`, not the full worker. The worker role sets
`EnableAutomaticPathGeneration=false` and
`EnableScrapePassPathGeneration=false`. Phase A remains enabled: each
`StartScrapeRun` captures `publication_path_artifacts` from live state for the
working publication, and those immutable rows remain the path/max-score source
for worker scrapes, ranking/statistics work, and publication-bound consumers.
Admin regeneration is allowed with Phase A snapshots and is blocked only by an
enabled scrape-pass staging mode or a working publication that has pending
staged promotions. See [Path generation](path-generation.md).

New generations also record chart-derived double-bass support from the
original decrypted plastic-drum MIDI, without additional CHOpt runs. This
metadata follows the immutable generation through staged publication and is
exposed on songs. Existing generations can be classified through the file-only
metadata backfill without rebuilding CHOpt outputs or changing scores. Adding
the filter does not schedule a catalog migration.

An explicit operator-only frozen-acquisition abandonment command handles a
stopped worker whose acquisition phase and freeze were not terminalized.
It requires exact publication/worker/phase pins and quiescence under the
publication fence, preserving published history and all candidate artifacts.
It is separate from normal interrupted-acquisition normalization and does not
start hosted workers. See [CLI reference](../reference/cli.md#frozen-acquisition-abandonment).

On startup, and before each scrape pass, the full worker's notification gate
runs in this order: deferred publication retry and isolation checks, then
in-process recovery of an interrupted frozen acquisition, then pending
improvement-notification recovery. The recovery step fails and isolates a
candidate left `running` by a previous, stopped worker instance (or releases a
freeze left before candidate allocation) under the same quiescence and
publication-fence gates, recording failure phase
`startup_acquisition_abandoned`. Without it a restart mid-acquisition kept
reads frozen and notification recovery blocked forever. See
[Startup recovery in the full worker](../reference/cli.md#startup-recovery-in-the-full-worker).

Scrape allocation additionally captures the publication-bound path artifact
snapshot for the new working publication, and publication preparation re-emits
that binding. The optional Phase B mode, when explicitly enabled, stages
generations for pending catalog songs into that candidate snapshot between
allocation and the publication read scope, bounded by
`Scraper:ScrapePassPathGenerationMaxSongs` and
`Scraper:ScrapePassPathGenerationTimeout`; staged rows are promoted by a
compare-and-swap inside publication commit. Production disables this optional
mode because `fstservice` owns live automatic promotion. The worker still sets
`UsePublicationPathArtifacts=true`, so the deployed Phase A snapshot is always
captured even though no worker-stage generation occurs. Because the worker keeps
`SkipStartupSchemaInitialization=true` and never runs DDL, pre-pool startup
verifies current/working path bindings before any mutation hosted service is
constructed. Invalid/missing/unready bindings select sticky read-only serving:
no scraper, heartbeat, durable progress bridge, registration/band-history
worker, provider sync or publication recovery runs. Previous invalid bindings
warn without blocking a valid current/working state. Require
`startup.mutationReady=true` for worker admission; degraded HTTP 200 is only
read availability and requires correction plus a fresh guarded restart.
When optional Phase B is enabled, staging is best-effort: subsystem failures
are contained and logged, partial progress from a timed-out batch is kept, and
blocked or repeatedly failing songs are durably deferred. Production instead
runs the service-owned generator, whose live generation and maintenance code
paths keep reading live `songs` rows. See
[Publication path artifact snapshots](../database/PublicationPathArtifactSnapshots.md).

Max-score correction is a separate CLI-only one-shot mode. It registers no
hosted scraper/background services and requires the real `fstworker` offline.
Discovery and promotion stages share the path-generation admission lock
without promoting; only the second produces a plan/apply-eligible manifest.
Plan/apply reject plastic-drums v3, revalidate current rollback and staged
artifact trees/hashes, then take the exclusive mutation gate before the
path-generation and global publication locks. Apply establishes or revalidates
the freeze before taking
solo overlay/entry, score-history, band-member-stat, and
leaderboard-population share locks in fixed order, then rechecks that the
worker remains offline around each mutable phase. Maintenance ranking mode
suppresses `WorkerStatusPublisher`, bypasses the mutable current projection,
resolves the exact published snapshot/empty source plus supplemental overlay,
and holds that strict no-active/no-legacy context through cache staging and
final validation. It snapshots publication-bound population once and passes
it to rankings, player stats, cache construction, and validation rather than
reading mutable `leaderboard_population`. It rebuilds changed solo instruments
by replacing the exact frozen, zero-inclusive `song_stats` scope and affected
ranking partitions, then rebuilds aggregate dependencies. Affected accounts'
player-stat tier rows are replaced as a complete set while unrelated accounts
remain untouched; maintenance cache serialization filters tiers to `Overall`
plus frozen publication instruments. It recalculates
target-song band validity, refreshes affected band current-projection scopes,
rebuilds dependent band rankings, and explicitly skips
solo/composite/band rank-history snapshots.
Blank affected account IDs are excluded consistently after maintenance proves
that they have no score-history, registration, or account-cache identity; this
does not version or alter plan-digest v6 inputs. Leaderboard rivals rebuild
only manifest-changed instruments. Each changed instrument uses one
authoritative profile batch for registered users plus deduplicated ranking
neighbors, retains all five methods/directions/top-200 semantics, and persists
each user/instrument atomically without touching unrelated rival state.
Before any post-freeze mutation and again on resume, maintenance reloads each
mapped raw highest score, highest score eligible at or below
`floor(newMaximum × 21 / 20)`, and above-cutoff row count, then reconstructs
the approved plan-digest v6 evidence. The CHOpt maximum remains the ratio
denominator; the exact `21 / 20` threshold is the separate 105% ranking
eligibility cutoff. Raw rows above it are reported as ranking-invalid outliers
and do not block compatibility. Stage requests and manifests reject every
target maximum above `2,045,222,521`, as do actual current/staged path and
report validation. Unrelated frozen-catalog maxima use a saturated
`int.MaxValue` threshold, which is equivalent for PostgreSQL `INTEGER` scores
and keeps evidence parameters representable without admitting the value as a
maintenance target. A missing source, invalid maximum/cutoff, eligible score
above its cutoff, or any raw/eligible/count drift keeps the workflow frozen
and resumable.
See the
[max-score correction runbook](../database/MaxScoreCorrectionMaintenanceRunbook.md).
The rollback action is the same strict one-shot boundary: it registers no
hosted initializer, scraper, catalog refresh, registration, publication
monitor, or Docker worker and performs no provider traffic. Dry-run performs exact read-only
admission. Execution restores paths in one atomic checkpoint, then resumes
complete rollback-derived/notification/cache phases until terminal
`rolled_back`; apply/resume cannot continue after rollback starts. Every
failure leaves the worker offline and public reads frozen.
Every max-score database mutation and checkpoint commits through a bounded
source-locked transaction on the live unpooled advisory-lock session; ordinary
pooled connections are read-only for that workflow. Rollback keeps the
registration/path locks and durable gate but yields the global publication
lock between transactions, reacquiring it transactionally only at commit so
cached API reads do not queue behind long reconciliation. The final cache swap,
completed checkpoint, and unfreeze use one such transaction while the durable
gate remains set. That transaction keeps a `5s` lock timeout, uses the
configured maintenance statement timeout only for final immutable cache
validation, and restores the `120s` bounded mutation timeout before the cache
swap, checkpoint, verification, and unfreeze. Any failure rolls the
transaction back. Disposal releases all advisory locks before clearing the
gate, so backend loss during handoff leaves mutations fail-closed and requires
a new validated lease to finish release.

The worker's scrape, pruning, ranking, and statistics paths consume distinct
CHOpt maxima for all eight generated instruments, including separate Pro Drums
and Pro Drums + Cymbals thresholds.

Solo scrape admission treats an omitted per-instrument provider difficulty as
unknown rather than unsupported, because Epic can expose a real leaderboard
without the matching difficulty property. A present provider property must
still contain a charted difficulty, so explicit sentinels such as Pro Vocals
`bd=99` remain excluded. Current promoted `path_expected_instruments`
independently supplement provider support only when the immutable generation
is complete, non-pending, and bound to the same song/catalog timestamp.

Normal ranking denominators use a deduplicated union over the exact current
catalog: provider-admitted songs, matching promoted path instruments, and
songs with positive population for that exact song/instrument. Population
outside the current catalog cannot enlarge the denominator. Positive
current-catalog population can retain a denominator scope even when a present
provider sentinel currently blocks refresh, because persisted ranking inputs
can still own that scope.

Ranking materialization includes only current-catalog song IDs; retained
leaderboard and `song_stats` rows for removed songs remain historical source
data but do not contribute to current songs played, Full Combos, scores, or
rates. After a partition is successfully rebuilt, the already-required summary
load rejects mixed denominators, counts above the denominator, and non-finite
or out-of-range coverage/FC rates before aggregate rankings or publication can
continue. Instruments deliberately skipped because their selected denominator
is zero retain the prior warn-and-skip behavior and are not treated as a new
ranking generation.
Promotion refreshes the singleton scraper's cached path support before derived
work. Same-publication freeze release invalidates that cache in monitoring
roles. Newly usable path-backed pairs also clear only prior negative backfill
checks and matching successful-empty history checkpoints, return affected
history status to `pending`, and requeue only affected accounts. Unrelated
pairs remain resumable, so a previous unsupported/null all-time or seasonal
lookup cannot suppress Lead or Pro Lead indefinitely.

## Two phase views

The pipeline has two useful abstractions:

- **Orchestration lifecycle:** authentication, exact catalog selection,
  leaderboard network/writer work, enrichment, registered-user refresh,
  rankings/rivals/statistics/precomputation, publication, and cleanup.
- **Selectable launch phases:** eight ordered solo flags and three band flags in
  `ScrapePhase`.

`ScrapePhaseResolver` expands `--solo-scrape`, `--solo-leaderboards`, and
`--band-scrape`, and fills intermediate solo phases. Selective flags affect the
first launch pass only; later scheduled cycles use the full pipeline.
`--band-post-scrape` is the supported direct legacy `BandScrapePhase` mode.
Normal full and `--band-scrape` passes already fetch band data through
`BandScrape` and therefore do not launch the legacy fetcher.

## Post-scrape timing

Terminal phase names and publication criticality remain recorded through
`scrape_phase_outcomes`. Only explicitly best-effort phases may record
`status=skipped`, with the reason in durable progress. Pressure-gated history
cleanup, notification gating, and service-level retention use that contract.
Solo and composite rank-history retention is not pressure-gated: it deletes
only once per UTC day per table (see
[data storage: rank-history retention](../architecture/data-storage.md#rank-history-retention)).
Neither is `Cleanup.BandRankHistoryRetention` in the `CompactDaily` band
history mode, where it writes the day's compact partition and drops expired
ones (see
[data storage: band rank history](../architecture/data-storage.md#band-rank-history)).
Publication-critical phases may never be skipped: snapshot-only legacy rank
recompute completes its critical contract without running the legacy update,
and any persisted critical `skipped` row is invalid and blocks resume or
publication regardless of the critical-failure rollout switch.

PostgreSQL has no per-wrapper cache warm or manual checkpoint implementation.
The worker no longer schedules those retired calls at startup, after network
writes, or during finalization.

Scheduled player-rivals work uses a shared score preload before account
neighborhood scans. The worker loads all target accounts once per instrument,
sequentially across instruments, and reuses those score lists for eligibility,
combo totals, rival computation, and selection-state persistence. This removes
the former per-account counting pass and its duplicate current-score reads.
`Scraper:RivalsMaxDegreeOfParallelism` then bounds concurrent account
neighborhood/fingerprint work; it defaults to `2` and is part of the durable
phase configuration identity. Progress reports
`preloading_rivals_scores` before `per_song_rivals`, then advances exact
account completion against the final target-account denominator. Direct
single-user and backfill recomputation remain on-demand and do not allocate a
global preload.

Each scheduled pass first re-queues completed rows from an older rivals
algorithm, and zero-rival completions only when the account's current
projection rows can now produce rivals: at least
`RivalsCalculator.MinUserSongsPerInstrument` (10) songs on one instrument or
across the Pro Drums family. Accounts that still lack songs stay complete, so a
pass with no pending, dirty, or newly eligible accounts skips the shared
preload entirely. Before this gate, seven data-less registered accounts were
re-queued every scrape, which forced a roughly five-minute preload in scrapes
`1453`–`1456`. Score changes still reach every account through the
dirty-rivals path.

Rival song counts and neighborhoods use the solo current projection only for
scopes that are ready for their active source. With legacy worker readers the
projection is otherwise refreshed only in publication cleanup, so songs with a
new snapshot fall back to per-song live-plus-snapshot ranking during Rivals.
`Scraper:PrepareSoloCurrentProjectionBeforeRivals` (default `false`) runs the
existing `PrepareSoloCurrentProjectionForDerived` phase as a best-effort stale
refresh before Rivals and player stats; publication cleanup still revalidates
and refreshes. During the public-read freeze, legacy readers still match
projection scopes against the published scrape, so that refresh alone leaves
the preload and most neighborhoods on the fallback.
`Scraper:UseValidatedSoloProjectionForLegacyDerivedReaders` (default `false`)
revalidates after the refresh and, when no stale or orphaned scope remains,
lets Rivals, LeaderboardRivals, and PlayerStatsTiers match ready scopes against
the active snapshot; it is cleared before snapshot activation. See
[configuration](../reference/configuration.md#player-rivals).
`Scraper:UseValidatedSoloProjectionForLegacyPrecompute` (default `false`)
applies the same rule to `Cleanup.PrecomputeAll`: after publication cleanup's
projection refresh succeeds and no stale or orphaned scope remains, precompute's
current-state readers (leeway metadata, player profiles) match ready scopes
against the active snapshot until precompute ends. The match is scoped to
precompute's own async flow, so other worker operations keep published-scrape
matching. Readiness compares only snapshot identities, so overlay rows and
snapshot-state pointers are fingerprinted before and after; if a concurrent
write (for example registration backfill) changed them, precompute reruns with
the default matching. Without it, every scope
whose active snapshot is not the published scrape re-resolves snapshot and
overlay rows for the active snapshot, which is what the projection already
holds; that resolution dominated precompute database time in scrape `1457`.

When precompute runs its phases sequentially (the default,
`Scraper:RunPrecomputePhasesInParallel=false`), it logs one
`[Precompute.Phase] phase=<name> elapsed_ms=<ms>` line per
phase: `players`, `leaderboard_all`, `song_band_leaderboards`,
`player_sub_resources`, `rankings_pages`, `neighborhoods`, and `first_seen`.
Leeway metadata is logged separately before them.

A production-shaped PostgreSQL 17 A/B rejected adding an explicit target-song
array predicate to the compatibility current-state query. Exact row/hash
parity passed, but dense 50-, 379-, and 707-song cases regressed by
`1.1%`, `3.8%`, and `1.4%`; PostgreSQL already pushed the final predicate into
equivalent snapshot work.

Scheduled leaderboard rivals instead process one instrument at a time and
split registered users into bounded account batches. Each batch loads the
instrument rankings plus deduplicated registered-user and neighbor profiles
once, computes all five ranking methods in memory, and persists each
user/instrument through the existing atomic replacement policy.
`Scraper:LeaderboardRivalsMaxDegreeOfParallelism` retains its public name but
now controls account batch size and defaults to `4`. Direct single-user
computation and max-score maintenance retain their existing paths.

The plan-v2 parent remains account-based for compatibility. The named
`leaderboard_rivals_account_instruments` subphase exposes exact
`account_instruments` progress; 11 users across nine instruments therefore
advance through `0..99/99`.

An isolated 7.1-million-row replay returned the same 2,840 rows and full-row
hash while reducing four profile reads from `30.04s` to `7.79s` (`-74.1%`).
Matched live scrapes `1317` and `1318` then reduced Leaderboard Rivals from
`16,004.146s` to `508.248s` (`-96.824%`, `31.49x`) and completed exact
`99/99` progress. Candidate temp I/O was `19.86GB`, reads were `7.66M`, and
WAL was `621.8MB`, all below even the late-captured control lower bounds.
Worker/PostgreSQL memory, PostgreSQL CPU, and host load also remained below
control. Scrape `1318` published generation `124`, completed 48 player and 60
band notification events, preserved all 46 users and nine instruments with
zero rival-table invariant violations, unfroze reads, and exited cleanly.

Matched production scrapes `1299` (control) and `1300` (candidate) accepted
this cleanup. Both covered 702 songs, 8,424 complete scope manifests, and 6,318
complete published solo-source mappings; both published, unfroze, completed
notification recovery, and had zero writer, critical-phase, or best-effort
failures. Candidate `1300` created no `Checkpoint` or
`DeferredRegistrationSync` attempt/outcome and no critical skipped row. Its
three pressure-gated retention skips were best-effort, carried durable reasons,
and did not block publication. End-to-end publication time changed by
`-0.117%`; this is correctness acceptance only, not a speed claim. The matched
800/32/4 network configuration remains a control because its network wall clock
varied by `+30.16%`. Evidence is under
`/mnt/docker-storage/Docker/FestivalServiceTracker/fst-data/evidence/pr38-matched-candidate-20260815T162415Z`.

Band maintenance additionally records three stable timing subphases under the
`BandMaintenance` phase:

- `prune`;
- `search_projection_refresh`;
- `current_projection_refresh`.

The timing rows reuse counts already returned by those operations: deleted
band/member rows and affected scopes for prune, inserted/deleted projection
rows and impacted teams for search, and inserted/deleted rows and refreshed
scopes for the current projection. For `current_projection_refresh`,
`rows_read` is the number of impacted scopes presented to the builder, while
`scope_count` is the number selected for refresh after unchanged-scope
filtering. This distinguishes no impacted scopes (`0`/`0`) from impacted but
unchanged scopes (`N`/`0`). They add no discovery query.

Timing persistence is best effort. A timing-write failure cannot replace a
phase exception or cancellation and cannot change candidate publication.
`success=false` means the subphase did not complete successfully, including
cancellation. Row/scope metrics are null on exception or cancellation because
partial work may have occurred; a successful no-work subphase records zero.
BandExtraction membership/configuration work is not part of these
BandMaintenance timings.

The same three stable subphase IDs (`prune`, `search_projection_refresh`,
`current_projection_refresh`) drive the durable phase-progress subphase
reported under `post.band_maintenance`, reusing the existing
`ScrapeProgressTracker.SetSubOperation`/`DurablePhaseProgressSink` subphase
machinery instead of adding a phase-progress schema or web-specific case.
`prune` and `search_projection_refresh` each run as a single blocking database
call with no truthful denominator until they finish, so both stay
indeterminate - they never report a fabricated total or percentage. The search
refresh normally runs every band type in one transaction (8.2 minutes on one
backend in scrape `1457`, mostly member and team projection inserts);
`Scraper:BandSearchProjectionParallelBandTypes` runs each band type in its own
concurrent transaction with a shared cutoff that advances only after all of
them commit; in scrape `1460` that took 7.6 minutes (7.9 in `1459`), because the
inserts are bound by the same random reads either way.
`current_projection_refresh` is the only subphase with an honest final
denominator, but that denominator is not known when the subphase starts: the
extraction-plus-prune impacted-scope set merged before the subphase begins is
only a pre-filter candidate count, because
`BandCurrentProjectionBuilder.RefreshScopesAsync` still applies its own
internal unchanged-scope filtering, which can shrink the candidate set
further. Exact progress only begins once that builder-side filtering
finalizes the actual selected-scope denominator - reporting `0`/`N` for the
real `N` at that point, not at subphase start - and then advances through
completion (`N`/`N`) as each selected scope's individual rebuild succeeds,
including per-chunk progress when the primary batch falls back to chunked
refresh. A scope only counts as complete once its own rebuild succeeds;
scopes whose rebuild fails remain incomplete and the phase error propagates
instead of showing spurious full completion. This mirrors the
honest-subphase-progress pattern already used for `BandExtraction`,
`RegisteredPlayerBandDiscovery`, and other post-scrape phases; it does not
change `PhaseProgressCatalog` descriptors or the plan version.

Run-once production scrape `1404` accepted the durable progress extension.
Its terminal `post.band_maintenance` attempt retained
`current_projection_refresh` as exact `8,643/8,643` scope progress at `100%`,
with all three ordered timing rows successful and zero failed projection
scopes. The scrape completed all `8,664` acquisition manifests, published
generation `307`, completed improvement-notification recovery, unfroze public
reads, and exited `0`. The external sampler was interrupted during acquisition,
so this canary does not claim retained intermediate API samples; the exact
transition, monotonic increment, duplicate suppression, and fallback behavior
remain covered by the focused progress tests.

Corrected live candidate scrape `1293` accepted this contract. It emitted
exactly the three successful rows above, with no extras, and published normally.
BandMaintenance took `7,939,927 ms`; the subphases accounted for
`7,939,670 ms`, leaving `257 ms` (`0.00324%`) for all orchestration including
timing persistence. `current_projection_refresh` dominated at `6,049,933 ms`
(`76.20%`), followed by prune at `1,144,264 ms` and search refresh at
`745,473 ms`. The current refresh considered `53,543` scopes, selected `8,020`,
wrote `14,179,946` rows, and deleted `14,189,655`.

Accepted scrape `1302` confirmed that current projection remains the dominant
BandMaintenance cost: `6,495,632 ms` of `8,217,883 ms` (`79.043%`), with
`53,790` scopes considered, `9,048` refreshed, `15,998,027` rows inserted, and
`15,983,000` deleted.

The current projection row query derives seven ordered member arrays through
seven correlated `band_member_stats` aggregate subqueries with identical scope
predicates. PR #47 merges a default-off implementation that replaces only
those aggregates with one `LEFT JOIN LATERAL` pass that produces the same
seven arrays in `member_index` order. It does not change scope discovery,
per-scope transactions, candidate deletion, generation publication, cleanup,
ordering, or failure handling.

`Scraper:BandCurrentProjectionUseBatchedMemberStatsAggregation` controls the
candidate and defaults to `false`. Normal and chunk-fallback refreshes receive
the same option, and durable phase configuration identity includes it.
Structured refresh logs record the selected query shape and successful scope
transaction count. Command, round-trip, and logical aggregate-pass fields are
explicitly labeled `derived`; they are formulas from the current query and
transaction structure, not runtime instrumentation. Setting the switch back
to `false` is the code-path rollback.

By default the refresh runs one sequential worker per band type, at most two
band types at once, so the third band type waits for the first to finish and
one band type's tail runs alone. `Scraper:BandCurrentProjectionMaxParallelScopes`
(default `0`, clamped to `16`) instead runs up to that many scope transactions
at once, interleaving band types and starting each band type's song-wide
`overall` scopes (roughly ten times a combo scope's rows) before its combo
scopes, so the largest transactions do not run alone at the end. Scrape `1457`
ran 7,342 scopes in about 27 minutes, with its last eight minutes down to two or
three busy workers on overall scopes. Scope transactions write disjoint
`current_band_leaderboard_entries` and `band_current_projection_scope` keys,
and isolated PostgreSQL tests keep sequential and parallel projection and
state hashes identical for both member-stat query shapes. Promotion needs a
one-variable full-scrape A/B.

A refresh selects about three to four scopes per song and band type: the
`overall` scope plus the changed combo scopes. Each scope rereads and
renormalizes all of the song's band entries and member stats, so a small combo
scope still pays most of the song-wide read. Scrape `1507` refreshed 1,564
scopes across 463 song/band-type pairs.
`Scraper:BandCurrentProjectionBatchScopesBySourcePair` (default `false`;
requires `MaxParallelScopes` above `0`) runs one transaction per pair instead.
The transaction materializes the song's non-over-threshold entries, combo ids,
and member-stat arrays once in an `ON COMMIT DROP` temporary table, then runs
the unchanged choose/rank/insert/scope-state statement for each scope against
it. Pairs run in parallel, band types alternate, larger pairs start first, and
a pair runs its `overall` scope first. The rebuild time is taken before the
source read, as in the per-scope path, so a concurrent source change remains
newer than `last_rebuilt_at`. A failure rolls back the whole pair and marks
each of its scopes failed. The refresh log reports `batchedBySourcePair`, the
pair transaction count, and the source rows read as member-stat passes.
Isolated PostgreSQL tests keep projection and state hashes identical to the
per-scope path for fresh, primed-and-changed, and unfiltered refreshes,
including combo choice, ties, over-threshold rows, and empty scopes.

After the rebuilds, the default publish runs one transaction that flips every
ready scope's `published_generation` and deletes the older generations, then
a candidate cleanup scans the whole projection for rows that are neither
published nor the ready candidate. In scrape `1457` the single-backend publish
took about 6.5 minutes (about 15.6 million old rows) and the cleanup scan
about 2.3 minutes while deleting nothing.
`Scraper:BandCurrentProjectionPublishParallelism` (default `0`, clamped to
`16`) instead publishes one song per transaction, largest songs first, with up
to that many at once. Each song's flip and old-generation delete stay atomic,
so readers see a song entirely old or entirely new and an interruption
leaves no half-published song; songs no longer flip together. Before the
first song commits, the global `current_generation` advances to the new
generation, which closes the scrape-publication band gate exactly as the
single transaction did; the global state row is recomputed from the
published scopes once afterwards, or immediately after a failure or
cancellation. Interrupted songs publish on the next refresh because the
unchanged-scope filter reselects ready scopes whose candidate was never
published. Cleanup then probes only unsettled
scopes (not ready, or `projection_generation` different from
`published_generation`) through the scope-key index. Each rebuild writes its
rows and scope state in one transaction, and each publish deletes the scope's
other generations, so rows that are neither published nor the ready candidate
can exist only for such scopes. Full rebuilds keep the whole-projection scan.
Isolated PostgreSQL tests keep projection, scope-state, and global-state
hashes and published/deleted counts identical to the single-transaction
publish. In scrape `1460` (production worker env `6`, with the one-pass stale
sweep) the subphase rebuilt and published 8,708 scopes and 12.9 million rows in
18.1 minutes, against 23.8 minutes for 3,667 scopes and 9.9 million rows in
`1459`; 704 song transactions deleted 13.0 million old rows and the
unsettled-scope cleanup probed no scopes. That run also republished the 3,409
combo scopes whose candidates had never been published.

Only scopes in a scrape's impacted set (band extraction plus prune) are
considered for refresh, so scopes whose sources change through other paths
drift. A read-only check after scrape `1436` found about 28% of 122,000 scope
rows stale, including 229 overall song leaderboards (most rebuilt more than 30
days earlier) while projection reads serve the published generation without a
freshness check. `Scraper:BandCurrentProjectionStaleScopeSweepMaxScopes`
(default `0`) adds up to that many stale non-impacted scopes, chosen by the
same filter over all source and projection scope keys; the fast filter makes
the full-table pass take about two and a half minutes. The sweep runs that
filter once over the impacted scopes plus every other scope key and hands the
selected set to the refresh with its own filter disabled; previously the
refresh filtered the merged set again, which in scrape `1457` cost a second
2.3-minute pass over the same band entries. The chunk fallback still filters,
so scopes completed before a batch failure are skipped. The filter treats a ready scope
with an empty source and `row_count = 0` as fresh, so rebuilt empty scopes
converge instead of being selected every scrape, and counts only full-size
combos, matching the rebuild. It also selects every ready scope whose
`projection_generation` differs from `published_generation` (except a
never-published empty scope): `row_count` and `last_rebuilt_at` describe the
latest rebuilt candidate, so a candidate whose publish was interrupted
otherwise looked current forever while readers kept serving the older
generation. On 2026-10-02 production had 3,409 such combo scopes (last
rebuilt between 2026-06-01 and 2026-09-20; 2,652 with a different row count)
serving stale published rows, for example 71 published versus 30 current
rows. The stale sweep converges them within its cap.

The sweep still reads the band entries twice: once to load every source scope
and once in the filter. In scrape `1509` the two passes took 3.2 minutes for
110,042 candidates and 49,176 impacted scopes, about as long as the pair
rebuild and publish that followed. `Scraper:BandCurrentProjectionSinglePassStaleSweep`
(default `false`) makes it one pass:

1. One scan records each source scope's projected row count (distinct teams)
   and latest source update in a temporary table.
2. The candidate keys come from that table plus the projection scope keys and
   are normalized and de-duplicated as before.
3. The unchanged-scope selection joins the table instead of scanning the
   entries again.

The selected impacted and stale scopes and the candidate count match the
two-pass sweep.

Both the sweep's source-scope load and the filter look combo ids up in a map
built once per statement. The map covers every combo of one to four instrument
ids from 0 to 10, plus the empty combo. That replaces about 20 million
evaluations of the combo-id expression. Any other value falls back to the
expression, and a PostgreSQL test checks that the map and the expression agree.

Even in one pass, the sweep reads every band entry (2.4 minutes in scrapes
`1511` to `1520`), although few pairs change between scrapes: in scrape `1520`
about 470 of 2,196 (song, band type) pairs had an updated band entry.
`Scraper:BandCurrentProjectionStaleSweepChangedPairsOnly` (default `false`) scans
only pairs that can need a rebuild:

- pairs with a band entry whose `last_updated_at` is later than 15 minutes
  before the last recorded sweep;
- the impacted scopes' pairs, which include prune's deletions, the only way
  rows leave `band_entries`;
- pairs with a scope that is not `ready` or whose candidate is not published.

Every other scope was current after the last sweep's refresh, and its source
has not changed. The worker records a sweep in
`band_current_projection_sweep_state` only after its selected scopes were
refreshed, and only if every stale scope fitted under the cap. A crash, or
stale scopes left over by the cap, therefore leaves the next sweep looking at
the same changes. A full sweep runs without a recorded sweep and at least every
`Scraper:BandCurrentProjectionStaleSweepFullIntervalHours` (default 24), which
also catches drift with no row change. PostgreSQL tests match the full sweep's
selection after changes and an unready scope, and cover the cap and the
interval.

Bounded isolated PostgreSQL tests preserve exact projection, scope-state, and
global-state hashes for zero, all-unchanged, one-changed, mixed, missing-member,
nullable-stat, and 64-scope/2,048-row fixtures, plus failure, retry, and
cancellation cases. Schema tests lock the primary-key uniqueness that makes
`member_index` ties impossible for a projection source key. The large fixture
keeps 64 successful transactions and derives the same 192 commands and 320
round trips while reducing derived logical member-stat aggregate passes from
`14,336` to `2,048` (`-85.714%`). Independent PostgreSQL `EXPLAIN` evidence
still measures seven baseline scans versus one candidate scan. Local elapsed
reductions are diagnostic only; no production improvement is accepted. A
matched full-scrape A/B remains blocked until the FST capacity guard again has
at least one `60.4 GB` scrape window, preferably two (`120.8 GB`).

### Derived ranking memory

After per-instrument rankings, `RankingsCalculator` loads every instrument's
ranking summaries once (`load_ranking_data`) and keeps them in memory for the
composite, solo family and combo phases. In December 2026 that was about
7.8 million account-instrument rows for about 5.0 million accounts.
The worker runs Server GC with the default heap hard limit, 75% of the 12 GiB
container limit (about 9 GiB).

- `RankingDataLoader` sizes each instrument dictionary to its row count and
  shares one account ID string across instruments.
- Composite rankings only read adjusted-rank rows whose account ID is a skill
  instrument name (see the skill-rank note below), so the loader keeps only
  those rows instead of a second 7.8-million-entry rank map.
- `CompositeRankingBuilder` keeps one compact struct per account and five
  `int` rank arrays. It returns a list view that creates each
  `CompositeRankingDto` while `ReplaceCompositeRankings` streams the COPY.
- `ComboLeaderboardBuilder.BuildLeaderboards` yields one combo at a time.
- `ComputeAllCoreAsync` releases the composite and solo family results and
  the loaded data after their last use, because async locals otherwise stay
  alive for the rest of the pass.

Output is unchanged: rows, order, ratings and ranks match the previous
implementation bit for bit (`CompositeRankingBuilderTests` compares against a
copy of it). A production-scale synthetic replay (7.8 million rows, 5.0
million accounts, Server GC) lowered the sampled managed peak from 8.91 GiB
to 5.23 GiB and the live heap after loading from 3.23 GiB to 1.47 GiB.
Under `DOTNET_GCHeapHardLimit` the old code failed in composite at 8 GiB
with the same frame as production; the new code completes at 3.5 GiB and
first fails at 3 GiB, in solo family. Solo family is now the largest
transient (`SoloFamilyRankingBuilder` holds every family row at once).

Per-instrument skill ranks in `composite_rankings` are always null in
production. The composite looks up the instrument-keyed rank map by account
ID, so a rank is only found for an account whose ID is an instrument name.
The memory fix keeps that behavior; correcting the lookup is a separate
output change.

### Solo current projection writes

Snapshot activation gives nearly every solo scope a new source, so each scrape
refreshes nearly all of them. Scrape `1509` refreshed 1,288 scopes before
Rivals (133 seconds) and all 6,240 in `Cleanup.SoloCurrentProjection`
(42,527,106 rows, 378 seconds). Each refresh compares the desired rows with the
stored ones and records the result in `solo_current_projection_scope`. In a
scope whose source did not change, a full scope of about 10,000 rows typically
has 3–7 differing rows. The refresh nevertheless deleted and re-inserted every
row under a new generation, maintaining four indexes per row.

Scopes that received a new snapshot are different. Every snapshot row gets the
snapshot's write time as `first_seen_at` and `last_updated_at`. More
importantly, any new or improved entry shifts the rank of every row below it.
Between snapshots `1519` and `1520`, two sampled Solo Bass scopes had new
computed ranks for 62% and 86% of their rows; score, `api_rank` and percentile
were unchanged. Carrying timestamps forward from the previous snapshot would
therefore only modestly shrink the refresh of these scopes, and it would cost
an extra lookup per staged row in the leaderboard flush, so it was not done.

`Scraper:SoloCurrentProjectionApplyDiff` (default `false`) writes only the
differences when the scope is ready and every stored row carries the scope's
generation:

- rows that left the source are deleted;
- changed rows are updated in place;
- new rows are inserted under the scope's existing generation.

Otherwise, for example for a new, failed, or mixed-generation scope, it
rewrites the scope under the new generation as before. Either way the stored
rows equal the desired rows. Readers join rows to their scope by generation, so
an unchanged generation keeps every row visible. `projection_generation` and
`computed_at` of unchanged rows stay at their last write. The per-scope log
line reports `diff_applied`. PostgreSQL tests compare the content against a
full rewrite after inserts, updates, rank shifts, and removals, and cover the
reader join and the fallback.

The early refresh, the cleanup refresh, precompute, and notification recovery
each ensured the projection schema first, about four times per scrape. Its
`CREATE INDEX IF NOT EXISTS` statements take a ShareLock on every projection
partition even when the indexes exist. That cancelled any autovacuum on those
partitions, which happened every scrape. The worker's single builder now runs
that DDL once per process.

Current-scope listing, stale-scope selection, and orphan checks and pruning
start from the current scope pairs: finalized snapshot states, overlay pairs and, without
`Features:UseSnapshotOverlayWorkerReaders`, legacy `leaderboard_entries` pairs
that have no finalized snapshot. Those legacy pairs used to be found by reading
every legacy row: about 41 million rows, about 29 seconds per call and five
calls in scrape `1523`, to find no missing pair. They now come from a loose
index scan, one primary-key probe per distinct song in each instrument
partition. On production data it returned the same 6,533 legacy pairs in about
60 ms.

### Band retention floor

Band prune keeps, per song and band type, the over-threshold entries ranked
above the first valid entry plus the next 10,000 entries, plus any team with a
registered member, and deletes the rest. Every scrape the flush re-inserted
rows that prune then deleted: in scrape `1497` the flush inserted or updated
about 732,000 rows, prune deleted 770,167 entries, 2.03 million member stats
and 2.03 million member lookups and rebuilt 640,125 team memberships, and only
1,368 flushed rows survived. The search projection then refreshed 652,114
teams, mostly from that churn.

`Scraper:BandRetentionFloorMode` (default `Off`) breaks the cycle:

- With `Report` or `Enforce`, prune records each scope's floor in
  `band_retention_floor` from the same ranking it deletes with. The floor is
  the score and end time at rank `first_valid_rn + 10,000 - 1 + margin`, where
  the margin is `Scraper:BandRetentionFloorMarginRows` (default `100`). Prune
  also records the key of the first valid entry.
- The flush looks for staged rows that rank strictly below their scope's floor,
  are not already stored, and have no registered member.
- `Enforce` removes those rows from the chunk before the upsert, so they never
  write entries, member stats or lookups.
- `Report` writes them as before.
- Both modes record each such row's key, score and end time in
  `band_retention_floor_shadow`.

The next prune counts exactly how many recorded rows it would keep, and warns
when that count is not zero. A row counts as kept if:

- another writer stored it meanwhile;
- its team gained a registered member;
- it ranks at or above the window's last row; or
- the scope no longer fills its window and the row fits in the open positions.

In `Report` mode a kept row is simply still present. In `Enforce` mode the same
count is the number of rows the scrape is missing. They come back on the next
scrape because the next floor is recorded below them.

Between a prune and the next flush, rows only move up: scores are maxima and
only prune deletes band entries. The window can still move down when entries
at the top become over-threshold, each flip by one row. The band page fetch
flags over-threshold rows with the scrape's CHOpt max scores and
`Scraper:OverThresholdMultiplier`, the same check band extraction applies later
in the same scrape, before prune. The registered-band lookups and the
max-score recompute use the same max scores and multiplier. Until then the
fetch and the registered lookups staged every row as valid. Band extraction
only covers solo rows with band context (about 86,000 per scrape), so most
over-threshold band entries were never flagged. In scrape `1510`, the first
fetch with the check flagged about 3,556 more entries, across about 70 songs per
band type, and left the existing flags unchanged. Those entries no longer count
toward valid band rankings or current projections. The flush cleared every stored over-threshold flag (about 735 rows per
scrape, each with a new `last_updated_at`), and extraction set them again. New
over-threshold entries above the window still move it down. That is why the
floor sits a margin below the window: production re-fetches the rows just
under the window every scrape, and the margin keeps them, so up to `margin`
flips per scope cannot reach a skipped row.

The flush also drops the floor of every scope whose recorded first valid entry
is staged as over-threshold. An over-threshold recompute after a max-score
change (`BandRankingRepairService`) drops the floors of the songs it changed.
Staged rows in a scope without a floor are flushed as before. If preparation
fails, the flush continues without the floor for that scrape. If a prune never
checked the rows recorded by an earlier flush (for example, it failed), the next
flush also runs without the floor. It keeps those rows so the next successful
prune can count them.

The worker creates the two small tables on first use, so no deploy hook is
needed. Rollback is `Off`. Promote `Report` to `Enforce` only after scrapes
report zero kept rows.

Production rollout:

| Scrape | Mode | Rows below a floor | Kept by prune | Band flush | Pruned entries | Prune | Search refresh |
|---|---|---:|---:|---:|---:|---:|---:|
| `1499` | `Report`, no floors yet | 0 | 0 | 11.1 min | 771,828 | 10.0 min | 7.2 min |
| `1500` | `Report` | 554,031 | 0 | 10.0 min | 771,843 | 14.0 min | 7.4 min |
| `1501` | `Enforce` | 553,531 skipped | 0 | 4.6 min | 218,575 | 6.9 min | 2.6 min |

- Prune recorded 1,682 scope floors at ranks 10,100 to 10,103.
- `Enforce` has been on since the scrape `1500` boundary (2026-10-08 23:36Z).
- About 218,000 rows a scrape still churn. Most of them are the margin rows
  between the window and the floor: prune deletes them, and the next fetch
  re-stages and re-inserts them.

To size the margin from evidence, each prune also records the keys at smaller
candidate margins (0, 5, 10, 25 and 50 rows below the window's last row, when
below the configured margin) in `band_retention_floor_margin_keys`. The next
prune counts, for each candidate:

- rows the band flush inserted since the previous prune (`source = 'scrape'`,
  not registered);
- that rank strictly below that candidate's key;
- and that this prune kept.

The floor would have skipped those rows with that margin. The prune logs
`Band retention floor margin check (current margin N): ... 0=a, 5=b, ...`. A
candidate that stays at zero across scrapes is a safe smaller
`Scraper:BandRetentionFloorMarginRows`.
- The current projection refresh did not shrink. Its scope count varies by
  scrape (1,679 to 6,990 across scrapes `1488` to `1501`) and was 3,616 in
  `1501`.

The margin checks stayed at zero, so the margin went to 10 at the scrape `1510`
boundary and to 0 at the `1511` boundary. From scrape `1513`, prune deleted about
40,000 entries a scrape, against about 220,000 before. Band prune took about
3.5 minutes instead of 7.3, and the search refresh about 0.5 instead of 2.6.

Those remaining 40,000 rows came from band extraction, not the flush. Each scrape
extraction re-derives every band entry from the 86,111 solo rows with band
context. It re-inserts about 39,000 entries, 107,000 member stats and 107,000
member lookups that the previous prune deleted (scrape `1520`: 39,410 extracted;
then prune deleted 40,047, 108,752 and 108,742).
`Scraper:BandRetentionFloorApplyToExtraction` (default `false`) passes the
scrape's floor filter to extraction. Extraction then removes the rows that rank
below their scope's floor and are not stored before its upsert, and drops their
member stats and lookups. It records them in the shadow table like the flush,
and only with the mode and filter state the flush used. A pass without a floor,
a pass whose band flush was skipped (for example after a band fetch timeout),
or a resumed pass extracts everything. An isolated PostgreSQL test keeps the
stored entries, member stats and lookups identical to writing everything, across
several extract-and-prune rounds.

Band prune still ranks every band entry, about 20 million rows, to find the
few scopes with rows to delete: 2.6 executor-minutes and 28 GB of reads in
scrape `1502`. In scrape `1520` only about 470 of 2,196 scopes had a band entry
inserted or updated after the flush. `Scraper:BandPruneChangedScopesOnly`
(default `false`) prunes only those scopes:

- The previous prune's start time is recorded in `band_prune_state`.
- The next prune ranks only scopes with a band entry whose `last_updated_at`
  is later than 15 minutes before that time. Writers stamp rows when they stage
  them, so a row committed just after the previous prune can carry an earlier
  time; the 15 minutes cover that.
- Every write that can change a scope's window updates `last_updated_at`:
  inserts, score increases and over-threshold changes. The flush already did
  this for over-threshold changes; band extraction and the registered-band
  lookups now do as well.
- An unchanged scope is exactly as the previous prune left it. It has nothing
  to delete, and its recorded floor and margin keys stay valid, so only the
  pruned scopes' floors and margin keys are replaced.
- The shadow-row check counts a skipped row of an unchanged scope as kept only
  when it is stored or registered: its window still ends at or above the floor.
- A full prune runs when no prune is recorded, when the window size changes,
  and at least every `Scraper:BandPruneFullIntervalHours` (default 24). This
  also catches deletions that need no row change, such as a team whose member
  unregistered.

Isolated PostgreSQL tests keep the stored entries, member stats, lookups and
floors identical to a full prune across several rounds of changes, including an
over-threshold flip. They also cover the full-prune triggers and the
shadow-row check.

## Durable phase progress

Plan `fst.scrape-plan.v2` assigns 28 test-locked IDs to the existing
leaderboard scrape, named post-scrape phases, and publication commit. The
catalog does not add a DAG, reorder work, or replace legacy labels; descriptors
carry both the stable ID and the current human-readable phase name.
`post.checkpoint` and `post.deferred_registration_sync` remain reserved for
historical manifests and persisted progress rows but have no current execution
policy. Service-info descriptors expose `reserved: true`; the active catalog
and durable progress sink exclude/reject those descriptors so retired phases
cannot contribute to active phase counts or future overall-progress models.
Registration backlog/history work is owned by the dedicated recurring and
run-once drain paths; recurring registered-user refresh remains in
`RefreshRegisteredUsers`.

The worker writes additive `scrape_phase_attempts` rows:

- start, subphase transition, retry/new attempt, failure, cancellation, and
  completion persist immediately;
- active counters persist only after meaningful advancement and at most once
  per five seconds;
- persisted `last_progress_at` is monotonic even if the worker clock moves
  backward;
- the 15-second liveness heartbeat updates `heartbeat_at` without advancing
  `last_progress_at`;
- exact `phase_percent` exists only when the denominator is final; totals that
  grow through `AddPhaseItems` remain indeterminate until explicitly finalized;
- a new worker instance marks orphaned running attempts `interrupted` before
  creating its attempt;
- persistence failures log a warning and do not replace phase exceptions,
  cancellation, or publication decisions.

Each active attempt also owns a separate subphase stream. Its ID, epoch,
sequence, classification, units, counters, percentage, start time, and
last-progress time are persisted on the same row. A subphase transition
increments the epoch and resets exact progress; later observations advance the
sequence. A bounded internal-stage transition may also advance the epoch while
retaining the same friendly subphase ID, such as band page-zero discovery
moving to remaining-page fetch. Persistence rejects a different worker
instance or a non-increasing sequence.

Exact subphase producers currently include leaderboard retrieval, band-page
fetching, bounded online-writer drain, solo/band spool-page flushing,
coordinated deep-scrape jobs, active solo/band index work, band extraction and
membership rebuild, registered-player band discovery, registered-band
processing, player rivals, player-stat account chunks, early snapshot
activation, and leaderboard-rival account/instrument pairs. Empty band-index
creation is `not_applicable`. Operations without a final denominator,
including monolithic SQL, publication gates, retries, and retention work,
remain explicitly indeterminate. Timeout/cancel transition states are also
`not_applicable`; parent phase progress is never relabeled as subphase
progress.

The post-fetch band spool flush (`flushing_band`) writes each band type's
spool in ordered 64-page chunks, one transaction per chunk. By default the
band types flush one after another: in scrape `1458`, 31.5 minutes of the
152-minute acquisition (Trios 14.5, Duets 10.1, Quad 6.9 minutes).
`Scraper:BandSpoolFlushMaxParallelBandTypes` (default `1`, clamped to the
number of band types) flushes up to that many band types at once. Chunk
transactions write `band_entries`, `band_member_stats`, and `band_members`
rows keyed by band type, so band types never contend for the same rows;
chunks within a band type stay ordered. Flush progress totals stay monotonic,
and a failed chunk is retained for replay exactly as before. With `3` in
scrape `1460` the flush took 28.7 minutes versus 33.0 sequentially in `1459`:
each band type ran about twice as slowly concurrently (Quad 14.8, Trios 25.2,
Duets 28.7 minutes) because the chunk pre-filter and upserts are bound by
random reads of `band_entries`, `band_member_stats`, and `band_members`, so the
gain is about 13%. Production runs `3`.

Most of that time was the pre-filter: as a `DELETE ... USING band_entries` it
could not use an index-only scan and fetched every heap row of each staged team
across all songs, about 1.8 seconds per chunk (Quad about 1.0). The pre-filter
now compares through the covering `ix_be_<type>_prefilter` indexes with an
index-only scan (50 ms for the same chunk on production data). See
[Data storage: Band entry indexes](../architecture/data-storage.md#band-entry-indexes).
Production: the flush took 31.9 minutes in scrape `1497`, 11.1 in `1499` with
the new pre-filter, and 4.6 in `1501` with the retention floor enforced. The
leaderboard phase fell from 63 to 69 minutes to 37.7.

`BandExtraction` intentionally has no exact parent percentage because song
extraction and membership-summary rebuild use unrelated units. Its subphase
epochs are exact `songs` and `batches` counters and reset at the stage
transition. If a producer reports a shrinking final total, the durable sink
preserves monotonic completion and raises the effective total to at least the
completed count, so neither the parent nor a subphase can persist
`completed > total`.

Registered-player discovery and targeted registered-band processing use
successful durable lookup checkpoints as their parent `lookups` units.
Finite admitted work has an exact denominator capped by the configured
per-pass limit; failed or unavailable lookups never advance completion.
Discovery also publishes a schema-versioned per-pass attempt summary through
the current-operation JSON. `attemptedThisPass` counts logical lookup intents
started during the phase, while `retryableUnavailableThisPass` counts typed
`invalid_leaderboard` outcomes that remain pending. These counters advance
the progress timestamp and watchdog evidence without inflating durable
completion. Attempted accounts/bands remain secondary counters. Discovery
consumes the account-attempt budget even when a subject has no pending lookup,
and both orchestrators always clear adaptive-limiter telemetry on success,
failure, or cancellation.

Each run also keeps an identifier-free in-process partition:
planned admitted lookups (`P`), logical attempts started (`A`), the single
in-flight attempt (`I`), durable completions (`C`), and attempts finished
without the authoritative checkpoint (`F`). An attempt becomes durable only
after `MarkRegisteredPlayerBandDiscoveryChecked` or
`MarkRegisteredBandLookupChecked` succeeds. Transport retries remain inside
one logical attempt. Unavailable, failed, cancelled, and metadata-failed
attempts are non-durable and remain retryable under the existing subject-break
and fairness rules.

The remaining-work grace controller is registered-phase-only and independently
disabled by default for discovery and targeted processing. At the base timeout
it may grant once only when state is valid, `P > 0`, `C > 0`, `F == 0`,
`0 <= P-C <= 3`, and the last durable checkpoint is no older than 90 seconds.
Zero remaining is eligible so final metadata/unwind can finish. A grant has an
immutable hard deadline of phase start plus base timeout plus at most 120
seconds. Its idle deadline starts at grant plus 90 seconds and moves only when
a new durable checkpoint completes, never beyond the hard deadline. A new
non-durable finish revokes immediately. The operation is never reinvoked or
detached; cancellation unwind is awaited and typed partial impacts continue to
BandMaintenance.

Attempt starts, retries, requests, account/band completion, heartbeat, and
grace evaluation do not move either grace deadline or durable phase progress.
They therefore do not synthesize
`scrape_phase_attempts.last_progress_at`; the existing no-progress watchdog
continues to use durable checkpoints. Structured evaluation, terminal, and
phase-summary logs contain only aggregate state and timing fields.

Identifier-free metrics record end-to-end logical lookup duration with only
phase (`discovery`/`targeted`) and typed outcome tags
(`success`, `notfound`, `invalidleaderboard`, `httpfailure`,
`transportfailure`, or `cancelled`). The current abstraction does not expose a
reliable per-logical-lookup network-attempt count, cumulative send time,
proxy-wait time, persistence time, or caller-versus-phase cancellation split;
those remain evidence gaps for PR B rather than inferred measurements.

The exact Epic error
`com.epicgames.events.invalid_leaderboard` is retryable unavailable state.
Discovery refreshes an unchecked attempted row and rotates to the next fair
account; targeted processing retains retryable error state and moves to the
next band. Neither path permanently marks the intent absent. Result-bearing
phase failures retain partial impacts for BandMaintenance while the phase
ledger and durable attempt remain failed.

Band extraction rebuilds membership summaries for successfully accumulated
teams even when another song fails. The original extraction exception remains
the phase failure; a secondary rebuild failure is logged and attached without
replacing it. Discovery records impacted teams/scopes immediately after band
entry persistence, before later registration/checkpoint metadata writes, while
lookup completion still waits for every required durable write.

Team-level membership rebuilds (band writers, extraction, and prune) take the
`band_team_membership_rebuild` advisory lock in shared mode plus an exclusive
per-band-type lock, because membership and configuration rows are keyed by
band type and concurrent rebuilds of the same teams deadlock only within one
band type. Account-level rebuilds, which touch every band type for an
account, take the lock exclusively. BandMaintenance prune therefore rebuilds
the affected band types' membership summaries concurrently after its delete
transaction; in scrape `1457` the three sequential rebuilds took about 10 of
the prune subphase's 16.9 minutes. With concurrent rebuilds the subphase took
10.9 minutes in scrape `1460` (15.5 in `1459`).

One current-operation bridge preserves all version-1 JSON fields and adds
contract version 2 identifiers, units, exact phase percent, conservative
overall/ETA metadata, optional per-pass attempt progress, heartbeat, and
last-progress timestamps. The normalized phase-attempt row remains
authoritative for durable completion; the optional attempt summary is carried
in the instance-fenced worker JSON and is reset with a new phase attempt.
Worker JSON also carries the attached scrape ID. The publisher rejects bridge
views from another scrape and rejects older phase/attempt/timestamp/subphase
sequences, so a delayed prior-scrape view cannot overwrite current progress.
Scrape attachment updates every current operation directly, including
descriptor-free parent operations such as `scrape.pass`.
Overall progress starts as `indeterminate`. ETA is omitted unless at least five successful
same-plan/same-config durations have the same final units kind and a workload
total within 10%, then pass the `0.35` coefficient-of-variation gate. Emitted
ranges are monotonic and carry model version, confidence, and sample count.
The configuration fingerprint covers an allowlist of phase, network,
persistence, publication, ranking, notification, and retention controls; it
also distinguishes the player-rivals account limit and the default-off batched
member-stat candidate. It never stores credentials or resolved provider
endpoints.

The fallback `service_worker_status` row is also instance-fenced. A newer
worker start may claim the row; later heartbeats or activity from an older
instance are ignored, and same-instance activity cannot move `updated_at`
backward. This prevents stale worker JSON from overriding the normalized phase
ledger during restart overlap.

Matched control scrape `1295` and accepted candidate `1296` validated the
contract under identical `800/32/4` network enforcement. Candidate wall time
was `+16.383 seconds` (`+0.0696%`), and summed terminal phase outcomes were
`+0.736%`. The ledger used 24 inserts and 2,068 updates over 6.54 hours
(about one update per 11.39 seconds including heartbeats), and occupied
212,992 bytes. All attempts reached a terminal state with no timestamp or
percentage regression, no exact percentage for an unknown denominator, and no
false ETA/overall precision.

Terminal status is authoritative. Some bounded or parent-tracker phases
complete with a truthful observed fraction below 100%; browser code must not
rewrite those counters to 100 or interpret them as remaining publication work.
Ready-publication deferral also creates distinct failed attempts followed by a
successful retry, preserving the actual retry history. A retry may open
`publication.commit` after the scrape row is completed only while that exact
scrape still owns the ready working publication and the public-read freeze is
`publication-commit-deferred`; every other phase start remains restricted to a
running scrape. Standalone recovery detaches that completed scrape from the
worker status publisher after each handled retry, so the next acquisition
cannot transiently inherit the prior scrape ID.

## Replay and capture evidence contracts

The accepted PR-4 library adds versioned Tier-0 package, canonical JSON,
hashing, sealing, resume-journal, path-safety, configuration-fingerprint, and
verification contracts under `FSTService.Scraping.Replay`.

The phase-plan projection calls `PhaseProgressCatalog` directly; it does not
duplicate or reorder the 28 stable descriptors. The manifest can describe
scope/fingerprint and phase outcome/timing summaries, but the current worker
does not create packages, capture a scrape, export PostgreSQL, import an
isolated database, invoke replay, or alter publication.

The accepted PR-5 repository capability dispatches replay before `.env`
loading and before `WebApplication`, API, hosted-worker, provider,
notification, cache, Docker, or publication registration. Replay therefore is
not a new worker mode and cannot schedule or host background mutation.
Protocol v1 invokes only the existing BandMaintenance current-projection
refresh builder against a marker-owned isolated PostgreSQL database; every
other post-scrape phase remains explicitly unsupported.

Replay defaults to the accepted deterministic overrides, while explicit
option-parity profiles can run unchanged-scope discovery and the default-off
batched member-stat query shape with production skip/commit/DOP/cleanup choices
inside Tier-1 bounds. Output/comparison manifests bind the profile and still
declare `productionComparableTiming=false`; isolated timing cannot support a
production phase-wall claim.

The `fst.capture-package.v2` library adds a canonical
capture manifest, exact canonical catalog/support evidence, versioned
canonical response DTOs in bounded response shards, streaming ordered request
and scope descriptors, exact Tier-0 identity binding, and complete
scope/count/hash validation. Request rows bind shard-member offsets, lengths,
and hashes. Provider-success empties and exact event-not-found empties retain
distinct origin/completion values; all-unsupported/zero-request packages are
rejected. Its writer and
reader reuse Tier-0 atomic writes, path confinement, regular-file identity
checks, resume journal, checksums, root hash, and verifier. Final capture
closed-set validation runs after Tier-0 state refresh under the same package
lock as sealing, and content-addition guards are rechecked under that lock.
The numeric storage-admission policy returns unchanged committed state when it
rejects and labels counterfactual projections explicitly.

The same image now exposes a separate manual `--capture-only` entry point. It
is dispatched before `WebApplication`, hosted-service, Npgsql, schema,
worker-status, publication/freeze/cache/notification, path-generation,
cleanup, and ordinary-worker construction. It loads only the normal
authentication and transport configuration needed to fetch an exact provider
catalog and the configured full-scrape solo/band scope. Provider pages follow
the shared production pagination planner and may complete concurrently, then
are serialized in canonical order through the existing
authentication-refresh, resilient HTTP, pacing, cooldown, proxy, and
self-heal path. Capture parsing requires the complete typed provider envelope,
models event-not-found separately from HTTP success, and projects parsed
leaderboard models onto strict secret-screened DTO allowlists. The ordinary
worker parser and persistence behavior are unchanged.

The command performs no `StartScrapeRun`, publication allocation, freeze
transition, staging/snapshot/population/fingerprint/band/history/projection or
cache write, post-process, or client notification. It creates no production
candidate and has no schedule or overlap behavior. Exact catalog acquisition,
plan-complete page/scope descriptors, stable unique identities and dense
provider ranks, final catalog stability, final package size, same-device
future-write free-space reserve, and retained sealed-package count all fail
closed before atomic sealing. A root-wide no-follow admission lock prevents
concurrent captures from independently passing the final decision.
Interrupted attempts remain unsealed, and no package is deleted automatically.
Capture artifacts and transport scratch remain on the 4 TB FST drive. See
[Replay evidence artifacts](../architecture/replay-artifacts.md).

## Publication safety

The worker freezes public reads before candidate work, requires an exact
catalog token, skips full-data derived phases after an incomplete scrape,
validates publication-critical outcomes, prepares the generation, drains
readers, commits atomically, and notifies clients only afterward.

Role defaults intentionally differ:

- worker writes candidate/published sources and enforces completeness/writer/
  critical-phase gates;
- service owns live catalog/path promotion and serves live `/api/songs` and
  `/api/paths`;
- publication-bound consumers resolve captured path state through Phase A
  snapshots;
- publication read-context rollout remains disabled until every bound surface
  is generation-addressable.

A digest-owned max-score maintenance freeze is stricter than a normal scrape
freeze: covered publication-bound cache misses return `503`; operational-live
song and path routes remain available and never consult those publication
cache misses. After derived validation a complete cache swap, workflow completion, and
unfreeze commit together. Maintenance precompute uses only frozen-catalog
publication scopes and their captured populations for song keys and completion
denominators.

Precompute stages one published `internal:population-tiers:v1` row and one
top-10 per-song/per-instrument leaderboard payload from data already loaded
for leaderboard-all. Existing overview, composite, generic band,
registered-player, leaderboard-all, and song-band rows are reused by request
aliases rather than duplicated. `public-api:songs:v1` is no longer produced or
verified at publication commit; it remains only a rollout fallback that
population-tier hydration may read for older publications.

The `caches_staged` checkpoint and every
later pre-complete state make both staging tables immutable to ordinary cache
builders/writers; exact maintenance-owner access remains available for resume
and final publication. Resume and the final
source-locked transaction compare every staged key/ETag/JSON hash with durable
entry evidence before swap. The compatibility and generation tables swap in
one transaction: an injected generation insert failure preserves both old
current tables and both complete staging copies for retry, while success
empties staging. Disk staging disposal removes incomplete files/directories
after producer failure. API processes invalidate
response, path-maxima, and song caches and force a same-publication client
refresh.

The bounded publication-1302 service-only trial exercised this same
precompute/swap path without a scrape or worker. It staged 15,574 records,
completed the core precompute in 167.94 seconds, used zero PostgreSQL temp
bytes, and retained the previous generation. The trial was rolled back for an
API byte-parity issue outside the transaction boundary; atomic staging/swap
itself passed.

The repaired repeat service-only precompute completed in 210.03 seconds with
40/40 service and web API monitor ticks returning 200, zero waiting
locks/long queries, zero PostgreSQL temp bytes, and a 296.66 MB peak
free-space excursion. This accepts the current-publication service cache path;
it does not validate a worker-driven publication switch.

The held worker definition is updated to official merge image `2bc7e9f9` but
remains Created/offline. Its first publication-switch validation is deferred
to the next natural capacity-permitted scrape card.

## Physical snapshot generation routing

Snapshot reuse remains the first write-reduction gate: unchanged scopes retain
their prior published physical source and write no duplicate snapshot rows.
For changed scopes, `LeaderboardSpoolWriterFactory` ensures the exact
instrument/snapshot generation child exists before inserting.

The PostgreSQL helper is fixed to the nine supported instruments and validates
the resulting `FOR VALUES IN (snapshot_id)` bound. Concurrent batch writers
acquire one global generation-DDL advisory transaction lock in a separate SQL
statement before invoking the helper. The separate statement gives a waiter a
fresh `READ COMMITTED` catalog snapshot, while the global key serializes child
table and inherited-index naming across instruments. Creating a child takes an
exclusive lock on the instrument parent, so the helper call waits at most 2
seconds for it. A long concurrent snapshot query can hold the parent longer
(scrape `1827` lost a batch that way), so the worker retries lock timeouts
and deadlocks up to 10 attempts with a growing pause, about a minute in
total, before the flush fails. Before an instrument is
migrated, the helper detects its regular-table layout and returns without
mutation, so the same worker image is compatible across the rolling migration.
The helper checks active `retention_in_flight` and `restore_in_flight` holds
before returning or creating a generation and again after the DDL lock. When
the additive retention/drop schemas exist, all optional-table checks use
dynamic SQL behind `to_regclass`, preserving rolling startup before either
table exists. Committed DROP evidence prevents accidental hold release from
recreating a physically retired generation. Either fence fails with SQLSTATE
`55000`; a logically restored child becomes writable only after attestation
and finalization release its hold. Finalized-restore admission matches the
recorded OID, while relfilenode remains historical because supported physical
rewrites can change it. Existing unfenced, correctly attached children remain
idempotent.

The first post-Solo Bass validation attempt, scrape `1308`, exposed the prior
per-instrument lock boundary: concurrent first batches created generation
children for different instruments, and PostgreSQL selected the same truncated
inherited-index name, producing SQLSTATE `23505` in one 13-row Solo Bass batch.
The writer retained that page as a replay artifact, failed the candidate,
skipped post-scrape/publication work, unfroze reads on publication `98`, and
exited normally. Scrape `1309` then proved the global lock: all six generation
children were created, all `6,363` solo manifests and `2,121` band manifests
completed, writer failures remained zero, and publication `101` committed.
The failed `1308` candidate remains forensic evidence only.

All nine instrument roots are now generation-partitioned. Scrape `1310`
validated all nine writer paths: `8,484/8,484` manifests and
`605,239/605,239` persisted page statuses completed, writer failures remained
zero, every `1310` child matched its published-source row sum, and publication
`103` committed. Player and band notification runs completed, the
post-publication registration drain found no queued account, and the run-once
worker exited `0`. The production worker hold remains a separate operational
gate; the default-off report-only observer does not authorize unattended
destructive retention.

Fresh schemas also include an empty default child beneath every instrument.
Direct test/diagnostic inserts remain possible, while normal scrape writes
route to a named generation child. The operator-only DROP/restore tools remain
outside the worker. No worker code invokes their database functions, and no
automatic retirement is enabled. Quarantine/reattach now normalizes only the
exact target's existing PK and score index OIDs to full-operation-ID names;
logical restore constructs fixed restore-operation names from repository-owned
DDL. Neither path changes unrelated public indexes or the worker's ordinary
generation naming.

The first recurring-retention slice now keeps all archive/proof/drop behavior
out of the worker and the repository. After publication, unfreeze,
notifications, scores-changed broadcast, registration drain, and background
quiescence, `ScraperWorker` may run a bounded report-only observation when
`DatabaseMaintenance:SnapshotGenerationRetentionReportOnlyEnabled=true`.
Accepted and recovered publications enter a 128-item fail-closed FIFO keyed by
scrape/publication. Duplicate restart re-entry is harmless, later publications
cannot overwrite the head. Before requesting final background quiescence, the
worker uses one five-second-command-timeout aggregate query to classify
registration state. Runnable `pending`/`in_progress`/`deferred` backfill work
and safely re-admittable missing/error history work signal the registration
worker and receive an adaptive `250 ms`-to-`2 s`, 30-second drain window without
safe-point cancellation. If work remains, the FIFO stays durable and the next
scrape may proceed; no observation is recorded. Missing backfill state,
backfill `error`, unknown registration state, and malformed terminal
notification state bypass the wait and become immutable cycle blockers; the
FIFO removes that terminal head and proceeds to later publications. The option
is off by default.

The observer takes the registration mutation lock, centralized
service-maintenance lock, shared publication lock, and planner lock in that
order. It then captures exact child topology and liveness in one bounded
repeatable-read read-only transaction and compares the result with an
independent SQL oracle. Named publication source bindings require exact
preparation identity/count and canonical source-key hash agreement on both
independent reads. Both catalog paths inventory every numeric child's exact
root-index attachments, validity, readiness, cardinality, and unique/primary
attributes. Topology and nonterminal scrape blockers remain effective even
when a child is protected or a broken instrument has no numeric child.
Unnamed retained legacy publications are recorded in a separate immutable,
observation-hashed anomaly collection and do not block candidates or an
otherwise observed cycle. Planner version 3 also records an exact terminal,
unnamed failed publication as an anomaly when no named/resume/freeze/commit/
max-score/notification owner, live surface binding, cache/staging/catalog/path
row, scrape-staging work, or prepared/retained band relation remains.
Orphaned publication source rows remain counted warning provenance, while an
unreplayed writer failure still roots only its exact instrument/generation.
All publication/scrape identities, artifact/source/writer counts, and recovery
reasons remain in the observation hash. Unpointed building/ready/current
publications and genuinely recoverable, nonterminal, or malformed failed
publications remain fail-closed blockers. Existing planner-v1/v2 cycles remain
immutable. The observer never mutates legacy publication/source rows to remove
the warning, while newly produced generations keep the validated v1 retirement
path.
Disagreement is durable and produces zero candidates. The worker still has no
job, executable state, archive, detach, rename, drop, truncate, or
child-deletion path. The separately built operator tools do not alter this
runtime boundary. The planner is deliberately absent from
`PostScrapeOrchestrator.RunCleanupAsync`, which remains pre-publication and
best effort.

The five-cycle observation gate is accepted. Official scrape `1333` completed
cleanly and immutable cycle `13` for publication `157` has exact planner/oracle
sets, 111 candidates, 174 protected, zero blocked/global blockers, and
194,754,322,432 candidate bytes. Production continued normally into scrape
`1334`. No archive or DROP behavior exists in the worker. Destructive live use
advanced outside the worker to an independently approved DROP attempt, but
the database rejected it before DDL with `42703` because the empty
initial-revision operation table lacked semantic columns. No child was
dropped in that attempt. A later approved retry committed operation
`333ba4b9fb69dbc098d127f0008ec709`; the worker still owns no DROP or restore
execution path. Recovery is now the operator-only mandatory logical restore,
whose first plan attempt failed before mutation on canonical-file validation.
The corrective immutable tool authorization and tool-only repair package
remain entirely outside the worker; no scheduling, authorization, restore, or
automatic recovery command is added here.
See
[Snapshot generation retention safety](../database/SnapshotGenerationRetentionSafety.md).

## Legacy service-level retention planning

The service-level database maintenance worker may produce snapshot-retention
plans while rewrite execution remains disabled. Planning uses bounded
PostgreSQL catalog/statistics queries and does not scan snapshot partitions.
This whole-instrument estimator is not the generation-child oracle and its
rewrite option remains disabled.

Plans retain active, projection-source, rollback, publication-physical-source,
and policy-blocked IDs. Publication physical sources are limited to the scrape
IDs behind the current, previous, and working publication generations; stale
source maps for unnamed generations do not remain protected forever.
Missing protected-ID estimates, partial MCV coverage, unknown or negative
`n_distinct` semantics, stale row estimates, or row/byte reconciliation gaps
make the plan non-executable. In that state purge rows/bytes are withheld and
the full partition is treated as retained workspace. The later execution path
still requires its exact row-count preflight, free-space gate, advisory lock,
and explicit rewrite enablement.

On publication `1293`, the report-only path evaluated all nine snapshot
partitions in `94 ms`, emitted zero executable plans, held publication
`1293` unfrozen, and left the worker offline. Every partition was blocked by
missing protected-ID MCV estimates and incomplete/stale statistics; no rewrite
or metadata cleanup ran.

The exact pro-bass pilot is not a worker phase and cannot overlap a scrape or
post-processing pass. Its guards require the worker container held offline,
durable worker status offline/idle/stopped, no running scrape or phase attempt,
no working publication, unfrozen public reads, and zero worker backend or
target lock. The generic service retention setting and global `500 GiB` gate
remain unchanged. See the
[pro-bass pilot runbook](../database/ProBassSnapshotRewritePilot.md).

See [Scrape and publication flow](../architecture/data-publication-flow.md),
[CLI reference](../reference/cli.md), and
[VPN proxy pool](../operations/vpn-proxy-pool.md).

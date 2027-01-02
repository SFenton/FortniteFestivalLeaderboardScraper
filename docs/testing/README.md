---
status: canonical
owner: repository
last_verified: 2026-11-04
last_verified_commit: 47a29cee
sources:
  - FSTService.Tests/Unit/FrozenAcquisitionAbandonmentCommandTests.cs
  - FortniteFestivalWeb/e2e/specs/responsive/desktop-scroll-panels.spec.ts
  - FortniteFestivalWeb/__test__/utils/scrollViewport.test.ts
  - FortniteFestivalWeb/__test__/hooks/ui/useWheelHandoff.test.tsx
  - FortniteFestivalWeb/__test__/components/leaderboard/LeaderboardPaginationFooter.test.tsx
  - FSTService.Tests/FSTService.Tests.csproj
  - FSTService.Tests/coverage.runsettings
  - FSTService.Tests/Unit/PostScrapeOrchestratorTests.cs
  - FSTService.Tests/Unit/ScrapePhaseResolverTests.cs
  - FSTService.Tests/Unit/PhaseProgressCatalogTests.cs
  - FSTService.Tests/Unit/MaxScoreMaintenanceCommandTests.cs
  - FSTService.Tests/Unit/MaxScoreMaintenancePersistenceTests.cs
  - FSTService.Tests/Unit/MaxScoreMaintenanceScoreHistoryEvidenceTests.cs
  - FSTService.Tests/Unit/MaxScoreMaintenanceWorkflowTests.cs
  - FSTService.Tests/Unit/ScraperOptionsAndModelsTests.cs
  - FSTService.Tests/Unit/SnapshotGenerationRetentionSchemaTests.cs
  - FSTService.Tests/Unit/SnapshotGenerationRetentionPlannerTests.cs
  - FSTService.Tests/Unit/SnapshotGenerationRetentionSafePointQueueTests.cs
  - FSTService.Tests/Unit/SnapshotGenerationRetirementPlanTests.cs
  - FSTService.Tests/Unit/SnapshotGenerationQuarantineSchemaTests.cs
  - FSTService.Tests/Unit/SnapshotGenerationQuarantineToolTests.cs
  - FSTService.Tests/Unit/SnapshotGenerationDropSchemaTests.cs
  - FSTService.Tests/Unit/SnapshotGenerationDropToolTests.cs
  - FSTService.Tests/Unit/SnapshotGenerationRestoreAuthorizationTests.cs
  - FSTService.Tests/Unit/DatabaseRetentionMaintenanceServiceTests.cs
  - FSTService.Tests/Unit/DatabaseInitializerTests.cs
  - FSTService.Tests/Unit/ScraperWorkerStatefulTests.cs
  - FSTService.Tests/Unit/MetaDatabaseTests.cs
  - FSTService.Tests/Unit/InterruptedAcquisitionNormalizationTests.cs
  - FSTService.Tests/Unit/PublicationReadinessTests.cs
  - FSTService.Tests/Unit/PublicReadGateTests.cs
  - FSTService.Tests/Unit/NotificationServiceTests.cs
  - FSTService.Tests/Integration/ApiEndpointIntegrationTests.cs
  - FSTService.Tests/Unit/LeaderboardStagingTests.cs
  - FSTService.Tests/Unit/BandCurrentProjectionOptimizationTests.cs
  - FSTService.Tests/Unit/PlayerStatsTierPersistenceTests.cs
  - FSTService.Tests/Unit/PublicationApiResponseCacheServiceTests.cs
  - FSTService.Tests/Unit/PublicationApiResponseCacheMiddlewareTests.cs
  - FSTService.Tests/Unit/PublicationApiResponseCachePolicyTests.cs
  - FSTService.Tests/Unit/PublicationApiCacheBenchmarkTests.cs
  - FSTService/Scraping/Replay/TierZeroRegularFile.cs
  - FSTService.Tests/Unit/CapturePackageContractTests.cs
  - FSTService.Tests/Unit/CaptureOnlyModeTests.cs
  - FSTService.Tests/Unit/BandScrapePhaseTests.cs
  - FSTService.Tests/Unit/DeepScrapeTests.cs
  - FSTService.Tests/Unit/TokenManagerTests.cs
  - FSTService.Tests/Unit/ReplayContractTests.cs
  - FSTService.Tests/Integration/TierOneReplayIntegrationTests.cs
  - tools/postgres-tier1-replay-drill.test.mjs
  - tools/postgres-retire-ix-le-song-rank.test.py
  - tools/postgres-retire-redundant-band-projection-indexes.test.py
  - tools/postgres-pro-bass-snapshot-rewrite.test.py
  - tools/postgres-pro-bass-snapshot-rewrite-drill.py
  - tools/postgres-snapshot-generation-archive.test.py
  - tools/postgres-snapshot-generation-archive.test.sh
  - tools/postgres-snapshot-generation-archive-drill.py
  - tools/postgres-snapshot-generation-retirement-drill.sh
  - tools/postgres-snapshot-generation-retention-report-drill.py
  - FSTService.Tests/Unit/SnapshotGenerationRetentionOfflineTests.cs
  - FSTService.Tests/Unit/OfflineReportAttestationTests.cs
  - FSTService.Tests/Unit/OfflineReportCommandTests.cs
  - FSTService.Tests/Unit/SnapshotRetentionSchemaCommandTests.cs
  - FSTService.Tests/Unit/SnapshotRetentionSchemaInitializationTests.cs
  - FSTService.Tests/Unit/SnapshotRetentionSchemaDmlTests.cs
  - FSTService.Tests/Unit/SnapshotRetentionSchemaCombinedProofTests.cs
  - tools/snapshot_retention_deployment_parity.test.py
  - FSTService.Tests/Unit/PublicationPathArtifactTests.cs
  - FSTService.Tests/Unit/StartupPublicationReadOnlyStateTests.cs
  - FSTService.Tests/Unit/ReadinessHealthTests.cs
  - FSTService.Tests/Unit/RolloutReadOnlyRequestGuardTests.cs
  - tools/snapshot_retention_schema_proof.py
  - FSTService.Tests/Helpers/SharedPostgresContainer.cs
  - FSTService.Tests/Helpers/ControlledPostgresTestFixture.cs
  - FSTService.Tests/Unit/SnapshotGenerationRetentionRepairTests.cs
  - FSTService.Tests/Helpers/AuthenticatedPostgresScope.cs
  - FSTService.Tests/Unit/SnapshotGenerationRetentionAuthenticationTests.cs
  - FSTService.Tests/Unit/HostConnectionOwnershipTests.cs
  - tools/run-controlled-postgres-tests.py
  - tools/owned_postgres_auth.py
  - tools/owned_postgres_auth.test.py
  - tools/testdata/postgres-snapshot-generation-archive-csharp-fixture/Fixture.csproj
  - tools/testdata/postgres-snapshot-generation-archive-csharp-fixture/Program.cs
  - tools/testdata/postgres-snapshot-generation-archive-extra-volume.Dockerfile
  - tools/testdata/snapshot-generation-live-drop/
  - tools/FstSnapshotGenerationQuarantine/
  - tools/postgres-snapshot-generation-quarantine.sh
  - tools/FstSnapshotGenerationDrop/
  - tools/FstSnapshotGenerationRestoreAuthorization/
  - tools/postgres-snapshot-generation-drop.sh
  - tools/postgres-snapshot-generation-restore-authorize.sh
  - tools/postgres-snapshot-generation-restore.py
  - tools/postgres-snapshot-generation-restore.test.py
  - tools/postgres-snapshot-archive-retire.test.py
  - tools/postgres-snapshot-sparse-compact.test.py
  - tools/postgres-snapshot-sparse-compact-drill.py
  - tools/postgres-rank-history-retention-rewrite.test.py
  - tools/postgres-rank-history-retention-rewrite-drill.py
  - tools/postgres-snapshot-generation-drop-drill.py
  - tools/capture-snapshot-generation-drop-health.py
  - tools/capture-publication-route-contract.sh
  - FortniteFestivalWeb/package.json
  - FortniteFestivalWeb/playwright.config.ts
  - FortniteFestivalWeb/e2e/specs/accessibility/focus-appearance.spec.ts
  - FortniteFestivalWeb/e2e/specs/accessibility/view-all-headers.spec.ts
  - FortniteFestivalWeb/e2e/specs/browser/notification-rotation.spec.ts
  - FortniteFestivalWeb/playwright/gallery/main.tsx
  - FortniteFestivalWeb/nginx.conf
  - FortniteFestivalWeb/scripts/verify-embedded-bundle.mjs
  - FortniteFestivalWeb/src/components/notifications/MobileNotificationsModal.story.tsx
  - FortniteFestivalWeb/e2e/support/focusAppearance.ts
  - FortniteFestivalWeb/playwright.component.config.ts
  - FortniteFestivalWeb/playwright.publication.config.ts
  - FortniteFestivalWeb/.node-version
  - FortniteFestivalWeb/performance-budgets.json
  - FortniteFestivalWeb/scripts/check-performance-budgets.mjs
  - FortniteFestivalWeb/scripts/check-coverage-ignores.mjs
  - FortniteFestivalWeb/scripts/generate-manual-image-variants.mjs
  - FortniteFestivalWeb/scripts/generate-theme-css.mjs
  - FortniteFestivalWeb/scripts/shared-package-boundary-plugin.mjs
  - FortniteFestivalWeb/e2e/README.md
  - .github/workflows/publish-image.yml
  - .github/workflows/web-performance.yml
  - .github/workflows/web-playwright-nightly.yml
  - tools/check-docs.mjs
  - .fenton/repo.json
  - .fenton/policy.json
  - tools/fenton-platform.py
  - tools/fenton_platform_test.py
  - tools/check-coverage-ignores.test.mjs
  - tools/fst-worker-compose-guard.test.mjs
  - tools/fst-worker-dual-lane-runonce.test.mjs
update_triggers:
  - Test runners, scripts, projects, coverage gates, CI, or documentation checks change.
---

# Testing and validation

Use the smallest command that proves the changed behavior.

## Service

```bash
dotnet test FSTService.Tests/FSTService.Tests.csproj
dotnet build FSTService/FSTService.csproj -c Release
```

The service suite uses xUnit. Integration coverage includes hosted-role
selection, API route classification, publication contracts, persistence, and
worker behavior. CI enforces the repository's service coverage gate.
Database initializer readiness tests use a one-minute cancellation bound:
initializer exceptions still propagate, while the larger bound prevents
coverage instrumentation and concurrent per-test PostgreSQL setup from turning
runner scheduling latency into a false `TaskCanceledException`.
The CI coverage step has a 120-minute ceiling and uses a 15-minute
no-completion hang detector; its test sequence is uploaded without process
dumps when a hang is detected.

Focused registered-band correctness and progress validation:

```bash
dotnet test FSTService.Tests/FSTService.Tests.csproj -c Release \
  --filter 'FullyQualifiedName~RegisteredLookupGraceTests|FullyQualifiedName~RegisteredPlayerBandDiscoveryOrchestratorTests|FullyQualifiedName~RegisteredBandProcessingOrchestratorTests|FullyQualifiedName~PostScrapeOrchestratorTests|FullyQualifiedName~DurablePhaseProgressSinkTests|FullyQualifiedName~ScraperOptionsAndModelsTests|FullyQualifiedName~ResilientHttpExecutorTests'
```

This covers the atomic `P/A/I/C/F` state and no-lost-wakeup observation,
conservative grace policy boundaries, deterministic idle/hard deadline races,
caller cancellation and typed partial-result preservation, exact lookup
checkpoint progress, attempted-subject fairness, retryable exact
invalid-leaderboard handling, adaptive-limiter cleanup, durable configuration
identity, option validation, and the unchanged resilient HTTP cancellation
contract.

Focused scrape acquisition checkpoint and restart-resume validation:

```bash
dotnet test FSTService.Tests/FSTService.Tests.csproj -c Release \
  --filter 'FullyQualifiedName~MetaDatabaseTests|FullyQualifiedName~DatabaseInitializerTests|FullyQualifiedName~ScraperWorkerTests|FullyQualifiedName~ScraperWorkerStatefulTests'

node --test tools/fst-worker-compose-guard.test.mjs
node --test tools/fst-worker-dual-lane-runonce.test.mjs
```

This proves idempotent bounded schema initialization, atomic persistence of all
four acquisition totals plus the exact versioned solo-scope count/fingerprint,
scrape-bound complete-solo manifest reads, catalog ownership, exclusion of band
and other-scrape manifests, rejection of missing/reduced/mismatched scope and
partial/negative/overflowed or drifted metrics, checkpoint calls only after all
orchestrator gates, non-synthetic legacy completion, reuse of persisted values
in the resumed result, early rejection when any canonical solo `Scraper:Query*`
flag is disabled for resume post-processing, explicit full-worker host refusal
for `scrape-resume` guard paths (`ApiOnly`, disabled scraper worker, and
registration-sync-only), and removal of operator-supplied metric estimates
from guard admission.

Focused interrupted-acquisition normalization validation:

```bash
dotnet test FSTService.Tests/FSTService.Tests.csproj -c Release \
  --filter 'FullyQualifiedName~InterruptedAcquisitionNormalization'
```

This PostgreSQL-backed suite proves the read-only shared-fence check, exact
exclusive-fence/row-lock execution, two-field-family mutation boundary,
official acquisition-failure readiness handoff, idempotency, and rejection of
missing/malformed/attempt-2/multiple attempts, foreign operations, replacement
workers, pointer/checkpoint/generation/freeze/source-mapping drift, active
worker queries, waiting/advisory locks, newer scrape state, and missing schema.
Deterministic PostgreSQL-backed race hooks prove that replacement workers and
newer attempts introduced between exact-state and official-readiness proof
fail closed for both first execution and an already-normalized retry. The
entrypoint test also proves one JSON document on stdout and no schema or
hosted-service initialization.

The same suite also covers the separate frozen-acquisition abandonment path:
an exact obsolete acquisition phase plus an offline replacement worker,
unchanged published rows/worker/catalog/bindings, atomic phase/scrape/generation
failure and freeze release, retained candidate artifacts, refusal of repeated
execution, phase/freeze/worker/pointer/generation drift, publication-fence
contention, raced worker replacement and rollback on failed terminal proof.
Include `FullyQualifiedName~FrozenAcquisition` for the strict command-parser
tests. Both real entrypoints prove a single stdout JSON object and no schema
or hosted-service initialization on a missing-schema refusal.

Focused snapshot-retention policy validation:

```bash
dotnet test FSTService.Tests/FSTService.Tests.csproj -c Release \
  --filter 'FullyQualifiedName~DatabaseMaintenanceDryRunReporterTests|FullyQualifiedName~DatabaseRetentionMaintenanceServiceTests'
```

This proves current, previous, and working publication physical source IDs are
protected through the publication-generation-to-scrape mapping, while stale
source maps for unnamed generations do not remain protected forever.
It also keeps the legacy instrument-rewrite tests on an explicit regular
partition and proves the generic retention service skips a generation-
subpartitioned root rather than rewriting or deleting its children.

Focused plan-only retirement control-plane validation:

```bash
dotnet test FSTService.Tests/FSTService.Tests.csproj -c Release \
  --filter 'FullyQualifiedName~SnapshotGenerationRetirementPlanTests|FullyQualifiedName~SnapshotGenerationRetentionSchemaTests|FullyQualifiedName~DatabaseInitializerTests'

dotnet publish \
  tools/FstSnapshotGenerationRetirement/FstSnapshotGenerationRetirement.csproj \
  -c Release

bash -n \
  tools/postgres-snapshot-generation-retirement.sh \
  tools/postgres-snapshot-generation-retirement-drill.sh
```

The tests prove default-off initialization, unchanged report-only schema bytes,
exact code/database authorization, fixed search path, largest-first selection,
Solo Bass `1308` exclusion, concurrent idempotency, immutable policy/target/
event evidence, publication/planner fencing, exact attached-partition catalog
validation, stale-cycle/catalog supersession, microsecond timestamp
canonicalization, post-cycle hold/writer/running-worker liveness roots, bounded
transaction settings, completed-or-disabled notification parity, schema
fingerprint/trigger-enable checks, expiry, budget deactivation, and operator
deactivation. They do not claim archive, cleanup, or destructive execution
coverage because those commands do not exist in this slice.
After committing the candidate, run the network-none drill described in
[the control-plane guide](../database/SnapshotGenerationRetirementControlPlane.md)
to exercise the clean-tree identity gate and published single-file wrapper.

Focused offline report validation:

```bash
dotnet test FSTService.Tests/FSTService.Tests.csproj -c Release \
  --filter 'FullyQualifiedName~SnapshotGenerationRetentionPlannerTests|FullyQualifiedName~SnapshotGenerationRetentionSchemaTests|FullyQualifiedName~SnapshotGenerationRetirementPlanTests|FullyQualifiedName~OfflineReportCommandTests'

dotnet publish \
  tools/FstSnapshotGenerationRetentionReport/FstSnapshotGenerationRetentionReport.csproj \
  -c Release

python3 tools/postgres-snapshot-generation-retention-report-drill.py \
  --work-root artifacts/offline-retention-report-drills/<new-run> \
  --run-focused-tests
```

The drill requires an FST-drive worktree and creates only its own PostgreSQL
17 network-none scope. It pins the real single-file wrapper, persists a
genuine cycle, proves source/worker/publication parity and idempotency, rejects
online-worker/forbidden-command admission, and removes owned PGDATA, socket,
and containers.

Authenticated fresh-connection validation (separate from trust/socket tests):

```bash
python3 tools/run-controlled-postgres-tests.py --mode focused \
  --work-root artifacts/offline-retention-report-repair/<new-auth-matrix> \
  --filter 'FullyQualifiedName~SnapshotGenerationRetentionPlannerTests|FullyQualifiedName~SnapshotRetentionSchema|FullyQualifiedName~OfflineReport|FullyQualifiedName~SnapshotGenerationRetentionSchemaTests|FullyQualifiedName~HostConnectionOwnershipTests|FullyQualifiedName~RetentionConfigurationReloadTests'

python3 -B tools/owned_postgres_auth.test.py

python3 tools/postgres-snapshot-generation-retention-report-drill.py \
  --work-root artifacts/offline-retention-report-drills/<new-auth-reporter> \
  --scram-tcp

python3 tools/postgres-snapshot-generation-retention-report-drill.py \
  --work-root artifacts/offline-retention-report-drills/<new-auth-schema> \
  --scram-tcp --schema-only-repair
```

`AuthenticatedPostgresScope` creates a disposable SCRAM role with a nonempty
random password held only in process memory. It does not inherit security-info
persistence from legacy fixture configuration. Tests explicitly prove default
`PersistSecurityInfo=false`, sanitized data-source output, failed sanitized
reconstruction, successful direct/factory authentication, unchanged fresh
backend/timeouts/v2 proof, wrong-password refusal, and real authenticated
offline identity/fence/oracle/persistence/idempotence. Disposal and injected
post-commit failures require exact-cycle/ended-owner reconciliation; failed
authentication or unresolved ownership retains uncertainty. Missing dedicated
offline factories refuse before connection. Ordinary worker planner behavior
and source SQL remain unchanged.

The executable `--scram-tcp` lane binds only loopback and replaces owned host
rules with SCRAM. No plaintext password enters SQL, Docker configuration or a
password file. Private administration supplies only a SCRAM verifier with
statement/parameter logging suppressed. In-memory stdout/stderr capture and
runtime sentinel scans cover JSON/console/TRX/PostgreSQL artifacts; sentinels
and full credential strings are never written into evidence. The runner
allowlists noncredential environment keys instead of copying operator
credentials. The existing `--run-focused-tests` drill option is a separate
trust/socket regression lane and excludes authenticated-role tests; use the
controlled TCP runner for the latter.

Source-preserving deployment validation:

```bash
python3 tools/run-controlled-postgres-tests.py --mode focused \
  --work-root artifacts/offline-retention-report-repair/<new-schema-matrix> \
  --filter 'FullyQualifiedName~PublicationPathArtifactTests|FullyQualifiedName~PublicationPathPromotionTests|FullyQualifiedName~SnapshotRetentionSchemaCommandTests|FullyQualifiedName~SnapshotRetentionSchemaInitializationTests|FullyQualifiedName~SnapshotRetentionSchemaDmlTests|FullyQualifiedName~SnapshotRetentionSchemaCombinedProofTests|FullyQualifiedName~SnapshotGenerationRetentionSchemaTests|FullyQualifiedName~DatabaseInitializerTests|FullyQualifiedName~HostedWorkerModeResolverTests|FullyQualifiedName~StartupPublicationReadOnlyStateTests|FullyQualifiedName~ReadinessHealthTests|FullyQualifiedName~RolloutReadOnlyRequestGuardTests|FullyQualifiedName~PublicationRecoveryCoordinatorTests'

python3 -B tools/snapshot_retention_deployment_parity.test.py

python3 tools/postgres-snapshot-generation-retention-report-drill.py \
  --work-root artifacts/offline-retention-report-drills/<new-schema-proof> \
  --schema-only-repair
```

The matrix compares complete binding JSON/SHA-256 and `built_at` across first
and repeated full initialization for nonlegacy and already-recorded legacy
provenance. It covers missing current-binding bootstrap, intentional old
manifest upgrade, no future/malformed downgrade, strict CLI exclusivity,
early dispatch before replay/dotenv/hosting, cancellation, incompatible-worker
and schema/registration-lock refusal, and no prerequisite creation in an empty database.
Runtime deliberate rebinding remains covered by the existing path tests.
Hostile `public` catalog/function shadows, including a preferred concrete
`format` overload, cannot hijack dedicated DDL under exact
`pg_catalog,public` resolution. Current/working invalid bindings produce
stable source-preserving CLI refusals; previous invalid bindings produce
structured warnings and permit normal startup. Runtime release readiness still
rejects invalid current data.

Dedicated DML tests require the exact empty allowlist, a fresh unpooled
single-transaction backend, enabled PG17 statistics, zero entry baseline and
pre-commit insert/update/delete totals. Reusing a pooled backend must not
contaminate proof with earlier pending work. Injected insert/update/delete
statements and a retention-like unreviewed table refuse and roll back both
rows and missing schema objects. A test-only DDL hook exercises structured
CLI refusal without adding any production selector.

Combined-proof tests cover same-line, multiline, comment-separated and
DO-body static mutation detection, including TRUNCATE and relation COPY FROM.
Same-transaction hooks truncate/rewrite/rename a source table, copy rows from
STDIN and refresh a materialized heap; refusal must restore exact rows and
identities. Inventory tests cover all user schemas, partition parents/leaves,
materialized and foreign metadata, system/temp exclusions and exact retention
name exclusions (not prefixes).

Commit hooks distinguish precommit failure/explicit rollback from a real
server commit followed by simulated client acknowledgement loss. The latter
must exit nonzero with null committed state and possible schema/proof
identities while the committed fixture schema remains visible. Artifact
tests reject version-1, missing/changed identity and null/uncertain commits
even when other source snapshots match.

The concurrency case uses the real registration coordinator. Its shared
writer queues behind the initializer's exclusive registration lock, cannot
touch a selected profile during the transaction, and proceeds after commit.
The initializer still reports zero DML; later ambient row work/cumulative
telemetry is distinguishable rather than attributed to it. Artifact tests
accept delayed cumulative counter changes only with a valid causal proof
and exact actual source state; missing/tampered proof or row/schema/topology/
control drift rejects.

Startup tests prove pre-pool selection, selection-fence ownership/loss,
read-only PostgreSQL/auxiliary connection policy, no writer construction,
mutation/recovery/registration/selected-profile suppression, and sticky
read-only state even after a fixture repairs the database. Transient persisted
load failures must retry completely rather than marking a partial load ready.
They also cover eager source resolution without circular DI, release before
an 11-second pipeline delay, and bounded refusal while a publication writer
holds conflicting locks. Source-order checks pin eager resolution immediately
after host build and preserve one-shot/schema exemptions. HTTP health tests
require read-serving `Healthy`/200 with explicit structured detail while
unrelated `Degraded`/`Unhealthy` remains 503. Previous-warning tests retain
current rows/reads while rejecting previous path reads, current pinning and
stale-preparation reuse; working cutover separately revalidates old/future
manifest versions through `VerifyPreparedPathArtifacts`.

The network-none repair drill invokes the actual service command, compares
all non-retention table row hashes/identities and schema definitions,
retains cumulative counters as explicitly non-causal telemetry, installs
statement-level source-write traps, and captures
publication/path/catalog/control state. It proves both a missing retention
constraint/receipt-table upgrade and a repeat against the current schema.
`--baseline-service <FST-drive-FSTService.dll>` plus
`--baseline-service-sha256 <sha256>` optionally reproduces the old full
initializer's mutation with an independently pinned binary. Its reset applies
only to that disposable fixture; it is never a production repair.
Four actual full `--initialize-schema-only` process launches must also retain
all non-retention table rows/hashes and schema, not just path
binding bytes. The proof catches and rejects no-op compatibility writes to
catalog, publication-generation and disabled-notification state through
fixture-only AFTER-row DML and BEFORE-TRUNCATE traps, not cumulative counters.
Zero-row statements and conflict-do-nothing remain legal. Logical-schema
arrays sort exact definitions rather than incidental catalog
OID order, while source table OIDs/relfilenodes remain exact invariants. Separate
actual CLI cases require visible structured refusals for future, malformed
and invalid-ready bindings with their exact rows unchanged. Dedicated CLI
runs must emit the committed causal proof; a separate actual executable
invocation injects DML through a fixture event trigger and requires refusal/
rollback with unchanged source rows.
Actual CLI TRUNCATE and heap-rewrite hooks also require identity-drift
refusal and source rollback with the combined version-2 proof.
The actual ordinary service additionally runs current-ready/inexact-catalog,
current-ready/missing-catalog and invalid-working cases. It must serve exact
persisted GET/cache bytes in explicit degraded mode, reject mutation attempts,
construct no expected hosted writer, and preserve all non-retention row hashes
while recording counter telemetry without using it for acceptance. Degraded mutation refusal is not misclassified as a rollout
violation. Owned service process groups, backend sessions and HOME/XDG/data
paths are removed before the fixture is cleaned.
Docker logging remains disabled and all PGDATA, sockets, logs and scratch
remain on the FST drive, with exact cleanup and checksums.
Fixture readiness uses the main postmaster's loopback TCP listener, not the
entrypoint's temporary Unix-socket initialization server. Failed owned commands
retain sanitized stdout/stderr as failure evidence before cleanup.

If a shared host exhausts its per-user inotify instance quota while the
integration suite constructs API hosts, use the process-local
`DOTNET_USE_POLLING_FILE_WATCHER=1` setting for that validation run and record
it with the evidence. This keeps file-change watching enabled without
changing kernel limits or production configuration; it does not waive a
failed test.

For resource-isolated development, `--hold-for-tests` exposes only
nonsecret `runtime.json` scope/transport metadata. The existing test helper can
use `FST_TEST_POSTGRES_CONNECTION_STRING` plus `FST_TEST_POSTGRES_SCOPE`;
it verifies the exact FST-drive short Unix socket, fixed disposable database
and role, PostgreSQL 17, and matching server scope before creating any test
database. Never point this override at production. Keep the connection string
only in the child environment, never output or an artifact. After validation,
`continue.requested` finishes the real wrapper proof and cleanup;
`stop.requested` cleans up without claiming proof success.

This Unix-socket override is not a TCP/container-binding fixture. Use the
ordinary supported TCP fixture for the full service suite and stored-rank/
Tier-1 transport contracts:

```bash
python3 tools/run-controlled-postgres-tests.py --mode full \
  --work-root artifacts/offline-retention-report-repair/<new-full-run>
```

The runner leaves `FST_TEST_POSTGRES_CONNECTION_STRING` unset, disables Ryuk,
binds only loopback ports, and configures `FST_TEST_PGDATA_ROOT` plus an exact
resource scope. Both the primary and second-cluster fixture use owned
FST-drive PGDATA/socket binds. Docker logging is disabled; PostgreSQL writes
its logs under the owned FST-drive bind. Each fixture records its actual
container ID, logging configuration, mounts and loopback ports at startup,
including short-lived second-cluster fixtures. The runner seals log hashes,
device/path inventory, console/TRX evidence and final cleanup state.
The inventory distinguishes requested port bindings from the actual assigned
loopback port and records PostgreSQL identity. The different-cluster fixture
completes primary initialization before starting its clone, so simultaneous
container PID/time namespaces cannot invalidate the distinct-identity premise.
It explicitly removes all scoped containers, volumes and scratch. No default
Docker PGDATA or unproven Docker-log placement is permitted.

`--mode comparison` runs exactly the eight transport-dependent cases twice at
base `880802ec` and twice at the candidate under identical environment and
resource plumbing. The extracted base lives at
`artifacts/offline-retention-report-repair/base-880802ec`; only the shared
resource factory and two constructor substitutions may overlay that base.
Record the overlay hash and compare candidate outcomes rather than weakening
transport guards. `--mode focused --filter <selector>` uses the same controlled
fixture for targeted checks.

The offline tests cover every admission surface, current-cycle revalidation,
real oracle agreement/mismatch/failure, bounded canonical-lock contention,
mutable-state races, cancellation, source-DML refusal, schema drift/no repair,
role/RLS visibility, and additive schema migration without changing existing
report rows or hash chains. Uncommitted source is explicitly content-pinned;
this does not relax the older retirement policy tool's clean-tree gate.

Repair coverage additionally proves cross-kind orderings and duplicate
refusal, exact deferral/cycle constraints and upgrade idempotency, deployed
configuration disablement, database-scoped schema contention, bounded
publication convoy release, explicit budget rollback/timing, loader/decoy
environment rejection, and authoritative committed-success cleanup recovery.
Production-scale acceptance remains a separate promotion gate. The adjudicated
next measurement is a bounded live offline-report canary after reviewed
deployment and the external idle-stop gates, not a capacity-risking full
physical duplicate. Neither the small fixture nor a partial restore
establishes that production budget.

Final hardening coverage includes direct-binary fake-Git/PATH refusal,
pre-migration legacy-writer exclusion, cached worker-option restart semantics,
and a deterministic cross-connection marker proving the first repeatable-read
snapshot follows every canonical fence lock. When prior fixture evidence lacks
logging/storage proof, run only the affected tests and ordering/fixture drill
at a production-idle and headroom-safe time; do not silently reuse incomplete
evidence or compete with the active scrape.
Lock inventory compares both unsigned 32-bit halves of PostgreSQL advisory
keys, including negative hash-derived keys. The CLI smoke explicitly removes
its process/runtime scratch and checks labeled volume absence before sealing;
build/native-extraction caches and recorded decoy inputs remain separate
retained artifacts on the FST drive.

Pro-bass pilot structural and isolated lifecycle validation:

```bash
bash -n \
  tools/postgres-pro-bass-snapshot-rewrite.sh \
  tools/postgres-pro-bass-snapshot-rewrite-drill.sh

PYTHONDONTWRITEBYTECODE=1 \
  python3 tools/postgres-pro-bass-snapshot-rewrite.test.py

mkdir -p artifacts/pro-bass-pilot-drills
tools/postgres-pro-bass-snapshot-rewrite-drill.sh \
  --work-root "$PWD/artifacts/pro-bass-pilot-drills/<utc-run>" \
  --image postgres:17 \
  --purge-rows 300000 \
  --retained-rows 30000
```

The unit suite locks the production planning-query shape: recursive
leading-index `MIN(snapshot_id)` probes, metadata-only ownership joins,
protected-only fingerprints, no `GROUPING SETS`, no parallel gather, and a
256 MB PostgreSQL temp-file limit. Production stages also require the exact
checksummed verified-live-archive input. This prevents planning-only work from
rehashing all historical rows or consuming the FST emergency reserve.

The drill must report exact archive/restore distribution, content-hash and
full catalog parity, successful
rename-back rollback, successful separate final drop, matching fingerprints,
immediate filesystem reclaim, removed transient containers/PGDATA, retained
archives, and truthful archive/build/swap/rollback recovery after simulating a
missing terminal acknowledgement. It also zeroes copy evidence and truncates
swap evidence after repatriation, then requires catalog-driven scratch
restoration and original rollback. Its measured profile must contain at least
100,000 total and 10,000 retained rows before production capacity planning
accepts it. It is isolated evidence only and never authorizes a production
rewrite.

The final-drop lane also runs `repatriate` and must end with the accepted
partition/catalog in `pg_default`, no scratch-retired relation, and no
temporary tablespace. Unit tests cover dual-filesystem capacity arithmetic,
mount/device/path fencing, repeated cancel-to-terminate emergency handling,
atomic evidence publication, malformed-evidence rejection, archive
distribution/catalog tampering, repatriation dependencies, and final scratch
cleanup.

The production-derived archive restore additionally records one rejected and
one accepted ordering. Restoring parent indexes before archived child indexes
must fail on the duplicate child primary key. Restoring child
table/data/indexes while detached and attaching afterward must produce
`308,536,699` rows, 125 snapshot IDs, exact child catalog/checksum parity, zero
validation temp bytes, exact per-snapshot content fingerprints, full canonical
catalog parity, and complete restore-PGDATA cleanup.

Snapshot-generation schema/write routing:

```bash
dotnet test FSTService.Tests/FSTService.Tests.csproj -c Release \
  --filter 'FullyQualifiedName~SnapshotGenerationPartitionTests|FullyQualifiedName~LeaderboardSpoolWriterTests'
```

This proves fresh instrument partitions are subpartitioned by `snapshot_id`,
default children exist, the fixed ensure helper is idempotent and rejects
unknown instruments, rows route to the exact generation child, and the spool
writer invokes the helper before snapshot insertion. It also proves an exact
generation-child drop removes only that snapshot while another generation,
its two index attachments, and the empty default child remain intact. This
does not substitute for the separately required recurring archive-before-drop
retention package.

Snapshot archive retirement (`tools/postgres-snapshot-archive-retire.py`,
including its automatic mode) has hermetic unit tests for identity parsing,
liveness eligibility, lock-bounded detach, the network-bound window allow-list,
cycle binding, transient deferral, the `AUTO_DISABLED` tripwire, and 24-hour
archive pruning (aged finished archives only, kept `swapped` archives,
disable-file and dry-run no-ops, restore refusal after deletion):

```bash
PYTHONDONTWRITEBYTECODE=1 python3 tools/postgres-snapshot-archive-retire.test.py
PYTHONDONTWRITEBYTECODE=1 python3 tools/postgres-snapshot-sparse-compact.test.py
# Isolated end-to-end compaction drill (throwaway postgres:17, never production)
python3 tools/postgres-snapshot-sparse-compact-drill.py \
  --work-root /mnt/docker-storage/Docker/FestivalServiceTracker/fst-data/evidence/sparse-compaction-drill-<run>
```

The rank-history retention rewrite (`tools/postgres-rank-history-retention-rewrite.py`)
has unit tests for its swap and rollback SQL, scope names, lock-timeout retries,
and window refusal. Its drill seeds a throwaway `postgres:17` with the
production rank-history shape and runs build, a write between build and swap,
swap, one rollback, archive, and drop, checking kept rows, partition and BRIN
attachment, and retention state:

```bash
PYTHONDONTWRITEBYTECODE=1 python3 tools/postgres-rank-history-retention-rewrite.test.py
PYTHONDONTWRITEBYTECODE=1 python3 tools/postgres-rank-history-retention-rewrite-drill.py
```

Sparse compaction unit tests cover per-song and whole-child liveness blockers,
OID-keyed object names, replacement DDL that mirrors the parent indexes and
partition bound, lock-bounded swap retries, and dense/small skips before any
archive. The drill proves plan selection, a catalog-only swap with adopted
indexes, partition pruning, the archive restore drill, refusal on a non-empty
DEFAULT partition with nothing left behind, exact-fingerprint
rollback, refusal of a repeated rollback, and re-compaction that keeps a newly
live song.

Snapshot-generation DROP and logical-restore validation:

```bash
dotnet test FSTService.Tests/FSTService.Tests.csproj -c Release \
  --filter 'FullyQualifiedName~SnapshotGenerationDrop|FullyQualifiedName~SnapshotGenerationQuarantine|FullyQualifiedName~SnapshotGenerationPartition'

bash -n \
  tools/postgres-snapshot-generation-drop.sh \
  tools/postgres-snapshot-generation-restore.sh

PYTHONDONTWRITEBYTECODE=1 \
  python3 tools/postgres-snapshot-generation-restore.test.py

tools/postgres-snapshot-generation-drop-drill.py \
  --work-root /mnt/docker-storage/Docker/FestivalServiceTracker/fst-data/evidence/snapshot-generation-drop-drills/<new-run>
```

The focused .NET coverage proves the quarantine recreation guard, additive and
immutable evidence schema, exact private-child DROP, retained hold/DEFAULT
fence, Q1/Q2 chronology, no-cycle-advance and soak gates, dependency rollback,
seven-lock exclusion, commit-state confirmation, and logical reattachment with
a new physical identity. It also reproduces the live rotation name collision,
the mirror quarantine-direction collision, and a pre-change Q1 repair; verifies
full-operation PK/score names, PK-constraint rename, exact table/index
OID/relfilenode preservation, automatic root/top relinking, immutable mapping
evidence, full transactional rollback on a derived-name collision, and no
strong reattach lock on unrelated tables/indexes. Name-insensitive semantic
tests accept independently hashed archives and leaf-name-only changes while
rejecting sort/shape or physical topology drift. Final DROP-boundary tests
reject wrong index name, OID, relfilenode, role, and extra/missing indexes
without DROP evidence or relation residue. Archive tests prove
`manifest.catalog.sha256` directly matches the checksum-authenticated
`catalog.json`, even if all package/proof checksum files are recomputed around
a false manifest digest. Static tests preserve the original quarantine
binary's no-DROP contract and require the DROP wrapper to run a prebuilt
SHA-256-verified assembly whose emitted dependency graph contains neither
`Docker.DotNet` nor the FST service host.

Production-shaped catalog fixtures cover cycle-14 string relation
OID/relfilenode fields without optional metadata and cycle-16 string
opclass/collation arrays with optional metadata. They prove rename-only
semantic equality despite different raw catalogs/archive hashes and reject
signed, whitespace-padded, leading-zero, out-of-range, and noncanonical
numeric strings. Separate regressions keep counts, key attnums, and index
options number-only.

Rolling-schema tests downgrade empty current tables to the exact initial live
drop/restore operation shapes, run `EnsureSchemaAsync` twice, and verify all
16 evolved columns, exact types/nullability, rebuilt validated
hash/identity constraints, unchanged companion-table schemas, all six
functions, and zero evidence rows. Separate committed DROP and restore
fixtures prove a missing semantic column raises `55000` and leaves the
nonempty pre-semantic row and old constraint shape unchanged.

Cross-language canonical-file coverage writes a real sealed
`SnapshotGenerationDropPlan` with the C# canonical writer, including
`DateTimeOffset` `+00:00`, nested records, omitted nulls, and escaped
plus/apostrophe/safety characters, then invokes Python validation. Python
fixtures reject nested tampering, duplicate keys, top-level reordering,
out-of-string whitespace, identity edits/missing identity, malformed or
non-object JSON, and trailing data. A fully mocked read-only restore-plan
reproduction validates both canonical DROP plan/report bytes and reaches
restore-plan emission without production access.

Repair authorization tests cover deterministic IDs, immutable/idempotent
authorization, conflicting evidence, wrong pin/actor/state/fence/hold,
tool-only package exact-set enforcement, empty restore-table migration with a
committed DROP, nonempty fail-closed behavior, pinned restore compatibility,
replacement rejection without authorization, exact executing-tool SQL
consumption, a second authorization for a distinct replacement hash, and
authorized attestation/finalization. Python coverage exercises both pinned and
authorized shared resolvers, verifies `restore.py` has no authorization
command, and rejects the reserved `authorization` SQL alias.

A PostgreSQL-backed regression seeds a committed disposable DROP and
authorization, asks the actual H4 Python module to emit its shared lookup SQL,
then executes those exact bytes through PostgreSQL and verifies the returned
authorization/drop/plan identity. Because plan builds through the resolver and
restore, confirm, attest, and finalize all validate the same digest-covered
plan through that resolver, this covers the lookup used by all five commands
without a mocked SQL parser.

H5 Python regressions decode SHA-pinned deterministic gzip/base64 copies of
the exact live Q2 `catalog.json` and `archive.toc`. They prove the
operation-scoped `sgqi_*` PK/score definitions with canonical decimal-string
opclass/collation OID arrays pass fixed PostgreSQL-17 validation, select only
the four exact child TOC entries, and retain the accepted logical index-shape
hash. Mixed integer/string attachment-chain representations compare after
normalization; semantic drift still rejects. Malformed lanes cover booleans,
signs, whitespace, leading zeroes, fractions, exponents, zero opclass OIDs,
and values above `uint32`. Counts, options, and key attnums remain strict JSON
integers. An authorized end-to-end plan fixture uses the real Q2 catalog/TOC
shape and reaches plan/list emission without production access. PostgreSQL
coverage also proves three unused replacement-tool authorizations can coexist
for the exact DROP.

Post-restore continuation coverage proves the separate C# evidence tool has
only confirm/attest/finalize commands and a dependency graph containing no
physical restore/drop host, FST service, or Docker library. Package tests
enforce the exact read-only runtime/evidence/diff/source/test/preflight file
set and reject symlinks or extras. PostgreSQL tests cover deterministic
continuation authorization IDs, DB-computed canonical-evidence hashes,
idempotency, conflicting predecessor/tool/route/actor evidence, immutability,
same-authorization attestation/finalization, rollback-preserved hold/trigger,
and unknown-commit confirmation.

Temporal-bridge tests synthesize the exact `117/100/100/17` midnight shop
rotation without committing production response bodies. They require removed
songs to equal the baseline `leavingTomorrow` set, unchanged overlaps,
catalog-derived arrival/departure metadata and URLs, empty new-song state, one
UTC midnight, a matching pre-/post-midnight `lastUpdated` transition, exactly
one historical route difference, and a separately strict stabilized pair
whose shop refresh timestamp is unchanged. Negative cases cover duplicate
IDs, a second route difference, changed cardinality, unannounced departures,
catalog or overlap drift, new leaving flags, refresh timestamps outside the
boundary, and zero or multiple UTC-midnight boundaries. Build-evidence tests
reject image and worktree-state tampering; shared-middle tests reject a
historical candidate that is not the stabilized baseline.
Stabilization tests also reject the same manifest, missing capture time, and
reversed capture order. Package tamper coverage changes a valid build identity,
recomputes the outer package manifest and checksum tree, and still requires
runtime/build cross-link validation to reject it.
Restore-scope coverage models PostgreSQL custom-archive TOC syntax directly:
the PK constraint entry names the child relation while the secondary `INDEX`
entry names only the archived index. Only the exact table and table-data
entries may appear in the executable restore list.

The empty-only rolling migration test downgrades restore attestations and
finalizations, restores their old 9- and 4-argument functions, initializes
twice, and proves only the 13- and 6-argument authorization-aware signatures
remain with stable OIDs and `PUBLIC` revoked. The continuation authorizer has
one 40-argument signature. Nonempty legacy downstream evidence raises `55000`
without adding columns.

The accepted H6 build passed 3,882 service tests, 125 focused
snapshot-generation tests, 24 Python restore tests, two reproducible clean
builds of three binaries, and a fresh PostgreSQL 17 disposable drill. The
live package then passed the exact historical bridge and stabilized parity
preflight. Candidate scrape `1337` supplied the end-to-end publication,
notification, manifest, restored-identity, and planner/oracle acceptance gate.

Python restore tests assert `attest` and `finalize` are absent from the parser,
the old restore-attestation/finalization SQL function names do not occur in
the source, and both legacy command words return the continuation-wrapper
message before parser construction, route validation, evidence output, or
database mutation.

Shared route-parity tests prove the existing aggregate API is behaviorally
unchanged while detailed evidence records per-route raw/semantic hashes.
Synthetic ZIP/XLSX tests cover generated outer timestamps, random Office core
parts/root relationships, multi-workbook player exports, worksheet tampering,
nested-depth and normalized-name collisions, empty/>10,000-entry archives,
and raw tampering before semantic comparison. The committed live fixture
contains hashes/counts/categories only—no export body, workbook entry name, or
player content.

A downgrade/upgrade regression creates both the observed live 13-argument and
intermediate 16-argument restore overloads, reruns initialization twice, and
proves only the 21-argument signature remains with stable OID and `PUBLIC`
revoked. Authorization tests
verify PostgreSQL's independent JSONB evidence digest, deterministic ID
recomputation, and content-tamper rejection. SHA-pinned deterministic
gzip/base64 fixtures contain the exact committed live plan/report bytes;
their safety manifest records zero credential, account-ID-key, connection,
email, or private-endpoint findings, and proves the old digest
`2536d932...aad5a` fails while the current validator authenticates
`fa45ca20...d5dc` /
`333ba4b9...c709`.

The Python tests authenticate the exact four child TOC entries while proving
that only table and table data execute. They reject parent, attachment,
arbitrary-object, expression/predicate/include/opclass/collation/order/options
drift, and destructive cleanup surfaces. PostgreSQL coverage verifies fixed
`sgri_<full-restore-operation-id>_{pk|score}` creation despite unrelated
archived-name collisions and proves those unrelated object OIDs are unchanged.
The
full drill composes the existing network-none archive/proof drill with the
PostgreSQL-backed quarantine/drop/restore suite, reruns the restore-tool tests,
asserts the required Q1 rotation-collision/repair, post-reattach-cycle,
Q2 DROP, and restore-name-collision regressions are present, and hashes the
isolated DROP dependency graph. It uses only disposable
containers and FST-drive scratch and must prove cleanup before acceptance.

Focused dead/no-op phase cleanup validation:

```bash
dotnet test FSTService.Tests/FSTService.Tests.csproj \
  --filter 'FullyQualifiedName~PostScrapeOrchestratorTests|FullyQualifiedName~ScrapePhaseResolverTests|FullyQualifiedName~PhaseProgressCatalogTests|FullyQualifiedName~ScraperWorkerTests|FullyQualifiedName~GlobalLeaderboardPersistenceTests'
```

This matrix locks legacy-write rank behavior on/off, intentional skip
dispositions, reserved phase IDs, direct legacy band-mode reachability,
PostgreSQL checkpoint/cache-warm contract absence, recurring refresh ownership,
and criticality-aware resume/publication treatment. Focused API/shared tests
also require `reserved: true` on the two retired v2 descriptors, exclude them
from active counts, and prove Tier-0 phase manifests remain unchanged.

The corresponding live acceptance used matched full scrapes `1299` and `1300`.
The candidate retained exact manifest/source/cache key sets and publication
behavior, produced zero critical skips or retired phase rows, and recorded
three nonblocking best-effort retention skips with durable pressure reasons.
No speed claim was made; the unchanged 800/32/4 network lane remained a
control.

Focused snapshot-generation report-only retention and metadata-provenance TTL
validation:

```bash
dotnet test FSTService.Tests/FSTService.Tests.csproj \
  --filter 'FullyQualifiedName~SnapshotGenerationRetention|FullyQualifiedName~DatabaseRetentionMaintenanceServiceTests|FullyQualifiedName~RetentionSafePoint|FullyQualifiedName~RetentionPlannerIsOwned'
```

This matrix proves default-off/idempotent additive schema, immutable
non-executable evidence, exact physical child/config identity, child-scoped
active/projection/publication/running/resume/writer-failure/hold roots,
non-disableable scrape-`1308` writer-failure protection, deterministic hashes
with volatile metrics separated, exact named-publication ready bindings,
expected counts, identities, and SHA-256 source-key sets, childless topology
promotion, complete valid/ready top-parent/root/default/numeric index
attachments through independent `pg_inherits` and `pg_partition_tree`
catalog paths, independent trigger/named/child terminal scrape blockers,
publication/freeze/max-score/notification/broadcast/registration/background
blockers, centralized maintenance-lock contention and ordering, one
repeatable-read read-only observation, independent SQL-oracle mismatch
rejection with both sides perturbed, cancellation/failure behavior, and scrape
admission remaining unblocked. Planner-v3 regressions reproduce the live
failed-publication inventory: terminal unnamed failures with no live recovery
artifacts remain immutable anomalies, including 6,273 orphaned source rows;
an unreplayed writer failure remains an exact instrument/generation root
without becoming a global publication blocker. Separate cases cover
named/running/resumable/freeze/commit ownership, ready/building bindings,
cache/cache-staging/catalog/path rows, prepared/retained band relations,
malformed identities, per-artifact structured counts, observation-hash
sensitivity, and planner-v1/v2 cycle immutability. Worker tests cover bounded keyed FIFO ordering,
two queued publications, startup recovery, retry before later work,
restart/idempotent existing cycles, unexpected exception retention, and
advancement after a terminal registration blocker. Registration tests
distinguish runnable pending/deferred work, safely re-admittable missing/error
history state, explicit backfill requeue, and non-runnable missing/error
backfill state. A simulated 5.5-second in-progress registration batch proves
safe-point polling does not repeatedly cancel staged work, two queued
publications eventually advance in FIFO order, bounded drain expiry preserves
scrape continuity, terminal blockers bypass the wait, and shutdown leaves the
queue intact without pausing background work. The registration worker's
condition wake avoids waiting for its normal poll interval. Notification tests
distinguish recoverable marker state from malformed terminal state.
Deterministic WebSocket/commit-lock races prove source-only admission,
`subscribe_sync`, and `unsubscribe_sync` hold the bounded shared lease through
initial registration or atomic rebind and release it before socket I/O;
cancellation while commit owns the lock remains bounded and propagates.
Four-publication rotation proves old servable generations retire while
immutable cycles remain and later observations stay clean. TTL tests prove
scrape/source/writer-failure/hold evidence survives that separate surface
retirement and cannot be cascade-laundered. Startup, ongoing `/readyz`,
warm-cache, post-single-flight lazy overview, concurrent waiter,
uncached-read, WebSocket admission/rotation, and pre-commit tests require the
exact authoritative current source binding and publication identity. Numeric
child tests independently perturb missing, invalid, unready, detached, and
unique-attribute index facts. Schema tests cover additive rolling-safe
restriction under a legacy `c35b7f47` initializer, exact no-op, bounded
retirement-column rollback/retry, and concurrent-index timeout/invalid-artifact
recovery.
Staging cleanup tests additionally require superseded running scrapes and
their allocated generations to become durable failures while only staging
payloads are removed.

These tests are repository evidence only. They do not satisfy the two-cycle or
five-cycle live observation gates.

Focused archive-only retention validation:

```bash
bash -n tools/postgres-snapshot-generation-archive.sh
bash -n tools/postgres-snapshot-generation-archive.test.sh
bash tools/postgres-snapshot-generation-archive.test.sh
python3 tools/postgres-snapshot-generation-archive-drill.py
```

The unit/static suite covers the fixed instrument allowlist, newest-cycle
candidate SQL, exact-pair selection, exact versions, full
observation/set/candidate/cycle-hash reconstruction, summary/child evidence
linkage, exact C# quote/default-encoder behavior, actual FSTService
record-shaped publication/index/numeric-child fixture serialization,
original-array-order hashing and comparison-key-only agreement,
planner/publication/notification/hold
failures, Solo Bass `1308`, dedicated-root/symlink/PGDATA/tablespace/Docker
overlap guards, bind aliases and nested/different-device mounts, immutable
container-ID provenance, current physical capacity and reservation locking,
source-fence drift, primary-key/fingerprint timeouts, structured colon-safe
Docker mounts, checksum tampering, network-none restore, exact PGDATA/package
mounts, uncertain-start label cleanup, anonymous-volume verification,
owned-scratch cleanup, zero-write rejection of a bind-aliased proofs parent,
public-wrapper zero-write rejection of a bind-aliased archive root,
pre-provisioned no-create lock and remount revalidation, and strict read-only
source command behavior.

The disposable drill creates a minimal top snapshot table, instrument
partition, numeric child, publication state, and authentic immutable planner
cycle/evidence chain in a fresh PostgreSQL 17 container under the dedicated
archive root. It proves a placeholder hash is rejected, runs `archive` and
`prove`, verifies exact restoration plus the full before/after source row
fingerprint and logical catalog, and proves every transient container is absent
before PGDATA cleanup. It also rejects a PostgreSQL image declaring an extra
anonymous `VOLUME` and proves `docker rm -f -v` removed it. It never uses live
`fst-postgres`. These tests prove
repository behavior only; a live archive canary remains parent-controlled.

Focused snapshot-generation quarantine/reattach validation:

```bash
bash -n tools/postgres-snapshot-generation-quarantine.sh
bash -n tools/capture-publication-route-contract.sh
dotnet test FSTService.Tests/FSTService.Tests.csproj -c Release \
  --filter 'FullyQualifiedName~SnapshotGenerationQuarantine'
```

The PostgreSQL-backed tests prove additive/idempotent schema, no
drop/truncate/delete command surface, atomic hold plus detach plus evidence,
rollback on failed preflight, exact OID/relfilenode preservation, a validated
DEFAULT-partition exclusion that rejects ghost writes, detached-child mutation
rejection, operation-scoped role-based index normalization, pre-change
reattach repair, both directions of destination-name collision, exact
child/root/top index restoration, publication rotation during soak,
current-publication liveness gates, a publication change committed while the
executor waits for its pre-transaction lock chain, and immutable operation,
index-mapping, reattachment, and attestation evidence. Tool tests cover archive/proof and
full-scrape checksums, path/symlink fencing, strict 55-route identity, raw body
hashes/sizes, volatile-only JSON normalization, semantic ZIP comparison,
including narrow generated Office-metadata normalization, sealed plan
identity, and absence of Docker or drop commands.

These tests authorize no live detach. The live gate still requires a fresh
completed scrape, same-publication source/API parity, a newest-cycle
archive/proof, explicit approval, public-health monitoring, and a successful
quarantine/soak/reattach canary.

The first parent-controlled canary is now accepted: cycle `9` selected Pro
Cymbals snapshot `1314`, the custom archive and all package/proof checksums
passed, PostgreSQL 17 network-none restore reproduced the exact 8,627-row
fingerprint and logical catalog, cleanup removed every transient resource, and
the source child remained unchanged. Live cycles `5` through `9` also satisfy
the five-cycle observation prerequisite. Neither result is a destructive
executor test or authorization.

The aggregate line denominator excludes long-running external/process/database
orchestration already validated through focused contract and integration
tests. This includes the max-score mutation coordinator and versioned manifest
model, its derived-state orchestration, CHOpt process coordination, and the
player-stat tier rebuilder extracted from the already-excluded post-scrape
orchestrator. Their focused tests still run in every service suite; the
exclusion prevents orchestration plumbing from diluting the 94% unit-testable
core floor.

Focused max-score cache/scope/tier/report validation:

```bash
dotnet test FSTService.Tests/FSTService.Tests.csproj \
  --filter 'FullyQualifiedName~MaxScoreMaintenance|FullyQualifiedName~PlayerStatsTierPersistenceTests|FullyQualifiedName~RankingsCalculatorTests|FullyQualifiedName~ScrapeTimePrecomputerTests|FullyQualifiedName~MetaDatabaseTests'
```

Focused score-history selector differential and cleanup validation:

```bash
dotnet test FSTService.Tests/FSTService.Tests.csproj \
  --filter 'FullyQualifiedName~Score_history_evidence_|FullyQualifiedName~Score_history_snapshot_probe_plan|FullyQualifiedName~Plan_apply_and_resume_preserve_evidence'
```

This matrix covers the `caches_staged` non-owner lease/DML/truncate fence and
owner resume, immutable cache-entry evidence, zero-entry published
`song_stats`, active-only row/ranking removal, complete affected-account tier
replacement, unrelated-account preservation, frozen-scope cache filtering,
strict plan report/digest version 6 cutoff serialization/rejection, strict
apply/resume report version 3 compatibility/rejection, null/exact/boundary
observed-score cases, integer-floor rounding, live-shaped promotion evidence,
the `2,045,222,521` pass/`2,045,222,522` reject boundary for all eight maximum
fields, discovery constraints, canonical promotion parsing, manifest
admission, strict observed-report validation, an exact `int.MaxValue` cutoff
without .NET or PostgreSQL overflow, a valid target plan with an unrelated
over-limit catalog maximum saturated to the representable score domain, and
plan/apply/resume digest consistency. It also covers the max-score timeout
default/environment binding/bounds, stage-specific timeout reporting, and
identical configured evidence timeouts across plan, apply revalidation, and
resume. Final-completion coverage verifies that PostgreSQL uses the configured
timeout for immutable cache validation, retains the `5s` lock timeout and
serializable transaction, restores the `120s` mutation timeout, and leaves
validation failures frozen.
Recovery coverage also proves both resume and rollback leases yield public
read locks until each commit fence, resume from
`notifications_quarantined/failed` skips derived rebuild and preserves its
notification audit, and expected affected-account cache rows sort after combo
ID projection.
Evidence-safety coverage pins deterministic bounded account hashes and rejects
raw maintenance account IDs in diagnostic identifiers.
Mutation-gate handoff coverage deliberately pauses a live max-score owner after
exclusive advisory-lock release but before durable-token cleanup. A normal
queued registration acquisition must release/retry and then succeed; bounded
try-acquire and orphan-token cases remain fail-closed.

Rollback coverage starts from `paths_promoted`, partial derived progress, and
an ambiguous committed promotion still checkpointed as `rollback_captured`;
the same phase with pre-promotion paths is rejected.
It proves dry-run non-mutation; strict CLI/file/digest/report contracts;
schema upgrade; wrong manifest/plan/rollback/publication/freeze/path/rollback
row/extra-song rejection; active backend/worker/waiting-lock rejection; exact
atomic path restoration; complete derived, tier, notification, and cache
parity; unrelated scope/tier preservation; transaction and final-completion
failure recovery; interruption retry; idempotent already-rolled-back handling;
post-commit acknowledgement reconciliation; final rollback-file revalidation;
restored-maximum-only score-history drift detection; publication-lock yielding
between transaction commit fences; direction-specific apply/rollback
notification audits; stale terminal mutation-gate cleanup; original
apply-audit preservation; atomic notification alignment/checkpoint retry;
terminal dry-run non-mutation; truthful apply/resume rejection from resumable
and terminal rollback phases; pre-mutation report-path reservation; normal
cache-build rejection from rollback cache evidence; truthful terminal
`cleanupPending` reporting and retry;
whole-freeze cache publisher/staging rejection; terminal validation failures
that cannot be success-reconciled; schema reinitialization during an active
freeze; safe removal of unwritten report reservations;
working-pointer-independent cache fencing plus scrape-allocation rejection; and
rollback from `notifications_quarantined`, unrelated/newer-freeze refusal; and
unfreeze only with terminal `rolled_back`. Hosted-mode tests lock rollback into
the strict no-hosted-service one-shot path.

The focused score-history matrix compares the optimized selector/branch
aggregates with the exact pre-optimization SQL on a deterministic randomized
fixture. PostgreSQL 17 golden rows pin the canonical JSON text and both
`hashtextextended` seeds for null fields, microsecond timestamps, and signed
scores/ranks; a full golden fingerprint spans both registered and
nonregistered branches plus established multi-device registration
multiplicity. Named cases cover registered history outside affected scopes,
player fallback on another instrument, ranking fallback on another song,
strict current/history thresholds, a low changed score enabling player
fallback elsewhere, player/ranking overlap, snapshot-high/overlay-low
exclusion, snapshot-low/overlay-high inclusion, overlay-only accounts, and
duplicate registrations. Publication-fence cases reject an unpublished or
wrong publication, a working/non-current generation, incomplete/zero source
rows, and a missing or scrape-mismatched `solo_scope_sources` binding.

The PostgreSQL 17 command-shape/`EXPLAIN (FORMAT JSON)` case forces a generic
prepared plan and verifies the exact snapshot/song/instrument/score predicate,
`Subplans Removed: 8`, no snapshot sequential scan, and an index definition of
`(snapshot_id, song_id, instrument, score DESC)`. Lock-blocked cancellation
and shared-deadline timeout cases require savepoint cleanup, no remaining
selector temp tables, and two successful repeated invocations in the same
repeatable-read transaction. Workflow assertions compare plan evidence with
the master SQL oracle and require apply/resume revalidation to persist that
same evidence.

The Tier-0 native filesystem syscall shim is excluded from the aggregate line
denominator because its branches are operating-system ABI specific. Focused
contract tests execute the supported Linux no-follow/openat2 behavior,
special-file rejection, lock contention, atomic moves, and ancestor-symlink
guards; the package, manifest, lifecycle, and verifier logic remains in the
normal coverage gate.

Focused replay validation:

```bash
dotnet test FSTService.Tests/FSTService.Tests.csproj \
  --filter 'FullyQualifiedName~Replay'
bash -n tools/postgres-tier1-replay-drill.sh
node --test tools/postgres-tier1-replay-drill.test.mjs
```

Focused capture-only producer, capture-package contract, parser regression, and
inherited Tier-0 safety validation:

```bash
dotnet test FSTService.Tests/FSTService.Tests.csproj -c Release \
  --filter 'FullyQualifiedName~CaptureOnlyModeTests|FullyQualifiedName~CapturePackageContractTests|FullyQualifiedName~TierZeroPackageTests|FullyQualifiedName~TierZeroEvidenceContractTests|FullyQualifiedName~GlobalLeaderboardScraperTests|FullyQualifiedName~DeepScrapeTests|FullyQualifiedName~BandPageFetcherTests|FullyQualifiedName~BandScrapePhaseTests|FullyQualifiedName~ResilientHttpExecutorTests|FullyQualifiedName~TokenManagerTests|FullyQualifiedName~EpicAuthServiceCredentialTests'
```

This matrix covers the strict capture CLI and conflict rules; typed exit codes;
early process dispatch; Ctrl-C/SIGTERM and OAuth/store cancellation;
approved-root, device, direct-child, new-attempt, root-wide sealing admission,
package-size, future-write reserve, retained-count, and shard-geometry refusal;
exact catalog support mapping; strict capture envelopes with unchanged normal
parsing; event-not-found provenance; allowlisted entry projection; duplicate
identity/rank/page drift refusal; production pagination planning and canonical
post-concurrency ordering; fake solo/band multi-page capture;
retry-amplification counts; request/scope descriptors; sealed-reader round
trips; sanitized output; and auth, inexact catalog, page failure, cancellation,
catalog drift, final reserve, seal, and interrupted-package behavior.
Composition assertions reject
Npgsql, publication, notification, worker, and hosted-service registrations,
and all producer fixtures use deterministic fakes with no network or database.

The inherited contract tests continue to cover canonical
`fst.capture-package.v2` round trips, exact canonical catalog song/support
proof, canonical response validation on write/read, bounded response-shard
member offset/length/hash coverage, coherent zero-page and all-unsupported
behavior, record ceilings, exact Tier-0 identity binding, complete package
sealing, duplicate/missing/misordered/count/hash rejection, unchanged
committed admission state on rejection, atomic-seal races, tamper detection,
partial-metadata resume, and the deterministic 8,500-scope/612,000-request
capacity bound.

Focused Band current-projection candidate validation:

```bash
dotnet test FSTService.Tests/FSTService.Tests.csproj -c Release \
  --filter 'FullyQualifiedName~BandCurrentProjectionOptimizationTests|FullyQualifiedName~ReplayContractTests|FullyQualifiedName~TierOneReplayIntegrationTests|FullyQualifiedName~DurablePhaseProgressSinkTests|FullyQualifiedName~ScraperOptionsAndModelsTests|FullyQualifiedName~PostScrapeOrchestratorTests.CurrentProjectionCandidateOptionIsForwarded'
```

This matrix covers default-off binding and durable configuration identity;
normal/fallback option forwarding; SQL shape; zero, all-unchanged, one-changed,
mixed, missing-member, nullable-stat, and large bounded scope sets; primary-key
enforcement of member-index uniqueness within the projection correlation key;
the whitespace-insensitive seven-subquery legacy SQL golden shape; exact
projection/scope/global-state hashes; failure rollback, retry, and
cancellation; unchanged successful transaction and derived command/round-trip
counts; and the exact seven-to-one measured plan plus derived aggregation-pass
reduction.

The replay integration suite uses fresh test-container databases to prove
source/production target refusal, canonical marker/object inventory, typed
bounded import, direct production-builder reuse, no publication tables,
deterministic output parity, corrupt/parent mismatch rejection, stale-attempt
refusal, cancellation evidence, and incomplete-output comparison failure.
Tests also require output/comparison version `3`, explicit deterministic and
option-parity profiles, profile-specific timing reasons, operation metrics,
`productionComparableTiming=false`, canonical hash sensitivity, and rejection
of relabeled production-comparable or unknown-profile packages.

Focused stale solo rank-index retirement validation:

```bash
bash -n tools/postgres-retire-ix-le-song-rank.sh
PYTHONDONTWRITEBYTECODE=1 \
  python3 tools/postgres-retire-ix-le-song-rank.test.py
dotnet test FSTService.Tests/FSTService.Tests.csproj -c Release \
  --filter FullyQualifiedName~DatabaseMaintenanceDryRunReporterTests
```

Redundant band projection index retirement (hermetic: definitions, fallback
checks, window/blocker refusal, lock-contention deferral, and concurrent
rollback):

```bash
PYTHONDONTWRITEBYTECODE=1 \
  python3 tools/postgres-retire-redundant-band-projection-indexes.test.py
```

The Python suite uses deterministic fake project/catalog probes. It covers
wrong project/cluster identity, changed definitions/OIDs/bytes, constraint
ownership, active queries/locks/backends, offline-worker enforcement,
unsupported concurrent parent drop, short-timeout transaction failure,
partial-catalog failure, idempotent absence, exact rollback order, reviewed
artifact digests, and truthful byte reporting. A separate isolated PostgreSQL
17 mechanics run must prove 10 objects before, rejection of concurrent parent
drop, zero objects after normal parent drop, and `10|9` after generated
rollback and attachment.

Focused freeze-safe publication API cache validation:

```bash
dotnet test FSTService.Tests/FSTService.Tests.csproj -c Release \
  --filter 'FullyQualifiedName~PublicationApiResponseCache|FullyQualifiedName~Lazy_publication_cache|FullyQualifiedName~SongsCache|FullyQualifiedName~PublicReadGateTests|FullyQualifiedName~FreezeSafePublicationCache|FullyQualifiedName~FreezeSafeFirstPageAlias|FullyQualifiedName~ScrapeTimePrecomputerTests|FullyQualifiedName~MaxScoreMaintenanceWorkflowTests'

dotnet test FSTService.Tests/FSTService.Tests.csproj -c Release \
  --filter FullyQualifiedName~PublicationApiCacheBenchmarkTests \
  --logger 'console;verbosity=detailed'
```

Coverage includes authoritative publication classification, private/
unclassified/conflicting fail-closed admission, rate-limit/auth middleware
order, publication/current-previous identity, same-publication revision
invalidation, exact serializer/body-SHA/byte/ETag/header/query/order/filter
parity, service-restart L2 recovery, frozen hit/miss and no-write behavior,
finite route normalization, canonical alias context isolation, single-flight
waiter sharing, failed/cancelled build recovery, current/previous cleanup,
atomic staging/swap failure recovery, telemetry redaction, and unchanged route
classification/rate limiting.

The refreshed 722,994-byte fixture produced L2 cold p50/p95
`1.452/3.273 ms`, L1 warm p50/p95 `0.199/0.313 ms`, and 10,000-row
write-through p50/p95 `8.366/11.149 ms`. Twenty read-only production samples
per lazy overview variant measured p50 `5.890-8.122 ms` and p95
`6.707-11.114 ms`; every body SHA-256/ETag/size was stable and every variant
remained below the 500 ms target and 1,000 ms hard gate. Provenance and
pre/post safety checks live under
`public-api-cache-review-completion-20260817T133332Z`.

The first live service-only A/B (`public-api-cache-service-ab-20260817T142445Z`)
correctly rejected head `5a227954`: cached overview page 5 was semantically
equal to its uncached endpoint, but two non-ASCII display names were emitted as
`\u` escapes by alias projection, so exact bytes/ETag diverged. Baseline service
and cache were restored. Five protected routes also exceeded the 10% relative
p95 gate (`+13.1%` to `+109.5%`) while staying below 9 ms absolute.
Regression coverage now requires raw UTF-8 equality
for first-page and overview projection plus explicit shared endpoint/precompute
JSON encoder configuration; the repeat A/B must also satisfy the relative-p95
gate.

L1 latency regression coverage also asserts that one authoritative combined
publication/freeze/failed-candidate snapshot is read per warm request, the
publication provider and L2 are not queried again, and publication ID remains
part of the L1 identity.

The accepted repeat evidence is
`public-api-cache-service-ab-repeat-20260817T163341Z`. It records first touch
separately, runs five warm-up cycles, then 120 interleaved samples per route
with rotating route order and six 20-sample p95 batches. Candidate warm p95 was
`1.90-3.47 ms`; all routes improved `55.76-82.97%`, no route met the
predeclared sustained-regression rule, and every candidate p95 remained below
500 ms. Exact live cache/direct parity passed for overview and band; composite
live semantic parity plus image-bound exact projection tests closed the
remaining incident route.

The separate FST-drive drill is the no-published-port/process-isolation proof.
It runs baseline/candidate images in network-none PostgreSQL namespaces and
must retain exact output hashes while cleaning containers and PGDATA.

## Web and shared TypeScript packages

```bash
cd FortniteFestivalWeb
corepack yarn test:unit
corepack yarn test:shared
corepack yarn lint
corepack yarn lint:css
corepack yarn check:coverage-ignores
corepack yarn theme:css:check
corepack yarn build
corepack yarn e2e
corepack yarn e2e:typecheck
corepack yarn e2e:component
corepack yarn e2e:publication
```

Playwright browser projects are named by engine and owned layout:

- `chromium-desktop` and `chromium-mobile` run the full functional suite;
- `chromium-wide` owns Manual asset and breakpoint-boundary tests;
- `webkit-mobile` owns critical iPhone-class and accessibility coverage;
- `webkit-desktop` and `firefox-desktop` run in the scheduled matrix.

Representative Songs, Suggestions, Leaderboards, Settings, and Manual routes
must have no moderate, serious, or critical axe violations in the focused
accessibility suite. The same suite owns skip navigation, route
title/announcement, PUSH/POP focus, one-main-landmark behavior, reduced-motion,
Save-Data, and friendly instrument image semantics.
`specs/accessibility/settings-version.spec.ts` owns the Settings version card:
term/definition roles and reading order, a scoped axe scan, and reflow at
320 CSS px with doubled text; `__test__/pages/settings/SettingsVersionList.test.tsx`
covers the announced `<version>, commit <sha>` wording. WebKit mobile runs this
focused accessibility surface on every PR; WebKit desktop and Firefox desktop
retain it in the nightly matrix.

`e2e/specs/accessibility/view-all-headers.spec.ts` covers the "View All"
section headers and the card "View all" calls to action on Rivals, Rival
Detail and Compete. It checks:

- role and accessible name, with a distinct name for each CTA;
- reading order (header, then rows, then CTA);
- keyboard activation;
- a 44-pixel target size;
- 320-pixel reflow without clipping "View All";
- no blocking axe violations.

The unit tests in `__test__/pages/rivals/rivalsPages.test.tsx` and
`__test__/pages/compete/CompetePage.test.tsx` check the same names and order.

`specs/accessibility/privacy-policy.spec.ts` owns the Settings Privacy Policy
row and modal: link name and `aria-haspopup`, reading/Tab order after
Licenses, a 44 px row target (the shared modal Close button is held to WCAG
2.2 AA 24 px), heading order, keyboard open/trap/Escape with focus returned to
the row, axe on the dialog, 320 px reflow, and reduced motion.

`specs/accessibility/item-shop-sort.spec.ts` covers the Item Shop sort.
It checks:

- the header **Sort** pill and the phone FAB **Sort Item Shop** action;
- the labelled dialog, with its reading and Tab order and pressed mode and
  direction states;
- keyboard-only apply and Escape, with focus returning to the pill;
- the reordered grid;
- a 44 px target floor for the changed controls (the shared Close button is
  held to 24 px);
- axe;
- no clipped text and reachable actions at 200% zoom and 320 px reflow.

The phone case runs on both mobile projects. `DirectionSelector` and
`ShopSortModal` unit tests pin the same names and pressed states.

Focus appearance has a separate computed-style regression matrix:

```bash
corepack yarn playwright test e2e/specs/accessibility/focus-appearance.spec.ts \
  --project=chromium-mobile --project=webkit-mobile --project=chromium-desktop
```

It measures fresh First Run/changelog startup, returning-user startup, real
touch controls/custom links, cold/warm and nested dialogs, text entry, exact
focus return, keyboard/skip navigation, hybrid input, reload/POP, application
clicks/downloads, and forced colors. Attachments pair browser versions and event/
active-element/`:focus-visible`/outline/tap-color observations with screenshots.
The tests assert rendered decoration and preserved focus ownership, not only
the presence of a CSS selector. Editing/contenteditable/IME provenance also has
targeted unit coverage in `__test__/utils/focusAppearance.test.ts`.
The Export Data case holds the existing fixture response, observes the disabled
button and actual focus owner, consumes the fixture download, and checks that
its untrusted anchor click does not change input provenance. A real keyboard
Enter sequence records its trusted click, but its preceding keydown also
restores appearance. Isolated trusted-click decisions therefore use explicitly
modeled unit inputs; `dispatchEvent` and `HTMLElement.click()` are untrusted and
are not presented as physical assistive-technology coverage.
Lazy loading panels and their ready dialogs share accessible names. Hold the
module to measure the loading panel separately, then identify the ready dialog
by its actual controls before measuring it. A detached loading panel has no
valid computed paint evidence and must fail rather than count as quiet focus.
For global appearance changes, also inspect the emitted entry stylesheet and
exercise the built `wwwroot` app through a fixture-only static preview. Vite's
development CSS injection can pass while an unreferenced CSS Module is removed
from the production bundle.

Notification rotation has a fixture-backed browser regression:

```bash
cd FortniteFestivalWeb
VITE_API_BASE=http://127.0.0.1:9 corepack yarn playwright test e2e/specs/browser/notification-rotation.spec.ts \
  --project=chromium-mobile --project=webkit-mobile
```

It holds one dialog open through portrait, wide landscape, portrait, compact
landscape, and portrait again. The test checks inherited modal text adjustment,
authored and rendered typography, scroll/focus usability, no horizontal dialog
overflow, and stable dialog identity. Fixture routes supply the API and
WebSocket responses; the dead-end proxy target prevents an unexpected request
from reaching the service. First Run supplies an independent
semantic-dialog check. The gallery's
`?story=components/notifications/MobileNotificationsModal/RotationPreview`
opens an API-free local Vite preview for manual review; opening the normal
application outside Playwright still requires a mock API target. Production
Nginx must return 404 for `/playwright/gallery` and every path below it,
rather than serving the SPA fallback. `corepack yarn embedded:check` verifies
these guards and that the built `wwwroot` contains no gallery. The Linux
WebKit port does not expose either text-adjust property, so the test records
that capability, asserts computed 100% where supported, and still checks
WebKit's rendered rotation geometry. Inspect the emitted CSS separately;
emulated rotation cannot establish physical iOS Safari or standalone-PWA
behavior, so those environments need device validation before a web release.

No-input startup cases navigate directly instead of using
`gotoAppRoute`/`dismissObstructions`, which can inject mouse clicks.
`AppState.reset()` pre-dismisses the current changelog, so changed-changelog
cases explicitly remove that record. Use genuine touch-enabled projects, not
only a narrow desktop viewport. Browser emulation does not establish physical
soft-keyboard, native accessibility-overlay, or standalone-PWA behavior;
record `pageshow.persisted` before claiming BFCache coverage.

Fixture-based tests intercept API requests and WebSockets before loading the
app. An ordinary operator browser needs an actual local mock API target:
Playwright interception alone does not make a Vite preview fixture-backed.
Never allow an isolated focus investigation to fall through to the normal
localhost API proxy or a production endpoint.

Component UX uses Playwright's stable stories-and-gallery model through
`playwright.component.config.ts`; publication transitions use a dedicated
network-publication server through `playwright.publication.config.ts`.
Breakpoint widths are parameterized in focused tests rather than represented
as full-suite projects.

`specs/responsive/desktop-scroll-panels.spec.ts` owns desktop panel geometry,
trusted wheel hit-testing, absence of imperative scroll forwarding, fit and
overflow boundaries, alphabet/POP restoration, short selected-band controls,
real reveal timing, keyboard/modal focus, glow, and wide Settings axe coverage.
Its desktop cases run in Chromium wide and desktop WebKit/Firefox; its compact
cases run in the wide/mobile owners, including touch selection and wide
mobile-chrome fallback. The compact matrix explicitly includes 390px phones
and ordinary 1280px desktop layouts as well as breakpoint boundaries. Focused
commands are:

```bash
corepack yarn e2e e2e/specs/responsive/desktop-scroll-panels.spec.ts \
  --project=chromium-wide --project=chromium-mobile
corepack yarn e2e e2e/specs/responsive/desktop-scroll-panels.spec.ts \
  --project=webkit-desktop --project=firefox-desktop --project=webkit-mobile
```

Mobile WebKit does not support Playwright wheel injection; those compact cases
use native PageDown input and touch selection instead. The reveal case preserves
seen first-run slides while clearing catalog caches, avoiding unsupported mocked
304 fulfillment in WebKit without replacing the real animation lifecycle.
The continued-gesture case also verifies Firefox's one-event page-to-panel
handoff fence and subsequent native panel scrolling, plus native PageDown
while the pointer remains over chrome. This is distinct from waiting for
measured scroll offsets to settle; no physical momentum claim is inferred.

Selected-player and band cases use the isolated scenario router. They are not
real-backend read-only probes: ordinary selected-profile initialization can
POST name-refresh or tracking requests. Separate real-backend checks require
an ordinary-dev, fresh anonymous browser context, bounded public requests,
and denial of unsafe API methods. Do not reuse mocked scenario fixtures or the
default e2e publication stub as evidence of genuine API data flow.

Coverage-ignore directives are validated before coverage:

```bash
corepack yarn check:coverage-ignores
```

The checker pins `ast-v8-to-istanbul` parser semantics, requires every
`start/stop` range to be a real comment, rejects nesting, orphaned or EOF
ranges, and caps each range at 50 inclusive lines. Counted `ignore next N`
directives are unsupported. Only four verified `ignore next` directives in
Suggestions first-run demos are permitted; every other executable branch must
be tested or covered by a bounded range. Coverage thresholds remain 88% lines,
79% branches, 86% statements, and 87% functions.

Theme/package contracts are also static gates. `theme:css:check` compares the
generated 115-variable CSS surface with TypeScript tokens, shared-package tests
exercise root-only portal exports and side-effect declarations, and the
deprecated `Size` boundary allows reductions while rejecting new consumers,
properties, or count growth.

The pull-request browser tier runs:

```bash
corepack yarn e2e:ci
```

The scheduled engine/component tier runs:

```bash
corepack yarn e2e:nightly
```

## Web bundle budgets

Web bundle measurements use the exact Node patch in
`FortniteFestivalWeb/.node-version`. Run the budget check with that runtime:

```bash
cd FortniteFestivalWeb
corepack yarn build
node scripts/check-performance-budgets.mjs --out performance-artifacts/bundle.json
```

The report records required, active, and Docker Node versions plus zlib, Vite,
app, core, and theme versions. The check fails when either runtime differs from
the pinned version, when an existing raw, gzip, Brotli, or largest-chunk ceiling
is exceeded, or when entry gzip headroom falls below 5,000 bytes.

The production build also enforces the Rank By interaction boundary. Normal
route and Rank By closures must exclude metric-help definitions,
`FirstRunCarousel`, `Math.tsx`, KaTeX, and KaTeX CSS. The lazy metric-help
closure must contain those modules and retain the direct dynamic edge from Rank
By.
The same Vite plugin compares every `src/**/*.ts` and `src/**/*.tsx` file with
the complete production and lazy chunk graph. Only component stories and the
documented type-only allowlist may be unreachable; any other source file fails
the build as unclassified dead code. It also requires App Manual, Settings, and
First Run English resources to remain outside the entry and inside their
declared lazy owner closures.

Playwright request tests separately prove that KaTeX JS/CSS waits for the
per-instrument info action, KaTeX fonts wait for a formula slide, and band,
combo, and solo-family controls never expose the instrument-only help.

Manual authoring PNGs are outside `public/`; only generated deploy assets enter
the Vite and embedded bundles. Validate source hashes, image metadata,
responsive variants, full-resolution WebP fallbacks, legacy alias files, and
the 17.5 MB public closure with:

```bash
corepack yarn manual:images:check
```

The normal bundle-budget command additionally caps the embedded Manual
directory at 18 MB. Chromium wide/mobile tests protect responsive selection,
request bounds, dimensions, lazy mounting, and layout stability. The
cross-engine browser suite forces one selected WebP candidate to fail and
requires exactly one successful full-resolution WebP fallback without a PNG
request or retry loop.

`specs/browser/i18n-namespaces.spec.ts` navigates Songs to Manual to Settings,
opens a First Run replay, and observes every DOM mutation. Chromium, WebKit,
and Firefox must render translated content without exposing an
`appManual.*`, `settings.*`, or `firstRun.*` key.

## Suggestions performance

The deterministic long-scroll benchmark runs in the primary Chromium desktop
project and can be invoked directly:

```bash
cd FortniteFestivalWeb
corepack yarn performance:suggestions
```

It fixes the generator clock, drives at least 100 accepted load triggers, and
records generated/rendered category counts, total DOM nodes, frosted markers,
scroll height, available JS heap, long tasks, mousemove geometry reads, and
back/forward scroll restoration. Set `SUGGESTIONS_METRICS_PATH` to persist the
JSON report outside the repository and `SUGGESTIONS_TRIGGER_TARGET` to run a
larger manual profile up to 150 triggers. `SUGGESTIONS_CPU_THROTTLE` applies a
Chromium CPU-throttling multiplier for local slow-device validation. CI runs
the benchmark in a dedicated one-worker pass after the normal Chromium desktop
suite. The same pass also
drives a fully filtered session to the 1,000-category ceiling and verifies the
explicit fresh-mix reset.

Because reaching that ceiling is benchmark-only, fresh-mix accessibility runs
on every PR elsewhere. `__test__/pages/suggestions/SuggestionsFreshMixAccessibility.test.tsx`
asserts the **Start a new mix** button's role, name, description, reading and
tab order after the list, keyboard activation, focus moving to the labelled
Suggestions `main`, and the top reset. `component-tests/suggestions-mix-limit.spec.ts`
renders the control in real browsers and checks visible keyboard focus, a
24 px minimum target, 320 px reflow, and 200% zoom with WCAG text spacing.

The accepted PR 4 unvirtualized baseline produced 540 generated/rendered
categories, about 22.7k DOM nodes, 1,471 frosted markers, about 50.6 MB of
post-GC heap growth, a 1.28 s worst observed long task, and 1,471 frosted-card
geometry reads for one mousemove. Structural counts and scroll restoration are
deterministic; heap and long-task observations remain runtime measurements.

The accepted PR 5 virtualized candidate produced 533 generated categories but
only 12 mounted category cards, 519 total DOM nodes, 38 frosted markers, about
8 MB of post-GC heap growth, zero list-growth long tasks above 50 ms, one
geometry read for a hovered row, and exact 83,398 px restoration. CI enforces
20 mounted categories, fewer than 2,500 DOM nodes, fewer than 200 frosted
markers, at most one pointer geometry read, no list-growth long task above
50 ms, less than 20 MB heap growth, and pixel restoration within 4 px.

## Merge and release gates

`master` is PR-only with no push bypass. The legacy `version-bump` job name is
retained as a stable required-check context. The job detects affected
images, exposes the workflow SHA, and exposes the first-parent `master` commit
count as `app_build_number`. The web image build stamps that count and the SHA
into the app version; see the
[web app version contract](../components/web-app.md#app-version). Generated
license metadata and the embedded web bundle must be included in the pull
request. The workflow never writes back to `master`, and
`tools/validate-publish-image-workflow.mjs` rejects removing the build-number
step or the web image build args.

Every pull request targeting `master` and every update to `master` runs the
same validation workflow without path filtering:

- service build, tests, and coverage;
- web build, embedded-bundle verification, unit/shared tests and coverage;
- bundle-performance and source-encoding checks;
- dependency and Manual-image checks;
- Playwright Chromium desktop/mobile, wide responsive, WebKit mobile,
  component, and publication suites;
- relevant service and web Docker image builds.

The image classifier treats `tools/chopt-cli-linux/` as service-affecting so a
binary-only CHOpt update cannot merge without building and publishing a new
FSTService image. Validate classifier changes with:

```bash
node --test tools/validate-publish-image-workflow.test.mjs
```

Pull requests build relevant images with `push: false`; they never log in to
GHCR or publish tags. A successful `master` push runs the same gates and
publishes the affected images. The required merge checks are `test`,
`test-web`, `build-and-push-service`, and `build-and-push-web`.

The browser fixture architecture, scenario rules, folder ownership, sharding
environment variables, and targeted commands are documented in
`FortniteFestivalWeb/e2e/README.md`.

Dependency changes that appear on the Licenses page must also run:

```bash
cd FortniteFestivalWeb
corepack yarn licenses:generate
corepack yarn licenses:check
```

## Operational tools

### Optional shared test-tooling wrapper

The repository-local `tools/fenton-platform.py` is an optional thin wrapper
around a separately installed first-party `fenton_tooling` package. It is
disabled by absence: there is no vendored implementation and no automatic
download, while an attempted command fails clearly if the package is missing.
It only selects the profile in `.fenton/repo.json` or forwards a registered
recipe to the installed package; it does not change CI defaults or production
startup/images.

```bash
python3 tools/fenton-platform.py doctor
python3 tools/fenton-platform.py select tools/secret-scan.test.mjs
python3 tools/fenton-platform.py run --recipe secret-scan
python3 tools/fenton_platform_test.py
```

The profile declares component dependencies and recipe names for selection.
Declaring a .NET or web selector does not claim that it executed. Existing
live-scrape parity, publication, provenance, destructive-change, and model
qualification gates remain authoritative.
The registered `secret-scan` recipe is the existing Node test command with no
resource requirements; its profile declaration does not certify a result.

The worker guard has a dependency-free Node harness with stubbed Docker/Compose
behavior, including lock contention, signal cleanup, overall deadlines,
active/frozen cleanup boundaries, runtime qualification failures, dynamic lock
derivation, and live-config-independent checks of repository worker profiles
and restart policies. It also exercises same-process inherited-lock handoff,
canonical path/inode verification, Docker/Compose routing refusal, pre-start
image ID/revision resolution, post-start identity verification, and exact
unstarted-container removal on mismatch. It also verifies that the worker is
created, inspected, and only then started from the validated merged Compose
snapshot, and rejects a mismatch in the full resolved worker configuration
hash. Its fake Compose implementation omits `fstworker` unless
`--profile worker` is explicit, matching the integration boundary:

```bash
bash -n tools/fst-worker-compose-guard.sh
node --test tools/fst-worker-compose-guard.test.mjs
```

The Band telemetry preparation additionally validates the exact run-once
profile and wrapper contract without starting a worker:

```bash
node --test tools/fst-worker-compose-guard.test.mjs \
  tools/fst-worker-dual-lane-runonce.test.mjs
```

The `band-maintenance-progress` profile must remain paired with
`candidate-800-32-4`, preserve checkpoint-terminalization defaults, and reject
the separate batched Band current-projection aggregation switch when it is
enabled. The resolved Compose environment must contain the switch with exact
value `false`; production interpolation supplies that value when the source
variable is unset. An absent resolved key fails closed. The exact candidate
image, image ID, and OCI revision are supplied independently; a recreate also
requires the resolved worker configuration SHA-256. Unknown or mismatched
identity/configuration bindings fail closed before mutation. The tests also
verify that repository Compose default interpolation resolves the switch to
`false` when its source variable is unset.

The `wire-send-telemetry` admission tests additionally cover valid
config-only validation, run-once/network/identity/configuration mismatches,
aggregation drift, and live schema-ready versus schema-missing behavior.
Live schema verification is read-only and is skipped by `--config-only`; the
fake Docker harness models both outcomes without starting a worker.

## Documentation

```bash
node tools/check-docs.mjs
git diff --check
```

Documentation-only changes do not require service or web builds unless they
alter executable tooling, generated artifacts, commands, or configuration.

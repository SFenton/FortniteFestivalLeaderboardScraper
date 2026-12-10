---
status: living-runbook
owner: data
last_verified: 2026-12-10
last_verified_commit: 3fa637f5
sources:
  - FSTService/ScraperOptions.cs
  - FSTService/Api/AdminEndpoints.cs
  - FSTService/Persistence/MaxScoreMaintenanceCommand.cs
  - FSTService/Persistence/MaxScoreMaintenanceModels.cs
  - FSTService/Persistence/MaxScoreMaintenanceFileStore.cs
  - FSTService/Persistence/MaxScoreMaintenanceSchema.cs
  - FSTService/Persistence/MaxScoreMaintenanceService.cs
  - FSTService/Persistence/MaxScoreMaintenanceScoreHistoryEvidence.cs
  - FSTService/Persistence/MaxScoreMaintenanceAccountIdPolicy.cs
  - FSTService/Persistence/MaxScoreMaintenanceCommandTimeout.cs
  - FSTService/Persistence/MaxScoreMaintenanceCacheEntryEvidenceStore.cs
  - FSTService/Persistence/MaxScoreMaintenanceArtifactValidator.cs
  - FSTService/Persistence/MaxScoreMaintenanceNotificationService.cs
  - FSTService/Persistence/PublishedSoloScopeSql.cs
  - FSTService/Persistence/GlobalLeaderboardPersistence.cs
  - FSTService/Persistence/RegistrationMutationGuard.cs
  - FSTService/Persistence/MetaDatabase.cs
  - FSTService/Persistence/DatabaseInitializer.cs
  - FSTService/Scraping/RegistrationBackfillWorker.cs
  - FSTService/Scraping/RegistrationMutationCoordinator.cs
  - FSTService/Scraping/BackfillOrchestrator.cs
  - FSTService/Scraping/GlobalLeaderboardScraper.cs
  - FSTService/Scraping/MaxScoreMaintenanceDerivedStateService.cs
  - FSTService/Scraping/LeaderboardRivalsCalculator.cs
  - FSTService/Scraping/PlayerStatsTierRebuilder.cs
  - FSTService/Scraping/RankingsCalculator.cs
  - FSTService/Scraping/ScrapeTimePrecomputer.cs
  - FSTService/Scraping/BandRankingRepairService.cs
  - FSTService/Persistence/BandCurrentProjectionBuilder.cs
  - FSTService/Scraping/PathGenerationCoordinator.cs
  - FSTService/AutomaticPathGenerationWorker.cs
  - FSTService/Api/PublicReadGateService.cs
  - FSTService/Api/PublicationReadContext.cs
  - FSTService/Api/SongEndpoints.cs
  - FSTService/Scraping/PathArtifactResolver.cs
update_triggers:
  - Max-score stage, plan, apply, resume, rollback, freeze, notification, cache, validation, or rollback-evidence behavior changes.
---

# Max-score correction maintenance

Routine MIDI updates automatically regenerate paths and maxima through the
service-owned `AutomaticPathGenerationWorker` and promote the live `songs`
row independently of the next scrape publication. Phase A snapshots preserve
the corresponding immutable path state for that future worker scrape.
See [path generation](../components/path-generation.md). This runbook covers
explicit repairs outside that normal publication flow.

Use this workflow only for a reviewed CHOpt/provider maximum correction whose
recurring path-generation rule is already fixed. It is CLI-only and bounded to
the songs in one canonical manifest. The generic
`POST /api/admin/regenerate-paths` endpoint is not completion because it does
not rebuild every maximum-dependent projection or protect notification
semantics.

The retired exact-four path-repair and notification-maintenance options remain
rejected at process startup. Do not use an old image to recover them.

## Safety contract

All files must resolve below `Scraper:DataDirectory`, which is on the 4 TB FST
drive in production.

Before plan or apply:

1. deploy the recurring inference/path fix and run `--initialize-schema-only`;
2. stop `fstworker` before another scrape starts;
3. require healthy PostgreSQL, API, and web roles, adequate disk/CPU/memory,
   no locks or long queries, no running scrape/phase, no working publication,
   unfrozen reads, and no failed-candidate isolation;
4. require the exact current publication/catalog, completed notification
   marker, and completed visible routine player and band detection lanes;
5. require each target's current v2 immutable generation directory, manifest,
   complete expected artifact tree, and hashes to be present and coherent;
6. run every maintenance CLI command with
   `Scraper__EnableAutomaticPathGeneration=false`; this prevents the bounded
   one-shot maintenance process from also registering a service background
   generator. It does not redefine the normal role file, where `fstservice`
   keeps automatic generation enabled outside this procedure.

Stage acquires the distributed path-generation lease, creates complete
immutable generations serially, and never changes a `songs` pointer. Discovery
manifests are machine-rejected by plan/apply; promotion manifests require
complete old/new maxima and exact scope. Plan
briefly acquires the exclusive mutation gate, path-generation lock, publication
lock, and fixed-order source locks on one isolated unpooled session. It records
a durable random gate-owner token/backend identity while admitted, validates
the manifest and immutable artifacts, resolves observed scores from the exact
published source plus supplemental overlay, and records each changed pair's
raw highest score, highest score eligible at or below the exact 105% ranking
cutoff, and above-cutoff row count. Raw outliers remain visible evidence but
are not blockers. Plan also fingerprints score sources, notification state,
rank history, publication population, and the complete consumed
`score_history` set, and requires zero unexplained routine candidates without
creating a freeze. Population evidence comes only from the current
publication's complete scope-source rows plus supplemental overlays; mutable
`leaderboard_population` is never a maintenance fallback. Score-history
evidence covers the exact union consumed by the rebuild and cache: every
registered account's history, fallback rows for affected player-stat accounts,
and fallback rows for every song in each rebuilt instrument. The report records
scope/row counts, population range, history ID/time ranges, observed raw and
eligible maxima/outlier counts, and deterministic hashes. Any relevant
population/source/history or observed outlier-population insert, update, or
delete after plan changes the plan digest and rejects apply.

The frozen catalog and that publication scope/population snapshot are also the
only maintenance cache inventory. Active-only or legacy-only songs/scopes,
`song_stats`, `leaderboard_entries`, and cached total-song counts do not choose
maintenance song keys or completion denominators. Every changed manifest scope
must exist in the publication snapshot before freeze.

Initial apply acquires locks in this order:

1. exclusive registration/backfill/history mutation advisory gate, waiting for
   every active shared lifecycle to drain and blocking later admissions, then
   persist its random owner token, publication, backend PID/start, and
   acquisition time in `scrape_publication_state`;
2. path-generation advisory lock;
3. global publication advisory lock;
4. establish a new digest-owned freeze or revalidate the exact resume freeze;
5. for each mutation/checkpoint transaction,
   `leaderboard_entries_overlay`, `leaderboard_entries`, `score_history`,
   `band_member_stats`, then `leaderboard_population` share locks in that
   fixed order;
6. publication and song row locks inside that same bounded transaction.

Resume requires the already-owned digest freeze and uses a recovery lease named
`fst-max-score-resume`. It retains the exclusive registration mutation gate,
path-generation lock, and durable owner token, but only proves the global
publication lock is initially available and then yields it between
transactions. Each resume transaction requests the transaction-scoped
exclusive publication lock immediately before commit. Long publication input
capture, derived work, and cache generation therefore run without queueing
cached public readers; MVCC and the frozen cache-or-`503` gate keep uncommitted
state invisible until the bounded commit fence.

Band maintenance is the intentional writer for target-song `band_entries`
threshold flags and affected projection scopes, so the source lock protects
`band_member_stats` while the global publication lock, source fingerprint, and
repeated worker-offline checks protect the remaining band boundary.

It creates a `max-score-maintenance:v1:<manifest-sha256>` freeze. During that
freeze publication-bound song, path, ranking, player, and band reads use an
already-built published cache or return `503`; the candidate state is never
served live. Exact solo leaderboard requests, including every leeway/max-score
query, follow the same cache-or-`503` rule. A warm `SongsCacheService` response
may be served. An already-present immutable path PNG or JSON artifact for the
current generation may also be served; a missing path artifact returns
`503`/`Retry-After: 30` rather than a maintenance-time `404`. These
max-score-dependent routes defer publication read-context and boundary-lease
acquisition to the cache/route gate, so the exclusive maintenance lock cannot
turn a cache hit or intentional `503` into a statement-timeout `500`.
Ordinary publication commit/freeze read leases retain their existing order and
behavior.

After `paths_promoted`, a process-local `/api/songs` cache warmed before
promotion can still advertise the previous generation ID. Treat that as an
expected temporary skew: both path PNG and JSON requests with the old valid ID
must return `503`/`Retry-After: 30`, never `400`, `500`, or the old immutable
artifact. Requests with no generation ID or the current ID may serve only an
already-present current artifact. Keep the freeze intact; final release
invalidates songs/path caches, exposes the current ID, and restores the
ordinary stale-ID `400` and missing-artifact `404` behavior.

The same freeze rejects `POST /api/player/{accountId}/track`,
`POST /api/backfill/{accountId}`, and the registration-changing band
`sync-status` request. Selected-profile activity tracking also suppresses
player touches and band/member registration writes, including on outer
public-cache hits. PostgreSQL triggers independently reject registered-player,
registered-band, registered-user-refresh, band processing/discovery,
backfill, and history-reconstruction status/progress mutations under the
digest-owned freeze. Registration-only workers, normal registered-user/band
phases, HTTP tracking/activity, stale-registration pruning, and the manual
backfill endpoint hold the shared form of the session advisory gate across the
complete mutation lifecycle. The gate owns no transaction or publication-row
lock, so the production `idle_in_transaction_session_timeout=60000` cannot
release it during long Epic/history work. Exclusive acquisition drains active
score/history writers before freeze or source locks and prevents later writers
until final release.

All advisory holders and waiters use unpooled, non-multiplexed sessions, not
the 15-slot normal service pool. Background/manual workers may wait with
cancellation. HTTP player tracking, manual backfill, and band sync use a
pool-capacity-bounded `pg_try_advisory_lock_shared`; while plan/apply owns the
exclusive gate they return `503` with `Retry-After: 30` immediately, including
before the freeze exists. Cancellation and failures physically close the
isolated session. Immediately after acquiring the shared gate,
lookup-bearing backfill/history/band work invalidates path-maxima state and
synchronously refreshes scraper song/instrument support before any account or
seasonal lookup; metadata-only tracking/activity/pruning does not incur that
cache churn.

The random session token, backend PID, three advisory locks, durable owner, and
five source relation locks are revalidated inside every dependent transaction
and again immediately before ordinary commits. Final completion validates the
exact owner/freeze, swaps caches, marks the workflow complete, and unfreezes
inside one source-locked transaction while retaining the durable owner token.
All max-score writes and checkpoints use the unpooled lock-owning session;
pooled connections are not mutation authority and `AsyncLocal` is not used
for fencing. Registration, leaderboard entry/population, score-history, and
all band entry/member/membership triggers lock the publication row and reject
the durable owner/freeze. Band persistence also performs this gate validation
unconditionally at transaction start, even when `MemberStats` is empty.
Disposal releases the publication, path-generation, and exclusive mutation
advisory locks before conditionally clearing the durable token. A stale writer
therefore cannot commit after cache cutover but before release, and backend
loss during that handoff leaves mutations fail-closed until a new validated
lease finishes release. Normal scrape/publication freezes do not activate this
registration guard.

## Stage request

Request version 2 is canonical strict JSON. Unknown properties, noncanonical
bytes, unsupported/duplicate/out-of-order instruments, and more than 32 songs
are rejected.

- `purpose=discovery` permits explicit partial old/new constraints. Its
  manifest is always non-promotable.
- `purpose=promotion` forbids partial constraints and requires complete
  eight-field old/new maxima for every song.
- Every non-null maximum or partial constraint must be between `1` and
  `2,045,222,521`, inclusive.
- Both purposes bind the exact generated and changed instrument arrays plus
  CHOpt version, binary SHA-256, and profile.
- Any plastic-drums change requires the approved CHOpt `1.16.4` binary SHA
  `4c3f9d55c50e8406080191a138580e377413ecc9b2edb60a877281f97018205f`
  and profile `chopt-fnf-ew0-s20-json-png-prodrums-v4`.

`RankingsCalculator.MaximumScoreWithRepresentableRankingCutoff` is
`2,045,222,521`. The `1.05` ranking contract is the exact rational `21 / 20`,
so this is the greatest integer maximum satisfying
`floor(maximum × 21 / 20) <= 2,147,483,647`:
`(((int.MaxValue + 1) × 20) - 1) / 21`. The boundary produces
`int.MaxValue`; a target value of `2,045,222,522` would produce
`2,147,483,648` and is rejected in request constraints/complete maxima,
actual current/staged path validation, manifest loading, and report
validation. General cutoff computation for an unrelated frozen-catalog
maximum uses exact `long` arithmetic and saturates at `int.MaxValue`. That is
equivalent over the PostgreSQL `INTEGER` score domain, lets relevance
selection proceed, and guarantees selector arrays never receive an
overflowing threshold without allowing the value through target admission.

## Command sequence

Run from the production-owned Compose directory. Host-side request/report
files belong below the mounted FST data directory; command paths below are
relative to `Scraper:DataDirectory`. Replace `1302` only with the exact current
published scrape confirmed during preflight.

```bash
FST_DATA=/mnt/docker-storage/Docker/FestivalServiceTracker/fst-data
PUBLISHED_SCRAPE_ID=1302
MAX_SCORE_MAINTENANCE_TIMEOUT_SECONDS=1800
EVIDENCE_REL="maintenance/max-score-${PUBLISHED_SCRAPE_ID}-v4-canary"
EVIDENCE="$FST_DATA/$EVIDENCE_REL"
install -d "$EVIDENCE"

jq -cn --argjson scrape "$PUBLISHED_SCRAPE_ID" '
  {
    requestVersion: 2,
    purpose: "discovery",
    expectedPublishedScrapeId: $scrape,
    expectedPathInstruments: [
      "Solo_Guitar",
      "Solo_Bass",
      "Solo_Drums",
      "Solo_Vocals",
      "Solo_PeripheralGuitar",
      "Solo_PeripheralBass",
      "Solo_PeripheralCymbals",
      "Solo_PeripheralDrums"
    ],
    expectedChangedInstruments: [
      "Solo_Guitar",
      "Solo_PeripheralGuitar",
      "Solo_PeripheralCymbals",
      "Solo_PeripheralDrums"
    ],
    songs: [
      {
        songId: "3d7901c9-7ae2-4adb-9393-4ec4c54c2e3b",
        expectedOldMaxima: null,
        expectedNewMaxima: null,
        expectedOldConstraints: [
          {instrument:"Solo_Guitar",expectedValue:null},
          {instrument:"Solo_PeripheralGuitar",expectedValue:null},
          {instrument:"Solo_PeripheralCymbals",expectedValue:null},
          {instrument:"Solo_PeripheralDrums",expectedValue:null}
        ],
        expectedNewConstraints: [
          {instrument:"Solo_Guitar",expectedValue:63750},
          {instrument:"Solo_PeripheralGuitar",expectedValue:65367}
        ]
      },
      {
        songId: "ddd5447c-b5d7-4fe4-8f22-c9854168d11b",
        expectedOldMaxima: null,
        expectedNewMaxima: null,
        expectedOldConstraints: [
          {instrument:"Solo_Guitar",expectedValue:null},
          {instrument:"Solo_PeripheralGuitar",expectedValue:null},
          {instrument:"Solo_PeripheralCymbals",expectedValue:null},
          {instrument:"Solo_PeripheralDrums",expectedValue:null}
        ],
        expectedNewConstraints: [
          {instrument:"Solo_Guitar",expectedValue:51573},
          {instrument:"Solo_PeripheralGuitar",expectedValue:51573}
        ]
      }
    ],
    expectedChoptVersion: "1.16.4",
    expectedChoptBinarySha256: "4c3f9d55c50e8406080191a138580e377413ecc9b2edb60a877281f97018205f",
    expectedGenerationProfile: "chopt-fnf-ew0-s20-json-png-prodrums-v4"
  }
' | tr -d '\n' >"$EVIDENCE/discovery-request.json"

cd /home/sfenton/Docker/FestivalServiceTracker

docker compose run --rm --no-deps --entrypoint dotnet fstservice \
  FSTService.dll --initialize-schema-only

docker compose run --rm --no-deps \
  -e Scraper__EnablePathGeneration=true \
  -e Scraper__EnableAutomaticPathGeneration=false \
  --entrypoint dotnet fstservice \
  FSTService.dll \
  --max-score-maintenance-stage \
  --published-scrape-id "$PUBLISHED_SCRAPE_ID" \
  --max-score-maintenance-stage-request "$EVIDENCE_REL/discovery-request.json" \
  --max-score-maintenance-manifest-output "$EVIDENCE_REL/discovery-manifest.json" \
  --max-score-maintenance-report-output "$EVIDENCE_REL/discovery-stage-report.json"
```

Discovery does not promote and its manifest cannot enter plan/apply. The
service already enforces exact scope/runtime, four changed maxima, the
representable-cutoff bound on every maximum, positive plastic values, cymbal
mode greater than or equal to no-cymbal mode, non-empty authored activation
windows, and plastic note inventories distinct from `Solo_Drums`. Keep the
following operator check as readable evidence:

| Song | Lead | Pro Lead | Pro Cymbals | Pro Drums |
|---|---:|---:|---:|---:|
| Run It (`ddd5447c-...`) | `null → 51573` | `null → 51573` | `null → discovered > 0` | `null → discovered > 0` |
| Show Them Who We Are (`3d7901c9-...`) | `null → 63750` | `null → 65367` | `null → discovered > 0` | `null → discovered > 0` |

```bash
jq -e '
  .succeeded == true and
  .purpose == "discovery" and
  .promotable == false
' "$EVIDENCE/discovery-stage-report.json"

jq -e '
  .scope.purpose == "discovery" and
  .runtime.version == "1.16.4" and
  .runtime.binarySha256 == "4c3f9d55c50e8406080191a138580e377413ecc9b2edb60a877281f97018205f" and
  .runtime.profile == "chopt-fnf-ew0-s20-json-png-prodrums-v4" and
  (.songs | length) == 2 and
  all(.songs[];
    ([.currentPath.maxima[], .stagedPath.maxima[]] |
      all(. == null or
        (. > 0 and . <= 2045222521))) and
    .changedInstruments == ["Solo_Guitar","Solo_PeripheralGuitar","Solo_PeripheralCymbals","Solo_PeripheralDrums"] and
    .stagedPath.expectedInstruments == ["Solo_Guitar","Solo_Bass","Solo_Drums","Solo_Vocals","Solo_PeripheralGuitar","Solo_PeripheralBass","Solo_PeripheralCymbals","Solo_PeripheralDrums"] and
    .currentPath.maxima.lead == null and
    .currentPath.maxima.proLead == null and
    .currentPath.maxima.proCymbals == null and
    .currentPath.maxima.proDrums == null and
    .stagedPath.maxima.proCymbals > 0 and
    .stagedPath.maxima.proDrums > 0 and
    .stagedPath.maxima.proCymbals >= .stagedPath.maxima.proDrums and
    .plasticDrumsEvidence.proCymbalsAuthoredActivationWindowCount > 0 and
    .plasticDrumsEvidence.proDrumsAuthoredActivationWindowCount > 0 and
    .plasticDrumsEvidence.soloDrumsNoteInventorySha256 != .plasticDrumsEvidence.proCymbalsNoteInventorySha256 and
    .plasticDrumsEvidence.soloDrumsNoteInventorySha256 != .plasticDrumsEvidence.proDrumsNoteInventorySha256) and
  ((.songs[] | select(.songId=="ddd5447c-b5d7-4fe4-8f22-c9854168d11b")) |
    .stagedPath.maxima.lead == 51573 and .stagedPath.maxima.proLead == 51573) and
  ((.songs[] | select(.songId=="3d7901c9-7ae2-4adb-9393-4ec4c54c2e3b")) |
    .stagedPath.maxima.lead == 63750 and .stagedPath.maxima.proLead == 65367)
' "$EVIDENCE/discovery-manifest.json"

jq -c '
  def maxima($m):
    if all($m[];
      . == null or
      (. > 0 and . <= 2045222521))
    then {
      lead:$m.lead,
      bass:$m.bass,
      drums:$m.drums,
      vocals:$m.vocals,
      proLead:$m.proLead,
      proBass:$m.proBass,
      proCymbals:$m.proCymbals,
      proDrums:$m.proDrums
    }
    else error("maximum has an unrepresentable 1.05 ranking cutoff")
    end;
  {
    requestVersion: 2,
    purpose: "promotion",
    expectedPublishedScrapeId: .expectedPublishedScrapeId,
    expectedPathInstruments: .scope.expectedPathInstruments,
    expectedChangedInstruments: .scope.expectedChangedInstruments,
    songs: [.songs[] | {
      songId:.songId,
      expectedOldMaxima:maxima(.currentPath.maxima),
      expectedNewMaxima:maxima(.stagedPath.maxima),
      expectedOldConstraints:[],
      expectedNewConstraints:[]
    }],
    expectedChoptVersion: .runtime.version,
    expectedChoptBinarySha256: .runtime.binarySha256,
    expectedGenerationProfile: .runtime.profile
  }
' "$EVIDENCE/discovery-manifest.json" |
  tr -d '\n' >"$EVIDENCE/promotion-request.json"

docker compose run --rm --no-deps \
  -e Scraper__EnablePathGeneration=true \
  -e Scraper__EnableAutomaticPathGeneration=false \
  --entrypoint dotnet fstservice \
  FSTService.dll \
  --max-score-maintenance-stage \
  --published-scrape-id "$PUBLISHED_SCRAPE_ID" \
  --max-score-maintenance-stage-request "$EVIDENCE_REL/promotion-request.json" \
  --max-score-maintenance-manifest-output "$EVIDENCE_REL/promotion-manifest.json" \
  --max-score-maintenance-report-output "$EVIDENCE_REL/promotion-stage-report.json"

jq -e '
  .succeeded == true and
  .purpose == "promotion" and
  .promotable == true
' "$EVIDENCE/promotion-stage-report.json"

MANIFEST_SHA=$(
  jq -er '.manifestSha256'
    "$EVIDENCE/promotion-stage-report.json"
)
```

The second stage reruns CHOpt and must match every complete old/new maximum
copied from discovery. Plan then validates observed scores and both artifact
trees before it can return `canApply=true`:

```bash
docker compose run --rm --no-deps \
  -e Scraper__MaxScoreMaintenanceCommandTimeoutSeconds="$MAX_SCORE_MAINTENANCE_TIMEOUT_SECONDS" \
  --entrypoint dotnet fstservice \
  FSTService.dll \
  --max-score-maintenance-plan \
  --published-scrape-id "$PUBLISHED_SCRAPE_ID" \
  --max-score-maintenance-manifest "$EVIDENCE_REL/promotion-manifest.json" \
  --expected-max-score-manifest-digest "$MANIFEST_SHA" \
  --max-score-maintenance-report-output "$EVIDENCE_REL/plan-report.json"

PLAN_DIGEST=$(
  jq -er '
    def maximumScoreWithRepresentableRankingCutoff:
      2045222521;
    def rankingCutoff:
      ((. * 21 / 20) | floor);
    select(
      .reportVersion == 6 and
      .canApply == true and
      (.scoreHistoryFingerprint | length) == 64 and
      .populationEvidence.scopeCount > 0 and
      (.populationEvidence.fingerprint | length) == 64 and
      .scoreHistoryEvidence.rowCount >= 0 and
      (.scoreHistoryEvidence.fingerprint | length) == 64 and
      .scoreHistoryEvidence.fingerprint == .scoreHistoryFingerprint and
      .affectedInstruments == ["Solo_Guitar","Solo_PeripheralGuitar","Solo_PeripheralCymbals","Solo_PeripheralDrums"] and
      .routineCandidateCount == 0 and
      all(.checks[]; .passed) and
      all(.observedScoreChecks[];
        .sourceMapped == true and
        .newMaximum > 0 and
        .newMaximum <=
          maximumScoreWithRepresentableRankingCutoff and
        .validCutoff == (.newMaximum | rankingCutoff) and
        .aboveValidCutoffCount >= 0 and
        (.highestEligibleObservedScore == null or
          .highestEligibleObservedScore <= .validCutoff) and
        (if .highestObservedScore == null then
          .highestEligibleObservedScore == null and
            .aboveValidCutoffCount == 0
        elif .highestObservedScore <= .validCutoff then
          .highestEligibleObservedScore ==
            .highestObservedScore and
            .aboveValidCutoffCount == 0
        else
          .aboveValidCutoffCount > 0
        end) and
        .passed == true) and
      (.artifactEvidence | length) == 2 and
      all(.artifactEvidence[];
        (.currentArtifactTreeSha256 | length) == 64 and
        .currentArtifactFileCount > 0 and
        (.stagedArtifactTreeSha256 | length) == 64 and
        .stagedArtifactFileCount > 0)
    ) |
    .planDigest
  ' "$EVIDENCE/plan-report.json"
)
```

Each observed-score row requires `sourceMapped=true`. Its `validCutoff` is the
exact integer returned by
`RankingsCalculator.ComputeMaxScoreThreshold(newMaximum)`, currently
`floor(newMaximum × 21 / 20)`, with `newMaximum` no greater than
`2,045,222,521`. The CHOpt maximum is the ratio denominator; `validCutoff` is
the separate 105% ranking eligibility boundary. `highestObservedScore` is the
optional raw maximum, `highestEligibleObservedScore` is the optional maximum
at or below the cutoff, and `aboveValidCutoffCount` is the complete raw outlier
count. A mapped source with no rows records both maxima as null and count zero.
A source containing only invalid outliers records a null eligible maximum and
a positive outlier count. Raw scores above the cutoff do not block plan;
missing source mapping, invalid maximum/cutoff, or an eligible score above the
cutoff fails closed. Score-history/ranking fallback evidence owns how invalid
current rows are excluded or replaced. This contract does not use
`Scraper:ValidCutoffMultiplier`; that `0.95` setting belongs to deep-scrape
counting and pruning, not ranking or maintenance validity.

The frozen catalog can contain an unrelated maximum above the target admission
bound. Plan evidence must not reject that value before deciding whether its
scope contributes to affected-player or rebuilt-ranking inputs. When selected,
its general cutoff is `int.MaxValue`; all possible stored scores are therefore
within the mathematical cutoff, and the SQL parameter remains an `INTEGER`.

Snapshot rows and supplemental overlay-only rows use the same authoritative
resolver as production `InstrumentDatabase` reads. Apply uses both approved
digests:

Plan report version 6 performs three live-scale bounded evidence reads.
Observed-score evidence resolves current authoritative rows once for raw
maximum, eligible maximum, and above-cutoff count. Population
evidence visits each current published scope and its resolved overlay rows.
Score-history evidence now prepares narrow `ON COMMIT DROP` selectors under the
existing repeatable-read/source-lock transaction:

- the exact current publication, post-promotion maxima, complete all-time
  source rows, and captured registration rows;
- one deduplicated affected-account set enumerated from only the changed
  scopes, independent of score, including registered and overlay-only cache
  subsets;
- direct ranking fallback keys from each affected-instrument scope above its
  exact integer cutoff;
- direct player fallback keys for affected accounts across published scopes
  above each exact maximum;
- unique nonregistered fallback scopes.

The selector rejects a mismatched publication/scrape, any working publication,
a non-current generation, a missing/non-ready/non-`scrape_id`
`solo_scope_sources` binding, an incomplete source, a missing changed scope,
or zero sources. Snapshot probes are parameterized per scope and prepared in
instrument groups. Their predicates are the existing
`(snapshot_id, song_id, instrument, score DESC)` index prefix plus
`score > threshold`; runtime partition pruning removes the other eight
instrument partitions. The score order keeps the score-bearing index
available even for a generic prepared plan. Supplemental overlay probes are
separate and authoritative: the snapshot probe excludes an account whenever
an overlay exists for that scope, even when the overlay score is lower and
does not itself qualify. `ON CONFLICT DO NOTHING` unifies player/ranking
overlap without a publication-wide current-row materialization or
`DISTINCT ON` sort.

The registered branch reads all history once by joining the captured
registration rows, preserving the established per-device multiplicity in the
report contract. The nonregistered branch probes the existing
`ix_sh_valid_lookup` account/song/instrument/score index from unique exact
fallback scopes. Player fallbacks still require current score greater than the
maximum; ranking fallbacks require current score greater than the 5% threshold;
both admit only history at or below that threshold. Overlap is unique.
Each branch applies the exact prior
`hashtextextended(jsonb_build_array(...)::TEXT, seed)` expression with the
original field order, JSON null representation, signed numeric values, and
epoch-microsecond timestamp conversion, then emits only count, ID/time extrema,
and hash sum/XOR state. The application combines those associative values into
the unchanged report fingerprint envelope. The transient JSON text is hashed
immediately; there is no history-sized temporary relation or ordered payload
aggregation.

Plan report version 6 adds per-row `highestEligibleObservedScore` and
`aboveValidCutoffCount` while retaining the raw `highestObservedScore` and
explicit `validCutoff`. Plan-digest contract version 6 binds all four fields,
the exact `21 / 20` integer rounding, and the representable maximum admitted by
the manifest contract. The apply/resume report remains version 3 because its
output contract did not change.

Expected work is:

```text
selector I/O =
  complete account enumeration for exact changed scopes
  + per-scope score-index probes above ranking cutoffs
  + per-scope score-index probes above maxima for affected accounts
  + indexed supplemental-overlay probes
history I/O =
  one registered-history semi-join
  + indexed rows for unique nonregistered fallback scopes
temporary space =
  publication/source/maxima/account/fallback keys, never current candidates
  or score_history rows
```

No new index is part of this optimization. PostgreSQL 17 test evidence forces
a generic prepared plan and verifies `Subplans Removed: 8`, no snapshot
sequential scan, and an index definition of
`(snapshot_id, song_id, instrument, score DESC)`. Differential fixtures also
exercise overlay primary keys and `ix_sh_valid_lookup`.

The configured timeout is one shared wall-clock deadline across selector
preparation and both aggregates, not a fresh allowance per command. A
savepoint plus explicit cleanup keeps cancellation/timeout safe and permits a
repeat invocation in the same maintenance transaction without changing the
source locks or publication fence. The behavior-safe default remains 600
seconds; this production procedure uses the reviewed 1,800-second override.
Valid values are `1`-`86400`. A failed plan's `plan` check reports
`stage=<sanitized-evidence-stage>` plus the base exception message, never SQL or
connection data.

### 2026-08-16 production evidence

Publication `1302` is authoritative and unfrozen, notifications are complete,
the worker is stopped, and the worker-start flock is held. The final plan now
completes quickly and every check passes except the legacy raw-maximum
observed-score gate:

- Show Them Who We Are Lead has new maximum `63,750`, cutoff `66,937`, and
  raw highest observed score `145,947`;
- Run It Lead has new maximum `51,573`, cutoff `54,151`, and raw highest
  observed score `66,030`;
- Run It Pro Lead has raw score `51,588`, within the `54,151` cutoff.

The two raw highs are ranking-invalid outliers. Earlier publication evidence
also contained ordinary slight above-maximum scores that remained below the
105% cutoff. Ranking already excludes above-cutoff current rows and consumes
valid score-history fallbacks, so treating the raw outliers as a plan blocker
contradicts the publication contract.

This version-6 evidence implementation is repository-only until reviewed,
merged, and deployed. No freeze, apply, path promotion, production database
mutation, merge, or deployment occurred. Generate a fresh plan after
deployment; do not reuse an older report or digest.

Apply/resume reports use strict version 3. Legacy version 2, unknown fields,
and a report at `caches_staged` or later without the complete
`cacheEvidence` object are invalid. A version 3 failure before cache staging
legitimately omits that object.

```bash
docker compose run --rm --no-deps \
  -e Scraper__MaxScoreMaintenanceCommandTimeoutSeconds="$MAX_SCORE_MAINTENANCE_TIMEOUT_SECONDS" \
  --entrypoint dotnet fstservice \
  FSTService.dll \
  --max-score-maintenance-apply \
  --published-scrape-id "$PUBLISHED_SCRAPE_ID" \
  --max-score-maintenance-manifest "$EVIDENCE_REL/promotion-manifest.json" \
  --expected-max-score-manifest-digest "$MANIFEST_SHA" \
  --expected-max-score-plan-digest "$PLAN_DIGEST" \
  --max-score-maintenance-rollback-output "$EVIDENCE_REL/rollback.json" \
  --max-score-maintenance-report-output "$EVIDENCE_REL/apply-report.json"
```

Apply:

- reloads raw highest, eligible highest, and above-cutoff count evidence after
  freeze, requires mapped sources plus valid maximum/cutoff/eligible evidence,
  and reconstructs the v6 plan digest from the persisted plan identities
  before mutation; resume performs the same check, so any raw maximum,
  eligible maximum, or outlier-count change fails digest equality even when
  compatibility remains true;
- persists file and PostgreSQL rollback evidence before promotion; canonical
  rollback JSON v3 uses the durable run creation timestamp, exact
  publication/catalog identity, and database rollback-song identity so
  file-first, checkpoint-second retries reproduce identical bytes, and each
  song records the validated current-v2 generation file count and
  artifact-tree SHA-256;
- promotes every song in one transaction;
- refreshes in-process song/instrument admission immediately after promotion,
  removes only prior negative backfill checks for newly usable path-backed
  song/instrument pairs, removes matching successful history-reconstruction
  checkpoints, and requeues only affected all-time/history accounts. Affected
  history status is fenced to a new admission revision and returned to
  `pending`; positive backfill checks and unrelated history pairs remain
  intact;
- rebuilds all four affected `song_stats`/solo ranking instruments from the
  exact published snapshot/empty source plus supplemental overlay, bypassing a
  stale current projection and refusing active/legacy fallback. Apply captures
  the publication-bound population once under the fenced read context and
  passes that immutable snapshot to song stats, rankings, player stats,
  scrape-time cache construction, and final validation; a failed/newer
  scrape's mutable population cannot leak into the current publication. It
  atomically deletes active-only `song_stats` rows for each affected
  instrument, upserts every frozen published scope including zero-entry
  scopes, and replaces that instrument's ranking partition with the exact
  frozen-source result. Unaffected instruments are not deleted. It then
  rebuilds composite, solo-family, and combo rankings; recalculates
  target-song band
  over-threshold flags with `Scraper:OverThresholdMultiplier`, refreshes affected band current-projection scopes, and
  rebuilds dependent band rankings without rank-history snapshots;
- atomically replaces the complete tier-row set for each affected player-stat
  account, removing stale active-only instruments while preserving unrelated
  accounts. Empty or whitespace-only affected account IDs are invalid source
  rows and are excluded from score-history selectors, tier work, cache account
  sets, and final validation. Before allowing that exclusion, plan/apply/resume
  verifies that no blank account identity exists in score history,
  registration, or account-specific API cache keys. The plan-digest v6 inputs
  are unchanged: the affected-account list is not a digest field, and a blank
  source row with no consumed history therefore remains compatible with an
  already-frozen v6 run. Any blank identity or consumed-history difference
  fails closed instead of adopting the old run.
- rebuilds registered-player leaderboard rivals only for the manifest's
  changed instruments. For each such instrument it loads the ranking
  neighborhoods for all registered users, deduplicates users plus neighbors,
  performs one authoritative published-snapshot-plus-overlay profile batch
  read, applies the existing five rank methods, directions, and top-200 sample
  rules in C#, and commits each user/instrument replacement atomically.
  Unlisted instrument rival rows, samples, and completion state are not
  deleted or rewritten. Per-instrument completion denominators come from the
  frozen publication scopes, the overall denominator is the exact published
  song/instrument scope count, and the cached top-level song total is the
  distinct publication-owned song count. Player-stat cache payloads include
  `Overall` plus only instruments present in the frozen publication scope;
- classifies affected-instrument player-rank and target-song/dependent-band
  candidates as maintenance, including max-score-percent rank changes that the
  routine visible lane does not emit. Routine parity uses the same visible
  event cardinality as normal delivery: player-rank metrics coalesce per
  player/instrument, band-song metrics coalesce per play across overall/combo
  rows, and band rank metrics group per subject/scope while progress metrics
  remain individual. Raw candidate rows remain in the audit, but
  `band_rank_state_missing` is excluded from visible parity because routine
  delivery never emits it. Missing band subjects are created and their
  song/rank state is baselined inside the quarantine transaction before
  candidate collection, preventing a later visible `band_first_score`. The
  audit advances matching state, emits no visible event, and leaves publication
  the exact published scrape's completed notification marker unchanged;
- holds the strict published-source read context through cache generation and
  final validation, stages a complete current-publication API cache, and
  requires the exact solo base/leeway/rank-offset key inventory derived from
  the frozen catalog and publication scopes. It records a bounded whole-cache
  fingerprint plus semantic target-scope, affected-account, and
  overlay-only-account fingerprints, and persists every cache key, ETag, and
  JSON SHA-256 in immutable database evidence; and
- validates paths, maxima, rankings, exact rollback file/database identity,
  rank-history and complete consumed score-history evidence, immutable
  publication population, the full zero-inclusive `song_stats` inventory,
  ranking account/scope denominators, affected player-tier scope,
  notification audit, both legacy and
  publication-addressed staging tables against the immutable entry evidence,
  and staged cache content before atomically swapping the cache and releasing
  the freeze.

Freeze release invalidates API/path/song and scraper admission caches in every
monitoring role and forces connected clients to refresh even though the
publication ID does not change. A registration worker that acquires its lease
before the one-second monitor pass still invalidates path state and refreshes
instrument support synchronously before its first lookup, so it cannot recreate
a stale negative checkpoint.

## Failure and resume

Any failure after freeze records the last durable phase and error while leaving
reads frozen. Do not manually clear the freeze. Correct only the reported
cause, then rerun with the same manifest, digests, and rollback path:

```bash
docker compose run --rm --no-deps \
  -e Scraper__MaxScoreMaintenanceCommandTimeoutSeconds="$MAX_SCORE_MAINTENANCE_TIMEOUT_SECONDS" \
  --entrypoint dotnet fstservice \
  FSTService.dll \
  --max-score-maintenance-resume \
  --published-scrape-id "$PUBLISHED_SCRAPE_ID" \
  --max-score-maintenance-manifest "$EVIDENCE_REL/promotion-manifest.json" \
  --expected-max-score-manifest-digest "$MANIFEST_SHA" \
  --expected-max-score-plan-digest "$PLAN_DIGEST" \
  --max-score-maintenance-rollback-output "$EVIDENCE_REL/rollback.json" \
  --max-score-maintenance-report-output "$EVIDENCE_REL/resume-report-1.json"
```

Resume rejects a changed digest, publication, catalog, source fingerprint,
notification state at pre-quarantine phases, rank-history fingerprint,
publication-population evidence, complete consumed score-history evidence,
freeze owner, rollback path, or phase identity. Completed phases are not deleted;
idempotent derived work may be rerun when a crash occurred before its durable
checkpoint. A rollback file written before its database phase checkpoint is
loaded through the same persisted run timestamp and must match byte-for-byte;
resume never invents a new evidence timestamp. Before any phase later than
`rollback_captured`, and again immediately before the final cache
swap/unfreeze, the file must exist as canonical JSON and match its checkpointed
SHA-256, manifest/plan/run timestamp, publication/catalog, and immutable
database rollback-song rows. Missing, corrupted, or swapped files leave reads
frozen and fail at the existing resumable phase.

Phase comparisons are the execution plan. A durable
`notifications_quarantined` phase skips path promotion, the complete derived
rebuild, and notification alignment; it restages the complete publication
cache, validates exact serialized API content and all derived invariants,
checkpoints `caches_staged`/`validated`, then performs the atomic cache
swap/completion/unfreeze transaction. The affected-account cache fingerprint
sorts after converting raw instrument keys to public combo IDs; sorting before
that projection caused every multi-instrument affected account to mismatch
otherwise identical staged payloads.
Maintenance-only cache diagnostics and failure reports represent account
identities as bounded SHA-256 evidence IDs. Routine non-maintenance precompute
logs keep their existing behavior; incident evidence does not need raw
registered account IDs.

### Publication 1302 recovery acceptance

The reviewed phase-5 forward resume completed on 2026-08-17 from
`notifications_quarantined/failed` using PR #52 commit `555408ad`:

- paths, derived state, and notification alignment were skipped and remained
  byte/counter unchanged;
- 9,255 cache entries were rebuilt, semantically validated, fingerprinted, and
  published;
- the run committed `completed`, publication 80 remained bound to scrape 1302,
  and the exact digest freeze was released atomically;
- direct/web songs, overview, composite, band, Solo, path, and representative
  player routes returned HTTP 200 with direct/web payload parity;
- the stale emergency web songs override was removed;
- WAL increased by `583,901,923` bytes. PostgreSQL reported
  `178,597,552,128` cumulative temp bytes while physical free space fell from
  `58,927,673,344` to a monitored low of `50,162,028,544` bytes before
  recovering.

Future phase-5 resume attempts require at least 16 GiB free, not the original
5 GiB planning estimate. Full rollback remains a separate 64 GiB minimum and
was not executed.

A resume whose durable phase is `caches_staged` or `validated` re-runs the
required cache semantic validation and exact key/ETag/JSON-hash comparison for
both staging tables before final completion. From `caches_staged` onward,
ordinary cache-build leases and staging insert/update/delete/truncate
operations fail promptly against that exact digest-owned publication
generation; only the matching maintenance lease owner may continue. The final
source-locked transaction takes staging-table share locks, repeats the exact
comparison against `max_score_maintenance_cache_entries`, and only then swaps
both cache tables, marks completion, and unfreezes. Its `lock_timeout` remains
`5s`; the validated configured maintenance timeout is applied to both the
Npgsql validation command and transaction-local PostgreSQL
`statement_timeout` only for that comparison, then `statement_timeout` is
restored to `120s` before the bounded swap/checkpoint/verification/unfreeze
mutations. A validation or timeout-transition failure aborts the transaction,
so missing, changed, deleted, or extra rows remain frozen and resumable;
restore the exact checkpointed staging generation before retrying.

A run durably stopped at `paths_promoted` has no derived-state checkpoint.
Resume may therefore rerun affected rankings and complete player tiers before
the batched changed-instrument rivals pass. Existing complete tier rows are
safe: affected account chunks are replaced transactionally and the result is
validated idempotently. Keep using the existing manifest and plan digest when
the blank-account identity validation passes; do not generate or substitute a
new digest for that frozen run.

If `pg_terminate_backend`, network loss, or session failure removes the
advisory locks, the current transaction is aborted with its mutation and phase
checkpoint. Final cache publication and unfreeze are likewise refused. The
durable freeze and owner token remain fail-closed; the run may retain its last
status rather than recording a new failure on a dead backend. A new
plan/resume lease must reacquire the fixed lock order, replace the stale owner
token only after exclusive admission, revalidate the checkpoint/fingerprints,
and then continue. Do not clear either field manually.

## Validation and rollback

After success, verify:

- publication remains `$PUBLISHED_SCRAPE_ID`, reads are unfrozen, and no
  working publication exists;
- all four path routes (Lead, Pro Lead, Pro Cymbals, and Pro Drums) resolve each
  manifest generation;
- `songs` and `song_stats` contain the approved maxima and every other maximum
  is unchanged; every affected-instrument published scope has a row, including
  zero-entry scopes, active-only old rows are absent, and unaffected
  instruments remain unchanged;
- affected rankings, player stats, changed-instrument rivals, band rankings,
  and precomputed
  responses are current; target leaderboard/player cache fingerprints match
  the exact published source plus overlays, including every registered
  overlay-only affected account, affected player tiers contain no active-only
  instrument, unrelated account tier rows remain durable, cached tier payloads
  contain only `Overall` plus frozen-scope instruments, and publication-only
  song scopes have their expected keys while active-only scopes have none.
  Rival rows, samples, and state for every instrument absent from the manifest
  remain byte-for-byte unchanged;
- the maintenance notification audit has `visible_delivery_count=0`;
- no player/band visible event or publication notification marker/cursor was
  rewritten; and
- API/web health and same-publication client refresh succeeded.

## Guarded rollback

Release schema must be initialized before rollback; the rollback one-shot does
not run schema initialization or hosted/background services.

Run the read-only preflight first with a new report path:

```bash
docker compose run --rm --no-deps \
  -e Scraper__MaxScoreMaintenanceCommandTimeoutSeconds="$MAX_SCORE_MAINTENANCE_TIMEOUT_SECONDS" \
  --entrypoint dotnet fstservice \
  FSTService.dll \
  --max-score-maintenance-rollback \
  --max-score-maintenance-rollback-dry-run \
  --published-scrape-id "$PUBLISHED_SCRAPE_ID" \
  --max-score-maintenance-manifest "$EVIDENCE_REL/promotion-manifest.json" \
  --expected-max-score-manifest-digest "$MANIFEST_SHA" \
  --expected-max-score-plan-digest "$PLAN_DIGEST" \
  --max-score-maintenance-rollback-file "$EVIDENCE_REL/rollback.json" \
  --expected-max-score-rollback-digest "$ROLLBACK_SHA" \
  --max-score-maintenance-report-output "$EVIDENCE_REL/rollback-dry-run-report.json"
```

Dry-run validates exact publication/freeze/run phase, zero maintenance/worker
backends and waiting locks, canonical rollback bytes/digest, rollback
file/database row parity, exact manifest song/instrument scope, current
promoted paths, immutable current/staged artifacts, and the worker-offline
gate. It never acquires the mutation lease, edits the durable phase, restores
paths, stages caches, or unfreezes. Dry-run against an already terminal
`rolled_back` run is rejected read-only; use the execute form when stale
terminal-gate reconciliation is required.
The dry-run detail names the exact durable admission phase/status so an
operator cannot mistake the synthetic `rollback_validating` report stage for
the current stored phase.

Execute with the same identities, omit
`--max-score-maintenance-rollback-dry-run`, and use another new report path:

```bash
docker compose run --rm --no-deps \
  -e Scraper__MaxScoreMaintenanceCommandTimeoutSeconds="$MAX_SCORE_MAINTENANCE_TIMEOUT_SECONDS" \
  --entrypoint dotnet fstservice \
  FSTService.dll \
  --max-score-maintenance-rollback \
  --published-scrape-id "$PUBLISHED_SCRAPE_ID" \
  --max-score-maintenance-manifest "$EVIDENCE_REL/promotion-manifest.json" \
  --expected-max-score-manifest-digest "$MANIFEST_SHA" \
  --expected-max-score-plan-digest "$PLAN_DIGEST" \
  --max-score-maintenance-rollback-file "$EVIDENCE_REL/rollback.json" \
  --expected-max-score-rollback-digest "$ROLLBACK_SHA" \
  --max-score-maintenance-report-output "$EVIDENCE_REL/rollback-report-1.json"
```

The command reserves the new report file before loading the rollback workflow
or acquiring a database lease. Existing targets and collisions with the
manifest or rollback input therefore fail before mutation. If the manifest
cannot be parsed well enough to form a typed failure report, disposal removes
the unwritten reservation rather than leaving a zero-byte path that blocks a
retry.

Keep the public-health/resource monitor active for the entire command. At
minimum sample PostgreSQL locks/query ownership, FST free bytes, readyz, web
shell, service-info, direct/public songs, rankings overview/composite/bands,
Solo rankings, and worker state every 60 seconds. Stop only the exact rollback
one-off on identity mismatch or unacceptable public degradation; never stop
PostgreSQL, service/web, proxies, autovacuum, or the held worker.

The executor:

1. acquires the exclusive registration mutation gate and path-generation
   advisory lock, briefly proves the global publication lock is available,
   then yields that publication lock between transactions while preserving the
   durable freeze and mutation owner;
2. atomically restores every rollback path field for the exact manifest songs,
   including nullable pre-apply maxima and the prior expected-instrument set,
   without deleting promoted immutable generations or audit rows;
3. rebuilds affected solo/band rankings, complete affected player-tier sets,
   leaderboard rivals, and related derived state from the restored maxima plus
   the immutable publication-1302 source/population;
4. quarantines and aligns rollback notification candidates with zero visible
   delivery under a direction-specific audit digest, so an identical or empty
   apply candidate set cannot suppress restored-state alignment; the audit,
   alignment mutations, rollback audit ID/counts, and
   `rollback_notifications_quarantined` checkpoint commit atomically;
5. stages both legacy and publication-addressed caches and captures separate
   immutable rollback cache-entry evidence;
6. validates paths, population, both the accepted post-promotion and exact
   restored-maximum score-history selectors, rankings, tiers, rivals,
   notifications, cache keys/content, unchanged rank history, and the
   canonical rollback file again immediately before completion;
7. atomically swaps validated caches, records `rolled_back`, and releases the
   exact freeze.

Rollback does not retain the global publication advisory lock across derived
rebuild or cache generation. Each lease-owned transaction performs its work
under the durable freeze/source guards, then requests the transaction-scoped
exclusive publication lock immediately before commit. PostgreSQL MVCC keeps
uncommitted rows invisible; existing publication readers drain before the
commit, and later readers observe either the preceding or committed unit. The
existing `5s` lock timeout rejects and rolls back a contended unit rather than
allowing a long rollback command to queue public reads. Cached public routes
therefore remain available between these bounded commit fences; cold routes
remain cache-or-`503` until terminal unfreeze.
The active digest-owned max-score freeze blocks every normal cache-build lease,
cache swap, and non-owner staging mutation from rollback admission onward, not
only after rollback cache evidence is captured. This prevents intermediate
rollback checkpoints from becoming a published cache generation.
The guard remains active even if an unexpected working-publication pointer
appears. Canonical scrape allocation also rejects the max-score freeze or
durable mutation token, so no new working publication may begin while rollback
owns the current generation.
Schema initialization remains restart-safe: its row-scoped retention delete may
remove only staging rows whose publication is not current, previous, or
working. Current-generation insert/update/delete and every truncate remain
blocked for non-owners.

Durable rollback phases are `rollback_validating`,
`rollback_paths_restored`, `rollback_derived_state_rebuilt`,
`rollback_notifications_quarantined`, `rollback_caches_staged`,
`rollback_validated`, and `rolled_back`. Path restoration and its checkpoint
share one serializable transaction. Later work is resumable and idempotent;
rerun the same command and identities with a new report path after interruption.
From `rollback_caches_staged` onward, rollback cache evidence blocks normal
cache-build leases and non-owner staging DML exactly like apply cache evidence.
An already `rolled_back` run returns its terminal report without applying
again. A run still recorded as `rollback_captured` is eligible only when every
current path already exactly matches the manifest's promoted identity, covering
an acknowledged path commit whose phase checkpoint was lost. If paths still
match the pre-promotion identity, rollback rejects without mutation. A final
commit acknowledgement failure is reconciled from durable `rolled_back` plus
an unfrozen publication. Before reporting success, the executor disposes or
replaces the lease under the exclusive mutation gate and verifies every
durable mutation-owner field is null. A terminal retry performs the same
stale-gate cleanup, so backend loss after commit cannot leave registration
blocked while returning a false success.
If cleanup itself cannot complete, report v2 records terminal `rolled_back`
with `cleanupPending=true`, `succeeded=false`, `resumable=true`, and unfrozen
reads. Retry the same execute command and identities with a new report path;
do not edit the gate manually.
Apply/resume invoked after rollback ownership begins returns a truthful
non-resumable rejection report with the actual rollback phase and freeze state;
it never presents rollback as an apply-resumable failure.
Post-commit success reconciliation is enabled only after this invocation has
passed terminal path/publication validation and attempted the final completion
or terminal cleanup. A failed terminal preflight is never converted into
success merely because the durable run was already `rolled_back`.

Any mismatch or failure keeps the freeze, rollback evidence, original apply
failure/audit fields, promoted immutable generations, and the last durable
rollback phase. The report records rollback-specific stage timestamps,
path/cache fingerprints, counts, and failure detail. Never manually clear the
freeze, edit phase/status, delete promoted generations/audit rows, or substitute
ad-hoc SQL for this command.

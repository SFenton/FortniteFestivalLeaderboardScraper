---
status: canonical
owner: service
last_verified: 2026-12-10
last_verified_commit: 3fa637f5
sources:
  - FSTService/AutomaticPathGenerationWorker.cs
  - FSTService/SongCatalogRefreshWorker.cs
  - FSTService/Scraping/PathMetadataBackfillCommand.cs
  - FSTService/Scraping/PathDoubleBassMetadataStore.cs
  - FSTService/Scraping/MidiTrackInspector.cs
  - FSTService/Scraping/PathGenerationCoordinator.cs
  - FSTService/Scraping/PathGenerationModels.cs
  - FSTService/Scraping/PathArtifactResolver.cs
  - FSTService/Scraping/PathDataStore.cs
  - FSTService/Scraping/PathDataStorePublicationScope.cs
  - FSTService/Scraping/IPathDataStore.cs
  - FSTService/Persistence/PublicationPathArtifactSchema.cs
  - FSTService/Persistence/MetaDatabase.PathPromotion.cs
  - FSTService/Scraping/ScrapePassPathIngestion.cs
  - FSTService/Scraping/ScrapeTimePrecomputer.cs
  - FSTService/Persistence/MetaDatabase.Publication.cs
  - FSTService/Api/AdminPathRegenerationGate.cs
  - FSTService/Api/PublicationReadContext.cs
  - FSTService/ScraperOptions.cs
  - FSTService/Scraping/GlobalLeaderboardScraper.cs
  - FSTService/Scraping/RankingsCalculator.cs
  - FSTService/Persistence/MaxScoreMaintenanceModels.cs
  - FSTService/Persistence/MaxScoreMaintenanceService.cs
  - FSTService/Api/SongEndpoints.cs
  - FSTService/Api/AdminEndpoints.cs
  - FortniteFestivalWeb/src/pages/songinfo/components/path/PathDataTable.tsx
  - packages/core/src/api/serverTypes.ts
  - tools/chopt-cli-linux/README.md
  - .github/workflows/publish-image.yml
update_triggers:
  - CHOpt version, path profile, JSON schema, artifact storage, generation scheduling, path endpoints, text rendering, or regeneration procedure changes.
  - Path read-source, publication binding, publication read-scope, or
    scrape-pass staging changes.
---

# Path generation

FST uses the `SFenton/CHOpt` fork to calculate optimal Fortnite Festival paths,
render PNG diagrams, and export structured JSON for the browser. The image and
JSON for one chart come from the same CHOpt invocation and are promoted
together as an immutable generation.

## Generation flow

1. FST downloads the encrypted Festival MIDI `.dat` file and verifies its
   content hash.
2. The configured MIDI key decrypts the chart in a private staging directory.
   FST promotes `PLASTIC DRUM` or `PLASTIC DRUMS` to `PART DRUMS` in a
   dedicated MIDI variant and hides the pad `PART DRUMS` track. A `pd` song
   without the plastic track fails closed.
3. Expected instruments begin with property presence in Epic's raw intensity
   object. When any supported property is absent, FST decrypts and parses each
   named MIDI track, then augments only omitted instruments whose track contains
   a positive-velocity Note On event. Empty placeholder tracks and zero-velocity
   Note On events do not count. This inspection occurs before the
   unchanged-generation skip decision, so a prior generation cannot remain
   current after an omitted real chart is discovered.
4. CHOpt runs once for each expected instrument and each of `easy`, `medium`,
   `hard`, and `expert`, using the `fnf` engine, zero early whammy, and 20%
   squeeze. Plastic-drums charts generate two modes from Epic's `pd` chart:
   `Solo_PeripheralCymbals` uses the dedicated `prodrums` engine so cymbals
   score 42 and toms score 36, while `Solo_PeripheralDrums` also passes
   `--no-pro-drums` so all gems score 36. Both modes preserve double kicks and
   restrict activation starts to scoring gems nearest Epic's authored
   activation-window endpoints.
5. FST validates every PNG and JSON artifact. Expert scores must be positive.
   Plastic-drums expert artifacts must include a `drumFills` array. It must be
   non-empty when the source MIDI has authored activation-window markers, or
   when an older manifest has no evidence about those markers. Source charts
   without markers may produce an empty array.
   PNGs may be up to 32,768 pixels on either axis, while the independent
   256 MiB decoded-image limit still rejects oversized or compressed-bomb
   payloads. This accommodates the longest current Festival charts.
6. FST inspects the original decrypted MIDI for double-kick notes in
   `PLASTIC DRUM` or `PLASTIC DRUMS`. The pinned CHOpt/SightRead parser maps
   pitches 59, 71, 83, and 95 to double kick across the four difficulties.
   Only positive-velocity Note On events count, including running status.
   Pad drums and other instrument tracks do not qualify. This adds no CHOpt
   invocations. A manifest records the song identity, `.dat` hash, CHOpt version
   and binary SHA-256, generation profile, expected instruments, expert maxima,
   and `doubleBassSupported`.
7. The complete directory is moved into
   `paths/<songId>/generations/<generationId>/` and promoted with a
   compare-and-swap update. Partial or conflicted attempts never replace the
   current generation.

After promotion, `path_expected_instruments` supplements provider intensity
metadata for scrape admission and ranking chart denominators. This applies only
to a complete, non-pending immutable generation whose current song ID and
catalog `lastModified` identity still match the selected provider catalog.
Provider JSON remains unchanged and authoritative for catalog provenance; a
stale or identity-mismatched path generation cannot widen scrape scope.

The optional manifest `doubleBassSupported` value is explicit true or false
for new generations. Older manifests omit it and deserialize as unknown; null
is omitted when serializing to preserve their existing representation.
`PathDataStore` reads support from the generation named by the live row or
publication snapshot when refreshing its max-score cache. An unavailable,
invalid, or identity-mismatched manifest produces unknown support.
The API exposes the value on `/api/songs`.

This additive metadata does not change scoring arguments or the generation
profile and does not force regeneration of existing complete generations.
Populating older songs requires the existing guarded regeneration workflow;
published artifacts and durable publication payloads are not rewritten in place.

The generation profile is a semantic identity, not a display label. Change it
whenever CHOpt arguments or the artifact contract change. A version, binary
hash, or profile mismatch makes a selected song non-skippable.

## Double-bass support metadata

New generations inspect positive-velocity double-kick Note On events in the
original `PLASTIC DRUM` or `PLASTIC DRUMS` MIDI. Pitches 59, 71, 83 and 95 map
to double kick in the pinned CHOpt/SightRead parser. Pad drums and other
instruments do not qualify. Inspection adds no CHOpt calls and saves an
optional `doubleBassSupported` boolean in the immutable generation manifest.

For older generations, the file-only `--path-metadata-backfill` command
creates immutable supplements at
`path-metadata/<songId>/<generationId>.json`. Each supplement binds the song,
generation, original manifest SHA-256 and encrypted chart SHA-256. Downloaded
MIDI must match that encrypted chart hash before inspection. Existing PNGs,
path JSON, maxima, manifests, generation pointers and database state are
unchanged. A mismatched, malformed or unavailable supplement remains unknown;
new generations' own manifest value takes precedence.

The song API reads the manifest or verified supplement for the selected live
or publication-bound generation during max-score cache refresh. Existing
durable publication payloads stay unchanged until the publication pipeline
builds another response. Deploy the compatible service and worker before
refreshing metadata; deploying web is independently optional.

## Authored drum activation windows

FST inspects positive-velocity pitch-120 Note On events in the original
`PLASTIC DRUM` or `PLASTIC DRUMS` track, including running status. Marker
presence conservatively requires CHOpt to preserve non-empty authored windows
for both Expert Pro Drums and Expert Pro Cymbals. Pad-drum markers, other
instrument tracks, note-off events, and zero-velocity Note On events do not
establish plastic-drum window presence. Invalid MIDI fails inspection.

New manifests record the optional source-derived
`plasticDrumsHasAuthoredActivationWindows` boolean. Only explicit `false`
allows an empty `drumFills` array during generation and subsequent immutable
artifact validation. An absent/null value in an older manifest retains the
strict non-empty requirement. The property is omitted when null so existing
manifest serialization and hashes remain unchanged.

A marker-free chart can legitimately have no Overdrive phrases or activations,
as in “The Other Promise”. It still requires structurally valid PNGs, schema-v2
JSON, an explicit `drumFills` array, and positive Expert scores. This source
evidence adds no CHOpt invocations and does not change scoring arguments,
the pinned CHOpt binary, or the generation profile. Existing artifacts are not
rewritten; a failed song must complete normal guarded generation and
publication after the compatible service and worker are deployed.

## JSON contract

Profile `chopt-fnf-ew0-s20-json-png-prodrums-v4` requires JSON
`schemaVersion: 2`.
Every `activations[]` entry has one authoritative `instruction` plus:

- image-range `startBeat`/`endBeat` and seconds;
- activation-point beat and seconds;
- exact score and Overdrive immediately before activation;
- anchor beat/seconds and beats-after-anchor metadata;
- optional legacy `startNotes` only when the activation actually begins on a
  scoring note.

The activation count and instruction count are therefore one-to-one, including
mid-sustain and delayed activations. `startNotes` is supplementary note data
and must never be used as the activation inventory. `odAtActivation` is a
fraction in the inclusive range `0..1`; the browser converts it to a
percentage. `beatsAfterAnchor` is present only when the activation point is
inside a sustain.

Legacy schema-v1 artifacts remain readable. Their `pathSummary` is the
compatibility source for one instruction per activation; missing score or
Overdrive metadata is shown as unavailable rather than silently dropping the
activation. Legacy fret pills are shown only when the activation is on a note
or inside a sustain that identifies its anchor; the browser does not guess
from an unrelated earlier note.

## HTTP and browser behavior

The operational-live routes are:

- `GET /api/paths/{songId}/{instrument}/{difficulty}` for the PNG;
- `GET /api/paths/{songId}/{instrument}/{difficulty}/data` for JSON.

`PathArtifactResolver` first resolves the mutable live `songs` path state.
When an explicit older `generationId` is requested during transition, it may
fall back to `publication_path_artifacts`; this preserves immutable links
without publication-pinning the route or selecting a stale publication for
ordinary requests. Requests without `generationId` always use live state.
Invalid identifiers/instruments/difficulties return `400`, and a missing
artifact for a selected generation returns `404`. The routes never return
`503` merely because scrape or maintenance has frozen publication-bound
reads.

An explicitly generation-addressed response uses
`Cache-Control: public, max-age=31536000, immutable`; otherwise the route uses
`public, max-age=300`. PNG and JSON are selected from the same immutable
generation directory, and the browser retains only `?generationId=...`, not a
publication ID query.

The browser's Text view renders exactly one row per activation. It shows the
structured fret cue, beat, time, Overdrive, and score fields without exposing
raw CHOpt instruction notation.

`POST /api/admin/regenerate-paths` is protected by `X-API-Key` and requires one
`songId`. `force=true` is for bounded canaries. Catalogue regeneration must
submit songs sequentially with `force=false`; the current profile makes the
run idempotent and resumable while already-promoted songs skip.

After deploying a new stable instrument correction, regenerate each affected
song sequentially with `force=false`. Do not update nullable maximum columns
directly: the normal path promotes the complete immutable generation and keeps
the manifest, maxima, expected instruments, and revision coherent.

## Phase A publication snapshots

`Scraper:UsePublicationPathArtifacts` (default `false`) selects where effective
published path state and CHOpt maxima come from for publication-bound worker
and data consumers:

- **Off** — live `songs` rows, byte-compatible with previous behavior.
- **On** — the publication-bound `publication_path_artifacts` snapshot for the
  request's publication. Scrape thresholds, rankings, publication-bound
  leaderboards, player profile/history data, and solo rankings resolve the
  exact captured path/max-score state. The live `/api/songs` and `/api/paths`
  endpoints deliberately bypass this read scope and use live `songs` state.

`PathGenerationCoordinator` and max-score maintenance keep reading live rows
through the explicit `*Live*` store members, so generation and mutation
semantics are unchanged. A scrape opens the working publication scope after
allocation; threshold reads, ranking/statistics work, and API precompute then
consume that immutable candidate snapshot through publication commit.

## Optional Phase B scrape-pass staging

`Scraper:EnableScrapePassPathGeneration` (worker-only, default `false`) is the
optional publication-safe automatic path. Production `fstworker` disables it.
When enabled, a full resolved scrape pipeline stages
generations for pending catalog songs into the working publication snapshot
after scrape allocation and before the publication read scope opens, so the
same pass immediately uses the staged maxima and instrument support.
Phase-selective passes skip staging because they do not rebuild every
maximum-dependent ranking/statistics and population-tier surface. Live
`songs` rows are updated only inside the publication commit transaction, by a
compare-and-swap on the live revision and current generation ID, in the same
transaction that advances the publication pointer.

The cache is part of the same identity boundary. A candidate with staged
promotions cannot inherit maximum-dependent cache state from a prior
publication; published population tiers and related caches must be rebuilt
against the captured `publication_song_catalog`. Deferred/restarted commit
repeats the path/catalog identity checks. This prevents staged maxima from
being paired with ranking or population data from a different captured
catalog.

Enabling either automatic mode requires `EnablePathGeneration=true` and a
valid 32- or 64-character hexadecimal MIDI AES key at startup
(`Scraper:MidiEncryptionKey`, with `FESTIVAL_MIDI_KEY` retained as the
direct-process fallback). `EnableAutomaticPathGeneration` and
`EnableScrapePassPathGeneration` are mutually exclusive. Scrape-pass staging
also requires `UsePublicationPathArtifacts=true`; service-owned live promotion
does not.

Bootstraps, identical-maxima refreshes, and changed-maxima refreshes are applied
automatically to the candidate publication. MIDI updates need no maximum-score
approval: validated new paths and maxima become public together when that
scrape publishes. Songs held by the legacy `max_score_change_requires_review`
reason are eligible again without a catalog change or operator reset. Existing
review state clears only on a successful live promotion; a failed attempt
replaces it with ordinary retry backoff.

Per-song failures are warnings: the song stays pending, gets a bounded
retry-after, and the batch continues. Staging subsystem failures never abort
the scrape pass. Other deferred songs are re-armed by a successful promotion,
a provider catalog identity change, or `POST /api/admin/path-generation/rearm`.

When a complete immutable generation is rejected before candidate attachment
(validation, repository failure, or explicit conflict),
the worker checks live and retained publication references before deleting the
unreachable directory. A failed reference check or delete retains the
generation and records `orphan_cleanup` evidence instead of risking a
referenced artifact.

## Service-owned automatic live generation

Production `fstservice` owns
`Scraper:EnableAutomaticPathGeneration=true` in `ApiOnly` or `FrontendOnly`
hosting. `AutomaticPathGenerationWorker` is registered through
`AddPublicationStartupGatedHostedService`. It sweeps after startup, when
`TriggerSweep()` is signaled, and on a five-minute fallback interval.
`SongCatalogRefreshWorker` polls the exact Epic catalog every
`SongSyncInterval`; additions and metadata changes prime `SongsCacheService`,
broadcast `songs_changed`, and non-blockingly wake that worker.
`POST /api/admin/path-generation/rearm` also triggers a sweep.

Each sweep asks `GetAutomaticPathGenerationCandidates` for eligible pending
live rows, so exponential retry backoff and review-required deferral remain
authoritative. `PathGenerationCoordinator` acquires the
`PathGenerationAdmissionLease`, generates and validates an immutable
generation with `PathArtifactResolver.ValidateImmutableGeneration`, then
compare-and-swaps the live `songs` row. A per-song failure or conflict receives
bounded retry state without blocking the rest of the batch. Rejected
generations are deleted only when
`IsPathArtifactGenerationReferenced` proves no live or retained-publication
reference owns them; stale `.path-work` directories older than one hour are
removed best-effort. Successful promotion invalidates path state, refreshes
`SongsCacheService`, and broadcasts `songs_changed`.

`deploy/config/fstservice-role.env` enables this mode with
`Scraper__PathGenerationParallelism=1`. `fstworker` explicitly disables both
automatic live generation and scrape-pass staging. Its `StartScrapeRun` Phase A
snapshot still captures the live state atomically for worker scrapes,
rankings, and leaderboards.

`POST /api/admin/regenerate-paths` remains allowed while
`UsePublicationPathArtifacts=true`. It returns `409 Conflict` only when
`EnableScrapePassPathGeneration=true` or a working publication has pending
staged path promotions (`HasPendingStagedPathPromotions`). See
[Publication path artifact snapshots](../database/PublicationPathArtifactSnapshots.md).

## Max-score correction maintenance

Routine MIDI-driven maximum changes use the service-owned automatic generator
above. They immediately affect live `/api/songs` maxima and path metadata; the
next worker allocation snapshots that state for publication-bound consumers.
An explicit repair of an already-published generation outside the normal scrape
pipeline uses the CLI-only
[max-score correction runbook](../database/MaxScoreCorrectionMaintenanceRunbook.md),
not the generic admin endpoint.

`--max-score-maintenance-stage` requires a canonical version-2 request. A
discovery request binds the exact v4 runtime, eight generated instruments,
four approved changed instruments, known old-null/new-guitar constraints, and
cannot be planned or applied. A promotion request then binds complete old/new
eight-field maxima copied from discovery. Both stages acquire the distributed
path-generation lease, process songs serially, apply decrypted-MIDI inference,
write complete immutable generations, and never call the PostgreSQL pointer
promotion path.

Plan accepts only a promotion-purpose manifest. It revalidates both the
current rollback generation and staged generation as exact file trees with
SHA-256 identities, then rejects:

- a changed publication, catalog, provider timestamp, or path revision;
- an active staged generation;
- missing, extra, changed, or incoherent current/staged artifacts;
- known-invalid plastic-drums v3 current or staged state;
- a runtime/artifact identity mismatch;
- a nonpositive changed maximum;
- any non-null target current, staged, or request maximum above
  `RankingsCalculator.MaximumScoreWithRepresentableRankingCutoff`
  (`2,045,222,521`);
- a missing authoritative published score source, invalid maximum/cutoff, or
  eligible observed score above `floor(newMaximum × 21 / 20)`, the exact
  `1.05` integer ranking eligibility cutoff. Raw rows above that cutoff remain
  visible in the plan as ranking-invalid outliers and do not block
  compatibility;
- a plastic-drums cymbal mode below no-cymbal mode, empty authored activation
  windows, or a plastic note inventory matching `Solo_Drums`;
- a maximum difference omitted from `changedInstruments`; or
- any supposedly unchanged maximum that differs.

The target admission bound does not reject an unrelated catalog maximum while
plan evidence selects frozen publication inputs. General ranking-threshold
computation saturates such a cutoff at `int.MaxValue`, preserving the exact
result over the PostgreSQL `INTEGER` score domain and preventing an overflowing
SQL parameter. A target value at the same boundary still fails request,
actual-path, manifest, and report validation.

This plan-time outlier contract does not change the stage/canary
plastic-drums gate. Plastic-drums canaries still require their observed
leaderboard scores to remain below the applicable CHOpt maximum.

Apply promotes every manifest generation in one PostgreSQL transaction. It
does not expose the new path pointer until a digest-owned maintenance freeze is
active, and it does not release that freeze until all maximum-dependent
derived state, notification quarantine, current-publication caches, and
rollback evidence validate. Promotion refreshes cached scraper admission before
derived work. Any prior negative backfill result for a newly usable
song/instrument pair is removed and its account requeued, while positive and
unrelated completed pairs remain untouched. Freeze release invalidates scraper
admission again so registration-only/service roles reload the same-publication
path revision. The old exact-four command names remain rejected.

## Deployment and regeneration

The Linux CLI and runtime libraries are pinned under
`tools/chopt-cli-linux/`. Any change in that directory must rebuild the
FSTService image. Update the bundled README, source commit, version, SHA, and
license manifest together.

The profile-derived validator accepts v2, v3, and v4 as schema-v2 JSON, but v3
plastic-drums maxima are known invalid and are masked from serving/ranking and
rejected by max-score maintenance. Switching to v4 changes the binary, MIDI
variant, activation model, and expected instrument set. While a v2 or v3 song
is pending v4 regeneration, plastic-drums routes return unavailable rather
than falling back to stale or incorrect artifacts.

Before deploying the v4 service, run the existing
`--initialize-schema-only` one-shot with that image. It adds the nullable,
idempotent `max_pro_cymbals_score` and `max_pro_drums_score` columns before any
role queries or promotes the expanded path state.

Before a canary or full regeneration, apply
[Live safety](../operations/live-safety.md):

1. require healthy Docker, PostgreSQL, API, and web roles;
2. require an idle scrape, unfrozen public reads, no path generation, no
   blocking locks/long queries, and adequate FST-drive/CPU/memory headroom;
3. retain the prior immutable generations and snapshot canary metadata;
4. regenerate a representative matrix spanning sustain-heavy vocals, pad and
   pro strings, drums, multiple difficulties, and known delayed activations;
5. require one instruction per activation, matching PNG/JSON generation
   identity, the expected CHOpt version/hash/profile, zero generation errors,
   and accepted expert-score/path parity. Plastic-drums canaries additionally
   require observed leaderboard scores to remain below the applicable CHOpt
   maximum, non-empty authored activation windows, a note inventory distinct
   from `Solo_Drums`, and a cymbal-mode maximum greater than or equal to the
   no-cymbal maximum;
6. stop on unexplained maximum-score changes because maxima feed ranking and
   leaderboard validity calculations;
7. run the catalogue sequentially and preserve a resumable state manifest on
   the 4 TB FST drive;
8. verify the named canaries and catalogue-wide schema/profile counts before
   returning the worker to normal operation.

All current songs expose `pd`, so v4 adds 5,616 JSON and 5,616 PNG artifacts
across the two plastic-drums modes and four difficulties. Atomic generations
still rebuild the complete expected set, approximately 22,448 CHOpt
invocations for the current 702-song catalogue.

Rollback keeps the prior immutable generation directories. Do not delete them
until the new catalogue, rankings implications, and browser parity are
accepted.

---
status: canonical
owner: service
last_verified: 2026-12-13
last_verified_commit: 6aa17a3f
sources:
  - FSTService/Api/ApiEndpoints.cs
  - FSTService/Api/ApiActionError.cs
  - FSTService/Api/ApiClientVersionOptions.cs
  - FSTService/Api/ApiClientVersionMiddleware.cs
  - FSTService/Api/*Endpoints.cs
  - FSTService/Api/HealthEndpoints.cs
  - FSTService/StartupPublicationReadOnlyState.cs
  - FSTService/Api/RolloutReadOnlyRequestGuardMiddleware.cs
  - FSTService/Api/NotificationService.cs
  - FSTService/Persistence/ImprovementNotificationService.cs
  - FSTService/Api/PublicationRouteSurfaceContract.cs
  - FSTService/Scraping/PhaseProgressCatalog.cs
  - FSTService/Scraping/ScrapeProgressTracker.cs
  - FSTService/Scraping/DurablePhaseProgressSink.cs
  - FSTService/Scraping/WorkerStatusPublisher.cs
  - FSTService/Scraping/PostScrapeOrchestrator.cs
  - FSTService/Api/PublicReadGateService.cs
  - FSTService/Api/PublicReadGateMiddleware.cs
  - FSTService/Api/PublicationReadContext.cs
  - FSTService/Api/PublicApiResponseCacheMiddleware.cs
  - FSTService/Api/SongEndpoints.cs
  - FSTService/Persistence/GlobalLeaderboardPersistence.cs
  - FSTService.Tests/Unit/BandSearchTests.cs
  - FSTService/Api/PublicationApiResponseCachePolicy.cs
  - FSTService/Api/PublicationApiResponseCacheService.cs
  - FSTService/Api/PublishedRivalSamples.cs
  - FSTService/Scraping/PathArtifactResolver.cs
  - FSTService/Scraping/PathDataStore.cs
  - FSTService/Api/SongsCacheService.cs
  - FSTService/AutomaticPathGenerationWorker.cs
  - FSTService/SongCatalogRefreshWorker.cs
  - FSTService/Scraping/ScrapeTimePrecomputer.cs
  - FSTService/Persistence/MetaDatabase.cs
  - FSTService/Api/PublicationReadiness.cs
  - FSTService/Api/AdminPathRegenerationGate.cs
  - FSTService/Api/AdminEndpoints.cs
  - FSTService/Scraping/ItemShopService.cs
  - FSTService/Api/SelectedProfileActivityMiddleware.cs
  - FSTService.Tests/Integration/ApiPublicationClassificationTests.cs
  - FSTService/Api/FeedbackEndpoints.cs
  - packages/core/src/api/serverTypes.ts
  - FortniteFestivalWeb/src/api/client.ts
  - FortniteFestivalWeb/src/hooks/data/useServiceInfo.ts
  - FortniteFestivalWeb/src/hooks/data/useIncomingSongsRefresh.ts
  - FortniteFestivalWeb/src/pages/settings/SettingsServiceProgress.tsx
  - FSTService/Persistence/InstrumentDatabase.cs
  - FSTService/Persistence/MaxScoreMaintenanceModels.cs
  - FSTService/Scraping/RankingsCalculator.cs
  - FortniteFestivalWeb/src/pages/leaderboards/helpers/rankingHelpers.ts
update_triggers:
  - A route, payload, auth rule, rate limit, publication classification, or client method changes.
  - Publication-bound read-source changes for songs or path routes.
---

# API contract

## Source set

The API contract is distributed across:

1. `FSTService/Api/ApiEndpoints.cs` - group registration and discoverability;
2. `FSTService/Api/*Endpoints.cs` - actual HTTP route definitions;
3. `PublicationRouteSurfaceContract.cs` - generation-surface requirements;
4. `ApiPublicationClassificationTests.cs` - the intentional route inventory and
   `PublicationBound`/`OperationalLive`/`AdminPrivate` classification;
5. `packages/core/src/api/serverTypes.ts` - shared TypeScript response types;
6. `FortniteFestivalWeb/src/api/client.ts` - browser requests and response use.

Review all applicable files. `ApiEndpoints.cs` alone contains no route
definitions, but it must remain aligned with the domain endpoint groups.
The `path_artifacts` publication surface is bound to the
`solo-leaderboards`, `player-profile`, and `solo-rankings` route families; it
is not a requirement of operational-live `/api/songs` or `/api/paths`.

## Current surface

The service maps 89 HTTP routes across 16 route-bearing endpoint files plus
`/api/ws`. Of those, 52 are `PublicationBound`.
`/api/songs`, both path artifact routes, and the versioned-sync routes
are `OperationalLive`.

| Group | Main responsibility |
|---|---|
| Health | liveness, readiness, version, progress, publication, service info |
| Features | public web feature payload |
| Account | name refresh and search |
| Songs | songs, shop, path metadata and path data |
| Sync | version-routed artwork/songs manifests, immutable artwork, and push hints |
| Leaderboard | solo/band song leaderboards and rank offsets |
| Player | profile, tracking, sync, stats, bands, history |
| Export | player and band exports |
| Band sync | band synchronization status |
| Rivals | rival lists, detail, diagnostics, recompute |
| Leaderboard rivals | per-instrument comparisons and recompute |
| Rankings | solo/family/combo/band rankings, history, neighborhoods, band lookup |
| Notifications | player and band improvement notifications |
| Admin | status, Epic token, refresh, path generation, backfill, DB/cache diagnostics |
| Diagnostics | in-flight work, notification diagnostics, client interaction telemetry |
| Feedback | in-app bug report/feature request intake and status ([In-app feedback](../components/in-app-feedback.md)) |
| WebSocket | application publication/score change channel |

Use the integration test's route arrays when an exact pattern list is needed;
do not maintain a second hand-written 80-row table here.

### Optional client version parameter and action errors

Every callable `/api/*` HTTP endpoint (except immutable `/api/sync/artwork/{sha256}`
blobs) accepts an optional `appVersion` query parameter formatted as 1–4 dotted numeric
components (up to 32 characters, matching `GET /api/sync?appVersion=`). Existing callers
that omit `appVersion` continue working without change, and `PublicApiResponseCachePolicy`
strips `appVersion` from canonical cache keys and `OnlyQueryKeys` so precomputed
scrape-freeze cache hits are unaffected.

`ApiClientVersionMiddleware` validates `appVersion` when present, checks configured
`ApiVersioning:MinSupportedAppVersion` and `ApiVersioning:RouteMinAppVersions` thresholds,
and emits key-and-action JSON payloads (`Cache-Control: no-store`, no server display prose)
so client app releases own user-facing copy and recovery flows:

- `400 Bad Request` (`errorCode: 1001`, `errorKey: "invalid_app_version"`, `action: "show_unexpected_error"`) when `appVersion` is present but malformed.
- `426 Upgrade Required` (`errorCode: 2001`, `errorKey: "app_update_required"`, `action: "update_app"`, `minAppVersion: "<version>"`) when `appVersion` is older than the configured minimum.
- `500 Internal Server Error` (`errorCode: 1000`, `errorKey: "unexpected_error"`, `action: "show_unexpected_error"`) on unhandled `/api/*` exceptions before the response starts.

### Song chart support

`GET /api/songs` exposes optional nullable `doubleBassSupported`: true means
an inspected plastic-drum chart contains double kick, false means none was
found, and null or absence means unknown. The value comes from the selected
live immutable generation manifest or a supplement cryptographically bound to
that same manifest and encrypted MIDI. `/api/songs` also returns exact live
catalog metadata/album art and live maxima/path metadata for every song. It
combines those live fields with the `currentSeason` and population tiers from
the current published state. The live payload omits
`awaitingPublication`; that marker belongs to the incoming compatibility
response and the web merge.

### Versioned sync

The optional offline global domains are gated by `Sync:Offline:Enabled`
(default `false`) and `MinAppVersion`. Explicit domain selection supports 16
domains and 384 characters. `GET /api/sync/offline/v1/{sha256}` is keyless,
operational, and validates lowercase 64-hex SHA-256. It returns
`application/vnd.fst.offline+gzip`, exact `Content-Length`, ETag, one-year
immutable caching, `X-Content-Type-Options: nosniff`, `Accept-Ranges: none`,
and no `Content-Encoding`; ranges return the full body. Invalid hashes return
`400 {"status":"invalid_offline_shard"}`, missing blobs return `404`, and
matching ETags return `304` after disposing the stream. The six offline
manifest domains share `schemaVersion`, `status`, `reset`, `purge`,
`publicationId`, `dirEpoch`, `position`, `minIntervalSec`, `retryAfterSec`,
`shards`, and `removed`; nullable fields are explicitly serialized.
`GET /api/sync/ws?v=2` adds offline positions, retaining v1's envelope.

`GET /api/sync/subjects?appVersion=<version>&s=<csv>[&cursor=<cursor>]` is
keyless `OperationalLive` and strictly read-only. It accepts 1–8 distinct
lowercase `p:<32hex>` or `b:<RFC4122 UUID>` keys, with a 400-character limit.
Invalid versions return `400 {"status":"invalid_app_version"}`; bad/duplicate
subjects return `400 {"status":"invalid_subjects"}`; more than eight return
`400 {"status":"too_many_subjects","maxSubjects":8}`. Invalid or over-4096
character cursors reset. The response is
`{"syncVersion":1,"appVersion":"...","cursor":"s1.<base64url>","subjects":{...}}`;
its flat cursor includes only ready subject positions `s<epoch>.<revision>`.
Every subject emits the uniform offline manifest fields above: `ready` has
publication, position and delta/reset shards; `building` retries after 30
seconds; `not_registered` statelessly sets `purge:true`; PostgreSQL failure
sets all subjects to `unavailable`, retry 60, `Cache-Control: no-store`, and
no ETag. Normal `200`/`304` uses `Cache-Control: private, no-cache`,
`Vary: Accept-Encoding`, and an ETag over exact response bytes. The endpoint
does not register or touch selected-profile activity, including valid headers.
Artifacts: `p.scores`, `p.rankings`, `p.rank_history`, `p.score_history`,
`p.bands`, `p.rivals_all` (or deterministic `p.rivals_all:p{n}` combo partitions
when the full payload exceeds the 16 MiB raw / 4 MiB wire blob limit),
`p.rivals_lb`, `b.profile`, `b.song_rows`,
`b.rank_history`, `b.extremes`. They use `fstc/1`, `domain:"offline-subjects"`,
`dirEpoch:null` and `doc`; `p.scores` additionally has 22 parallel columns
with wire-scaled accuracy and raw `validScores` JSON strings.

`GET /api/sync?appVersion=<version>[&cursor=<cursor>][&domains=<csv>]` is a
public-rate-limited `OperationalLive` route. Invalid or missing app versions
return `400 {"status":"invalid_app_version"}`. A supplied `domains` value
accepts one to sixteen canonical lowercase identifiers and rejects empty,
malformed, or overlong input with
`400 {"status":"invalid_sync_domains"}` and `Cache-Control: no-store`.
Unknown valid IDs and IDs not eligible for the app version are omitted.
Omitting `domains` preserves the artwork-only v5 cursor and ETag inputs.

Malformed, stale, or epoch-mismatched cursors reset each affected domain rather
than returning a 400. The v1 `artwork` domain carries an epoch/revision
position, a single upsert array, and removed song IDs. The opt-in v1 `songs`
domain carries lossless `/api/songs` song objects, their SHA-256 hashes,
publication/season metadata, a manifest digest, and either a delta or reset.
Unavailable songs return an explicitly unavailable empty result and preserve
the requested songs position. Manifest `200` and `304` responses use a strong
ETag, `Cache-Control: public, max-age=0, must-revalidate`, and
`Vary: Accept-Encoding`.

`GET /api/sync/artwork/{sha256}` accepts only lowercase 64-hex hashes. It
serves a current or seven-day-grace object with immutable one-year caching and
strong SHA ETag validation; missing active objects return `404` with no-store.
The object URL advertised in the manifest is descriptive; clients must
construct it from the separately validated hash. See
[Versioned artwork sync](../components/versioned-sync.md) for persistence,
worker ownership, and the required Cloudflare extensionless-path rule.

`GET /api/sync/ws?v=1` is a separate keyless receive-only WebSocket. It returns
`sync_hello` on admission and coalesced full-state `sync_changed` frames for
publication, songs, or artwork advances. It is `OperationalLive` and remains
outside the publication-route surface contract; the standard rollout/read-only
guard continues to reject WebSocket upgrades with `503`. Connection capacity
is 50,000 globally and 64 per IP by default, and a capacity response uses
`Retry-After: 60`. Client data frames close with code 1008.

### Band search

`GET /api/bands/search` (`q`, optional `accountIds`, `bandType`, `combo`,
`rankBy`, `page`, `pageSize`) is a pure read on every path; native and web
clients may call it freely within the public rate limit. With a published
band search projection (`band_search_team_projection` /
`band_search_member_projection`) it reads only the projection. Without one it
derives the same membership summaries from `band_members` and
`band_member_stats` with read-only queries; it never rebuilds or upserts
`band_team_membership`, `band_team_membership_state`, or
`band_team_configurations` on demand. Those summaries are owned by the worker's
band extraction and maintenance phases. `BandSearchTests` runs both paths on a
`default_transaction_read_only` connection so any write fails the test.

### Path artifacts

`GET /api/paths/{songId}/{instrument}/{difficulty}` serves the current PNG.
Appending `/data` serves the matching structured JSON. Both routes are
`OperationalLive`, never freeze-gated, and accept an optional
`generationId`. `PathArtifactResolver` selects the live `songs` state normally;
an explicit older generation may resolve through `publication_path_artifacts`
during transition. Invalid instruments, difficulties, unsafe identifiers, or
unavailable generations return `400`; a missing file for a selected
generation returns `404`. They do not return `503` for scrape/maintenance
freezes.

Requests with `generationId` receive
`Cache-Control: public, max-age=31536000, immutable`; requests without it
receive `public, max-age=300`. The browser sends no `publicationId` query for
these routes.

Path JSON schema v2 is represented by `PathDataResponse` in
`packages/core/src/api/serverTypes.ts`. Every activation has an authoritative
instruction and exact trigger score/Overdrive metadata. Legacy schema-v1 JSON
remains readable while catalogue regeneration is in progress.

Supported path instruments are Lead, Bass, Drums, Tap Vocals, Pro Lead,
Pro Bass, Pro Drums, and Pro Drums + Cymbals. `/api/songs` exposes distinct
max-score entries for both plastic-drums modes.

`POST /api/admin/regenerate-paths` is allowed while
`Scraper:UsePublicationPathArtifacts` is enabled. It returns `409 Conflict`
only when `Scraper:EnableScrapePassPathGeneration` is enabled or a working
publication has pending staged path promotions
(`HasPendingStagedPathPromotions`). The route, auth, and payload shape are
unchanged.

`POST /api/admin/shop/refresh` remains an authenticated `AdminPrivate` route.
It returns `409 Conflict` with `error=item_shop_refresh_disabled` when
`Scraper:EnableItemShopRefresh=false`, so a worker or persisted-state-only role
cannot bypass Item Shop provider ownership through the manual endpoint.

`POST /api/admin/path-generation/rearm?songId=<id>` is a protected private
route that clears automatic path-generation deferral state
(review-required and retry backoff) for one song and returns the resulting
`pending`, `reviewRequired`, `nextAttemptAtUtc`, and `attemptCount`. It returns
`400` without `songId` and `404` for an unknown song. It clears the durable
state and non-blockingly wakes the service-owned automatic worker. It never
generates paths inline or changes published data, so it has no publication
classification
impact beyond being private.

`POST /api/admin/regenerate-paths?songId=<id>&force=<bool>` is an
`AdminPrivate` single-song command. It requires `X-API-Key`, returns `202`, and
starts the normal atomic generation flow. Omitting `songId` is rejected; the
endpoint intentionally does not accept a full catalogue.

### Ranking metric semantics

Per-instrument player ranking payloads expose raw values and ranks with these
production meanings:

- adjusted percentile is the average rank percentile with Bayesian
  score-count credibility;
- popularity-weighted percentile uses log2 leaderboard-population weights and
  the same credibility adjustment;
- FC Rate is `fullComboCount / totalChartedSongs`; unplayed charts remain in
  the denominator and no Bayesian adjustment is applied;
- Total Score is the sum of eligible scores;
- Max Score % uses the CHOpt maximum as its ratio denominator, but eligibility
  is a separate integer threshold:
  `floor(CHOpt maximum × 21 / 20)`, the exact 105% contract. Scores above that
  threshold are ranking-invalid and excluded. Max-score maintenance reports
  the raw highest resolved score, highest eligible score, and raw
  above-threshold count for each changed pair. Those outliers do not block a
  plan; score-history/ranking fallback evidence owns the eligible historical
  input used when a current row is invalid. Max-score maintenance admits
  target maxima only through `2,045,222,521`, whose cutoff is `int.MaxValue`;
  the next target value is rejected before publication because its cutoff
  cannot fit
  PostgreSQL `INTEGER`. An unrelated catalog maximum above that bound uses an
  `int.MaxValue` cutoff for representable score evaluation and does not become
  an admitted maintenance target. Scores above the denominator but at or below
  the threshold remain valid; their ratios are capped at `1.05` before
  averaging. The score-count credibility adjustment then produces the public
  value, while
  `rawMaxScorePercent` retains the pre-adjustment average. A valid score on a
  chart without a computed maximum is omitted from that raw average but
  remains in the score count used by the credibility adjustment.

For one successfully rebuilt per-instrument ranking generation,
`totalChartedSongs` is uniform across every account row. The server derives it
from the exact current catalog and validated chart evidence, excludes retained
removed-song scores from current metrics without deleting their source rows,
and fails the ranking build instead of emitting mixed or out-of-range rows.
Browser leaderboard views render each persisted row denominator verbatim; they
do not clamp or infer a replacement total.

Aggregate player scopes intentionally use different formulas:

- combo adjusted and weighted ratings are song-count-weighted averages of the
  represented per-instrument ratings;
- combo FC Rate is Full Combos divided by songs played across the combo
  instruments, and combo Max Score % is the average represented
  per-instrument adjusted value;
- solo-family adjusted and weighted ratings use the full family chart catalog,
  with unplayed charts contributing the worst percentile before credibility;
- solo-family FC Rate uses the full family chart catalog, while Max Score %
  treats unplayed charts as 0% before its credibility adjustment.

### Improvement notification feed order

Player and band notification feeds return
`ORDER BY detected_at DESC, event_id DESC`. Every card from one precompute run
shares `detectedAt`, so `eventId` is the within-run display order and clients
must keep server order (or tie-break on `eventId` descending). Each player run
inserts instrument summary cards first and song cards last, so song cards
display above the summaries they caused. Song cards display newest play
(`end_time`) first, then by case-insensitive title and song ID; cards without a
play time follow played cards. Summary cards display in instrument order (Lead,
Bass, Drums, Vocals, then Pro instruments).

A player song card coalesces every instrument detected for that
(account, song) in one run. When a later run replaces a still-visible card, the
replacement also carries the earlier card's events for other instruments, and
for other event families on the same instrument, while their original
detection is inside the live window. First-score/PB and stars/gold-stars are
one family each; a newer event in a family replaces the carried one. Each
`coalescedEvents` entry includes its own `detectedAt`, and the card's primary
fields describe the newest run's events. Band feeds and player summary cards
replace their lanes without carry-forward.

## Common behavior

- Protected routes authenticate through `X-API-Key`.
- Public/auth/protected/global fixed-window policies currently use 100 requests
  per second per client outside tests. `POST /api/feedback` uses the separate
  `feedback` policy (default 60 submissions per 60 minutes per client IP).
- Publication-bound responses participate in read gates, generation context,
  cache behavior, and route-surface readiness.
- With `UsePublishedScopeSources=true`, startup, `/readyz`, L1/L2 cache hits,
  uncached publication-bound HTTP reads, and WebSocket admission require the
  exact current `solo_scope_sources` binding and canonical source-key hash.
  Missing, partial, legacy, malformed, or publication/scrape-mismatched
  mappings return `503` with `Retry-After: 1`; disabling that backend read path
  preserves rolling compatibility and skips this serving gate. Lazy cache
  waiters repeat validation after single-flight acquisition and before serving
  bytes. WebSockets retain the validated publication identity even when full
  request pinning is disabled. A bounded shared publication lease covers final
  pointer/source validation plus initial registration and every
  `subscribe_sync`/`unsubscribe_sync` account-key move. Publication-change
  snapshots serialize with the atomic in-process move. All gates are released
  before WebSocket I/O; commit either precedes and rejects admission/rebind or
  follows registration and notifies the socket. Null/stale identities receive
  `publication_changed` and close when current publication advances.
- Covered freeze-critical JSON routes use a two-tier cache. L1 is process-local;
  L2 is the authoritative current/previous-publication row in
  `publication_api_response_cache`. Cache hits preserve exact bytes and ETag,
  set `X-FST-Publication-Id`, and expose `X-FST-Public-Cache-Tier: l1|l2`.
- Cache eligibility requires exactly one canonical `PublicationBound`
  endpoint classification. `OperationalLive`, `AdminPrivate`, unclassified,
  or conflicting metadata cannot read, build, or write the cache; path/query
  exclusions remain a second guard. Rate limiting, authentication, and
  authorization execute before the cache middleware.
- `/api/songs` is operational-live and uses its serializer and stable song
  ordering directly. It has a 30-second in-process TTL, an ETag/304 response,
  and `Cache-Control: public, max-age=60, stale-while-revalidate=300`.
  `X-FST-Publication-Id` and `Vary: X-FST-Publication-Id` remain for released
  clients, but `?publicationId=` is ignored and does not pin the live payload.
  The response remains available during public-read freezes.
- Live catalog metadata, album art, maxima, and path metadata can therefore
  lead the currently published rankings. The published component of that
  response is the `populationTiers` projection, hydrated from
  `internal:population-tiers:v1` for the current publication with rollout
  fallback to legacy `public-api:songs:v1`.
- Publication precompute/commit no longer produces or verifies
  `public-api:songs:v1`; it is retained only as a legacy population-tier
  fallback. The current publication ID caches the hydrated tiers in the
  service, and publication advance or maintenance-freeze release invalidates
  that cache.
- Publication preparation binds population tiers and every other staged
  publication cache to the exact captured `publication_song_catalog`.
  Deferred/restarted commit repeats the identity checks against the prepared
  generation. These checks prevent a resumed worker from mixing a newer
  service catalog into an older captured publication; they no longer validate
  a songs payload row.
- Page-1 per-instrument, composite, and generic band rankings plus overview
  sizes up to 10 resolve existing canonical rows and deterministically project
  the requested contained window. Registered-player default profiles,
  top-10 per-instrument leaderboards, leaderboard-all, and song-band bootstrap
  reads use their canonical eager rows. Selected/high-cardinality variants are
  excluded and cannot fall through to a generic canonical alias. Covered hits
  preserve the endpoint family's `Cache-Control` and content type. Direct,
  precomputed, and projected JSON use the same explicit relaxed Unicode
  encoder so non-ASCII strings preserve exact UTF-8 bytes and ETags.
- Overview `pageSize=25|50`, band best/worst songs, band song rows, rivals,
  explicit profile overlays, player-band reads, and band history may lazily
  compute and write through while
  unfrozen. One process-local
  single-flight owns each publication/key build. Case, query order, and
  equivalent integer spellings normalize to one semantic key. Responses at or above one
  second, over 2 MiB, non-200, non-JSON, `private`, `no-store`, failed, or
  raced by a freeze are served if otherwise valid but are not cached. A
  single-flight miss that observes a normal scrape freeze after taking its
  lease still executes the endpoint when cache-only reads are not required;
  it never emits an empty `200`.
- Profile-invariant reads ignore `X-FST-Selected-*` headers and retain only
  explicit route/query identity (`accountId`, `teamKey`, band type, and combo).
  Keyless native and selected-profile web requests therefore share one cache
  row without registration side effects. Band song routes always read each
  scope's committed `published_generation`; a candidate generation built during
  a normal scrape remains invisible and a genuinely absent team is represented
  by a `200` empty result, not a publication `503`; that fallback carries
  `Cache-Control: no-store` so neither the publication cache nor an
  intermediary/browser can retain it as a stable published payload.
- Every `/api/` response has `X-FST-Read-Class: publication` for
  `PublicationBound` endpoints or `operational` otherwise, including cache
  hits. `/api/paths` remains operational. Its immutable generation-specific
  responses retain `Cache-Control: public, max-age=31536000, immutable` and do
  not receive mutable `X-FST-Publication-Id`.
- During a `max-score-maintenance:v1:<manifest-sha256>` freeze, a
  covered publication-bound route may serve only an existing L1/L2 published
  cache hit; the cache never builds or writes while frozen. Operational-live
  `/api/songs` and `/api/paths` remain available. Exact solo leaderboard
  routes, especially leeway queries, use the outer published cache or return
  `503`. These dependent routes bypass publication read-context and
  boundary-lease acquisition only for the digest-owned max-score freeze, so a
  maintenance lock timeout cannot become a `500`; ordinary publication
  freezes and commit read leases are unchanged.
- While the exclusive max-score mutation gate or its exact freeze is active,
  `POST /api/player/{accountId}/track`,
  `POST /api/backfill/{accountId}`, and
  `GET /api/bands/{bandType}/{teamKey}/sync-status` return `503` with
  `Retry-After: 30` before their registration or score-history side effects.
  HTTP admission is a pool-capacity-bounded, nonblocking shared advisory
  try-lock on an isolated unpooled session, so the production 100-request/s
  limit cannot fill the normal 15-connection database pool with maintenance
  waiters. The manual backfill endpoint holds the shared session across both
  all-time backfill and optional history reconstruction, including
  cancellation cleanup. Player tracking, band sync, and selected-profile
  activity use the same gate, so an exclusive maintenance holder prevents
  their writes even before freeze-state caches observe the transition.
  Selected-profile headers never touch player activity or register a selected
  band/member set until maintenance releases the gate/freeze.
- Freeze release invalidates path-maxima, song, and response caches and forces
  a WebSocket same-publication refresh.
- Normal `scrape`, `post-process`, and `publish` freezes do not make
  `/api/player/.../rivals` cache-only. Precomputed rival tables
  (`user_rivals`, `rival_song_samples`, `rivals_status`) are replaced in a
  single PostgreSQL transaction and remain readable on cold misses with their
  persisted `computedAt` timestamp. Explicit live fallback
  (`allowLiveFallback=true`) and live gap computation (`includeGaps=true`) read
  published solo source scopes and return `200` or the genuine `404` without
  stale-projection `503`s. Strict freezes (`PublicationFailureIsolationPendingReason`,
  `PublicationCommitDeferredReason`, `PublicationCommitPendingReason`, or
  max-score maintenance freezes) keep `RivalsCache` cache-only, serving
  published `rivals-all` detail snapshots where available and failing closed
  with `503` on cold misses or live-only queries.
- Leaderboard-rivals list reads (`/api/player/{accountId}/leaderboard-rivals/{instrument}`)
  depend on live `account_rankings`, so `LeaderboardRivalsCache` remains
  cache-only during a normal scrape freeze: a warm or precomputed `lb-rivals:`
  hit remains available, while a cold miss returns `503` with `Retry-After: 30`
  rather than blocking on the unpublished ranking replacement or caching it
  under the prior publication ID. Leaderboard-rivals head-to-head detail reads
  (`/api/player/{accountId}/leaderboard-rivals/{instrument}/{rivalId}`) query
  only the two players' committed published solo scores via
  `ComputeHeadToHeadFromPublished` on `RivalsCache` (without `account_rankings`
  or unrelated neighbors), so normal scrape/post-process/publish freezes serve
  `200` while strict isolation and commit hazards still fail closed with `503`.
- Operational-live endpoints expose current process/coordination state.
- Admin/private endpoints must not be reclassified as public data accidentally.

## Service-info durable progress contract

`GET /api/service-info` remains an `OperationalLive` endpoint and retains every
version-1 field. Contract version 2 adds:

- `phasePlan.version`, `phasePlan.subphaseCatalogVersion`, and ordered
  descriptors (`id`, label, legacy phase, ordinal, default units kind,
  additive `reserved`);
- stable operation, phase, and subphase IDs plus attempt/ordinal/plan version;
- units kind/completed/total and `unitsTotalFinal`;
- exact `phasePercent` only with a final denominator;
- server-owned `overallPercentKind`, optional value/model version;
- optional ETA lower/upper seconds, confidence, and sample count;
- distinct `heartbeatAt` and `lastProgressAt`.

The additive `startup` object separates public-read availability from mutation
admission. Its `state` is `initializing`, `ready` or `degraded_read_only`;
`readServingReady` and `mutationReady` are independent booleans. Nullable
`reason` identifies the sticky decision, and `diagnostics`/`warnings` contain
`{ publicationId, code }` entries for current/working refusals and non-serving
previous-binding warnings. The field is optional in shared client types for
older-server compatibility; the browser client passes it through unchanged.
Its shared type is `StartupPublicationReadOnlyStatus`, specifically owned by
publication startup rather than execution admission.

Automatic degraded startup is not a configured rollout violation.
`rolloutReadOnlyStartup` and `readOnlyViolationDetected` retain their existing
meaning. In degraded mode `/healthz` remains HTTP 200 and `/readyz` returns
HTTP 200 after persisted reads load. This particular read-serving check reports
`Healthy` with an explicit `degraded_read_only` description/reason. The global
`Degraded` and `Unhealthy` mappings remain HTTP 503; an unrelated degraded
check cannot become Docker/Compose healthy merely because publication reads
remain available.

`/readyz` now returns `ServiceReadinessResponse` JSON rather than a bare status
string: aggregate `status` (`Healthy`, `Degraded`, `Unhealthy`), structured
`startup`, and named `checks` containing status/description. `startup` has the
same fields as service-info and is null if the database check is absent.
Raw exceptions are not serialized. This response does not attest that
mutations or every publication-bound data surface are ready. Invalid data
still fails its existing route/source contract.

The outer startup guard rejects non-GET/HEAD/OPTIONS methods, WebSocket
upgrades, and write-capable GETs (`/api/admin/epic-token`,
`/api/player/{accountId}/stats`, `/api/bands/{bandType}/{teamKey}/sync-status`)
before writer resolution. Responses are HTTP 503, `Cache-Control: no-store`,
`Retry-After: 1`, and `{ error, code }`, where `code` is
`startup_initializing` or `startup_read_only`. Selected-profile headers never
write through either normal routes or cached hits in this state. Ordinary
safe GET/cache behavior and publication classification remain unchanged.

The same operational-live response now includes additive `catalog` telemetry:

- `syncIntervalSeconds`;
- exact `live`, `published`, and optional `working` catalog
  version/count/publication metadata;
- nullable added/changed/removed and aggregate `awaitingPublication` counts;
- current path-generation pending and review-required totals.

Lag counts are available only when both live and published catalogs are exact
current-schema provider snapshots. A missing baseline is reported as unknown,
not as the whole live catalog being newly added. The service compares full
canonical provider entries, caches the result by live/published
version-and-hash identity, and avoids reparsing catalog JSON on normal
service-info polls.

### Incoming songs

`GET /api/songs/incoming` is operational-live, not publication-bound. It lists
songs present in the exact live provider catalog but absent from the current
publication's catalog snapshot and remains for backward compatibility with
released web clients:

```json
{ "count": 1, "publishedPublicationId": 344, "songs": [ { "songId": "…", "title": "…", "artist": "…", "awaitingPublication": true } ] }
```

Each song carries only catalog metadata (title, artist, album, year, tempo,
signature, duration, album art, genres, difficulty) plus
`awaitingPublication: true`. It never carries maxima, paths, population tiers,
or ranking data, and it lists only additions. The live `/api/songs` route
already exposes metadata changes and removals immediately. The compatibility
payload is cached in-process by
live catalog version/hash and current publication, served with an ETag and
`Cache-Control: no-cache`, remains available during public-read freezes, and
returns `503` with `Retry-After: 30` if the database read fails. Leaderboard and
ranking routes for such a song return their normal empty results until a
publication includes it. `ServerSong.awaitingPublication` and
`IncomingSongsResponse` in `packages/core/src/api/serverTypes.ts` describe the
shape; the web client merges these songs into its catalog.

The anonymous `songs_changed` WebSocket message preserves `type`, `total`,
`added`, and `at`, and additively exposes `removed`, `changed`,
`publishedTotal`, and `awaitingPublication` when known. It signals clients to
refresh live `/api/songs`, compatibility `/api/songs/incoming`, and operational
lag state. It can represent a catalog or path promotion; publication-bound
leaderboards/rankings still advance only through publication or guarded
same-publication maintenance.

`currentUpdate.subphaseProgress` is an optional additive object with
`schemaVersion=1`. It carries `id`, reset `epoch`, monotonic `sequence`,
`kind`, optional units/completed/total/percent, the denominator-final flag,
and optional subphase start/last-progress timestamps. `kind` is:

- `exact` only when a final, positive denominator and valid numerator exist;
- `indeterminate` when work is active but no honest exact fraction exists;
- `not_applicable` for transition/event states where a progress bar has no
  useful meaning.

Phase and subphase progress are separate streams. A named subphase must not
reinterpret or inherit the parent phase percentage. The object may be absent
during a rolling upgrade; consumers must retain the existing version-2 fields
and treat a named legacy subphase as indeterminate rather than fabricating an
exact value.

`post.band_extraction` keeps parent progress indeterminate because its
`extracting_band_context` and `rebuilding_band_membership_summary` subphases
use exact `songs` and `batches` epochs respectively. The registered discovery
and targeted phase descriptors use `lookups`; completion means the Epic lookup
and every required durable checkpoint write succeeded. Attempted
account/band counters remain secondary telemetry and do not inflate the
primary percentage. During `post.registered_player_band_discovery`,
`currentUpdate.attemptProgress` is an optional schema-versioned summary with
`attemptedThisPass` and `retryableUnavailableThisPass`. It advances
`lastProgressAt` through the existing worker bridge even when durable
completion remains unchanged, but it never changes `unitsCompleted`,
`phasePercent`, or retry eligibility.

For `post.leaderboard_rivals`, plan-v2 parent units remain `accounts`.
Scheduled batched processing exposes the additive
`leaderboard_rivals_account_instruments` subphase with exact
`account_instruments` units. Consumers should use that subphase for intra-phase
progress while retaining the parent account fields for compatibility.

Plan `fst.scrape-plan.v2` remains a stable superset for evidence-package and
historical compatibility. `post.checkpoint` and
`post.deferred_registration_sync` are reserved descriptors and are not current
worker execution policies. They emit `reserved: true`; active descriptors emit
`false`, allowing counts to exclude retired IDs without changing the ordered
list or plan version. Only best-effort phases may use `phaseStatus=skipped`
with a warning reason. Critical skipped rows are invalid and fail closed
regardless of the critical-failure rollout switch.
Absence alone is not evidence that a best-effort phase starved.

Weak overall or ETA evidence is omitted, not serialized as false precision.
Initial overall progress is normally `indeterminate`. Existing `phase`,
`subOperation`, `progressPercent`, labels, branches, and worker-operation fields
remain available for version-1 browser fallback.

The Settings client consumes this additive payload through the existing shared
service-info React Query request. It uses stable IDs for translated labels and
renders an exact, indeterminate, or absent subphase bar. Registered-player band
discovery adds one concise line distinguishing attempted-this-pass,
temporarily unavailable, and durable completed lookups. Other phases do not
display numeric progress or unit counts. The client does not derive
browser-weighted overall progress, promote legacy `progressPercent`, or use
parent `phasePercent` for a named subphase.

Live web validation of commit `0af25b3f` accepted this browser consumption
contract while publication `1296` stayed idle and unfrozen. Across
320/375/768/1440 px, service-info polling remained one request in flight,
version-1/unknown totals remained indeterminate in automated coverage, and the
idle live payload rendered without fabricated progress or visible `N/A`
diagnostics. The measured evidence is under
`/mnt/docker-storage/Docker/FestivalServiceTracker/fst-data/evidence/pr27-settings-live-ab-20260814T062455Z`.

`service_worker_status.current_operation_json` carries the same additive v2
summary. PostgreSQL `scrape_phase_attempts` is authoritative for normalized
attempt/progress timestamps when present; service-info falls back to the
backward-compatible operation JSON for rolling upgrades. Attempt-progress
counters are projected beside a normalized attempt only when worker JSON has
the same scrape ID, phase ID, and attempt number; a transition window omits
the optional summary rather than combining identities. The browser clears a
previous attempt summary when a later version-2 payload omits it, so rejected
counters are not restored from local display memory.

When parallel phase attempts are active, service-info selects the lowest phase
ordinal deterministically, then the newest attempt for that phase. Worker JSON
activity and heartbeat updates are fenced by worker instance/start time so an
older process cannot replace a newer worker's fallback summary.
After standalone deferred-publication recovery, the worker detaches the
completed scrape before starting the next scrape operation. Service-info
therefore must not briefly report the prior scrape ID or open the new
acquisition phase against that completed row.

Matched candidate scrape `1300` accepted the reserved-descriptor projection:
the v2 plan remained 28 ordered descriptors, exactly
`post.checkpoint` and `post.deferred_registration_sync` reported
`reserved: true`, the other 26 reported `false`, and neither retired ID
created an attempt or outcome. All 355 candidate monitor samples returned HTTP
200 for readiness, the web shell, and the representative API probe while the
candidate published and unfroze.

Matched scrape `1296` accepted this additive contract with complete
publication parity and `0.0696%` end-to-end wall-clock overhead. Null-valued
compatibility fields may be omitted by JSON serialization. The brief external
service reset/502 in that window is separately attributed and excluded from
latency claims.

## Change checklist

For any API change:

1. update the domain endpoint file and `ApiEndpoints.cs` when a group changes;
2. update publication classification and required surfaces;
3. update integration expectations;
4. update shared TypeScript types;
5. update the web client and its tests;
6. update this document and any affected component/configuration page.

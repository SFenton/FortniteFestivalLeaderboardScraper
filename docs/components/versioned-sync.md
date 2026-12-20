---
status: canonical
owner: service
last_verified: 2026-12-13
last_verified_commit: b8112bcc
sources:
  - FSTService/Sync/
  - FSTService/Api/SyncEndpoints.cs
  - FSTService/Api/PublicationChangeMonitorService.cs
  - FSTService/Scraping/ItemShopService.cs
  - FSTService/SongCatalogRefreshWorker.cs
  - FSTService/HostedWorkerMode.cs
  - FSTService/Program.cs
update_triggers:
  - A sync domain, cursor, wire payload, mirror algorithm, worker role, storage path, or CDN rule changes.
---

# Versioned sync

The API service owns `GET /api/sync`, `GET /api/sync/artwork/{sha256}`, and
the independent receive-only `GET /api/sync/ws?v=1` hint channel. The version
router selects the highest schema supported by the requesting app version; a
sync cursor names each domain's independent epoch and revision. Invalid cursors
cause a clean reset instead of a client-visible parse error.

The `artwork` domain is included when the optional `domains` query is omitted,
preserving the released v5 cursor and ETag inputs. Explicit domain CSV values
select the intersection of canonical registered domains and the requesting app
version's eligible schemas. Tokens are validated, deduplicated, and sorted;
unknown but valid IDs are omitted. Explicit selection preserves positions for
registered non-selected domains and adds the canonical domain list to ETag
material. Manifest responses use `Cache-Control:
public, max-age=0, must-revalidate` and `Vary: Accept-Encoding`. A bounded
in-process LRU memo retains serialized responses by ETag and content encoding.

The `songs` domain reuses the lossless per-song projection behind `/api/songs`.
Its writer is hosted only in `ApiOnly` and `FrontendOnly`, never builds inside
`GET /api/sync`, and writes one atomic `<DataDirectory>/sync/songs/state.json`
under an exclusive `.writer.lock`. The ledger contains the current
publication and season, a digest over sorted song ID and raw-item SHA-256
pairs, inline song JSON, and bounded whole-revision changes. Reader processes
restat the file at five-second intervals. A previous non-empty catalog refuses
an empty or less-than-half replacement, and a delta requests a full reset when
its cursor is stale or the changed-item ratio exceeds 60%.

The artwork mirror is hosted only in `ApiOnly` and `FrontendOnly` roles and
starts after persisted catalog initialization. Catalog refresh
(`SongCatalogRefreshWorker`), unmatched-track shop catalog refreshes
(`ItemShopService`), and publication advances
(`PublicationChangeMonitorService`) all wake the mirror non-blockingly, while
the periodic loop remains the recovery path. Full-worker, registration-worker,
strict one-shot, and sticky read-only roles register no mirror.

State is filesystem-only under
`Scraper:DataDirectory/sync/artwork/`: an atomic `manifest.json`, immutable
`objects/<sha256>.img` files, temporary writes, and an exclusive
`.writer.lock`. Revision changes and delta retention are bounded by
`Scraper:ArtworkSync`; removed objects remain downloadable for seven days
before garbage collection. Every mutating pass owns the writer lease, reloads
the manifest from disk, sweeps abandoned temporary entries, and runs garbage
collection even when a provider pass is rate-limited. Corrupt manifests are
quarantined as `manifest.corrupt.json`; transient I/O failures abort that pass
without committing a replacement epoch. Pending deletes survive a failed
unlink for the next cleanup pass, and live item hashes are never deleted.
A catalog collapse below 50% suppresses removals.

## Sync hint WebSocket

`GET /api/sync/ws?v=1` is keyless, anonymous, rate-limited, and operational
live rather than publication-bound. It is not part of the
publication-route surface contract. A connection receives a full-state
`sync_hello`, followed by coalesced full-state `sync_changed` frames containing
the current publication, available artwork and songs positions, changed-domain
reasons, and a client spread delay derived from the connected population.
Frames are at most 1 KiB. Each connection has a one-frame drop-oldest queue and
a ten-second send timeout. Closing the output is also cancellation-aware and
bounded by ten seconds. Incoming text or binary data closes with WebSocket
policy violation.

`Sync:Offline:Enabled` defaults to `false`. When enabled, six opt-in domains
(`offline-meta`, `offline-dir`, `offline-boards`, `offline-bandboards`,
`offline-rankings`, `offline-profiles`) expose `fstc/1` manifests. The global
worker is their sole writer; a separate hourly 24-hour post-supersession blob
GC worker runs in every writable FullWorker, even when global domains are disabled; API
and frontend readers use a read-only blob store and atomic five-second
watermark polling. The global worker, subject worker and blob GC share the
scrape/retention background-quiescence fence: pause rejects new operations,
cancels active work and waits for those operations to exit before declaring
quiescence. The 24-hour profiles domain has its own publication;
directory epochs govern ordinal and profile coherence. Profiles contain only
subjects in the Top-N directory; published account and band rows outside that
set cannot allocate ordinals. The global builder reads ranking denominators
without backfilling the count cache. Solo/composite/family/combo rankings emit
all five metrics; band rankings emit the four metrics supported by their
published table. A valid zero percentile remains `0`; only missing or negative
values are `null`. The commit transaction rechecks the pinned publication,
freeze state and freeze timestamp immediately before commit. Cursors are `e<E>.<R>`
and retain 96 revisions. The blob route is immutable and explicitly refuses
ranges; it does not send `Content-Encoding`. The v2 WebSocket retains the v1
envelope, adds offline positions and `offline-subjects`, uses a 4 KiB safe
limit, and throttles standalone subject hints to 15 seconds. v1 remains
artwork/songs only and uses an independent sequence counter.

Monitor each domain independently: `offline-profiles` ordinarily rebuilds
when its 24-hour `ProfilesInterval` is due (or a profile blob is missing), so
it need not advance with the other five global domains on each publication.
A successful global-domain commit does not mean the separate
`offline-subjects` queue has drained. Subject manifests may still report
`ready` for a previous publication while their new builds are queued; compare
each subject's `publicationId` with the current publication when measuring
lag, and distinguish unbuilt subjects (`building`) from previously ready ones.

`GET /api/sync/subjects?appVersion=<version>&s=<csv>[&cursor=<cursor>]` is a
keyless operational read. It accepts 1–8 distinct lowercase `p:<32hex>` and
`b:<RFC4122 UUID>` subjects in a 400-character CSV. The single PostgreSQL
repeatable-read/read-only snapshot (2-second statement timeout) checks current
registration and never writes activity, even when selected-profile headers are
present. `ready` subjects have `s<epoch>.<revision>` positions; `building`
retries in 30 seconds, `not_registered` is stateless and purges local data,
and database failures return every subject as `unavailable` with a 60-second
retry and no ETag. Normal responses use `private, no-cache`; failures use
`no-store`. The flat subject cursor retains only ready subjects.

The FullWorker reconciler enqueues missing registrations at priority 0 and
publication/schema changes at priority 1; it sweeps orphans and reacts to
same-publication maintenance release. The subject worker uses a dedicated
advisory-lock connection and up to 32 claims. It permits four in-flight
subjects, but synchronous artifact construction currently serializes builds
within a batch; raising concurrency is deferred until post-statistics-fix
drain timing justifies it. Each nonempty batch logs the observed publication,
claimed and progressed counts, elapsed time, and slowest subject duration at
Info level, without subject identifiers; idle batches do not log. The worker
holds the shared blob GC lease through the PostgreSQL commit. Queue hooks
run in registration, backfill, band-processing and prune transactions; routine
activity touches enqueue only newly inserted registrations. Registration and
backfill hooks canonicalize 32-character hex Epic account IDs to lowercase so
index-safe `registered_users` lookups stay exact, while preserving non-hex
synthetic IDs and ignoring non-hex players when queueing offline subjects. Backed-off subject
pairs do not occupy claim slots; empty or entirely deferred/frozen batches
pause for two seconds. The commit locks and rechecks the pinned publication and
freeze timestamp inside PostgreSQL; a rollover or freeze change rolls back the
manifest, watermark and queue together. Subject blobs are excluded from global
commit supersession; subject manifest replacements and the shared GC mark only
unreferenced subject blobs for their 24-hour grace. The 11 bounded
artifacts share the global immutable blob transport: player scores, rankings,
rank history, score history, bands and rivals; band profile, scope-keyed song
rows, rank history and extremes. Document artifacts preserve live JSON; missing
optional cache leaves are omitted, while missing mandatory player/overall-band
sources retain `building` until a publication provides them. Offline band
configuration materialization holds the publication-state share fence through
its write transaction; a general freeze aborts that subject build without
changing live band endpoint materialization behavior.

Configure an additional Cloudflare Cache Rule for extensionless
`/api/sync/offline/v1/*` paths, respecting origin `Cache-Control`. The
origin sends one-year immutable caching and `Accept-Ranges: none`.

Connections are capped at 50,000 globally and 64 per IP by default; capacity
rejections return `503` with `Retry-After: 60`. Publishers trail-debounce for
two seconds with a ten-second maximum wait and observe replica state every
five seconds; frequent notifications cannot restart that observer deadline,
including while a batch is coalescing. Publication hints wait up to three seconds for the songs ledger
to align. Startup/read-only request guarding remains unchanged, so WebSocket
upgrades in sticky or rollout read-only states continue to receive `503`.

The mirror pauses downloads when available filesystem space falls below
`Scraper:ArtworkSync:MinFreeBytes`, while retaining cleanup and manifest
maintenance. Existing image files are verified by length and SHA-256 and are
rewritten atomically when truncated or mismatched. Unexpected pass exceptions
are logged and retried with capped exponential backoff without terminating the
hosted mirror.

Downloads are HTTPS-only and host-allowlisted, never follow redirects, reject
unsupported magic bytes and objects larger than 8 MiB, and use the hash of the
actual validated bytes. `429`/`503` Retry-After values are capped at ten
minutes and abort the pass. Other item failures use bounded exponential
backoff while retaining the previous valid object.

## Cloudflare cache requirement

Extensionless `/api/sync/artwork/*` paths are not cached by Cloudflare defaults
(`DYNAMIC`). Before enabling production artwork sync, configure a Cloudflare
Cache Rule matching URI paths beginning with `/api/sync/artwork/` to be
**Eligible for cache** while respecting the origin `Cache-Control` response.
Verify a second request with `curl -I` and require `cf-cache-status: HIT`.
The API's one-year immutable object headers are authoritative; do not replace
the rule with a development-only cache-everything policy.

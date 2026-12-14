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

# Versioned artwork sync

The API service owns `GET /api/sync` and
`GET /api/sync/artwork/{sha256}`. The version router selects the highest
schema supported by the requesting app version; a sync cursor names each
domain's independent epoch and revision. Invalid cursors cause a clean reset
instead of a client-visible parse error.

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

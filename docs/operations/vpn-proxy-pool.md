---
status: canonical
owner: operations
last_verified: 2026-12-09
last_verified_commit: 7f91c282
sources:
  - FSTService/Program.cs
  - FSTService/ScraperOptions.cs
  - FSTService/Scraping/ProxyPool.cs
  - FSTService/Scraping/PiaRegionRotator.cs
  - FSTService/Scraping/ResilientHttpExecutor.cs
  - FSTService/Scraping/GluetunContainerRecycler.cs
  - FSTService/Scraping/PiaServerListClient.cs
  - deploy/docker-compose.yml
  - tools/fst-worker-compose-guard.sh
  - tools/fst-worker-compose-guard.test.mjs
  - /home/sfenton/Docker/FestivalServiceTracker/docker-compose.pia-30.yml
update_triggers:
  - Proxy selection, pacing, transport, Gluetun services, provider overlays, self-heal, or guard contracts change.
---

# VPN proxy pool

## Why it exists

High-volume Epic leaderboard/history collection can encounter exit-IP-scoped
CDN blocks, rate limits, and unhealthy tunnels. A single exit can therefore
stall a scrape even when the request and credentials are valid.

FST uses independent Gluetun containers as HTTP proxy endpoints so it can:

- distribute requests across exit IPs;
- cool down only the affected exit after a CDN block;
- retry on another healthy endpoint;
- pace and bound concurrency per endpoint;
- restart a broken tunnel without restarting the worker;
- optionally change a rate-limited PIA exit to a separately qualified region
  without changing its proxy hostname or increasing Epic requests;
- keep PostgreSQL, API serving, browser traffic, and unrelated HTTP clients off
  the VPN path.

This is traffic isolation and resilience, not anonymity for the whole stack.

## Request path

```mermaid
flowchart LR
    EpicClient[Leaderboard/history HTTP client]
      --> Handler[ProxyRoutingHttpMessageHandler or curl transport]
      --> Pool[ProxyPool lease]
      --> Gluetun[Gluetun HTTP proxy :8888]
      --> Epic[Epic API/CDN]
    Pool --> Control[Gluetun control :8000]
    Worker[Worker-only Docker control] -. tunnel restart .-> Gluetun
    Pool -. opt-in PIA region change .-> Control
```

`Program.cs` installs proxy routing only for proxy-aware Epic clients. Auth,
database, web, health, and general service traffic use normal networking.

## Endpoint contract

The worker receives four index-aligned arrays:

- `Scraper:ProxyUrls`
- `Scraper:ControlUrls`
- `Scraper:VpnProviders`
- `Scraper:ContainerNames`

When `ExpectedProxyEndpointCount` is nonzero, each array must contain exactly
that many non-empty entries. Proxy and control hostnames must match the aligned
container and expected internal ports. Container names must be unique.

No direct endpoint is appended to a configured pool. An empty pool uses the
normal direct HTTP handler.

## Selection and failure handling

The pool supports active/standby rotation or least-in-flight selection.
Per-endpoint request starts, concurrency, connection reuse, cooldown, and
rotation are configurable.

On a CDN block:

1. mark and cool the endpoint immediately;
2. retry through another available proxy;
3. if every proxy is cooling down, wait for pool recovery;
4. pause globally only when the request was not associated with a known proxy.

Transport, timeout, and server failures use separate thresholds; rate limits
are handled per response.
Curl can be the primary proxied transport so production behavior matches proxy
qualification canaries. Same-drive scratch is required for curl bodies.

Each HTTP 429 immediately cools the endpoint that returned it; it does not wait
for the ordinary HTTP-failure threshold. The cooldown is the greater of the
configured base cooldown and a positive `Retry-After` value (delta-seconds or
HTTP-date), and an already later cooldown is retained. Success reports reset
failure counters but never shorten an active cooldown. Retry waits are
cancellation-aware and no additional wire send is issued while all endpoints
are cooling.

### Optional PIA egress refresh (region rotation)

`Scraper:ProxyRegionRotationEnabled` is **off by default**. The worker may
enable it only with a complete aligned PIA pool, the existing curl transport
and same-data-directory scratch, and either an explicit list of
operator-qualified PIA regions or reconnect-in-place. It does not turn on
legacy active/standby proxy selection.

#### Why it exists: per-IP edge rate limits

Since September 2026 Epic's leaderboard edge returns HTTP 429 with an HTML
"Rate limited — you are visiting our service too frequently" page (not the
JSON `errors.com.epicgames.common.throttled` body). The limit is per egress IP
and behaves like a token bucket: a fresh egress served roughly 50–150
requests before its first 429, while an exhausted egress returned 429 within
about one second of every 45-second cooldown, leaking only about 0.3
successful requests per second. With 24 static exits that capped leaderboard
acquisition near 7–10 successful requests per second, with each exit cooled
about 95% of the time. Changing the region label alone does not help; what
matters is a **new, rested egress IP**.

#### November 2026: account-wide 429s

From scrape `2149` (started 2026-11-18 21:04Z) the 429s stopped following the
per-IP pattern above. All 75 exits were held back at once. Freshly refreshed
egresses failed after zero or one successful request, and the whole pool
leaked about one successful request per second. `2149` ran for more than 960
minutes with about 602,000 retries and failed band scope completeness. `2150`
logged about 594,000 retries at about 57 successful requests per minute,
against about 18,500 normally. `2151` stalled on deep 100-page leaderboards.
The same exits got Epic's normal HTTP 401 for unauthenticated requests, so the
IPs themselves were not blocked. That points to a limit on the Epic account
or token, but this was not tested.

The worker was stopped from 2026-11-20 07:37Z to 17:16Z. After it restarted,
scrape `2152` saw no 429s and ran at its normal pace. It is not known whether
the pause reset the limit or Epic lifted it on its own. Region refresh cannot
work around a limit of this kind. When every exit is throttled within seconds
of a refresh, a long pause of the worker is the only remedy found so far.

#### Trigger and scheduling

After the configured count of consecutive HTTP 429s for one exit (production
uses 1), the pool records that exit's known egress as rate-limited, holds the
exit out of selection immediately, and schedules one refresh. An optional
request budget can refresh an exit proactively after a number of successes on
one egress. A per-exit minimum interval, an optional global start spacing, and
a bounded number of concurrent refreshes (never the same exit twice) prevent
mass reconnection. Successful requests reset the 429 trigger count. CDN blocks
keep their existing separate handling. When container self-heal would restart
an exit after tunnel-level transport failures, an enabled refresh is tried
first (a restart returns to the static region, which may itself be dead); a
refresh that cannot reach the control API makes the next restartable failure
use the existing container restart.

#### Refresh

The worker waits up to `ProxyRegionRotationDrainSeconds` for in-flight leases
to finish, then proceeds; every lease is stamped with a tunnel generation, and
success/failure/429 reports from an older generation are ignored so a request
cut by the reconnect cannot cool, burn, or restart the replacement tunnel.

It first probes the exit's real current egress (the census value may be
missing or stale) and, for a 429 trigger, records that egress as rate-limited.
It reads the Gluetun control settings **without logging the response** (which
can contain VPN credentials; only a short sanitized outcome scalar is ever
logged) and requires a single-region OpenVPN PIA selector
with no competing city/name/country/hostname filters. Candidates are, in
order: an in-place reconnect of the current region (`PUT /v1/vpn/status`
stopped, then running; Gluetun's random selection connects another server),
followed by the qualified region list rotated per exit and attempt (`PUT
/v1/vpn/settings` with only a region selector). A healthy PIA reconnect
produces real egress in about 3 seconds; a dead server fails its OpenVPN TLS
handshake after about 20 seconds, so each candidate has a short verification
window and the rotator moves to the next candidate instead of waiting.

A candidate is accepted only when a real curl IP-echo probe through that exit's
proxy (the existing benign endpoint, **not Epic**) returns an egress that:

- differs from the exit's previous egress;
- is not another exit's known or pending egress (claimed atomically by the
  pool, so concurrent refreshes cannot land on the same egress);
- has not returned HTTP 429 within `ProxyRegionRotationBurnedEgressTtlSeconds`;

and the control API reports the candidate region and Docker reports the
container healthy. A reachable but unacceptable egress moves to the next
candidate after a short settle. Neither a `running` control response, Docker
`healthy`, nor cached Gluetun public-IP metadata alone qualifies a tunnel.

#### Targeted server selection

On 2026-10-04 a PIA exit's egress address was the address of the OpenVPN
server it connected to. Since the December 2026 server migration it is a
separate NAT address (a pin to `145.63.172.133` egressed as
`158.173.185.223`), so the worker tracks the pinned server and the observed
egress separately (see [December 2026](#december-2026-port-1198-withdrawal-and-one-session-per-server)).
Gluetun's control API accepts
`server_selection.openvpn.endpoint_ip`: with a region selector it connects to
exactly that server, using the server's own name for TLS verification, in
about 3 seconds (8/8 on a disposable clone across two regions). `0.0.0.0`
clears the pin and restores random selection. Random reconnects, by contrast,
wasted most attempts in production: on scrape `1465` (40 exits) 6,489
successful refreshes needed about 15,000 more rejected or failed candidates
(5,065 still rate-limited, 1,930 peer duplicates, 1,096 unchanged), so a
refresh averaged about 10 seconds.

With `ProxyRegionRotationTargetEndpoints`, the pool keeps a catalog of known
server addresses per region, learned from verified refreshes (the pinned
server when there is one, otherwise the egress) and from new candidate egress
rejected only as rate-limited or peer-held (never from a merely unchanged
egress). Each attempt first reserves, as the exit's pending egress, a catalog
address in a qualified region that no exit holds, claims, or is pinned to,
that is outside the rate-limited window, that is not backing off after a
failed pin (10 minutes, doubling to 6 hours; a verified use or a corrected
region clears it), and, once the exit's own server list has been seeded, that
is in that list. Candidates with fewer consecutive failed pins come first,
then the least recently used. A pin counts as failed only when its tunnel
yields no egress at all; a NAT egress rejected as rate-limited or peer-held
is a normal candidate rejection, not a server failure. With
`ProxyRegionRotationTargetMinRestSeconds`, a target must also have been
unused for that long. Equally rested servers (for example never-used seeded
ones) are chosen in random order. The attempt pins the exit to that server
and verifies it exactly like any candidate. When nothing qualifies (for
example right after a worker start, before the catalog has learned
addresses), the attempt falls back to the random candidate list; on a pinned
exit (or after a pin request whose outcome is ambiguous) that fallback and the
restoration rollback clear the pin instead of reconnecting, because an
in-place reconnect would return to the same server. Restoration may still
keep a working pinned tunnel, which is the normal state after a targeted
refresh. Container restarts and the Compose selector never carry a pin, and
the guard's static `OPENVPN_ENDPOINT_IP` rejection is unchanged.

Learning alone keeps the catalog small, because Gluetun's random choice
reaches only part of each list. With
`ProxyRegionRotationSeedServerCatalog`, the worker also reads every exit
container's runtime server list through the Docker archive API (read-only;
the archive is buffered in memory, because Docker.DotNet's stream ends early
under `TarReader`) at startup and hourly, and adds qualified-region UDP
addresses it does not know yet; learned entries keep their verified region,
use time, and failure state. Seeding also records which regions each exit's
own list contains: targets and random region-change candidates for that exit
come only from qualified regions in its list (all qualified regions until its
list has been read), so a region missing from one container neither fails its
refreshes nor backs off servers that other exits can use. The seeding log
line reports how many exits lack each qualified region. On 2026-10-04 the 50
lists plus the image list held 4,222 distinct addresses in the eight
qualified regions, and 24 of 24 randomly sampled ones connected when pinned
on a disposable clone.

Live canaries on 2026-10-04 (50 exits, full leaderboard network windows):

| Scrapes | Refresh | Successful requests/min | Network window | Successes per retired egress | Refresh time |
|---|---|---:|---:|---:|---:|
| 1466–1467 | random | 6,011–6,323 | 104–109 min | ~100 | 10–12 s |
| 1468–1469 | targeted, learned catalog | 8,210–8,398 | 77–79 min | 83 | 4–6 s |
| 1470 | targeted, seeded catalog | 12,494 | 51 min | 103 | ~5 s |

With learning only, learned servers first had to leave the rate-limited
window (about five minutes), and per-minute throughput then oscillated
(about 3,500–12,800) because the learned catalog (about 450–600 servers)
cycled every five to seven minutes: a server reused after 300–450 seconds of
rest averaged about 76 successful requests against about 92 on first use. The
seeded catalog (4,222 servers) removed that limit: about 120 targeted
refreshes per minute, 0–6 failed pins per minute, no random reconnects,
restorations, or quarantines, about 36 of 50 exits selectable, and HTTP 429s
at 3.2%. Seeded scrape `1470` logged about 1,400 retried curl
`wrong version number` (TLS) errors through its exits, against about 300 per
learned-catalog scrape; none exhausted a retry budget.

The container lists differ only while each exit's Gluetun updater has
refreshed its own copy. Exits recreated from one image share that image's
list, and the updater cannot then repair it: on 2026-11-03 it timed out
fetching PIA's list through the tunnel. That day all 75 exits were recreated
from the 2026-10-29 image, whose PIA list (dated 2026-08-06) holds 658
qualified addresses. The running worker kept its 4,436-server catalog, and
scrape `1915` finished leaderboard fetch in 33 minutes. The next worker
start (scrape `1916`) could seed only those 658: about 75 were rested,
refresh candidates were rejected as rate-limited (1,741) or peer-held
(2,071) against 3 and 0 in `1915`, and successful requests per minute fell
from about 20,000 to about 10,000.

Two settings remove that dependence on the containers:

- `ProxyRegionRotationSeedFromPiaServerList` fetches PIA's public v7 server
  list directly from the worker (not through an exit): 20 times three seconds
  apart at startup, then every `ProxyRegionRotationPiaServerListIntervalSeconds`.
  It adds new OpenVPN UDP addresses of online qualified regions. Each response
  names only three random servers per region: 40 fetches found 340 qualified
  addresses, only 47 of them in the image list. When the catalog is full
  (8,192 addresses), a new address replaces the server with the most
  consecutive failed pins, and only after at least three.
- `ProxyRegionRotationPersistServerCatalog` saves the catalog (address, region,
  last use, failed-pin backoff) and the unexpired rate-limited egress to
  `pia-server-catalog.json` in the data directory every minute and at
  shutdown, and loads it at startup. A restart then keeps its rest and
  rate-limit knowledge instead of re-learning it during the next scrape.
  Malformed entries, non-IPv4 addresses, and unqualified regions are skipped,
  future timestamps are clamped, and an unreadable file starts an empty
  catalog.

A rotated exit is immediately selectable (its old cooldown belonged to the
spent egress); an explicit `Retry-After` is still honored. While refresh is
enabled, an HTML edge 429 on a proxied request is handled per exit and is not
reported to the adaptive concurrency limiter; otherwise the expected ~3% of
per-IP 429s pins global DOP at its floor. Non-HTML 429s (which indicate an
aggregate or account-level throttle rather than a burned exit IP) still reduce
global DOP, honor any explicit `Retry-After`, and do not burn egress, apply
the 45-second exit cooldown, or trigger VPN tunnel rotation.

Those per-exit edge 429s also have their own retry budget (12 retries, each
routed to another exit) before they consume the caller's status-retry budget.
Leaderboard pages allow four status attempts for 5xx/409 responses (`MaxRetries
= 3`) and up to 10 retries (`MaxRateLimitRetries = 10`) with capped exponential
backoff and jitter for non-HTML HTTP 429 responses so transient aggregate rate
limits do not drop pages and fail `scope_completeness` (scrapes `2362` and
`2363`). `ResilientHttpExecutor` also logs a sampled (once per 60 seconds)
sanitized HTTP 429 diagnostic carrying `Content-Type`, `Retry-After`, and JSON
Epic error metadata fields (`errorCode`, `numericErrorCode`,
`originatingService`) without leaking headers, tokens, or raw bodies.

HTTP 409 responses are retried like 5xx (same budget, routed to another exit,
not counted by the adaptive limiter). Epic's edge returns them as HTML pages
on rare leaderboard requests. Before this, a single 409 left its scope
incomplete and the completeness gate refused scrapes `1703`, `1719`, and
`1913`.

#### Restoration and quarantine

When every candidate fails or the overall deadline expires, the worker first
keeps the current tunnel if it still has real, peer-distinct egress (a
rate-limited egress is acceptable here; candidates are often rejected only for
that reason), because the prior or static region may itself be failing TLS.
Otherwise it returns the exit to its prior region (or reconnects it) and
verifies the same way. Gluetun can hold a control request until an in-progress
OpenVPN handshake with a dead server gives up (about 20 seconds), so the
worker's control client allows 30 seconds and treats a control-call timeout as
a failed step (next candidate, then container restart), never as the overall
restoration deadline. If control rollback fails,
it restarts only that proxy container, restoring its static Compose selector,
and verifies again. Restoration never accepts another exit's egress; a small
static region can reconnect to a server a peer already uses, so a working but
duplicate restored tunnel is reconnected (up to six times) to another random
server instead of being declared unrecoverable. If recovery cannot be
verified, that exit is quarantined. With
`ProxyRegionRotationQuarantineRetrySeconds` set, the census loop retries a
full verified refresh after that delay (doubling per consecutive failure, up to
one hour) and the exit rejoins selection only after a `Rotated` or `Restored`
result; with the default `0` it stays quarantined until operator intervention
or a guarded worker restart. Cancellation stops
queued waits and attempts restoration after a tunnel change. Gluetun control
settings are ephemeral: Docker/container restart returns a refreshed exit to
the production-owned static Compose region. The host-side boot guard
requalifies every effective exit before starting the worker. API/web roles
cannot enable refreshes or receive Docker control.

#### Egress census and telemetry

Because the pool no longer probes every peer on each refresh, it keeps each
exit's egress current with a background census: at most one IP-echo probe per
exit every five minutes, two at a time, skipping refreshing or quarantined
exits. An out-of-band change (for example Gluetun's own health restart) starts
a new generation; two exits sharing an egress schedule a refresh.

Proxied curl sends start their per-attempt timeout only after an exit lease
is held (`Scraper:ProxyRequestTimeoutSeconds`, default the executor's 30
seconds). Waiting for an exit is pool back-pressure: before this, requests
queued behind 96 exit slots at DOP 200 timed out uniformly across songs and
pages, were retried, and counted as adaptive-limiter failures without ever
reaching an exit. A second per-minute line, `Proxy send latency`, reports send
and lease-wait p50/p90/p99/max milliseconds and genuine send timeouts.

Once a minute the pool logs `Proxy pool summary` with successful and
rate-limited responses (and how many 429s were HTML edge pages), stale
reports, refreshes scheduled/started/rotated/restored/deferred/unsafe, mean
refresh duration, mean successes per retired egress, targeted pins reserved
and failed, and exit states (selectable, cooling, refreshing, quarantined,
known egress, rate-limited egress set size, known catalog servers, and
currently targetable "rested" servers). Use these denominators, not raw 429
counts, to judge throughput changes.

#### Qualifying regions

An allowlisted region is an **eligibility and safety boundary**. Qualify it on
a non-effective spare first with repeated control-API region changes and
reconnects plus real IP-echo egress, never Epic traffic. On 2026-09-26 spare
trials, US New York, US Denver, CA Montreal, US Florida, US California,
Netherlands, and CA Vancouver reconnected in about 1–9 seconds on every
attempt. US Texas, US Seattle, US Chicago, US Atlanta, US Silicon Valley, US
East Streaming Optimized, UK London, DE Frankfurt, and US Washington DC failed
every OpenVPN TLS handshake; CA Toronto, US Ohio, US Salt Lake City,
Switzerland, and France were intermittent. Requalify before relying on these
lists; PIA server health changes.

On 2026-10-02 a disposable spare Gluetun clone (UDP, eight region changes
each, real IP-echo egress) qualified US East: 8/8 healthy reconnects with 5
distinct egress addresses; the embedded server list carries 6 US East servers
and 96 addresses, comparable to the existing regions (73-109). US Michigan and
CA Ontario reached healthy egress on only 2/8 attempts and US Ohio on 1/8, so
they stay excluded. Traceroutes and TCP probes from the host showed many large
PIA ranges failing at the ISP's first upstream hop (ICMP network-unreachable
or TCP timeouts) with no gateway block rule, so unreachable regions reflect the
path from this site rather than Gluetun's server list. Because throughput is
bounded by how many distinct, non-rate-limited egress addresses the refresh
can reach, each added qualified region widens that pool.

On 2026-10-04 disposable clones (ipify only) retested 42 regions with one
region change and three reconnects each. Bahamas, Venezuela, Ecuador,
Uruguay, Costa Rica, and Guatemala then passed 8/8 deeper trials and Peru
4/4; their 280 image-list addresses do not overlap the eight qualified
regions. Almost every other US and European region (including US Texas,
Washington DC, Chicago, Seattle, Atlanta, Houston, Virginia, UK London, and
DE Frankfurt) reached egress on 0–3 of 4 attempts. A region also has to exist
in **every** effective container's runtime server list: Gluetun's updater
(`UPDATER_PERIOD`) rewrites each container's list on its own schedule, and on
2026-10-04 only Bahamas among those Latin American regions was present in all
50 lists (the eight qualified regions were, with at least 43 addresses each).
A region change or pin to a region missing from a container's list fails on
that container, so with catalog seeding the worker offers each exit only the
qualified regions in its own list (see Targeted server selection).

Random-reconnect qualification is not enough for targeted refresh, which pins
arbitrary addresses from the lists. With all six added in production (scrape
`1477`, 75 exits), pinned servers connected for Venezuela 45 of 45 times but
for Ecuador 16%, Guatemala 18%, Bahamas 31%, Costa Rica 37%, and Uruguay 38%
of attempts (the original eight regions: 91–100%). The failed pins, each a
12-second attempt, grew to about 40 per minute as backoffs expired and cut
throughput by roughly a tenth. Venezuela alone stayed in for scrape `1478`,
but once the union of its lists was seeded only 19 of 64 pins (30%)
connected, so from scrape `1479` the allowlist is again the original eight
regions. Qualify a new region by pinning a sample of every address its lists
carry (not by random reconnects) before adding it.

The failures are not explained by Gluetun's embedded PIA server list. On
2026-09-27 the list shipped in the running Gluetun image was 52 days old and
kept none of US Las Vegas's 86 or CA Toronto's 74 addresses, but loading a
fresh list (the image's `update -providers "private internet access"` command
run on the host network, 536 servers) into a spare and restarting it did not
make US Las Vegas, CA Toronto, or Switzerland connect: OpenVPN TLS key
negotiation still failed. The in-tunnel updater also times out reaching PIA's
server list.

#### December 2026: port 1198 withdrawal and one session per server

From 2026-12-02 leaderboard fetch rose from about 35 to about 160 minutes
with no FST release. On 2026-12-09 (scrape `2360`) the worker reported
`exits selectable=9–11 quarantined=63–65 knownEgress=12–13/75`. Docker
showed 14–17 healthy exits, and in one hour the exits logged 77 OpenVPN
`Initialization Sequence Completed` lines against 5,638
`TLS key negotiation failed` lines (`read UDPv4 [EHOSTUNREACH]`).

Findings (read-only UDP OpenVPN reset probes from the host plus disposable
spare Gluetun clones with ipify only):

- **PIA stopped answering UDP 1198**, the port of Gluetun's `normal`
  encryption preset. Of 432 addresses in a freshly generated list for the
  eight rotation regions, 31 replied on 1198 and 354 on 8080. PIA's
  advertised UDP ports (8080, 853, 123, 53) require the `strong` preset
  (RSA-4096 CA); a strong/8080 clone connected 20 of 20 pins.
- **PIA moved its servers to new address ranges.** A random sample of 80
  worker-catalog addresses outside the fresh list's prefixes replied on
  neither port (0/80), and the worker's 5,540-address catalog was about 85%
  stale. The Gluetun image's embedded list (image built 2026-11-07) and the
  containers' updater copies were stale too.
- **Egress is now a NAT address** unrelated to the server address. The
  worker recorded the egress as the server and never touched the pinned
  server's last-use time, so the same least-recently-used server was
  re-pinned to several exits (four on one address). The in-use exclusion
  compared egress against server addresses and never matched.
- **PIA drops one of two concurrent sessions on one server address.**
  After switching to strong/8080 with a shared list, exits logged
  `Inactivity timeout (--ping-restart)` about every two minutes plus
  `AEAD Decrypt error` (111 kicks across 38 exits in 7 minutes). Exits sharing
  a server address were kicked 31 of 34 times, exits alone on theirs 5 of 12.
  The one same-name, different-address pair stayed up, so the limit is per
  address. A pin outside the container's list succeeds (HTTP 200); a region
  missing from it returns 400.

Recovery (operator-approved, Gluetun containers only; `fstworker` and
`fstservice` were not restarted):

1. In the production overlay's `x-pia-env` anchor, set
   `PRIVATE_INTERNET_ACCESS_OPENVPN_ENCRYPTION_PRESET` to
   `${PIA_OPENVPN_ENCRYPTION_PRESET:-strong}`, `OPENVPN_ENDPOINT_PORT` to
   `${PIA_OPENVPN_ENDPOINT_PORT:-8080}`, and `UPDATER_PERIOD` to
   `${PIA_UPDATER_PERIOD:-0}`. The backup is
   `docker-compose.pia-30.yml.pre-pia-recovery-20261209`.
2. Generate a fresh list with the image's updater on the host network
   (`update -providers "private internet access"` with
   `STORAGE_SERVERS_DIRECTORY_PATH=/gluetun/servers` and an output volume).
3. Probe every address of the exits' static regions with a UDP OpenVPN hard
   reset on port 8080 and keep only those that reply (490 of 601).
4. Partition them so that no address belongs to two exits: each exit gets up
   to three addresses of its static region, and leftover addresses in the
   eight rotation regions are spread round-robin over the other exits.
5. Recreate each exit with `up --no-start --no-deps --force-recreate`, copy
   the full storage directory and then that exit's partition into
   `/gluetun/servers/private internet access.json`, and start it. The storage
   manifest uses absolute paths, so a plain recreate silently falls back to
   the stale image list; `docker restart` keeps the injected list.
6. Keep `UPDATER_PERIOD` at `0`, so the 24-hour in-tunnel updater cannot
   overwrite the disjoint lists. With the updater off, repeat steps 2–5 when
   PIA moves servers again.

The scripts, probe, and per-exit lists are on the FST drive under
`fst-data/ops/pia-recovery-20261209/` (no credentials).

Results at 18:57Z, after both rollouts:

- Docker: 75 of 75 healthy.
- ipify through each exit's proxy: 72 of 75, with no shared server address and
  no duplicate egress.
- Kicks: 2 inactivity timeouts and 0 AEAD errors across 75 exits in the
  6 minutes after the disjoint rollout.
- The running worker's quarantine retries readmitted exits without a restart:
  `exits selectable=62 cooling=1 quarantined=12 knownEgress=64/75`.

The worker fix tracks each exit's pinned server and keeps it out of every
other exit's targets. It credits and rests the server rather than the NAT
egress, and fails a pin only when it yields no egress. It also restricts
targets to the exit's own seeded list (disjoint in production) and ranks
fewer failed pins first. A worker built with it no longer depends on the
stale catalog to avoid shared servers. Unpinned refreshes still learn their
NAT egress as a catalog address; a seeded exit never targets such an entry
because it is not in the exit's own list.

#### December 2026: aggregate non-HTML 429 ceiling and exact RPS pacing

Expanding the disjoint per-exit lists from 8 rotation regions (368 IPs) to
60 fast UDP 8080 regions (1,585 disjoint IPs, artifacts under
`fst-data/ops/pia-region-egress-20261209/` and
`fst-data/ops/pia-region-expansion-20261209/`) quadrupled successful rotations
from ~21/min to 80–115/min with 0 failed pins, yet sustained throughput on
scrapes `2362` and `2363` stayed flat near **~4,310–4,380 ok/min (~72.5
req/s)** with `html=0` non-HTML 429s hitting fresh cross-region tunnels within
seconds of rotation. Faster rotation doubled the non-HTML 429 rate from ~3.1%
to ~6.5–7%, causing 4-attempt retry exhaustion (`incomplete=9` on scrape
`2362`, `incomplete=2` on scrape `2363`).

Lowering `PIA_MAX_REQUESTS_PER_SECOND` to `70` on `18980d6d` dropped scrape
`2364` to **0 HTTP 429s, 0 rotations, 0 ms lease wait, and 75/75 selectable
exits** across 21,500+ requests, confirming the ~72.5 req/s ceiling is
aggregate rather than per-IP. Because `AdaptiveConcurrencyLimiter` previously
truncated `maxRequestsPerSecond / 20` via integer division on 50 ms ticks
(turning `70` into `60 req/s`), the token bucket now uses remainder
accumulation across 50 ms ticks so any configured RPS `>= 20` averages to the
exact target rate. Non-HTML 429s on a refresh-enabled pool no longer burn
egress or trigger tunnel rotation, and leaderboard page fetches now retry
non-HTML 429s up to 10 times with capped exponential backoff.

## Self-heal boundary

Repeated tunnel-level transport failures can restart the aligned container
(or, with the optional egress refresh enabled, first reconnect it through the
control API). CDN blocks alone cool/fail over; they do not prove a tunnel is
broken.

Only `fstworker` receives `/var/run/docker.sock`. API/frontend roles use
`DisabledProxyContainerRecycler`, which rejects restart requests (and returns
no server lists). Catalog seeding only reads Gluetun's server-list file
through the archive API; it never writes into a container. The recycler
normally restarts a container without rewriting provider selectors; legacy
recreate/city-selection support exists for provider-specific workflows.
Once a restart has requested the stop, it always finishes with a start on its
own bounded token, waiting for a canceled stop to settle first. Docker records
an API stop as explicit, so the `unless-stopped` policy never revives the
container. On 2026-10-02 a restoration deadline fired between stop and start
during scrape `1458`, and `pia-gluetun-14` stayed exited, while its quarantine
retries (control-API only) could not reach it, until an operator ran
`docker start`.
The PIA-only control API change above never writes `SERVER_CITIES` or
`SERVER_NAMES`, so it does not reuse AirVPN's legacy Docker recreate path.

The recycler cannot repair boot before `fstworker` starts. The production
startup contract therefore has a separate host-side boundary:

1. the production-owned orchestrator starts core services and the exact
   effective proxies with a plain idempotent `up -d --no-deps`;
2. `tools/fst-worker-compose-guard.sh --recover-start` takes the shared
   Compose-directory worker-start/recreate lock and validates the merged
   continuous config with `--profile worker`, then validates the `worker`
   profile and `on-failure:5` policy;
3. it requires healthy PostgreSQL/API readiness, a stopped worker, an idle
   update, and unfrozen public reads;
4. it waits up to 360 seconds for initial effective-set convergence;
5. it may force-recreate only the still-unhealthy effective services, each once
   and no more than three total by default, then waits another 360 seconds;
6. it runs the existing DNS, control, HTTP-proxy, and distinct-egress probes
   before recreating only `fstworker`;
7. it requires worker container health plus a new, fresh operational heartbeat;
8. one 1,800-second default total deadline caps the complete recovery path.

Non-effective canonical services are ignored, healthy services are not
recreated, and no spare is promoted automatically. A failure starts no worker.

The exits can drift unhealthy while the worker is stopped, because only the
running worker refreshes them onto PIA's live server list. After the long
2026-11-20 pause, four exits stayed unhealthy even after they were recreated,
so steps 5 and 6 refused to start the worker that would have repaired them.
For that case an operator may pass `--allow-unhealthy-proxies N` to
`--recover-start`, `--recreate`, or `--check`. N defaults to 0 and may be at
most a quarter of the effective set. With it, step 5 still recreates the
unhealthy exits when they are within the recreate cap, and skips recreation
when they are over the cap but within N. The worker starts when no more than
N exits are still unhealthy at the end of the window. Step 6 skips the
tolerated exits and runs every probe on the rest. Output lists each tolerated
exit and an `unhealthy_tolerated` count. Run-once actions do not accept the
option, and the boot handoff does not pass it.
After worker start, cleanup stops it only while the operational state remains
idle and unfrozen; active/frozen work remains running for the no-progress
watchdog. Core service containers are never restarted by this path.
Proxy-only force-recreate commands name only the unhealthy effective services
and do not enable or target the worker profile.

## Compose layouts

| Layer | Purpose |
|---|---|
| Root template | Four core services; proxy examples inactive |
| `deploy/` template | Four optional AirVPN Gluetun endpoints |
| Production base | Core services plus a larger provider pool |
| Standard PIA overlay | 75 effective aligned endpoints; since 2026-12-09 OpenVPN `strong` preset on UDP 8080, updater off, disjoint per-exit server lists (60 canonical / 50 effective on 2026-10-04) |
| Optional expansion overlays | Additional endpoints/recovery variants owned by the production project |

The PIA guard requires the overlay filename `docker-compose.pia-30.yml` (a
historical name), a canonical count `Scraper:CanonicalProxyServiceCount`
between 30 and 80 with exactly `pia-gluetun-1` through `pia-gluetun-N`
defined, an effective count no greater than the canonical count, exact service
names, aligned arrays, PIA provider labels, and matching worker dependencies.
Canonical services beyond the effective arrays are spares the worker does not
use; define and qualify new exits that way before adding them to the arrays.
The
optional 80-endpoint expansion is a separate production-owned topology and is
not the standard guard target.

The operator-approved September 2026 handoff replaced TLS-failing
`pia-gluetun-4` with the previously qualified Vancouver `pia-gluetun-3`,
excluded TLS-failing `pia-gluetun-19`, and retained healthy
`pia-gluetun-20`. The production-owned `.env` count, overlay default, four
indexed arrays, and worker dependencies now agree at 24. The full worker
guard verified 24 healthy, distinct exits and unchanged `800/32/4`
aggregate/per-exit/concurrency ceilings before stopping the slow candidate
and again before the guarded worker-only restart. Scrape 1427 failed through
the exact interrupted-acquisition and official failure-isolation paths;
published 1424 remained intact and reads were unfrozen before the new worker
started. Vancouver's tunnel and egress qualification is not evidence that
its city avoids Epic 429s; compare bounded official-scrape outcomes before
claiming regional relief.

On 2026-09-26 the owner-authorized egress-refresh release stopped scrape 1430
through the interrupted-acquisition normalization and official
failure-isolation paths (published 1424 preserved) and started scrape 1431 on
`fac42684`. Follow-up builds (`c18f0f48`, then `0e06e61e`) kept per-exit edge
429s out of the adaptive limiter, kept working tunnels during restoration, and
stopped misreading Gluetun control timeouts as the restoration deadline.
Candidates 1431 and 1433–1435 ended `abandoned_staging_cleanup` after their
workers could not record an interrupted attempt within the shutdown window
(see [Deployment](deployment.md)); publication pointers were unchanged
throughout. As of scrape `1479` (2026-10-05) the production worker env
enables refresh with the eight qualified regions above,
reconnect-in-place, a one-429 trigger, a 10-second per-exit interval, no
global spacing, 38 concurrent refreshes (75 exits), four 12-second attempts
within 90 seconds, a 300-second rate-limited egress window, a 5-second drain,
targeted server selection, and catalog seeding with per-exit region
availability (earlier: 1-second global spacing and twelve concurrent
refreshes).

Against the prior worker's last five minutes (about 390 successful
leaderboard requests and 6–7 progress units per minute), the refresh builds
sustained about 3,700–4,400 successful requests and 50–60 units per minute,
with 3–5% HTTP 429s (all HTML edge pages), refreshes averaging 6–9 seconds,
about 70–95 successes per retired egress, no retry exhaustion, and (on
`0e06e61e`) no quarantines. Remaining capacity is bounded by exit
availability: at any moment roughly 6–11 of 24 exits are refreshing, mostly
because about half of first candidates return an egress still inside the
rate-limited window.

#### Exit-count scaling (2026-10-03/04)

The operator approved testing more than 30 exits to find a throughput sweet
spot. Spares were defined and qualified first (`pia-gluetun-34` and
`pia-gluetun-50` looped on PIA `AUTH_FAILED` against one US California server
and were moved to other static regions). Full leaderboard network windows:

| Scrape | Effective exits | Global spacing / concurrent refreshes | Successful requests/min | Network window | Successful refreshes/min | Peer-duplicate rejections |
|---|---:|---|---:|---:|---:|---:|
| 1461–1463 | 30 | 1 s / 12 | 5,412–5,605 | 115–119 min | ~56 | ~375 |
| 1464 | 35 | 1 s / 14 | 5,263 | 123 min | ~53 | 1,007 |
| 1465 | 40 | 0 / 20 | 6,037 | 108 min | ~61 | 1,930 |
| 1466 | 50 | 0 / 25 | 6,011 | 109 min | ~59 | 4,648 |
| 1470 | 50, seeded targeting | 0 / 25 | 12,494 | 51 min | ~120 | 0 random reconnects |
| 1471 | 60, seeded targeting | 0 / 30 | 12,469 | 51 min | ~119 | 0 random reconnects |
| 1474 | 60, seeded, DOP 240, 6 worker CPUs | 0 / 30 | 12,504 | 51 min | ~120 | 0 random reconnects |
| 1475 | 60, seeded, DOP 240, 10 worker CPUs | 0 / 30 | 17,467 | 37 min | ~168 | 0 random reconnects |
| 1476 | 75, seeded, DOP 300, 12 worker CPUs | 0 / 38 | 20,405 | 31 min | ~196 | 0 random reconnects |

Throughput is about 100 successful requests per retired egress times the
successful refresh rate. One-second global spacing capped refresh starts near
60 per minute, so 35 paced exits were slower than 30; removing the spacing at
40 exits gave about 8%. Beyond that, random reconnects could not find fresh
egress faster: successful refreshes stayed near 60 per minute while
selectable exits stayed near 18–20, refreshes lengthened (about 10 to 12
seconds), and peer duplicates grew. Gluetun's random choice is also
concentrated: over scrape `1466` each region's roughly 1,300 connections
reached only 21–30 of the 51–96 addresses in the image's server list. Each
container's runtime server list (refreshed by `UPDATER_PERIOD`) differs; one
from 2026-09-27 shared only 135 of its 775 qualified-region addresses with the
image's 658, and the scrape reached 1,046 distinct server addresses in total.
A pin works for an address absent from the container's own list (6/6, and
again on 2026-12-09), but since 2026-12-09 a seeded exit is offered only
addresses in its own list, because production lists are disjoint so that no
two exits share a PIA server. Exit containers stayed negligible:
50 Gluetun containers used about 2.3 GiB and about half of one CPU in total
during acquisition.

With the seeded target catalog (see Targeted server selection), refresh
supply stopped binding and 60 exits matched 50 at about 208 requests per
second. The binding limit was the worker container's CPU quota, not its
degree of parallelism: the proxied curl transport starts one curl process per
request (about 24–28 ms of CPU each), and `fstworker`'s 6-CPU limit
(`FST_WORKER_CPUS`) was throttled in every scheduler period. Raising the
degree of parallelism to 240 alone (scrape `1474`) changed nothing except
longer sends and a host load average near 36. With the operator's approval
of a higher request limit, raising the worker to 10 CPUs (scrape `1475`)
lifted acquisition by about 40% to about 17,500 successful requests per
minute (37-minute network window) at about 7 CPUs of worker use, throttling
in about 5% of periods, the same 3.2% HTML-only 429 rate, low PIA
`AUTH_FAILED` counts, no adaptive DOP reductions, and unchanged public API
latency. With the CPU limit lifted, the degree of parallelism and exit
leases (four per exit under the baseline 800/32/4 profile) bind again, so
further steps raise exits, degree of parallelism, worker CPUs, and the
worker's process limit (`FST_WORKER_PIDS_LIMIT`, one curl process per
in-flight request; see
[deployment: worker process limit](deployment.md#worker-process-limit))
together; the guard accepts 30–80 canonical exits for that. Epic's JSON 429s can be
account-scoped, so each step is watched for non-HTML 429s and limiter
reductions.

Scrape `1476` (75 exits, degree of parallelism 300, 12 worker CPUs) reached
about 20,400 successful requests per minute with a 31-minute network window,
2.9% HTML-only 429s, no quarantines, 21 PIA `AUTH_FAILED` lines, and
unchanged public API latency, while the worker used about 8–10 CPUs and was
again throttled in about a quarter of periods. Production stays there: the
leaderboard fetch is now about a sixth of a roughly three-hour cycle, so
further fetch gains barely shorten the cycle. Adding exits beyond 60 exposed
a boot-time hazard: new spares with the same static region repeatedly
reconnected to the same server, so the guard's distinct-egress check failed
six times until the spares were pinned to distinct servers through the
control API (as refresh does). Pin new spares the same way before the guard
check when adding many at once.

Effective PIA services must not resolve a nonempty `OPENVPN_ENDPOINT_IP`.
Hostname/region selection remains supported; static resolved IP pins are
rejected because they can preserve a dead tunnel across boot.
Canonical effective-service membership and this pin rejection apply to
`--check`, run-once checks, and both existing recreate actions as deliberate
safety tightening. Every action also requires the guard-only `worker` profile;
continuous actions require `on-failure:5`, while run-once actions require
`restart: no`.

## Safety and secrecy

- Never commit VPN credentials, provider account data, private endpoints, or
  resolved `.env` values.
- Do not route the entire worker/container through one VPN network namespace;
  the design depends on per-request endpoint selection.
- Do not give the API service Docker control.
- Validate effective Compose configuration and key names without printing
  values.
- Treat configured service counts separately from observed running-container
  state.
- Keep candidate throughput profiles, including `candidate-1600-64-8`, confined
  to guarded run-once evaluation. Continuous recovery accepts the approved
  `baseline-up-to-800-32-4` profile.

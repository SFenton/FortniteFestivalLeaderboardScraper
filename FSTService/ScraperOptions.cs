using FSTService.Persistence;
using FSTService.Scraping;
using Microsoft.Extensions.Options;

namespace FSTService;

public enum LeaderboardWriteMode
{
    DiskSpool,
    OnlineBounded,
}

public enum BandRetentionFloorMode
{
    Off,
    Report,
    Enforce,
}

public enum RegistrationBackfillMode
{
    BackgroundLowPriority,
    ForegroundEpicExclusive,
}

/// <summary>
/// Configuration for the scraping service, loaded from appsettings.json.
/// </summary>
public sealed class ScraperOptions
{
    public const string Section = "Scraper";
    public const int DefaultMaxScoreMaintenanceCommandTimeoutSeconds = 600;
    public const int MinimumMaxScoreMaintenanceCommandTimeoutSeconds = 1;
    public const int MaximumMaxScoreMaintenanceCommandTimeoutSeconds = 86_400;
    public const int DefaultScrapePassPathGenerationMaxSongs = 25;
    public const int MinimumScrapePassPathGenerationMaxSongs = 1;
    public const int MaximumScrapePassPathGenerationMaxSongs = 500;
    public static readonly TimeSpan
        DefaultScrapePassPathGenerationTimeout =
            TimeSpan.FromMinutes(20);
    public static readonly TimeSpan
        MinimumScrapePassPathGenerationTimeout =
            TimeSpan.FromMinutes(1);
    public static readonly TimeSpan
        MaximumScrapePassPathGenerationTimeout =
            TimeSpan.FromHours(6);
    public static readonly TimeSpan
        DefaultRegisteredBandRemainingWorkGraceMaxDuration =
            TimeSpan.FromMinutes(2);
    public static readonly TimeSpan
        DefaultRegisteredBandRemainingWorkGraceRecentProgressWindow =
            TimeSpan.FromSeconds(90);
    public const int
        DefaultRegisteredBandRemainingWorkGraceMaxRemainingLookups = 3;

    /// <summary>
    /// How often to run a full score scrape (default: 4 hours).
    /// </summary>
    public TimeSpan ScrapeInterval { get; set; } = TimeSpan.FromHours(4);

    /// <summary>
    /// How often to re-sync the song catalog from Epic in the background,
    /// aligned to clock boundaries (default: 5 minutes).
    /// </summary>
    public TimeSpan SongSyncInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Whether this process owns Item Shop provider polling and reconciliation.
    /// Production enables this on the API service and disables it on the worker.
    /// </summary>
    public bool EnableItemShopRefresh { get; set; } = true;

    /// <summary>
    /// How often the Item Shop is reconciled outside the accelerated midnight
    /// rotation window (default: 15 minutes).
    /// </summary>
    public TimeSpan ItemShopRefreshInterval { get; set; } =
        TimeSpan.FromMinutes(15);

    /// <summary>
    /// Max concurrent leaderboard requests per scrape pass.
    /// </summary>
    public int DegreeOfParallelism { get; set; } = 16;

    /// <summary>
    /// Hard cap on requests per second across all phases. Implemented as a token
    /// bucket inside the adaptive concurrency limiter. 0 = unlimited (default).
    /// Set via <c>Scraper__MaxRequestsPerSecond</c> env var.
    /// </summary>
    public int MaxRequestsPerSecond { get; set; }

    /// <summary>
    /// Optional HTTP proxy URLs used for Epic leaderboard traffic. When multiple
    /// URLs are supplied, requests are routed through a health-aware proxy pool.
    /// </summary>
    public List<string> ProxyUrls { get; set; } = [];

    /// <summary>
    /// When greater than zero, requires exactly this many index-aligned proxy,
    /// control, provider, and container entries. Production uses this as a
    /// fail-closed guard against starting the worker without its canonical
    /// proxy overlay. Zero keeps proxy configuration optional.
    /// </summary>
    public int ExpectedProxyEndpointCount { get; set; }

    /// <summary>
    /// Optional Gluetun control URLs aligned with <see cref="ProxyUrls"/>.
    /// </summary>
    public List<string> ControlUrls { get; set; } = [];

    /// <summary>
    /// Optional VPN provider labels aligned with <see cref="ProxyUrls"/>.
    /// </summary>
    public List<string> VpnProviders { get; set; } = [];

    /// <summary>
    /// Optional container names aligned with <see cref="ProxyUrls"/>.
    /// </summary>
    public List<string> ContainerNames { get; set; } = [];

    /// <summary>
    /// When true, prefer one active proxy and fail over to standbys on cooldown.
    /// When false, distribute across all healthy proxies using least-in-flight.
    /// </summary>
    public bool ProxyActiveStandby { get; set; } = true;

    /// <summary>
    /// Proactively rotate the active proxy after this many seconds. 0 disables
    /// proactive rotation; unhealthy proxies still cool down and fail over.
    /// </summary>
    public int ProxyActiveRotationSeconds { get; set; } = 0;

    /// <summary>
    /// Cooldown applied to a proxy after CDN/tarpit signals. Defaults to 45s,
    /// long enough for the pool to drain pressure before probing the exit again.
    /// </summary>
    public int ProxyCooldownSeconds { get; set; } = 45;

    /// <summary>
    /// Consecutive transport timeouts before a proxy is treated as tarpitted.
    /// </summary>
    public int ProxyTimeoutFailureThreshold { get; set; } = 2;

    /// <summary>
    /// Consecutive 5xx responses before a proxy is cooled down. A 429 cools its endpoint immediately.
    /// </summary>
    public int ProxyHttpFailureThreshold { get; set; } = 5;

    /// <summary>
    /// Maximum request starts per second for each configured proxy endpoint.
    /// Zero disables per-endpoint pacing; the global request cap still applies.
    /// </summary>
    public int ProxyMaxRequestsPerSecondPerEndpoint { get; set; }

    /// <summary>
    /// Maximum simultaneous requests assigned to one proxy endpoint.
    /// Zero leaves per-endpoint concurrency unrestricted.
    /// </summary>
    public int ProxyMaxConcurrentRequestsPerEndpoint { get; set; }

    /// <summary>
    /// When true, proxy-routed Epic requests use a fresh upstream connection
    /// instead of reusing a pooled connection through the VPN exit.
    /// </summary>
    public bool ProxyDisableConnectionReuse { get; set; }

    /// <summary>
    /// When true, proxy-routed Epic requests use the curl transport directly.
    /// This keeps the production path aligned with proxy qualification canaries.
    /// </summary>
    public bool ProxyUseCurlTransport { get; set; }

    /// <summary>
    /// Same-drive scratch directory for curl request/response bodies.
    /// </summary>
    public string ProxyCurlTempDirectory { get; set; } = "";

    /// <summary>
    /// When true, repeated proxy transport failures trigger a Docker restart for
    /// the aligned <see cref="ContainerNames"/> entry. CDN blocks still only
    /// cool down/fail over because they do not prove the VPN tunnel is broken.
    /// </summary>
    public bool ProxyContainerSelfHealEnabled { get; set; } = false;

    /// <summary>
    /// Number of cooldown-level transport failures before restarting the proxy
    /// container. Each cooldown-level failure already honors
    /// <see cref="ProxyTimeoutFailureThreshold"/>.
    /// </summary>
    public int ProxyContainerRestartFailureThreshold { get; set; } = 1;

    /// <summary>
    /// Minimum seconds between Docker restart attempts for a single proxy
    /// container.
    /// </summary>
    public int ProxyContainerRestartMinIntervalSeconds { get; set; } = 300;

    /// <summary>
    /// Cooldown to hold a proxy out of rotation after scheduling a container
    /// restart.
    /// </summary>
    public int ProxyContainerRestartCooldownSeconds { get; set; } = 90;

    /// <summary>
    /// Full-worker host shutdown budget. A cancelled scrape pass bounds its own
    /// resource cleanup to 30 seconds and then records its phase attempt as
    /// interrupted; the default 30-second host timeout ended the process before
    /// that record, which made mid-acquisition cutovers unnormalizable.
    /// </summary>
    public int WorkerShutdownTimeoutSeconds { get; set; } = 120;

    /// <summary>
    /// Per-attempt timeout for proxied curl sends, started after an exit lease
    /// is acquired (queueing for an exit never counts). Zero keeps the
    /// executor's 30-second default.
    /// </summary>
    public int ProxyRequestTimeoutSeconds { get; set; }

    /// <summary>
    /// Worker-only, opt-in PIA region rotation after repeated per-exit HTTP 429s.
    /// The Gluetun control API changes the actual tunnel, not just proxy selection.
    /// </summary>
    public bool ProxyRegionRotationEnabled { get; set; }

    /// <summary>
    /// Explicit operator-qualified PIA region candidates. Never inferred from
    /// untested provider locations or from the current Compose selectors.
    /// </summary>
    public List<string> ProxyRegionRotationRegions { get; set; } = [];

    public int ProxyRegionRotationRateLimitThreshold { get; set; } = 3;

    public int ProxyRegionRotationMinIntervalSeconds { get; set; } = 900;

    public int ProxyRegionRotationGlobalIntervalSeconds { get; set; } = 60;

    /// <summary>
    /// Overall cap for finding a verified replacement egress across all
    /// candidate attempts of one rotation (before restoration begins).
    /// </summary>
    public int ProxyRegionRotationProbeTimeoutSeconds { get; set; } = 240;

    /// <summary>
    /// Per-candidate verification window. A dead PIA server usually fails its
    /// OpenVPN TLS handshake after about 20 seconds, while a healthy reconnect
    /// produces real egress in a few seconds, so a short window lets the
    /// rotator move to another random server instead of waiting on a dead one.
    /// </summary>
    public int ProxyRegionRotationAttemptTimeoutSeconds { get; set; } = 30;

    /// <summary>Maximum candidate reconnects/region changes per rotation.</summary>
    public int ProxyRegionRotationMaxAttempts { get; set; } = 2;

    /// <summary>Exits that may reconnect concurrently (never the same exit twice).</summary>
    public int ProxyRegionRotationMaxConcurrent { get; set; } = 1;

    /// <summary>
    /// When true, the first candidate reconnects the exit's current region
    /// (Gluetun picks another random server) before trying listed regions.
    /// </summary>
    public bool ProxyRegionRotationReconnectInPlace { get; set; }

    /// <summary>
    /// How long an egress IP that returned HTTP 429 is considered rate-limited;
    /// a rotation rejects a replacement egress that is still inside this window.
    /// </summary>
    public int ProxyRegionRotationBurnedEgressTtlSeconds { get; set; } = 900;

    /// <summary>
    /// Optional proactive refresh after this many successful requests on one
    /// egress. Zero disables proactive refresh (429-triggered only).
    /// </summary>
    public int ProxyRegionRotationRequestBudget { get; set; }

    /// <summary>Maximum wait for in-flight leases to drain before reconnecting.</summary>
    public int ProxyRegionRotationDrainSeconds { get; set; } = 60;

    /// <summary>
    /// Seconds before a quarantined exit gets a fully verified refresh retry
    /// (doubling per consecutive failure, capped at one hour). Zero keeps the
    /// exit quarantined until the worker restarts.
    /// </summary>
    public int ProxyRegionRotationQuarantineRetrySeconds { get; set; }

    /// <summary>
    /// When true, a refresh first pins the exit (Gluetun <c>endpoint_ip</c>) to
    /// the longest-rested known PIA server address in a qualified region
    /// instead of relying on Gluetun's random server choice. PIA egress equals
    /// the server address, so the pool learns region/address pairs from
    /// verified refreshes and skips addresses in use, rate-limited, or
    /// recently failed; random selection remains the fallback. Requires
    /// region rotation with at least one qualified region.
    /// </summary>
    public bool ProxyRegionRotationTargetEndpoints { get; set; }

    /// <summary>
    /// Minimum seconds since a known server address was last used before it
    /// can be targeted (0-3600; 0 relies only on the rate-limited window).
    /// Epic's per-address budget refills gradually, so a longer rest yields
    /// more successful requests per targeted egress, while addresses that are
    /// not yet rested leave the refresh to random selection, which also
    /// discovers new servers.
    /// </summary>
    public int ProxyRegionRotationTargetMinRestSeconds { get; set; }

    /// <summary>
    /// When true (with targeting), the worker reads, read-only through the
    /// Docker API, each exit container's Gluetun PIA server list at startup
    /// and hourly, and adds its qualified-region UDP addresses to the target
    /// catalog. Gluetun's random choice reaches only a fraction of these
    /// addresses, and each container's list differs, so learning alone keeps
    /// the catalog small.
    /// </summary>
    public bool ProxyRegionRotationSeedServerCatalog { get; set; }

    /// <summary>
    /// When true (with targeting), the worker also fetches PIA's public server
    /// list from <see cref="ProxyRegionRotationPiaServerListUrl"/> directly
    /// (20 times three seconds apart at startup, then every
    /// <see cref="ProxyRegionRotationPiaServerListIntervalSeconds"/>) and adds
    /// its qualified-region OpenVPN UDP addresses to the target catalog. Each
    /// response names only a few random servers per region, and exits
    /// recreated from one Gluetun image share one stale list, so container
    /// lists alone can leave the catalog too small to rest its servers.
    /// </summary>
    public bool ProxyRegionRotationSeedFromPiaServerList { get; set; }

    /// <summary>Absolute HTTPS URL of PIA's v7 server list.</summary>
    public string ProxyRegionRotationPiaServerListUrl { get; set; } =
        "https://serverlist.piaservers.net/vpninfo/servers/v7";

    /// <summary>Seconds between live PIA server list fetches after startup (10-3600).</summary>
    public int ProxyRegionRotationPiaServerListIntervalSeconds { get; set; } = 30;

    /// <summary>
    /// When true (with targeting), the worker saves the target catalog (server
    /// addresses and regions, last use, failed-pin backoff, and rate-limited
    /// egress) to <c>pia-server-catalog.json</c> in
    /// <see cref="DataDirectory"/> every minute and at shutdown, and loads it
    /// at startup, so a restart keeps the catalog and its rest knowledge.
    /// </summary>
    public bool ProxyRegionRotationPersistServerCatalog { get; set; }

    /// <summary>
    /// Which instruments to query.
    /// </summary>
    public bool QueryLead { get; set; } = true;
    public bool QueryDrums { get; set; } = true;
    public bool QueryVocals { get; set; } = true;
    public bool QueryBass { get; set; } = true;
    public bool QueryProLead { get; set; } = true;
    public bool QueryProBass { get; set; } = true;
    public bool QueryProVocals { get; set; } = true;
    public bool QueryProCymbals { get; set; } = true;
    public bool QueryProDrums { get; set; } = true;

    /// <summary>
    /// Root directory for all data files (device auth, path images, precomputed responses).
    /// </summary>
    public string DataDirectory { get; set; } = "data";

    /// <summary>
    /// Minimum age, in hours, before startup cleanup may delete stale scrape spool directories.
    /// </summary>
    public int StaleSpoolCleanupMinAgeHours { get; set; } = 24;

    /// <summary>
    /// Number of days to keep web-selected registered players and bands without renewed activity.
    /// </summary>
    public int WebRegistrationRetentionDays { get; set; } = 7;

    /// <summary>
    /// When true, post-scrape database cleanup begins by refreshing stale solo current projection scopes
    /// after snapshots have been finalized.
    /// </summary>
    public bool RefreshSoloProjectionDuringCleanup { get; set; } = true;

    /// <summary>
    /// With legacy worker readers, refresh stale solo current projection
    /// scopes before rivals and player stats so their current-state reads use
    /// the ready projection instead of re-ranking live and snapshot rows per
    /// song. Best-effort; publication cleanup still refreshes and revalidates.
    /// Snapshot/overlay worker readers always prepare the projection.
    /// Set via <c>Scraper__PrepareSoloCurrentProjectionBeforeRivals</c>.
    /// </summary>
    public bool PrepareSoloCurrentProjectionBeforeRivals { get; set; }

    /// <summary>
    /// With legacy worker readers and <see cref="PrepareSoloCurrentProjectionBeforeRivals"/>,
    /// once the early refresh leaves no stale or orphaned solo projection
    /// scopes, let rivals, leaderboard rivals, and player stats match ready
    /// projection scopes against the active snapshot during the public-read
    /// freeze instead of the published scrape. Without it, every scope whose
    /// active snapshot is not the published scrape fails readiness and those
    /// readers re-rank live and snapshot rows per song or per instrument.
    /// Cleared before snapshot activation.
    /// Set via <c>Scraper__UseValidatedSoloProjectionForLegacyDerivedReaders</c>.
    /// </summary>
    public bool UseValidatedSoloProjectionForLegacyDerivedReaders { get; set; }

    /// <summary>
    /// With legacy worker readers, once publication cleanup's solo projection
    /// refresh leaves no stale or orphaned scopes, let precompute's current-state
    /// readers match ready projection scopes against the active snapshot during
    /// the public-read freeze instead of re-resolving snapshot and overlay rows.
    /// Cleared when precompute ends. Default false. Set via
    /// <c>Scraper__UseValidatedSoloProjectionForLegacyPrecompute</c>.
    /// </summary>
    public bool UseValidatedSoloProjectionForLegacyPrecompute { get; set; }

    /// <summary>
    /// Maximum number of solo current projection scopes refreshed concurrently during cleanup.
    /// </summary>
    public int SoloProjectionCleanupMaxDegreeOfParallelism { get; set; } = 4;

    /// <summary>
    /// When true, a solo current projection scope refresh writes only the rows
    /// that differ from the stored projection, under the scope's existing
    /// generation, instead of deleting and re-inserting every row. Scopes that
    /// are not ready or have rows from another generation are still rewritten.
    /// Default false.
    /// Set via <c>Scraper__SoloCurrentProjectionApplyDiff</c>.
    /// </summary>
    public bool SoloCurrentProjectionApplyDiff { get; set; }

    /// <summary>
    /// Maximum number of rank-history snapshot writers to run concurrently after rankings publish.
    /// Keep this low on shared API/worker deployments to avoid WAL and data-file pressure.
    /// </summary>
    public int RankHistorySnapshotMaxDegreeOfParallelism { get; set; } = 1;

    /// <summary>
    /// When true and <c>BandTeamRankings:OverlapRankHistorySnapshotsWithBandRankings</c>
    /// is on, scheduled rankings start the rank-history snapshot and band-ranking
    /// branches right after per-instrument rankings are loaded, concurrently with
    /// composite, solo family, and combo rankings. The composite snapshot waits
    /// for composite rankings and is skipped if they fail.
    /// </summary>
    public bool StartRankHistorySnapshotsAfterInstrumentRankings { get; set; }

    /// <summary>
    /// When true, rank-history snapshots compare current rankings against the
    /// maintained <c>rank_history_latest</c> / <c>composite_rank_history_latest</c>
    /// rows instead of scanning each instrument's and the composite's whole history.
    /// The first enabled snapshot of each scope rebuilds its latest rows with the
    /// original scan. Snapshots taken with the option off drop that readiness.
    /// Default false. Set via <c>Scraper__UseRankHistoryLatestState</c>.
    /// </summary>
    public bool UseRankHistoryLatestState { get; set; }

    /// <summary>
    /// Command timeout in seconds for cleanup-time solo projection refreshes. 0 means unlimited.
    /// </summary>
    public int SoloProjectionCleanupCommandTimeoutSeconds { get; set; }

    /// <summary>
    /// Path to the device auth credentials file.
    /// </summary>
    public string DeviceAuthPath { get; set; } = "data/device-auth.json";

    /// <summary>
    /// When true, start only the HTTP API layer — do not run any background
    /// scraping.  Useful for testing API endpoints (e.g. auth callback) without
    /// waiting for the full scrape loop.
    /// Set via <c>--api-only</c> CLI argument or <c>Scraper__ApiOnly=true</c> env var.
    /// </summary>
    public bool ApiOnly { get; set; }

    /// <summary>
    /// When true, startup skips the global schema initializer and relies on an
    /// already-initialized database. Intended for worker containers started after
    /// the API service has completed schema initialization.
    /// </summary>
    public bool SkipStartupSchemaInitialization { get; set; }

    /// <summary>
    /// How long startup waits for PostgreSQL to accept connections before it
    /// selects sticky read-only serving. Zero disables the wait.
    /// </summary>
    public int StartupDatabaseWaitSeconds { get; set; } = 300;

    /// <summary>
    /// True when this role never runs schema DDL at startup. Single source of
    /// truth for every no-DDL decision so the schema-initialization branch and
    /// the release readiness gate cannot drift apart.
    /// </summary>
    public bool SkipsStartupSchemaInitialization
        => RolloutReadOnlyStartup
            || ApiOnly
            || SkipStartupSchemaInitialization;

    /// <summary>
    /// True when this role reads publication-bound path artifacts without
    /// applying schema releases, so startup must verify the current
    /// publication's path artifact release before signalling ready.
    /// </summary>
    public bool RequiresPublicationPathArtifactReleaseGate
        => SkipsStartupSchemaInitialization && UsePublicationPathArtifacts;

    /// <summary>
    /// Rollout-only API startup mode. Loads existing persisted state while
    /// suppressing startup schema, cleanup, provider sync, item-shop refresh,
    /// timers, and mutation-capable hosted services.
    /// </summary>
    public bool RolloutReadOnlyStartup { get; set; }

    /// <summary>
    /// Requires service PostgreSQL sessions to set
    /// <c>default_transaction_read_only=on</c>. Valid only with rollout
    /// read-only startup.
    /// </summary>
    public bool RolloutPostgresReadOnly { get; set; }

    /// <summary>
    /// When true, run as the API frontend: register HTTP/API services and
    /// lightweight catalog/path refresh, but do not register scrape or mutation
    /// background workers such as band rank-history maintenance.
    /// </summary>
    public bool DisableScraperWorker { get; set; }

    /// <summary>
    /// When true, run only the background workers required for API-queued
    /// registration sync/backfill without scheduled scraping or band-history work.
    /// Set via <c>--registration-sync-worker</c> CLI argument or
    /// <c>Scraper__RegistrationSyncWorkerOnly=true</c> env var.
    /// </summary>
    public bool RegistrationSyncWorkerOnly { get; set; }

    /// <summary>
    /// When true, only run the device-code auth setup and exit.
    /// Set via <c>--setup</c> CLI argument.
    /// </summary>
    public bool SetupOnly { get; set; }

    /// <summary>
    /// When true, run a single scrape + resolve pass and then exit
    /// instead of looping on the interval timer.
    /// Set via <c>--once</c> CLI argument.
    /// </summary>
    public bool RunOnce { get; set; }

    /// <summary>
    /// Existing running scrape whose completed network/writer state should resume
    /// through phase-selective post-processing and publication. Recovery requires
    /// run-once mode, no scrape phases, complete manifests, and zero writer or
    /// publication-critical failures.
    /// </summary>
    public long ResumeScrapeId { get; set; }

    // Retained so rolling deployments can accept older environment files.
    // Resume metrics are loaded exclusively from the scrape_log checkpoint.
    public int ResumeSongsScraped { get; set; }
    public long ResumeTotalEntries { get; set; }
    public int ResumeTotalRequests { get; set; }
    public long ResumeTotalBytes { get; set; }
    public bool ResumeEpicReportedOver100Pages { get; set; }

    /// <summary>
    /// When true, skip scraping and only run account name resolution
    /// against unresolved IDs already in the meta DB. Then exit.
    /// Set via <c>--resolve-only</c> CLI argument.
    /// </summary>
    public bool ResolveOnly { get; set; }

    /// <summary>
    /// When true, skip scraping and only run the backfill enrichment
    /// phase for registered users (fetches rank/percentile from Epic API
    /// for existing entries). Then exit.
    /// Set via <c>--backfill-only</c> CLI argument.
    /// </summary>
    public bool BackfillOnly { get; set; }

    /// <summary>
    /// When set, fetch scores for a single matching song and exit.
    /// The value is matched case-insensitively against song titles.
    /// Set via <c>--test "song name"</c> CLI argument.
    /// </summary>
    public string? TestSongQuery { get; set; }

    /// <summary>
    /// When true, precompute player and leaderboard API responses to disk and exit.
    /// The service loads these on next startup for instant responses from the first request.
    /// Set via <c>--precompute</c> CLI argument.
    /// </summary>
    public bool PrecomputeOnly { get; set; }

    /// <summary>
    /// When true, post-scrape precompute runs independent phases concurrently.
    /// Keep false by default so public API latency wins over precompute throughput.
    /// </summary>
    public bool RunPrecomputePhasesInParallel { get; set; }

    /// <summary>
    /// Max concurrent songs for leaderboard-all precompute. This guards the DB from
    /// nested fan-out while scrape/post-scrape work is active.
    /// </summary>
    public int PrecomputeLeaderboardSongParallelism { get; set; } = 1;

    /// <summary>
    /// Max concurrent instruments per song for leaderboard-all precompute.
    /// </summary>
    public int PrecomputeLeaderboardInstrumentParallelism { get; set; } = 1;

    /// <summary>
    /// When true, scrape-time bulk precompute live-computes leaderboard-rivals
    /// cache entries that are not already persisted. Keep false by default:
    /// live recompute fans out expensive current-state player-score reads and
    /// can dominate publication cleanup wall-clock time.
    /// </summary>
    public bool PrecomputeLiveLeaderboardRivals { get; set; }

    // ─── Phase Selection ───────────────────────────────────────

    /// <summary>
    /// Raw phase flags set by CLI arguments (<c>--solo-scrape</c>, <c>--band-scrape</c>,
    /// <c>--solo-leaderboards</c>). <see cref="ScrapePhase.None"/> means "no filter"
    /// (run all phases). Use <see cref="ResolvedPhases"/> for the expanded set.
    /// </summary>
    public ScrapePhase EnabledPhases { get; set; } = ScrapePhase.None;

    /// <summary>
    /// Fully resolved phase set after group expansion and intermediary filling.
    /// When <see cref="EnabledPhases"/> is <see cref="ScrapePhase.None"/>, returns
    /// <see cref="ScrapePhase.All"/> (full pipeline).
    /// </summary>
    public ScrapePhase ResolvedPhases => ScrapePhaseResolver.Resolve(EnabledPhases);

    // ─── Path Generation ───────────────────────────────────────

    /// <summary>
    /// Path to the CHOpt CLI binary. Relative paths are resolved from the working directory.
    /// </summary>
    public string CHOptPath { get; set; } = "tools/CHOpt";

    /// <summary>
    /// Hex-encoded 128- or 256-bit AES key for decrypting Fortnite Festival
    /// MIDI .dat files.
    /// Can also be set via the FESTIVAL_MIDI_KEY environment variable.
    /// </summary>
    public string? MidiEncryptionKey { get; set; }

    /// <summary>
    /// Maximum number of concurrent CHOpt processes during path generation.
    /// </summary>
    public int PathGenerationParallelism { get; set; } = 4;

    /// <summary>
    /// Enable or disable path generation, including explicit admin requests.
    /// </summary>
    public bool EnablePathGeneration { get; set; } = true;

    /// <summary>
    /// Generate paths automatically only for newly discovered songs and for
    /// changed songs that already use atomic artifact generations. Legacy rows
    /// are never migrated implicitly.
    /// </summary>
    public bool EnableAutomaticPathGeneration { get; set; }

    /// <summary>
    /// Backend-only source flag. When true, effective published path/max-score
    /// reads come from the publication-bound <c>publication_path_artifacts</c>
    /// snapshot instead of the mutable live <c>songs</c> table. Mutation and
    /// generation paths always keep reading live rows. Default false keeps the
    /// existing live-read behavior byte-compatible.
    /// </summary>
    public bool UsePublicationPathArtifacts { get; set; }

    /// <summary>
    /// Worker-only (full-worker role) publication-safe path ingestion. When
    /// true, the scrape pass stages CHOpt generations for pending catalog
    /// songs into the working publication snapshot before the scrape opens its
    /// publication read scope. Live <c>songs</c> rows are only updated inside
    /// the publication commit transaction. Default false keeps the scrape pass
    /// byte-compatible with Phase A.
    /// </summary>
    public bool EnableScrapePassPathGeneration { get; set; }

    /// <summary>
    /// Maximum number of pending songs staged by one scrape pass. Bounded to
    /// [<see cref="MinimumScrapePassPathGenerationMaxSongs"/>,
    /// <see cref="MaximumScrapePassPathGenerationMaxSongs"/>].
    /// </summary>
    public int ScrapePassPathGenerationMaxSongs { get; set; } =
        DefaultScrapePassPathGenerationMaxSongs;

    /// <summary>
    /// Total wall-clock budget for one scrape-pass staging batch. Bounded to
    /// [<see cref="MinimumScrapePassPathGenerationTimeout"/>,
    /// <see cref="MaximumScrapePassPathGenerationTimeout"/>].
    /// </summary>
    public TimeSpan ScrapePassPathGenerationTimeout { get; set; } =
        DefaultScrapePassPathGenerationTimeout;

    /// <summary>
    /// Versioned identity for the CHOpt arguments and artifact contract.
    /// Change this value whenever path-generation semantics change.
    /// </summary>
    public string PathGenerationProfile { get; set; } =
        PathGenerationProfiles.PlasticDrumsV4;

    /// <summary>
    /// Positive Npgsql command timeout, in seconds, for live-scale max-score
    /// maintenance plan/apply/resume evidence and revalidation queries.
    /// </summary>
    public int MaxScoreMaintenanceCommandTimeoutSeconds { get; set; } =
        DefaultMaxScoreMaintenanceCommandTimeoutSeconds;

    /// <summary>
    /// Maximum pages to fetch per leaderboard (100 entries per page).
    /// Caps the number of tasks spawned per song/instrument, regardless of what Epic reports.
    /// Default 100 = top 10,000 entries. Set to 0 for unlimited.
    /// </summary>
    public int MaxPagesPerLeaderboard { get; set; } = 100;

    /// <summary>
    /// When CHOpt max scores are available, any leaderboard whose top score exceeds
    /// <c>CHOptMax × OverThresholdMultiplier</c> triggers a "deep scrape" wave 2 that
    /// fetches additional pages beyond <see cref="MaxPagesPerLeaderboard"/>.
    /// This multiplier only controls the <b>trigger condition</b>; the valid-entry
    /// cutoff used for counting and pruning is <c>CHOptMax × <see cref="ValidCutoffMultiplier"/></c>.
    /// The band page fetch and band extraction also flag a band entry as over
    /// threshold when any member score exceeds its instrument's
    /// <c>CHOptMax × OverThresholdMultiplier</c>.
    /// Default 1.05 = 5% above CHOpt's theoretical maximum.
    /// </summary>
    public double OverThresholdMultiplier { get; set; } = 1.05;

    /// <summary>
    /// Multiplier applied to CHOpt max scores to determine the valid-entry cutoff
    /// used for deep-scrape counting and post-scrape pruning.
    /// <c>ValidCutoff = CHOptMax × ValidCutoffMultiplier</c>.
    /// Entries above this cutoff are treated as over-threshold (preserved unconditionally).
    /// Default 0.95 ensures 10,000 valid entries remain visible even when the
    /// frontend leeway slider is set to its minimum of −5%.
    /// </summary>
    public double ValidCutoffMultiplier { get; set; } = 0.95;

    /// <summary>
    /// Batch size (in pages) for deep-scrape wave 2 extension fetches.
    /// When <see cref="ValidEntryTarget"/> is set, wave 2 fetches in batches of this
    /// many pages, counting valid entries after each batch until the target is met.
    /// When <see cref="ValidEntryTarget"/> is 0 (legacy mode), this is the fixed number
    /// of extra pages fetched beyond <see cref="MaxPagesPerLeaderboard"/>.
    /// Default 100 = 10,000 entries per batch.
    /// </summary>
    public int OverThresholdExtraPages { get; set; } = 100;

    /// <summary>
    /// Target number of valid (≤ <c>CHOptMax × <see cref="ValidCutoffMultiplier"/></c>)
    /// leaderboard entries to capture per song/instrument during deep scrape. When the
    /// top score exceeds the CHOpt trigger threshold
    /// (<c>CHOptMax × OverThresholdMultiplier</c>), wave 2 fetches
    /// additional pages in batches of <see cref="OverThresholdExtraPages"/>
    /// until this many valid entries are found, the leaderboard is exhausted, or a 403
    /// boundary is hit. All entries above the valid cutoff are captured unconditionally.
    /// Set to 0 to use legacy fixed-page behavior. Default 10,000.
    /// </summary>
    public int ValidEntryTarget { get; set; } = 10_000;

    /// <summary>
    /// When true, scrape songs one at a time instead of all in parallel.
    /// Instruments still run in parallel (~6), but page concurrency is controlled by <see cref="PageConcurrency"/>.
    /// </summary>
    public bool SequentialScrape { get; set; }

    /// <summary>
    /// Max concurrent page fetches per instrument when <see cref="SequentialScrape"/> is true.
    /// Default 10 = ~60 concurrent requests (6 instruments × 10 pages). Set to 1 for fully sequential.
    /// Ignored when SequentialScrape is false (parallel mode uses DegreeOfParallelism instead).
    /// </summary>
    public int PageConcurrency { get; set; } = 10;

    /// <summary>
    /// Max songs scraped concurrently when <see cref="SequentialScrape"/> is true.
    /// Default 1 = one song at a time. Higher values scrape multiple songs in parallel
    /// while still using bounded page concurrency per instrument.
    /// Total concurrent requests = SongConcurrency × 6 instruments × PageConcurrency.
    /// </summary>
    public int SongConcurrency { get; set; } = 1;

    /// <summary>
    /// Max accounts per batched V2 lookup request. Each request includes the caller
    /// plus up to this many target accounts. The V2 endpoint has a ~19 KB body limit
    /// (empirically ~518 teams). Default 500 is safely under that limit.
    /// Configurable via <c>Scraper__LookupBatchSize</c> env var.
    /// </summary>
    public int LookupBatchSize { get; set; } = 500;

    /// <summary>
    /// Maximum number of songs processed concurrently inside the
    /// <see cref="FSTService.Scraping.SongProcessingMachine"/>. Each song fans out
    /// into 6 parallel instrument tasks, so total concurrent API calls ≈ this × 6.
    /// Prevents CDN blocks that occur when the full scrape DOP is used for heavy
    /// V2 POST batch lookups.
    /// Default 32 → ~192 concurrent V2 requests.
    /// Configurable via <c>Scraper__SongMachineDop</c> env var.
    /// </summary>
    public int SongMachineDop { get; set; } = 32;

    /// <summary>
    /// Maximum time post-scrape registered-user refresh may block downstream
    /// ranking, notification, and publication phases. Set to <see cref="TimeSpan.Zero"/>
    /// to wait indefinitely.
    /// </summary>
    public TimeSpan PostScrapeRefreshTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Registered-player solo refresh wall-clock timeout. Zero disables the
    /// wall-clock cap so the progress-aware worker watchdog owns hang recovery.
    /// When unset, the legacy <see cref="PostScrapeRefreshTimeout"/> value is used.
    /// </summary>
    public TimeSpan? RegisteredUserRefreshTimeout { get; set; } = TimeSpan.Zero;

    /// <summary>
    /// Registered-player band-discovery timeout. When unset, the legacy
    /// <see cref="PostScrapeRefreshTimeout"/> value is used.
    /// </summary>
    public TimeSpan? RegisteredPlayerBandDiscoveryTimeout { get; set; }

    /// <summary>
    /// Registered-band targeted-processing timeout. When unset, the legacy
    /// <see cref="PostScrapeRefreshTimeout"/> value is used.
    /// </summary>
    public TimeSpan? RegisteredBandTargetedProcessingTimeout { get; set; }

    /// <summary>
    /// Enables remaining-work-gated timeout grace for registered-player band
    /// discovery. Disabled by default.
    /// </summary>
    public bool EnableRegisteredPlayerBandDiscoveryRemainingWorkGrace { get; set; }

    /// <summary>
    /// Enables remaining-work-gated timeout grace for registered-band targeted
    /// processing. Disabled by default.
    /// </summary>
    public bool EnableRegisteredBandTargetedProcessingRemainingWorkGrace { get; set; }

    /// <summary>Immutable maximum extension beyond the registered phase base timeout.</summary>
    public TimeSpan RegisteredBandRemainingWorkGraceMaxDuration { get; set; } =
        DefaultRegisteredBandRemainingWorkGraceMaxDuration;

    /// <summary>Maximum age of the last durable lookup checkpoint.</summary>
    public TimeSpan RegisteredBandRemainingWorkGraceRecentProgressWindow { get; set; } =
        DefaultRegisteredBandRemainingWorkGraceRecentProgressWindow;

    /// <summary>Maximum exact durable lookups remaining when grace is evaluated.</summary>
    public int RegisteredBandRemainingWorkGraceMaxRemainingLookups { get; set; } =
        DefaultRegisteredBandRemainingWorkGraceMaxRemainingLookups;

    /// <summary>
    /// Enables low-priority direct V2 lookups for registered bands. This is a
    /// parallel band lifecycle that reuses the song-machine DOP/CDN wrapper.
    /// </summary>
    public bool EnableRegisteredBandTargetedProcessing { get; set; } = true;

    /// <summary>
    /// Enables per-registered-player V2 <c>findTeams=true</c> discovery for
    /// Band_Duets, Band_Trios, and Band_Quad. Each request asks Epic for bands
    /// containing exactly one registered account; returned exact teams are then
    /// persisted and registered for targeted band processing.
    /// </summary>
    public bool EnableRegisteredPlayerBandDiscovery { get; set; } = true;

    /// <summary>
    /// Maximum registered accounts whose band discovery probes are processed in one pass.
    /// Set to 0 for no limit.
    /// </summary>
    public int RegisteredPlayerBandDiscoveryMaxAccountsPerPass { get; set; } = 10;

    /// <summary>
    /// Maximum band discovery probes per registered account in one pass. Set to 0 for no limit.
    /// </summary>
    public int RegisteredPlayerBandDiscoveryMaxLookupsPerAccount { get; set; } = 50;

    /// <summary>
    /// Maximum band-discovery probes across all registered accounts in one pass.
    /// Successful probes are checkpointed and later passes resume from the next
    /// least-recently processed account. Set to 0 for no limit.
    /// </summary>
    public int RegisteredPlayerBandDiscoveryMaxLookupsPerPass { get; set; } = 80;

    /// <summary>
    /// Maximum registered bands attempted in one post-scrape pass, including
    /// bands whose first lookup fails. Set to 0 for no limit.
    /// </summary>
    public int RegisteredBandProcessingMaxBandsPerPass { get; set; } = 10;

    /// <summary>
    /// Maximum direct lookups per registered band in one pass. Set to 0 for no limit.
    /// </summary>
    public int RegisteredBandProcessingMaxLookupsPerBand { get; set; } = 50;

    /// <summary>
    /// Maximum targeted lookups across all registered bands in one pass.
    /// Successful probes are checkpointed and later passes resume from the next
    /// least-recently processed band. Set to 0 for no limit.
    /// </summary>
    public int RegisteredBandProcessingMaxLookupsPerPass { get; set; } = 80;

    /// <summary>
    /// When true, the post-scrape refresh also queries the current season for each
    /// registered user to capture sub-optimal sessions (plays that didn't beat the
    /// all-time best) for the score history chart.
    /// Doubles the refresh API calls but provides complete play-by-play history.
    /// </summary>
    public bool RefreshCurrentSeasonSessions { get; set; } = true;

    // ─── Shared DOP Pool ───────────────────────────────────

    /// <summary>
    /// Percentage of <see cref="DegreeOfParallelism"/> available to low-priority
    /// callers (band scrape, API-triggered backfill, registration backfill).
    /// High-priority callers (solo scrape, post-scrape refresh) get the full DOP.
    /// Default 30 = low-priority callers can use up to 30% of the pool while
    /// high-priority work is active; 100% when no high-priority phase is running.
    /// </summary>
    public int LowPriorityPercent { get; set; } = 30;

    /// <summary>
    /// Maximum number of deferred registration backfills the worker claims in one
    /// low-priority song-machine attachment. Keeps registration bursts from
    /// becoming a large user fan-out during an active scrape.
    /// </summary>
    public int RegistrationBackfillBatchSize { get; set; } = 4;

    /// <summary>
    /// Controls how API-queued registration sync uses Epic request capacity.
    /// BackgroundLowPriority preserves the legacy low-priority behavior.
    /// ForegroundEpicExclusive pauses new background Epic requests while queued
    /// registration sync is actively checking scores.
    /// </summary>
    public RegistrationBackfillMode RegistrationBackfillMode { get; set; } = RegistrationBackfillMode.BackgroundLowPriority;

    /// <summary>
    /// When true, queued registration backfill also reconstructs historical session
    /// data before the user's staged all-time scores are flushed.
    /// </summary>
    public bool RegistrationBackfillIncludeHistoryRecon { get; set; } = true;

    /// <summary>
    /// How often the worker checks for API-queued registration backfills.
    /// </summary>
    public TimeSpan RegistrationBackfillPollInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Progress-based liveness guard for the cyclical song machine. When a cycle
    /// is active with pending attachments, has no active song workers, and has
    /// made no observable progress for this many seconds, the stale cycle is
    /// cancelled and the retained attachments are restarted in a fresh cycle.
    /// </summary>
    public int SongMachineStaleCycleSeconds { get; set; } = 180;

    /// <summary>
    /// Initial DOP when the pool is created or reset between passes.
    /// The AIMD limiter starts at this value and ramps up toward
    /// <see cref="DegreeOfParallelism"/> via slow-start (multiplicative ×1.333
    /// per evaluation window). Avoids an immediate burst that triggers CDN blocks.
    /// Default 32. Set via <c>Scraper__InitialDop</c> env var.
    /// </summary>
    public int InitialDop { get; set; } = 32;

    /// <summary>
    /// Controls how scraped solo leaderboard pages are staged before PostgreSQL persistence.
    /// DiskSpool is the proven default. OnlineBounded is an experimental mode that
    /// writes during fetch through bounded channels and explicit database backpressure.
    /// Set via <c>Scraper__LeaderboardWriteMode</c> env var.
    /// </summary>
    public LeaderboardWriteMode LeaderboardWriteMode { get; set; } = LeaderboardWriteMode.DiskSpool;

    /// <summary>
    /// Capacity of each per-instrument bounded channel in the persistence pipeline.
    /// Higher values allow more buffering between scraper and writer tasks; lower
    /// values apply earlier back-pressure. Default 128.
    /// </summary>
    public int BoundedChannelCapacity { get; set; } = 128;

    /// <summary>
    /// Maximum number of work items batched into a single PostgreSQL transaction
    /// by the pipelined writer. Higher values reduce commit overhead but increase
    /// transaction size and memory usage. Default 10.
    /// </summary>
    public int WriteBatchSize { get; set; } = 10;

    /// <summary>
    /// Maximum solo leaderboard pages per PostgreSQL COPY/merge batch in online
    /// bounded write mode. Default 64 matches the disk-spool flush chunk size.
    /// Set via <c>Scraper__OnlineWriteBatchPages</c> env var.
    /// </summary>
    public int OnlineWriteBatchPages { get; set; } = 64;

    /// <summary>
    /// Number of concurrent database workers used by online bounded solo writes.
    /// Keep this small so PostgreSQL backpressure slows fetchers instead of growing RAM.
    /// Set via <c>Scraper__OnlineDbWriterConcurrency</c> env var.
    /// </summary>
    public int OnlineDbWriterConcurrency { get; set; } = 2;

    /// <summary>
    /// Number of leaderboard neighbors above/below to include when computing
    /// leaderboard rivals. Each neighbor is compared per-song against the user.
    /// Default 10.
    /// </summary>
    public int LeaderboardRivalRadius { get; set; } = 10;

    /// <summary>
    /// Maximum registered accounts processed concurrently while rebuilding
    /// song-rival rows after rankings.
    /// </summary>
    public int RivalsMaxDegreeOfParallelism { get; set; } = 2;

    /// <summary>
    /// Maximum registered accounts included in each per-instrument profile
    /// batch while rebuilding leaderboard-rival rows after rankings.
    /// </summary>
    public int LeaderboardRivalsMaxDegreeOfParallelism { get; set; } = 4;

    /// <summary>
    /// Instruments whose scheduled leaderboard-rival batches run concurrently.
    /// Each instrument still processes its account batches in order.
    /// </summary>
    public int LeaderboardRivalsInstrumentParallelism { get; set; } = 1;

    // ─── Band Scraping ─────────────────────────────────

    /// <summary>
    /// When true, scrape Band_Duets, Band_Trios, and Band_Quad leaderboards
    /// in a background phase after registered-user refresh completes.
    /// Default true — band scraping runs alongside post-scrape enrichment.
    /// </summary>
    public bool EnableBandScraping { get; set; } = true;

    /// <summary>
    /// Maximum seconds to wait for background band scraping to finish after solo
    /// fetch and persistence complete. A value of 0 keeps legacy behavior (wait
    /// indefinitely). Values greater than 0 favor solo-first progression by
    /// cancelling the in-flight band scrape after the timeout and continuing
    /// with downstream solo phases.
    /// </summary>
    public int BandAwaitTimeoutAfterSoloSeconds { get; set; }

    /// <summary>
    /// Maximum number of songs processed concurrently by post-scrape band context
    /// extraction. Zero chooses a conservative automatic cap based on CPU count.
    /// Set via <c>Scraper__BandExtractionParallelism</c> env var.
    /// </summary>
    public int BandExtractionParallelism { get; set; } = 0;

    /// <summary>
    /// Number of impacted band teams rebuilt per membership-summary transaction
    /// after post-scrape extraction. Larger batches reduce transaction overhead;
    /// smaller batches reduce lock duration and retry scope.
    /// Set via <c>Scraper__BandMembershipRebuildBatchSize</c> env var.
    /// </summary>
    public int BandMembershipRebuildBatchSize { get; set; } = 500;

    /// <summary>
    /// Candidate-only query shape that aggregates all per-member projection
    /// arrays with one lateral <c>band_member_stats</c> pass instead of seven
    /// correlated aggregate passes. Default false until a live full-scrape A/B
    /// is capacity-safe.
    /// </summary>
    public bool BandCurrentProjectionUseBatchedMemberStatsAggregation { get; set; }

    /// <summary>
    /// Maximum concurrent band current-projection scope transactions across
    /// all band types. Zero keeps the default of one sequential worker per band
    /// type with at most two band types at once. Values above 16 are clamped.
    /// Set via <c>Scraper__BandCurrentProjectionMaxParallelScopes</c>.
    /// </summary>
    public int BandCurrentProjectionMaxParallelScopes { get; set; }

    /// <summary>
    /// When true and <see cref="BandCurrentProjectionMaxParallelScopes"/> is
    /// positive, the incremental refresh rebuilds all selected scopes of one
    /// (song, band type) in one transaction that reads the song's band entries
    /// and member stats once. Default false.
    /// Set via <c>Scraper__BandCurrentProjectionBatchScopesBySourcePair</c>.
    /// </summary>
    public bool BandCurrentProjectionBatchScopesBySourcePair { get; set; }

    /// <summary>
    /// Zero (default) publishes a band current-projection refresh in one
    /// transaction and then scans the whole projection for unpublished
    /// candidates. A positive value publishes one song per transaction with up
    /// to that many concurrent transactions (values above 16 are clamped) and
    /// probes only unsettled scopes for leftover candidates. Set via
    /// <c>Scraper__BandCurrentProjectionPublishParallelism</c>.
    /// </summary>
    public int BandCurrentProjectionPublishParallelism { get; set; }

    /// <summary>
    /// When positive, BandMaintenance also rebuilds up to this many stale band
    /// current-projection scopes outside the scrape's impacted set, selected by
    /// the unchanged-scope filter over every source and projection scope. Zero
    /// disables the sweep. Set via
    /// <c>Scraper__BandCurrentProjectionStaleScopeSweepMaxScopes</c>.
    /// </summary>
    public int BandCurrentProjectionStaleScopeSweepMaxScopes { get; set; }

    /// <summary>
    /// When true, the stale sweep derives its candidates and the unchanged-scope
    /// selection from one scan of the band entries instead of two. The
    /// selection is identical. Default false.
    /// Set via <c>Scraper__BandCurrentProjectionSinglePassStaleSweep</c>.
    /// </summary>
    public bool BandCurrentProjectionSinglePassStaleSweep { get; set; }

    /// <summary>
    /// With the single-pass stale sweep, scan only (song, band type) pairs that
    /// can need a rebuild: pairs with a band entry updated since 15 minutes before
    /// the last recorded sweep, impacted pairs, and pairs with an unready or
    /// unpublished scope. A full sweep still runs at least every
    /// <see cref="BandCurrentProjectionStaleSweepFullIntervalHours"/> hours.
    /// Default false. Set via <c>Scraper__BandCurrentProjectionStaleSweepChangedPairsOnly</c>.
    /// </summary>
    public bool BandCurrentProjectionStaleSweepChangedPairsOnly { get; set; }

    /// <summary>
    /// Maximum hours between full stale sweeps when
    /// <see cref="BandCurrentProjectionStaleSweepChangedPairsOnly"/> is on. Default 24.
    /// Set via <c>Scraper__BandCurrentProjectionStaleSweepFullIntervalHours</c>.
    /// </summary>
    public int BandCurrentProjectionStaleSweepFullIntervalHours { get; set; } = 24;

    /// <summary>
    /// When true, BandMaintenance refreshes the band search projection one
    /// band type per concurrent transaction instead of one transaction for all
    /// band types. Default false. Set via
    /// <c>Scraper__BandSearchProjectionParallelBandTypes</c>.
    /// </summary>
    public bool BandSearchProjectionParallelBandTypes { get; set; }

    /// <summary>
    /// How many band types the post-fetch band spool flush writes at once.
    /// Each band type's chunks stay ordered and write rows keyed by band type.
    /// 1 (default) flushes band types one after another; values are clamped
    /// to the number of band types. Set via
    /// <c>Scraper__BandSpoolFlushMaxParallelBandTypes</c>.
    /// </summary>
    public int BandSpoolFlushMaxParallelBandTypes { get; set; } = 1;

    /// <summary>
    /// Band retention floor for the post-fetch band spool flush. Band prune
    /// keeps a bounded number of entries per song and band type and records,
    /// per scope, the lowest kept position. <c>Enforce</c> skips staged new
    /// rows that rank strictly below that floor, because the next prune would
    /// delete them; <c>Report</c> writes them as before and records them so
    /// prune can confirm that none survive; <c>Off</c> (default) does neither.
    /// Set via <c>Scraper__BandRetentionFloorMode</c>.
    /// </summary>
    public BandRetentionFloorMode BandRetentionFloorMode { get; set; } = BandRetentionFloorMode.Off;

    /// <summary>
    /// Rows between band prune's last kept window row and the recorded retention
    /// floor. The margin absorbs over-threshold flips at the top of a leaderboard
    /// between the flush and prune (each moves the window down one row). Default
    /// 100. Set via <c>Scraper__BandRetentionFloorMarginRows</c>.
    /// </summary>
    public int BandRetentionFloorMarginRows { get; set; } = BandLeaderboardPersistence.DefaultRetentionFloorMarginRows;

    /// <summary>
    /// When true, post-scrape band extraction applies the scrape's retention
    /// floor (the same filter and mode as the band flush) to the rows it would
    /// insert, so solo-derived band rows that prune would delete are not written.
    /// Default false. Set via <c>Scraper__BandRetentionFloorApplyToExtraction</c>.
    /// </summary>
    public bool BandRetentionFloorApplyToExtraction { get; set; }

    /// <summary>
    /// When true, band prune ranks and prunes only the scopes with a band entry
    /// inserted or updated since shortly before the previous prune, and prunes
    /// every scope at least every <see cref="BandPruneFullIntervalHours"/> hours.
    /// Default false. Set via <c>Scraper__BandPruneChangedScopesOnly</c>.
    /// </summary>
    public bool BandPruneChangedScopesOnly { get; set; }

    /// <summary>
    /// Maximum hours between full band prunes when
    /// <see cref="BandPruneChangedScopesOnly"/> is on. Default 24.
    /// Set via <c>Scraper__BandPruneFullIntervalHours</c>.
    /// </summary>
    public int BandPruneFullIntervalHours { get; set; } = 24;

    /// <summary>
    /// Maximum pages to fetch per band leaderboard (25 entries per page).
    /// Band leaderboards use per-member CHOpt validation instead of a single
    /// max-score threshold. Pagination continues until <see cref="BandValidEntryTarget"/>
    /// valid entries are found or pages are exhausted.
    /// Default 400 = top 10,000 entries (25/page × 400 pages).
    /// </summary>
    public int BandMaxPagesPerLeaderboard { get; set; } = 400;

    /// <summary>
    /// Target number of valid band entries per (song, band_type).
    /// An entry is valid when ALL members' individual scores are ≤ CHOptMax × 0.95
    /// for their respective instruments. Over-threshold entries are still persisted
    /// (client-side filter controls visibility) but do not count toward the target.
    /// Pagination stops once this many valid entries are collected or pages are exhausted.
    /// Default 10,000.
    /// </summary>
    public int BandValidEntryTarget { get; set; } = 10_000;

    internal static bool IsValidMaxScoreMaintenanceCommandTimeout(
        int value)
        => value is >= MinimumMaxScoreMaintenanceCommandTimeoutSeconds
            and <= MaximumMaxScoreMaintenanceCommandTimeoutSeconds;

    internal static bool IsValidScrapePassPathGenerationMaxSongs(int value)
        => value is >= MinimumScrapePassPathGenerationMaxSongs
            and <= MaximumScrapePassPathGenerationMaxSongs;

    internal static bool IsValidScrapePassPathGenerationTimeout(
        TimeSpan value)
        => value >= MinimumScrapePassPathGenerationTimeout
            && value <= MaximumScrapePassPathGenerationTimeout;
}

internal sealed class ScraperOptionsValidator
    : IValidateOptions<ScraperOptions>
{
    public ValidateOptionsResult Validate(
        string? name,
        ScraperOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.EnableItemShopRefresh
            && options.ItemShopRefreshInterval <= TimeSpan.Zero)
        {
            return ValidateOptionsResult.Fail(
                $"{ScraperOptions.Section}:"
                + nameof(ScraperOptions.ItemShopRefreshInterval)
                + " must be positive when "
                + nameof(ScraperOptions.EnableItemShopRefresh)
                + " is enabled.");
        }

        if (!ScraperOptions.IsValidMaxScoreMaintenanceCommandTimeout(
                options.MaxScoreMaintenanceCommandTimeoutSeconds))
        {
            return ValidateOptionsResult.Fail(
                $"{ScraperOptions.Section}:"
                + nameof(
                    ScraperOptions
                        .MaxScoreMaintenanceCommandTimeoutSeconds)
                + " must be between "
                + ScraperOptions
                    .MinimumMaxScoreMaintenanceCommandTimeoutSeconds
                + " and "
                + ScraperOptions
                    .MaximumMaxScoreMaintenanceCommandTimeoutSeconds
                + " seconds.");
        }

        if (options.EnableAutomaticPathGeneration
            && options.EnableScrapePassPathGeneration)
        {
            return ValidateOptionsResult.Fail(
                $"{ScraperOptions.Section}:"
                + nameof(ScraperOptions.EnableAutomaticPathGeneration)
                + " and "
                + nameof(ScraperOptions.EnableScrapePassPathGeneration)
                + " are mutually exclusive.");
        }

        if (!ScraperOptions.IsValidScrapePassPathGenerationMaxSongs(
                options.ScrapePassPathGenerationMaxSongs))
        {
            return ValidateOptionsResult.Fail(
                $"{ScraperOptions.Section}:"
                + nameof(ScraperOptions.ScrapePassPathGenerationMaxSongs)
                + " must be between "
                + ScraperOptions.MinimumScrapePassPathGenerationMaxSongs
                + " and "
                + ScraperOptions.MaximumScrapePassPathGenerationMaxSongs
                + " songs.");
        }

        if (!ScraperOptions.IsValidScrapePassPathGenerationTimeout(
                options.ScrapePassPathGenerationTimeout))
        {
            return ValidateOptionsResult.Fail(
                $"{ScraperOptions.Section}:"
                + nameof(ScraperOptions.ScrapePassPathGenerationTimeout)
                + " must be between "
                + ScraperOptions.MinimumScrapePassPathGenerationTimeout
                + " and "
                + ScraperOptions.MaximumScrapePassPathGenerationTimeout
                + ".");
        }

        if (options.RegisteredBandRemainingWorkGraceMaxDuration
                < TimeSpan.FromSeconds(1)
            || options.RegisteredBandRemainingWorkGraceMaxDuration
                > TimeSpan.FromSeconds(120))
        {
            return ValidateOptionsResult.Fail(
                $"{ScraperOptions.Section}:"
                + nameof(options.RegisteredBandRemainingWorkGraceMaxDuration)
                + " must be between 00:00:01 and 00:02:00.");
        }

        if (options.RegisteredBandRemainingWorkGraceRecentProgressWindow
                < TimeSpan.FromSeconds(1)
            || options.RegisteredBandRemainingWorkGraceRecentProgressWindow
                > options.RegisteredBandRemainingWorkGraceMaxDuration)
        {
            return ValidateOptionsResult.Fail(
                $"{ScraperOptions.Section}:"
                + nameof(options.RegisteredBandRemainingWorkGraceRecentProgressWindow)
                + " must be between 00:00:01 and "
                + nameof(options.RegisteredBandRemainingWorkGraceMaxDuration)
                + ".");
        }

        if (options.RegisteredBandRemainingWorkGraceMaxRemainingLookups
                is < 1 or > 3)
        {
            return ValidateOptionsResult.Fail(
                $"{ScraperOptions.Section}:"
                + nameof(options.RegisteredBandRemainingWorkGraceMaxRemainingLookups)
                + " must be between 1 and 3.");
        }

        var discoveryTimeout =
            options.RegisteredPlayerBandDiscoveryTimeout
            ?? options.PostScrapeRefreshTimeout;
        if (options.EnableRegisteredPlayerBandDiscoveryRemainingWorkGrace
            && discoveryTimeout <= TimeSpan.Zero)
        {
            return ValidateOptionsResult.Fail(
                $"{ScraperOptions.Section}:"
                + nameof(options.EnableRegisteredPlayerBandDiscoveryRemainingWorkGrace)
                + " requires a positive resolved "
                + nameof(options.RegisteredPlayerBandDiscoveryTimeout)
                + ".");
        }

        if (options.ResumeScrapeId > 0)
        {
            if (!options.RunOnce)
            {
                return ValidateOptionsResult.Fail(
                    $"{ScraperOptions.Section}:"
                    + nameof(options.ResumeScrapeId)
                    + " requires "
                    + nameof(options.RunOnce)
                    + "=true.");
            }

            if (options.ApiOnly
                || options.DisableScraperWorker
                || options.RegistrationSyncWorkerOnly)
            {
                return ValidateOptionsResult.Fail(
                    $"{ScraperOptions.Section}:"
                    + nameof(options.ResumeScrapeId)
                    + " requires full-worker hosting "
                    + $"({nameof(options.ApiOnly)}=false, "
                    + $"{nameof(options.DisableScraperWorker)}=false, "
                    + $"{nameof(options.RegistrationSyncWorkerOnly)}=false).");
            }
        }

        var targetedTimeout =
            options.RegisteredBandTargetedProcessingTimeout
            ?? options.PostScrapeRefreshTimeout;
        if (options.EnableRegisteredBandTargetedProcessingRemainingWorkGrace
            && targetedTimeout <= TimeSpan.Zero)
        {
            return ValidateOptionsResult.Fail(
                $"{ScraperOptions.Section}:"
                + nameof(options.EnableRegisteredBandTargetedProcessingRemainingWorkGrace)
                + " requires a positive resolved "
                + nameof(options.RegisteredBandTargetedProcessingTimeout)
                + ".");
        }

        if (options.EnableAutomaticPathGeneration
            && !options.EnablePathGeneration)
        {
            return ValidateOptionsResult.Fail(
                $"{ScraperOptions.Section}:"
                + nameof(ScraperOptions.EnableAutomaticPathGeneration)
                + " requires "
                + nameof(ScraperOptions.EnablePathGeneration)
                + " to be enabled.");
        }

        if (options.EnableScrapePassPathGeneration
            && !options.EnablePathGeneration)
        {
            return ValidateOptionsResult.Fail(
                $"{ScraperOptions.Section}:"
                + nameof(ScraperOptions.EnableScrapePassPathGeneration)
                + " requires "
                + nameof(ScraperOptions.EnablePathGeneration)
                + " to be enabled.");
        }

        if (options.EnableScrapePassPathGeneration
            && !options.UsePublicationPathArtifacts)
        {
            return ValidateOptionsResult.Fail(
                $"{ScraperOptions.Section}:"
                + nameof(ScraperOptions.EnableScrapePassPathGeneration)
                + " requires "
                + nameof(ScraperOptions.UsePublicationPathArtifacts)
                + " to be enabled. Staged generations are only readable "
                + "through the publication-bound snapshot.");
        }

        if (options.EnableAutomaticPathGeneration
            || options.EnableScrapePassPathGeneration)
        {
            var midiKey = options.MidiEncryptionKey;
            if (string.IsNullOrWhiteSpace(midiKey))
            {
                midiKey = Environment.GetEnvironmentVariable(
                    "FESTIVAL_MIDI_KEY");
            }

            if (string.IsNullOrWhiteSpace(midiKey))
            {
                return ValidateOptionsResult.Fail(
                    $"{ScraperOptions.Section}:"
                    + nameof(ScraperOptions.MidiEncryptionKey)
                    + " is required when "
                    + (options.EnableAutomaticPathGeneration
                        ? nameof(
                            ScraperOptions
                                .EnableAutomaticPathGeneration)
                        : nameof(
                            ScraperOptions
                                .EnableScrapePassPathGeneration))
                    + " is enabled.");
            }

            try
            {
                _ = MidiCryptor.ParseHexKey(midiKey);
            }
            catch (Exception ex)
                when (ex is ArgumentException
                    or FormatException)
            {
                return ValidateOptionsResult.Fail(
                    $"{ScraperOptions.Section}:"
                    + nameof(ScraperOptions.MidiEncryptionKey)
                    + " must be a valid 32- or 64-character hexadecimal AES key when "
                    + (options.EnableAutomaticPathGeneration
                        ? nameof(
                            ScraperOptions
                                .EnableAutomaticPathGeneration)
                        : nameof(
                            ScraperOptions
                                .EnableScrapePassPathGeneration))
                    + " is enabled.");
            }
        }

        return ValidateOptionsResult.Success;
    }
}

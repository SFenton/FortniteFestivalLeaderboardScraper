using System.Threading.RateLimiting;
using FortniteFestival.Core.Services;
using FSTService;
using FSTService.Api;
using FSTService.Auth;
using FSTService.Persistence;
using FSTService.Scraping;
using FSTService.Scraping.Capture;
using FSTService.Scraping.Replay;
using FSTService.Sync;
using FSTService.Sync.Artwork;
using FSTService.Sync.Hints;
using FSTService.Sync.Shop;
using FSTService.Sync.Songs;
using FSTService.Sync.Offline;
using FSTService.Sync.Subjects;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.HttpOverrides;
using Npgsql;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

if (args.Contains(PathMetadataBackfillCommand.Flag, StringComparer.Ordinal))
{
    var configuration = new ConfigurationBuilder()
        .AddJsonFile("appsettings.json", optional: true)
        .AddEnvironmentVariables()
        .Build();
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
    Environment.ExitCode = await PathMetadataBackfillCommand.RunAsync(
        args, configuration, http, Console.Out, CancellationToken.None);
    return;
}

// Capture dispatch is first so mixed capture/host/replay/maintenance flags are
// rejected before any normal host or mutation service can be constructed.
if (CaptureOnlyCommand.IsRequested(args))
{
    Environment.ExitCode =
        await CaptureOnlyEntryPoint.RunAsync(args);
    return;
}

// The retention-only command must not load .env or construct any host services.
if (SnapshotRetentionSchemaCommand.IsRequested(args))
{
    Environment.ExitCode = await SnapshotRetentionSchemaCommand.RunAsync(
        args,
        Environment.GetEnvironmentVariable(SnapshotRetentionSchemaCommand.ConnectionEnvironment),
        Console.Out);
    return;
}

// Like the retention-only command, the publication-guard schema command runs
// before .env loading and host construction.
if (PublicationGuardSchemaCommand.IsRequested(args))
{
    Environment.ExitCode = await PublicationGuardSchemaCommand.RunAsync(
        args,
        Environment.GetEnvironmentVariable(PublicationGuardSchemaCommand.ConnectionEnvironment),
        Console.Out);
    return;
}

// Replay dispatch must happen before .env loading and WebApplication/worker
// registration so production credentials and mutation services are absent.
if (ReplayCommand.IsRequested(args))
{
    Environment.ExitCode = await ReplayEntryPoint.RunAsync(args);
    return;
}

// ─── Load .env file (local development secrets) ────────────

CaptureEnvironmentFile.LoadCurrentDirectory();

RetiredMaintenanceCommandGuard.ThrowIfPresent(args);

var activeScrapeFailureIsolationRequested = args.Any(
    argument => argument.Equals(
        ActiveScrapeFailureIsolationCommand.MaintenanceFlag,
        StringComparison.OrdinalIgnoreCase));
var interruptedAcquisitionNormalizationRequested =
    InterruptedAcquisitionNormalizationCommand.IsRequested(args);
var machineReadableIsolationCommandRequested =
    activeScrapeFailureIsolationRequested
    || interruptedAcquisitionNormalizationRequested
    || FrozenAcquisitionAbandonmentCommand.IsRequested(args);

var builder = WebApplication.CreateBuilder(args);
if (machineReadableIsolationCommandRequested)
{
    builder.Services.Configure<
        Microsoft.Extensions.Logging.Console.ConsoleLoggerOptions>(
        options =>
            options.LogToStandardErrorThreshold =
                Microsoft.Extensions.Logging.LogLevel.Trace);
}
builder.Services.AddSingleton<ServiceInstanceIdentity>();

// ─── ThreadPool tuning ──────────────────────────────────────
// Default min threads = processor count, which on small VPS (2–4 cores)
// causes starvation when DOP ≫ cores. Sync-over-async persistence
// callbacks and high-concurrency HTTP work both need thread headroom.
// Must match or exceed the configured DOP to avoid thread pool growth
// delays (1 thread per 500ms) causing cascading timeouts.
{
    var scraperDop = builder.Configuration.GetValue("Scraper:DegreeOfParallelism", 575);
    ThreadPool.GetMinThreads(out int prevWorker, out int prevIo);
    int target = Math.Max(200, Math.Max(prevWorker, scraperDop));
    ThreadPool.SetMinThreads(target, target);
    ThreadPool.GetMinThreads(out int newWorker, out int newIo);
    var output = machineReadableIsolationCommandRequested
        ? Console.Error
        : Console.Out;
    output.WriteLine(
        $"ThreadPool.SetMinThreads({target}, {target}) — was ({prevWorker}, {prevIo})");
}

// ─── JSON options ───────────────────────────────────────────

builder.Services.ConfigureHttpJsonOptions(opts =>
{
    opts.SerializerOptions.DefaultIgnoreCondition =
        System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
    FSTService.Api.PublicApiJsonContract
        .Configure(opts.SerializerOptions);
});

// ─── Response compression ───────────────────────────────────

builder.Services.AddResponseCompression(opts =>
{
    opts.EnableForHttps = true;
    opts.MimeTypes = Microsoft.AspNetCore.ResponseCompression.ResponseCompressionDefaults.MimeTypes
        .Where(type => type != "application/vnd.fst.offline+gzip");
    opts.Providers.Add<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProvider>();
    opts.Providers.Add<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProvider>();
});
builder.Services.Configure<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProviderOptions>(opts =>
{
    opts.Level = System.IO.Compression.CompressionLevel.Optimal;
});

// ─── Configuration ──────────────────────────────────────────

var improvementNotificationRecoveryRequested = args.Any(
    arg => arg.Equals("--recover-improvement-notifications", StringComparison.OrdinalIgnoreCase));
var publishedScrapeIdArgument =
    PublishedScrapeIdArgument.Parse(args);
var scoreHistoryDedupMaintenanceCommand =
    ScoreHistoryDedupMaintenanceCommand.Parse(args);
var soloFamilyRankingBackfillCommand =
    SoloFamilyRankingBackfillCommand.Parse(args);
var leaderboardRivalsRecomputeCommand =
    LeaderboardRivalsRecomputeCommand.Parse(args);
var maxScoreMaintenanceCommand =
    MaxScoreMaintenanceCommand.Parse(
        args,
        publishedScrapeIdArgument);
var interruptedAcquisitionNormalizationCommand =
    InterruptedAcquisitionNormalizationCommand.Parse(args);
var frozenAcquisitionAbandonmentCommand =
    FrozenAcquisitionAbandonmentCommand.Parse(args);
var acquisitionRecoveryCommandRequested =
    interruptedAcquisitionNormalizationCommand is not null
    || frozenAcquisitionAbandonmentCommand is not null;
var activeScrapeFailureIsolationCommand =
    ActiveScrapeFailureIsolationCommand.Parse(
        args,
        publishedScrapeIdArgument);
var initializeSchemaOnlyRequested = args.Any(
    arg => arg.Equals(
        "--initialize-schema-only",
        StringComparison.OrdinalIgnoreCase));
var buildOfflineSyncOnlyRequested = args.Any(
    arg => arg.Equals(
        "--build-offline-sync-only",
        StringComparison.OrdinalIgnoreCase));
var rolloutReadOnlyStartupRequested = args.Any(
        arg => arg.Equals(
            "--rollout-read-only-startup",
            StringComparison.OrdinalIgnoreCase))
    || builder.Configuration.GetValue<bool>(
        $"{ScraperOptions.Section}:RolloutReadOnlyStartup");
var rolloutPostgresReadOnlyRequested = args.Any(
        arg => arg.Equals(
            "--rollout-postgres-read-only",
            StringComparison.OrdinalIgnoreCase))
    || builder.Configuration.GetValue<bool>(
        $"{ScraperOptions.Section}:RolloutPostgresReadOnly");
if (rolloutReadOnlyStartupRequested != rolloutPostgresReadOnlyRequested)
{
    throw new ArgumentException(
        "Rollout read-only startup and PostgreSQL read-only enforcement must be enabled together.");
}
if (rolloutReadOnlyStartupRequested
    && (improvementNotificationRecoveryRequested
        || scoreHistoryDedupMaintenanceCommand is not null
        || soloFamilyRankingBackfillCommand is not null
        || leaderboardRivalsRecomputeCommand is not null
        || maxScoreMaintenanceCommand is not null
        || acquisitionRecoveryCommandRequested
        || activeScrapeFailureIsolationCommand is not null
        || initializeSchemaOnlyRequested
        || buildOfflineSyncOnlyRequested))
{
    throw new ArgumentException(
        "Rollout read-only startup cannot run with schema or maintenance commands.");
}
if (buildOfflineSyncOnlyRequested
    && (improvementNotificationRecoveryRequested
        || scoreHistoryDedupMaintenanceCommand is not null
        || soloFamilyRankingBackfillCommand is not null
        || leaderboardRivalsRecomputeCommand is not null
        || maxScoreMaintenanceCommand is not null
        || acquisitionRecoveryCommandRequested
        || activeScrapeFailureIsolationCommand is not null
        || initializeSchemaOnlyRequested))
{
    throw new ArgumentException(
        "Offline sync build cannot run with another one-shot schema or maintenance command.");
}
if (scoreHistoryDedupMaintenanceCommand is not null
    && (improvementNotificationRecoveryRequested
        || soloFamilyRankingBackfillCommand is not null
        || leaderboardRivalsRecomputeCommand is not null
        || maxScoreMaintenanceCommand is not null
        || acquisitionRecoveryCommandRequested
        || activeScrapeFailureIsolationCommand is not null
        || initializeSchemaOnlyRequested))
{
    throw new ArgumentException(
        "Score-history dedup maintenance cannot run with another one-shot " +
        "schema or notification command.");
}
if (soloFamilyRankingBackfillCommand is not null
    && (improvementNotificationRecoveryRequested
        || leaderboardRivalsRecomputeCommand is not null
        || maxScoreMaintenanceCommand is not null
        || acquisitionRecoveryCommandRequested
        || activeScrapeFailureIsolationCommand is not null
        || initializeSchemaOnlyRequested))
{
    throw new ArgumentException(
        "Solo-family ranking backfill cannot run with another one-shot " +
        "schema or notification command.");
}
if (leaderboardRivalsRecomputeCommand is not null
    && (improvementNotificationRecoveryRequested
        || maxScoreMaintenanceCommand is not null
        || acquisitionRecoveryCommandRequested
        || activeScrapeFailureIsolationCommand is not null
        || initializeSchemaOnlyRequested))
{
    throw new ArgumentException(
        "Leaderboard-rivals recompute cannot run with another one-shot " +
        "schema or notification command.");
}
if (maxScoreMaintenanceCommand is not null
    && (improvementNotificationRecoveryRequested
        || acquisitionRecoveryCommandRequested
        || activeScrapeFailureIsolationCommand is not null
        || initializeSchemaOnlyRequested))
{
    throw new ArgumentException(
        "Max-score maintenance cannot run with another one-shot schema or notification command.");
}
if (acquisitionRecoveryCommandRequested
    && (improvementNotificationRecoveryRequested
        || activeScrapeFailureIsolationCommand is not null
        || initializeSchemaOnlyRequested))
{
    throw new ArgumentException(
        "Interrupted-acquisition normalization cannot run with another one-shot schema or notification command.");
}
publishedScrapeIdArgument.RejectIfOrphaned(
    improvementNotificationRecoveryRequested
    || maxScoreMaintenanceCommand is not null
    || activeScrapeFailureIsolationCommand is not null);
var improvementNotificationRecoveryPublishedScrapeId =
    improvementNotificationRecoveryRequested
        ? publishedScrapeIdArgument.RequireValue(
            "--recover-improvement-notifications")
        : (long?)null;

var apiOnlyRequested = improvementNotificationRecoveryRequested
    || scoreHistoryDedupMaintenanceCommand is not null
    || soloFamilyRankingBackfillCommand is not null
    || leaderboardRivalsRecomputeCommand is not null
    || maxScoreMaintenanceCommand is not null
    || acquisitionRecoveryCommandRequested
    || activeScrapeFailureIsolationCommand is not null
    || initializeSchemaOnlyRequested
    || args.Any(arg => arg.Equals("--api-only", StringComparison.OrdinalIgnoreCase))
    || builder.Configuration.GetValue<bool>($"{ScraperOptions.Section}:ApiOnly");
var scraperWorkerDisabled = rolloutReadOnlyStartupRequested
    || args.Any(arg => arg.Equals("--no-scraper-worker", StringComparison.OrdinalIgnoreCase))
    || builder.Configuration.GetValue<bool>($"{ScraperOptions.Section}:DisableScraperWorker");
var registrationSyncWorkerRequested = args.Any(arg => arg.Equals("--registration-sync-worker", StringComparison.OrdinalIgnoreCase))
    || builder.Configuration.GetValue<bool>($"{ScraperOptions.Section}:RegistrationSyncWorkerOnly");
var runOnceRequested = args.Any(arg => arg.Equals("--once", StringComparison.OrdinalIgnoreCase))
    || builder.Configuration.GetValue<bool>($"{ScraperOptions.Section}:RunOnce");
var backfillOnlyRequested = args.Any(arg => arg.Equals("--backfill-only", StringComparison.OrdinalIgnoreCase))
    || builder.Configuration.GetValue<bool>($"{ScraperOptions.Section}:BackfillOnly");
var hostedWorkerMode = HostedWorkerModeResolver.Resolve(
    apiOnlyRequested,
    scraperWorkerDisabled,
    registrationSyncWorkerRequested);
var hostedServicePlan = HostedWorkerModeResolver.ResolveHostedServicePlan(
    hostedWorkerMode,
    rolloutReadOnlyStartupRequested,
    runOnceRequested,
    backfillOnlyRequested);
var strictOneShotWithoutHostedServices =
    HostedWorkerModeResolver.RequiresNoHostedServices(
        soloFamilyRankingBackfillCommand is not null,
        leaderboardRivalsRecomputeCommand is not null,
        maxScoreMaintenanceCommand is not null,
        activeScrapeFailureIsolationCommand is not null)
    || acquisitionRecoveryCommandRequested
    || buildOfflineSyncOnlyRequested;

builder.Services.AddSingleton<
    IValidateOptions<ScraperOptions>,
    ScraperOptionsValidator>();
builder.Services.AddOptions<ScraperOptions>()
    .Bind(builder.Configuration.GetSection(ScraperOptions.Section))
    .ValidateOnStart();
builder.Services.AddOptions<ArtworkSyncOptions>()
    .Bind(builder.Configuration.GetSection(ArtworkSyncOptions.Section))
    .ValidateOnStart();
builder.Services.AddOptions<SongsSyncOptions>()
    .Bind(builder.Configuration.GetSection(SongsSyncOptions.Section))
    .ValidateOnStart();
builder.Services.AddOptions<ShopSyncOptions>()
    .Bind(builder.Configuration.GetSection(ShopSyncOptions.Section))
    .ValidateOnStart();
builder.Services.AddOptions<SyncHintOptions>()
    .Bind(builder.Configuration.GetSection(SyncHintOptions.Section));
builder.Services.AddOptions<OfflineSyncOptions>()
    .Bind(builder.Configuration.GetSection(OfflineSyncOptions.Section));
builder.Services.AddOptions<OfflineSubjectSyncOptions>()
    .Bind(builder.Configuration.GetSection(OfflineSubjectSyncOptions.Section));
builder.Services.AddOptions<FSTService.Api.ApiClientVersionOptions>()
    .Bind(builder.Configuration.GetSection(FSTService.Api.ApiClientVersionOptions.Section));
builder.Services.AddSingleton<FSTService.Api.ApiClientVersionPolicy>();
builder.Services.AddOptions<FeatureOptions>()
    .Bind(builder.Configuration.GetSection(FeatureOptions.Section))
    .ValidateOnStart();
builder.Services.Configure<ClientTelemetryOptions>(
    builder.Configuration.GetSection(ClientTelemetryOptions.Section));
builder.Services.Configure<FeedbackOptions>(
    builder.Configuration.GetSection(FeedbackOptions.Section));
builder.Services.Configure<ImprovementNotificationOptions>(
    builder.Configuration.GetSection(ImprovementNotificationOptions.Section));
builder.Services.Configure<BandRankHistoryOptions>(
    builder.Configuration.GetSection(BandRankHistoryOptions.Section));
builder.Services.Configure<PublicationCommitOptions>(
    builder.Configuration.GetSection(PublicationCommitOptions.Section));
builder.Services.Configure<BandTeamRankingRebuildOptions>(
    builder.Configuration.GetSection(BandTeamRankingRebuildOptions.Section));
builder.Services.Configure<BackgroundJobOptions>(
    builder.Configuration.GetSection(BackgroundJobOptions.Section));
builder.Services.Configure<DatabaseMaintenanceOptions>(
    builder.Configuration.GetSection(DatabaseMaintenanceOptions.Section));
builder.Services.AddOptions<ApiSettings>()
    .Bind(builder.Configuration.GetSection(ApiSettings.Section))
    .Validate(settings => !string.IsNullOrWhiteSpace(settings.ApiKey),
        "Api:ApiKey must be configured.")
    .ValidateOnStart();
var configuredArtworkSyncOptions =
    builder.Configuration
        .GetSection(ArtworkSyncOptions.Section)
        .Get<ArtworkSyncOptions>()
    ?? new ArtworkSyncOptions();
var configuredSongsSyncOptions =
    builder.Configuration
        .GetSection(SongsSyncOptions.Section)
        .Get<SongsSyncOptions>()
    ?? new SongsSyncOptions();
var configuredShopSyncOptions =
    builder.Configuration
        .GetSection(ShopSyncOptions.Section)
        .Get<ShopSyncOptions>()
    ?? new ShopSyncOptions();
var configuredOfflineSyncOptions = builder.Configuration.GetSection(OfflineSyncOptions.Section).Get<OfflineSyncOptions>() ?? new OfflineSyncOptions();
builder.Services.AddHttpClient(
        ArtworkSyncMirrorService.HttpClientName,
        (sp, client) =>
        {
            var options = sp
                .GetRequiredService<IOptions<ArtworkSyncOptions>>()
                .Value;
            client.Timeout = options.DownloadTimeout;
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "FSTArtworkSync/1.0");
        })
    .ConfigurePrimaryHttpMessageHandler(() =>
        new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression =
                System.Net.DecompressionMethods.None,
        });
if (hostedWorkerMode is HostedWorkerMode.ApiOnly or HostedWorkerMode.FrontendOnly)
    builder.Services.AddSingleton<IProxyContainerRecycler, DisabledProxyContainerRecycler>();
else
    builder.Services.AddSingleton<IProxyContainerRecycler, GluetunContainerRecycler>();
if (hostedWorkerMode == HostedWorkerMode.FullWorker)
{
    var workerShutdownSeconds = Math.Clamp(
        builder.Configuration.GetValue(
            $"{ScraperOptions.Section}:{nameof(ScraperOptions.WorkerShutdownTimeoutSeconds)}",
            new ScraperOptions().WorkerShutdownTimeoutSeconds),
        30,
        600);
    builder.Services.Configure<HostOptions>(options =>
        options.ShutdownTimeout = TimeSpan.FromSeconds(workerShutdownSeconds));
    // Gluetun can hold a control request until an in-progress OpenVPN
    // handshake gives up (about 20 seconds against a dead server).
    builder.Services.AddHttpClient(nameof(PiaRegionRotator))
        .ConfigureHttpClient(client => client.Timeout = TimeSpan.FromSeconds(30))
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseProxy = false });
    builder.Services.AddSingleton<IProxyEgressProbe, CurlProxyEgressProbe>();
    builder.Services.AddSingleton<IProxyRegionRotator, PiaRegionRotator>();
    // PIA's public server list is fetched directly, never through an exit.
    builder.Services.AddHttpClient(nameof(PiaServerListClient))
        .ConfigureHttpClient(client => client.Timeout = TimeSpan.FromSeconds(20))
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseProxy = false });
    builder.Services.AddSingleton<IPiaServerListSource, PiaServerListClient>();
}
builder.Services.AddSingleton<ProxyPool>();
builder.Services.AddSingleton<IProxyHealthReporter>(sp => sp.GetRequiredService<ProxyPool>());

// Parse CLI arguments and overlay onto options
builder.Services.PostConfigure<ScraperOptions>(opts =>
{
    for (int i = 0; i < args.Length; i++)
    {
        if (args[i].Equals("--setup", StringComparison.OrdinalIgnoreCase))
        {
            opts.SetupOnly = true;
        }
        else if (args[i].Equals("--once", StringComparison.OrdinalIgnoreCase))
        {
            opts.RunOnce = true;
        }
        else if (args[i].Equals("--resolve-only", StringComparison.OrdinalIgnoreCase))
        {
            opts.ResolveOnly = true;
        }
        else if (args[i].Equals("--api-only", StringComparison.OrdinalIgnoreCase))
        {
            opts.ApiOnly = true;
        }
        else if (args[i].Equals("--no-scraper-worker", StringComparison.OrdinalIgnoreCase))
        {
            opts.DisableScraperWorker = true;
        }
        else if (args[i].Equals("--rollout-read-only-startup", StringComparison.OrdinalIgnoreCase))
        {
            opts.RolloutReadOnlyStartup = true;
            opts.DisableScraperWorker = true;
        }
        else if (args[i].Equals("--rollout-postgres-read-only", StringComparison.OrdinalIgnoreCase))
        {
            opts.RolloutPostgresReadOnly = true;
        }
        else if (args[i].Equals("--registration-sync-worker", StringComparison.OrdinalIgnoreCase))
        {
            opts.RegistrationSyncWorkerOnly = true;
        }
        else if (args[i].Equals("--backfill-only", StringComparison.OrdinalIgnoreCase))
        {
            opts.BackfillOnly = true;
        }
        else if (args[i].Equals("--test", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
        {
            opts.TestSongQuery = args[++i];
        }
        else if (args[i].Equals("--precompute", StringComparison.OrdinalIgnoreCase))
        {
            opts.PrecomputeOnly = true;
        }
        else if (args[i].Equals("--solo-scrape", StringComparison.OrdinalIgnoreCase))
        {
            opts.EnabledPhases |= ScrapePhase.SoloScrape;
        }
        else if (args[i].Equals("--solo-enrichment", StringComparison.OrdinalIgnoreCase))
        {
            opts.EnabledPhases |= ScrapePhase.SoloEnrichment;
        }
        else if (args[i].Equals("--solo-refresh-users", StringComparison.OrdinalIgnoreCase))
        {
            opts.EnabledPhases |= ScrapePhase.SoloRefreshUsers;
        }
        else if (args[i].Equals("--solo-leaderboards", StringComparison.OrdinalIgnoreCase))
        {
            opts.EnabledPhases |= ScrapePhase.SoloRankings;
        }
        else if (args[i].Equals("--solo-rivals", StringComparison.OrdinalIgnoreCase))
        {
            opts.EnabledPhases |= ScrapePhase.SoloRivals;
        }
        else if (args[i].Equals("--solo-player-stats", StringComparison.OrdinalIgnoreCase))
        {
            opts.EnabledPhases |= ScrapePhase.SoloPlayerStats;
        }
        else if (args[i].Equals("--solo-precompute", StringComparison.OrdinalIgnoreCase))
        {
            opts.EnabledPhases |= ScrapePhase.SoloPrecompute;
        }
        else if (args[i].Equals("--solo-finalize", StringComparison.OrdinalIgnoreCase))
        {
            opts.EnabledPhases |= ScrapePhase.SoloFinalize;
        }
        else if (args[i].Equals("--band-scrape", StringComparison.OrdinalIgnoreCase))
        {
            opts.EnabledPhases |= ScrapePhase.BandScrape;
        }
        else if (args[i].Equals("--band-post-scrape", StringComparison.OrdinalIgnoreCase))
        {
            opts.EnabledPhases |= ScrapePhase.BandScrapePhase;
        }
        else if (args[i].Equals("--band-extraction", StringComparison.OrdinalIgnoreCase))
        {
            opts.EnabledPhases |= ScrapePhase.BandExtraction;
        }
    }
});

var apiSettings = builder.Configuration
    .GetSection(ApiSettings.Section)
    .Get<ApiSettings>() ?? new ApiSettings();

static HttpMessageHandler CreateEpicLeaderboardHandler(IServiceProvider sp, int maxConnectionsPerServer)
{
    var proxyPool = sp.GetRequiredService<ProxyPool>();
    if (proxyPool.IsEnabled)
        return new ProxyRoutingHttpMessageHandler(proxyPool);

    return new SocketsHttpHandler
    {
        MaxConnectionsPerServer = maxConnectionsPerServer,
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        EnableMultipleHttp2Connections = true,
        AutomaticDecompression = System.Net.DecompressionMethods.All,
    };
}

// ─── HTTP clients ───────────────────────────────────────────

builder.Services.AddHttpClient<EpicAuthService>()
    .ConfigureHttpClient(c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan);

builder.Services.AddHttpClient(nameof(GlobalLeaderboardScraper))
    .ConfigureHttpClient(c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(sp => CreateEpicLeaderboardHandler(sp, maxConnectionsPerServer: 2048));

// Accessor that lets endpoints reach the active RoundRobinProxyHandler without a full DI
// refactor. Null when proxy rotation is disabled (e.g. tests, single-proxy configs).
builder.Services.AddSingleton<ProxyHandlerAccessor>();
builder.Services.AddSingleton<EpicTrafficCoordinator>();

builder.Services.AddSingleton<ILeaderboardQuerier>(sp => sp.GetRequiredService<GlobalLeaderboardScraper>());
builder.Services.AddSingleton<ISongInstrumentSupportCache>(
    sp => sp.GetRequiredService<GlobalLeaderboardScraper>());

// Promote GlobalLeaderboardScraper to singleton so the diagnostic endpoint
// (/api/diag/inflight) and scrape orchestrator resolve the SAME instance —
// otherwise AddHttpClient<T>'s default transient registration yields a fresh
// scraper per resolution and the endpoint's in-flight dictionary is empty.
builder.Services.AddSingleton<GlobalLeaderboardScraper>(sp =>
{
    var factory = sp.GetRequiredService<IHttpClientFactory>();
    var http = factory.CreateClient(nameof(GlobalLeaderboardScraper));
    var progress = sp.GetRequiredService<FSTService.Scraping.ScrapeProgressTracker>();
    var log = sp.GetRequiredService<ILogger<GlobalLeaderboardScraper>>();
    var festival = sp.GetService<FortniteFestival.Core.Services.FestivalService>();
    var trafficCoordinator = sp.GetRequiredService<EpicTrafficCoordinator>();
    var proxyHealth = sp.GetRequiredService<IProxyHealthReporter>();
    return new GlobalLeaderboardScraper(
        http,
        progress,
        log,
        festivalService: festival,
        trafficCoordinator: trafficCoordinator,
        proxyHealth: proxyHealth,
        pathDataStore: sp.GetRequiredService<IPathDataStore>());
});

builder.Services.AddHttpClient<AccountNameResolver>()
    .ConfigureHttpClient(c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        MaxConnectionsPerServer = 32,
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AutomaticDecompression = System.Net.DecompressionMethods.All,
    });

// ─── Auth (Epic device auth) ────────────────────────────────
builder.Services.AddSingleton<FSTService.Scraping.ScrapeProgressTracker>();
builder.Services.AddSingleton<ICredentialStore>(sp =>
{
    var opts = sp.GetRequiredService<IOptions<ScraperOptions>>().Value;
    var path = Path.GetFullPath(opts.DeviceAuthPath);
    var log = sp.GetRequiredService<ILogger<FileCredentialStore>>();
    return new FileCredentialStore(path, log);
});

builder.Services.AddSingleton<EpicAuthService>();
builder.Services.AddSingleton<TokenManager>();

// ─── Persistence (PostgreSQL) ───────────────────────────────

var pgApplicationName =
        frozenAcquisitionAbandonmentCommand is not null
        ? "fst-frozen-acquisition-abandonment"
        : acquisitionRecoveryCommandRequested
        ? "fst-interrupted-acquisition-normalization"
        : maxScoreMaintenanceCommand?.Action
            == MaxScoreMaintenanceAction.Rollback
        ? "fst-max-score-rollback"
        : soloFamilyRankingBackfillCommand is not null
        ? "fstservice-solo-family-backfill"
        : hostedWorkerMode switch
        {
            HostedWorkerMode.FullWorker => "fstworker-scraper",
            HostedWorkerMode.RegistrationSyncWorker => "fstworker-registration",
            HostedWorkerMode.ApiOnly => "fstservice-api",
            HostedWorkerMode.FrontendOnly => "fstservice-frontend",
            _ => "fstservice",
        };
string ConfiguredPostgresConnection(IServiceProvider services)
{
    return new NpgsqlConnectionStringBuilder(
        services.GetRequiredService<IConfiguration>().GetConnectionString("PostgreSQL")
        ?? throw new InvalidOperationException("ConnectionStrings:PostgreSQL is required."))
    { ApplicationName = pgApplicationName }.ConnectionString;
}
builder.Services.AddSingleton(services =>
{
    var options = services.GetRequiredService<IOptions<ScraperOptions>>().Value;
    if (strictOneShotWithoutHostedServices || initializeSchemaOnlyRequested
        || improvementNotificationRecoveryRequested || scoreHistoryDedupMaintenanceCommand is not null)
        return StartupPublicationReadOnlyState.ForInitializedDatabase(options.RolloutReadOnlyStartup);
    return StartupPublicationReadOnlyState.PrepareRuntimeAsync(
        ConfiguredPostgresConnection(services), options,
        services.GetRequiredService<ILoggerFactory>().CreateLogger<StartupPublicationReadOnlyState>())
        .GetAwaiter().GetResult();
});
builder.Services.AddSingleton(services => StartupPublicationReadOnlyState.CreateDataSource(
    ConfiguredPostgresConnection(services), services.GetRequiredService<StartupPublicationReadOnlyState>()));
string RuntimePostgresConnection(IServiceProvider services)
{
    _ = services.GetRequiredService<NpgsqlDataSource>();
    return services.GetRequiredService<StartupPublicationReadOnlyState>().ConfigureConnectionString(
        ConfiguredPostgresConnection(services));
}
builder.Services.AddSingleton(services => new PostgresUnpooledConnectionFactory(
    RuntimePostgresConnection(services)));
builder.Services.AddSingleton(sp =>
    PostgresRuntimeTarget.FromConnectionString(
        sp.GetRequiredService<NpgsqlDataSource>().ConnectionString));

builder.Services.AddSingleton<IMetaDatabase>(sp =>
    new FSTService.Persistence.MetaDatabase(sp.GetRequiredService<NpgsqlDataSource>(),
        sp.GetRequiredService<ILogger<FSTService.Persistence.MetaDatabase>>(),
        sp.GetRequiredService<IOptions<BandRankHistoryOptions>>(),
        sp.GetRequiredService<IOptions<PublicationCommitOptions>>(),
        sp.GetRequiredService<PostgresUnpooledConnectionFactory>(),
        sp.GetRequiredService<IOptions<ScraperOptions>>()));
builder.Services.AddSingleton(sp => (FSTService.Persistence.MetaDatabase)sp.GetRequiredService<IMetaDatabase>());

builder.Services.AddSingleton<IPathDataStore>(sp =>
    new FSTService.Scraping.PathDataStore(sp.GetRequiredService<NpgsqlDataSource>(),
        sp.GetRequiredService<ILogger<FSTService.Scraping.PathDataStore>>(),
        sp.GetRequiredService<IOptions<ScraperOptions>>()));
builder.Services.AddSingleton(sp => (FSTService.Scraping.PathDataStore)sp.GetRequiredService<IPathDataStore>());

builder.Services.AddSingleton<FSTService.Api.DbStatsService>();
builder.Services.AddSingleton<FSTService.Exports.PlayerDataExportService>();
builder.Services.AddSingleton<FSTService.Scraping.DurablePhaseProgressSink>();
builder.Services.AddSingleton<FSTService.Scraping.WorkerStatusPublisher>();
builder.Services.AddSingleton<FSTService.Persistence.Maintenance.IDatabasePressureMonitor, FSTService.Persistence.Maintenance.DatabasePressureMonitor>();
builder.Services.AddSingleton<FSTService.Persistence.Maintenance.DatabaseMaintenanceDryRunReporter>();
builder.Services.AddSingleton<FSTService.Persistence.Maintenance.ServiceMaintenanceLock>();
builder.Services.AddSingleton<FSTService.Persistence.Maintenance.IDatabaseRetentionMaintenanceService, FSTService.Persistence.Maintenance.DatabaseRetentionMaintenanceService>();
builder.Services.AddSingleton<FSTService.Persistence.Maintenance.DeferredRetentionMaintenanceRunner>();
builder.Services.AddSingleton<FSTService.Persistence.Maintenance.SnapshotGenerationRetentionRepository>();
builder.Services.AddSingleton<FSTService.Persistence.Maintenance.ISnapshotGenerationRetentionOracle, FSTService.Persistence.Maintenance.SnapshotGenerationRetentionOracle>();
builder.Services.AddSingleton<FSTService.Persistence.Maintenance.ISnapshotGenerationRetentionPlanner, FSTService.Persistence.Maintenance.SnapshotGenerationRetentionPlanner>();
builder.Services.AddSingleton<FSTService.Persistence.ImprovementNotificationService>();
builder.Services.AddSingleton<FSTService.Persistence.ImprovementNotificationRecoveryService>();
builder.Services.AddSingleton<FSTService.Persistence.ScoreHistoryDedupMaintenanceService>();
builder.Services.AddSingleton<
    FSTService.Persistence.MaxScoreMaintenanceNotificationService>();
builder.Services.AddSingleton<
    FSTService.Persistence.MaxScoreMaintenanceService>();
builder.Services.AddSingleton<SoloFamilyRankingBackfillService>(sp =>
    new SoloFamilyRankingBackfillService(
        sp.GetRequiredService<GlobalLeaderboardPersistence>(),
        sp.GetRequiredService<IMetaDatabase>(),
        sp.GetRequiredService<NpgsqlDataSource>(),
        sp.GetRequiredService<
            ILogger<SoloFamilyRankingBackfillService>>(),
        sp.GetRequiredService<IPathDataStore>()));

// ─── Shared services ────────────────────────────────────────

builder.Services.AddSingleton<
    FSTService.Api.PublishedScopeSourceReadinessService>();
builder.Services.AddSingleton<GlobalLeaderboardPersistence>(sp =>
{
    return new GlobalLeaderboardPersistence(
        sp.GetRequiredService<IMetaDatabase>(),
        sp.GetRequiredService<ILoggerFactory>(),
        sp.GetRequiredService<ILogger<GlobalLeaderboardPersistence>>(),
        sp.GetRequiredService<NpgsqlDataSource>(),
        sp.GetRequiredService<IOptions<FeatureOptions>>(),
        sp.GetRequiredService<
            FSTService.Api.PublishedScopeSourceReadinessService>());
});

builder.Services.AddSingleton<BackfillQueue>();
builder.Services.AddSingleton<AccountNameRefreshService>();
builder.Services.AddSingleton<ScoreBackfiller>();
builder.Services.AddSingleton<BatchResultProcessor>();
builder.Services.AddSingleton<SongProcessingMachine>();
builder.Services.AddSingleton<CyclicalSongMachine>();
builder.Services.AddSingleton<SharedDopPool>(sp =>
{
    var opts = sp.GetRequiredService<IOptions<ScraperOptions>>().Value;
    var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("SharedDopPool");
    int dop = opts.DegreeOfParallelism;
    int initialDop = Math.Clamp(opts.InitialDop, 4, dop);
    return new SharedDopPool(initialDop, minDop: Math.Min(initialDop, dop), maxDop: dop,
        opts.LowPriorityPercent, log, opts.MaxRequestsPerSecond,
        trafficCoordinator: sp.GetRequiredService<EpicTrafficCoordinator>());
});
builder.Services.AddSingleton<FirstSeenSeasonCalculator>();
builder.Services.AddSingleton<FSTService.Api.NotificationService>();
builder.Services.AddSingleton<FSTService.Scraping.UserSyncProgressTracker>();
builder.Services.AddSingleton(sp =>
    new FSTService.Api.SongsCacheService(
        () => sp
            .GetRequiredService<FSTService.Api.PublicationReadContextService>()
            .GetPointers()
            .CurrentPublicationId));
builder.Services.AddSingleton<FSTService.Api.ShopCacheService>();
builder.Services.AddSingleton<ArtworkSyncStore>();
builder.Services.AddSingleton<ArtworkSyncDomainHandler>();
builder.Services.AddSingleton<SongsSyncStore>();
builder.Services.AddSingleton<SongsSyncDomainHandler>();
builder.Services.AddSingleton<ShopSyncStore>();
builder.Services.AddSingleton<ShopSyncDomainHandler>();
builder.Services.AddSingleton<OfflineSyncManifestCache>();
builder.Services.AddSingleton<OfflineSyncRepository>();
builder.Services.AddSingleton<OfflineSubjectReadStore>();
builder.Services.AddSingleton<OfflineSubjectWatermarkReader>();
builder.Services.AddSingleton<IOfflineSubjectWatermarkReader>(sp=>sp.GetRequiredService<OfflineSubjectWatermarkReader>());
builder.Services.AddSingleton<IOfflineBlobReferenceSource, OfflineSubjectBlobReferences>();
builder.Services.AddSingleton<OfflineSubjectDeferralTracker>();
builder.Services.AddSingleton(sp => new OfflineSubjectReconciler(
    sp.GetRequiredService<NpgsqlDataSource>(), sp.GetRequiredService<IMetaDatabase>(),
    sp.GetRequiredService<OfflineSubjectDeferralTracker>(), sp.GetRequiredService<BackgroundWorkCoordinator>(),
    sp.GetRequiredService<IOptions<OfflineSubjectSyncOptions>>(), sp.GetRequiredService<ILogger<OfflineSubjectReconciler>>(),
    startup: sp.GetRequiredService<StartupInitializer>()));
builder.Services.AddSingleton(sp => new OfflineSubjectSyncWorker(
    sp.GetRequiredService<NpgsqlDataSource>(), sp.GetRequiredService<OfflineSubjectArtifactBuilder>(),
    sp.GetRequiredService<IOfflineShardBlobStore>(), sp.GetRequiredService<IMetaDatabase>(),
    sp.GetRequiredService<OfflineSubjectDeferralTracker>(), sp.GetRequiredService<BackgroundWorkCoordinator>(), sp.GetRequiredService<IOptions<OfflineSubjectSyncOptions>>(),
    sp.GetRequiredService<ILogger<OfflineSubjectSyncWorker>>(), unpooled: sp.GetRequiredService<PostgresUnpooledConnectionFactory>(),
    startup: sp.GetRequiredService<StartupInitializer>()));
builder.Services.AddSingleton<OfflineSubjectArtifactBuilder>();
builder.Services.AddSingleton<IOfflineBlobReferenceSource, OfflineGlobalBlobReferenceSource>();
builder.Services.AddSingleton<IOfflineShardBlobStore>(sp => new FileOfflineShardBlobStore(
    sp.GetRequiredService<IOptions<ScraperOptions>>(), sp.GetRequiredService<NpgsqlDataSource>(),
    sp.GetRequiredService<ILogger<FileOfflineShardBlobStore>>(),
    OfflineSyncRole.CanWrite(hostedWorkerMode,rolloutReadOnlyStartupRequested) ? OfflineShardBlobStoreMode.Writer : OfflineShardBlobStoreMode.ReadOnly,
    sp.GetRequiredService<PostgresUnpooledConnectionFactory>()));
builder.Services.AddSingleton(sp => new OfflineBlobGcWorker(
    sp.GetRequiredService<OfflineSyncRepository>(), sp.GetRequiredService<IOfflineShardBlobStore>(),
    sp.GetServices<IOfflineBlobReferenceSource>(), sp.GetRequiredService<BackgroundWorkCoordinator>(),
    sp.GetRequiredService<IOptions<OfflineSyncOptions>>(), sp.GetRequiredService<ILogger<OfflineBlobGcWorker>>(),
    startup: sp.GetRequiredService<StartupInitializer>()));
builder.Services.AddSingleton<OfflineSyncManifestCacheRefresher>();
if (configuredOfflineSyncOptions.Enabled)
{
    if (!AppVersion.TryParse(configuredOfflineSyncOptions.MinAppVersion, out var offlineMinimum)) throw new InvalidOperationException("Invalid Sync:Offline:MinAppVersion.");
    builder.Services.AddSingleton<OfflineMetaSyncDomainHandler>();
    builder.Services.AddSingleton<OfflineDirSyncDomainHandler>();
    builder.Services.AddSingleton<OfflineBoardsSyncDomainHandler>();
    builder.Services.AddSingleton<OfflineBandboardsSyncDomainHandler>();
    builder.Services.AddSingleton<OfflineRankingsSyncDomainHandler>();
    builder.Services.AddSingleton<OfflineProfilesSyncDomainHandler>();
    foreach (var (domain,type,version) in new (string,Type,int)[] {
        (OfflineMetaSyncDomainHandler.DomainId,typeof(OfflineMetaSyncDomainHandler),OfflineMetaSyncDomainHandler.SchemaVersion),(OfflineDirSyncDomainHandler.DomainId,typeof(OfflineDirSyncDomainHandler),OfflineDirSyncDomainHandler.SchemaVersion),
        (OfflineBoardsSyncDomainHandler.DomainId,typeof(OfflineBoardsSyncDomainHandler),OfflineBoardsSyncDomainHandler.SchemaVersion),(OfflineBandboardsSyncDomainHandler.DomainId,typeof(OfflineBandboardsSyncDomainHandler),OfflineBandboardsSyncDomainHandler.SchemaVersion),
        (OfflineRankingsSyncDomainHandler.DomainId,typeof(OfflineRankingsSyncDomainHandler),OfflineRankingsSyncDomainHandler.SchemaVersion),(OfflineProfilesSyncDomainHandler.DomainId,typeof(OfflineProfilesSyncDomainHandler),OfflineProfilesSyncDomainHandler.SchemaVersion) })
        builder.Services.AddSingleton(new SyncDomainRegistration(domain,version,offlineMinimum,null,type,DefaultIncluded:false));
}
if (OfflineSyncRole.RunsWorker(hostedWorkerMode,rolloutReadOnlyStartupRequested,configuredOfflineSyncOptions.Enabled)
    || buildOfflineSyncOnlyRequested)
{
    builder.Services.AddSingleton(sp => new OfflineSyncSourceFactory(
        sp.GetRequiredService<NpgsqlDataSource>(),
        sp.GetRequiredService<ILoggerFactory>(),
        sp.GetRequiredService<IOptions<ScraperOptions>>(),
        sp.GetRequiredService<IOptions<FeatureOptions>>(),
        sp.GetRequiredService<IOptions<BandRankHistoryOptions>>(),
        sp.GetRequiredService<IOptions<PublicationCommitOptions>>(),
        RuntimePostgresConnection(sp)));
    builder.Services.AddSingleton<OfflineGlobalSyncBuilder>();
    builder.Services.AddSingleton<OfflineGlobalSyncWorker>();
    builder.Services.AddSingleton<IOfflineGlobalSyncTrigger>(sp=>sp.GetRequiredService<OfflineGlobalSyncWorker>());
}
else builder.Services.AddSingleton<IOfflineGlobalSyncTrigger,NullOfflineGlobalSyncTrigger>();
builder.Services.AddSingleton<SyncHintHub>();
builder.Services.AddSingleton<SyncHintPublisherService>();
builder.Services.AddSingleton<ISyncHintPublisher>(
    services => services
        .GetRequiredService<SyncHintPublisherService>());
if (!AppVersion.TryParse(
        "0.1.0",
        out var artworkSyncMinimumAppVersion))
{
    throw new InvalidOperationException(
        "The built-in artwork sync minimum app version is invalid.");
}

builder.Services.AddSingleton(
    new SyncDomainRegistration(
        ArtworkSyncDomainHandler.DomainId,
        ArtworkSyncDomainHandler.SchemaVersion,
        artworkSyncMinimumAppVersion,
        null,
        typeof(ArtworkSyncDomainHandler),
        DefaultIncluded: true));
if (!AppVersion.TryParse(
        configuredSongsSyncOptions.MinAppVersion,
        out var songsSyncMinimumAppVersion))
{
    throw new InvalidOperationException(
        "The configured songs sync minimum app version is invalid.");
}
builder.Services.AddSingleton(
    new SyncDomainRegistration(
        SongsSyncDomainHandler.DomainId,
        SongsSyncDomainHandler.SchemaVersion,
        songsSyncMinimumAppVersion,
        null,
        typeof(SongsSyncDomainHandler),
        DefaultIncluded: false));
if (!AppVersion.TryParse(
        configuredShopSyncOptions.MinAppVersion,
        out var shopSyncMinimumAppVersion))
{
    throw new InvalidOperationException(
        "The configured shop sync minimum app version is invalid.");
}
builder.Services.AddSingleton(
    new SyncDomainRegistration(
        ShopSyncDomainHandler.DomainId,
        ShopSyncDomainHandler.SchemaVersion,
        shopSyncMinimumAppVersion,
        null,
        typeof(ShopSyncDomainHandler),
        DefaultIncluded: false));
builder.Services.AddSingleton<SyncDomainRegistry>();
var hostsArtworkSyncMirror =
    hostedServicePlan.RegisterArtworkSyncMirror
    && configuredArtworkSyncOptions.Enabled
    && !strictOneShotWithoutHostedServices;
if (hostsArtworkSyncMirror)
{
    builder.Services.AddSingleton<ArtworkSyncMirrorService>();
    builder.Services.AddSingleton<IArtworkSyncMirrorTrigger>(
        services =>
            services.GetRequiredService<ArtworkSyncMirrorService>());
}
else
{
    builder.Services
        .TryAddSingleton<IArtworkSyncMirrorTrigger,
            NullArtworkSyncMirrorTrigger>();
}
var hostsSongsSyncProjection =
    hostedWorkerMode is HostedWorkerMode.ApiOnly
        or HostedWorkerMode.FrontendOnly
    && configuredSongsSyncOptions.Enabled
    && !strictOneShotWithoutHostedServices;
if (hostsSongsSyncProjection)
{
    builder.Services.AddSingleton<SongsSyncProjectionService>();
    builder.Services.AddSingleton<ISongsSyncTrigger>(
        services => services
            .GetRequiredService<SongsSyncProjectionService>());
}
else
{
    builder.Services.TryAddSingleton<
        ISongsSyncTrigger,
        NullSongsSyncTrigger>();
}
var hostsShopSyncProjection =
    hostedWorkerMode is HostedWorkerMode.ApiOnly
        or HostedWorkerMode.FrontendOnly
    && configuredShopSyncOptions.Enabled
    && !strictOneShotWithoutHostedServices;
if (hostsShopSyncProjection)
{
    builder.Services.AddSingleton<ShopSyncProjectionService>();
    builder.Services.AddSingleton<IShopSyncTrigger>(
        services => services
            .GetRequiredService<ShopSyncProjectionService>());
}
else
{
    builder.Services.TryAddSingleton<
        IShopSyncTrigger,
        NullShopSyncTrigger>();
}
builder.Services.AddSingleton<
    FSTService.Api.PublicationRecoveryCoordinator>();
builder.Services.AddSingleton<
    FSTService.Api.IPublicationRecoveryCoordinator>(
    sp => sp.GetRequiredService<
        FSTService.Api.PublicationRecoveryCoordinator>());
builder.Services.AddSingleton<FSTService.Api.PublicReadGateService>();
builder.Services.AddSingleton(sp =>
    new FSTService.Api.PublicationReadLockDataSource(
        RuntimePostgresConnection(sp)));
builder.Services.AddSingleton<FSTService.Api.PublicationReadContextService>(sp =>
    new FSTService.Api.PublicationReadContextService(
        sp.GetRequiredService<IMetaDatabase>(),
        sp.GetRequiredService<FSTService.Api.PublicationReadLockDataSource>(),
        sp.GetRequiredService<IOptions<FeatureOptions>>(),
        sp.GetRequiredService<IOptions<PublicationCommitOptions>>(),
        sp.GetRequiredService<
            FSTService.Api.PublishedScopeSourceReadinessService>()));
builder.Services.AddSingleton<FSTService.Api.PublicApiCacheTelemetry>();
builder.Services.AddSingleton(sp =>
    new FSTService.Api.PublicationApiResponseCacheService(
        sp.GetRequiredService<IMetaDatabase>(),
        sp.GetRequiredService<
            FSTService.Api.PublicReadGateService>(),
        () => sp.GetRequiredService<
                FSTService.Api.PublicationReadContextService>()
            .GetPointers()
            .CurrentPublicationId,
        sp.GetRequiredService<ILogger<
            FSTService.Api.PublicationApiResponseCacheService>>()));
builder.Services.AddSingleton<FSTService.Api.RolloutReadOnlyViolationMonitor>();
builder.Services.AddKeyedSingleton<FSTService.Api.ResponseCacheService>("PlayerCache",
    (sp, _) => new FSTService.Api.ResponseCacheService(TimeSpan.FromMinutes(2),
        sp.GetRequiredService<FSTService.Api.PublicReadGateService>(),
        publicationIdProvider: () => sp
            .GetRequiredService<FSTService.Api.PublicationReadContextService>()
            .GetPointers()
            .CurrentPublicationId));
builder.Services.AddKeyedSingleton<FSTService.Api.ResponseCacheService>("LeaderboardAllCache",
    (sp, _) => new FSTService.Api.ResponseCacheService(TimeSpan.FromMinutes(5),
        sp.GetRequiredService<FSTService.Api.PublicReadGateService>(),
        publicationIdProvider: () => sp
            .GetRequiredService<FSTService.Api.PublicationReadContextService>()
            .GetPointers()
            .CurrentPublicationId));
builder.Services.AddKeyedSingleton<FSTService.Api.ResponseCacheService>("NeighborhoodCache",
    (sp, _) => new FSTService.Api.ResponseCacheService(TimeSpan.FromMinutes(2),
        sp.GetRequiredService<FSTService.Api.PublicReadGateService>(),
        publicationIdProvider: () => sp
            .GetRequiredService<FSTService.Api.PublicationReadContextService>()
            .GetPointers()
            .CurrentPublicationId));
builder.Services.AddKeyedSingleton<FSTService.Api.ResponseCacheService>("RivalsCache",
    (sp, _) => new FSTService.Api.ResponseCacheService(TimeSpan.FromMinutes(5),
        sp.GetRequiredService<FSTService.Api.PublicReadGateService>(),
        publicationIdProvider: () => sp
            .GetRequiredService<FSTService.Api.PublicationReadContextService>()
            .GetPointers()
            .CurrentPublicationId));
builder.Services.AddSingleton<RivalsCalculator>();
builder.Services.AddSingleton<RivalsOrchestrator>();
builder.Services.AddSingleton<LeaderboardRivalsCalculator>();
builder.Services.AddKeyedSingleton<FSTService.Api.ResponseCacheService>("LeaderboardRivalsCache",
    (sp, _) => new FSTService.Api.ResponseCacheService(TimeSpan.FromMinutes(5),
        sp.GetRequiredService<FSTService.Api.PublicReadGateService>(),
        requireCachedReadsWhenFrozen: true,
        publicationIdProvider: () => sp
            .GetRequiredService<FSTService.Api.PublicationReadContextService>()
            .GetPointers()
            .CurrentPublicationId));
builder.Services.AddSingleton<ScrapeLifecycleNotifier>();
builder.Services.AddSingleton<BackgroundWorkCoordinator>();
builder.Services.AddSingleton<RankingsCalculator>();
builder.Services.AddSingleton<BandRankingRepairService>();
builder.Services.AddSingleton<MaxScoreMaintenanceDerivedStateService>(sp =>
    new MaxScoreMaintenanceDerivedStateService(
        sp.GetRequiredService<GlobalLeaderboardPersistence>(),
        sp.GetRequiredService<IPathDataStore>(),
        new RankingsCalculator(
            sp.GetRequiredService<GlobalLeaderboardPersistence>(),
            sp.GetRequiredService<IMetaDatabase>(),
            sp.GetRequiredService<IPathDataStore>(),
            sp.GetRequiredService<ScrapeProgressTracker>(),
            sp.GetRequiredService<ILogger<RankingsCalculator>>(),
            sp.GetRequiredService<IOptions<BandRankHistoryOptions>>(),
            sp.GetRequiredService<
                IOptions<BandTeamRankingRebuildOptions>>(),
            sp.GetRequiredService<IOptions<ScraperOptions>>(),
            workerStatus: null),
        sp.GetRequiredService<BandRankingRepairService>(),
        sp.GetRequiredService<BandCurrentProjectionBuilder>(),
        sp.GetRequiredService<LeaderboardRivalsCalculator>(),
        sp.GetRequiredService<NpgsqlDataSource>(),
        sp.GetRequiredService<IOptions<ScraperOptions>>(),
        sp.GetRequiredService<
            ILogger<MaxScoreMaintenanceDerivedStateService>>()));
builder.Services.AddSingleton<ScrapeOrchestrator>();
builder.Services.AddSingleton<PostScrapeOrchestrator>();
builder.Services.AddSingleton<BandScrapePhase>();
builder.Services.AddSingleton<BandLeaderboardPersistence>();
builder.Services.AddSingleton<IRegisteredPlayerBandDiscoveryStrategy, DirectRegisteredPlayerBandDiscoveryStrategy>();
builder.Services.AddSingleton<RegisteredPlayerBandDiscoveryOrchestrator>(sp =>
{
    var scraper = sp.GetRequiredService<ILeaderboardQuerier>();
    var executor = (scraper as GlobalLeaderboardScraper)?.Executor;
    return new RegisteredPlayerBandDiscoveryOrchestrator(
        sp.GetRequiredService<IMetaDatabase>(),
        sp.GetRequiredService<BandLeaderboardPersistence>(),
        sp.GetRequiredService<IRegisteredPlayerBandDiscoveryStrategy>(),
        sp.GetRequiredService<ScrapeProgressTracker>(),
        sp.GetRequiredService<IOptions<ScraperOptions>>(),
        sp.GetRequiredService<ILogger<RegisteredPlayerBandDiscoveryOrchestrator>>(),
        sp.GetRequiredService<
            RegistrationMutationCoordinator>(),
        executor);
});
builder.Services.AddSingleton<IRegisteredBandLookupStrategy, DirectRegisteredBandLookupStrategy>();
builder.Services.AddSingleton<RegisteredBandProcessingOrchestrator>(sp =>
{
    var scraper = sp.GetRequiredService<ILeaderboardQuerier>();
    var executor = (scraper as GlobalLeaderboardScraper)?.Executor;
    return new RegisteredBandProcessingOrchestrator(
        sp.GetRequiredService<IMetaDatabase>(),
        sp.GetRequiredService<BandLeaderboardPersistence>(),
        sp.GetRequiredService<IRegisteredBandLookupStrategy>(),
        sp.GetRequiredService<ScrapeProgressTracker>(),
        sp.GetRequiredService<IOptions<ScraperOptions>>(),
        sp.GetRequiredService<ILogger<RegisteredBandProcessingOrchestrator>>(),
        sp.GetRequiredService<
            RegistrationMutationCoordinator>(),
        executor);
});
builder.Services.AddSingleton<BandSearchProjectionBuilder>();
builder.Services.AddSingleton<SoloCurrentProjectionBuilder>();
builder.Services.AddSingleton<BandCurrentProjectionBuilder>();
builder.Services.AddSingleton<PostScrapeBandExtractor>();
builder.Services.AddSingleton<RegistrationMutationCoordinator>();
builder.Services.AddSingleton<BackfillOrchestrator>();
builder.Services.AddSingleton<ScrapeTimePrecomputer>(sp =>
{
    var jsonOpts = sp.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>()
        .Value.SerializerOptions;
    return new ScrapeTimePrecomputer(
        sp.GetRequiredService<GlobalLeaderboardPersistence>(),
        sp.GetRequiredService<IMetaDatabase>(),
        sp.GetRequiredService<IPathDataStore>(),
        sp.GetRequiredService<ScrapeProgressTracker>(),
        sp.GetRequiredService<ILogger<ScrapeTimePrecomputer>>(),
        sp.GetRequiredService<ILoggerFactory>(),
        jsonOpts,
        sp.GetRequiredService<IOptions<FeatureOptions>>().Value,
        sp.GetRequiredService<IOptions<ScraperOptions>>().Value,
        sp.GetRequiredService<LeaderboardRivalsCalculator>(),
        sp.GetRequiredService<SoloCurrentProjectionBuilder>(),
        sp.GetRequiredService<FestivalService>());
});

builder.Services.AddHttpClient<ItemShopService>()
    .ConfigureHttpClient(c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All,
    });
builder.Services.AddSingleton<ItemShopService>(sp =>
    sp.GetRequiredService<IHttpClientFactory>()
      .CreateClient(nameof(ItemShopService))
      is var http
        ? new ItemShopService(
            http,
            sp.GetRequiredService<FestivalService>(),
            sp.GetRequiredService<IMetaDatabase>(),
            sp.GetRequiredService<ImprovementNotificationService>(),
            sp.GetRequiredService<ILogger<ItemShopService>>())
        : throw new InvalidOperationException());


builder.Services.AddHttpClient(nameof(HistoryReconstructor))
    .ConfigureHttpClient(c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(sp => CreateEpicLeaderboardHandler(sp, maxConnectionsPerServer: 32))
    .AddTypedClient((http, sp) => new HistoryReconstructor(
        sp.GetRequiredService<ILeaderboardQuerier>(),
        sp.GetRequiredService<GlobalLeaderboardPersistence>(),
        http,
        sp.GetRequiredService<ScrapeProgressTracker>(),
        sp.GetRequiredService<UserSyncProgressTracker>(),
        sp.GetRequiredService<ILogger<HistoryReconstructor>>(),
        sp.GetRequiredService<IProxyHealthReporter>()));

// ─── In-app feedback (GitHub issues) ────────────────────────

builder.Services.AddHttpClient(FSTService.Feedback.GitHubFeedbackIssueClient.HttpClientName)
    .ConfigureHttpClient(c => c.Timeout = TimeSpan.FromMinutes(5));
builder.Services.AddSingleton<FSTService.Feedback.IFeedbackIssueClient, FSTService.Feedback.GitHubFeedbackIssueClient>();
builder.Services.AddSingleton<FSTService.Feedback.IFeedbackMediaProcessor, FSTService.Feedback.FfmpegFeedbackMediaProcessor>();
builder.Services.AddSingleton<FSTService.Feedback.FeedbackSubmissionService>();

// ─── Path Generation ────────────────────────────────────────

builder.Services.AddHttpClient("PathGeneration")
    .ConfigureHttpClient(c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        MaxConnectionsPerServer = 8,
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AutomaticDecompression = System.Net.DecompressionMethods.All,
    });
builder.Services.AddSingleton<IPathGenerationAdmissionLeaseProvider>(sp =>
    new PostgresPathGenerationAdmissionLeaseProvider(
        RuntimePostgresConnection(sp),
        sp.GetRequiredService<
            ILogger<PostgresPathGenerationAdmissionLeaseProvider>>()));
builder.Services.AddSingleton<PathGenerationCoordinator>(sp =>
    new PathGenerationCoordinator(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("PathGeneration"),
        sp.GetRequiredService<IPathDataStore>(),
        sp.GetRequiredService<SongsCacheService>(),
        sp.GetRequiredService<IOptions<ScraperOptions>>(),
        sp.GetRequiredService<ScrapeProgressTracker>(),
        sp.GetRequiredService<ILogger<PathGenerationCoordinator>>(),
        sp.GetRequiredService<IPathGenerationAdmissionLeaseProvider>(),
        sp.GetRequiredService<IMetaDatabase>()
            .IsPathArtifactGenerationReferenced,
        () => sp.GetRequiredService<SongsCacheService>().Prime(
            sp.GetRequiredService<FestivalService>(),
            sp.GetRequiredService<IPathDataStore>(),
            sp.GetRequiredService<IMetaDatabase>(),
            sp.GetRequiredService<GlobalLeaderboardPersistence>(),
            sp.GetRequiredService<ScrapeTimePrecomputer>(),
            sp.GetRequiredService<
                IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>()
                .Value.SerializerOptions)));
builder.Services.AddSingleton<IAutomaticPathGenerationRunner>(
    sp => sp.GetRequiredService<PathGenerationCoordinator>());
if (hostedServicePlan.RegisterAutomaticPathGeneration)
{
    builder.Services.AddSingleton<AutomaticPathGenerationWorker>();
    builder.Services.AddSingleton<IAutomaticPathGenerationTrigger>(
        sp => sp.GetRequiredService<AutomaticPathGenerationWorker>());
}
builder.Services.AddSingleton<PathArtifactResolver>();
builder.Services.AddSingleton<ScrapePassPathIngestion>();

// Core FestivalService — song catalog sync. Shared with API for /api/songs.
builder.Services.AddSingleton<FestivalService>(sp =>
{
    var persistence = new FSTService.Persistence.FestivalPersistence(
        sp.GetRequiredService<NpgsqlDataSource>());

    var service = new FestivalService(persistence);
    var log = sp.GetRequiredService<ILogger<FestivalService>>();
    service.Log += msg => log.LogInformation("[Core] {Message}", msg);
    return service;
});

// ─── API authentication (API key for protected endpoints) ───

builder.Services
    .AddAuthentication("ApiKey")
    .AddScheme<ApiKeyAuthOptions, ApiKeyAuthHandler>("ApiKey", opts =>
    {
        opts.ApiKey = apiSettings.ApiKey;
    });
builder.Services.AddAuthorization();

// ─── Rate limiting ──────────────────────────────────────────

var isTesting = builder.Environment.IsEnvironment("Testing");

builder.Services.AddRateLimiter(opts =>
{
    opts.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    opts.OnRejected = async (context, _) =>
    {
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            context.HttpContext.Response.Headers.RetryAfter =
                ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
        }
        else
        {
            // Default to 1 second for per-second windows
            context.HttpContext.Response.Headers.RetryAfter = "1";
        }
        await Task.CompletedTask;
    };

    static string GetClientIp(HttpContext ctx)
        => ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    static RateLimitPartition<string> CreateFixedWindowPolicy(HttpContext context, bool noLimit)
        => noLimit
            ? RateLimitPartition.GetNoLimiter("test")
            : RateLimitPartition.GetFixedWindowLimiter(GetClientIp(context), _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 100,
                Window = TimeSpan.FromSeconds(1),
                QueueLimit = 0,
            });

    opts.AddPolicy("public", context => CreateFixedWindowPolicy(context, isTesting));
    opts.AddPolicy("auth", context => CreateFixedWindowPolicy(context, isTesting));
    opts.AddPolicy("protected", context => CreateFixedWindowPolicy(context, isTesting));
    opts.AddPolicy(ApiEndpoints.FeedbackRateLimitPolicy, context =>
    {
        if (isTesting)
            return RateLimitPartition.GetNoLimiter("test");
        var feedback = context.RequestServices.GetRequiredService<IOptions<FeedbackOptions>>().Value;
        return RateLimitPartition.GetFixedWindowLimiter(GetClientIp(context), _ => ApiEndpoints.CreateFeedbackLimiterOptions(feedback));
    });

    opts.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        CreateFixedWindowPolicy(context, isTesting));
});

// ─── CORS ───────────────────────────────────────────────────

builder.Services.AddCors(opts =>
{
    opts.AddDefaultPolicy(policy =>
    {
        policy.WithOrigins(apiSettings.AllowedOrigins)
              .AllowAnyHeader()
              .AllowAnyMethod();
    });
});

// ─── Background worker ─────────────────────────────────────

// StartupInitializer must run before ScraperWorker (hosted services start in registration order)
builder.Services.AddSingleton<StartupInitializer>();
if (strictOneShotWithoutHostedServices)
{
    builder.Services.AddHealthChecks();
}
else
{
    builder.Services.AddHostedService(
        sp => sp.GetRequiredService<StartupInitializer>());
    if (hostedServicePlan.RegisterStalenessMonitor)
    {
        builder.Services.AddPublicationStartupGatedHostedService<
            FSTService.Persistence.ImprovementNotificationStalenessMonitor>();
    }
    if (hostedServicePlan.RegisterPublicationChangeMonitor)
    {
        builder.Services.AddPublicationStartupGatedHostedService<
            FSTService.Api.PublicationChangeMonitorService>();
    }
    if (!rolloutReadOnlyStartupRequested)
    {
        builder.Services.AddPublicationStartupGatedHostedService<
            SyncHintPublisherService>();
    }
    if (OfflineSyncRole.RunsRefresher(hostedWorkerMode,rolloutReadOnlyStartupRequested,configuredOfflineSyncOptions.Enabled))
        builder.Services.AddPublicationStartupGatedHostedService<OfflineSyncManifestCacheRefresher>();
    builder.Services.AddHealthChecks()
        .AddCheck<StartupInitializer>("database", tags: ["ready"]);
    if (hostedServicePlan.RegisterFullWorkerServices)
    {
        builder.Services.AddPublicationStartupGatedHostedService<OfflineSubjectReconciler>();
        builder.Services.AddPublicationStartupGatedHostedService<OfflineSubjectSyncWorker>();
        OfflineSyncRole.RegisterBlobGc(builder.Services,hostedWorkerMode,rolloutReadOnlyStartupRequested);
        builder.Services.AddPublicationStartupGatedHostedService<DurablePhaseProgressBridgeService>();
        builder.Services.AddPublicationStartupGatedHostedService<WorkerStatusHeartbeatService>();
        builder.Services.AddPublicationStartupGatedHostedService<ScraperWorker>();
        if (OfflineSyncRole.RunsWorker(hostedWorkerMode,rolloutReadOnlyStartupRequested,configuredOfflineSyncOptions.Enabled))
            builder.Services.AddPublicationStartupGatedHostedService<OfflineGlobalSyncWorker>();
        if (hostedServicePlan.RegisterRegistrationBackfill)
        {
            builder.Services.AddPublicationStartupGatedHostedService<RegistrationBackfillWorker>();
        }
        builder.Services.AddPublicationStartupGatedHostedService<BandRankHistoryWorker>();
    }
    else
    {
        if (hostedServicePlan.RegisterAutomaticPathGeneration)
        {
            builder.Services.AddPublicationStartupGatedHostedService<
                AutomaticPathGenerationWorker>();
        }
        if (hostedServicePlan.RegisterSongCatalogRefresh)
        {
            builder.Services.AddPublicationStartupGatedHostedService<SongCatalogRefreshWorker>();
        }
        if (hostsArtworkSyncMirror)
        {
            builder.Services.AddPublicationStartupGatedHostedService<ArtworkSyncMirrorService>();
        }
        if (hostsSongsSyncProjection)
        {
            builder.Services.AddPublicationStartupGatedHostedService<
                SongsSyncProjectionService>();
        }
        if (hostsShopSyncProjection)
        {
            builder.Services.AddPublicationStartupGatedHostedService<
                ShopSyncProjectionService>();
        }
        if (hostedServicePlan.RegisterRegistrationBackfill)
        {
            builder.Services.AddPublicationStartupGatedHostedService<RegistrationBackfillWorker>();
        }
    }
}

// ─── Build and configure pipeline ───────────────────────────

var app = builder.Build();

// Finish publication startup selection and release its fence before pipeline construction.
_ = app.Services.GetRequiredService<NpgsqlDataSource>();
_ = app.Services.GetRequiredService<SyncDomainRegistry>();
_ = app.Services.GetRequiredService<FSTService.Api.ApiClientVersionPolicy>();

if (soloFamilyRankingBackfillCommand is not null)
{
    app.Logger.LogInformation(
        "Solo-family ranking backfill one-shot mode enabled; no hosted services were registered and schema initialization will not run.");
}
else if (leaderboardRivalsRecomputeCommand is not null)
{
    app.Logger.LogInformation(
        "Leaderboard-rivals recompute one-shot mode enabled; no hosted services were registered.");
}
else if (maxScoreMaintenanceCommand is not null)
{
    app.Logger.LogInformation(
        "Max-score maintenance one-shot mode enabled; no hosted services were registered and schema initialization will not run.");
}
else if (frozenAcquisitionAbandonmentCommand is not null)
{
    app.Logger.LogInformation(
        "Frozen-acquisition abandonment one-shot mode enabled; no hosted services or schema initialization.");
}
else if (acquisitionRecoveryCommandRequested)
{
    app.Logger.LogInformation(
        "Interrupted-acquisition normalization one-shot mode enabled; no hosted services were registered and schema initialization will not run.");
}
else if (activeScrapeFailureIsolationCommand is not null)
{
    app.Logger.LogInformation(
        "Active-scrape failure isolation one-shot mode enabled; no hosted services were registered and schema initialization will not run.");
}
else if (rolloutReadOnlyStartupRequested)
{
    app.Logger.LogWarning(
        "Rollout read-only startup mode enabled; only persisted state loading and HTTP serving are active.");
}
else if (hostedWorkerMode == HostedWorkerMode.ApiOnly)
{
    app.Logger.LogInformation("API-only mode enabled; scraper hosted services were not registered. Startup admission controls song catalog refresh.");
}
else if (hostedWorkerMode == HostedWorkerMode.FrontendOnly)
{
    app.Logger.LogInformation("API frontend mode enabled; scraper and mutation background hosted services were not registered. Startup admission controls song catalog refresh.");
}
else if (hostedWorkerMode == HostedWorkerMode.RegistrationSyncWorker)
{
    app.Logger.LogInformation("Registration sync worker mode enabled; scheduled scrape and band rank-history workers were not registered. Startup admission controls catalog refresh and registration sync.");
}

if (initializeSchemaOnlyRequested)
{
    var schemaLog = app.Services.GetRequiredService<ILoggerFactory>()
        .CreateLogger("SchemaInitialization");
    schemaLog.LogInformation(
        "--initialize-schema-only: applying idempotent database schema...");
    try
    {
        await FSTService.Persistence.DatabaseInitializer.EnsureSchemaAsync(
            app.Services.GetRequiredService<NpgsqlDataSource>());
    }
    catch (PublicationPathArtifactInitializationException exception)
    {
        schemaLog.LogError("{InitializationFailure}", exception.Message);
        Console.Error.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
        {
            outcome = "refused",
            code = "path_artifact_initialization_rejected",
            failures = exception.Failures,
        }));
        Environment.ExitCode = 2;
        return;
    }
    schemaLog.LogInformation(
        "--initialize-schema-only: database schema is current. Exiting.");
    return;
}

if (buildOfflineSyncOnlyRequested)
{
    var offlineLog = app.Services.GetRequiredService<ILoggerFactory>()
        .CreateLogger("OfflineSyncBuild");
    var pgDs = app.Services.GetRequiredService<NpgsqlDataSource>();
    await using (var checkConn = await pgDs.OpenConnectionAsync())
    await using (var checkCmd = new NpgsqlCommand(
        "SELECT to_regclass('public.sync_offline_state') IS NOT NULL AND to_regclass('public.sync_offline_subject_queue') IS NOT NULL",
        checkConn))
    {
        if (await checkCmd.ExecuteScalarAsync() is not true)
        {
            throw new InvalidOperationException(
                "Offline sync build requires current release schema. Run --initialize-schema-only first.");
        }
    }

    var persistence = app.Services.GetRequiredService<GlobalLeaderboardPersistence>();
    persistence.InitializeReadOnly();
    var metaDb = app.Services.GetRequiredService<IMetaDatabase>();
    var pointers = metaDb.GetPublicationPointerState();
    var freeze = metaDb.GetPublicReadFreezeState();
    if (!pointers.CurrentPublicationId.HasValue || freeze.IsFrozen)
    {
        throw new InvalidOperationException(
            $"Offline sync build requires a current unfrozen publication (publication={pointers.CurrentPublicationId?.ToString() ?? "null"}, frozen={freeze.IsFrozen}).");
    }

    var publicationId = pointers.CurrentPublicationId.Value;
    var startFreeze = freeze.StateUpdatedAtUtc;
    bool StillPinned(int _)
    {
        var currentPointers = metaDb.GetPublicationPointerState();
        var currentFreeze = metaDb.GetPublicReadFreezeState();
        return currentPointers.CurrentPublicationId == publicationId
            && !currentFreeze.IsFrozen
            && currentFreeze.StateUpdatedAtUtc == startFreeze;
    }

    var totalSw = System.Diagnostics.Stopwatch.StartNew();
    var globalSw = System.Diagnostics.Stopwatch.StartNew();
    offlineLog.LogInformation(
        "--build-offline-sync-only: building global offline sync domains for publication {Publication} (scrape {ScrapeId})...",
        publicationId, pointers.PublishedScrapeId);
    var globalBuilder = app.Services.GetRequiredService<OfflineGlobalSyncBuilder>();
    var globalCommitted = await globalBuilder.BuildAsync(
        publicationId,
        pointers.PublishedScrapeId,
        profilesDue: true,
        startFreeze,
        generation: 1,
        StillPinned,
        CancellationToken.None);
    globalSw.Stop();
    offlineLog.LogInformation(
        "--build-offline-sync-only: global offline sync build {Outcome} in {ElapsedMs} ms.",
        globalCommitted ? "committed" : "skipped/aborted",
        globalSw.ElapsedMilliseconds);

    var subjectsSw = System.Diagnostics.Stopwatch.StartNew();
    var reconciler = app.Services.GetRequiredService<OfflineSubjectReconciler>();
    await reconciler.ReconcileAsync(publicationId, refresh: false, CancellationToken.None);

    var subjectWorker = app.Services.GetRequiredService<OfflineSubjectSyncWorker>();
    var subjectOpts = app.Services.GetRequiredService<IOptions<OfflineSubjectSyncOptions>>().Value;
    var unpooled = app.Services.GetRequiredService<PostgresUnpooledConnectionFactory>();
    int batches = 0, claimedTotal = 0, progressedTotal = 0;
    await using (var lease = OfflineSubjectSyncWorker.CreateWorkerConnection(pgDs, unpooled))
    {
        await lease.OpenAsync();
        await using (var lockCmd = new NpgsqlCommand(OfflineSubjectSyncWorker.WorkerLockSql, lease))
        {
            if (await lockCmd.ExecuteScalarAsync() is not true)
            {
                throw new InvalidOperationException(
                    "Could not acquire offline subject worker advisory lock; another subject worker is active.");
            }
        }

        var leasePid = lease.ProcessID;
        using var semaphore = new SemaphoreSlim(OfflineSubjectSyncWorker.Concurrency(subjectOpts.MaxConcurrency));
        while (true)
        {
            if (!StillPinned(1))
            {
                offlineLog.LogWarning("--build-offline-sync-only: publication pointer moved or reads froze; stopping subject drain.");
                break;
            }

            var batch = await subjectWorker.ClaimAsync(lease, CancellationToken.None);
            if (batch.Length == 0) break;
            batches++;
            claimedTotal += batch.Length;
            var results = await Task.WhenAll(batch.Select(async item =>
            {
                await semaphore.WaitAsync();
                try { return await subjectWorker.ProcessAsync(item, CancellationToken.None, leaseBackendPid: leasePid); }
                finally { semaphore.Release(); }
            }));
            var progressed = results.Count(x => x);
            progressedTotal += progressed;
            offlineLog.LogInformation(
                "--build-offline-sync-only: subject batch {Batch} claimed={Claimed} progressed={Progressed} (total progressed={Total}).",
                batches, batch.Length, progressed, progressedTotal);
            if (progressed == 0) break;
        }
    }
    subjectsSw.Stop();
    totalSw.Stop();

    long manifestCount, blobCount, subjectReadyCount, subjectQueueRemaining;
    await using (var statConn = await pgDs.OpenConnectionAsync())
    await using (var statCmd = new NpgsqlCommand("""
        SELECT
            (SELECT count(*) FROM sync_offline_manifest WHERE publication_id = @pub),
            (SELECT count(*) FROM sync_offline_blob),
            (SELECT count(*) FROM sync_offline_subject WHERE status = 'ready' AND publication_id = @pub),
            (SELECT count(*) FROM sync_offline_subject_queue)
        """, statConn))
    {
        statCmd.Parameters.AddWithValue("pub", publicationId);
        await using var reader = await statCmd.ExecuteReaderAsync();
        await reader.ReadAsync();
        manifestCount = reader.GetInt64(0);
        blobCount = reader.GetInt64(1);
        subjectReadyCount = reader.GetInt64(2);
        subjectQueueRemaining = reader.GetInt64(3);
    }

    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
    {
        publicationId,
        publishedScrapeId = pointers.PublishedScrapeId,
        globalCommitted,
        globalElapsedMs = globalSw.ElapsedMilliseconds,
        subjectsElapsedMs = subjectsSw.ElapsedMilliseconds,
        totalElapsedMs = totalSw.ElapsedMilliseconds,
        subjectBatches = batches,
        subjectClaimed = claimedTotal,
        subjectProgressed = progressedTotal,
        activeManifests = manifestCount,
        blobs = blobCount,
        subjectsReadyForPublication = subjectReadyCount,
        subjectQueueRemaining,
    }));

    if (!globalCommitted || subjectQueueRemaining > 0)
        Environment.ExitCode = 2;
    return;
}

// Explicit one-shot score_history null-timestamp dedup maintenance.
if (scoreHistoryDedupMaintenanceCommand is not null)
{
    var maintenance = app.Services.GetRequiredService<
        FSTService.Persistence.ScoreHistoryDedupMaintenanceService>();
    object report = scoreHistoryDedupMaintenanceCommand.Execute
        ? await maintenance.ExecuteAsync(
            scoreHistoryDedupMaintenanceCommand.ExpectedDigest!,
            CancellationToken.None)
        : await maintenance.DryRunAsync(CancellationToken.None);
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(report));
    if (report is ScoreHistoryDedupDryRunReport { CanExecute: false })
        Environment.ExitCode = 2;
    return;
}

// Explicit one-shot solo family ranking rebuild. Dry run is the default.
if (soloFamilyRankingBackfillCommand is not null)
{
    var backfill = app.Services.GetRequiredService<
        SoloFamilyRankingBackfillService>();
    var report = backfill.Rebuild(
        soloFamilyRankingBackfillCommand.Execute);
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(report));
    if (report.InvalidRowCount > 0)
        Environment.ExitCode = 2;
    return;
}

if (leaderboardRivalsRecomputeCommand is not null)
{
    var recomputeDataSource = app.Services.GetRequiredService<NpgsqlDataSource>();
    var persistence = app.Services
        .GetRequiredService<GlobalLeaderboardPersistence>();
    persistence.InitializeReadOnly();
    var metaDb = app.Services.GetRequiredService<IMetaDatabase>();
    var pointers = metaDb.GetPublicationPointerState();
    var currentPublicationId = pointers.CurrentPublicationId
        ?? throw new InvalidOperationException(
            "Leaderboard-rivals recompute requires a current publication.");
    using var maintenanceLease =
        metaDb.AcquireCurrentPublicationMaintenanceLease(
            currentPublicationId);
    await using (var schemaConnection =
        await recomputeDataSource.OpenConnectionAsync())
    await using (var schemaCheck = schemaConnection.CreateCommand())
    {
        schemaCheck.CommandText =
            "SELECT to_regclass('public.leaderboard_rivals_state') IS NOT NULL";
        if (await schemaCheck.ExecuteScalarAsync() is not true)
        {
            throw new InvalidOperationException(
                "Leaderboard-rivals recompute requires current release schema. Run --initialize-schema-only first.");
        }
    }
    var freeze = metaDb.GetPublicReadFreezeState();
    if (freeze.IsFrozen || pointers.WorkingPublicationId.HasValue)
    {
        throw new InvalidOperationException(
            "Leaderboard-rivals recompute requires unfrozen reads and no working publication.");
    }

    IDisposable? projectionReadPass = null;
    if (persistence.UseSnapshotOverlayWorkerReaders)
    {
        var projection = app.Services
            .GetRequiredService<SoloCurrentProjectionBuilder>();
        await projection.EnsureSchemaAsync();
        var staleScopes = await projection.LoadStaleScopesAsync();
        if (staleScopes.Count > 0
            || await projection.HasOrphanedProjectionScopesAsync())
        {
            throw new InvalidOperationException(
                $"Leaderboard-rivals recompute requires a current solo projection; stale={staleScopes.Count}.");
        }

        projectionReadPass =
            persistence.BeginValidatedCurrentProjectionReadPass();
        persistence.SetValidatedCurrentProjectionForWorkerReaders(true);
    }
    using (projectionReadPass)
    {
        var calculator = app.Services
            .GetRequiredService<LeaderboardRivalsCalculator>();
        var calculation = calculator.ComputeForUser(
            leaderboardRivalsRecomputeCommand.AccountId,
            rankingsAuthoritative: true);
        var precomputer = app.Services
            .GetRequiredService<ScrapeTimePrecomputer>();
        var entries = new List<(string Key, byte[] Json, string ETag)>();
        precomputer.PrecomputePlayerLeaderboardRivals(
            leaderboardRivalsRecomputeCommand.AccountId,
            persistence.GetInstrumentKeys(),
            metaDb.GetDisplayNames(
                [leaderboardRivalsRecomputeCommand.AccountId]),
            allowLiveFallback: false,
            storeOverride: entries);
        metaDb.BulkSetCachedResponses(entries, currentPublicationId);

        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(
            new LeaderboardRivalsRecomputeReport(
                leaderboardRivalsRecomputeCommand.AccountId,
                calculation.RivalCount,
                calculation.SampleCount,
                entries.Count)));
    }
    return;
}

if (maxScoreMaintenanceCommand is not null)
{
    var maintenance = app.Services.GetRequiredService<
        MaxScoreMaintenanceService>();
    object report = maxScoreMaintenanceCommand.Action switch
    {
        MaxScoreMaintenanceAction.Stage =>
            await maintenance.StageAsync(
                maxScoreMaintenanceCommand.ExpectedPublishedScrapeId,
                maxScoreMaintenanceCommand.StageRequestPath,
                maxScoreMaintenanceCommand.SongIds,
                maxScoreMaintenanceCommand.ManifestOutputPath!,
                maxScoreMaintenanceCommand.ReportOutputPath,
                CancellationToken.None),
        MaxScoreMaintenanceAction.Plan =>
            await maintenance.PlanAsync(
                maxScoreMaintenanceCommand.ExpectedPublishedScrapeId,
                maxScoreMaintenanceCommand.ManifestPath!,
                maxScoreMaintenanceCommand.ExpectedManifestDigest!,
                maxScoreMaintenanceCommand.ReportOutputPath,
                CancellationToken.None),
        MaxScoreMaintenanceAction.Apply =>
            await maintenance.ApplyOrResumeAsync(
                resume: false,
                maxScoreMaintenanceCommand.ExpectedPublishedScrapeId,
                maxScoreMaintenanceCommand.ManifestPath!,
                maxScoreMaintenanceCommand.ExpectedManifestDigest!,
                maxScoreMaintenanceCommand.ExpectedPlanDigest!,
                maxScoreMaintenanceCommand.RollbackOutputPath,
                maxScoreMaintenanceCommand.ReportOutputPath,
                CancellationToken.None),
        MaxScoreMaintenanceAction.Resume =>
            await maintenance.ApplyOrResumeAsync(
                resume: true,
                maxScoreMaintenanceCommand.ExpectedPublishedScrapeId,
                maxScoreMaintenanceCommand.ManifestPath!,
                maxScoreMaintenanceCommand.ExpectedManifestDigest!,
                maxScoreMaintenanceCommand.ExpectedPlanDigest!,
                maxScoreMaintenanceCommand.RollbackOutputPath,
                maxScoreMaintenanceCommand.ReportOutputPath,
                CancellationToken.None),
        MaxScoreMaintenanceAction.Rollback =>
            await maintenance.RollbackAsync(
                maxScoreMaintenanceCommand
                    .ExpectedPublishedScrapeId,
                maxScoreMaintenanceCommand.ManifestPath!,
                maxScoreMaintenanceCommand
                    .ExpectedManifestDigest!,
                maxScoreMaintenanceCommand
                    .ExpectedPlanDigest!,
                maxScoreMaintenanceCommand.RollbackFilePath!,
                maxScoreMaintenanceCommand
                    .ExpectedRollbackDigest!,
                maxScoreMaintenanceCommand.ReportOutputPath,
                maxScoreMaintenanceCommand.RollbackDryRun,
                CancellationToken.None),
        _ => throw new ArgumentOutOfRangeException(),
    };
    Console.WriteLine(
        System.Text.Json.JsonSerializer.Serialize(
            report,
            MaxScoreMaintenanceJson.Report));
    if (report is MaxScoreMaintenanceStageReport
        {
            Succeeded: false,
        }
        or MaxScoreMaintenancePlanReport
        {
            CanApply: false,
        }
        or MaxScoreMaintenanceApplyReport
        {
            Succeeded: false,
        }
        or MaxScoreMaintenanceRollbackReport
        {
            Validated: false,
        }
        or MaxScoreMaintenanceRollbackReport
        {
            DryRun: false,
            Succeeded: false,
        })
    {
        Environment.ExitCode = 2;
    }
    return;
}

if (frozenAcquisitionAbandonmentCommand is not null)
{
    var metaDb = app.Services.GetRequiredService<FSTService.Persistence.MetaDatabase>();
    object report = frozenAcquisitionAbandonmentCommand.Identity.Execute
        ? metaDb.ExecuteFrozenAcquisitionAbandonment(frozenAcquisitionAbandonmentCommand)
        : metaDb.GetFrozenAcquisitionAbandonmentReadiness(frozenAcquisitionAbandonmentCommand);
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(report));
    if (report is FrozenAcquisitionAbandonmentReadiness { CanExecute: false }
        or FrozenAcquisitionAbandonmentExecutionResult { Succeeded: false })
        Environment.ExitCode = 2;
    return;
}

if (interruptedAcquisitionNormalizationCommand is not null)
{
    var metaDb =
        app.Services.GetRequiredService<
            FSTService.Persistence.MetaDatabase>();
    object report =
        interruptedAcquisitionNormalizationCommand.Execute
        ? metaDb.ExecuteInterruptedAcquisitionNormalization(
            interruptedAcquisitionNormalizationCommand)
        : metaDb.GetInterruptedAcquisitionNormalizationReadiness(
            interruptedAcquisitionNormalizationCommand);
    Console.WriteLine(
        System.Text.Json.JsonSerializer.Serialize(report));
    if (report is InterruptedAcquisitionNormalizationReadiness
            {
                CanExecute: false,
            }
        or InterruptedAcquisitionNormalizationExecutionResult
            {
                Succeeded: false,
            })
    {
        Environment.ExitCode = 2;
    }
    return;
}

if (activeScrapeFailureIsolationCommand is not null)
{
    var metaDb = app.Services.GetRequiredService<IMetaDatabase>();
    object report = activeScrapeFailureIsolationCommand.Execute
        ? metaDb.ExecuteActiveScrapeFailureIsolation(
            activeScrapeFailureIsolationCommand.ScrapeId,
            activeScrapeFailureIsolationCommand
                .ExpectedPublishedScrapeId,
            activeScrapeFailureIsolationCommand.FailurePhase!,
            activeScrapeFailureIsolationCommand.FailureMessage!)
        : metaDb.GetActiveScrapeFailureIsolationReadiness(
            activeScrapeFailureIsolationCommand.ScrapeId,
            activeScrapeFailureIsolationCommand
                .ExpectedPublishedScrapeId);
    Console.WriteLine(
        System.Text.Json.JsonSerializer.Serialize(report));
    if (report is ActiveScrapeFailureIsolationReadiness
            {
                CanExecute: false,
            }
        or ActiveScrapeFailureIsolationExecutionResult
            {
                Succeeded: false,
            })
    {
        Environment.ExitCode = 2;
    }
    return;
}

// One-shot precompute: --precompute
{
    var scraperOpts2 = app.Services.GetRequiredService<IOptions<ScraperOptions>>().Value;
    if (scraperOpts2.PrecomputeOnly)
    {
        var precompLog = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Precompute");
        var pgDs = app.Services.GetRequiredService<NpgsqlDataSource>();

        precompLog.LogInformation("--precompute: ensuring database schema...");
        await FSTService.Persistence.DatabaseInitializer.EnsureSchemaAsync(pgDs);

        // Minimal init: open instrument DBs + load song catalog (skip Item Shop HTTP calls)
        precompLog.LogInformation("--precompute: initializing databases...");
        var precompPersistence = app.Services.GetRequiredService<GlobalLeaderboardPersistence>();
        precompPersistence.Initialize();
        var precompFestivalService = app.Services.GetRequiredService<FestivalService>();
        await precompFestivalService.InitializeAsync();
        precompLog.LogInformation("--precompute: {SongCount} songs loaded, DBs ready.",
            precompFestivalService.Songs.Count);

        var soloProjection = app.Services.GetRequiredService<SoloCurrentProjectionBuilder>();
        await soloProjection.EnsureSchemaAsync();
        var projectionStats = soloProjection.Inspect();
        var staleScopes = await soloProjection.LoadStaleScopesAsync();
        if (!projectionStats.ProjectionExists
            || projectionStats.ScopeCount == 0
            || projectionStats.FailedScopeCount > 0
            || staleScopes.Count > 0)
        {
            throw new InvalidOperationException(
                "--precompute requires a complete, current solo projection " +
                $"(exists={projectionStats.ProjectionExists}, scopes={projectionStats.ScopeCount}, " +
                $"failed={projectionStats.FailedScopeCount}, stale={staleScopes.Count}).");
        }

        precompLog.LogInformation("--precompute: running precomputation...");
        var publishedScrape = precompPersistence.Meta
            .GetPublishedScrapeRun()
            ?? throw new InvalidOperationException(
                "--precompute requires a current published scrape.");
        var publicationCatalog = precompPersistence.Meta
            .GetPublicationSongCatalogForScrape(
                publishedScrape.Id)
            ?? throw new InvalidOperationException(
                "--precompute requires the exact catalog bound to the current published scrape.");
        var publicationSongs =
            SongCatalogSnapshotBuilder.DeserializeCatalog(
                publicationCatalog.CatalogJson)
            .ToArray();
        var precomputer = app.Services.GetRequiredService<ScrapeTimePrecomputer>();
        await precomputer.PrecomputeAllAsync(
            precompPersistence.Meta
                .ShouldShowLeaderboardEntryTotals(),
            CancellationToken.None,
            publicationCatalogSongs: publicationSongs);

        precompLog.LogInformation("--precompute: precomputed responses persisted to PostgreSQL. Exiting.");
        return;
    }
}

// One-shot published-scrape improvement notification recovery.
if (improvementNotificationRecoveryRequested)
{
    var recoveryLog = app.Services.GetRequiredService<ILoggerFactory>()
        .CreateLogger("ImprovementNotificationRecovery");
    var pgDs = app.Services.GetRequiredService<NpgsqlDataSource>();
    await FSTService.Persistence.DatabaseInitializer.EnsureSchemaAsync(pgDs);

    var execute = !args.Any(arg => arg.Equals("--notification-dry-run", StringComparison.OrdinalIgnoreCase));
    var baselineOnly = args.Any(arg => arg.Equals("--notification-baseline-only", StringComparison.OrdinalIgnoreCase));
    var refreshProjection = !args.Any(
        arg => arg.Equals("--notification-skip-projection-refresh", StringComparison.OrdinalIgnoreCase));
    var force = args.Any(arg => arg.Equals("--notification-force", StringComparison.OrdinalIgnoreCase));

    recoveryLog.LogInformation(
        "Recovering improvement notifications for published scrape {ExpectedScrapeId}; execute={Execute}, baselineOnly={BaselineOnly}, refreshProjection={RefreshProjection}.",
        improvementNotificationRecoveryPublishedScrapeId,
        execute,
        baselineOnly,
        refreshProjection);

    var recovery = app.Services.GetRequiredService<FSTService.Persistence.ImprovementNotificationRecoveryService>();
    var report = await recovery.RunPublishedScrapeAsync(
        improvementNotificationRecoveryPublishedScrapeId,
        execute,
        baselineOnly,
        refreshProjection,
        projectionScopes: null,
        force,
        source: "operator-recovery",
        CancellationToken.None);

    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(report));
    return;
}

// Security: block path traversal attempts first
app.UseMiddleware<PathTraversalGuardMiddleware>();

app.UseResponseCompression();
app.UseMiddleware<FSTService.Api.RolloutReadOnlyRequestGuardMiddleware>();

// Wire up cross-references between NotificationService and ItemShopService
var shopService = app.Services.GetRequiredService<ItemShopService>();
var notificationService = app.Services.GetRequiredService<NotificationService>();
var songsCacheService = app.Services.GetRequiredService<SongsCacheService>();
var shopCacheService = app.Services.GetRequiredService<ShopCacheService>();
var festivalService = app.Services.GetRequiredService<FortniteFestival.Core.Services.FestivalService>();
var jsonOpts = app.Services.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>()
    .Value.SerializerOptions;
shopService.SetNotificationService(notificationService);
shopService.SetShopCacheService(shopCacheService);
shopService.SetJsonSerializerOptions(jsonOpts);
shopService.SetArtworkSyncMirrorTrigger(
    app.Services.GetService<IArtworkSyncMirrorTrigger>());
notificationService.SetShopProvider(shopService);
notificationService.SetFestivalService(festivalService);
notificationService.SetSyncTracker(app.Services.GetRequiredService<UserSyncProgressTracker>());
if (hostedWorkerMode is HostedWorkerMode.ApiOnly
    or HostedWorkerMode.FrontendOnly)
{
    var pathDataStore =
        app.Services.GetRequiredService<IPathDataStore>();
    var persistence =
        app.Services.GetRequiredService<
            GlobalLeaderboardPersistence>();
    var precomputer =
        app.Services.GetRequiredService<
            ScrapeTimePrecomputer>();
    songsCacheService.SetDurableRefresh(() =>
    {
        try
        {
            songsCacheService.Prime(
                festivalService,
                pathDataStore,
                persistence.Meta,
                persistence,
                precomputer,
                jsonOpts);
        }
        catch (Exception ex)
        {
            app.Logger.LogWarning(
                ex,
                "Failed to refresh the in-process live songs cache after a content mutation.");
        }
    });
}
notificationService.SetMetaDatabase(app.Services.GetRequiredService<IMetaDatabase>());

app.UseCors();
app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(30),
});
app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
});
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<FSTService.Api.ApiClientVersionMiddleware>();
app.UseMiddleware<FSTService.Api.PublicApiResponseCacheMiddleware>();
app.UseMiddleware<FSTService.Api.PublicationReadContextMiddleware>();
app.UseMiddleware<FSTService.Api.PublicationBoundaryReadLeaseMiddleware>();
app.UseMiddleware<FSTService.Api.PublicReadGateMiddleware>();
app.UseMiddleware<FSTService.Api.SelectedProfileActivityMiddleware>();

// Serve static files (wwwroot/) and fall back to index.html for non-API routes,
// but only when the web app has been embedded (e.g. single-container deployment).
var webRootPath = app.Environment.WebRootPath ?? Path.Combine(AppContext.BaseDirectory, "wwwroot");
var hasEmbeddedWebApp = File.Exists(Path.Combine(webRootPath, "index.html"));
if (hasEmbeddedWebApp)
{
    app.UseDefaultFiles();
    app.UseStaticFiles();
}

// Map API endpoints
app.MapApiEndpoints();

if (hasEmbeddedWebApp)
{
    app.MapStaticAssets();

    // Keep retired or misspelled API routes as real 404s instead of returning
    // the embedded SPA shell with a misleading 200 response.
    app.MapFallback("/api/{**path}", () => Results.NotFound())
        .WithApiPublicationClassification(ApiPublicationRouteCatalog.AnyMethod, "/api/{**path}");

    // Fallback: serve index.html for non-API routes (SPA support).
    app.MapFallbackToFile("index.html");
}

ApiPublicationEndpointDescriptions.Validate(
    app.Services.GetRequiredService<EndpointDataSource>());

app.Run();

// Enable WebApplicationFactory<Program> for integration testing
public partial class Program { }

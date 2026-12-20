using FSTService.Persistence;
using FSTService.Scraping;
using FSTService.Sync.Artwork;
using FSTService.Sync.Hints;
using FSTService.Sync.Shop;
using FSTService.Sync.Songs;

namespace FSTService.Api;

public sealed class PublicationChangeMonitorService : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private readonly StartupInitializer _startup;
    private readonly IMetaDatabase _metaDb;
    private readonly NotificationService _notifications;
    private readonly ScrapeLifecycleNotifier _scrapeLifecycle;
    private readonly SongsCacheService _songsCache;
    private readonly IPathDataStore? _pathStore;
    private readonly ISongInstrumentSupportCache? _instrumentSupportCache;
    private readonly ILogger<PublicationChangeMonitorService> _log;
    private readonly PublicationApiResponseCacheService?
        _publicationApiCache;
    private readonly ScrapeTimePrecomputer? _precomputer;
    private readonly IArtworkSyncMirrorTrigger? _artworkSyncMirror;
    private readonly ISongsSyncTrigger? _songsSync;
    private readonly IShopSyncTrigger? _shopSync;
    private readonly ISyncHintPublisher? _syncHints;

    public PublicationChangeMonitorService(
        StartupInitializer startup,
        IMetaDatabase metaDb,
        NotificationService notifications,
        ScrapeLifecycleNotifier scrapeLifecycle,
        SongsCacheService songsCache,
        ILogger<PublicationChangeMonitorService> log,
        IPathDataStore? pathStore = null,
        ISongInstrumentSupportCache? instrumentSupportCache = null,
        PublicationApiResponseCacheService?
            publicationApiCache = null,
        ScrapeTimePrecomputer? precomputer = null,
        IArtworkSyncMirrorTrigger? artworkSyncMirror = null,
        ISongsSyncTrigger? songsSync = null,
        ISyncHintPublisher? syncHints = null,
        IShopSyncTrigger? shopSync = null)
    {
        _startup = startup;
        _metaDb = metaDb;
        _notifications = notifications;
        _scrapeLifecycle = scrapeLifecycle;
        _songsCache = songsCache;
        _pathStore = pathStore;
        _instrumentSupportCache = instrumentSupportCache;
        _log = log;
        _publicationApiCache = publicationApiCache;
        _precomputer = precomputer;
        _artworkSyncMirror = artworkSyncMirror;
        _songsSync = songsSync;
        _shopSync = shopSync;
        _syncHints = syncHints;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _startup.WaitForReadyAsync(stoppingToken);
        long? previousPublicationId = null;
        PublicReadFreezeState? previousFreeze = null;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var currentPublicationId =
                    _metaDb.GetPublicationPointerState().CurrentPublicationId;
                var currentFreeze = _metaDb.GetPublicReadFreezeState();
                if (previousFreeze is null)
                {
                    previousFreeze = currentFreeze;
                }
                else if (previousFreeze.IsFrozen &&
                         previousFreeze
                             .RequiresSamePublicationRefreshOnRelease &&
                         !currentFreeze.IsFrozen &&
                         currentPublicationId.HasValue)
                {
                    _log.LogInformation(
                        "Same-publication maintenance freeze completed for publication {PublicationId}; invalidating API caches and refreshing connected clients.",
                        currentPublicationId);
                    _scrapeLifecycle.InvalidateInProcessCaches();
                    _pathStore?.InvalidateCachedState();
                    _instrumentSupportCache
                        ?.InvalidateSongInstrumentSupport();
                    _songsCache.Invalidate();
                    _artworkSyncMirror?.TriggerReconcile();
                    _precomputer
                        ?.InvalidatePublishedPopulationTiersCache();
                    _publicationApiCache?.Reset();
                    _songsSync?.Request("publication");
                    _shopSync?.Request("publication");
                    _syncHints?.Notify("publication");
                    await _notifications.NotifyPublicationChangedAsync(
                        currentPublicationId.Value,
                        forceRefresh: true);
                }
                previousFreeze = currentFreeze;

                if (!previousPublicationId.HasValue)
                {
                    if (currentPublicationId.HasValue)
                    {
                        _scrapeLifecycle.InvalidateInProcessCaches();
                        _pathStore?.InvalidateCachedState();
                        _instrumentSupportCache
                            ?.InvalidateSongInstrumentSupport();
                        _songsCache.Invalidate();
                        _precomputer
                            ?.InvalidatePublishedPopulationTiersCache();
                        _publicationApiCache?.Reset();
                    }
                    previousPublicationId = currentPublicationId;
                    await Task.Delay(PollInterval, stoppingToken);
                    continue;
                }

                if (!currentPublicationId.HasValue
                    || currentPublicationId == previousPublicationId)
                {
                    await Task.Delay(PollInterval, stoppingToken);
                    continue;
                }

                _log.LogInformation(
                    "Publication changed from {PreviousPublicationId} to {CurrentPublicationId}; rotating API WebSockets.",
                    previousPublicationId,
                    currentPublicationId);
                _scrapeLifecycle.InvalidateInProcessCaches();
                _pathStore?.InvalidateCachedState();
                _instrumentSupportCache
                    ?.InvalidateSongInstrumentSupport();
                _songsCache.Invalidate();
                _artworkSyncMirror?.TriggerReconcile();
                _precomputer
                    ?.InvalidatePublishedPopulationTiersCache();
                _publicationApiCache?.Reset();
                _songsSync?.Request("publication");
                _shopSync?.Request("publication");
                _syncHints?.Notify("publication");
                await _notifications.NotifyPublicationChangedAsync(
                    currentPublicationId.Value);
                previousPublicationId = currentPublicationId;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.LogWarning(
                    ex,
                    "Publication change monitor probe failed; retrying.");
            }

            await Task.Delay(PollInterval, stoppingToken);
        }
    }
}

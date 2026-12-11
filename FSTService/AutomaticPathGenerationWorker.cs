using FortniteFestival.Core;
using FortniteFestival.Core.Services;
using FSTService.Api;
using FSTService.Persistence;
using FSTService.Scraping;
using Microsoft.Extensions.Options;

namespace FSTService;

public interface IAutomaticPathGenerationTrigger
{
    void TriggerSweep();
}

public interface IAutomaticPathGenerationRunner
{
    Task<PathGenerationBatchResult> GenerateAutomaticPathsAsync(
        IReadOnlyCollection<Song> songs,
        CancellationToken ct);
}

/// <summary>
/// Service-role worker for generating and promoting pending live path
/// generations outside the publication scrape pass.
/// </summary>
public sealed class AutomaticPathGenerationWorker
    : BackgroundService, IAutomaticPathGenerationTrigger
{
    private static readonly TimeSpan FallbackInterval =
        TimeSpan.FromMinutes(5);

    private readonly FestivalService _festivalService;
    private readonly StartupInitializer _startup;
    private readonly IAutomaticPathGenerationRunner _pathGeneration;
    private readonly IPathDataStore _pathDataStore;
    private readonly SongsCacheService _songsCache;
    private readonly GlobalLeaderboardPersistence _persistence;
    private readonly ScrapeTimePrecomputer _precomputer;
    private readonly NotificationService _notifications;
    private readonly IOptions<ScraperOptions> _options;
    private readonly System.Text.Json.JsonSerializerOptions _jsonOptions;
    private readonly ILogger<AutomaticPathGenerationWorker> _log;
    private readonly SemaphoreSlim _wakeup = new(0, 1);
    private readonly Func<CancellationToken, Task> _waitForReady;
    private readonly TimeSpan _fallbackInterval;
    private int _wakeupPending;

    public AutomaticPathGenerationWorker(
        FestivalService festivalService,
        StartupInitializer startup,
        IAutomaticPathGenerationRunner pathGeneration,
        IPathDataStore pathDataStore,
        SongsCacheService songsCache,
        GlobalLeaderboardPersistence persistence,
        ScrapeTimePrecomputer precomputer,
        NotificationService notifications,
        IOptions<ScraperOptions> options,
        IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> jsonOptions,
        ILogger<AutomaticPathGenerationWorker> log,
        Func<CancellationToken, Task>? waitForReady = null,
        TimeSpan? fallbackInterval = null)
    {
        _festivalService = festivalService;
        _startup = startup;
        _pathGeneration = pathGeneration;
        _pathDataStore = pathDataStore;
        _songsCache = songsCache;
        _persistence = persistence;
        _precomputer = precomputer;
        _notifications = notifications;
        _options = options;
        _jsonOptions = jsonOptions.Value.SerializerOptions;
        _log = log;
        _waitForReady =
            waitForReady
            ?? startup.WaitForReadyAsync;
        _fallbackInterval =
            fallbackInterval.HasValue
                && fallbackInterval.Value > TimeSpan.Zero
                ? fallbackInterval.Value
                : FallbackInterval;
    }

    public void TriggerSweep()
    {
        if (Interlocked.Exchange(ref _wakeupPending, 1) == 0)
            _wakeup.Release();
    }

    protected override async Task ExecuteAsync(
        CancellationToken stoppingToken)
    {
        try
        {
            await _waitForReady(stoppingToken);
            await SweepSafelyAsync(stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                var signaled = await _wakeup.WaitAsync(
                    _fallbackInterval,
                    stoppingToken);
                if (signaled)
                    Interlocked.Exchange(ref _wakeupPending, 0);
                await SweepSafelyAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException)
            when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _log.LogError(
                ex,
                "Automatic path generation worker failed unexpectedly.");
        }
    }

    private async Task SweepSafelyAsync(CancellationToken ct)
    {
        try
        {
            await SweepAsync(ct);
        }
        catch (OperationCanceledException)
            when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.LogWarning(
                ex,
                "Automatic path generation sweep failed unexpectedly. It "
                + "will retry on the next trigger or fallback interval.");
        }
    }

    internal async Task SweepAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var options = _options.Value;
        if (!options.EnableAutomaticPathGeneration
            || !options.EnablePathGeneration)
        {
            return;
        }

        var songs = _festivalService.Songs.ToArray();
        PathGenerationBatchResult result;
        try
        {
            result = await _pathGeneration.GenerateAutomaticPathsAsync(
                songs,
                ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.LogWarning(
                ex,
                "Automatic path generation sweep failed. It will retry on "
                + "the next trigger or fallback interval.");
            return;
        }

        if (result.Promoted <= 0)
            return;

        _pathDataStore.InvalidateCachedState();
        try
        {
            _songsCache.InvalidateForContentChange();
            _songsCache.Prime(
                _festivalService,
                _pathDataStore,
                _persistence.Meta,
                _persistence,
                _precomputer,
                _jsonOptions);
        }
        catch (Exception ex)
            when (ex is not OperationCanceledException)
        {
            _log.LogWarning(
                ex,
                "Automatic path generation promoted {Promoted} songs, but "
                + "the songs cache could not be refreshed. It will rebuild "
                + "on the next request.",
                result.Promoted);
            _songsCache.InvalidateForContentChange();
        }

        try
        {
            await _notifications.NotifySongsChangedAsync(
                songs.Length,
                added: 0,
                removed: 0,
                changed: result.Promoted,
                publishedTotal: null,
                awaitingPublication: null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.LogWarning(
                ex,
                "Automatic path generation refreshed {Promoted} songs but "
                + "the songs-changed notification failed.",
                result.Promoted);
        }
    }
}

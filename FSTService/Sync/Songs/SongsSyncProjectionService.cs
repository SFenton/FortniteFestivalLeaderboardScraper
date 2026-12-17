using System.Threading.Channels;
using System.Text.Json;
using FortniteFestival.Core.Services;
using FSTService.Api;
using FSTService.Persistence;
using FSTService.Scraping;
using FSTService.Sync.Hints;
using Microsoft.Extensions.Options;

namespace FSTService.Sync.Songs;

/// <summary>
/// Materializes the lossless songs projection outside the request path.
/// </summary>
public sealed class SongsSyncProjectionService
    : BackgroundService, ISongsSyncTrigger
{
    private readonly Channel<string> _triggers =
        Channel.CreateBounded<string>(
            new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropWrite,
                SingleReader = true,
                SingleWriter = false,
            });
    private readonly StartupInitializer _startup;
    private readonly FestivalService _festivalService;
    private readonly IPathDataStore _pathStore;
    private readonly IMetaDatabase _metaDb;
    private readonly GlobalLeaderboardPersistence _persistence;
    private readonly ScrapeTimePrecomputer _precomputer;
    private readonly SongsCacheService _songsCache;
    private readonly SongsSyncStore _store;
    private readonly ISyncHintPublisher _hints;
    private readonly SongsSyncOptions _options;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SongsSyncProjectionService> _log;
    private int _immediatePublicationTrigger;

    public SongsSyncProjectionService(
        StartupInitializer startup,
        FortniteFestival.Core.Services.FestivalService festivalService,
        IPathDataStore pathStore,
        IMetaDatabase metaDb,
        GlobalLeaderboardPersistence persistence,
        ScrapeTimePrecomputer precomputer,
        SongsCacheService songsCache,
        SongsSyncStore store,
        ISyncHintPublisher hints,
        IOptions<SongsSyncOptions> options,
        IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> jsonOptions,
        ILogger<SongsSyncProjectionService> log,
        TimeProvider? timeProvider = null)
    {
        _startup = startup;
        _festivalService = festivalService;
        _pathStore = pathStore;
        _metaDb = metaDb;
        _persistence = persistence;
        _precomputer = precomputer;
        _songsCache = songsCache;
        _store = store;
        _hints = hints;
        _options = options.Value;
        _jsonOptions = jsonOptions.Value.SerializerOptions;
        _log = log;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public void Request(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (string.Equals(
                reason,
                "publication",
                StringComparison.Ordinal))
        {
            Interlocked.Exchange(
                ref _immediatePublicationTrigger,
                1);
        }

        _triggers.Writer.TryWrite(reason);
    }

    protected override async Task ExecuteAsync(
        CancellationToken stoppingToken)
    {
        _songsCache.Changed += OnSongsCacheChanged;
        try
        {
            await _startup.WaitForReadyAsync(stoppingToken);
            Request("startup");
            while (!stoppingToken.IsCancellationRequested)
            {
                var reason = await WaitForTriggerAsync(
                    stoppingToken);
                if (!await WaitForDebounceAsync(
                        reason,
                        stoppingToken))
                {
                    continue;
                }

                try
                {
                    if (await ReconcileOnceAsync(stoppingToken))
                    {
                        _hints.Notify("songs");
                    }
                }
                catch (OperationCanceledException)
                    when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    _log.LogWarning(
                        exception,
                        "Songs sync projection rebuild failed; it will be retried.");
                }
            }
        }
        catch (OperationCanceledException)
            when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            _songsCache.Changed -= OnSongsCacheChanged;
        }
    }

    internal Task<bool> ReconcileOnceAsync(
        CancellationToken cancellationToken)
    {
        if (!_options.Enabled
            || !_store.TryAcquireWriterLock(out var writerLock))
        {
            return Task.FromResult(false);
        }

        using (writerLock)
        {
            var state = _store.LoadStateForWriter(writerLock);
            for (var attempt = 0; attempt < 3; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var token = _songsCache.CaptureBuildToken();
                var snapshot = SongsCacheService.BuildSongsSnapshot(
                    _festivalService,
                    _pathStore,
                    _metaDb,
                    _persistence,
                    _precomputer,
                    _jsonOptions,
                    token);
                if (_songsCache.CaptureBuildToken() != token)
                    continue;

                return Task.FromResult(_store.ApplySnapshot(
                    writerLock,
                    state,
                    snapshot));
            }
        }

        _log.LogWarning(
            "Songs sync projection changed repeatedly during one rebuild; retrying later.");
        return Task.FromResult(false);
    }

    private void OnSongsCacheChanged(
        SongsCacheChangeReason reason) =>
        Request(reason == SongsCacheChangeReason.Primed
            ? "songs-cache-prime"
            : "songs-cache-change");

    private async Task<string> WaitForTriggerAsync(
        CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(
                ref _immediatePublicationTrigger,
                0) != 0)
        {
            _triggers.Reader.TryRead(out _);
            return "publication";
        }

        using var waitCancellation =
            CancellationTokenSource
                .CreateLinkedTokenSource(cancellationToken);
        var reconcile = Task.Delay(
            _options.ReconcileInterval,
            _timeProvider,
            cancellationToken);
        var trigger = _triggers.Reader
            .ReadAsync(waitCancellation.Token)
            .AsTask();
        var completed = await Task.WhenAny(reconcile, trigger);
        if (completed == trigger)
            return await trigger;

        waitCancellation.Cancel();
        try
        {
            await trigger;
        }
        catch (OperationCanceledException)
            when (waitCancellation.IsCancellationRequested)
        {
        }

        return "reconcile";
    }

    private async Task<bool> WaitForDebounceAsync(
        string reason,
        CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(
                ref _immediatePublicationTrigger,
                0) != 0)
        {
            _triggers.Reader.TryRead(out _);
            return true;
        }

        if (string.Equals(
                reason,
                "publication",
                StringComparison.Ordinal))
        {
            return true;
        }

        var started = _timeProvider.GetTimestamp();
        var trailingDeadline =
            started + _timeProvider.TimestampFrequency
                * _options.RebuildDebounce.TotalSeconds;
        var maximumDeadline =
            started + _timeProvider.TimestampFrequency
                * _options.RebuildMaxWait.TotalSeconds;
        while (true)
        {
            var now = _timeProvider.GetTimestamp();
            var deadline = Math.Min(
                trailingDeadline,
                maximumDeadline);
            var remaining = deadline - now;
            if (remaining <= 0)
                return true;

            using var waitCancellation =
                CancellationTokenSource
                    .CreateLinkedTokenSource(cancellationToken);
            var delay = Task.Delay(
                TimeSpan.FromSeconds(
                    remaining
                    / (double)_timeProvider.TimestampFrequency),
                _timeProvider,
                cancellationToken);
            var next = _triggers.Reader
                .ReadAsync(waitCancellation.Token)
                .AsTask();
            var completed = await Task.WhenAny(delay, next);
            if (completed != next)
            {
                waitCancellation.Cancel();
                try
                {
                    await next;
                }
                catch (OperationCanceledException)
                    when (waitCancellation.IsCancellationRequested)
                {
                }

                return true;
            }

            var nextReason = await next;
            if (string.Equals(
                    nextReason,
                    "publication",
                    StringComparison.Ordinal))
            {
                return true;
            }

            trailingDeadline =
                _timeProvider.GetTimestamp()
                + _timeProvider.TimestampFrequency
                    * _options.RebuildDebounce.TotalSeconds;
        }
    }
}

/// <summary>No-op trigger for read-only or worker-only process roles.</summary>
internal sealed class NullSongsSyncTrigger : ISongsSyncTrigger
{
    public void Request(string reason)
    {
    }
}

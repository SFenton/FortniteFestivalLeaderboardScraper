using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using FortniteFestival.Core.Services;
using FSTService.Api;
using FSTService.Scraping;
using FSTService.Sync.Hints;
using Microsoft.Extensions.Options;

namespace FSTService.Sync.Shop;

/// <summary>
/// Materializes the lossless Item Shop sync projection outside the request
/// path whenever shop scrapes, late additions, accidental removals, catalog
/// updates, or publication switches occur.
/// </summary>
public sealed class ShopSyncProjectionService
    : BackgroundService, IShopSyncTrigger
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
    private readonly ItemShopService _itemShopService;
    private readonly ShopCacheService _shopCache;
    private readonly SongsCacheService _songsCache;
    private readonly PublicationReadContextService _readContext;
    private readonly ShopSyncStore _store;
    private readonly ISyncHintPublisher _hints;
    private readonly ShopSyncOptions _options;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ShopSyncProjectionService> _log;
    private int _immediateTrigger;

    public ShopSyncProjectionService(
        StartupInitializer startup,
        FestivalService festivalService,
        ItemShopService itemShopService,
        ShopCacheService shopCache,
        SongsCacheService songsCache,
        PublicationReadContextService readContext,
        ShopSyncStore store,
        ISyncHintPublisher hints,
        IOptions<ShopSyncOptions> options,
        IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> jsonOptions,
        ILogger<ShopSyncProjectionService> log,
        TimeProvider? timeProvider = null)
    {
        _startup = startup;
        _festivalService = festivalService;
        _itemShopService = itemShopService;
        _shopCache = shopCache;
        _songsCache = songsCache;
        _readContext = readContext;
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
        if (string.Equals(reason, "publication", StringComparison.Ordinal)
            || string.Equals(reason, "shop-cache", StringComparison.Ordinal))
        {
            Interlocked.Exchange(ref _immediateTrigger, 1);
        }

        _triggers.Writer.TryWrite(reason);
    }

    protected override async Task ExecuteAsync(
        CancellationToken stoppingToken)
    {
        _shopCache.Changed += OnShopCacheChanged;
        _songsCache.Changed += OnSongsCacheChanged;
        try
        {
            await _startup.WaitForReadyAsync(stoppingToken);
            Request("startup");
            while (!stoppingToken.IsCancellationRequested)
            {
                var reason = await WaitForTriggerAsync(stoppingToken);
                if (!await WaitForDebounceAsync(reason, stoppingToken))
                    continue;

                try
                {
                    if (ReconcileOnce())
                    {
                        _hints.Notify("shop");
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
                        "Shop sync projection rebuild failed; it will be retried.");
                }
            }
        }
        catch (OperationCanceledException)
            when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            _shopCache.Changed -= OnShopCacheChanged;
            _songsCache.Changed -= OnSongsCacheChanged;
        }
    }

    internal bool ReconcileOnce()
    {
        if (!_options.Enabled)
            return false;

        if (!_store.TryAcquireWriterLock(out var lease))
            return false;

        using (lease)
        {
            var state = _store.LoadStateForWriter(lease);
            var snapshot = BuildSnapshot(
                _itemShopService.InShopSongIds,
                _itemShopService.LeavingTomorrowSongIds,
                _itemShopService.NewSongIds,
                _festivalService.Songs,
                _readContext.GetPointers().CurrentPublicationId,
                _jsonOptions);
            return _store.ApplySnapshot(lease, state, snapshot);
        }
    }

    internal static ShopWireSnapshot BuildSnapshot(
        IReadOnlySet<string> inShopSongIds,
        IReadOnlySet<string> leavingTomorrowSongIds,
        IReadOnlySet<string> newSongIds,
        IReadOnlyList<FortniteFestival.Core.Song> catalogSongs,
        long? publicationId,
        JsonSerializerOptions jsonOptions)
    {
        var songLookup = new Dictionary<string, FortniteFestival.Core.Song>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var song in catalogSongs)
        {
            if (song.track?.su is not null)
                songLookup[song.track.su] = song;
        }

        var items = new List<ShopWireItem>();
        foreach (var songId in inShopSongIds.Order(StringComparer.Ordinal))
        {
            if (!songLookup.TryGetValue(songId, out var entry)
                || entry.track is null)
            {
                continue;
            }

            var offer = new
            {
                songId,
                title = entry.track.tt,
                artist = entry.track.an,
                year = entry.track.ry,
                albumArt = AlbumArtUrl.Trim(entry.track.au),
                shopUrl = ShopUrlHelper.ComputeShopUrl(
                    songId,
                    entry.track.tt ?? songId),
                leavingTomorrow = leavingTomorrowSongIds.Contains(songId),
                isNew = newSongIds.Contains(songId),
            };
            var utf8 = JsonSerializer.SerializeToUtf8Bytes(offer, jsonOptions);
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(utf8));
            items.Add(new ShopWireItem(songId, sha256, utf8));
        }

        return new ShopWireSnapshot(publicationId, items);
    }

    private void OnShopCacheChanged() => Request("shop-cache");
    private void OnSongsCacheChanged(SongsCacheChangeReason _) => Request("songs-cache");

    private async Task<string> WaitForTriggerAsync(
        CancellationToken stoppingToken)
    {
        using var delayCts =
            CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var delay = Task.Delay(
            _options.ReconcileInterval,
            _timeProvider,
            delayCts.Token);
        var read = _triggers.Reader
            .WaitToReadAsync(delayCts.Token)
            .AsTask();
        var completed = await Task.WhenAny(delay, read);
        delayCts.Cancel();
        if (completed == delay)
        {
            try { await read; } catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { }
            return "reconcile";
        }

        try { await delay; } catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { }
        var reason = "trigger";
        while (_triggers.Reader.TryRead(out var next))
            reason = next;
        return reason;
    }

    private async Task<bool> WaitForDebounceAsync(
        string initialReason,
        CancellationToken stoppingToken)
    {
        if (Interlocked.Exchange(ref _immediateTrigger, 0) == 1
            || string.Equals(initialReason, "startup", StringComparison.Ordinal)
            || string.Equals(initialReason, "publication", StringComparison.Ordinal)
            || string.Equals(initialReason, "shop-cache", StringComparison.Ordinal))
        {
            return true;
        }

        var started = _timeProvider.GetTimestamp();
        var maxWait = _options.RebuildMaxWait;
        while (!stoppingToken.IsCancellationRequested)
        {
            var elapsed = _timeProvider.GetElapsedTime(started);
            var remaining = maxWait - elapsed;
            if (remaining <= TimeSpan.Zero)
                return true;

            var wait = _options.RebuildDebounce < remaining
                ? _options.RebuildDebounce
                : remaining;
            using var delayCts =
                CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var delay = Task.Delay(wait, _timeProvider, delayCts.Token);
            var read = _triggers.Reader
                .WaitToReadAsync(delayCts.Token)
                .AsTask();
            var completed = await Task.WhenAny(delay, read);
            delayCts.Cancel();
            if (completed == delay)
            {
                try { await read; } catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { }
                return true;
            }

            try { await delay; } catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { }
            while (_triggers.Reader.TryRead(out _)) { }
            if (Interlocked.Exchange(ref _immediateTrigger, 0) == 1)
                return true;
        }

        return false;
    }
}

/// <summary>No-op trigger for read-only or worker-only process roles.</summary>
internal sealed class NullShopSyncTrigger : IShopSyncTrigger
{
    public void Request(string reason) { }
}

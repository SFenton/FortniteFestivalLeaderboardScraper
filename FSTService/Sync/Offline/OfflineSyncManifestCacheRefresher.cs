using FSTService.Persistence;
using Microsoft.Extensions.Options;

namespace FSTService.Sync.Offline;

/// <summary>Polls a durable global watermark and refreshes immutable manifests atomically.</summary>
public sealed class OfflineSyncManifestCacheRefresher(OfflineSyncManifestCache cache, OfflineSyncRepository repository,
    IOptions<OfflineSyncOptions> options, ILogger<OfflineSyncManifestCacheRefresher> log, TimeProvider? time = null) : BackgroundService
{
    internal static bool ShouldRefreshSnapshot(
        DateTimeOffset now,
        DateTimeOffset nextFull,
        (int Epoch, long Revision, string? Subjects)? previousWatermark,
        (int Epoch, long Revision, string? Subjects)? currentWatermark,
        bool refreshFailed) =>
        refreshFailed || now >= nextFull || previousWatermark != currentWatermark;

    internal static async Task<((int Epoch, long Revision, string? Subjects)? Watermark, DateTimeOffset NextFull, OfflineSyncSnapshot Previous)> RefreshTickAsync(
        OfflineSyncManifestCache cache,
        Func<CancellationToken, Task<(int Epoch, long Revision, string? Subjects)>> readWatermark,
        Func<CancellationToken, Task<OfflineSyncSnapshot>> readSnapshot,
        DateTimeOffset now,
        DateTimeOffset nextFull,
        (int Epoch, long Revision, string? Subjects)? watermark,
        OfflineSyncSnapshot previous,
        ILogger log,
        CancellationToken stoppingToken)
    {
        try
        {
            var currentWatermark = await readWatermark(stoppingToken);
            if (ShouldRefreshSnapshot(now, nextFull, watermark, currentWatermark, cache.Current.RefreshFailed))
            {
                var current = await readSnapshot(stoppingToken);
                cache.Swap(current);
                return (currentWatermark, now + TimeSpan.FromSeconds(60), current);
            }
            return (watermark, nextFull, previous);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Offline manifest refresh failed.");
            cache.Swap(previous with { RefreshFailed = true });
            return (null, nextFull, previous);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var clock = time ?? TimeProvider.System;
        var nextFull = DateTimeOffset.MinValue;
        var previous = OfflineSyncSnapshot.Empty;
        (int Epoch,long Revision,string? Subjects)? watermark=null;
        while (!stoppingToken.IsCancellationRequested)
        {
            (watermark, nextFull, previous) = await RefreshTickAsync(
                cache,
                repository.ReadWatermarkAsync,
                repository.ReadSnapshotAsync,
                clock.GetUtcNow(),
                nextFull,
                watermark,
                previous,
                log,
                stoppingToken);
            try { await Task.Delay(options.Value.CacheRefreshInterval, clock, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}

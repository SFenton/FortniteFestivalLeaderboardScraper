using FSTService.Persistence;
using FSTService.Scraping;
using FSTService.Sync.Offline.Format;
using Microsoft.Extensions.Options;

namespace FSTService.Sync.Offline;

/// <summary>Hourly shared blob GC, independent of global domain generation.</summary>
public sealed class OfflineBlobGcWorker(OfflineSyncRepository repository, IOfflineShardBlobStore store,
    IEnumerable<IOfflineBlobReferenceSource> references, BackgroundWorkCoordinator background, IOptions<OfflineSyncOptions> options,
    ILogger<OfflineBlobGcWorker> log, TimeProvider? time = null, StartupInitializer? startup = null,
    Func<CancellationToken, Task>? waitForReady = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var ready = waitForReady ?? (startup is not null ? startup.WaitForReadyAsync : null);
        if (ready is not null)
        {
            try { await ready(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        }
        var clock = time ?? TimeProvider.System;
        var next = DateTimeOffset.MinValue;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var now = clock.GetUtcNow();
                if (now >= next && await SweepAsync(ct))
                    next = now + TimeSpan.FromHours(1);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (OperationCanceledException) when (background.ScrapeRunning) { }
            catch (Exception exception) { log.LogWarning(exception, "Offline blob GC failed."); }
            try { await Task.Delay(TimeSpan.FromMinutes(1), clock, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
        }
    }

    internal async Task<bool> SweepAsync(CancellationToken ct, Func<CancellationToken, Task>? sweep = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!background.TryBeginBackgroundOperation(out var operation)) return false;
        using (operation)
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, background.BackgroundToken))
        {
            if (sweep is null) await SweepAsync(repository, store, references, options.Value.BlobGracePeriod, log, linked.Token);
            else await sweep(linked.Token);
            return true;
        }
    }

    internal static async Task SweepAsync(OfflineSyncRepository repository, IOfflineShardBlobStore store,
        IEnumerable<IOfflineBlobReferenceSource> references, TimeSpan grace, ILogger log, CancellationToken ct)
    {
        if (store is not FileOfflineShardBlobStore file) throw new InvalidOperationException("Offline blob GC requires the file store.");
        await using var lease = await file.AcquireExclusiveGcLeaseAsync(ct);
        var live = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reference in references) live.UnionWith(await reference.GetReferencedSha256sAsync(ct));
        var files = new List<OfflineBlobFile>();
        await foreach (var item in store.EnumerateAsync(ct)) files.Add(item);
        foreach (var item in files.Where(x => IsCorruptOrphan(x, live)))
        {
            ct.ThrowIfCancellationRequested();
            log.LogWarning("Deleting corrupt orphan offline shard {Sha}.", item.Sha256);
            store.TryDelete(item.Sha256);
            await repository.DeleteBlobRowAsync(item.Sha256, ct);
        }
        await repository.SweepAsync(live, files, grace, ct);
        foreach (var sha in await repository.ExpiredAsync(live, grace, ct))
        {
            ct.ThrowIfCancellationRequested();
            store.TryDelete(sha);
            await repository.DeleteBlobRowAsync(sha, ct);
        }
        ct.ThrowIfCancellationRequested();
        store.SweepStaleTempFiles(TimeSpan.FromHours(1));
    }

    internal static bool IsCorruptOrphan(OfflineBlobFile file, IReadOnlySet<string> live) =>
        !live.Contains(file.Sha256) && (file.Length <= 0 || file.Length > OfflineSyncLimits.MaxWireBytes);
}

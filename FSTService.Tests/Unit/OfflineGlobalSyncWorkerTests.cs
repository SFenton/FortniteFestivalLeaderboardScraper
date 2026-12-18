using FSTService.Persistence;
using FSTService.Sync.Offline;
using FSTService.Sync.Offline.Format;

namespace FSTService.Tests.Unit;

public sealed class OfflineGlobalSyncWorkerTests
{
    [Fact]
    public void OfflineSync_worker_freeze_release_rollover_and_generation_invalidate_pinned_builds()
    {
        var at=DateTimeOffset.UtcNow;
        var frozen=new PublicReadFreezeState(true,null,null,null,at);
        var open=new PublicReadFreezeState(false,null,null,null,at);
        Assert.True(OfflineGlobalSyncWorker.PublicationMatches(42,42,open,at,2,2));
        Assert.False(OfflineGlobalSyncWorker.PublicationMatches(43,42,open,at,2,2));
        Assert.False(OfflineGlobalSyncWorker.PublicationMatches(42,42,frozen,at,2,2));
        Assert.False(OfflineGlobalSyncWorker.PublicationMatches(42,42,open with {StateUpdatedAtUtc=at.AddTicks(1)},at,2,2));
        Assert.False(OfflineGlobalSyncWorker.PublicationMatches(42,42,open,at,2,3));
        Assert.False(OfflineGlobalSyncWorker.PublicationMatches(42,42,open,null,2,2));
    }

    [Fact]
    public void OfflineSync_gc_deletes_only_corrupt_orphans_not_live_or_valid_untracked_blobs()
    {
        var live=new HashSet<string>{"live"};
        var now=DateTimeOffset.UtcNow;
        Assert.False(OfflineGlobalSyncWorker.IsCorruptOrphan(new("live","",now,0),live));
        Assert.True(OfflineGlobalSyncWorker.IsCorruptOrphan(new("empty","",now,0),live));
        Assert.True(OfflineGlobalSyncWorker.IsCorruptOrphan(new("large","",now,OfflineSyncLimits.MaxWireBytes+1),live));
        Assert.False(OfflineGlobalSyncWorker.IsCorruptOrphan(new("untracked","",now,1),live));
        Assert.False(OfflineGlobalSyncWorker.IsCorruptOrphan(new("boundary","",now,OfflineSyncLimits.MaxWireBytes),live));
    }

    [Fact]
    public void OfflineSync_worker_schedules_profiles_due_at_24h_boundary_without_waiting_for_reconcile()
    {
        var now = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
        var interval = TimeSpan.FromHours(24);
        var built23HoursAgo = now - TimeSpan.FromHours(23);

        var dueAt = OfflineGlobalSyncWorker.ComputeNextProfilesDue(built23HoursAgo, now, interval, rebuiltProfiles: false);
        Assert.Equal(now + TimeSpan.FromHours(1), dueAt);
        Assert.False(OfflineGlobalSyncWorker.IsProfilesRefreshDue(dueAt, now + TimeSpan.FromMinutes(59)));
        Assert.True(OfflineGlobalSyncWorker.IsProfilesRefreshDue(dueAt, now + TimeSpan.FromHours(1)));

        var afterRebuild = OfflineGlobalSyncWorker.ComputeNextProfilesDue(built23HoursAgo, now, interval, rebuiltProfiles: true);
        Assert.Equal(now + interval, afterRebuild);
    }

    [Fact]
    public async Task OfflineSync_cache_refresher_recovers_immediately_on_unchanged_watermark_after_transient_failure()
    {
        var cache = new OfflineSyncManifestCache(Microsoft.Extensions.Options.Options.Create(new OfflineSyncOptions()));
        var log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        var t0 = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
        var wm = (1, 5L, (string?)null);
        var healthy = new OfflineSyncSnapshot(
            new OfflineSyncState(1, 1, 5, 42, 1, t0, 1, "fp", 1.0),
            new Dictionary<string, OfflineManifest>(StringComparer.Ordinal),
            null,
            t0,
            RefreshFailed: false);

        // Initial healthy load sets watermark and nextFull = t0 + 60s.
        var (w1, nextFull1, prev1) = await OfflineSyncManifestCacheRefresher.RefreshTickAsync(
            cache, _ => Task.FromResult(wm), _ => Task.FromResult(healthy),
            t0, DateTimeOffset.MinValue, null, OfflineSyncSnapshot.Empty, log, CancellationToken.None);
        Assert.False(cache.Current.RefreshFailed);

        // Tick 2: transient failure on watermark read marks RefreshFailed = true and clears cached watermark.
        var (w2, nextFull2, prev2) = await OfflineSyncManifestCacheRefresher.RefreshTickAsync(
            cache, _ => throw new InvalidOperationException("transient pg error"), _ => Task.FromResult(healthy),
            t0 + TimeSpan.FromSeconds(5), nextFull1, w1, prev1, log, CancellationToken.None);
        Assert.True(cache.Current.RefreshFailed);
        Assert.Null(w2);

        // Tick 3 (only 5s later, well before nextFull = t0 + 60s, with UNCHANGED watermark): immediately refreshes & clears RefreshFailed!
        var snapshotCalls = 0;
        var (w3, _, _) = await OfflineSyncManifestCacheRefresher.RefreshTickAsync(
            cache, _ => Task.FromResult(wm), _ => { snapshotCalls++; return Task.FromResult(healthy); },
            t0 + TimeSpan.FromSeconds(10), nextFull2, w2, prev2, log, CancellationToken.None);
        Assert.Equal(1, snapshotCalls);
        Assert.False(cache.Current.RefreshFailed);
        Assert.Equal(wm, w3);
    }
}

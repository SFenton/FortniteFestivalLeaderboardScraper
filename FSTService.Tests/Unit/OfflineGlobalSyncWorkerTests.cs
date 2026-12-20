using FSTService.Persistence;
using FSTService.Scraping;
using FSTService.Sync.Offline;
using FSTService.Sync.Offline.Format;
using FSTService.Tests.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;

namespace FSTService.Tests.Unit;

public sealed class OfflineGlobalSyncWorkerTests
{
    [Fact]
    public void Global_worker_coalesces_pending_signals_and_accepts_a_later_signal()
    {
        var worker = new OfflineGlobalSyncWorker(null!, null!, null!, null!, [], new(),
            Options.Create(new OfflineSyncOptions()), NullLogger<OfflineGlobalSyncWorker>.Instance);
        using (worker)
        {
            for (var i = 0; i < 10_000; i++) worker.Request("publication");
            Assert.True(worker.TryTakeSignal());
            Assert.False(worker.TryTakeSignal());
            worker.Request("retry");
            Assert.True(worker.TryTakeSignal());
            Assert.False(worker.TryTakeSignal());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Blob_gc_hosts_and_executes_once_for_both_global_settings(bool enabled)
    {
        Assert.True(OfflineSyncRole.RunsBlobGc(HostedWorkerMode.FullWorker, false));
        Assert.False(OfflineSyncRole.RunsBlobGc(HostedWorkerMode.FullWorker, true));
        Assert.False(OfflineSyncRole.RunsBlobGc(HostedWorkerMode.ApiOnly, false));
        Assert.Equal(enabled, OfflineSyncRole.RunsWorker(HostedWorkerMode.FullWorker, false, enabled));
        using var source = NpgsqlDataSource.Create("Host=localhost;Database=unused");
        var store = Substitute.For<IOfflineShardBlobStore>();
        var references = Substitute.For<IOfflineBlobReferenceSource>();
        var log = new GcLogger();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var gc = new OfflineBlobGcWorker(new OfflineSyncRepository(source), store, [references], new(),
            Options.Create(new OfflineSyncOptions { Enabled = enabled }), log, clock);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(source);
        services.AddSingleton(gc);
        services.AddSingleton(StartupPublicationReadOnlyState.ForInitializedDatabase(false));
        OfflineSyncRole.RegisterBlobGc(services, HostedWorkerMode.FullWorker, false);
        using var provider = services.BuildServiceProvider();
        Assert.Same(gc, Assert.Single(provider.GetServices<IHostedService>()));
        var readOnly = new ServiceCollection();
        OfflineSyncRole.RegisterBlobGc(readOnly, HostedWorkerMode.FullWorker, true);
        Assert.Empty(readOnly);
        await gc.StartAsync(CancellationToken.None);
        try
        {
            var entry = await log.Entry.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(LogLevel.Warning, entry.Level);
            Assert.IsType<InvalidOperationException>(entry.Exception);
            Assert.Equal("Offline blob GC requires the file store.", entry.Exception.Message);
            await references.DidNotReceive().GetReferencedSha256sAsync(Arg.Any<CancellationToken>());
        }
        finally { await gc.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15)); }
    }

    private sealed class GcLogger : ILogger<OfflineBlobGcWorker>
    {
        public TaskCompletionSource<TestLogger<OfflineBlobGcWorker>.TestLogEntry> Entry { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable BeginScope<TState>(TState state) where TState : notnull =>
            NullLogger<OfflineBlobGcWorker>.Instance.BeginScope(state)!;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entry.TrySetResult(new(logLevel, eventId, formatter(state, exception), exception));
    }

    [Fact]
    public async Task Blob_gc_pauses_at_quiescence_and_cancels_inflight_work_before_releasing_the_fence()
    {
        using var source = NpgsqlDataSource.Create("Host=localhost;Database=unused");
        var store = Substitute.For<IOfflineShardBlobStore>();
        var background = new BackgroundWorkCoordinator();
        using var gc = new OfflineBlobGcWorker(new OfflineSyncRepository(source), store, [], background,
            Options.Create(new OfflineSyncOptions()), NullLogger<OfflineBlobGcWorker>.Instance);
        background.RequestPauseForScrape();
        await background.WaitForBackgroundQuiescenceAsync();
        Assert.False(await gc.SweepAsync(CancellationToken.None, _ => throw new InvalidOperationException("paused")));
        store.DidNotReceive().TryDelete(Arg.Any<string>());
        background.ResumeAfterScrape();

        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = gc.SweepAsync(CancellationToken.None, async token =>
        {
            entered.TrySetResult(token);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { await hold.Task.WaitAsync(TimeSpan.FromSeconds(15)); throw; }
        });
        try
        {
            var operationToken = await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var quiescence = background.WaitForBackgroundQuiescenceAsync();
            Assert.False(quiescence.IsCompleted);
            background.RequestPauseForScrape();
            Assert.True(operationToken.IsCancellationRequested);
            Assert.False(quiescence.IsCompleted);
            hold.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(15)));
            await quiescence.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            background.RequestPauseForScrape();
            hold.TrySetResult();
        }
        Assert.False(await gc.SweepAsync(CancellationToken.None, _ => throw new InvalidOperationException("paused")));
        background.ResumeAfterScrape();
        Assert.True(await gc.SweepAsync(CancellationToken.None, _ => Task.CompletedTask));
    }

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

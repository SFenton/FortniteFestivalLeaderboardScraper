using FSTService.Persistence;
using FSTService.Scraping;
using FSTService.Sync.Offline;
using FSTService.Sync.Subjects;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;

namespace FSTService.Tests.Unit;

public sealed class OfflineSubjectReconcilerTests
{
    [Theory]
    [InlineData("frozen")]
    [InlineData("no-publication")]
    [InlineData("scrape")]
    public async Task Polling_advances_deferrals_but_does_not_reconcile_when_blocked(string block)
    {
        await using var source = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=unused");
        var meta = Substitute.For<IMetaDatabase>();
        var deferrals = new OfflineSubjectDeferralTracker();
        var key = new OfflineSubjectKey(0, "account");
        deferrals.Defer(key, 41);
        var background = new BackgroundWorkCoordinator();
        if (block == "scrape") background.RequestPauseForScrape();
        meta.GetPublicationPointerState().Returns(new PublicationPointerState(
            block == "no-publication" ? null : 42, null, null, null, null));
        var polledTwice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var polls = 0;
        meta.GetPublicReadFreezeState().Returns(_ =>
        {
            if (Interlocked.Increment(ref polls) == 2) polledTwice.TrySetResult();
            return block == "frozen"
                ? new PublicReadFreezeState(true, null, null, "freeze")
                : PublicReadFreezeState.NotFrozen;
        });
        using var reconciler = new OfflineSubjectReconciler(source, meta, deferrals, background,
            Options.Create(new OfflineSubjectSyncOptions { PointerInterval = TimeSpan.FromMilliseconds(1) }),
            NullLogger<OfflineSubjectReconciler>.Instance);

        await reconciler.StartAsync(CancellationToken.None);
        try
        {
            await polledTwice.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await reconciler.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(block == "no-publication", deferrals.IsDeferred(key, 41));
    }

    [Fact]
    public async Task Reconciler_recovers_from_a_failed_pointer_read()
    {
        await using var source = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=unused");
        var meta = Substitute.For<IMetaDatabase>();
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        meta.GetPublicationPointerState().Returns(_ =>
        {
            if (Interlocked.Increment(ref calls) == 1) throw new InvalidOperationException("temporary");
            recovered.TrySetResult();
            return new PublicationPointerState(null, null, null, null, null);
        });
        meta.GetPublicReadFreezeState().Returns(PublicReadFreezeState.NotFrozen);
        using var reconciler = new OfflineSubjectReconciler(source, meta, new(), new(),
            Options.Create(new OfflineSubjectSyncOptions { PointerInterval = TimeSpan.FromMilliseconds(1) }),
            NullLogger<OfflineSubjectReconciler>.Instance);
        await reconciler.StartAsync(CancellationToken.None);
        try { await recovered.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { await reconciler.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)); }
        Assert.True(calls >= 2);
    }

    [Fact]
    public async Task Subject_watermark_honors_cancellation_without_connecting()
    {
        await using var source = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=unused");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var reader = new OfflineSubjectWatermarkReader(source);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.GetSubjectPositionAsync(cts.Token));
    }

    [Fact]
    public void Schema_follows_global_step_and_sql_is_index_safe()
    {
        var plan = DatabaseInitializer.GetSchemaInitializationPlan().ToArray();
        var global = Array.FindIndex(plan, x => x.Name == "offline-sync");
        var subjects = Array.FindIndex(plan, x => x.Name == "sync_offline_subjects");
        Assert.True(subjects > global);
        Assert.Contains("publication_id BIGINT", OfflineSubjectSchema.Sql);
        Assert.Contains("SELECT DISTINCT k.kind,LOWER(k.id) AS id", OfflineSubjectSql.EnqueueSql);
        Assert.Contains("pg_advisory_xact_lock", OfflineSubjectSql.CleanupLockSql);
        Assert.DoesNotContain("LOWER(u.account_id)", OfflineSubjectSql.CleanupSql);
        Assert.DoesNotContain("LOWER(b.band_id)", OfflineSubjectSql.CleanupSql);
        Assert.Contains("EXISTS(SELECT 1 FROM gone)", OfflineSubjectSql.CleanupSql);
        Assert.Contains("elem->>'sha256'=b.sha256", OfflineSubjectSql.MarkUnreferencedSql);
        Assert.Contains("b.domain='offline-subjects'", OfflineSubjectSql.MarkUnreferencedSql);
        Assert.Contains("b.unreferenced_since IS NULL", OfflineSubjectSql.MarkUnreferencedSql);
        Assert.Contains("b.sha256=ANY(@candidates)", OfflineSubjectSql.MarkUnreferencedSql);
        Assert.Contains("pg_locks", OfflineSubjectSyncWorker.WorkerLockHeldSql);
        Assert.Contains("hashtextextended('fst.offline-subject-worker',0)", OfflineSubjectSyncWorker.WorkerLockHeldSql);
        Assert.Equal("0123456789abcdef0123456789abcdef", OfflineSubjectKey.NormalizeAccountId("0123456789ABCDEF0123456789ABCDEF"));
        Assert.Equal("regAcct", OfflineSubjectKey.NormalizeAccountId("regAcct"));
        Assert.Equal("acctBudget", OfflineSubjectKey.NormalizeAccountId("acctBudget"));
    }

    [Fact]
    public void Deferrals_are_shared_by_both_reconcile_steps_until_publication_advances()
    {
        var tracker = new OfflineSubjectDeferralTracker();
        var missing = new OfflineSubjectKey(0, "missing");
        var existing = new OfflineSubjectKey(1, "existing");
        tracker.Defer(missing, 42); tracker.Defer(existing, 42);
        Assert.True(tracker.IsDeferred(missing, 42)); Assert.True(tracker.IsDeferred(existing, 42));
        tracker.Advance(42);
        Assert.True(tracker.IsDeferred(missing, 42)); Assert.True(tracker.IsDeferred(existing, 42));
        tracker.Advance(43);
        Assert.False(tracker.IsDeferred(missing, 43)); Assert.False(tracker.IsDeferred(existing, 43));
        tracker.Defer(existing, 43); tracker.Clear(existing);
        Assert.False(tracker.IsDeferred(existing, 43));
    }

    [Fact]
    public void Same_publication_freeze_release_refreshes_even_if_a_poll_missed_the_freeze()
    {
        var at = DateTimeOffset.UtcNow;
        var frozen = new PublicReadFreezeState(true, null, null, "max-score-maintenance:v1:test", at);
        var open = new PublicReadFreezeState(false, null, null, null, at.AddTicks(1));
        Assert.True(OfflineSubjectReconciler.RequiresRefresh(frozen, open, 42, 42));
        Assert.True(OfflineSubjectReconciler.RequiresRefresh(new(false, null, null, null, at), open, 42, 42));
        Assert.False(OfflineSubjectReconciler.RequiresRefresh(frozen, frozen, 42, 42));
        Assert.False(OfflineSubjectReconciler.RequiresRefresh(new(false, null, null, null, at), open, 42, 43));
        Assert.False(OfflineSubjectReconciler.RequiresRefresh(new(false, null, null, null, at), open, null, 42));
    }

    [Fact]
    public async Task Quiescence_rejects_and_waits_for_inflight_subject_reconciliation()
    {
        await using var source = NpgsqlDataSource.Create("Host=localhost;Database=unused");
        var meta = Substitute.For<IMetaDatabase>();
        var background = new BackgroundWorkCoordinator();
        var reconciler = new OfflineSubjectReconciler(source, meta, new(), background,
            Options.Create(new OfflineSubjectSyncOptions()), NullLogger<OfflineSubjectReconciler>.Instance);
        background.RequestPauseForScrape();
        await background.WaitForBackgroundQuiescenceAsync();
        var ran = false;
        Assert.False(await reconciler.ReconcileAsync(42, false, CancellationToken.None, _ => { ran = true; return Task.CompletedTask; }));
        Assert.False(ran);

        background.ResumeAfterScrape();
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inflight = reconciler.ReconcileAsync(42, false, CancellationToken.None, async ct =>
        {
            entered.SetResult(ct);
            await release.Task.WaitAsync(TimeSpan.FromSeconds(15));
            ct.ThrowIfCancellationRequested();
        });
        try
        {
            var linkedCt = await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            background.RequestPauseForScrape();
            Assert.True(linkedCt.IsCancellationRequested);
            var quiesced = background.WaitForBackgroundQuiescenceAsync();
            Assert.False(quiesced.IsCompleted);
            release.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inflight.WaitAsync(TimeSpan.FromSeconds(15)));
            await quiesced.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            background.RequestPauseForScrape();
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task Subject_workers_wait_for_startup_readiness_before_polling()
    {
        await using var source = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=unused");
        var meta = Substitute.For<IMetaDatabase>();
        var readyGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitCalled = 0;
        Task WaitAsync(CancellationToken ct)
        {
            if (Interlocked.Increment(ref waitCalled) == 3) allWaiting.TrySetResult();
            return readyGate.Task.WaitAsync(ct);
        }

        using var reconciler = new OfflineSubjectReconciler(source, meta, new(), new BackgroundWorkCoordinator(),
            Options.Create(new OfflineSubjectSyncOptions()), NullLogger<OfflineSubjectReconciler>.Instance, waitForReady: WaitAsync);
        var store = Substitute.For<IOfflineShardBlobStore>();
        using var worker = new OfflineSubjectSyncWorker(source, null!, store, meta, new(), new BackgroundWorkCoordinator(),
            Options.Create(new OfflineSubjectSyncOptions()), NullLogger<OfflineSubjectSyncWorker>.Instance, waitForReady: WaitAsync);
        using var gc = new OfflineBlobGcWorker(new OfflineSyncRepository(source), store, [], new BackgroundWorkCoordinator(),
            Options.Create(new OfflineSyncOptions()), NullLogger<OfflineBlobGcWorker>.Instance, waitForReady: WaitAsync);

        using var cts = new CancellationTokenSource();
        await reconciler.StartAsync(cts.Token);
        await worker.StartAsync(cts.Token);
        await gc.StartAsync(cts.Token);
        try
        {
            await allWaiting.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(3, Volatile.Read(ref waitCalled));
            meta.DidNotReceive().GetPublicationPointerState();
            meta.DidNotReceive().GetPublicReadFreezeState();
        }
        finally
        {
            cts.Cancel();
            await Task.WhenAll(
                reconciler.StopAsync(CancellationToken.None),
                worker.StopAsync(CancellationToken.None),
                gc.StopAsync(CancellationToken.None)).WaitAsync(TimeSpan.FromSeconds(15));
        }
    }
}

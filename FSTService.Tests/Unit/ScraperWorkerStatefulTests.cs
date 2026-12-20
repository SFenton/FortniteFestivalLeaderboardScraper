using System.Reflection;
using FortniteFestival.Core;
using FortniteFestival.Core.Services;
using FSTService.Api;
using FSTService.Persistence;
using FSTService.Persistence.Maintenance;
using FSTService.Scraping;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Npgsql;

namespace FSTService.Tests.Unit;

/// <summary>
/// ScraperWorker tests that mutate MetaDatabase state (register users, backfill
/// state, account IDs). Separated from pure-mock tests to enable xUnit cross-class
/// parallelism.
/// </summary>
public class ScraperWorkerStatefulTests : ScraperWorkerTestBase
{
    [Fact]
    public void FailedIsolationRecordingMarksWorkerPassAsFailClosed()
    {
        var publishedScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            publishedScrapeId,
            1,
            1,
            1,
            1);
        _metaDb.PublishScrapeRun(
            publishedScrapeId,
            promoteCachedResponses: false);
        var candidateScrapeId = _metaDb.StartScrapeRun();
        _metaDb.SetPublicReadFreeze(
            true,
            candidateScrapeId,
            "publish");
        _metaDb.FailureIsolationTestHook =
            () => throw new InvalidOperationException(
                "injected durable-isolation failure");
        var worker = CreateWorker();
        var method = typeof(ScraperWorker)
            .GetMethods(
                BindingFlags.Instance
                | BindingFlags.NonPublic)
            .Single(candidate =>
                candidate.Name ==
                    "RecordFailedCandidateIsolation"
                && candidate.GetParameters().Length == 5);
        object?[] arguments =
        [
            candidateScrapeId,
            "Publication",
            "publication",
            "injected",
            true,
        ];

        var exception = Assert.Throws<TargetInvocationException>(
            () => method.Invoke(worker, arguments));

        Assert.IsType<InvalidOperationException>(
            exception.InnerException);
        Assert.True(
            _metaDb.GetPublicReadFreezeState()
                .PublicationFailureIsolationPending);
        _metaDb.FailureIsolationTestHook = null;
        _ = _metaDb.ReconcileStalePublicationCommitIntent(
            TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task CommitContentionPreservesReadyGenerationForRetry()
    {
        var publishedScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            publishedScrapeId,
            1,
            1,
            1,
            1);
        _metaDb.PublishScrapeRun(
            publishedScrapeId,
            promoteCachedResponses: false);
        var candidateScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            candidateScrapeId,
            1,
            2,
            2,
            2);
        var preparation = _metaDb.PrepareScrapePublication(
            candidateScrapeId,
            promoteCachedResponses: false);
        _metaDb.SetPublicReadFreeze(
            true,
            candidateScrapeId,
            PublicReadFreezeState
                .PublicationCommitDeferredReason);
        var worker = CreateWorker(
            publicationCommitOptions:
                new PublicationCommitOptions
                {
                    ContentionRetryAttempts = 2,
                    ContentionRetryDelayMilliseconds = 10,
                });
        var blockingIntent =
            _metaDb.BeginPublicationCommitIntent(
                candidateScrapeId);
        var method = typeof(ScraperWorker).GetMethod(
            "CommitPreparedWithContentionRetriesAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task<(PublicationPreparationResult Preparation, PublicationCommitResult Commit)>)method.Invoke(
            worker,
            [preparation, null, CancellationToken.None])!;

        await Assert.ThrowsAsync<
            PublicationCommitDeferredException>(
            async () => await task);

        Assert.Equal(
            PublicationGenerationStatus.Ready,
            _metaDb.GetPublicationGeneration(
                preparation.PublicationId)?.Status);
        Assert.Equal(
            preparation.PublicationId,
            _metaDb.GetPublicationPointerState()
                .WorkingPublicationId);
        _metaDb.RestorePublicationCommitIntent(
            blockingIntent,
            PublicReadFreezeState.NotFrozen);
        _metaDb.SetPublicReadFreeze(
            true,
            candidateScrapeId,
            PublicReadFreezeState
                .PublicationCommitDeferredReason);
        Assert.Throws<PublicationCommitBusyException>(
            () => _metaDb.StartScrapeRun());

        var retryIntent =
            _metaDb.BeginPublicationCommitIntent(
                candidateScrapeId);
        var commit =
            _metaDb.CommitPreparedScrapePublication(
                preparation,
                retryIntent);
        _metaDb.CleanupPublishedScrapePublication(
            preparation,
            commit);
        Assert.Equal(
            preparation.PublicationId,
            _metaDb.GetPublicationPointerState()
                .CurrentPublicationId);
    }

    [Fact]
    public async Task CommitDeadlineDefersWithoutResettingCutoverBudget()
    {
        var publishedScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            publishedScrapeId,
            1,
            1,
            1,
            1);
        _metaDb.PublishScrapeRun(
            publishedScrapeId,
            promoteCachedResponses: false);
        var candidateScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            candidateScrapeId,
            1,
            2,
            2,
            2);
        var preparation = _metaDb.PrepareScrapePublication(
            candidateScrapeId,
            promoteCachedResponses: false);
        _metaDb.SetPublicReadFreeze(
            true,
            candidateScrapeId,
            PublicReadFreezeState
                .PublicationCommitDeferredReason);
        var commitAttempts = 0;
        _metaDb.PublicationCommitTestHook = () =>
        {
            commitAttempts++;
            var budget = TimeSpan.FromMilliseconds(150);
            return new PublicationCommitDeadlineExceededException(
                "Injected cutover deadline.",
                budget,
                budget,
                relationLockRetries: 1);
        };

        var worker = CreateWorker(
            publicationCommitOptions:
                new PublicationCommitOptions
                {
                    ContentionRetryAttempts = 3,
                    ContentionRetryDelayMilliseconds = 500,
                    MaxExclusiveLockDurationMilliseconds = 150,
                });
        var method = typeof(ScraperWorker).GetMethod(
            "CommitPreparedWithContentionRetriesAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var task = (Task<(PublicationPreparationResult Preparation, PublicationCommitResult Commit)>)method.Invoke(
            worker,
            [preparation, null, CancellationToken.None])!;

        var exception =
            await Assert.ThrowsAsync<
                PublicationCommitDeferredException>(
                async () => await task);
        stopwatch.Stop();

        Assert.IsType<
            PublicationCommitDeadlineExceededException>(
            exception.InnerException);
        Assert.Equal(1, commitAttempts);
        Assert.True(
            stopwatch.Elapsed
            < TimeSpan.FromMilliseconds(500),
            $"Deadline deferral retried after resetting the cutover budget: {stopwatch.Elapsed}.");
        var generation = _metaDb.GetPublicationGeneration(
            preparation.PublicationId);
        Assert.True(
            generation?.Status
                == PublicationGenerationStatus.Ready,
            $"Generation status={generation?.Status}, phase={generation?.FailurePhase}, message={generation?.FailureMessage}");
        Assert.Equal(
            preparation.PublicationId,
            _metaDb.GetPublicationPointerState()
                .WorkingPublicationId);
        Assert.True(
            _metaDb.GetPublicReadFreezeState()
                .PublicationCommitDeferred);

        _metaDb.PublicationCommitTestHook = null;
        _metaDb.FailScrapeRun(
            candidateScrapeId,
            "test",
            "cleanup");
    }

    [Fact]
    public async Task CommitContentionShutdownPreservesReadyCandidate()
    {
        var publishedScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            publishedScrapeId,
            1,
            1,
            1,
            1);
        _metaDb.PublishScrapeRun(
            publishedScrapeId,
            promoteCachedResponses: false);
        var candidateScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            candidateScrapeId,
            1,
            2,
            2,
            2);
        var preparation = _metaDb.PrepareScrapePublication(
            candidateScrapeId,
            promoteCachedResponses: false);
        var blockingIntent =
            _metaDb.BeginPublicationCommitIntent(
                candidateScrapeId);
        var worker = CreateWorker(
            publicationCommitOptions:
                new PublicationCommitOptions
                {
                    ContentionRetryAttempts = 2,
                    ContentionRetryDelayMilliseconds = 10,
                });
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var method = typeof(ScraperWorker).GetMethod(
            "CommitPreparedWithContentionRetriesAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task<(PublicationPreparationResult Preparation, PublicationCommitResult Commit)>)method.Invoke(
            worker,
            [preparation, null, cancellation.Token])!;

        await Assert.ThrowsAsync<
            PublicationCommitShutdownDeferredException>(
            async () => await task);

        Assert.Equal(
            PublicationGenerationStatus.Ready,
            _metaDb.GetPublicationGeneration(
                preparation.PublicationId)?.Status);
        Assert.Equal(
            preparation.PublicationId,
            _metaDb.GetPublicationPointerState()
                .WorkingPublicationId);
        _metaDb.RestorePublicationCommitIntent(
            blockingIntent,
            PublicReadFreezeState.NotFrozen);
        _metaDb.FailScrapeRun(
            candidateScrapeId,
            "test",
            "cleanup");
    }

    [Fact]
    public async Task CommitContentionRepreparesWhenBandGenerationAdvancesAfterPreparation()
    {
        var worker = CreateWorker(
            publicationCommitOptions:
                new PublicationCommitOptions
                {
                    ContentionRetryAttempts = 2,
                    ContentionRetryDelayMilliseconds = 10,
                });

        var publishedScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            publishedScrapeId,
            1,
            1,
            1,
            1);
        _metaDb.PublishScrapeRun(
            publishedScrapeId,
            promoteCachedResponses: false);

        var candidateScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            candidateScrapeId,
            1,
            2,
            2,
            2);
        await using (var conn = await _metaFixture.DataSource.OpenConnectionAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO band_current_projection_state (
                    id,
                    current_generation,
                    candidate_generation,
                    updated_at
                )
                VALUES (TRUE, 1, 2, now())
                ON CONFLICT (id) DO UPDATE SET
                    current_generation = EXCLUDED.current_generation,
                    candidate_generation = EXCLUDED.candidate_generation,
                    updated_at = now();
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        var preparation = _metaDb.PrepareScrapePublication(
            candidateScrapeId,
            promoteCachedResponses: false);
        Assert.Equal(2, preparation.BandProjectionGeneration);

        // Simulate a band candidate generation bump after preparation but before commit.
        await using (var conn = await _metaFixture.DataSource.OpenConnectionAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                UPDATE band_current_projection_state
                SET candidate_generation = 3,
                    updated_at = now()
                WHERE id = TRUE;
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        var reprepareCalls = 0;
        Func<PublicationPreparationResult> reprepare = () =>
        {
            reprepareCalls++;
            return _metaDb.PrepareScrapePublication(
                candidateScrapeId,
                promoteCachedResponses: false);
        };
        var method = typeof(ScraperWorker).GetMethod(
            "CommitPreparedWithContentionRetriesAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task<(PublicationPreparationResult Preparation, PublicationCommitResult Commit)>)method.Invoke(
            worker,
            [preparation, reprepare, CancellationToken.None])!;

        var (effectivePreparation, commit) = await task;

        Assert.Equal(1, reprepareCalls);
        Assert.Equal(3, effectivePreparation.BandProjectionGeneration);
        Assert.Equal(
            effectivePreparation.PublicationId,
            commit.PublicationId);
        Assert.Equal(
            effectivePreparation.PublicationId,
            _metaDb.GetPublicationPointerState().CurrentPublicationId);
        await using (var conn = await _metaFixture.DataSource.OpenConnectionAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT current_generation, candidate_generation
                FROM band_current_projection_state
                WHERE id = TRUE;
                """;
            await using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(3, reader.GetInt64(0));
            Assert.True(reader.IsDBNull(1));
        }
    }

    [Fact]
    public async Task WorkerPassResumesDeferredPublicationBeforeScrapeStartingOrAllocation()
    {
        var publishedScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            publishedScrapeId,
            1,
            1,
            1,
            1);
        _metaDb.PublishScrapeRun(
            publishedScrapeId,
            promoteCachedResponses: false);
        var deferredScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            deferredScrapeId,
            1,
            2,
            2,
            2);
        var preparation = _metaDb.PrepareScrapePublication(
            deferredScrapeId,
            promoteCachedResponses: false);
        _metaDb.SetPublicReadFreeze(
            true,
            deferredScrapeId,
            PublicReadFreezeState
                .PublicationCommitDeferredReason);
        var preparedBandTable =
            BandRankingStorageNames
                .GetPreparedPublishedRankingTable(
                    preparation.PublicationId,
                    "Band_Duets");
        Assert.True(
            _metaDb.SweepPublicationBandTableOrphans()
                .Completed);
        Assert.True(RelationExists(preparedBandTable));
        var scrapeCountBefore = CountScrapeRuns();

        _metaDb.SetPublicReadFreeze(
            true,
            deferredScrapeId,
            "scrape");
        var contentionFreeze =
            _metaDb.GetPublicReadFreezeState();
        Assert.True(
            contentionFreeze.PublicationCommitDeferred
            || contentionFreeze.PublicationCommitPending);

        var worker = CreateWorker();
        var options = new ScraperOptions
        {
            DataDirectory = _tempDir,
            EnabledPhases = ScrapePhase.SoloScrape,
        };
        await InvokePrivateAsync(
            worker,
            "RunScrapePassAsync",
            _festivalService,
            options,
            CancellationToken.None);

        Assert.Equal(scrapeCountBefore, CountScrapeRuns());
        Assert.Equal(
            preparation.PublicationId,
            _metaDb.GetPublicationPointerState()
                .CurrentPublicationId);
        Assert.Null(
            _metaDb.GetPublicationPointerState()
                .WorkingPublicationId);
        Assert.False(
            _metaDb.GetPublicReadFreezeState().IsFrozen);
    }

    [Fact]
    public async Task DeferredPublicationRecoveryPersistsRetryAndDetachesCompletedScrape()
    {
        var publishedScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            publishedScrapeId,
            1,
            1,
            1,
            1);
        _metaDb.PublishScrapeRun(
            publishedScrapeId,
            promoteCachedResponses: false);
        var deferredScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            deferredScrapeId,
            1,
            2,
            2,
            2);
        _metaDb.PrepareScrapePublication(
            deferredScrapeId,
            promoteCachedResponses: false);
        _metaDb.SetPublicReadFreeze(
            true,
            deferredScrapeId,
            PublicReadFreezeState
                .PublicationCommitDeferredReason);
        var phaseProgress = new DurablePhaseProgressSink(
            _metaDb,
            new ConfigurationBuilder().Build(),
            NullLogger<DurablePhaseProgressSink>.Instance);
        var workerStatus = new WorkerStatusPublisher(
            _metaDb,
            NullLogger<WorkerStatusPublisher>.Instance,
            phaseProgress);
        var worker = CreateWorker(
            workerStatus: workerStatus);
        worker.ScoresChangedNotificationTestHook =
            _ => Task.CompletedTask;

        await InvokePrivateAsync(
            worker,
            "ResumeDeferredPublicationBeforeGatesAsync",
            CancellationToken.None);

        using (var connection =
               _metaFixture.DataSource.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT status
                FROM scrape_phase_attempts
                WHERE scrape_id = @scrapeId
                  AND phase_id = 'publication.commit'
                """;
            command.Parameters.AddWithValue(
                "scrapeId",
                deferredScrapeId);
            Assert.Equal(
                "completed",
                command.ExecuteScalar());
        }

        workerStatus.BeginOperation(
            "scrape.leaderboards",
            "Scraping leaderboard scores",
            phase: "Scraping",
            subOperation: "fetching_leaderboards");

        using (var connection =
               _metaFixture.DataSource.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT COUNT(*)
                FROM scrape_phase_attempts
                WHERE scrape_id = @scrapeId
                  AND phase_id = 'scrape.leaderboards'
                """;
            command.Parameters.AddWithValue(
                "scrapeId",
                deferredScrapeId);
            Assert.Equal(
                0L,
                command.ExecuteScalar());
        }
    }

    [Fact]
    public async Task ExecuteAsyncResumesDeferredPublicationBeforeNotificationGateAndAuthentication()
    {
        var publishedScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            publishedScrapeId,
            1,
            1,
            1,
            1);
        _metaDb.PublishScrapeRun(
            publishedScrapeId,
            promoteCachedResponses: false);
        var deferredScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            deferredScrapeId,
            1,
            2,
            2,
            2);
        var preparation = _metaDb.PrepareScrapePublication(
            deferredScrapeId,
            promoteCachedResponses: false);
        _metaDb.SetPublicReadFreeze(
            true,
            deferredScrapeId,
            PublicReadFreezeState
                .PublicationCommitDeferredReason);
        var scrapeCountBefore = CountScrapeRuns();
        var authenticationReached =
            new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
        _tokenManager.GetAccessTokenAsync(
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Assert.Equal(
                    preparation.PublicationId,
                    _metaDb.GetPublicationPointerState()
                        .CurrentPublicationId);
                authenticationReached.TrySetResult();
                return Task.FromResult<string?>(null);
            });
        var worker = CreateWorker(new ScraperOptions
        {
            DataDirectory = _tempDir,
            ScrapeInterval = TimeSpan.FromHours(1),
        });

        await worker.StartAsync(CancellationToken.None);
        await authenticationReached.Task.WaitAsync(
            TimeSpan.FromSeconds(15));
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(scrapeCountBefore, CountScrapeRuns());
        Assert.Equal(
            preparation.PublicationId,
            _metaDb.GetPublicationPointerState()
                .CurrentPublicationId);
        Assert.False(
            _metaDb.GetPublicReadFreezeState().IsFrozen);
    }

    [Fact]
    public async Task ApiOnlyWorkerKeepsDeferredPublicationAliveAcrossContentionAndRetries()
    {
        const string accountId =
            "deferred-publication-pending-rank";
        var publishedScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            publishedScrapeId,
            1,
            1,
            1,
            1);
        _metaDb.PublishScrapeRun(
            publishedScrapeId,
            promoteCachedResponses: false);
        _metaDb.RegisterUser(
            "deferred-publication-device",
            accountId);
        _metaDb.EnqueueBackfill(accountId, 1);
        _metaDb.StartBackfill(accountId);
        _metaDb.CompleteBackfill(
            accountId,
            rankingsPending: true);
        var rankingsInputCutoffUtc =
            DateTime.UtcNow.AddSeconds(1);
        var deferredScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            deferredScrapeId,
            1,
            2,
            2,
            2);
        var preparation = _metaDb.PrepareScrapePublication(
            deferredScrapeId,
            promoteCachedResponses: false,
            rankingsInputCutoffUtc:
                rankingsInputCutoffUtc);
        _metaDb.SetPublicReadFreeze(
            true,
            deferredScrapeId,
            PublicReadFreezeState
                .PublicationCommitDeferredReason);
        var worker = CreateWorker(
            new ScraperOptions
            {
                ApiOnly = true,
                DataDirectory = _tempDir,
            },
            new PublicationCommitOptions
            {
                ContentionRetryAttempts = 2,
                ContentionRetryDelayMilliseconds = 10,
            });
        using var readConnection =
            _metaFixture.DataSource.OpenConnection();
        using var readTransaction =
            readConnection.BeginTransaction();
        using (var sharedLock = readConnection.CreateCommand())
        {
            sharedLock.Transaction = readTransaction;
            sharedLock.CommandText =
                "SELECT pg_advisory_xact_lock_shared(@lockKey)";
            sharedLock.Parameters.AddWithValue(
                "lockKey",
                PublicationGenerationSchema.AdvisoryLockKey);
            sharedLock.ExecuteNonQuery();
        }
        await worker.StartAsync(CancellationToken.None);
        await Task.Delay(TimeSpan.FromSeconds(1));
        var cycleOwner = GetPublicationCommitIntentOwner();
        Assert.False(string.IsNullOrWhiteSpace(cycleOwner));
        // A deferred cycle releases its owner and the next resume
        // acquires a fresh one; only require one durable owner per
        // pending cycle so slow runners that reach the next resume
        // inside the sampling window do not fail spuriously.
        var deferredSinceOwnerObserved = false;
        for (var sample = 0; sample < 20; sample++)
        {
            var sampledState =
                _metaDb.GetPublicReadFreezeState();
            Assert.True(
                sampledState.PublicationCommitPending
                || sampledState.PublicationCommitDeferred);
            if (sampledState.PublicationCommitDeferred)
            {
                deferredSinceOwnerObserved = true;
            }
            else
            {
                var sampledOwner =
                    GetPublicationCommitIntentOwner();
                if (string.IsNullOrWhiteSpace(sampledOwner))
                {
                    // Deferred between the state and owner reads.
                    deferredSinceOwnerObserved = true;
                }
                else
                {
                    if (deferredSinceOwnerObserved)
                    {
                        cycleOwner = sampledOwner;
                        deferredSinceOwnerObserved = false;
                    }

                    Assert.Equal(cycleOwner, sampledOwner);
                }
            }
            await Task.Delay(250);
        }

        Assert.Equal(
            PublicationGenerationStatus.Ready,
            _metaDb.GetPublicationGeneration(
                preparation.PublicationId)?.Status);
        var contentionFreeze =
            _metaDb.GetPublicReadFreezeState();
        Assert.True(
            contentionFreeze.PublicationCommitPending
            || contentionFreeze.PublicationCommitDeferred);
        _lifetime.DidNotReceive().StopApplication();
        await _tokenManager.DidNotReceive()
            .GetAccessTokenAsync(Arg.Any<CancellationToken>());

        readTransaction.Commit();
        await WaitUntilAsync(
            () => _metaDb.GetPublicationPointerState()
                .CurrentPublicationId ==
                preparation.PublicationId,
            TimeSpan.FromSeconds(15));
        await worker.StopAsync(CancellationToken.None);

        Assert.False(
            _metaDb.GetPublicReadFreezeState().IsFrozen);
        Assert.False(
            _metaDb.GetBackfillStatus(accountId)
                ?.RankingsPending);
    }

    [Fact]
    public async Task DeferredPreparationTransientReadFailurePreservesReadyCandidate()
    {
        var publishedScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            publishedScrapeId,
            1,
            1,
            1,
            1);
        _metaDb.PublishScrapeRun(
            publishedScrapeId,
            promoteCachedResponses: false);
        var deferredScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            deferredScrapeId,
            1,
            2,
            2,
            2);
        var preparation = _metaDb.PrepareScrapePublication(
            deferredScrapeId,
            promoteCachedResponses: false);
        _metaDb.SetPublicReadFreeze(
            true,
            deferredScrapeId,
            PublicReadFreezeState
                .PublicationCommitDeferredReason);
        _metaDb.DeferredPreparationReadTestHook =
            () => new NpgsqlException(
                "injected transient pool failure");
        var worker = CreateWorker();
        var method = typeof(ScraperWorker).GetMethod(
            "TryResumeDeferredPublicationAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task =
            (Task<DeferredPublicationResumeOutcome>)method.Invoke(
                worker,
                [CancellationToken.None])!;

        var outcome = await task;

        Assert.True(outcome.Handled);
        Assert.False(outcome.Published);
        Assert.Equal(
            PublicationGenerationStatus.Ready,
            _metaDb.GetPublicationGeneration(
                preparation.PublicationId)?.Status);
        Assert.Equal(
            preparation.PublicationId,
            _metaDb.GetPublicationPointerState()
                .WorkingPublicationId);
        Assert.True(
            _metaDb.GetPublicReadFreezeState()
                .PublicationCommitDeferred);
        _metaDb.DeferredPreparationReadTestHook = null;
        _metaDb.FailScrapeRun(
            deferredScrapeId,
            "test",
            "cleanup");
    }

    [Fact]
    public async Task DeferredReadyCandidateWithImpossibleRankingIsFailedNotPublished()
    {
        var (publishedScrapeId, deferredScrapeId, preparation) =
            PrepareDeferredCandidate();
        // A candidate prepared before the relocated check, or whose rankings
        // changed later, must still be verified before its deferred commit.
        ExecuteSql(
            """
            INSERT INTO account_rankings (
                account_id, instrument, songs_played, total_charted_songs, coverage,
                raw_skill_rating, adjusted_skill_rating, adjusted_skill_rank,
                weighted_rating, weighted_rank, fc_rate, fc_rate_rank,
                total_score, total_score_rank, max_score_percent, max_score_percent_rank,
                avg_accuracy, full_combo_count, avg_stars, best_rank, avg_rank, computed_at)
            VALUES ('impossible', 'Solo_Guitar', 6, 5, 1.2, 0.5, 0.5, 1, 0.5, 1,
                    0.2, 1, 100, 1, 0.9, 1, 0.9, 1, 5, 1, 1, now())
            """);

        var outcome = await ResumeDeferredPublicationAsync();

        Assert.True(outcome.Handled);
        Assert.False(outcome.Published);
        Assert.Contains("impossible account ranking denominator", outcome.Detail);
        Assert.Equal(
            publishedScrapeId,
            _metaDb.GetPublicationPointerState().PublishedScrapeId);
        Assert.NotEqual(
            PublicationGenerationStatus.Current,
            _metaDb.GetPublicationGeneration(preparation.PublicationId)?.Status);
        Assert.Equal("failed", ScrapeStatus(deferredScrapeId));
    }

    [Fact]
    public async Task DeferredRankingVerificationTransientFailurePreservesReadyCandidate()
    {
        var (_, deferredScrapeId, preparation) = PrepareDeferredCandidate();
        ExecuteSql("ALTER TABLE solo_family_rankings RENAME TO solo_family_rankings_hidden");
        try
        {
            var outcome = await ResumeDeferredPublicationAsync();

            Assert.True(outcome.Handled);
            Assert.False(outcome.Published);
            Assert.Contains("retry scheduled", outcome.Detail);
        }
        finally
        {
            ExecuteSql("ALTER TABLE solo_family_rankings_hidden RENAME TO solo_family_rankings");
        }

        Assert.Equal(
            PublicationGenerationStatus.Ready,
            _metaDb.GetPublicationGeneration(preparation.PublicationId)?.Status);
        Assert.Equal(
            preparation.PublicationId,
            _metaDb.GetPublicationPointerState().WorkingPublicationId);
        Assert.True(_metaDb.GetPublicReadFreezeState().PublicationCommitDeferred);
        Assert.NotEqual("failed", ScrapeStatus(deferredScrapeId));
        _metaDb.FailScrapeRun(deferredScrapeId, "test", "cleanup");
    }

    private (long PublishedScrapeId, long DeferredScrapeId, PublicationPreparationResult Preparation)
        PrepareDeferredCandidate()
    {
        var publishedScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(publishedScrapeId, 1, 1, 1, 1);
        _metaDb.PublishScrapeRun(publishedScrapeId, promoteCachedResponses: false);
        var deferredScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(deferredScrapeId, 1, 2, 2, 2);
        var preparation = _metaDb.PrepareScrapePublication(
            deferredScrapeId,
            promoteCachedResponses: false);
        _metaDb.SetPublicReadFreeze(
            true,
            deferredScrapeId,
            PublicReadFreezeState.PublicationCommitDeferredReason);
        return (publishedScrapeId, deferredScrapeId, preparation);
    }

    private async Task<DeferredPublicationResumeOutcome> ResumeDeferredPublicationAsync()
    {
        var worker = CreateWorker();
        var method = typeof(ScraperWorker).GetMethod(
            "TryResumeDeferredPublicationAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        return await (Task<DeferredPublicationResumeOutcome>)method.Invoke(
            worker,
            [CancellationToken.None])!;
    }

    private void ExecuteSql(string sql)
    {
        using var connection = _metaFixture.DataSource.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private string? ScrapeStatus(long scrapeId)
    {
        using var connection = _metaFixture.DataSource.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT status FROM scrape_log WHERE id = @id";
        command.Parameters.AddWithValue("id", checked((int)scrapeId));
        return command.ExecuteScalar() as string;
    }

    [Fact]
    public async Task DeferredResumeShutdownPreservesReadyCandidate()
    {
        var publishedScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            publishedScrapeId,
            1,
            1,
            1,
            1);
        _metaDb.PublishScrapeRun(
            publishedScrapeId,
            promoteCachedResponses: false);
        var deferredScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            deferredScrapeId,
            1,
            2,
            2,
            2);
        var preparation = _metaDb.PrepareScrapePublication(
            deferredScrapeId,
            promoteCachedResponses: false);
        _metaDb.SetPublicReadFreeze(
            true,
            deferredScrapeId,
            PublicReadFreezeState
                .PublicationCommitDeferredReason);
        var worker = CreateWorker(
            publicationCommitOptions:
                new PublicationCommitOptions
                {
                    ContentionRetryAttempts = 1,
                    ContentionRetryDelayMilliseconds = 10,
                });
        using var readConnection =
            _metaFixture.DataSource.OpenConnection();
        using var readTransaction =
            readConnection.BeginTransaction();
        using (var sharedLock = readConnection.CreateCommand())
        {
            sharedLock.Transaction = readTransaction;
            sharedLock.CommandText =
                "SELECT pg_advisory_xact_lock_shared(@lockKey)";
            sharedLock.Parameters.AddWithValue(
                "lockKey",
                PublicationGenerationSchema.AdvisoryLockKey);
            sharedLock.ExecuteNonQuery();
        }
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var method = typeof(ScraperWorker).GetMethod(
            "TryResumeDeferredPublicationAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task =
            (Task<DeferredPublicationResumeOutcome>)method.Invoke(
                worker,
                [cancellation.Token])!;

        var outcome = await task;

        Assert.True(outcome.Handled);
        Assert.False(outcome.Published);
        Assert.Equal(
            PublicationGenerationStatus.Ready,
            _metaDb.GetPublicationGeneration(
                preparation.PublicationId)?.Status);
        Assert.Equal(
            preparation.PublicationId,
            _metaDb.GetPublicationPointerState()
                .WorkingPublicationId);
        readTransaction.Commit();
        _metaDb.FailScrapeRun(
            deferredScrapeId,
            "test",
            "cleanup");
    }

    [Fact]
    public async Task DeferredPreparationCorruptionIsIsolatedAndCleaned()
    {
        var publishedScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            publishedScrapeId,
            1,
            1,
            1,
            1);
        _metaDb.PublishScrapeRun(
            publishedScrapeId,
            promoteCachedResponses: false);
        var deferredScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            deferredScrapeId,
            1,
            2,
            2,
            2);
        var preparation = _metaDb.PrepareScrapePublication(
            deferredScrapeId,
            promoteCachedResponses: false);
        _metaDb.SetPublicReadFreeze(
            true,
            deferredScrapeId,
            PublicReadFreezeState
                .PublicationCommitDeferredReason);
        using (var connection =
               _metaFixture.DataSource.OpenConnection())
        using (var corrupt = connection.CreateCommand())
        {
            corrupt.CommandText = """
                UPDATE publication_generations
                SET metadata = '{}'::jsonb
                WHERE publication_id = @publicationId
                """;
            corrupt.Parameters.AddWithValue(
                "publicationId",
                preparation.PublicationId);
            corrupt.ExecuteNonQuery();
        }
        var worker = CreateWorker();
        var method = typeof(ScraperWorker).GetMethod(
            "TryResumeDeferredPublicationAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task =
            (Task<DeferredPublicationResumeOutcome>)method.Invoke(
                worker,
                [CancellationToken.None])!;

        var outcome = await task;

        Assert.True(outcome.Handled);
        Assert.False(outcome.Published);
        Assert.Equal(
            PublicationGenerationStatus.Failed,
            _metaDb.GetPublicationGeneration(
                preparation.PublicationId)?.Status);
        Assert.Null(
            _metaDb.GetPublicationPointerState()
                .WorkingPublicationId);
    }

    [Fact]
    public async Task DeferredPostCommitBroadcastFailureDoesNotIsolatePublishedScrape()
    {
        var publishedScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            publishedScrapeId,
            1,
            1,
            1,
            1);
        _metaDb.PublishScrapeRun(
            publishedScrapeId,
            promoteCachedResponses: false);
        var deferredScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            deferredScrapeId,
            1,
            2,
            2,
            2);
        var preparation = _metaDb.PrepareScrapePublication(
            deferredScrapeId,
            promoteCachedResponses: false);
        _metaDb.SetPublicReadFreeze(
            true,
            deferredScrapeId,
            PublicReadFreezeState
                .PublicationCommitDeferredReason);
        var worker = CreateWorker();
        worker.ScoresChangedNotificationTestHook =
            _ => Task.FromException(
                new NpgsqlException(
                    "injected post-commit broadcast failure"));
        var method = typeof(ScraperWorker).GetMethod(
            "TryResumeDeferredPublicationAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task =
            (Task<DeferredPublicationResumeOutcome>)method.Invoke(
                worker,
                [CancellationToken.None])!;

        var outcome = await task;

        Assert.True(outcome.Published);
        Assert.Equal(
            preparation.PublicationId,
            _metaDb.GetPublicationPointerState()
                .CurrentPublicationId);
        Assert.Null(
            _metaDb.GetPublicationPointerState()
                .WorkingPublicationId);
        Assert.Equal(
            PublicationGenerationStatus.Current,
            _metaDb.GetPublicationGeneration(
                preparation.PublicationId)?.Status);
        Assert.Equal(
            "completed",
            _metaDb.GetScrapeResumeState(
                deferredScrapeId)?.Status);
        Assert.False(
            _metaDb.GetFailedCandidateReadIsolationState()
                .IsFrozen);
        Assert.False(
            _metaDb.GetPublicReadFreezeState().IsFrozen);
    }

    [Fact]
    public async Task DeferredNonContentionCommitFailureUsesOwnedIntentForDurableIsolation()
    {
        var publishedScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            publishedScrapeId,
            1,
            1,
            1,
            1);
        _metaDb.PublishScrapeRun(
            publishedScrapeId,
            promoteCachedResponses: false);
        var deferredScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            deferredScrapeId,
            1,
            2,
            2,
            2);
        var preparation = _metaDb.PrepareScrapePublication(
            deferredScrapeId,
            promoteCachedResponses: false);
        _metaDb.SetPublicReadFreeze(
            true,
            deferredScrapeId,
            PublicReadFreezeState
                .PublicationCommitDeferredReason);
        var worker = CreateWorker();
        DropRelation(
            BandRankingStorageNames
                .GetPreparedPublishedRankingTable(
                    preparation.PublicationId,
                    "Band_Duets"));
        var method = typeof(ScraperWorker).GetMethod(
            "TryResumeDeferredPublicationAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task =
            (Task<DeferredPublicationResumeOutcome>)method.Invoke(
                worker,
                [CancellationToken.None])!;

        var outcome = await task;

        Assert.True(outcome.Handled);
        Assert.False(outcome.Published);
        Assert.Equal(
            PublicationGenerationStatus.Failed,
            _metaDb.GetPublicationGeneration(
                preparation.PublicationId)?.Status);
        Assert.Null(
            _metaDb.GetPublicationPointerState()
                .WorkingPublicationId);
        Assert.False(
            _metaDb.GetPublicReadFreezeState().IsFrozen);
        Assert.True(
            _metaDb.GetFailedCandidateReadIsolationState()
                .IsFrozen);
    }

    [Fact]
    public async Task DeferredNonContentionDualIsolationFailureKeepsOwnedLatchForApi()
    {
        var publishedScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            publishedScrapeId,
            1,
            1,
            1,
            1);
        _metaDb.PublishScrapeRun(
            publishedScrapeId,
            promoteCachedResponses: false);
        var deferredScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            deferredScrapeId,
            1,
            2,
            2,
            2);
        var preparation = _metaDb.PrepareScrapePublication(
            deferredScrapeId,
            promoteCachedResponses: false);
        _metaDb.SetPublicReadFreeze(
            true,
            deferredScrapeId,
            PublicReadFreezeState
                .PublicationCommitDeferredReason);
        var worker = CreateWorker();
        var apiGate = new PublicReadGateService(
            _metaDb,
            NullLogger<PublicReadGateService>.Instance);
        _metaDb.FailureIsolationTestHook =
            () => throw new NpgsqlException(
                "injected durable isolation failure");
        _metaDb.IsolationPendingTransitionTestHook =
            () => throw new NpgsqlException(
                "injected pending transition failure");
        CreatePublicationCommitFailureTrigger(
            "deferred_dual_failure");
        try
        {
            var method = typeof(ScraperWorker).GetMethod(
                "TryResumeDeferredPublicationAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var task =
                (Task<DeferredPublicationResumeOutcome>)method.Invoke(
                    worker,
                    [CancellationToken.None])!;

            var outcome = await task;

            Assert.True(outcome.Handled);
            Assert.False(outcome.Published);
            Assert.Equal(
                PublicationGenerationStatus.Ready,
                _metaDb.GetPublicationGeneration(
                    preparation.PublicationId)?.Status);
            Assert.True(
                _metaDb.GetPublicReadFreezeState()
                    .PublicationCommitPending);
            Assert.True(apiGate.GetState().PublicationCommitPending);
            Assert.True(apiGate.RequiresCachedReads);
        }
        finally
        {
            DropPublicationCommitFailureTrigger(
                "deferred_dual_failure");
            _metaDb.FailureIsolationTestHook = null;
            _metaDb.IsolationPendingTransitionTestHook = null;
            using var connection =
                _metaFixture.DataSource.OpenConnection();
            using var stale = connection.CreateCommand();
            stale.CommandText = """
                UPDATE scrape_publication_state
                SET publication_commit_intent_heartbeat_at =
                    now() - interval '5 minutes'
                WHERE id = TRUE
                """;
            stale.ExecuteNonQuery();
            _ = _metaDb.ReconcileStalePublicationCommitIntent(
                TimeSpan.FromSeconds(1));
        }
    }

    [Fact]
    public async Task NotificationGateRetriesTransientFreezeProbeFailure()
    {
        var attempts = 0;
        _metaDb.PublicReadFreezeReadTestHook = () =>
            Interlocked.Increment(ref attempts) == 1
                ? new NpgsqlException(
                    "injected transient freeze probe failure")
                : null;
        var worker = CreateWorker(
            publicationCommitOptions:
                new PublicationCommitOptions
                {
                    NotificationRecoveryRetrySeconds = 1,
                });
        var method = typeof(ScraperWorker).GetMethod(
            "EnsureImprovementNotificationsCompleteBeforeNextScrapeAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task)method.Invoke(
            worker,
            [CancellationToken.None])!;

        await task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(attempts >= 2);
        _metaDb.PublicReadFreezeReadTestHook = null;
    }

    [Fact]
    public async Task ExecuteAsync_RecoversPendingNotificationsBeforeAuthenticationFailure()
    {
        var scrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(scrapeId, 1, 10, 1, 100);
        _metaDb.PublishScrapeRun(
            scrapeId,
            promoteCachedResponses: false,
            queueImprovementNotifications: true,
            improvementNotificationProjectionScopes: []);

        var authenticationAttempted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _tokenManager.GetAccessTokenAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                authenticationAttempted.TrySetResult();
                return Task.FromResult<string?>(null);
            });
        _tokenManager.PerformDeviceCodeSetupAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(false));

        var worker = CreateWorker(new ScraperOptions
        {
            DataDirectory = _tempDir,
            RunOnce = true,
        });

        await worker.StartAsync(CancellationToken.None);
        await authenticationAttempted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await worker.StopAsync(CancellationToken.None);

        var notifications = new ImprovementNotificationService(
            _metaFixture.DataSource,
            Substitute.For<Microsoft.Extensions.Logging.ILogger<ImprovementNotificationService>>());
        var status = notifications.GetPublicationStatus();
        Assert.Equal("completed", status.MarkerStatus);
        Assert.Equal(scrapeId, status.MarkerScrapeId);
    }

    [Fact]
    public async Task ExecuteAsync_RestartDuringFrozenAcquisition_AbandonsCandidateRecoversNotificationsAndStartsNextScrape()
    {
        var retainedScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(retainedScrapeId, 1, 10, 1, 100);
        _metaDb.PublishScrapeRun(retainedScrapeId, promoteCachedResponses: false);
        var publishedScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(publishedScrapeId, 1, 10, 1, 100);
        _metaDb.PublishScrapeRun(
            publishedScrapeId,
            promoteCachedResponses: false,
            queueImprovementNotifications: true,
            improvementNotificationProjectionScopes: []);

        // The previous worker froze reads, allocated a candidate and was stopped mid-acquisition
        // without running its cleanup, leaving the phase running under its own instance id.
        const string oldWorkerInstanceId = "old-host:1:stopped-mid-acquisition";
        var stoppedAt = DateTime.UtcNow.AddMinutes(-15);
        _metaDb.SetPublicReadFreeze(true, reason: "scrape");
        var candidateScrapeId = _metaDb.StartScrapeRun();
        _metaDb.StartScrapePhaseAttempt(new ScrapePhaseAttemptStart(
            candidateScrapeId,
            InterruptedAcquisitionNormalizationCommand.AcquisitionPhaseId,
            "scrape.update",
            100,
            "fst.scrape-plan.v2",
            oldWorkerInstanceId,
            "fetching_leaderboards",
            "running",
            "leaderboards",
            10,
            100,
            true,
            10,
            "indeterminate",
            null, null, null, null, null, null,
            stoppedAt.AddMinutes(-5),
            stoppedAt,
            stoppedAt,
            "build-test",
            "config-test"));
        _metaDb.UpsertWorkerHeartbeat(
            WorkerStatusPublisher.ScraperWorkerKey,
            "running",
            "scraper",
            oldWorkerInstanceId,
            stoppedAt.AddMinutes(-20),
            stoppedAt,
            "Scraping");
        using (var conn = _metaFixture.DataSource.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "UPDATE scrape_publication_state SET public_reads_frozen_at = @frozenAt WHERE id = TRUE";
            cmd.Parameters.AddWithValue("frozenAt", stoppedAt.AddMinutes(-5));
            cmd.ExecuteNonQuery();
        }
        var frozen = _metaDb.GetPublicReadFreezeState();
        Assert.True(frozen.IsFrozen);
        Assert.Equal("scrape", frozen.Reason);
        Assert.Equal(publishedScrapeId, frozen.ScrapeId);

        var nextScrapeStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenRequests = 0;
        _tokenManager.GetAccessTokenAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                // First request authenticates the worker; the second is the next scrape pass.
                if (Interlocked.Increment(ref tokenRequests) == 1)
                    return Task.FromResult<string?>("token");
                nextScrapeStarted.TrySetResult();
                return Task.FromResult<string?>(null);
            });

        var workerStatus = new WorkerStatusPublisher(
            _metaDb,
            NullLogger<WorkerStatusPublisher>.Instance);
        var worker = CreateWorker(
            new ScraperOptions
            {
                DataDirectory = _tempDir,
                ScrapeInterval = TimeSpan.FromHours(1),
            },
            publicationCommitOptions: new PublicationCommitOptions
            {
                NotificationRecoveryRetrySeconds = 1,
            },
            workerStatus: workerStatus);

        await worker.StartAsync(CancellationToken.None);
        await nextScrapeStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await worker.StopAsync(CancellationToken.None);

        Assert.False(_metaDb.GetPublicReadFreezeState().IsFrozen);
        var pointer = _metaDb.GetPublicationPointerState();
        Assert.Equal(publishedScrapeId, pointer.PublishedScrapeId);
        Assert.Null(pointer.WorkingPublicationId);
        Assert.True(_metaDb
            .GetActiveScrapeFailureIsolationReadiness(candidateScrapeId, publishedScrapeId)
            .PublicationIsolationComplete);
        using (var conn = _metaFixture.DataSource.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT scrape.failure_phase, attempt.status
                FROM scrape_log scrape
                JOIN scrape_phase_attempts attempt ON attempt.scrape_id = scrape.id
                WHERE scrape.id = @scrapeId AND scrape.status = 'failed'
                """;
            cmd.Parameters.AddWithValue("scrapeId", (int)candidateScrapeId);
            using var reader = cmd.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal(MetaDatabase.StartupFrozenAcquisitionAbandonmentPhase, reader.GetString(0));
            Assert.Equal("failed", reader.GetString(1));
        }

        var notifications = new ImprovementNotificationService(
            _metaFixture.DataSource,
            Substitute.For<Microsoft.Extensions.Logging.ILogger<ImprovementNotificationService>>());
        var status = notifications.GetPublicationStatus();
        Assert.Equal("completed", status.MarkerStatus);
        Assert.Equal(publishedScrapeId, status.MarkerScrapeId);

        var nextScrapeId = _metaDb.StartScrapeRun();
        Assert.True(nextScrapeId > candidateScrapeId);
        Assert.Equal(
            _metaDb.GetPublicationGenerationForScrape(nextScrapeId)!.PublicationId,
            _metaDb.GetPublicationPointerState().WorkingPublicationId);
    }

    [Fact]
    public async Task RetentionSafePoint_DisabledPlannerIsNotInvoked()
    {
        var planner =
            Substitute.For<
                ISnapshotGenerationRetentionPlanner>();
        planner.IsEnabled.Returns(false);
        var worker = CreateWorker(
            snapshotGenerationRetentionPlanner: planner);

        var result = await InvokePrivateAsync<
            SnapshotGenerationRetentionPlanResult?>(
            worker,
            "TryRunSnapshotGenerationRetentionSafePointAsync",
            new PendingSnapshotGenerationRetentionSafePoint(
                1308,
                9000),
            CancellationToken.None);

        Assert.Null(result);
        _ = planner.DidNotReceiveWithAnyArgs()
            .PlanAsync(default!, default);
    }

    [Fact]
    public async Task RetentionSafePoint_PassesTerminalWorkerEvidence()
    {
        var planner =
            Substitute.For<
                ISnapshotGenerationRetentionPlanner>();
        planner.IsEnabled.Returns(true);
        planner.PlanAsync(
                Arg.Any<
                    SnapshotGenerationRetentionPlanRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new SnapshotGenerationRetentionPlanResult(
                    SnapshotGenerationRetentionPlanDisposition.Observed,
                    1,
                    "observed",
                    new string('a', 64),
                    new string('b', 64),
                    1,
                    0,
                    0,
                    1,
                    OracleAgreement: true,
                    Retryable: false));
        var worker = CreateWorker(
            snapshotGenerationRetentionPlanner: planner);
        worker.ScoresChangedNotificationTestHook =
            _ => Task.CompletedTask;
        await InvokePrivateAsync(
            worker,
            "NotifyScoresChangedAfterPublicationAsync",
            (long?)1308);

        var result = await InvokePrivateAsync<
            SnapshotGenerationRetentionPlanResult?>(
            worker,
            "TryRunSnapshotGenerationRetentionSafePointAsync",
            new PendingSnapshotGenerationRetentionSafePoint(
                1308,
                9000),
            CancellationToken.None);

        Assert.NotNull(result);
        await planner.Received(1).PlanAsync(
            Arg.Is<SnapshotGenerationRetentionPlanRequest>(
                request =>
                    request.TriggerScrapeId == 1308
                    && request.TriggerPublicationId == 9000
                    && request.BroadcastCompletedScrapeId ==
                        1308
                    && request.BackgroundWorkQuiesced
                    && request.SafePointKind ==
                        SnapshotGenerationRetentionContract
                            .TerminalWorkerSafePoint),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RetentionSafePoint_PropagatesCancellation()
    {
        var planner =
            Substitute.For<
                ISnapshotGenerationRetentionPlanner>();
        planner.IsEnabled.Returns(true);
        planner.PlanAsync(
                Arg.Any<
                    SnapshotGenerationRetentionPlanRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(call => Task.FromCanceled<
                SnapshotGenerationRetentionPlanResult>(
                call.ArgAt<CancellationToken>(1)));
        var worker = CreateWorker(
            snapshotGenerationRetentionPlanner: planner);
        using var cancellation =
            new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => InvokePrivateAsync<
                SnapshotGenerationRetentionPlanResult?>(
                worker,
                "TryRunSnapshotGenerationRetentionSafePointAsync",
                new PendingSnapshotGenerationRetentionSafePoint(
                    1308,
                    9000),
                cancellation.Token));
    }

    [Fact]
    public async Task RetentionSafePoint_UnexpectedFailureRemainsRetryable()
    {
        var planner =
            Substitute.For<
                ISnapshotGenerationRetentionPlanner>();
        planner.IsEnabled.Returns(true);
        planner.PlanAsync(
                Arg.Any<
                    SnapshotGenerationRetentionPlanRequest>(),
                Arg.Any<CancellationToken>())
            .Returns<Task<SnapshotGenerationRetentionPlanResult>>(
                _ => throw new InvalidOperationException(
                    "injected invocation failure"));
        var worker = CreateWorker(
            snapshotGenerationRetentionPlanner: planner);

        var result = await InvokePrivateAsync<
            SnapshotGenerationRetentionPlanResult?>(
            worker,
            "TryRunSnapshotGenerationRetentionSafePointAsync",
            new PendingSnapshotGenerationRetentionSafePoint(
                1308,
                9000),
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.True(result!.Retryable);
        Assert.Null(result.CycleId);
    }

    [Fact]
    public async Task RetentionSafePointRetriesMissingBroadcastBeforePersisting()
    {
        var planner =
            Substitute.For<
                ISnapshotGenerationRetentionPlanner>();
        planner.IsEnabled.Returns(true);
        var requests =
            new List<
                SnapshotGenerationRetentionPlanRequest>();
        planner.PlanAsync(
                Arg.Any<
                    SnapshotGenerationRetentionPlanRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.ArgAt<
                    SnapshotGenerationRetentionPlanRequest>(0);
                requests.Add(request);
                return Task.FromResult(
                    requests.Count == 1
                        ? new SnapshotGenerationRetentionPlanResult(
                            SnapshotGenerationRetentionPlanDisposition
                                .Deferred,
                            null,
                            "scores_changed_broadcast_incomplete: retry",
                            null,
                            null,
                            0,
                            0,
                            0,
                            0,
                            OracleAgreement: false,
                            Retryable: true)
                        : new SnapshotGenerationRetentionPlanResult(
                            SnapshotGenerationRetentionPlanDisposition
                                .Observed,
                            1,
                            "observed",
                            new string('a', 64),
                            new string('b', 64),
                            0,
                            0,
                            0,
                            0,
                            OracleAgreement: true,
                            Retryable: false));
            });
        var broadcastCount = 0;
        var worker = CreateWorker(
            snapshotGenerationRetentionPlanner: planner);
        worker.ScoresChangedNotificationTestHook =
            _ =>
            {
                broadcastCount++;
                return Task.CompletedTask;
            };

        var result = await InvokePrivateAsync<
            SnapshotGenerationRetentionPlanResult?>(
            worker,
            "TryRunSnapshotGenerationRetentionSafePointAsync",
            new PendingSnapshotGenerationRetentionSafePoint(
                1308,
                9008),
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(
            SnapshotGenerationRetentionPlanDisposition.Observed,
            result!.Disposition);
        Assert.Equal(1, broadcastCount);
        Assert.Equal(2, requests.Count);
        Assert.Null(
            requests[0].BroadcastCompletedScrapeId);
        Assert.Equal(
            1308,
            requests[1].BroadcastCompletedScrapeId);
    }

    [Fact]
    public async Task RetentionSafePointQueuePreservesRetryBeforeLaterPublication()
    {
        var planner =
            Substitute.For<
                ISnapshotGenerationRetentionPlanner>();
        planner.IsEnabled.Returns(true);
        var requests =
            new List<
                SnapshotGenerationRetentionPlanRequest>();
        var attempt = 0;
        planner.PlanAsync(
                Arg.Any<
                    SnapshotGenerationRetentionPlanRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.ArgAt<
                    SnapshotGenerationRetentionPlanRequest>(0);
                requests.Add(request);
                attempt++;
                return Task.FromResult(
                    attempt == 1
                        ? new SnapshotGenerationRetentionPlanResult(
                            SnapshotGenerationRetentionPlanDisposition
                                .Deferred,
                            null,
                            "retry",
                            null,
                            null,
                            0,
                            0,
                            0,
                            0,
                            OracleAgreement: false,
                            Retryable: true)
                        : new SnapshotGenerationRetentionPlanResult(
                            SnapshotGenerationRetentionPlanDisposition
                                .Observed,
                            attempt,
                            "observed",
                            new string('a', 64),
                            new string('b', 64),
                            0,
                            0,
                            0,
                            0,
                            OracleAgreement: true,
                            Retryable: false));
            });
        var worker = CreateWorker(
            snapshotGenerationRetentionPlanner: planner);
        worker.ScoresChangedNotificationTestHook =
            _ => Task.CompletedTask;
        var enqueue = typeof(ScraperWorker).GetMethod(
            "EnqueueSnapshotGenerationRetentionSafePoint",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        enqueue.Invoke(
            worker,
            [
                new PendingSnapshotGenerationRetentionSafePoint(
                    1308,
                    9008),
            ]);
        enqueue.Invoke(
            worker,
            [
                new PendingSnapshotGenerationRetentionSafePoint(
                    1309,
                    9009),
            ]);

        var firstCompleted = await InvokePrivateAsync<bool>(
            worker,
            "TryProcessNextSnapshotGenerationRetentionSafePointAsync",
            CancellationToken.None);
        var retryCompleted = await InvokePrivateAsync<bool>(
            worker,
            "TryProcessNextSnapshotGenerationRetentionSafePointAsync",
            CancellationToken.None);
        var laterCompleted = await InvokePrivateAsync<bool>(
            worker,
            "TryProcessNextSnapshotGenerationRetentionSafePointAsync",
            CancellationToken.None);

        Assert.False(firstCompleted);
        Assert.True(retryCompleted);
        Assert.True(laterCompleted);
        Assert.Equal(0, worker.PendingRetentionSafePointCount);
        Assert.Equal(
            [1308, 1308, 1309],
            requests.Select(static request =>
                request.TriggerScrapeId));
    }

    [Fact]
    public async Task TerminalBlockedSafePointAdvancesToLaterPublication()
    {
        var planner =
            Substitute.For<
                ISnapshotGenerationRetentionPlanner>();
        planner.IsEnabled.Returns(true);
        var requests =
            new List<
                SnapshotGenerationRetentionPlanRequest>();
        planner.PlanAsync(
                Arg.Any<
                    SnapshotGenerationRetentionPlanRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.ArgAt<
                    SnapshotGenerationRetentionPlanRequest>(0);
                requests.Add(request);
                return Task.FromResult(
                    new SnapshotGenerationRetentionPlanResult(
                        request.TriggerScrapeId == 1308
                            ? SnapshotGenerationRetentionPlanDisposition
                                .Blocked
                            : SnapshotGenerationRetentionPlanDisposition
                                .Observed,
                        request.TriggerScrapeId,
                        request.TriggerScrapeId == 1308
                            ? "registration_backfill_terminal_error"
                            : "observed",
                        new string('a', 64),
                        new string('b', 64),
                        0,
                        0,
                        request.TriggerScrapeId == 1308 ? 1 : 0,
                        0,
                        OracleAgreement: true,
                        Retryable: false));
            });
        var worker = CreateWorker(
            snapshotGenerationRetentionPlanner: planner);
        worker.ScoresChangedNotificationTestHook =
            _ => Task.CompletedTask;
        var enqueue = typeof(ScraperWorker).GetMethod(
            "EnqueueSnapshotGenerationRetentionSafePoint",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        enqueue.Invoke(
            worker,
            [
                new PendingSnapshotGenerationRetentionSafePoint(
                    1308,
                    9008),
            ]);
        enqueue.Invoke(
            worker,
            [
                new PendingSnapshotGenerationRetentionSafePoint(
                    1309,
                    9009),
            ]);

        var blockedCompleted =
            await InvokePrivateAsync<bool>(
                worker,
                "TryProcessNextSnapshotGenerationRetentionSafePointAsync",
                CancellationToken.None);
        var laterCompleted =
            await InvokePrivateAsync<bool>(
                worker,
                "TryProcessNextSnapshotGenerationRetentionSafePointAsync",
                CancellationToken.None);

        Assert.True(blockedCompleted);
        Assert.True(laterCompleted);
        Assert.Equal(0, worker.PendingRetentionSafePointCount);
        Assert.Equal(
            [1308, 1309],
            requests.Select(static request =>
                request.TriggerScrapeId));
    }

    [Fact]
    public async Task RetentionSafePointAllowsSlowRegistrationBackfillToReachDurableBoundary()
    {
        const string accountId = "acctSlow";
        _metaDb.RegisterUser("devSlow", accountId);
        _metaDb.EnqueueBackfill(accountId, 9);
        _metaDb.StartBackfill(accountId);
        var coordinator =
            new BackgroundWorkCoordinator();
        var planner =
            Substitute.For<
                ISnapshotGenerationRetentionPlanner>();
        planner.IsEnabled.Returns(true);
        var requests =
            new List<
                SnapshotGenerationRetentionPlanRequest>();
        planner.PlanAsync(
                Arg.Any<
                    SnapshotGenerationRetentionPlanRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.ArgAt<
                    SnapshotGenerationRetentionPlanRequest>(0);
                requests.Add(request);
                var registrationIncomplete =
                    _metaDb.GetPendingBackfills().Count > 0
                    || _metaDb.GetDeferredBackfills().Count > 0
                    || _metaDb.GetHistoryReconStatus(
                            accountId)?.Status
                        != "complete";
                return Task.FromResult(
                    registrationIncomplete
                        ? new SnapshotGenerationRetentionPlanResult(
                            SnapshotGenerationRetentionPlanDisposition
                                .Deferred,
                            null,
                            "registration_drain_incomplete",
                            null,
                            null,
                            0,
                            0,
                            0,
                            0,
                            OracleAgreement: false,
                            Retryable: true)
                        : new SnapshotGenerationRetentionPlanResult(
                            SnapshotGenerationRetentionPlanDisposition
                                .Observed,
                            request.TriggerScrapeId,
                            "observed",
                            new string('a', 64),
                            new string('b', 64),
                            0,
                            0,
                            0,
                            0,
                            OracleAgreement: true,
                            Retryable: false));
            });
        var worker = CreateWorker(
            snapshotGenerationRetentionPlanner: planner,
            backgroundWorkCoordinator: coordinator);
        worker.ScoresChangedNotificationTestHook =
            _ => Task.CompletedTask;
        var enqueue = typeof(ScraperWorker).GetMethod(
            "EnqueueSnapshotGenerationRetentionSafePoint",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        enqueue.Invoke(
            worker,
            [
                new PendingSnapshotGenerationRetentionSafePoint(
                    1308,
                    9008),
            ]);
        enqueue.Invoke(
            worker,
            [
                new PendingSnapshotGenerationRetentionSafePoint(
                    1309,
                    9009),
            ]);

        using var shutdown =
            new CancellationTokenSource(
                TimeSpan.FromSeconds(12));
        var operationStarted =
            new TaskCompletionSource(
                TaskCreationOptions
                    .RunContinuationsAsynchronously);
        var durableCompletion =
            new TaskCompletionSource(
                TaskCreationOptions
                    .RunContinuationsAsynchronously);
        var coordinatorCancellations = 0;
        var registrationWorker = Task.Run(
            async () =>
            {
                while (!shutdown.IsCancellationRequested
                       && !durableCompletion.Task.IsCompleted)
                {
                    if (!coordinator.TryBeginBackgroundOperation(
                            out var operation))
                    {
                        await Task.Delay(
                            TimeSpan.FromMilliseconds(10),
                            shutdown.Token);
                        continue;
                    }

                    using (operation)
                    using (var linked =
                           CancellationTokenSource
                               .CreateLinkedTokenSource(
                                   shutdown.Token,
                                   coordinator
                                       .BackgroundToken))
                    {
                        operationStarted.TrySetResult();
                        try
                        {
                            await Task.Delay(
                                TimeSpan.FromMilliseconds(
                                    5_500),
                                linked.Token);
                            _metaDb.CompleteBackfill(accountId);
                            _metaDb.EnqueueHistoryRecon(
                                accountId,
                                1);
                            _metaDb.StartHistoryRecon(accountId);
                            _metaDb.CompleteHistoryRecon(accountId);
                            durableCompletion.TrySetResult();
                        }
                        catch (OperationCanceledException)
                            when (
                                !shutdown.IsCancellationRequested
                                && coordinator.ScrapeRunning)
                        {
                            Interlocked.Increment(
                                ref coordinatorCancellations);
                        }
                    }
                }
            },
            shutdown.Token);
        await operationStarted.Task.WaitAsync(
            TimeSpan.FromSeconds(2));

        await InvokePrivateAsync(
                worker,
                "DrainSnapshotGenerationRetentionSafePointQueueAsync",
                shutdown.Token)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(durableCompletion.Task.IsCompleted);
        Assert.Equal(0, coordinatorCancellations);
        Assert.Equal(0, worker.PendingRetentionSafePointCount);
        Assert.Equal(
            [1308, 1309],
            requests.Select(static request =>
                request.TriggerScrapeId));

        shutdown.Cancel();
        try
        {
            await registrationWorker;
        }
        catch (OperationCanceledException)
        {
        }
    }

    [Fact]
    public async Task RetentionSafePointRegistrationDrainWaitHonorsShutdownWithoutPausingBackground()
    {
        const string accountId = "acctShutdown";
        _metaDb.RegisterUser("devShutdown", accountId);
        _metaDb.EnqueueBackfill(accountId, 9);
        _metaDb.StartBackfill(accountId);
        var coordinator =
            new BackgroundWorkCoordinator();
        Assert.True(
            coordinator.TryBeginBackgroundOperation(
                out var operation));
        var planner =
            Substitute.For<
                ISnapshotGenerationRetentionPlanner>();
        planner.IsEnabled.Returns(true);
        var worker = CreateWorker(
            snapshotGenerationRetentionPlanner: planner,
            backgroundWorkCoordinator: coordinator);
        var enqueue = typeof(ScraperWorker).GetMethod(
            "EnqueueSnapshotGenerationRetentionSafePoint",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        enqueue.Invoke(
            worker,
            [
                new PendingSnapshotGenerationRetentionSafePoint(
                    1308,
                    9008),
            ]);
        using var shutdown =
            new CancellationTokenSource();

        var drainTask = InvokePrivateAsync(
            worker,
            "DrainSnapshotGenerationRetentionSafePointQueueAsync",
            shutdown.Token);
        await Task.Delay(
            TimeSpan.FromMilliseconds(100));

        Assert.False(coordinator.ScrapeRunning);
        Assert.False(
            coordinator.BackgroundToken
                .IsCancellationRequested);
        shutdown.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await drainTask);
        Assert.Equal(1, worker.PendingRetentionSafePointCount);
        _ = planner.DidNotReceiveWithAnyArgs()
            .PlanAsync(default!, default);
        operation!.Dispose();
    }

    [Fact]
    public async Task RetentionSafePointRegistrationDrainBudgetPreservesQueueAndScrapeContinuity()
    {
        const string accountId = "acctBudget";
        _metaDb.RegisterUser("devBudget", accountId);
        _metaDb.EnqueueBackfill(accountId, 9);
        var coordinator =
            new BackgroundWorkCoordinator();
        var planner =
            Substitute.For<
                ISnapshotGenerationRetentionPlanner>();
        planner.IsEnabled.Returns(true);
        var worker = CreateWorker(
            snapshotGenerationRetentionPlanner: planner,
            backgroundWorkCoordinator: coordinator);
        worker.RetentionRegistrationDrainWaitBudget =
            TimeSpan.FromMilliseconds(100);
        var enqueue = typeof(ScraperWorker).GetMethod(
            "EnqueueSnapshotGenerationRetentionSafePoint",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        enqueue.Invoke(
            worker,
            [
                new PendingSnapshotGenerationRetentionSafePoint(
                    1308,
                    9008),
            ]);

        using var shutdown =
            new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await InvokePrivateAsync(
            worker,
            "DrainSnapshotGenerationRetentionSafePointQueueAsync",
            shutdown.Token);

        Assert.Equal(1, worker.PendingRetentionSafePointCount);
        Assert.False(coordinator.ScrapeRunning);
        Assert.False(
            coordinator.BackgroundToken
                .IsCancellationRequested);
        _ = planner.DidNotReceiveWithAnyArgs()
            .PlanAsync(default!, default);
    }

    [Fact]
    public async Task RetentionSafePointTerminalRegistrationBlockerBypassesRunnableDrainWait()
    {
        _metaDb.RegisterUser(
            "devTerminal",
            "acctTerminal");
        _metaDb.FailBackfill(
            "acctTerminal",
            "operator repair required");
        _metaDb.EnqueueBackfill("acctRunnable", 9);
        var planner =
            Substitute.For<
                ISnapshotGenerationRetentionPlanner>();
        planner.IsEnabled.Returns(true);
        planner.PlanAsync(
                Arg.Any<
                    SnapshotGenerationRetentionPlanRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new SnapshotGenerationRetentionPlanResult(
                    SnapshotGenerationRetentionPlanDisposition
                        .Blocked,
                    42,
                    "registration_backfill_terminal_error",
                    new string('a', 64),
                    new string('b', 64),
                    0,
                    0,
                    1,
                    0,
                    OracleAgreement: true,
                    Retryable: false));
        var worker = CreateWorker(
            snapshotGenerationRetentionPlanner: planner);
        worker.RetentionRegistrationDrainWaitBudget =
            TimeSpan.FromSeconds(5);
        var enqueue = typeof(ScraperWorker).GetMethod(
            "EnqueueSnapshotGenerationRetentionSafePoint",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        enqueue.Invoke(
            worker,
            [
                new PendingSnapshotGenerationRetentionSafePoint(
                    1308,
                    9008),
            ]);
        var stopwatch =
            System.Diagnostics.Stopwatch.StartNew();

        await InvokePrivateAsync(
            worker,
            "DrainSnapshotGenerationRetentionSafePointQueueAsync",
            CancellationToken.None);

        stopwatch.Stop();
        Assert.True(
            stopwatch.Elapsed <
            TimeSpan.FromSeconds(2),
            $"Terminal blocker waited for unrelated runnable registration work: {stopwatch.Elapsed}.");
        Assert.Equal(0, worker.PendingRetentionSafePointCount);
        await planner.Received(1).PlanAsync(
            Arg.Any<
                SnapshotGenerationRetentionPlanRequest>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RetentionSafePointQueueKeepsUnexpectedFailure()
    {
        var planner =
            Substitute.For<
                ISnapshotGenerationRetentionPlanner>();
        planner.IsEnabled.Returns(true);
        planner.PlanAsync(
                Arg.Any<
                    SnapshotGenerationRetentionPlanRequest>(),
                Arg.Any<CancellationToken>())
            .Returns<Task<SnapshotGenerationRetentionPlanResult>>(
                _ => throw new InvalidOperationException(
                    "injected invocation failure"));
        var worker = CreateWorker(
            snapshotGenerationRetentionPlanner: planner);
        worker.ScoresChangedNotificationTestHook =
            _ => Task.CompletedTask;
        var enqueue = typeof(ScraperWorker).GetMethod(
            "EnqueueSnapshotGenerationRetentionSafePoint",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        enqueue.Invoke(
            worker,
            [
                new PendingSnapshotGenerationRetentionSafePoint(
                    1308,
                    9008),
            ]);

        var completed = await InvokePrivateAsync<bool>(
            worker,
            "TryProcessNextSnapshotGenerationRetentionSafePointAsync",
            CancellationToken.None);

        Assert.False(completed);
        Assert.Equal(1, worker.PendingRetentionSafePointCount);
        Assert.Equal(
            1308,
            Assert.Single(worker.PendingRetentionSafePoints)
                .ScrapeId);
    }

    [Fact]
    public async Task RecoveredStartupPublicationIsQueued()
    {
        var publishedScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            publishedScrapeId,
            1,
            1,
            1,
            1);
        _metaDb.PublishScrapeRun(
            publishedScrapeId,
            promoteCachedResponses: false);
        var deferredScrapeId = _metaDb.StartScrapeRun();
        _metaDb.CompleteScrapeRun(
            deferredScrapeId,
            1,
            2,
            2,
            2);
        var preparation = _metaDb.PrepareScrapePublication(
            deferredScrapeId,
            promoteCachedResponses: false);
        _metaDb.SetPublicReadFreeze(
            true,
            deferredScrapeId,
            PublicReadFreezeState
                .PublicationCommitDeferredReason);
        var planner =
            Substitute.For<
                ISnapshotGenerationRetentionPlanner>();
        planner.IsEnabled.Returns(true);
        var worker = CreateWorker(
            snapshotGenerationRetentionPlanner: planner);
        worker.ScoresChangedNotificationTestHook =
            _ => Task.CompletedTask;

        await InvokePrivateAsync(
            worker,
            "ResumeDeferredPublicationBeforeGatesAsync",
            CancellationToken.None);

        var queued = Assert.Single(
            worker.PendingRetentionSafePoints);
        Assert.Equal(deferredScrapeId, queued.ScrapeId);
        Assert.Equal(
            preparation.PublicationId,
            queued.PublicationId);
    }

    [Fact]
    public async Task RestartReentryDequeuesExistingCycleIdempotently()
    {
        var planner =
            Substitute.For<
                ISnapshotGenerationRetentionPlanner>();
        planner.IsEnabled.Returns(true);
        planner.PlanAsync(
                Arg.Any<
                    SnapshotGenerationRetentionPlanRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new SnapshotGenerationRetentionPlanResult(
                    SnapshotGenerationRetentionPlanDisposition
                        .Existing,
                    42,
                    "existing",
                    new string('a', 64),
                    new string('b', 64),
                    0,
                    0,
                    0,
                    0,
                    OracleAgreement: true,
                    Retryable: false));
        var worker = CreateWorker(
            snapshotGenerationRetentionPlanner: planner);
        worker.ScoresChangedNotificationTestHook =
            _ => Task.CompletedTask;
        var enqueue = typeof(ScraperWorker).GetMethod(
            "EnqueueSnapshotGenerationRetentionSafePoint",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var safePoint =
            new PendingSnapshotGenerationRetentionSafePoint(
                1308,
                9008);
        enqueue.Invoke(worker, [safePoint]);
        enqueue.Invoke(worker, [safePoint]);

        var completed = await InvokePrivateAsync<bool>(
            worker,
            "TryProcessNextSnapshotGenerationRetentionSafePointAsync",
            CancellationToken.None);

        Assert.True(completed);
        Assert.Equal(0, worker.PendingRetentionSafePointCount);
        await planner.Received(1).PlanAsync(
            Arg.Is<SnapshotGenerationRetentionPlanRequest>(
                request =>
                    request.TriggerScrapeId == 1308
                    && request.TriggerPublicationId == 9008),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public void RetentionPlannerIsOwnedByWorkerNotCleanupOrchestrator()
    {
        Assert.Contains(
            typeof(ScraperWorker).GetConstructors()
                .Single()
                .GetParameters(),
            parameter =>
                parameter.ParameterType ==
                    typeof(
                        ISnapshotGenerationRetentionPlanner));
        Assert.DoesNotContain(
            typeof(PostScrapeOrchestrator)
                .GetConstructors()
                .SelectMany(static constructor =>
                    constructor.GetParameters()),
            parameter =>
                parameter.ParameterType ==
                    typeof(
                        ISnapshotGenerationRetentionPlanner));
    }

    // ═══════════════════════════════════════════════════════════════
    // RunResolveOnlyAsync (DB-mutating: InsertAccountIds)
    // ═══════════════════════════════════════════════════════════════

    [Fact]
    public async Task RunResolveOnly_WithUnresolved_CallsResolver()
    {
        _metaDb.InsertAccountIds(new[] { "acct1", "acct2" });

        _nameResolver.ResolveNewAccountsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(2));

        var worker = CreateWorker();
        await InvokePrivateAsync(worker, "RunResolveOnlyAsync", CancellationToken.None);

        await _nameResolver.Received(1).ResolveNewAccountsAsync(
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunResolveOnly_ResolverThrows_DoesNotPropagate()
    {
        _metaDb.InsertAccountIds(new[] { "acct1" });

        _nameResolver.ResolveNewAccountsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("API down"));

        var worker = CreateWorker();
        await InvokePrivateAsync(worker, "RunResolveOnlyAsync", CancellationToken.None);
    }

    // ═══════════════════════════════════════════════════════════════
    // ExecuteAsync — ResolveOnly (DB-mutating)
    // ═══════════════════════════════════════════════════════════════

    [Fact]
    public async Task ExecuteAsync_ResolveOnly_CallsResolver()
    {
        _tokenManager.GetAccessTokenAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("token"));

        _metaDb.InsertAccountIds(new[] { "acct1" });

        var resolved = new TaskCompletionSource();
        _nameResolver.ResolveNewAccountsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => { resolved.TrySetResult(); return Task.FromResult(1); });

        var worker = CreateWorker(new ScraperOptions
        {
            ResolveOnly = true,
            DataDirectory = _tempDir,
        });

        await worker.StartAsync(CancellationToken.None);
        await resolved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync(CancellationToken.None);

        await _nameResolver.Received().ResolveNewAccountsAsync(
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    // ═══════════════════════════════════════════════════════════════
    // RunBackfillPhaseAsync (DB-mutating: EnqueueBackfill)
    // ═══════════════════════════════════════════════════════════════

    [Fact]
    public async Task RunBackfillPhase_PendingInDb_MergesWithQueue()
    {
        _backfillQueue.Enqueue(new BackfillRequest("acctQ"));
        _metaDb.EnqueueBackfill("acctDb", 10);

        _tokenManager.GetAccessTokenAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("token"));
        _tokenManager.AccountId.Returns("callerAcct");

        var orchestrator = CreateBackfillOrchestrator();
        await orchestrator.RunBackfillAsync(_festivalService, CancellationToken.None);

        // Machine should have been called with both accounts merged
        await _cyclicalMachine.Received(1).AttachAsync(
            Arg.Is<IReadOnlyList<UserWorkItem>>(u => u.Count == 2),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Any<IReadOnlyList<SeasonWindowInfo>>(),
            Arg.Any<SongMachineSource>(),
            Arg.Any<bool>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<bool>());

        Assert.True(_metaDb.GetBackfillStatus("acctDb")!.RankingsPending);
    }

    [Fact]
    public async Task RunQueuedRegistrationBackfillBatch_DeferredBackfill_AttachesLowPriorityAndCompletes()
    {
        _metaDb.DeferBackfill("acctDeferred", 9, "worker_backfill_queue");

        _tokenManager.GetAccessTokenAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("token"));
        _tokenManager.AccountId.Returns("callerAcct");

        var windows = new List<SeasonWindowInfo>
        {
            new() { WindowId = "s1", SeasonNumber = 1, EventId = "evt1" }
        };
        _historyReconstructor.DiscoverSeasonWindowsAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<SeasonWindowInfo>>(windows));

        var orchestrator = CreateBackfillOrchestrator();
        var claimed = await orchestrator.RunQueuedRegistrationBackfillBatchAsync(
            _festivalService,
            maxAccounts: 4,
            CancellationToken.None);

        Assert.Equal(1, claimed);
        var status = _metaDb.GetBackfillStatus("acctDeferred");
        Assert.NotNull(status);
        Assert.Equal("complete", status!.Status);
        Assert.True(status.RankingsPending);

        await _cyclicalMachine.Received(1).AttachAsync(
            Arg.Is<IReadOnlyList<UserWorkItem>>(u => u.Count == 1
                && u[0].AccountId == "acctDeferred"
                && u[0].Purposes.HasFlag(WorkPurpose.Backfill)
                && u[0].Purposes.HasFlag(WorkPurpose.HistoryRecon)),
            Arg.Is<IReadOnlyList<string>>(songs => songs.Count == 1 && songs[0] == "test-song-1"),
            Arg.Any<IReadOnlyList<SeasonWindowInfo>>(),
            Arg.Is<SongMachineSource>(source => source == SongMachineSource.Backfill),
            Arg.Is<bool>(isHighPriority => !isHighPriority),
            Arg.Any<CancellationToken>(),
            Arg.Is<bool>(preserveProgressPhaseOnIdle => !preserveProgressPhaseOnIdle),
            Arg.Is<EpicTrafficKind>(kind => kind == EpicTrafficKind.Background));
    }

    [Fact]
    public async Task RunQueuedRegistrationBackfillBatch_PendingBackfill_IsClaimedAndCompleted()
    {
        _metaDb.EnqueueBackfill("acctPending", 9);

        _tokenManager.GetAccessTokenAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("token"));
        _tokenManager.AccountId.Returns("callerAcct");
        _historyReconstructor.DiscoverSeasonWindowsAsync(
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<SeasonWindowInfo>>(
            [
                new()
                {
                    WindowId = "s1",
                    SeasonNumber = 1,
                    EventId = "evt1",
                },
            ]));

        var orchestrator = CreateBackfillOrchestrator();
        var claimed = await orchestrator.RunQueuedRegistrationBackfillBatchAsync(
            _festivalService,
            maxAccounts: 4,
            CancellationToken.None);

        Assert.Equal(1, claimed);
        Assert.Equal(
            "complete",
            _metaDb.GetBackfillStatus("acctPending")?.Status);
    }

    [Fact]
    public async Task RunQueuedRegistrationBackfillBatch_ForegroundMode_AttachesHighPriorityAndReleasesGate()
    {
        _metaDb.DeferBackfill("acctForeground", 9, "worker_backfill_queue");

        _tokenManager.GetAccessTokenAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("token"));
        _tokenManager.AccountId.Returns("callerAcct");

        var windows = new List<SeasonWindowInfo>
        {
            new() { WindowId = "s1", SeasonNumber = 1, EventId = "evt1" }
        };
        _historyReconstructor.DiscoverSeasonWindowsAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<SeasonWindowInfo>>(windows));

        var orchestrator = CreateBackfillOrchestrator(new ScraperOptions
        {
            DataDirectory = _tempDir,
            DeviceAuthPath = Path.Combine(_tempDir, "device.json"),
            RegistrationBackfillMode = RegistrationBackfillMode.ForegroundEpicExclusive,
        });

        var claimed = await orchestrator.RunQueuedRegistrationBackfillBatchAsync(
            _festivalService,
            maxAccounts: 4,
            CancellationToken.None);

        Assert.Equal(1, claimed);
        Assert.False(_pool.TrafficCoordinator.ForegroundRegistrationActive);

        await _cyclicalMachine.Received(1).AttachAsync(
            Arg.Is<IReadOnlyList<UserWorkItem>>(u => u.Count == 1
                && u[0].AccountId == "acctForeground"),
            Arg.Is<IReadOnlyList<string>>(songs => songs.Count == 1 && songs[0] == "test-song-1"),
            Arg.Any<IReadOnlyList<SeasonWindowInfo>>(),
            Arg.Is<SongMachineSource>(source => source == SongMachineSource.Backfill),
            Arg.Is<bool>(isHighPriority => isHighPriority),
            Arg.Any<CancellationToken>(),
            Arg.Is<bool>(preserveProgressPhaseOnIdle => !preserveProgressPhaseOnIdle),
            Arg.Is<EpicTrafficKind>(kind => kind == EpicTrafficKind.ForegroundRegistration));
    }

    // ═══════════════════════════════════════════════════════════════
    // RunHistoryReconPhaseAsync (DB-mutating)
    // ═══════════════════════════════════════════════════════════════

    [Fact]
    public async Task RunHistoryReconPhase_RegisteredButNoCompletedBackfill_ReturnsEarly()
    {
        _metaDb.RegisterUser("dev1", "acct1");

        var orchestrator = CreateBackfillOrchestrator();
        await orchestrator.RunHistoryReconAsync(_festivalService, CancellationToken.None);

        await _historyReconstructor.DidNotReceive().DiscoverSeasonWindowsAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunHistoryReconPhase_CompletedBackfill_NoToken_Skips()
    {
        _metaDb.RegisterUser("dev1", "acct1");
        _metaDb.EnqueueBackfill("acct1", 10);
        _metaDb.StartBackfill("acct1");
        _metaDb.CompleteBackfill("acct1");

        _tokenManager.GetAccessTokenAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(null));

        var orchestrator = CreateBackfillOrchestrator();
        await orchestrator.RunHistoryReconAsync(_festivalService, CancellationToken.None);

        await _historyReconstructor.DidNotReceive().DiscoverSeasonWindowsAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunHistoryReconPhase_CompletedBackfill_WithToken_Reconstructs()
    {
        _metaDb.RegisterUser("dev1", "acct1");
        _metaDb.EnqueueBackfill("acct1", 10);
        _metaDb.StartBackfill("acct1");
        _metaDb.CompleteBackfill("acct1");

        _tokenManager.GetAccessTokenAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("token"));
        _tokenManager.AccountId.Returns("callerAcct");

        var windows = new List<SeasonWindowInfo>
        {
            new() { WindowId = "s1", SeasonNumber = 1, EventId = "evt1" }
        };
        _historyReconstructor.DiscoverSeasonWindowsAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<SeasonWindowInfo>>(windows));

        var orchestrator = CreateBackfillOrchestrator();
        await orchestrator.RunHistoryReconAsync(_festivalService, CancellationToken.None);

        // Machine should have been called with the user needing history recon
        await _cyclicalMachine.Received(1).AttachAsync(
            Arg.Is<IReadOnlyList<UserWorkItem>>(u => u.Count == 1 && u[0].AccountId == "acct1"
                && u[0].Purposes.HasFlag(WorkPurpose.HistoryRecon)),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Any<IReadOnlyList<SeasonWindowInfo>>(),
            Arg.Any<SongMachineSource>(),
            Arg.Any<bool>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<bool>());
    }

    [Fact]
    public async Task RunHistoryReconPhase_NoSeasonWindows_Skips()
    {
        _metaDb.RegisterUser("dev1", "acct1");
        _metaDb.EnqueueBackfill("acct1", 10);
        _metaDb.StartBackfill("acct1");
        _metaDb.CompleteBackfill("acct1");

        _tokenManager.GetAccessTokenAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("token"));
        _tokenManager.AccountId.Returns("callerAcct");

        _historyReconstructor.DiscoverSeasonWindowsAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<SeasonWindowInfo>>(new List<SeasonWindowInfo>()));

        var orchestrator = CreateBackfillOrchestrator();
        await orchestrator.RunHistoryReconAsync(_festivalService, CancellationToken.None);

        await _historyReconstructor.DidNotReceive().ReconstructAccountAsync(
            Arg.Any<string>(), Arg.Any<IReadOnlyList<SeasonWindowInfo>>(),
            Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<SharedDopPool>(), Arg.Any<int>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunHistoryReconPhase_DiscoverThrows_DoesNotPropagate()
    {
        _metaDb.RegisterUser("dev1", "acct1");
        _metaDb.EnqueueBackfill("acct1", 10);
        _metaDb.StartBackfill("acct1");
        _metaDb.CompleteBackfill("acct1");

        _tokenManager.GetAccessTokenAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("token"));
        _tokenManager.AccountId.Returns("callerAcct");

        _historyReconstructor.DiscoverSeasonWindowsAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("network error"));

        var orchestrator = CreateBackfillOrchestrator();
        await orchestrator.RunHistoryReconAsync(_festivalService, CancellationToken.None);
    }

    [Fact]
    public async Task RunHistoryReconPhase_MachineThrows_DoesNotPropagate()
    {
        _metaDb.RegisterUser("dev1", "acct1");
        _metaDb.EnqueueBackfill("acct1", 10);
        _metaDb.StartBackfill("acct1");
        _metaDb.CompleteBackfill("acct1");
        _metaDb.EnqueueHistoryRecon("acct1", 10);

        _tokenManager.GetAccessTokenAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("token"));
        _tokenManager.AccountId.Returns("callerAcct");

        var windows = new List<SeasonWindowInfo>
        {
            new() { WindowId = "s1", SeasonNumber = 1, EventId = "evt1" }
        };
        _historyReconstructor.DiscoverSeasonWindowsAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<SeasonWindowInfo>>(windows));

        _cyclicalMachine.AttachAsync(
            Arg.Any<IReadOnlyList<UserWorkItem>>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Any<IReadOnlyList<SeasonWindowInfo>>(),
            Arg.Any<SongMachineSource>(),
            Arg.Any<bool>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<bool>())
            .ThrowsAsync(new InvalidOperationException("machine error"));

        var orchestrator = CreateBackfillOrchestrator();

        // Should not propagate — machine errors are caught
        await orchestrator.RunHistoryReconAsync(_festivalService, CancellationToken.None);
    }

    [Fact]
    public async Task RunHistoryReconPhase_LegacyCompletedState_ReopensForWindowValidation()
    {
        _metaDb.RegisterUser("dev1", "acct1");
        _metaDb.EnqueueBackfill("acct1", 10);
        _metaDb.StartBackfill("acct1");
        _metaDb.CompleteBackfill("acct1");
        _metaDb.EnqueueHistoryRecon("acct1", 10);
        _metaDb.StartHistoryRecon("acct1");
        _metaDb.CompleteHistoryRecon("acct1");

        _tokenManager.GetAccessTokenAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("token"));
        _tokenManager.AccountId.Returns("callerAcct");

        var orchestrator = CreateBackfillOrchestrator();
        await orchestrator.RunHistoryReconAsync(_festivalService, CancellationToken.None);

        await _historyReconstructor.Received(1).DiscoverSeasonWindowsAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    // ═══════════════════════════════════════════════════════════════
    // RunScrapePassAsync (DB-mutating: registered users, callbacks)
    // ═══════════════════════════════════════════════════════════════

    [Fact]
    public async Task Resume_catalog_ignores_live_provider_drift()
    {
        var catalogPersistence = new FestivalPersistence(
            _metaFixture.DataSource);
        var resumeSongs = new[]
        {
            new Song
            {
                _title = "Resume One",
                track = new Track
                {
                    su = "resume-1",
                    tt = "Resume One",
                    an = "Artist",
                },
            },
            new Song
            {
                _title = "Resume Two",
                track = new Track
                {
                    su = "resume-2",
                    tt = "Resume Two",
                    an = "Artist",
                },
            },
        };
        var resumeToken =
            await catalogPersistence.SaveSongsVersionedAsync(
                resumeSongs);
        var scrapeId = _metaDb.StartScrapeRun(resumeToken);

        await catalogPersistence.SaveSongsVersionedAsync(
        [
            new Song
            {
                _title = "Drifted Live Song",
                track = new Track
                {
                    su = "live-drift",
                    tt = "Drifted Live Song",
                    an = "Different Artist",
                },
            },
        ]);

        var opts = new ScraperOptions
        {
            DataDirectory = _tempDir,
            DegreeOfParallelism = 2,
        };
        var worker = CreateWorker(opts);
        var providerHandler = new CountingProviderFailureHandler();
        var liveService = new FestivalService(
            catalogPersistence,
            new HttpClient(providerHandler)
            {
                BaseAddress = new Uri(
                    "https://fortnitecontent-website-prod07.ol.epicgames.com"),
            });
        var resumeState = new ScrapeResumeState(
            scrapeId,
            DateTime.UtcNow.AddHours(-1),
            "running",
            null,
            1,
            1,
            0,
            0,
            []);

        var selection = await worker.ResolveSongCatalogForPassAsync(
            liveService,
            resumeState);
        var requests = ScraperWorker.BuildCatalogScrapeRequests(
            selection.Service,
            opts);
        var expectedPairs =
            ScrapeOrchestrator.BuildExpectedSoloLeaderboardPairs(
                requests);

        Assert.Equal(
            ["resume-1", "resume-2"],
            selection.Service.Songs
                .Select(static song => song.track.su)
                .OrderBy(static songId => songId)
                .ToArray());
        Assert.Equal(resumeToken.ContentHash, selection.Token.ContentHash);
        Assert.DoesNotContain(
            requests,
            static request => request.SongId == "live-drift");
        Assert.All(
            expectedPairs,
            static pair => Assert.StartsWith("resume-", pair.SongId));
        Assert.Equal(
            resumeSongs.Length
            * ScrapeOrchestrator.GetEnabledInstruments(opts).Count,
            expectedPairs.Count);
        Assert.Equal(0, providerHandler.RequestCount);
    }

    [Fact]
    public async Task RunScrapePass_FailedProviderSyncCannotPromoteLegacyCatalog()
    {
        var opts = new ScraperOptions
        {
            DataDirectory = _tempDir,
            DegreeOfParallelism = 2,
        };
        var worker = CreateWorker(opts);
        using (var conn = _metaFixture.DataSource.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                DELETE FROM live_song_catalog
                WHERE id = TRUE;
                UPDATE songs
                SET provider_json = NULL;
                INSERT INTO songs (
                    song_id, title, artist, active_date, last_modified)
                VALUES (
                    'legacy-song', 'Legacy Song', 'Legacy Artist',
                    '2026-07-30T00:00:00Z',
                    '2026-07-31T00:00:00Z')
                ON CONFLICT (song_id) DO UPDATE SET
                    title = EXCLUDED.title,
                    artist = EXCLUDED.artist,
                    provider_json = NULL;
                """;
            cmd.ExecuteNonQuery();
        }
        await DatabaseInitializer.EnsureSchemaAsync(
            _metaFixture.DataSource);

        _tokenManager.GetAccessTokenAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("token"));
        _tokenManager.AccountId.Returns("callerAcct");
        var service = CreateServiceWithFailedProviderSync(
            ("legacy-song", "Legacy Song", "Legacy Artist"));
        var scrapeCountBefore = CountScrapeRuns();

        await InvokePrivateAsync(
            worker,
            "RunScrapePassAsync",
            service,
            opts,
            CancellationToken.None);

        Assert.Equal(scrapeCountBefore, CountScrapeRuns());
        Assert.Null(
            _metaDb.GetPublicationPointerState().WorkingPublicationId);
        using var verifyConn =
            _metaFixture.DataSource.OpenConnection();
        using var verify = verifyConn.CreateCommand();
        verify.CommandText = """
            SELECT
                source_kind,
                is_exact,
                (
                    SELECT COUNT(*)
                    FROM publication_surface_bindings
                    WHERE surface_name = 'song_catalog'
                      AND status = 'ready'
                )
            FROM live_song_catalog
            WHERE id = TRUE
            """;
        using var reader = verify.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(
            "legacy_columns_reconstructed",
            reader.GetString(0));
        Assert.False(reader.GetBoolean(1));
        Assert.Equal(0L, reader.GetInt64(2));
    }

    [Fact]
    public async Task RunScrapePass_WithRegisteredUsers_RefreshesAndBackfills()
    {
        var service = CreateServiceWithSongs(("s1", "Song One", "Artist"));

        _metaDb.RegisterUser("dev1", "regAcct");

        _tokenManager.GetAccessTokenAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("token"));
        _tokenManager.AccountId.Returns("callerAcct");

        var scrapedResults = new List<GlobalLeaderboardResult>
        {
            new()
            {
                SongId = "s1", Instrument = "Solo_Guitar", TotalPages = 1, PagesScraped = 1,
                Requests = 1, BytesReceived = 300,
                Entries = new List<FSTService.Scraping.LeaderboardEntry>
                {
                    new() { AccountId = "regAcct", Score = 2000, Accuracy = 95, Stars = 5, IsFullCombo = true, Rank = 1, Percentile = 1.0 }
                }
            }
        };

        _scraper.ScrapeManySongsAsync(
            Arg.Any<IReadOnlyList<GlobalLeaderboardScraper.SongScrapeRequest>>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(),
            Arg.Any<Func<string, List<GlobalLeaderboardResult>, ValueTask>?>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<int>(),
            Arg.Any<int>(), Arg.Any<double>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<AdaptiveConcurrencyLimiter?>(), Arg.Any<bool>(),
            Arg.Any<double>(), Arg.Any<Func<string, string, IReadOnlyList<LeaderboardEntry>, ValueTask>?>(),
            Arg.Any<Func<string, string, IReadOnlyList<BandLeaderboardEntry>, ValueTask>?>(),
            Arg.Any<ScrapeAccessTokenProvider?>())
            .Returns(async callInfo =>
            {
                var onSongComplete = callInfo.ArgAt<Func<string, List<GlobalLeaderboardResult>, ValueTask>?>(4);
                if (onSongComplete != null)
                {
                    await onSongComplete("s1", scrapedResults);
                }
                return new Dictionary<string, List<GlobalLeaderboardResult>>
                {
                    ["s1"] = scrapedResults
                };
            });

        _nameResolver.ResolveNewAccountsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(0));

        var opts = new ScraperOptions { DataDirectory = _tempDir, DegreeOfParallelism = 2 };
        var worker = CreateWorker(opts);

        await InvokePrivateAsync(worker, "RunScrapePassAsync", service, opts, CancellationToken.None);

        Assert.Contains("regAcct", _metaDb.GetRegisteredAccountIds());
    }

    [Fact]
    public async Task RunScrapePass_RefreshTokenNullForPostScrape_LogsWarning()
    {
        var service = CreateServiceWithSongs(("s1", "Song One", "Artist"));

        _metaDb.RegisterUser("dev1", "regAcct");

        _tokenManager.GetAccessTokenAsync(Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult<string?>("token"),
                Task.FromResult<string?>(null));
        _tokenManager.AccountId.Returns("callerAcct");

        _scraper.ScrapeManySongsAsync(
            Arg.Any<IReadOnlyList<GlobalLeaderboardScraper.SongScrapeRequest>>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(),
            Arg.Any<Func<string, List<GlobalLeaderboardResult>, ValueTask>?>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<int>(),
            Arg.Any<int>(), Arg.Any<double>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<AdaptiveConcurrencyLimiter?>(), Arg.Any<bool>(),
            Arg.Any<double>(), Arg.Any<Func<string, string, IReadOnlyList<LeaderboardEntry>, ValueTask>?>(),
            Arg.Any<Func<string, string, IReadOnlyList<BandLeaderboardEntry>, ValueTask>?>(),
            Arg.Any<ScrapeAccessTokenProvider?>())
            .Returns(Task.FromResult(new Dictionary<string, List<GlobalLeaderboardResult>>()));

        _nameResolver.ResolveNewAccountsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(0));

        var opts = new ScraperOptions { DataDirectory = _tempDir, DegreeOfParallelism = 2 };
        var worker = CreateWorker(opts);

        await InvokePrivateAsync(worker, "RunScrapePassAsync", service, opts, CancellationToken.None);
    }

    [Fact]
    public async Task RunScrapePass_CompletesScrapeLogAfterPassEnds()
    {
        var service = CreateServiceWithSongs(("s1", "Song One", "Artist"));

        _tokenManager.GetAccessTokenAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("token"));
        _tokenManager.AccountId.Returns("callerAcct");

        var scrapedResults = new List<GlobalLeaderboardResult>
        {
            new()
            {
                SongId = "s1", Instrument = "Solo_Guitar", TotalPages = 1, PagesScraped = 1,
                Requests = 1, BytesReceived = 300,
                Entries = new List<FSTService.Scraping.LeaderboardEntry>
                {
                    new() { AccountId = "player1", Score = 2000, Accuracy = 95, Stars = 5, IsFullCombo = true, Rank = 1, Percentile = 1.0 }
                }
            }
        };

        _scraper.ScrapeManySongsAsync(
            Arg.Any<IReadOnlyList<GlobalLeaderboardScraper.SongScrapeRequest>>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(),
            Arg.Any<Func<string, List<GlobalLeaderboardResult>, ValueTask>?>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<int>(),
            Arg.Any<int>(), Arg.Any<double>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<AdaptiveConcurrencyLimiter?>(), Arg.Any<bool>(),
            Arg.Any<double>(), Arg.Any<Func<string, string, IReadOnlyList<LeaderboardEntry>, ValueTask>?>(),
            Arg.Any<Func<string, string, IReadOnlyList<BandLeaderboardEntry>, ValueTask>?>(),
            Arg.Any<ScrapeAccessTokenProvider?>())
            .Returns(async callInfo =>
            {
                var onSongComplete = callInfo.ArgAt<Func<string, List<GlobalLeaderboardResult>, ValueTask>?>(4);
                if (onSongComplete is not null)
                {
                    await onSongComplete("s1", scrapedResults);
                }

                return new Dictionary<string, List<GlobalLeaderboardResult>>
                {
                    ["s1"] = scrapedResults,
                };
            });

        _nameResolver.ResolveNewAccountsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(0));

        var opts = new ScraperOptions { DataDirectory = _tempDir, DegreeOfParallelism = 2 };
        var worker = CreateWorker(opts);

        await InvokePrivateAsync(worker, "RunScrapePassAsync", service, opts, CancellationToken.None);

        var lastRun = _metaDb.GetLastCompletedScrapeRun();
        Assert.NotNull(lastRun);
        Assert.NotNull(lastRun!.CompletedAt);

        var progress = _progress.GetProgressResponse();
        var pass = Assert.Single(progress.Passes);
        Assert.Equal("Completed", pass.Status);
        Assert.NotNull(pass.EndedAtUtc);

        var completedAt = DateTimeOffset.Parse(lastRun.CompletedAt!);
        Assert.True(completedAt.UtcDateTime >= pass.EndedAtUtc!.Value);
    }

    [Fact]
    public async Task PruneStaleWebRegistrations_WithinStartupProtection_PreservesStaleWebRegistrations()
    {
        _metaDb.RegisterUser("web-tracker", "regAcct");
        SetWebRegistrationActivity("regAcct", DateTime.UtcNow.AddHours(-8));

        var opts = new ScraperOptions { DataDirectory = _tempDir, DegreeOfParallelism = 2, ScrapeInterval = TimeSpan.FromHours(4) };
        var worker = CreateWorker(opts);

        SetWorkerStartedAtUtc(worker, DateTime.UtcNow.AddHours(-2));

        await InvokePrivateAsync(
            worker,
            "PruneStaleWebRegistrationsIfEligibleAsync",
            opts,
            CancellationToken.None);

        Assert.Contains("regAcct", _metaDb.GetRegisteredAccountIds());
    }

    [Fact]
    public async Task PruneStaleWebRegistrations_AfterStartupProtection_PreservesWebRegistrationsInsideRetentionWindow()
    {
        _metaDb.RegisterUser("web-tracker", "regAcct");
        SetWebRegistrationActivity("regAcct", DateTime.UtcNow.AddHours(-8));

        var opts = new ScraperOptions { DataDirectory = _tempDir, DegreeOfParallelism = 2, ScrapeInterval = TimeSpan.FromHours(4) };
        var worker = CreateWorker(opts);

        SetWorkerStartedAtUtc(worker, DateTime.UtcNow.AddHours(-5));

        await InvokePrivateAsync(
            worker,
            "PruneStaleWebRegistrationsIfEligibleAsync",
            opts,
            CancellationToken.None);

        Assert.Contains("regAcct", _metaDb.GetRegisteredAccountIds());
    }

    [Fact]
    public async Task PruneStaleWebRegistrations_AfterStartupProtection_PrunesWebRegistrationsOutsideRetentionWindow()
    {
        _metaDb.RegisterUser("web-tracker", "regAcct");
        SetWebRegistrationActivity("regAcct", DateTime.UtcNow.AddDays(-8));

        var opts = new ScraperOptions { DataDirectory = _tempDir, DegreeOfParallelism = 2, ScrapeInterval = TimeSpan.FromHours(4) };
        var worker = CreateWorker(opts);

        SetWorkerStartedAtUtc(worker, DateTime.UtcNow.AddHours(-5));

        await InvokePrivateAsync(
            worker,
            "PruneStaleWebRegistrationsIfEligibleAsync",
            opts,
            CancellationToken.None);

        Assert.DoesNotContain("regAcct", _metaDb.GetRegisteredAccountIds());
    }

    private void SetWebRegistrationActivity(string accountId, DateTime lastActivityAt)
    {
        var dataSourceField = typeof(MetaDatabase).GetField("_ds", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("MetaDatabase data source field not found.");
        var dataSource = dataSourceField.GetValue(_metaDb) as NpgsqlDataSource
            ?? throw new InvalidOperationException("MetaDatabase data source was unavailable.");

        using var conn = dataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE registered_users SET last_activity_at = @lastActivityAt, registered_at = @registeredAt WHERE device_id = @deviceId AND account_id = @accountId";
        cmd.Parameters.AddWithValue("deviceId", "web-tracker");
        cmd.Parameters.AddWithValue("accountId", accountId);
        cmd.Parameters.AddWithValue("lastActivityAt", lastActivityAt);
        cmd.Parameters.AddWithValue("registeredAt", lastActivityAt);
        cmd.ExecuteNonQuery();
    }

    private static void SetWorkerStartedAtUtc(ScraperWorker worker, DateTime startedAtUtc)
    {
        var field = typeof(ScraperWorker).GetField("_serviceStartedAtUtc", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("ScraperWorker startup field not found.");
        field.SetValue(worker, startedAtUtc);
    }

    // ═══════════════════════════════════════════════════════════════
    // TryGeneratePathsAsync (DB-mutating: writes to core.db)
    // ═══════════════════════════════════════════════════════════════

    [Fact]
    public async Task TryGeneratePathsAsync_persists_results_to_PathDataStore()
    {
        string fakeChopt;
        if (OperatingSystem.IsWindows())
        {
            fakeChopt = Path.Combine(_tempDir, "fake_chopt.bat");
            File.WriteAllText(fakeChopt,
                "@echo off\nif \"%~1\"==\"--version\" echo CHOpt 1.10.3& exit /b 0\nset \"out=\"\n:p\nif \"%~1\"==\"\" goto d\nif \"%~1\"==\"-o\" set \"out=%~2\"\nshift\ngoto p\n:d\nif defined out powershell -NoProfile -Command \"[IO.File]::WriteAllBytes('%out%', [Convert]::FromBase64String('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII='))\"\necho {\"schemaVersion\":2,\"songName\":\"Song\",\"artist\":\"Artist\",\"charter\":\"Charter\",\"difficulty\":\"expert\",\"totalScore\":99999,\"pathSummary\":\"\",\"activations\":[],\"notes\":[],\"spPhrases\":[],\"measures\":[],\"bpms\":[],\"timeSignatures\":[]}\n");
        }
        else
        {
            fakeChopt = Path.Combine(_tempDir, "fake_chopt.sh");
            File.WriteAllText(fakeChopt,
                "#!/bin/sh\nif [ \"$1\" = \"--version\" ]; then echo 'CHOpt 1.10.3'; exit 0; fi\no=\"\"\nwhile [ \"$#\" -gt 0 ]; do case \"$1\" in -o) o=\"$2\"; shift ;; esac; shift; done\n[ -n \"$o\" ] && printf '%s' 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=' | base64 -d > \"$o\"\necho '{\"schemaVersion\":2,\"songName\":\"Song\",\"artist\":\"Artist\",\"charter\":\"Charter\",\"difficulty\":\"expert\",\"totalScore\":99999,\"pathSummary\":\"\",\"activations\":[],\"notes\":[],\"spPhrases\":[],\"measures\":[],\"bpms\":[],\"timeSignatures\":[]}'\n");
            File.SetUnixFileMode(fakeChopt,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var midiKey = new byte[32];
        System.Security.Cryptography.RandomNumberGenerator.Fill(midiKey);
        var keyHex = Convert.ToHexString(midiKey);

        using var midiMs = new MemoryStream();
        midiMs.Write("MThd"u8);
        WriteBE(midiMs, 6); WriteBE16(midiMs, 1); WriteBE16(midiMs, 1); WriteBE16(midiMs, 480);
        var trk = new byte[] { 0x00, 0xFF, 0x2F, 0x00 };
        midiMs.Write("MTrk"u8); WriteBE(midiMs, trk.Length); midiMs.Write(trk);
        var midiBytes = midiMs.ToArray();

        using var aes = System.Security.Cryptography.Aes.Create();
        aes.Key = midiKey; aes.Mode = System.Security.Cryptography.CipherMode.ECB;
        aes.Padding = System.Security.Cryptography.PaddingMode.Zeros;
        var padded = new byte[(midiBytes.Length + 15) / 16 * 16];
        Array.Copy(midiBytes, padded, midiBytes.Length);
        var encrypted = aes.CreateEncryptor().TransformFinalBlock(padded, 0, padded.Length);

        var handler = new Helpers.MockHttpMessageHandler();
        handler.EnqueueResponse(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(encrypted),
        });

        var service = new FestivalService((FortniteFestival.Core.Persistence.IFestivalPersistence?)null);
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var songsField = typeof(FestivalService).GetField("_songs", flags)!;
        var dirtyField = typeof(FestivalService).GetField("_songsDirty", flags)!;
        var songDict = (Dictionary<string, Song>)songsField.GetValue(service)!;
        songDict["testSong"] = new Song
        {
            track = new Track
            {
                su = "testSong", tt = "Test Song", an = "Artist",
                mu = "http://example.com/test.dat",
                @in = new In { gr = 5 },
            }
        };
        dirtyField.SetValue(service, true);

        var opts = new ScraperOptions
        {
            DataDirectory = _tempDir,
            DeviceAuthPath = Path.Combine(_tempDir, "device.json"),
            EnablePathGeneration = true,
            EnableAutomaticPathGeneration = true,
            MidiEncryptionKey = keyHex,
            CHOptPath = fakeChopt,
            PathGenerationParallelism = 2,
        };

        Assert.True(File.Exists(fakeChopt), $"Fake CHOpt not found: {fakeChopt}");
        Assert.Equal(64, keyHex.Length);

        var worker = CreateWorkerWithHttp(opts, handler);

        // Ensure the song row exists in PG so UpdateMaxScores can UPDATE it
        var storeField = typeof(ScraperWorker).GetField("_pathDataStore",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var store = (PathDataStore)storeField.GetValue(worker)!;
        var dsField = typeof(PathDataStore).GetField("_ds",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var ds = (Npgsql.NpgsqlDataSource)dsField.GetValue(store)!;
        using (var seedConn = ds.OpenConnection())
        {
            using var seedCmd = seedConn.CreateCommand();
            seedCmd.CommandText = "INSERT INTO songs (song_id, title) VALUES ('testSong', 'Test Song') ON CONFLICT DO NOTHING";
            seedCmd.ExecuteNonQuery();
        }

        await worker.TryGeneratePathsAsync(service, force: true, CancellationToken.None);

        // Verify path generation ran by checking the worker's PathDataStore via reflection
        var state = store.GetPathGenerationStates();
        var allScores = store.GetAllMaxScores();

        Assert.True(state.Count > 0, $"No dat hashes found — path generation returned no results. Handler requests: {handler.Requests.Count}");
        Assert.True(allScores.ContainsKey("testSong"), $"testSong not in max scores. Hashes: {string.Join(",", state.Keys)}");
        Assert.Equal(99999, allScores["testSong"].MaxLeadScore);
    }

    private sealed class CountingProviderFailureHandler :
        HttpMessageHandler
    {
        private int _requestCount;

        public int RequestCount => Volatile.Read(ref _requestCount);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requestCount);
            return Task.FromResult(new HttpResponseMessage(
                System.Net.HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent(
                    """{"errorCode":"errors.com.epicgames.service_unavailable"}"""),
            });
        }
    }
}

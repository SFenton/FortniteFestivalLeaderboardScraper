using FortniteFestival.Core;
using FortniteFestival.Core.Services;
using FSTService.Persistence;
using FSTService.Scraping;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FSTService.Tests.Unit;

public sealed class AutomaticPathGenerationWorkerTests
{
    [Fact]
    public async Task Worker_runs_immediate_sweep_after_startup()
    {
        var runner = new TestRunner();
        var worker = CreateWorker(runner);

        await worker.StartAsync(CancellationToken.None);
        await runner.FirstCall.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, runner.CallCount);
        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task TriggerSweep_coalesces_bursts_during_active_sweep()
    {
        var releaseFirst =
            new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new TestRunner(async call =>
        {
            if (call == 1)
                await releaseFirst.Task;
            return new PathGenerationBatchResult(0, 0, 0, 0, 0);
        });
        var worker = CreateWorker(runner);
        await worker.StartAsync(CancellationToken.None);
        await runner.FirstCall.Task.WaitAsync(TimeSpan.FromSeconds(5));

        for (var index = 0; index < 20; index++)
            worker.TriggerSweep();
        releaseFirst.TrySetResult();

        await WaitUntilAsync(
            () => runner.CallCount >= 2,
            TimeSpan.FromSeconds(5));
        await Task.Delay(100);

        Assert.Equal(2, runner.CallCount);
        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Sweep_allows_coordinator_to_defer_backoff_candidates()
    {
        var runner = new TestRunner
        {
            Result =
                new PathGenerationBatchResult(0, 0, 0, 0, 0),
        };
        var store = new TestPathDataStore();
        var worker = CreateWorker(runner, pathDataStore: store);

        await worker.StartAsync(CancellationToken.None);
        await runner.FirstCall.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, runner.CallCount);
        Assert.Single(runner.Catalog);
        Assert.Equal(0, store.Invalidations);
        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Worker_continues_after_an_unexpected_sweep_failure()
    {
        var runner = new TestRunner
        {
            Result =
                new PathGenerationBatchResult(1, 1, 0, 0, 0),
        };
        var worker = CreateWorker(
            runner,
            pathDataStore: new TestPathDataStore
            {
                ThrowOnInvalidation = true,
            });
        await worker.StartAsync(CancellationToken.None);
        await runner.FirstCall.Task.WaitAsync(TimeSpan.FromSeconds(5));

        worker.TriggerSweep();

        await WaitUntilAsync(
            () => runner.CallCount >= 2,
            TimeSpan.FromSeconds(5));
        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Worker_cancels_gracefully_while_waiting_for_startup()
    {
        var worker = CreateWorker(
            new TestRunner(),
            waitForReady: async ct =>
                await Task.Delay(Timeout.InfiniteTimeSpan, ct));
        await worker.StartAsync(CancellationToken.None);

        var stop = worker.StopAsync(CancellationToken.None);

        await stop.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static AutomaticPathGenerationWorker CreateWorker(
        TestRunner runner,
        Func<CancellationToken, Task>? waitForReady = null,
        TestPathDataStore? pathDataStore = null)
        => new(
            FestivalService.CreateFromSongCatalogSnapshot(
            [
                new Song
                {
                    track = new Track
                    {
                        su = "song",
                        tt = "Song",
                        an = "Artist",
                    },
                },
            ]),
            null!,
            runner,
            pathDataStore ?? new TestPathDataStore(),
            new FSTService.Api.SongsCacheService(),
            null!,
            null!,
            null!,
            Options.Create(new ScraperOptions
            {
                EnableAutomaticPathGeneration = true,
                EnablePathGeneration = true,
            }),
            Options.Create(new JsonOptions()),
            NullLogger<AutomaticPathGenerationWorker>.Instance,
            waitForReady ?? (_ => Task.CompletedTask),
            TimeSpan.FromMinutes(1));

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException();
            await Task.Delay(10);
        }
    }

    private sealed class TestRunner : IAutomaticPathGenerationRunner
    {
        private readonly Func<int, Task<PathGenerationBatchResult>>? _run;
        private int _callCount;

        public TestRunner(
            Func<int, Task<PathGenerationBatchResult>>? run = null)
        {
            _run = run;
        }

        public PathGenerationBatchResult Result { get; set; } =
            new(0, 0, 0, 0, 0);
        public TaskCompletionSource FirstCall { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int CallCount => Volatile.Read(ref _callCount);
        public IReadOnlyCollection<Song> Catalog { get; private set; } = [];

        public async Task<PathGenerationBatchResult>
            GenerateAutomaticPathsAsync(
                IReadOnlyCollection<Song> songs,
                CancellationToken ct)
        {
            Catalog = songs;
            var call = Interlocked.Increment(ref _callCount);
            FirstCall.TrySetResult();
            return _run is null
                ? Result
                : await _run(call).WaitAsync(ct);
        }
    }

    private sealed class TestPathDataStore : IPathDataStore
    {
        public int Invalidations { get; private set; }
        public bool ThrowOnInvalidation { get; init; }

        public Dictionary<string, PathGenerationState>
            GetPathGenerationStates() => [];

        public PathGenerationState? GetPathGenerationState(
            string songId) => null;

        public HashSet<string> GetPendingPathGenerationSongIds() => [];

        public Dictionary<string, SongMaxScores>
            GetAllMaxScores() => [];

        public void InvalidateCachedState()
        {
            Invalidations++;
            if (ThrowOnInvalidation)
                throw new InvalidOperationException(
                    "Injected path cache invalidation failure.");
        }

        public Task<PathGenerationPromotionOutcome>
            TryPromoteGenerationAsync(
                PathGenerationPromotion promotion,
                CancellationToken ct)
            => throw new NotSupportedException();

        public Task AppendPathGenerationErrorAsync(
            PathGenerationError error,
            CancellationToken ct)
            => Task.CompletedTask;
    }
}

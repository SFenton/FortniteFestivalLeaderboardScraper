using System.Text.Json;
using System.Reflection;
using System.Threading.Channels;
using FortniteFestival.Core;
using FortniteFestival.Core.Services;
using FSTService.Api;
using FSTService.Persistence;
using FSTService.Scraping;
using FSTService.Sync.Hints;
using FSTService.Sync.Songs;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Npgsql;

namespace FSTService.Tests.Unit;

public sealed class SongsSyncProjectionServiceTests
{
    [Fact]
    public async Task Hosted_projection_publishes_startup_and_publication_changes()
    {
        using var fixture = new Fixture();
        fixture.Options.RebuildDebounce = TimeSpan.FromMilliseconds(20);
        fixture.Options.RebuildMaxWait = TimeSpan.FromMilliseconds(100);
        var notifications = Channel.CreateUnbounded<string>();
        fixture.Hints.When(h => h.Notify(Arg.Any<string>()))
            .Do(call => notifications.Writer.TryWrite(call.Arg<string>()));

        await fixture.Service.StartAsync(CancellationToken.None);
        try
        {
            Assert.Equal("songs", await notifications.Reader.ReadAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(42, fixture.Store.GetView()!.PublicationId);

            fixture.PublicationId = 43;
            fixture.Service.Request("publication");
            Assert.Equal("songs", await notifications.Reader.ReadAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(43, fixture.Store.GetView()!.PublicationId);
            Assert.Equal(2, fixture.Store.GetView()!.Revision);
        }
        finally
        {
            await fixture.Service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Reconcile_publishes_snapshot_and_only_advances_for_a_change()
    {
        using var fixture = new Fixture();
        fixture.Meta.GetCurrentSeason().Returns(7);

        Assert.True(await fixture.Service.ReconcileOnceAsync(CancellationToken.None));
        var first = fixture.Store.GetView()!;
        Assert.Equal(42, first.PublicationId);
        Assert.Equal(7, first.CurrentSeason);
        Assert.Equal(1, first.Revision);
        Assert.Equal("Title", first.Items["song-a"].Song.GetProperty("title").GetString());
        Assert.False(await fixture.Service.ReconcileOnceAsync(CancellationToken.None));

        fixture.Meta.GetCurrentSeason().Returns(8);
        Assert.True(await fixture.Service.ReconcileOnceAsync(CancellationToken.None));
        var next = fixture.Store.GetView()!;
        Assert.Equal(2, next.Revision);
        Assert.Equal(8, next.CurrentSeason);
        Assert.Equal("meta", next.Changes.Last().Kind);
    }

    [Fact]
    public async Task Reconcile_does_not_write_when_disabled_or_writer_is_busy()
    {
        using var fixture = new Fixture();
        fixture.Options.Enabled = false;
        Assert.False(await fixture.Service.ReconcileOnceAsync(CancellationToken.None));
        Assert.Null(fixture.Store.GetView());
        fixture.Options.Enabled = true;
        Assert.True(fixture.Store.TryAcquireWriterLock(out var lease));
        using (lease)
        {
            Assert.False(await fixture.Service.ReconcileOnceAsync(CancellationToken.None));
            Assert.Null(fixture.Store.GetView());
        }

        Assert.True(await fixture.Service.ReconcileOnceAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Reconcile_discards_snapshots_when_catalog_changes_each_attempt()
    {
        using var fixture = new Fixture();
        fixture.Paths.GetLiveAllMaxScores().Returns(_ =>
        {
            fixture.Cache.Invalidate();
            return new Dictionary<string, SongMaxScores>();
        });

        Assert.False(await fixture.Service.ReconcileOnceAsync(CancellationToken.None));
        fixture.Paths.Received(3).GetLiveAllMaxScores();
        Assert.Null(fixture.Store.GetView());
    }

    [Fact]
    public async Task Reconcile_retries_a_stale_capture_and_honors_cancellation()
    {
        using var fixture = new Fixture();
        var calls = 0;
        fixture.Paths.GetLiveAllMaxScores().Returns(_ =>
        {
            if (++calls == 1)
                fixture.Cache.Invalidate();
            return new Dictionary<string, SongMaxScores>();
        });

        Assert.True(await fixture.Service.ReconcileOnceAsync(CancellationToken.None));
        Assert.Equal(2, calls);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => fixture.Service.ReconcileOnceAsync(cancelled.Token));
        Assert.Equal(1, fixture.Store.GetView()!.Revision);
        Assert.Throws<ArgumentException>(() => fixture.Service.Request(" "));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly TemporaryDirectory _temp = new();
        public IMetaDatabase Meta { get; } = Substitute.For<IMetaDatabase>();
        public IPathDataStore Paths { get; } = Substitute.For<IPathDataStore>();
        public long? PublicationId { get; set; } = 42;
        public SongsCacheService Cache { get; }
        public ISyncHintPublisher Hints { get; } = Substitute.For<ISyncHintPublisher>();
        public SongsSyncOptions Options { get; } = new();
        public SongsSyncStore Store { get; }
        public SongsSyncProjectionService Service { get; }

        public Fixture()
        {
            Cache = new SongsCacheService(() => PublicationId);
            Meta.GetPublicationPointerState().Returns(
                new PublicationPointerState(null, null, null, null, null));
            Paths.GetLiveAllMaxScores().Returns(new Dictionary<string, SongMaxScores>());
            var persistence = new GlobalLeaderboardPersistence(
                Meta, NullLoggerFactory.Instance,
                NullLogger<GlobalLeaderboardPersistence>.Instance,
                (NpgsqlDataSource)null!, Microsoft.Extensions.Options.Options.Create(new FeatureOptions()));
            var precomputer = new ScrapeTimePrecomputer(
                persistence, Meta, Paths, new ScrapeProgressTracker(),
                NullLogger<ScrapeTimePrecomputer>.Instance, NullLoggerFactory.Instance,
                new JsonSerializerOptions(JsonSerializerDefaults.Web), new FeatureOptions());
            var festival = FestivalService.CreateFromSongCatalogSnapshot(
                [new Song { track = new Track { su = "song-a", tt = "Title" } }]);
            Store = new SongsSyncStore(
                _temp.Path, Options, NullLogger<SongsSyncStore>.Instance, TimeProvider.System);
            var startup = new StartupInitializer(
                null!, null!, null!, null!, null!,
                Microsoft.Extensions.Options.Options.Create(new ScraperOptions()),
                NullLogger<StartupInitializer>.Instance,
                StartupPublicationReadOnlyState.ForInitializedDatabase());
            var ready = (TaskCompletionSource)typeof(StartupInitializer)
                .GetField("_readySignal", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(startup)!;
            ready.SetResult();
            Service = new SongsSyncProjectionService(
                startup, festival, Paths, Meta, persistence, precomputer, Cache, Store,
                Hints,
                Microsoft.Extensions.Options.Options.Create(Options),
                Microsoft.Extensions.Options.Options.Create(new Microsoft.AspNetCore.Http.Json.JsonOptions()),
                NullLogger<SongsSyncProjectionService>.Instance);
        }

        public void Dispose()
        {
            Service.Dispose();
            _temp.Dispose();
        }
    }
}

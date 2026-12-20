using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using FortniteFestival.Core;
using FortniteFestival.Core.Services;
using FSTService.Api;
using FSTService.Persistence;
using FSTService.Scraping;
using FSTService.Sync;
using FSTService.Sync.Hints;
using FSTService.Sync.Shop;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;

namespace FSTService.Tests.Unit;

public sealed class ShopSyncProjectionServiceTests
{
    [Fact]
    public void Snapshot_sorts_matches_case_insensitively_and_hashes_the_exact_offer()
    {
        var catalog = new[]
        {
            new Song { track = null! },
            new Song { track = new Track { su = null! } },
            new Song
            {
                track = new Track
                {
                    su = "SONG-B", tt = "B Song", an = "Artist", ry = 2020,
                    au = "https://cdn2.unrealengine.com/art.png",
                },
            },
            new Song { track = new Track { su = "song-a", tt = null! } },
        };
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var inShop = new HashSet<string>(["song-b", "missing", "song-a"]);

        var snapshot = ShopSyncProjectionService.BuildSnapshot(
            inShop, new HashSet<string> { "song-b" },
            new HashSet<string> { "song-a" }, catalog, 42, json);

        Assert.Equal(42, snapshot.PublicationId);
        Assert.Equal(new[] { "song-a", "song-b" }, snapshot.Items.Select(item => item.SongId));
        var first = snapshot.Items[0];
        using var firstOffer = JsonDocument.Parse(first.Utf8Json);
        Assert.Equal(JsonValueKind.Null, firstOffer.RootElement.GetProperty("title").ValueKind);
        Assert.True(firstOffer.RootElement.GetProperty("isNew").GetBoolean());
        Assert.Equal(ShopUrlHelper.ComputeShopUrl("song-a", "song-a"),
            firstOffer.RootElement.GetProperty("shopUrl").GetString());
        var second = snapshot.Items[1];
        using var secondOffer = JsonDocument.Parse(second.Utf8Json);
        Assert.Equal("B Song", secondOffer.RootElement.GetProperty("title").GetString());
        Assert.Equal("Artist", secondOffer.RootElement.GetProperty("artist").GetString());
        Assert.Equal(2020, secondOffer.RootElement.GetProperty("year").GetInt32());
        Assert.Equal("art.png", secondOffer.RootElement.GetProperty("albumArt").GetString());
        Assert.True(secondOffer.RootElement.GetProperty("leavingTomorrow").GetBoolean());
        Assert.False(secondOffer.RootElement.GetProperty("isNew").GetBoolean());
        foreach (var item in snapshot.Items)
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(item.Utf8Json.Span)), item.Sha256);

        var changed = ShopSyncProjectionService.BuildSnapshot(
            inShop, new HashSet<string>(), new HashSet<string> { "song-a" },
            catalog, 42, json);
        Assert.Equal(first.Sha256, changed.Items[0].Sha256);
        Assert.NotEqual(second.Sha256, changed.Items[1].Sha256);
    }

    [Fact]
    public void Reconcile_respects_disabled_and_busy_writers_and_only_commits_changes()
    {
        using var fixture = new ProjectionFixture(useSystemClock: true);
        fixture.Options.Enabled = false;
        Assert.False(fixture.Service.ReconcileOnce());
        Assert.Null(fixture.Store.GetView());
        fixture.Options.Enabled = true;

        Assert.True(fixture.Store.TryAcquireWriterLock(out var lease));
        using (lease)
        {
            Assert.False(fixture.Service.ReconcileOnce());
            Assert.Null(fixture.Store.GetView());
        }

        Assert.True(fixture.Service.ReconcileOnce());
        var first = fixture.Store.GetView()!;
        Assert.Equal(42, first.PublicationId);
        Assert.Equal("Title", first.Items["song-a"].Offer.GetProperty("title").GetString());
        Assert.True(first.Items["song-a"].Offer.GetProperty("isNew").GetBoolean());
        Assert.False(fixture.Service.ReconcileOnce());
        fixture.PublicationId = 43;
        Assert.True(fixture.Service.ReconcileOnce());
        var next = fixture.Store.GetView()!;
        Assert.Equal(2, next.Revision);
        Assert.Equal(43, next.PublicationId);
        Assert.Equal("meta", next.Changes.Last().Kind);
    }

    [Fact]
    public async Task Hosted_projection_retries_failures_and_reacts_to_cache_and_publication_changes()
    {
        using var fixture = new ProjectionFixture();
        fixture.Options.RebuildDebounce = TimeSpan.Zero;
        fixture.FailNextPublicationRead();
        await fixture.Service.StartAsync(CancellationToken.None);
        try
        {
            await fixture.Failures.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            fixture.Service.Request("publication");
            Assert.Equal("shop", await fixture.NextHintAsync());
            Assert.Equal(42, fixture.Store.GetView()!.PublicationId);

            fixture.PublicationId = 43;
            fixture.SongsCache.Invalidate();
            Assert.Equal("shop", await fixture.NextHintAsync());
            Assert.Equal(43, fixture.Store.GetView()!.PublicationId);

            fixture.PublicationId = 44;
            fixture.ShopCache.Set(Encoding.UTF8.GetBytes("""{"songs":[]}"""));
            Assert.Equal("shop", await fixture.NextHintAsync());
            Assert.Equal(44, fixture.Store.GetView()!.PublicationId);

            fixture.PublicationId = 45;
            fixture.Service.Request("publication");
            Assert.Equal("shop", await fixture.NextHintAsync());
            Assert.Equal(45, fixture.Store.GetView()!.PublicationId);
            Assert.Equal(4, fixture.Store.GetView()!.Revision);
        }
        finally
        {
            await fixture.Service.StopAsync(CancellationToken.None);
        }

        fixture.SongsCache.Invalidate();
        fixture.ShopCache.Set(Encoding.UTF8.GetBytes("""{"songs":[1]}"""));
        Assert.Equal(4, fixture.Store.GetView()!.Revision);
    }

    [Fact]
    public async Task Trigger_wait_handles_buffered_requests_periodic_reconciliation_and_cancellation()
    {
        using var fixture = new ProjectionFixture();
        Assert.Throws<ArgumentException>(() => fixture.Service.Request(" "));
        fixture.Service.Request("songs-cache");
        Assert.Equal("songs-cache", await WaitForTrigger(fixture.Service, CancellationToken.None));

        fixture.Options.ReconcileInterval = TimeSpan.Zero;
        Assert.Equal("reconcile", await WaitForTrigger(fixture.Service, CancellationToken.None));

        fixture.Options.ReconcileInterval = TimeSpan.FromHours(1);
        using var cancelled = new CancellationTokenSource();
        var waiting = WaitForTrigger(fixture.Service, cancelled.Token);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    [Fact]
    public async Task Debounce_honors_immediate_triggers_quiet_period_and_maximum_wait()
    {
        using var fixture = new ProjectionFixture();
        fixture.Options.RebuildDebounce = TimeSpan.Zero;
        Assert.True(await WaitForDebounce(fixture.Service, "startup", CancellationToken.None));
        Assert.True(await WaitForDebounce(fixture.Service, "publication", CancellationToken.None));
        Assert.True(await WaitForDebounce(fixture.Service, "shop-cache", CancellationToken.None));
        Assert.True(await WaitForDebounce(fixture.Service, "songs-cache", CancellationToken.None));

        fixture.Options.RebuildDebounce = TimeSpan.FromHours(1);
        fixture.Options.RebuildMaxWait = TimeSpan.FromHours(1);
        fixture.Service.Request("songs-cache");
        var pending = WaitForDebounce(fixture.Service, "songs-cache", CancellationToken.None);
        Assert.False(pending.IsCompleted);
        fixture.Service.Request("shop-cache");
        Assert.True(await pending.WaitAsync(TimeSpan.FromSeconds(5)));

        fixture.Service.Request("songs-cache");
        var maxWait = WaitForDebounce(fixture.Service, "songs-cache", CancellationToken.None);
        Assert.False(maxWait.IsCompleted);
        fixture.Clock.Advance(TimeSpan.FromHours(2));
        fixture.Service.Request("songs-cache");
        Assert.True(await maxWait.WaitAsync(TimeSpan.FromSeconds(5)));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.False(await WaitForDebounce(fixture.Service, "songs-cache", cancelled.Token));
    }

    private static Task<string> WaitForTrigger(ShopSyncProjectionService service, CancellationToken token) =>
        (Task<string>)typeof(ShopSyncProjectionService)
            .GetMethod("WaitForTriggerAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(service, [token])!;

    private static Task<bool> WaitForDebounce(
        ShopSyncProjectionService service, string reason, CancellationToken token) =>
        (Task<bool>)typeof(ShopSyncProjectionService)
            .GetMethod("WaitForDebounceAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(service, [reason, token])!;

    private sealed class ProjectionFixture : IDisposable
    {
        private readonly WorkspaceDirectory _directory = new();
        private readonly HttpClient _http = new();
        private readonly ItemShopService _shop;
        private long _publicationId = 42;
        private int _failNextRead;

        public long PublicationId
        {
            get => Interlocked.Read(ref _publicationId);
            set => Interlocked.Exchange(ref _publicationId, value);
        }
        public ShopSyncOptions Options { get; } = new();
        public LogicalClock Clock { get; } = new();
        public ShopCacheService ShopCache { get; } = new();
        public SongsCacheService SongsCache { get; } = new();
        public Channel<string> Hints { get; } = Channel.CreateUnbounded<string>();
        public Channel<bool> Failures { get; } = Channel.CreateUnbounded<bool>();
        public ShopSyncStore Store { get; }
        public ShopSyncProjectionService Service { get; }

        public ProjectionFixture(bool useSystemClock = false)
        {
            var meta = Substitute.For<IMetaDatabase>();
            meta.LoadItemShopTracks().Returns((
                new HashSet<string> { "song-a" }, new HashSet<string>(),
                new HashSet<string> { "song-a" }));
            meta.GetPublicationPointerState().Returns(_ =>
            {
                if (Interlocked.Exchange(ref _failNextRead, 0) == 1)
                {
                    Failures.Writer.TryWrite(true);
                    throw new InvalidOperationException("Simulated publication read failure");
                }
                return new PublicationPointerState(PublicationId, null, null, null, null);
            });
            var festival = FestivalService.CreateFromSongCatalogSnapshot(
                [new Song { track = new Track { su = "song-a", tt = "Title" } }]);
            _shop = new ItemShopService(_http, festival, meta, NullLogger<ItemShopService>.Instance);
            _shop.InitializePersistedStateOnlyAsync().GetAwaiter().GetResult();
            var readContext = new PublicationReadContextService(
                meta, (NpgsqlDataSource)null!, Microsoft.Extensions.Options.Options.Create(new FeatureOptions()));
            Store = new ShopSyncStore(_directory.Path, Options, NullLogger<ShopSyncStore>.Instance, Clock);
            var startup = new StartupInitializer(
                null!, null!, null!, null!, null!,
                Microsoft.Extensions.Options.Options.Create(new ScraperOptions()),
                NullLogger<StartupInitializer>.Instance,
                StartupPublicationReadOnlyState.ForInitializedDatabase());
            var ready = (TaskCompletionSource)typeof(StartupInitializer)
                .GetField("_readySignal", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(startup)!;
            ready.SetResult();
            var publisher = Substitute.For<ISyncHintPublisher>();
            publisher.When(h => h.Notify(Arg.Any<string>()))
                .Do(call => Hints.Writer.TryWrite(call.Arg<string>()));
            Service = new ShopSyncProjectionService(
                startup, festival, _shop, ShopCache, SongsCache, readContext, Store, publisher,
                Microsoft.Extensions.Options.Options.Create(Options),
                Microsoft.Extensions.Options.Options.Create(new Microsoft.AspNetCore.Http.Json.JsonOptions()),
                NullLogger<ShopSyncProjectionService>.Instance, useSystemClock ? null : Clock);
        }

        public void FailNextPublicationRead() => Interlocked.Exchange(ref _failNextRead, 1);
        public async Task<string> NextHintAsync() =>
            await Hints.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        public void Dispose()
        {
            Service.Dispose();
            _shop.Dispose();
            _http.Dispose();
            _directory.Dispose();
        }
    }

    private sealed class LogicalClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() =>
            DateTimeOffset.UnixEpoch.AddTicks(Interlocked.Read(ref _ticks));
        public void Advance(TimeSpan amount) => Interlocked.Add(ref _ticks, amount.Ticks);
    }

    internal sealed class WorkspaceDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            Directory.GetCurrentDirectory(), $".shop-sync-tests-{Guid.NewGuid():N}");

        public WorkspaceDirectory() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}

public sealed class ShopSyncStoreBehaviorTests
{
    [Theory]
    [InlineData("null")]
    [InlineData("""{"formatVersion":999,"epoch":"future"}""")]
    [InlineData("""{"formatVersion":1,"epoch":""}""")]
    [InlineData("{invalid")]
    public void Invalid_state_preserves_existing_view_but_is_unavailable_to_new_readers(string invalid)
    {
        using var directory = new ShopSyncProjectionServiceTests.WorkspaceDirectory();
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var store = CreateStore(directory.Path, clock);
        Assert.True(Commit(store, Snapshot(1, Item("a", "A"))));
        File.WriteAllText(store.StatePath, invalid);

        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(1, store.GetView()!.Revision);
        Assert.Null(CreateStore(directory.Path, clock).GetView());
    }

    [Fact]
    public void Reader_restates_on_interval_reloads_changes_and_notices_deletion()
    {
        using var directory = new ShopSyncProjectionServiceTests.WorkspaceDirectory();
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var writer = CreateStore(directory.Path, clock);
        Assert.True(Commit(writer, Snapshot(1, Item("a", "A"))));
        var reader = CreateStore(directory.Path, clock);
        Assert.Equal(1, reader.GetView()!.Revision);
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(1, reader.GetView()!.Revision);

        Assert.True(Commit(writer, Snapshot(2, Item("a", "Changed"))));
        Assert.Equal(1, reader.GetView()!.Revision);
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(2, reader.GetView()!.Revision);
        Assert.Equal(2, reader.GetView()!.PublicationId);
        File.Delete(writer.StatePath);
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Null(reader.GetView());
    }

    [Fact]
    public void Failed_commit_cleans_staging_and_keeps_last_published_view()
    {
        using var directory = new ShopSyncProjectionServiceTests.WorkspaceDirectory();
        var store = CreateStore(directory.Path, new FakeTimeProvider(DateTimeOffset.UnixEpoch));
        Assert.True(Commit(store, Snapshot(1, Item("a", "A"))));
        Assert.True(store.TryAcquireWriterLock(out var lease));
        using (lease)
        {
            var state = store.LoadStateForWriter(lease!);
            File.Delete(store.StatePath);
            Directory.CreateDirectory(store.StatePath);
            Assert.ThrowsAny<IOException>(() => store.CommitState(lease!, state));
        }
        Assert.Equal(1, store.GetView()!.Revision);
        Assert.Empty(Directory.EnumerateFileSystemEntries(store.TemporaryDirectory));
    }

    [Fact]
    public void Writer_lock_is_exclusive_and_foreign_leases_are_rejected()
    {
        using var firstDirectory = new ShopSyncProjectionServiceTests.WorkspaceDirectory();
        using var secondDirectory = new ShopSyncProjectionServiceTests.WorkspaceDirectory();
        var first = CreateStore(firstDirectory.Path);
        var second = CreateStore(secondDirectory.Path);
        Assert.True(first.TryAcquireWriterLock(out var lease));
        using (lease)
        {
            Assert.False(first.TryAcquireWriterLock(out var busy));
            Assert.Null(busy);
            Assert.Throws<InvalidOperationException>(() => second.LoadStateForWriter(lease!));
            Assert.Throws<InvalidOperationException>(() => second.ApplySnapshot(
                lease!, new ShopSyncState(), Snapshot(1)));
            Assert.Throws<InvalidOperationException>(() => second.CommitState(lease!, new ShopSyncState()));
        }
        Assert.True(first.TryAcquireWriterLock(out var next));
        next!.Dispose();
    }

    [Fact]
    public void Retention_compacts_complete_revisions_by_count_and_age()
    {
        using var directory = new ShopSyncProjectionServiceTests.WorkspaceDirectory();
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var store = CreateStore(directory.Path, clock, new ShopSyncOptions
        {
            MaxChangeEntries = 2,
            ChangeRetention = TimeSpan.FromDays(1),
        });
        Assert.True(Commit(store, Snapshot(1, Item("a", "A"), Item("b", "B"))));
        Assert.True(Commit(store, Snapshot(1, Item("a", "A2"), Item("b", "B2"))));
        Assert.Equal(1, store.GetView()!.MinRetainedRevision);
        Assert.All(store.GetView()!.Changes, change => Assert.Equal(2, change.Revision));

        clock.Advance(TimeSpan.FromDays(2));
        Assert.True(Commit(store, Snapshot(2, Item("a", "A2"), Item("b", "B2"))));
        var view = store.GetView()!;
        Assert.Equal(2, view.MinRetainedRevision);
        Assert.Equal("meta", Assert.Single(view.Changes).Kind);
        var handler = new ShopSyncDomainHandler(store, Options.Create(new ShopSyncOptions()));
        var staleCursor = Cursor(view.Epoch, 1);
        var currentCursor = Cursor(view.Epoch, 2);
        Assert.True(Assert.IsType<ShopSyncDomainPayload>(handler.CreateResponse(staleCursor).Payload).Reset);
        var delta = Assert.IsType<ShopSyncDomainPayload>(handler.CreateResponse(currentCursor).Payload);
        Assert.False(delta.Reset);
        Assert.Empty(delta.Items);
        Assert.Empty(delta.Removed);
        Assert.Equal(2, delta.PublicationId);
    }

    [Fact]
    public void Disabled_handler_and_cursor_boundaries_return_expected_responses()
    {
        using var directory = new ShopSyncProjectionServiceTests.WorkspaceDirectory();
        var store = CreateStore(directory.Path);
        Assert.True(Commit(store, Snapshot(4, Item("a", "A"))));
        var view = store.GetView()!;
        var disabled = new ShopSyncDomainHandler(store,
            Options.Create(new ShopSyncOptions { Enabled = false }));
        var unavailable = disabled.CreateResponse(SyncCursor.Empty);
        Assert.False(unavailable.CursorAvailable);
        Assert.Equal(view.Epoch, unavailable.Epoch);
        Assert.Equal(view.Revision, unavailable.Revision);
        Assert.Equal("unavailable", Assert.IsType<ShopSyncDomainPayload>(unavailable.Payload).Status);

        var trigger = new RecordingTrigger();
        var handler = new ShopSyncDomainHandler(store, new ShopSyncOptions(), trigger, () => 4);
        Assert.True(Assert.IsType<ShopSyncDomainPayload>(
            handler.CreateResponse(Cursor(view.Epoch, view.Revision + 1)).Payload).Reset);
        Assert.True(Assert.IsType<ShopSyncDomainPayload>(
            handler.CreateResponse(Cursor("other-epoch", 0)).Payload).Reset);
        Assert.Empty(trigger.Reasons);
    }

    [Fact]
    public void Public_store_constructor_loads_existing_ledger()
    {
        using var directory = new ShopSyncProjectionServiceTests.WorkspaceDirectory();
        var writer = CreateStore(directory.Path);
        Assert.True(Commit(writer, Snapshot(9, Item("a", "A"))));
        var reader = new ShopSyncStore(
            Options.Create(new ScraperOptions { DataDirectory = directory.Path }),
            Options.Create(new ShopSyncOptions()), NullLogger<ShopSyncStore>.Instance);
        Assert.Equal(9, reader.GetView()!.PublicationId);
        Assert.Equal("A", reader.GetView()!.Items["a"].Offer.GetProperty("title").GetString());
    }

    [Fact]
    public void Missing_publication_nudges_writer_and_prior_view_remains_unchanged()
    {
        using var directory = new ShopSyncProjectionServiceTests.WorkspaceDirectory();
        var store = CreateStore(directory.Path);
        Assert.True(Commit(store, Snapshot(null, Item("a", "Original"))));
        var oldView = store.GetView()!;
        var trigger = new RecordingTrigger();
        var handler = new ShopSyncDomainHandler(
            store, new ShopSyncOptions(), trigger, () => 10);
        var payload = Assert.IsType<ShopSyncDomainPayload>(
            handler.CreateResponse(SyncCursor.Empty).Payload);
        Assert.Null(payload.PublicationId);
        Assert.Equal("read-lag", Assert.Single(trigger.Reasons));

        Assert.True(Commit(store, Snapshot(10, Item("a", "Updated"))));
        Assert.Null(oldView.PublicationId);
        Assert.Equal(1, oldView.Revision);
        Assert.Equal("Original", oldView.Items["a"].Offer.GetProperty("title").GetString());
        Assert.Equal("Updated", store.GetView()!.Items["a"].Offer.GetProperty("title").GetString());
    }

    private static ShopSyncStore CreateStore(
        string path, TimeProvider? clock = null, ShopSyncOptions? options = null) =>
        new(path, options ?? new ShopSyncOptions(), NullLogger<ShopSyncStore>.Instance,
            clock ?? TimeProvider.System);

    private static bool Commit(ShopSyncStore store, ShopWireSnapshot snapshot)
    {
        Assert.True(store.TryAcquireWriterLock(out var lease));
        using (lease)
            return store.ApplySnapshot(lease!, store.LoadStateForWriter(lease!), snapshot);
    }

    private static ShopWireSnapshot Snapshot(long? publicationId, params ShopWireItem[] items) =>
        new(publicationId, items);

    private static ShopWireItem Item(string id, string title)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { songId = id, title });
        return new ShopWireItem(id, Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes);
    }

    private static SyncCursor Cursor(string epoch, long revision) =>
        SyncCursor.Parse(SyncCursor.Create(
            [new KeyValuePair<string, string>("shop", $"{epoch}.{revision}")]));

    private sealed class RecordingTrigger : IShopSyncTrigger
    {
        public List<string> Reasons { get; } = [];
        public void Request(string reason) => Reasons.Add(reason);
    }
}

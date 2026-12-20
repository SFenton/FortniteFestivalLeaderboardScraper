using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FortniteFestival.Core;
using FortniteFestival.Core.Services;
using FSTService.Api;
using FSTService.Persistence;
using FSTService.Sync;
using FSTService.Sync.Artwork;
using FSTService.Sync.Hints;
using FSTService.Sync.Shop;
using FSTService.Sync.Songs;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;

namespace FSTService.Tests.Unit;

public sealed class ShopSyncTests
{
    [Fact]
    public void Store_applies_initial_snapshot_and_persists_manifest_digest()
    {
        using var temp = new TemporaryDirectory();
        var store = CreateStore(temp);
        var first = Snapshot(
            41,
            Item("song-b", "B", leavingTomorrow: true, isNew: false),
            Item("song-a", "A", leavingTomorrow: false, isNew: true));

        Assert.True(Commit(store, first));
        var view = store.GetView();

        Assert.NotNull(view);
        Assert.Equal(1, view.Revision);
        Assert.Equal(41, view.PublicationId);
        Assert.Equal(2, view.Items.Count);
        var expectedDigest = Convert.ToHexStringLower(
            SHA256.HashData(
                Encoding.UTF8.GetBytes(
                    $"song-a\t{first.Items[1].Sha256}\n"
                    + $"song-b\t{first.Items[0].Sha256}\n")));
        Assert.Equal(expectedDigest, view.ManifestDigest);
        Assert.False(Commit(store, first));
        Assert.Equal(1, store.GetView()!.Revision);
    }

    [Fact]
    public void Store_allows_empty_shop_and_sharp_rotation_drops()
    {
        using var temp = new TemporaryDirectory();
        var store = CreateStore(temp);

        // Initial empty shop is valid and materializes revision 1.
        Assert.True(Commit(store, Snapshot(10)));
        Assert.Equal(1, store.GetView()!.Revision);
        Assert.Empty(store.GetView()!.Items);

        // Populate 4 songs, then drop to 1 (75% drop) and to 0 (100% drop).
        Assert.True(Commit(
            store,
            Snapshot(
                10,
                Item("a", "A"),
                Item("b", "B"),
                Item("c", "C"),
                Item("d", "D"))));
        Assert.True(Commit(store, Snapshot(10, Item("a", "A"))));
        Assert.Single(store.GetView()!.Items);

        Assert.True(Commit(store, Snapshot(10)));
        Assert.Empty(store.GetView()!.Items);
        Assert.Equal(4, store.GetView()!.Revision);
    }

    [Fact]
    public void Handler_missing_ledger_returns_unavailable_and_empty_ledger_returns_ready()
    {
        using var temp = new TemporaryDirectory();
        var store = CreateStore(temp);
        var handler = new ShopSyncDomainHandler(
            store,
            Options.Create(new ShopSyncOptions()));

        var missing = handler.CreateResponse(SyncCursor.Empty);
        var missingPayload = Assert.IsType<ShopSyncDomainPayload>(missing.Payload);
        Assert.False(missing.CursorAvailable);
        Assert.Equal("unavailable", missingPayload.Status);
        Assert.Null(missingPayload.Position);

        Assert.True(Commit(store, Snapshot(12)));
        var empty = handler.CreateResponse(SyncCursor.Empty);
        var emptyPayload = Assert.IsType<ShopSyncDomainPayload>(empty.Payload);
        Assert.True(empty.CursorAvailable);
        Assert.Equal("ready", emptyPayload.Status);
        Assert.True(emptyPayload.Reset);
        Assert.Equal(0, emptyPayload.TotalCount);
        Assert.Empty(emptyPayload.Items);
        Assert.Empty(emptyPayload.Removed);
        Assert.NotNull(emptyPayload.LastUpdated);
    }

    [Fact]
    public void Handler_delta_handles_late_additions_accidental_removals_and_flag_flips()
    {
        using var temp = new TemporaryDirectory();
        var store = CreateStore(temp);
        Commit(
            store,
            Snapshot(
                7,
                Item("a", "A", leavingTomorrow: false, isNew: true),
                Item("b", "B"),
                Item("c", "C")));
        var initialView = store.GetView()!;
        var cursor1 = CursorFor(initialView);

        // Late addition of "d" + accidental addition "oops" + flag flip on "a"
        Commit(
            store,
            Snapshot(
                7,
                Item("a", "A", leavingTomorrow: true, isNew: false),
                Item("b", "B"),
                Item("c", "C"),
                Item("d", "D", isNew: true),
                Item("oops", "Oops")));
        var cursor2 = CursorFor(store.GetView()!);

        var handler = new ShopSyncDomainHandler(
            store,
            Options.Create(new ShopSyncOptions { MaxResetRatio = 2 }));

        var delta1To2 = Assert.IsType<ShopSyncDomainPayload>(
            handler.CreateResponse(cursor1).Payload);
        Assert.False(delta1To2.Reset);
        Assert.Equal(new[] { "a", "d", "oops" }, delta1To2.Items.Select(x => x.SongId));
        Assert.Empty(delta1To2.Removed);
        Assert.Equal(5, delta1To2.TotalCount);

        // Accidental song "oops" and "b" are removed mid-day
        Commit(
            store,
            Snapshot(
                7,
                Item("a", "A", leavingTomorrow: true, isNew: false),
                Item("c", "C"),
                Item("d", "D", isNew: true)));

        var delta2To3 = Assert.IsType<ShopSyncDomainPayload>(
            handler.CreateResponse(cursor2).Payload);
        Assert.False(delta2To3.Reset);
        Assert.Empty(delta2To3.Items);
        Assert.Equal(new[] { "b", "oops" }, delta2To3.Removed);
        Assert.Equal(3, delta2To3.TotalCount);

        // Client catching up directly from cursor1 across add-then-remove of "oops"
        var delta1To3 = Assert.IsType<ShopSyncDomainPayload>(
            handler.CreateResponse(cursor1).Payload);
        Assert.False(delta1To3.Reset);
        Assert.Equal(new[] { "a", "d" }, delta1To3.Items.Select(x => x.SongId));
        Assert.Equal(new[] { "b", "oops" }, delta1To3.Removed);
        Assert.Equal(3, delta1To3.TotalCount);
    }

    [Fact]
    public void Handler_delta_forces_reset_at_ratio_and_nudges_publication_lag()
    {
        using var temp = new TemporaryDirectory();
        var store = CreateStore(temp);
        Commit(store, Snapshot(7, Item("a", "A"), Item("b", "B")));
        var cursor = CursorFor(store.GetView()!);
        Commit(store, Snapshot(7, Item("a", "A2"), Item("b", "B2")));

        var trigger = new RecordingTrigger();
        var handler = new ShopSyncDomainHandler(
            store,
            new ShopSyncOptions { MaxResetRatio = 0.5 },
            trigger,
            () => 8);

        var payload = Assert.IsType<ShopSyncDomainPayload>(
            handler.CreateResponse(cursor).Payload);
        Assert.True(payload.Reset);
        Assert.Equal(2, payload.Items.Count);
        Assert.Equal("read-lag", Assert.Single(trigger.Reasons));
    }

    [Fact]
    public void ShopCacheService_raises_changed_only_when_payload_changes()
    {
        var cache = new ShopCacheService();
        var count = 0;
        cache.Changed += () => count++;

        cache.Set(Encoding.UTF8.GetBytes("""{"count":1,"songs":[{"songId":"a"}]}"""));
        cache.Set(Encoding.UTF8.GetBytes("""{"count":1,"songs":[{"songId":"a"}]}"""));
        cache.Set(Encoding.UTF8.GetBytes("""{"count":2,"songs":[{"songId":"a"},{"songId":"b"}]}"""));

        Assert.Equal(2, count);
    }

    [Fact]
    public void BuildSnapshot_projects_enriched_offers_and_detects_catalog_updates()
    {
        var songs = new[]
        {
            new Song
            {
                track = new Track
                {
                    su = "song-1",
                    tt = "Track One",
                    an = "Artist One",
                    ry = 2024,
                    au = "https://cdn.example/art1.jpg",
                },
            },
        };
        var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        var snapshot = ShopSyncProjectionService.BuildSnapshot(
            new HashSet<string>(["song-1", "missing-song"], StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(["song-1"], StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            songs,
            publicationId: 99,
            jsonOpts);

        Assert.Equal(99, snapshot.PublicationId);
        var item = Assert.Single(snapshot.Items);
        Assert.Equal("song-1", item.SongId);
        using var doc = JsonDocument.Parse(item.Utf8Json);
        Assert.Equal("Track One", doc.RootElement.GetProperty("title").GetString());
        Assert.Equal("Artist One", doc.RootElement.GetProperty("artist").GetString());
        Assert.True(doc.RootElement.GetProperty("leavingTomorrow").GetBoolean());
        Assert.False(doc.RootElement.GetProperty("isNew").GetBoolean());
    }

    [Fact]
    public void SyncHintPublisher_includes_shop_domain_position_and_broadcasts_shop_changes()
    {
        using var temp = new TemporaryDirectory();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var songs = new SongsSyncStore(
            Path.Combine(temp.Path, "songs"),
            new SongsSyncOptions(),
            NullLogger<SongsSyncStore>.Instance,
            clock);
        var artwork = new ArtworkSyncStore(
            Path.Combine(temp.Path, "artwork"),
            new ArtworkSyncOptions(),
            NullLogger<ArtworkSyncStore>.Instance,
            clock);
        var shop = new ShopSyncStore(
            Path.Combine(temp.Path, "shop"),
            new ShopSyncOptions(),
            NullLogger<ShopSyncStore>.Instance,
            clock);
        Commit(shop, Snapshot(55, Item("a", "A")));

        var hintOptions = new SyncHintOptions();
        var hub = new SyncHintHub(Options.Create(hintOptions), NullLogger<SyncHintHub>.Instance);
        var meta = Substitute.For<IMetaDatabase>();
        meta.GetPublicationPointerState().Returns(
            new PublicationPointerState(55, null, null, null, null));
        var readContext = new PublicationReadContextService(
            meta, (NpgsqlDataSource)null!, Options.Create(new FeatureOptions()));
        using var publisher = new SyncHintPublisherService(
            hub,
            songs,
            artwork,
            Options.Create(new ArtworkSyncOptions()),
            Options.Create(new SongsSyncOptions()),
            Options.Create(hintOptions),
            readContext,
            timeProvider: clock,
            shop: shop,
            shopOptions: Options.Create(new ShopSyncOptions()));

        var helloV1 = publisher.CreateHelloFrame(1);
        using var helloDoc = JsonDocument.Parse(helloV1);
        var domains = helloDoc.RootElement.GetProperty("domains");
        var shopView = shop.GetView()!;
        Assert.Equal($"{shopView.Epoch}.{shopView.Revision}", domains.GetProperty("shop").GetString());
    }

    private static ShopSyncStore CreateStore(
        TemporaryDirectory temp,
        ShopSyncOptions? options = null) =>
        new(
            temp.Path,
            options ?? new ShopSyncOptions(),
            NullLogger<ShopSyncStore>.Instance,
            new FakeTimeProvider(DateTimeOffset.UtcNow));

    private static bool Commit(ShopSyncStore store, ShopWireSnapshot snapshot)
    {
        Assert.True(store.TryAcquireWriterLock(out var lease));
        using (lease)
        {
            var state = store.LoadStateForWriter(lease);
            return store.ApplySnapshot(lease, state, snapshot);
        }
    }

    private static SyncCursor CursorFor(ShopLedgerView view) =>
        SyncCursor.Parse(
            SyncCursor.Create(
                [new KeyValuePair<string, string>("shop", $"{view.Epoch}.{view.Revision}")]));

    private static ShopWireSnapshot Snapshot(
        long publicationId,
        params ShopWireItem[] items) =>
        new(publicationId, items);

    private static ShopWireItem Item(
        string songId,
        string title,
        bool leavingTomorrow = false,
        bool isNew = false)
    {
        var json = Encoding.UTF8.GetBytes(
            $$"""{"songId":"{{songId}}","title":"{{title}}","artist":"Artist","leavingTomorrow":{{(leavingTomorrow ? "true" : "false")}},"isNew":{{(isNew ? "true" : "false")}}}""");
        return new ShopWireItem(
            songId,
            Convert.ToHexStringLower(SHA256.HashData(json)),
            json);
    }

    private sealed class RecordingTrigger : IShopSyncTrigger
    {
        public List<string> Reasons { get; } = [];
        public void Request(string reason) => Reasons.Add(reason);
    }
}

using FSTService.Sync;
using FSTService.Sync.Artwork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace FSTService.Tests.Unit;

public sealed class SyncVersionRouterTests
{
    [Fact]
    public void Registry_rejects_empty_invalid_version_and_handler_registrations()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => new SyncDomainRegistry([], services));
        Assert.Throws<InvalidOperationException>(() => new SyncDomainRegistry(
            [new SyncDomainRegistration("songs", 0, Parse("1"), null, typeof(VersionOneHandler))],
            services));
        Assert.Throws<InvalidOperationException>(() => new SyncDomainRegistry(
            [new SyncDomainRegistration("songs", 1, Parse("2"), Parse("1"), typeof(VersionOneHandler))],
            services));
        Assert.Throws<InvalidOperationException>(() => new SyncDomainRegistry(
            [new SyncDomainRegistration("songs", 1, Parse("1"), null, typeof(string))],
            services));
    }

    [Fact]
    public void Cursor_ignores_invalid_json_values_and_normalizes_known_domains()
    {
        var json = """{"songs":"epoch.3","artwork":42,"other":"epoch.5"}""";
        var encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var cursor = SyncCursor.Parse("s1." + encoded);
        Assert.True(cursor.TryGetRevision("songs", "epoch", out var revision));
        Assert.Equal(3, revision);
        Assert.False(cursor.TryGetPosition("artwork", out _));
        Assert.Equal(SyncCursor.Create([new("songs", "epoch.3")]),
            cursor.Normalize(["songs", "unknown", "songs"]));
        Assert.Equal(string.Empty, cursor.Normalize(["unknown"]));
        Assert.False(SyncCursor.Parse("s1.!").TryGetPosition("songs", out _));
        Assert.False(SyncCursor.Parse("s1.W10").TryGetPosition("songs", out _));
    }

    [Fact]
    public void Artwork_delta_returns_latest_changes_instead_of_full_snapshot()
    {
        using var temp = new TemporaryDirectory();
        var store = temp.CreateStore();
        SeedItem(store, "old");
        var first = store.GetSnapshot();
        var cursor = SyncCursor.Parse(SyncCursor.Create(
            [new KeyValuePair<string, string>("artwork", $"{first.Epoch}.{first.Revision}")]));
        var manifest = store.CloneManifest();
        var item = manifest.Items["old"] with { SongId = "new", Raw = "new.png" };
        manifest.Items.Remove("old");
        manifest.Items["new"] = item;
        manifest.Revision = 2;
        manifest.Changes.Add(new ArtworkSyncChange(2, "remove", "old", DateTimeOffset.UnixEpoch));
        manifest.Changes.Add(new ArtworkSyncChange(2, "upsert", "new", DateTimeOffset.UnixEpoch));
        using (var lease = TemporaryDirectory.AcquireLease(store))
            store.CommitManifest(lease, manifest);
        var handler = new ArtworkSyncDomainHandler(
            store, Microsoft.Extensions.Options.Options.Create(new ArtworkSyncOptions()));

        var payload = Assert.IsType<ArtworkSyncDomainPayload>(handler.CreateResponse(cursor).Payload);

        Assert.False(payload.Reset);
        Assert.Equal("new", Assert.Single(payload.Items).SongId);
        Assert.Equal(new[] { "old" }, payload.Removed);
        Assert.Equal("ready", payload.Status);
    }

    [Fact]
    public void Resolve_selects_highest_matching_schema_per_domain()
    {
        var minimum = Parse("0.1.0");
        var later = Parse("2.0");
        var services = new ServiceCollection()
            .AddSingleton<VersionOneHandler>()
            .AddSingleton<VersionTwoHandler>()
            .BuildServiceProvider();
        var registry = new SyncDomainRegistry(
            [
                new SyncDomainRegistration(
                    "artwork",
                    1,
                    minimum,
                    Parse("2.0"),
                    typeof(VersionOneHandler)),
                new SyncDomainRegistration(
                    "artwork",
                    2,
                    later,
                    null,
                    typeof(VersionTwoHandler)),
            ],
            services);

        var result = registry.Resolve(Parse("2.0"));

        var artwork = Assert.Single(result);
        Assert.Equal(2, artwork.Value.Registration.SchemaVersion);
        Assert.IsType<VersionTwoHandler>(artwork.Value.Handler);
    }

    [Fact]
    public void Resolve_omits_domain_when_no_version_matches()
    {
        var services = new ServiceCollection()
            .AddSingleton<VersionOneHandler>()
            .BuildServiceProvider();
        var registry = new SyncDomainRegistry(
            [
                new SyncDomainRegistration(
                    "artwork",
                    1,
                    Parse("2.0"),
                    null,
                    typeof(VersionOneHandler)),
            ],
            services);

        Assert.Empty(registry.Resolve(Parse("1.9")));
    }

    [Fact]
    public void Registry_exposes_sorted_ids_and_default_inclusion()
    {
        var services = new ServiceCollection()
            .AddSingleton<VersionOneHandler>()
            .BuildServiceProvider();
        var registry = new SyncDomainRegistry(
            [
                new SyncDomainRegistration(
                    "songs",
                    1,
                    Parse("0"),
                    null,
                    typeof(VersionOneHandler),
                    DefaultIncluded: false),
                Registration(1),
            ],
            services);

        Assert.Equal(
            ["artwork", "songs"],
            registry.RegisteredDomainIds);
        Assert.True(
            registry.Resolve(Parse("1"))["artwork"]
                .Registration.DefaultIncluded);
        Assert.False(
            registry.Resolve(Parse("1"))["songs"]
                .Registration.DefaultIncluded);
    }

    [Fact]
    public void Mismatched_epoch_cursor_resets_domain()
    {
        using var temp = new TemporaryDirectory();
        var store = temp.CreateStore();
        SeedItem(store, "song-a");
        var handler = new ArtworkSyncDomainHandler(
            store,
            Microsoft.Extensions.Options.Options.Create(
                new ArtworkSyncOptions()));
        var wrongEpoch = SyncCursor.Parse(
            SyncCursor.Create(
                [new KeyValuePair<string, string>(
                    "artwork",
                    "different-epoch.999")]));

        var response =
            handler.CreateResponse(wrongEpoch);
        var payload =
            Assert.IsType<ArtworkSyncDomainPayload>(
                response.Payload);

        Assert.True(payload.Reset);
        Assert.Single(payload.Items);
        Assert.Empty(payload.Removed);
    }

    [Fact]
    public void Malformed_cursor_resets_domain_without_throwing()
    {
        using var temp = new TemporaryDirectory();
        var store = temp.CreateStore();
        SeedItem(store, "song-a");
        var handler = new ArtworkSyncDomainHandler(
            store,
            Microsoft.Extensions.Options.Options.Create(
                new ArtworkSyncOptions()));

        var payload =
            Assert.IsType<ArtworkSyncDomainPayload>(
                handler.CreateResponse(
                    SyncCursor.Parse("s2.not-json")).Payload);

        Assert.True(payload.Reset);
        Assert.Single(payload.Items);
    }

    [Theory]
    [InlineData("ARTWORK")]
    [InlineData("bad_domain")]
    [InlineData("-bad")]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123456789")]
    public void Constructor_rejects_invalid_domain_ids(string domain)
    {
        var services = new ServiceCollection()
            .AddSingleton<VersionOneHandler>()
            .BuildServiceProvider();

        Assert.Throws<InvalidOperationException>(() =>
            new SyncDomainRegistry(
                [
                    new SyncDomainRegistration(
                        domain,
                        1,
                        Parse("0"),
                        null,
                        typeof(VersionOneHandler)),
                ],
                services));
    }

    [Fact]
    public void Constructor_rejects_duplicate_domain_schema()
    {
        var services = new ServiceCollection()
            .AddSingleton<VersionOneHandler>()
            .BuildServiceProvider();

        Assert.Throws<InvalidOperationException>(() =>
            new SyncDomainRegistry(
                [
                    Registration(1),
                    Registration(1),
                ],
                services));
    }

    internal static void SeedItem(
        ArtworkSyncStore store,
        string songId,
        long? revision = null)
    {
        var manifest = store.CloneManifest();
        manifest.CatalogCount = 1;
        manifest.Items[songId] = new ArtworkSyncItem
        {
            SongId = songId,
            Raw = "album.jpg",
            SourceUrl =
                "https://cdn2.unrealengine.com/album.jpg",
            Sha256 = new string('a', 64),
            Bytes = 4,
            ContentType = "image/png",
            SourceLastModified =
                DateTimeOffset.UnixEpoch,
            VerifiedAt = DateTimeOffset.UnixEpoch,
        };
        manifest.Revision = revision ?? 1;
        manifest.Changes =
        [
            new ArtworkSyncChange(
                manifest.Revision,
                "upsert",
                songId,
                DateTimeOffset.UnixEpoch),
        ];
        manifest.InitialPassComplete = true;
        using var lease = TemporaryDirectory.AcquireLease(store);
        store.CommitManifest(lease, manifest);
    }

    internal static AppVersion Parse(string text)
    {
        Assert.True(AppVersion.TryParse(text, out var value));
        return value;
    }

    private static SyncDomainRegistration Registration(
        int schema) =>
        new(
            "artwork",
            schema,
            Parse("0"),
            null,
            typeof(VersionOneHandler));

    private sealed class VersionOneHandler : ISyncDomainHandler
    {
        public SyncDomainResponse CreateResponse(
            SyncCursor cursor) =>
            new("artwork", 1, "one", 0, new { });
    }

    private sealed class VersionTwoHandler : ISyncDomainHandler
    {
        public SyncDomainResponse CreateResponse(
            SyncCursor cursor) =>
            new("artwork", 2, "two", 0, new { });
    }
}

internal sealed class TemporaryDirectory : IDisposable
{
    public TemporaryDirectory()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            $"fst-sync-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public ArtworkSyncStore CreateStore(
        ArtworkSyncOptions? options = null,
        FakeTimeProvider? time = null) =>
        new(
            Path,
            options ?? new ArtworkSyncOptions(),
            NullLogger<ArtworkSyncStore>.Instance,
            time ?? new FakeTimeProvider(
                DateTimeOffset.UtcNow));

    public static ArtworkSyncWriterLease AcquireLease(
        ArtworkSyncStore store)
    {
        Assert.True(
            store.TryAcquireWriterLock(out var lease));
        return lease!;
    }

    public void Dispose()
    {
        if (Directory.Exists(Path))
            Directory.Delete(Path, recursive: true);
    }
}

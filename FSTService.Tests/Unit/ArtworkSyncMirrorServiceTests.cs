using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using FortniteFestival.Core;
using FSTService.Sync;
using FSTService.Sync.Artwork;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FSTService.Tests.Unit;

public sealed class ArtworkSyncMirrorServiceTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Reconcile_downloads_sniffs_hashes_and_marks_ready()
    {
        using var temp = new TemporaryDirectory();
        var time = new FakeTimeProvider(Now);
        var store = temp.CreateStore(
            options: new ArtworkSyncOptions(),
            time);
        var payload = Png(37);
        var http = new RecordingHandler(
            () => Response(
                HttpStatusCode.OK,
                payload));
        var mirror = CreateMirror(
            [Song("song-a", AlbumUrl("song-a.png"), Now.UtcDateTime)],
            store,
            http,
            time);

        var pass = await mirror.ReconcileOnceAsync(
            CancellationToken.None);
        var snapshot = store.GetSnapshot();
        var item = Assert.Single(snapshot.Items).Value;
        var expectedSha = Convert.ToHexStringLower(
            SHA256.HashData(payload));

        Assert.Equal(1, http.RequestCount);
        Assert.Equal(1, pass.DownloadAttempts);
        Assert.False(pass.Aborted);
        Assert.True(snapshot.InitialPassComplete);
        Assert.Equal(1, snapshot.CatalogCount);
        Assert.Equal(expectedSha, item.Sha256);
        Assert.Equal(payload.LongLength, item.Bytes);
        Assert.Equal("image/png", item.ContentType);
        Assert.True(store.TryResolveObject(
            expectedSha,
            out var artwork));
        Assert.Equal(
            payload,
            await File.ReadAllBytesAsync(artwork!.Path));
    }

    [Fact]
    public async Task Reconcile_rejects_disallowed_sources_before_network()
    {
        using var temp = new TemporaryDirectory();
        var time = new FakeTimeProvider(Now);
        var store = temp.CreateStore(
            new ArtworkSyncOptions(),
            time);
        var http = new RecordingHandler(
            () => throw new Xunit.Sdk.XunitException(
                "Network must not be called."));
        var mirror = CreateMirror(
            [Song(
                "song-a",
                "https://169.254.169.254/private.png",
                Now.UtcDateTime)],
            store,
            http,
            time);

        await mirror.ReconcileOnceAsync(
            CancellationToken.None);

        Assert.Equal(0, http.RequestCount);
        Assert.Empty(store.GetSnapshot().Items);
        Assert.True(
            store.GetSnapshot().InitialPassComplete,
            "A completed initial pass remains ready even with failed items.");
        Assert.True(
            store.GetSnapshot().Failures["song-a"].NextRetryAt > Now);
    }

    [Fact]
    public async Task Reconcile_catalog_collapse_skips_removals()
    {
        using var temp = new TemporaryDirectory();
        var time = new FakeTimeProvider(Now);
        var store = temp.CreateStore(
            new ArtworkSyncOptions
            {
                RevalidateInterval = TimeSpan.FromDays(7),
            },
            time);
        var songASha = SeedExistingItem(
            store,
            "song-a",
            AlbumUrl("song-a.png"),
            Now);
        var songBSha = SeedExistingItem(
            store,
            "song-b",
            AlbumUrl("song-b.png"),
            Now);
        var songCSha = SeedExistingItem(
            store,
            "song-c",
            AlbumUrl("song-c.png"),
            Now);
        await store.WriteObjectAsync(
            songASha,
            Png(1),
            CancellationToken.None);
        await store.WriteObjectAsync(
            songBSha,
            Png(2),
            CancellationToken.None);
        await store.WriteObjectAsync(
            songCSha,
            Png(3),
            CancellationToken.None);
        var http = new RecordingHandler(
            () => Response(
                HttpStatusCode.OK,
                Png(1)));
        var mirror = CreateMirror(
            [Song("song-a", AlbumUrl("song-a.png"), Now.UtcDateTime)],
            store,
            http,
            time);

        var pass = await mirror.ReconcileOnceAsync(
            CancellationToken.None);

        Assert.True(pass.CatalogCollapsed);
        Assert.Equal(3, store.GetSnapshot().Items.Count);
        Assert.Equal(0, http.RequestCount);
    }

    [Fact]
    public async Task Reconcile_rate_limit_aborts_and_caps_retry_after()
    {
        using var temp = new TemporaryDirectory();
        var time = new FakeTimeProvider(Now);
        var options = new ArtworkSyncOptions
        {
            Interval = TimeSpan.FromMinutes(30),
        };
        var store = temp.CreateStore(options, time);
        var response = Response(
            HttpStatusCode.TooManyRequests,
            []);
        response.Headers.RetryAfter =
            new RetryConditionHeaderValue(
                TimeSpan.FromHours(1));
        var mirror = CreateMirror(
            [Song("song-a", AlbumUrl("song-a.png"), Now.UtcDateTime)],
            store,
            new RecordingHandler(() => response),
            time,
            options);

        var pass = await mirror.ReconcileOnceAsync(
            CancellationToken.None);
        var snapshot = store.GetSnapshot();

        Assert.True(pass.Aborted);
        Assert.False(snapshot.InitialPassComplete);
        Assert.Equal(
            Now + TimeSpan.FromMinutes(10),
            snapshot.NextPassAt);
        Assert.Empty(snapshot.Items);
    }

    [Fact]
    public async Task Reconcile_non_rate_failure_retains_previous_good_sha()
    {
        using var temp = new TemporaryDirectory();
        var time = new FakeTimeProvider(Now);
        var options = new ArtworkSyncOptions();
        var store = temp.CreateStore(options, time);
        var sha256 = SeedExistingItem(
            store,
            "song-a",
            AlbumUrl("song-a.png"),
            Now - TimeSpan.FromDays(1));
        await store.WriteObjectAsync(
            sha256,
            Png(1),
            CancellationToken.None);
        var mirror = CreateMirror(
            [Song(
                "song-a",
                AlbumUrl("song-a.png"),
                Now.UtcDateTime)],
            store,
            new RecordingHandler(
                () => Response(
                    HttpStatusCode.InternalServerError,
                    [])),
            time,
            options);

        var pass = await mirror.ReconcileOnceAsync(
            CancellationToken.None);

        Assert.False(pass.Aborted);
        Assert.True(store.GetSnapshot().InitialPassComplete);
        Assert.Equal(
            sha256,
            store.GetSnapshot().Items["song-a"].Sha256);
        Assert.True(
            store.GetSnapshot().Failures["song-a"].NextRetryAt
            > Now);
    }

    [Theory]
    [InlineData("png", "image/png")]
    [InlineData("jpeg", "image/jpeg")]
    [InlineData("webp", "image/webp")]
    public void Magic_bytes_select_content_type(
        string format,
        string expected)
    {
        var bytes = format switch
        {
            "png" => Png(1),
            "jpeg" => new byte[] { 0xFF, 0xD8, 0xFF, 0x00 },
            _ => "RIFF\0\0\0\0WEBP"u8.ToArray(),
        };

        Assert.True(
            ArtworkSyncMirrorService.TryGetContentType(
                bytes,
                out var contentType));
        Assert.Equal(expected, contentType);
    }

    private static ArtworkSyncMirrorService CreateMirror(
        IReadOnlyList<Song> catalog,
        ArtworkSyncStore store,
        HttpMessageHandler handler,
        FakeTimeProvider time,
        ArtworkSyncOptions? options = null) =>
        new(
            () => catalog,
            startup: null,
            store,
            new HttpClient(handler),
            options ?? new ArtworkSyncOptions
            {
                BatchCommitSize = 1,
            },
            NullLogger<ArtworkSyncMirrorService>.Instance,
            time);

    private static Song Song(
        string songId,
        string artworkUrl,
        DateTime lastModified) =>
        new()
        {
            _title = songId,
            lastModified = lastModified,
            track = new Track
            {
                su = songId,
                au = artworkUrl,
                tt = songId,
            },
        };

    private static string AlbumUrl(string file) =>
        $"https://cdn2.unrealengine.com/{file}";

    private static string SeedExistingItem(
        ArtworkSyncStore store,
        string songId,
        string sourceUrl,
        DateTimeOffset verifiedAt)
    {
        var manifest = store.CloneManifest();
        var sha256 = songId == "song-a"
            ? new string('a', 64)
            : new string('b', 64);
        var item = new ArtworkSyncItem
        {
            SongId = songId,
            Raw = songId == "song-a"
                ? "song-a.png"
                : "song-b.png",
            SourceUrl = sourceUrl,
            Sha256 = sha256,
            Bytes = 8,
            ContentType = "image/png",
            SourceLastModified = verifiedAt,
            VerifiedAt = verifiedAt,
        };
        manifest.Items[songId] = item;
        manifest.CatalogCount++;
        manifest.InitialPassComplete = true;
        store.CommitManifest(manifest);
        return sha256;
    }

    private static byte[] Png(int marker)
    {
        var bytes =
            new byte[] { 0x89, 0x50, 0x4E, 0x47,
                0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0 };
        bytes[8] = (byte)marker;
        return bytes;
    }

    private static HttpResponseMessage Response(
        HttpStatusCode status,
        byte[] bytes) =>
        new(status)
        {
            Content = new ByteArrayContent(bytes),
        };

    private sealed class RecordingHandler(
        Func<HttpResponseMessage> responseFactory)
        : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(responseFactory());
        }
    }
}

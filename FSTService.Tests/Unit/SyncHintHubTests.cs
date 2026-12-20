using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FSTService.Api;
using FSTService.Persistence;
using FSTService.Sync;
using FSTService.Sync.Artwork;
using FSTService.Sync.Hints;
using FSTService.Sync.Offline;
using FSTService.Sync.Songs;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using NSubstitute;
using Npgsql;

namespace FSTService.Tests.Unit;

public sealed class SyncHintHubTests
{
    [Fact]
    public async Task Broadcast_routes_only_to_the_requested_protocol_version_and_releases_slots()
    {
        var hub = new SyncHintHub(
            Options.Create(new SyncHintOptions { MaxPerIp = 2 }),
            NullLogger<SyncHintHub>.Instance);
        var v1 = new RecordingWebSocket(expectedFrames: 2);
        var v2 = new RecordingWebSocket(expectedFrames: 2);
        static DefaultHttpContext Context(WebSocket socket)
        {
            var feature = Substitute.For<IHttpWebSocketFeature>();
            feature.IsWebSocketRequest.Returns(true);
            feature.AcceptAsync(Arg.Any<WebSocketAcceptContext>()).Returns(Task.FromResult(socket));
            var context = new DefaultHttpContext();
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Features.Set(feature);
            return context;
        }

        using var c1 = new CancellationTokenSource();
        using var c2 = new CancellationTokenSource();
        var first = hub.AcceptAsync(Context(v1), 1, () => "hello-1"u8.ToArray(), c1.Token);
        var second = hub.AcceptAsync(Context(v2), 2, () => "hello-2"u8.ToArray(), c2.Token);
        try
        {
            await Task.WhenAll(v1.FirstFrame.Task, v2.FirstFrame.Task).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, hub.ConnectionCountFor(1));
            Assert.Equal(1, hub.ConnectionCountFor(2));
            Assert.False(hub.TryReserve(IPAddress.Loopback, out _, out var overIp));
            Assert.True(overIp);

            hub.Broadcast(2, "changed-2"u8.ToArray());
            await v2.AllFrames.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Single(v1.SentFrames);
            Assert.Equal("changed-2"u8.ToArray(), v2.SentFrames[1]);
            hub.Broadcast("changed-1"u8.ToArray());
            await v1.AllFrames.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("changed-1"u8.ToArray(), v1.SentFrames[1]);

            c1.Cancel();
            await first.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, hub.ConnectionCount);
            Assert.True(hub.TryReserve(IPAddress.Loopback, out _, out _));
        }
        finally
        {
            c1.Cancel();
            c2.Cancel();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(0, hub.ConnectionCount);
    }

    [Fact]
    public async Task Hello_factory_websocket_failure_removes_connection_and_releases_admission()
    {
        var hub = new SyncHintHub(
            Options.Create(new SyncHintOptions { MaxConnections = 1 }),
            NullLogger<SyncHintHub>.Instance);
        var socket = new RecordingWebSocket();
        var feature = Substitute.For<IHttpWebSocketFeature>();
        feature.IsWebSocketRequest.Returns(true);
        feature.AcceptAsync(Arg.Any<WebSocketAcceptContext>()).Returns(Task.FromResult<WebSocket>(socket));
        var context = new DefaultHttpContext();
        context.Features.Set(feature);

        await hub.AcceptAsync(context, 2, () => throw new WebSocketException(), CancellationToken.None);

        Assert.Equal(0, hub.ConnectionCount);
        Assert.Equal(WebSocketState.Closed, socket.State);
        Assert.True(hub.TryReserve(IPAddress.None, out _, out _));
    }

    [Fact]
    public async Task Cancelled_websocket_accept_releases_admission()
    {
        var hub = new SyncHintHub(
            Options.Create(new SyncHintOptions { MaxConnections = 1 }),
            NullLogger<SyncHintHub>.Instance);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var feature = Substitute.For<IHttpWebSocketFeature>();
        feature.IsWebSocketRequest.Returns(true);
        feature.AcceptAsync(Arg.Any<WebSocketAcceptContext>())
            .Returns(Task.FromCanceled<WebSocket>(cts.Token));
        var context = new DefaultHttpContext();
        context.Features.Set(feature);

        await hub.AcceptAsync(context, ReadOnlyMemory<byte>.Empty, cts.Token);

        Assert.Equal(0, hub.ConnectionCount);
        Assert.True(hub.TryReserve(IPAddress.None, out _, out _));
    }

    [Fact]
    public async Task Close_frame_without_close_received_state_does_not_send_a_close_reply()
    {
        var socket = new RecordingWebSocket(incoming: WebSocketMessageType.Close, reportCloseReceived: false);
        var connection = new SyncHintHub.SyncHintConnection(socket);

        await connection.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(socket.OutputCloseStatus);
    }

    [Fact]
    public void Publisher_rejects_oversized_hello_and_invalid_reasons()
    {
        using var temp = new TemporaryDirectory();
        var artworkOptions = new ArtworkSyncOptions { Enabled = true };
        var songsOptions = new SongsSyncOptions();
        var options = new SyncHintOptions();
        var hub = new SyncHintHub(Options.Create(options), NullLogger<SyncHintHub>.Instance);
        var artwork = temp.CreateStore(artworkOptions);
        var songs = new SongsSyncStore(temp.Path, songsOptions,
            NullLogger<SongsSyncStore>.Instance, TimeProvider.System);
        var meta = Substitute.For<IMetaDatabase>();
        meta.GetPublicationPointerState().Returns(
            new PublicationPointerState(null, null, null, null, null));
        var context = new PublicationReadContextService(
            meta, (NpgsqlDataSource)null!, Options.Create(new FeatureOptions()));
        using var publisher = new SyncHintPublisherService(
            hub, songs, artwork, Options.Create(artworkOptions),
            Options.Create(songsOptions), Options.Create(options), context);
        using var lease = TemporaryDirectory.AcquireLease(artwork);
        var manifest = artwork.CloneManifest();
        manifest.Epoch = new string('a', 1100);
        artwork.CommitManifest(lease, manifest);

        Assert.Throws<ArgumentException>(() => publisher.Notify(" "));
        Assert.Throws<InvalidOperationException>(() => publisher.CreateHelloFrame());
    }

    [Fact]
    public async Task Publication_hint_is_sent_after_alignment_times_out()
    {
        using var temp = new TemporaryDirectory();
        var artworkOptions = new ArtworkSyncOptions();
        var songsOptions = new SongsSyncOptions { Enabled = true };
        var options = new SyncHintOptions();
        var hub = new SyncHintHub(Options.Create(options), NullLogger<SyncHintHub>.Instance);
        var artwork = temp.CreateStore(artworkOptions);
        var songs = new SongsSyncStore(temp.Path, songsOptions,
            NullLogger<SongsSyncStore>.Instance, TimeProvider.System);
        var meta = Substitute.For<IMetaDatabase>();
        meta.GetPublicationPointerState().Returns(
            new PublicationPointerState(42, null, null, null, null));
        var context = new PublicationReadContextService(
            meta, (NpgsqlDataSource)null!, Options.Create(new FeatureOptions()));
        using var publisher = new SyncHintPublisherService(
            hub, songs, artwork, Options.Create(artworkOptions),
            Options.Create(songsOptions), Options.Create(options), context);
        var socket = new RecordingWebSocket(expectedFrames: 2);
        var feature = Substitute.For<IHttpWebSocketFeature>();
        feature.IsWebSocketRequest.Returns(true);
        feature.AcceptAsync(Arg.Any<WebSocketAcceptContext>())
            .Returns(Task.FromResult<WebSocket>(socket));
        var http = new DefaultHttpContext();
        http.Features.Set(feature);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var connection = hub.AcceptAsync(http, publisher.CreateHelloFrame, cancellation.Token);
        await socket.FirstFrame.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await publisher.StartAsync(cancellation.Token);
        try
        {
            publisher.Notify("publication");
            await socket.AllFrames.Task.WaitAsync(TimeSpan.FromSeconds(9));
            using var changed = JsonDocument.Parse(socket.SentFrames[1]);
            Assert.Equal(42, changed.RootElement.GetProperty("publicationId").GetInt64());
            Assert.Equal("publication",
                Assert.Single(changed.RootElement.GetProperty("changed").EnumerateArray()).GetString());
            Assert.False(changed.RootElement.GetProperty("domains").TryGetProperty("songs", out _));
        }
        finally
        {
            cancellation.Cancel();
            await publisher.StopAsync(CancellationToken.None);
            await connection;
        }
    }

    [Fact]
    public async Task Publisher_observes_publication_and_songs_changes_without_explicit_notification()
    {
        using var temp = new TemporaryDirectory();
        var artworkOptions = new ArtworkSyncOptions { Enabled = true };
        var songsOptions = new SongsSyncOptions { Enabled = true };
        var options = new SyncHintOptions();
        var hub = new SyncHintHub(Options.Create(options), NullLogger<SyncHintHub>.Instance);
        var artwork = temp.CreateStore(artworkOptions);
        var songs = new SongsSyncStore(temp.Path, songsOptions,
            NullLogger<SongsSyncStore>.Instance, TimeProvider.System);
        var publication = 42L;
        var meta = Substitute.For<IMetaDatabase>();
        meta.GetPublicationPointerState().Returns(
            _ => new PublicationPointerState(Volatile.Read(ref publication), null, null, null, null));
        var context = new PublicationReadContextService(
            meta, (NpgsqlDataSource)null!, Options.Create(new FeatureOptions()));
        using var publisher = new SyncHintPublisherService(
            hub, songs, artwork, Options.Create(artworkOptions),
            Options.Create(songsOptions), Options.Create(options), context);
        var socket = new RecordingWebSocket(expectedFrames: 2);
        var feature = Substitute.For<IHttpWebSocketFeature>();
        feature.IsWebSocketRequest.Returns(true);
        feature.AcceptAsync(Arg.Any<WebSocketAcceptContext>())
            .Returns(Task.FromResult<WebSocket>(socket));
        var http = new DefaultHttpContext();
        http.Features.Set(feature);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var connection = hub.AcceptAsync(http, publisher.CreateHelloFrame, cancellation.Token);
        await socket.FirstFrame.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await publisher.StartAsync(cancellation.Token);
        try
        {
            var bytes = Encoding.UTF8.GetBytes("""{"songId":"song-a"}""");
            Assert.True(songs.TryAcquireWriterLock(out var lease));
            using (lease)
            {
                var state = songs.LoadStateForWriter(lease);
                Assert.True(songs.ApplySnapshot(lease, state, new SongsWireSnapshot(
                    1, 43, "1",
                    [new SongWireItem("song-a", bytes, Convert.ToHexStringLower(SHA256.HashData(bytes)))])));
            }
            Volatile.Write(ref publication, 43);
            await socket.AllFrames.Task.WaitAsync(TimeSpan.FromSeconds(12));
            using var changed = JsonDocument.Parse(socket.SentFrames[1]);
            Assert.Equal(43, changed.RootElement.GetProperty("publicationId").GetInt64());
            Assert.Equal(new[] { "publication", "songs" },
                changed.RootElement.GetProperty("changed").EnumerateArray()
                    .Select(item => item.GetString()).ToArray());
            Assert.True(changed.RootElement.GetProperty("domains").TryGetProperty("songs", out _));
        }
        finally
        {
            cancellation.Cancel();
            await publisher.StopAsync(CancellationToken.None);
            await connection;
        }
    }

    [Fact]
    public async Task Publisher_emits_artwork_hint_after_a_store_commit()
    {
        using var temp = new TemporaryDirectory();
        var artworkOptions = new ArtworkSyncOptions { Enabled = true };
        var songsOptions = new SongsSyncOptions();
        var options = new SyncHintOptions();
        var hub = new SyncHintHub(Options.Create(options), NullLogger<SyncHintHub>.Instance);
        var artwork = temp.CreateStore(artworkOptions);
        var songs = new SongsSyncStore(temp.Path, songsOptions,
            NullLogger<SongsSyncStore>.Instance, TimeProvider.System);
        var meta = Substitute.For<IMetaDatabase>();
        meta.GetPublicationPointerState().Returns(
            new PublicationPointerState(null, null, null, null, null));
        var context = new PublicationReadContextService(
            meta, (NpgsqlDataSource)null!, Options.Create(new FeatureOptions()));
        using var publisher = new SyncHintPublisherService(
            hub, songs, artwork, Options.Create(artworkOptions),
            Options.Create(songsOptions), Options.Create(options), context);
        var socket = new RecordingWebSocket(expectedFrames: 2);
        var feature = Substitute.For<IHttpWebSocketFeature>();
        feature.IsWebSocketRequest.Returns(true);
        feature.AcceptAsync(Arg.Any<WebSocketAcceptContext>())
            .Returns(Task.FromResult<WebSocket>(socket));
        var http = new DefaultHttpContext();
        http.Features.Set(feature);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var connection = hub.AcceptAsync(http, publisher.CreateHelloFrame, cancellation.Token);
        await socket.FirstFrame.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await publisher.StartAsync(cancellation.Token);
        try
        {
            using var lease = TemporaryDirectory.AcquireLease(artwork);
            var manifest = artwork.CloneManifest();
            manifest.Revision++;
            artwork.CommitManifest(lease, manifest);
            await socket.AllFrames.Task.WaitAsync(TimeSpan.FromSeconds(6));
            using var changed = JsonDocument.Parse(socket.SentFrames[1]);
            Assert.Equal("artwork",
                Assert.Single(changed.RootElement.GetProperty("changed").EnumerateArray()).GetString());
            Assert.EndsWith(".1", changed.RootElement.GetProperty("domains")
                .GetProperty("artwork").GetString());
        }
        finally
        {
            cancellation.Cancel();
            await publisher.StopAsync(CancellationToken.None);
            await connection;
        }
    }

    [Fact]
    public async Task Publisher_sends_coalesced_reasons_and_hello_with_current_positions()
    {
        using var temp = new TemporaryDirectory();
        var artworkOptions = new ArtworkSyncOptions { Enabled = true };
        var songsOptions = new SongsSyncOptions { Enabled = true };
        var options = new SyncHintOptions();
        var hub = new SyncHintHub(
            Options.Create(options),
            NullLogger<SyncHintHub>.Instance);
        var artwork = temp.CreateStore(artworkOptions);
        var songs = new SongsSyncStore(
            temp.Path,
            songsOptions,
            NullLogger<SongsSyncStore>.Instance,
            TimeProvider.System);
        var meta = Substitute.For<IMetaDatabase>();
        meta.GetPublicationPointerState().Returns(
            new PublicationPointerState(42, null, null, null, null));
        var readContext = new PublicationReadContextService(
            meta, (NpgsqlDataSource)null!, Options.Create(new FeatureOptions()));
        var publisher = new SyncHintPublisherService(
            hub, songs, artwork, Options.Create(artworkOptions),
            Options.Create(songsOptions), Options.Create(options), readContext);
        var socket = new RecordingWebSocket(expectedFrames: 2);
        var feature = Substitute.For<IHttpWebSocketFeature>();
        feature.IsWebSocketRequest.Returns(true);
        feature.AcceptAsync(Arg.Any<WebSocketAcceptContext>())
            .Returns(Task.FromResult<WebSocket>(socket));
        var context = new DefaultHttpContext();
        context.Features.Set(feature);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var connection = hub.AcceptAsync(context, publisher.CreateHelloFrame, cancellation.Token);
        await socket.FirstFrame.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await publisher.StartAsync(cancellation.Token);
        try
        {
            publisher.Notify("songs");
            publisher.Notify("artwork");
            publisher.Notify("songs");
            await socket.AllFrames.Task.WaitAsync(TimeSpan.FromSeconds(6));

            using var hello = JsonDocument.Parse(socket.SentFrames[0]);
            Assert.Equal("sync_hello", hello.RootElement.GetProperty("type").GetString());
            Assert.Equal(42, hello.RootElement.GetProperty("publicationId").GetInt64());
            Assert.True(hello.RootElement.GetProperty("domains").TryGetProperty("artwork", out _));
            Assert.False(hello.RootElement.GetProperty("domains").TryGetProperty("songs", out _));
            using var changed = JsonDocument.Parse(socket.SentFrames[1]);
            Assert.Equal("sync_changed", changed.RootElement.GetProperty("type").GetString());
            Assert.Equal(2, changed.RootElement.GetProperty("seq").GetInt64());
            Assert.Equal(
                new[] { "artwork", "songs" },
                changed.RootElement.GetProperty("changed").EnumerateArray()
                    .Select(item => item.GetString()).ToArray());
            Assert.InRange(changed.RootElement.GetProperty("spreadMs").GetInt32(), 1, 30000);
        }
        finally
        {
            cancellation.Cancel();
            await publisher.StopAsync(CancellationToken.None);
            await connection;
            publisher.Dispose();
        }
    }

    [Fact]
    public async Task Hub_rejects_excess_connections_without_accepting_socket()
    {
        var hub = new SyncHintHub(
            Options.Create(new SyncHintOptions { MaxConnections = 1 }),
            NullLogger<SyncHintHub>.Instance);
        Assert.True(hub.TryReserve(IPAddress.Loopback, out _, out _));
        var context = new DefaultHttpContext();

        await hub.AcceptAsync(context, ReadOnlyMemory<byte>.Empty, CancellationToken.None);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        Assert.Equal("no-store", context.Response.Headers.CacheControl);
        Assert.Equal("60", context.Response.Headers.RetryAfter);
    }

    [Theory]
    [InlineData(WebSocketMessageType.Text, WebSocketCloseStatus.PolicyViolation)]
    [InlineData(WebSocketMessageType.Binary, WebSocketCloseStatus.PolicyViolation)]
    [InlineData(WebSocketMessageType.Close, WebSocketCloseStatus.NormalClosure)]
    public async Task Receive_only_connection_closes_for_client_messages(
        WebSocketMessageType incoming,
        WebSocketCloseStatus expected)
    {
        var socket = new RecordingWebSocket(incoming: incoming);
        var connection = new SyncHintHub.SyncHintConnection(socket);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        await connection.RunAsync(cancellation.Token);

        Assert.Equal(expected, socket.OutputCloseStatus);
    }

    [Theory]
    [InlineData(WebSocketMessageType.Text)]
    [InlineData(WebSocketMessageType.Close)]
    public async Task Stalled_close_is_cancelled_with_the_connection(WebSocketMessageType incoming)
    {
        var socket = new RecordingWebSocket(incoming: incoming, stallClose: true);
        var connection = new SyncHintHub.SyncHintConnection(socket);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var run = connection.RunAsync(cancellation.Token);

        await socket.CloseStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(socket.CloseToken.CanBeCanceled);
        Assert.True(socket.CloseToken.IsCancellationRequested);
    }

    [Fact]
    public async Task Failed_websocket_accept_releases_the_connection_slot()
    {
        var hub = new SyncHintHub(
            Options.Create(new SyncHintOptions { MaxConnections = 1 }),
            NullLogger<SyncHintHub>.Instance);
        var feature = Substitute.For<IHttpWebSocketFeature>();
        feature.IsWebSocketRequest.Returns(true);
        feature.AcceptAsync(Arg.Any<WebSocketAcceptContext>())
            .Returns(_ => Task.FromException<WebSocket>(new WebSocketException()));
        var context = new DefaultHttpContext();
        context.Features.Set(feature);

        await hub.AcceptAsync(context, ReadOnlyMemory<byte>.Empty, CancellationToken.None);

        Assert.Equal(0, hub.ConnectionCount);
        Assert.True(hub.TryReserve(IPAddress.None, out _, out _));
    }

    [Fact]
    public async Task Per_connection_queue_keeps_only_latest_pending_frame()
    {
        var socket = new RecordingWebSocket();
        var connection =
            new SyncHintHub.SyncHintConnection(socket);
        connection.Enqueue("old"u8.ToArray());
        connection.Enqueue("new"u8.ToArray());
        using var cancellation =
            new CancellationTokenSource(
                TimeSpan.FromSeconds(2));

        var run = connection.RunAsync(cancellation.Token);
        var sent = await socket.FirstFrame
            .Task.WaitAsync(TimeSpan.FromSeconds(1));
        cancellation.Cancel();
        await run;

        Assert.Equal("new"u8.ToArray(), sent);
    }

    [Fact]
    public async Task Concurrent_broadcast_cannot_evict_queued_sync_hello()
    {
        var socket = new RecordingWebSocket(expectedFrames: 2);
        var connection =
            new SyncHintHub.SyncHintConnection(socket);
        connection.Enqueue("changed-1"u8.ToArray());
        connection.Enqueue("changed-2"u8.ToArray());
        using var cancellation =
            new CancellationTokenSource(
                TimeSpan.FromSeconds(2));

        var run = connection.RunAsync(
            "hello"u8.ToArray(),
            cancellation.Token);
        await socket.AllFrames.Task.WaitAsync(
            TimeSpan.FromSeconds(1));
        cancellation.Cancel();
        await run;

        Assert.Equal(2, socket.SentFrames.Count);
        Assert.Equal("hello"u8.ToArray(), socket.SentFrames[0]);
        Assert.Equal("changed-2"u8.ToArray(), socket.SentFrames[1]);
    }

    [Fact]
    public void Hub_enforces_global_and_per_ip_limits()
    {
        var hub = new SyncHintHub(
            Options.Create(
                new SyncHintOptions
                {
                    MaxConnections = 2,
                    MaxPerIp = 1,
                }),
            NullLogger<SyncHintHub>.Instance);
        var first = IPAddress.Parse("192.0.2.10");
        var second = IPAddress.Parse("192.0.2.11");

        Assert.True(hub.TryReserve(first, out _, out _));
        Assert.False(hub.TryReserve(
            first,
            out var sameGlobal,
            out var sameIp));
        Assert.False(sameGlobal);
        Assert.True(sameIp);
        Assert.True(hub.TryReserve(second, out _, out _));
        Assert.False(hub.TryReserve(
            IPAddress.Parse("192.0.2.12"),
            out var overGlobal,
            out _));
        Assert.True(overGlobal);
    }

    [Fact]
    public void Zero_limits_disable_admission_caps()
    {
        var hub = new SyncHintHub(
            Options.Create(
                new SyncHintOptions
                {
                    MaxConnections = 0,
                    MaxPerIp = 0,
                }),
            NullLogger<SyncHintHub>.Instance);

        for (var index = 0; index < 100; index++)
        {
            Assert.True(hub.TryReserve(
                IPAddress.Loopback,
                out _,
                out _));
        }
    }

    [Fact]
    public async Task Coalesce_timer_expiry_does_not_steal_subsequent_notification()
    {
        var tempRoot = Path.Combine(
            Path.GetTempPath(),
            $"fst-hint-coalesce-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var time = new ManualTimeProvider();
            var hub = new SyncHintHub(
                Options.Create(new SyncHintOptions()),
                NullLogger<SyncHintHub>.Instance);
            var artworkOptions = new ArtworkSyncOptions();
            var songsOptions = new SongsSyncOptions();
            var artworkStore = new ArtworkSyncStore(
                tempRoot,
                artworkOptions,
                NullLogger<ArtworkSyncStore>.Instance,
                time);
            var songsStore = new SongsSyncStore(
                tempRoot,
                songsOptions,
                NullLogger<SongsSyncStore>.Instance,
                time);
            var publisher = new SyncHintPublisherService(
                hub,
                songsStore,
                artworkStore,
                Options.Create(artworkOptions),
                Options.Create(songsOptions),
                Options.Create(new SyncHintOptions()),
                readContext: null!,
                time);

            // First batch: drain the initial wake-up signal as ExecuteAsync does, then coalesce.
            publisher.Notify("songs");
            Assert.True(await publisher.WaitForSignalForTestAsync(CancellationToken.None));
            var firstBatch = publisher.CoalesceAsync(CancellationToken.None);
            time.Advance(TimeSpan.FromSeconds(3));
            var firstReasons = await firstBatch.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(["songs"], firstReasons);

            // A follow-up notification after timer expiry must stay queued in _signals
            // instead of being consumed by a dangling ReadAsync from the prior batch.
            publisher.Notify("artwork");
            Assert.True(
                await publisher.WaitForSignalForTestAsync(CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(1)));
            var secondBatch = publisher.CoalesceAsync(CancellationToken.None);
            time.Advance(TimeSpan.FromSeconds(3));
            var secondReasons = await secondBatch.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(["artwork"], secondReasons);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Frequent_signals_cannot_starve_subject_watermark_polling()
    {
        using var temp = new TemporaryDirectory();
        var time = new ManualTimeProvider();
        var artworkOptions = new ArtworkSyncOptions();
        var songsOptions = new SongsSyncOptions();
        var artwork = new ArtworkSyncStore(temp.Path, artworkOptions, NullLogger<ArtworkSyncStore>.Instance, time);
        var songs = new SongsSyncStore(temp.Path, songsOptions, NullLogger<SongsSyncStore>.Instance, time);
        var meta = Substitute.For<IMetaDatabase>();
        meta.GetPublicationPointerState().Returns(new PublicationPointerState(null, null, null, null, null));
        var context = new PublicationReadContextService(meta, (NpgsqlDataSource)null!, Options.Create(new FeatureOptions()));
        var hub = new SyncHintHub(Options.Create(new SyncHintOptions()), NullLogger<SyncHintHub>.Instance);
        var reader = Substitute.For<IOfflineSubjectWatermarkReader>();
        var offlineOptions = Options.Create(new OfflineSyncOptions { Enabled = true });
        var offline = new OfflineSyncManifestCache(offlineOptions, time);
        offline.Swap(new(new(1, 1, 1, null, null, null, null, null, null),
            new Dictionary<string, OfflineManifest> { ["offline-meta"] = new(1, 1, 42, 1, [], []) },
            null, time.GetUtcNow()));
        var position = "s1.1";
        var calls = 0;
        var secondPoll = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdPoll = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        reader.GetSubjectPositionAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 2) secondPoll.TrySetResult(time.GetUtcNow());
            if (call == 3) thirdPoll.TrySetResult(time.GetUtcNow());
            return Task.FromResult<string?>(position);
        });
        using var publisher = new SyncHintPublisherService(hub, songs, artwork, Options.Create(artworkOptions),
            Options.Create(songsOptions), Options.Create(new SyncHintOptions()), context, time,
            offline: offline, offlineOptions: offlineOptions, subjectWatermarks: reader);
        var offlineFrame = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var socket = new RecordingWebSocket(expectedFrames: 2, onFrame: bytes =>
        {
            using var frame = JsonDocument.Parse(bytes);
            if (!frame.RootElement.TryGetProperty("changed", out var changed)) return;
            var reasons = changed.EnumerateArray().Select(x => x.GetString()).ToArray();
            if (reasons.Contains("offline-meta") && reasons.Contains("offline-subjects"))
                offlineFrame.TrySetResult(bytes);
        });
        var feature = Substitute.For<IHttpWebSocketFeature>();
        feature.IsWebSocketRequest.Returns(true);
        feature.AcceptAsync(Arg.Any<WebSocketAcceptContext>()).Returns(Task.FromResult<WebSocket>(socket));
        var http = new DefaultHttpContext();
        http.Features.Set(feature);
        using var connectionCancellation = new CancellationTokenSource();
        var connection = hub.AcceptAsync(http, 2, () => publisher.CreateHelloFrame(2), connectionCancellation.Token);
        await socket.FirstFrame.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var start = time.GetUtcNow();
        await publisher.StartAsync(CancellationToken.None);
        try
        {
            Assert.Equal(1, Volatile.Read(ref calls));
            position = "s1.2";
            offline.Swap(new(new(1, 1, 1, null, null, null, null, null, null),
                new Dictionary<string, OfflineManifest> { ["offline-meta"] = new(1, 2, 42, 1, [], []) },
                null, time.GetUtcNow()));
            for (var second = 1; second <= 5; second++)
            {
                publisher.Notify("songs");
                time.Advance(TimeSpan.FromSeconds(1));
                await Task.Delay(20);
            }
            Assert.Equal(start.AddSeconds(5), await secondPoll.Task.WaitAsync(TimeSpan.FromSeconds(2)));
            using (var hello = JsonDocument.Parse(publisher.CreateHelloFrame(2)))
                Assert.Equal("s1.2", hello.RootElement.GetProperty("domains").GetProperty("offline-subjects").GetString());
            for (var second = 6; second <= 10; second++)
            {
                publisher.Notify("songs");
                time.Advance(TimeSpan.FromSeconds(1));
                await Task.Delay(20);
            }
            Assert.Equal(start.AddSeconds(10), await thirdPoll.Task.WaitAsync(TimeSpan.FromSeconds(2)));

            // Backward wall-clock jump must not postpone monotonic watermark polling.
            time.ShiftWallClock(TimeSpan.FromMinutes(-10));
            var fourthPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            reader.GetSubjectPositionAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            {
                if (Interlocked.Increment(ref calls) == 4) fourthPoll.TrySetResult();
                return Task.FromResult<string?>("s1.3");
            });
            for (var second = 1; second <= 5; second++)
            {
                time.Advance(TimeSpan.FromSeconds(1));
                await Task.Delay(20);
            }
            await fourthPoll.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var received = await offlineFrame.Task.WaitAsync(TimeSpan.FromSeconds(2));
            using var changed = JsonDocument.Parse(received);
            var reasons = changed.RootElement.GetProperty("changed").EnumerateArray()
                .Select(x => x.GetString()).ToArray();
            Assert.Contains("offline-meta", reasons);
            Assert.Contains("offline-subjects", reasons);
        }
        finally
        {
            await publisher.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
            connectionCancellation.Cancel();
            await connection.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _utcNow =
            new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        private long _monotonicTicks =
            new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero).UtcTicks;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
                return _utcNow;
        }

        public override long GetTimestamp()
        {
            lock (_gate)
                return _monotonicTicks;
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            lock (_gate)
            {
                timer.Change(dueTime, period);
                _timers.Add(timer);
            }
            return timer;
        }

        internal void ShiftWallClock(TimeSpan delta)
        {
            lock (_gate)
                _utcNow += delta;
        }

        internal void Advance(TimeSpan delta)
        {
            List<ManualTimer> due;
            lock (_gate)
            {
                _utcNow += delta;
                _monotonicTicks += delta.Ticks;
                var now = _monotonicTicks;
                due = _timers
                    .Where(t => t.IsDue(now))
                    .ToList();
                foreach (var timer in due)
                    timer.MarkFired();
            }

            foreach (var timer in due)
                timer.Fire();
        }

        private sealed class ManualTimer : ITimer
        {
            private readonly ManualTimeProvider _owner;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private long? _dueAtTicks;
            private bool _disposed;

            internal ManualTimer(
                ManualTimeProvider owner,
                TimerCallback callback,
                object? state)
            {
                _owner = owner;
                _callback = callback;
                _state = state;
            }

            internal bool IsDue(long nowTicks) =>
                !_disposed && _dueAtTicks.HasValue && _dueAtTicks.Value <= nowTicks;

            internal void MarkFired() => _dueAtTicks = null;

            internal void Fire() => _callback(_state);

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (_owner._gate)
                {
                    if (_disposed)
                        return false;
                    _dueAtTicks = dueTime == Timeout.InfiniteTimeSpan
                        ? null
                        : _owner._monotonicTicks + dueTime.Ticks;
                    return true;
                }
            }

            public void Dispose()
            {
                lock (_owner._gate)
                {
                    _disposed = true;
                    _dueAtTicks = null;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class RecordingWebSocket : WebSocket
    {
        private readonly int _expectedFrames;
        private readonly WebSocketMessageType? _incoming;
        private readonly bool _stallClose;
        private readonly bool _reportCloseReceived;
        private readonly Action<byte[]>? _onFrame;
        private WebSocketState _state =
            WebSocketState.Open;

        internal RecordingWebSocket(
            int expectedFrames = 1,
            WebSocketMessageType? incoming = null,
            bool stallClose = false,
            bool reportCloseReceived = true,
            Action<byte[]>? onFrame = null)
        {
            _expectedFrames = expectedFrames;
            _incoming = incoming;
            _stallClose = stallClose;
            _reportCloseReceived = reportCloseReceived;
            _onFrame = onFrame;
        }

        internal WebSocketCloseStatus? OutputCloseStatus { get; private set; }
        internal CancellationToken CloseToken { get; private set; }
        internal TaskCompletionSource CloseStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal List<byte[]> SentFrames { get; } = [];

        internal TaskCompletionSource<byte[]> FirstFrame
        { get; } = new(
            TaskCreationOptions
                .RunContinuationsAsynchronously);

        internal TaskCompletionSource<bool> AllFrames
        { get; } = new(
            TaskCreationOptions
                .RunContinuationsAsynchronously);

        public override WebSocketCloseStatus? CloseStatus
            => null;
        public override string? CloseStatusDescription
            => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override void Abort() =>
            _state = WebSocketState.Aborted;

        public override Task CloseAsync(
            WebSocketCloseStatus closeStatus,
            string? statusDescription,
            CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(
            WebSocketCloseStatus closeStatus,
            string? statusDescription,
            CancellationToken cancellationToken)
        {
            OutputCloseStatus = closeStatus;
            _state = WebSocketState.CloseSent;
            CloseToken = cancellationToken;
            CloseStarted.TrySetResult();
            if (_stallClose)
                return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return Task.CompletedTask;
        }

        public override void Dispose() =>
            _state = WebSocketState.Closed;

        public override async Task<WebSocketReceiveResult>
            ReceiveAsync(
                ArraySegment<byte> buffer,
                CancellationToken cancellationToken)
        {
            if (_incoming is { } incoming)
            {
                if (incoming == WebSocketMessageType.Close && _reportCloseReceived)
                    _state = WebSocketState.CloseReceived;
                return new WebSocketReceiveResult(0, incoming, true);
            }
            await Task.Delay(
                Timeout.InfiniteTimeSpan,
                cancellationToken);
            return new WebSocketReceiveResult(
                0,
                WebSocketMessageType.Close,
                true);
        }

        public override Task SendAsync(
            ArraySegment<byte> buffer,
            WebSocketMessageType messageType,
            bool endOfMessage,
            CancellationToken cancellationToken)
        {
            var copy = buffer.ToArray();
            SentFrames.Add(copy);
            _onFrame?.Invoke(copy);
            FirstFrame.TrySetResult(copy);
            if (SentFrames.Count >= _expectedFrames)
                AllFrames.TrySetResult(true);
            return Task.CompletedTask;
        }
    }
}

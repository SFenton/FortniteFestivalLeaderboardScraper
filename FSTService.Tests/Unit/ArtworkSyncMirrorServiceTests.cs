using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading.Channels;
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
    public async Task Hosted_mirror_runs_on_start_and_again_when_triggered()
    {
        using var temp = new TemporaryDirectory();
        var options = new ArtworkSyncOptions
        {
            InitialDelay = TimeSpan.FromMilliseconds(10),
            Interval = TimeSpan.FromHours(1),
        };
        var store = temp.CreateStore(options);
        var calls = Channel.CreateUnbounded<bool>();
        var handler = new RecordingHandler(() => Response(HttpStatusCode.OK, Png(1)));
        using var mirror = new ArtworkSyncMirrorService(
            () =>
            {
                calls.Writer.TryWrite(true);
                return [Song("song-a", AlbumUrl("song-a.png"), Now.UtcDateTime)];
            },
            null, store, new HttpClient(handler), options,
            NullLogger<ArtworkSyncMirrorService>.Instance, TimeProvider.System);

        await mirror.StartAsync(CancellationToken.None);
        try
        {
            await calls.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            mirror.TriggerReconcile();
            await calls.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await mirror.StopAsync(CancellationToken.None);
        }

        Assert.True(store.GetSnapshot().InitialPassComplete);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task Hosted_mirror_reconciles_again_when_interval_elapses()
    {
        using var temp = new TemporaryDirectory();
        var options = new ArtworkSyncOptions
        {
            InitialDelay = TimeSpan.Zero,
            Interval = TimeSpan.FromMilliseconds(30),
        };
        var store = temp.CreateStore(options);
        var calls = Channel.CreateUnbounded<bool>();
        var handler = new RecordingHandler(() => Response(HttpStatusCode.OK, Png(1)));
        using var mirror = new ArtworkSyncMirrorService(
            () =>
            {
                calls.Writer.TryWrite(true);
                return [Song("song-a", AlbumUrl("song-a.png"), Now.UtcDateTime)];
            },
            null, store, new HttpClient(handler), options,
            NullLogger<ArtworkSyncMirrorService>.Instance, TimeProvider.System);

        await mirror.StartAsync(CancellationToken.None);
        try
        {
            await calls.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await calls.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await mirror.StopAsync(CancellationToken.None);
        }

        Assert.True(store.GetSnapshot().InitialPassComplete);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task Failed_pass_is_reported_without_terminating_the_worker()
    {
        using var temp = new TemporaryDirectory();
        var time = new FakeTimeProvider(Now);
        var store = temp.CreateStore(time: time);
        var handler = new RecordingHandler(() => Response(HttpStatusCode.OK, Png(1)));
        using var mirror = CreateMirror(
            () => throw new InvalidOperationException("catalog unavailable"),
            store, handler, time);

        Assert.False(await mirror.RunPassSafelyAsync(CancellationToken.None));
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task Reconcile_removes_departed_song_and_keeps_its_object_during_grace()
    {
        using var temp = new TemporaryDirectory();
        var time = new FakeTimeProvider(Now);
        var options = new ArtworkSyncOptions { RevalidateInterval = TimeSpan.FromDays(7) };
        var store = temp.CreateStore(options, time);
        var catalog = new[]
        {
            Song("song-a", AlbumUrl("a.png"), Now.UtcDateTime),
            Song("song-b", AlbumUrl("b.png"), Now.UtcDateTime),
            Song("song-c", AlbumUrl("c.png"), Now.UtcDateTime),
        };
        var count = 0;
        var handler = new RecordingHandler(() => Response(HttpStatusCode.OK, Png(++count)));
        using var mirror = CreateMirror(() => catalog, store, handler, time, options);
        await mirror.ReconcileOnceAsync(CancellationToken.None);
        var removedSha = store.GetSnapshot().Items["song-c"].Sha256;
        catalog = catalog[..2];

        await mirror.ReconcileOnceAsync(CancellationToken.None);

        var snapshot = store.GetSnapshot();
        Assert.False(snapshot.Items.ContainsKey("song-c"));
        Assert.Contains(snapshot.Changes, change => change.Kind == "remove" && change.SongId == "song-c");
        Assert.True(snapshot.PendingDeletes.ContainsKey(removedSha));
        Assert.True(store.TryResolveObject(removedSha, out _));
    }

    [Fact]
    public async Task Reconcile_compacts_expired_and_excess_change_history()
    {
        using var temp = new TemporaryDirectory();
        var time = new FakeTimeProvider(Now);
        var options = new ArtworkSyncOptions
        {
            ChangeRetention = TimeSpan.FromDays(1),
            MaxChangeEntries = 1,
        };
        var store = temp.CreateStore(options, time);
        using (var lease = TemporaryDirectory.AcquireLease(store))
        {
            var manifest = store.CloneManifest();
            manifest.Revision = 3;
            manifest.Changes.Add(new ArtworkSyncChange(1, "remove", "old", Now.AddDays(-2)));
            manifest.Changes.Add(new ArtworkSyncChange(2, "remove", "middle", Now));
            manifest.Changes.Add(new ArtworkSyncChange(3, "remove", "recent", Now));
            store.CommitManifest(lease, manifest);
        }
        using var mirror = CreateMirror([], store,
            new RecordingHandler(() => throw new InvalidOperationException()), time, options);

        await mirror.ReconcileOnceAsync(CancellationToken.None);

        var snapshot = store.GetSnapshot();
        Assert.Equal(2, snapshot.MinRetainedRevision);
        Assert.Equal("recent", Assert.Single(snapshot.Changes).SongId);
    }

    [Fact]
    public async Task Network_exception_records_retryable_failure()
    {
        using var temp = new TemporaryDirectory();
        var time = new FakeTimeProvider(Now);
        var store = temp.CreateStore(time: time);
        var handler = new RecordingHandler(() => throw new HttpRequestException("offline"));
        using var mirror = CreateMirror(
            [Song("song-a", AlbumUrl("a.png"), Now.UtcDateTime)],
            store, handler, time);

        await mirror.ReconcileOnceAsync(CancellationToken.None);

        Assert.Empty(store.GetSnapshot().Items);
        Assert.True(store.GetSnapshot().Failures["song-a"].NextRetryAt > Now);
    }

    [Fact]
    public async Task Revalidation_sends_etag_and_keeps_object_on_not_modified()
    {
        using var temp = new TemporaryDirectory();
        var time = new FakeTimeProvider(Now);
        var options = new ArtworkSyncOptions { RevalidateInterval = TimeSpan.FromDays(1) };
        var store = temp.CreateStore(options, time);
        var requests = 0;
        var conditional = false;
        var handler = new InspectingHandler(request =>
        {
            if (++requests == 1)
            {
                var response = Response(HttpStatusCode.OK, Png(5));
                response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
                return response;
            }

            conditional = request.Headers.IfNoneMatch.Any(tag => tag.Tag == "\"v1\"");
            return Response(HttpStatusCode.NotModified, []);
        });
        var mirror = CreateMirror(
            [Song("song-a", AlbumUrl("song-a.png"), Now.UtcDateTime)],
            store, handler, time, options);
        await mirror.ReconcileOnceAsync(CancellationToken.None);
        var initial = store.GetSnapshot();
        var item = initial.Items["song-a"];
        time.Advance(TimeSpan.FromDays(2));

        await mirror.ReconcileOnceAsync(CancellationToken.None);

        var current = store.GetSnapshot();
        Assert.True(conditional);
        Assert.Equal(2, requests);
        Assert.Equal(initial.Revision, current.Revision);
        Assert.Equal(item.Sha256, current.Items["song-a"].Sha256);
        Assert.Equal(time.GetUtcNow(), current.Items["song-a"].VerifiedAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Oversized_or_invalid_payload_is_recorded_as_failure(bool oversized)
    {
        using var temp = new TemporaryDirectory();
        var time = new FakeTimeProvider(Now);
        var options = new ArtworkSyncOptions { MaxBytes = oversized ? 4 : 100 };
        var store = temp.CreateStore(options, time);
        var handler = new RecordingHandler(() => Response(
            HttpStatusCode.OK, oversized ? Png(1) : "not an image"u8.ToArray()));
        var mirror = CreateMirror(
            [Song("song-a", AlbumUrl("song-a.png"), Now.UtcDateTime)],
            store, handler, time, options);

        await mirror.ReconcileOnceAsync(CancellationToken.None);

        var snapshot = store.GetSnapshot();
        Assert.Empty(snapshot.Items);
        Assert.True(snapshot.Failures["song-a"].NextRetryAt > Now);
        Assert.Equal(1, handler.RequestCount);
    }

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
        using (var lease =
               TemporaryDirectory.AcquireLease(store))
        {
            await store.WriteObjectAsync(
                lease,
                songASha,
                Png(1),
                CancellationToken.None);
            await store.WriteObjectAsync(
                lease,
                songBSha,
                Png(2),
                CancellationToken.None);
            await store.WriteObjectAsync(
                lease,
                songCSha,
                Png(3),
                CancellationToken.None);
        }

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
        using (var lease =
               TemporaryDirectory.AcquireLease(store))
        {
            await store.WriteObjectAsync(
                lease,
                sha256,
                Png(1),
                CancellationToken.None);
        }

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

    [Fact]
    public async Task Reconcile_aborted_pass_still_collects_garbage()
    {
        using var temp = new TemporaryDirectory();
        var time = new FakeTimeProvider(Now);
        var options = new ArtworkSyncOptions
        {
            OrphanGrace = TimeSpan.FromHours(1),
        };
        var store = temp.CreateStore(options, time);
        var orphanSha = new string('c', 64);
        var orphanPath = Path.Combine(
            store.ObjectDirectory,
            $"{orphanSha}.img");
        await File.WriteAllBytesAsync(orphanPath, Png(9));
        File.SetLastWriteTimeUtc(
            orphanPath,
            Now.AddHours(-2).UtcDateTime);
        var http = new RecordingHandler(
            () => Response(
                HttpStatusCode.TooManyRequests,
                []));
        var mirror = CreateMirror(
            [Song(
                "song-a",
                AlbumUrl("song-a.png"),
                Now.UtcDateTime)],
            store,
            http,
            time,
            options);

        var pass = await mirror.ReconcileOnceAsync(
            CancellationToken.None);

        Assert.True(pass.Aborted);
        Assert.False(File.Exists(orphanPath));
        Assert.False(store.GetSnapshot().InitialPassComplete);
        Assert.True(
            store.GetSnapshot().Failures.ContainsKey("song-a"));
    }

    [Fact]
    public async Task Reconcile_low_disk_skips_download_but_runs_gc_and_commit()
    {
        using var temp = new TemporaryDirectory();
        var time = new FakeTimeProvider(Now);
        var options = new ArtworkSyncOptions
        {
            MinFreeBytes = long.MaxValue,
            OrphanGrace = TimeSpan.FromHours(1),
        };
        var store = temp.CreateStore(options, time);
        var orphanSha = new string('d', 64);
        var orphanPath = Path.Combine(
            store.ObjectDirectory,
            $"{orphanSha}.img");
        await File.WriteAllBytesAsync(orphanPath, Png(8));
        File.SetLastWriteTimeUtc(
            orphanPath,
            Now.AddHours(-2).UtcDateTime);
        var http = new RecordingHandler(
            () => throw new Xunit.Sdk.XunitException(
                "Low-disk reconciliation must not download."));
        var mirror = CreateMirror(
            [Song(
                "song-a",
                AlbumUrl("song-a.png"),
                Now.UtcDateTime)],
            store,
            http,
            time,
            options);

        var pass = await mirror.ReconcileOnceAsync(
            CancellationToken.None);

        Assert.False(pass.Aborted);
        Assert.Equal(0, http.RequestCount);
        Assert.False(File.Exists(orphanPath));
        Assert.True(store.GetSnapshot().InitialPassComplete);
        Assert.Equal(1, store.GetSnapshot().CatalogCount);
        Assert.True(File.Exists(store.ManifestPath));
    }

    [Theory]
    [InlineData("new")]
    [InlineData("url-changed")]
    [InlineData("missing-object")]
    public async Task Reconcile_future_failure_backoff_applies_across_fetch_shapes(
        string shape)
    {
        using var temp = new TemporaryDirectory();
        var time = new FakeTimeProvider(Now);
        var options = new ArtworkSyncOptions();
        var store = temp.CreateStore(options, time);
        var sourceUrl = AlbumUrl("new.png");
        var manifest = store.CloneManifest();
        if (shape != "new")
        {
            var sha256 = new string('e', 64);
            manifest.Items["song-a"] = new ArtworkSyncItem
            {
                SongId = "song-a",
                Raw = "old.png",
                SourceUrl = shape == "url-changed"
                    ? AlbumUrl("old.png")
                    : sourceUrl,
                Sha256 = sha256,
                Bytes = Png(1).LongLength,
                ContentType = "image/png",
                SourceLastModified = Now,
                VerifiedAt = Now,
            };
            if (shape == "url-changed")
            {
                await File.WriteAllBytesAsync(
                    Path.Combine(
                        store.ObjectDirectory,
                        $"{sha256}.img"),
                    Png(1));
            }
        }

        manifest.Failures["song-a"] =
            new ArtworkSyncFailure
            {
                Failures = 1,
                NextRetryAt = Now.AddHours(1),
                SourceUrl = sourceUrl,
            };
        using (var lease =
               TemporaryDirectory.AcquireLease(store))
        {
            store.CommitManifest(lease, manifest);
        }

        var http = new RecordingHandler(
            () => throw new Xunit.Sdk.XunitException(
                "Future same-URL failure must suppress the fetch."));
        var mirror = CreateMirror(
            [Song("song-a", sourceUrl, Now.UtcDateTime)],
            store,
            http,
            time,
            options);

        await mirror.ReconcileOnceAsync(
            CancellationToken.None);

        Assert.Equal(0, http.RequestCount);
        Assert.True(
            store.GetSnapshot().Failures.ContainsKey("song-a"));
    }

    [Fact]
    public async Task Reconcile_changed_url_retries_immediately_after_old_url_failure()
    {
        using var temp = new TemporaryDirectory();
        var time = new FakeTimeProvider(Now);
        var options = new ArtworkSyncOptions();
        var store = temp.CreateStore(options, time);
        var oldSha = SeedExistingItem(
            store,
            "song-a",
            AlbumUrl("old.png"),
            Now);
        using (var lease =
               TemporaryDirectory.AcquireLease(store))
        {
            await store.WriteObjectAsync(
                lease,
                oldSha,
                Png(1),
                CancellationToken.None);
            var manifest = store.CloneManifest();
            manifest.Failures["song-a"] =
                new ArtworkSyncFailure
                {
                    Failures = 1,
                    NextRetryAt = Now.AddHours(1),
                    SourceUrl = AlbumUrl("old.png"),
                };
            store.CommitManifest(lease, manifest);
        }

        var http = new RecordingHandler(
            () => Response(
                HttpStatusCode.OK,
                Png(2)));
        var mirror = CreateMirror(
            [Song(
                "song-a",
                AlbumUrl("new.png"),
                Now.UtcDateTime)],
            store,
            http,
            time,
            options);

        await mirror.ReconcileOnceAsync(
            CancellationToken.None);

        Assert.Equal(1, http.RequestCount);
        Assert.Equal(
            AlbumUrl("new.png"),
            store.GetSnapshot().Items["song-a"].SourceUrl);
        Assert.Empty(store.GetSnapshot().Failures);
    }

    [Fact]
    public async Task Reconcile_repairs_truncated_existing_object()
    {
        using var temp = new TemporaryDirectory();
        var time = new FakeTimeProvider(Now);
        var options = new ArtworkSyncOptions();
        var store = temp.CreateStore(options, time);
        var payload = Png(7);
        var sha256 = Convert.ToHexStringLower(
            SHA256.HashData(payload));
        var manifest = store.CloneManifest();
        manifest.Items["song-a"] = new ArtworkSyncItem
        {
            SongId = "song-a",
            Raw = "song-a.png",
            SourceUrl = AlbumUrl("song-a.png"),
            Sha256 = sha256,
            Bytes = payload.LongLength,
            ContentType = "image/png",
            SourceLastModified = Now,
            VerifiedAt = Now,
        };
        using (var lease =
               TemporaryDirectory.AcquireLease(store))
        {
            store.CommitManifest(lease, manifest);
        }

        var objectPath = Path.Combine(
            store.ObjectDirectory,
            $"{sha256}.img");
        await File.WriteAllBytesAsync(
            objectPath,
            payload[..4]);
        var http = new RecordingHandler(
            () => Response(
                HttpStatusCode.OK,
                payload));
        var mirror = CreateMirror(
            [Song(
                "song-a",
                AlbumUrl("song-a.png"),
                Now.UtcDateTime)],
            store,
            http,
            time,
            options);

        await mirror.ReconcileOnceAsync(
            CancellationToken.None);

        Assert.Equal(1, http.RequestCount);
        Assert.Equal(
            payload,
            await File.ReadAllBytesAsync(objectPath));
    }

    [Fact]
    public async Task ExecuteAsync_keeps_running_after_pass_exception()
    {
        using var temp = new TemporaryDirectory();
        var time = new FakeTimeProvider(Now);
        var reachedRetry = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var providerCalls = 0;
        var options = new ArtworkSyncOptions
        {
            InitialDelay = TimeSpan.Zero,
            Interval = TimeSpan.FromMilliseconds(5),
            MinFreeBytes = 0,
        };
        var store = temp.CreateStore(options, time);
        var mirror = CreateMirror(
            () =>
            {
                if (Interlocked.Increment(ref providerCalls) == 1)
                {
                    throw new IOException("transient catalog read");
                }

                reachedRetry.TrySetResult();
                return [];
            },
            store,
            new RecordingHandler(
                () => throw new Xunit.Sdk.XunitException(
                    "Empty catalog must not download.")),
            time,
            options);

        await mirror.StartAsync(CancellationToken.None);
        try
        {
            await reachedRetry.Task.WaitAsync(
                TimeSpan.FromSeconds(5));
        }
        finally
        {
            await mirror.StopAsync(CancellationToken.None);
        }

        Assert.True(providerCalls >= 2);
        Assert.True(store.GetSnapshot().InitialPassComplete);
    }

    [Fact]
    public async Task Reconcile_lock_contention_does_not_sweep_or_commit()
    {
        using var temp = new TemporaryDirectory();
        var time = new FakeTimeProvider(Now);
        var store = temp.CreateStore(
            new ArtworkSyncOptions(),
            time);
        var staleTemporaryPath = Path.Combine(
            store.TemporaryDirectory,
            "in-flight.tmp");
        await File.WriteAllTextAsync(
            staleTemporaryPath,
            "keep");
        using var held =
            TemporaryDirectory.AcquireLease(store);
        var http = new RecordingHandler(
            () => throw new Xunit.Sdk.XunitException(
                "Lock contention must happen before catalog or network work."));
        var mirror = CreateMirror(
            [Song(
                "song-a",
                AlbumUrl("song-a.png"),
                Now.UtcDateTime)],
            store,
            http,
            time);

        var pass = await mirror.ReconcileOnceAsync(
            CancellationToken.None);

        Assert.Equal(
            ArtworkSyncMirrorPassResult.LockContended,
            pass);
        Assert.True(File.Exists(staleTemporaryPath));
        Assert.False(File.Exists(store.ManifestPath));
        Assert.Equal(0, http.RequestCount);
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

    private static ArtworkSyncMirrorService CreateMirror(
        Func<IReadOnlyList<Song>> catalogProvider,
        ArtworkSyncStore store,
        HttpMessageHandler handler,
        FakeTimeProvider time,
        ArtworkSyncOptions? options = null) =>
        new(
            catalogProvider,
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
            Bytes = Png(1).LongLength,
            ContentType = "image/png",
            SourceLastModified = verifiedAt,
            VerifiedAt = verifiedAt,
        };
        manifest.Items[songId] = item;
        manifest.CatalogCount++;
        manifest.InitialPassComplete = true;
        using var lease =
            TemporaryDirectory.AcquireLease(store);
        store.CommitManifest(lease, manifest);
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

    private sealed class InspectingHandler(
        Func<HttpRequestMessage, HttpResponseMessage> responseFactory)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(responseFactory(request));
    }
}

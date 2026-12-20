using System.Text;
using System.Text.Json;
using FSTService.Api;
using FSTService.Persistence;
using FSTService.Scraping;
using FSTService.Sync.Offline;
using FSTService.Sync.Offline.Format;
using FSTService.Sync.Subjects;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;

namespace FSTService.Tests.Unit;

public sealed class OfflineSubjectSyncWorkerTests
{
    [Fact]
    public async Task Hosted_worker_waits_during_scrape_and_stops_without_connecting()
    {
        await using var source = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=unused");
        var meta = Substitute.For<IMetaDatabase>();
        var background = new BackgroundWorkCoordinator();
        background.RequestPauseForScrape();
        using var worker = Worker(source, meta, background: background);

        await worker.StartAsync(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        meta.DidNotReceive().GetPublicationPointerState();
        meta.DidNotReceive().GetPublicReadFreezeState();
    }

    [Fact]
    public async Task Publication_freezing_during_build_does_not_consume_or_back_off_subject()
    {
        await using var source = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=unused");
        var meta = Substitute.For<IMetaDatabase>();
        var store = Substitute.For<IOfflineShardBlobStore>();
        var worker = Worker(source, meta, store: store);
        var calls = 0;
        meta.GetPublicReadFreezeState().Returns(_ =>
            Interlocked.Increment(ref calls) == 1
                ? PublicReadFreezeState.NotFrozen
                : new PublicReadFreezeState(true, null, null, "freeze"));
        meta.GetPublicationPointerState().Returns(Pointer(42));
        var item = new OfflineSubjectQueueItem(new(0, "account"), 0, DateTimeOffset.UtcNow);

        Assert.False(await worker.ProcessAsync(item, CancellationToken.None));

        meta.DidNotReceive().IsAccountRegistered(Arg.Any<string>());
        await store.DidNotReceive().AcquireSharedWriteLeaseAsync(Arg.Any<CancellationToken>());
        Assert.Empty(worker.BackedOffPairs(DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task Cancelled_subject_work_never_claims_an_operation()
    {
        await using var source = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=unused");
        var meta = Substitute.For<IMetaDatabase>();
        using var worker = Worker(source, meta);
        var item = new OfflineSubjectQueueItem(new(0, "account"), 0, DateTimeOffset.UtcNow);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.ProcessAsync(item, cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.CommitAsync(item, 42, null, [], cts.Token));
        meta.DidNotReceive().GetPublicReadFreezeState();
    }

    [Fact]
    public void Player_encoder_preserves_all_columns_and_wire_sentinels()
    {
        var json = """{"accountId":"abc","displayName":null,"scores":[{"si":"song","ins":"100","sc":12,"acc":987,"fc":true,"st":-1,"dif":-1,"sn":0,"pct":-1,"rk":2,"te":3,"et":"opaque","lp":"last","ml":-1.5,"vs":[{"sc":11,"acc":998}]},{"si":"other","ins":"01","sc":1,"acc":-1,"fc":false,"st":6,"dif":3,"sn":2,"pct":0,"rk":0,"te":0}]}"""u8.ToArray();
        var (bytes, rows) = PlayerScoresFstcEncoder.Encode(json, 42, new(JsonSerializerDefaults.Web));
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement; var cols = root.GetProperty("cols");
        Assert.Equal(2, rows); Assert.Equal("fstc/1", root.GetProperty("fmt").GetString());
        Assert.Equal("offline-subjects", root.GetProperty("domain").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("dirEpoch").ValueKind);
        Assert.Equal(22, cols.EnumerateObject().Count());
        Assert.Equal(PlayerScoresFstcEncoder.Columns, cols.EnumerateObject().Select(p => p.Name));
        Assert.Equal(8, cols.GetProperty("instrument")[0].GetInt32()); Assert.Equal(0, cols.GetProperty("instrument")[1].GetInt32());
        Assert.Equal(987000, cols.GetProperty("accuracy")[0].GetInt32()); Assert.Equal(-1, cols.GetProperty("accuracy")[1].GetInt32());
        Assert.Equal(31, cols.GetProperty("fl")[0].GetInt32()); Assert.Equal(154, cols.GetProperty("fl")[1].GetInt32());
        Assert.Equal(0, cols.GetProperty("season")[0].GetInt32());
        Assert.Equal(JsonValueKind.Null, cols.GetProperty("percentile")[0].ValueKind); Assert.Equal(0, cols.GetProperty("percentile")[1].GetInt32());
        Assert.Equal("opaque", cols.GetProperty("endTime")[0].GetString());
        Assert.Equal("[{\"sc\":11,\"acc\":998}]", cols.GetProperty("validScores")[0].GetString());
        Assert.Equal(JsonValueKind.Null, cols.GetProperty("validScores")[1].ValueKind);
        foreach (var column in new[] { "isValid", "validScore", "validAccuracy", "validIsFc", "validStars", "validRank", "validTotalEntries", "validLastPlayedAt" })
            Assert.All(cols.GetProperty(column).EnumerateArray(), value => Assert.Equal(JsonValueKind.Null, value.ValueKind));
    }

    [Fact]
    public void Instrument_and_flag_contract_rejects_invalid_values()
    {
        Assert.Throws<InvalidDataException>(() => PlayerScoresFstcEncoder.Instrument("03"));
        Assert.Throws<InvalidDataException>(() => PlayerScoresFstcEncoder.Instrument("200"));
        using var doc = JsonDocument.Parse("""{"st":7,"dif":0}""");
        Assert.Throws<InvalidDataException>(() => PlayerScoresFstcEncoder.Flags(doc.RootElement));
    }

    [Fact]
    public void Deferrals_are_publication_scoped()
    {
        var tracker = new OfflineSubjectDeferralTracker();
        var key = new OfflineSubjectKey(0, "a");
        tracker.Defer(key, 42);
        Assert.True(tracker.IsDeferred(key, 42)); Assert.False(tracker.IsDeferred(key, 43));
        tracker.Advance(43); Assert.False(tracker.IsDeferred(key, 42));
    }

    [Fact]
    public async Task Frozen_and_null_publication_defer_without_claiming_or_consuming()
    {
        await using var source = NpgsqlDataSource.Create("Host=localhost;Database=unused");
        var meta = Substitute.For<IMetaDatabase>();
        var key = new OfflineSubjectKey(0, "a");
        var item = new OfflineSubjectQueueItem(key, 0, DateTimeOffset.UtcNow);
        var worker = Worker(source, meta);
        meta.GetPublicationPointerState().Returns(Pointer(42));
        meta.GetPublicReadFreezeState().Returns(new PublicReadFreezeState(true, null, null, "freeze"));
        Assert.False(await worker.ProcessAsync(item, CancellationToken.None));
        meta.GetPublicReadFreezeState().Returns(PublicReadFreezeState.NotFrozen);
        meta.GetPublicationPointerState().Returns(Pointer(null));
        Assert.False(await worker.ProcessAsync(item, CancellationToken.None));
        meta.DidNotReceive().IsAccountRegistered(Arg.Any<string>());
        Assert.Empty(worker.BackedOffPairs(DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task Quiescence_rejects_subject_builds_and_commits_until_resume()
    {
        await using var source = NpgsqlDataSource.Create("Host=localhost;Database=unused");
        var meta = Substitute.For<IMetaDatabase>();
        var background = new BackgroundWorkCoordinator();
        var worker = Worker(source, meta, background: background);
        var key = new OfflineSubjectKey(0, "a");
        var item = new OfflineSubjectQueueItem(key, 0, DateTimeOffset.UtcNow);
        background.RequestPauseForScrape();
        await background.WaitForBackgroundQuiescenceAsync();
        Assert.False(await worker.ProcessAsync(item, CancellationToken.None));
        Assert.False(await worker.CommitAsync(item, 42, null, [], CancellationToken.None));
        meta.DidNotReceive().IsAccountRegistered(Arg.Any<string>());
        background.ResumeAfterScrape();
        meta.GetPublicReadFreezeState().Returns(PublicReadFreezeState.NotFrozen);
        meta.GetPublicationPointerState().Returns(Pointer(null));
        Assert.False(await worker.ProcessAsync(item, CancellationToken.None));
        meta.Received(1).GetPublicationPointerState();
    }

    [Fact]
    public async Task Quiescence_cancels_inflight_subject_builds_and_waits_for_the_operation_to_exit()
    {
        await using var source = NpgsqlDataSource.Create("Host=localhost;Database=unused");
        var meta = Substitute.For<IMetaDatabase>();
        var background = new BackgroundWorkCoordinator();
        var store = Substitute.For<IOfflineShardBlobStore>();
        var worker = Worker(source, meta, store: store, background: background);
        var key = new OfflineSubjectKey(0, "a");
        var item = new OfflineSubjectQueueItem(key, 0, DateTimeOffset.UtcNow);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        meta.GetPublicationPointerState().Returns(Pointer(42));
        meta.GetPublicReadFreezeState().Returns(PublicReadFreezeState.NotFrozen);
        meta.IsAccountRegistered(key.Id).Returns(true);
        meta.GetCachedResponse(42, $"player:{key.Id}:::").Returns(_ =>
        {
            entered.TrySetResult(background.BackgroundToken);
            hold.Task.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
            background.BackgroundToken.ThrowIfCancellationRequested();
            return null;
        });
        var running = Task.Run(() => worker.ProcessAsync(item, CancellationToken.None));
        try
        {
            var operationToken = await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(operationToken.CanBeCanceled);
            var quiescence = background.WaitForBackgroundQuiescenceAsync();
            Assert.False(quiescence.IsCompleted);
            background.RequestPauseForScrape();
            Assert.True(operationToken.IsCancellationRequested);
            Assert.False(quiescence.IsCompleted);
            hold.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(15)));
            await quiescence.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            background.RequestPauseForScrape();
            hold.TrySetResult();
        }
        await store.DidNotReceive().AcquireSharedWriteLeaseAsync(Arg.Any<CancellationToken>());
        await store.DidNotReceive().WriteRawFstcAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>());
        Assert.Empty(worker.BackedOffPairs(DateTimeOffset.UtcNow));
    }

    [Fact]
    public void General_band_publication_freeze_stops_before_any_materialization()
    {
        using var source = NpgsqlDataSource.Create("Host=localhost;Database=unused");
        var meta = Substitute.For<IMetaDatabase>();
        meta.GetPublicationPointerState().Returns(Pointer(42));
        meta.GetPublicReadFreezeState().Returns(new PublicReadFreezeState(true, null, null, "scrape"));
        var global = new GlobalLeaderboardPersistence(meta, NullLoggerFactory.Instance, NullLogger<GlobalLeaderboardPersistence>.Instance, source, Options.Create(new FeatureOptions()));
        var builder = new OfflineSubjectArtifactBuilder(source, meta, global, Options.Create(new JsonOptions()), Gate(meta));
        var result = builder.Build(new(1, "12345678-1234-4123-8123-123456789abc"), CancellationToken.None);
        Assert.Equal(OfflineSubjectArtifactBuilder.PointerMoved, result.Status);
        Assert.Empty(result.Artifacts);
        meta.DidNotReceive().GetBandTeamScopeCombos(Arg.Any<string>(), Arg.Any<string>());
        meta.DidNotReceive().GetBandTeamRanking(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>());
    }

    [Fact]
    public void Publication_move_mid_build_and_freeze_timestamp_change_discard_results()
    {
        using var source = NpgsqlDataSource.Create("Host=localhost;Database=unused");
        var meta = Substitute.For<IMetaDatabase>();
        var global = new GlobalLeaderboardPersistence(meta, NullLoggerFactory.Instance, NullLogger<GlobalLeaderboardPersistence>.Instance, source, Options.Create(new FeatureOptions()));
        var builder = new OfflineSubjectArtifactBuilder(source, meta, global, Options.Create(new JsonOptions()), Gate(meta));
        var key = new OfflineSubjectKey(0, "a");
        var at = DateTimeOffset.UtcNow;
        var publication = 42L;
        meta.GetPublicationPointerState().Returns(_ => Pointer(publication));
        meta.GetPublicReadFreezeState().Returns(new PublicReadFreezeState(false, null, null, null, at));
        meta.IsAccountRegistered(key.Id).Returns(true);
        meta.GetCachedResponse(42, $"player:{key.Id}:::").Returns(_ => { publication = 43; return null; });
        var moved = builder.Build(key, CancellationToken.None);
        Assert.Equal(OfflineSubjectArtifactBuilder.PointerMoved, moved.Status);
        Assert.Equal(42, moved.Publication); Assert.Equal(at, moved.StartFreeze);
        var freeze = at;
        meta.GetCachedResponse(42, $"player:{key.Id}:::").Returns(_ => { freeze = at.AddTicks(1); return null; });
        meta.GetPublicReadFreezeState().Returns(_ => new PublicReadFreezeState(false, null, null, null, freeze));
        publication = 42; freeze = at;
        Assert.Equal(OfflineSubjectArtifactBuilder.PointerMoved, builder.Build(key, CancellationToken.None).Status);
    }

    [Fact]
    public async Task Backoff_skips_pairs_until_expiry_and_concurrency_never_exceeds_four()
    {
        await using var source = NpgsqlDataSource.Create("Host=localhost;Database=unused");
        var meta = Substitute.For<IMetaDatabase>();
        meta.GetPublicationPointerState().Returns(Pointer(42));
        meta.GetPublicReadFreezeState().Returns(PublicReadFreezeState.NotFrozen);
        meta.IsAccountRegistered("a").Returns(_ => throw new InvalidOperationException("forced"));
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var worker = Worker(source, meta, clock);
        var item = new OfflineSubjectQueueItem(new(0, "a"), 0, clock.GetUtcNow());
        Assert.False(await worker.ProcessAsync(item, CancellationToken.None));
        Assert.Equal([(0, "a")], worker.BackedOffPairs(clock.GetUtcNow()));
        Assert.False(await worker.ProcessAsync(item, CancellationToken.None));
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Single(worker.BackedOffPairs(clock.GetUtcNow()));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(worker.BackedOffPairs(clock.GetUtcNow()));
        Assert.False(await worker.ProcessAsync(item, CancellationToken.None));
        clock.Advance(TimeSpan.FromSeconds(119));
        Assert.Single(worker.BackedOffPairs(clock.GetUtcNow()));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(worker.BackedOffPairs(clock.GetUtcNow()));
        Assert.Equal(1, OfflineSubjectSyncWorker.Concurrency(0));
        Assert.Equal(4, OfflineSubjectSyncWorker.Concurrency(8));
    }

    [Fact]
    public void Dedicated_worker_connection_never_returns_to_pool_and_uses_session_lock()
    {
        using var source = NpgsqlDataSource.Create("Host=localhost;Database=unused;Pooling=true;Password=private-test-value");
        Assert.Null(new NpgsqlConnectionStringBuilder(source.ConnectionString).Password);
        using var conn = OfflineSubjectSyncWorker.CreateWorkerConnection(source);
        var settings = new NpgsqlConnectionStringBuilder(conn.ConnectionString);
        Assert.False(settings.Pooling);
        Assert.False(settings.Multiplexing);
        Assert.Equal("private-test-value", settings.Password);
        Assert.Equal("fstworker-offline-subject-worker", settings.ApplicationName);
        Assert.Contains("pg_try_advisory_lock(hashtextextended('fst.offline-subject-worker',0))", OfflineSubjectSyncWorker.WorkerLockSql);
        using var fromFactory = OfflineSubjectSyncWorker.CreateWorkerConnection(source,
            new PostgresUnpooledConnectionFactory("Host=localhost;Database=unused;Password=private-test-value"));
        Assert.Equal("private-test-value", new NpgsqlConnectionStringBuilder(fromFactory.ConnectionString).Password);
    }

    [Fact]
    public async Task Oversize_shards_are_rejected_before_writing()
    {
        using var temp = new TemporaryDirectory();
        var store = new FileOfflineShardBlobStore(temp.Path, "Host=localhost;Database=unused", NullLogger<FileOfflineShardBlobStore>.Instance, OfflineShardBlobStoreMode.Writer);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.WriteRawFstcAsync(new byte[OfflineSyncLimits.MaxRawBytes + 1], CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.WriteWireAsync(new byte[OfflineSyncLimits.MaxWireBytes + 1], 1, CancellationToken.None));
        Assert.Empty(Directory.EnumerateFiles(temp.Path));
    }

    [Fact]
    public void Noop_requires_same_shas_publication_and_epoch_but_publication_only_bumps()
    {
        var shard = new OfflineSubjectShard("p.scores", "sha", 1, 2, 3, 4);
        var old = new OfflineSubjectManifest(1, 4, [shard], []);
        Assert.True(OfflineSubjectManifestPolicy.Same(old, [shard with { Rev = 0 }], 42, 42, 1));
        Assert.False(OfflineSubjectManifestPolicy.Same(old, [shard], 42, 43, 1));
        Assert.False(OfflineSubjectManifestPolicy.Same(old, [shard], 42, 42, 2));
        Assert.False(OfflineSubjectManifestPolicy.Same(old, [shard with { Sha256 = "different" }], 42, 42, 1));
        var merged = OfflineSubjectManifestPolicy.Merge(old, [shard], 5);
        Assert.Equal(4, Assert.Single(merged.Shards).Rev);
    }

    [Fact]
    public void Artifact_serializer_uses_live_json_encoder_for_non_ascii_and_plus_characters()
    {
        var relaxed = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        var body = new { combo = "Solo_Guitar+Solo_Bass", name = "Café+Rock" };
        var artifact = OfflineSubjectArtifactBuilder.SerializeArtifact("b.profile", body, 42, relaxed);
        var expectedDoc = Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(body, relaxed));
        using var parsed = JsonDocument.Parse(artifact);
        Assert.Equal(expectedDoc, parsed.RootElement.GetProperty("doc").GetRawText());
        Assert.Contains("Solo_Guitar+Solo_Bass", Encoding.UTF8.GetString(artifact), StringComparison.Ordinal);
        Assert.Contains("Café+Rock", Encoding.UTF8.GetString(artifact), StringComparison.Ordinal);
    }

    [Fact]
    public void Rivals_all_keeps_single_key_when_under_limit_and_partitions_combos_when_oversized()
    {
        var opts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var smallJson = JsonSerializer.SerializeToUtf8Bytes(new
        {
            accountId = "acct1",
            songs = new Dictionary<string, string> { ["0"] = "song-a" },
            combos = new[] { new { combo = "01", above = new[] { "a" }, below = Array.Empty<string>() } }
        }, opts);
        var single = new List<OfflineSubjectArtifactBuilder.Artifact>();
        OfflineSubjectArtifactBuilder.AddRivalsAllArtifacts(single, smallJson, 42, opts, maxRawBytes: 4096, partTargetRawBytes: 2048);
        Assert.Single(single);
        Assert.Equal("p.rivals_all", single[0].Key);

        var pad = new string('z', 300);
        var largeJson = JsonSerializer.SerializeToUtf8Bytes(new
        {
            accountId = "acct1",
            songs = new Dictionary<string, string> { ["0"] = "song-a" },
            combos = Enumerable.Range(0, 12).Select(i => new { combo = $"{i:D2}", above = new[] { pad, pad }, below = new[] { pad } }).ToArray()
        }, opts);
        var split = new List<OfflineSubjectArtifactBuilder.Artifact>();
        OfflineSubjectArtifactBuilder.AddRivalsAllArtifacts(split, largeJson, 42, opts, maxRawBytes: 4096, partTargetRawBytes: 3000);
        Assert.True(split.Count > 1);
        Assert.Equal(Enumerable.Range(0, split.Count).Select(i => $"p.rivals_all:p{i}").ToArray(), split.Select(a => a.Key).ToArray());
        var totalCombos = 0;
        foreach (var artifact in split)
        {
            Assert.True(artifact.Json.Length <= 3000);
            using var parsed = JsonDocument.Parse(artifact.Json);
            Assert.Equal("acct1", parsed.RootElement.GetProperty("doc").GetProperty("accountId").GetString());
            totalCombos += parsed.RootElement.GetProperty("doc").GetProperty("combos").GetArrayLength();
        }
        Assert.Equal(12, totalCombos);
    }

    [Fact]
    public void Band_song_scores_artifact_maps_duos_trios_quads_entries_with_member_names()
    {
        var opts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var entries = new Dictionary<string, Dictionary<string, SongBandLeaderboardEntryDto>>(StringComparer.Ordinal)
        {
            ["song-1"] = new(StringComparer.Ordinal)
            {
                ["Band_Duets"] = new SongBandLeaderboardEntryDto
                {
                    BandId = "11111111-1111-1111-1111-111111111111",
                    BandType = "Band_Duets",
                    TeamKey = "acct-a:acct-b",
                    Score = 450000,
                    Rank = 14,
                    Accuracy = 99500,
                    IsFullCombo = true,
                    Stars = 5,
                    Difficulty = 4,
                    Season = 8,
                    Percentile = 2.5,
                    Members =
                    [
                        new PlayerBandMemberDto { AccountId = "acct-a", Instruments = ["Solo_Guitar"], Score = 230000 },
                        new PlayerBandMemberDto { AccountId = "acct-b", Instruments = ["Solo_Bass"], Score = 220000 },
                    ],
                },
            },
        };
        var doc = OfflineSubjectArtifactBuilder.BuildBandSongScoresDoc(
            entries,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["acct-a"] = "Alice", ["acct-b"] = "Bob" });
        var artifact = OfflineSubjectArtifactBuilder.SerializeArtifact("p.band_song_scores", doc, 42, opts);
        using var parsed = JsonDocument.Parse(artifact);
        var duet = parsed.RootElement.GetProperty("doc").GetProperty("songs").GetProperty("song-1").GetProperty("Band_Duets");
        Assert.Equal(14, duet.GetProperty("rank").GetInt32());
        Assert.Equal(450000, duet.GetProperty("score").GetInt32());
        Assert.Equal("Alice", duet.GetProperty("members")[0].GetProperty("displayName").GetString());
        Assert.Equal("Bob", duet.GetProperty("members")[1].GetProperty("displayName").GetString());
    }

    private static PublicationPointerState Pointer(long? publication) => new(publication, null, null, null, null);
    private static PublicReadGateService Gate(IMetaDatabase meta) => new(meta, NullLogger<PublicReadGateService>.Instance);
    private static OfflineSubjectSyncWorker Worker(NpgsqlDataSource source, IMetaDatabase meta, TimeProvider? clock = null,
        BackgroundWorkCoordinator? background = null, IOfflineShardBlobStore? store = null)
    {
        var global = new GlobalLeaderboardPersistence(meta, NullLoggerFactory.Instance, NullLogger<GlobalLeaderboardPersistence>.Instance, source, Options.Create(new FeatureOptions()));
        var builder = new OfflineSubjectArtifactBuilder(source, meta, global, Options.Create(new JsonOptions()), Gate(meta));
        return new(source, builder, store ?? Substitute.For<IOfflineShardBlobStore>(), meta, new(), background ?? new(), Options.Create(new OfflineSubjectSyncOptions()), NullLogger<OfflineSubjectSyncWorker>.Instance, clock);
    }
}

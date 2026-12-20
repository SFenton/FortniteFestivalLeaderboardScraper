using System.Text.Json;
using System.Net;
using System.Net.Http.Json;
using FSTService.Api;
using FSTService.Persistence;
using FSTService.Scraping;
using FSTService.Sync.Offline;
using FSTService.Sync.Offline.Format;
using FSTService.Sync.Subjects;
using FSTService.Tests.Helpers;
using FSTService.Tests.Unit;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using NSubstitute;

namespace FSTService.Tests.Integration;

public sealed class OfflineSubjectSyncPostgresTests
{
    private const string Id = "0123456789abcdef0123456789abcdef";
    private const string Band = "12345678-1234-4123-8123-123456789abc";

    [Fact]
    public async Task Subject_worker_reports_successful_batch_without_identifiers_or_idle_logs()
    {
        await using var source = SharedPostgresContainer.CreateDatabase();
        var meta = new MetaDatabase(source, NullLogger<MetaDatabase>.Instance);
        await Publication(source, 42);
        meta.RegisterUser("device", Id);
        var global = new GlobalLeaderboardPersistence(meta, NullLoggerFactory.Instance, NullLogger<GlobalLeaderboardPersistence>.Instance, source, Options.Create(new FeatureOptions()));
        var builder = new OfflineSubjectArtifactBuilder(source, meta, global, Options.Create(new JsonOptions()), new PublicReadGateService(meta, NullLogger<PublicReadGateService>.Instance));
        var logger = new SubjectProgressLogger();
        using var worker = new OfflineSubjectSyncWorker(source, builder, Substitute.For<IOfflineShardBlobStore>(), meta, new(), new(),
            Options.Create(new OfflineSubjectSyncOptions { BatchSize = 1 }), logger);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            var progress = await logger.Progress.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Contains("publication=42", progress);
            Assert.Contains("claimed=1", progress);
            Assert.Contains("progressed=1", progress);
            Assert.Contains("elapsedMs=", progress);
            Assert.Contains("slowestSubjectMs=", progress);
            Assert.DoesNotContain(Id, progress, StringComparison.Ordinal);
            Assert.Equal(0L, await Count(source, "SELECT COUNT(*) FROM sync_offline_subject_queue"));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        }
        Assert.Equal(1, logger.BatchCount);
    }

    private sealed class SubjectProgressLogger : ILogger<OfflineSubjectSyncWorker>
    {
        private int _batchCount;
        public int BatchCount => Volatile.Read(ref _batchCount);
        public TaskCompletionSource<string> Progress { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IDisposable BeginScope<TState>(TState state) where TState : notnull =>
            NullLogger<OfflineSubjectSyncWorker>.Instance.BeginScope(state)!;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Information) return;
            var message = formatter(state, exception);
            if (!message.StartsWith("Offline subject batch:", StringComparison.Ordinal)) return;
            Interlocked.Increment(ref _batchCount);
            Progress.TrySetResult(message);
        }
    }

    [Fact]
    public async Task Read_is_strictly_read_only_and_selected_headers_do_not_touch_activity()
    {
        using var factory = new ApiEndpointIntegrationTests.FstWebApplicationFactory(useStoredProjectionRanks: false);
        using var client = factory.CreateClient();
        var source = factory.Services.GetRequiredService<NpgsqlDataSource>();
        var meta = factory.Services.GetRequiredService<MetaDatabase>();
        Assert.True(meta.RegisterUser("device", Id));
        var team = $"{Id}:abcdefabcdefabcdefabcdefabcdefab";
        var band = BandIdentity.CreateBandId("Band_Duets", team);
        await Execute(source, $"INSERT INTO registered_bands(source_id,band_type,team_key,band_id,registered_at,last_activity_at) VALUES('source','Band_Duets','{team}','{band}',now(),now()-interval '1 day')");
        await Execute(source, $"INSERT INTO band_search_team_projection(band_type,team_key,band_id,appearance_count,member_account_ids,updated_at) VALUES('Band_Duets','{team}','{band}',1,ARRAY['{Id}','abcdefabcdefabcdefabcdefabcdefab'],now())");
        var subject = new OfflineSubjectKey(0, Id);
        await Execute(source, "UPDATE registered_users SET last_activity_at=now()-interval '1 day'");
        var before = await Activity(source);
        var path = $"/api/sync/subjects?appVersion=0.1.0&s={subject.WireKey}";
        string? etag = null;
        foreach (var headers in HeaderSets())
        {
            var context = new DefaultHttpContext();
            context.Request.Path = "/api/sync/subjects";
            foreach (var (key, value) in headers) context.Request.Headers[key] = value;
            Assert.True(SelectedProfileHeaders.TryParse(context.Request.Headers, out _));
            for (var cachePass = 0; cachePass < 2; cachePass++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, path);
                foreach (var (key, value) in headers) request.Headers.Add(key, value);
                if (cachePass == 1 && etag is not null) request.Headers.TryAddWithoutValidation("If-None-Match", etag);
                using var response = await client.SendAsync(request);
                Assert.Equal(cachePass == 0 ? HttpStatusCode.OK : HttpStatusCode.NotModified, response.StatusCode);
                Assert.NotNull(response.Headers.CacheControl);
                Assert.True(response.Headers.CacheControl.Private);
                Assert.True(response.Headers.CacheControl.NoCache);
                Assert.Contains("Accept-Encoding", response.Headers.Vary);
                etag = response.Headers.ETag?.ToString();
                Assert.NotNull(etag);
                if (cachePass == 0)
                {
                    var json = await response.Content.ReadFromJsonAsync<JsonElement>();
                    Assert.Equal("building", json.GetProperty("subjects").GetProperty(subject.WireKey).GetProperty("status").GetString());
                }
            }
        }
        Assert.Equal(before, await Activity(source));
        // The HTTP read store itself asserts transaction_read_only=on and no assigned xid in its SQL.
        // A failed assertion is not swallowed as a PostgreSQL outage and would make these 200s fail.
        Assert.Equal("building", (await client.GetFromJsonAsync<JsonElement>(path)).GetProperty("subjects").GetProperty(subject.WireKey).GetProperty("status").GetString());
        var writer = new FileOfflineShardBlobStore(factory.Services.GetRequiredService<IOptions<ScraperOptions>>().Value.DataDirectory,
            SharedPostgresContainer.OriginalConnectionStringFor(source), NullLogger<FileOfflineShardBlobStore>.Instance, OfflineShardBlobStoreMode.Writer);
        var blob = await writer.WriteRawFstcAsync("""{"ready":true}"""u8.ToArray(), CancellationToken.None);
        await InsertSubject(source, Id, 42, blob.Sha256);
        var afterSeed = await Activity(source);
        using var blobResponse = await client.GetAsync("/api/sync/offline/v1/" + blob.Sha256);
        Assert.Equal(HttpStatusCode.OK, blobResponse.StatusCode);
        Assert.Equal("application/vnd.fst.offline+gzip", blobResponse.Content.Headers.ContentType?.MediaType);
        Assert.Equal(afterSeed, await Activity(source));
    }

    private static async Task<string> Activity(NpgsqlDataSource source) =>
        await Scalar(source, """
            SELECT jsonb_build_array(
              (SELECT COALESCE(jsonb_agg(to_jsonb(u) ORDER BY device_id,account_id),'[]') FROM registered_users u),
              (SELECT COALESCE(jsonb_agg(to_jsonb(b) ORDER BY source_id,band_id),'[]') FROM registered_bands b),
              (SELECT COALESCE(jsonb_agg(to_jsonb(q) ORDER BY subject_kind,subject_id),'[]') FROM sync_offline_subject_queue q),
              (SELECT COALESCE(jsonb_agg(to_jsonb(s) ORDER BY subject_kind,subject_id),'[]') FROM sync_offline_subject s),
              (SELECT COALESCE(jsonb_agg(to_jsonb(b) ORDER BY account_id),'[]') FROM backfill_status b))::text
            """);

    [Fact]
    public async Task Full_delta_reset_prune_and_purge_update_the_subject_watermark()
    {
        using var factory = new ApiEndpointIntegrationTests.FstWebApplicationFactory(useStoredProjectionRanks: false);
        using var client = factory.CreateClient();
        var source = factory.Services.GetRequiredService<NpgsqlDataSource>();
        var meta = factory.Services.GetRequiredService<MetaDatabase>();
        using var temp = new TemporaryDirectory();
        var (_, worker, _) = Worker(source, temp.Path);
        await Publication(source, 42);
        meta.RegisterUser("device", Id);
        var item = await Claim(source, Id);
        var player = """{"accountId":"0123456789abcdef0123456789abcdef","displayName":"name","totalScores":0,"scores":[]}"""u8.ToArray();
        var oldRivals = """{"value":"old"}"""u8.ToArray();
        var history = """{"history":[]}"""u8.ToArray();
        using (meta.AcquirePublicationCacheBuildLease(42, true))
            meta.BulkSetCachedResponses([($"player:{Id}:::", player, "etag"), ($"rivals-all:{Id}", oldRivals, "etag"), ($"history:v2:{Id}", history, "etag")], 42);
        Assert.True(await worker.ProcessAsync(item, CancellationToken.None));
        Assert.Equal(1L, await Count(source, "SELECT revision FROM sync_offline_watermark WHERE key='offline-subjects'"));
        var (cursor, initial) = await Subject(client);
        Assert.True(initial.GetProperty("reset").GetBoolean());
        Assert.Equal(42, initial.GetProperty("publicationId").GetInt64());
        var initialShards = Shards(initial);
        Assert.Equal(
            new[] { "p.band_song_scores", "p.bands", "p.rank_history", "p.rankings", "p.rivals_all", "p.score_history", "p.scores" },
            initialShards.Keys.Order(StringComparer.Ordinal));
        var oldSha = initialShards["p.rivals_all"];
        var unchanged = initialShards["p.scores"];
        var newRivals = """{"value":"new"}"""u8.ToArray();
        await Enqueue(source, Id);
        using (meta.AcquirePublicationCacheBuildLease(42, true))
            meta.BulkSetCachedResponses([($"player:{Id}:::", player, "etag"), ($"rivals-all:{Id}", newRivals, "etag")], 42);
        await Execute(source, $"DELETE FROM publication_api_response_cache WHERE publication_id=42 AND cache_key='history:v2:{Id}'");
        Assert.True(await worker.ProcessAsync(await Claim(source, Id), CancellationToken.None));
        Assert.Equal(2L, await Count(source, "SELECT revision FROM sync_offline_watermark WHERE key='offline-subjects'"));
        var (nextCursor, delta) = await Subject(client, cursor);
        Assert.False(delta.GetProperty("reset").GetBoolean());
        Assert.Equal(42, delta.GetProperty("publicationId").GetInt64());
        Assert.Equal(["p.rivals_all"], delta.GetProperty("shards").EnumerateArray().Select(s => s.GetProperty("key").GetString()!).ToArray());
        Assert.Equal(["p.score_history"], delta.GetProperty("removed").EnumerateArray().Select(s => s.GetString()!).ToArray());
        Assert.NotEqual(oldSha, delta.GetProperty("shards")[0].GetProperty("sha256").GetString());
        Assert.NotEqual(cursor, nextCursor);
        var (_, empty) = await Subject(client, nextCursor);
        Assert.False(empty.GetProperty("reset").GetBoolean());
        Assert.Empty(empty.GetProperty("shards").EnumerateArray());
        Assert.Empty(empty.GetProperty("removed").EnumerateArray());
        var (_, samePublication) = await Subject(client);
        var samePublicationShards = Shards(samePublication);
        Assert.Equal(6, samePublicationShards.Count);
        Assert.Equal(initialShards.Where(pair => pair.Key is not ("p.rivals_all" or "p.score_history")).OrderBy(pair => pair.Key),
            samePublicationShards.Where(pair => pair.Key != "p.rivals_all").OrderBy(pair => pair.Key));
        Assert.Equal(delta.GetProperty("shards")[0].GetProperty("sha256").GetString(), samePublicationShards["p.rivals_all"]);
        await Publication(source, 43);
        await Enqueue(source, Id);
        using (meta.AcquirePublicationCacheBuildLease(43, true))
            meta.BulkSetCachedResponses([($"player:{Id}:::", player, "etag"), ($"rivals-all:{Id}", newRivals, "etag")], 43);
        Assert.True(await worker.ProcessAsync(await Claim(source, Id), CancellationToken.None));
        Assert.Equal(3L, await Count(source, "SELECT revision FROM sync_offline_watermark WHERE key='offline-subjects'"));
        var (advancedCursor, advanced) = await Subject(client, nextCursor);
        Assert.False(advanced.GetProperty("reset").GetBoolean());
        Assert.Equal(43, advanced.GetProperty("publicationId").GetInt64());
        Assert.Empty(advanced.GetProperty("removed").EnumerateArray());
        var advancedShards = Shards(advanced);
        Assert.Equal(samePublicationShards.Keys.Order(), advancedShards.Keys.Order());
        Assert.All(advancedShards, pair => Assert.NotEqual(samePublicationShards[pair.Key], pair.Value));
        Assert.NotEqual(nextCursor, advancedCursor);
        var (_, advancedEmpty) = await Subject(client, advancedCursor);
        Assert.Empty(advancedEmpty.GetProperty("shards").EnumerateArray());
        Assert.Empty(advancedEmpty.GetProperty("removed").EnumerateArray());
        await Execute(source, "UPDATE sync_offline_subject SET manifest_json=jsonb_set(manifest_json,'{baseRevision}', '2')");
        var (_, stale) = await Subject(client, cursor);
        Assert.True(stale.GetProperty("reset").GetBoolean());
        Assert.Equal(6, stale.GetProperty("shards").GetArrayLength());
        Assert.Empty(stale.GetProperty("removed").EnumerateArray());
        Assert.Equal(advancedShards.OrderBy(pair => pair.Key), Shards(stale).OrderBy(pair => pair.Key));
        meta.UnregisterUser("device", Id);
        Assert.Equal(0L, await Count(source, "SELECT COUNT(*) FROM sync_offline_subject"));
        Assert.Equal(4L, await Count(source, "SELECT revision FROM sync_offline_watermark WHERE key='offline-subjects'"));
        var (_, purge) = await Subject(client, advancedCursor);
        Assert.Equal("not_registered", purge.GetProperty("status").GetString());
        Assert.True(purge.GetProperty("purge").GetBoolean());
        var (_, stillPurged) = await Subject(client);
        Assert.True(stillPurged.GetProperty("purge").GetBoolean());
        meta.RegisterUser(MetaDatabase.WebTrackerDeviceId, Id);
        await InsertSubject(source, Id, 43, unchanged);
        await Execute(source, "UPDATE registered_users SET last_activity_at=now()-interval '10 days'");
        Assert.Equal(1, meta.PruneStaleWebRegistrations(DateTime.UtcNow.AddDays(-1)));
        Assert.Equal(0L, await Count(source, "SELECT COUNT(*) FROM sync_offline_subject"));
        Assert.Equal(0L, await Count(source, "SELECT COUNT(*) FROM sync_offline_subject_queue"));
        Assert.Equal(5L, await Count(source, "SELECT revision FROM sync_offline_watermark WHERE key='offline-subjects'"));
        var (_, pruned) = await Subject(client, advancedCursor);
        Assert.True(pruned.GetProperty("purge").GetBoolean());

        // Concurrent removal of the last two registrations must serialize cleanup and drop the subject immediately.
        meta.RegisterUser("device-a", Id);
        meta.RegisterUser("device-b", Id);
        await InsertSubject(source, Id, 43, unchanged);
        await using var connA = await source.OpenConnectionAsync();
        await using var txA = await connA.BeginTransactionAsync();
        await using (var delA = new NpgsqlCommand("DELETE FROM registered_users WHERE device_id='device-a' AND account_id=@id", connA, txA))
        {
            delA.Parameters.AddWithValue("id", Id);
            await delA.ExecuteNonQueryAsync();
        }
        await OfflineSubjectSql.CleanupUnregisteredAsync(connA, txA, [Id], CancellationToken.None);

        var secondDeleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondTx = Task.Run(async () =>
        {
            await using var connB = await source.OpenConnectionAsync();
            await using var txB = await connB.BeginTransactionAsync();
            await using (var delB = new NpgsqlCommand("DELETE FROM registered_users WHERE device_id='device-b' AND account_id=@id", connB, txB))
            {
                delB.Parameters.AddWithValue("id", Id);
                await delB.ExecuteNonQueryAsync();
            }
            secondDeleted.TrySetResult();
            await OfflineSubjectSql.CleanupUnregisteredAsync(connB, txB, [Id], CancellationToken.None);
            await txB.CommitAsync();
        });

        var firstCommitted = false;
        try
        {
            await secondDeleted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(secondTx.IsCompleted);
            await txA.CommitAsync();
            firstCommitted = true;
        }
        finally
        {
            if (!firstCommitted) await txA.RollbackAsync();
        }
        await secondTx.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(0L, await Count(source, "SELECT COUNT(*) FROM sync_offline_subject"));
        Assert.Equal(6L, await Count(source, "SELECT revision FROM sync_offline_watermark WHERE key='offline-subjects'"));
    }

    private static Dictionary<string, string> Shards(JsonElement subject) =>
        subject.GetProperty("shards").EnumerateArray().ToDictionary(
            shard => shard.GetProperty("key").GetString()!, shard => shard.GetProperty("sha256").GetString()!, StringComparer.Ordinal);

    private static async Task<(string Cursor, JsonElement Subject)> Subject(HttpClient client, string? cursor = null)
    {
        var path = $"/api/sync/subjects?appVersion=0.1.0&s=p:{Id}";
        if (cursor is not null) path += "&cursor=" + Uri.EscapeDataString(cursor);
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (doc.RootElement.GetProperty("cursor").GetString()!, doc.RootElement.GetProperty("subjects").GetProperty("p:" + Id).Clone());
    }

    [Fact]
    public async Task Band_materialization_fence_rejects_a_general_freeze_between_build_checks_and_write()
    {
        await using var source = SharedPostgresContainer.CreateDatabase();
        var meta = new MetaDatabase(source, NullLogger<MetaDatabase>.Instance);
        await Publication(source, 42);
        var team = $"{Id}:abcdefabcdefabcdefabcdefabcdefab";
        var id = BandIdentity.CreateBandId("Band_Duets", team);
        await OfflineSubjectParityTests.SeedBand(source, team, id);
        await Execute(source, $"INSERT INTO band_member_stats(song_id,band_type,team_key,instrument_combo,member_index,account_id,instrument_id) VALUES('song','Band_Duets','{team}','Solo_Guitar+Solo_Bass',0,'{Id}',0),('song','Band_Duets','{team}','Solo_Guitar+Solo_Bass',1,'abcdefabcdefabcdefabcdefabcdefab',1)");
        var observed = Substitute.For<IMetaDatabase>();
        observed.GetPublicationPointerState().Returns(_ => meta.GetPublicationPointerState());
        observed.GetPublicReadFreezeState().Returns(_ => meta.GetPublicReadFreezeState());
        observed.GetBandTeamScopeCombos("Band_Duets", team).Returns(_ => meta.GetBandTeamScopeCombos("Band_Duets", team));
        observed.GetBandTeamRanking("Band_Duets", team, null, false).Returns(_ =>
        {
            var ranking = meta.GetBandTeamRanking("Band_Duets", team);
            meta.SetPublicReadFreeze(true, reason: "scrape");
            return ranking;
        });
        var global = new GlobalLeaderboardPersistence(meta, NullLoggerFactory.Instance, NullLogger<GlobalLeaderboardPersistence>.Instance, source, Options.Create(new FeatureOptions()));
        var builder = new OfflineSubjectArtifactBuilder(source, observed, global, Options.Create(new JsonOptions()), new PublicReadGateService(observed, NullLogger<PublicReadGateService>.Instance));
        var result = builder.Build(new(1, id), CancellationToken.None);
        Assert.Equal(OfflineSubjectArtifactBuilder.PointerMoved, result.Status);
        Assert.Empty(result.Artifacts);
        Assert.Equal(0L, await Count(source, "SELECT COUNT(*) FROM band_team_configurations"));
        Assert.Throws<PublicationFreezeBlockedException>(() => global.GetBandConfigurations("Band_Duets", team, requirePublicationUnfrozen: true));
        Assert.Equal(0L, await Count(source, "SELECT COUNT(*) FROM band_team_configurations"));
        Assert.Single(global.GetBandConfigurations("Band_Duets", team));
        Assert.Equal(1L, await Count(source, "SELECT COUNT(*) FROM band_team_configurations"));
    }

    [Fact]
    public async Task Queue_deduplicates_direct_sql_and_hooks_only_enqueue_transitions()
    {
        await using var source = SharedPostgresContainer.CreateDatabase();
        var meta = new MetaDatabase(source, NullLogger<MetaDatabase>.Instance);
        Assert.True(meta.RegisterUser("device", Id.ToUpperInvariant()));
        Assert.False(meta.RegisterUser("device", Id));
        await using (var conn = await source.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            await using var direct = new NpgsqlCommand(OfflineSubjectSql.EnqueueSql, conn, tx);
            direct.Parameters.AddWithValue("priority", (short)0);
            direct.Parameters.AddWithValue("kinds", new short[] { 0, 0, 1 });
            direct.Parameters.AddWithValue("ids", new[] { Id, Id.ToUpperInvariant(), Band });
            await direct.ExecuteNonQueryAsync(); await tx.CommitAsync();
        }
        Assert.Equal(2L, await Count(source, "SELECT COUNT(*) FROM sync_offline_subject_queue"));
        await Execute(source, "DELETE FROM sync_offline_subject_queue");
        await Execute(source, $"INSERT INTO backfill_status(account_id,status,total_songs_to_check) VALUES('{Id}','pending',0)");
        meta.CompleteBackfill(Id, true);
        Assert.Equal(1L, await Count(source, "SELECT COUNT(*) FROM sync_offline_subject_queue"));
        await Execute(source, "DELETE FROM sync_offline_subject_queue");
        meta.CompleteBackfill(Id);
        Assert.Equal(0L, await Count(source, "SELECT COUNT(*) FROM sync_offline_subject_queue"));
        Assert.Equal(1L, await Count(source, "SELECT COUNT(*) FROM backfill_status WHERE rankings_pending AND completed_at IS NOT NULL"));
        Assert.True(meta.UnregisterUser("device", Id));
        Assert.Equal(0L, await Count(source, "SELECT COUNT(*) FROM sync_offline_subject_queue WHERE subject_kind=0"));
    }

    [Fact]
    public async Task Cleanup_is_stateless_and_bumps_watermark_only_for_ready_deletions()
    {
        await using var source = SharedPostgresContainer.CreateDatabase();
        var meta = new MetaDatabase(source, NullLogger<MetaDatabase>.Instance);
        meta.RegisterUser("device", Id);
        await Execute(source, $"INSERT INTO sync_offline_subject(subject_kind,subject_id,epoch,revision,publication_id,status,manifest_json,updated_at) VALUES(0,'{Id}',1,4,42,'ready','{{\"v\":1,\"baseRevision\":4,\"shards\":[],\"removed\":[]}}',now())");
        Assert.True(meta.UnregisterUser("device", Id));
        Assert.Equal(1L, await Count(source, "SELECT revision FROM sync_offline_watermark WHERE key='offline-subjects'"));
        var key = new OfflineSubjectKey(0, Id);
        var read = (await new OfflineSubjectReadStore(source).ReadAsync([key], CancellationToken.None))[key.WireKey];
        Assert.True(OfflineSubjectManifestPolicy.Build(read, FSTService.Sync.SyncCursor.Empty).Purge);
        Assert.Equal(1L, await Count(source, "SELECT revision FROM sync_offline_watermark WHERE key='offline-subjects'"));
    }

    [Fact]
    public async Task Band_activity_hooks_enqueue_new_band_and_members_only_and_band_completion_is_transition_gated()
    {
        await using var source = SharedPostgresContainer.CreateDatabase();
        var meta = new MetaDatabase(source, NullLogger<MetaDatabase>.Instance);
        var second = "abcdefabcdefabcdefabcdefabcdefab";
        var team = $"{Id}:{second}";
        var band = BandIdentity.CreateBandId("Band_Duets", team);
        await Execute(source, $"INSERT INTO band_search_team_projection(band_type,team_key,band_id,appearance_count,member_account_ids,updated_at) VALUES('Band_Duets','{team}','{band}',1,ARRAY['{Id}','{second}'],now())");
        await Execute(source, $"INSERT INTO band_search_member_projection(account_id,band_type,team_key,band_id,appearance_count,team_appearance_count,updated_at) VALUES('{Id}','Band_Duets','{team}','{band}',1,1,now())");
        Assert.True(meta.RegisterSelectedBandActivity("Band_Duets", team).Registered);
        Assert.Equal(3L, await Count(source, "SELECT COUNT(*) FROM sync_offline_subject_queue"));
        await Execute(source, "DELETE FROM sync_offline_subject_queue");
        meta.RegisterSelectedBandActivity("Band_Duets", team);
        meta.RegisterKnownBandsForAccountActivities([Id]);
        meta.RegisterDiscoveredBandActivity("Band_Duets", team, [Id, second]);
        Assert.Equal(0L, await Count(source, "SELECT COUNT(*) FROM sync_offline_subject_queue"));
        meta.CompleteRegisteredBandProcessing("web-band-tracker", "Band_Duets", team, 2, 1);
        Assert.Equal(1L, await Count(source, "SELECT COUNT(*) FROM sync_offline_subject_queue WHERE subject_kind=1"));
        await Execute(source, "DELETE FROM sync_offline_subject_queue");
        meta.CompleteRegisteredBandProcessing("web-band-tracker", "Band_Duets", team, 3, 2);
        Assert.Equal(0L, await Count(source, "SELECT COUNT(*) FROM sync_offline_subject_queue"));
        Assert.Equal(1L, await Count(source, "SELECT COUNT(*) FROM registered_band_processing_status WHERE lookups_checked=3 AND entries_found=2 AND completed_at IS NOT NULL AND error_message IS NULL"));
    }

    [Fact]
    public async Task Exact_registration_predicates_use_existing_indexes()
    {
        await using var source = SharedPostgresContainer.CreateDatabase();
        await using var conn = await source.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var setup = new NpgsqlCommand("SET LOCAL enable_seqscan=off", conn, tx)) await setup.ExecuteNonQueryAsync();
        foreach (var (sql, index) in new[] { ("SELECT 1 FROM registered_users u WHERE u.account_id='a'", "ix_reg_account"), ("SELECT 1 FROM registered_bands b WHERE b.band_id='b'", "ix_registered_bands_band_id") })
        {
            await using var cmd = new NpgsqlCommand("EXPLAIN " + sql, conn, tx);
            await using var reader = await cmd.ExecuteReaderAsync();
            var plan = new List<string>();
            while (await reader.ReadAsync()) plan.Add(reader.GetString(0));
            Assert.Contains(plan, p => p.Contains(index, StringComparison.Ordinal));
        }
        await tx.CommitAsync();
    }

    [Theory]
    [InlineData("rollover")]
    [InlineData("freeze")]
    [InlineData("release")]
    public async Task Mid_commit_publication_or_freeze_changes_roll_back_mixed_subject_artifacts(string mutation)
    {
        await using var source = SharedPostgresContainer.CreateDatabase();
        using var temp = new TemporaryDirectory();
        var (meta, worker, store) = Worker(source, temp.Path);
        var at = await Publication(source, 42);
        meta.RegisterUser("device", Id);
        var item = await Claim(source, Id);
        var first = await store.WriteRawFstcAsync("""{"old":true}"""u8.ToArray(), CancellationToken.None);
        await InsertSubject(source, Id, 42, first.Sha256);
        var second = await store.WriteRawFstcAsync("""{"new":true}"""u8.ToArray(), CancellationToken.None);
        var shards = new List<OfflineSubjectShard> { new("p.scores", second.Sha256, second.WireBytes, second.RawBytes, 1, 0) };
        var hook = false;
        var result = await worker.CommitAsync(item, 42, at, shards, CancellationToken.None, async ct =>
        {
            hook = true;
            if (mutation == "rollover") { await EnsurePublication(source, 43, ct); await Execute(source, "UPDATE scrape_publication_state SET current_publication_id=43,published_scrape_id=43,updated_at=clock_timestamp() WHERE id"); }
            else if (mutation == "freeze") await Execute(source, "UPDATE scrape_publication_state SET public_reads_frozen=TRUE,updated_at=clock_timestamp() WHERE id");
            else await Execute(source, "UPDATE scrape_publication_state SET public_reads_frozen=TRUE,updated_at=clock_timestamp() WHERE id; UPDATE scrape_publication_state SET public_reads_frozen=FALSE,updated_at=clock_timestamp() WHERE id");
        });
        Assert.True(hook); Assert.False(result);
        Assert.Equal(first.Sha256, await Scalar(source, "SELECT manifest_json->'shards'->0->>'sha256' FROM sync_offline_subject"));
        Assert.Equal(0L, await Count(source, "SELECT revision FROM sync_offline_watermark WHERE key='offline-subjects'"));
        Assert.Equal(1L, await Count(source, "SELECT COUNT(*) FROM sync_offline_subject_queue"));
        Assert.Equal(0L, await Count(source, $"SELECT COUNT(*) FROM sync_offline_blob WHERE sha256='{second.Sha256}'"));
    }

    [Fact]
    public async Task Unregister_wins_against_inflight_commit_and_queue_is_empty()
    {
        await using var source = SharedPostgresContainer.CreateDatabase();
        using var temp = new TemporaryDirectory();
        var (meta, worker, store) = Worker(source, temp.Path);
        var at = await Publication(source, 42);
        meta.RegisterUser("device", Id);
        var item = await Claim(source, Id);
        var blob = await store.WriteRawFstcAsync("{}"u8.ToArray(), CancellationToken.None);
        Task<bool>? unregister = null;
        var result = await worker.CommitAsync(item, 42, at, [new("p.scores", blob.Sha256, blob.WireBytes, blob.RawBytes, 1, 0)], CancellationToken.None,
            _ =>
            {
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                unregister = Task.Run(() => { started.SetResult(); return meta.UnregisterUser("device", Id); });
                return started.Task.WaitAsync(TimeSpan.FromSeconds(15));
            });
        Assert.True(result);
        Assert.True(await unregister!.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(0L, await Count(source, "SELECT COUNT(*) FROM sync_offline_subject"));
        Assert.Equal(0L, await Count(source, "SELECT COUNT(*) FROM sync_offline_subject_queue"));
    }

    [Fact]
    public async Task Stale_worker_cannot_overwrite_replacement_commit_or_rewrite_already_unreferenced_blobs()
    {
        await using var source = SharedPostgresContainer.CreateDatabase();
        using var temp = new TemporaryDirectory();
        var (meta, worker, store) = Worker(source, temp.Path);
        var at = await Publication(source, 42);
        meta.RegisterUser("device", Id);
        var claimed = await Claim(source, Id);
        var staleBlob = await store.WriteRawFstcAsync("""{"version":"stale"}"""u8.ToArray(), CancellationToken.None);
        var freshBlob = await store.WriteRawFstcAsync("""{"version":"fresh"}"""u8.ToArray(), CancellationToken.None);

        // Replacement worker commits first and consumes the claimed queue entry.
        Assert.True(await worker.CommitAsync(claimed, 42, at, [new("p.scores", freshBlob.Sha256, freshBlob.WireBytes, freshBlob.RawBytes, 1, 0)], CancellationToken.None));
        var revisionAfterFresh = await Count(source, "SELECT revision FROM sync_offline_watermark WHERE key='offline-subjects'");

        // Stale worker attempting to commit the same claimed queue entry must roll back without overwriting.
        var leaseLost = false;
        Assert.False(await worker.CommitAsync(claimed, 42, at, [new("p.scores", staleBlob.Sha256, staleBlob.WireBytes, staleBlob.RawBytes, 1, 0)], CancellationToken.None,
            leaseBackendPid: -1, onLeaseLost: () => leaseLost = true));
        Assert.True(leaseLost);
        Assert.False(await worker.CommitAsync(claimed, 42, at, [new("p.scores", staleBlob.Sha256, staleBlob.WireBytes, staleBlob.RawBytes, 1, 0)], CancellationToken.None));
        Assert.Equal(freshBlob.Sha256, await Scalar(source, "SELECT manifest_json->'shards'->0->>'sha256' FROM sync_offline_subject"));
        Assert.Equal(revisionAfterFresh, await Count(source, "SELECT revision FROM sync_offline_watermark WHERE key='offline-subjects'"));

        // Pre-existing unreferenced blob timestamp must not be rewritten by later subject commits.
        var oldMark = DateTimeOffset.UtcNow.AddHours(-2);
        await Execute(source, $"""
            INSERT INTO sync_offline_blob(sha256,domain,shard_key,dir_epoch,cols_sha256,wire_bytes,raw_bytes,rows,unreferenced_since)
            VALUES('{staleBlob.Sha256}','offline-subjects','p.scores',1,'{staleBlob.Sha256}',10,10,1,'{oldMark:O}')
            ON CONFLICT(sha256) DO UPDATE SET unreferenced_since='{oldMark:O}'
            """);
        var newerBlob = await store.WriteRawFstcAsync("""{"version":"newer"}"""u8.ToArray(), CancellationToken.None);
        await Enqueue(source, Id);
        var nextClaim = await Claim(source, Id);
        Assert.True(await worker.CommitAsync(nextClaim, 42, at, [new("p.scores", newerBlob.Sha256, newerBlob.WireBytes, newerBlob.RawBytes, 1, 0)], CancellationToken.None));
        Assert.Equal(1L, await Count(source, $"SELECT COUNT(*) FROM sync_offline_blob WHERE sha256='{staleBlob.Sha256}' AND unreferenced_since < now() - interval '1 hour'"));
        Assert.Equal(1L, await Count(source, $"SELECT COUNT(*) FROM sync_offline_blob WHERE sha256='{freshBlob.Sha256}' AND unreferenced_since IS NOT NULL"));
    }

    [Fact]
    public async Task Global_commit_excludes_subject_blobs_and_gc_keeps_live_subject_references_for_full_grace()
    {
        await using var source = SharedPostgresContainer.CreateDatabase();
        using var temp = new TemporaryDirectory();
        var repo = new OfflineSyncRepository(source);
        var store = new FileOfflineShardBlobStore(temp.Path, source.ConnectionString, NullLogger<FileOfflineShardBlobStore>.Instance, OfflineShardBlobStoreMode.Writer);
        var at = await Publication(source, 42);
        var live = await store.WriteRawFstcAsync("""{"live":true}"""u8.ToArray(), CancellationToken.None);
        var stale = await store.WriteRawFstcAsync("""{"stale":true}"""u8.ToArray(), CancellationToken.None);
        await InsertSubject(source, Id, 42, live.Sha256);
        await Blob(source, live.Sha256, "offline-subjects");
        await Blob(source, stale.Sha256, "offline-subjects");
        await Blob(source, new string('e', 64), "offline-meta");
        var plan = await repo.ReadPlanAsync(CancellationToken.None);
        Assert.True(await repo.CommitAsync(plan.Epoch, plan.DirEpoch, plan.FormatVersion, plan.Epoch, plan.DirEpoch, false, plan.Watermarks, [], 42, "finger", false, null, 0,
            [], store, at, _ => true, 1, CancellationToken.None));
        Assert.Equal("null", await Scalar(source, $"SELECT COALESCE(to_char(unreferenced_since,'YYYY'),'null') FROM sync_offline_blob WHERE sha256='{live.Sha256}'"));
        Assert.Equal("null", await Scalar(source, $"SELECT COALESCE(to_char(unreferenced_since,'YYYY'),'null') FROM sync_offline_blob WHERE sha256='{stale.Sha256}'"));
        Assert.Equal(1L, await Count(source, $"SELECT COUNT(*) FROM sync_offline_blob WHERE sha256='{new string('e', 64)}' AND unreferenced_since IS NOT NULL"));
        var refs = await new OfflineSubjectBlobReferences(source).GetReferencedSha256sAsync(CancellationToken.None);
        Assert.Contains(live.Sha256, refs); Assert.DoesNotContain(stale.Sha256, refs);
        await repo.SweepAsync(refs, [], TimeSpan.FromHours(24), CancellationToken.None);
        await Execute(source, $"UPDATE sync_offline_blob SET unreferenced_since=now()-interval '25 hours' WHERE sha256='{stale.Sha256}'");
        await Execute(source, $"UPDATE sync_offline_blob SET unreferenced_since=now()-interval '25 hours' WHERE sha256='{live.Sha256}'");
        await repo.SweepAsync(refs, [], TimeSpan.FromHours(24), CancellationToken.None);
        var expired = await repo.ExpiredAsync(refs, TimeSpan.FromHours(24), CancellationToken.None);
        Assert.Contains(stale.Sha256, expired); Assert.DoesNotContain(live.Sha256, expired);
        Assert.Equal(1L, await Count(source, $"SELECT COUNT(*) FROM sync_offline_blob WHERE sha256='{live.Sha256}' AND unreferenced_since IS NULL"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dedicated_gc_sweeps_subject_blobs_with_global_domains_disabled_or_enabled(bool enabled)
    {
        await using var source = SharedPostgresContainer.CreateDatabase();
        using var temp = new TemporaryDirectory();
        var repo = new OfflineSyncRepository(source);
        var store = new FileOfflineShardBlobStore(temp.Path, SharedPostgresContainer.OriginalConnectionStringFor(source),
            NullLogger<FileOfflineShardBlobStore>.Instance, OfflineShardBlobStoreMode.Writer);
        var live = await store.WriteRawFstcAsync("""{"live":true}"""u8.ToArray(), CancellationToken.None);
        var stale = await store.WriteRawFstcAsync("""{"stale":true}"""u8.ToArray(), CancellationToken.None);
        await InsertSubject(source, Id, 42, live.Sha256);
        await Blob(source, live.Sha256, "offline-subjects");
        await Blob(source, stale.Sha256, "offline-subjects");
        await Execute(source, $"UPDATE sync_offline_blob SET unreferenced_since=now()-interval '25 hours' WHERE sha256 IN ('{live.Sha256}','{stale.Sha256}')");
        var tempPath = Path.Combine(store.Root, ".abandoned.tmp");
        await File.WriteAllTextAsync(tempPath, "abandoned");
        File.SetLastWriteTimeUtc(tempPath, DateTime.UtcNow.AddHours(-2));
        var gc = new OfflineBlobGcWorker(repo, store, [new OfflineSubjectBlobReferences(source)], new(),
            Options.Create(new OfflineSyncOptions { Enabled = enabled }), NullLogger<OfflineBlobGcWorker>.Instance);
        await gc.SweepAsync(CancellationToken.None);
        Assert.True(store.TryVerifyExists(live.Sha256));
        Assert.False(store.TryVerifyExists(stale.Sha256));
        Assert.False(File.Exists(tempPath));
        Assert.Equal(1L, await Count(source, $"SELECT COUNT(*) FROM sync_offline_blob WHERE sha256='{live.Sha256}' AND unreferenced_since IS NULL"));
        Assert.Equal(0L, await Count(source, $"SELECT COUNT(*) FROM sync_offline_blob WHERE sha256='{stale.Sha256}'"));
    }

    [Fact]
    public async Task Backed_off_queue_pairs_do_not_block_later_subjects_and_expire()
    {
        await using var source = SharedPostgresContainer.CreateDatabase();
        using var temp = new TemporaryDirectory();
        var (meta, _, _) = Worker(source, temp.Path);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var mock = Substitute.For<IMetaDatabase>();
        mock.GetPublicationPointerState().Returns(new PublicationPointerState(42, null, null, null, null));
        mock.GetPublicReadFreezeState().Returns(PublicReadFreezeState.NotFrozen);
        mock.IsAccountRegistered(Id).Returns(_ => throw new InvalidOperationException("forced"));
        var global = new GlobalLeaderboardPersistence(mock, NullLoggerFactory.Instance, NullLogger<GlobalLeaderboardPersistence>.Instance, source, Options.Create(new FeatureOptions()));
        var builder = new OfflineSubjectArtifactBuilder(source, mock, global, Options.Create(new JsonOptions()), new PublicReadGateService(mock, NullLogger<PublicReadGateService>.Instance));
        var worker = new OfflineSubjectSyncWorker(source, builder, Substitute.For<IOfflineShardBlobStore>(), mock, new(), new(), Options.Create(new OfflineSubjectSyncOptions { BatchSize = 1 }), NullLogger<OfflineSubjectSyncWorker>.Instance, clock);
        meta.RegisterUser("device", Id);
        var later = new string('a', 32);
        meta.RegisterUser("other", later);
        await using var conn = await source.OpenConnectionAsync();
        var first = (await worker.ClaimAsync(conn, CancellationToken.None)).Single();
        Assert.Equal(Id, first.Key.Id);
        Assert.False(await worker.ProcessAsync(first, CancellationToken.None));
        Assert.Equal(later, (await worker.ClaimAsync(conn, CancellationToken.None)).Single().Key.Id);
        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(Id, (await worker.ClaimAsync(conn, CancellationToken.None)).Single().Key.Id);
    }

    [Fact]
    public async Task Lease_covers_writes_commit_verification_and_noop_publication_bump()
    {
        await using var source = SharedPostgresContainer.CreateDatabase();
        using var temp = new TemporaryDirectory();
        var meta = new MetaDatabase(source, NullLogger<MetaDatabase>.Instance);
        await Publication(source, 42);
        meta.RegisterUser("device", Id);
        var bytes = """{"accountId":"0123456789abcdef0123456789abcdef","displayName":"name","scores":[]}"""u8.ToArray();
        using (meta.AcquirePublicationCacheBuildLease(42, true))
            meta.BulkSetCachedResponses([($"player:{Id}:::", bytes, "etag")], 42);
        var store = Substitute.For<IOfflineShardBlobStore>();
        var events = new List<string>();
        var lease = Substitute.For<IAsyncDisposable>();
        lease.DisposeAsync().Returns(_ => { events.Add("dispose"); return ValueTask.CompletedTask; });
        store.AcquireSharedWriteLeaseAsync(Arg.Any<CancellationToken>()).Returns(_ => { events.Add("lease"); return Task.FromResult(lease); });
        store.WriteRawFstcAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            events.Add("write");
            var data = call.Arg<ReadOnlyMemory<byte>>();
            var sha = OfflineShardWriter.Hash(data.Span);
            return Task.FromResult(new OfflineBlobRef(sha, data.Length, data.Length));
        });
        store.TryVerifyExists(Arg.Any<string>()).Returns(_ => { events.Add("verify"); return true; });
        store.MarkReferencedAsync(Arg.Any<NpgsqlConnection>(), Arg.Any<NpgsqlTransaction>(), Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            Assert.NotNull(call.Arg<NpgsqlConnection>()); Assert.NotNull(call.Arg<NpgsqlTransaction>());
            events.Add("mark"); return Task.CompletedTask;
        });
        var global = new GlobalLeaderboardPersistence(meta, NullLoggerFactory.Instance, NullLogger<GlobalLeaderboardPersistence>.Instance, source, Options.Create(new FeatureOptions()));
        var builder = new OfflineSubjectArtifactBuilder(source, meta, global, Options.Create(new JsonOptions()), new PublicReadGateService(meta, NullLogger<PublicReadGateService>.Instance));
        var worker = new OfflineSubjectSyncWorker(source, builder, store, meta, new(), new(), Options.Create(new OfflineSubjectSyncOptions()), NullLogger<OfflineSubjectSyncWorker>.Instance);
        var item = await Claim(source, Id);
        Assert.True(await worker.ProcessAsync(item, CancellationToken.None, _ =>
        {
            Assert.Contains("verify", events); Assert.Contains("mark", events); Assert.DoesNotContain("dispose", events);
            events.Add("commit"); return Task.CompletedTask;
        }));
        Assert.Equal("lease", events[0]); Assert.Equal("dispose", events[^1]);
        Assert.True(events.IndexOf("write") < events.IndexOf("verify"));
        Assert.True(events.IndexOf("verify") < events.IndexOf("mark"));
        Assert.True(events.IndexOf("mark") < events.IndexOf("commit"));
        var revision = await Count(source, "SELECT revision FROM sync_offline_watermark WHERE key='offline-subjects'");
        await Enqueue(source, Id);
        var queue = await Claim(source, Id);
        Assert.True(await worker.ProcessAsync(queue, CancellationToken.None));
        Assert.Equal(revision, await Count(source, "SELECT revision FROM sync_offline_watermark WHERE key='offline-subjects'"));
        await Publication(source, 43);
        await Enqueue(source, Id);
        var changed = await Claim(source, Id);
        var prior = await Count(source, "SELECT revision FROM sync_offline_watermark WHERE key='offline-subjects'");
        var priorManifest = JsonSerializer.Deserialize<OfflineSubjectManifest>(await Scalar(source, "SELECT manifest_json::text FROM sync_offline_subject"), OfflineSubjectReadStore.JsonOptions)!;
        var result = await worker.CommitAsync(changed, 43, await PublicationTimestamp(source), priorManifest.Shards.ToList(), CancellationToken.None);
        Assert.True(result);
        Assert.True(await Count(source, "SELECT revision FROM sync_offline_watermark WHERE key='offline-subjects'") > prior);
        var newManifest = JsonSerializer.Deserialize<OfflineSubjectManifest>(await Scalar(source, "SELECT manifest_json::text FROM sync_offline_subject"), OfflineSubjectReadStore.JsonOptions)!;
        Assert.Equal(priorManifest.Shards.Select(x => x.Sha256), newManifest.Shards.Select(x => x.Sha256));
        Assert.Equal(priorManifest.Shards.Select(x => x.Rev), newManifest.Shards.Select(x => x.Rev));
    }

    [Theory]
    [InlineData(PostgresErrorCodes.DeadlockDetected)]
    [InlineData(PostgresErrorCodes.SerializationFailure)]
    public async Task Commit_retries_deadlock_and_serialization_without_publishing_first_attempt(string sqlState)
    {
        await using var source = SharedPostgresContainer.CreateDatabase();
        using var temp = new TemporaryDirectory();
        var (meta, worker, store) = Worker(source, temp.Path);
        var at = await Publication(source, 42);
        meta.RegisterUser("device", Id);
        var item = await Claim(source, Id);
        var blob = await store.WriteRawFstcAsync("{}"u8.ToArray(), CancellationToken.None);
        var attempts = 0;
        var result = await worker.CommitAsync(item, 42, at, [new("p.scores", blob.Sha256, blob.WireBytes, blob.RawBytes, 1, 0)], CancellationToken.None, _ =>
        {
            if (++attempts == 1) throw new PostgresException("forced", "ERROR", "ERROR", sqlState);
            return Task.CompletedTask;
        });
        Assert.True(result); Assert.Equal(2, attempts);
        Assert.Equal(1L, await Count(source, "SELECT COUNT(*) FROM sync_offline_subject"));
        Assert.Equal(1L, await Count(source, "SELECT revision FROM sync_offline_watermark WHERE key='offline-subjects'"));
        Assert.Equal(0L, await Count(source, "SELECT COUNT(*) FROM sync_offline_subject_queue"));
    }

    [Fact]
    public async Task Reconciler_skips_both_deferral_steps_and_refreshes_ready_same_publication()
    {
        await using var source = SharedPostgresContainer.CreateDatabase();
        var meta = new MetaDatabase(source, NullLogger<MetaDatabase>.Instance);
        var tracker = new OfflineSubjectDeferralTracker();
        var reconciler = new OfflineSubjectReconciler(source, meta, tracker, new(), Options.Create(new OfflineSubjectSyncOptions()), NullLogger<OfflineSubjectReconciler>.Instance);
        var existing = new string('a', 32);
        meta.RegisterUser("device", Id);
        meta.RegisterUser("other", existing);
        await Execute(source, "DELETE FROM sync_offline_subject_queue");
        await InsertSubject(source, existing, 41, new string('b', 64));
        tracker.Defer(new(0, Id), 42); tracker.Defer(new(0, existing), 42);
        await reconciler.ReconcileAsync(42, false, CancellationToken.None);
        Assert.Equal(0L, await Count(source, "SELECT COUNT(*) FROM sync_offline_subject_queue"));
        tracker.Advance(43);
        await reconciler.ReconcileAsync(43, false, CancellationToken.None);
        Assert.Equal(1L, await Count(source, $"SELECT COUNT(*) FROM sync_offline_subject_queue WHERE subject_id='{Id}' AND priority=0"));
        Assert.Equal(1L, await Count(source, $"SELECT COUNT(*) FROM sync_offline_subject_queue WHERE subject_id='{existing}' AND priority=1"));
        await Execute(source, "DELETE FROM sync_offline_subject_queue");
        await Execute(source, "UPDATE sync_offline_subject SET publication_id=43");
        await reconciler.ReconcileAsync(43, false, CancellationToken.None);
        Assert.Equal(0L, await Count(source, $"SELECT COUNT(*) FROM sync_offline_subject_queue WHERE subject_id='{existing}'"));
        await reconciler.ReconcileAsync(43, true, CancellationToken.None);
        Assert.Equal(1L, await Count(source, $"SELECT COUNT(*) FROM sync_offline_subject_queue WHERE subject_id='{existing}' AND priority=1"));
    }

    private static async Task Enqueue(NpgsqlDataSource source, string id)
    {
        await using var conn = await source.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        OfflineSubjectSql.Enqueue(conn, tx, 0, [0], [id]);
        await tx.CommitAsync();
    }

    private static (MetaDatabase, OfflineSubjectSyncWorker, FileOfflineShardBlobStore) Worker(NpgsqlDataSource source, string path)
    {
        var meta = new MetaDatabase(source, NullLogger<MetaDatabase>.Instance);
        var global = new GlobalLeaderboardPersistence(meta, NullLoggerFactory.Instance, NullLogger<GlobalLeaderboardPersistence>.Instance, source, Options.Create(new FeatureOptions()));
        var store = new FileOfflineShardBlobStore(path, source.ConnectionString, NullLogger<FileOfflineShardBlobStore>.Instance, OfflineShardBlobStoreMode.Writer);
        var builder = new OfflineSubjectArtifactBuilder(source, meta, global, Options.Create(new JsonOptions()), new PublicReadGateService(meta, NullLogger<PublicReadGateService>.Instance));
        return (meta, new(source, builder, store, meta, new(), new(), Options.Create(new OfflineSubjectSyncOptions()), NullLogger<OfflineSubjectSyncWorker>.Instance), store);
    }
    private static async Task<OfflineSubjectQueueItem> Claim(NpgsqlDataSource source, string id)
    {
        await using var conn = await source.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT subject_kind,priority,enqueued_at FROM sync_offline_subject_queue WHERE subject_id=@id", conn);
        cmd.Parameters.AddWithValue("id", id);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new(new(reader.GetInt16(0), id), reader.GetInt16(1), reader.GetFieldValue<DateTimeOffset>(2));
    }
    internal static async Task<DateTimeOffset> Publication(NpgsqlDataSource source, long publication)
    {
        await EnsurePublication(source, publication, CancellationToken.None);
        await Execute(source, $"UPDATE scrape_publication_state SET current_publication_id={publication},published_scrape_id={publication},public_reads_frozen=FALSE,updated_at=clock_timestamp() WHERE id");
        return await PublicationTimestamp(source);
    }
    private static async Task<DateTimeOffset> PublicationTimestamp(NpgsqlDataSource source)
    {
        await using var conn = await source.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT updated_at FROM scrape_publication_state WHERE id", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return reader.GetFieldValue<DateTimeOffset>(0);
    }
    private static async Task EnsurePublication(NpgsqlDataSource source, long publication, CancellationToken ct)
    {
        await Execute(source, $"INSERT INTO scrape_log(id,started_at,status) VALUES({publication},now(),'completed') ON CONFLICT(id) DO NOTHING");
        await Execute(source, $"INSERT INTO publication_generations(publication_id,scrape_id,status) VALUES({publication},{publication},'current') ON CONFLICT(publication_id) DO UPDATE SET scrape_id=EXCLUDED.scrape_id,status='current'");
    }
    private static Task InsertSubject(NpgsqlDataSource source, string id, long publication, string sha) =>
        Execute(source, $"INSERT INTO sync_offline_subject(subject_kind,subject_id,epoch,revision,publication_id,status,manifest_json,updated_at) VALUES(0,'{id}',1,0,{publication},'ready','{{\"v\":1,\"baseRevision\":0,\"shards\":[{{\"key\":\"p.scores\",\"sha256\":\"{sha}\",\"wireBytes\":1,\"rawBytes\":1,\"rows\":1,\"rev\":0}}],\"removed\":[]}}',now())");
    private static Task Blob(NpgsqlDataSource source, string sha, string domain) =>
        Execute(source, $"INSERT INTO sync_offline_blob(sha256,domain,shard_key,cols_sha256,wire_bytes,raw_bytes,rows) VALUES('{sha}','{domain}','p.scores','{sha}',1,1,1)");
    private static async Task<string> Scalar(NpgsqlDataSource source, string sql)
    {
        await using var conn = await source.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return (string)(await cmd.ExecuteScalarAsync())!;
    }

    internal static async Task Execute(NpgsqlDataSource source, string sql)
    {
        await using var conn = await source.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }
    internal static async Task<long> Count(NpgsqlDataSource source, string sql)
    {
        await using var conn = await source.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }
    private static IEnumerable<Dictionary<string, string>> HeaderSets()
    {
        yield return new() { [SelectedProfileHeaders.SelectedProfileTypeHeader] = "player", [SelectedProfileHeaders.SelectedProfileIdHeader] = Id };
        yield return new() { [SelectedProfileHeaders.LegacySelectedPlayerHeader] = Id };
        var team = $"{Id}:abcdefabcdefabcdefabcdefabcdefab";
        yield return new() { [SelectedProfileHeaders.SelectedProfileTypeHeader] = "band", [SelectedProfileHeaders.SelectedBandIdHeader] = BandIdentity.CreateBandId("Band_Duets", team), [SelectedProfileHeaders.SelectedBandTypeHeader] = "Band_Duets", [SelectedProfileHeaders.SelectedBandTeamKeyHeader] = team };
    }
}

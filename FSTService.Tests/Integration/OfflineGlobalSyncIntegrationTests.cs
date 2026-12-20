using System.IO.Compression;
using System.Text.Json;
using FSTService.Persistence;
using FSTService.Scraping;
using FSTService.Sync.Offline;
using FSTService.Tests.Helpers;
using FSTService.Tests.Unit;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace FSTService.Tests.Integration;

public sealed class OfflineGlobalSyncIntegrationTests
{
    [Theory]
    [InlineData("freeze")]
    [InlineData("rollover")]
    [InlineData("release")]
    public async Task Publication_guard_rolls_back_mid_transaction_changes(string mutation)
    {
        await using var source=SharedPostgresContainer.CreateDatabase();
        using var temp=new TemporaryDirectory();
        var repo=new OfflineSyncRepository(source);
        var store=new FileOfflineShardBlobStore(temp.Path,source.ConnectionString,NullLogger<FileOfflineShardBlobStore>.Instance,OfflineShardBlobStoreMode.Writer);
        var initial=await SetPublication(source,42);
        var plan=await repo.ReadPlanAsync(CancellationToken.None);
        var blob=await store.WriteRawFstcAsync("{}"u8.ToArray(),CancellationToken.None);
        await using var lease=await store.AcquireSharedWriteLeaseAsync(CancellationToken.None);
        var changed=false;
        var committed=await repo.CommitAsync(plan.Epoch,plan.DirEpoch,plan.FormatVersion,plan.Epoch,plan.DirEpoch,false,plan.Watermarks,[(0,"directory-account",0)],42,"finger",true,DateTimeOffset.UtcNow,0,
            [("offline-meta","meta",new("meta",blob.Sha256,blob.WireBytes,blob.RawBytes,1),new string('b',64))],store,initial,_=>true,1,CancellationToken.None,async ct=>{
                changed=true;
                if(mutation=="freeze") await Execute(source,"UPDATE scrape_publication_state SET public_reads_frozen=TRUE,updated_at=clock_timestamp() WHERE id",ct);
                else if(mutation=="rollover") { await EnsurePublicationGeneration(source,43,ct); await Execute(source,"UPDATE scrape_publication_state SET current_publication_id=43,updated_at=clock_timestamp() WHERE id",ct); }
                else await Execute(source,"UPDATE scrape_publication_state SET public_reads_frozen=TRUE,updated_at=clock_timestamp() WHERE id; UPDATE scrape_publication_state SET public_reads_frozen=FALSE,updated_at=clock_timestamp() WHERE id",ct);
            });
        Assert.True(changed); Assert.False(committed);
        var after=await repo.ReadSnapshotAsync(CancellationToken.None);
        Assert.Null(after.State!.LastBuildPublicationId);
        Assert.Empty(after.Manifests);
        Assert.Equal(0,(await repo.ReadWatermarkAsync(CancellationToken.None)).Revision);
        Assert.Empty((await repo.ReadPlanAsync(CancellationToken.None)).Ordinals);
    }

    [Fact]
    public async Task Gc_waits_for_shared_blob_lease_and_mark_referenced_resets_grace()
    {
        await using var source=SharedPostgresContainer.CreateDatabase();
        using var temp=new TemporaryDirectory();
        var repo=new OfflineSyncRepository(source);
        var store=new FileOfflineShardBlobStore(temp.Path,source.ConnectionString,NullLogger<FileOfflineShardBlobStore>.Instance,OfflineShardBlobStoreMode.Writer);
        var blob=await store.WriteRawFstcAsync("{}"u8.ToArray(),CancellationToken.None);
        using var gcCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Task<IAsyncDisposable>? gc = null;
        try
        {
            await using(var shared=await store.AcquireSharedWriteLeaseAsync(CancellationToken.None))
            {
                gc=store.AcquireExclusiveGcLeaseAsync(gcCancellation.Token);
                Assert.False(gc.IsCompleted);
                await using var conn=await source.OpenConnectionAsync();
                await using(var tx=await conn.BeginTransactionAsync())
                {
                    await using(var cmd=new NpgsqlCommand("INSERT INTO sync_offline_blob(sha256,domain,shard_key,cols_sha256,wire_bytes,raw_bytes,rows,unreferenced_since) VALUES(@sha,'offline-meta','meta',@sha,@w,@r,1,now()-interval '2 days')",conn,tx))
                    {cmd.Parameters.AddWithValue("sha",blob.Sha256);cmd.Parameters.AddWithValue("w",blob.WireBytes);cmd.Parameters.AddWithValue("r",blob.RawBytes);await cmd.ExecuteNonQueryAsync();}
                    await store.MarkReferencedAsync(conn,tx,[blob.Sha256],CancellationToken.None);
                    await tx.CommitAsync();
                }
            }
            Assert.Empty(await repo.ExpiredAsync(new HashSet<string>(),TimeSpan.FromHours(24),CancellationToken.None));
            var exclusive=await gc.WaitAsync(TimeSpan.FromSeconds(15));
            await exclusive.DisposeAsync();
            gc = null;
        }
        finally
        {
            gcCancellation.Cancel();
            if (gc is not null)
            {
                try { await using var pendingLease = await gc.WaitAsync(TimeSpan.FromSeconds(15)); }
                catch (OperationCanceledException) { }
            }
        }
        var orphan=new OfflineBlobFile(new string('c',64),"",DateTimeOffset.UtcNow,1);
        await repo.SweepAsync(new HashSet<string>(),[orphan],TimeSpan.FromHours(24),CancellationToken.None);
        Assert.Empty(await repo.ExpiredAsync(new HashSet<string>(),TimeSpan.FromHours(24),CancellationToken.None));
        await Execute(source,"UPDATE sync_offline_blob SET unreferenced_since=now()-interval '25 hours' WHERE sha256='"+orphan.Sha256+"'",CancellationToken.None);
        Assert.Contains(orphan.Sha256,await repo.ExpiredAsync(new HashSet<string>(),TimeSpan.FromHours(24),CancellationToken.None));
    }

    [Fact]
    public async Task Ranking_reader_never_backfills_on_a_read_only_connection()
    {
        await using var source=SharedPostgresContainer.CreateDatabase();
        using var db=new InstrumentDatabase("Solo_Guitar",source,NullLogger<InstrumentDatabase>.Instance);
        db.UpsertEntries("song",[new(){AccountId="a",Score=100,Rank=1}]);
        db.ComputeSongStats();
        Assert.Equal(1,db.ComputeAccountRankings(1));
        await Execute(source,"DELETE FROM account_ranking_stats",CancellationToken.None);
        var settings=new NpgsqlConnectionStringBuilder(source.ConnectionString);
        settings.Options="-c default_transaction_read_only=on";
        await using var readOnly=NpgsqlDataSource.Create(settings.ConnectionString);
        using var reader=new InstrumentDatabase("Solo_Guitar",readOnly,NullLogger<InstrumentDatabase>.Instance);
        var result=reader.GetAccountRankings("adjusted",1,200,false);
        Assert.Equal(1,result.TotalCount);
        await using var conn=await source.OpenConnectionAsync();
        await using var cmd=new NpgsqlCommand("SELECT COUNT(*) FROM account_ranking_stats WHERE instrument='Solo_Guitar'",conn);
        Assert.Equal(0L,await cmd.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Profile_reader_excludes_non_directory_players_and_bands()
    {
        await using var source=SharedPostgresContainer.CreateDatabase();
        using var db=new InstrumentDatabase("Solo_Guitar",source,NullLogger<InstrumentDatabase>.Instance);
        db.UpsertEntries("song",[new(){AccountId="directory",Score=100,Rank=1},new(){AccountId="outside",Score=90,Rank=2}]);
        db.ComputeSongStats();
        Assert.Equal(2,db.ComputeAccountRankings(1));
        var meta=new MetaDatabase(source,NullLogger<MetaDatabase>.Instance);
        meta.ReplaceCompositeRankings([new(){AccountId="directory",CompositeRank=1},new(){AccountId="outside",CompositeRank=2}]);
        const string type="Band_Duets";
        var table=BandRankingStorageNames.QuoteIdentifier(BandRankingStorageNames.GetPublishedRankingTable(type));
        foreach(var (team,rank) in new[]{("directory:member",1),("outside:member",2)})
        {
            await using var conn=await source.OpenConnectionAsync();
            await using var cmd=new NpgsqlCommand($"""INSERT INTO {table}(band_type,ranking_scope,combo_id,team_key,team_members,songs_played,total_charted_songs,coverage,raw_skill_rating,adjusted_skill_rating,adjusted_skill_rank,weighted_rating,weighted_rank,fc_rate,fc_rate_rank,total_score,total_score_rank,avg_accuracy,full_combo_count,avg_stars,best_rank,avg_rank) VALUES(@type,'overall','',@team,@members,1,1,1,1,1,@rank,1,@rank,1,@rank,1,@rank,1,1,1,1,1)""",conn);
            cmd.Parameters.AddWithValue("type",type);cmd.Parameters.AddWithValue("team",team);cmd.Parameters.AddWithValue("members",team.Split(':'));cmd.Parameters.AddWithValue("rank",rank);
            await cmd.ExecuteNonQueryAsync();
        }
        var reader=new OfflineProfileSourceReader(source);
        var band=BandIdentity.CreateBandId(type,"directory:member");
        var rows=await reader.ReadAsync(new HashSet<string>{"directory"},new HashSet<string>{band},CancellationToken.None);
        Assert.Equal(3,rows.Count);
        Assert.All(rows,x=>Assert.True(x.Id=="directory"||x.Id==band));
        Assert.DoesNotContain(rows,x=>x.Id=="outside");
        Assert.DoesNotContain(rows,x=>x.Id==BandIdentity.CreateBandId(type,"outside:member"));
        var bands=await reader.ReadBandsAsync([band],CancellationToken.None);
        Assert.Single(bands); Assert.True(bands.ContainsKey(band));
    }

    [Fact]
    public async Task Builder_emits_all_scope_metric_shards_and_composite_metric_orders()
    {
        await using var source=SharedPostgresContainer.CreateDatabase();
        using var temp=new TemporaryDirectory();
        var at=await SetPublication(source,42);
        var repo=new OfflineSyncRepository(source);
        var store=new FileOfflineShardBlobStore(temp.Path,source.ConnectionString,NullLogger<FileOfflineShardBlobStore>.Instance,OfflineShardBlobStoreMode.Writer);
        using var sources=new OfflineSyncSourceFactory(source,NullLoggerFactory.Instance,Options.Create(new ScraperOptions()),Options.Create(new FeatureOptions()),Options.Create(new BandRankHistoryOptions()),Options.Create(new PublicationCommitOptions()));
        var meta=new MetaDatabase(source,NullLogger<MetaDatabase>.Instance);
        meta.ReplaceCompositeRankings([
            new(){AccountId="a",CompositeRank=1,CompositeRankWeighted=2,CompositeRankTotalScore=2,CompositeRankFcRate=2,CompositeRankMaxScore=2},
            new(){AccountId="b",CompositeRank=2,CompositeRankWeighted=1,CompositeRankTotalScore=1,CompositeRankFcRate=1,CompositeRankMaxScore=1}]);
        foreach(var metric in OfflineGlobalSyncBuilder.Metrics)
            Assert.Equal(metric=="adjusted"?"a":"b",meta.GetCompositeRankings(metric,1,200).Entries[0].AccountId);
        var builder=new OfflineGlobalSyncBuilder(sources,repo,store);
        Assert.True(await builder.BuildAsync(42,null,true,at,1,_=>true,CancellationToken.None));
        var manifest=(await repo.ReadSnapshotAsync(CancellationToken.None)).Manifests["offline-rankings"];
        Assert.Equal(16,manifest.Shards.Length);
        foreach(var shard in manifest.Shards)
        {
            Assert.True(store.TryOpenRead(shard.Sha256,out var stream,out _));
            using(stream)
            using(var gzip=new GZipStream(stream!,CompressionMode.Decompress))
            using(var doc=JsonDocument.Parse(gzip))
            {
            var cols=doc.RootElement.GetProperty("cols");
            var scopes=cols.GetProperty("code").EnumerateArray().Select(x=>x.GetString()!).Distinct().ToArray();
            var metrics=cols.GetProperty("metric").EnumerateArray().Select(x=>x.GetInt32()).ToArray();
            if(shard.Key=="solo:family")
            {
                Assert.Equal(4,scopes.Length);
                foreach(var scope in scopes) Assert.Equal(Enumerable.Range(0,5),cols.GetProperty("code").EnumerateArray().Select((x,i)=>(x,i)).Where(x=>x.x.GetString()==scope).Select(x=>metrics[x.i]));
            }
            else
            {
                Assert.Equal(shard.Key.StartsWith("band:",StringComparison.Ordinal)&&!shard.Key.StartsWith("band:combos:",StringComparison.Ordinal)?Enumerable.Range(0,4):Enumerable.Range(0,5),metrics);
            }
            }
        }
    }

    [Fact]
    public async Task Empty_directory_and_noop_maintenance_preserve_all_six_manifests_without_watermark_churn()
    {
        await using var source=SharedPostgresContainer.CreateDatabase();
        using var temp=new TemporaryDirectory();
        var at=await SetPublication(source,42);
        var repo=new OfflineSyncRepository(source);
        var store=new FileOfflineShardBlobStore(temp.Path,source.ConnectionString,NullLogger<FileOfflineShardBlobStore>.Instance,OfflineShardBlobStoreMode.Writer);
        using var sources=new OfflineSyncSourceFactory(source,NullLoggerFactory.Instance,Options.Create(new ScraperOptions()),Options.Create(new FeatureOptions()),Options.Create(new BandRankHistoryOptions()),Options.Create(new PublicationCommitOptions()));
        var builder=new OfflineGlobalSyncBuilder(sources,repo,store);
        Assert.True(await builder.BuildAsync(42,null,true,at,1,_=>true,CancellationToken.None));
        var afterFirst=await repo.ReadSnapshotAsync(CancellationToken.None);
        Assert.Equal(6,afterFirst.Manifests.Count);
        Assert.Contains(afterFirst.Manifests["offline-dir"].Shards,s=>s.Key=="acct:0");
        Assert.Contains(afterFirst.Manifests["offline-dir"].Shards,s=>s.Key=="band:0");
        var firstWatermark=await repo.ReadWatermarkAsync(CancellationToken.None);
        Assert.True(await builder.BuildAsync(42,null,false,at,1,_=>true,CancellationToken.None));
        Assert.Equal(firstWatermark,await repo.ReadWatermarkAsync(CancellationToken.None));
    }

    private static async Task<DateTimeOffset> SetPublication(NpgsqlDataSource source,long publication)
    {
        await EnsurePublicationGeneration(source,publication,CancellationToken.None);
        await Execute(source,$"UPDATE scrape_publication_state SET current_publication_id={publication},public_reads_frozen=FALSE,updated_at=clock_timestamp() WHERE id",CancellationToken.None);
        await using var conn=await source.OpenConnectionAsync();
        await using var cmd=new NpgsqlCommand("SELECT updated_at FROM scrape_publication_state WHERE id",conn);
        await using var reader=await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return reader.GetFieldValue<DateTimeOffset>(0);
    }

    private static Task EnsurePublicationGeneration(NpgsqlDataSource source,long publication,CancellationToken ct) =>
        Execute(source,$"INSERT INTO publication_generations(publication_id,status) VALUES({publication},'current') ON CONFLICT(publication_id) DO UPDATE SET status='current'",ct);

    private static async Task Execute(NpgsqlDataSource source,string sql,CancellationToken ct)
    {
        await using var conn=await source.OpenConnectionAsync(ct);
        await using var cmd=new NpgsqlCommand(sql,conn);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}

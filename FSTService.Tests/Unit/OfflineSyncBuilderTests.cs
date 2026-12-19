using FSTService.Persistence;
using FSTService.Sync.Offline;
using FSTService.Sync.Offline.Format;

namespace FSTService.Tests.Unit;

public sealed class OfflineSyncBuilderTests
{
    [Fact]
    public void Every_ranking_shard_has_all_supported_scope_metrics()
    {
        var scopes=OfflineGlobalSyncBuilder.RankingMetricScopes();
        Assert.Equal(16,scopes.Count);
        for(var i=0;i<9;i++) Assert.Equal(new[]{"adjusted","weighted","totalscore","fcrate","maxscore"},scopes[$"solo:inst:{i}"]);
        Assert.Equal(OfflineGlobalSyncBuilder.Metrics,scopes["solo:composite"]);
        Assert.Equal(OfflineGlobalSyncBuilder.Metrics,scopes["solo:family"]);
        for(var i=0;i<3;i++) Assert.Equal(new[]{"adjusted","weighted","totalscore","fcrate"},scopes[$"band:{i}"]);
        for(var i=0;i<2;i++) Assert.Equal(OfflineGlobalSyncBuilder.Metrics,scopes[$"band:combos:{i}"]);
        Assert.Equal(5,scopes["solo:composite"].Distinct().Count());
    }

    [Fact]
    public void Read_only_ranking_count_executes_only_a_select()
    {
        var sql=InstrumentDatabase.RankedAccountCountReadSql;
        Assert.Equal("SELECT COUNT(*) FROM account_rankings WHERE instrument = @instrument",sql);
        Assert.DoesNotContain("INSERT",sql,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("UPDATE",sql,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DELETE",sql,StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Publication_guard_locks_and_reads_pointer_freeze_and_timestamp()
    {
        var sql=OfflineSyncRepository.PublicationGuardSql;
        Assert.Contains("current_publication_id,public_reads_frozen,updated_at",sql);
        Assert.Contains("scrape_publication_state WHERE id=TRUE FOR SHARE",sql);
    }

    [Fact]
    public void Directory_profile_filter_never_accepts_other_players_or_bands()
    {
        var accounts=new HashSet<string>{"directory-account"};
        var bands=new HashSet<string>{"directory-band"};
        Assert.True(OfflineProfileSourceReader.IsDirectorySubject(0,"directory-account",accounts,bands));
        Assert.True(OfflineProfileSourceReader.IsDirectorySubject(1,"directory-band",accounts,bands));
        Assert.False(OfflineProfileSourceReader.IsDirectorySubject(0,"outside-account",accounts,bands));
        Assert.False(OfflineProfileSourceReader.IsDirectorySubject(1,"outside-band",accounts,bands));
        Assert.False(OfflineProfileSourceReader.IsDirectorySubject(0,"directory-band",accounts,bands));
        Assert.False(OfflineProfileSourceReader.IsDirectorySubject(1,"directory-account",accounts,bands));
    }

    [Theory]
    [InlineData("FullWorker",false,true,true,true)]
    [InlineData("ApiOnly",false,false,true,false)]
    [InlineData("FrontendOnly",false,false,true,false)]
    [InlineData("RegistrationSyncWorker",false,false,false,false)]
    [InlineData("FullWorker",true,false,true,false)]
    [InlineData("RegistrationSyncWorker",true,false,true,false)]
    public void Offline_role_isolation_keeps_nonwriters_readonly(string modeName,bool rollout,bool write,bool refresh,bool worker)
    {
        var mode=Enum.Parse<HostedWorkerMode>(modeName);
        Assert.Equal(write,OfflineSyncRole.CanWrite(mode,rollout));
        Assert.Equal(refresh,OfflineSyncRole.RunsRefresher(mode,rollout,true));
        Assert.Equal(worker,OfflineSyncRole.RunsWorker(mode,rollout,true));
        Assert.False(OfflineSyncRole.RunsRefresher(mode,rollout,false));
        Assert.False(OfflineSyncRole.RunsWorker(mode,rollout,false));
    }

    [Fact]
    public void Directory_profile_rebuild_without_compaction_retains_dormant_band_ordinals()
    {
        var dormantBand=OfflineBandId.Canonical(BandIdentity.CreateBandId("Band_Duets","a1:a2"));
        var liveBand=OfflineBandId.Canonical(BandIdentity.CreateBandId("Band_Duets","a3:a4"));
        var prior=new Dictionary<(int Kind,string Id),int> {
            [(0,"a1")]=0,[(0,"a2")]=1,[(0,"a3")]=2,[(0,"a4")]=3,
            [(1,dormantBand)]=0,[(1,liveBand)]=1
        };
        var plan=OfflineGlobalSyncBuilder.PlanDirectoryOrdinals(
            OfflineGlobalSyncBuilder.FormatVersion,epoch:3,dirEpoch:2,watermarks:[3,1],
            priorOrdinals:prior,liveAccounts:new HashSet<string>{"a3","a4"},liveBands:new HashSet<string>{liveBand},
            profilesDue:true,compactionMinOrdinals:50_000);
        Assert.False(plan.Compact);
        Assert.Equal(2,plan.TargetDir);
        Assert.Equal(3,plan.TargetEpoch);
        Assert.Equal(0,plan.Ordinals[(1,dormantBand)]);
        Assert.Equal(1,plan.Ordinals[(1,liveBand)]);
        var bandInfo=new Dictionary<string,(string Type,string Team,string[] Members)>(StringComparer.Ordinal) {
            [dormantBand]=("Band_Duets","a1:a2",["a1","a2"]),
            [liveBand]=("Band_Duets","a3:a4",["a3","a4"])
        };
        var names=new Dictionary<string,string>(StringComparer.Ordinal) { ["a1"]="One",["a2"]="Two",["a3"]="Three",["a4"]="Four" };
        var encoded=OfflineGlobalSyncBuilder.EncodeDirectoryShards(42,plan.TargetDir,plan.Ordinals,names,bandInfo);
        var bandShard=Assert.Single(encoded,x=>x.Key=="band:0");
        using var doc=System.Text.Json.JsonDocument.Parse(bandShard.Raw);
        var ords=doc.RootElement.GetProperty("cols").GetProperty("ord").EnumerateArray().Select(x=>x.GetInt32()).ToArray();
        Assert.Equal([0,1],ords);
    }

    [Fact]
    public void Empty_directory_always_emits_acct0_and_band0_manifests()
    {
        var encoded=OfflineGlobalSyncBuilder.EncodeDirectoryShards(
            42,1,new Dictionary<(int Kind,string Id),int>(),
            new Dictionary<string,string>(StringComparer.Ordinal),
            new Dictionary<string,(string Type,string Team,string[] Members)>(StringComparer.Ordinal));
        Assert.Equal(["acct:0","band:0"],encoded.Select(x=>x.Key).Order(StringComparer.Ordinal).ToArray());
        foreach(var shard in encoded)
        {
            using var doc=System.Text.Json.JsonDocument.Parse(shard.Raw);
            Assert.Equal("offline-dir",doc.RootElement.GetProperty("domain").GetString());
            Assert.Equal(0,doc.RootElement.GetProperty("cols").GetProperty("ord").GetArrayLength());
        }
    }

    [Fact]
    public void Directory_compaction_bumps_epochs_and_reassigns_dense_zero_based_ordinals()
    {
        var deadBand=OfflineBandId.Canonical(BandIdentity.CreateBandId("Band_Duets","d1:d2"));
        var liveBand=OfflineBandId.Canonical(BandIdentity.CreateBandId("Band_Duets","l1:l2"));
        var prior=new Dictionary<(int Kind,string Id),int> {
            [(0,"d1")]=0,[(0,"d2")]=1,[(0,"d3")]=2,[(0,"l1")]=3,[(0,"l2")]=4,
            [(1,deadBand)]=0,[(1,liveBand)]=1
        };
        var plan=OfflineGlobalSyncBuilder.PlanDirectoryOrdinals(
            OfflineGlobalSyncBuilder.FormatVersion,epoch:7,dirEpoch:4,watermarks:[4,1],
            priorOrdinals:prior,liveAccounts:new HashSet<string>{"l1","l2"},liveBands:new HashSet<string>{liveBand},
            profilesDue:true,compactionMinOrdinals:5);
        Assert.True(plan.Compact);
        Assert.Equal(5,plan.TargetDir);
        Assert.Equal(8,plan.TargetEpoch);
        Assert.True(plan.DeadRatio>=0.5);
        Assert.Equal(0,plan.Ordinals[(0,"l1")]);
        Assert.Equal(1,plan.Ordinals[(0,"l2")]);
        Assert.Equal(0,plan.Ordinals[(1,liveBand)]);
        Assert.False(plan.Ordinals.ContainsKey((0,"d1")));
        Assert.False(plan.Ordinals.ContainsKey((1,deadBand)));
        var bandInfo=new Dictionary<string,(string Type,string Team,string[] Members)>(StringComparer.Ordinal) {
            [liveBand]=("Band_Duets","l1:l2",["l1","l2"])
        };
        var names=new Dictionary<string,string>(StringComparer.Ordinal) { ["l1"]="Live One",["l2"]="Live Two" };
        var encoded=OfflineGlobalSyncBuilder.EncodeDirectoryShards(99,plan.TargetDir,plan.Ordinals,names,bandInfo);
        var acctShard=Assert.Single(encoded,x=>x.Key=="acct:0");
        using(var doc=System.Text.Json.JsonDocument.Parse(acctShard.Raw))
        {
            Assert.Equal(5,doc.RootElement.GetProperty("dirEpoch").GetInt32());
            Assert.Equal([0,1],doc.RootElement.GetProperty("cols").GetProperty("ord").EnumerateArray().Select(x=>x.GetInt32()).ToArray());
        }
        var bandShard=Assert.Single(encoded,x=>x.Key=="band:0");
        using(var doc=System.Text.Json.JsonDocument.Parse(bandShard.Raw))
        {
            Assert.Equal(5,doc.RootElement.GetProperty("dirEpoch").GetInt32());
            Assert.Equal([0],doc.RootElement.GetProperty("cols").GetProperty("ord").EnumerateArray().Select(x=>x.GetInt32()).ToArray());
            Assert.Equal([0,1],doc.RootElement.GetProperty("cols").GetProperty("member").GetProperty("account").EnumerateArray().Select(x=>x.GetInt32()).ToArray());
        }
    }

    [Fact]
    public void Noop_maintenance_dedupe_only_skips_when_all_six_domains_fingerprint_and_blobs_match()
    {
        var state=new OfflineSyncState(1,1,1,42,1,OfflineGlobalSyncBuilder.TruncateToMicrosecond(DateTimeOffset.UtcNow),42,"fp-same",0.0);
        Assert.True(OfflineGlobalSyncBuilder.IsNoOpMaintenance(state,6,42,"fp-same",profilesDue:false,compact:false,allBlobsExist:true));
        Assert.False(OfflineGlobalSyncBuilder.IsNoOpMaintenance(state,6,42,"fp-same",profilesDue:false,compact:false,allBlobsExist:false));
        Assert.False(OfflineGlobalSyncBuilder.IsNoOpMaintenance(state,5,42,"fp-same",profilesDue:false,compact:false,allBlobsExist:true));
        Assert.False(OfflineGlobalSyncBuilder.IsNoOpMaintenance(state,6,43,"fp-same",profilesDue:false,compact:false,allBlobsExist:true));
        Assert.False(OfflineGlobalSyncBuilder.IsNoOpMaintenance(state,6,42,"fp-new",profilesDue:false,compact:false,allBlobsExist:true));
        Assert.False(OfflineGlobalSyncBuilder.IsNoOpMaintenance(state,6,42,"fp-same",profilesDue:true,compact:false,allBlobsExist:true));
        Assert.False(OfflineGlobalSyncBuilder.IsNoOpMaintenance(state,6,42,"fp-same",profilesDue:false,compact:true,allBlobsExist:true));
        Assert.False(OfflineGlobalSyncBuilder.IsNoOpMaintenance(null,6,42,"fp-same",profilesDue:false,compact:false,allBlobsExist:true));
    }

    [Fact]
    public void Truncate_to_microsecond_matches_postgresql_timestamptz_precision()
    {
        var raw=new DateTimeOffset(2026,12,17,18,30,45,123,456,TimeSpan.FromHours(-5)).AddTicks(7);
        var truncated=OfflineGlobalSyncBuilder.TruncateToMicrosecond(raw);
        Assert.Equal(TimeSpan.Zero,truncated.Offset);
        Assert.Equal(0,truncated.Ticks%10);
        Assert.Equal("2026-12-17T23:30:45.1234560+00:00",truncated.ToString("O"));
        Assert.Equal(truncated.ToString("O"),OfflineGlobalSyncBuilder.TruncateToMicrosecond(truncated).ToString("O"));
    }

    [Fact]
    public void Unhydrated_dormant_band_forces_compaction_and_encoder_never_silently_drops_band_ordinals()
    {
        var dormantBandId=BandIdentity.CreateBandId("Band_Duets","d1:d2");
        var liveBandId=BandIdentity.CreateBandId("Band_Duets","l1:l2");
        var prior=new Dictionary<(int Kind,string Id),int> { [(0,"l1")]=0,[(0,"l2")]=1,[(1,dormantBandId)]=0,[(1,liveBandId)]=1 };
        var plan=OfflineGlobalSyncBuilder.PlanDirectoryOrdinals(
            OfflineGlobalSyncBuilder.FormatVersion,epoch:2,dirEpoch:3,watermarks:[1,1],priorOrdinals:prior,
            liveAccounts:new HashSet<string>(["l1","l2"],StringComparer.Ordinal),
            liveBands:new HashSet<string>([liveBandId],StringComparer.Ordinal),
            profilesDue:true,compactionMinOrdinals:50_000,forceCompact:true);
        Assert.True(plan.Compact);
        Assert.Equal(3,plan.TargetEpoch);
        Assert.Equal(4,plan.TargetDir);
        Assert.DoesNotContain((1,dormantBandId),plan.Ordinals.Keys);
        Assert.Equal(0,plan.Ordinals[(1,liveBandId)]);

        Assert.Throws<InvalidOperationException>(() =>
            OfflineGlobalSyncBuilder.EncodeDirectoryShards(
                42,3,prior,
                new Dictionary<string,string>(StringComparer.Ordinal) { ["l1"]="L1",["l2"]="L2" },
                new Dictionary<string,(string,string,string[])>(StringComparer.Ordinal) { [liveBandId]=("Band_Duets","l1:l2",["l1","l2"]) }));
    }

    [Fact]
    public void EncodeScopeShards_keeps_small_shard_unsplit_and_splits_oversized_shards_under_limit()
    {
        var small = new[] { new OfflineShardEncoders.Scope(1, "Band_Duets", 0, 1, [new(0, 1, 100, null, 1, 1, "{\"a\":1}")]) };
        var single = OfflineGlobalSyncBuilder.EncodeScopeShards("offline-rankings", "band:0", 42, 1, small, maxRawBytes: 4096);
        Assert.Single(single);
        Assert.Equal("band:0", single[0].Key);

        var largePayload = new string('x', 400);
        var many = Enumerable.Range(0, 12).Select(i =>
            new OfflineShardEncoders.Scope(1, $"combo:{i:D2}", 0, 10,
                Enumerable.Range(0, 10).Select(r => new OfflineShardEncoders.Stat(r, r + 1, 1000, null, 1, 5, largePayload)).ToArray())).ToArray();
        var split = OfflineGlobalSyncBuilder.EncodeScopeShards("offline-rankings", "band:0", 42, 1, many, maxRawBytes: 8192);
        Assert.True(split.Length > 1);
        Assert.Equal(Enumerable.Range(0, split.Length).Select(i => $"band:0:p{i}").ToArray(), split.Select(x => x.Key).ToArray());
        Assert.All(split, s => Assert.True(s.Raw.Length <= 8192));
    }
}
